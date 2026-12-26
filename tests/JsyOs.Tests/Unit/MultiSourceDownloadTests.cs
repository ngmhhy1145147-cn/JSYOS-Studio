using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using JsyOs.Core.Abstractions;
using JsyOs.Core.Models;
using JsyOs.Core.Services;
using JsyOs.System.Services;
using Xunit;

namespace JsyOs.Tests.Unit;

public sealed class MultiSourceDownloadTests
{
    [Fact]
    public async Task MirrorSpeedProber_ProbesConcurrentlyWithinBudget_AndSortsCorrectly()
    {
        using var scope = new TempTestScope(nameof(MirrorSpeedProber_ProbesConcurrentlyWithinBudget_AndSortsCorrectly));
        byte[] payload = CreateDeterministicPayload(512 * 1024);

        using var server = new LocalTestHttpServer(async ctx =>
        {
            string path = ctx.Request.Url?.AbsolutePath ?? "/";
            if (path.Equals("/fast.bin", StringComparison.OrdinalIgnoreCase))
            {
                await ServeRangeAsync(ctx, payload);
                return;
            }

            if (path.Equals("/slow.bin", StringComparison.OrdinalIgnoreCase))
            {
                await Task.Delay(180);
                await ServeRangeAsync(ctx, payload);
                return;
            }

            if (path.Equals("/norange.bin", StringComparison.OrdinalIgnoreCase))
            {
                ctx.Response.StatusCode = 200;
                ctx.Response.ContentLength64 = 65536;
                await ctx.Response.OutputStream.WriteAsync(payload.AsMemory(0, 65536));
                ctx.Response.Close();
                return;
            }

            if (path.Equals("/hang.bin", StringComparison.OrdinalIgnoreCase))
            {
                await Task.Delay(4000);
                ctx.Response.StatusCode = 200;
                ctx.Response.Close();
                return;
            }

            ctx.Response.StatusCode = 503;
            ctx.Response.Close();
        });

        var prober = new MirrorSpeedProber(log: scope.Log);
        var urls = new[]
        {
            $"{server.BaseUrl}down.bin",
            $"{server.BaseUrl}hang.bin",
            $"{server.BaseUrl}norange.bin",
            $"{server.BaseUrl}slow.bin",
            $"{server.BaseUrl}fast.bin"
        };

        var sw = Stopwatch.StartNew();
        var results = await prober.ProbeMirrorsAsync(urls, perMirrorBudget: TimeSpan.FromMilliseconds(450));
        sw.Stop();

        Assert.Equal(5, results.Count);
        Assert.True(sw.Elapsed < TimeSpan.FromSeconds(2.5), $"Concurrent probing took too long: {sw.Elapsed}");

        // Reachable + range-capable mirrors come first, fastest first.
        Assert.Equal($"{server.BaseUrl}fast.bin", results[0].Url);
        Assert.True(results[0].IsReachable);
        Assert.True(results[0].SupportsRanges);
        Assert.Equal(payload.Length, results[0].ContentLengthBytes);

        Assert.Equal($"{server.BaseUrl}slow.bin", results[1].Url);
        Assert.True(results[1].IsReachable);
        Assert.True(results[1].SupportsRanges);

        Assert.Equal($"{server.BaseUrl}norange.bin", results[2].Url);
        Assert.True(results[2].IsReachable);
        Assert.False(results[2].SupportsRanges);

        Assert.All(results.Skip(3), r => Assert.False(r.IsReachable));
    }

