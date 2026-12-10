using System.Threading.Channels;
using NAudio.Wave;

namespace LingNote;

internal sealed record CaptionSegment(double Start, double End, string Text, string Language);
internal sealed record CaptionLine(double Seconds, string Text, string? Translation = null);
internal sealed record CaptionUpdate(IReadOnlyList<CaptionLine> Final, CaptionLine? Draft, bool Waiting, bool Delayed = false);

internal sealed class LiveCaptionSession
{
    private readonly record struct RawChunk(WaveFormat Format, byte[] Bytes, double Seconds);
    private readonly Channel<RawChunk> incoming = Channel.CreateBounded<RawChunk>(new BoundedChannelOptions(1024) { FullMode = BoundedChannelFullMode.DropOldest });
    private readonly CancellationTokenSource cancellation = new();
    private readonly Task worker;
    private readonly IStreamingAsrBackend backend;

    internal string EngineName => backend.DisplayName;
    internal bool ProvidesNativeTranslation => backend.ProvidesNativeTranslation;

    internal LiveCaptionSession(Preferences prefs, Transcriber transcriber, string language,
        Action<CaptionUpdate> update, Action<string> error, bool translateToEnglish = false, string? targetLanguage = null,
        string? sceneId = null, string? audioInputMode = null)
        : this(StreamingAsrRouter.Create(prefs, transcriber, language, translateToEnglish, targetLanguage, sceneId, audioInputMode), update, error)
    {
    }

    internal LiveCaptionSession(Transcriber transcriber, string language,
        Action<CaptionUpdate> update, Action<string> error, bool translateToEnglish = false)
        : this(new SherpaTwoPassStreamingBackend(language, []), update, error)
    {
        _ = transcriber;
        _ = translateToEnglish;
    }

    internal LiveCaptionSession(IStreamingAsrBackend backend, Action<CaptionUpdate> update, Action<string> error)
    {
        this.backend = backend;
        backend.Updated += update;
        backend.Faulted += error;
        worker = Task.Run(async () =>
        {
            try { await RunAsync(cancellation.Token).ConfigureAwait(false); }
            catch (OperationCanceledException) when (cancellation.IsCancellationRequested) {}
            catch (Exception ex) { error(ex.Message); }
        });
    }

    internal void Push(WaveFormat waveFormat, byte[] bytes, int offset, int count, double seconds)
    {
        if (count <= 0 || cancellation.IsCancellationRequested) return;
        var copy = new byte[count];
        Buffer.BlockCopy(bytes, offset, copy, 0, count);
        incoming.Writer.TryWrite(new RawChunk(waveFormat, copy, seconds));
    }

    internal async Task StopAsync()
    {
        incoming.Writer.TryComplete();
        cancellation.Cancel();
        try { await worker.ConfigureAwait(false); } catch {}
        await backend.DisposeAsync().ConfigureAwait(false);
        cancellation.Dispose();
    }

    private async Task RunAsync(CancellationToken ct)
    {
        await backend.StartAsync(ct).ConfigureAwait(false);
        var resampler = new StreamingMono16kResampler();
        var pending = new List<float>(2560);
        double pendingStart = 0;
        const int targetChunkSamples = 1280; // 80 ms at 16 kHz for snappier live drafts

        await foreach (var chunk in incoming.Reader.ReadAllAsync(ct).ConfigureAwait(false))
        {
            var mono16k = resampler.Process(chunk.Format, chunk.Bytes, 0, chunk.Bytes.Length);
            if (mono16k.Length == 0) continue;
            if (pending.Count == 0) pendingStart = chunk.Seconds;
            pending.AddRange(mono16k);

            if (pending.Count >= targetChunkSamples)
            {
                var batch = pending.ToArray();
                double start = pendingStart;
                pending.Clear();
                await backend.PushAudioAsync(batch, start, ct).ConfigureAwait(false);
            }
        }
    }
}
