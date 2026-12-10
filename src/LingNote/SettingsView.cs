using System.Windows;
using System.Windows.Controls;
using System.IO;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Shapes;

namespace LingNote;
public sealed class SettingsView : UserControl
{
    private readonly Preferences prefs;
    private readonly TextBox address=new(),model=new(),chunk=new(),asrUrl=new(),asrModel=new(),translateUrl=new(),translateModel=new(),glossaryBox=new(),hfMirrorBox=new(),ghMirrorBox=new();
    private readonly ComboBox thinking=new(),generationMode=new(),thinkingProtocol=new(),timeout=new(),asrProvider=new(),translateMode=new(),interpretOutput=new(),audioInputMode=new(),audioInputDevice=new(),modelMirrorMode=new();
    private readonly PasswordBox key=new() {Padding=new Thickness(10)};
    private readonly PasswordBox asrKey=new() {Padding=new Thickness(10)};
    private readonly PasswordBox translateKey=new() {Padding=new Thickness(10)};
    private readonly CheckBox stream=new() {Margin=new Thickness(0)};
    private readonly CheckBox autoOrganize=new();
    private readonly CheckBox bilingual=new();
    private readonly TextBlock status=new() {FontSize=14,TextWrapping=TextWrapping.Wrap,Margin=new Thickness(0,8,0,0)};
    private IReadOnlyList<(string Id,string Name)> outDevices=[];
    private IReadOnlyList<(string Id,string Name)> inDevices=[("","默认麦克风")];
    public bool CanDetach {get;private set;}
    public string? PendingInstaller {get;private set;}
    public string? PendingInstallerHash {get;private set;}
    public Action<string>? ChangeDataDirectory {get;set;}
    internal Action<int>? CaptionFontSizeChanged {get;set;}
    internal Action? AudioInputChanged {get;set;}

    public SettingsView(Preferences preferences)
    {
        prefs=preferences;
        var progressStyle=new Style(typeof(TextBlock));
        var emptyProgress=new Trigger {Property=TextBlock.TextProperty,Value=""};
        emptyProgress.Setters.Add(new Setter(VisibilityProperty,Visibility.Collapsed));
        progressStyle.Triggers.Add(emptyProgress);

        address.Text=prefs.BaseUrl;
        model.Text=prefs.Model;
        try {key.Password=prefs.GetKey();}catch {status.Text="已保存的密钥无法读取，请重新填写。";}

        generationMode.Items.Add("网课学习 · 按需精编");
        generationMode.Items.Add("网课精编 · 录音后直接精编");
        generationMode.Items.Add("工作会议 · 议题/结论/待办");
        generationMode.Items.Add("学术讲座 · 论点/案例/方法论");
        generationMode.Items.Add("访谈沟通 · Q&A/观点/跟进");
        generationMode.Items.Add("自定义模板");
        generationMode.SelectedIndex=prefs.GenerationMode switch {"direct"=>1,"meeting"=>2,"lecture"=>3,"interview"=>4,"custom"=>5,_=>0};

        foreach(var option in new[]{"自动识别","思考强度（reasoning_effort）","思考开关（enable_thinking）","不发送"})
            thinkingProtocol.Items.Add(option);
        var protocols=new[]{"auto","effort","toggle","disabled"};
        thinkingProtocol.SelectedIndex=Array.IndexOf(protocols,prefs.ThinkingProtocol);
        if(thinkingProtocol.SelectedIndex<0) thinkingProtocol.SelectedIndex=0;

        bool rebuilding=false;
        string pendingMode=prefs.ThinkingMode;
        void UpdateThinking()
        {
            rebuilding=true;
            string protocol;
            try{protocol=NoteService.ResolveThinkingProtocol(address.Text,model.Text,protocols[Math.Clamp(thinkingProtocol.SelectedIndex,0,3)]);}
            catch(ArgumentException){protocol="disabled";}
            var canDisableGemini=model.Text.Trim().StartsWith("gemini-2.5-",StringComparison.OrdinalIgnoreCase)&&!model.Text.Trim().StartsWith("gemini-2.5-pro",StringComparison.OrdinalIgnoreCase);
            var labels=protocol=="toggle"?new[]{"Off","On"}:protocol=="gemini"?(canDisableGemini?new[]{"Off","Low","Medium","High"}:new[]{"Low","Medium","High"}):protocol is "openai" or "effort"?new[]{"Off","Low","Medium","High","XHigh","Max"}:new[]{"Off","Low","High","Max"};
            var choices=protocol=="toggle"?new[]{"none","high"}:protocol=="gemini"?(canDisableGemini?new[]{"none","low","medium","high"}:new[]{"low","medium","high"}):protocol is "openai" or "effort"?new[]{"none","low","medium","high","xhigh","max"}:new[]{"none","low","high","max"};
            thinking.Items.Clear();
            foreach(var option in labels) thinking.Items.Add(option);
            thinking.SelectedIndex=Array.IndexOf(choices,protocol=="toggle"&&pendingMode!="none"?"high":pendingMode);
            if(thinking.SelectedIndex<0) thinking.SelectedIndex=Array.IndexOf(choices,"high");
            thinking.IsEnabled=protocol!="disabled";
            rebuilding=false;
        }
        UpdateThinking();
        thinking.SelectionChanged+=(_,_)=>{if(!rebuilding&&thinking.SelectedItem is string value)pendingMode=value switch{"Off"=>"none","Low"=>"low","Medium"=>"medium","XHigh"=>"xhigh","Max"=>"max",_=>"high"};};
        thinkingProtocol.SelectionChanged+=(_,_)=>UpdateThinking();
        address.TextChanged+=(_,_)=>UpdateThinking();
        model.TextChanged+=(_,_)=>UpdateThinking();

        var buttons=new StackPanel {Orientation=Orientation.Horizontal,HorizontalAlignment=HorizontalAlignment.Right,Margin=new Thickness(0,14,0,0)};
        var save=new Button {Content="保存",Style=(Style)FindResource("Primary"),Width=112,Height=34,Margin=new Thickness(0,0,12,0)};
        var test=new Button {Content="测试连接",Width=112,Height=34,Margin=new Thickness(0,0,12,0)};
        var apiGuide=new Button {Content="云端配置指南",Height=34,Padding=new Thickness(14,6,14,6),Margin=new Thickness(0),Background=new SolidColorBrush(Color.FromRgb(239,246,255)),Foreground=(Brush)FindResource("Accent"),ToolTip="查看阿里云百炼、DeepSeek、Gemini、Deepgram 等云端模型配置方法"};
        apiGuide.Click+=(_,_)=>CloudConfigGuideWindow.Open(Owner??Window.GetWindow(this));
        buttons.Children.Add(save);buttons.Children.Add(test);buttons.Children.Add(apiGuide);
        status.Style=progressStyle;

        stream.IsChecked=prefs.Stream;
        chunk.Text=prefs.ChunkCharacters.ToString();
        var folder=new Button {Content="打开数据文件夹",HorizontalAlignment=HorizontalAlignment.Right,Width=144,Height=34,Margin=new Thickness(0),Padding=new Thickness(12,6,12,6)};
        folder.Click+=(_,_)=>System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(Paths.Root){UseShellExecute=true});

        bool dirty=false;
        address.TextChanged+=(_,_)=>dirty=true;
        model.TextChanged+=(_,_)=>dirty=true;
        key.PasswordChanged+=(_,_)=>dirty=true;
        chunk.TextChanged+=(_,_)=>dirty=true;
        stream.Checked+=(_,_)=>dirty=true;
        stream.Unchecked+=(_,_)=>dirty=true;
        thinking.SelectionChanged+=(_,_)=>{if(!rebuilding)dirty=true;};
        thinkingProtocol.SelectionChanged+=(_,_)=>dirty=true;
        generationMode.SelectionChanged+=(_,_)=>dirty=true;
        var saveTimer=new System.Windows.Threading.DispatcherTimer {Interval=TimeSpan.FromSeconds(3.5)};
        saveTimer.Tick+=(_,_)=>{saveTimer.Stop();status.Text="";};
        void FlashStatus(string msg,bool autoHide=true){saveTimer.Stop();status.Text=msg;if(autoHide&&!string.IsNullOrEmpty(msg))saveTimer.Start();}
        Action? refreshAiBalance=null;
        Action? refreshAsrBalance=null;
        Action? refreshTransBalance=null;
        save.Click+=(_,_)=> { try {Save(); dirty=false; FlashStatus("已保存，下次打开会自动读取。"); refreshAiBalance?.Invoke(); refreshTransBalance?.Invoke();} catch(Exception ex) {FlashStatus(ex.Message,autoHide:false);} };
        test.Click+=async(_,_)=> { try {Save(); dirty=false; test.IsEnabled=false; FlashStatus("正在测试连接…",autoHide:false); var text=await new NoteService().Request(prefs,"只回复：连接成功。","测试",null,CancellationToken.None); FlashStatus("连接成功："+text[..Math.Min(100,text.Length)]); refreshAiBalance?.Invoke();} catch(Exception ex) {FlashStatus(ex.Message,autoHide:false);} finally {test.IsEnabled=true;} };

        var updates=new UpdatePanel((file,hash)=>{Save();dirty=false;PendingInstaller=file;PendingInstallerHash=hash;Close();});
        var shell=new Grid();shell.SetResourceReference(Panel.BackgroundProperty,"Surface");
        shell.ColumnDefinitions.Add(new ColumnDefinition {Width=new GridLength(232)});
        shell.ColumnDefinitions.Add(new ColumnDefinition());
        var nav=new StackPanel {Margin=new Thickness(22,18,12,18)};
        var back=new Button {Content=SettingsIcons.Label("back","返回主界面"),Height=38,FontSize=13,Foreground=(Brush)FindResource("TextSecondary"),Background=new SolidColorBrush(Color.FromRgb(235,238,244)),HorizontalContentAlignment=HorizontalAlignment.Left,Padding=new Thickness(12,8,12,8),Margin=new Thickness(0,0,0,20),ToolTip="返回 LingNote，保留当前笔记"};
        back.Click+=(_,_)=>BackRequested?.Invoke();
        nav.Children.Add(back);
        nav.Children.Add(new TextBlock {Text="设置",FontSize=24,FontWeight=FontWeights.Bold,Margin=new Thickness(10,0,0,12)});
        var search=new TextBox {Height=34,Padding=new Thickness(12,6,12,6),Text="",Style=(Style)FindResource("SettingsInput"),ToolTip="搜索设置",Margin=new Thickness(0),Background=new SolidColorBrush(Color.FromRgb(237,240,246))};
        System.Windows.Automation.AutomationProperties.SetName(search,"搜索设置");
        var searchRow=new Grid {Margin=new Thickness(0,0,0,14)};
        searchRow.Children.Add(search);
        var placeholder=new StackPanel {Orientation=Orientation.Horizontal,Margin=new Thickness(12,0,0,0),IsHitTestVisible=false,VerticalAlignment=VerticalAlignment.Center};
        placeholder.Children.Add(SettingsIcons.Image("search",15));
        placeholder.Children.Add(new TextBlock {Text="搜索设置",Foreground=Brushes.Gray,Margin=new Thickness(7,0,0,0)});
        searchRow.Children.Add(placeholder);
        search.TextChanged+=(_,_)=>placeholder.Visibility=search.Text.Length==0?Visibility.Visible:Visibility.Collapsed;
        nav.Children.Add(searchRow);
        var navBorder=new Border {Child=nav};navBorder.SetResourceReference(Border.BackgroundProperty,"SidebarSurface");
        shell.Children.Add(navBorder);
        var page=new StackPanel {Margin=new Thickness(32,28,32,28),MaxWidth=900};
        var scroll=new ScrollViewer {Content=page,VerticalScrollBarVisibility=ScrollBarVisibility.Auto,HorizontalScrollBarVisibility=ScrollBarVisibility.Disabled};
        Grid.SetColumn(scroll,1);shell.Children.Add(scroll);
        Content=shell;

