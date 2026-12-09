using System.IO;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using System.Threading.Channels;
using SherpaOnnx;

namespace LingNote;

internal sealed record AsrEngineOption(string Id, string Label, string DefaultUrl, string DefaultModel, string Hint);

internal interface IStreamingAsrBackend : IAsyncDisposable
{
    string DisplayName { get; }
    bool ProvidesNativeTranslation => false;
    Task StartAsync(CancellationToken ct);
    ValueTask PushAudioAsync(float[] samples16k, double chunkStartSeconds, CancellationToken ct);
    event Action<CaptionUpdate>? Updated;
    event Action<string>? Faulted;
}

internal static class StreamingAsrRouter
{
    internal static readonly AsrEngineOption[] Providers =
    [
        new("dashscope", "阿里云百炼（云端 · 推荐）", "wss://dashscope.aliyuncs.com/api-ws/v1/inference/", "paraformer-realtime-v2",
            "国内直连低延迟：纯原文走 Paraformer，开启跨语言翻译时自动走 Gummy 同步双语。"),
        new("deepgram", "Deepgram（云端多语种）", "wss://api.deepgram.com/v1/listen", "nova-3",
            "低延迟流式识别，支持多语种混说与专业术语热词（需可访问海外网络）。"),
        new("sherpa_twopass", "本地离线识别（免费 · 无需网络）", "", "zipformer+sensevoice",
            "完全在本机离线运行：实时流式出字 + 句末自动校对纠错，无需联网。"),
        new("openai_http", "自定义接口（OpenAI 兼容）", "https://api.openai.com/v1", "whisper-1",
            "支持 Groq、vLLM 或本地自托管的 OpenAI 兼容语音识别接口。")
    ];

    internal static AsrEngineOption GetProvider(string? id)
    {
        if (string.Equals(id, "local_whisper", StringComparison.OrdinalIgnoreCase))
            return Providers[2];
        return Providers.FirstOrDefault(p => string.Equals(p.Id, id, StringComparison.OrdinalIgnoreCase)) ?? Providers[0];
    }

    internal static bool IsReady(Preferences prefs, out string reason)
    {
        var provider = GetProvider(prefs.AsrProvider).Id;
        if (provider == "sherpa_twopass")
        {
            if (SherpaOnnxModels.AnyAvailable) { reason = ""; return true; }
            reason = "请在「设置 → 语音与字幕」导入本地 Sherpa-ONNX 模型，或切换到云端流式识别。";
            return false;
        }
        string key = ResolveAsrKey(prefs, provider);
        if (!string.IsNullOrWhiteSpace(key))
        {
            reason = "";
            return true;
        }
        if (provider == "openai_http" && IsLoopbackUrl(prefs.AsrBaseUrl))
        {
            reason = "";
            return true;
        }
        if (SherpaOnnxModels.AnyAvailable)
        {
            reason = "";
            return true;
        }
        reason = $"请在「设置 → 语音与字幕」填写 {GetProvider(provider).Label} 的 API Key，或导入本地 Sherpa-ONNX 模型。";
        return false;
    }

    internal static string ResolveAsrKey(Preferences prefs, string provider)
    {
        string asrKey = prefs.GetAsrKey();
        if (!string.IsNullOrWhiteSpace(asrKey)) return asrKey;
        // If user uses DashScope or OpenAI for AI notes and didn't set a separate ASR key, reuse it seamlessly.
        if (provider == "dashscope" && prefs.BaseUrl.Contains("dashscope", StringComparison.OrdinalIgnoreCase))
            return prefs.GetKey();
        if (provider == "openai_http" && string.IsNullOrWhiteSpace(prefs.AsrBaseUrl))
            return prefs.GetKey();
        return "";
    }

    internal static bool IsLoopbackUrl(string? url) =>
        Uri.TryCreate(url?.Trim(), UriKind.Absolute, out var uri) && uri.IsLoopback;

    internal static IStreamingAsrBackend Create(Preferences prefs, Transcriber localTranscriber, string language, bool translateToEnglish, string? targetLanguage = null)
    {
        var provider = GetProvider(prefs.AsrProvider).Id;
        string key = ResolveAsrKey(prefs, provider);
        string[] glossary = prefs.GlossaryTerms();

        if (provider == "deepgram" && !string.IsNullOrWhiteSpace(key))
            return new DeepgramStreamingBackend(prefs.AsrBaseUrl, prefs.AsrModel, key, language, glossary);
        if (provider == "dashscope" && !string.IsNullOrWhiteSpace(key))
            return new DashScopeStreamingBackend(prefs.AsrBaseUrl, prefs.AsrModel, key, language, targetLanguage, glossary);
        if (provider == "openai_http" && (!string.IsNullOrWhiteSpace(key) || IsLoopbackUrl(prefs.AsrBaseUrl)))
        {
            string baseUrl = string.IsNullOrWhiteSpace(prefs.AsrBaseUrl) ? prefs.BaseUrl : prefs.AsrBaseUrl;
            string model = string.IsNullOrWhiteSpace(prefs.AsrModel) ? "whisper-1" : prefs.AsrModel;
            return new OpenAiCompatibleStreamingBackend(baseUrl, model, key, language, glossary);
        }
        return new SherpaTwoPassStreamingBackend(language, glossary);
    }
}

