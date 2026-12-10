using System.Collections.ObjectModel;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Threading;
using NAudio.Wave;

namespace LingNote;

public partial class MainWindow
{
    private readonly ObservableCollection<CaptionRow> captionRows=[];
    private LiveCaptionSession? liveCaptionRun;
    private Task captionDrain=Task.CompletedTask;
    private CaptionLine? captionDraft;
    private DesktopCaptionWindow? desktopCaptions;
    private bool closingDesktopCaptionsProgrammatically;
    private string captionState="";
    private string captionMessage="";
    private double desktopUtteranceFloor=-1;
    private double lastFinalCaptionAudioEnd=-1;
    private SpeechEndpointProfile activeEndpointProfile=SpeechEndpointProfile.Default;
    private bool followCaptions=true;
    private bool choosingTargetLanguage;
    private Button LanguageAnchor=>choosingTargetLanguage?TargetLanguageButton:LanguageButton;

    private void SetupCaptions()
    {
        CaptionRows.ItemsSource=captionRows;
        if(CaptionTranslationRows!=null) CaptionTranslationRows.ItemsSource=captionRows;
        AttachNoteScrollbars(LanguageResults);
        AttachNoteScrollbars(CaptionScroll);
        if(CaptionTranslationScroll!=null) AttachNoteScrollbars(CaptionTranslationScroll);
        recorder.PcmWritten+=OnCaptionAudio;
    }

    private void OnCaptionAudio(WaveFormat format,byte[] bytes,int offset,int count,double seconds)=>
        Volatile.Read(ref liveCaptionRun)?.Push(format,bytes,offset,count,seconds);

    private void Language_Click(object sender,RoutedEventArgs e)
    {
        if(recording!=null) return;
        choosingTargetLanguage=ReferenceEquals(sender,TargetLanguageButton);
        LanguagePopup.PlacementTarget=LanguageAnchor;
        LanguagePopup.IsOpen=true;
    }

    private void LanguagePopup_Opened(object? sender,EventArgs e)
    {
        LanguageSearch.Clear();
        FilterLanguages();
        if(LanguageResults.SelectedItem!=null) LanguageResults.ScrollIntoView(LanguageResults.SelectedItem);
        Dispatcher.BeginInvoke(()=>LanguageSearch.Focus(),DispatcherPriority.Input);
    }

    private void LanguagePopup_Closed(object? sender,EventArgs e)
    {
        if(LanguagePopup.IsKeyboardFocusWithin) LanguageAnchor.Focus();
    }

    private void LanguageSearch_Changed(object sender,TextChangedEventArgs e)=>FilterLanguages();

    private void FilterLanguages()
    {
        if(LanguageResults==null||LanguageEmpty==null) return;
        string query=LanguageSearch.Text.Trim();
        LanguageSearchHint.Visibility=query.Length==0?Visibility.Visible:Visibility.Collapsed;
        var source=RecognitionLanguages.LiveSource(prefs.RecognitionLanguage).Code;
        var current=choosingTargetLanguage?RecognitionLanguages.CaptionTarget(prefs.CaptionLanguage).Code:source;
        var languages=choosingTargetLanguage?RecognitionLanguages.CaptionTargets:RecognitionLanguages.LiveSources;
        var matches=languages.Where(language=>language.SearchText.Contains(query,StringComparison.CurrentCultureIgnoreCase))
            .Select(language=>new LanguageOption(language,language.Code==current,
                !choosingTargetLanguage?"":language.Code=="original"||language.Code==source?"保留原文":"AI 翻译"))
            .ToArray();
        LanguageResults.ItemsSource=matches;
        AutomationProperties.SetName(LanguageResults,choosingTargetLanguage?"目标语言选项":"源语言选项");
        LanguageResults.SelectedItem=matches.FirstOrDefault(option=>option.Current);
        LanguageEmpty.Visibility=matches.Length==0?Visibility.Visible:Visibility.Collapsed;
    }