        // 1. AI 连接
        foreach(var field in new[]{address,model}){field.Style=(Style)FindResource("SettingsInput");field.FontSize=14;field.Height=34;field.Padding=new Thickness(12,5,12,5);}
        key.FontSize=14;key.Height=34;key.Padding=new Thickness(12,5,44,5);
        var keyRow=new Grid();keyRow.Children.Add(key);
        var reveal=new TextBox {Style=(Style)FindResource("SettingsInput"),Height=34,Padding=new Thickness(12,5,44,5),Visibility=Visibility.Collapsed};
        keyRow.Children.Add(reveal);
        var eye=new Button {Content=SettingsIcons.Image("eye",17),Width=34,Height=32,Padding=new Thickness(7),HorizontalAlignment=HorizontalAlignment.Right,Background=Brushes.Transparent,Margin=new Thickness(1),ToolTip="显示或隐藏 API Key"};
        bool showing=false;
        eye.Click+=(_,_)=>{showing=!showing;if(showing)reveal.Text=key.Password;else{key.Password=reveal.Text;reveal.Clear();}key.Visibility=showing?Visibility.Collapsed:Visibility.Visible;reveal.Visibility=showing?Visibility.Visible:Visibility.Collapsed;};
        reveal.TextChanged+=(_,_)=>{if(showing)key.Password=reveal.Text;};
        keyRow.Children.Add(eye);
        var api=new StackPanel();
        var aiBalance=CreateBalanceStrip("AI 整理余额",ct=>CloudBalanceService.QueryAiBalanceAsync(BuildDraftPreferences(),ct));
        refreshAiBalance=aiBalance.Refresh;
        api.Children.Add(FormRow("接口地址",address));
        var modelChoice=new ComboBox {Style=(Style)FindResource("SettingsEditableChoice"),IsEditable=true,Height=34,Padding=new Thickness(10,4,10,4),Background=Brushes.White,BorderBrush=(Brush)FindResource("Line")};
        modelChoice.Items.Add(prefs.Model);
        modelChoice.SetBinding(ComboBox.TextProperty,new System.Windows.Data.Binding("Text") {Source=model,Mode=System.Windows.Data.BindingMode.TwoWay,UpdateSourceTrigger=System.Windows.Data.UpdateSourceTrigger.PropertyChanged});
        api.Children.Add(FormRow("模型",modelChoice));
        api.Children.Add(FormRow("API Key",keyRow));
        api.Children.Add(aiBalance.Container);
        api.Children.Add(buttons);
        api.Children.Add(status);
        var apiCard=Card("接口配置","link",api);

        var advanced=new StackPanel();
        stream.Style=(Style)FindResource("SettingsToggle");
        timeout.Style=(Style)FindResource("SettingsChoice");timeout.Width=110;
        foreach(var seconds in new[]{30,60,120,300,600}) timeout.Items.Add(seconds+" 秒");
        timeout.SelectedIndex=Array.IndexOf(new[]{30,60,120,300,600},prefs.RequestTimeoutSeconds);
        if(timeout.SelectedIndex<0) timeout.SelectedIndex=4;
        timeout.SelectionChanged+=(_,_)=>{dirty=true;};
        advanced.Children.Add(SettingRow("请求超时时间","单次 AI 请求的最长等待时间。",timeout));
        advanced.Children.Add(SettingRow("流式输出（SSE）","以流式方式接收 AI 回复，获得更快的响应体验。",stream));
        var advancedCard=Card("请求与高级选项","sliders",advanced);

        // 2. 常规（新增「录完音后自动 AI 整理」开关；浅灰说明文字全部收进 ? 提示）
        autoOrganize.Style=(Style)FindResource("SettingsToggle");
        autoOrganize.IsChecked=prefs.AutoOrganizeAfterRecording;
        autoOrganize.Click+=(_,_)=>{prefs.AutoOrganizeAfterRecording=autoOrganize.IsChecked==true;prefs.Save();};
        generationMode.Style=thinking.Style=(Style)FindResource("SettingsChoice");
        generationMode.Width=240;thinking.Width=110;
        audioInputMode.Style=audioInputDevice.Style=(Style)FindResource("SettingsChoice");
        audioInputMode.Width=220;audioInputDevice.Width=240;
        foreach(var mode in AudioInputModes.All) audioInputMode.Items.Add(mode.Label);
        int selectedInputMode=Array.FindIndex(AudioInputModes.All,m=>m.Id==AudioInputModes.Normalize(prefs.AudioInputMode));
        audioInputMode.SelectedIndex=selectedInputMode<0?0:selectedInputMode;
        audioInputDevice.Items.Add("默认麦克风");
        audioInputDevice.SelectedIndex=0;
        bool loadingInputDevices=false;
        void RefreshMicDeviceEnabled()=>audioInputDevice.IsEnabled=AudioInputModes.All[Math.Clamp(audioInputMode.SelectedIndex,0,AudioInputModes.All.Length-1)].Id!=AudioInputModes.System;
        RefreshMicDeviceEnabled();
        audioInputMode.SelectionChanged+=(_,_)=>{
            int idx=audioInputMode.SelectedIndex;
            if(idx<0||idx>=AudioInputModes.All.Length) return;
            prefs.AudioInputMode=AudioInputModes.All[idx].Id;
            prefs.Save();
            RefreshMicDeviceEnabled();
            AudioInputChanged?.Invoke();
        };
        audioInputDevice.SelectionChanged+=(_,_)=>{
            if(loadingInputDevices) return;
            int idx=audioInputDevice.SelectedIndex;
            if(idx<0||idx>=inDevices.Count) return;
            prefs.AudioInputDeviceId=inDevices[idx].Id;
            prefs.Save();
            AudioInputChanged?.Invoke();
        };
        var micTestBtn=new Button {Content="试音 5 秒（录音并回放）",Height=34,Padding=new Thickness(14,6,14,6),Margin=new Thickness(0),Background=new SolidColorBrush(Color.FromRgb(239,246,255)),Foreground=(Brush)FindResource("Accent")};
        var micTestStatus=new TextBlock {FontSize=12.5,Foreground=(Brush)FindResource("TextSecondary"),TextWrapping=TextWrapping.Wrap,Margin=new Thickness(0,4,0,8),Style=progressStyle};
        CancellationTokenSource? micTestCts=null;
        micTestBtn.Click+=async(_,_)=>{
            if(micTestCts!=null)
            {
                micTestCts.Cancel();
                return;
            }
            micTestCts=new CancellationTokenSource();
            micTestBtn.Content="停止试音";
            try
            {
                string summary=await AudioRecorder.RunMicSelfTestAsync(prefs.AudioInputDeviceId,
                    msg=>Dispatcher.BeginInvoke(()=>micTestStatus.Text=msg),micTestCts.Token);
                micTestStatus.Text=summary;
            }
            catch(OperationCanceledException) { micTestStatus.Text="已停止试音。"; }
            catch(Exception ex) { micTestStatus.Text="试音失败："+ex.Message; }
            finally
            {
                micTestCts?.Dispose();
                micTestCts=null;
                micTestBtn.Content="试音 5 秒（录音并回放）";
            }
        };
        Closing+=(_,_)=>micTestCts?.Cancel();
        var general=new StackPanel();
        general.Children.Add(SettingRow("录音音源","选择录音与实时字幕采集的声音来源：\n• 系统 + 麦克风：同时录制电脑播放声与外部麦克风（适合网课讨论、会议发言、混合场景）\n• 仅系统声音：只录制电脑内部播放的声音\n• 仅麦克风：只录制外部麦克风声音（适合线下课堂、面对面交流）",audioInputMode));
        general.Children.Add(SettingRow("麦克风设备","选择外部麦克风输入设备；默认跟随 Windows 系统默认麦克风。",audioInputDevice));
        general.Children.Add(SettingRow("麦克风试音与自检","录制 5 秒麦克风人声并自动回放，快速检查音量、底噪与收音清晰度。",micTestBtn));
        general.Children.Add(micTestStatus);
        general.Children.Add(SettingRow("录完音后自动 AI 整理","开启后，结束录音将自动调用 AI 整理笔记；关闭则只保存录音与原始转写，需要时再手动整理。",autoOrganize));
        general.Children.Add(SettingRow("笔记模式","选择新录音的笔记或会议纪要生成方式。",generationMode));
        general.Children.Add(SettingRow("思考模式","设置 AI 整理时的思考强度。",thinking));
        chunk.Style=(Style)FindResource("SettingsInput");chunk.Width=110;chunk.Height=34;chunk.Padding=new Thickness(12,5,12,5);
        general.Children.Add(SettingRow("每段整理字数","长录音分段整理时的单段字数上限，范围 2,000–20,000 字。",chunk));
        var floatingBall=new CheckBox {IsChecked=prefs.ShowFloatingBall,Margin=new Thickness(0),Style=(Style)FindResource("SettingsToggle")};
        floatingBall.Click+=(_,_)=>{prefs.ShowFloatingBall=floatingBall.IsChecked==true;prefs.Save();};
        general.Children.Add(SettingRow("自动显示悬浮球","最小化主窗口或录音中切换其他窗口时自动显示悬浮控制条。",floatingBall));
        var captionSize=new ComboBox {Width=110,Style=(Style)FindResource("SettingsChoice"),
            ItemsSource=Preferences.DesktopCaptionFontSizes,SelectedItem=Preferences.NormalizeDesktopCaptionFontSize(prefs.DesktopCaptionFontSize)};
        System.Windows.Automation.AutomationProperties.SetName(captionSize,"桌面字幕字号");
        captionSize.SelectionChanged+=(_,_)=>{
            if(captionSize.SelectedItem is not int size||size==prefs.DesktopCaptionFontSize) return;
            prefs.DesktopCaptionFontSize=size;
            prefs.Save();
            CaptionFontSizeChanged?.Invoke(size);
        };
        general.Children.Add(SettingRow("桌面字幕字号","调整悬浮字幕条文字大小，默认 16。",captionSize));

