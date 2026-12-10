using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Media;
using System.Windows.Threading;

namespace LingNote;

/// <summary>
/// High-craft, tabbed step-by-step configuration guide for cloud ASR, real-time translation, and AI note models.
/// </summary>
internal sealed class CloudConfigGuideWindow : Window
{
    private static readonly SolidColorBrush BgCanvas = new(Color.FromRgb(248, 250, 252));
    private static readonly SolidColorBrush BorderLine = new(Color.FromRgb(226, 232, 240));
    private static readonly SolidColorBrush InkPrimary = new(Color.FromRgb(15, 23, 42));
    private static readonly SolidColorBrush InkBody = new(Color.FromRgb(51, 65, 85));
    private static readonly SolidColorBrush InkMuted = new(Color.FromRgb(100, 116, 139));
    private static readonly SolidColorBrush BrandBlue = new(Color.FromRgb(18, 99, 241));
    private static readonly SolidColorBrush BrandSoft = new(Color.FromRgb(239, 246, 255));
    private static readonly SolidColorBrush SuccessGreen = new(Color.FromRgb(22, 163, 74));
    private static readonly SolidColorBrush SuccessSoft = new(Color.FromRgb(240, 253, 244));
    private static readonly SolidColorBrush WarnBg = new(Color.FromRgb(255, 251, 235));
    private static readonly SolidColorBrush WarnBorder = new(Color.FromRgb(253, 230, 138));
    private static readonly SolidColorBrush WarnInk = new(Color.FromRgb(146, 64, 14));

    private readonly StackPanel pageHost = new() { Margin = new Thickness(28, 22, 28, 28) };
    private readonly ScrollViewer scroll;
    private readonly TextBlock copiedBanner;
    private readonly List<(string Key, Button Tab)> tabs = [];

    private static CloudConfigGuideWindow? activeWindow;

    internal static void Open(Window? referenceWindow)
    {
        if (activeWindow != null)
        {
            if (activeWindow.WindowState == WindowState.Minimized)
                activeWindow.WindowState = WindowState.Normal;
            activeWindow.Activate();
            return;
        }
        var win = new CloudConfigGuideWindow(referenceWindow);
        activeWindow = win;
        win.Closed += (_, _) => { if (activeWindow == win) activeWindow = null; };
        win.Show();
    }

