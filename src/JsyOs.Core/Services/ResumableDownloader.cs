using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text.Json;
using JsyOs.Core.Abstractions;
using JsyOs.Core.Models;
using Microsoft.Win32.SafeHandles;

namespace JsyOs.Core.Services;

public sealed class ResumableDownloader : IResumableDownloader
{
    private const long MultiRangeThresholdBytes = 256 * 1024;
    private const long MinChunkSizeBytes = 64 * 1024;
    private const long LargeFileChunkSizeBytes = 4 * 1024 * 1024;
    private const long LargeFileThresholdBytes = 32 * 1024 * 1024;
    private const int IoBufferSize = 81920;

    private static readonly HttpClient SharedHttpClient = CreateSharedHttpClient();

    private readonly HttpClient _httpClient;
    private readonly ILogService? _log;
    private readonly IMirrorSpeedProber _speedProber;

    public ResumableDownloader(
        HttpClient? httpClient = null,
        ILogService? log = null,
        IMirrorSpeedProber? speedProber = null)
    {
        _httpClient = httpClient ?? SharedHttpClient;
        _log = log;
        _speedProber = speedProber ?? new MirrorSpeedProber(_httpClient, _log);
    }

    public async Task<OperationResult> DownloadAsync(
        CatalogItem item,
        string destinationPath,
        int threads,
        int minWatchdogKbps,
        int watchdogSeconds,
        IProgress<DownloadProgress>? progress = null,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(item);
        if (string.IsNullOrWhiteSpace(destinationPath))
        {
            return new OperationResult(false, "Destination path cannot be empty.", Array.Empty<string>(), Array.Empty<string>(), "InvalidDestinationPath");
        }

        string fullDest = Path.GetFullPath(destinationPath);
        string? destDir = Path.GetDirectoryName(fullDest);
        if (!string.IsNullOrWhiteSpace(destDir))
        {
            Directory.CreateDirectory(destDir);
        }

        var candidateUrls = BuildCandidateUrls(item);
        if (candidateUrls.Count == 0)
        {
            string message = string.IsNullOrWhiteSpace(item.OfficialPortalUrl)
                ? $"No valid HTTP/HTTPS download URL configured for '{item.Title}'."
                : $"No direct download URL configured for '{item.Title}'. Please download from the official portal ({item.OfficialPortalUrl}) or provide a direct mirror URL.";
            _log?.Warn("Downloader", message);
            return new OperationResult(false, message, Array.Empty<string>(), Array.Empty<string>(), "MissingDirectDownloadUrl");
        }

        int clampedThreads = Math.Clamp(threads, 1, 16);
        string partPath = fullDest + ".part";
        string metaPath = fullDest + ".part.json";
        var executedCommands = new List<string>();
        var failureReasons = new List<string>();

        // Pre-download concurrent 2s range speed probing & multi-source chunk swarming when >= 2 mirrors and threads > 1.
        if (candidateUrls.Count >= 2 && clampedThreads > 1)
        {
            progress?.Report(new DownloadProgress(
                candidateUrls[0],
                0,
                item.ExpectedSizeBytes > 0 ? item.ExpectedSizeBytes : null,
                0,
                0,
                $"正在并发测速 {candidateUrls.Count} 个镜像节点 (2s)..."));

            IReadOnlyList<MirrorProbeResult> probeResults = await _speedProber
                .ProbeMirrorsAsync(candidateUrls, TimeSpan.FromSeconds(2), ct)
                .ConfigureAwait(false);

            var sortedUrls = probeResults
                .Select(p => p.Url)
                .Concat(candidateUrls)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();
            candidateUrls = sortedUrls;

            long? expectedLen = item.ExpectedSizeBytes > 0 ? item.ExpectedSizeBytes : null;
            var rangeMirrors = probeResults
                .Where(p => p.IsReachable && p.SupportsRanges)
                .ToList();

            long? swarmTotalBytes = expectedLen
                ?? rangeMirrors.FirstOrDefault(p => p.ContentLengthBytes is > 0)?.ContentLengthBytes;

            if (swarmTotalBytes.HasValue)
            {
                rangeMirrors = rangeMirrors
                    .Where(p => !p.ContentLengthBytes.HasValue || p.ContentLengthBytes.Value == swarmTotalBytes.Value)
                    .ToList();
            }

            if (rangeMirrors.Count >= 2 && swarmTotalBytes is >= MultiRangeThresholdBytes)
            {
                var swarmMirrors = rangeMirrors.Select(r => r.Url).ToList();
                executedCommands.Add($"SWARM GET [{string.Join(", ", swarmMirrors)}] -> {fullDest} (threads={clampedThreads})");
                _log?.Info("Downloader", $"Starting multi-source swarm across {swarmMirrors.Count} mirrors for '{fullDest}'.");

                OperationResult? swarmResult = await TryExecuteMultiSourceSwarmAsync(
                    item,
                    swarmMirrors,
                    fullDest,
                    partPath,
                    metaPath,
                    swarmTotalBytes.Value,
                    clampedThreads,
                    minWatchdogKbps,
                    watchdogSeconds,
                    executedCommands,
                    failureReasons,
                    progress,
                    ct).ConfigureAwait(false);

                if (swarmResult is not null)
                {
                    return swarmResult;
                }
            }
        }

        // Single-mirror (multi-range or single-stream) with ordered failover.
        for (int urlIndex = 0; urlIndex < candidateUrls.Count; urlIndex++)
        {
            ct.ThrowIfCancellationRequested();

            string url = candidateUrls[urlIndex];
            executedCommands.Add($"HTTP GET {url} -> {fullDest} (threads={clampedThreads})");
            _log?.Info("Downloader", $"Attempting mirror {urlIndex + 1}/{candidateUrls.Count}: '{url}' -> '{fullDest}'.");

            progress?.Report(new DownloadProgress(
                url, 0, item.ExpectedSizeBytes > 0 ? item.ExpectedSizeBytes : null, 0, 0,
                $"正在连接镜像 {urlIndex + 1}/{candidateUrls.Count}..."));

            using var attemptCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            var watchdogState = new WatchdogState();

            try
            {
                var probe = await ProbeAsync(url, attemptCts.Token).ConfigureAwait(false);
                long? totalBytes = probe.TotalBytes ?? (item.ExpectedSizeBytes > 0 ? item.ExpectedSizeBytes : null);
                bool canMultiRange = probe.SupportsRanges &&
                                     totalBytes is >= MultiRangeThresholdBytes &&
                                     clampedThreads > 1;

                Task watchdogTask = RunWatchdogAndProgressLoopAsync(
                    url,
                    totalBytes,
                    minWatchdogKbps,
                    watchdogSeconds,
                    watchdogState,
                    attemptCts,
                    progress,
                    ct);

                try
                {
                    if (canMultiRange && totalBytes.HasValue)
                    {
                        await DownloadMultiRangeAsync(
                            url, partPath, metaPath, totalBytes.Value, clampedThreads,
                            watchdogState, attemptCts.Token).ConfigureAwait(false);
                    }
                    else
                    {
                        await DownloadSingleStreamAsync(
                            url, partPath, metaPath, totalBytes, probe.SupportsRanges,
                            watchdogState, attemptCts.Token).ConfigureAwait(false);
                    }
                }
                finally
                {
                    watchdogState.MarkCompleted();
                    try { await watchdogTask.ConfigureAwait(false); } catch (OperationCanceledException) { }
                }

                // Verify downloaded .part file before committing.
                progress?.Report(new DownloadProgress(
                    url, new FileInfo(partPath).Length, totalBytes, 0, 99.9,
                    "正在校验文件完整性 (SHA-256 / SHA-1 / MD5)..."));

                var (verified, verifyError) = await VerifyFileAsync(partPath, item, ct).ConfigureAwait(false);
                if (!verified)
                {
                    _log?.Error("Downloader", $"Verification failed for '{url}': {verifyError}");
                    failureReasons.Add($"{url}: {verifyError}");
                    DeleteIfExists(partPath);
                    DeleteIfExists(metaPath);
                    continue;
                }

                File.Move(partPath, fullDest, overwrite: true);
                DeleteIfExists(metaPath);

                long finalSize = new FileInfo(fullDest).Length;
                progress?.Report(new DownloadProgress(url, finalSize, finalSize, 0, 100.0, "下载并校验完成"));
                _log?.Info("Downloader", $"Successfully downloaded '{fullDest}' ({finalSize} bytes) from '{url}'.");

                return new OperationResult(
                    true,
                    $"已从镜像完成下载并校验通过：{Path.GetFileName(fullDest)} ({finalSize:N0} bytes)",
                    executedCommands,
                    new[] { fullDest });
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                _log?.Warn("Downloader", $"Download cancelled by caller for '{fullDest}'.");
                throw;
            }
            catch (OperationCanceledException) when (watchdogState.Triggered)
            {
                string reason = $"Mirror '{url}' stalled (< {minWatchdogKbps} KB/s for {watchdogSeconds}s); failing over.";
                _log?.Warn("Downloader", reason);
                failureReasons.Add(reason);
                progress?.Report(new DownloadProgress(url, watchdogState.CompletedBytes, item.ExpectedSizeBytes > 0 ? item.ExpectedSizeBytes : null, 0, 0,
                    "当前镜像速度过低/停滞，正在切换下一镜像..."));
            }
            catch (Exception ex)
            {
                string reason = $"Mirror '{url}' failed: {ex.Message}";
                _log?.Warn("Downloader", reason);
                failureReasons.Add(reason);
            }
        }

        string combinedError = string.Join(" | ", failureReasons);
        return new OperationResult(
            false,
            $"所有下载镜像均失败 ({candidateUrls.Count} 个)。",
            executedCommands,
            File.Exists(partPath) ? new[] { partPath } : Array.Empty<string>(),
            combinedError);
    }

