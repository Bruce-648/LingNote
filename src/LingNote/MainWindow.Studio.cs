using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using NAudio.Wave;

namespace LingNote;

public partial class MainWindow
{
    private bool updatingSceneSelector;
    private bool updatingPreRecordScene;
    private bool updatingAudioSource;
    private bool loadingQuickNotes;
    private string? askCourseId;
    private readonly List<(string Role,string Content)> askHistory=[];
    private CancellationTokenSource? askCancellation;
    private string transcriptDisplayMode="orig"; // "orig" | "trans" | "bilingual"
    private bool translatingTranscript;
    private bool mindMapVisible;
    private readonly HashSet<string> dismissedGlossaryCourses=[];
    private string[] discoveredTerms=[];
    private WaveOutEvent? citationAudioOut;
    private AudioFileReader? citationAudioReader;
    private bool citationPaused;

    private void SetupStudio()
    {
        var sceneNames=SceneTemplates.All.Select(s=>s.Name).ToArray();
        SceneSelector.ItemsSource=sceneNames;
        SceneSelector.SelectedIndex=0;
        if(PreRecordSceneSelector!=null)
        {
            PreRecordSceneSelector.ItemsSource=sceneNames;
            SyncPreRecordSceneSelector();
        }
        if(AudioSourceSelector!=null)
        {
            AudioSourceSelector.ItemsSource=AudioInputModes.All.Select(m=>m.Label).ToArray();
            SyncAudioSourceSelector();
        }
        UpdateStudioIconButtons();
        Closed+=(_,_)=>{ StopCitationPlayback(); askCancellation?.Cancel(); };
    }

    private void SyncPreRecordSceneSelector()
    {
        if(PreRecordSceneSelector==null) return;
        string modeId=prefs.GenerationMode switch {"meeting"=>"meeting","lecture"=>"lecture","interview"=>"interview","custom"=>"custom",_=>"classroom"};
        int idx=Array.FindIndex(SceneTemplates.All,s=>s.Id==modeId);
        updatingPreRecordScene=true;
        PreRecordSceneSelector.SelectedIndex=idx<0?0:idx;
        updatingPreRecordScene=false;
        PreRecordSceneSelector.IsEnabled=recording==null&&!stoppingRecording;
    }

    private void PreRecordSceneSelector_SelectionChanged(object sender,SelectionChangedEventArgs e)
    {
        if(updatingPreRecordScene||recording!=null) return;
        int idx=PreRecordSceneSelector.SelectedIndex;
        if(idx<0||idx>=SceneTemplates.All.Length) return;
        string chosenId=SceneTemplates.All[idx].Id;
        if(chosenId=="classroom"&&prefs.GenerationMode=="direct") return;
        prefs.GenerationMode=chosenId;
        prefs.SaveApi();
    }

    private string CurrentAudioSourceLabel()=>AudioInputModes.ShortLabel(recording!=null?recorder.ActiveInputMode:prefs.AudioInputMode);

    private void SyncAudioSourceSelector()
    {
        if(AudioSourceSelector==null) return;
        string mode=AudioInputModes.Normalize(recording!=null?recorder.ActiveInputMode:prefs.AudioInputMode);
        int idx=Array.FindIndex(AudioInputModes.All,m=>m.Id==mode);
        updatingAudioSource=true;
        AudioSourceSelector.SelectedIndex=idx<0?0:idx;
        updatingAudioSource=false;
        AudioSourceSelector.IsEnabled=recording==null&&!stoppingRecording;
        if(selected==null&&recording==null)
            Meta.Text=DraftMetaText();
    }

    private string DraftMetaText()
    {
        string source=CurrentAudioSourceLabel();
        if(!string.IsNullOrEmpty(draftTopic)) return draftTopic+" · "+source;
        if(prefs.Sections.FirstOrDefault(s=>s.Id==draftSection)?.Name is string sectionName) return sectionName+" · "+source;
        return source;
    }

    private void AudioSourceSelector_SelectionChanged(object sender,SelectionChangedEventArgs e)
    {
        if(updatingAudioSource||recording!=null) return;
        int idx=AudioSourceSelector.SelectedIndex;
        if(idx<0||idx>=AudioInputModes.All.Length) return;
        prefs.AudioInputMode=AudioInputModes.All[idx].Id;
        prefs.Save();
        if(selected==null) Meta.Text=DraftMetaText();
    }

