using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Net.Http;
using System.Text;

namespace LingNote;

public sealed record OfflineModelProgress(double Percent, string Message);

public sealed record OfflineModelFileSpec(
    string FileName,
    long MinimumBytes,
    IReadOnlyList<Uri> CandidateUrls,
    bool GzipCompressed = false);

public static class OfflineModelDownloader
{
    internal const string StreamingRepo = "csukuangfj/sherpa-onnx-streaming-zipformer-bilingual-zh-en-2023-02-20";
    internal const string SenseVoiceRepo = "csukuangfj/sherpa-onnx-sense-voice-zh-en-ja-ko-yue-2024-07-17";
    internal const string SileroVadRepo = "csukuangfj/vad";
    internal const string SileroVadGitHubUrl = "https://github.com/k2-fsa/sherpa-onnx/releases/download/asr-models/silero_vad.onnx";
    internal const string FirefoxTranslationsGitHubBase = "https://github.com/mozilla/firefox-translations-models/raw/main/models";

    private static readonly string[] EnZhConfigLines =
    [
        "relative-paths: true",
        "models:",
        "- model.enzh.intgemm.alphas.bin",
        "vocabs:",
        "- srcvocab.enzh.spm",
        "- trgvocab.enzh.spm",
        "shortlist:",
        "- lex.50.50.enzh.s2t.bin",
        "- false",
        "beam-size: 1",
        "normalize: 1.0",
        "word-penalty: 0",
        "max-length-break: 128",
        "mini-batch-words: 1024",
        "workspace: 128",
        "max-length-factor: 2.0",
        "skip-cost: true",
        "cpu-threads: 0",
        "quiet: true",
        "quiet-translation: true",
        "gemm-precision: int8shiftAlphaAll"
    ];

    private static readonly string[] ZhEnConfigLines =
    [
        "relative-paths: true",
        "models:",
        "- model.zhen.intgemm.alphas.bin",
        "vocabs:",
        "- vocab.zhen.spm",
        "- vocab.zhen.spm",
        "shortlist:",
        "- lex.50.50.zhen.s2t.bin",
        "- false",
        "beam-size: 1",
        "normalize: 1.0",
        "word-penalty: 0",
        "max-length-break: 128",
        "mini-batch-words: 1024",
        "workspace: 128",
        "max-length-factor: 2.0",
        "skip-cost: true",
        "cpu-threads: 0",
        "quiet: true",
        "quiet-translation: true",
        "gemm-precision: int8shiftAlphaAll"
    ];

    public static IReadOnlyList<(string DestinationDir, string Label, IReadOnlyList<OfflineModelFileSpec> Files)> BuildAsrDownloadPlan(
        Preferences prefs, bool forceRedownload = false)
    {
        var plan = new List<(string, string, IReadOnlyList<OfflineModelFileSpec>)>();
        string mode = prefs.DownloadMirrorMode;
        string hf = prefs.HuggingFaceMirrorUrl;
        string gh = prefs.GitHubMirrorPrefix;

        if (forceRedownload || !SherpaOnnxModels.StreamingAvailable)
        {
            plan.Add((Paths.SherpaStreaming, "实时识别模型",
            [
                new("encoder-epoch-99-avg-1.int8.onnx", 10 * 1024 * 1024, DownloadMirrorResolver.ResolveHuggingFaceUrls(StreamingRepo, "encoder-epoch-99-avg-1.int8.onnx", mode, hf)),
                new("decoder-epoch-99-avg-1.onnx", 100 * 1024, DownloadMirrorResolver.ResolveHuggingFaceUrls(StreamingRepo, "decoder-epoch-99-avg-1.onnx", mode, hf)),
                new("joiner-epoch-99-avg-1.int8.onnx", 100 * 1024, DownloadMirrorResolver.ResolveHuggingFaceUrls(StreamingRepo, "joiner-epoch-99-avg-1.int8.onnx", mode, hf)),
                new("tokens.txt", 1024, DownloadMirrorResolver.ResolveHuggingFaceUrls(StreamingRepo, "tokens.txt", mode, hf))
            ]));
        }

        if (forceRedownload || !SherpaOnnxModels.SenseVoiceAvailable)
        {
            plan.Add((Paths.SherpaSenseVoice, "句末校对模型",
            [
                new("model.int8.onnx", 50 * 1024 * 1024, DownloadMirrorResolver.ResolveHuggingFaceUrls(SenseVoiceRepo, "model.int8.onnx", mode, hf)),
                new("tokens.txt", 1024, DownloadMirrorResolver.ResolveHuggingFaceUrls(SenseVoiceRepo, "tokens.txt", mode, hf))
            ]));
        }

        if (forceRedownload || !SherpaOnnxModels.SileroVadAvailable)
        {
            var vadUrls = new List<Uri>();
            vadUrls.AddRange(DownloadMirrorResolver.ResolveHuggingFaceUrls(SileroVadRepo, "silero_vad.onnx", mode, hf));
            vadUrls.AddRange(DownloadMirrorResolver.ResolveGitHubUrls(new Uri(SileroVadGitHubUrl), mode, gh));
            plan.Add((Paths.SherpaVad, "自动断句模型",
            [
                new("silero_vad.onnx", 100 * 1024, vadUrls)
            ]));
        }

        return plan;
    }