    private void LanguageResults_Click(object sender,MouseButtonEventArgs e)
    {
        if(e.OriginalSource is DependencyObject target &&
            ItemsControl.ContainerFromElement(LanguageResults,target) is ListBoxItem {DataContext:LanguageOption option})
            ChooseLanguage(option.Language);
    }

    private void LanguagePopup_KeyDown(object sender,KeyEventArgs e)
    {
        switch(e.Key)
        {
            case Key.Escape:
                LanguagePopup.IsOpen=false;
                LanguageAnchor.Focus();
                break;
            case Key.Down when LanguageSearch.IsKeyboardFocused && LanguageResults.Items.Count>0:
                LanguageResults.SelectedIndex=0;
                LanguageResults.ScrollIntoView(LanguageResults.SelectedItem);
                LanguageResults.UpdateLayout();
                (LanguageResults.ItemContainerGenerator.ContainerFromIndex(0) as ListBoxItem)?.Focus();
                break;
            case Key.Enter when (LanguageResults.SelectedItem??LanguageResults.Items.Cast<object>().FirstOrDefault()) is LanguageOption option:
                ChooseLanguage(option.Language);
                break;
            default: return;
        }
        e.Handled=true;
    }

    private void ChooseLanguage(RecognitionLanguage language)
    {
        if(recording!=null) return;
        if(choosingTargetLanguage) prefs.CaptionLanguage=language.Code;
        else prefs.RecognitionLanguage=language.Code;
        LanguagePopup.IsOpen=false;
        LanguageAnchor.Focus();
        UpdateCaptionControls();
        prefs.Save();
    }

    private void LiveCaptions_Click(object sender,RoutedEventArgs e)
    {
        prefs.ShowLiveCaptions=LiveCaptionsToggle.IsChecked==true;
        if(prefs.ShowLiveCaptions) StartCaptionRun();
        else
        {
            StopCaptionRun();
            CloseDesktopCaptions();
            PreserveCaptionDraft();
        }
        UpdateCaptionControls();
        prefs.Save();
    }

    private void StartCaptionRun()
    {
        if(!prefs.ShowLiveCaptions||recording==null||paused||liveCaptionRun!=null) return;
        if(!StreamingAsrRouter.IsReady(prefs,out string reason))
        {
            captionState="待配置语音识别";
            captionMessage=reason;
            RenderCaptionState();
            return;
        }
        captionState="等待声音";
        captionMessage="";
        var language=RecognitionLanguages.Normalize(recording.RecognitionLanguage);
        var target=RecognitionLanguages.CaptionTarget(recording.CaptionLanguage);
        activeEndpointProfile=SpeechEndpointProfile.Resolve(recording.SceneId,recorder.ActiveInputMode);
        lastFinalCaptionAudioEnd=-1;
        LiveCaptionSession? run=null;
        run=new LiveCaptionSession(prefs,asr,language,update=>Dispatcher.BeginInvoke(()=>
        {
            if(liveCaptionRun!=run) return;
            foreach(var line in update.Final) AddCaptionLine(line);
            captionDraft=update.Draft;
            captionState=update.Delayed?"字幕正在追赶":update.Waiting?"等待声音":$"正在识别 · {run!.EngineName}";
            RenderCaptionState();
            if(!run!.ProvidesNativeTranslation) RequestCaptionTranslation();
        },DispatcherPriority.Background),error=>Dispatcher.BeginInvoke(()=>
        {
            if(liveCaptionRun!=run) return;
            StopCaptionRun();
            PreserveCaptionDraft();
            captionState="识别已停止";
            captionMessage=string.IsNullOrWhiteSpace(error)?"字幕识别暂时不可用。可关闭字幕后重新开启。":error;
            System.Diagnostics.Debug.WriteLine(error);
            RenderCaptionState();
        },DispatcherPriority.Background),translateToEnglish:target.Code=="en"&&language!="en",targetLanguage:target.Code,
            sceneId:recording.SceneId,audioInputMode:recorder.ActiveInputMode);
        if(!run.ProvidesNativeTranslation) StartCaptionTranslation(language,target);
        Volatile.Write(ref liveCaptionRun,run);
        if(prefs.ShowDesktopCaptions) OpenDesktopCaptions();
        RenderCaptionState();
    }

