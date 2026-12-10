using System.IO;
using System.IO.Compression;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using LingNote;

internal static class MirrorAndBalanceChecks
{
    public static async Task Run(string root, Action<bool, string> check)
    {
        // 1. DownloadMirrorResolver checks
        var hfChina = DownloadMirrorResolver.ResolveHuggingFaceUrls("csukuangfj/vad", "silero_vad.onnx", DownloadMirrorModes.ChinaMirror);
        check(hfChina.Count == 2 && hfChina[0].Host == "hf-mirror.com" && hfChina[1].Host == "huggingface.co",
            "国内镜像模式优先使用 hf-mirror.com 并保留 HuggingFace 官方回退");

        var hfOfficial = DownloadMirrorResolver.ResolveHuggingFaceUrls("csukuangfj/vad", "silero_vad.onnx", DownloadMirrorModes.Official);
        check(hfOfficial.Count == 1 && hfOfficial[0].Host == "huggingface.co",
            "官方源模式仅请求 HuggingFace 官方地址");

        var hfCustom = DownloadMirrorResolver.ResolveHuggingFaceUrls("csukuangfj/vad", "silero_vad.onnx", DownloadMirrorModes.Custom, "mirror.example.cn/");
        check(hfCustom.Count == 2 && hfCustom[0].AbsoluteUri == "https://mirror.example.cn/csukuangfj/vad/resolve/main/silero_vad.onnx",
            "自定义 HF 镜像地址自动补全协议并去除多余斜杠");

        var ghTarget = new Uri("https://github.com/Bruce-648/LingNote/releases/download/v1.0.0/LingNote-1.0.0-Setup.exe");
        var ghChina = DownloadMirrorResolver.ResolveGitHubUrls(ghTarget, DownloadMirrorModes.ChinaMirror);
        check(ghChina.Count >= 3 && ghChina[0].Host == "gh-proxy.com" && ghChina[^1] == ghTarget,
            "GitHub 国内镜像模式按优先级生成加速链路并在末尾保留官方回退");

        // 2. OfflineModelDownloader fallback, LFS/HTML rejection, and gzip extraction
        var dlDir = Path.Combine(root, "offline-dl-test");
        Directory.CreateDirectory(dlDir);
        var fakeOnnx = new byte[2048];
        Random.Shared.NextBytes(fakeOnnx);
        int mirrorHits = 0;
        using (var http = new HttpClient(new DelegateHandler(req =>
        {
            mirrorHits++;
            if (req.RequestUri!.Host == "bad-html.test")
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("<!DOCTYPE html><html>blocked</html>", Encoding.UTF8, "text/html") };
            if (req.RequestUri.Host == "bad-lfs.test")
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("version https://git-lfs.github.com/spec/v1\noid sha256:abc\nsize 123\n") };
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(fakeOnnx) };
        })))
        {
            var spec = new OfflineModelFileSpec("silero_vad.onnx", 1024,
            [
                new Uri("https://bad-html.test/silero_vad.onnx"),
                new Uri("https://bad-lfs.test/silero_vad.onnx"),
                new Uri("https://good-mirror.test/silero_vad.onnx")
            ]);
            string dest = Path.Combine(dlDir, "silero_vad.onnx");
            await OfflineModelDownloader.DownloadFileWithFallbackAsync(http, spec, dest, (_, _) => { }, CancellationToken.None);
            check(mirrorHits == 3 && File.ReadAllBytes(dest).SequenceEqual(fakeOnnx) && !File.Exists(dest + ".download"),
                "离线模型下载自动跳过 HTML 拦截页与 Git LFS 指针并回退到可用源");
        }

        // Test gzipped model decompression
        var rawBin = new byte[4096];
        Random.Shared.NextBytes(rawBin);
        byte[] gzBytes;
        using (var ms = new MemoryStream())
        {
            using (var gz = new GZipStream(ms, CompressionLevel.Fastest, leaveOpen: true))
                gz.Write(rawBin, 0, rawBin.Length);
            gzBytes = ms.ToArray();
        }
        using (var http = new HttpClient(new DelegateHandler(_ => new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(gzBytes) })))
        {
            var spec = new OfflineModelFileSpec("model.enzh.intgemm.alphas.bin", 1024, [new Uri("https://mirror.test/model.bin.gz")], GzipCompressed: true);
            string dest = Path.Combine(dlDir, "model.enzh.intgemm.alphas.bin");
            await OfflineModelDownloader.DownloadFileWithFallbackAsync(http, spec, dest, (_, _) => { }, CancellationToken.None);
            check(File.ReadAllBytes(dest).SequenceEqual(rawBin) && !File.Exists(dest + ".download") && !File.Exists(dest + ".extracting"),
                "离线翻译 .gz 压缩模型自动解压校验并清理临时文件");
        }

        // 3. UpdateService with China mirror fallback & SHA-256 verification
        var exePayload = new byte[4096];
        exePayload[0] = (byte)'M';
        exePayload[1] = (byte)'Z';
        Random.Shared.NextBytes(exePayload.AsSpan(2));
        var exeHash = Convert.ToHexString(SHA256.HashData(exePayload)).ToLowerInvariant();
        const string setupName = "LingNote-9.5.0-Setup.exe";
        const string officialAsset = "https://github.com/Bruce-648/LingNote/releases/download/v9.5.0/" + setupName;
        var manifestJson = JsonSerializer.Serialize(new
        {
            draft = false,
            prerelease = false,
            tag_name = "v9.5.0",
            body = "镜像加速测试版本",
            assets = new object[] { new { name = setupName, size = exePayload.Length, browser_download_url = officialAsset, digest = "sha256:" + exeHash } }
        });

        var requestedHosts = new List<string>();
        using (var service = new UpdateService(DownloadMirrorModes.ChinaMirror, null, new DelegateHandler(req =>
        {
            requestedHosts.Add(req.RequestUri!.Host);
            if (req.RequestUri.Host == "gh-proxy.com")
                return new HttpResponseMessage(HttpStatusCode.BadGateway);
            if (req.RequestUri.AbsoluteUri.Contains("api.github.com"))
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(manifestJson, Encoding.UTF8, "application/json") };
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(exePayload) };
        })))
        {
            var rel = await service.Latest(CancellationToken.None);
            check(rel != null && rel.Version == new Version(9, 5, 0, 0) && requestedHosts[0] == "gh-proxy.com" && requestedHosts.Contains("ghfast.top"),
                "应用更新检查优先走国内镜像并在单个镜像 502 时自动切换备用镜像");
            var savedExe = await service.Download(rel!, Path.Combine(root, "mirror-updates"), null, CancellationToken.None);
            check(File.ReadAllBytes(savedExe).SequenceEqual(exePayload),
                "应用更新包通过国内镜像下载并完成 MZ + SHA-256 校验");
        }

        var upPrefs = new UpdatePreferences { AutoCheck = true, MirrorMode = DownloadMirrorModes.Custom, CustomMirrorPrefix = "https://my-gh.example/" };
        upPrefs.Save();
        var loadedUp = UpdatePreferences.Load();
        check(loadedUp.MirrorMode == DownloadMirrorModes.Custom && loadedUp.CustomMirrorPrefix == "https://my-gh.example/",
            "应用更新镜像配置持久化保存");

        // 4. CloudBalanceService checks
        var dsRes = await CloudBalanceService.QueryEndpointBalanceAsync("https://api.deepseek.com/v1", "sk-ds", null, CancellationToken.None,
            new DelegateHandler(_ => Json("""{"is_available":true,"balance_infos":[{"currency":"CNY","total_balance":"110.00","granted_balance":"10.00","topped_up_balance":"100.00"}]}""")));
        check(dsRes.Status == CloudBalanceStatus.Available && dsRes.Summary.Contains("110.00") && dsRes.Detail!.Contains("100.00"),
            "DeepSeek 余额查询解析总额与充值/赠送明细");

        var dgRes = await CloudBalanceService.QueryEndpointBalanceAsync("wss://api.deepgram.com/v1/listen", "dg-key", "deepgram", CancellationToken.None,
            new DelegateHandler(req => req.RequestUri!.AbsolutePath.EndsWith("/projects")
                ? Json("""{"projects":[{"project_id":"proj-1"}]}""")
                : Json("""{"balances":[{"balance_id":"b1","amount":42.5,"units":"usd"}]}""")));
        check(dgRes.Status == CloudBalanceStatus.Available && dgRes.Summary == "$42.50",
            "Deepgram 语音识别余额两步查询与解析正确");

        var msRes = await CloudBalanceService.QueryEndpointBalanceAsync("https://api.moonshot.cn/v1", "sk-ms", null, CancellationToken.None,
            new DelegateHandler(_ => Json("""{"code":0,"data":{"available_balance":49.5,"voucher_balance":40.0,"cash_balance":9.5},"status":true}""")));
        check(msRes.Status == CloudBalanceStatus.Available && msRes.Summary == "¥49.50",
            "Moonshot / Kimi 余额查询解析正确");

        var sfRes = await CloudBalanceService.QueryEndpointBalanceAsync("https://api.siliconflow.cn/v1", "sk-sf", null, CancellationToken.None,
            new DelegateHandler(_ => Json("""{"code":20000,"status":true,"data":{"balance":"1.20","chargeBalance":"20.00","totalBalance":"21.20"}}""")));
        check(sfRes.Status == CloudBalanceStatus.Available && sfRes.Summary == "¥21.20",
            "硅基流动余额查询解析正确");

        var orRes = await CloudBalanceService.QueryEndpointBalanceAsync("https://openrouter.ai/api/v1", "sk-or", null, CancellationToken.None,
            new DelegateHandler(_ => Json("""{"data":{"total_credits":25.0,"total_usage":5.5}}""")));
        check(orRes.Status == CloudBalanceStatus.Available && orRes.Summary == "$19.50",
            "OpenRouter 剩余额度计算正确");

        var relayRes = await CloudBalanceService.QueryEndpointBalanceAsync("https://relay.example.com/v1", "sk-relay", null, CancellationToken.None,
            new DelegateHandler(req => req.RequestUri!.AbsolutePath.Contains("subscription")
                ? Json("""{"hard_limit_usd":30.0}""")
                : Json("""{"total_usage":1250.0}""")));
        check(relayRes.Status == CloudBalanceStatus.Available && relayRes.Summary == "$17.50",
            "通用 OpenAI 兼容中转站额度与用量计算正确");

        var bailianRes = await CloudBalanceService.QueryEndpointBalanceAsync("wss://dashscope.aliyuncs.com/api-ws/v1/inference/", "sk-ali", "dashscope", CancellationToken.None);
        check(bailianRes.Status == CloudBalanceStatus.Unsupported && !string.IsNullOrWhiteSpace(bailianRes.ConsoleUrl),
            "阿里云百炼明确提示不支持 API 查余额并提供费用中心直达链接");

        var localRes = await CloudBalanceService.QueryEndpointBalanceAsync("http://127.0.0.1:8000/v1", "", null, CancellationToken.None);
        check(localRes.Status == CloudBalanceStatus.Local,
            "本地回环地址识别为本地自托管服务（无云端计费）");
    }

    private static HttpResponseMessage Json(string json) =>
        new(HttpStatusCode.OK) { Content = new StringContent(json, Encoding.UTF8, "application/json") };

    private sealed class DelegateHandler(Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            return Task.FromResult(respond(request));
        }
    }
}
