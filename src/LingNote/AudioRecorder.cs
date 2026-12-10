using NAudio.CoreAudioApi;
using NAudio.Wave;
using NAudio.Wave.SampleProviders;
using System.Diagnostics;
using System.IO;

namespace LingNote;

public static class AudioInputModes
{
    public const string Both = "both";
    public const string System = "system";
    public const string Mic = "mic";

    public static readonly (string Id, string Label, string ShortLabel)[] All =
    [
        (Both, "系统 + 麦克风", "系统 + 麦克风"),
        (System, "仅系统声音", "系统声音"),
        (Mic, "仅麦克风", "麦克风")
    ];

    public static string Normalize(string? mode) => mode?.Trim().ToLowerInvariant() switch
    {
        System => System,
        Mic => Mic,
        _ => Both
    };

    public static string Label(string? mode) => Normalize(mode) switch
    {
        System => "仅系统声音",
        Mic => "仅麦克风",
        _ => "系统 + 麦克风"
    };

    public static string ShortLabel(string? mode) => Normalize(mode) switch
    {
        System => "系统声音",
        Mic => "麦克风",
        _ => "系统 + 麦克风"
    };

    public static string RecordingHint(string? mode) => Normalize(mode) switch
    {
        System => "正在录制系统声音。可以最小化窗口，继续专心听课。",
        Mic => "正在录制麦克风声音。可以最小化窗口，继续专心听课。",
        _ => "正在同时录制系统声音与麦克风。可以最小化窗口，继续专心听课。"
    };
}

internal sealed class AudioStreamMixer
{
    internal const int OutputSampleRate = 48000;
    internal const int OutputChannels = 2;
    internal static readonly WaveFormat OutputFormat = WaveFormat.CreateIeeeFloatWaveFormat(OutputSampleRate, OutputChannels);

    private const int MaxBufferedMs = 500;
    private const int MaxBufferedSamples = OutputSampleRate * OutputChannels * MaxBufferedMs / 1000;
    private const int RingCapacitySamples = OutputSampleRate * OutputChannels * 2; // 2 seconds

    private readonly List<ChannelBuffer> channels = [];
    private float[] mixFloats = [];
    private byte[] mixBytes = [];

    internal int AddChannel(WaveFormat sourceFormat, bool applyVoiceConditioning = false)
    {
        channels.Add(new ChannelBuffer(sourceFormat, applyVoiceConditioning));
        return channels.Count - 1;
    }

    internal void Push(int channelIndex, byte[] buffer, int offset, int count)
    {
        if (channelIndex < 0 || channelIndex >= channels.Count || count <= 0) return;
        channels[channelIndex].Push(buffer, offset, count);
    }

    internal int BufferedFrames(int channelIndex) =>
        channelIndex >= 0 && channelIndex < channels.Count
            ? channels[channelIndex].AvailableSamples / OutputChannels
            : 0;

    internal (byte[] Bytes, int ByteCount, float Peak) MixFrames(int frameCount)
    {
        if (frameCount <= 0) return (Array.Empty<byte>(), 0, 0f);
        int sampleCount = frameCount * OutputChannels;
        int byteCount = sampleCount * sizeof(float);
        if (mixFloats.Length < sampleCount) mixFloats = new float[sampleCount];
        if (mixBytes.Length < byteCount) mixBytes = new byte[byteCount];

        Array.Clear(mixFloats, 0, sampleCount);
        for (int c = 0; c < channels.Count; c++)
            channels[c].ReadAdd(mixFloats, sampleCount);

        bool multi = channels.Count > 1;
        float peak = 0f;
        for (int i = 0; i < sampleCount; i++)
        {
            float s = multi ? SoftClip(mixFloats[i]) : Math.Clamp(mixFloats[i], -1f, 1f);
            mixFloats[i] = s;
            float abs = MathF.Abs(s);
            if (abs > peak) peak = abs;
        }

        Buffer.BlockCopy(mixFloats, 0, mixBytes, 0, byteCount);
        return (mixBytes, byteCount, Math.Clamp(peak, 0f, 1f));
    }

