using System.Diagnostics;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Effects;
using System.Windows.Shapes;
using System.Windows.Threading;

namespace LingNote;

/// <summary>
/// Calm, speech-paced caption revealer with shown-prefix hard locking and monotonic utterance guard.
/// - Reveals text at a comfortable reading pace (~280-310ms per CJK char, ~85ms per English letter)
///   adapted smoothly to the speaker's live cadence.
/// - Hard-locks every character already shown on screen within an utterance so NMT re-translations
///   never rewrite or flash words the viewer is reading.
/// - Rejects out-of-order older utterance timestamps so captions never flash backward to a prior sentence.
/// </summary>
internal sealed class SmoothCaptionRevealer
{
    private const double DefaultSpeechUnitsPerSec=2.65; // ~375ms per CJK char / relaxed comfortable reading pace
    private const double HoldAfterCompleteSeconds=1.25; // Keep completed utterance readable for ~1.25s before switching
    private const double MaxQueueWaitSeconds=2.40;      // Cap queue wait so live captions never drift far behind

    private readonly Func<double> clock;
    private double utteranceStartSec;
    private double lastTickSec;
    private double completedAtSec=-1;
    private double measuredRate=DefaultSpeechUnitsPerSec;
    private double carryUnits;
    private bool showingPlaceholder;
    private string? pendingNextText;
    private double pendingNextId=-1;
    private double pendingQueuedAtSec=-1;

    internal string Displayed {get;private set;}="";
    internal string Target {get;private set;}="";
    internal double UtteranceId {get;private set;}=-1;
    internal bool SwitchedOnLastStep {get;private set;}
    internal bool IsPending=>!string.Equals(Displayed,Target,StringComparison.Ordinal)||pendingNextText!=null;

    internal SmoothCaptionRevealer(Func<double>? clockSeconds=null)
    {
        clock=clockSeconds??(()=>Stopwatch.GetTimestamp()/(double)Stopwatch.Frequency);
    }