    [Fact]
    public async Task ResumableDownloader_SwarmsAcrossMultipleMirrors_AndWorkStealsOnStalledMirror()
    {
        using var scope = new TempTestScope(nameof(ResumableDownloader_SwarmsAcrossMultipleMirrors_AndWorkStealsOnStalledMirror));
        byte[] payload = CreateDeterministicPayload(512 * 1024);
        string sha256 = Sha256Hex(payload);
        string sha1 = Sha1Hex(payload);

        int m1DataHits = 0;
        int m2DataHits = 0;

        using var server = new LocalTestHttpServer(async ctx =>
        {
            string path = ctx.Request.Url?.AbsolutePath ?? "/";
            string? range = ctx.Request.Headers["Range"];

            if (path.Equals("/m1.bin", StringComparison.OrdinalIgnoreCase))
            {
                // Respond quickly to initial 512KB probe (0-524287), then fail subsequent chunk requests so m2 steals work.
                if (string.Equals(range, "bytes=0-524287", StringComparison.OrdinalIgnoreCase))
                {
                    await ServeRangeAsync(ctx, payload);
                    return;
                }

                int hit = Interlocked.Increment(ref m1DataHits);
                if (hit == 1)
                {
                    await ServeRangeAsync(ctx, payload);
                }
                else
                {
                    ctx.Response.StatusCode = 503;
                    ctx.Response.Close();
                }
                return;
            }

            if (path.Equals("/m2.bin", StringComparison.OrdinalIgnoreCase))
            {
                if (!string.Equals(range, "bytes=0-524287", StringComparison.OrdinalIgnoreCase))
                {
                    Interlocked.Increment(ref m2DataHits);
                }

                await ServeRangeAsync(ctx, payload);
                return;
            }

            ctx.Response.StatusCode = 404;
            ctx.Response.Close();
        });

        string destPath = scope.SubPath("downloads", "swarm_test.bin");
        var item = new CatalogItem(
            Id: "swarm-1",
            Title: "Swarm Payload",
            Category: "Test",
            Architecture: "x64",
            Version: "1.0",
            ExpectedSizeBytes: payload.Length,
            ExpectedSha256: sha256,
            ExpectedMd5: null,
            DirectDownloadUrl: $"{server.BaseUrl}m1.bin",
            MirrorUrls: new[] { $"{server.BaseUrl}m2.bin" },
            OfficialPortalUrl: null,
            IsWinPe: false,
            ExpectedSha1: sha1);

        var downloader = new ResumableDownloader(log: scope.Log);
        var result = await downloader.DownloadAsync(item, destPath, threads: 4, minWatchdogKbps: 10, watchdogSeconds: 5);

        Assert.True(result.Success, result.ErrorDetail);
        Assert.Equal(payload, await File.ReadAllBytesAsync(destPath));
        Assert.True(m1DataHits >= 1, "Mirror 1 should have received swarm chunk requests.");
        Assert.True(m2DataHits >= 1, "Mirror 2 should have served/stolen swarm chunks.");
    }

    [Fact]
    public async Task ResumableDownloader_RejectsCorruptSha1()
    {
        using var scope = new TempTestScope(nameof(ResumableDownloader_RejectsCorruptSha1));
        byte[] payload = CreateDeterministicPayload(32 * 1024);

        using var server = new LocalTestHttpServer(async ctx =>
        {
            await ServeRangeAsync(ctx, payload);
        });

        string destPath = scope.SubPath("downloads", "bad_sha1.bin");
        var item = new CatalogItem(
            Id: "bad-sha1",
            Title: "Bad SHA1 Payload",
            Category: "Test",
            Architecture: "x64",
            Version: "1.0",
            ExpectedSizeBytes: payload.Length,
            ExpectedSha256: "",
            ExpectedMd5: null,
            DirectDownloadUrl: $"{server.BaseUrl}file.bin",
            MirrorUrls: Array.Empty<string>(),
            OfficialPortalUrl: null,
            IsWinPe: false,
            ExpectedSha1: new string('f', 40));

        var downloader = new ResumableDownloader(log: scope.Log);
        var result = await downloader.DownloadAsync(item, destPath, threads: 1, minWatchdogKbps: 0, watchdogSeconds: 0);

        Assert.False(result.Success);
        Assert.Contains("SHA-1 mismatch", result.ErrorDetail ?? string.Empty, StringComparison.OrdinalIgnoreCase);
        Assert.False(File.Exists(destPath));
    }

