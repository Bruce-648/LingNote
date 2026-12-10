using System.Globalization;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text.Json;

namespace LingNote;

public enum CloudBalanceStatus
{
    Available,
    Low,
    Empty,
    Unsupported,
    NotConfigured,
    Local,
    Error
}

public sealed record CloudBalanceResult(
    CloudBalanceStatus Status,
    string ProviderName,
    string Summary,
    string? Detail = null,
    string? ConsoleUrl = null);

public static class CloudBalanceService
{
    public static Task<CloudBalanceResult> QueryAiBalanceAsync(Preferences prefs, CancellationToken ct, HttpMessageHandler? handler = null)
    {
        string url = prefs.BaseUrl.Trim();
        string key = SafeGetKey(prefs.GetKey);
        return QueryEndpointBalanceAsync(url, key, null, ct, handler);
    }

    public static Task<CloudBalanceResult> QueryAsrBalanceAsync(Preferences prefs, CancellationToken ct, HttpMessageHandler? handler = null)
    {
        var provider = StreamingAsrRouter.GetProvider(prefs.AsrProvider);
        if (provider.Id == "sherpa_twopass")
            return Task.FromResult(new CloudBalanceResult(CloudBalanceStatus.Local, "本地离线识别", "完全离线免费运行，无云端余额消耗"));

        string url = string.IsNullOrWhiteSpace(prefs.AsrBaseUrl) ? provider.DefaultUrl : prefs.AsrBaseUrl.Trim();
        if (provider.Id == "openai_http" && string.IsNullOrWhiteSpace(prefs.AsrBaseUrl))
            url = prefs.BaseUrl.Trim();
        string key = SafeGetKey(() => StreamingAsrRouter.ResolveAsrKey(prefs, provider.Id));
        return QueryEndpointBalanceAsync(url, key, provider.Id, ct, handler);
    }

    public static Task<CloudBalanceResult> QueryTranslationBalanceAsync(Preferences prefs, CancellationToken ct, HttpMessageHandler? handler = null)
    {
        if (string.Equals(prefs.CaptionTranslationMode, "local_nmt", StringComparison.OrdinalIgnoreCase))
            return Task.FromResult(new CloudBalanceResult(CloudBalanceStatus.Local, "本地离线翻译", "完全离线免费运行，无云端余额消耗"));

        string url = string.IsNullOrWhiteSpace(prefs.CaptionTranslationBaseUrl)
            ? prefs.BaseUrl.Trim()
            : prefs.CaptionTranslationBaseUrl.Trim();
        string encryptedKey = StreamingAsrRouter.ResolveTranslationEncryptedKey(prefs, url);
        string key = "";
        if (!string.IsNullOrEmpty(encryptedKey))
        {
            var temp = new Preferences { EncryptedKey = encryptedKey };
            key = SafeGetKey(temp.GetKey);
        }
        return QueryEndpointBalanceAsync(url, key, null, ct, handler);
    }