/// <summary>
/// Deepgram Nova-3 / Nova-2 bidirectional WebSocket streaming ASR backend.
/// </summary>
internal sealed class DeepgramStreamingBackend : IStreamingAsrBackend
{
    private readonly Uri endpoint;
    private readonly string apiKey;
    private readonly string language;
    private readonly ClientWebSocket socket = new();
    private readonly Channel<byte[]> outgoing = Channel.CreateBounded<byte[]>(new BoundedChannelOptions(64) { FullMode = BoundedChannelFullMode.DropOldest });
    private CancellationTokenSource? lifecycle;
    private Task? sendLoop;
    private Task? receiveLoop;
    private double streamSeconds;

    public string DisplayName => "Deepgram 流式";
    public event Action<CaptionUpdate>? Updated;
    public event Action<string>? Faulted;

    internal DeepgramStreamingBackend(string baseUrl, string model, string apiKey, string language, string[] glossary)
    {
        this.apiKey = apiKey;
        this.language = language;
        endpoint = BuildUri(baseUrl, model, language, glossary);
    }

    internal static Uri BuildUri(string baseUrl, string model, string language, string[] glossary)
    {
        string root = string.IsNullOrWhiteSpace(baseUrl) ? "wss://api.deepgram.com/v1/listen" : baseUrl.Trim();
        string resolvedModel = string.IsNullOrWhiteSpace(model) ? "nova-3" : model.Trim();
        string lang = MapLanguage(language, resolvedModel);
        var query = new List<string>
        {
            $"model={Uri.EscapeDataString(resolvedModel)}",
            "encoding=linear16",
            "sample_rate=16000",
            "channels=1",
            "interim_results=true",
            "punctuate=true",
            "smart_format=true",
            "endpointing=300",
            "utterance_end_ms=1000",
            $"language={Uri.EscapeDataString(lang)}"
        };
        bool useKeyterm = resolvedModel.StartsWith("nova-3", StringComparison.OrdinalIgnoreCase);
        foreach (string term in glossary.Take(25))
            query.Add($"{(useKeyterm ? "keyterm" : "keywords")}={Uri.EscapeDataString(term)}");
        string sep = root.Contains('?') ? "&" : "?";
        return new Uri(root + sep + string.Join("&", query));
    }

    private static string MapLanguage(string code, string model) => code.ToLowerInvariant() switch
    {
        "auto" => model.StartsWith("nova-3", StringComparison.OrdinalIgnoreCase) ? "multi" : "zh-CN",
        "zh" => "zh-CN",
        "yue" => "zh-HK",
        "en" => "en",
        "ja" => "ja",
        "ko" => "ko",
        "fr" => "fr",
        "de" => "de",
        "es" => "es",
        "ru" => "ru",
        "pt" => "pt",
        "it" => "it",
        _ => "multi"
    };

    public async Task StartAsync(CancellationToken ct)
    {
        lifecycle = CancellationTokenSource.CreateLinkedTokenSource(ct);
        socket.Options.SetRequestHeader("Authorization", "Token " + apiKey);
        socket.Options.KeepAliveInterval = TimeSpan.FromSeconds(15);
        await socket.ConnectAsync(endpoint, lifecycle.Token).ConfigureAwait(false);
        sendLoop = Task.Run(() => SendLoopAsync(lifecycle.Token));
        receiveLoop = Task.Run(() => ReceiveLoopAsync(lifecycle.Token));
    }

    public ValueTask PushAudioAsync(float[] samples16k, double chunkStartSeconds, CancellationToken ct)
    {
        streamSeconds = chunkStartSeconds;
        if (samples16k.Length == 0) return ValueTask.CompletedTask;
        outgoing.Writer.TryWrite(Pcm16Converter.FloatToPcm16(samples16k));
        return ValueTask.CompletedTask;
    }