    internal static float SoftClip(float sample)
    {
        if (sample > 0.95f) return 0.95f + 0.05f * MathF.Tanh((sample - 0.95f) / 0.05f);
        if (sample < -0.95f) return -0.95f + 0.05f * MathF.Tanh((sample + 0.95f) / 0.05f);
        return sample;
    }

    private sealed class ChannelBuffer
    {
        private readonly BufferedWaveProvider sourceBuffer;
        private readonly ISampleProvider converter;
        private readonly MicVoiceConditioner? conditioner;
        private readonly float[] drainScratch = new float[8192];
        private readonly float[] ring = new float[RingCapacitySamples];
        private int readPos;
        private int writePos;
        private int count;

        internal int AvailableSamples => count;

        internal ChannelBuffer(WaveFormat rawFormat, bool applyVoiceConditioning)
        {
            var standard = rawFormat is WaveFormatExtensible ext ? ext.ToStandardWaveFormat() : rawFormat;
            sourceBuffer = new BufferedWaveProvider(standard)
            {
                DiscardOnBufferOverflow = true,
                ReadFully = false,
                BufferDuration = TimeSpan.FromSeconds(1)
            };

            ISampleProvider provider = sourceBuffer.ToSampleProvider();
            if (provider.WaveFormat.Channels == 1)
                provider = new MonoToStereoSampleProvider(provider);
            else if (provider.WaveFormat.Channels > 2)
                provider = new MultiplexingSampleProvider([provider], 2);

            if (provider.WaveFormat.SampleRate != OutputSampleRate)
                provider = new WdlResamplingSampleProvider(provider, OutputSampleRate);

            converter = provider;
            if (applyVoiceConditioning)
                conditioner = new MicVoiceConditioner(OutputSampleRate, OutputChannels);
        }

        internal void Push(byte[] buffer, int offset, int byteCount)
        {
            sourceBuffer.AddSamples(buffer, offset, byteCount);
            int read;
            while ((read = converter.Read(drainScratch, 0, drainScratch.Length)) > 0)
            {
                conditioner?.Process(drainScratch, read);
                AppendToRing(drainScratch, read);
                if (read < drainScratch.Length) break;
            }
            TrimOverflow();
        }

        internal void ReadAdd(float[] dest, int sampleCount)
        {
            int take = Math.Min(sampleCount, count);
            for (int i = 0; i < take; i++)
            {
                dest[i] += ring[readPos];
                readPos++;
                if (readPos == ring.Length) readPos = 0;
            }
            count -= take;
        }

        private void AppendToRing(float[] src, int n)
        {
            for (int i = 0; i < n; i++)
            {
                if (count == ring.Length)
                {
                    readPos++;
                    if (readPos == ring.Length) readPos = 0;
                    count--;
                }
                ring[writePos] = src[i];
                writePos++;
                if (writePos == ring.Length) writePos = 0;
                count++;
            }
        }

        private void TrimOverflow()
        {
            if (count <= MaxBufferedSamples) return;
            // Align drop count to stereo frame boundary so L/R channels never swap.
            int excess = (count - MaxBufferedSamples) / OutputChannels * OutputChannels;
            if (excess <= 0) return;
            readPos = (readPos + excess) % ring.Length;
            count -= excess;
        }
    }
}

/// <summary>
/// Transparent microphone voice conditioner: 70 Hz high-pass filter (removes DC offset &amp; sub-audible rumble)
/// + gentle unity-floor AGC (never attenuates soft consonants or quiet sentences; only lifts genuinely quiet mics).
/// </summary>
internal sealed class MicVoiceConditioner
{
    private const float HighPassCutoffHz = 70f;
    private const float TargetSpeechRms = 0.12f;
    private const float MaxGain = 3.0f;
    private readonly int channels;
    private readonly float hpAlpha;
    private readonly float[] prevIn;
    private readonly float[] prevOut;
    private double noiseFloor = 0.0012;
    private float currentGain = 1.0f;