    private void UpdateStudioIconButtons()
    {
        if(QuickNotesButton!=null)
        {
            bool open=QuickNotesDrawer?.Visibility==Visibility.Visible;
            bool hasQuick=!string.IsNullOrWhiteSpace(selected?.QuickNotes)||selected?.Screenshots.Count>0;
            Brush tint=open||hasQuick?(Brush)FindResource("Accent"):new SolidColorBrush(Color.FromRgb(71,84,103));
            var grid=new Grid {Width=20,Height=20};
            grid.Children.Add(SettingsIcons.Image("note",18,tint:tint));
            if(hasQuick&&!open)
                grid.Children.Add(new System.Windows.Shapes.Ellipse {Width=6,Height=6,Fill=(Brush)FindResource("Accent"),HorizontalAlignment=HorizontalAlignment.Right,VerticalAlignment=VerticalAlignment.Top,Margin=new Thickness(0,-1,-1,0)});
            QuickNotesButton.Content=grid;
            QuickNotesButton.Background=open?(Brush)FindResource("Supplement"):Brushes.Transparent;
        }
        if(MindMapButton!=null)
        {
            Brush tint=mindMapVisible?(Brush)FindResource("Accent"):new SolidColorBrush(Color.FromRgb(71,84,103));
            MindMapButton.Content=SettingsIcons.Image("mindmap",18,tint:tint);
            MindMapButton.Background=mindMapVisible?(Brush)FindResource("Supplement"):Brushes.Transparent;
        }
        if(AskToggleButton!=null)
        {
            bool open=AskPane?.Visibility==Visibility.Visible;
            Brush tint=open?(Brush)FindResource("Accent"):new SolidColorBrush(Color.FromRgb(71,84,103));
            AskToggleButton.Content=SettingsIcons.Image("chat",18,tint:tint);
            AskToggleButton.Background=open?(Brush)FindResource("Supplement"):Brushes.Transparent;
        }
    }

    private string ActiveSceneId(Course? course)=>course==null?"classroom":SceneTemplates.ResolveSceneForCourse(course,prefs);

    private string? GetSceneNote(Course? course)
    {
        if(course==null) return null;
        string sceneId=ActiveSceneId(course);
        if(sceneId=="classroom")
            return course.DirectRefinement?course.EnhancedNote:course.Note;
        if(course.SceneNotes.TryGetValue(sceneId,out var note)&&!string.IsNullOrWhiteSpace(note))
            return note;
        // Fallback for legacy recordings generated in meeting mode before SceneNotes existed
        if(sceneId=="meeting"&&!course.DirectRefinement&&!string.IsNullOrWhiteSpace(course.Note)&&
           course.Note.Contains("## 行动项",StringComparison.Ordinal))
            return course.Note;
        return null;
    }

    private void SetSceneNote(Course course,string text)
    {
        string sceneId=ActiveSceneId(course);
        if(sceneId=="classroom")
        {
            if(course.DirectRefinement) course.EnhancedNote=text;
            else course.Note=text;
        }
        else
        {
            course.SceneNotes[sceneId]=text;
            if(string.IsNullOrWhiteSpace(course.Note)) course.Note=text;
        }
    }

