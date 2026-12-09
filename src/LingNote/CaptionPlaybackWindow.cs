using System.IO;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;
using Microsoft.Win32;

namespace LingNote;

internal sealed class CaptionPlaybackWindow : Window
{
    private readonly string mediaPath;
    private readonly Preferences preferences;
    private readonly NoteService ai;
    private readonly CourseMediaPlayer player;
    private readonly DispatcherTimer clock=new(DispatcherPriority.Render) { Interval=TimeSpan.FromMilliseconds(16) };
    private readonly ComboBox source;
    private readonly ComboBox target;
    private readonly ComboBox speed=new() { ItemsSource=new[]{.5,.75,1.0,1.25,1.5,1.75,2.0},SelectedItem=1.0,
        Width=75,Margin=new Thickness(8,0,0,0),IsEnabled=false };
    private readonly Button play=new() { Content="播放",IsEnabled=false };
    private readonly Button prepare=new() { Content="准备字幕" };
    private readonly Button import=new() { Content="选择字幕文件" };
    private readonly Button cancel=new() { Content="取消准备",Visibility=Visibility.Collapsed };
    private readonly Slider position=new() { Minimum=0,IsMoveToPointEnabled=true,IsEnabled=false };
    private readonly TextBlock elapsed=new() { Text="00:00 / 00:00",VerticalAlignment=VerticalAlignment.Center };
    private readonly TextBlock status=new() { TextWrapping=TextWrapping.Wrap };
    private readonly TextBlock caption=new() { Foreground=Brushes.White,TextWrapping=TextWrapping.Wrap,
        TextAlignment=TextAlignment.Center };
    private readonly Border captionSurface=new() { Visibility=Visibility.Collapsed,IsHitTestVisible=false,
        Background=new SolidColorBrush(Color.FromArgb(220,25,25,25)),CornerRadius=new CornerRadius(7),
        Padding=new Thickness(12,5,12,5),Margin=new Thickness(20,8,20,20),
        HorizontalAlignment=HorizontalAlignment.Center,VerticalAlignment=VerticalAlignment.Bottom };
    private string? subtitlePath;
    private CancellationTokenSource? preparation;
    private TimedSubtitleTrack? track;
    private bool ready,playing,updatingPosition,closed;
    private int selectionVersion;
    private int timeBucket=-1;
    internal double PlaybackSeconds=>player.Position;
    internal bool MutePlayback { set=>player.Muted=value; }