    public static async Task<CloudBalanceResult> QueryEndpointBalanceAsync(
        string baseUrl,
        string apiKey,
        string? providerHint,
        CancellationToken ct,
        HttpMessageHandler? handler = null)
    {
        string normalizedUrl = (baseUrl ?? "").Trim();
        if (StreamingAsrRouter.IsLoopbackUrl(normalizedUrl))
            return new CloudBalanceResult(CloudBalanceStatus.Local, "本地自托管服务", "本地运行，无云端余额消耗");

        string host = ExtractHost(normalizedUrl);
        string hint = (providerHint ?? "").Trim().ToLowerInvariant();

        if (string.IsNullOrWhiteSpace(apiKey))
        {
            var (name, consoleUrl) = IdentifyProvider(host, hint);
            return new CloudBalanceResult(CloudBalanceStatus.NotConfigured, name, "未配置 API Key", ConsoleUrl: consoleUrl);
        }

        // Known official platforms without API-Key balance endpoints
        if (hint == "dashscope" || host.Contains("dashscope", StringComparison.OrdinalIgnoreCase) || host.Contains("aliyuncs.com", StringComparison.OrdinalIgnoreCase))
            return new CloudBalanceResult(CloudBalanceStatus.Unsupported, "阿里云百炼", "平台不支持仅凭 API Key 查询余额", "请在阿里云费用中心查看账户余额与免费额度", "https://billing-cost.console.aliyun.com/home");

        if (host.Contains("generativelanguage.googleapis.com", StringComparison.OrdinalIgnoreCase))
            return new CloudBalanceResult(CloudBalanceStatus.Unsupported, "Google Gemini", "平台不支持 API Key 查询余额", "请前往 Google AI Studio / Cloud Billing 查看用量", "https://aistudio.google.com/apikey");

        if (host.Equals("api.openai.com", StringComparison.OrdinalIgnoreCase))
            return new CloudBalanceResult(CloudBalanceStatus.Unsupported, "OpenAI", "官方接口已停用 API Key 余额查询", "请前往 OpenAI 账单页查看剩余额度", "https://platform.openai.com/settings/organization/billing/overview");

        if (host.Contains("api.groq.com", StringComparison.OrdinalIgnoreCase))
            return new CloudBalanceResult(CloudBalanceStatus.Unsupported, "Groq", "平台暂不支持 API Key 查询余额", "请前往 Groq 控制台查看用量与配额", "https://console.groq.com/settings/billing");

        if (host.Contains("open.bigmodel.cn", StringComparison.OrdinalIgnoreCase))
            return new CloudBalanceResult(CloudBalanceStatus.Unsupported, "智谱 AI", "平台暂不支持 API Key 查询余额", "请前往智谱开放平台财务中心查看余额", "https://open.bigmodel.cn/finance/overview");

        if (host.Contains("api.anthropic.com", StringComparison.OrdinalIgnoreCase))
            return new CloudBalanceResult(CloudBalanceStatus.Unsupported, "Anthropic", "平台不支持 API Key 查询余额", "请前往 Anthropic 控制台账单页查看", "https://console.anthropic.com/settings/billing");

        using var http = CreateHttpClient(handler);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(10));