    private void SyncSceneStudioControls()
    {
        if(SceneSelector==null) return;
        bool has=selected!=null&&recording?.Id!=selected.Id;
        SceneSelector.Visibility=has&&!transcriptView?Visibility.Visible:Visibility.Collapsed;
        string sceneId=ActiveSceneId(selected);
        int idx=Array.FindIndex(SceneTemplates.All,s=>s.Id==sceneId);
        updatingSceneSelector=true;
        SceneSelector.SelectedIndex=idx<0?0:idx;
        updatingSceneSelector=false;
        SceneSelector.IsEnabled=has&&!SelectedProcessing;
        CustomTemplateButton.Visibility=has&&!transcriptView&&sceneId=="custom"?Visibility.Visible:Visibility.Collapsed;

        // Sync QuickNotes drawer, MindMap, Glossary, TranscriptMode, and Ask sidebar state for current course
        if(QuickNotesButton!=null)
            QuickNotesButton.Visibility=has&&!transcriptView?Visibility.Visible:Visibility.Collapsed;
        if(MindMapButton!=null)
        {
            MindMapButton.Visibility=has&&!transcriptView?Visibility.Visible:Visibility.Collapsed;
            MindMapButton.IsEnabled=has&&!string.IsNullOrWhiteSpace(CurrentNote(selected));
        }
        if(QuickNotesBox!=null&&selected!=null)
        {
            loadingQuickNotes=true;
            if(QuickNotesBox.Text!=selected.QuickNotes) QuickNotesBox.Text=selected.QuickNotes;
            loadingQuickNotes=false;
            QuickNotesMeta.Text=selected.Screenshots.Count>0?$"已关联 {selected.Screenshots.Count} 张截屏":"";
        }
        if(AskToggleButton!=null)
        {
            AskToggleButton.Visibility=has?Visibility.Visible:Visibility.Collapsed;
            AskToggleButton.IsEnabled=has&&!string.IsNullOrWhiteSpace(selected?.Transcript);
        }
        if(selected?.Id!=askCourseId)
        {
            askCancellation?.Cancel();
            askCourseId=selected?.Id;
            askHistory.Clear();
            AskMessages?.Children.Clear();
            mindMapVisible=false;
            transcriptDisplayMode="orig";
            if(MindMapHost!=null) MindMapHost.Visibility=Visibility.Collapsed;
            if(selected==null) AskPane.Visibility=Visibility.Collapsed;
        }
        SyncTranscriptModeBar(has);
        RefreshGlossaryDiscovery(has);
        UpdateStudioIconButtons();
        SyncPreRecordSceneSelector();
        SyncAudioSourceSelector();
    }

    private bool SupportsTranslatedTranscript(Course? course)
    {
        if(course==null||string.IsNullOrWhiteSpace(course.Transcript)) return false;
        if(!string.IsNullOrWhiteSpace(course.TranslatedTranscript)) return true;
        string src=RecognitionLanguages.Normalize(course.RecognitionLanguage);
        string tgt=RecognitionLanguages.CaptionTarget(course.CaptionLanguage).Code;
        if(tgt!="original"&&tgt!=src) return true;
        return src!="zh"&&src!="yue";
    }

    private void SyncTranscriptModeBar(bool has)
    {
        if(TranscriptModeBar==null) return;
        bool show=has&&transcriptView&&SupportsTranslatedTranscript(selected);
        TranscriptModeBar.Visibility=show?Visibility.Visible:Visibility.Collapsed;
        if(!show) return;
        TranscriptOrigBtn.Background=transcriptDisplayMode=="orig"?Brushes.White:Brushes.Transparent;
        TranscriptTransBtn.Background=transcriptDisplayMode=="trans"?Brushes.White:Brushes.Transparent;
        TranscriptBilingualBtn.Background=transcriptDisplayMode=="bilingual"?Brushes.White:Brushes.Transparent;
    }

    private string? BuildTranscriptDisplayText(Course? course)
    {
        if(course==null) return null;
        if(transcriptDisplayMode=="orig"||!SupportsTranslatedTranscript(course)) return course.Transcript;
        if(string.IsNullOrWhiteSpace(course.TranslatedTranscript))
            return translatingTranscript?"正在将原始转写翻译为中文，请稍候…":course.Transcript;
        if(transcriptDisplayMode=="trans") return course.TranslatedTranscript;

        // Bilingual interleaved paragraph view: original + translated per timestamped segment
        var origParas=course.Transcript.Replace("\r","").Split("\n\n",StringSplitOptions.RemoveEmptyEntries);
        var transParas=course.TranslatedTranscript.Replace("\r","").Split("\n\n",StringSplitOptions.RemoveEmptyEntries);
        var sb=new System.Text.StringBuilder();
        int count=Math.Max(origParas.Length,transParas.Length);
        for(int i=0;i<count;i++)
        {
            if(i<origParas.Length) sb.AppendLine(origParas[i].Trim());
            if(i<transParas.Length)
            {
                string tr=System.Text.RegularExpressions.Regex.Replace(transParas[i].Trim(),@"^\[(?:\d{1,2}:)?\d{1,2}:\d{2}\]\s*","");
                sb.AppendLine("> "+tr);
            }
            sb.AppendLine();
        }
        return sb.ToString().TrimEnd();
    }