        // 3. 语音与字幕（选项精简直观，说明全部收进 ? 悬停提示）
        asrProvider.Style=(Style)FindResource("SettingsChoice");asrProvider.Width=260;
        foreach(var option in StreamingAsrRouter.Providers) asrProvider.Items.Add(option.Label);
        int selectedProvider=Array.FindIndex(StreamingAsrRouter.Providers,p=>string.Equals(p.Id,StreamingAsrRouter.GetProvider(prefs.AsrProvider).Id,StringComparison.OrdinalIgnoreCase));
        asrProvider.SelectedIndex=selectedProvider<0?0:selectedProvider;

        foreach(var field in new[]{asrUrl,asrModel,translateUrl,translateModel}){field.Style=(Style)FindResource("SettingsInput");field.FontSize=14;field.Height=34;field.Padding=new Thickness(12,5,12,5);}
        asrUrl.Text=prefs.AsrBaseUrl;
        asrModel.Text=prefs.AsrModel;
        translateUrl.Text=prefs.CaptionTranslationBaseUrl;
        translateModel.Text=prefs.CaptionTranslationModel;
        translateMode.Style=(Style)FindResource("SettingsChoice");translateMode.Width=220;
        translateMode.Items.Add("自动选择（推荐）");
        translateMode.Items.Add("本地离线翻译（免费）");
        translateMode.Items.Add("云端 AI 翻译");
        translateMode.SelectedIndex=prefs.CaptionTranslationMode switch {"local_nmt"=>1,"cloud_llm"=>2,_=>0};
        try{asrKey.Password=prefs.GetAsrKey();}catch{}
        asrKey.FontSize=14;asrKey.Height=34;asrKey.Padding=new Thickness(12,5,12,5);
        try{translateKey.Password=prefs.GetCaptionTranslationKey();}catch{}
        translateKey.FontSize=14;translateKey.Height=34;translateKey.Padding=new Thickness(12,5,12,5);

        var asrUrlRow=FormRow("识别接口地址",asrUrl,"云端或自托管流式语音识别服务地址。");
        var asrModelRow=FormRow("识别模型",asrModel,"例如 paraformer-realtime-v2、nova-3 或 whisper-1。");
        var asrKeyRow=FormRow("识别 API Key",asrKey,"留空时，百炼或 OpenAI 会自动尝试复用「AI 连接」里的密钥。");
        var translateUrlRow=FormRow("翻译接口地址",translateUrl,"可选：留空则复用「AI 连接」地址；也可填写独立翻译或本地兼容地址。");
        var translateModelRow=FormRow("翻译模型",translateModel,"可选：留空则复用主模型；推荐填写极速小模型（如 qwen-turbo、gemini-2.5-flash-lite），避免拖慢字幕速度。");
        var translateKeyRow=FormRow("翻译 API Key",translateKey,"独立翻译接口的密钥；留空时自动复用「AI 连接」或同平台的「识别 API Key」。");

        var asrBalance=CreateBalanceStrip("语音识别余额",ct=>CloudBalanceService.QueryAsrBalanceAsync(BuildDraftPreferences(),ct));
        var transBalance=CreateBalanceStrip("字幕翻译余额",ct=>CloudBalanceService.QueryTranslationBalanceAsync(BuildDraftPreferences(),ct));
        refreshAsrBalance=asrBalance.Refresh;
        refreshTransBalance=transBalance.Refresh;

        void RefreshAsrFields()
        {
            var chosen=StreamingAsrRouter.Providers[Math.Clamp(asrProvider.SelectedIndex,0,StreamingAsrRouter.Providers.Length-1)];
            bool cloud=chosen.Id!="sherpa_twopass";
            asrUrlRow.Visibility=asrModelRow.Visibility=asrKeyRow.Visibility=asrBalance.Container.Visibility=cloud?Visibility.Visible:Visibility.Collapsed;
            bool showCloudTranslate=translateMode.SelectedIndex!=1;
            translateUrlRow.Visibility=translateModelRow.Visibility=translateKeyRow.Visibility=transBalance.Container.Visibility=showCloudTranslate?Visibility.Visible:Visibility.Collapsed;
        }
        RefreshAsrFields();
        translateMode.SelectionChanged+=(_,_)=>{dirty=true;RefreshAsrFields();if(translateMode.SelectedIndex!=1)refreshTransBalance?.Invoke();};
        asrProvider.SelectionChanged+=(_,_)=>{
            dirty=true;
            var chosen=StreamingAsrRouter.Providers[Math.Clamp(asrProvider.SelectedIndex,0,StreamingAsrRouter.Providers.Length-1)];
            if(chosen.Id!="sherpa_twopass")
            {
                string m=asrModel.Text.Trim();
                bool wrongModel=string.IsNullOrWhiteSpace(m)
                    ||StreamingAsrRouter.Providers.Any(p=>p.DefaultModel==m)
                    ||m.StartsWith("ggml-",StringComparison.OrdinalIgnoreCase)
                    ||m.StartsWith("zipformer",StringComparison.OrdinalIgnoreCase)
                    ||(chosen.Id=="dashscope"&&(m.StartsWith("nova-",StringComparison.OrdinalIgnoreCase)||m.StartsWith("whisper",StringComparison.OrdinalIgnoreCase)))
                    ||(chosen.Id=="deepgram"&&(m.StartsWith("paraformer",StringComparison.OrdinalIgnoreCase)||m.StartsWith("gummy",StringComparison.OrdinalIgnoreCase)||m.StartsWith("whisper",StringComparison.OrdinalIgnoreCase)))
                    ||(chosen.Id=="openai_http"&&(m.StartsWith("paraformer",StringComparison.OrdinalIgnoreCase)||m.StartsWith("gummy",StringComparison.OrdinalIgnoreCase)||m.StartsWith("nova-",StringComparison.OrdinalIgnoreCase)));
                if(wrongModel)
                    asrModel.Text=chosen.DefaultModel;

                string u=asrUrl.Text.Trim();
                bool expectsWs=chosen.Id is "dashscope" or "deepgram";
                bool wrongUrl=string.IsNullOrWhiteSpace(u)
                    ||StreamingAsrRouter.Providers.Any(p=>p.DefaultUrl==u)
                    ||(expectsWs&&!u.StartsWith("ws://",StringComparison.OrdinalIgnoreCase)&&!u.StartsWith("wss://",StringComparison.OrdinalIgnoreCase))
                    ||(!expectsWs&&(u.StartsWith("ws://",StringComparison.OrdinalIgnoreCase)||u.StartsWith("wss://",StringComparison.OrdinalIgnoreCase)));
                if(wrongUrl)
                    asrUrl.Text=chosen.DefaultUrl;
            }
            RefreshAsrFields();
            if(chosen.Id!="sherpa_twopass") refreshAsrBalance?.Invoke();
        };
        asrUrl.TextChanged+=(_,_)=>dirty=true;asrModel.TextChanged+=(_,_)=>dirty=true;
        translateUrl.TextChanged+=(_,_)=>dirty=true;translateModel.TextChanged+=(_,_)=>dirty=true;
        asrKey.PasswordChanged+=(_,_)=>dirty=true;
        translateKey.PasswordChanged+=(_,_)=>dirty=true;

        glossaryBox.Style=(Style)FindResource("SettingsInput");glossaryBox.FontSize=13;glossaryBox.MinHeight=60;glossaryBox.AcceptsReturn=true;glossaryBox.TextWrapping=TextWrapping.Wrap;glossaryBox.Padding=new Thickness(10,6,10,6);
        glossaryBox.Text=prefs.CaptionGlossary;glossaryBox.TextChanged+=(_,_)=>dirty=true;
        bilingual.Style=(Style)FindResource("SettingsToggle");bilingual.IsChecked=prefs.ShowBilingualCaptions;
        bilingual.Click+=(_,_)=>{prefs.ShowBilingualCaptions=bilingual.IsChecked==true;prefs.Save();};

        interpretOutput.Style=(Style)FindResource("SettingsChoice");interpretOutput.Width=220;
        interpretOutput.Items.Add("默认播放设备");
        interpretOutput.SelectedIndex=0;
        interpretOutput.SelectionChanged+=(_,_)=>{
            int idx=interpretOutput.SelectedIndex;
            if(idx>=0&&idx<outDevices.Count){prefs.InterpretOutputDevice=outDevices[idx].Id;dirty=true;}
        };

        // 卡片 3A：实时语音识别（独立配置、独立 Key、独立测试）
        var asrActions=new StackPanel {Orientation=Orientation.Horizontal,HorizontalAlignment=HorizontalAlignment.Right,Margin=new Thickness(0,12,0,0)};
        var asrGuide=new Button {Content="云端配置指南",Margin=new Thickness(0,0,10,0),Background=new SolidColorBrush(Color.FromRgb(239,246,255)),Foreground=(Brush)FindResource("Accent"),ToolTip="查看阿里云百炼、Deepgram、DeepSeek、Gemini 等云端模型详细配置教程"};
        asrGuide.Click+=(_,_)=>CloudConfigGuideWindow.Open(Owner??Window.GetWindow(this));
        var asrTest=new Button {Content="测试识别连接",Margin=new Thickness(0,0,10,0),ToolTip="仅测试当前语音识别引擎的连接与密钥"};
        var asrSave=new Button {Content="保存识别设置",Style=(Style)FindResource("Primary"),Margin=new Thickness(0)};
        asrActions.Children.Add(asrGuide);
        asrActions.Children.Add(asrTest);
        asrActions.Children.Add(asrSave);
        var asrSaveStatus=new TextBlock {FontSize=13,Foreground=(Brush)FindResource("TextSecondary"),TextWrapping=TextWrapping.Wrap,Margin=new Thickness(0,6,0,0),Style=progressStyle};
        var asrStatusTimer=new System.Windows.Threading.DispatcherTimer {Interval=TimeSpan.FromSeconds(3.5)};
        asrStatusTimer.Tick+=(_,_)=>{asrStatusTimer.Stop();asrSaveStatus.Text="";};
        void FlashAsrStatus(string msg,int seconds=4){asrStatusTimer.Stop();asrSaveStatus.Text=msg;if(seconds>0&&!string.IsNullOrEmpty(msg)){asrStatusTimer.Interval=TimeSpan.FromSeconds(seconds);asrStatusTimer.Start();}}
        asrSave.Click+=(_,_)=>{try{Save();dirty=false;FlashAsrStatus("语音识别配置已保存。",3);refreshAsrBalance?.Invoke();}catch(Exception ex){FlashAsrStatus(ex.Message,0);}};
        asrTest.Click+=async(_,_)=>{
            try
            {
                Save();dirty=false;
                asrTest.IsEnabled=false;
                FlashAsrStatus("正在测试语音识别连接…",0);
                string summary=await StreamingAsrRouter.TestAsrConnectionAsync(prefs,CancellationToken.None);
                FlashAsrStatus(summary,5);
                refreshAsrBalance?.Invoke();
            }
            catch(Exception ex)
            {
                FlashAsrStatus("识别连接失败："+ex.Message,0);
            }
            finally { asrTest.IsEnabled=true; }
        };