    internal bool SetTarget(string next,bool immediate=false,double utteranceId=-1)
    {
        SwitchedOnLastStep=false;
        next=(next??"").Replace('\r',' ').Replace('\n',' ').Trim();

        if(immediate)
        {
            bool changed=Displayed!=next||Target!=next||pendingNextText!=null;
            Target=next;
            Displayed=next;
            UtteranceId=-1;
            carryUnits=0;
            completedAtSec=-1;
            pendingNextText=null;
            pendingNextId=-1;
            pendingQueuedAtSec=-1;
            showingPlaceholder=true;
            return changed;
        }

        if(next.Length==0) return false;

        // Monotonic guard: ignore stale updates from an older utterance so the bar never rolls back and flashes.
        double activeFloor=pendingNextId>=0?pendingNextId:UtteranceId;
        if(!showingPlaceholder&&activeFloor>=0&&utteranceId>=0&&utteranceId<activeFloor-0.5)
            return false;

        double now=clock();
        if(showingPlaceholder)
        {
            showingPlaceholder=false;
            Displayed="";
            Target="";
            UtteranceId=-1;
            completedAtSec=-1;
            pendingNextText=null;
            pendingNextId=-1;
            pendingQueuedAtSec=-1;
        }

        // If a next utterance is already queued waiting for the hold window, update it in-place when newer text arrives for it.
        if(pendingNextText!=null)
        {
            bool isForPending=pendingNextId>=0&&utteranceId>=0
                ?Math.Abs(utteranceId-pendingNextId)<0.85
                :next.StartsWith(pendingNextText,StringComparison.Ordinal)||CommonPrefixLength(pendingNextText,next)>=2;
            if(isForPending)
            {
                pendingNextText=next;
                if(utteranceId>=0) pendingNextId=utteranceId;
                return false;
            }
            // A third utterance arrived while waiting: immediately commit the latest one so we don't fall behind.
            return SwitchToUtterance(next,utteranceId,now);
        }

        bool sameUtterance=IsSameUtterance(next,utteranceId);
        if(!sameUtterance)
        {
            // Give the viewer time to finish reading the current utterance before switching to the next paragraph.
            bool stillRevealing=Displayed.Length<Target.Length;
            bool recentlyFinished=completedAtSec>=0&&(now-completedAtSec)<HoldAfterCompleteSeconds;
            if(Displayed.Length>0&&(stillRevealing||recentlyFinished))
            {
                pendingNextText=next;
                pendingNextId=utteranceId;
                pendingQueuedAtSec=now;
                return false;
            }
            return SwitchToUtterance(next,utteranceId,now);
        }

        if(UtteranceId<0&&utteranceId>=0) UtteranceId=utteranceId;
        if(Displayed.Length==0)
            return SwitchToUtterance(next,utteranceId,now,markSwitch:false);

        // Sliding window tail ("…...") alignment for extraordinarily long unbroken utterances
        if(next.StartsWith('…')&&!Displayed.StartsWith('…')&&Displayed.Length>4)
        {
            string body=next[1..];
            int anchorLen=Math.Min(6,body.Length);
            if(anchorLen>=4)
            {
                int idx=Displayed.IndexOf(body[..anchorLen],StringComparison.Ordinal);
                if(idx>=0)
                {
                    int matched=CommonPrefixLength(Displayed[idx..],body);
                    int alignedLen=ClampSurrogateBoundary(next,Math.Min(next.Length,1+matched));
                    Displayed=next[..alignedLen];
                    Target=next;
                    if(Displayed.Length<Target.Length) completedAtSec=-1;
                    return true;
                }
            }
        }

        // Keep full, accurate translation intact (never garble/drop words via fuzzy stitching).
        // When context refines earlier wording in the same utterance, preserve current reveal progress cleanly without restarting from char 0.
        bool exactContinuation=next.StartsWith(Displayed,StringComparison.Ordinal);
        Target=next;
        if(Displayed.Length<Target.Length) completedAtSec=-1;
        double arrivalElapsed=Math.Max(0.75,now-utteranceStartSec);
        double instantRate=Math.Clamp(MeasureUnits(Target)/arrivalElapsed,2.3,4.0);
        measuredRate=measuredRate*0.50+instantRate*0.50;

        if(exactContinuation) return false;

        int keep=ClampSurrogateBoundary(next,Math.Min(next.Length,Displayed.Length));
        string synced=next[..keep];
        bool updated=!string.Equals(synced,Displayed,StringComparison.Ordinal);
        Displayed=synced;
        if(Displayed.Length<Target.Length) completedAtSec=-1;
        return updated;
    }

    private bool SwitchToUtterance(string next,double utteranceId,double now,bool markSwitch=true)
    {
        bool hadPrevious=Displayed.Length>0;
        UtteranceId=utteranceId;
        // Compensate for the lead-in audio duration already spoken before the first chunk arrived
        utteranceStartSec=now-Math.Max(0.60,MeasureUnits(next)/DefaultSpeechUnitsPerSec);
        lastTickSec=now;
        completedAtSec=-1;
        measuredRate=DefaultSpeechUnitsPerSec;
        pendingNextText=null;
        pendingNextId=-1;
        pendingQueuedAtSec=-1;
        Displayed="";
        Target=next;
        carryUnits=FirstStepSeedUnits(next);
        Advance(0);
        SwitchedOnLastStep=markSwitch&&hadPrevious;
        return true;
    }