    internal MicVoiceConditioner(int sampleRate, int channels)
    {
        this.channels = Math.Max(1, channels);
        hpAlpha = 1f / (1f + 2f * MathF.PI * HighPassCutoffHz / Math.Max(8000, sampleRate));
        prevIn = new float[this.channels];
        prevOut = new float[this.channels];
    }

    internal void Process(float[] samples, int count)
    {
        if (count <= 0) return;
        // 1. First-order 70 Hz high-pass filter per channel to remove DC offset and sub-audible rumble.
        double energy = 0;
        float rawPeak = 0f;
        for (int i = 0; i < count; i++)
        {
            int ch = i % channels;
            float x = samples[i];
            float y = hpAlpha * (prevOut[ch] + x - prevIn[ch]);
            prevIn[ch] = x;
            prevOut[ch] = y;
            samples[i] = y;
            energy += y * y;
            float abs = MathF.Abs(y);
            if (abs > rawPeak) rawPeak = abs;
        }

        // 2. Unity-floor gentle AGC: NEVER attenuate below 1.0x (never chop consonants or quiet words).
        // Only smoothly lift genuinely quiet microphones when clear speech is present.
        double rms = Math.Sqrt(energy / count);
        double speechThreshold = Math.Max(0.005, noiseFloor * 2.5);
        bool speechActive = rms >= speechThreshold;

        if (!speechActive)
            noiseFloor = Math.Clamp(noiseFloor * 0.97 + rms * 0.03, 0.0004, 0.015);
        else
            noiseFloor = Math.Clamp(noiseFloor * 0.998 + rms * 0.002, 0.0004, 0.015);

        float desiredGain = currentGain;
        if (speechActive && rms > 1e-6)
        {
            float ideal = (float)(TargetSpeechRms / rms);
            float peakCap = rawPeak > 1e-5f ? 0.90f / rawPeak : MaxGain;
            desiredGain = Math.Clamp(Math.Min(ideal, peakCap), 1.0f, MaxGain);
        }
        else if (!speechActive)
        {
            // Slowly relax toward 1.0x (never below 1.0x!) during long silence.
            desiredGain = 1.0f;
        }

        float smooth = desiredGain < currentGain ? 0.25f : (speechActive ? 0.08f : 0.01f);
        float targetGain = currentGain + (desiredGain - currentGain) * smooth;

        // 3. Apply smoothly interpolated gain across this block.
        float step = (targetGain - currentGain) / count;
        float g = currentGain;
        for (int i = 0; i < count; i++)
        {
            g += step;
            samples[i] = AudioStreamMixer.SoftClip(samples[i] * g);
        }
        currentGain = targetGain;
    }
}

public sealed class AudioRecorder : IDisposable
{
    private const double JitterMarginSeconds = 0.06;
    private readonly object gate = new();
    private WasapiLoopbackCapture? loopbackCapture;
    private WasapiCapture? micCapture;
    private MMDevice? micDevice;
    private AudioStreamMixer? mixer;
    private int loopbackChannel = -1;
    private int micChannel = -1;
    private WaveFileWriter? writer;
    private readonly Stopwatch clock = new();
    private System.Threading.Timer? mixTimer;
    private System.Threading.Timer? timer;
    private System.Threading.Timer? deviceTimer;
    private string folder = "";
    private string currentPath = "";
    private string requestedInputMode = AudioInputModes.Both;
    private string requestedMicDeviceId = "";
    private bool followDefaultCapture;
    private long written;
    private long partBytes;
    private long emittedFrames;
    private double offset;
    private int index;
    private WaveFormat format = AudioStreamMixer.OutputFormat;
    private bool active;
    private string renderDeviceId = "";
    private string captureDeviceId = "";
    private DateTime lastTick;
    private DateTime lastMicDataUtc;