        var asrBody=new StackPanel();
        asrBody.Children.Add(SettingRow("实时识别引擎","选择语音转文字方式：\n• 阿里云百炼：国内直连低延迟，支持同步双语\n• Deepgram：多语种混说与热词\n• 本地离线识别：完全本机免费运行，无需联网\n• 自定义接口：兼容 Groq / vLLM 等 OpenAI 语音接口",asrProvider));
        asrBody.Children.Add(asrUrlRow);
        asrBody.Children.Add(asrModelRow);
        asrBody.Children.Add(asrKeyRow);
        asrBody.Children.Add(asrBalance.Container);
        asrBody.Children.Add(asrActions);
        asrBody.Children.Add(asrSaveStatus);
        var realtimeAsrCard=Card("实时语音识别","mic",asrBody);

        // 卡片 3B：实时字幕翻译与同传（独立接口、独立 Key、独立测试）
        var transActions=new StackPanel {Orientation=Orientation.Horizontal,HorizontalAlignment=HorizontalAlignment.Right,Margin=new Thickness(0,12,0,0)};
        var transTest=new Button {Content="测试翻译连接",Margin=new Thickness(0,0,10,0),ToolTip="仅测试实时翻译接口与模型是否可用"};
        var transSave=new Button {Content="保存翻译设置",Style=(Style)FindResource("Primary"),Margin=new Thickness(0)};
        transActions.Children.Add(transTest);
        transActions.Children.Add(transSave);
        var transStatus=new TextBlock {FontSize=13,Foreground=(Brush)FindResource("TextSecondary"),TextWrapping=TextWrapping.Wrap,Margin=new Thickness(0,6,0,0),Style=progressStyle};
        var transStatusTimer=new System.Windows.Threading.DispatcherTimer {Interval=TimeSpan.FromSeconds(3.5)};
        transStatusTimer.Tick+=(_,_)=>{transStatusTimer.Stop();transStatus.Text="";};
        void FlashTransStatus(string msg,int seconds=4){transStatusTimer.Stop();transStatus.Text=msg;if(seconds>0&&!string.IsNullOrEmpty(msg)){transStatusTimer.Interval=TimeSpan.FromSeconds(seconds);transStatusTimer.Start();}}
        transSave.Click+=(_,_)=>{try{Save();dirty=false;FlashTransStatus("实时翻译配置已保存。",3);refreshTransBalance?.Invoke();}catch(Exception ex){FlashTransStatus(ex.Message,0);}};
        transTest.Click+=async(_,_)=>{
            try
            {
                Save();dirty=false;
                transTest.IsEnabled=false;
                FlashTransStatus("正在测试实时翻译连接…",0);
                string summary=await StreamingAsrRouter.TestTranslationConnectionAsync(prefs,CancellationToken.None);
                FlashTransStatus(summary,5);
                refreshTransBalance?.Invoke();
            }
            catch(Exception ex)
            {
                FlashTransStatus("翻译连接失败："+ex.Message,0);
            }
            finally { transTest.IsEnabled=true; }
        };

        var transBody=new StackPanel();
        transBody.Children.Add(SettingRow("实时翻译方式","选择跨语言字幕翻译来源：\n• 自动选择：若已配置云端 AI，则「本地 30ms 秒出草稿 + 云端高准精翻定稿」双轨运行；未配云端则走本地离线\n• 本地离线翻译：纯 CPU 本机极速翻译，免费无需联网\n• 云端 AI 翻译：全程调用下方配置或「AI 连接」中的大模型",translateMode));
        transBody.Children.Add(translateUrlRow);
        transBody.Children.Add(translateModelRow);
        transBody.Children.Add(translateKeyRow);
        transBody.Children.Add(transBalance.Container);
        transBody.Children.Add(SettingRow("双语悬浮字幕","翻译开启时，在桌面字幕条中同时显示原文与译文。",bilingual));
        transBody.Children.Add(SettingRow("同传输出设备","可选择 VB-Cable 等虚拟麦克风，将同传合成语音送入在线会议。",interpretOutput));

        var glossaryHeader=new StackPanel {Orientation=Orientation.Horizontal,Margin=new Thickness(0,14,0,6),VerticalAlignment=VerticalAlignment.Center};
        glossaryHeader.Children.Add(new TextBlock {Text="专业术语表",FontSize=14,FontWeight=FontWeights.Medium,VerticalAlignment=VerticalAlignment.Center});
        glossaryHeader.Children.Add(SettingsIcons.HelpBadge("输入课程或会议专有名词（逗号或换行分隔），将同时用于语音热词识别、实时翻译与会议纪要。"));
        transBody.Children.Add(glossaryHeader);
        transBody.Children.Add(glossaryBox);
        transBody.Children.Add(transActions);
        transBody.Children.Add(transStatus);
        var realtimeTranslateCard=Card("实时字幕翻译与同传","sliders",transBody);

        // 本地离线模型卡片（支持一键直接下载 + 国内镜像源配置 + 手动导入）
        var asrDot=new Ellipse {Width=8,Height=8,Fill=new SolidColorBrush(Color.FromRgb(148,163,184)),VerticalAlignment=VerticalAlignment.Center,Margin=new Thickness(0,0,7,0)};
        var asrStateText=new TextBlock {Text="正在检测…",FontSize=13,Foreground=(Brush)FindResource("TextSecondary"),VerticalAlignment=VerticalAlignment.Center};
        var transDot=new Ellipse {Width=8,Height=8,Fill=new SolidColorBrush(Color.FromRgb(148,163,184)),VerticalAlignment=VerticalAlignment.Center,Margin=new Thickness(0,0,7,0)};
        var transStateText=new TextBlock {Text="正在检测…",FontSize=13,Foreground=(Brush)FindResource("TextSecondary"),VerticalAlignment=VerticalAlignment.Center};
        var sherpaMsg=new TextBlock {FontSize=13,Foreground=(Brush)FindResource("TextSecondary"),TextWrapping=TextWrapping.Wrap,Margin=new Thickness(0,10,0,0),Style=progressStyle};

        var downloadAsrBtn=new Button {Content="直接下载",Style=(Style)FindResource("Primary"),Margin=new Thickness(0,0,8,0),ToolTip="自动下载并配置离线语音识别套件（实时识别 + 句末校对 + 自动断句）"};
        var importPass1=new Button {Content="导入实时模型",Margin=new Thickness(0,0,8,0),ToolTip="导入离线流式语音识别模型目录（用于边听边出字）"};
        var importPass2=new Button {Content="导入校对模型",Margin=new Thickness(0,0,8,0),ToolTip="导入句末高精度校对模型目录（补全标点与纠错）"};
        var importVad=new Button {Content="导入断句模型",Margin=new Thickness(0),ToolTip="导入静音断句模型（silero_vad.onnx）"};
        var downloadTransBtn=new Button {Content="直接下载",Style=(Style)FindResource("Primary"),Margin=new Thickness(0,0,8,0),ToolTip="自动下载并配置离线英↔中翻译模型（Bergamot INT8，每语对约 36 MB）"};
        var importBergamot=new Button {Content="导入翻译语对",Margin=new Thickness(0,0,8,0),ToolTip="导入离线翻译语对目录（如 en-zh、zh-en）"};
        var openSherpaDir=new Button {Content="打开模型目录",Margin=new Thickness(0),ToolTip="在资源管理器中查看已安装的本地模型文件"};

        var modelDownloadBar=new ProgressBar {Height=6,Minimum=0,Maximum=100,Value=0,Visibility=Visibility.Collapsed,Margin=new Thickness(0,10,0,0),Foreground=(Brush)FindResource("Accent"),Background=new SolidColorBrush(Color.FromRgb(226,232,240)),BorderThickness=new Thickness(0)};
        var cancelModelDownloadBtn=new Button {Content="取消下载",Visibility=Visibility.Collapsed,Margin=new Thickness(10,0,0,0),Height=30,Padding=new Thickness(12,4,12,4)};
        var modelProgressRow=new DockPanel {Margin=new Thickness(0,6,0,0),Visibility=Visibility.Collapsed};
        DockPanel.SetDock(cancelModelDownloadBtn,Dock.Right);
        modelProgressRow.Children.Add(cancelModelDownloadBtn);
        modelProgressRow.Children.Add(modelDownloadBar);

        CancellationTokenSource? modelDownloadCts=null;
        bool IsModelDownloading()=>modelDownloadCts!=null;

        void SetModelButtonsEnabled(bool enabled)
        {
            downloadAsrBtn.IsEnabled=enabled;
            downloadTransBtn.IsEnabled=enabled;
            importPass1.IsEnabled=enabled;
            importPass2.IsEnabled=enabled;
            importVad.IsEnabled=enabled;
            importBergamot.IsEnabled=enabled;
        }

        void RefreshOfflineStatuses()
        {
            bool hasStream=SherpaOnnxModels.StreamingAvailable;
            bool hasSense=SherpaOnnxModels.SenseVoiceAvailable;
            bool hasVad=SherpaOnnxModels.SileroVadAvailable;
            if(hasStream&&hasSense)
            {
                asrDot.Fill=new SolidColorBrush(Color.FromRgb(34,197,94));
                asrStateText.Text=hasVad?"已就绪（实时识别 · 句末校对 · 自动断句）":"已就绪（实时识别 · 句末校对）";
                downloadAsrBtn.Content=hasVad?"重新下载":"补全断句";
            }
            else if(hasStream||hasSense)
            {
                asrDot.Fill=new SolidColorBrush(Color.FromRgb(245,158,11));
                asrStateText.Text=hasStream?"已安装实时识别（可选补装句末校对）":"已安装句末校对（建议补装实时识别）";
                downloadAsrBtn.Content="补全下载";
            }
            else
            {
                asrDot.Fill=new SolidColorBrush(Color.FromRgb(148,163,184));
                asrStateText.Text="未安装";
                downloadAsrBtn.Content="直接下载";
            }

            var pairs=LocalTranslationModels.InstalledPairs();
            bool hasEnZh=pairs.Any(p=>p.PairCode.Equals("en-zh",StringComparison.OrdinalIgnoreCase));
            bool hasZhEn=pairs.Any(p=>p.PairCode.Equals("zh-en",StringComparison.OrdinalIgnoreCase));
            if(pairs.Count>0)
            {
                transDot.Fill=new SolidColorBrush(Color.FromRgb(34,197,94));
                var labels=pairs.Select(p=>p.PairCode switch{"en-zh"=>"英→中","zh-en"=>"中→英",_=>p.PairCode});
                transStateText.Text=$"已就绪（{string.Join("、",labels)}）";
                downloadTransBtn.Content=hasEnZh&&hasZhEn?"重新下载":"补全下载";
            }
            else
            {
                transDot.Fill=new SolidColorBrush(Color.FromRgb(148,163,184));
                transStateText.Text="未安装";
                downloadTransBtn.Content="直接下载";
            }
        }