    internal CaptionPlaybackWindow(string mediaPath,Preferences preferences,NoteService ai,string? initialSource=null)
    {
        this.mediaPath=Path.GetFullPath(mediaPath);
        this.preferences=preferences;
        this.ai=ai;
        player=new CourseMediaPlayer(Dispatcher);
        Title="点播字幕 · "+Path.GetFileNameWithoutExtension(mediaPath);
        Width=910;
        Height=670;
        MinWidth=600;
        MinHeight=425;
        WindowStartupLocation=WindowStartupLocation.CenterOwner;
        FontFamily=(FontFamily)Application.Current.FindResource("AppFont");
        SetResourceReference(BackgroundProperty,"SidebarSurface");
        caption.FontSize=Preferences.NormalizeDesktopCaptionFontSize(preferences.DesktopCaptionFontSize);
        captionSurface.Child=caption;
        source=LanguagePicker("原声语言",RecognitionLanguages.AlignedSources,
            RecognitionLanguages.AlignedSource(initialSource??preferences.RecognitionLanguage).Code);
        target=LanguagePicker("字幕语言",RecognitionLanguages.AlignedTargets,
            RecognitionLanguages.CaptionTarget(preferences.CaptionLanguage).Code);
        speed.SetResourceReference(StyleProperty,"SettingsChoice");
        AutomationProperties.SetName(speed,"播放倍速");
        AutomationProperties.SetName(position,"播放进度");
        AutomationProperties.SetName(caption,"同步字幕");
        speed.SelectionChanged+=(_,_)=>{ if(playing&&speed.SelectedItem is double value) player.SetRate(value); };
        var shell=new DockPanel { Margin=new Thickness(16),LastChildFill=true };
        var header=new WrapPanel { Margin=new Thickness(0,0,0,10) };
        header.Children.Add(LanguageLabel("原声语言"));
        header.Children.Add(source);
        header.Children.Add(LanguageLabel("字幕语言"));
        header.Children.Add(target);
        header.Children.Add(import);
        header.Children.Add(prepare);
        header.Children.Add(cancel);
        DockPanel.SetDock(header,Dock.Top);
        shell.Children.Add(header);

        var footer=new StackPanel { Margin=new Thickness(0,10,0,0) };
        var controls=new DockPanel { LastChildFill=true };
        DockPanel.SetDock(play,Dock.Left);
        controls.Children.Add(play);
        DockPanel.SetDock(speed,Dock.Right);
        controls.Children.Add(speed);
        DockPanel.SetDock(elapsed,Dock.Right);
        controls.Children.Add(elapsed);
        position.Margin=new Thickness(10,0,10,0);
        position.VerticalAlignment=VerticalAlignment.Center;
        controls.Children.Add(position);
        footer.Children.Add(controls);
        status.Margin=new Thickness(0,8,0,0);
        footer.Children.Add(status);
        DockPanel.SetDock(footer,Dock.Bottom);
        shell.Children.Add(footer);
        var picture=new Grid { Background=new SolidColorBrush(Color.FromRgb(25,25,25)),ClipToBounds=true };
        picture.RowDefinitions.Add(new RowDefinition());
        picture.RowDefinitions.Add(new RowDefinition { Height=GridLength.Auto,MinHeight=60 });
        picture.Children.Add(player.View);
        Grid.SetRow(captionSurface,1);
        picture.Children.Add(captionSurface);
        shell.Children.Add(picture);
        Content=shell;

        player.Ended+=()=>
        {
            Pause();
            ShowCaption("");
        };
        player.Failed+=message=>
        {
            ready=playing=false;
            play.IsEnabled=position.IsEnabled=speed.IsEnabled=false;
            play.Content="播放";
            status.Text=message;
        };
        play.Click+=(_,_)=>TogglePlayback();
        prepare.Click+=async (_,_)=>await Prepare();
        import.Click+=async (_,_)=>await ChooseSubtitle();
        cancel.Click+=(_,_)=>preparation?.Cancel();
        source.SelectionChanged+=(_,_)=>ChangeLanguage();
        target.SelectionChanged+=(_,_)=>ChangeLanguage();
        position.ValueChanged+=(_,_)=>
        {
            if(updatingPosition||!ready) return;
            player.Seek(position.Value);
            ShowCaption(track?.At(position.Value)??"");
            RenderTime(position.Value);
        };
        clock.Tick+=OnClock;
        Loaded+=OnLoaded;
        Closed+=(_,_)=>
        {
            closed=true;
            preparation?.Cancel();
            clock.Stop();
            player.Dispose();
        };
    }

    private static ComboBox LanguagePicker(string name,IReadOnlyList<RecognitionLanguage> choices,string code)
    {
        var picker=new ComboBox { ItemsSource=choices,DisplayMemberPath=nameof(RecognitionLanguage.Label),
            SelectedValuePath=nameof(RecognitionLanguage.Code),Width=114,Margin=new Thickness(6,0,10,0) };
        picker.SetResourceReference(StyleProperty,"SettingsChoice");
        picker.SelectedValue=code;
        if(picker.SelectedIndex<0) picker.SelectedIndex=0;
        AutomationProperties.SetName(picker,name);
        return picker;
    }

    private static TextBlock LanguageLabel(string text)=>new() { Text=text,VerticalAlignment=VerticalAlignment.Center };
    private RecognitionLanguage SourceLanguage=>(RecognitionLanguage)source.SelectedItem;
    private RecognitionLanguage TargetLanguage=>(RecognitionLanguage)target.SelectedItem;
    private bool NeedsTranslation=>TargetLanguage.Code!="original"&&TargetLanguage.Code!=SourceLanguage.Code;

    private async void OnLoaded(object sender,RoutedEventArgs e)
    {
        Loaded-=OnLoaded;
        try
        {
            await player.Open(mediaPath);
            if(closed) return;
            MediaAvailable();
            clock.Start();
            subtitlePath=new[]{Path.ChangeExtension(mediaPath,".srt"),Path.ChangeExtension(mediaPath,".vtt")}
                .FirstOrDefault(File.Exists);
            await LoadPreparedTrack();
        }
        catch(OperationCanceledException) when(closed) {}
        catch(Exception ex)
        {
            if(!closed) status.Text="课程媒体无法打开："+ex.Message;
        }
    }