    private async void TranscriptMode_Click(object sender,RoutedEventArgs e)
    {
        if(selected==null||sender is not Button {Tag:string mode}) return;
        transcriptDisplayMode=mode;
        SyncTranscriptModeBar(true);
        if(mode!="orig"&&string.IsNullOrWhiteSpace(selected.TranslatedTranscript)&&!translatingTranscript)
        {
            await TranslateCourseTranscriptAsync(selected);
            return;
        }
        Render();
    }

    private async Task TranslateCourseTranscriptAsync(Course course)
    {
        var parts=course.Parts.Where(p=>p.Done&&!string.IsNullOrWhiteSpace(p.Text)).ToArray();
        if(parts.Length==0) return;
        translatingTranscript=true;
        Render();
        try
        {
            string src=RecognitionLanguages.Normalize(course.RecognitionLanguage);
            string tgt=RecognitionLanguages.CaptionTarget(course.CaptionLanguage).Code;
            if(tgt=="original"||tgt==src) tgt="zh";
            var translatedParts=new List<string>(parts.Length);

            if(LocalTranslationModels.CanTranslateLocally(src,tgt))
            {
                var pair=LocalTranslationModels.FindPair(src,tgt)!;
                using var local=LocalTranslationModels.CreateTranslator(pair,tgt);
                foreach(var part in parts)
                {
                    string tr=await local.TranslateAsync(part.Text,CancellationToken.None);
                    translatedParts.Add($"[{TimeSpan.FromSeconds(part.Offset):hh\\:mm\\:ss}] {tr}");
                }
            }
            else
            {
                var targetLang=RecognitionLanguages.CaptionTarget(tgt);
                var inputs=parts.Select(p=>p.Text).ToArray();
                var outputs=await ai.TranslatePlaybackCaptions(prefs,targetLang,inputs,CancellationToken.None);
                for(int i=0;i<parts.Length;i++)
                    translatedParts.Add($"[{TimeSpan.FromSeconds(parts[i].Offset):hh\\:mm\\:ss}] {outputs[i]}");
            }

            course.TranslatedTranscript=string.Join("\n\n",translatedParts);
            store.Save(course);
            if(selected?.Id==course.Id) Hint.Text="已生成并缓存原始转写的翻译版本。";
        }
        catch(Exception ex)
        {
            if(selected?.Id==course.Id) Hint.Text="转写翻译失败："+ex.Message;
            transcriptDisplayMode="orig";
        }
        finally
        {
            translatingTranscript=false;
            if(selected?.Id==course.Id) Render();
        }
    }

    private void MindMapToggle_Click(object sender,RoutedEventArgs e)
    {
        if(selected==null||transcriptView) return;
        string? note=CurrentNote(selected);
        if(string.IsNullOrWhiteSpace(note)) { Hint.Text="请先生成整理内容，再查看思维导图。"; return; }
        mindMapVisible=!mindMapVisible;
        if(mindMapVisible)
        {
            var tree=MindMapView.ParseMarkdown(selected.Title,note);
            MindMapScroll.Content=MindMapView.BuildCanvas(tree);
            MindMapHost.Visibility=Visibility.Visible;
            Preview.Visibility=Editor.Visibility=Visibility.Collapsed;
        }
        else
        {
            MindMapHost.Visibility=Visibility.Collapsed;
            Preview.Visibility=EditToggle.IsChecked==true?Visibility.Collapsed:Visibility.Visible;
            Editor.Visibility=EditToggle.IsChecked==true?Visibility.Visible:Visibility.Collapsed;
        }
        UpdateStudioIconButtons();
    }

    private void MindMapCopyMermaid_Click(object sender,RoutedEventArgs e)
    {
        if(selected==null) return;
        string? note=CurrentNote(selected);
        if(string.IsNullOrWhiteSpace(note)) return;
        var tree=MindMapView.ParseMarkdown(selected.Title,note);
        Clipboard.SetText(MindMapView.ToMermaid(tree));
        Hint.Text="已复制 Mermaid 思维导图代码，可直接粘贴到 Notion / Obsidian。";
    }

