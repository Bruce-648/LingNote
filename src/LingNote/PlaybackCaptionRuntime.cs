using System.IO;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using NAudio.Wave;

namespace LingNote;

internal static class PlaybackCaptionRuntime
{
    private static readonly JsonSerializerOptions Json = new() { PropertyNameCaseInsensitive = true };
    private static readonly HttpClient Http = new(new HttpClientHandler { UseProxy = false }) { Timeout = TimeSpan.FromMinutes(3) };

    internal static string CachePath(string media, string? subtitles, string source, string target, string provider = "")
    {
        static string Stamp(string name)
        {
            var file = new FileInfo(name);
            return $"{file.FullName}\n{file.Length}\n{file.LastWriteTimeUtc.Ticks}";
        }
        string identity = $"vad-asr-v2\n{Stamp(media)}\n{(subtitles == null ? "" : Stamp(subtitles))}\n{source}\n{target}\n{provider}";
        string key = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(identity)));
        return Path.Combine(Paths.Root, "playback-subtitles", key + ".json");
    }

    internal static async Task<TimedSubtitleTrack?> ReadCache(string file, CancellationToken token)
    {
        try
        {
            if (!File.Exists(file)) return null;
            await using var stream = File.OpenRead(file);
            var cues = await JsonSerializer.DeserializeAsync<TimedSubtitle[]>(stream, Json, token);
            var track = cues is null ? null : new TimedSubtitleTrack(cues);
            return track?.Cues.Count > 0 ? track : null;
        }
        catch (JsonException) { return null; }
        catch (IOException) { return null; }
    }

    internal static async Task SaveCache(string file, TimedSubtitleTrack track, CancellationToken token)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        string temporary = file + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            await File.WriteAllTextAsync(temporary, JsonSerializer.Serialize(track.Cues), token);
            token.ThrowIfCancellationRequested();
            File.Move(temporary, file, true);
        }
        finally { File.Delete(temporary); }
    }

    internal static async Task<TimedSubtitleTrack> Generate(string media, string source, Preferences prefs,
        IProgress<string> progress, CancellationToken token, Action<TimedSubtitleTrack>? onPartialTrack = null)
    {
        progress.Report("正在读取本地媒体音轨…");
        float[] samples16k = await Task.Run(() => DecodeToMono16k(media, token), token).ConfigureAwait(false);
        if (samples16k.Length == 0)
            throw new InvalidDataException("无法读取媒体音轨，或音频为空。");

        progress.Report("正在通过 VAD 切分语音片段…");
        var segments = await Task.Run(() => AdaptiveSpeechVad.Segment(samples16k, minSegmentSeconds: 0.35, maxSegmentSeconds: 18.0), token).ConfigureAwait(false);
        if (segments.Count == 0)
            throw new InvalidDataException("课程里没有检测到有效语音。");

        string provider = StreamingAsrRouter.GetProvider(prefs.AsrProvider).Id;
        string key = StreamingAsrRouter.ResolveAsrKey(prefs, provider);
        string[] glossary = prefs.GlossaryTerms();
        var cues = new List<TimedSubtitle>();
        var recent = new List<string>();
        using var localTranscriber = new Transcriber();

        bool useDeepgram = provider == "deepgram" && !string.IsNullOrWhiteSpace(key);
        bool useOpenAiHttp = provider == "openai_http" && (!string.IsNullOrWhiteSpace(key) || StreamingAsrRouter.IsLoopbackUrl(prefs.AsrBaseUrl));

        if (!useDeepgram && !useOpenAiHttp && !Transcriber.ModelAvailable)
            throw new InvalidOperationException("请先在「设置 → 语音与字幕」配置云端识别 API Key，或导入本地 Sherpa-ONNX 模型。");

        for (int i = 0; i < segments.Count; i++)
        {
            token.ThrowIfCancellationRequested();
            var (startSample, endSample) = segments[i];
            double startSec = (double)startSample / AdaptiveSpeechVad.SampleRate;
            double endSec = (double)endSample / AdaptiveSpeechVad.SampleRate;
            float[] clip = samples16k[startSample..endSample];

            progress.Report($"正在识别点播字幕 · {i + 1} / {segments.Count}（{(i + 1) * 100 / segments.Count}%）");
            string text;
            if (useDeepgram)
            {
                text = await TranscribeDeepgramPrerecordedAsync(clip, source, prefs.AsrModel, key, glossary, token).ConfigureAwait(false);
            }
            else if (useOpenAiHttp)
            {
                string baseUrl = string.IsNullOrWhiteSpace(prefs.AsrBaseUrl) ? prefs.BaseUrl : prefs.AsrBaseUrl;
                string model = string.IsNullOrWhiteSpace(prefs.AsrModel) ? "whisper-1" : prefs.AsrModel;
                var endpoint = OpenAiCompatibleStreamingBackend.ResolveEndpoint(baseUrl);
                string prompt = OpenAiCompatibleStreamingBackend.BuildPrompt(glossary, recent);
                text = await OpenAiCompatibleStreamingBackend.TranscribeClipAsync(endpoint, model, key, clip, source, prompt, token).ConfigureAwait(false);
            }
            else
            {
                text = await localTranscriber.TranscribeClipAsync(clip, source, token).ConfigureAwait(false);
            }

            if (!string.IsNullOrWhiteSpace(text))
            {
                if (source is "zh" or "yue") text = ChineseCaptionText.Simplify(text);
                cues.Add(new TimedSubtitle(startSec, Math.Max(endSec, startSec + 0.1), text));
                recent.Add(text);
                if (recent.Count > 4) recent.RemoveAt(0);
                onPartialTrack?.Invoke(new TimedSubtitleTrack(cues));
            }
        }

        if (cues.Count == 0)
            throw new InvalidDataException("课程里没有识别到可对齐的字幕。");
        return new TimedSubtitleTrack(cues);
    }

    internal static float[] DecodeToMono16k(string mediaPath, CancellationToken token)
    {
        using var reader = new MediaFoundationReader(mediaPath);
        return Transcriber.ReadSamples(reader, token);
    }

    private static async Task<string> TranscribeDeepgramPrerecordedAsync(float[] clip, string source, string model, string apiKey, string[] glossary, CancellationToken token)
    {
        string resolvedModel = string.IsNullOrWhiteSpace(model) ? "nova-3" : model.Trim();
        string lang = source switch
        {
            "zh" => "zh-CN",
            "yue" => "zh-HK",
            "auto" => resolvedModel.StartsWith("nova-3", StringComparison.OrdinalIgnoreCase) ? "multi" : "zh-CN",
            _ => source
        };
        var query = new List<string>
        {
            $"model={Uri.EscapeDataString(resolvedModel)}",
            "punctuate=true",
            "smart_format=true",
            $"language={Uri.EscapeDataString(lang)}"
        };
        bool useKeyterm = resolvedModel.StartsWith("nova-3", StringComparison.OrdinalIgnoreCase);
        foreach (string term in glossary.Take(25))
            query.Add($"{(useKeyterm ? "keyterm" : "keywords")}={Uri.EscapeDataString(term)}");

        var uri = new Uri("https://api.deepgram.com/v1/listen?" + string.Join("&", query));
        byte[] wav = Pcm16Converter.EncodeWav16kMono(clip);
        using var req = new HttpRequestMessage(HttpMethod.Post, uri) { Content = new ByteArrayContent(wav) };
        req.Content.Headers.ContentType = new MediaTypeHeaderValue("audio/wav");
        req.Headers.Authorization = new AuthenticationHeaderValue("Token", apiKey);
        using var resp = await Http.SendAsync(req, token).ConfigureAwait(false);
        string body = await resp.Content.ReadAsStringAsync(token).ConfigureAwait(false);
        if (!resp.IsSuccessStatusCode)
            throw new HttpRequestException($"Deepgram 点播识别返回 HTTP {(int)resp.StatusCode}。");
        using var doc = JsonDocument.Parse(body);
        if (doc.RootElement.TryGetProperty("results", out var results) &&
            results.TryGetProperty("channels", out var channels) && channels.GetArrayLength() > 0 &&
            channels[0].TryGetProperty("alternatives", out var alternatives) && alternatives.GetArrayLength() > 0 &&
            alternatives[0].TryGetProperty("transcript", out var transcript))
            return (transcript.GetString() ?? "").Trim();
        return "";
    }
}