    private async Task SendLoopAsync(CancellationToken ct)
    {
        try
        {
            var keepAlivePayload = Encoding.UTF8.GetBytes("""{"type":"KeepAlive"}""");
            while (!ct.IsCancellationRequested)
            {
                using var waitCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                waitCts.CancelAfter(TimeSpan.FromSeconds(5));
                try
                {
                    var pcm = await outgoing.Reader.ReadAsync(waitCts.Token).ConfigureAwait(false);
                    if (socket.State == WebSocketState.Open)
                        await socket.SendAsync(pcm, WebSocketMessageType.Binary, true, ct).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (!ct.IsCancellationRequested)
                {
                    if (socket.State == WebSocketState.Open)
                        await socket.SendAsync(keepAlivePayload, WebSocketMessageType.Text, true, ct).ConfigureAwait(false);
                }
            }
        }
        catch (OperationCanceledException) {}
        catch (Exception ex) { Faulted?.Invoke("Deepgram 发送中断：" + ex.Message); }
    }

    private async Task ReceiveLoopAsync(CancellationToken ct)
    {
        var buffer = new byte[16384];
        using var message = new MemoryStream();
        try
        {
            while (!ct.IsCancellationRequested && socket.State == WebSocketState.Open)
            {
                message.SetLength(0);
                WebSocketReceiveResult result;
                do
                {
                    result = await socket.ReceiveAsync(buffer, ct).ConfigureAwait(false);
                    if (result.MessageType == WebSocketMessageType.Close) return;
                    message.Write(buffer, 0, result.Count);
                } while (!result.EndOfMessage);

                if (result.MessageType != WebSocketMessageType.Text) continue;
                string json = Encoding.UTF8.GetString(message.GetBuffer(), 0, (int)message.Length);
                var update = ParseMessage(json, Volatile.Read(ref streamSeconds), language);
                if (update != null) Updated?.Invoke(update);
            }
        }
        catch (OperationCanceledException) {}
        catch (Exception ex) { Faulted?.Invoke("Deepgram 连接中断：" + ex.Message); }
    }

    internal static CaptionUpdate? ParseMessage(string json, double fallbackSeconds, string language)
    {
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;
        if (!root.TryGetProperty("type", out var typeProp) || typeProp.GetString() != "Results") return null;
        if (!root.TryGetProperty("channel", out var channel) ||
            !channel.TryGetProperty("alternatives", out var alternatives) ||
            alternatives.GetArrayLength() == 0) return null;

        string transcript = alternatives[0].TryGetProperty("transcript", out var t) ? (t.GetString() ?? "").Trim() : "";
        if (string.IsNullOrWhiteSpace(transcript)) return null;
        if (language is "zh" or "yue") transcript = ChineseCaptionText.Simplify(transcript);

        double start = root.TryGetProperty("start", out var startProp) && startProp.ValueKind == JsonValueKind.Number
            ? startProp.GetDouble() : fallbackSeconds;
        bool isFinal = root.TryGetProperty("is_final", out var finalProp) && finalProp.ValueKind == JsonValueKind.True;
        var line = new CaptionLine(start, transcript);
        return isFinal ? new CaptionUpdate([line], null, false) : new CaptionUpdate([], line, false);
    }

    public async ValueTask DisposeAsync()
    {
        outgoing.Writer.TryComplete();
        try
        {
            if (socket.State == WebSocketState.Open)
            {
                var closeMsg = Encoding.UTF8.GetBytes("""{"type":"CloseStream"}""");
                using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(1));
                await socket.SendAsync(closeMsg, WebSocketMessageType.Text, true, cts.Token).ConfigureAwait(false);
                await socket.CloseAsync(WebSocketCloseStatus.NormalClosure, "done", cts.Token).ConfigureAwait(false);
            }
        }
        catch {}
        lifecycle?.Cancel();
        if (sendLoop != null) try { await sendLoop.ConfigureAwait(false); } catch {}
        if (receiveLoop != null) try { await receiveLoop.ConfigureAwait(false); } catch {}
        socket.Dispose();
        lifecycle?.Dispose();
    }
}

/// <summary>
/// Alibaba Cloud DashScope (Bailian) bidirectional WebSocket backend.
/// Uses Paraformer-realtime for transcription-only, and automatically upgrades to Gummy (gummy-realtime-v1)
/// for single-pass simultaneous ASR + real-time translation when a target language is selected.
/// </summary>
internal sealed class DashScopeStreamingBackend : IStreamingAsrBackend
{
    private static readonly HashSet<string> GummyTargets = new(["zh", "en", "ja", "ko", "fr", "de", "es", "ru", "pt", "it"], StringComparer.OrdinalIgnoreCase);
    private readonly Uri endpoint;
    private readonly string model;
    private readonly string apiKey;
    private readonly string language;
    private readonly string? targetLanguage;
    private readonly bool useGummy;
    private readonly string taskId = Guid.NewGuid().ToString("N");
    private readonly ClientWebSocket socket = new();
    private readonly Channel<byte[]> outgoing = Channel.CreateBounded<byte[]>(new BoundedChannelOptions(64) { FullMode = BoundedChannelFullMode.DropOldest });
    private readonly TaskCompletionSource<bool> taskStarted = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private CancellationTokenSource? lifecycle;
    private Task? sendLoop;
    private Task? receiveLoop;
    private double streamSeconds;

    public string DisplayName => useGummy ? "百炼 Gummy 双语同传" : "阿里云百炼流式";
    public bool ProvidesNativeTranslation => useGummy;
    public event Action<CaptionUpdate>? Updated;
    public event Action<string>? Faulted;