    public double TotalSeconds { get; private set; }
    public float Level { get; private set; }
    public string ActiveInputMode { get; private set; } = AudioInputModes.Both;
    public string? FallbackNotice { get; private set; }
    public event Action<AudioPart>? PartReady;
    public event Action<string>? Fault;
    // Synchronous tap. Consumers copy any bytes they need before the capture callback returns.
    internal event Action<WaveFormat, byte[], int, int, double>? PcmWritten;

    public static IReadOnlyList<(string Id, string Name)> ListInputDevices()
    {
        var list = new List<(string Id, string Name)> { ("", "默认麦克风") };
        try
        {
            using var enumerator = new MMDeviceEnumerator();
            foreach (var dev in enumerator.EnumerateAudioEndPoints(DataFlow.Capture, DeviceState.Active))
            {
                using (dev)
                    list.Add((dev.ID, dev.FriendlyName));
            }
        }
        catch {}
        return list;
    }

    /// <summary>
    /// Records 5 seconds from the selected microphone through the exact VoiceConditioner pipeline,
    /// diagnoses volume/noise quality, and plays back the conditioned clip for immediate verification.
    /// </summary>
    internal static async Task<string> RunMicSelfTestAsync(string micDeviceId, Action<string> onProgress, CancellationToken ct)
    {
        using var device = ResolveCaptureDevice(micDeviceId, out _);
        if (device == null)
            throw new IOException("未检测到可用的麦克风设备，请检查连接与系统权限。");

        string deviceName = device.FriendlyName;
        var mixer = new AudioStreamMixer();
        using var capture = CreateMicCapture(device);
        int ch = mixer.AddChannel(capture.WaveFormat, applyVoiceConditioning: true);
        using var pcmStream = new MemoryStream(48000 * 2 * 4 * 5);
        object sync = new();
        double maxPeak = 0;
        double sumSq = 0;
        long totalFloats = 0;

        capture.DataAvailable += (_, e) =>
        {
            if (e.BytesRecorded <= 0) return;
            lock (sync)
            {
                mixer.Push(ch, e.Buffer, 0, e.BytesRecorded);
                int frames = mixer.BufferedFrames(ch);
                if (frames <= 0) return;
                var (bytes, byteCount, peak) = mixer.MixFrames(frames);
                pcmStream.Write(bytes, 0, byteCount);
                if (peak > maxPeak) maxPeak = peak;
                int floats = byteCount / 4;
                for (int i = 0; i < byteCount; i += 4)
                {
                    float s = BitConverter.ToSingle(bytes, i);
                    sumSq += s * s;
                }
                totalFloats += floats;
            }
        };

        capture.StartRecording();
        try
        {
            for (int sec = 5; sec >= 1; sec--)
            {
                onProgress($"正在试音（{deviceName}），请正常说话… 剩余 {sec} 秒");
                await Task.Delay(1000, ct).ConfigureAwait(false);
            }
        }
        finally
        {
            try { capture.StopRecording(); } catch {}
        }

        byte[] recorded = pcmStream.ToArray();
        double rms = totalFloats > 0 ? Math.Sqrt(sumSq / totalFloats) : 0;
        string diagnosis = maxPeak < 0.03
            ? "音量过低（几乎未收到声音），请检查麦克风是否静音、距离过远或系统输入增益。"
            : rms < 0.025
                ? "音量偏轻，建议靠近麦克风或在 Windows 声音设置中提高输入音量。"
                : maxPeak >= 0.96
                    ? "音量较响（略接近削波），可稍微调低系统麦克风增益。"
                    : "麦克风音量清晰正常，适合语音识别。";

        if (recorded.Length > 0 && !ct.IsCancellationRequested)
        {
            onProgress("正在回放试音片段，请听人声是否清晰…");
            using var raw = new RawSourceWaveStream(new MemoryStream(recorded), AudioStreamMixer.OutputFormat);
            using var output = new WaveOutEvent();
            var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            output.PlaybackStopped += (_, _) => done.TrySetResult();
            output.Init(raw);
            output.Play();
            using var cancelReg = ct.Register(() => { try { output.Stop(); } catch {} done.TrySetCanceled(); });
            await done.Task.ConfigureAwait(false);
        }

        return $"试音完成（{deviceName} · 峰值 {maxPeak * 100:F0}% · 平均电平 {rms * 100:F1}%）：{diagnosis}";
    }