    [Fact]
    public async Task MirrorSubscriptionService_ImportsFileAndUrl_AndCatalogServiceIsolatesCustomPath()
    {
        using var scope = new TempTestScope(nameof(MirrorSubscriptionService_ImportsFileAndUrl_AndCatalogServiceIsolatesCustomPath));

        string subsStorePath = scope.SubPath("config", "subscriptions.json");
        string rawArrayFile = scope.SubPath("import_array.json");
        string customCatalogPath = scope.SubPath("config", "catalog.json");

        var baseCatalog = new[]
        {
            new CatalogItem("base-1", "Base Item", "Windows 11", "x64", "24H2", 100, "", null, null, Array.Empty<string>(), null, false)
        };
        Directory.CreateDirectory(Path.GetDirectoryName(customCatalogPath)!);
        await File.WriteAllTextAsync(customCatalogPath, JsonSerializer.Serialize(baseCatalog));

        var fileItems = new[]
        {
            new CatalogItem("sub-file-1", "Sub From File", "WinPE", "x64", "1.0", 1234, "", null, "http://127.0.0.1/pe.wim", Array.Empty<string>(), null, true)
        };
        await File.WriteAllTextAsync(rawArrayFile, JsonSerializer.Serialize(fileItems));

        var urlSubscription = new MirrorSubscription(
            Id: "remote-sub-1",
            Name: "Remote Mirror Feed",
            SourceUrl: null,
            Enabled: true,
            UpdatedUtc: DateTime.UtcNow,
            Items: new[]
            {
                new CatalogItem("sub-url-1", "Sub From URL", "Windows 11", "x64", "25H2", 5678, "", null, "http://127.0.0.1/win11.iso", Array.Empty<string>(), null, false)
            });

        using var server = new LocalTestHttpServer(async ctx =>
        {
            byte[] bytes = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(urlSubscription));
            ctx.Response.StatusCode = 200;
            ctx.Response.ContentType = "application/json";
            ctx.Response.ContentLength64 = bytes.Length;
            await ctx.Response.OutputStream.WriteAsync(bytes);
            ctx.Response.Close();
        });

        var subService = new MirrorSubscriptionService(subsStorePath, log: scope.Log);
        var importedFileSub = await subService.ImportFromFileAsync(rawArrayFile, "Local Array Feed");
        var importedUrlSub = await subService.ImportFromUrlAsync($"{server.BaseUrl}feed.json");

        Assert.Equal("Local Array Feed", importedFileSub.Name);
        Assert.Single(importedFileSub.Items);
        Assert.Equal("remote-sub-1", importedUrlSub.Id);

        var loadedSubs = await subService.LoadSubscriptionsAsync();
        Assert.Equal(2, loadedSubs.Count);

        // CatalogService with custom path & no subscriptionService must NOT read host subscriptions.json
        var isolatedCatalog = new CatalogService(customCatalogPath, log: scope.Log);
        var isolatedItems = await isolatedCatalog.LoadCatalogAsync();
        Assert.Single(isolatedItems);

        // CatalogService with explicit subscriptionService merges both subscriptions
        var mergedCatalog = new CatalogService(customCatalogPath, log: scope.Log, subscriptionService: subService);
        var mergedItems = await mergedCatalog.LoadCatalogAsync();
        Assert.Equal(3, mergedItems.Count);
        Assert.Contains(mergedItems, i => i.Id == "sub-file-1");
        Assert.Contains(mergedItems, i => i.Id == "sub-url-1");