    internal bool Advance(double? explicitDtSeconds=null)
    {
        SwitchedOnLastStep=false;
        double now=clock();
        double dt=explicitDtSeconds??Math.Clamp(now-lastTickSec,0.0,0.25);
        lastTickSec=now;

        if(Displayed.Length>=Target.Length)
        {
            carryUnits=0;
            if(completedAtSec<0&&Displayed.Length>0) completedAtSec=now;
            if(!string.Equals(Displayed,Target,StringComparison.Ordinal))
            {
                Displayed=Target;
                return true;
            }
            if(pendingNextText!=null)
            {
                bool holdElapsed=completedAtSec<0||(now-completedAtSec)>=HoldAfterCompleteSeconds;
                bool maxWaitReached=(now-pendingQueuedAtSec)>=MaxQueueWaitSeconds;
                bool nextGrewLong=MeasureUnits(pendingNextText)>=26.0;
                if(holdElapsed||maxWaitReached||nextGrewLong)
                    return SwitchToUtterance(pendingNextText,pendingNextId,now);
            }
            return false;
        }

        if(pendingNextText!=null&&(now-pendingQueuedAtSec)>=MaxQueueWaitSeconds)
            return SwitchToUtterance(pendingNextText,pendingNextId,now);

        if(dt>0)
        {
            double backlogUnits=MeasureUnits(Target.AsSpan(Displayed.Length));

            // Relaxed, steady reading cadence (~350-385ms/CJK char normally, gentle cap on long chunks).
            double effectiveRate=backlogUnits<=2.0?measuredRate*0.88
                :backlogUnits<=8.0?measuredRate
                :backlogUnits<=18.0?Math.Max(measuredRate*1.15,3.6)
                :Math.Max(backlogUnits/3.0,4.4);

            // If the next utterance is queued, gently finish the tail of the current utterance so it can hold and hand off cleanly.
            if(pendingNextText!=null)
                effectiveRate=Math.Max(effectiveRate,4.6);

            carryUnits+=dt*effectiveRate;
        }

        int pos=Displayed.Length;
        bool advanced=false;
        while(pos<Target.Length)
        {
            int charLen=char.IsHighSurrogate(Target[pos])&&pos+1<Target.Length?2:1;
            double cost=CharUnits(Target[pos]);
            if(carryUnits<cost) break;
            carryUnits-=cost;
            pos+=charLen;
            advanced=true;

            // Attach immediate trailing punctuation or single word-ending space so punctuation never stutters on a separate beat.
            while(pos<Target.Length&&IsTrailingAttachment(Target,pos))
                pos++;
        }

        if(pos>=Target.Length)
        {
            carryUnits=0;
            completedAtSec=now;
        }
        if(advanced) Displayed=Target[..pos];
        return advanced;
    }

    private bool IsSameUtterance(string next,double utteranceId)
    {
        if(Displayed.Length==0&&Target.Length==0) return true;
        if(UtteranceId>=0&&utteranceId>=0)
            return Math.Abs(utteranceId-UtteranceId)<0.85;

        if(next.StartsWith(Displayed,StringComparison.Ordinal)||Displayed.StartsWith(next,StringComparison.Ordinal))
            return true;
        if(next.StartsWith('…')&&Displayed.Length>4)
        {
            string body=next[1..];
            int anchorLen=Math.Min(6,body.Length);
            if(anchorLen>=4&&Displayed.Contains(body[..anchorLen],StringComparison.Ordinal))
                return true;
        }

        int lcp=CommonPrefixLength(Displayed,next);
        if(lcp>=2) return true;

        string headA=Displayed.Length>14?Displayed[..14]:Displayed;
        string headB=next.Length>16?next[..16]:next;
        if(headA.Length>=3&&headB.Length>=3)
        {
            int shared=0;
            foreach(char c in headA)
                if(!char.IsWhiteSpace(c)&&headB.Contains(c)) shared++;
            if((double)shared/headA.Length>=0.60) return true;
        }
        return false;
    }