    public void Begin(string destination, int nextIndex = 0, double startOffset = 0, string inputMode = AudioInputModes.Both, string micDeviceId = "")
    {
        folder = destination;
        index = nextIndex;
        TotalSeconds = startOffset;
        requestedInputMode = AudioInputModes.Normalize(inputMode);
        requestedMicDeviceId = micDeviceId?.Trim() ?? "";
        Directory.CreateDirectory(folder);
        Resume();
    }

    public void Resume()
    {
        lock (gate)
        {
            if (active) return;
            if (new DriveInfo(Path.GetPathRoot(folder)!).AvailableFreeSpace < 1024L * 1024 * 1024)
                throw new IOException("磁盘可用空间不足 1 GB，请清理后再录音。");

            FallbackNotice = null;
            string mode = AudioInputModes.Normalize(requestedInputMode);
            bool wantSystem = mode is AudioInputModes.System or AudioInputModes.Both;
            bool wantMic = mode is AudioInputModes.Mic or AudioInputModes.Both;

            WasapiLoopbackCapture? newLoopback = null;
            WasapiCapture? newMic = null;
            MMDevice? newMicDevice = null;
            var newMixer = new AudioStreamMixer();
            int newLoopbackChannel = -1;
            int newMicChannel = -1;
            string newRenderId = "";
            string newCaptureId = "";
            bool newFollowDefaultCapture = false;

            try
            {
                if (wantSystem)
                {
                    using (var devices = new MMDeviceEnumerator())
                    using (var render = devices.GetDefaultAudioEndpoint(DataFlow.Render, Role.Multimedia))
                        newRenderId = render.ID;

                    newLoopback = new WasapiLoopbackCapture();
                    newLoopbackChannel = newMixer.AddChannel(newLoopback.WaveFormat);
                    newLoopback.DataAvailable += OnLoopbackData;
                    newLoopback.RecordingStopped += OnLoopbackStopped;
                }

                if (wantMic)
                {
                    newMicDevice = ResolveCaptureDevice(requestedMicDeviceId, out newFollowDefaultCapture);
                    if (newMicDevice == null)
                    {
                        if (mode == AudioInputModes.Mic)
                            throw new IOException("未检测到可用的麦克风设备，请连接麦克风或在设置中切换音源。");
                        FallbackNotice = "未检测到可用麦克风，本次仅录制系统声音。";
                        mode = AudioInputModes.System;
                    }
                    else
                    {
                        newCaptureId = newMicDevice.ID;
                        newMic = CreateMicCapture(newMicDevice);
                        newMicChannel = newMixer.AddChannel(newMic.WaveFormat, applyVoiceConditioning: true);
                        newMic.DataAvailable += OnMicData;
                        newMic.RecordingStopped += OnMicStopped;
                    }
                }

                format = AudioStreamMixer.OutputFormat;
                offset = TotalSeconds;
                written = 0;
                partBytes = 0;
                emittedFrames = 0;
                mixer = newMixer;
                loopbackCapture = newLoopback;
                micCapture = newMic;
                micDevice = newMicDevice;
                loopbackChannel = newLoopbackChannel;
                micChannel = newMicChannel;
                renderDeviceId = newRenderId;
                captureDeviceId = newCaptureId;
                followDefaultCapture = newFollowDefaultCapture;
                ActiveInputMode = mode;

                OpenPart();
                active = true;
                lastTick = DateTime.UtcNow;
                lastMicDataUtc = DateTime.UtcNow;
                clock.Restart();

                loopbackCapture?.StartRecording();
                micCapture?.StartRecording();

                mixTimer = new System.Threading.Timer(_ => MixTick(), null, 40, 40);
                timer = new System.Threading.Timer(_ => Tick(), null, 1000, 1000);
                deviceTimer = new System.Threading.Timer(_ => CheckDevices(), null, 2000, 2000);
            }
            catch
            {
                active = false;
                clock.Stop();
                mixTimer?.Dispose(); mixTimer = null;
                timer?.Dispose(); timer = null;
                deviceTimer?.Dispose(); deviceTimer = null;

                if (newLoopback != null)
                {
                    newLoopback.DataAvailable -= OnLoopbackData;
                    newLoopback.RecordingStopped -= OnLoopbackStopped;
                    try { newLoopback.StopRecording(); } catch {}
                    newLoopback.Dispose();
                }
                if (newMic != null)
                {
                    newMic.DataAvailable -= OnMicData;
                    newMic.RecordingStopped -= OnMicStopped;
                    try { newMic.StopRecording(); } catch {}
                    newMic.Dispose();
                }
                newMicDevice?.Dispose();
                if (writer != null)
                {
                    try { writer.Dispose(); } catch {}
                    writer = null;
                    if (!string.IsNullOrEmpty(currentPath) && File.Exists(currentPath))
                    {
                        try { File.Delete(currentPath); } catch {}
                    }
                }

                loopbackCapture = null;
                micCapture = null;
                micDevice = null;
                mixer = null;
                loopbackChannel = -1;
                micChannel = -1;
                throw;
            }
        }
    }