    private void MindMapExportPng_Click(object sender,RoutedEventArgs e)
    {
        if(selected==null||MindMapScroll.Content is not FrameworkElement canvas) return;
        var invalid=Path.GetInvalidFileNameChars();
        var name=new string(selected.Title.Select(c=>invalid.Contains(c)?'_':c).ToArray());
        var dialog=new Microsoft.Win32.SaveFileDialog {Filter="PNG 图片|*.png",FileName=name+"_思维导图.png"};
        if(dialog.ShowDialog(this)!=true) return;
        try { MindMapView.ExportPng(canvas,dialog.FileName); Hint.Text="思维导图已导出："+dialog.FileName; }
        catch(Exception ex) { Hint.Text="导出失败："+ex.Message; }
    }

    private void RefreshGlossaryDiscovery(bool has)
    {
        if(GlossaryBar==null) return;
        if(!has||transcriptView||selected==null||dismissedGlossaryCourses.Contains(selected.Id))
        {
            GlossaryBar.Visibility=Visibility.Collapsed;
            return;
        }
        discoveredTerms=GlossaryExtractor.DiscoverNewTerms(CurrentNote(selected),prefs.GlossaryTerms());
        if(discoveredTerms.Length==0)
        {
            GlossaryBar.Visibility=Visibility.Collapsed;
            return;
        }
        GlossaryBarText.Text=$"发现 {discoveredTerms.Length} 个新术语：{string.Join("、",discoveredTerms)}";
        GlossaryBar.Visibility=Visibility.Visible;
    }

    private void GlossaryAdd_Click(object sender,RoutedEventArgs e)
    {
        if(discoveredTerms.Length==0) return;
        var merged=prefs.GlossaryTerms().Concat(discoveredTerms).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        prefs.CaptionGlossary=string.Join(", ",merged);
        prefs.SaveApi();
        if(selected!=null) dismissedGlossaryCourses.Add(selected.Id);
        GlossaryBar.Visibility=Visibility.Collapsed;
        Hint.Text=$"已将 {discoveredTerms.Length} 个术语沉淀到全局术语表，下次实时字幕与整理自动生效。";
    }

    private void GlossaryDismiss_Click(object sender,RoutedEventArgs e)
    {
        if(selected!=null) dismissedGlossaryCourses.Add(selected.Id);
        GlossaryBar.Visibility=Visibility.Collapsed;
    }

    private void QuickNotes_Click(object sender,RoutedEventArgs e)
    {
        if(selected==null) return;
        bool open=QuickNotesDrawer.Visibility!=Visibility.Visible;
        QuickNotesDrawer.Visibility=open?Visibility.Visible:Visibility.Collapsed;
        UpdateStudioIconButtons();
        if(open) QuickNotesBox.Focus();
    }

    private void QuickNotesBox_Changed(object sender,TextChangedEventArgs e)
    {
        if(loadingQuickNotes||selected==null) return;
        selected.QuickNotes=QuickNotesBox.Text;
        store.Save(selected);
        UpdateStudioIconButtons();
    }

    private void LiveQuickNote_Click(object sender,RoutedEventArgs e)
    {
        bool open=LiveQuickNoteBar.Visibility!=Visibility.Visible;
        LiveQuickNoteBar.Visibility=open?Visibility.Visible:Visibility.Collapsed;
        if(open) LiveQuickNoteInput.Focus();
    }

    private void LiveQuickNoteInput_KeyDown(object sender,System.Windows.Input.KeyEventArgs e)
    {
        if(e.Key==System.Windows.Input.Key.Enter) { e.Handled=true; CommitLiveQuickNote(); }
    }

    private void LiveQuickNoteAdd_Click(object sender,RoutedEventArgs e)=>CommitLiveQuickNote();

    private void CommitLiveQuickNote()
    {
        string text=LiveQuickNoteInput.Text.Trim();
        if(text.Length==0||recording==null) return;
        string stamped=$"[{SceneTemplates.FormatTimestamp(recorder.Elapsed)}] {text}";
        recording.QuickNotes=string.IsNullOrWhiteSpace(recording.QuickNotes)?stamped:recording.QuickNotes.TrimEnd()+"\n"+stamped;
        store.Save(recording);
        LiveQuickNoteInput.Clear();
        Hint.Text="已记入随手记："+stamped;
    }