    /// <summary>
    /// Preserves <paramref name="locked"/> verbatim and appends only the newly translated/recognized continuation from <paramref name="candidate"/>.
    /// </summary>
    internal static string StitchLockedPrefix(string locked,string previousTarget,string candidate)
    {
        if(locked.Length==0) return candidate;
        if(candidate.StartsWith(locked,StringComparison.Ordinal)) return candidate;
        if(locked.StartsWith(candidate,StringComparison.Ordinal)) return locked;

        int winStart=Math.Max(0,locked.Length-6);
        int winEnd=Math.Min(candidate.Length,locked.Length+9);
        if(winEnd>winStart)
        {
            string window=candidate[winStart..winEnd];

            // 1. Multi-char suffix anchor of locked text (len 4 down to 2)
            for(int len=Math.Min(4,locked.Length);len>=2;len--)
            {
                string anchor=locked[(locked.Length-len)..];
                int bestCut=-1;
                int bestDist=int.MaxValue;
                int searchFrom=0;
                while(searchFrom<=window.Length-len)
                {
                    int rel=window.IndexOf(anchor,searchFrom,StringComparison.Ordinal);
                    if(rel<0) break;
                    int absCut=winStart+rel+len;
                    int dist=Math.Abs(absCut-locked.Length);
                    if(dist<bestDist) { bestDist=dist; bestCut=absCut; }
                    searchFrom=rel+1;
                }
                if(bestCut>=0)
                    return locked+candidate[bestCut..];
            }

            // 2. Pending-head bridge anchor: match the next 2+ unrevealed chars from previousTarget
            if(previousTarget.Length>=locked.Length+2&&previousTarget.StartsWith(locked,StringComparison.Ordinal))
            {
                int bridgeLen=Math.Min(3,previousTarget.Length-locked.Length);
                for(int len=bridgeLen;len>=2;len--)
                {
                    string bridge=previousTarget.Substring(locked.Length,len);
                    int rel=window.IndexOf(bridge,StringComparison.Ordinal);
                    if(rel>=0)
                    {
                        int absStart=winStart+rel;
                        return locked+candidate[absStart..];
                    }
                }
            }

            // 3. Single-char tail anchor
            char tailChar=locked[^1];
            if(!char.IsWhiteSpace(tailChar))
            {
                int bestCut=-1;
                int bestDist=int.MaxValue;
                for(int i=Math.Max(0,locked.Length-4);i<Math.Min(candidate.Length,locked.Length+5);i++)
                {
                    if(candidate[i]==tailChar)
                    {
                        int dist=Math.Abs((i+1)-locked.Length);
                        if(dist<bestDist) { bestDist=dist; bestCut=i+1; }
                    }
                }
                if(bestCut>=0)
                    return locked+candidate[bestCut..];
            }

            // 4. Penultimate-char anchor with 1-char synonym substitution skip
            if(locked.Length>=2&&!char.IsWhiteSpace(locked[^2]))
            {
                char prevChar=locked[^2];
                for(int i=Math.Max(0,locked.Length-4);i<Math.Min(candidate.Length-1,locked.Length+4);i++)
                {
                    if(candidate[i]==prevChar)
                    {
                        int cut=Math.Min(candidate.Length,i+2);
                        return locked+candidate[cut..];
                    }
                }
            }
        }

        // 5. Full structural rephrase fallback: never rewrite locked text; only append genuine new length or terminal punctuation.
        double lockedUnits=MeasureUnits(locked);
        double candidateUnits=MeasureUnits(candidate);
        if(candidateUnits<=lockedUnits+1.6)
        {
            if(candidate.Length>0&&IsSentenceEndPunct(candidate[^1])&&!IsSentenceEndPunct(locked[^1]))
                return locked+candidate[^1];
            return locked;
        }

        int unitCut=IndexAtUnits(candidate,lockedUnits);
        return unitCut<candidate.Length?locked+candidate[unitCut..]:locked;
    }

    internal static double MeasureUnits(ReadOnlySpan<char> span)
    {
        double sum=0;
        for(int i=0;i<span.Length;i++)
            if(!IsTrailingAttachmentChar(span[i]))
                sum+=CharUnits(span[i]);
        return sum;
    }

    private static double FirstStepSeedUnits(string text)
    {
        if(text.Length==0) return 0;
        return Math.Max(0.35,CharUnits(text[0])+0.05);
    }

    private static double CharUnits(char c)
    {
        if(IsTrailingAttachmentChar(c)) return 0.0;
        if(c<=127)
            return char.IsDigit(c)?0.45:0.30;
        return 1.0;
    }

    private static int IndexAtUnits(string text,double targetUnits)
    {
        double acc=0;
        int i=0;
        while(i<text.Length&&acc<targetUnits)
        {
            acc+=CharUnits(text[i]);
            i+=char.IsHighSurrogate(text[i])&&i+1<text.Length?2:1;
        }
        if(i>0&&i<text.Length&&IsAsciiWordChar(text[i-1])&&IsAsciiWordChar(text[i]))
        {
            while(i<text.Length&&IsAsciiWordChar(text[i])) i++;
        }
        return ClampSurrogateBoundary(text,i);
    }