    private void StopCaptionRun()
    {
        StopCaptionTranslation();
        var run=Interlocked.Exchange(ref liveCaptionRun,null);
        if(run==null) return;
        var stopping=run.StopAsync();
        captionDrain=captionDrain.IsCompletedSuccessfully?stopping:Task.WhenAll(captionDrain,stopping);
    }

    private void ResetCaptions()
    {
        StopCaptionRun();
        CloseDesktopCaptions();
        captionRows.Clear();
        captionDraft=null;
        captionState="";
        captionMessage="";
        desktopUtteranceFloor=-1;
        lastFinalCaptionAudioEnd=-1;
        captionTranslations.Clear();
        captionTranslationMessage="";
        captionLastTranslation="";
        followCaptions=true;
        CaptionScroll.ScrollToEnd();
    }

    private void PreserveCaptionDraft()
    {
        if(captionDraft!=null) AddCaptionLine(captionDraft);
        captionDraft=null;
    }

    private void AddCaptionLine(CaptionLine line)
    {
        string? exactTrans=CaptionTranslation(line);
        string? carryover=exactTrans??CarryoverDraftTranslation(line);
        bool confirmed=exactTrans!=null;

        if(captionRows.LastOrDefault() is { } previous)
        {
            if(IsOverlappingCaption(previous.Line.Text,line.Text) && Math.Abs(line.Seconds-previous.Line.Seconds)<16.0)
            {
                // Replace the earlier partial/duplicate row in-place with the more complete version.
                if(line.Text.Length>=previous.Line.Text.Length)
                {
                    var merged=line with {Seconds=previous.Line.Seconds};
                    string? mergedExact=CaptionTranslation(merged);
                    string? mergedTrans=mergedExact??carryover??previous.Translation;
                    captionRows[^1]=new CaptionRow(merged,mergedTrans,mergedExact!=null);
                }
                lastFinalCaptionAudioEnd=Math.Max(lastFinalCaptionAudioEnd,recorder.Elapsed);
                return;
            }

            double pauseGap=lastFinalCaptionAudioEnd>=0?Math.Max(0,line.Seconds-lastFinalCaptionAudioEnd):double.MaxValue;
            if(TryStitchSplitCaption(previous.Line.Text,line.Text,pauseGap,activeEndpointProfile.StitchWindowSeconds) is { } stitchedText)
            {
                bool hasExactStitched=captionTranslations.TryGetValue(stitchedText,out var cachedStitched);
                string? stitchedTranslation=hasExactStitched?cachedStitched:CombineTranslationText(previous.Translation,exactTrans??line.Translation);
                var merged=new CaptionLine(previous.Line.Seconds,stitchedText,stitchedTranslation);
                // Always mark unconfirmed unless we already translated the full stitched sentence, so the entire sentence is faithfully translated.
                captionRows[^1]=new CaptionRow(merged,stitchedTranslation,hasExactStitched);
                lastFinalCaptionAudioEnd=Math.Max(lastFinalCaptionAudioEnd,recorder.Elapsed);
                return;
            }
            line=line with {Seconds=Math.Max(previous.Line.Seconds,line.Seconds)};
        }
        captionRows.Add(new CaptionRow(line,carryover,confirmed));
        lastFinalCaptionAudioEnd=Math.Max(lastFinalCaptionAudioEnd,recorder.Elapsed);
        // The full recording is independently transcribed in the original transcript.
        if(captionRows.Count>250) captionRows.RemoveAt(0);
    }

