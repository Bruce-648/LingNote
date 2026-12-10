using System.IO;
using System.Text;
using NAudio.Wave;
using NAudio.Wave.SampleProviders;

namespace LingNote;

internal readonly record struct VadDecision(bool IsSpeech, bool SpeechStarted, bool SpeechEnded, double Rms);

internal interface IVoiceActivityDetector
{
    VadDecision ProcessFrame(ReadOnlySpan<float> frame16k);
    void Reset();
}

/// <summary>
/// Lightweight 20ms frame adaptive voice activity detector (energy + noise-floor tracking + zero-crossing rate + hangover).
/// </summary>
internal sealed class AdaptiveSpeechVad : IVoiceActivityDetector
{
    internal const int SampleRate = 16000;
    internal const int FrameSamples = 320; // 20 ms at 16 kHz
    private readonly int startFrames;
    private readonly int endSilenceFrames;
    private double noiseFloor = 0.0012;
    private int consecutiveSpeech;
    private int consecutiveSilence;
    private bool inSpeech;

    internal AdaptiveSpeechVad(int startConfirmMs = 80, int endSilenceMs = 480)
    {
        startFrames = Math.Max(1, startConfirmMs / 20);
        endSilenceFrames = Math.Max(4, endSilenceMs / 20);
    }

    public VadDecision ProcessFrame(ReadOnlySpan<float> frame16k)
    {
        if (frame16k.IsEmpty) return new VadDecision(inSpeech, false, false, 0);
        double energy = 0;
        int zeroCrossings = 0;
        float prev = frame16k[0];
        for (int i = 0; i < frame16k.Length; i++)
        {
            float sample = frame16k[i];
            energy += sample * sample;
            if ((sample >= 0 && prev < 0) || (sample < 0 && prev >= 0)) zeroCrossings++;
            prev = sample;
        }
        double rms = Math.Sqrt(energy / frame16k.Length);
        double zcr = (double)zeroCrossings / frame16k.Length;

        // Speech typically has moderate ZCR (0.01..0.42) and energy clearly above adaptive noise floor.
        double threshold = Math.Max(0.0022, noiseFloor * 2.8);
        bool frameActive = rms >= threshold && zcr <= 0.55;

        // Slowly adapt noise floor when not in active speech.
        if (!frameActive)
            noiseFloor = Math.Clamp(noiseFloor * 0.96 + rms * 0.04, 0.0004, 0.025);
        else if (!inSpeech)
            noiseFloor = Math.Clamp(noiseFloor * 0.995 + rms * 0.005, 0.0004, 0.025);

        bool started = false;
        bool ended = false;
        if (frameActive)
        {
            consecutiveSpeech++;
            consecutiveSilence = 0;
            if (!inSpeech && consecutiveSpeech >= startFrames)
            {
                inSpeech = true;
                started = true;
            }
        }
        else
        {
            consecutiveSpeech = 0;
            if (inSpeech)
            {
                consecutiveSilence++;
                if (consecutiveSilence >= endSilenceFrames)
                {
                    inSpeech = false;
                    ended = true;
                    consecutiveSilence = 0;
                }
            }
        }

        return new VadDecision(inSpeech, started, ended, rms);
    }

    public void Reset()
    {
        noiseFloor = 0.0012;
        consecutiveSpeech = 0;
        consecutiveSilence = 0;
        inSpeech = false;
    }

    internal static List<(int StartSample, int EndSample)> Segment(ReadOnlySpan<float> samples16k, double minSegmentSeconds = 0.4, double maxSegmentSeconds = 22.0)
    {
        int minSamples = (int)(minSegmentSeconds * SampleRate);
        // Prefer neural Silero VAD (0 VRAM, ~2 MB ONNX) when installed; fallback to adaptive energy+ZCR VAD.
        using var silero = SherpaOnnxModels.CreateSileroVad(maxSpeechSeconds: (float)maxSegmentSeconds);
        if (silero != null)
        {
            var neural = new List<(int StartSample, int EndSample)>();
            const int window = 512;
            for (int pos = 0; pos < samples16k.Length; pos += window)
            {
                int take = Math.Min(window, samples16k.Length - pos);
                silero.AcceptWaveform(samples16k.Slice(pos, take).ToArray());
                while (!silero.IsEmpty())
                {
                    var seg = silero.Front();
                    silero.Pop();
                    int start = (int)Math.Clamp(seg.Start, 0, samples16k.Length);
                    int end = (int)Math.Clamp(seg.Start + seg.Samples.Length, start, samples16k.Length);
                    if (end - start >= minSamples) neural.Add((start, end));
                }
            }
            silero.Flush();
            while (!silero.IsEmpty())
            {
                var seg = silero.Front();
                silero.Pop();
                int start = (int)Math.Clamp(seg.Start, 0, samples16k.Length);
                int end = (int)Math.Clamp(seg.Start + seg.Samples.Length, start, samples16k.Length);
                if (end - start >= minSamples) neural.Add((start, end));
            }
            if (neural.Count > 0) return neural;
        }

        var vad = new AdaptiveSpeechVad(startConfirmMs: 60, endSilenceMs: 420);
        var result = new List<(int StartSample, int EndSample)>();
        int maxSamples = (int)(maxSegmentSeconds * SampleRate);
        int padSamples = (int)(0.16 * SampleRate);
        int segmentStart = -1;

        for (int pos = 0; pos + FrameSamples <= samples16k.Length; pos += FrameSamples)
        {
            var decision = vad.ProcessFrame(samples16k.Slice(pos, FrameSamples));
            if (decision.SpeechStarted && segmentStart < 0)
                segmentStart = Math.Max(0, pos - padSamples);
            if (segmentStart >= 0 && (decision.SpeechEnded || pos + FrameSamples - segmentStart >= maxSamples))
            {
                int end = Math.Min(samples16k.Length, pos + FrameSamples + padSamples);
                if (end - segmentStart >= minSamples)
                    result.Add((segmentStart, end));
                segmentStart = -1;
                if (!decision.SpeechEnded) vad.Reset();
            }
        }
        if (segmentStart >= 0 && samples16k.Length - segmentStart >= minSamples)
            result.Add((segmentStart, samples16k.Length));
        return result;
    }
}