        modelMirrorMode.Style=(Style)FindResource("SettingsChoice");modelMirrorMode.Width=240;
        modelMirrorMode.Items.Add("国内镜像加速（推荐）");
        modelMirrorMode.Items.Add("官方源直连（HF / GitHub）");
        modelMirrorMode.Items.Add("自定义镜像源");
        modelMirrorMode.SelectedIndex=DownloadMirrorModes.Normalize(prefs.DownloadMirrorMode) switch
        {
            DownloadMirrorModes.Official => 1,
            DownloadMirrorModes.Custom => 2,
            _ => 0
        };
        foreach(var field in new[]{hfMirrorBox,ghMirrorBox}){field.Style=(Style)FindResource("SettingsInput");field.FontSize=13;field.Height=34;field.Padding=new Thickness(10,5,10,5);}
        hfMirrorBox.Text=string.IsNullOrWhiteSpace(prefs.HuggingFaceMirrorUrl)?DownloadMirrorResolver.DefaultHuggingFaceMirror:prefs.HuggingFaceMirrorUrl;
        ghMirrorBox.Text=string.IsNullOrWhiteSpace(prefs.GitHubMirrorPrefix)?DownloadMirrorResolver.DefaultGitHubMirrorPrefix:prefs.GitHubMirrorPrefix;
        var hfMirrorRow=FormRow("HF 镜像地址",hfMirrorBox,"用于下载语音识别模型，默认 https://hf-mirror.com");
        var ghMirrorRow=FormRow("GitHub 加速前缀",ghMirrorBox,"用于下载离线翻译与断句模型，默认 https://gh-proxy.com/");
        void RefreshMirrorFields()
        {
            bool custom=modelMirrorMode.SelectedIndex==2;
            hfMirrorRow.Visibility=ghMirrorRow.Visibility=custom?Visibility.Visible:Visibility.Collapsed;
        }
        void PersistMirrorSettings()
        {
            prefs.DownloadMirrorMode=modelMirrorMode.SelectedIndex switch {1=>DownloadMirrorModes.Official,2=>DownloadMirrorModes.Custom,_=>DownloadMirrorModes.ChinaMirror};
            prefs.HuggingFaceMirrorUrl=DownloadMirrorResolver.NormalizeBaseUrl(hfMirrorBox.Text,DownloadMirrorResolver.DefaultHuggingFaceMirror);
            prefs.GitHubMirrorPrefix=DownloadMirrorResolver.NormalizePrefix(ghMirrorBox.Text,DownloadMirrorResolver.DefaultGitHubMirrorPrefix);
            prefs.Save();
        }
        RefreshMirrorFields();
        modelMirrorMode.SelectionChanged+=(_,_)=>{RefreshMirrorFields();PersistMirrorSettings();};
        hfMirrorBox.LostFocus+=(_,_)=>{PersistMirrorSettings();hfMirrorBox.Text=prefs.HuggingFaceMirrorUrl;};
        ghMirrorBox.LostFocus+=(_,_)=>{PersistMirrorSettings();ghMirrorBox.Text=prefs.GitHubMirrorPrefix;};

        async Task RunModelDownloadAsync(Func<IProgress<OfflineModelProgress>,CancellationToken,Task> worker)
        {
            if(IsModelDownloading()) return;
            PersistMirrorSettings();
            modelDownloadCts=new CancellationTokenSource();
            SetModelButtonsEnabled(false);
            modelDownloadBar.Value=0;
            modelDownloadBar.Visibility=Visibility.Visible;
            cancelModelDownloadBtn.Visibility=Visibility.Visible;
            modelProgressRow.Visibility=Visibility.Visible;
            var progress=new Progress<OfflineModelProgress>(p=>{
                modelDownloadBar.Value=Math.Clamp(p.Percent,0,100);
                sherpaMsg.Text=p.Message;
            });
            try
            {
                await worker(progress,modelDownloadCts.Token);
                RefreshOfflineStatuses();
            }
            catch(OperationCanceledException)
            {
                sherpaMsg.Text="模型下载已取消，可随时重试。";
            }
            catch(Exception ex)
            {
                sherpaMsg.Text="模型下载失败："+ex.Message;
            }
            finally
            {
                modelDownloadCts?.Dispose();
                modelDownloadCts=null;
                SetModelButtonsEnabled(true);
                modelDownloadBar.Visibility=Visibility.Collapsed;
                cancelModelDownloadBtn.Visibility=Visibility.Collapsed;
                modelProgressRow.Visibility=Visibility.Collapsed;
            }
        }

        cancelModelDownloadBtn.Click+=(_,_)=>modelDownloadCts?.Cancel();
        downloadAsrBtn.Click+=async(_,_)=>{
            bool allInstalled=SherpaOnnxModels.StreamingAvailable&&SherpaOnnxModels.SenseVoiceAvailable&&SherpaOnnxModels.SileroVadAvailable;
            if(allInstalled&&MessageBox.Show(Owner??Window.GetWindow(this),"离线语音识别模型（实时识别、句末校对、自动断句）已全部就绪，是否重新下载并覆盖？","重新下载离线语音模型",MessageBoxButton.YesNo,MessageBoxImage.Question)!=MessageBoxResult.Yes)
                return;
            await RunModelDownloadAsync((p,ct)=>OfflineModelDownloader.DownloadAsrModelsAsync(prefs,allInstalled,p,ct));
        };
        downloadTransBtn.Click+=async(_,_)=>{
            var pairs=LocalTranslationModels.InstalledPairs();
            bool bothInstalled=pairs.Any(p=>p.PairCode.Equals("en-zh",StringComparison.OrdinalIgnoreCase))&&pairs.Any(p=>p.PairCode.Equals("zh-en",StringComparison.OrdinalIgnoreCase));
            if(bothInstalled&&MessageBox.Show(Owner??Window.GetWindow(this),"离线字幕翻译模型（英→中、中→英）已全部就绪，是否重新下载并覆盖？","重新下载离线翻译模型",MessageBoxButton.YesNo,MessageBoxImage.Question)!=MessageBoxResult.Yes)
                return;
            await RunModelDownloadAsync((p,ct)=>OfflineModelDownloader.DownloadTranslationModelsAsync(prefs,bothInstalled,p,ct));
        };