    internal static string? TryStitchSplitCaption(string earlier,string newer,double pauseGapSeconds,double maxGapSeconds)
    {
        if(string.IsNullOrWhiteSpace(earlier)||string.IsNullOrWhiteSpace(newer)) return null;
        if(pauseGapSeconds>maxGapSeconds) return null;
        string left=earlier.Trim();
        string right=newer.Trim();
        if(left.Length+right.Length>120) return null;
        if(SpeechEndpointProfile.EndsWithTerminalPunctuation(left)) return null;
        bool needSpace=IsAsciiLetterOrDigit(left[^1])&&IsAsciiLetterOrDigit(right[0]);
        return needSpace?$"{left} {right}":$"{left}{right}";
    }

    private static string? CombineTranslationText(string? earlier,string? newer)
    {
        if(string.IsNullOrWhiteSpace(earlier)) return newer;
        if(string.IsNullOrWhiteSpace(newer)) return earlier;
        string left=earlier.Trim();
        string right=newer.Trim();
        bool needSpace=IsAsciiLetterOrDigit(left[^1])&&IsAsciiLetterOrDigit(right[0]);
        return needSpace?$"{left} {right}":$"{left}{right}";
    }

    private static bool IsAsciiLetterOrDigit(char ch)=>ch is (>= '0' and <= '9') or (>= 'A' and <= 'Z') or (>= 'a' and <= 'z');

    internal static bool IsOverlappingCaption(string earlier,string newer)
    {
        string a=NormalizeForDedup(earlier);
        string b=NormalizeForDedup(newer);
        if(a.Length==0||b.Length==0) return false;
        if(a==b) return true;
        if(b.StartsWith(a,StringComparison.Ordinal)||a.StartsWith(b,StringComparison.Ordinal)) return true;
        int minLen=Math.Min(a.Length,b.Length);
        if(minLen<6) return false;
        // Check shared prefix ratio (handles slight revision at the end like "BU" -> "预算下运行...")
        int common=0;
        while(common<minLen && a[common]==b[common]) common++;
        if((double)common/minLen>=0.65) return true;
        // Check shared character bigram overlap (handles slight wording differences in translations)
        if(minLen>=10)
        {
            var bigramsA=new HashSet<string>(StringComparer.Ordinal);
            for(int i=0;i<a.Length-1;i++) bigramsA.Add(a.Substring(i,2));
            int hits=0, total=Math.Max(1,b.Length-1);
            for(int i=0;i<b.Length-1;i++) if(bigramsA.Contains(b.Substring(i,2))) hits++;
            double ratio=(double)hits/Math.Min(bigramsA.Count,total);
            if(ratio>=0.62) return true;
        }
        return false;
    }

    private static string NormalizeForDedup(string text)
    {
        var sb=new System.Text.StringBuilder(text.Length);
        foreach(char ch in text)
            if(char.IsLetterOrDigit(ch)) sb.Append(char.ToLowerInvariant(ch));
        return sb.ToString();
    }