    public static IReadOnlyList<(string PairCode, string DestinationDir, string Label, IReadOnlyList<OfflineModelFileSpec> Files, string[] ConfigLines)> BuildTranslationDownloadPlan(
        Preferences prefs, bool forceRedownload = false)
    {
        var installed = new HashSet<string>(LocalTranslationModels.InstalledPairs().Select(p => p.PairCode), StringComparer.OrdinalIgnoreCase);
        var plan = new List<(string, string, string, IReadOnlyList<OfflineModelFileSpec>, string[])>();
        string mode = prefs.DownloadMirrorMode;
        string gh = prefs.GitHubMirrorPrefix;

        IReadOnlyList<Uri> ResolveFirefoxFile(string folder, string gzName)
        {
            var urls = new List<Uri>();
            urls.AddRange(DownloadMirrorResolver.ResolveGitHubUrls(new Uri($"{FirefoxTranslationsGitHubBase}/prod/{folder}/{gzName}"), mode, gh));
            urls.AddRange(DownloadMirrorResolver.ResolveGitHubUrls(new Uri($"{FirefoxTranslationsGitHubBase}/dev/{folder}/{gzName}"), mode, gh));
            return urls;
        }

        if (forceRedownload || !installed.Contains("en-zh"))
        {
            plan.Add(("en-zh", Path.Combine(Paths.LocalTranslate, "en-zh"), "英→中翻译模型",
            [
                new("model.enzh.intgemm.alphas.bin", 5 * 1024 * 1024, ResolveFirefoxFile("enzh", "model.enzh.intgemm.alphas.bin.gz"), GzipCompressed: true),
                new("srcvocab.enzh.spm", 50 * 1024, ResolveFirefoxFile("enzh", "srcvocab.enzh.spm.gz"), GzipCompressed: true),
                new("trgvocab.enzh.spm", 50 * 1024, ResolveFirefoxFile("enzh", "trgvocab.enzh.spm.gz"), GzipCompressed: true),
                new("lex.50.50.enzh.s2t.bin", 50 * 1024, ResolveFirefoxFile("enzh", "lex.50.50.enzh.s2t.bin.gz"), GzipCompressed: true)
            ], EnZhConfigLines));
        }

        if (forceRedownload || !installed.Contains("zh-en"))
        {
            plan.Add(("zh-en", Path.Combine(Paths.LocalTranslate, "zh-en"), "中→英翻译模型",
            [
                new("model.zhen.intgemm.alphas.bin", 5 * 1024 * 1024, ResolveFirefoxFile("zhen", "model.zhen.intgemm.alphas.bin.gz"), GzipCompressed: true),
                new("vocab.zhen.spm", 50 * 1024, ResolveFirefoxFile("zhen", "vocab.zhen.spm.gz"), GzipCompressed: true),
                new("lex.50.50.zhen.s2t.bin", 50 * 1024, ResolveFirefoxFile("zhen", "lex.50.50.zhen.s2t.bin.gz"), GzipCompressed: true)
            ], ZhEnConfigLines));
        }

        return plan;
    }

