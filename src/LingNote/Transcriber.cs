using System.IO;
using NAudio.Wave;
using NAudio.Wave.SampleProviders;
using SherpaOnnx;

namespace LingNote;

/// <summary>
/// Local offline transcriber powered by Sherpa-ONNX (SenseVoice-Small / Streaming Zipformer).
/// Replaces Whisper small with isolated recording & caption gates.
/// </summary>
public sealed class Transcriber : IDisposable
{
    private readonly SemaphoreSlim recordingGate = new(1, 1);
    private readonly SemaphoreSlim captionGate = new(1, 1);
    private OfflineRecognizer? offlineRecognizer;
    private string offlineLanguage = "";
    private OnlineRecognizer? fallbackOnlineRecognizer;

    public static bool ModelAvailable => SherpaOnnxModels.AnyAvailable;

    public async Task<string> Run(AudioPart part, CancellationToken ct, string context = "", string language = "auto")
    {
        _ = context;
        if (!ModelAvailable)
            throw new InvalidOperationException("请先在「设置 → 语音与字幕」导入本地 Sherpa-ONNX 模型，或切换到云端流式识别。");
        await recordingGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            return await Task.Run(() =>
            {
                ct.ThrowIfCancellationRequested();
                using var reader = new AudioFileReader(part.File);
                var samples = ReadSamples(reader, ct);
                if (!HasSignal(samples)) return "";
                return DecodeSamplesCore(samples, language, ct);
            }, ct).ConfigureAwait(false);
        }
        finally { recordingGate.Release(); }
    }

    internal async Task<string> TranscribeClipAsync(float[] samples16k, string language, CancellationToken ct)
    {
        if (!ModelAvailable || samples16k.Length == 0 || !HasSignal(samples16k)) return "";
        await captionGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            return await Task.Run(() => DecodeSamplesCore(samples16k, language, ct), ct).ConfigureAwait(false);
        }
        finally { captionGate.Release(); }
    }

    private string DecodeSamplesCore(float[] samples16k, string language, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var senseVoice = SherpaOnnxModels.FindSenseVoice();
        if (senseVoice != null)
        {
            string mapped = SherpaOnnxModels.MapSenseVoiceLanguage(language);
            if (offlineRecognizer == null || offlineLanguage != mapped)
            {
                offlineRecognizer?.Dispose();
                offlineRecognizer = SherpaOnnxModels.CreateSenseVoiceRecognizer(senseVoice, mapped);
                offlineLanguage = mapped;
            }
            // Segment long 30s audio parts via Silero VAD (<=15s per segment) + 160ms tail padding
            // so SenseVoice-Small operates in its peak accuracy window and never clips trailing characters.
            if (samples16k.Length > 16000 * 14)
            {
                var segments = AdaptiveSpeechVad.Segment(samples16k, minSegmentSeconds: 0.35, maxSegmentSeconds: 15.0);
                if (segments.Count > 0)
                {
                    var sb = new System.Text.StringBuilder();
                    foreach (var (segStart, segEnd) in segments)
                    {
                        ct.ThrowIfCancellationRequested();
                        int len = segEnd - segStart;
                        if (len < 3200) continue;
                        var clip = new float[len + 2560];
                        Array.Copy(samples16k, segStart, clip, 0, len);
                        using var segStream = offlineRecognizer.CreateStream();
                        segStream.AcceptWaveform(16000, clip);
                        offlineRecognizer.Decode(segStream);
                        string piece = (segStream.Result.Text ?? "").Trim();
                        if (piece.Length == 0) continue;
                        if (sb.Length > 0 && piece[0] <= 127 && sb[^1] <= 127) sb.Append(' ');
                        sb.Append(piece);
                    }
                    string joined = sb.ToString().Trim();
                    if (joined.Length > 0)
                        return language is "zh" or "yue" or "auto" ? ChineseCaptionText.Simplify(joined) : joined;
                }
            }

            var padded = new float[samples16k.Length + 2560];
            Array.Copy(samples16k, 0, padded, 0, samples16k.Length);
            using var stream = offlineRecognizer.CreateStream();
            stream.AcceptWaveform(16000, padded);
            offlineRecognizer.Decode(stream);
            string text = (stream.Result.Text ?? "").Trim();
            return language is "zh" or "yue" or "auto" ? ChineseCaptionText.Simplify(text) : text;
        }

        var streaming = SherpaOnnxModels.FindStreaming();
        if (streaming == null) return "";
        fallbackOnlineRecognizer ??= SherpaOnnxModels.CreateOnlineRecognizer(streaming, null, out _);
        using var online = fallbackOnlineRecognizer.CreateStream();
        online.AcceptWaveform(16000, samples16k);
        online.AcceptWaveform(16000, new float[16000 / 2]); // 0.5s tail padding to flush decoder
        online.InputFinished();
        while (fallbackOnlineRecognizer.IsReady(online))
        {
            ct.ThrowIfCancellationRequested();
            fallbackOnlineRecognizer.Decode(online);
        }
        string result = (fallbackOnlineRecognizer.GetResult(online).Text ?? "").Trim();
        return language is "zh" or "yue" or "auto" ? ChineseCaptionText.Simplify(result) : result;
    }

    internal static bool HasSignal(ReadOnlySpan<float> samples, float threshold = 0.001f)
    {
        foreach (float sample in samples)
            if (Math.Abs(sample) >= threshold) return true;
        return false;
    }

    internal static float[] ReadSamples(IWaveProvider input, CancellationToken ct)
    {
        var samples = input.ToSampleProvider();
        if (samples.WaveFormat.Channels == 2) samples = new StereoToMonoSampleProvider(samples);
        if (samples.WaveFormat.Channels > 2) samples = new MultiplexingSampleProvider([samples], 1);
        if (samples.WaveFormat.SampleRate != 16000) samples = new WdlResamplingSampleProvider(samples, 16000);
        var buffer = new float[16000];
        var values = new List<float>();
        int count;
        while ((count = samples.Read(buffer, 0, buffer.Length)) > 0)
        {
            ct.ThrowIfCancellationRequested();
            values.AddRange(buffer.AsSpan(0, count));
        }
        return values.ToArray();
    }

    public void Dispose()
    {
        offlineRecognizer?.Dispose();
        fallbackOnlineRecognizer?.Dispose();
    }
}