    private void AskToggle_Click(object sender,RoutedEventArgs e)
    {
        if(selected==null) return;
        bool open=AskPane.Visibility!=Visibility.Visible;
        AskPane.Visibility=open?Visibility.Visible:Visibility.Collapsed;
        UpdateStudioIconButtons();
        if(open) AskInput.Focus();
    }

    private void AskQuickPrompt_Click(object sender,RoutedEventArgs e)
    {
        if(sender is Button {Content:string prompt}) _ = SendAskQuestionAsync(prompt);
    }

    private void AskInput_KeyDown(object sender,System.Windows.Input.KeyEventArgs e)
    {
        if(e.Key==System.Windows.Input.Key.Enter&&System.Windows.Input.Keyboard.Modifiers!=System.Windows.Input.ModifierKeys.Shift)
        {
            e.Handled=true;
            _ = SendAskQuestionAsync(AskInput.Text);
        }
    }

    private void AskSend_Click(object sender,RoutedEventArgs e)
    {
        if(askCancellation!=null) { askCancellation.Cancel(); return; }
        _ = SendAskQuestionAsync(AskInput.Text);
    }

    private async Task SendAskQuestionAsync(string rawQuestion)
    {
        string question=rawQuestion.Trim();
        if(question.Length==0||selected==null||askCancellation!=null) return;
        var targetCourse=selected;
        AskInput.Clear();

        AppendUserBubble(question);
        var (replyText,actionsBar)=AppendAssistantBubble("正在思考…");
        AskScroll.ScrollToEnd();

        askCancellation=new CancellationTokenSource();
        var ct=askCancellation.Token;
        AskSendButton.Content="停止";
        var buffer=new System.Text.StringBuilder();
        try
        {
            string answer=await ai.AskRecording(targetCourse,prefs,CurrentNote(targetCourse),askHistory,question,delta=>
            {
                buffer.Append(delta);
                string snapshot=buffer.ToString();
                Dispatcher.BeginInvoke(()=>{
                    if(askCourseId!=targetCourse.Id) return;
                    replyText.Text=snapshot;
                    AskScroll.ScrollToEnd();
                },System.Windows.Threading.DispatcherPriority.Background);
            },ct);
            if(askCourseId==targetCourse.Id)
            {
                replyText.Text=answer;
                actionsBar.Visibility=Visibility.Visible;
                askHistory.Add(("user",question));
                askHistory.Add(("assistant",answer));
                AskScroll.ScrollToEnd();
            }
        }
        catch(OperationCanceledException)
        {
            if(askCourseId==targetCourse.Id)
                replyText.Text=buffer.Length>0?buffer+"\n（已停止）":"已取消回答。";
        }
        catch(Exception ex)
        {
            if(askCourseId==targetCourse.Id)
                replyText.Text="追问失败："+ex.Message;
        }
        finally
        {
            askCancellation?.Dispose();
            askCancellation=null;
            AskSendButton.Content="发送";
        }
    }

    private void AppendUserBubble(string text)
    {
        var bubble=new Border
        {
            Background=(Brush)FindResource("Supplement"),
            CornerRadius=new CornerRadius(10),
            Padding=new Thickness(10,7,10,7),
            Margin=new Thickness(28,4,0,6),
            HorizontalAlignment=HorizontalAlignment.Right,
            Child=new TextBlock {Text=text,TextWrapping=TextWrapping.Wrap,FontSize=13,Foreground=new SolidColorBrush(Color.FromRgb(16,24,40))}
        };
        AskMessages.Children.Add(bubble);
    }