    internal CloudConfigGuideWindow(Window? referenceWindow)
    {
        // Do not set Owner and use Show() instead of ShowDialog() so the guide stays an independent
        // non-modal window: users can freely click/paste in Settings side-by-side while reading.
        Title = "云端模型配置指南";
        Width = 780;
        Height = 720;
        MinWidth = 640;
        MinHeight = 520;
        ShowInTaskbar = true;
        if (referenceWindow != null)
        {
            var area = SystemParameters.WorkArea;
            WindowStartupLocation = WindowStartupLocation.Manual;
            double desiredLeft = referenceWindow.Left + referenceWindow.ActualWidth + 12;
            Left = desiredLeft + Width <= area.Right
                ? desiredLeft
                : Math.Max(area.Left + 16, area.Right - Width - 20);
            Top = Math.Clamp(referenceWindow.Top, area.Top + 16, Math.Max(area.Top + 16, area.Bottom - Height - 16));
        }
        else
        {
            WindowStartupLocation = WindowStartupLocation.CenterScreen;
        }
        Background = BgCanvas;

        var root = new Grid();
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

        // Top Header + Segmented Tabs
        var header = new Border
        {
            Background = Brushes.White,
            BorderBrush = BorderLine,
            BorderThickness = new Thickness(0, 0, 0, 1),
            Padding = new Thickness(28, 20, 28, 16)
        };
        var headerStack = new StackPanel();
        var titleRow = new DockPanel();
        titleRow.Children.Add(new TextBlock
        {
            Text = "云端模型配置指南",
            FontSize = 21,
            FontWeight = FontWeights.SemiBold,
            Foreground = InkPrimary,
            VerticalAlignment = VerticalAlignment.Center
        });
        var badge = new Border
        {
            Background = BrandSoft,
            CornerRadius = new CornerRadius(12),
            Padding = new Thickness(10, 3, 10, 3),
            Margin = new Thickness(12, 0, 0, 0),
            VerticalAlignment = VerticalAlignment.Center,
            HorizontalAlignment = HorizontalAlignment.Left,
            Child = new TextBlock { Text = "3 分钟完成配置", FontSize = 12, FontWeight = FontWeights.Medium, Foreground = BrandBlue }
        };
        titleRow.Children.Add(badge);
        headerStack.Children.Add(titleRow);
        headerStack.Children.Add(new TextBlock
        {
            Text = "按你准备使用的平台切换下方标签，照着编号步骤填入参数即可；所有地址和模型名均支持一键复制。",
            FontSize = 13,
            Foreground = InkMuted,
            Margin = new Thickness(0, 6, 0, 14)
        });

        // Segmented Tab Bar
        var tabBar = new WrapPanel();
        var tabSpecs = new (string Key, string Label)[]
        {
            ("quickstart", "快速选型"),
            ("dashscope", "阿里云百炼（推荐）"),
            ("llm", "DeepSeek / Gemini / OpenAI"),
            ("deepgram", "Deepgram"),
            ("troubleshoot", "排查与调优")
        };
        foreach (var (key, label) in tabSpecs)
        {
            var btn = new Button
            {
                Content = label,
                Padding = new Thickness(14, 7, 14, 7),
                Margin = new Thickness(0, 0, 8, 4),
                FontSize = 13,
                Cursor = System.Windows.Input.Cursors.Hand,
                BorderThickness = new Thickness(1)
            };
            btn.Click += (_, _) => SelectTab(key);
            tabs.Add((key, btn));
            tabBar.Children.Add(btn);
        }
        headerStack.Children.Add(tabBar);
        header.Child = headerStack;
        Grid.SetRow(header, 0);
        root.Children.Add(header);

        // Body ScrollViewer
        scroll = new ScrollViewer
        {
            Content = pageHost,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled
        };
        Grid.SetRow(scroll, 1);
        root.Children.Add(scroll);

        // Footer
        var footer = new Border
        {
            Background = Brushes.White,
            BorderBrush = BorderLine,
            BorderThickness = new Thickness(0, 1, 0, 0),
            Padding = new Thickness(28, 12, 28, 12)
        };
        var footerDock = new DockPanel();
        copiedBanner = new TextBlock
        {
            FontSize = 12.5,
            FontWeight = FontWeights.Medium,
            Foreground = SuccessGreen,
            VerticalAlignment = VerticalAlignment.Center
        };
        var closeBtn = new Button
        {
            Content = "完成并关闭",
            Padding = new Thickness(18, 7, 18, 7),
            MinWidth = 104
        };
        if (TryFindResource("Primary") is Style primaryStyle) closeBtn.Style = primaryStyle;
        closeBtn.Click += (_, _) => Close();
        DockPanel.SetDock(closeBtn, Dock.Right);
        footerDock.Children.Add(closeBtn);
        footerDock.Children.Add(copiedBanner);
        footer.Child = footerDock;
        Grid.SetRow(footer, 2);
        root.Children.Add(footer);

        Content = root;
        SelectTab("quickstart");
    }

    private void SelectTab(string key)
    {
        foreach (var (tabKey, btn) in tabs)
        {
            bool active = tabKey == key;
            btn.Background = active ? BrandBlue : new SolidColorBrush(Color.FromRgb(241, 245, 249));
            btn.Foreground = active ? Brushes.White : InkBody;
            btn.BorderBrush = active ? BrandBlue : BorderLine;
            btn.FontWeight = active ? FontWeights.SemiBold : FontWeights.Normal;
        }

        pageHost.Children.Clear();
        switch (key)
        {
            case "dashscope":
                BuildDashScopePage();
                break;
            case "llm":
                BuildLlmPage();
                break;
            case "deepgram":
                BuildDeepgramPage();
                break;
            case "troubleshoot":
                BuildTroubleshootPage();
                break;
            default:
                BuildQuickStartPage();
                break;
        }
        scroll.ScrollToTop();
    }