/// <summary>
/// Converts arbitrary WASAPI PCM chunks into 16kHz mono float32 and PCM16 little-endian bytes.
/// </summary>
internal static class Pcm16Converter
{
    internal static float[] ToMono16kFloat(WaveFormat format, byte[] bytes, int offset, int count)
    {
        if (count <= 0) return [];
        var standard = format is WaveFormatExtensible ext ? ext.ToStandardWaveFormat() : format;
        using var stream = new RawSourceWaveStream(new MemoryStream(bytes, offset, count, writable: false), standard);
        ISampleProvider provider = stream.ToSampleProvider();
        if (provider.WaveFormat.Channels == 2) provider = new StereoToMonoSampleProvider(provider);
        else if (provider.WaveFormat.Channels > 2) provider = new MultiplexingSampleProvider([provider], 1);
        if (provider.WaveFormat.SampleRate != 16000) provider = new WdlResamplingSampleProvider(provider, 16000);

        var buffer = new float[4096];
        var output = new List<float>(Math.Max(320, count / 4));
        int read;
        while ((read = provider.Read(buffer, 0, buffer.Length)) > 0)
            output.AddRange(buffer.AsSpan(0, read));
        return output.ToArray();
    }

    internal static byte[] FloatToPcm16(ReadOnlySpan<float> samples)
    {
        var bytes = new byte[samples.Length * 2];
        for (int i = 0; i < samples.Length; i++)
        {
            float clamped = Math.Clamp(samples[i], -1f, 1f);
            short value = (short)Math.Round(clamped * 32767f);
            bytes[i * 2] = (byte)(value & 0xFF);
            bytes[i * 2 + 1] = (byte)((value >> 8) & 0xFF);
        }
        return bytes;
    }

    internal static byte[] EncodeWav16kMono(ReadOnlySpan<float> samples)
    {
        var pcm = FloatToPcm16(samples);
        using var ms = new MemoryStream(44 + pcm.Length);
        using var writer = new BinaryWriter(ms, Encoding.ASCII, leaveOpen: true);
        writer.Write("RIFF"u8);
        writer.Write(36 + pcm.Length);
        writer.Write("WAVE"u8);
        writer.Write("fmt "u8);
        writer.Write(16);
        writer.Write((short)1); // PCM
        writer.Write((short)1); // Mono
        writer.Write(16000);    // SampleRate
        writer.Write(32000);    // ByteRate
        writer.Write((short)2); // BlockAlign
        writer.Write((short)16);// BitsPerSample
        writer.Write("data"u8);
        writer.Write(pcm.Length);
        writer.Write(pcm);
        return ms.ToArray();
    }
}

/// <summary>
/// Stateful streaming resampler that converts continuous WASAPI PCM chunks into 16kHz mono float32
/// without resetting FIR filter state across chunk boundaries.
/// </summary>
internal sealed class StreamingMono16kResampler
{
    private WaveFormat? currentFormat;
    private BufferedWaveProvider? sourceBuffer;
    private ISampleProvider? converter;
    private readonly float[] scratch = new float[4096];