    public static async Task DownloadAsrModelsAsync(Preferences prefs, bool forceRedownload, IProgress<OfflineModelProgress> progress, CancellationToken ct, HttpMessageHandler? handler = null)
    {
        var plan = BuildAsrDownloadPlan(prefs, forceRedownload);
        if (plan.Count == 0)
        {
            progress.Report(new OfflineModelProgress(100, "离线语音识别模型已全部就绪。"));
            return;
        }

        int totalFiles = plan.Sum(p => p.Files.Count);
        int completedFiles = 0;
        using var http = CreateHttpClient(handler);

        foreach (var (destDir, label, files) in plan)
        {
            Directory.CreateDirectory(destDir);
            foreach (var spec in files)
            {
                ct.ThrowIfCancellationRequested();
                string destPath = Path.Combine(destDir, spec.FileName);
                int fileIndex = completedFiles + 1;
                await DownloadFileWithFallbackAsync(
                    http, spec, destPath,
                    (filePct, detail) =>
                    {
                        double overall = ((completedFiles + filePct / 100.0) / totalFiles) * 100.0;
                        progress.Report(new OfflineModelProgress(overall, $"正在下载 {label}（{fileIndex}/{totalFiles}）：{detail}"));
                    },
                    ct).ConfigureAwait(false);
                completedFiles++;
            }
        }

        progress.Report(new OfflineModelProgress(100, "离线语音识别模型下载完成，已就绪。"));
    }

    public static async Task DownloadTranslationModelsAsync(Preferences prefs, bool forceRedownload, IProgress<OfflineModelProgress> progress, CancellationToken ct, HttpMessageHandler? handler = null)
    {
        var plan = BuildTranslationDownloadPlan(prefs, forceRedownload);
        if (plan.Count == 0)
        {
            progress.Report(new OfflineModelProgress(100, "离线字幕翻译模型（英↔中）已就绪。"));
            return;
        }

        int totalFiles = plan.Sum(p => p.Files.Count);
        int completedFiles = 0;
        using var http = CreateHttpClient(handler);

        foreach (var (_, destDir, label, files, configLines) in plan)
        {
            Directory.CreateDirectory(destDir);
            foreach (var spec in files)
            {
                ct.ThrowIfCancellationRequested();
                string destPath = Path.Combine(destDir, spec.FileName);
                int fileIndex = completedFiles + 1;
                await DownloadFileWithFallbackAsync(
                    http, spec, destPath,
                    (filePct, detail) =>
                    {
                        double overall = ((completedFiles + filePct / 100.0) / totalFiles) * 100.0;
                        progress.Report(new OfflineModelProgress(overall, $"正在下载 {label}（{fileIndex}/{totalFiles}）：{detail}"));
                    },
                    ct).ConfigureAwait(false);
                completedFiles++;
            }

            string configPath = Path.Combine(destDir, "config.yml");
            string configTemp = configPath + ".tmp";
            await File.WriteAllTextAsync(configTemp, string.Join('\n', configLines) + "\n", Encoding.UTF8, ct).ConfigureAwait(false);
            File.Move(configTemp, configPath, overwrite: true);
        }

        progress.Report(new OfflineModelProgress(100, "离线字幕翻译模型（英↔中）下载完成，已就绪。"));
    }