        try
        {
            if (host.Contains("deepseek.com", StringComparison.OrdinalIgnoreCase))
                return await QueryDeepSeekAsync(http, apiKey, timeout.Token).ConfigureAwait(false);

            if (hint == "deepgram" || host.Contains("deepgram.com", StringComparison.OrdinalIgnoreCase))
                return await QueryDeepgramAsync(http, apiKey, timeout.Token).ConfigureAwait(false);

            if (host.Contains("moonshot.cn", StringComparison.OrdinalIgnoreCase) || host.Contains("moonshot.ai", StringComparison.OrdinalIgnoreCase))
                return await QueryMoonshotAsync(http, normalizedUrl, host, apiKey, timeout.Token).ConfigureAwait(false);

            if (host.Contains("siliconflow.cn", StringComparison.OrdinalIgnoreCase) || host.Contains("siliconflow.com", StringComparison.OrdinalIgnoreCase))
                return await QuerySiliconFlowAsync(http, normalizedUrl, host, apiKey, timeout.Token).ConfigureAwait(false);

            if (host.Contains("openrouter.ai", StringComparison.OrdinalIgnoreCase))
                return await QueryOpenRouterAsync(http, apiKey, timeout.Token).ConfigureAwait(false);

            if (Uri.TryCreate(normalizedUrl, UriKind.Absolute, out var customUri) && customUri.Scheme is "http" or "https")
                return await QueryOpenAiRelayAsync(http, customUri, apiKey, timeout.Token).ConfigureAwait(false);

            return new CloudBalanceResult(CloudBalanceStatus.Unsupported, string.IsNullOrEmpty(host) ? "自定义接口" : host, "该接口地址暂不支持自动查询余额");
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            var (name, consoleUrl) = IdentifyProvider(host, hint);
            return new CloudBalanceResult(CloudBalanceStatus.Error, name, "余额查询超时，请稍后重试", ConsoleUrl: consoleUrl);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            var (name, consoleUrl) = IdentifyProvider(host, hint);
            return new CloudBalanceResult(CloudBalanceStatus.Error, name, "查询失败：" + ex.Message, ConsoleUrl: consoleUrl);
        }
    }

    private static async Task<CloudBalanceResult> QueryDeepSeekAsync(HttpClient http, string apiKey, CancellationToken ct)
    {
        const string consoleUrl = "https://platform.deepseek.com/top_up";
        using var req = CreateRequest(HttpMethod.Get, "https://api.deepseek.com/user/balance", "Bearer", apiKey);
        using var resp = await http.SendAsync(req, ct).ConfigureAwait(false);
        if (resp.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
            return new CloudBalanceResult(CloudBalanceStatus.Error, "DeepSeek", "API Key 无效或无权限", ConsoleUrl: consoleUrl);
        resp.EnsureSuccessStatusCode();

        using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false));
        var root = doc.RootElement;
        bool available = !root.TryGetProperty("is_available", out var avEl) || avEl.GetBoolean();
        if (!root.TryGetProperty("balance_infos", out var infos) || infos.ValueKind != JsonValueKind.Array || infos.GetArrayLength() == 0)
            return new CloudBalanceResult(available ? CloudBalanceStatus.Available : CloudBalanceStatus.Empty, "DeepSeek", available ? "账户可用" : "余额不足", ConsoleUrl: consoleUrl);

        var parts = new List<string>();
        decimal primaryTotal = 0;
        bool hasPrimary = false;
        var details = new List<string>();

        foreach (var item in infos.EnumerateArray())
        {
            string currency = item.TryGetProperty("currency", out var curEl) ? (curEl.GetString() ?? "CNY") : "CNY";
            string symbol = CurrencySymbol(currency);
            decimal total = ParseDecimal(item, "total_balance");
            decimal granted = ParseDecimal(item, "granted_balance");
            decimal topped = ParseDecimal(item, "topped_up_balance");
            if (!hasPrimary) { primaryTotal = total; hasPrimary = true; }
            parts.Add($"{symbol}{total:F2}");
            if (granted > 0 || topped > 0)
                details.Add($"{currency}：充值 {symbol}{topped:F2} + 赠送 {symbol}{granted:F2}");
        }

        var status = !available || primaryTotal <= 0 ? CloudBalanceStatus.Empty
            : primaryTotal < 5m ? CloudBalanceStatus.Low
            : CloudBalanceStatus.Available;

        return new CloudBalanceResult(status, "DeepSeek", string.Join(" / ", parts), details.Count > 0 ? string.Join("；", details) : null, consoleUrl);
    }

    private static async Task<CloudBalanceResult> QueryDeepgramAsync(HttpClient http, string apiKey, CancellationToken ct)
    {
        const string consoleUrl = "https://console.deepgram.com/billing";
        using var projReq = CreateRequest(HttpMethod.Get, "https://api.deepgram.com/v1/projects", "Token", apiKey);
        using var projResp = await http.SendAsync(projReq, ct).ConfigureAwait(false);
        if (projResp.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
            return new CloudBalanceResult(CloudBalanceStatus.Error, "Deepgram", "API Key 无效或缺少项目查询权限", ConsoleUrl: consoleUrl);
        projResp.EnsureSuccessStatusCode();

        using var projDoc = JsonDocument.Parse(await projResp.Content.ReadAsStringAsync(ct).ConfigureAwait(false));
        if (!projDoc.RootElement.TryGetProperty("projects", out var projects) || projects.ValueKind != JsonValueKind.Array || projects.GetArrayLength() == 0)
            return new CloudBalanceResult(CloudBalanceStatus.Unsupported, "Deepgram", "未找到关联项目", ConsoleUrl: consoleUrl);

        string? projectId = projects[0].TryGetProperty("project_id", out var idEl) ? idEl.GetString() : null;
        if (string.IsNullOrWhiteSpace(projectId))
            return new CloudBalanceResult(CloudBalanceStatus.Unsupported, "Deepgram", "无法读取项目编号", ConsoleUrl: consoleUrl);

        using var balReq = CreateRequest(HttpMethod.Get, $"https://api.deepgram.com/v1/projects/{Uri.EscapeDataString(projectId)}/balances", "Token", apiKey);
        using var balResp = await http.SendAsync(balReq, ct).ConfigureAwait(false);
        if (balResp.StatusCode == HttpStatusCode.Forbidden)
            return new CloudBalanceResult(CloudBalanceStatus.Unsupported, "Deepgram", "当前 API Key 无账单权限（需 Member/Billing 权限）", ConsoleUrl: consoleUrl);
        balResp.EnsureSuccessStatusCode();

        using var balDoc = JsonDocument.Parse(await balResp.Content.ReadAsStringAsync(ct).ConfigureAwait(false));
        if (!balDoc.RootElement.TryGetProperty("balances", out var balances) || balances.ValueKind != JsonValueKind.Array)
            return new CloudBalanceResult(CloudBalanceStatus.Unsupported, "Deepgram", "未返回余额信息", ConsoleUrl: consoleUrl);

        decimal total = 0;
        string units = "USD";
        foreach (var b in balances.EnumerateArray())
        {
            total += ParseDecimal(b, "amount");
            if (b.TryGetProperty("units", out var uEl) && !string.IsNullOrWhiteSpace(uEl.GetString()))
                units = uEl.GetString()!.ToUpperInvariant();
        }

        string symbol = CurrencySymbol(units);
        var status = total <= 0 ? CloudBalanceStatus.Empty : total < 5m ? CloudBalanceStatus.Low : CloudBalanceStatus.Available;
        return new CloudBalanceResult(status, "Deepgram", $"{symbol}{total:F2}", $"项目余额（{units}）", consoleUrl);
    }

    private static async Task<CloudBalanceResult> QueryMoonshotAsync(HttpClient http, string normalizedUrl, string host, string apiKey, CancellationToken ct)
    {
        bool isInternational = host.EndsWith(".ai", StringComparison.OrdinalIgnoreCase);
        string origin = Uri.TryCreate(normalizedUrl, UriKind.Absolute, out var u) ? u.GetLeftPart(UriPartial.Authority) : "https://api.moonshot.cn";
        string consoleUrl = isInternational ? "https://platform.moonshot.ai/console/account" : "https://platform.moonshot.cn/console/account";
        string symbol = isInternational ? "$" : "¥";

        using var req = CreateRequest(HttpMethod.Get, origin + "/v1/users/me/balance", "Bearer", apiKey);
        using var resp = await http.SendAsync(req, ct).ConfigureAwait(false);
        if (resp.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
            return new CloudBalanceResult(CloudBalanceStatus.Error, "Moonshot / Kimi", "API Key 无效或无权限", ConsoleUrl: consoleUrl);
        resp.EnsureSuccessStatusCode();

        using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false));
        var data = doc.RootElement.TryGetProperty("data", out var d) ? d : doc.RootElement;
        decimal available = ParseDecimal(data, "available_balance");
        decimal cash = ParseDecimal(data, "cash_balance");
        decimal voucher = ParseDecimal(data, "voucher_balance");

        var status = available <= 0 ? CloudBalanceStatus.Empty : available < 5m ? CloudBalanceStatus.Low : CloudBalanceStatus.Available;
        string detail = $"现金 {symbol}{cash:F2} + 代金券 {symbol}{voucher:F2}";
        return new CloudBalanceResult(status, "Moonshot / Kimi", $"{symbol}{available:F2}", detail, consoleUrl);
    }

    private static async Task<CloudBalanceResult> QuerySiliconFlowAsync(HttpClient http, string normalizedUrl, string host, string apiKey, CancellationToken ct)
    {
        bool isIntl = host.EndsWith(".com", StringComparison.OrdinalIgnoreCase);
        string origin = Uri.TryCreate(normalizedUrl, UriKind.Absolute, out var u) ? u.GetLeftPart(UriPartial.Authority) : "https://api.siliconflow.cn";
        string consoleUrl = isIntl ? "https://cloud.siliconflow.com/expensebill" : "https://cloud.siliconflow.cn/expensebill";
        string symbol = isIntl ? "$" : "¥";

        using var req = CreateRequest(HttpMethod.Get, origin + "/v1/user/info", "Bearer", apiKey);
        using var resp = await http.SendAsync(req, ct).ConfigureAwait(false);
        if (resp.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
            return new CloudBalanceResult(CloudBalanceStatus.Error, "硅基流动", "API Key 无效或无权限", ConsoleUrl: consoleUrl);
        resp.EnsureSuccessStatusCode();

        using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false));
        var data = doc.RootElement.TryGetProperty("data", out var d) ? d : doc.RootElement;
        decimal total = HasProperty(data, "totalBalance") ? ParseDecimal(data, "totalBalance") : ParseDecimal(data, "balance");
        decimal charge = ParseDecimal(data, "chargeBalance");
        decimal gift = ParseDecimal(data, "balance");

        var status = total <= 0 ? CloudBalanceStatus.Empty : total < 5m ? CloudBalanceStatus.Low : CloudBalanceStatus.Available;
        string? detail = charge > 0 || gift > 0 ? $"充值 {symbol}{charge:F2} + 赠金 {symbol}{gift:F2}" : null;
        return new CloudBalanceResult(status, "硅基流动", $"{symbol}{total:F2}", detail, consoleUrl);
    }

    private static async Task<CloudBalanceResult> QueryOpenRouterAsync(HttpClient http, string apiKey, CancellationToken ct)
    {
        const string consoleUrl = "https://openrouter.ai/settings/credits";
        using (var creditsReq = CreateRequest(HttpMethod.Get, "https://openrouter.ai/api/v1/credits", "Bearer", apiKey))
        using (var creditsResp = await http.SendAsync(creditsReq, ct).ConfigureAwait(false))
        {
            if (creditsResp.IsSuccessStatusCode)
            {
                using var doc = JsonDocument.Parse(await creditsResp.Content.ReadAsStringAsync(ct).ConfigureAwait(false));
                if (doc.RootElement.TryGetProperty("data", out var data) && HasProperty(data, "total_credits"))
                {
                    decimal totalCredits = ParseDecimal(data, "total_credits");
                    decimal totalUsage = ParseDecimal(data, "total_usage");
                    decimal remaining = Math.Max(0, totalCredits - totalUsage);
                    var status = remaining <= 0 ? CloudBalanceStatus.Empty : remaining < 2m ? CloudBalanceStatus.Low : CloudBalanceStatus.Available;
                    return new CloudBalanceResult(status, "OpenRouter", $"${remaining:F2}", $"总额度 ${totalCredits:F2} · 已用 ${totalUsage:F2}", consoleUrl);
                }
            }
        }

        using var keyReq = CreateRequest(HttpMethod.Get, "https://openrouter.ai/api/v1/key", "Bearer", apiKey);
        using var keyResp = await http.SendAsync(keyReq, ct).ConfigureAwait(false);
        if (keyResp.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
            return new CloudBalanceResult(CloudBalanceStatus.Error, "OpenRouter", "API Key 无效或无权限", ConsoleUrl: consoleUrl);
        keyResp.EnsureSuccessStatusCode();

        using var keyDoc = JsonDocument.Parse(await keyResp.Content.ReadAsStringAsync(ct).ConfigureAwait(false));
        var kdata = keyDoc.RootElement.TryGetProperty("data", out var kd) ? kd : keyDoc.RootElement;
        decimal usage = ParseDecimal(kdata, "usage");
        if (kdata.TryGetProperty("limit", out var limitEl) && limitEl.ValueKind == JsonValueKind.Number)
        {
            decimal limit = limitEl.GetDecimal();
            decimal rem = Math.Max(0, limit - usage);
            var st = rem <= 0 ? CloudBalanceStatus.Empty : rem < 2m ? CloudBalanceStatus.Low : CloudBalanceStatus.Available;
            return new CloudBalanceResult(st, "OpenRouter", $"${rem:F2}", $"Key 限额 ${limit:F2} · 已用 ${usage:F2}", consoleUrl);
        }

        return new CloudBalanceResult(CloudBalanceStatus.Available, "OpenRouter", $"已用 ${usage:F2}", "当前 Key 未设消费上限", consoleUrl);
    }

    private static async Task<CloudBalanceResult> QueryOpenAiRelayAsync(HttpClient http, Uri baseUri, string apiKey, CancellationToken ct)
    {
        string origin = baseUri.GetLeftPart(UriPartial.Authority);
        string subUrl = origin + "/v1/dashboard/billing/subscription";
        using var subReq = CreateRequest(HttpMethod.Get, subUrl, "Bearer", apiKey);
        using var subResp = await http.SendAsync(subReq, ct).ConfigureAwait(false);
        if (!subResp.IsSuccessStatusCode)
        {
            using var altReq = CreateRequest(HttpMethod.Get, origin + "/dashboard/billing/subscription", "Bearer", apiKey);
            using var altResp = await http.SendAsync(altReq, ct).ConfigureAwait(false);
            if (!altResp.IsSuccessStatusCode)
                return new CloudBalanceResult(CloudBalanceStatus.Unsupported, baseUri.Host, "该自定义接口未提供余额查询接口");
            return await ParseRelaySubscriptionAsync(http, origin, false, altResp, apiKey, ct).ConfigureAwait(false);
        }

        return await ParseRelaySubscriptionAsync(http, origin, true, subResp, apiKey, ct).ConfigureAwait(false);
    }

    private static async Task<CloudBalanceResult> ParseRelaySubscriptionAsync(HttpClient http, string origin, bool useV1Prefix, HttpResponseMessage subResp, string apiKey, CancellationToken ct)
    {
        string body = await subResp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        using var subDoc = JsonDocument.Parse(body);
        var root = subDoc.RootElement;
        if (!HasProperty(root, "hard_limit_usd") && !HasProperty(root, "system_hard_limit_usd"))
            return new CloudBalanceResult(CloudBalanceStatus.Unsupported, new Uri(origin).Host, "该自定义接口未提供标准余额字段");

        decimal limit = HasProperty(root, "hard_limit_usd")
            ? ParseDecimal(root, "hard_limit_usd")
            : ParseDecimal(root, "system_hard_limit_usd");

        string prefix = useV1Prefix ? "/v1" : "";
        string start = DateTime.UtcNow.AddDays(-90).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        string end = DateTime.UtcNow.AddDays(1).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        decimal? usedUsd = null;

        try
        {
            using var usageReq = CreateRequest(HttpMethod.Get, $"{origin}{prefix}/dashboard/billing/usage?start_date={start}&end_date={end}", "Bearer", apiKey);
            using var usageResp = await http.SendAsync(usageReq, ct).ConfigureAwait(false);
            if (usageResp.IsSuccessStatusCode)
            {
                using var usageDoc = JsonDocument.Parse(await usageResp.Content.ReadAsStringAsync(ct).ConfigureAwait(false));
                if (HasProperty(usageDoc.RootElement, "total_usage"))
                    usedUsd = ParseDecimal(usageDoc.RootElement, "total_usage") / 100m;
            }
        }
        catch { /* Usage endpoint is optional on some relays */ }

        string host = new Uri(origin).Host;
        if (usedUsd.HasValue)
        {
            decimal remaining = Math.Max(0, limit - usedUsd.Value);
            var status = remaining <= 0 ? CloudBalanceStatus.Empty : remaining < 2m ? CloudBalanceStatus.Low : CloudBalanceStatus.Available;
            return new CloudBalanceResult(status, host, $"${remaining:F2}", $"总额度 ${limit:F2} · 已用 ${usedUsd.Value:F2}");
        }

        return new CloudBalanceResult(limit > 0 ? CloudBalanceStatus.Available : CloudBalanceStatus.Empty, host, $"总额度 ${limit:F2}");
    }

    private static (string Name, string? ConsoleUrl) IdentifyProvider(string host, string hint)
    {
        if (hint == "dashscope" || host.Contains("dashscope", StringComparison.OrdinalIgnoreCase) || host.Contains("aliyuncs.com", StringComparison.OrdinalIgnoreCase))
            return ("阿里云百炼", "https://billing-cost.console.aliyun.com/home");
        if (hint == "deepgram" || host.Contains("deepgram.com", StringComparison.OrdinalIgnoreCase))
            return ("Deepgram", "https://console.deepgram.com/billing");
        if (host.Contains("deepseek.com", StringComparison.OrdinalIgnoreCase))
            return ("DeepSeek", "https://platform.deepseek.com/top_up");
        if (host.Contains("generativelanguage.googleapis.com", StringComparison.OrdinalIgnoreCase))
            return ("Google Gemini", "https://aistudio.google.com/apikey");
        if (host.Equals("api.openai.com", StringComparison.OrdinalIgnoreCase))
            return ("OpenAI", "https://platform.openai.com/settings/organization/billing/overview");
        if (host.Contains("moonshot.cn", StringComparison.OrdinalIgnoreCase))
            return ("Moonshot / Kimi", "https://platform.moonshot.cn/console/account");
        if (host.Contains("moonshot.ai", StringComparison.OrdinalIgnoreCase))
            return ("Moonshot / Kimi", "https://platform.moonshot.ai/console/account");
        if (host.Contains("siliconflow", StringComparison.OrdinalIgnoreCase))
            return ("硅基流动", "https://cloud.siliconflow.cn/expensebill");
        if (host.Contains("openrouter.ai", StringComparison.OrdinalIgnoreCase))
            return ("OpenRouter", "https://openrouter.ai/settings/credits");
        if (host.Contains("api.groq.com", StringComparison.OrdinalIgnoreCase))
            return ("Groq", "https://console.groq.com/settings/billing");
        if (host.Contains("open.bigmodel.cn", StringComparison.OrdinalIgnoreCase))
            return ("智谱 AI", "https://open.bigmodel.cn/finance/overview");
        return (string.IsNullOrEmpty(host) ? "云端接口" : host, null);
    }

    private static HttpRequestMessage CreateRequest(HttpMethod method, string url, string authScheme, string apiKey)
    {
        var req = new HttpRequestMessage(method, url);
        req.Headers.Authorization = new AuthenticationHeaderValue(authScheme, apiKey.Trim());
        req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        return req;
    }

    private static HttpClient CreateHttpClient(HttpMessageHandler? handler)
    {
        var http = handler != null ? new HttpClient(handler, disposeHandler: false) : new HttpClient();
        http.Timeout = TimeSpan.FromSeconds(12);
        http.DefaultRequestHeaders.UserAgent.ParseAdd("LingNote/" + UpdateService.DisplayVersion);
        return http;
    }

    private static string ExtractHost(string url) =>
        Uri.TryCreate(url, UriKind.Absolute, out var uri) ? uri.Host : "";

    private static string SafeGetKey(Func<string> getter)
    {
        try { return getter().Trim(); }
        catch { return ""; }
    }

    private static bool HasProperty(JsonElement element, string name) =>
        element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out var prop) && prop.ValueKind != JsonValueKind.Null;

    private static decimal ParseDecimal(JsonElement element, string name)
    {
        if (element.ValueKind != JsonValueKind.Object || !element.TryGetProperty(name, out var prop))
            return 0m;
        if (prop.ValueKind == JsonValueKind.Number && prop.TryGetDecimal(out var num))
            return num;
        if (prop.ValueKind == JsonValueKind.String &&
            decimal.TryParse(prop.GetString(), NumberStyles.Float, CultureInfo.InvariantCulture, out var parsed))
            return parsed;
        return 0m;
    }

    private static string CurrencySymbol(string currency) => currency.Trim().ToUpperInvariant() switch
    {
        "CNY" or "RMB" => "¥",
        "EUR" => "€",
        "GBP" => "£",
        _ => "$"
    };
}