        void ImportSherpa(bool senseVoice)
        {
            var picker=new Microsoft.Win32.OpenFolderDialog {Title=senseVoice?"选择句末校对模型目录（SenseVoice）":"选择实时识别模型目录（Zipformer）"};
            if(picker.ShowDialog(Owner??Window.GetWindow(this))!=true) return;
            try
            {
                SherpaOnnxModels.ImportFolder(picker.FolderName,senseVoice);
                RefreshOfflineStatuses();
                sherpaMsg.Text=senseVoice?"离线句末校对模型已导入就绪。":"离线实时识别模型已导入就绪。";
            }
            catch(Exception ex){sherpaMsg.Text="导入失败："+ex.Message;}
        }
        importVad.Click+=(_,_)=>{
            var picker=new Microsoft.Win32.OpenFileDialog {Title="选择语音断句模型（silero_vad.onnx）",Filter="ONNX 模型|*.onnx"};
            if(picker.ShowDialog(Owner??Window.GetWindow(this))!=true) return;
            try { SherpaOnnxModels.ImportSileroVadFile(picker.FileName); RefreshOfflineStatuses(); sherpaMsg.Text="语音断句模型已导入就绪。"; }
            catch(Exception ex){sherpaMsg.Text="导入失败："+ex.Message;}
        };
        importPass1.Click+=(_,_)=>ImportSherpa(false);
        importPass2.Click+=(_,_)=>ImportSherpa(true);
        importBergamot.Click+=(_,_)=>{
            var picker=new Microsoft.Win32.OpenFolderDialog {Title="选择离线翻译语对目录（目录名如 en-zh、zh-en）"};
            if(picker.ShowDialog(Owner??Window.GetWindow(this))!=true) return;
            try { LocalTranslationModels.ImportPair(picker.FolderName); RefreshOfflineStatuses(); sherpaMsg.Text="离线翻译语对已导入就绪。"; }
            catch(Exception ex){sherpaMsg.Text="导入失败："+ex.Message;}
        };
        openSherpaDir.Click+=(_,_)=>{Directory.CreateDirectory(Paths.Models);System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(Paths.Models){UseShellExecute=true});};

        var asrStatusLine=new StackPanel {Orientation=Orientation.Horizontal};asrStatusLine.Children.Add(asrDot);asrStatusLine.Children.Add(asrStateText);
        var asrButtons=new WrapPanel {HorizontalAlignment=HorizontalAlignment.Right};asrButtons.Children.Add(downloadAsrBtn);asrButtons.Children.Add(importPass1);asrButtons.Children.Add(importPass2);asrButtons.Children.Add(importVad);
        var transStatusLine=new StackPanel {Orientation=Orientation.Horizontal};transStatusLine.Children.Add(transDot);transStatusLine.Children.Add(transStateText);
        var transButtons=new WrapPanel {HorizontalAlignment=HorizontalAlignment.Right};transButtons.Children.Add(downloadTransBtn);transButtons.Children.Add(importBergamot);transButtons.Children.Add(openSherpaDir);

        var sherpaBody=new StackPanel();
        sherpaBody.Children.Add(SettingRow("模型下载源","国内网络建议使用「国内镜像加速」（hf-mirror + GitHub 加速），无需代理即可直接下载离线模型；下载失败时会自动回退官方源。",modelMirrorMode));
        sherpaBody.Children.Add(hfMirrorRow);
        sherpaBody.Children.Add(ghMirrorRow);
        sherpaBody.Children.Add(StatusRow("离线语音识别","用于完全离线、免费地将声音转为实时字幕与文字。",asrStatusLine,asrButtons));
        sherpaBody.Children.Add(StatusRow("离线字幕翻译","用于完全离线、零显存地实现英中互译实时字幕。",transStatusLine,transButtons,showDivider:false));
        sherpaBody.Children.Add(modelProgressRow);
        sherpaBody.Children.Add(sherpaMsg);
        var sherpaModelCard=Card("本地离线模型","cpu",sherpaBody,"所有离线模型均在本机 CPU 运行，不占用显存、无需联网，隐私数据不上传云端。");

        // 4. 存储与数据
        var storage=new StackPanel();
        var dataLocation=new TextBlock {Text=Paths.Root,TextWrapping=TextWrapping.Wrap,FontSize=13,Foreground=(Brush)FindResource("TextSecondary")};
        var changeData=new Button {Content="更改文件夹",Width=112,Margin=new Thickness(8,0,0,0)};
        var storageStatus=new TextBlock {TextWrapping=TextWrapping.Wrap,FontSize=13,Foreground=(Brush)FindResource("TextSecondary"),Margin=new Thickness(0,10,0,0),Visibility=Visibility.Collapsed};
        changeData.Click+=(_,_)=>{try{var picker=new Microsoft.Win32.OpenFolderDialog {Title="选择录音与笔记文件夹（空文件夹，将复制现有数据）",InitialDirectory=Paths.Root};if(picker.ShowDialog(Owner??Window.GetWindow(this))!=true)return;Save();dirty=false;if(ChangeDataDirectory==null)throw new IOException("请从主界面打开设置后更改数据文件夹。");ChangeDataDirectory(picker.FolderName);dataLocation.Text=Paths.Root;storageStatus.Text="保存位置已更改，原文件夹中的数据已保留。";}catch(Exception ex){storageStatus.Text="更改失败："+ex.Message;}storageStatus.Visibility=Visibility.Visible;};
        var dataActions=new WrapPanel();dataActions.Children.Add(folder);dataActions.Children.Add(changeData);
        storage.Children.Add(StatusRow("录音与笔记","所有录音音频、原始转写与笔记数据库的本地保存路径。",dataLocation,dataActions));
        storage.Children.Add(storageStatus);

        var location=new TextBlock {Text=string.IsNullOrWhiteSpace(prefs.ScreenshotDirectory)?CaptureService.DefaultDirectory:prefs.ScreenshotDirectory,TextWrapping=TextWrapping.Wrap,FontSize=13,Foreground=(Brush)FindResource("TextSecondary")};
        var choose=new Button {Content="更改文件夹",Width=112,Height=34,Padding=new Thickness(12,6,12,6),Margin=new Thickness(0)};
        choose.Click+=(_,_)=>{var dialog=new Microsoft.Win32.OpenFolderDialog {Title="选择默认截屏保存文件夹"};if(dialog.ShowDialog(Owner??Window.GetWindow(this))==true){prefs.ScreenshotDirectory=dialog.FolderName;prefs.Save();location.Text=prefs.ScreenshotDirectory;}};
        var reset=new Button {Content="恢复默认",Width=112,Height=34,Padding=new Thickness(12,6,12,6),Margin=new Thickness(8,0,0,0)};
        reset.Click+=(_,_)=>{prefs.ScreenshotDirectory="";prefs.Save();location.Text=CaptureService.DefaultDirectory;};
        var openScreenshots=new Button {Content="打开文件夹",Width=112,Margin=new Thickness(0,0,8,0)};
        openScreenshots.Click+=(_,_)=>{try{CaptureService.OpenDirectory(CaptureService.DirectoryFor(prefs,""));}catch(Exception ex){storageStatus.Text="无法打开截屏文件夹："+ex.Message;storageStatus.Visibility=Visibility.Visible;}};
        var directoryActions=new WrapPanel();directoryActions.Children.Add(openScreenshots);directoryActions.Children.Add(choose);directoryActions.Children.Add(reset);
        storage.Children.Add(StatusRow("截屏保存位置","默认截屏保存目录；若主题单独指定文件夹，将优先保存到主题文件夹。",location,directoryActions,showDivider:false));

        // 5. 快捷键
        var shortcuts=new StackPanel();
        shortcuts.Children.Add(SettingRow("截取窗口","保存前台窗口的完整画面。",KeyCaps("Ctrl","Shift","1")));
        shortcuts.Children.Add(SettingRow("截取区域","拖动选择需要保存的屏幕范围。",KeyCaps("Ctrl","Shift","2")));
        shortcuts.Children.Add(SettingRow("取消截屏","退出区域选择并返回原界面。",KeyCaps("Esc")));

        // 6. 外观
        Action? refreshNavigation=null;
        var appearance=new StackPanel();
        appearance.Children.Add(SettingRow("界面模式","浅色界面 · 配色选择后立即生效并自动保存。",LightPreview()));
        var accentOptions=new (string Name,string Hex)[]{("蓝色","#1263F1"),("石墨","#334155"),("靛蓝","#4338CA"),("紫色","#6D28D9"),("兰紫","#7E22CE"),("玫红","#BE185D"),("红色","#BE123C"),("橙色","#C2410C"),("琥珀","#A16207"),("绿色","#15803D"),("青绿","#047857"),("湖蓝","#0E7490")};
        var backgroundOptions=new (string Name,string Hex)[]{("纯白","#FFFFFF"),("雾灰","#F5F6F8"),("暖米","#F8F5EF"),("浅绿","#F1F6F3"),("浅蓝","#F0F5FA"),("浅紫","#F7F2F8")};
        void ApplyAppearance(){prefs.Save();AppTheme.Apply(prefs);RefreshColorChoices(appearance);refreshNavigation?.Invoke();}
        appearance.Children.Add(ColorChoices("强调色","用于主按钮、开关和选中项。",accentOptions,()=>prefs.ThemeAccent,color=>{prefs.ThemeAccent=color;ApplyAppearance();}));
        appearance.Children.Add(ColorChoices("页面底色","卡片保持白色，阅读区域更清晰。",backgroundOptions,()=>prefs.ThemeBackground,color=>{prefs.ThemeBackground=color;ApplyAppearance();}));
        var restoreTheme=new Button {Content="恢复默认配色",HorizontalAlignment=HorizontalAlignment.Right,MinWidth=132,Margin=new Thickness(0,14,0,0)};
        restoreTheme.Click+=(_,_)=>{prefs.ThemeAccent="#1263F1";prefs.ThemeBackground="#FFFFFF";ApplyAppearance();RefreshColorChoices(appearance);};
        appearance.Children.Add(restoreTheme);

        // 7. 关于与更新（无重复标题）
        var about=new StackPanel();
        var brand=new StackPanel {Orientation=Orientation.Horizontal,Margin=new Thickness(0,4,0,18)};
        brand.Children.Add(new Image {Source=new BitmapImage(new Uri("pack://application:,,,/LingNote;component/Assets/app-logo.png")),Width=48,Height=48,Margin=new Thickness(0,0,14,0)});
        var brandText=new StackPanel {VerticalAlignment=VerticalAlignment.Center};
        brandText.Children.Add(new TextBlock {Text="LingNote",FontSize=25,FontWeight=FontWeights.SemiBold});
        brandText.Children.Add(new TextBlock {Text="实时双语字幕、同声传译与 AI 知识/会议笔记",FontSize=13,Foreground=(Brush)FindResource("TextSecondary"),Margin=new Thickness(0,4,0,0)});
        brand.Children.Add(brandText);
        about.Children.Add(brand);
        about.Children.Add(SettingRow("当前版本","已安装的 LingNote 版本号。",KeyCaps(UpdateService.DisplayVersion)));
        var updateCard=Card("应用更新","restore",updates);

        var cards=new Dictionary<string,List<Border>> {
            ["常规"]=[Card("录音与笔记","settings",general)],
            ["AI 连接"]=[apiCard,advancedCard],
            ["语音与字幕"]=[realtimeAsrCard,realtimeTranslateCard,sherpaModelCard],
            ["存储与数据"]=[Card("保存位置","database",storage)],
            ["快捷键"]=[Card("键盘快捷键","keyboard",shortcuts)],
            ["外观"]=[Card("视觉风格","palette",appearance)],
            ["关于与更新"]=[Card("","info",about),updateCard]
        };
        var icons=new[]{"settings","link","mic","database","keyboard","palette","info"};
        var navButtons=new List<Button>();
        string current="常规";
        void ShowPage(string category)
        {
            current=category;
            page.Children.Clear();
            foreach(var card in cards[category])
            {
                if(card.Parent is Panel parent) parent.Children.Remove(card);
                page.Children.Add(card);
            }
            foreach(var button in navButtons)
            {
                bool selected=(string)button.Tag==category;
                button.Background=selected?(Brush)FindResource("AccentSelection"):Brushes.Transparent;
                button.Foreground=selected?(Brush)FindResource("Accent"):Brushes.Black;
                var content=(StackPanel)button.Content;
                ((Border)content.Children[0]).Background=selected?(Brush)FindResource("Accent"):Brushes.Transparent;
                var image=(Image)content.Children[1];
                image.Source=SettingsIcons.Image(icons[navButtons.IndexOf(button)],18,false,selected?(Brush)FindResource("Accent"):null).Source;
            }
            scroll.ScrollToTop();
        }
        int iconIndex=0;
        foreach(var category in cards.Keys)
        {
            var button=new Button {Tag=category,Content=SettingsIcons.Label(icons[iconIndex++],category),Height=38,HorizontalContentAlignment=HorizontalAlignment.Left,Padding=new Thickness(12,7,8,7),Margin=new Thickness(0,2,0,2),Background=Brushes.Transparent};
            var navContent=(StackPanel)button.Content;
            navContent.Children.Insert(0,new Border {Width=3,Height=24,CornerRadius=new CornerRadius(2),Margin=new Thickness(-12,-2,10,-2)});
            button.Click+=(_,_)=>ShowPage(category);
            button.MouseEnter+=(_,_)=>{if(current!=category)button.Background=new SolidColorBrush(Color.FromRgb(238,242,249));};
            button.MouseLeave+=(_,_)=>{if(current!=category)button.Background=Brushes.Transparent;};
            nav.Children.Add(button);
            navButtons.Add(button);
        }
        search.TextChanged+=(_,_)=>{
            var query=search.Text.Trim();
            foreach(var button in navButtons)
            {
                var category=(string)button.Tag;
                var keywords=category switch {
                    "AI 连接"=>"接口 地址 模型 API Key 密钥 余额 费用 超时 流式 SSE 帮助 文档 云端 指南",
                    "语音与字幕"=>"实时 字幕 Deepgram 百炼 本地 离线 模型 下载 镜像 加速 余额 费用 翻译 术语 热词 双语 同传 VB-Cable 帮助 文档 云端 指南",
                    "常规"=>"自动 整理 笔记 模式 会议 纪要 思考 字数 桌面字幕字号 字体 悬浮球 录音 音源 麦克风 话筒 输入 设备 试音 自检",
                    "存储与数据"=>"截屏 截图 文件夹 路径 download",
                    "关于与更新"=>"版本 更新 检查 镜像 加速",
                    _=>category
                };
                button.Visibility=(category+keywords).Contains(query,StringComparison.OrdinalIgnoreCase)?Visibility.Visible:Visibility.Collapsed;
            }
            var first=navButtons.FirstOrDefault(b=>b.Visibility==Visibility.Visible);
            if(first!=null) ShowPage((string)first.Tag);
            else {page.Children.Clear();page.Children.Add(new TextBlock {Text="没有找到相关设置",FontSize=22});}
        };
        refreshNavigation=()=>ShowPage(current);
        ShowPage("常规");

        // Async-load audio devices & offline model disk checks after render so Settings opens instantaneously
        Loaded+=(_,_)=>{
            _ = Task.Run(()=>{
                var devices=SimultaneousInterpreter.ListOutputDevices();
                var mics=AudioRecorder.ListInputDevices();
                Dispatcher.BeginInvoke(()=>{
                    outDevices=devices;
                    interpretOutput.Items.Clear();
                    foreach(var dev in outDevices) interpretOutput.Items.Add(dev.Name);
                    int devIdx=outDevices.ToList().FindIndex(d=>d.Id==prefs.InterpretOutputDevice);
                    interpretOutput.SelectedIndex=devIdx<0?0:devIdx;

                    loadingInputDevices=true;
                    inDevices=mics;
                    audioInputDevice.Items.Clear();
                    foreach(var mic in inDevices) audioInputDevice.Items.Add(mic.Name);
                    int micIdx=inDevices.ToList().FindIndex(d=>d.Id==prefs.AudioInputDeviceId);
                    audioInputDevice.SelectedIndex=micIdx<0?0:micIdx;
                    loadingInputDevices=false;
                    RefreshMicDeviceEnabled();

                    RefreshOfflineStatuses();
                    refreshAiBalance?.Invoke();
                    if(StreamingAsrRouter.Providers[Math.Clamp(asrProvider.SelectedIndex,0,StreamingAsrRouter.Providers.Length-1)].Id!="sherpa_twopass")
                        refreshAsrBalance?.Invoke();
                    if(translateMode.SelectedIndex!=1)
                        refreshTransBalance?.Invoke();
                },System.Windows.Threading.DispatcherPriority.Background);
            });
        };

        Closing+=(_,e)=> {
            if(updates.IsDownloading){updates.Cancel();e.Cancel=true;status.Text="正在取消更新下载，请稍后关闭。";return;}
            if(IsModelDownloading()){modelDownloadCts?.Cancel();e.Cancel=true;sherpaMsg.Text="正在取消模型下载，请稍后关闭。";return;}
            if(dirty) {try {Save();dirty=false;}catch(Exception ex){e.Cancel=true;status.Text=ex.Message;}}
            CanDetach=!e.Cancel;
        };
    }

    public Window? Owner {get;set;}
    public event Action? BackRequested;
    private event EventHandler<System.ComponentModel.CancelEventArgs>? Closing;
    public event EventHandler? Closed;
    private bool detached;
    public void Close()
    {
        if(detached)return;
        var args=new System.ComponentModel.CancelEventArgs();Closing?.Invoke(this,args);CanDetach=!args.Cancel;
        if(CanDetach){detached=true;Closed?.Invoke(this,EventArgs.Empty);}
    }

    private Border Card(string title,string icon,UIElement body,string? helpTip=null)
    {
        NormalizeActionButtons(body);
        var panel=new StackPanel();
        if(title.Length>0)
        {
            var heading=new StackPanel {Orientation=Orientation.Horizontal,Margin=new Thickness(0,0,0,12),VerticalAlignment=VerticalAlignment.Center};
            heading.Children.Add(SettingsIcons.Image(icon,20));
            heading.Children.Add(new TextBlock {Text=title,FontSize=17,FontWeight=FontWeights.SemiBold,Margin=new Thickness(10,0,0,0),VerticalAlignment=VerticalAlignment.Center});
            if(!string.IsNullOrWhiteSpace(helpTip))
                heading.Children.Add(SettingsIcons.HelpBadge(helpTip));
            panel.Children.Add(heading);
        }
        panel.Children.Add(body);
        return new Border {Background=Brushes.White,CornerRadius=new CornerRadius(14),BorderBrush=(Brush)FindResource("Line"),BorderThickness=new Thickness(1),Padding=new Thickness(20,18,20,18),Margin=new Thickness(0,0,0,16),Child=panel};
    }

    private static Grid FormRow(string title,FrameworkElement field,string? helpTip=null)
    {
        var row=new Grid {Margin=new Thickness(0,5,0,7)};
        row.ColumnDefinitions.Add(new ColumnDefinition {Width=new GridLength(136)});
        row.ColumnDefinitions.Add(new ColumnDefinition());
        var titlePanel=new StackPanel {Orientation=Orientation.Horizontal,VerticalAlignment=VerticalAlignment.Center};
        titlePanel.Children.Add(new TextBlock {Text=title,VerticalAlignment=VerticalAlignment.Center});
        if(!string.IsNullOrWhiteSpace(helpTip))
            titlePanel.Children.Add(SettingsIcons.HelpBadge(helpTip));
        row.Children.Add(titlePanel);
        Grid.SetColumn(field,1);
        row.Children.Add(field);
        System.Windows.Automation.AutomationProperties.SetName(field,title);
        return row;
    }

    private Border SettingRow(string title,string helpTooltip,FrameworkElement control)
    {
        var row=new Grid {MinHeight=56};
        row.ColumnDefinitions.Add(new ColumnDefinition());
        row.ColumnDefinitions.Add(new ColumnDefinition {Width=GridLength.Auto});
        var titleRow=new StackPanel {Orientation=Orientation.Horizontal,VerticalAlignment=VerticalAlignment.Center,Margin=new Thickness(0,10,20,10)};
        titleRow.Children.Add(new TextBlock {Text=title,FontSize=14,FontWeight=FontWeights.Medium,VerticalAlignment=VerticalAlignment.Center});
        if(!string.IsNullOrWhiteSpace(helpTooltip))
            titleRow.Children.Add(SettingsIcons.HelpBadge(helpTooltip));
        row.Children.Add(titleRow);
        Grid.SetColumn(control,1);
        control.VerticalAlignment=VerticalAlignment.Center;
        control.HorizontalAlignment=HorizontalAlignment.Right;
        row.Children.Add(control);
        System.Windows.Automation.AutomationProperties.SetName(control,title);
        return new Border {BorderBrush=(Brush)FindResource("Line"),BorderThickness=new Thickness(0,0,0,1),Child=row};
    }

    private Border StatusRow(string title,string helpTooltip,FrameworkElement statusContent,FrameworkElement actions,bool showDivider=true)
    {
        var row=new Grid {MinHeight=66};
        row.ColumnDefinitions.Add(new ColumnDefinition());
        row.ColumnDefinitions.Add(new ColumnDefinition {Width=GridLength.Auto});
        var left=new StackPanel {VerticalAlignment=VerticalAlignment.Center,Margin=new Thickness(0,10,20,10)};
        var titleRow=new StackPanel {Orientation=Orientation.Horizontal,VerticalAlignment=VerticalAlignment.Center};
        titleRow.Children.Add(new TextBlock {Text=title,FontSize=14,FontWeight=FontWeights.Medium,VerticalAlignment=VerticalAlignment.Center});
        if(!string.IsNullOrWhiteSpace(helpTooltip))
            titleRow.Children.Add(SettingsIcons.HelpBadge(helpTooltip));
        left.Children.Add(titleRow);
        statusContent.Margin=new Thickness(0,5,0,0);
        left.Children.Add(statusContent);
        row.Children.Add(left);
        Grid.SetColumn(actions,1);
        actions.VerticalAlignment=VerticalAlignment.Center;
        actions.HorizontalAlignment=HorizontalAlignment.Right;
        row.Children.Add(actions);
        return new Border {BorderBrush=(Brush)FindResource("Line"),BorderThickness=new Thickness(0,0,0,showDivider?1:0),Child=row};
    }

    private static void NormalizeActionButtons(DependencyObject root)
    {
        if(root is Button {Content:string} button){button.ClearValue(HeightProperty);button.MinHeight=34;button.Padding=new Thickness(13,6,13,6);button.VerticalContentAlignment=VerticalAlignment.Center;}
        foreach(var child in LogicalTreeHelper.GetChildren(root).OfType<DependencyObject>())NormalizeActionButtons(child);
    }

    private FrameworkElement ColorChoices(string title,string helpTooltip,(string Name,string Hex)[] choices,Func<string> current,Action<string> select)
    {
        var root=new StackPanel {Margin=new Thickness(0,14,0,14)};
        var titleRow=new StackPanel {Orientation=Orientation.Horizontal,Margin=new Thickness(0,0,0,10),VerticalAlignment=VerticalAlignment.Center};
        titleRow.Children.Add(new TextBlock {Text=title,FontSize=14,FontWeight=FontWeights.Medium,VerticalAlignment=VerticalAlignment.Center});
        if(!string.IsNullOrWhiteSpace(helpTooltip))
            titleRow.Children.Add(SettingsIcons.HelpBadge(helpTooltip));
        root.Children.Add(titleRow);
        var colors=new WrapPanel();root.Children.Add(colors);
        var options=new List<(Button Button,Border Frame,TextBlock Mark,string Color)>();
        void Refresh(){foreach(var option in options){bool chosen=string.Equals(option.Color,current(),StringComparison.OrdinalIgnoreCase);option.Frame.BorderBrush=chosen?(Brush)FindResource("Accent"):Brushes.Transparent;option.Mark.Visibility=chosen?Visibility.Visible:Visibility.Hidden;System.Windows.Automation.AutomationProperties.SetItemStatus(option.Button,chosen?"已选中":"未选中");}}
        foreach(var choice in choices){
            var color=(Color)ColorConverter.ConvertFromString(choice.Hex);
            var swatch=new Border {Width=34,Height=28,CornerRadius=new CornerRadius(6),Background=new SolidColorBrush(color),BorderBrush=new SolidColorBrush(Color.FromRgb(210,215,224)),BorderThickness=new Thickness(1)};
            var mark=new TextBlock {Text="✓",FontSize=16,FontWeight=FontWeights.SemiBold,Foreground=color.R+color.G+color.B>600?Brushes.Black:Brushes.White,HorizontalAlignment=HorizontalAlignment.Center,VerticalAlignment=VerticalAlignment.Center};
            swatch.Child=mark;
            var content=new StackPanel();content.Children.Add(swatch);content.Children.Add(new TextBlock {Text=choice.Name,FontSize=12,TextAlignment=TextAlignment.Center,Margin=new Thickness(0,6,0,0)});
            var frame=new Border {Child=content,CornerRadius=new CornerRadius(8),BorderThickness=new Thickness(2),Padding=new Thickness(6)};
            var button=new Button {Content=frame,Padding=new Thickness(0),Margin=new Thickness(0,0,8,8),Background=Brushes.Transparent,ToolTip=choice.Name+" "+choice.Hex};
            System.Windows.Automation.AutomationProperties.SetName(button,title+"："+choice.Name);
            button.Click+=(_,_)=>{select(choice.Hex);Refresh();};
            colors.Children.Add(button);options.Add((button,frame,mark,choice.Hex));
        }
        root.Tag=(Action)Refresh;Refresh();return root;
    }

    private static void RefreshColorChoices(Panel panel){foreach(var child in panel.Children.OfType<FrameworkElement>())if(child.Tag is Action refresh)refresh();}

    private static FrameworkElement KeyCaps(params string[] keys)
    {
        var panel=new StackPanel {Orientation=Orientation.Horizontal};
        foreach(var value in keys)
            panel.Children.Add(new Border {CornerRadius=new CornerRadius(6),Background=new SolidColorBrush(Color.FromRgb(245,246,248)),BorderBrush=new SolidColorBrush(Color.FromRgb(228,231,236)),BorderThickness=new Thickness(1),Padding=new Thickness(9,5,9,5),Margin=new Thickness(5,0,0,0),Child=new TextBlock {Text=value,FontSize=13,Foreground=new SolidColorBrush(Color.FromRgb(70,77,88))}});
        return panel;
    }

    private static FrameworkElement LightPreview()
    {
        var preview=new Grid {Width=116,Height=65,Background=Brushes.White};
        preview.ColumnDefinitions.Add(new ColumnDefinition {Width=new GridLength(28)});
        preview.ColumnDefinitions.Add(new ColumnDefinition());
        preview.Children.Add(new Border {Background=new SolidColorBrush(Color.FromRgb(241,243,247))});
        var lines=new StackPanel {Margin=new Thickness(9,12,9,0)};Grid.SetColumn(lines,1);
        foreach(var width in new[]{53d,38d,46d}){var line=new Border {Height=4,Width=width,Background=Brushes.LightGray,HorizontalAlignment=HorizontalAlignment.Left,CornerRadius=new CornerRadius(2),Margin=new Thickness(0,0,0,7)};if(width==38)line.SetResourceReference(Border.BackgroundProperty,"Accent");lines.Children.Add(line);}
        preview.Children.Add(lines);
        var frame=new Border {CornerRadius=new CornerRadius(9),BorderThickness=new Thickness(2),Padding=new Thickness(4),Child=preview,Margin=new Thickness(0,6,0,6)};
        frame.SetResourceReference(Border.BorderBrushProperty,"Accent");
        return frame;
    }

    private void Save()
    {
        _=NoteService.Endpoint(address.Text);
        if(!int.TryParse(chunk.Text,out var length) || length<2000 || length>20000)
            throw new ArgumentException("文字长度应为 2000 到 20000。");
        prefs.BaseUrl=address.Text.Trim();
        prefs.Model=model.Text.Trim();
        if(!string.IsNullOrWhiteSpace(key.Password)) prefs.SetKey(key.Password);
        prefs.AutoOrganizeAfterRecording=autoOrganize.IsChecked==true;
        prefs.GenerationMode=generationMode.SelectedIndex switch {1=>"direct",2=>"meeting",3=>"lecture",4=>"interview",5=>"custom",_=>"classroom"};
        prefs.ThinkingProtocol=new[]{"auto","effort","toggle","disabled"}[Math.Clamp(thinkingProtocol.SelectedIndex,0,3)];
        prefs.ThinkingMode=thinking.SelectedItem?.ToString() switch {"Off"=>"none","Low"=>"low","Medium"=>"medium","XHigh"=>"xhigh","Max"=>"max",_=>"high"};
        prefs.RequestTimeoutSeconds=new[]{30,60,120,300,600}[Math.Clamp(timeout.SelectedIndex,0,4)];
        prefs.Stream=stream.IsChecked==true;
        prefs.ChunkCharacters=length;
        prefs.AsrProvider=StreamingAsrRouter.Providers[Math.Clamp(asrProvider.SelectedIndex,0,StreamingAsrRouter.Providers.Length-1)].Id;
        prefs.AsrBaseUrl=asrUrl.Text.Trim();
        prefs.AsrModel=asrModel.Text.Trim();
        prefs.CaptionTranslationMode=translateMode.SelectedIndex switch {1=>"local_nmt",2=>"cloud_llm",_=>"auto"};
        prefs.CaptionTranslationBaseUrl=translateUrl.Text.Trim();
        prefs.CaptionTranslationModel=translateModel.Text.Trim();
        if(!string.IsNullOrWhiteSpace(asrKey.Password)) prefs.SetAsrKey(asrKey.Password);
        if(!string.IsNullOrWhiteSpace(translateKey.Password)) prefs.SetCaptionTranslationKey(translateKey.Password);
        prefs.CaptionGlossary=glossaryBox.Text.Trim();
        prefs.DownloadMirrorMode=modelMirrorMode.SelectedIndex switch {1=>DownloadMirrorModes.Official,2=>DownloadMirrorModes.Custom,_=>DownloadMirrorModes.ChinaMirror};
        prefs.HuggingFaceMirrorUrl=DownloadMirrorResolver.NormalizeBaseUrl(hfMirrorBox.Text,DownloadMirrorResolver.DefaultHuggingFaceMirror);
        prefs.GitHubMirrorPrefix=DownloadMirrorResolver.NormalizePrefix(ghMirrorBox.Text,DownloadMirrorResolver.DefaultGitHubMirrorPrefix);
        prefs.SaveApi();
    }

    private Preferences BuildDraftPreferences()
    {
        var draft=new Preferences
        {
            BaseUrl=address.Text.Trim(),
            Model=model.Text.Trim(),
            EncryptedKey=prefs.EncryptedKey,
            AsrProvider=StreamingAsrRouter.Providers[Math.Clamp(asrProvider.SelectedIndex,0,StreamingAsrRouter.Providers.Length-1)].Id,
            AsrBaseUrl=asrUrl.Text.Trim(),
            AsrModel=asrModel.Text.Trim(),
            AsrEncryptedKey=prefs.AsrEncryptedKey,
            CaptionTranslationMode=translateMode.SelectedIndex switch {1=>"local_nmt",2=>"cloud_llm",_=>"auto"},
            CaptionTranslationBaseUrl=translateUrl.Text.Trim(),
            CaptionTranslationModel=translateModel.Text.Trim(),
            CaptionTranslationEncryptedKey=prefs.CaptionTranslationEncryptedKey
        };
        if(!string.IsNullOrWhiteSpace(key.Password)) draft.SetKey(key.Password);
        if(!string.IsNullOrWhiteSpace(asrKey.Password)) draft.SetAsrKey(asrKey.Password);
        if(!string.IsNullOrWhiteSpace(translateKey.Password)) draft.SetCaptionTranslationKey(translateKey.Password);
        return draft;
    }

    private (Border Container,Action Refresh) CreateBalanceStrip(string label,Func<CancellationToken,Task<CloudBalanceResult>> query)
    {
        var dot=new Ellipse {Width=8,Height=8,Fill=new SolidColorBrush(Color.FromRgb(148,163,184)),VerticalAlignment=VerticalAlignment.Center,Margin=new Thickness(0,0,8,0)};
        var titleText=new TextBlock {Text=label+"：",FontSize=13,FontWeight=FontWeights.Medium,Foreground=new SolidColorBrush(Color.FromRgb(51,65,85)),VerticalAlignment=VerticalAlignment.Center};
        var valueText=new TextBlock {Text="等待查询…",FontSize=13,FontWeight=FontWeights.SemiBold,Foreground=new SolidColorBrush(Color.FromRgb(15,23,42)),VerticalAlignment=VerticalAlignment.Center,TextTrimming=TextTrimming.CharacterEllipsis};
        var detailText=new TextBlock {FontSize=12,Foreground=(Brush)FindResource("TextSecondary"),Margin=new Thickness(16,3,0,0),TextWrapping=TextWrapping.Wrap,Visibility=Visibility.Collapsed};

        var refreshBtn=new Button {Content="刷新余额",FontSize=12,Padding=new Thickness(10,4,10,4),Margin=new Thickness(8,0,0,0),VerticalAlignment=VerticalAlignment.Center};
        var consoleBtn=new Button {Content="费用控制台",FontSize=12,Padding=new Thickness(10,4,10,4),Margin=new Thickness(6,0,0,0),VerticalAlignment=VerticalAlignment.Center,Visibility=Visibility.Collapsed,Background=new SolidColorBrush(Color.FromRgb(239,246,255)),Foreground=(Brush)FindResource("Accent")};
        string? currentConsoleUrl=null;
        consoleBtn.Click+=(_,_)=>{
            if(!string.IsNullOrWhiteSpace(currentConsoleUrl))
                try { System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(currentConsoleUrl){UseShellExecute=true}); } catch { }
        };

        var actionsPanel=new StackPanel {Orientation=Orientation.Horizontal,VerticalAlignment=VerticalAlignment.Center};
        actionsPanel.Children.Add(consoleBtn);
        actionsPanel.Children.Add(refreshBtn);

        var mainLine=new StackPanel {Orientation=Orientation.Horizontal,VerticalAlignment=VerticalAlignment.Center};
        mainLine.Children.Add(dot);
        mainLine.Children.Add(titleText);
        mainLine.Children.Add(valueText);

        var leftStack=new StackPanel {VerticalAlignment=VerticalAlignment.Center};
        leftStack.Children.Add(mainLine);
        leftStack.Children.Add(detailText);

        var grid=new Grid();
        grid.ColumnDefinitions.Add(new ColumnDefinition());
        grid.ColumnDefinitions.Add(new ColumnDefinition {Width=GridLength.Auto});
        grid.Children.Add(leftStack);
        Grid.SetColumn(actionsPanel,1);
        grid.Children.Add(actionsPanel);

        var strip=new Border
        {
            Background=new SolidColorBrush(Color.FromRgb(248,250,252)),
            BorderBrush=new SolidColorBrush(Color.FromRgb(226,232,240)),
            BorderThickness=new Thickness(1),
            CornerRadius=new CornerRadius(10),
            Padding=new Thickness(12,8,12,8),
            Margin=new Thickness(0,10,0,2),
            Child=grid
        };

        CancellationTokenSource? activeCts=null;
        Closing+=(_,_)=>activeCts?.Cancel();

        async void TriggerRefresh()
        {
            activeCts?.Cancel();
            activeCts?.Dispose();
            var cts=new CancellationTokenSource();
            activeCts=cts;
            refreshBtn.IsEnabled=false;
            dot.Fill=new SolidColorBrush(Color.FromRgb(148,163,184));
            valueText.Text="正在查询余额…";
            detailText.Visibility=Visibility.Collapsed;
            try
            {
                var result=await query(cts.Token);
                if(cts.IsCancellationRequested) return;
                dot.Fill=result.Status switch
                {
                    CloudBalanceStatus.Available or CloudBalanceStatus.Local => new SolidColorBrush(Color.FromRgb(34,197,94)),
                    CloudBalanceStatus.Low => new SolidColorBrush(Color.FromRgb(245,158,11)),
                    CloudBalanceStatus.Empty or CloudBalanceStatus.Error => new SolidColorBrush(Color.FromRgb(239,68,68)),
                    _ => new SolidColorBrush(Color.FromRgb(148,163,184))
                };
                valueText.Text=string.IsNullOrWhiteSpace(result.ProviderName)
                    ? result.Summary
                    : $"{result.ProviderName} · {result.Summary}";
                if(!string.IsNullOrWhiteSpace(result.Detail))
                {
                    detailText.Text=result.Detail;
                    detailText.Visibility=Visibility.Visible;
                }
                else
                {
                    detailText.Text="";
                    detailText.Visibility=Visibility.Collapsed;
                }
                currentConsoleUrl=result.ConsoleUrl;
                consoleBtn.Visibility=string.IsNullOrWhiteSpace(currentConsoleUrl)?Visibility.Collapsed:Visibility.Visible;
            }
            catch(OperationCanceledException) { }
            catch(Exception ex)
            {
                dot.Fill=new SolidColorBrush(Color.FromRgb(239,68,68));
                valueText.Text="查询失败："+ex.Message;
            }
            finally
            {
                if(ReferenceEquals(activeCts,cts)) refreshBtn.IsEnabled=true;
            }
        }

        refreshBtn.Click+=(_,_)=>TriggerRefresh();
        return (strip,TriggerRefresh);
    }
}