    private void UpdateCaptionControls()
    {
        bool active=recording!=null, current=active&&selected?.Id==recording!.Id;
        CaptureOptions.Visibility=!active&&selected!=null?Visibility.Collapsed:Visibility.Visible;
        LanguageButton.IsEnabled=TargetLanguageButton.IsEnabled=!active&&!stoppingRecording;
        LanguageButton.Visibility=TargetLanguageButton.Visibility=active?Visibility.Collapsed:Visibility.Visible;
        ActiveLanguageBadge.Visibility=ActiveTargetBadge.Visibility=active?Visibility.Visible:Visibility.Collapsed;
        var language=recording is null?RecognitionLanguages.LiveSource(prefs.RecognitionLanguage):
            RecognitionLanguages.Get(recording.RecognitionLanguage);
        var target=RecognitionLanguages.CaptionTarget(recording?.CaptionLanguage??prefs.CaptionLanguage);
        SourceLanguageText.Text=ActiveLanguageText.Text=language.Label;
        TargetLanguageText.Text=ActiveTargetText.Text=target.Label;
        LanguageButton.ToolTip=ActiveLanguageBadge.ToolTip=language.Label;
        TargetLanguageButton.ToolTip=ActiveTargetBadge.ToolTip=target.Label;
        AutomationProperties.SetName(LanguageButton,"源语言，"+language.Label);
        AutomationProperties.SetName(TargetLanguageButton,"目标语言，"+target.Label);
        bool usesAi=RecognitionLanguages.UsesCaptionAi(language.Code,target.Code);
        TargetLanguageHint.Visibility=Visibility.Collapsed;
        LanguageLocked.Visibility=Visibility.Collapsed;
        if(LanguageHelpHost!=null)
        {
            string tip=usesAi
                ?"录音前可更改源语言与目标语言。\n启用实时字幕后，识别文字将按设置由本地离线模型或 AI 服务进行翻译。"
                :"录音前可更改源语言与目标语言。";
            LanguageHelpHost.Content=SettingsIcons.HelpBadge(tip,superscript:true);
        }
        LiveCaptionsToggle.IsChecked=prefs.ShowLiveCaptions;
        DesktopCaptionsToggle.IsChecked=prefs.ShowDesktopCaptions;
        floating?.SetCaptionsActive(prefs.ShowDesktopCaptions&&desktopCaptions!=null||prefs.ShowDesktopCaptions&&recording==null);
        bool visible=current&&prefs.ShowLiveCaptions;
        CaptionPanel.Visibility=visible?Visibility.Visible:Visibility.Collapsed;
        StudioRow.Visibility=visible?Visibility.Collapsed:Visibility.Visible;
        if(CaptionTranslationCol!=null&&CaptionSplitDividerCol!=null&&CaptionTranslationPane!=null&&CaptionSplitDivider!=null&&CaptionOriginalHeader!=null)
        {
            CaptionSplitDividerCol.Width=usesAi?new GridLength(17):new GridLength(0);
            CaptionTranslationCol.Width=usesAi?new GridLength(1,GridUnitType.Star):new GridLength(0);
            CaptionSplitDivider.Visibility=usesAi?Visibility.Visible:Visibility.Collapsed;
            CaptionTranslationPane.Visibility=usesAi?Visibility.Visible:Visibility.Collapsed;
            CaptionOriginalHeader.Visibility=usesAi?Visibility.Visible:Visibility.Collapsed;
            CaptionOriginalHeader.Text=$"原文 · {language.Label}";
            if(CaptionTranslationHeader!=null) CaptionTranslationHeader.Text=$"译文 · {target.Label}";
        }
        RenderCaptionState();
    }