    private static MMDevice? ResolveCaptureDevice(string preferredId, out bool followDefault)
    {
        followDefault = string.IsNullOrWhiteSpace(preferredId);
        using var enumerator = new MMDeviceEnumerator();
        if (!followDefault)
        {
            try
            {
                var dev = enumerator.GetDevice(preferredId);
                if (dev != null && dev.DataFlow == DataFlow.Capture && dev.State == DeviceState.Active)
                    return dev;
                dev?.Dispose();
            }
            catch {}
            // Preferred mic is unavailable; fall back to system default mic.
            followDefault = true;
        }

        foreach (var role in new[] { Role.Multimedia, Role.Communications })
        {
            try
            {
                var dev = enumerator.GetDefaultAudioEndpoint(DataFlow.Capture, role);
                if (dev != null && dev.State == DeviceState.Active) return dev;
                dev?.Dispose();
            }
            catch {}
        }
        return null;
    }

    private static WasapiCapture CreateMicCapture(MMDevice device)
    {
        try
        {
            // Event-driven 50ms WASAPI ring buffer: OS still delivers ~10ms callbacks while giving 5x jitter headroom
            // against driver underruns/crackling on Realtek, USB, and Bluetooth microphones.
            return new WasapiCapture(device, useEventSync: true, audioBufferMillisecondsLength: 50);
        }
        catch
        {
            return new WasapiCapture(device, useEventSync: false, audioBufferMillisecondsLength: 50);
        }
    }

    private void OnLoopbackData(object? sender, WaveInEventArgs e)
    {
        try
        {
            lock (gate)
            {
                if (!active || mixer == null || loopbackChannel < 0) return;
                mixer.Push(loopbackChannel, e.Buffer, 0, e.BytesRecorded);
                PumpLocked(flushAll: false);
            }
        }
        catch (Exception ex) { Fault?.Invoke("录音写入失败：" + ex.Message); }
    }

    private void OnMicData(object? sender, WaveInEventArgs e)
    {
        try
        {
            lock (gate)
            {
                if (!active || mixer == null || micChannel < 0) return;
                if (e.BytesRecorded > 0) lastMicDataUtc = DateTime.UtcNow;
                mixer.Push(micChannel, e.Buffer, 0, e.BytesRecorded);
                PumpLocked(flushAll: false);
            }
        }
        catch (Exception ex) { Fault?.Invoke("麦克风录音写入失败：" + ex.Message); }
    }

    private void OnLoopbackStopped(object? sender, StoppedEventArgs e)
    {
        if (e.Exception != null && active)
            Fault?.Invoke("音频设备中断：" + e.Exception.Message + "。请检查播放设备，再点击继续。");
    }