    private void BuildQuickStartPage()
    {
        pageHost.Children.Add(PageIntro(
            "30 秒选出最适合你的云端组合",
            "LingNote 的「实时识别」「实时翻译」「AI 整理笔记」可自由混搭。先选定你的方案，再点击对应卡片按钮直接进入配置步骤。"));

        var grid = new Grid { Margin = new Thickness(0, 0, 0, 16) };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(12) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

        var card1 = ChoiceCard(
            "推荐 · 国内直连最高准确度",
            "阿里云百炼 + AI 笔记大模型",
            "外部麦克风抗噪、中英混说、中↔英同步双语表现最佳，无需代理，国内直连低延迟。",
            "识别：阿里云百炼（Paraformer / Gummy）\n笔记：DeepSeek 或 通义千问",
            "查看百炼配置步骤 →", () => SelectTab("dashscope"), highlight: true);
        Grid.SetColumn(card1, 0);
        grid.Children.Add(card1);

        var card2 = ChoiceCard(
            "双轨平衡 · 秒出草稿 + 精准定稿",
            "本地离线识别 + 云端大模型精翻",
            "说话中本地 30ms 秒出草稿，句末自动用云端快模型（如 DeepSeek / Gemini Flash）忠实精翻覆盖。",
            "识别：本地离线（免费）\n翻译/笔记：DeepSeek / Gemini / OpenAI",
            "查看 AI 模型配置 →", () => SelectTab("llm"), highlight: false);
        Grid.SetColumn(card2, 2);
        grid.Children.Add(card2);

        pageHost.Children.Add(grid);

        pageHost.Children.Add(CardBlock("三套接口分别负责什么？（避免填错位置）", [
            InfoRow("AI 连接（主接口）", "设置 › AI 连接", "用于录音结束后的「AI 整理笔记」「精编笔记」「问这篇录音」；也是实时翻译的默认兜底接口。"),
            InfoRow("实时识别引擎", "设置 › 语音与字幕", "负责把声音实时转成文字。外部麦克风想更准，优先配「阿里云百炼」或「Deepgram」。"),
            InfoRow("实时翻译方式", "设置 › 语音与字幕", "选「自动选择」时，若已配 AI 连接且装了本地模型，会自动开启「本地秒出草稿 + 云端精准定稿」双轨模式。")
        ]));

        pageHost.Children.Add(Callout(
            "小提示：不用重复填两次 API Key",
            "如果你在「设置 › AI 连接」填了阿里云百炼或 OpenAI 兼容接口的 Key，那么在「设置 › 语音与字幕」里对应的 API Key 可以留空，LingNote 会自动复用。",
            isWarning: false));
    }

    private void BuildDashScopePage()
    {
        pageHost.Children.Add(PageIntro(
            "阿里云百炼（DashScope）逐框填写清单",
            "国内直连、外部麦克风识别率最高。下面严格按 LingNote 设置页里的每一个输入框逐一列出，照抄即可。"));

        pageHost.Children.Add(StepCard(1, "获取 API Key（只需 1 个密钥，识别/翻译/笔记通用）", [
            Paragraph("登录阿里云百炼控制台 → 右上角「API-KEY 管理」→ 点击「创建我的 API-KEY」→ 复制 sk- 开头的密钥。"),
            ActionLink("打开阿里云百炼控制台", "https://bailian.console.aliyun.com/"),
            Callout("控制台看到 3 个 Base Url 怎么选？",
                "• 「API Host」（ws-xxx.maas.aliyuncs.com）：不要填\n" +
                "• 「DashScope」（https://.../api/v1）：不要填\n" +
                "• 「OpenAI 兼容地址」（https://.../compatible-mode/v1）：填进下方的「翻译接口地址」和「AI 连接 › 接口地址」\n" +
                "• 实时语音识别固定填下方的 wss://dashscope.aliyuncs.com/api-ws/v1/inference/",
                isWarning: true)
        ]));

        pageHost.Children.Add(StepCard(2, "填写「语音与字幕」（7 个框逐一对照）", [
            BreadcrumbRow("打开路径", "设置", "语音与字幕", "实时字幕与语音识别"),
            CopyParam("① 实时识别引擎", "选择：阿里云百炼（云端 · 推荐）", copyable: false),
            CopyParam("② 识别接口地址", "wss://dashscope.aliyuncs.com/api-ws/v1/inference/"),
            CopyParam("③ 识别模型（必填）", "paraformer-realtime-v2"),
            CopyParam("④ 识别 API Key", "粘贴你的 sk-... 密钥", copyable: false),
            CopyParam("⑤ 实时翻译方式", "选择：自动选择（推荐） 或 云端 AI 翻译", copyable: false),
            CopyParam("⑥ 翻译接口地址", "https://dashscope.aliyuncs.com/compatible-mode/v1"),
            CopyParam("⑦ 翻译模型（极速）", "qwen-turbo"),
            Paragraph("填完后点击右下角「保存语音设置」。"),
            Callout("特别注意第 ③ 项「识别模型」",
                "请填写 paraformer-realtime-v2（通用性最好），翻译由下方独立的「实时字幕翻译与同传」卡片负责；仅当你的百炼账号已开通 Gummy 同步双语模型时，才需要手动改为 gummy-realtime-v1。",
                isWarning: true),
            SubHeading("百炼可选模型速查（按需替换）"),
            CopyParam("语音识别 · 纯原文（推荐）", "paraformer-realtime-v2"),
            CopyParam("语音识别 · 同步双语", "gummy-realtime-v1"),
            CopyParam("字幕翻译 · 速度最快", "qwen-turbo"),
            CopyParam("字幕翻译 · 更高准确度", "qwen-plus")
        ]));

        pageHost.Children.Add(StepCard(3, "填写「AI 连接」（用于录完音自动整理笔记）", [
            BreadcrumbRow("打开路径", "设置", "AI 连接", "接口配置"),
            CopyParam("① 接口地址", "https://dashscope.aliyuncs.com/compatible-mode/v1"),
            CopyParam("② 模型（推荐整理笔记）", "qwen-plus"),
            CopyParam("③ API Key", "粘贴同一个 sk-... 密钥", copyable: false),
            Paragraph("点击「保存」→ 点击「测试连接」，提示「连接成功」即全部配置完成。")
        ]));
    }