    internal DashScopeStreamingBackend(string baseUrl, string model, string apiKey, string language, string? targetLanguage, string[] glossary)
    {
        endpoint = new Uri(string.IsNullOrWhiteSpace(baseUrl) ? "wss://dashscope.aliyuncs.com/api-ws/v1/inference/" : baseUrl.Trim());
        this.apiKey = apiKey;
        this.language = language;
        bool wantsTranslation = !string.IsNullOrWhiteSpace(targetLanguage) &&
            targetLanguage != "original" &&
            !string.Equals(targetLanguage, language, StringComparison.OrdinalIgnoreCase) &&
            GummyTargets.Contains(targetLanguage);
        useGummy = wantsTranslation || model.Contains("gummy", StringComparison.OrdinalIgnoreCase);
        this.targetLanguage = wantsTranslation ? targetLanguage : null;
        this.model = useGummy
            ? (model.Contains("gummy", StringComparison.OrdinalIgnoreCase) ? model.Trim() : "gummy-realtime-v1")
            : (string.IsNullOrWhiteSpace(model) ? "paraformer-realtime-v2" : model.Trim());
        _ = glossary;
    }

    public async Task StartAsync(CancellationToken ct)
    {
        lifecycle = CancellationTokenSource.CreateLinkedTokenSource(ct);
        socket.Options.SetRequestHeader("Authorization", "bearer " + apiKey);
        socket.Options.KeepAliveInterval = TimeSpan.FromSeconds(15);
        await socket.ConnectAsync(endpoint, lifecycle.Token).ConfigureAwait(false);

        string runTask = BuildRunTaskJson(taskId, model, language, targetLanguage, useGummy);
        await socket.SendAsync(Encoding.UTF8.GetBytes(runTask), WebSocketMessageType.Text, true, lifecycle.Token).ConfigureAwait(false);

        receiveLoop = Task.Run(() => ReceiveLoopAsync(lifecycle.Token));
        using var startTimeout = CancellationTokenSource.CreateLinkedTokenSource(lifecycle.Token);
        startTimeout.CancelAfter(TimeSpan.FromSeconds(10));
        await taskStarted.Task.WaitAsync(startTimeout.Token).ConfigureAwait(false);
        sendLoop = Task.Run(() => SendLoopAsync(lifecycle.Token));
    }

    internal static string BuildRunTaskJson(string taskId, string model, string language, string? targetLanguage, bool useGummy)
    {
        if (useGummy)
        {
            var parameters = new Dictionary<string, object>
            {
                ["format"] = "pcm",
                ["sample_rate"] = 16000,
                ["transcription_enabled"] = true,
                ["translation_enabled"] = !string.IsNullOrWhiteSpace(targetLanguage)
            };
            if (language != "auto")
                parameters["source_language"] = language == "yue" ? "yue" : language;
            if (!string.IsNullOrWhiteSpace(targetLanguage))
                parameters["translation_target_languages"] = new[] { targetLanguage };
            return JsonSerializer.Serialize(new
            {
                header = new { action = "run-task", task_id = taskId, streaming = "duplex" },
                payload = new
                {
                    task_group = "audio",
                    task = "asr",
                    function = "recognition",
                    model,
                    parameters,
                    input = new { }
                }
            });
        }

        var hints = language == "auto" ? new[] { "zh", "en" } : new[] { language == "yue" ? "yue" : language };
        return JsonSerializer.Serialize(new
        {
            header = new { action = "run-task", task_id = taskId, streaming = "duplex" },
            payload = new
            {
                task_group = "audio",
                task = "asr",
                function = "recognition",
                model,
                parameters = new
                {
                    format = "pcm",
                    sample_rate = 16000,
                    language_hints = hints,
                    punctuation_prediction_enabled = true,
                    inverse_text_normalization_enabled = true
                },
                input = new { }
            }
        });
    }

    public ValueTask PushAudioAsync(float[] samples16k, double chunkStartSeconds, CancellationToken ct)
    {
        streamSeconds = chunkStartSeconds;
        if (samples16k.Length == 0) return ValueTask.CompletedTask;
        outgoing.Writer.TryWrite(Pcm16Converter.FloatToPcm16(samples16k));
        return ValueTask.CompletedTask;
    }

