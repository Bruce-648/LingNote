using System.IO;
using SherpaOnnx;

namespace LingNote;

internal sealed record SherpaStreamingFiles(string Directory, string Encoder, string Decoder, string Joiner, string Tokens);
internal sealed record SherpaSenseVoiceFiles(string Directory, string Model, string Tokens);

internal static class SherpaOnnxModels
{
    internal static SherpaStreamingFiles? FindStreaming()
    {
        foreach (string dir in CandidateDirs(Paths.SherpaStreaming, "streaming"))
        {
            if (!Directory.Exists(dir)) continue;
            string tokens = Path.Combine(dir, "tokens.txt");
            if (!File.Exists(tokens)) continue;
            string? encoder = Pick(dir, "encoder-epoch-99-avg-1.onnx", "encoder-epoch-99-avg-1.int8.onnx", "encoder*.onnx");
            string? decoder = Pick(dir, "decoder-epoch-99-avg-1.onnx", "decoder*.onnx", "decoder*.int8.onnx");
            string? joiner = Pick(dir, "joiner-epoch-99-avg-1.onnx", "joiner-epoch-99-avg-1.int8.onnx", "joiner*.onnx");
            if (encoder != null && decoder != null && joiner != null)
                return new SherpaStreamingFiles(dir, encoder, decoder, joiner, tokens);
        }
        return null;
    }

    internal static SherpaSenseVoiceFiles? FindSenseVoice()
    {
        foreach (string dir in CandidateDirs(Paths.SherpaSenseVoice, "sense-voice"))
        {
            if (!Directory.Exists(dir)) continue;
            string tokens = Path.Combine(dir, "tokens.txt");
            if (!File.Exists(tokens)) continue;
            string? model = Pick(dir, "model.int8.onnx", "model.onnx", "*.onnx");
            if (model != null)
                return new SherpaSenseVoiceFiles(dir, model, tokens);
        }
        return null;
    }

    internal static string? FindSileroVad()
    {
        foreach (string dir in CandidateDirs(Paths.SherpaVad, "vad"))
        {
            if (!Directory.Exists(dir)) continue;
            string? model = Pick(dir, "silero_vad.onnx", "*vad*.onnx");
            if (model != null) return model;
        }
        return null;
    }

    internal static bool SileroVadAvailable => FindSileroVad() != null;
    internal static bool StreamingAvailable => FindStreaming() != null;
    internal static bool SenseVoiceAvailable => FindSenseVoice() != null;
    internal static bool AnyAvailable => StreamingAvailable || SenseVoiceAvailable;

    internal static VoiceActivityDetector? CreateSileroVad(float threshold = 0.45f, float minSilenceSeconds = 0.45f, float maxSpeechSeconds = 16.0f)
    {
        string? model = FindSileroVad();
        if (model == null) return null;
        var config = new VadModelConfig();
        config.SileroVad.Model = model;
        config.SileroVad.Threshold = threshold;
        config.SileroVad.MinSilenceDuration = minSilenceSeconds;
        config.SileroVad.MinSpeechDuration = 0.2f;
        config.SileroVad.WindowSize = 512;
        config.SileroVad.MaxSpeechDuration = maxSpeechSeconds;
        config.SampleRate = 16000;
        config.NumThreads = 1;
        config.Provider = "cpu";
        return new VoiceActivityDetector(config, 30.0f);
    }

