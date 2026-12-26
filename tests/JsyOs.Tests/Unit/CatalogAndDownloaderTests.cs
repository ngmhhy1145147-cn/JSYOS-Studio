using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using JsyOs.Core.Models;
using JsyOs.Core.Services;
using Xunit;

namespace JsyOs.Tests.Unit;

public sealed class CatalogAndDownloaderTests
{
    [Fact]
    public async Task LoadCatalogAsync_ReadsLocalCatalog_AndMergesRemoteOverride()
    {
        using var scope = new TempTestScope(nameof(LoadCatalogAsync_ReadsLocalCatalog_AndMergesRemoteOverride));

        // 1. Live config\catalog.json
        var liveCatalog = new CatalogService(log: scope.Log);
        var liveItems = await liveCatalog.LoadCatalogAsync();
        Assert.NotEmpty(liveItems);
        Assert.Contains(liveItems, i => i.Id == "win11-26h2-x64-zhcn");

        // 2. Remote override merge via HttpListener
        string localPath = scope.SubPath("local_catalog.json");
        var localEntries = new[]
        {
            new CatalogItem("item-a", "Local A", "WinPE", "x64", "1.0", 100, "", null, null, Array.Empty<string>(), null, true),
            new CatalogItem("item-b", "Local B", "WinPE", "x64", "1.0", 100, "", null, null, Array.Empty<string>(), null, true)
        };
        await File.WriteAllTextAsync(localPath, JsonSerializer.Serialize(localEntries));

        var remoteEntries = new[]
        {
            new CatalogItem("item-b", "Remote B Updated", "WinPE", "x64", "2.0", 200, "", null, "http://127.0.0.1/b.wim", Array.Empty<string>(), null, true),
            new CatalogItem("item-c", "Remote C New", "Windows 11", "x64", "26H2", 300, "", null, "http://127.0.0.1/c.iso", Array.Empty<string>(), null, false)
        };

        using var server = new LocalTestHttpServer(async ctx =>
        {
            byte[] bytes = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(remoteEntries));
            ctx.Response.StatusCode = 200;
            ctx.Response.ContentType = "application/json";
            ctx.Response.ContentLength64 = bytes.Length;
            await ctx.Response.OutputStream.WriteAsync(bytes);
            ctx.Response.Close();
        });

        var svc = new CatalogService(localPath, log: scope.Log);
        var merged = await svc.LoadCatalogAsync($"{server.BaseUrl}catalog.json");