    private void OnClock(object? sender,EventArgs e)
    {
        if(ready) UpdateFromMedia();
    }

    private void MediaAvailable()
    {
        if(ready||closed) return;
        ready=true;
        play.IsEnabled=preparation==null;
        speed.IsEnabled=true;
        timeBucket=-1;
        UpdateFromMedia();
    }

    private void UpdateFromMedia()
    {
        if(!ready) return;
        if(player.Duration>0&&position.Maximum!=player.Duration)
        {
            updatingPosition=true;
            position.Maximum=player.Duration;
            position.IsEnabled=true;
            updatingPosition=false;
            timeBucket=-1;
        }
        double seconds=player.Position;
        ShowCaption(track?.At(seconds)??"");
        if(!position.IsMouseCaptureWithin)
        {
            updatingPosition=true;
            position.Value=seconds;
            updatingPosition=false;
        }
        RenderTime(seconds);
    }

    private void RenderTime(double seconds)
    {
        int bucket=(int)seconds;
        if(bucket==timeBucket) return;
        timeBucket=bucket;
        static string Format(double time)=>TimeSpan.FromSeconds(time).ToString(time>=3600?@"h\:mm\:ss":@"mm\:ss");
        elapsed.Text=Format(seconds)+" / "+Format(position.Maximum);
    }

    private void ShowCaption(string text)
    {
        if(caption.Text==text) return;
        caption.Text=text;
        captionSurface.Visibility=text.Length==0?Visibility.Collapsed:Visibility.Visible;
    }

    private void TogglePlayback()
    {
        if(!ready||(preparation!=null&&track==null)) return;
        if(playing) { Pause(); return; }
        if(position.Maximum>0&&player.Position>=position.Maximum-.025) player.Seek(0);
        playing=true;
        play.Content="暂停";
        player.Play((double)(speed.SelectedItem??1d));
    }

    private void Pause()
    {
        if(ready) player.Pause();
        playing=false;
        play.Content="播放";
    }

    private async void ChangeLanguage()
    {
        if(!IsLoaded||closed||preparation!=null) return;
        Pause();
        await LoadPreparedTrack();
    }

    private async Task ChooseSubtitle()
    {
        var picker=new OpenFileDialog { Filter="字幕文件 (*.srt;*.vtt)|*.srt;*.vtt",CheckFileExists=true };
        if(picker.ShowDialog(this)!=true) return;
        Pause();
        subtitlePath=picker.FileName;
        await LoadPreparedTrack();
    }

    private async Task LoadPreparedTrack()
    {
        int version=++selectionVersion;
        track=null;
        ShowCaption("");
        string? selectedFile=subtitlePath;
        var input=SourceLanguage;
        var output=TargetLanguage;
        bool translate=NeedsTranslation;
        try
        {
            string key=CacheKey(input,output,selectedFile,translate);
            var loaded=await PlaybackCaptionRuntime.ReadCache(key,CancellationToken.None);
            if(loaded==null&&!translate&&selectedFile!=null)
                loaded=TimedSubtitleTrack.Parse(await File.ReadAllTextAsync(selectedFile));
            if(closed||version!=selectionVersion||preparation!=null) return;
            track=Normalize(loaded,translate?output.Code:input.Code);
            status.Text=track!=null?ReadyMessage(selectedFile):
                translate?"选择「准备字幕」，在播放前完成翻译并保留原时间戳。":
                "可导入同名或指定的 SRT / VTT，或点击「准备字幕」通过云端/本地语音引擎快速生成。";
            UpdateFromMedia();
        }
        catch(Exception ex) when(ex is IOException or InvalidDataException or UnauthorizedAccessException or FormatException)
        {
            if(!closed&&version==selectionVersion) status.Text=ex.Message;
        }
    }

