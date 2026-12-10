using System.Diagnostics;
using System.IO;
using System.Text;
using BergamotTranslatorSharp;

namespace LingNote;

internal interface ILocalTranslator : IDisposable
{
    string DisplayName { get; }
    Task<string> TranslateAsync(string text, CancellationToken ct);
}

internal sealed record LocalTranslationPair(string PairCode, string Directory, string ConfigPath);

/// <summary>
/// Manages 0-VRAM, CPU-only local NMT models (Bergamot / MarianMT INT8 via native BergamotTranslatorSharp,
/// cross-compatible with Android Bergamot C++ / ML Kit architecture).
/// Layout: Data/models/local-translate/
///   en-zh/  (config.yml + model.enzh.intgemm.alphas.bin + srcvocab/trgvocab.spm + lex.*.bin)
///   zh-en/  (config.yml + model.zhen.intgemm.alphas.bin + vocab.zhen.spm + lex.*.bin)
/// </summary>
internal static class LocalTranslationModels
{
    internal static IReadOnlyList<LocalTranslationPair> InstalledPairs()
    {
        if (!Directory.Exists(Paths.LocalTranslate)) return [];
        var pairs = new List<LocalTranslationPair>();
        foreach (string dir in Directory.EnumerateDirectories(Paths.LocalTranslate))
        {
            string name = Path.GetFileName(dir);
            if (!name.Contains('-')) continue;
            string? config = FindConfigIn(dir);
            if (config != null)
                pairs.Add(new LocalTranslationPair(name.ToLowerInvariant(), dir, config));
        }
        return pairs.OrderBy(p => p.PairCode, StringComparer.OrdinalIgnoreCase).ToArray();
    }

    internal static LocalTranslationPair? FindPair(string sourceLang, string targetLang)
    {
        string src = NormalizeLang(sourceLang);
        string tgt = NormalizeLang(targetLang);
        if (src == "auto") src = tgt == "zh" ? "en" : "zh";
        string code = $"{src}-{tgt}";
        return InstalledPairs().FirstOrDefault(p => p.PairCode.Equals(code, StringComparison.OrdinalIgnoreCase));
    }

    internal static bool CanTranslateLocally(string sourceLang, string targetLang) =>
        FindPair(sourceLang, targetLang) != null;

    internal static string StatusSummary()
    {
        var pairs = InstalledPairs();
        if (pairs.Count > 0)
            return $"本地 0 显存翻译已就绪（{string.Join("、", pairs.Select(p => p.PairCode))}，纯 CPU 约 15–50ms/句）";
        return "尚未安装 · 导入 Bergamot / MarianMT INT8 语对目录（每语对 ~36 MB，0 显存）即可离线极速翻译";
    }

    internal static void ImportPair(string sourceDir, string? pairOverride = null)
    {
        if (!Directory.Exists(sourceDir))
            throw new DirectoryNotFoundException("所选翻译模型目录不存在。");
        string? config = FindConfigIn(sourceDir);
        if (config == null)
            throw new InvalidDataException("目录中未找到 Bergamot / MarianMT 的 config.yml 或 .bin 模型文件。");
        string pairName = string.IsNullOrWhiteSpace(pairOverride)
            ? Path.GetFileName(sourceDir.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar))
            : pairOverride.Trim();
        if (!pairName.Contains('-'))
            throw new InvalidDataException("请确保目录名包含语对格式（例如 en-zh 或 zh-en）。");
        string dest = Path.Combine(Paths.LocalTranslate, pairName.ToLowerInvariant());
        Directory.CreateDirectory(dest);
        foreach (string file in Directory.EnumerateFiles(sourceDir))
        {
            string target = Path.Combine(dest, Path.GetFileName(file));
            if (!Path.GetFullPath(file).Equals(Path.GetFullPath(target), StringComparison.OrdinalIgnoreCase))
                File.Copy(file, target, overwrite: true);
        }
    }

    internal static ILocalTranslator CreateTranslator(LocalTranslationPair pair, string targetLang) =>
        new NativeBergamotTranslator(pair.ConfigPath, targetLang);

    private static string? FindConfigIn(string dir)
    {
        string yml = Path.Combine(dir, "config.yml");
        if (File.Exists(yml)) return yml;
        string txt = Path.Combine(dir, "config.txt");
        if (File.Exists(txt)) return txt;
        string yaml = Path.Combine(dir, "config.yaml");
        if (File.Exists(yaml)) return yaml;
        return Directory.EnumerateFiles(dir, "*.intgemm*.bin").FirstOrDefault()
            ?? Directory.EnumerateFiles(dir, "*.bin").FirstOrDefault();
    }

    private static string NormalizeLang(string code) => code.ToLowerInvariant() switch
    {
        "yue" => "zh",
        _ => code.ToLowerInvariant()
    };
}