    private void RenderCaptionState()
    {
        bool hasText=captionRows.Count>0||captionDraft!=null;
        bool showTranslatingState=captionTranslationWorking&&localCaptionTranslator==null;
        CaptionStatus.Text=paused?"已暂停":showTranslatingState?"正在翻译":captionState;
        string notice=captionMessage.Length>0?captionMessage:captionTranslationMessage;
        CaptionPlaceholder.Text=notice.Length>0?notice:
            paused?"录音已暂停。继续录音后字幕会更新。":"播放音频后，字幕会在这里自动更新。";
        CaptionPlaceholder.Visibility=!hasText||notice.Length>0?Visibility.Visible:Visibility.Collapsed;
        CaptionDraft.Visibility=captionDraft!=null?Visibility.Visible:Visibility.Collapsed;
        CaptionDraftTime.Text=captionDraft==null?"":FormatCaptionTime(captionDraft.Seconds);
        CaptionDraftText.Text=captionDraft?.Text??"";
        var latest=captionRows.LastOrDefault();
        bool nativeBilingual=liveCaptionRun?.ProvidesNativeTranslation==true;
        bool translating=captionTranslationRun!=null||nativeBilingual;
        if(CaptionTranslationDraft!=null&&CaptionTranslationDraftTime!=null&&CaptionTranslationDraftText!=null&&CaptionTranslationPlaceholder!=null)
        {
            string? liveTrans=LiveDraftTranslationFor(captionDraft);
            CaptionTranslationDraft.Visibility=captionDraft!=null?Visibility.Visible:Visibility.Collapsed;
            CaptionTranslationDraftTime.Text=captionDraft==null?"":FormatCaptionTime(captionDraft.Seconds);
            CaptionTranslationDraftText.Text=captionDraft==null?"":(!string.IsNullOrWhiteSpace(liveTrans)?liveTrans:"正在翻译…");
            CaptionTranslationPlaceholder.Text=captionTranslationMessage.Length>0?captionTranslationMessage:
                paused?"录音已暂停。继续录音后译文会同步更新。":"译文将在识别到语音后同步显示。";
            CaptionTranslationPlaceholder.Visibility=!hasText||captionTranslationMessage.Length>0?Visibility.Visible:Visibility.Collapsed;
        }
        string text=captionDraft is null?"":LiveDraftTranslationFor(captionDraft)??captionDraft.Text;
        string? original=captionDraft?.Text;
        double utteranceSeconds=captionDraft?.Seconds??latest?.Line.Seconds??-1;
        double originalSeconds=utteranceSeconds;
        if(text.Length==0)
        {
            text=latest?.Text??"";
            original=latest?.Line.Text;
            utteranceSeconds=latest?.Line.Seconds??-1;
            originalSeconds=utteranceSeconds;
        }
        if(translating)
        {
            string? draftTrans=LiveDraftTranslationFor(captionDraft);
            string? latestTrans=latest?.Translation??(latest is { } row?CaptionTranslation(row.Line):null);
            if(draftTrans!=null)
            {
                text=draftTrans;
                utteranceSeconds=captionDraft!.Seconds;
                lastTranslatedUtteranceSeconds=utteranceSeconds;
            }
            else if(latestTrans!=null)
            {
                text=latestTrans;
                utteranceSeconds=latest!.Line.Seconds;
                lastTranslatedUtteranceSeconds=utteranceSeconds;
            }
            else
            {
                text=captionLastTranslation;
                utteranceSeconds=lastTranslatedUtteranceSeconds;
            }
            original=captionDraft?.Text??latest?.Line.Text;
            originalSeconds=captionDraft?.Seconds??latest?.Line.Seconds??-1;
        }
        bool holdCurrentDesktopText=false;
        if(utteranceSeconds>=0&&desktopUtteranceFloor>=0&&utteranceSeconds<desktopUtteranceFloor-0.5)
        {
            // Never roll the floating caption bar backward to an older sentence while waiting for the new sentence's translation.
            holdCurrentDesktopText=true;
        }
        else if(utteranceSeconds>=0&&text.Length>0)
        {
            desktopUtteranceFloor=Math.Max(desktopUtteranceFloor,utteranceSeconds);
        }
        if(!holdCurrentDesktopText)
        {
            desktopCaptions?.Update(text,CaptionStatus.Text,notice,
                prefs.ShowBilingualCaptions?original:null,
                reserveBilingualSlot:translating&&prefs.ShowBilingualCaptions,
                utteranceSeconds:utteranceSeconds,
                originalUtteranceSeconds:originalSeconds);
        }
        if(followCaptions)
        {
            CaptionScroll.ScrollToEnd();
            CaptionTranslationScroll?.ScrollToEnd();
        }
    }

    private void CaptionScroll_Changed(object sender,ScrollChangedEventArgs e)
    {
        // Changes in layout are expected whenever words wrap or a line is added.
        if(e.ExtentHeightChange==0&&e.ViewportHeightChange==0)
            followCaptions=CaptionScroll.ScrollableHeight-CaptionScroll.VerticalOffset<12;
        if(LatestCaptionButton!=null) LatestCaptionButton.Visibility=followCaptions?Visibility.Collapsed:Visibility.Visible;
    }