    private async Task SendLoopAsync(CancellationToken ct)
    {
        try
        {
            await foreach (var pcm in outgoing.Reader.ReadAllAsync(ct).ConfigureAwait(false))
            {
                if (socket.State == WebSocketState.Open)
                    await socket.SendAsync(pcm, WebSocketMessageType.Binary, true, ct).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) {}
        catch (Exception ex) { Faulted?.Invoke("百炼音频发送中断：" + ex.Message); }
    }

    private async Task ReceiveLoopAsync(CancellationToken ct)
    {
        var buffer = new byte[16384];
        using var message = new MemoryStream();
        try
        {
            while (!ct.IsCancellationRequested && socket.State == WebSocketState.Open)
            {
                message.SetLength(0);
                WebSocketReceiveResult result;
                do
                {
                    result = await socket.ReceiveAsync(buffer, ct).ConfigureAwait(false);
                    if (result.MessageType == WebSocketMessageType.Close) return;
                    message.Write(buffer, 0, result.Count);
                } while (!result.EndOfMessage);

                if (result.MessageType != WebSocketMessageType.Text) continue;
                string json = Encoding.UTF8.GetString(message.GetBuffer(), 0, (int)message.Length);
                var (eventName, update, error) = ParseMessage(json, Volatile.Read(ref streamSeconds), language, targetLanguage);
                if (eventName == "task-started") taskStarted.TrySetResult(true);
                else if (eventName == "task-failed")
                {
                    string err = error ?? "百炼流式任务启动失败，请检查 API Key 和模型名称。";
                    taskStarted.TrySetException(new IOException(err));
                    Faulted?.Invoke(err);
                    return;
                }
                else if (update != null) Updated?.Invoke(update);
            }
        }
        catch (OperationCanceledException) {}
        catch (Exception ex)
        {
            taskStarted.TrySetException(ex);
            Faulted?.Invoke("百炼流式连接中断：" + ex.Message);
        }
    }

    internal static (string Event, CaptionUpdate? Update, string? Error) ParseMessage(string json, double fallbackSeconds, string language, string? targetLanguage = null)
    {
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;
        string ev = root.TryGetProperty("header", out var header) && header.TryGetProperty("event", out var evProp)
            ? evProp.GetString() ?? "" : "";
        if (ev == "task-failed")
        {
            string msg = header.TryGetProperty("error_message", out var errProp) ? errProp.GetString() ?? "识别任务失败" : "识别任务失败";
            return (ev, null, msg);
        }
        if (ev != "result-generated") return (ev, null, null);
        if (!root.TryGetProperty("payload", out var payload) ||
            !payload.TryGetProperty("output", out var output))
            return (ev, null, null);

        // Gummy simultaneous translation format: payload.output.transcription + payload.output.translations[]
        if (output.TryGetProperty("transcription", out var transcription) && transcription.ValueKind == JsonValueKind.Object)
        {
            string text = transcription.TryGetProperty("text", out var tProp) ? (tProp.GetString() ?? "").Trim() : "";
            string? translated = null;
            bool transEnd = false;
            if (output.TryGetProperty("translations", out var translations) &&
                translations.ValueKind == JsonValueKind.Array && translations.GetArrayLength() > 0)
            {
                var first = translations[0];
                string rawTrans = first.TryGetProperty("text", out var trProp) ? (trProp.GetString() ?? "").Trim() : "";
                if (!string.IsNullOrWhiteSpace(rawTrans))
                    translated = targetLanguage is "zh" ? ChineseCaptionText.Simplify(rawTrans) : rawTrans;
                transEnd = first.TryGetProperty("sentence_end", out var teProp) && teProp.ValueKind == JsonValueKind.True;
            }
            if (string.IsNullOrWhiteSpace(text) && string.IsNullOrWhiteSpace(translated)) return (ev, null, null);
            if (language is "zh" or "yue") text = ChineseCaptionText.Simplify(text);
            double start = transcription.TryGetProperty("begin_time", out var bProp) && bProp.ValueKind == JsonValueKind.Number
                ? bProp.GetDouble() / 1000.0 : fallbackSeconds;
            bool isFinal = (transcription.TryGetProperty("sentence_end", out var seProp) && seProp.ValueKind == JsonValueKind.True) || transEnd;
            var line = new CaptionLine(start, string.IsNullOrWhiteSpace(text) ? translated! : text, translated);
            return (ev, isFinal ? new CaptionUpdate([line], null, false) : new CaptionUpdate([], line, false), null);
        }

        // Paraformer format: payload.output.sentence
        if (!output.TryGetProperty("sentence", out var sentence))
            return (ev, null, null);

        string sText = sentence.TryGetProperty("text", out var textProp) ? (textProp.GetString() ?? "").Trim() : "";
        if (string.IsNullOrWhiteSpace(sText)) return (ev, null, null);
        if (language is "zh" or "yue") sText = ChineseCaptionText.Simplify(sText);

        double sStart = sentence.TryGetProperty("begin_time", out var beginProp) && beginProp.ValueKind == JsonValueKind.Number
            ? beginProp.GetDouble() / 1000.0 : fallbackSeconds;
        bool sFinal = sentence.TryGetProperty("sentence_end", out var endProp) && endProp.ValueKind == JsonValueKind.True;
        var sLine = new CaptionLine(sStart, sText);
        return (ev, sFinal ? new CaptionUpdate([sLine], null, false) : new CaptionUpdate([], sLine, false), null);
    }

    public async ValueTask DisposeAsync()
    {
        outgoing.Writer.TryComplete();
        try
        {
            if (socket.State == WebSocketState.Open)
            {
                var finish = JsonSerializer.Serialize(new
                {
                    header = new { action = "finish-task", task_id = taskId, streaming = "duplex" },
                    payload = new { input = new { } }
                });
                using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(1));
                await socket.SendAsync(Encoding.UTF8.GetBytes(finish), WebSocketMessageType.Text, true, cts.Token).ConfigureAwait(false);
                await socket.CloseAsync(WebSocketCloseStatus.NormalClosure, "done", cts.Token).ConfigureAwait(false);
            }
        }
        catch {}
        lifecycle?.Cancel();
        if (sendLoop != null) try { await sendLoop.ConfigureAwait(false); } catch {}
        if (receiveLoop != null) try { await receiveLoop.ConfigureAwait(false); } catch {}
        socket.Dispose();
        lifecycle?.Dispose();
    }
}