    private void OnMicStopped(object? sender, StoppedEventArgs e)
    {
        if (e.Exception != null && active)
            Fault?.Invoke("麦克风中断：" + e.Exception.Message + "。请检查麦克风设备，再点击继续。");
    }

    private void MixTick()
    {
        try
        {
            lock (gate)
            {
                if (!active) return;
                PumpLocked(flushAll: false);
            }
        }
        catch (Exception ex) { Fault?.Invoke("录音写入失败：" + ex.Message); }
    }

    private void PumpLocked(bool flushAll)
    {
        if (mixer == null || writer == null) return;
        long remaining;
        if (micChannel >= 0)
        {
            // When microphone is active, pace output directly by the continuous mic hardware clock
            // so mic speech NEVER suffers artificial zero-gap dropouts from timer/poll jitter.
            int micFrames = mixer.BufferedFrames(micChannel);
            if (flushAll)
            {
                int sysFrames = loopbackChannel >= 0 ? mixer.BufferedFrames(loopbackChannel) : 0;
                remaining = Math.Max(micFrames, sysFrames);
            }
            else if (micFrames > 0)
            {
                remaining = micFrames;
            }
            else if ((DateTime.UtcNow - lastMicDataUtc).TotalMilliseconds > 350)
            {
                // Fallback to wall-clock only if mic driver temporarily stalls >350ms.
                double targetSeconds = Math.Max(0, clock.Elapsed.TotalSeconds - 0.15);
                long targetFrames = (long)Math.Floor(targetSeconds * AudioStreamMixer.OutputSampleRate);
                remaining = targetFrames - emittedFrames;
            }
            else
            {
                return;
            }
        }
        else
        {
            double elapsed = clock.Elapsed.TotalSeconds;
            double targetSeconds = flushAll ? elapsed : Math.Max(0, elapsed - JitterMarginSeconds);
            long targetFrames = (long)Math.Floor(targetSeconds * AudioStreamMixer.OutputSampleRate);
            remaining = targetFrames - emittedFrames;
        }
        if (remaining <= 0) return;

        // Emit in bounded chunks (<= 200ms) so live captions stay low-latency and memory stays flat.
        const int maxChunkFrames = AudioStreamMixer.OutputSampleRate / 5;
        float maxPeak = 0f;
        while (remaining > 0)
        {
            int takeFrames = (int)Math.Min(remaining, maxChunkFrames);
            var (bytes, byteCount, peak) = mixer.MixFrames(takeFrames);
            if (peak > maxPeak) maxPeak = peak;
            Write(bytes, 0, byteCount);
            emittedFrames += takeFrames;
            remaining -= takeFrames;
        }
        if (maxPeak > 0f) Level = Math.Clamp(maxPeak, 0f, 1f);
        else Level *= 0.85f;
    }

    private void OpenPart()
    {
        currentPath = Path.Combine(folder, $"part-{index++:D5}.wav");
        writer = new WaveFileWriter(currentPath, format);
        partBytes = 0;
    }

    private long Aligned(double bytes) => Math.Max(0, (long)bytes / format.BlockAlign * format.BlockAlign);

    private void Tick()
    {
        try
        {
            lock (gate)
            {
                if (!active) return;
                if ((DateTime.UtcNow - lastTick).TotalSeconds > 10)
                {
                    Fault?.Invoke("检测到睡眠或系统中断，录音已暂停。请点击继续。");
                    return;
                }
                lastTick = DateTime.UtcNow;
                PumpLocked(flushAll: false);
                writer?.Flush();
                if (new DriveInfo(Path.GetPathRoot(folder)!).AvailableFreeSpace < 200L * 1024 * 1024)
                    Fault?.Invoke("磁盘空间不足，录音已暂停。");
            }
        }
        catch (Exception ex) { Fault?.Invoke("录音设备异常：" + ex.Message); }
    }