/// <summary>
/// In-process native Bergamot C++ translator via BergamotTranslatorSharp (0 VRAM, pure CPU, ~15-50ms/sentence).
/// </summary>
internal sealed class NativeBergamotTranslator : ILocalTranslator
{
    private readonly string configPath;
    private readonly string targetLang;
    private readonly SemaphoreSlim gate = new(1, 1);
    private BlockingService? service;

    public string DisplayName => "本地 Bergamot 离线翻译（0 显存）";

    internal NativeBergamotTranslator(string configPath, string targetLang)
    {
        this.configPath = configPath;
        this.targetLang = targetLang;
    }

    public async Task<string> TranslateAsync(string text, CancellationToken ct)
    {
        string clean = text.Replace('\r', ' ').Replace('\n', ' ').Trim();
        if (clean.Length == 0) return "";
        await gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            return await Task.Run(() =>
            {
                ct.ThrowIfCancellationRequested();
                service ??= new BlockingService(configPath);
                var chunks = SplitForNmt(clean);
                if (chunks.Count == 1)
                {
                    string translated = CleanNmtOutput((service.Translate(chunks[0]) ?? "").Trim(), targetLang);
                    if (translated.Length == 0) return clean;
                    return targetLang == "zh" ? ChineseCaptionText.Simplify(translated) : translated;
                }

                var sb = new StringBuilder(clean.Length * 2);
                foreach (string chunk in chunks)
                {
                    ct.ThrowIfCancellationRequested();
                    string part = CleanNmtOutput((service.Translate(chunk) ?? "").Trim(), targetLang);
                    if (part.Length == 0) part = chunk;
                    if (sb.Length > 0)
                    {
                        bool needSpace = targetLang != "zh" && !char.IsWhiteSpace(sb[^1]) && !char.IsWhiteSpace(part[0]);
                        if (needSpace) sb.Append(' ');
                    }
                    sb.Append(part);
                }
                string full = CleanNmtOutput(sb.ToString().Trim(), targetLang);
                if (full.Length == 0) return clean;
                return targetLang == "zh" ? ChineseCaptionText.Simplify(full) : full;
            }, ct).ConfigureAwait(false);
        }
        finally { gate.Release(); }
    }

    internal static List<string> SplitForNmt(string text, int maxChunkChars = 48)
    {
        string trimmed = text.Trim();
        if (trimmed.Length == 0) return [];
        bool mostlyAscii = trimmed.Count(c => c <= 127) > trimmed.Length / 2;
        int limit = mostlyAscii ? Math.Max(140, maxChunkChars * 3) : maxChunkChars;
        if (trimmed.Length <= limit) return [trimmed];

        var result = new List<string>();
        int start = 0;
        while (start < trimmed.Length)
        {
            int remaining = trimmed.Length - start;
            if (remaining <= limit)
            {
                string tail = trimmed[start..].Trim();
                if (tail.Length > 0) result.Add(tail);
                break;
            }

            int windowEnd = start + limit;
            int cut = FindBestBreak(trimmed, start, windowEnd, ['。', '！', '？', '；', '.', '!', '?', ';']);
            if (cut <= start)
                cut = FindBestBreak(trimmed, start, windowEnd, ['，', ',', '、', '：', ':']);
            if (cut <= start && !mostlyAscii)
                cut = FindBestBreak(trimmed, start, windowEnd, ['的', '了', '和', '与', '并', '但', '而', '就', '把', '在']);
            if (cut <= start && mostlyAscii)
                cut = trimmed.LastIndexOf(' ', windowEnd - 1, Math.Min(limit - 1, windowEnd - start - 1)) + 1;
            if (cut <= start)
                cut = windowEnd;

            string piece = trimmed[start..cut].Trim();
            if (piece.Length > 0) result.Add(piece);
            start = cut;
            while (start < trimmed.Length && char.IsWhiteSpace(trimmed[start])) start++;
        }
        return result;
    }

    private static int FindBestBreak(string text, int start, int windowEnd, char[] separators)
    {
        int minPos = start + Math.Max(8, (windowEnd - start) / 3);
        for (int i = windowEnd - 1; i >= minPos; i--)
        {
            if (Array.IndexOf(separators, text[i]) >= 0)
                return i + 1;
        }
        return -1;
    }

    internal static string CleanNmtOutput(string text, string targetLang)
    {
        if (string.IsNullOrWhiteSpace(text)) return "";
        // Collapse repeated whitespace and remove stray spaces before punctuation produced by MarianMT.
        var sb = new StringBuilder(text.Length);
        bool prevSpace = false;
        foreach (char ch in text.Trim())
        {
            if (char.IsWhiteSpace(ch))
            {
                if (!prevSpace) { sb.Append(' '); prevSpace = true; }
                continue;
            }
            if (prevSpace && ch is ',' or '.' or '?' or '!' or ';' or ':' or '，' or '。' or '？' or '！' or '；' or '：')
                sb.Length--;
            sb.Append(ch);
            prevSpace = false;
        }
        return targetLang == "zh" ? sb.ToString().Replace(" ", "") : sb.ToString();
    }

    public void Dispose()
    {
        service?.Dispose();
        service = null;
        gate.Dispose();
    }
}