    private void CaptionTranslationScroll_Changed(object sender,ScrollChangedEventArgs e)
    {
        if(e.ExtentHeightChange==0&&e.ViewportHeightChange==0&&CaptionTranslationScroll!=null)
            followCaptions=CaptionTranslationScroll.ScrollableHeight-CaptionTranslationScroll.VerticalOffset<12;
        if(LatestCaptionButton!=null) LatestCaptionButton.Visibility=followCaptions?Visibility.Collapsed:Visibility.Visible;
    }

    private void LatestCaption_Click(object sender,RoutedEventArgs e)
    {
        followCaptions=true;
        LatestCaptionButton.Visibility=Visibility.Collapsed;
        CaptionScroll.ScrollToEnd();
        CaptionTranslationScroll?.ScrollToEnd();
    }

    private void ToggleDesktopCaptionsFromFloating()
    {
        DesktopCaptionsToggle.IsChecked=!prefs.ShowDesktopCaptions;
        DesktopCaptionsToggle_Click(DesktopCaptionsToggle,new RoutedEventArgs());
    }

    private void DesktopCaptionsToggle_Click(object sender,RoutedEventArgs e)
    {
        prefs.ShowDesktopCaptions=DesktopCaptionsToggle.IsChecked==true;
        if(prefs.ShowDesktopCaptions)
        {
            if(!prefs.ShowLiveCaptions)
            {
                prefs.ShowLiveCaptions=true;
                LiveCaptionsToggle.IsChecked=true;
                StartCaptionRun();
            }
            if(recording!=null) OpenDesktopCaptions();
        }
        else
        {
            CloseDesktopCaptions();
        }
        floating?.SetCaptionsActive(prefs.ShowDesktopCaptions);
        UpdateCaptionControls();
        prefs.Save();
    }

    private void OpenDesktopCaptions()
    {
        if(!prefs.ShowLiveCaptions||recording==null) return;
        if(desktopCaptions is { } open) {open.Activate();return;}
        var window=new DesktopCaptionWindow(this,prefs.DesktopCaptionFontSize,prefs.ShowBilingualCaptions);
        window.FontSizeRequested=size=>{prefs.DesktopCaptionFontSize=size;prefs.Save();};
        window.BilingualToggled=enabled=>{prefs.ShowBilingualCaptions=enabled;prefs.Save();RenderCaptionState();};
        desktopCaptions=window;
        window.Closed+=(_,_)=>{
            if(desktopCaptions==window) desktopCaptions=null;
            if(!closingDesktopCaptionsProgrammatically && recording!=null && prefs.ShowDesktopCaptions)
            {
                prefs.ShowDesktopCaptions=false;
                DesktopCaptionsToggle.IsChecked=false;
                floating?.SetCaptionsActive(false);
                prefs.Save();
            }
        };
        RenderCaptionState();
        window.Show();
    }

    private void CloseDesktopCaptions()
    {
        if(desktopCaptions==null) return;
        closingDesktopCaptionsProgrammatically=true;
        try { desktopCaptions.Close(); }
        finally { closingDesktopCaptionsProgrammatically=false; }
    }

    private static string FormatCaptionTime(double seconds)
    {
        var time=TimeSpan.FromSeconds(seconds);
        return time.TotalHours>=1?time.ToString(@"hh\:mm\:ss"):time.ToString(@"mm\:ss");
    }

    internal sealed record LanguageOption(RecognitionLanguage Language,bool Current,string Detail);

    private sealed record CaptionRow(CaptionLine Line,string? Translation=null,bool TranslationConfirmed=true)
    {
        public string Timestamp=>FormatCaptionTime(Line.Seconds);
        public string OriginalText=>Line.Text;
        public string TranslatedText=>!string.IsNullOrWhiteSpace(Translation)?Translation:"翻译中…";
        public string Text=>Translation??Line.Text;
    }
}
