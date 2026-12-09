using System.IO;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using NAudio.CoreAudioApi;
using NAudio.Wave;

namespace LingNote;

/// <summary>
/// Cicada-style push-to-talk simultaneous interpreter for Windows.
/// Captures microphone audio -> transcribes -> translates -> synthesizes speech to a chosen output device (e.g. VB-Cable).
/// </summary>
internal sealed class SimultaneousInterpreter : IDisposable
{
    private static readonly HttpClient Http = new(new HttpClientHandler { UseProxy = false }) { Timeout = TimeSpan.FromSeconds(25) };
    private readonly Preferences prefs;
    private readonly Transcriber localTranscriber;
    private readonly NoteService ai;
    private readonly List<float> captured = new(16000 * 15);
    private readonly object gate = new();
    private WaveInEvent? mic;
    private bool active;

    internal event Action<string>? StatusChanged;
    internal event Action<string, string>? Interpreted;

    internal SimultaneousInterpreter(Preferences prefs, Transcriber localTranscriber, NoteService ai)
    {
        this.prefs = prefs;
        this.localTranscriber = localTranscriber;
        this.ai = ai;
    }

    internal static IReadOnlyList<(string Id, string Name)> ListOutputDevices()
    {
        var list = new List<(string Id, string Name)> { ("", "默认播放设备") };
        try
        {
            using var enumerator = new MMDeviceEnumerator();
            foreach (var dev in enumerator.EnumerateAudioEndPoints(DataFlow.Render, DeviceState.Active))
                list.Add((dev.ID, dev.FriendlyName));
        }
        catch {}
        return list;
    }

    internal void StartSpeaking()
    {
        lock (gate)
        {
            if (active) return;
            captured.Clear();
            mic = new WaveInEvent { WaveFormat = new WaveFormat(16000, 16, 1), BufferMilliseconds = 50 };
            mic.DataAvailable += (_, e) =>
            {
                lock (gate)
                {
                    for (int i = 0; i + 1 < e.BytesRecorded; i += 2)
                        captured.Add(BitConverter.ToInt16(e.Buffer, i) / 32768f);
                }
            };
            mic.StartRecording();
            active = true;
            StatusChanged?.Invoke("正在收音（松开后自动同传）…");
        }
    }

    internal async Task StopAndInterpretAsync(string sourceLang, RecognitionLanguage targetLang, CancellationToken ct)
    {
        float[] samples;
        lock (gate)
        {
            if (!active) return;
            active = false;
            mic?.StopRecording();
            mic?.Dispose();
            mic = null;
            samples = captured.ToArray();
            captured.Clear();
        }

        if (samples.Length < 4000)
        {
            StatusChanged?.Invoke("讲话时间过短，已忽略。");
            return;
        }

        StatusChanged?.Invoke("正在识别并翻译…");
        string sourceText = await TranscribeOnceAsync(samples, sourceLang, ct).ConfigureAwait(false);
        if (string.IsNullOrWhiteSpace(sourceText))
        {
            StatusChanged?.Invoke("未识别到有效语音。");
            return;
        }

        string translated = targetLang.Code == "original" || targetLang.Code == sourceLang
            ? sourceText
            : await ai.TranslateCaption(prefs, targetLang, sourceText, ct, glossary: prefs.GlossaryTerms()).ConfigureAwait(false);

        Interpreted?.Invoke(sourceText, translated);

        if (!string.IsNullOrWhiteSpace(prefs.GetKey()))
        {
            StatusChanged?.Invoke("正在播报同传语音…");
            byte[] audio = await SynthesizeSpeechAsync(translated, ct).ConfigureAwait(false);
            await PlayAudioAsync(audio, prefs.InterpretOutputDevice, ct).ConfigureAwait(false);
        }
        StatusChanged?.Invoke("同传完成");
    }

    private async Task<string> TranscribeOnceAsync(float[] samples16k, string language, CancellationToken ct)
    {
        string provider = StreamingAsrRouter.GetProvider(prefs.AsrProvider).Id;
        string key = StreamingAsrRouter.ResolveAsrKey(prefs, provider);
        if (provider == "openai_http" && (!string.IsNullOrWhiteSpace(key) || StreamingAsrRouter.IsLoopbackUrl(prefs.AsrBaseUrl)))
        {
            string baseUrl = string.IsNullOrWhiteSpace(prefs.AsrBaseUrl) ? prefs.BaseUrl : prefs.AsrBaseUrl;
            string model = string.IsNullOrWhiteSpace(prefs.AsrModel) ? "whisper-1" : prefs.AsrModel;
            var endpoint = OpenAiCompatibleStreamingBackend.ResolveEndpoint(baseUrl);
            string prompt = OpenAiCompatibleStreamingBackend.BuildPrompt(prefs.GlossaryTerms(), []);
            return await OpenAiCompatibleStreamingBackend.TranscribeClipAsync(endpoint, model, key, samples16k, language, prompt, ct).ConfigureAwait(false);
        }
        if (Transcriber.ModelAvailable)
            return await localTranscriber.TranscribeClipAsync(samples16k, language, ct).ConfigureAwait(false);
        throw new InvalidOperationException("同传语音识别需要配置 OpenAI 兼容语音接口或导入本地 Sherpa-ONNX 模型。");
    }

    private async Task<byte[]> SynthesizeSpeechAsync(string text, CancellationToken ct)
    {
        string baseUrl = prefs.BaseUrl.Trim().TrimEnd('/');
        if (baseUrl.EndsWith("/chat/completions", StringComparison.OrdinalIgnoreCase))
            baseUrl = baseUrl[..^"/chat/completions".Length];
        var uri = new Uri(baseUrl + "/audio/speech");
        var payload = JsonSerializer.Serialize(new
        {
            model = string.IsNullOrWhiteSpace(prefs.TtsModel) ? "tts-1" : prefs.TtsModel.Trim(),
            input = text,
            voice = "alloy",
            response_format = "wav"
        });
        using var req = new HttpRequestMessage(HttpMethod.Post, uri)
        {
            Content = new StringContent(payload, Encoding.UTF8, "application/json")
        };
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", prefs.GetKey());
        using var resp = await Http.SendAsync(req, ct).ConfigureAwait(false);
        if (!resp.IsSuccessStatusCode)
            throw new HttpRequestException($"TTS 接口返回 HTTP {(int)resp.StatusCode}。");
        return await resp.Content.ReadAsByteArrayAsync(ct).ConfigureAwait(false);
    }

    private static async Task PlayAudioAsync(byte[] wavBytes, string deviceId, CancellationToken ct)
    {
        using var ms = new MemoryStream(wavBytes);
        using var reader = new WaveFileReader(ms);
        using var enumerator = new MMDeviceEnumerator();
        using var device = string.IsNullOrWhiteSpace(deviceId)
            ? enumerator.GetDefaultAudioEndpoint(DataFlow.Render, Role.Multimedia)
            : enumerator.GetDevice(deviceId);
        using var output = new WasapiOut(device, AudioClientShareMode.Shared, false, 80);
        var done = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        output.PlaybackStopped += (_, _) => done.TrySetResult(true);
        output.Init(reader);
        output.Play();
        using var reg = ct.Register(() => { output.Stop(); done.TrySetCanceled(ct); });
        await done.Task.ConfigureAwait(false);
    }

    public void Dispose()
    {
        lock (gate)
        {
            active = false;
            mic?.StopRecording();
            mic?.Dispose();
            mic = null;
        }
    }
}
