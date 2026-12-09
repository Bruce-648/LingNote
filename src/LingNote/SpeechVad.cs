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