    private async Task Prepare()
    {
        if(preparation!=null) return;
        var input=SourceLanguage;
        var output=TargetLanguage;
        bool translate=NeedsTranslation;
        string? selectedFile=subtitlePath;
        ++selectionVersion;
        using var job=new CancellationTokenSource();
        var token=job.Token;
        preparation=job;
        Pause();
        SetPreparing(true);
        var progress=new Progress<string>(message=>{ if(!closed&&preparation==job) status.Text=message; });
        try
        {
            string resultFile=CacheKey(input,output,selectedFile,translate);
            var result=await PlaybackCaptionRuntime.ReadCache(resultFile,token);
            if(result==null)
            {
                if(translate&&!ConfirmTranslation()) return;
                var rawFile=CacheKey(input,RecognitionLanguages.CaptionTargets[0],selectedFile,false);
                var original=await PlaybackCaptionRuntime.ReadCache(rawFile,token);
                if(original==null)
                {
                    original=selectedFile==null?await PlaybackCaptionRuntime.Generate(mediaPath,input.Code,preferences,progress,token,
                        partial=>Dispatcher.BeginInvoke(()=>{
                            if(closed||preparation!=job||translate) return;
                            track=Normalize(partial,input.Code);
                            play.IsEnabled=ready;
                            UpdateFromMedia();
                        })):
                        TimedSubtitleTrack.Parse(await File.ReadAllTextAsync(selectedFile,token));
                    await PlaybackCaptionRuntime.SaveCache(rawFile,original,token);
                }
                result=translate?await Translate(original,output,token):original;
                if(resultFile!=rawFile) await PlaybackCaptionRuntime.SaveCache(resultFile,result,token);
            }
            token.ThrowIfCancellationRequested();
            track=Normalize(result,translate?output.Code:input.Code);
            status.Text=ReadyMessage(selectedFile);
            UpdateFromMedia();
        }
        catch(OperationCanceledException) when(token.IsCancellationRequested)
        {
            if(!closed) status.Text="已取消字幕准备。";
        }
        catch(Exception ex)
        {
            if(!closed) status.Text=ex.Message;
        }
        finally
        {
            preparation=null;
            if(!closed) SetPreparing(false);
        }
    }

    private string CacheKey(RecognitionLanguage input,RecognitionLanguage output,string? file,bool translate)=>
        PlaybackCaptionRuntime.CachePath(mediaPath,file,input.Code,translate?output.Code:"original",
            translate?preferences.BaseUrl+"\n"+preferences.Model:"");

    private static TimedSubtitleTrack? Normalize(TimedSubtitleTrack? sourceTrack,string language)=>
        sourceTrack!=null&&language=="zh"?new TimedSubtitleTrack(sourceTrack.Cues.Select(
            cue=>cue with { Text=ChineseCaptionText.Simplify(cue.Text) })):sourceTrack;

    private bool ConfirmTranslation()
    {
        if(string.IsNullOrWhiteSpace(preferences.EncryptedKey)||string.IsNullOrWhiteSpace(preferences.Model))
        {
            status.Text="请先在「设置 → AI 连接」配置翻译服务，或选择「原文」。";
            return false;
        }
        return MessageBox.Show(this,"将字幕文字发送到你配置的 AI 服务翻译，音频保留在电脑上。是否继续？",
            "翻译点播字幕",MessageBoxButton.YesNo,MessageBoxImage.Question,MessageBoxResult.No)==MessageBoxResult.Yes;
    }

    private async Task<TimedSubtitleTrack> Translate(TimedSubtitleTrack original,RecognitionLanguage language,CancellationToken token)
    {
        var config=new Preferences { BaseUrl=preferences.BaseUrl,Model=preferences.Model,EncryptedKey=preferences.EncryptedKey,
            ThinkingMode="default",ThinkingProtocol=preferences.ThinkingProtocol,Stream=false };
        var translated=new List<TimedSubtitle>(original.Cues.Count);
        foreach(var batch in original.Cues.Chunk(24))
        {
            status.Text=$"正在翻译字幕 · {translated.Count} / {original.Cues.Count}";
            var texts=await ai.TranslatePlaybackCaptions(config,language,batch.Select(cue=>cue.Text).ToArray(),token);
            translated.AddRange(batch.Select((cue,index)=>cue with { Text=texts[index] }));
        }
        return new TimedSubtitleTrack(translated);
    }

    private void SetPreparing(bool active)
    {
        source.IsEnabled=target.IsEnabled=import.IsEnabled=prepare.IsEnabled=!active;
        play.IsEnabled=ready&&!active;
        cancel.Visibility=active?Visibility.Visible:Visibility.Collapsed;
    }

    private static string ReadyMessage(string? file)=>
        file==null?"字幕已就绪，可以播放。":"字幕已就绪 · "+Path.GetFileName(file);
}