/// <summary>
/// Optional external process translator (kept for custom CLI NMT backends and IPC testing).
/// </summary>
internal sealed class BergamotProcessTranslator : ILocalTranslator
{
    private readonly string executable;
    private readonly string[] arguments;
    private readonly string targetLang;
    private readonly SemaphoreSlim gate = new(1, 1);
    private Process? process;

    public string DisplayName => "本地离线翻译进程（0 显存）";

    internal BergamotProcessTranslator(string executable, string[] arguments, string targetLang)
    {
        this.executable = executable;
        this.arguments = arguments;
        this.targetLang = targetLang;
    }

    public async Task<string> TranslateAsync(string text, CancellationToken ct)
    {
        string clean = text.Replace('\r', ' ').Replace('\n', ' ').Trim();
        if (clean.Length == 0) return "";
        await gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            EnsureStarted();
            await process!.StandardInput.WriteLineAsync(clean.AsMemory(), ct).ConfigureAwait(false);
            await process.StandardInput.FlushAsync(ct).ConfigureAwait(false);
            string? line = await process.StandardOutput.ReadLineAsync(ct).ConfigureAwait(false);
            string result = (line ?? "").Trim();
            if (result.Length == 0) return clean;
            return targetLang == "zh" ? ChineseCaptionText.Simplify(result) : result;
        }
        catch (OperationCanceledException) { throw; }
        catch
        {
            ResetProcess();
            throw;
        }
        finally { gate.Release(); }
    }

    private void EnsureStarted()
    {
        if (process is { HasExited: false }) return;
        ResetProcess();
        var start = new ProcessStartInfo(executable)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardInputEncoding = Encoding.UTF8,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8
        };
        foreach (string arg in arguments) start.ArgumentList.Add(arg);
        process = Process.Start(start) ?? throw new InvalidOperationException("无法启动本地离线翻译进程。");
    }

    private void ResetProcess()
    {
        if (process == null) return;
        try { if (!process.HasExited) process.Kill(entireProcessTree: true); } catch {}
        process.Dispose();
        process = null;
    }

    public void Dispose()
    {
        ResetProcess();
        gate.Dispose();
    }
}