    private void CheckDevices()
    {
        if (!active) return;
        bool checkRender;
        bool checkCapture;
        string expectedRender;
        string expectedCapture;
        lock (gate)
        {
            if (!active) return;
            checkRender = loopbackCapture != null;
            checkCapture = micCapture != null && followDefaultCapture;
            expectedRender = renderDeviceId;
            expectedCapture = captureDeviceId;
        }

        if (checkRender)
        {
            try
            {
                using var devices = new MMDeviceEnumerator();
                using var device = devices.GetDefaultAudioEndpoint(DataFlow.Render, Role.Multimedia);
                if (device.ID != expectedRender && active)
                {
                    Fault?.Invoke("播放设备已切换，录音已暂停；点击继续将录制新设备。");
                    return;
                }
            }
            catch
            {
                if (active)
                {
                    Fault?.Invoke("播放设备不可用，请连接耳机或音箱后继续。");
                    return;
                }
            }
        }

        if (checkCapture)
        {
            try
            {
                using var devices = new MMDeviceEnumerator();
                using var device = devices.GetDefaultAudioEndpoint(DataFlow.Capture, Role.Multimedia);
                if (device.ID != expectedCapture && active)
                    Fault?.Invoke("默认麦克风已切换，录音已暂停；点击继续将录制新麦克风。");
            }
            catch
            {
                if (active)
                    Fault?.Invoke("麦克风不可用，请检查麦克风连接后继续。");
            }
        }
    }

    private void Write(byte[] bytes, int at, int count)
    {
        long limit = Aligned(30d * format.AverageBytesPerSecond);
        while (count > 0)
        {
            int take = (int)Math.Min(count, limit - partBytes);
            writer!.Write(bytes, at, take);
            PcmWritten?.Invoke(format, bytes, at, take, offset + (double)written / format.AverageBytesPerSecond);
            written += take;
            partBytes += take;
            at += take;
            count -= take;
            if (partBytes >= limit) { Commit(); OpenPart(); }
        }
    }

    private void Commit()
    {
        if (writer == null) return;
        writer.Flush();
        writer.Dispose();
        writer = null;
        double duration = (double)partBytes / format.AverageBytesPerSecond;
        if (duration > 0)
        {
            var part = new AudioPart { File = currentPath, Offset = TotalSeconds, Duration = duration };
            TotalSeconds += duration;
            PartReady?.Invoke(part);
        }
        else if (File.Exists(currentPath))
        {
            File.Delete(currentPath);
        }
    }

    public void Pause()
    {
        WasapiLoopbackCapture? oldLoopback;
        WasapiCapture? oldMic;
        MMDevice? oldMicDevice;
        lock (gate)
        {
            if (!active) return;
            active = false;
            mixTimer?.Dispose(); mixTimer = null;
            timer?.Dispose(); timer = null;
            deviceTimer?.Dispose(); deviceTimer = null;
            clock.Stop();
            if ((DateTime.UtcNow - lastTick).TotalSeconds <= 10)
                PumpLocked(flushAll: true);
            Commit();
            oldLoopback = loopbackCapture; loopbackCapture = null;
            oldMic = micCapture; micCapture = null;
            oldMicDevice = micDevice; micDevice = null;
            mixer = null;
            loopbackChannel = -1;
            micChannel = -1;
            Level = 0;
        }
        if (oldLoopback != null)
        {
            oldLoopback.DataAvailable -= OnLoopbackData;
            oldLoopback.RecordingStopped -= OnLoopbackStopped;
            try { oldLoopback.StopRecording(); } catch {}
            oldLoopback.Dispose();
        }
        if (oldMic != null)
        {
            oldMic.DataAvailable -= OnMicData;
            oldMic.RecordingStopped -= OnMicStopped;
            try { oldMic.StopRecording(); } catch {}
            oldMic.Dispose();
        }
        oldMicDevice?.Dispose();
    }

    public double Elapsed => active ? offset + clock.Elapsed.TotalSeconds : TotalSeconds;
    public void Dispose() => Pause();
}