    private (TextBlock ReplyText,StackPanel ActionsBar) AppendAssistantBubble(string initial)
    {
        var reply=new TextBlock {Text=initial,TextWrapping=TextWrapping.Wrap,FontSize=13,LineHeight=20,Foreground=new SolidColorBrush(Color.FromRgb(35,46,63))};
        var actions=new StackPanel {Orientation=Orientation.Horizontal,HorizontalAlignment=HorizontalAlignment.Right,Margin=new Thickness(0,8,0,0),Visibility=Visibility.Collapsed};
        var copyBtn=new Button {Content="复制",Padding=new Thickness(8,3,8,3),FontSize=11.5,Background=new SolidColorBrush(Color.FromRgb(242,244,247)),Margin=new Thickness(0,0,6,0)};
        var insertBtn=new Button {Content="插入到笔记",Padding=new Thickness(8,3,8,3),FontSize=11.5,Background=(Brush)FindResource("Supplement"),Foreground=(Brush)FindResource("Accent"),Margin=new Thickness(0)};
        copyBtn.Click+=(_,_)=>{ Clipboard.SetText(reply.Text); Hint.Text="已复制 AI 回复。"; };
        insertBtn.Click+=(_,_)=>{
            if(selected==null||string.IsNullOrWhiteSpace(reply.Text)) return;
            SaveEditor();
            string existing=CurrentNote(selected)??"";
            string merged=string.IsNullOrWhiteSpace(existing)?reply.Text:existing.TrimEnd()+"\n\n---\n\n"+reply.Text;
            SetCurrentNote(selected,merged);
            store.Save(selected);
            Render();
            Hint.Text="已将 AI 回复插入到当前整理文档末尾。";
        };
        actions.Children.Add(copyBtn);
        actions.Children.Add(insertBtn);

        var stack=new StackPanel();
        stack.Children.Add(reply);
        stack.Children.Add(actions);
        var card=new Border
        {
            Background=Brushes.White,
            BorderBrush=(Brush)FindResource("Line"),
            BorderThickness=new Thickness(1),
            CornerRadius=new CornerRadius(10),
            Padding=new Thickness(11,9,11,9),
            Margin=new Thickness(0,2,10,8),
            Child=stack
        };
        AskMessages.Children.Add(card);
        return (reply,actions);
    }

    private void SceneSelector_SelectionChanged(object sender,SelectionChangedEventArgs e)
    {
        if(updatingSceneSelector||selected==null||SelectedProcessing||recording?.Id==selected.Id) return;
        int idx=SceneSelector.SelectedIndex;
        if(idx<0||idx>=SceneTemplates.All.Length) return;
        string nextId=SceneTemplates.All[idx].Id;
        if(string.Equals(ActiveSceneId(selected),nextId,StringComparison.OrdinalIgnoreCase)) return;

        SaveEditor();
        selected.SceneId=nextId;
        store.Save(selected);
        Render();
    }

    private void CustomTemplate_Click(object sender,RoutedEventArgs e)
    {
        string initial=string.IsNullOrWhiteSpace(prefs.CustomScenePrompt)?SceneTemplates.DefaultCustomPrompt:prefs.CustomScenePrompt;
        var dialog=new Window
        {
            Title="自定义整理模板",
            Width=520,
            Height=360,
            WindowStartupLocation=WindowStartupLocation.CenterOwner,
            Owner=this,
            ResizeMode=ResizeMode.NoResize,
            Background=(Brush)FindResource("Surface")
        };
        var panel=new DockPanel {Margin=new Thickness(20)};
        var header=new TextBlock
        {
            Text="编写你的专属整理结构与指令（支持要求保留 [mm:ss] 时间戳与 - [ ] 待办项）",
            FontSize=13,
            Foreground=(Brush)FindResource("TextSecondary"),
            TextWrapping=TextWrapping.Wrap,
            Margin=new Thickness(0,0,0,10)
        };
        DockPanel.SetDock(header,Dock.Top);
        panel.Children.Add(header);

        var actions=new StackPanel {Orientation=Orientation.Horizontal,HorizontalAlignment=HorizontalAlignment.Right,Margin=new Thickness(0,12,0,0)};
        var resetBtn=new Button {Content="恢复示例",Margin=new Thickness(0,0,8,0)};
        var cancelBtn=new Button {Content="取消",IsCancel=true,Margin=new Thickness(0,0,8,0)};
        var saveBtn=new Button {Content="保存模板",Style=(Style)FindResource("Primary"),IsDefault=true};
        actions.Children.Add(resetBtn);actions.Children.Add(cancelBtn);actions.Children.Add(saveBtn);
        DockPanel.SetDock(actions,Dock.Bottom);
        panel.Children.Add(actions);

        var box=new TextBox
        {
            Text=initial,
            AcceptsReturn=true,
            TextWrapping=TextWrapping.Wrap,
            VerticalScrollBarVisibility=ScrollBarVisibility.Auto,
            Padding=new Thickness(12,10,12,10),
            FontSize=13.5,
            VerticalContentAlignment=VerticalAlignment.Top
        };
        panel.Children.Add(box);

        resetBtn.Click+=(_,_)=>box.Text=SceneTemplates.DefaultCustomPrompt;
        saveBtn.Click+=(_,_)=>{
            prefs.CustomScenePrompt=box.Text.Trim();
            prefs.SaveApi();
            dialog.DialogResult=true;
        };
        dialog.Content=panel;
        if(dialog.ShowDialog()==true)
            Hint.Text="自定义整理模板已保存，点击右上角「按模板整理」即可生成。";
    }