    private static bool IsAsciiWordChar(char c)=>c<=127&&(char.IsLetterOrDigit(c)||c=='\''||c=='-');

    private static bool IsTrailingAttachment(string text,int pos)
    {
        char c=text[pos];
        if(c==' ') return pos==0||text[pos-1]!=' ';
        return IsTrailingAttachmentChar(c)&&c!=' ';
    }

    private static bool IsTrailingAttachmentChar(char c)=>
        c is ' ' or '，' or '。' or '、' or '？' or '！' or '；' or '：' or ',' or '.' or '?' or '!' or ';' or ':' or '”' or '’' or ')' or '）';

    private static bool IsSentenceEndPunct(char c)=>
        c is '。' or '？' or '！' or '.' or '?' or '!';

    private static int CommonPrefixLength(string a,string b)
    {
        int limit=Math.Min(a.Length,b.Length);
        int i=0;
        while(i<limit&&a[i]==b[i]) i++;
        return i;
    }

    private static int ClampSurrogateBoundary(string text,int length)
    {
        if(length>0&&length<text.Length&&char.IsHighSurrogate(text[length-1]))
            return length+1;
        return length;
    }
}

/// <summary>
/// Sleek translucent floating subtitle bar with calm speech-paced character reveal,
/// shown-prefix anti-flash locking, auto-hide hover toolbar, and fixed-height layout stability.
/// </summary>
internal sealed class DesktopCaptionWindow : Window
{
    private static readonly SolidColorBrush DotIdle=FreezeBrush(Color.FromRgb(148,163,184));
    private static readonly SolidColorBrush DotActive=FreezeBrush(Color.FromRgb(52,211,153));
    private static readonly SolidColorBrush DotTranslating=FreezeBrush(Color.FromRgb(56,189,248));

    private readonly Border surface;
    private readonly Ellipse statusDot=new() {Width=7,Height=7,VerticalAlignment=VerticalAlignment.Center,Margin=new Thickness(0,0,7,0)};
    private readonly TextBlock statusLabel=new() {FontSize=11,VerticalAlignment=VerticalAlignment.Center};
    private readonly StackPanel hoverToolbar=new() {Orientation=Orientation.Horizontal,VerticalAlignment=VerticalAlignment.Center,Opacity=0,IsHitTestVisible=false};
    private readonly TextBlock originalCaption;
    private readonly TextBlock caption;
    private readonly SmoothCaptionRevealer mainRevealer=new();
    private readonly SmoothCaptionRevealer originalRevealer=new();
    private readonly DispatcherTimer revealTimer=new() {Interval=TimeSpan.FromMilliseconds(30)};
    private readonly Button bilingualBtn;
    private readonly Button themeBtn;
    private bool darkTheme=false;
    private bool bilingualOn=true;
    private int currentFontSize;
    private double anchorBottom;
    private bool anchored;

    internal Action<int>? FontSizeRequested {get;set;}
    internal Action<bool>? BilingualToggled {get;set;}

    private static SolidColorBrush FreezeBrush(Color color)
    {
        var brush=new SolidColorBrush(color);
        brush.Freeze();
        return brush;
    }