/// <summary>
/// OpenAI-compatible HTTP /v1/audio/transcriptions client & VAD-driven streaming backend.
/// Works with OpenAI, Groq (whisper-large-v3-turbo), self-hosted vLLM (Qwen3-ASR), and faster-whisper-server.
/// </summary>
internal sealed class OpenAiCompatibleStreamingBackend : IStreamingAsrBackend
{
    private static readonly HttpClient Http = new(new HttpClientHandler { UseProxy = false }) { Timeout = TimeSpan.FromSeconds(30) };
    private readonly Uri endpoint;
    private readonly string model;
    private readonly string apiKey;
    private readonly string language;
    private readonly string[] glossary;
    private readonly AdaptiveSpeechVad vad = new(startConfirmMs: 60, endSilenceMs: 440);
    private readonly List<float> speechBuffer = new(16000 * 12);
    private readonly List<string> recentConfirmed = new();
    private double speechStartSeconds;
    private DateTime lastInterimAt = DateTime.MinValue;
    private bool inSpeech;
    private int busy;

    public string DisplayName => "OpenAI 兼容流式";
    public event Action<CaptionUpdate>? Updated;
    public event Action<string>? Faulted;

    internal OpenAiCompatibleStreamingBackend(string baseUrl, string model, string apiKey, string language, string[] glossary)
    {
        endpoint = ResolveEndpoint(baseUrl);
        this.model = string.IsNullOrWhiteSpace(model) ? "whisper-1" : model.Trim();
        this.apiKey = apiKey;
        this.language = language;
        this.glossary = glossary;
    }

    internal static Uri ResolveEndpoint(string baseUrl)
    {
        string raw = string.IsNullOrWhiteSpace(baseUrl) ? "https://api.openai.com/v1" : baseUrl.Trim().TrimEnd('/');
        if (!Uri.TryCreate(raw, UriKind.Absolute, out var uri))
            throw new ArgumentException("语音识别接口地址格式无效。");
        string path = uri.AbsolutePath.TrimEnd('/');
        if (path.EndsWith("/audio/transcriptions", StringComparison.OrdinalIgnoreCase)) return uri;
        if (path.EndsWith("/chat/completions", StringComparison.OrdinalIgnoreCase))
            raw = raw[..^"/chat/completions".Length];
        return new Uri(raw.TrimEnd('/') + "/audio/transcriptions");
    }

    public Task StartAsync(CancellationToken ct) => Task.CompletedTask;

    public async ValueTask PushAudioAsync(float[] samples16k, double chunkStartSeconds, CancellationToken ct)
    {
        if (samples16k.Length == 0) return;
        bool finalize = false;
        for (int pos = 0; pos + AdaptiveSpeechVad.FrameSamples <= samples16k.Length; pos += AdaptiveSpeechVad.FrameSamples)
        {
            var frame = samples16k.AsSpan(pos, AdaptiveSpeechVad.FrameSamples);
            var decision = vad.ProcessFrame(frame);
            if (decision.SpeechStarted)
            {
                inSpeech = true;
                speechStartSeconds = chunkStartSeconds + (double)pos / AdaptiveSpeechVad.SampleRate;
                speechBuffer.Clear();
            }
            if (inSpeech)
            {
                speechBuffer.AddRange(frame);
                if (decision.SpeechEnded || speechBuffer.Count >= AdaptiveSpeechVad.SampleRate * 10)
                {
                    finalize = true;
                    inSpeech = false;
                    break;
                }
            }
        }

        if (finalize && speechBuffer.Count >= AdaptiveSpeechVad.SampleRate / 4)
        {
            var clip = speechBuffer.ToArray();
            double start = speechStartSeconds;
            speechBuffer.Clear();
            await TranscribeAndEmitAsync(clip, start, isFinal: true, ct).ConfigureAwait(false);
        }
        else if (inSpeech && speechBuffer.Count >= AdaptiveSpeechVad.SampleRate &&
                 (DateTime.UtcNow - lastInterimAt).TotalMilliseconds >= 1300 &&
                 Interlocked.CompareExchange(ref busy, 1, 0) == 0)
        {
            lastInterimAt = DateTime.UtcNow;
            var clip = speechBuffer.ToArray();
            double start = speechStartSeconds;
            _ = Task.Run(async () =>
            {
                try { await TranscribeAndEmitAsync(clip, start, isFinal: false, ct).ConfigureAwait(false); }
                finally { Interlocked.Exchange(ref busy, 0); }
            }, ct);
        }
    }

