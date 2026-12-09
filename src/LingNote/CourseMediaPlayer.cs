using System.Diagnostics;
using System.Windows.Threading;
using LibVLCSharp.Shared;
using LibVLCSharp.WPF;

namespace LingNote;

internal sealed class CourseMediaPlayer : IDisposable
{
    private readonly Dispatcher dispatcher;
    private readonly CancellationTokenSource lifetime=new();
    private LibVLC? engine;
    private MediaPlayer? player;
    private Media? media;
    private double savedPosition;
    private double rate=1;
    private double anchorPosition;
    private long anchorTime;
    private long observedMediaTime=-1;
    private bool started,starting,playing,buffering,disposed;

    internal VideoView View { get; }=new();
    internal bool Muted { get; set; }
    internal double Duration { get; private set; }
    internal double Position
    {
        get
        {
            if(!playing||starting||buffering||player==null) return savedPosition;
            long now=Stopwatch.GetTimestamp();
            long measured=player.Time;
            double estimate=anchorPosition+Math.Min(.35,Stopwatch.GetElapsedTime(anchorTime,now).TotalSeconds)*rate;
            if(measured>=0&&measured!=observedMediaTime)
            {
                observedMediaTime=measured;
                double nativePosition=measured/1000d;
                // VLC updates its clock in batches. Interpolate between batches and
                // reconcile against the actual player clock instead of accumulating drift.
                estimate=Math.Max(nativePosition,Math.Min(estimate,nativePosition+.028*rate));
                anchorPosition=estimate;
                anchorTime=now;
            }
            return Duration>0?Math.Min(Duration,estimate):estimate;
        }
    }
    internal event Action? Ended;
    internal event Action<string>? Failed;

    internal CourseMediaPlayer(Dispatcher dispatcher) => this.dispatcher=dispatcher;

    internal async Task Open(string path)
    {
        var token=lifetime.Token;
        engine=new LibVLC("--no-video-title-show","--no-spu","--no-sub-autodetect-file","--no-osd");
        player=new MediaPlayer(engine) { Mute=Muted };
        View.MediaPlayer=player;
        player.Playing+=(_,_)=>Post(()=>
        {
            if(!starting) return;
            player.SetRate((float)rate);
            if(savedPosition>0) player.Time=(long)Math.Round(savedPosition*1000);
            Anchor(savedPosition);
            starting=false;
        });
        player.Buffering+=(_,args)=>Post(()=>
        {
            bool waiting=args.Cache<100;
            if(waiting==buffering) return;
            if(waiting) savedPosition=Position;
            else Anchor(savedPosition);
            buffering=waiting;
        });
        player.LengthChanged+=(_,args)=>Post(()=>Duration=Math.Max(0,args.Length/1000d));
        player.EndReached+=(_,_)=>Post(()=>
        {
            savedPosition=Duration;
            started=starting=playing=buffering=false;
            Ended?.Invoke();
        });
        player.EncounteredError+=(_,_)=>Post(()=>
        {
            started=starting=playing=buffering=false;
            Failed?.Invoke("无法播放这个媒体文件。请选择可播放的本地课程音频或视频。");
        });
        media=new Media(engine,path,FromType.FromPath);
        await media.Parse(timeout:5000,cancellationToken:token);
        token.ThrowIfCancellationRequested();
        Duration=Math.Max(0,media.Duration/1000d);
    }

    internal void Play(double newRate)
    {
        if(player==null||media==null) return;
        rate=newRate;
        player.Mute=Muted;
        Anchor(savedPosition);
        playing=true;
        if(started)
        {
            player.SetPause(false);
            player.SetRate((float)rate);
            return;
        }
        starting=started=true;
        if(!player.Play(media))
        {
            starting=started=playing=false;
            Failed?.Invoke("无法开始播放课程媒体。");
        }
    }

    internal void Pause()
    {
        savedPosition=Position;
        playing=false;
        if(started) player?.SetPause(true);
    }

    internal void Seek(double seconds)
    {
        savedPosition=seconds;
        if(started&&!starting&&player!=null) player.Time=(long)Math.Round(seconds*1000);
        Anchor(seconds);
    }

    internal void SetRate(double value)
    {
        var position=Position;
        rate=value;
        if(started&&!starting) player?.SetRate((float)rate);
        Anchor(position);
    }

    private void Anchor(double position)
    {
        anchorPosition=position;
        anchorTime=Stopwatch.GetTimestamp();
        observedMediaTime=player?.Time??-1;
    }

    private void Post(Action action)=>dispatcher.BeginInvoke(()=>
    {
        if(!disposed) action();
    });

    public void Dispose()
    {
        if(disposed) return;
        disposed=true;
        lifetime.Cancel();
        View.MediaPlayer=null;
        player?.Stop();
        player?.Dispose();
        media?.Dispose();
        engine?.Dispose();
        lifetime.Dispose();
    }
}