        Assert.Equal(3, merged.Count);
        Assert.Equal("Local A", merged.Single(x => x.Id == "item-a").Title);
        Assert.Equal("Remote B Updated", merged.Single(x => x.Id == "item-b").Title);
        Assert.Equal("Remote C New", merged.Single(x => x.Id == "item-c").Title);
    }

    [Fact]
    public async Task ResumableDownloader_ResumesFromPartialPartFile_WithHttpRange()
    {
        using var scope = new TempTestScope(nameof(ResumableDownloader_ResumesFromPartialPartFile_WithHttpRange));
        byte[] payload = CreateDeterministicPayload(192 * 1024);
        string expectedSha256 = Sha256Hex(payload);

        var observedRangeHeaders = new List<string>();
        using var server = new LocalTestHttpServer(async ctx =>
        {
            await ServeRangePayloadAsync(ctx, payload, observedRangeHeaders);
        });

        string destPath = scope.SubPath("downloads", "resume_test.bin");
        Directory.CreateDirectory(Path.GetDirectoryName(destPath)!);

        // Pre-write first 64 KiB into .part file to force Range resume
        int preWritten = 64 * 1024;
        await File.WriteAllBytesAsync(destPath + ".part", payload[..preWritten]);

        var item = new CatalogItem(
            Id: "resume-1",
            Title: "Resume Test Payload",
            Category: "Test",
            Architecture: "x64",
            Version: "1.0",
            ExpectedSizeBytes: payload.Length,
            ExpectedSha256: expectedSha256,
            ExpectedMd5: null,
            DirectDownloadUrl: $"{server.BaseUrl}payload.bin",
            MirrorUrls: Array.Empty<string>(),
            OfficialPortalUrl: null,
            IsWinPe: false);

        var downloader = new ResumableDownloader(log: scope.Log);
        var result = await downloader.DownloadAsync(item, destPath, threads: 1, minWatchdogKbps: 10, watchdogSeconds: 10);

        Assert.True(result.Success, result.ErrorDetail);
        Assert.True(File.Exists(destPath));
        Assert.False(File.Exists(destPath + ".part"));
        Assert.Equal(expectedSha256, TempTestScope.ComputeSha256Hex(destPath));
        Assert.Contains(observedRangeHeaders, h => h.StartsWith($"bytes={preWritten}-", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task ResumableDownloader_MultiRange_DownloadsAndVerifiesSha256()
    {
        using var scope = new TempTestScope(nameof(ResumableDownloader_MultiRange_DownloadsAndVerifiesSha256));
        byte[] payload = CreateDeterministicPayload(512 * 1024);
        string expectedSha256 = Sha256Hex(payload);

        var observedRangeHeaders = new List<string>();
        using var server = new LocalTestHttpServer(async ctx =>
        {
            await ServeRangePayloadAsync(ctx, payload, observedRangeHeaders);
        });

        string destPath = scope.SubPath("downloads", "multi_test.bin");
        var item = new CatalogItem(
            Id: "multi-1",
            Title: "Multi-Range Payload",
            Category: "Test",
            Architecture: "x64",
            Version: "1.0",
            ExpectedSizeBytes: payload.Length,
            ExpectedSha256: expectedSha256,
            ExpectedMd5: null,
            DirectDownloadUrl: $"{server.BaseUrl}multi.bin",
            MirrorUrls: Array.Empty<string>(),
            OfficialPortalUrl: null,
            IsWinPe: false);

        var downloader = new ResumableDownloader(log: scope.Log);
        var result = await downloader.DownloadAsync(item, destPath, threads: 4, minWatchdogKbps: 10, watchdogSeconds: 10);

        Assert.True(result.Success, result.ErrorDetail);
        Assert.Equal(payload, await File.ReadAllBytesAsync(destPath));
        Assert.True(observedRangeHeaders.Count >= 4, $"Expected >= 4 range requests, got {observedRangeHeaders.Count}");
    }

    [Fact]
    public async Task ResumableDownloader_WatchdogFailsOverFromSlowMirrorToFastMirror()
    {
        using var scope = new TempTestScope(nameof(ResumableDownloader_WatchdogFailsOverFromSlowMirrorToFastMirror));
        byte[] payload = CreateDeterministicPayload(128 * 1024);
        string expectedSha256 = Sha256Hex(payload);

        int slowHits = 0;
        int fastHits = 0;

        using var server = new LocalTestHttpServer(async ctx =>
        {
            string path = ctx.Request.Url?.AbsolutePath ?? "/";
            if (path.Equals("/slow.bin", StringComparison.OrdinalIgnoreCase))
            {
                if (ctx.Request.HttpMethod.Equals("HEAD", StringComparison.OrdinalIgnoreCase))
                {
                    ctx.Response.StatusCode = 200;
                    ctx.Response.Headers["Accept-Ranges"] = "bytes";
                    ctx.Response.ContentLength64 = payload.Length;
                    ctx.Response.Close();
                    return;
                }

                Interlocked.Increment(ref slowHits);
                ctx.Response.StatusCode = 200;
                ctx.Response.Headers["Accept-Ranges"] = "bytes";
                ctx.Response.ContentLength64 = payload.Length;

                try
                {
                    // Dribble 16 bytes every 400ms (< 0.1 KB/s, far below 500 KB/s threshold)
                    for (int offset = 0; offset < payload.Length; offset += 16)
                    {
                        int count = Math.Min(16, payload.Length - offset);
                        await ctx.Response.OutputStream.WriteAsync(payload.AsMemory(offset, count));
                        await ctx.Response.OutputStream.FlushAsync();
                        await Task.Delay(400);
                    }
                }
                catch
                {
                    // Expected when watchdog cancels slow attempt
                }
                finally
                {
                    try { ctx.Response.Abort(); } catch { }
                }
                return;
            }

            if (path.Equals("/fast.bin", StringComparison.OrdinalIgnoreCase))
            {
                if (ctx.Request.HttpMethod.Equals("GET", StringComparison.OrdinalIgnoreCase))
                {
                    Interlocked.Increment(ref fastHits);
                }
                await ServeRangePayloadAsync(ctx, payload, null);
                return;
            }

            ctx.Response.StatusCode = 404;
            ctx.Response.Close();
        });

        string destPath = scope.SubPath("downloads", "failover_test.bin");
        var item = new CatalogItem(
            Id: "failover-1",
            Title: "Failover Payload",
            Category: "Test",
            Architecture: "x64",
            Version: "1.0",
            ExpectedSizeBytes: payload.Length,
            ExpectedSha256: expectedSha256,
            ExpectedMd5: null,
            DirectDownloadUrl: $"{server.BaseUrl}slow.bin",
            MirrorUrls: new[] { $"{server.BaseUrl}fast.bin" },
            OfficialPortalUrl: null,
            IsWinPe: false);

        var downloader = new ResumableDownloader(log: scope.Log);
        var result = await downloader.DownloadAsync(item, destPath, threads: 1, minWatchdogKbps: 500, watchdogSeconds: 1);

        Assert.True(result.Success, result.ErrorDetail);
        Assert.True(slowHits >= 1, "Slow mirror should have been attempted first.");
        Assert.True(fastHits >= 1, "Fast mirror should have been used after watchdog failover.");
        Assert.Equal(expectedSha256, TempTestScope.ComputeSha256Hex(destPath));
    }

    [Fact]
    public async Task ResumableDownloader_RejectsCorruptSha256()
    {
        using var scope = new TempTestScope(nameof(ResumableDownloader_RejectsCorruptSha256));
        byte[] payload = CreateDeterministicPayload(32 * 1024);

        using var server = new LocalTestHttpServer(async ctx =>
        {
            await ServeRangePayloadAsync(ctx, payload, null);
        });

        string destPath = scope.SubPath("downloads", "corrupt_test.bin");
        var item = new CatalogItem(
            Id: "corrupt-1",
            Title: "Corrupt Hash Test",
            Category: "Test",
            Architecture: "x64",
            Version: "1.0",
            ExpectedSizeBytes: payload.Length,
            ExpectedSha256: new string('0', 64),
            ExpectedMd5: null,
            DirectDownloadUrl: $"{server.BaseUrl}bad.bin",
            MirrorUrls: Array.Empty<string>(),
            OfficialPortalUrl: null,
            IsWinPe: false);

        var downloader = new ResumableDownloader(log: scope.Log);
        var result = await downloader.DownloadAsync(item, destPath, threads: 1, minWatchdogKbps: 0, watchdogSeconds: 0);

        Assert.False(result.Success);
        Assert.Contains("SHA-256 mismatch", result.ErrorDetail ?? string.Empty, StringComparison.OrdinalIgnoreCase);
        Assert.False(File.Exists(destPath));
    }

    private static async Task ServeRangePayloadAsync(HttpListenerContext ctx, byte[] payload, List<string>? observedRanges)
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
            if (observedRanges is not null)
            {
                lock (observedRanges) { observedRanges.Add(rangeHeader); }
            }

            string spec = rangeHeader["bytes=".Length..].Trim();
            string[] parts = spec.Split('-');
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

            int length = (int)(end - start + 1);
            ctx.Response.StatusCode = 206;
            ctx.Response.Headers["Content-Range"] = $"bytes {start}-{end}/{payload.Length}";
            ctx.Response.ContentLength64 = length;
            await ctx.Response.OutputStream.WriteAsync(payload.AsMemory((int)start, length));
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
            data[i] = (byte)((i * 31 + 7) & 0xFF);
        }
        return data;
    }

    private static string Sha256Hex(byte[] data) =>
        Convert.ToHexString(SHA256.HashData(data)).ToLowerInvariant();

    private sealed class LocalTestHttpServer : IDisposable
    {
        private readonly HttpListener _listener = new();
        private readonly CancellationTokenSource _cts = new();
        private readonly Task _loopTask;

        public string BaseUrl { get; }

        public LocalTestHttpServer(Func<HttpListenerContext, Task> handler)
        {
            int port = GetFreePort();
            BaseUrl = $"http://127.0.0.1:{port}/";
            _listener.Prefixes.Add(BaseUrl);
            _listener.Start();

            _loopTask = Task.Run(async () =>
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