        await subService.RemoveSubscriptionAsync(importedFileSub.Id);
        Assert.Single(await subService.LoadSubscriptionsAsync());
    }

    [Fact]
    public async Task Aria2DownloadEngine_HandlesHttpAndMagnet_ParsesProgress_AndVerifiesSha256()
    {
        using var scope = new TempTestScope(nameof(Aria2DownloadEngine_HandlesHttpAndMagnet_ParsesProgress_AndVerifiesSha256));
        byte[] payload = CreateDeterministicPayload(16 * 1024);
        string expectedSha256 = Sha256Hex(payload);

        string httpDest = scope.SubPath("dl", "image.iso");
        string magnetDir = scope.SubPath("dl_magnet");

        var fakeRunner = new FakeAria2ProcessRunner((exe, args, lineOutput) =>
        {
            lineOutput?.Report("[#1a2b3c 8.0KiB/16.0KiB(50%) CN:4 DL:1.5MiB ETA:1s]");
            if (!args.Contains("magnet:?", StringComparison.OrdinalIgnoreCase))
            {
                Directory.CreateDirectory(Path.GetDirectoryName(httpDest)!);
                File.WriteAllBytes(httpDest, payload);
            }
            else
            {
                Directory.CreateDirectory(magnetDir);
            }
            return new ProcessResult(0, "Download complete.", string.Empty);
        });

        var toolMgr = new FakeToolManager(isAvailable: true, resolvedPath: @"G:\JSYOS_New\tools\aria2c.exe");
        var engine = new Aria2DownloadEngine(toolMgr, fakeRunner, scope.Log);

        var reportedProgress = new List<DownloadProgress>();
        var progress = new SyncProgress<DownloadProgress>(p => reportedProgress.Add(p));

        var httpRes = await engine.DownloadAsync(
            new[] { "https://mirror1.example.com/a.iso", "https://mirror2.example.com/a.iso" },
            httpDest,
            expectedSha256,
            expectedMd5: null,
            maxConnectionsPerServer: 8,
            progress: progress);

        Assert.True(httpRes.Success, httpRes.ErrorDetail);
        Assert.Contains(fakeRunner.Calls, c => c.Args.Contains("--out=\"image.iso\"") && c.Args.Contains("mirror1.example.com") && c.Args.Contains("mirror2.example.com"));
        Assert.Contains(reportedProgress, p => p.Percentage >= 49.9 && p.SpeedKbps > 1000);

        var magnetRes = await engine.DownloadAsync(
            new[] { "magnet:?xt=urn:btih:0123456789abcdef0123456789abcdef01234567" },
            magnetDir,
            expectedSha256: null,
            expectedMd5: null);

        Assert.True(magnetRes.Success, magnetRes.ErrorDetail);
        Assert.Contains(fakeRunner.Calls, c => c.Args.Contains("--seed-time=0") && !c.Args.Contains("--out="));

        // Missing aria2c degrades cleanly without throwing
        var missingEngine = new Aria2DownloadEngine(new FakeToolManager(false, null), fakeRunner, scope.Log);
        var missingRes = await missingEngine.DownloadAsync(new[] { "https://mirror1.example.com/a.iso" }, httpDest, null, null);
        Assert.False(missingRes.Success);
        Assert.Equal("Aria2cNotAvailable", missingRes.ErrorDetail);
    }

    [Fact]
    public async Task Aria2DownloadEngine_MagnetDestinationFolderWithDots_UsesDirWithoutOut()
    {
        using var scope = new TempTestScope(nameof(Aria2DownloadEngine_MagnetDestinationFolderWithDots_UsesDirWithoutOut));
        string magnetDir = scope.SubPath("dl", "release.v1.0");
        Assert.False(Directory.Exists(magnetDir));

        var fakeRunner = new FakeAria2ProcessRunner((_, _, _) =>
        {
            Directory.CreateDirectory(magnetDir);
            return new ProcessResult(0, "Download complete.", string.Empty);
        });

        var toolMgr = new FakeToolManager(isAvailable: true, resolvedPath: @"G:\JSYOS_New\tools\aria2c.exe");
        var engine = new Aria2DownloadEngine(toolMgr, fakeRunner, scope.Log);

        var res = await engine.DownloadAsync(
            new[] { "magnet:?xt=urn:btih:0123456789abcdef0123456789abcdef01234567" },
            magnetDir,
            expectedSha256: null,
            expectedMd5: null);

        Assert.True(res.Success, res.ErrorDetail);
        Assert.Single(fakeRunner.Calls);
        string expectedDir = Path.GetFullPath(magnetDir);
        Assert.Contains($"--dir=\"{expectedDir}\"", fakeRunner.Calls[0].Args, StringComparison.Ordinal);
        Assert.DoesNotContain("--out=", fakeRunner.Calls[0].Args, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("--seed-time=0", fakeRunner.Calls[0].Args, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Aria2DownloadEngine_DownloadWithHashesAsync_VerifiesExpectedSha1()
    {
        using var scope = new TempTestScope(nameof(Aria2DownloadEngine_DownloadWithHashesAsync_VerifiesExpectedSha1));
        byte[] payload = CreateDeterministicPayload(8 * 1024);
        string expectedSha1 = Sha1Hex(payload);

        string okDest = scope.SubPath("dl", "sha1_ok.esd");
        string badDest = scope.SubPath("dl", "sha1_bad.esd");

        var fakeRunner = new FakeAria2ProcessRunner((_, args, _) =>
        {
            if (args.Contains("sha1_ok.esd", StringComparison.OrdinalIgnoreCase))
            {
                Directory.CreateDirectory(Path.GetDirectoryName(okDest)!);
                File.WriteAllBytes(okDest, payload);
            }
            else if (args.Contains("sha1_bad.esd", StringComparison.OrdinalIgnoreCase))
            {
                Directory.CreateDirectory(Path.GetDirectoryName(badDest)!);
                File.WriteAllBytes(badDest, payload);
            }
            return new ProcessResult(0, "Download complete.", string.Empty);
        });

        var toolMgr = new FakeToolManager(isAvailable: true, resolvedPath: @"G:\JSYOS_New\tools\aria2c.exe");
        var engine = new Aria2DownloadEngine(toolMgr, fakeRunner, scope.Log);

        var okRes = await engine.DownloadWithHashesAsync(
            new[] { "https://mirror.example.com/ok.esd" },
            okDest,
            expectedSha256: null,
            expectedSha1: expectedSha1,
            expectedMd5: null);

        Assert.True(okRes.Success, okRes.ErrorDetail);
        Assert.True(File.Exists(okDest));

        var badRes = await engine.DownloadWithHashesAsync(
            new[] { "https://mirror.example.com/bad.esd" },
            badDest,
            expectedSha256: null,
            expectedSha1: new string('f', 40),
            expectedMd5: null);

        Assert.False(badRes.Success);
        Assert.Equal("Sha1Mismatch", badRes.ErrorDetail);
        Assert.False(File.Exists(badDest));
    }

    [Fact]
    public async Task MirrorSubscriptionService_RejectsInvalidEmptyCatalogEntries()
    {
        using var scope = new TempTestScope(nameof(MirrorSubscriptionService_RejectsInvalidEmptyCatalogEntries));

        string subsStorePath = scope.SubPath("config", "subscriptions.json");
        string emptyArrayPath = scope.SubPath("empty_array.json");
        string emptySubObjPath = scope.SubPath("empty_sub_obj.json");
        string mixedArrayPath = scope.SubPath("mixed_array.json");

        await File.WriteAllTextAsync(emptyArrayPath, "[{}]");
        await File.WriteAllTextAsync(emptySubObjPath, """{"Id":"bad-sub","Name":"Empty Items","Items":[{}]}""");
        await File.WriteAllTextAsync(mixedArrayPath, """[{},{"DirectDownloadUrl":"https://mirror.example.com/win11.iso"}]""");

        var subService = new MirrorSubscriptionService(subsStorePath, log: scope.Log);

        await Assert.ThrowsAsync<InvalidDataException>(() => subService.ImportFromFileAsync(emptyArrayPath));
        await Assert.ThrowsAsync<InvalidDataException>(() => subService.ImportFromFileAsync(emptySubObjPath));
        Assert.Empty(await subService.LoadSubscriptionsAsync());

        var mixedSub = await subService.ImportFromFileAsync(mixedArrayPath, "Mixed Feed");
        Assert.Single(mixedSub.Items);
        Assert.False(string.IsNullOrWhiteSpace(mixedSub.Items[0].Id));
        Assert.False(string.IsNullOrWhiteSpace(mixedSub.Items[0].Title));
        Assert.Equal("https://mirror.example.com/win11.iso", mixedSub.Items[0].DirectDownloadUrl);
    }

    [Fact]
    public async Task WinPeAcquisitionService_OpenSourceCatalog_AndLosslessWinReDerive()
    {
        using var scope = new TempTestScope(nameof(WinPeAcquisitionService_OpenSourceCatalog_AndLosslessWinReDerive));

        // 1. Open-source WinPE catalog from live catalog.json
        var catalogSvc = new CatalogService(log: scope.Log);
        var downloader = new ResumableDownloader(log: scope.Log);
        var fakeWinReDir = scope.SubPath("Recovery", "WindowsRE");
        Directory.CreateDirectory(fakeWinReDir);

        string srcWinRe = Path.Combine(fakeWinReDir, "Winre.wim");
        string srcSdi = Path.Combine(fakeWinReDir, "boot.sdi");
        byte[] wimBytes = Encoding.ASCII.GetBytes("MSWIM\0\0\0FAKE_WINRE_CONTENT");
        byte[] sdiBytes = Encoding.ASCII.GetBytes("$SDI0001FAKE_SDI");
        await File.WriteAllBytesAsync(srcWinRe, wimBytes);
        await File.WriteAllBytesAsync(srcSdi, sdiBytes);
        File.SetAttributes(srcWinRe, FileAttributes.ReadOnly | FileAttributes.System | FileAttributes.Hidden);
        File.SetAttributes(srcSdi, FileAttributes.ReadOnly | FileAttributes.System | FileAttributes.Hidden);

        string originalHash = TempTestScope.ComputeSha256Hex(srcWinRe);

        try
        {
            var fakeRunner = new FakeAria2ProcessRunner((_, args, _) =>
            {
                if (args.Contains("/info", StringComparison.OrdinalIgnoreCase))
                {
                    return new ProcessResult(0, $"Windows RE status: Enabled\r\nWindows RE location: {fakeWinReDir}\r\n", string.Empty);
                }
                return new ProcessResult(0, string.Empty, string.Empty);
            });

            var service = new WinPeAcquisitionService(catalogSvc, downloader, fakeRunner, scope.Log);
            var openCatalog = await service.GetOpenSourceWinPeCatalogAsync();
            Assert.NotEmpty(openCatalog);
            Assert.All(openCatalog, item => Assert.True(item.IsWinPe));
            Assert.Contains(openCatalog, item => !string.IsNullOrWhiteSpace(item.DirectDownloadUrl));

            // 2. Lossless WinRE derivation clears R/S/H only on copied files
            string workspacePe = scope.SubPath("workspace", "pe");
            var deriveRes = await service.DeriveFromLocalWinReAsync(workspacePe);
            Assert.True(deriveRes.Success, deriveRes.ErrorDetail);

            string copiedWim = Path.Combine(workspacePe, "Winre_jsyos.wim");
            string copiedSdi = Path.Combine(workspacePe, "boot.sdi");
            Assert.True(File.Exists(copiedWim));
            Assert.True(File.Exists(copiedSdi));
            Assert.Equal(originalHash, TempTestScope.ComputeSha256Hex(copiedWim));

            FileAttributes copiedAttrs = File.GetAttributes(copiedWim);
            Assert.Equal(0, (int)(copiedAttrs & (FileAttributes.ReadOnly | FileAttributes.System | FileAttributes.Hidden)));

            // Original Winre.wim attributes & content remain strictly untouched
            FileAttributes srcAttrs = File.GetAttributes(srcWinRe);
            Assert.True(srcAttrs.HasFlag(FileAttributes.ReadOnly));
            Assert.True(srcAttrs.HasFlag(FileAttributes.System));
            Assert.True(srcAttrs.HasFlag(FileAttributes.Hidden));
            Assert.Equal(originalHash, TempTestScope.ComputeSha256Hex(srcWinRe));
        }
        finally
        {
            // Cleanup restrictive attributes before TempTestScope deletes folder
            File.SetAttributes(srcWinRe, FileAttributes.Normal);
            File.SetAttributes(srcSdi, FileAttributes.Normal);
        }
    }

    private static async Task ServeRangeAsync(HttpListenerContext ctx, byte[] payload)
    {
        ctx.Response.Headers["Accept-Ranges"] = "bytes";
        if (ctx.Request.HttpMethod.Equals("HEAD", StringComparison.OrdinalIgnoreCase))
        {
            ctx.Response.StatusCode = 200;
            ctx.Response.ContentLength64 = payload.Length;
            ctx.Response.Close();
            return;
        }

        string? rangeHeader = ctx.Request.Headers["Range"];
        if (!string.IsNullOrWhiteSpace(rangeHeader) && rangeHeader.StartsWith("bytes=", StringComparison.OrdinalIgnoreCase))
        {
            string[] parts = rangeHeader["bytes=".Length..].Trim().Split('-');
            long start = long.Parse(parts[0]);
            long end = parts.Length > 1 && !string.IsNullOrWhiteSpace(parts[1])
                ? Math.Min(long.Parse(parts[1]), payload.Length - 1)
                : payload.Length - 1;

            if (start >= payload.Length || start > end)
            {
                ctx.Response.StatusCode = 416;
                ctx.Response.Headers["Content-Range"] = $"bytes */{payload.Length}";
                ctx.Response.Close();
                return;
            }

            int len = (int)(end - start + 1);
            ctx.Response.StatusCode = 206;
            ctx.Response.Headers["Content-Range"] = $"bytes {start}-{end}/{payload.Length}";
            ctx.Response.ContentLength64 = len;
            await ctx.Response.OutputStream.WriteAsync(payload.AsMemory((int)start, len));
            ctx.Response.Close();
            return;
        }

        ctx.Response.StatusCode = 200;
        ctx.Response.ContentLength64 = payload.Length;
        await ctx.Response.OutputStream.WriteAsync(payload);
        ctx.Response.Close();
    }

    private static byte[] CreateDeterministicPayload(int length)
    {
        byte[] data = new byte[length];
        for (int i = 0; i < data.Length; i++)
        {
            data[i] = (byte)((i * 29 + 13) & 0xFF);
        }
        return data;
    }

    private static string Sha256Hex(byte[] data) =>
        Convert.ToHexString(SHA256.HashData(data)).ToLowerInvariant();

    private static string Sha1Hex(byte[] data) =>
        Convert.ToHexString(SHA1.HashData(data)).ToLowerInvariant();

    private sealed class SyncProgress<T>(Action<T> handler) : IProgress<T>
    {
        public void Report(T value) => handler(value);
    }

    private sealed class FakeToolManager(bool isAvailable, string? resolvedPath) : IExternalToolManager
    {
        public Task<IReadOnlyList<ExternalToolStatus>> DetectAllAsync(CancellationToken ct = default) =>
            Task.FromResult<IReadOnlyList<ExternalToolStatus>>(new[] { CreateStatus() });

        public Task<ExternalToolStatus> DetectToolAsync(ExternalToolKind tool, CancellationToken ct = default) =>
            Task.FromResult(CreateStatus());

        public Task<OperationResult> InstallOrGuideToolAsync(ExternalToolKind tool, CancellationToken ct = default) =>
            Task.FromResult(new OperationResult(isAvailable, "Fake", Array.Empty<string>(), Array.Empty<string>()));

        private ExternalToolStatus CreateStatus() => new(
            ExternalToolKind.Aria2c,
            "aria2c.exe",
            isAvailable,
            resolvedPath,
            isAvailable ? "1.37.0" : null,
            "Test",
            "https://github.com/aria2/aria2/releases");
    }

    private sealed class FakeAria2ProcessRunner(Func<string, string, IProgress<string>?, ProcessResult> handler) : IProcessRunner
    {
        public List<(string FileName, string Args)> Calls { get; } = new();

        public Task<ProcessResult> RunAsync(
            string fileName,
            string arguments,
            string? workingDirectory = null,
            bool useOemCodePage = false,
            IProgress<string>? lineOutput = null,
            CancellationToken ct = default)
        {
            Calls.Add((fileName, arguments));
            return Task.FromResult(handler(fileName, arguments, lineOutput));
        }
    }

    private sealed class LocalTestHttpServer : IDisposable
    {
        private readonly HttpListener _listener = new();
        private readonly CancellationTokenSource _cts = new();

        public string BaseUrl { get; }

        public LocalTestHttpServer(Func<HttpListenerContext, Task> handler)
        {
            int port = GetFreePort();
            BaseUrl = $"http://127.0.0.1:{port}/";
            _listener.Prefixes.Add(BaseUrl);
            _listener.Start();

            _ = Task.Run(async () =>
            {
                while (!_cts.IsCancellationRequested)
                {
                    HttpListenerContext ctx;
                    try
                    {
                        ctx = await _listener.GetContextAsync().ConfigureAwait(false);
                    }
                    catch
                    {
                        break;
                    }

                    _ = Task.Run(async () =>
                    {
                        try { await handler(ctx).ConfigureAwait(false); }
                        catch { try { ctx.Response.Abort(); } catch { } }
                    });
                }
            });
        }

        private static int GetFreePort()
        {
            using var socket = new TcpListener(IPAddress.Loopback, 0);
            socket.Start();
            return ((IPEndPoint)socket.LocalEndpoint).Port;
        }

        public void Dispose()
        {
            _cts.Cancel();
            try { _listener.Stop(); } catch { }
            try { _listener.Close(); } catch { }
            _cts.Dispose();
        }
    }
}