    private void BuildLlmPage()
    {
        pageHost.Children.Add(PageIntro(
            "DeepSeek / Gemini / OpenAI 逐框填写清单",
            "下表按「AI 笔记整理（主模型）」和「实时字幕翻译（极速模型）」分开列出，全部支持一键复制。"));

        pageHost.Children.Add(StepCard(1, "在「AI 连接」配置笔记整理主模型（3 个框逐一对照）", [
            BreadcrumbRow("打开路径", "设置", "AI 连接", "接口配置"),
            Paragraph("任选一家服务商，对应填入「接口地址」「模型」「API Key」，点击「保存」并「测试连接」："),

            SubHeading("A. DeepSeek（国内直连 · 中文笔记性价比高）"),
            CopyParam("接口地址", "https://api.deepseek.com/v1"),
            CopyParam("模型（笔记 + 翻译通用）", "deepseek-chat"),
            ActionLink("获取 DeepSeek API Key", "https://platform.deepseek.com/api_keys"),

            SubHeading("B. Google Gemini（超长上下文 · 极速翻译）"),
            CopyParam("接口地址", "https://generativelanguage.googleapis.com/v1beta/openai/"),
            CopyParam("模型（笔记整理推荐）", "gemini-2.5-flash"),
            CopyParam("模型（深度精编可选）", "gemini-2.5-pro"),
            CopyParam("模型（字幕极速翻译）", "gemini-2.5-flash-lite"),

            SubHeading("C. OpenAI 官方 / 兼容中转站"),
            CopyParam("接口地址", "https://api.openai.com/v1"),
            CopyParam("模型（均衡推荐）", "gpt-4o-mini"),
            CopyParam("模型（高质量整理）", "gpt-4o")
        ]));

        pageHost.Children.Add(StepCard(2, "在「语音与字幕」配置实时翻译模型（逐框对照）", [
            BreadcrumbRow("打开路径", "设置", "语音与字幕", "实时字幕与语音识别"),
            CopyParam("① 实时翻译方式", "选择：自动选择（推荐） 或 云端 AI 翻译", copyable: false),
            CopyParam("② 翻译接口地址", "留空自动复用「AI 连接」，或单独填上方接口地址", copyable: false),
            CopyParam("③ 翻译模型（强烈推荐极速款）", "qwen-turbo"),
            CopyParam("备选极速翻译模型 1", "gemini-2.5-flash-lite"),
            CopyParam("备选极速翻译模型 2", "deepseek-chat"),
            CopyParam("备选极速翻译模型 3", "gpt-4o-mini"),
            Paragraph("填完后点击「保存语音设置」。"),
            Callout("避坑提醒：切勿把推理模型填进「翻译模型」",
                "deepseek-reasoner、o1、o3 等推理模型首字耗时太长，会导致实时字幕卡顿；「翻译模型」请务必使用上面列出的非推理快模型。",
                isWarning: true)
        ]));

        pageHost.Children.Add(StepCard(3, "（可选）用 Groq / OpenAI 兼容接口做云端语音识别", [
            BreadcrumbRow("打开路径", "设置", "语音与字幕", "实时识别引擎 → 自定义接口"),
            CopyParam("① 实时识别引擎", "选择：自定义接口（OpenAI 兼容）", copyable: false),
            CopyParam("② 识别接口地址（Groq）", "https://api.groq.com/openai/v1"),
            CopyParam("③ 识别模型（Groq 推荐）", "whisper-large-v3-turbo"),
            CopyParam("备选识别模型（OpenAI）", "whisper-1"),
            CopyParam("④ 识别 API Key", "粘贴 Groq 或 OpenAI 的 API Key", copyable: false)
        ]));
    }