    private void OnNoteTodoToggled()
    {
        if(loadingEditor||transcriptView||SelectedProcessing||selected==null) return;
        editorDirty=true;
        SetCurrentNote(selected,MarkdownView.ToMarkdown(Preview.Document));
        autosave.Stop();
        autosave.Start();
    }

    private void JumpToTimestamp(double seconds)
    {
        if(selected==null||selected.Parts.Count==0)
        {
            Hint.Text="当前记录没有可回放的音频片段。";
            return;
        }
        var part=selected.Parts.LastOrDefault(p=>p.Offset<=seconds+1.0)??selected.Parts[0];
        double localOffset=Math.Clamp(seconds-part.Offset,0,Math.Max(0,part.Duration-0.5));

        CitationTimeLabel.Text=SceneTemplates.FormatTimestamp(seconds);
        string excerpt=string.IsNullOrWhiteSpace(part.Text)?"（该时段暂无转写文本）":part.Text.Trim();
        CitationExcerptText.Text=excerpt;
        CitationExcerptText.ToolTip=excerpt;
        CitationBar.Visibility=Visibility.Visible;

        StartCitationAudio(part.File,localOffset);
    }

    private void StartCitationAudio(string file,double localOffsetSeconds)
    {
        StopCitationPlayback(hideBar:false);
        if(!File.Exists(file))
        {
            CitationPlayPauseButton.Content="无音频";
            CitationPlayPauseButton.IsEnabled=false;
            return;
        }
        try
        {
            citationAudioReader=new AudioFileReader(file);
            if(localOffsetSeconds>0&&localOffsetSeconds<citationAudioReader.TotalTime.TotalSeconds)
                citationAudioReader.CurrentTime=TimeSpan.FromSeconds(localOffsetSeconds);
            citationAudioOut=new WaveOutEvent();
            citationAudioOut.Init(citationAudioReader);
            citationAudioOut.PlaybackStopped+=(_,_)=>Dispatcher.BeginInvoke(()=>{
                if(citationAudioOut==null) return;
                citationPaused=true;
                CitationPlayPauseButton.Content="▶ 试听";
            });
            citationAudioOut.Play();
            citationPaused=false;
            CitationPlayPauseButton.IsEnabled=true;
            CitationPlayPauseButton.Content="❚❚ 暂停";
        }
        catch(Exception ex)
        {
            Hint.Text="原声试听失败："+ex.Message;
            StopCitationPlayback(hideBar:false);
        }
    }

    private void CitationPlayPause_Click(object sender,RoutedEventArgs e)
    {
        if(citationAudioOut==null||citationAudioReader==null) return;
        if(citationPaused)
        {
            if(citationAudioReader.CurrentTime>=citationAudioReader.TotalTime-TimeSpan.FromMilliseconds(200))
                citationAudioReader.CurrentTime=TimeSpan.Zero;
            citationAudioOut.Play();
            citationPaused=false;
            CitationPlayPauseButton.Content="❚❚ 暂停";
        }
        else
        {
            citationAudioOut.Pause();
            citationPaused=true;
            CitationPlayPauseButton.Content="▶ 继续";
        }
    }

    private void CitationClose_Click(object sender,RoutedEventArgs e)=>StopCitationPlayback(hideBar:true);

    private void StopCitationPlayback(bool hideBar=true)
    {
        try { citationAudioOut?.Stop(); } catch {}
        citationAudioOut?.Dispose();
        citationAudioOut=null;
        citationAudioReader?.Dispose();
        citationAudioReader=null;
        citationPaused=false;
        if(hideBar&&CitationBar!=null) CitationBar.Visibility=Visibility.Collapsed;
    }
}