    internal DesktopCaptionWindow(Window main,int fontSize,bool bilingual=true)
    {
        currentFontSize=Preferences.NormalizeDesktopCaptionFontSize(fontSize);
        bilingualOn=bilingual;

        originalCaption=new TextBlock
        {
            FontWeight=FontWeights.Normal,
            TextWrapping=TextWrapping.Wrap,
            TextTrimming=TextTrimming.CharacterEllipsis,
            VerticalAlignment=VerticalAlignment.Top,
            Visibility=Visibility.Collapsed,
            Margin=new Thickness(0,0,0,4)
        };
        caption=new TextBlock
        {
            FontWeight=FontWeights.SemiBold,
            TextWrapping=TextWrapping.Wrap,
            TextTrimming=TextTrimming.CharacterEllipsis,
            VerticalAlignment=VerticalAlignment.Top
        };

        Title="LingNote 桌面字幕";
        WindowStyle=WindowStyle.None;
        ResizeMode=ResizeMode.NoResize;
        AllowsTransparency=true;
        Background=Brushes.Transparent;
        Topmost=true;
        ShowInTaskbar=false;
        ShowActivated=false;
        SizeToContent=SizeToContent.Height;
        Width=820;

        SetCaptionFontSize(currentFontSize);
        AutomationProperties.SetName(caption,"桌面字幕正文");

        var leftStatus=new StackPanel {Orientation=Orientation.Horizontal,VerticalAlignment=VerticalAlignment.Center};
        leftStatus.Children.Add(statusDot);
        leftStatus.Children.Add(statusLabel);

        var fontDown=ToolbarButton("A-","缩小字幕字号");
        fontDown.Click+=(_,_)=>StepFontSize(-1);
        var fontUp=ToolbarButton("A+","放大字幕字号");
        fontUp.Click+=(_,_)=>StepFontSize(+1);
        bilingualBtn=ToolbarButton(bilingualOn?"双语":"单语","切换双语 / 单语显示");
        bilingualBtn.Click+=(_,_)=>
        {
            bilingualOn=!bilingualOn;
            bilingualBtn.Content=bilingualOn?"双语":"单语";
            BilingualToggled?.Invoke(bilingualOn);
        };
        themeBtn=ToolbarButton("☀","切换深色 / 浅色字幕样式");
        themeBtn.Click+=(_,_)=>
        {
            darkTheme=!darkTheme;
            ApplyGlassTheme();
        };
        var close=ToolbarButton("×","关闭桌面字幕");
        AutomationProperties.SetName(close,"关闭桌面字幕");
        close.Click+=(_,_)=>Close();

        hoverToolbar.Children.Add(fontDown);
        hoverToolbar.Children.Add(fontUp);
        hoverToolbar.Children.Add(bilingualBtn);
        hoverToolbar.Children.Add(themeBtn);
        hoverToolbar.Children.Add(close);

        var headerBar=new DockPanel {Margin=new Thickness(0,0,0,4),Height=20};
        DockPanel.SetDock(hoverToolbar,Dock.Right);
        headerBar.Children.Add(hoverToolbar);
        headerBar.Children.Add(leftStatus);

        var textStack=new StackPanel();
        textStack.Children.Add(headerBar);
        textStack.Children.Add(originalCaption);
        textStack.Children.Add(caption);

        surface=new Border
        {
            CornerRadius=new CornerRadius(14),
            Padding=new Thickness(18,10,16,13),
            BorderThickness=new Thickness(1),
            Margin=new Thickness(18,12,18,22),
            Child=textStack,
            Cursor=Cursors.SizeAll,
            Effect=new DropShadowEffect {BlurRadius=14,ShadowDepth=3,Opacity=0.22,Color=Colors.Black}
        };
        surface.MouseLeftButtonDown+=Drag;
        Content=surface;

        ApplyGlassTheme();
        revealTimer.Tick+=OnRevealTick;
        Closed+=(_,_)=>revealTimer.Stop();

        MouseEnter+=(_,_)=>{ hoverToolbar.Opacity=1; hoverToolbar.IsHitTestVisible=true; };
        MouseLeave+=(_,_)=>{ hoverToolbar.Opacity=0; hoverToolbar.IsHitTestVisible=false; };
        KeyDown+=(_,e)=>{if(e.Key==Key.Escape)Close();};
        Loaded+=(_,_)=>
        {
            var screen=System.Windows.Forms.Screen.FromHandle(new WindowInteropHelper(main).Handle).WorkingArea;
            var dpi=VisualTreeHelper.GetDpi(this);
            Width=Math.Min(820,screen.Width/dpi.DpiScaleX-32);
            Left=screen.Left/dpi.DpiScaleX+(screen.Width/dpi.DpiScaleX-Width)/2;
            anchorBottom=screen.Bottom/dpi.DpiScaleY-52;
            Top=anchorBottom-ActualHeight;
            anchored=true;
        };
        SizeChanged+=(_,e)=>
        {
            if(anchored&&e.HeightChanged&&Math.Abs(e.NewSize.Height-e.PreviousSize.Height)>0.5)
                Top=Math.Max(8,anchorBottom-e.NewSize.Height);
        };
    }