    internal static void ImportSileroVadFile(string sourceFile)
    {
        if (!File.Exists(sourceFile) || !sourceFile.EndsWith(".onnx", StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("请选择 silero_vad.onnx 模型文件。");
        Directory.CreateDirectory(Paths.SherpaVad);
        string target = Path.Combine(Paths.SherpaVad, "silero_vad.onnx");
        if (!Path.GetFullPath(sourceFile).Equals(Path.GetFullPath(target), StringComparison.OrdinalIgnoreCase))
            File.Copy(sourceFile, target, overwrite: true);
    }

    internal static string StatusSummary() => (StreamingAvailable, SenseVoiceAvailable, SileroVadAvailable) switch
    {
        (true, true, true) => "完整本地套件已就绪（Silero VAD + 流式 Zipformer + SenseVoice 定稿，0 显存）",
        (true, true, false) => "双遍识别已就绪（流式 Zipformer + SenseVoice 定稿；可选导入 Silero VAD）",
        (true, false, true) => "Silero VAD + Pass 1 流式 Zipformer 已就绪（可选导入 SenseVoice 提升定稿准度）",
        (true, false, false) => "Pass 1 流式 Zipformer 已就绪（可选导入 Silero VAD 与 SenseVoice 补齐双遍）",
        (false, true, _) => "SenseVoice 离线模型已就绪（建议导入流式 Zipformer 以启用低延迟首字出字）",
        _ => "尚未安装 · 导入 Sherpa-ONNX 模型目录后即可完全离线使用"
    };

    internal static void ImportFolder(string sourceDir, bool isSenseVoice)
    {
        if (!Directory.Exists(sourceDir)) throw new DirectoryNotFoundException("所选模型文件夹不存在。");
        string dest = isSenseVoice ? Paths.SherpaSenseVoice : Paths.SherpaStreaming;
        Directory.CreateDirectory(dest);
        int copied = 0;
        foreach (string file in Directory.EnumerateFiles(sourceDir))
        {
            string name = Path.GetFileName(file);
            if (!name.EndsWith(".onnx", StringComparison.OrdinalIgnoreCase) &&
                !name.Equals("tokens.txt", StringComparison.OrdinalIgnoreCase))
                continue;
            string target = Path.Combine(dest, name);
            if (!Path.GetFullPath(file).Equals(Path.GetFullPath(target), StringComparison.OrdinalIgnoreCase))
                File.Copy(file, target, overwrite: true);
            copied++;
        }
        if (copied == 0)
            throw new InvalidDataException("所选目录中未找到 .onnx 模型文件或 tokens.txt。");
        if (isSenseVoice && !SenseVoiceAvailable)
            throw new InvalidDataException("目录缺少 SenseVoice 所需的 model.int8.onnx（或 model.onnx）与 tokens.txt。");
        if (!isSenseVoice && !StreamingAvailable)
            throw new InvalidDataException("目录缺少流式 Zipformer 所需的 encoder / decoder / joiner .onnx 与 tokens.txt。");
    }

    internal static OnlineRecognizer CreateOnlineRecognizer(SherpaStreamingFiles files, string[]? glossary, out string? tempHotwordsFile, float rule2MinTrailingSilence = 1.15f)
    {
        tempHotwordsFile = null;
        var config = new OnlineRecognizerConfig();
        config.FeatConfig.SampleRate = 16000;
        config.FeatConfig.FeatureDim = 80;
        config.ModelConfig.Transducer.Encoder = files.Encoder;
        config.ModelConfig.Transducer.Decoder = files.Decoder;
        config.ModelConfig.Transducer.Joiner = files.Joiner;
        config.ModelConfig.Tokens = files.Tokens;
        config.ModelConfig.NumThreads = Math.Min(4, Math.Max(2, Environment.ProcessorCount / 2));
        config.ModelConfig.Provider = "cpu";
        config.EnableEndpoint = 1;
        config.Rule1MinTrailingSilence = Math.Max(2.2f, rule2MinTrailingSilence + 1.0f);
        config.Rule2MinTrailingSilence = Math.Clamp(rule2MinTrailingSilence, 0.75f, 2.4f);
        config.Rule3MinUtteranceLength = 20.0f;

        if (glossary is { Length: > 0 })
        {
            string hotwords = Path.Combine(Path.GetTempPath(), $"lingnote-hotwords-{Guid.NewGuid():N}.txt");
            var lines = glossary
                .Select(FormatHotwordLine)
                .Where(l => !string.IsNullOrWhiteSpace(l))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToArray();
            if (lines.Length > 0)
            {
                File.WriteAllLines(hotwords, lines);
                tempHotwordsFile = hotwords;
                config.DecodingMethod = "modified_beam_search";
                config.MaxActivePaths = 4;
                config.HotwordsFile = hotwords;
                config.HotwordsScore = 2.0f;
            }
            else
            {
                config.DecodingMethod = "modified_beam_search";
                config.MaxActivePaths = 4;
            }
        }
        else
        {
            // modified_beam_search (beam=4) improves Pass 1 accuracy noticeably over greedy_search with minimal CPU cost.
            config.DecodingMethod = "modified_beam_search";
            config.MaxActivePaths = 4;
        }
        return new OnlineRecognizer(config);
    }

    internal static OfflineRecognizer CreateSenseVoiceRecognizer(SherpaSenseVoiceFiles files, string language)
    {
        var config = new OfflineRecognizerConfig();
        config.FeatConfig.SampleRate = 16000;
        config.FeatConfig.FeatureDim = 80;
        config.ModelConfig.SenseVoice.Model = files.Model;
        config.ModelConfig.SenseVoice.Language = MapSenseVoiceLanguage(language);
        config.ModelConfig.SenseVoice.UseInverseTextNormalization = 1;
        config.ModelConfig.Tokens = files.Tokens;
        config.ModelConfig.NumThreads = Math.Min(4, Math.Max(2, Environment.ProcessorCount / 2));
        config.ModelConfig.Provider = "cpu";
        config.DecodingMethod = "greedy_search";
        return new OfflineRecognizer(config);
    }

    internal static string MapSenseVoiceLanguage(string code) => code.ToLowerInvariant() switch
    {
        "zh" => "zh",
        "yue" => "yue",
        "en" => "en",
        "ja" => "ja",
        "ko" => "ko",
        _ => "auto"
    };

    private static string FormatHotwordLine(string term)
    {
        string trimmed = term.Trim();
        if (trimmed.Length == 0) return "";
        // Sherpa-ONNX Chinese/bilingual char-level tokens expect space-separated CJK chars.
        var parts = new List<string>();
        var ascii = new System.Text.StringBuilder();
        foreach (char ch in trimmed)
        {
            if (ch <= 127)
            {
                if (!char.IsWhiteSpace(ch)) ascii.Append(ch);
                else if (ascii.Length > 0) { parts.Add(ascii.ToString()); ascii.Clear(); }
            }
            else
            {
                if (ascii.Length > 0) { parts.Add(ascii.ToString()); ascii.Clear(); }
                parts.Add(ch.ToString());
            }
        }
        if (ascii.Length > 0) parts.Add(ascii.ToString());
        return string.Join(" ", parts);
    }

    private static IEnumerable<string> CandidateDirs(string primary, string subfolder)
    {
        yield return primary;
        yield return Path.Combine(AppContext.BaseDirectory, "models", "sherpa-onnx", subfolder);
    }

    private static string? Pick(string dir, params string[] patterns)
    {
        foreach (string pattern in patterns)
        {
            string exact = Path.Combine(dir, pattern);
            if (!pattern.Contains('*') && File.Exists(exact)) return exact;
            string? match = Directory.EnumerateFiles(dir, pattern).FirstOrDefault();
            if (match != null) return match;
        }
        return null;
    }
}
