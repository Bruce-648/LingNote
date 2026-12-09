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
                string translated = (service.Translate(clean) ?? "").Trim();
                if (translated.Length == 0) return clean;
                return targetLang == "zh" ? ChineseCaptionText.Simplify(translated) : translated;
            }, ct).ConfigureAwait(false);
        }
        finally { gate.Release(); }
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