    private async Task TranscribeAndEmitAsync(float[] clip, double startSeconds, bool isFinal, CancellationToken ct)
    {
        try
        {
            string prompt = BuildPrompt(glossary, recentConfirmed);
            string text = await TranscribeClipAsync(endpoint, model, apiKey, clip, language, prompt, ct).ConfigureAwait(false);
            if (string.IsNullOrWhiteSpace(text)) return;
            if (language is "zh" or "yue") text = ChineseCaptionText.Simplify(text);
            var line = new CaptionLine(startSeconds, text);
            if (isFinal)
            {
                recentConfirmed.Add(text);
                if (recentConfirmed.Count > 4) recentConfirmed.RemoveAt(0);
                Updated?.Invoke(new CaptionUpdate([line], null, false));
            }
            else
            {
                Updated?.Invoke(new CaptionUpdate([], line, false));
            }
        }
        catch (OperationCanceledException) {}
        catch (Exception ex) { Faulted?.Invoke("语音识别请求失败：" + ex.Message); }
    }

    internal static string BuildPrompt(string[] glossary, IReadOnlyList<string> recent)
    {
        var sb = new StringBuilder();
        if (glossary.Length > 0) sb.Append("术语：").Append(string.Join("、", glossary.Take(30))).Append("。");
        if (recent.Count > 0) sb.Append(string.Join(" ", recent.TakeLast(3)));
        string prompt = sb.ToString().Trim();
        return prompt.Length > 240 ? prompt[^240..] : prompt;
    }

    internal static async Task<string> TranscribeClipAsync(Uri endpoint, string model, string apiKey, float[] samples16k, string language, string prompt, CancellationToken ct)
    {
        byte[] wav = Pcm16Converter.EncodeWav16kMono(samples16k);
        using var form = new MultipartFormDataContent();
        var fileContent = new ByteArrayContent(wav);
        fileContent.Headers.ContentType = new MediaTypeHeaderValue("audio/wav");
        form.Add(fileContent, "file", "clip.wav");
        form.Add(new StringContent(model), "model");
        if (language != "auto")
            form.Add(new StringContent(RecognitionLanguages.WhisperCode(language)), "language");
        if (!string.IsNullOrWhiteSpace(prompt))
            form.Add(new StringContent(prompt), "prompt");

        using var req = new HttpRequestMessage(HttpMethod.Post, endpoint) { Content = form };
        if (!string.IsNullOrWhiteSpace(apiKey))
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", apiKey);
        using var resp = await Http.SendAsync(req, ct).ConfigureAwait(false);
        string body = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        if (!resp.IsSuccessStatusCode)
            throw new HttpRequestException($"HTTP {(int)resp.StatusCode}");
        using var doc = JsonDocument.Parse(body);
        return doc.RootElement.TryGetProperty("text", out var textProp) ? (textProp.GetString() ?? "").Trim() : "";
    }

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;
}

/// <summary>
/// Local two-pass Sherpa-ONNX streaming backend:
/// Pass 1: OnlineRecognizer (Streaming Zipformer + hotwords) for ~150-300ms live draft.
/// Pass 2: OfflineRecognizer (SenseVoice-Small) on endpoint for punctuated, ITN-normalized final text.
/// </summary>
internal sealed class SherpaTwoPassStreamingBackend : IStreamingAsrBackend
{
    private const int MaxUtteranceSamples = 16000 * 14;
    private readonly string language;
    private readonly string[] glossary;
    private readonly AdaptiveSpeechVad vad = new(startConfirmMs: 60, endSilenceMs: 700);
    private readonly List<float> utteranceAudio = new(MaxUtteranceSamples);
    private OnlineRecognizer? pass1;
    private OnlineStream? stream;
    private OfflineRecognizer? pass2;
    private string? tempHotwordsFile;
    private double utteranceStartSeconds;
    private bool hasUtteranceStart;
    private string lastDraft = "";
    private bool inSpeech;

    public string DisplayName => pass2 != null ? "本地 Sherpa 双遍" : "本地 Sherpa 流式";
    public event Action<CaptionUpdate>? Updated;
    public event Action<string>? Faulted;

    internal SherpaTwoPassStreamingBackend(string language, string[] glossary)
    {
        this.language = language;
        this.glossary = glossary;
    }

    public Task StartAsync(CancellationToken ct)
    {
        return Task.Run(() =>
        {
            ct.ThrowIfCancellationRequested();
            var streamingFiles = SherpaOnnxModels.FindStreaming();
            var senseVoiceFiles = SherpaOnnxModels.FindSenseVoice();
            if (streamingFiles == null && senseVoiceFiles == null)
                throw new InvalidOperationException("未找到本地 Sherpa-ONNX 模型。请在「设置 → 语音与字幕」导入模型目录。");
            if (streamingFiles != null)
            {
                pass1 = SherpaOnnxModels.CreateOnlineRecognizer(streamingFiles, glossary, out tempHotwordsFile);
                stream = pass1.CreateStream();
            }
            if (senseVoiceFiles != null)
                pass2 = SherpaOnnxModels.CreateSenseVoiceRecognizer(senseVoiceFiles, language);
        }, ct);
    }

