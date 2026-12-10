namespace LingNote;

public static class DownloadMirrorModes
{
    public const string ChinaMirror = "china_mirror";
    public const string Official = "official";
    public const string Custom = "custom";

    public static string Normalize(string? value) => value?.Trim().ToLowerInvariant() switch
    {
        Official => Official,
        Custom => Custom,
        _ => ChinaMirror
    };
}

public static class DownloadMirrorResolver
{
    public const string OfficialHuggingFace = "https://huggingface.co";
    public const string DefaultHuggingFaceMirror = "https://hf-mirror.com";
    public const string DefaultGitHubMirrorPrefix = "https://gh-proxy.com/";

    public static readonly string[] ChinaGitHubMirrorPrefixes =
    [
        "https://gh-proxy.com/",
        "https://ghfast.top/",
        "https://mirror.ghproxy.com/"
    ];

    public static IReadOnlyList<Uri> ResolveHuggingFaceUrls(string repoId, string relativePath, string? mirrorMode, string? customMirrorBase = null)
    {
        string cleanRepo = repoId.Trim().Trim('/');
        string cleanPath = relativePath.Trim().TrimStart('/');
        string suffix = $"/{cleanRepo}/resolve/main/{cleanPath}";
        string mode = DownloadMirrorModes.Normalize(mirrorMode);
        var urls = new List<Uri>();

        if (mode == DownloadMirrorModes.ChinaMirror)
        {
            AddUnique(urls, new Uri(DefaultHuggingFaceMirror + suffix));
            AddUnique(urls, new Uri(OfficialHuggingFace + suffix));
        }
        else if (mode == DownloadMirrorModes.Custom)
        {
            string customBase = NormalizeBaseUrl(customMirrorBase, DefaultHuggingFaceMirror);
            AddUnique(urls, new Uri(customBase + suffix));
            AddUnique(urls, new Uri(OfficialHuggingFace + suffix));
        }
        else
        {
            AddUnique(urls, new Uri(OfficialHuggingFace + suffix));
        }

        return urls;
    }

    public static IReadOnlyList<Uri> ResolveGitHubUrls(Uri officialUrl, string? mirrorMode, string? customPrefix = null)
    {
        string mode = DownloadMirrorModes.Normalize(mirrorMode);
        var urls = new List<Uri>();

        if (mode == DownloadMirrorModes.ChinaMirror)
        {
            foreach (string prefix in ChinaGitHubMirrorPrefixes)
                AddUnique(urls, BuildPrefixedGitHubUri(prefix, officialUrl));
            AddUnique(urls, officialUrl);
        }
        else if (mode == DownloadMirrorModes.Custom)
        {
            string normalized = NormalizePrefix(customPrefix, DefaultGitHubMirrorPrefix);
            AddUnique(urls, BuildPrefixedGitHubUri(normalized, officialUrl));
            AddUnique(urls, officialUrl);
        }
        else
        {
            AddUnique(urls, officialUrl);
        }

        return urls;
    }

    public static string NormalizeBaseUrl(string? raw, string fallback)
    {
        string text = (raw ?? "").Trim().TrimEnd('/');
        if (text.Length == 0) return fallback.TrimEnd('/');
        if (!text.StartsWith("http://", StringComparison.OrdinalIgnoreCase) &&
            !text.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
            text = "https://" + text;
        return Uri.TryCreate(text, UriKind.Absolute, out var uri) && uri.Scheme is "http" or "https"
            ? uri.GetLeftPart(UriPartial.Authority) + uri.AbsolutePath.TrimEnd('/')
            : fallback.TrimEnd('/');
    }

    public static string NormalizePrefix(string? raw, string fallback)
    {
        string text = (raw ?? "").Trim();
        if (text.Length == 0) return EnsureTrailingSlash(fallback);
        if (!text.StartsWith("http://", StringComparison.OrdinalIgnoreCase) &&
            !text.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
            text = "https://" + text;
        if (!Uri.TryCreate(text, UriKind.Absolute, out var uri) || uri.Scheme is not ("http" or "https"))
            return EnsureTrailingSlash(fallback);
        return EnsureTrailingSlash(uri.AbsoluteUri);
    }

    private static Uri BuildPrefixedGitHubUri(string prefix, Uri officialUrl) =>
        new(EnsureTrailingSlash(prefix) + officialUrl.AbsoluteUri);

    private static string EnsureTrailingSlash(string value) =>
        value.EndsWith('/') ? value : value + "/";

    private static void AddUnique(List<Uri> list, Uri uri)
    {
        if (!list.Any(existing => string.Equals(existing.AbsoluteUri, uri.AbsoluteUri, StringComparison.OrdinalIgnoreCase)))
            list.Add(uri);
    }
}