    private void OnRevealTick(object? sender,EventArgs e)
    {
        if(mainRevealer.Advance())
        {
            caption.Text=mainRevealer.Displayed;
            if(mainRevealer.SwitchedOnLastStep) PlaySoftFadeIn(caption);
        }
        if(originalRevealer.Advance())
        {
            originalCaption.Text=originalRevealer.Displayed;
            if(originalRevealer.SwitchedOnLastStep) PlaySoftFadeIn(originalCaption);
        }
        if(!mainRevealer.IsPending&&!originalRevealer.IsPending) revealTimer.Stop();
    }

    private static void PlaySoftFadeIn(UIElement element)
    {
        var anim=new DoubleAnimation(0.32,1.0,TimeSpan.FromMilliseconds(240))
        {
            EasingFunction=new CubicEase {EasingMode=EasingMode.EaseOut}
        };
        element.BeginAnimation(OpacityProperty,anim);
    }

    private Button ToolbarButton(string label,string tip) => new()
    {
        Content=label,
        ToolTip=tip,
        FontSize=11,
        FontWeight=FontWeights.Medium,
        MinWidth=24,
        Height=20,
        Padding=new Thickness(6,0,6,0),
        Margin=new Thickness(4,0,0,0),
        BorderThickness=new Thickness(0),
        Cursor=Cursors.Hand
    };

    private void StepFontSize(int delta)
    {
        int[] sizes=Preferences.DesktopCaptionFontSizes;
        int idx=Array.IndexOf(sizes,currentFontSize);
        if(idx<0) idx=2;
        int next=sizes[Math.Clamp(idx+delta,0,sizes.Length-1)];
        if(next==currentFontSize) return;
        SetCaptionFontSize(next);
        FontSizeRequested?.Invoke(next);
    }

    private void ApplyGlassTheme()
    {
        if(darkTheme)
        {
            surface.Background=new SolidColorBrush(Color.FromArgb(228,18,22,31));
            surface.BorderBrush=new SolidColorBrush(Color.FromArgb(46,255,255,255));
            originalCaption.Foreground=new SolidColorBrush(Color.FromArgb(215,172,184,204));
            caption.Foreground=new SolidColorBrush(Color.FromRgb(248,250,252));
            statusLabel.Foreground=new SolidColorBrush(Color.FromArgb(165,172,184,204));
            themeBtn.Content="☀";
            foreach(Button b in hoverToolbar.Children.OfType<Button>())
            {
                b.Background=new SolidColorBrush(Color.FromArgb(36,255,255,255));
                b.Foreground=new SolidColorBrush(Color.FromRgb(230,236,245));
            }
        }
        else
        {
            surface.Background=new SolidColorBrush(Color.FromArgb(242,252,253,255));
            surface.BorderBrush=new SolidColorBrush(Color.FromArgb(40,15,23,42));
            originalCaption.Foreground=new SolidColorBrush(Color.FromRgb(100,116,139));
            caption.Foreground=new SolidColorBrush(Color.FromRgb(15,23,42));
            statusLabel.Foreground=new SolidColorBrush(Color.FromRgb(100,116,139));
            themeBtn.Content="☾";
            foreach(Button b in hoverToolbar.Children.OfType<Button>())
            {
                b.Background=new SolidColorBrush(Color.FromArgb(18,15,23,42));
                b.Foreground=new SolidColorBrush(Color.FromRgb(30,41,59));
            }
        }
    }

    private void Drag(object sender,MouseButtonEventArgs e)
    {
        if(e.LeftButton!=MouseButtonState.Pressed) return;
        DragMove();
        anchorBottom=Top+ActualHeight;
    }