    public ValueTask PushAudioAsync(float[] samples16k, double chunkStartSeconds, CancellationToken ct)
    {
        if (samples16k.Length == 0) return ValueTask.CompletedTask;
        try
        {
            bool vadEnded = false;
            for (int pos = 0; pos + AdaptiveSpeechVad.FrameSamples <= samples16k.Length; pos += AdaptiveSpeechVad.FrameSamples)
            {
                var decision = vad.ProcessFrame(samples16k.AsSpan(pos, AdaptiveSpeechVad.FrameSamples));
                if (decision.SpeechStarted && !inSpeech)
                {
                    inSpeech = true;
                    if (!hasUtteranceStart)
                    {
                        utteranceStartSeconds = chunkStartSeconds + (double)pos / AdaptiveSpeechVad.SampleRate;
                        hasUtteranceStart = true;
                    }
                }
                if (decision.SpeechEnded && inSpeech)
                {
                    inSpeech = false;
                    vadEnded = true;
                }
            }

            if (inSpeech || utteranceAudio.Count > 0)
                utteranceAudio.AddRange(samples16k);

            if (pass1 != null && stream != null)
            {
                stream.AcceptWaveform(16000, samples16k);
                while (pass1.IsReady(stream))
                    pass1.Decode(stream);

                string text = FormatText(pass1.GetResult(stream).Text);
                bool endpoint = pass1.IsEndpoint(stream) || (vadEnded && text.Length > 0) || utteranceAudio.Count >= MaxUtteranceSamples;

                if (endpoint)
                {
                    if (!hasUtteranceStart) utteranceStartSeconds = chunkStartSeconds;
                    string finalText = RunPass2OrFallback(text);
                    pass1.Reset(stream);
                    utteranceAudio.Clear();
                    inSpeech = false;
                    hasUtteranceStart = false;
                    lastDraft = "";
                    if (!string.IsNullOrWhiteSpace(finalText))
                        Updated?.Invoke(new CaptionUpdate([new CaptionLine(utteranceStartSeconds, finalText)], null, false));
                }
                else if (!string.IsNullOrWhiteSpace(text) && text != lastDraft)
                {
                    lastDraft = text;
                    if (!hasUtteranceStart)
                    {
                        utteranceStartSeconds = chunkStartSeconds;
                        hasUtteranceStart = true;
                    }
                    Updated?.Invoke(new CaptionUpdate([], new CaptionLine(utteranceStartSeconds, text), false));
                }
            }
            else if (pass2 != null && (vadEnded || utteranceAudio.Count >= MaxUtteranceSamples) && utteranceAudio.Count >= 4800)
            {
                string finalText = RunPass2OrFallback("");
                utteranceAudio.Clear();
                inSpeech = false;
                hasUtteranceStart = false;
                if (!string.IsNullOrWhiteSpace(finalText))
                    Updated?.Invoke(new CaptionUpdate([new CaptionLine(utteranceStartSeconds, finalText)], null, false));
            }
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex) { Faulted?.Invoke("本地 Sherpa-ONNX 识别异常：" + ex.Message); }
        return ValueTask.CompletedTask;
    }

    private string RunPass2OrFallback(string pass1Text)
    {
        if (pass2 != null && utteranceAudio.Count >= 3200)
        {
            using var offlineStream = pass2.CreateStream();
            offlineStream.AcceptWaveform(16000, utteranceAudio.ToArray());
            pass2.Decode(offlineStream);
            string rescored = FormatText(offlineStream.Result.Text);
            if (!string.IsNullOrWhiteSpace(rescored)) return rescored;
        }
        return pass1Text;
    }

    private string FormatText(string? raw)
    {
        string text = (raw ?? "").Trim();
        if (text.Length == 0) return "";
        text = NormalizeAllCapsEnglish(text);
        return language is "zh" or "yue" or "auto" ? ChineseCaptionText.Simplify(text) : text;
    }

    internal static string NormalizeAllCapsEnglish(string text)
    {
        int upper = 0;
        foreach (char ch in text)
        {
            if (ch is >= 'a' and <= 'z') return text; // Already mixed/lower case (e.g. SenseVoice)
            if (ch is >= 'A' and <= 'Z') upper++;
        }
        if (upper < 2) return text;

        var words = text.ToLowerInvariant().Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (words.Length == 0) return text;
        for (int i = 0; i < words.Length; i++)
        {
            string w = words[i];
            if (i == 0 && char.IsLetter(w[0]))
                words[i] = char.ToUpperInvariant(w[0]) + w[1..];
            else if (w is "i" or "i'm" or "i'll" or "i've" or "i'd")
                words[i] = "I" + w[1..];
        }
        return string.Join(' ', words);
    }

    public ValueTask DisposeAsync()
    {
        stream?.Dispose();
        pass1?.Dispose();
        pass2?.Dispose();
        if (!string.IsNullOrEmpty(tempHotwordsFile))
            try { File.Delete(tempHotwordsFile); } catch {}
        return ValueTask.CompletedTask;
    }
}