    internal static async Task DownloadFileWithFallbackAsync(
        HttpClient http,
        OfflineModelFileSpec spec,
        string destination,
        Action<double, string> reportFileProgress,
        CancellationToken ct)
    {
        Exception? lastError = null;
        foreach (var url in spec.CandidateUrls)
        {
            ct.ThrowIfCancellationRequested();
            string tempRaw = destination + ".download";
            string tempOut = spec.GzipCompressed ? destination + ".extracting" : tempRaw;
            try
            {
                reportFileProgress(0, $"{spec.FileName}（连接 {url.Host}…）");
                using var response = await http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
                if (!response.IsSuccessStatusCode)
                    throw new HttpRequestException($"HTTP {(int)response.StatusCode} ({url.Host})");

                long? totalBytes = response.Content.Headers.ContentLength;
                await using (var input = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false))
                await using (var output = new FileStream(tempRaw, FileMode.Create, FileAccess.Write, FileShare.None, 81920, useAsync: true))
                {
                    var buffer = new byte[81920];
                    long downloaded = 0;
                    int read;
                    var watch = Stopwatch.StartNew();
                    while ((read = await input.ReadAsync(buffer, ct).ConfigureAwait(false)) > 0)
                    {
                        await output.WriteAsync(buffer.AsMemory(0, read), ct).ConfigureAwait(false);
                        downloaded += read;
                        if (watch.ElapsedMilliseconds >= 200)
                        {
                            double pct = totalBytes is > 0 ? Math.Min(99, downloaded * 100.0 / totalBytes.Value) : 0;
                            string sizeText = totalBytes is > 0
                                ? $"{downloaded / 1048576.0:F1} / {totalBytes.Value / 1048576.0:F1} MB（{pct:F0}%）"
                                : $"{downloaded / 1048576.0:F1} MB";
                            reportFileProgress(pct, $"{spec.FileName} · {sizeText}");
                            watch.Restart();
                        }
                    }

                    if (totalBytes.HasValue && downloaded != totalBytes.Value)
                        throw new IOException($"文件 {spec.FileName} 下载不完整（已收到 {downloaded} / {totalBytes.Value} 字节）。");
                }

                ct.ThrowIfCancellationRequested();

                if (spec.GzipCompressed)
                {
                    reportFileProgress(99, $"正在解压 {spec.FileName}…");
                    await using var gzInput = new FileStream(tempRaw, FileMode.Open, FileAccess.Read, FileShare.Read, 81920, useAsync: true);
                    await using var gz = new GZipStream(gzInput, CompressionMode.Decompress);
                    await using var extracted = new FileStream(tempOut, FileMode.Create, FileAccess.Write, FileShare.None, 81920, useAsync: true);
                    await gz.CopyToAsync(extracted, ct).ConfigureAwait(false);
                }

                await ValidateDownloadedFileAsync(tempOut, spec, ct).ConfigureAwait(false);
                ct.ThrowIfCancellationRequested();
                File.Move(tempOut, destination, overwrite: true);
                if (spec.GzipCompressed && File.Exists(tempRaw))
                    File.Delete(tempRaw);
                reportFileProgress(100, $"{spec.FileName} 已完成");
                return;
            }
            catch (OperationCanceledException)
            {
                SafeDelete(tempRaw);
                if (tempOut != tempRaw) SafeDelete(tempOut);
                throw;
            }
            catch (Exception ex)
            {
                SafeDelete(tempRaw);
                if (tempOut != tempRaw) SafeDelete(tempOut);
                lastError = ex;
            }
        }

        throw new IOException($"下载 {spec.FileName} 失败，所有镜像与源站均不可用：{lastError?.Message}", lastError);
    }

    internal static async Task ValidateDownloadedFileAsync(string path, OfflineModelFileSpec spec, CancellationToken ct)
    {
        var info = new FileInfo(path);
        if (!info.Exists || info.Length < spec.MinimumBytes)
            throw new IOException($"文件 {spec.FileName} 大小异常（仅 {info.Length} 字节），可能被拦截或未下载完整。");

        var head = new byte[(int)Math.Min(256, info.Length)];
        await using (var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 4096, useAsync: true))
            await fs.ReadExactlyAsync(head, ct).ConfigureAwait(false);

        string prefix = Encoding.UTF8.GetString(head).TrimStart();
        if (prefix.StartsWith("version https://git-lfs.github.com/spec/v1", StringComparison.OrdinalIgnoreCase))
            throw new IOException($"文件 {spec.FileName} 是 Git LFS 指针文件而非真实模型，请切换下载源重试。");

        if (!spec.FileName.EndsWith(".txt", StringComparison.OrdinalIgnoreCase) &&
            (prefix.StartsWith("<!DOCTYPE html", StringComparison.OrdinalIgnoreCase) ||
             prefix.StartsWith("<html", StringComparison.OrdinalIgnoreCase)))
            throw new IOException($"文件 {spec.FileName} 返回了网页而非模型数据，当前镜像可能暂时不可用。");
    }

    private static HttpClient CreateHttpClient(HttpMessageHandler? handler)
    {
        var http = handler != null
            ? new HttpClient(handler, disposeHandler: false)
            : new HttpClient(new HttpClientHandler { AllowAutoRedirect = true });
        http.Timeout = TimeSpan.FromMinutes(30);
        http.DefaultRequestHeaders.UserAgent.ParseAdd("LingNote/" + UpdateService.DisplayVersion);
        return http;
    }

    private static void SafeDelete(string path)
    {
        try { if (File.Exists(path)) File.Delete(path); } catch { }
    }
}