    internal void Update(string text,string state,string message,string? original=null,bool reserveBilingualSlot=false,
        double utteranceSeconds=-1,double originalUtteranceSeconds=-1)
    {
        AutomationProperties.SetHelpText(caption,state);
        string displayState=string.IsNullOrWhiteSpace(state)?"实时字幕":state;
        if(statusLabel.Text!=displayState) statusLabel.Text=displayState;
        Brush nextDot=state.Contains("暂停")?DotIdle
            :state.Contains("识别")?DotActive
            :state.Contains("翻译")?DotTranslating
            :DotIdle;
        if(!ReferenceEquals(statusDot.Fill,nextDot)) statusDot.Fill=nextDot;

        bool isPlaceholder=string.IsNullOrEmpty(text);
        if(isPlaceholder) text=message.Length>0?message:state=="已暂停"?"录音已暂停":"正在聆听…";
        string displayMain=CompactTailByWidth(text,142);
        if(mainRevealer.SetTarget(displayMain,immediate:isPlaceholder,utteranceId:utteranceSeconds)&&
           caption.Text!=mainRevealer.Displayed)
        {
            caption.Text=mainRevealer.Displayed;
            if(mainRevealer.SwitchedOnLastStep) PlaySoftFadeIn(caption);
        }

        string cleanOriginal=original?.Trim()??"";
        bool hasDistinctOriginal=bilingualOn&&cleanOriginal.Length>0&&!string.Equals(cleanOriginal,text.Trim(),StringComparison.Ordinal);
        var origVis=bilingualOn&&(reserveBilingualSlot||hasDistinctOriginal)?Visibility.Visible:Visibility.Collapsed;
        if(originalCaption.Visibility!=origVis) originalCaption.Visibility=origVis;

        string displayOrig=hasDistinctOriginal?CompactTailByWidth(cleanOriginal,136):"";
        if(originalRevealer.SetTarget(displayOrig,immediate:!hasDistinctOriginal,utteranceId:originalUtteranceSeconds)&&
           originalCaption.Text!=originalRevealer.Displayed)
        {
            originalCaption.Text=originalRevealer.Displayed;
        }

        if(mainRevealer.IsPending||originalRevealer.IsPending)
        {
            if(!revealTimer.IsEnabled) revealTimer.Start();
        }
        else if(revealTimer.IsEnabled)
        {
            revealTimer.Stop();
        }
    }

    internal void SetCaptionFontSize(int fontSize)
    {
        currentFontSize=Preferences.NormalizeDesktopCaptionFontSize(fontSize);
        originalCaption.FontSize=Math.Max(12,currentFontSize-3);
        originalCaption.LineHeight=originalCaption.FontSize*1.32;
        originalCaption.Height=Math.Ceiling(originalCaption.LineHeight*2+2);

        caption.FontSize=currentFontSize+2;
        caption.LineHeight=caption.FontSize*1.38;
        caption.Height=Math.Ceiling(caption.LineHeight*2+2);
    }

    internal static string CompactTailByWidth(string text,int maxVisualWidth)
    {
        string trimmed=text.Replace('\r',' ').Replace('\n',' ').Trim();
        int width=0;
        int start=trimmed.Length;
        while(start>0)
        {
            int w=trimmed[start-1]>127?2:1;
            if(width+w>maxVisualWidth) break;
            width+=w;
            start--;
        }
        if(start==0) return trimmed;
        int boundary=trimmed.IndexOfAny([' ','，','。',',','.','？','?','！','!','；',';'],start,Math.Min(12,trimmed.Length-start));
        if(boundary>start&&boundary<trimmed.Length-8) start=boundary+1;
        return "…"+trimmed[start..].TrimStart();
    }

    internal static string CompactTail(string text,int maxChars)
    {
        string trimmed=text.Replace('\r',' ').Replace('\n',' ').Trim();
        if(trimmed.Length<=maxChars) return trimmed;
        int start=trimmed.Length-maxChars;
        int boundary=trimmed.IndexOfAny([' ','，','。',',','.','？','?','！','!','；',';'],start,Math.Min(16,trimmed.Length-start));
        if(boundary>start&&boundary<trimmed.Length-8) start=boundary+1;
        return "…"+trimmed[start..].TrimStart();
    }
}