    private async Task<OperationResult?> TryExecuteMultiSourceSwarmAsync(
        CatalogItem item,
        IReadOnlyList<string> swarmMirrors,
        string fullDest,
        string partPath,
        string metaPath,
        long totalBytes,
        int threads,
        int minWatchdogKbps,
        int watchdogSeconds,
        List<string> executedCommands,
        List<string> failureReasons,
        IProgress<DownloadProgress>? progress,
        CancellationToken ct)
    {
        using var attemptCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var watchdogState = new WatchdogState();
        string primaryDisplayUrl = swarmMirrors[0];

        Task watchdogTask = RunWatchdogAndProgressLoopAsync(
            primaryDisplayUrl,
            totalBytes,
            minWatchdogKbps,
            watchdogSeconds,
            watchdogState,
            attemptCts,
            progress,
            ct);

        try
        {
            await DownloadMultiSourceSwarmAsync(
                swarmMirrors,
                partPath,
                metaPath,
                totalBytes,
                threads,
                minWatchdogKbps,
                watchdogSeconds,
                watchdogState,
                attemptCts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            watchdogState.MarkCompleted();
            try { await watchdogTask.ConfigureAwait(false); } catch (OperationCanceledException) { }
            throw;
        }
        catch (Exception ex)
        {
            watchdogState.MarkCompleted();
            try { await watchdogTask.ConfigureAwait(false); } catch (OperationCanceledException) { }
            DeleteIfExists(partPath);
            DeleteIfExists(metaPath);
            string reason = $"Multi-source swarm failed ({ex.Message}); falling back to sequential mirrors.";
            _log?.Warn("Downloader", reason);
            failureReasons.Add(reason);
            return null;
        }

        watchdogState.MarkCompleted();
        try { await watchdogTask.ConfigureAwait(false); } catch (OperationCanceledException) { }

        progress?.Report(new DownloadProgress(
            primaryDisplayUrl,
            new FileInfo(partPath).Length,
            totalBytes,
            0,
            99.9,
            "多源分片聚合完成，正在校验完整性 (SHA-256 / SHA-1 / MD5)..."));

        var (verified, verifyError) = await VerifyFileAsync(partPath, item, ct).ConfigureAwait(false);
        if (!verified)
        {
            _log?.Error("Downloader", $"Swarm verification failed: {verifyError}");
            failureReasons.Add($"Swarm: {verifyError}");
            DeleteIfExists(partPath);
            DeleteIfExists(metaPath);
            return null;
        }

        File.Move(partPath, fullDest, overwrite: true);
        DeleteIfExists(metaPath);

        long finalSize = new FileInfo(fullDest).Length;
        progress?.Report(new DownloadProgress(primaryDisplayUrl, finalSize, finalSize, 0, 100.0, "多源下载并校验完成"));
        _log?.Info("Downloader", $"Successfully swarmed '{fullDest}' ({finalSize} bytes) across {swarmMirrors.Count} mirrors.");

        return new OperationResult(
            true,
            $"已通过 {swarmMirrors.Count} 源并发分片聚合下载并校验通过：{Path.GetFileName(fullDest)} ({finalSize:N0} bytes)",
            executedCommands,
            new[] { fullDest });
    }

    private async Task DownloadMultiSourceSwarmAsync(
        IReadOnlyList<string> mirrors,
        string partPath,
        string metaPath,
        long totalBytes,
        int threads,
        int minWatchdogKbps,
        int watchdogSeconds,
        WatchdogState watchdogState,
        CancellationToken ct)
    {
        var state = await LoadOrInitializeMultiRangeStateAsync(partPath, metaPath, totalBytes, threads, mirrors.Count, ct).ConfigureAwait(false);
        long alreadyCompleted = state.Chunks.Sum(c => c.Completed);
        watchdogState.SetInitialBytes(alreadyCompleted);

        var metaLock = new SemaphoreSlim(1, 1);

        using SafeFileHandle fileHandle = File.OpenHandle(
            partPath,
            FileMode.OpenOrCreate,
            FileAccess.ReadWrite,
            FileShare.ReadWrite,
            FileOptions.Asynchronous);

        RandomAccess.SetLength(fileHandle, totalBytes);

        var pendingQueue = new ConcurrentQueue<ChunkProgress>(state.Chunks.Where(c => c.Completed < c.Length));
        if (pendingQueue.IsEmpty)
        {
            return;
        }

        var pool = new SwarmMirrorPool(mirrors);
        int workerCount = Math.Clamp(threads, 1, Math.Max(1, pendingQueue.Count));
        var workerExceptions = new ConcurrentQueue<Exception>();
        int consecutiveGlobalFailures = 0;

        async Task RunWorkerAsync(int workerId)
        {
            int nextHint = workerId;
            while (!ct.IsCancellationRequested && pendingQueue.TryDequeue(out ChunkProgress? chunk))
            {
                if (chunk.Completed >= chunk.Length)
                {
                    continue;
                }

                string? mirrorUrl = pool.SelectMirror(nextHint++);
                if (mirrorUrl is null)
                {
                    pendingQueue.Enqueue(chunk);
                    throw new IOException("All swarm mirrors became unavailable.");
                }

                try
                {
                    await DownloadSwarmChunkAsync(
                        mirrorUrl,
                        fileHandle,
                        chunk,
                        metaPath,
                        state,
                        metaLock,
                        watchdogState,
                        minWatchdogKbps,
                        watchdogSeconds,
                        pool.HealthyCount > 1,
                        ct).ConfigureAwait(false);

                    Interlocked.Exchange(ref consecutiveGlobalFailures, 0);
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    _log?.Warn("Downloader", $"Swarm worker {workerId} chunk [{chunk.Start}-{chunk.End}] stalled/failed on '{mirrorUrl}': {ex.Message}");
                    if (chunk.Completed < chunk.Length)
                    {
                        pendingQueue.Enqueue(chunk);
                    }

                    pool.ReportFailure(mirrorUrl);
                    int failures = Interlocked.Increment(ref consecutiveGlobalFailures);
                    if (pool.HealthyCount == 0 || failures > mirrors.Count * 3)
                    {
                        workerExceptions.Enqueue(ex);
                        throw;
                    }
                }
            }
        }

        var workers = Enumerable.Range(0, workerCount).Select(RunWorkerAsync).ToArray();
        await Task.WhenAll(workers).ConfigureAwait(false);

        if (!workerExceptions.IsEmpty && state.Chunks.Any(c => c.Completed < c.Length))
        {
            throw new AggregateException("Swarm failed to complete all byte ranges.", workerExceptions);
        }
    }

    private async Task DownloadSwarmChunkAsync(
        string url,
        SafeFileHandle fileHandle,
        ChunkProgress chunk,
        string metaPath,
        ResumeState state,
        SemaphoreSlim metaLock,
        WatchdogState watchdogState,
        int minWatchdogKbps,
        int watchdogSeconds,
        bool hasAlternativeMirrors,
        CancellationToken ct)
    {
        long rangeStart = chunk.Start + chunk.Completed;
        long rangeEnd = chunk.End;

        TimeSpan readInactivityTimeout = hasAlternativeMirrors
            ? TimeSpan.FromSeconds(watchdogSeconds > 0 ? Math.Clamp(watchdogSeconds, 1, 8) : 5)
            : TimeSpan.FromSeconds(30);

        using var response = await SendWithSafeRedirectsAsync(
            HttpMethod.Get,
            url,
            new RangeHeaderValue(rangeStart, rangeEnd),
            ct).ConfigureAwait(false);
        if (response.StatusCode != HttpStatusCode.PartialContent && rangeStart > 0)
        {
            throw new HttpRequestException($"Mirror '{url}' returned {(int)response.StatusCode} instead of 206 Partial Content for chunk [{rangeStart}-{rangeEnd}].");
        }
        response.EnsureSuccessStatusCode();

        await using var stream = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        byte[] buffer = new byte[IoBufferSize];
        long writeOffset = rangeStart;
        long unsavedBytes = 0;
        long chunkBytesThisAttempt = 0;
        var chunkSw = Stopwatch.StartNew();

        while (chunk.Completed < chunk.Length)
        {
            using var readCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            readCts.CancelAfter(readInactivityTimeout);

            int read;
            try
            {
                read = await stream.ReadAsync(buffer.AsMemory(0, buffer.Length), readCts.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                throw new TimeoutException($"Read stall on mirror '{url}' after {readInactivityTimeout.TotalSeconds:F1}s.");
            }

            if (read == 0)
            {
                break;
            }

            long remainingInChunk = (chunk.End - writeOffset) + 1;
            int toWrite = (int)Math.Min(read, remainingInChunk);
            if (toWrite <= 0)
            {
                break;
            }

            await RandomAccess.WriteAsync(fileHandle, buffer.AsMemory(0, toWrite), writeOffset, ct).ConfigureAwait(false);
            writeOffset += toWrite;
            chunk.Completed += toWrite;
            unsavedBytes += toWrite;
            chunkBytesThisAttempt += toWrite;
            watchdogState.AddBytes(toWrite);

            if (unsavedBytes >= 512 * 1024)
            {
                unsavedBytes = 0;
                await SaveResumeStateAsync(metaPath, state, metaLock, ct).ConfigureAwait(false);
            }

            // Per-mirror stall check so one slow/throttled mirror yields work to healthy mirrors.
            if (hasAlternativeMirrors && minWatchdogKbps > 0 && watchdogSeconds > 0 &&
                chunkSw.Elapsed >= TimeSpan.FromSeconds(Math.Clamp(watchdogSeconds, 1, 3)))
            {
                double chunkKbps = (chunkBytesThisAttempt / 1024.0) / Math.Max(chunkSw.Elapsed.TotalSeconds, 0.01);
                if (chunkKbps < minWatchdogKbps)
                {
                    await SaveResumeStateAsync(metaPath, state, metaLock, ct).ConfigureAwait(false);
                    throw new IOException($"Mirror '{url}' throttled at {chunkKbps:F1} KB/s (< {minWatchdogKbps} KB/s); work-stealing to faster mirror.");
                }
            }
        }

        await SaveResumeStateAsync(metaPath, state, metaLock, ct).ConfigureAwait(false);

        if (chunk.Completed < chunk.Length)
        {
            throw new IOException($"Incomplete swarm chunk [{chunk.Start}-{chunk.End}] on '{url}': got {chunk.Completed}/{chunk.Length} bytes.");
        }
    }

    private async Task<ProbeResult> ProbeAsync(string url, CancellationToken ct)
    {
        long? totalBytes = null;
        bool supportsRanges = false;

        try
        {
            using var headResp = await SendWithSafeRedirectsAsync(HttpMethod.Head, url, null, ct).ConfigureAwait(false);
            if (headResp.IsSuccessStatusCode)
            {
                totalBytes = headResp.Content.Headers.ContentLength;
                supportsRanges = headResp.Headers.AcceptRanges.Contains("bytes", StringComparer.OrdinalIgnoreCase);
            }
        }
        catch (HttpRequestException ex) when (ex.Message.Contains("redirect downgrade", StringComparison.OrdinalIgnoreCase))
        {
            throw;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _log?.Info("Downloader", $"HEAD probe failed for '{url}' ({ex.Message}); trying 1-byte Range probe.");
        }

        if (!supportsRanges || totalBytes is null)
        {
            try
            {
                using var rangeResp = await SendWithSafeRedirectsAsync(
                    HttpMethod.Get,
                    url,
                    new RangeHeaderValue(0, 0),
                    ct).ConfigureAwait(false);

                if (rangeResp.StatusCode == HttpStatusCode.PartialContent)
                {
                    supportsRanges = true;
                    if (rangeResp.Content.Headers.ContentRange?.Length is { } contentRangeTotal)
                    {
                        totalBytes = contentRangeTotal;
                    }
                }
                else if (rangeResp.IsSuccessStatusCode)
                {
                    totalBytes ??= rangeResp.Content.Headers.ContentLength;
                    supportsRanges = rangeResp.Headers.AcceptRanges.Contains("bytes", StringComparer.OrdinalIgnoreCase);
                }
            }
            catch (HttpRequestException ex) when (ex.Message.Contains("redirect downgrade", StringComparison.OrdinalIgnoreCase))
            {
                throw;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _log?.Info("Downloader", $"Range probe failed for '{url}': {ex.Message}");
            }
        }

        return new ProbeResult(totalBytes, supportsRanges);
    }

    private async Task DownloadMultiRangeAsync(
        string url,
        string partPath,
        string metaPath,
        long totalBytes,
        int threads,
        WatchdogState watchdogState,
        CancellationToken ct)
    {
        var state = await LoadOrInitializeMultiRangeStateAsync(partPath, metaPath, totalBytes, threads, 1, ct).ConfigureAwait(false);
        long alreadyCompleted = state.Chunks.Sum(c => c.Completed);
        watchdogState.SetInitialBytes(alreadyCompleted);

        var metaLock = new SemaphoreSlim(1, 1);

        using SafeFileHandle fileHandle = File.OpenHandle(
            partPath,
            FileMode.OpenOrCreate,
            FileAccess.ReadWrite,
            FileShare.ReadWrite,
            FileOptions.Asynchronous);

        RandomAccess.SetLength(fileHandle, totalBytes);

        var pendingChunks = state.Chunks.Where(c => c.Completed < c.Length).ToList();
        if (pendingChunks.Count == 0)
        {
            return;
        }

        await Parallel.ForEachAsync(
            pendingChunks,
            new ParallelOptions { MaxDegreeOfParallelism = threads, CancellationToken = ct },
            async (chunk, token) =>
            {
                long rangeStart = chunk.Start + chunk.Completed;
                long rangeEnd = chunk.End;

                using var response = await SendWithSafeRedirectsAsync(
                    HttpMethod.Get,
                    url,
                    new RangeHeaderValue(rangeStart, rangeEnd),
                    token).ConfigureAwait(false);
                if (response.StatusCode != HttpStatusCode.PartialContent && rangeStart > 0)
                {
                    throw new HttpRequestException($"Server returned {(int)response.StatusCode} instead of 206 Partial Content for chunk [{rangeStart}-{rangeEnd}].");
                }
                response.EnsureSuccessStatusCode();

                await using var stream = await response.Content.ReadAsStreamAsync(token).ConfigureAwait(false);
                byte[] buffer = new byte[IoBufferSize];
                long writeOffset = rangeStart;
                long unsavedBytes = 0;

                while (true)
                {
                    int read = await stream.ReadAsync(buffer.AsMemory(0, buffer.Length), token).ConfigureAwait(false);
                    if (read == 0)
                    {
                        break;
                    }

                    long remainingInChunk = (chunk.End - writeOffset) + 1;
                    int toWrite = (int)Math.Min(read, remainingInChunk);
                    if (toWrite <= 0)
                    {
                        break;
                    }

                    await RandomAccess.WriteAsync(fileHandle, buffer.AsMemory(0, toWrite), writeOffset, token).ConfigureAwait(false);
                    writeOffset += toWrite;
                    chunk.Completed += toWrite;
                    unsavedBytes += toWrite;
                    watchdogState.AddBytes(toWrite);

                    if (unsavedBytes >= 512 * 1024)
                    {
                        unsavedBytes = 0;
                        await SaveResumeStateAsync(metaPath, state, metaLock, token).ConfigureAwait(false);
                    }

                    if (chunk.Completed >= chunk.Length)
                    {
                        break;
                    }
                }

                await SaveResumeStateAsync(metaPath, state, metaLock, token).ConfigureAwait(false);

                if (chunk.Completed < chunk.Length)
                {
                    throw new IOException($"Incomplete chunk [{chunk.Start}-{chunk.End}]: got {chunk.Completed}/{chunk.Length} bytes.");
                }
            }).ConfigureAwait(false);
    }

    private async Task DownloadSingleStreamAsync(
        string url,
        string partPath,
        string metaPath,
        long? totalBytes,
        bool supportsRanges,
        WatchdogState watchdogState,
        CancellationToken ct)
    {
        // A leftover multi-range metadata file means partPath may be a sparse pre-allocated multi-range file, not a contiguous prefix.
        if (File.Exists(metaPath))
        {
            DeleteIfExists(metaPath);
            DeleteIfExists(partPath);
        }

        long existingBytes = File.Exists(partPath) ? new FileInfo(partPath).Length : 0;
        if (totalBytes.HasValue && existingBytes > totalBytes.Value)
        {
            existingBytes = 0;
            DeleteIfExists(partPath);
        }

        if (supportsRanges && totalBytes.HasValue && existingBytes == totalBytes.Value && existingBytes > 0)
        {
            watchdogState.SetInitialBytes(existingBytes);
            return;
        }

        bool requestedResume = supportsRanges && existingBytes > 0;
        RangeHeaderValue? range = requestedResume ? new RangeHeaderValue(existingBytes, null) : null;

        using var response = await SendWithSafeRedirectsAsync(HttpMethod.Get, url, range, ct).ConfigureAwait(false);

        if (requestedResume && response.StatusCode == HttpStatusCode.RequestedRangeNotSatisfiable &&
            totalBytes.HasValue && existingBytes >= totalBytes.Value)
        {
            watchdogState.SetInitialBytes(existingBytes);
            return;
        }

        response.EnsureSuccessStatusCode();

        bool appendMode = requestedResume && response.StatusCode == HttpStatusCode.PartialContent;
        long startOffset = appendMode ? existingBytes : 0;
        watchdogState.SetInitialBytes(startOffset);

        await using var stream = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        await using var fileStream = new FileStream(
            partPath,
            appendMode ? FileMode.OpenOrCreate : FileMode.Create,
            FileAccess.Write,
            FileShare.Read,
            IoBufferSize,
            useAsync: true);

        if (appendMode)
        {
            fileStream.Seek(startOffset, SeekOrigin.Begin);
        }

        byte[] buffer = new byte[IoBufferSize];
        while (true)
        {
            int read = await stream.ReadAsync(buffer.AsMemory(0, buffer.Length), ct).ConfigureAwait(false);
            if (read == 0)
            {
                break;
            }

            await fileStream.WriteAsync(buffer.AsMemory(0, read), ct).ConfigureAwait(false);
            watchdogState.AddBytes(read);
        }

        await fileStream.FlushAsync(ct).ConfigureAwait(false);
    }

    private static async Task<ResumeState> LoadOrInitializeMultiRangeStateAsync(
        string partPath,
        string metaPath,
        long totalBytes,
        int threads,
        int mirrorCount,
        CancellationToken ct)
    {
        if (File.Exists(partPath) && File.Exists(metaPath))
        {
            try
            {
                string json = await File.ReadAllTextAsync(metaPath, ct).ConfigureAwait(false);
                var existing = JsonSerializer.Deserialize<ResumeState>(json);
                if (IsValidResumeState(existing, partPath, totalBytes))
                {
                    return existing!;
                }
            }
            catch
            {
                // Corrupt metadata; recreate cleanly.
            }

            DeleteIfExists(partPath);
            DeleteIfExists(metaPath);
        }

        int maxChunksBySize = (int)Math.Max(1, totalBytes / MinChunkSizeBytes);
        int chunkCount;
        if (totalBytes >= LargeFileThresholdBytes)
        {
            long byFixedSize = (totalBytes + LargeFileChunkSizeBytes - 1) / LargeFileChunkSizeBytes;
            chunkCount = (int)Math.Clamp(byFixedSize, Math.Max(threads, mirrorCount * 2), Math.Min(512, maxChunksBySize));
        }
        else if (mirrorCount >= 2)
        {
            int desired = Math.Max(threads * 2, mirrorCount * 2);
            chunkCount = Math.Clamp(desired, 2, maxChunksBySize);
        }
        else
        {
            chunkCount = Math.Clamp(threads, 1, maxChunksBySize);
        }

        long baseChunkSize = totalBytes / chunkCount;
        var chunks = new List<ChunkProgress>(chunkCount);

        long offset = 0;
        for (int i = 0; i < chunkCount; i++)
        {
            long end = (i == chunkCount - 1) ? (totalBytes - 1) : (offset + baseChunkSize - 1);
            chunks.Add(new ChunkProgress { Start = offset, End = end, Completed = 0 });
            offset = end + 1;
        }

        var fresh = new ResumeState { TotalBytes = totalBytes, Chunks = chunks };
        string freshJson = JsonSerializer.Serialize(fresh);
        await File.WriteAllTextAsync(metaPath, freshJson, ct).ConfigureAwait(false);
        return fresh;
    }

    private static async Task SaveResumeStateAsync(string metaPath, ResumeState state, SemaphoreSlim metaLock, CancellationToken ct)
    {
        await metaLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            string json = JsonSerializer.Serialize(state);
            await File.WriteAllTextAsync(metaPath, json, ct).ConfigureAwait(false);
        }
        finally
        {
            metaLock.Release();
        }
    }

    private static async Task RunWatchdogAndProgressLoopAsync(
        string url,
        long? totalBytes,
        int minWatchdogKbps,
        int watchdogSeconds,
        WatchdogState watchdogState,
        CancellationTokenSource attemptCts,
        IProgress<DownloadProgress>? progress,
        CancellationToken callerCt)
    {
        var sw = Stopwatch.StartNew();
        TimeSpan lastSampleTime = TimeSpan.Zero;
        long lastAttemptBytes = 0;
        TimeSpan lowSpeedAccumulated = TimeSpan.Zero;

        using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(250));
        while (!watchdogState.IsCompleted && !callerCt.IsCancellationRequested && !attemptCts.IsCancellationRequested)
        {
            bool ticked;
            try
            {
                ticked = await timer.WaitForNextTickAsync(callerCt).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                break;
            }

            if (!ticked || watchdogState.IsCompleted)
            {
                break;
            }

            TimeSpan now = sw.Elapsed;
            TimeSpan dt = now - lastSampleTime;
            if (dt < TimeSpan.FromMilliseconds(200))
            {
                continue;
            }

            long currentAttemptBytes = watchdogState.AttemptBytes;
            long deltaBytes = currentAttemptBytes - lastAttemptBytes;
            double speedKbps = (deltaBytes / 1024.0) / Math.Max(dt.TotalSeconds, 0.001);

            if (minWatchdogKbps > 0 && watchdogSeconds > 0)
            {
                if (speedKbps < minWatchdogKbps)
                {
                    lowSpeedAccumulated += dt;
                    if (lowSpeedAccumulated >= TimeSpan.FromSeconds(watchdogSeconds))
                    {
                        watchdogState.Triggered = true;
                        attemptCts.Cancel();
                        break;
                    }
                }
                else
                {
                    lowSpeedAccumulated = TimeSpan.Zero;
                }
            }

            long received = watchdogState.CompletedBytes;
            double pct = totalBytes is > 0
                ? Math.Clamp((double)received * 100.0 / totalBytes.Value, 0.0, 99.9)
                : 0.0;

            progress?.Report(new DownloadProgress(
                url,
                received,
                totalBytes,
                Math.Round(speedKbps, 1),
                Math.Round(pct, 1),
                $"下载中 ({speedKbps:F1} KB/s)..."));

            lastSampleTime = now;
            lastAttemptBytes = currentAttemptBytes;
        }
    }