    internal float[] Process(WaveFormat format, byte[] bytes, int offset, int count)
    {
        if (count <= 0) return [];
        var standard = format is WaveFormatExtensible ext ? ext.ToStandardWaveFormat() : format;
        if (currentFormat == null || !currentFormat.Equals(standard))
        {
            currentFormat = standard;
            sourceBuffer = new BufferedWaveProvider(standard)
            {
                DiscardOnBufferOverflow = true,
                ReadFully = false,
                BufferDuration = TimeSpan.FromSeconds(2)
            };
            ISampleProvider provider = sourceBuffer.ToSampleProvider();
            if (provider.WaveFormat.Channels == 2) provider = new StereoToMonoSampleProvider(provider);
            else if (provider.WaveFormat.Channels > 2) provider = new MultiplexingSampleProvider([provider], 1);
            if (provider.WaveFormat.SampleRate != 16000) provider = new WdlResamplingSampleProvider(provider, 16000);
            converter = provider;
        }

        sourceBuffer!.AddSamples(bytes, offset, count);
        var output = new List<float>(Math.Max(320, count / 4));
        int read;
        while ((read = converter!.Read(scratch, 0, scratch.Length)) > 0)
        {
            output.AddRange(scratch.AsSpan(0, read));
            if (read < scratch.Length) break;
        }
        return output.ToArray();
    }
}

/// <summary>
/// Scene- and audio-source-aware endpointing parameters matching natural speech pause distributions.
/// </summary>
internal sealed record SpeechEndpointProfile(
    string SceneId,
    bool UsesMicrophone,
    int EndSilenceMs,
    int ContinuationGraceMs,
    int PreRollMs,
    int MaxUtteranceSeconds,
    int DeepgramEndpointingMs,
    int DeepgramUtteranceEndMs,
    int DashScopeMaxSilenceMs,
    double StitchWindowSeconds)
{
    private static readonly string[] ChineseContinuations =
    [
        "因为", "但是", "不过", "所以", "而且", "然后", "如果", "虽然",
        "就是", "其实", "我觉得", "比如说", "比如", "也就是说", "还有", "以及", "或者", "并且", "那么"
    ];

    private static readonly string[] EnglishContinuations =
    [
        "and", "but", "because", "so", "or", "if", "that", "which", "with", "to", "then", "also"
    ];

    internal static SpeechEndpointProfile Default => Resolve("classroom", AudioInputModes.Both);

    internal static SpeechEndpointProfile Resolve(string? sceneId, string? audioInputMode)
    {
        string scene = string.IsNullOrWhiteSpace(sceneId) ? "classroom" : sceneId.Trim().ToLowerInvariant();
        if (scene == "direct") scene = "classroom";
        bool mic = AudioInputModes.Normalize(audioInputMode) != AudioInputModes.System;

        return (scene, mic) switch
        {
            // 工作会议：多人快节奏轮流发言，避免把不同发言人粘成一段，同时容忍单人 0.4-0.8s 换气
            ("meeting", false) => new("meeting", false, 750, 300, 200, 16, 650, 1100, 800, 0.85),
            ("meeting", true)  => new("meeting", true,  900, 350, 240, 16, 800, 1250, 950, 1.00),

            // 访谈沟通：问答交替明显，受访者回答中常有 0.6-0.9s 组织语言停顿
            ("interview", false) => new("interview", false,  850, 350, 200, 18, 750, 1200,  950, 0.95),
            ("interview", true)  => new("interview", true,  1050, 400, 240, 18, 900, 1400, 1150, 1.15),

            // 学术讲座：长难句、思考停顿与强调停顿多，优先保证整句逻辑完整
            ("lecture", false) => new("lecture", false, 1150, 450, 200, 20,  950, 1500, 1250, 1.25),
            ("lecture", true)  => new("lecture", true,  1350, 500, 240, 22, 1100, 1700, 1450, 1.45),

            // 网课学习 / 自定义：讲授节奏均衡，兼顾板书翻页停顿与实时响应
            (_, false) => new(scene, false,  950, 400, 200, 18, 800, 1300, 1050, 1.10),
            (_, true)  => new(scene, true,  1150, 450, 240, 20, 950, 1500, 1250, 1.30)
        };
    }

    internal static bool EndsWithTerminalPunctuation(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return false;
        ReadOnlySpan<char> span = text.AsSpan().TrimEnd();
        if (span.IsEmpty) return false;
        char last = span[^1];
        if (last is '”' or '"' or '’' or '\'' or ')' or '）' && span.Length > 1)
            last = span[^2];
        return last is '。' or '！' or '？' or '.' or '!' or '?';
    }

    internal static bool LooksIncomplete(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return false;
        string trimmed = text.Trim();
        if (EndsWithTerminalPunctuation(trimmed)) return false;

        char last = trimmed[^1];
        if (last is '，' or ',' or '、' or '；' or ';' or '：' or ':' or '…' or '—' or '-')
            return true;

        if (trimmed.Length <= 3)
            return true;

        foreach (string cue in ChineseContinuations)
        {
            if (trimmed.EndsWith(cue, StringComparison.Ordinal))
                return true;
        }

        int lastSpace = trimmed.LastIndexOf(' ');
        string lastWord = (lastSpace >= 0 ? trimmed[(lastSpace + 1)..] : trimmed).TrimEnd(',', ';', ':');
        foreach (string cue in EnglishContinuations)
        {
            if (lastWord.Equals(cue, StringComparison.OrdinalIgnoreCase))
                return true;
        }

        return false;
    }
}
