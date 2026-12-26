using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using JsyOs.Core.Abstractions;
using JsyOs.Core.Models;

namespace JsyOs.Core.Services;

public sealed class MirrorSpeedProber : IMirrorSpeedProber
{
    private const long SampleRangeEnd = 524_287; // 512 KiB (0..524287)
    private const int ReadBufferSize = 32_768;

    private static readonly HttpClient SharedHttpClient = CreateSharedHttpClient();

    private readonly HttpClient _httpClient;
    private readonly ILogService? _log;

    public MirrorSpeedProber(HttpClient? httpClient = null, ILogService? log = null)
    {
        _httpClient = httpClient ?? SharedHttpClient;
        _log = log;
    }

    public MirrorSpeedProber(HttpMessageHandler handler, ILogService? log = null)
        : this(new HttpClient(handler ?? throw new ArgumentNullException(nameof(handler))), log)
    {
    }

    public async Task<IReadOnlyList<MirrorProbeResult>> ProbeMirrorsAsync(
        IReadOnlyList<string> mirrorUrls,
        TimeSpan? perMirrorBudget = null,
        CancellationToken ct = default)
    {
        if (mirrorUrls is null || mirrorUrls.Count == 0)
        {
            return Array.Empty<MirrorProbeResult>();
        }

        TimeSpan budget = perMirrorBudget is { TotalMilliseconds: > 0 } b
            ? b
            : TimeSpan.FromSeconds(2);

        var uniqueUrls = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (string raw in mirrorUrls)
        {
            if (string.IsNullOrWhiteSpace(raw))
            {
                continue;
            }

            string trimmed = raw.Trim();
            if (Uri.TryCreate(trimmed, UriKind.Absolute, out var uri) &&
                (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps) &&
                seen.Add(trimmed))
            {
                uniqueUrls.Add(trimmed);
            }
        }

        if (uniqueUrls.Count == 0)
        {
            return Array.Empty<MirrorProbeResult>();
        }

        MirrorProbeResult[] results = await Task.WhenAll(
            uniqueUrls.Select(url => ProbeSingleMirrorAsync(url, budget, ct))).ConfigureAwait(false);

        return results
            .OrderByDescending(r => r.IsReachable)
            .ThenByDescending(r => r.SupportsRanges)
            .ThenByDescending(r => r.SpeedKbps)
            .ThenBy(r => r.LatencyMs)
            .ToList();
    }

    private async Task<MirrorProbeResult> ProbeSingleMirrorAsync(string url, TimeSpan budget, CancellationToken ct)
    {
        string label = Uri.TryCreate(url, UriKind.Absolute, out var parsed) ? parsed.Host : url;
        using var budgetCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        budgetCts.CancelAfter(budget);

        var sw = Stopwatch.StartNew();
        long bytesRead = 0;
        double latencyMs = 0;
        bool supportsRanges = false;
        long? contentLength = null;

        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, url);
            request.Headers.Range = new RangeHeaderValue(0, SampleRangeEnd);

            using var response = await _httpClient.SendAsync(
                request,
                HttpCompletionOption.ResponseHeadersRead,
                budgetCts.Token).ConfigureAwait(false);

            latencyMs = Math.Round(sw.Elapsed.TotalMilliseconds, 2);

            if (!response.IsSuccessStatusCode)
            {
                return new MirrorProbeResult(
                    Url: url,
                    Label: label,
                    IsReachable: false,
                    SupportsRanges: false,
                    ContentLengthBytes: null,
                    LatencyMs: latencyMs,
                    SpeedKbps: 0,
                    FailureReason: $"HTTP {(int)response.StatusCode} ({response.ReasonPhrase})");
            }

            supportsRanges = response.StatusCode == HttpStatusCode.PartialContent ||
                             response.Headers.AcceptRanges.Contains("bytes", StringComparer.OrdinalIgnoreCase);

            if (response.StatusCode == HttpStatusCode.PartialContent)
            {
                contentLength = response.Content.Headers.ContentRange?.Length;
            }
            else
            {
                contentLength = response.Content.Headers.ContentLength;
            }

            await using var stream = await response.Content.ReadAsStreamAsync(budgetCts.Token).ConfigureAwait(false);
            byte[] buffer = new byte[ReadBufferSize];
            long targetBytes = SampleRangeEnd + 1;

            while (bytesRead < targetBytes)
            {
                int toRead = (int)Math.Min(buffer.Length, targetBytes - bytesRead);
                int read;
                try
                {
                    read = await stream.ReadAsync(buffer.AsMemory(0, toRead), budgetCts.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (!ct.IsCancellationRequested && bytesRead > 0)
                {
                    // Budget elapsed after receiving partial sample; keep measured throughput.
                    break;
                }

                if (read == 0)
                {
                    break;
                }

                bytesRead += read;
            }

            double elapsedSec = Math.Max(sw.Elapsed.TotalSeconds, 0.005);
            double speedKbps = Math.Round((bytesRead / 1024.0) / elapsedSec, 1);

            return new MirrorProbeResult(
                Url: url,
                Label: label,
                IsReachable: true,
                SupportsRanges: supportsRanges,
                ContentLengthBytes: contentLength,
                LatencyMs: latencyMs,
                SpeedKbps: speedKbps);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (OperationCanceledException)
        {
            double elapsedMs = Math.Round(sw.Elapsed.TotalMilliseconds, 2);
            if (bytesRead > 0)
            {
                double elapsedSec = Math.Max(sw.Elapsed.TotalSeconds, 0.005);
                return new MirrorProbeResult(
                    Url: url,
                    Label: label,
                    IsReachable: true,
                    SupportsRanges: supportsRanges,
                    ContentLengthBytes: contentLength,
                    LatencyMs: latencyMs > 0 ? latencyMs : elapsedMs,
                    SpeedKbps: Math.Round((bytesRead / 1024.0) / elapsedSec, 1));
            }

            return new MirrorProbeResult(
                Url: url,
                Label: label,
                IsReachable: false,
                SupportsRanges: false,
                ContentLengthBytes: null,
                LatencyMs: elapsedMs,
                SpeedKbps: 0,
                FailureReason: $"Probe timed out after {budget.TotalSeconds:F1}s");
        }
        catch (Exception ex)
        {
            _log?.Info("MirrorProber", $"Mirror probe failed for '{url}': {ex.Message}");
            return new MirrorProbeResult(
                Url: url,
                Label: label,
                IsReachable: false,
                SupportsRanges: false,
                ContentLengthBytes: null,
                LatencyMs: Math.Round(sw.Elapsed.TotalMilliseconds, 2),
                SpeedKbps: 0,
                FailureReason: ex.Message);
        }
    }

    private static HttpClient CreateSharedHttpClient()
    {
        var handler = new SocketsHttpHandler
        {
            AllowAutoRedirect = true,
            MaxAutomaticRedirections = 5,
            ConnectTimeout = TimeSpan.FromSeconds(2),
            PooledConnectionLifetime = TimeSpan.FromMinutes(2)
        };
        return new HttpClient(handler)
        {
            Timeout = TimeSpan.FromSeconds(10)
        };
    }
}