    private static async Task<(bool Success, string? Error)> VerifyFileAsync(string partPath, CatalogItem item, CancellationToken ct)
    {
        if (!File.Exists(partPath))
        {
            return (false, "Downloaded .part file is missing.");
        }

        long actualLength = new FileInfo(partPath).Length;
        if (item.ExpectedSizeBytes > 0 && actualLength != item.ExpectedSizeBytes)
        {
            return (false, $"File size mismatch: expected {item.ExpectedSizeBytes}, got {actualLength}.");
        }

        if (!string.IsNullOrWhiteSpace(item.ExpectedSha256))
        {
            string actualSha256 = await ComputeHashHexAsync(partPath, SHA256.Create, ct).ConfigureAwait(false);
            if (!string.Equals(actualSha256, item.ExpectedSha256.Trim(), StringComparison.OrdinalIgnoreCase))
            {
                return (false, $"SHA-256 mismatch: expected {item.ExpectedSha256}, got {actualSha256}.");
            }
        }

        if (!string.IsNullOrWhiteSpace(item.ExpectedSha1))
        {
            string actualSha1 = await ComputeHashHexAsync(partPath, SHA1.Create, ct).ConfigureAwait(false);
            if (!string.Equals(actualSha1, item.ExpectedSha1.Trim(), StringComparison.OrdinalIgnoreCase))
            {
                return (false, $"SHA-1 mismatch: expected {item.ExpectedSha1}, got {actualSha1}.");
            }
        }

        if (!string.IsNullOrWhiteSpace(item.ExpectedMd5))
        {
            string actualMd5 = await ComputeHashHexAsync(partPath, MD5.Create, ct).ConfigureAwait(false);
            if (!string.Equals(actualMd5, item.ExpectedMd5.Trim(), StringComparison.OrdinalIgnoreCase))
            {
                return (false, $"MD5 mismatch: expected {item.ExpectedMd5}, got {actualMd5}.");
            }
        }

        return (true, null);
    }