    private void BuildDeepgramPage()
    {
        pageHost.Children.Add(PageIntro(
            "Deepgram 逐框填写清单（海外多语种混说 & 热词）",
            "适合全英文课程、多语种会议与专业术语密集场景，支持流式超低延迟识别。"));

        pageHost.Children.Add(StepCard(1, "获取 Deepgram API Key", [
            Paragraph("注册登录 Deepgram 控制台（新账号通常赠送 $200 免费额度）→ 进入「API Keys」→ 点击「Create a New API Key」并复制。"),
            ActionLink("打开 Deepgram 控制台", "https://console.deepgram.com/")
        ]));

        pageHost.Children.Add(StepCard(2, "填写「语音与字幕」（4 个框逐一对照）", [
            BreadcrumbRow("打开路径", "设置", "语音与字幕", "实时字幕与语音识别"),
            CopyParam("① 实时识别引擎", "选择：Deepgram（云端多语种）", copyable: false),
            CopyParam("② 识别接口地址", "wss://api.deepgram.com/v1/listen"),
            CopyParam("③ 识别模型（最新推荐）", "nova-3"),
            CopyParam("备选识别模型（稳定版）", "nova-2"),
            CopyParam("④ 识别 API Key", "粘贴 Deepgram API Key", copyable: false),
            Paragraph("填完后点击「保存语音设置」。")
        ]));

        pageHost.Children.Add(StepCard(3, "填写专业术语热词（提升专有名词命中率）", [
            BreadcrumbRow("打开路径", "设置", "语音与字幕", "专业术语表"),
            Paragraph("用逗号或换行输入专业词（例如：TCP, 拥塞控制, Transformer, Kubernetes），Deepgram 会自动作为 Keyterm 增强识别。")
        ]));

        pageHost.Children.Add(Callout(
            "网络连通性提示",
            "Deepgram 走海外 WebSocket（api.deepgram.com），如国内网络超时，请确保代理支持 WebSocket 转发，或切换至国内直连的「阿里云百炼」。",
            isWarning: true));
    }

    private void BuildTroubleshootPage()
    {
        pageHost.Children.Add(PageIntro(
            "常见配置排查与外部麦克风调优",
            "遇到识别不准、连接失败或译文慢时，按下面清单逐项排查，90% 的问题 1 分钟内可解决。"));

        pageHost.Children.Add(CardBlock("常见报错速查", [
            InfoRow("401 / Invalid API Key", "密钥错误或未生效", "检查是否多复制了空格、是否误把 DeepSeek Key 填到了阿里云百炼里，或去控制台确认 Key 未被禁用。"),
            InfoRow("402 / Insufficient Balance", "账号余额不足", "云端服务商账号未充值或免费额度用完；可临时把识别/翻译切换回「本地离线」继续使用。"),
            InfoRow("连接超时 / WebSocket 中断", "网络或代理问题", "检查网络能否访问目标域名；国内无代理环境推荐识别用「阿里云百炼」，笔记用「DeepSeek / 通义」。"),
            InfoRow("实时翻译慢或一直显示「翻译中…」", "翻译模型偏慢", "确认「翻译模型」填的是极速小模型（qwen-turbo / gemini-2.5-flash-lite / deepseek-chat），不要填推理模型。")
        ]));

        pageHost.Children.Add(CardBlock("外部麦克风高准确度 3 个关键习惯", [
            InfoRow("1. 先做 5 秒试音", "设置 › 常规 › 麦克风试音与自检", "点击「试音 5 秒」听自己的回放：若声音发虚或太轻，请靠近麦克风或在 Windows 声音设置里调高麦克风输入音量。"),
            InfoRow("2. 避免音箱回声", "主界面 › 音源切换", "电脑外放视频时若选「系统 + 麦克风」，音箱声音会被麦二次收音形成回声。纯录电脑声音选「仅系统声音」，双路混录请戴耳机。"),
            InfoRow("3. 选对场景模板", "主界面 › 场景下拉框", "LingNote 会按场景自动调节停顿断句时长：会议偏紧凑（0.9s）、网课适中（1.15s）、讲座宽松（1.35s），选对场景既不断句也不粘连。")
        ]));
    }