    private static async Task<string> ComputeHashHexAsync(string filePath, Func<HashAlgorithm> factory, CancellationToken ct)
    {
        using var hasher = factory();
        await using var stream = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.Read, IoBufferSize, useAsync: true);
        byte[] hash = await hasher.ComputeHashAsync(stream, ct).ConfigureAwait(false);
        return Convert.ToHexString(hash).ToLowerInvariant();
    }

    private static List<string> BuildCandidateUrls(CatalogItem item)
    {
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var urls = new List<string>();

        void AddIfValid(string? raw)
        {
            if (string.IsNullOrWhiteSpace(raw))
            {
                return;
            }

            string trimmed = raw.Trim();
            if (Uri.TryCreate(trimmed, UriKind.Absolute, out var uri) &&
                (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps) &&
                seen.Add(trimmed))
            {
                urls.Add(trimmed);
            }
        }

        AddIfValid(item.DirectDownloadUrl);
        if (item.MirrorUrls is not null)
        {
            foreach (string mirror in item.MirrorUrls)
            {
                AddIfValid(mirror);
            }
        }

        return urls;
    }

    private static void DeleteIfExists(string path)
    {
        if (File.Exists(path))
        {
            try { File.Delete(path); } catch { /* ignore */ }
        }
    }

    private static bool IsValidResumeState(ResumeState? state, string partPath, long totalBytes)
    {
        if (state is null || state.TotalBytes != totalBytes || totalBytes <= 0 || state.Chunks is null || state.Chunks.Count == 0)
        {
            return false;
        }

        long partFileLength;
        try
        {
            partFileLength = new FileInfo(partPath).Length;
        }
        catch
        {
            return false;
        }

        if (partFileLength > totalBytes)
        {
            return false;
        }

        var ordered = state.Chunks.OrderBy(c => c.Start).ToList();
        long expectedOffset = 0;

        foreach (ChunkProgress chunk in ordered)
        {
            if (chunk.Start != expectedOffset || chunk.End < chunk.Start || chunk.End >= totalBytes)
            {
                return false;
            }

            long length = chunk.Length;
            if (length <= 0 || chunk.Completed < 0 || chunk.Completed > length)
            {
                return false;
            }

            if (chunk.Completed > 0 && chunk.Start + chunk.Completed > partFileLength)
            {
                return false;
            }

            expectedOffset = chunk.End + 1;
        }

        return expectedOffset == totalBytes;
    }

    private async Task<HttpResponseMessage> SendWithSafeRedirectsAsync(
        HttpMethod method,
        string initialUrl,
        RangeHeaderValue? range,
        CancellationToken ct)
    {
        const int maxRedirects = 10;
        Uri currentUri = new(initialUrl, UriKind.Absolute);

        for (int hop = 0; hop <= maxRedirects; hop++)
        {
            using var request = new HttpRequestMessage(method, currentUri);
            if (range is not null && method != HttpMethod.Head)
            {
                request.Headers.Range = range;
            }

            HttpResponseMessage response = await _httpClient.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
            int code = (int)response.StatusCode;
            bool isRedirect = code is 301 or 302 or 303 or 307 or 308;

            if (!isRedirect)
            {
                return response;
            }

            Uri? location = response.Headers.Location;
            response.Dispose();

            if (location is null)
            {
                throw new HttpRequestException($"HTTP {code} redirect without Location header from '{currentUri}'.");
            }

            Uri nextUri = location.IsAbsoluteUri ? location : new Uri(currentUri, location);
            if (nextUri.Scheme != Uri.UriSchemeHttp && nextUri.Scheme != Uri.UriSchemeHttps)
            {
                throw new HttpRequestException($"Blocked redirect to unsupported URI scheme '{nextUri.Scheme}' from '{currentUri}'.");
            }

            if (currentUri.Scheme == Uri.UriSchemeHttps && nextUri.Scheme == Uri.UriSchemeHttp)
            {
                throw new HttpRequestException($"Blocked insecure HTTPS-to-HTTP redirect downgrade: '{currentUri}' -> '{nextUri}'.");
            }

            if (code == 303 && method != HttpMethod.Head)
            {
                method = HttpMethod.Get;
            }

            currentUri = nextUri;
        }

        throw new HttpRequestException($"Exceeded maximum redirects ({maxRedirects}) for '{initialUrl}'.");
    }

    private static HttpClient CreateSharedHttpClient()
    {
        var handler = new SocketsHttpHandler
        {
            AllowAutoRedirect = false,
            ConnectTimeout = TimeSpan.FromSeconds(15),
            PooledConnectionLifetime = TimeSpan.FromMinutes(5)
        };
        return new HttpClient(handler)
        {
            Timeout = Timeout.InfiniteTimeSpan
        };
    }

    private sealed record ProbeResult(long? TotalBytes, bool SupportsRanges);

    private sealed class SwarmMirrorPool
    {
        private readonly object _sync = new();
        private readonly List<string> _orderedMirrors;
        private readonly HashSet<string> _degradedMirrors = new(StringComparer.OrdinalIgnoreCase);

        public SwarmMirrorPool(IReadOnlyList<string> mirrors)
        {
            _orderedMirrors = mirrors.ToList();
        }

        public int HealthyCount
        {
            get
            {
                lock (_sync)
                {
                    return _orderedMirrors.Count(m => !_degradedMirrors.Contains(m));
                }
            }
        }

        public string? SelectMirror(int hint)
        {
            lock (_sync)
            {
                var healthy = _orderedMirrors.Where(m => !_degradedMirrors.Contains(m)).ToList();
                if (healthy.Count == 0)
                {
                    return null;
                }

                return healthy[Math.Abs(hint) % healthy.Count];
            }
        }

        public void ReportFailure(string mirrorUrl)
        {
            lock (_sync)
            {
                _degradedMirrors.Add(mirrorUrl);
            }
        }
    }

    private sealed class WatchdogState
    {
        private long _initialBytes;
        private long _attemptBytes;
        private int _completed;

        public bool Triggered { get; set; }
        public bool IsCompleted => Volatile.Read(ref _completed) == 1;
        public long AttemptBytes => Interlocked.Read(ref _attemptBytes);
        public long CompletedBytes => Volatile.Read(ref _initialBytes) + Interlocked.Read(ref _attemptBytes);

        public void SetInitialBytes(long initialBytes) => Volatile.Write(ref _initialBytes, initialBytes);
        public void AddBytes(long delta) => Interlocked.Add(ref _attemptBytes, delta);
        public void MarkCompleted() => Volatile.Write(ref _completed, 1);
    }

    private sealed class ResumeState
    {
        public long TotalBytes { get; set; }
        public List<ChunkProgress> Chunks { get; set; } = new();
    }

    private sealed class ChunkProgress
    {
        public long Start { get; set; }
        public long End { get; set; }
        public long Completed { get; set; }
        public long Length => (End - Start) + 1;
    }
}