    private static UIElement PageIntro(string title, string subtitle)
    {
        var stack = new StackPanel { Margin = new Thickness(0, 0, 0, 16) };
        stack.Children.Add(new TextBlock
        {
            Text = title,
            FontSize = 17,
            FontWeight = FontWeights.SemiBold,
            Foreground = InkPrimary
        });
        stack.Children.Add(new TextBlock
        {
            Text = subtitle,
            FontSize = 13,
            LineHeight = 20,
            Foreground = InkMuted,
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 4, 0, 0)
        });
        return stack;
    }

    private Border ChoiceCard(string tag, string title, string desc, string stackText, string cta, Action onClick, bool highlight)
    {
        var panel = new StackPanel();
        panel.Children.Add(new Border
        {
            Background = highlight ? BrandSoft : new SolidColorBrush(Color.FromRgb(241, 245, 249)),
            CornerRadius = new CornerRadius(10),
            Padding = new Thickness(9, 3, 9, 3),
            HorizontalAlignment = HorizontalAlignment.Left,
            Child = new TextBlock { Text = tag, FontSize = 11.5, FontWeight = FontWeights.SemiBold, Foreground = highlight ? BrandBlue : InkBody }
        });
        panel.Children.Add(new TextBlock
        {
            Text = title,
            FontSize = 15.5,
            FontWeight = FontWeights.SemiBold,
            Foreground = InkPrimary,
            Margin = new Thickness(0, 10, 0, 6)
        });
        panel.Children.Add(new TextBlock
        {
            Text = desc,
            FontSize = 12.8,
            LineHeight = 19,
            Foreground = InkBody,
            TextWrapping = TextWrapping.Wrap
        });
        panel.Children.Add(new Border
        {
            Background = BgCanvas,
            CornerRadius = new CornerRadius(8),
            Padding = new Thickness(10, 8, 10, 8),
            Margin = new Thickness(0, 10, 0, 12),
            Child = new TextBlock
            {
                Text = stackText,
                FontSize = 12,
                LineHeight = 18,
                Foreground = InkMuted,
                TextWrapping = TextWrapping.Wrap
            }
        });
        var btn = new Button
        {
            Content = cta,
            HorizontalAlignment = HorizontalAlignment.Left,
            Padding = new Thickness(12, 6, 12, 6),
            FontSize = 12.5,
            Background = highlight ? BrandBlue : BrandSoft,
            Foreground = highlight ? Brushes.White : BrandBlue,
            Cursor = System.Windows.Input.Cursors.Hand
        };
        btn.Click += (_, _) => onClick();
        panel.Children.Add(btn);

        return new Border
        {
            Background = Brushes.White,
            BorderBrush = highlight ? new SolidColorBrush(Color.FromRgb(147, 197, 253)) : BorderLine,
            BorderThickness = new Thickness(highlight ? 1.5 : 1),
            CornerRadius = new CornerRadius(12),
            Padding = new Thickness(18, 16, 18, 16),
            Child = panel
        };
    }

    private Border StepCard(int number, string title, IEnumerable<UIElement> items)
    {
        var outer = new StackPanel();
        var heading = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 0, 0, 10) };
        heading.Children.Add(new Border
        {
            Width = 24,
            Height = 24,
            CornerRadius = new CornerRadius(12),
            Background = BrandBlue,
            VerticalAlignment = VerticalAlignment.Center,
            Child = new TextBlock
            {
                Text = number.ToString(),
                FontSize = 12.5,
                FontWeight = FontWeights.Bold,
                Foreground = Brushes.White,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center
            }
        });
        heading.Children.Add(new TextBlock
        {
            Text = title,
            FontSize = 15,
            FontWeight = FontWeights.SemiBold,
            Foreground = InkPrimary,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(10, 0, 0, 0)
        });
        outer.Children.Add(heading);

        var content = new StackPanel { Margin = new Thickness(34, 0, 0, 0) };
        foreach (var item in items) content.Children.Add(item);
        outer.Children.Add(content);

        return new Border
        {
            Background = Brushes.White,
            BorderBrush = BorderLine,
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(12),
            Padding = new Thickness(18, 16, 18, 16),
            Margin = new Thickness(0, 0, 0, 14),
            Child = outer
        };
    }

    private Border CardBlock(string title, IEnumerable<UIElement> items)
    {
        var stack = new StackPanel();
        stack.Children.Add(new TextBlock
        {
            Text = title,
            FontSize = 15,
            FontWeight = FontWeights.SemiBold,
            Foreground = InkPrimary,
            Margin = new Thickness(0, 0, 0, 10)
        });
        foreach (var item in items) stack.Children.Add(item);
        return new Border
        {
            Background = Brushes.White,
            BorderBrush = BorderLine,
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(12),
            Padding = new Thickness(18, 16, 18, 16),
            Margin = new Thickness(0, 0, 0, 14),
            Child = stack
        };
    }

    private static UIElement Paragraph(string text) => new TextBlock
    {
        Text = text,
        FontSize = 13,
        LineHeight = 20,
        Foreground = InkBody,
        TextWrapping = TextWrapping.Wrap,
        Margin = new Thickness(0, 0, 0, 7)
    };

    private static UIElement SubHeading(string text) => new TextBlock
    {
        Text = text,
        FontSize = 13,
        FontWeight = FontWeights.SemiBold,
        Foreground = InkPrimary,
        Margin = new Thickness(0, 10, 0, 4)
    };

    private static UIElement BreadcrumbRow(string prefix, params string[] crumbs)
    {
        var panel = new WrapPanel { Margin = new Thickness(0, 0, 0, 9), VerticalAlignment = VerticalAlignment.Center };
        panel.Children.Add(new TextBlock
        {
            Text = prefix + "：",
            FontSize = 12.5,
            Foreground = InkMuted,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(0, 0, 4, 0)
        });
        for (int i = 0; i < crumbs.Length; i++)
        {
            if (i > 0)
            {
                panel.Children.Add(new TextBlock
                {
                    Text = "›",
                    FontSize = 13,
                    Foreground = InkMuted,
                    VerticalAlignment = VerticalAlignment.Center,
                    Margin = new Thickness(5, 0, 5, 0)
                });
            }
            panel.Children.Add(new Border
            {
                Background = new SolidColorBrush(Color.FromRgb(241, 245, 249)),
                BorderBrush = BorderLine,
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(6),
                Padding = new Thickness(8, 2, 8, 2),
                Child = new TextBlock { Text = crumbs[i], FontSize = 12, FontWeight = FontWeights.Medium, Foreground = InkPrimary }
            });
        }
        return panel;
    }

    private static UIElement InfoRow(string title, string badge, string detail)
    {
        var border = new Border
        {
            BorderBrush = new SolidColorBrush(Color.FromRgb(241, 245, 249)),
            BorderThickness = new Thickness(0, 0, 0, 1),
            Padding = new Thickness(0, 8, 0, 9)
        };
        var stack = new StackPanel();
        var top = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 0, 0, 4) };
        top.Children.Add(new TextBlock { Text = title, FontSize = 13.5, FontWeight = FontWeights.SemiBold, Foreground = InkPrimary, VerticalAlignment = VerticalAlignment.Center });
        top.Children.Add(new Border
        {
            Background = new SolidColorBrush(Color.FromRgb(241, 245, 249)),
            CornerRadius = new CornerRadius(6),
            Padding = new Thickness(7, 2, 7, 2),
            Margin = new Thickness(8, 0, 0, 0),
            Child = new TextBlock { Text = badge, FontSize = 11.5, Foreground = InkMuted }
        });
        stack.Children.Add(top);
        stack.Children.Add(new TextBlock { Text = detail, FontSize = 12.8, LineHeight = 19, Foreground = InkBody, TextWrapping = TextWrapping.Wrap });
        border.Child = stack;
        return border;
    }

    private UIElement CopyParam(string label, string value, bool copyable = true)
    {
        var grid = new Grid { Margin = new Thickness(0, 4, 0, 4) };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(168) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        grid.Children.Add(new TextBlock
        {
            Text = label,
            FontSize = 12.8,
            Foreground = InkMuted,
            VerticalAlignment = VerticalAlignment.Center
        });

        var codeBox = new Border
        {
            Background = copyable ? BgCanvas : Brushes.Transparent,
            BorderBrush = copyable ? BorderLine : Brushes.Transparent,
            BorderThickness = new Thickness(copyable ? 1 : 0),
            CornerRadius = new CornerRadius(7),
            Padding = new Thickness(copyable ? 10 : 2, 6, copyable ? 10 : 2, 6),
            Margin = new Thickness(6, 0, 8, 0),
            Child = new TextBlock
            {
                Text = value,
                FontFamily = copyable ? new FontFamily("Consolas") : FontFamily,
                FontSize = 12.5,
                FontWeight = copyable ? FontWeights.Normal : FontWeights.Medium,
                Foreground = InkPrimary,
                TextWrapping = copyable ? TextWrapping.NoWrap : TextWrapping.Wrap,
                TextTrimming = copyable ? TextTrimming.CharacterEllipsis : TextTrimming.None,
                ToolTip = value
            }
        };
        Grid.SetColumn(codeBox, 1);
        grid.Children.Add(codeBox);

        if (copyable)
        {
            var copyBtn = new Button
            {
                Content = "复制",
                MinWidth = 64,
                Padding = new Thickness(10, 5, 10, 5),
                FontSize = 12,
                Background = BrandSoft,
                Foreground = BrandBlue,
                Margin = new Thickness(0),
                Cursor = System.Windows.Input.Cursors.Hand
            };
            copyBtn.Click += (_, _) =>
            {
                try
                {
                    Clipboard.SetText(value);
                    copiedBanner.Text = $"✓ 已复制到剪贴板：{value}";
                    copyBtn.Content = "已复制";
                    copyBtn.Background = SuccessSoft;
                    copyBtn.Foreground = SuccessGreen;
                    var reset = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1.6) };
                    reset.Tick += (_, _) =>
                    {
                        reset.Stop();
                        copyBtn.Content = "复制";
                        copyBtn.Background = BrandSoft;
                        copyBtn.Foreground = BrandBlue;
                    };
                    reset.Start();
                }
                catch {}
            };
            Grid.SetColumn(copyBtn, 2);
            grid.Children.Add(copyBtn);
        }
        return grid;
    }

    private static UIElement Callout(string title, string text, bool isWarning)
    {
        var border = new Border
        {
            Background = isWarning ? WarnBg : BrandSoft,
            BorderBrush = isWarning ? WarnBorder : new SolidColorBrush(Color.FromRgb(191, 219, 254)),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(9),
            Padding = new Thickness(13, 10, 13, 10),
            Margin = new Thickness(0, 8, 0, 4)
        };
        var tb = new TextBlock { TextWrapping = TextWrapping.Wrap, FontSize = 12.5, LineHeight = 19, Foreground = isWarning ? WarnInk : InkBody };
        tb.Inlines.Add(new Run(title + "：") { FontWeight = FontWeights.SemiBold, Foreground = isWarning ? WarnInk : BrandBlue });
        tb.Inlines.Add(new Run(text));
        border.Child = tb;
        return border;
    }

    private static UIElement ActionLink(string label, string url)
    {
        var btn = new Button
        {
            Content = label + " ↗",
            HorizontalAlignment = HorizontalAlignment.Left,
            Padding = new Thickness(12, 6, 12, 6),
            Margin = new Thickness(0, 6, 0, 4),
            FontSize = 12.5,
            Background = new SolidColorBrush(Color.FromRgb(241, 245, 249)),
            Foreground = BrandBlue,
            Cursor = System.Windows.Input.Cursors.Hand
        };
        btn.Click += (_, _) =>
        {
            try { Process.Start(new ProcessStartInfo(url) { UseShellExecute = true }); } catch {}
        };
        return btn;
    }
}
