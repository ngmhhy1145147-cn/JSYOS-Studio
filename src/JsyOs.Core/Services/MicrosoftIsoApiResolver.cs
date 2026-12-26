using System.Collections.Concurrent;
using System.Net;
using System.Text.Json;
using System.Text.RegularExpressions;
using JsyOs.Core.Abstractions;
using JsyOs.Core.Models;

namespace JsyOs.Core.Services;

public sealed class MicrosoftIsoApiResolver : IMicrosoftIsoApiResolver
{
    private const string DefaultLandingBaseUrl = "https://www.microsoft.com/en-us/software-download";
    private const string DefaultControlsEndpoint = "https://www.microsoft.com/en-us/api/controls/contentinclude/html";
    private const string SkuPageId = "a8f8f489-4c7f-463a-9ca6-5cff94d8d041";
    private const string DownloadLinksPageId = "6e2a1789-ef16-4f27-a296-74ef7ef5d96b";

    private static readonly Regex ProductEditionSelectRegex = new(
        @"<select[^>]*id=(?<q>[""'])product-edition\k<q>[^>]*>(.*?)</select>",
        RegexOptions.IgnoreCase | RegexOptions.Singleline | RegexOptions.Compiled);

    private static readonly Regex OptionRegex = new(
        @"<option\s+[^>]*value=(?<q>[""'])(?<val>.*?)\k<q>[^>]*>(?<text>.*?)</option>",
        RegexOptions.IgnoreCase | RegexOptions.Singleline | RegexOptions.Compiled);

    private static readonly Regex IsoAnchorRegex = new(
        @"<a\s+[^>]*href=(?<q>[""'])(?<href>https?://[^""']+\.iso[^""']*)\k<q>[^>]*>(?<text>.*?)</a>",
        RegexOptions.IgnoreCase | RegexOptions.Singleline | RegexOptions.Compiled);

    private static readonly Regex Sha256Regex = new(
        @"\b([A-Fa-f0-9]{64})\b",
        RegexOptions.Compiled);

    private static readonly Regex TableRowRegex = new(
        @"<tr[^>]*>(.*?)</tr>",
        RegexOptions.IgnoreCase | RegexOptions.Singleline | RegexOptions.Compiled);

    private static readonly Regex TableCellRegex = new(
        @"<t[dh][^>]*>(.*?)</t[dh]>",
        RegexOptions.IgnoreCase | RegexOptions.Singleline | RegexOptions.Compiled);

    private static readonly HttpClient SharedHttpClient = CreateSharedHttpClient();

    private readonly HttpClient _httpClient;
    private readonly ILogService? _log;
    private readonly ConcurrentDictionary<string, string> _skuOsFamilyCache = new(StringComparer.OrdinalIgnoreCase);

    public MicrosoftIsoApiResolver(HttpClient? httpClient = null, ILogService? log = null)
    {
        _httpClient = httpClient ?? SharedHttpClient;
        _log = log;
    }

    public MicrosoftIsoApiResolver(HttpMessageHandler handler, ILogService? log = null)
        : this(new HttpClient(handler ?? throw new ArgumentNullException(nameof(handler))), log)
    {
    }

    public async Task<IReadOnlyList<ResolvedDownloadCandidate>> QueryAvailableEditionsAsync(
        string osFamily,
        string language = "Chinese (Simplified)",
        CancellationToken ct = default)
    {
        string slug = NormalizeOsSlug(osFamily);
        string landingUrl = $"{DefaultLandingBaseUrl}/{slug}";
        var results = new List<ResolvedDownloadCandidate>();

        try
        {
            string? landingHtml = await FetchHtmlSafeAsync(landingUrl, landingUrl, ct).ConfigureAwait(false);
            if (string.IsNullOrWhiteSpace(landingHtml))
            {
                return results;
            }

            var editions = ParseEditionOptions(landingHtml);
            if (editions.Count == 0)
            {
                _log?.Warn("MsIsoApi", $"No product-edition options found on '{landingUrl}' (possible page layout change or WAF block).");
                return results;
            }

            string sessionId = Guid.NewGuid().ToString("D");

            foreach (var (editionId, editionTitle) in editions)
            {
                ct.ThrowIfCancellationRequested();

                string skuUrl = $"{DefaultControlsEndpoint}?pageId={SkuPageId}&host=www.microsoft.com&segments=software-download,{Uri.EscapeDataString(slug)}&query=&action=getskuinformationbyproductedition&sessionId={Uri.EscapeDataString(sessionId)}&productEditionId={Uri.EscapeDataString(editionId)}&sdVersion=2";
                string? skuHtml = await FetchHtmlSafeAsync(skuUrl, landingUrl, ct).ConfigureAwait(false);
                if (string.IsNullOrWhiteSpace(skuHtml))
                {
                    continue;
                }

                var skus = ParseSkuOptions(skuHtml);
                if (skus.Count == 0)
                {
                    continue;
                }

                var matched = string.IsNullOrWhiteSpace(language)
                    ? skus
                    : skus.Where(s => s.Language.Contains(language, StringComparison.OrdinalIgnoreCase) ||
                                      s.DisplayText.Contains(language, StringComparison.OrdinalIgnoreCase)).ToList();

                if (matched.Count == 0)
                {
                    matched = skus;
                }

                foreach (var sku in matched)
                {
                    _skuOsFamilyCache[sku.SkuId.Trim()] = slug;
                    string versionLabel = slug.Contains("10", StringComparison.OrdinalIgnoreCase) ? "Windows 10" : "Windows 11";
                    results.Add(new ResolvedDownloadCandidate(
                        Id: $"{editionId}:{sku.SkuId}",
                        Title: $"{editionTitle} - {sku.DisplayText}",
                        Edition: editionTitle,
                        Architecture: InferArchitecture(editionTitle + " " + sku.DisplayText),
                        Language: string.IsNullOrWhiteSpace(sku.Language) ? language : sku.Language,
                        Version: versionLabel,
                        SourceKind: DownloadSourceKind.MicrosoftIsoApi,
                        ExpectedSizeBytes: 0,
                        ExpectedSha256: null,
                        ExpectedSha1: null,
                        ExpectedMd5: null,
                        MirrorUrls: Array.Empty<string>(),
                        ProbedMirrors: Array.Empty<MirrorProbeResult>()));
                }
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _log?.Warn("MsIsoApi", $"QueryAvailableEditionsAsync degraded gracefully: {ex.Message}");
        }

        return results;
    }

    public async Task<ResolvedDownloadCandidate?> ResolveDirectLinkAsync(
        string productEditionId,
        string skuId,
        string language = "Chinese (Simplified)",
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(skuId))
        {
            return null;
        }

        string sessionId = Guid.NewGuid().ToString("D");
        string cleanSkuId = skuId.Trim();
        string cleanLang = string.IsNullOrWhiteSpace(language) ? "Chinese (Simplified)" : language.Trim();
        string cleanEditionId = string.IsNullOrWhiteSpace(productEditionId) ? "0" : productEditionId.Trim();
        string osSlug = _skuOsFamilyCache.TryGetValue(cleanSkuId, out string? cachedOsFamily)
            ? NormalizeOsSlug(cachedOsFamily)
            : "windows11";

        string url = $"{DefaultControlsEndpoint}?pageId={DownloadLinksPageId}&host=www.microsoft.com&segments=software-download,{Uri.EscapeDataString(osSlug)}&query=&action=GetProductDownloadLinksBySku&sessionId={Uri.EscapeDataString(sessionId)}&skuId={Uri.EscapeDataString(cleanSkuId)}&language={Uri.EscapeDataString(cleanLang)}&sdVersion=2";
        string referer = $"{DefaultLandingBaseUrl}/{osSlug}";

        try
        {
            string? html = await FetchHtmlSafeAsync(url, referer, ct).ConfigureAwait(false);
            if (string.IsNullOrWhiteSpace(html))
            {
                return null;
            }

            var parsedLinks = ParseDownloadLinksHtml(html);
            if (parsedLinks.Count == 0)
            {
                _log?.Warn("MsIsoApi", $"No ISO download links returned for SKU '{cleanSkuId}' ({cleanLang}).");
                return null;
            }

            // Prefer 64-bit link as primary while retaining all returned links as mirrors or candidates.
            var primary = parsedLinks.FirstOrDefault(l => l.Architecture.Equals("x64", StringComparison.OrdinalIgnoreCase));
            if (string.IsNullOrEmpty(primary.Url))
            {
                primary = parsedLinks[0];
            }

            var allUrls = parsedLinks
                .Where(l => l.Architecture.Equals(primary.Architecture, StringComparison.OrdinalIgnoreCase))
                .Select(l => l.Url)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();

            return new ResolvedDownloadCandidate(
                Id: $"{cleanEditionId}:{cleanSkuId}",
                Title: string.IsNullOrWhiteSpace(primary.Label) ? $"Windows ISO ({primary.Architecture} / {cleanLang})" : primary.Label,
                Edition: cleanEditionId,
                Architecture: primary.Architecture,
                Language: cleanLang,
                Version: "Official ISO",
                SourceKind: DownloadSourceKind.MicrosoftIsoApi,
                ExpectedSizeBytes: 0,
                ExpectedSha256: primary.Sha256,
                ExpectedSha1: null,
                ExpectedMd5: null,
                MirrorUrls: allUrls,
                ProbedMirrors: Array.Empty<MirrorProbeResult>());
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _log?.Warn("MsIsoApi", $"ResolveDirectLinkAsync degraded gracefully for SKU '{cleanSkuId}': {ex.Message}");
            return null;
        }
    }

    internal static IReadOnlyList<(string EditionId, string Title)> ParseEditionOptions(string html)
    {
        var list = new List<(string EditionId, string Title)>();
        Match selectMatch = ProductEditionSelectRegex.Match(html);
        string searchScope = selectMatch.Success ? selectMatch.Groups[1].Value : html;

        foreach (Match m in OptionRegex.Matches(searchScope))
        {
            string val = WebUtility.HtmlDecode(m.Groups["val"].Value).Trim();
            string text = StripTags(WebUtility.HtmlDecode(m.Groups["text"].Value)).Trim();
            if (string.IsNullOrWhiteSpace(val) || !val.All(char.IsDigit))
            {
                continue;
            }

            list.Add((val, string.IsNullOrWhiteSpace(text) ? $"Edition {val}" : text));
        }

        return list;
    }

    internal static IReadOnlyList<(string SkuId, string Language, string DisplayText)> ParseSkuOptions(string html)
    {
        var list = new List<(string SkuId, string Language, string DisplayText)>();

        foreach (Match m in OptionRegex.Matches(html))
        {
            string rawVal = WebUtility.HtmlDecode(m.Groups["val"].Value).Trim();
            string text = StripTags(WebUtility.HtmlDecode(m.Groups["text"].Value)).Trim();

            if (string.IsNullOrWhiteSpace(rawVal))
            {
                continue;
            }

            if (rawVal.StartsWith('{') && rawVal.EndsWith('}'))
            {
                try
                {
                    using var doc = JsonDocument.Parse(rawVal);
                    string? id = doc.RootElement.TryGetProperty("id", out var idProp) ? idProp.GetString() : null;
                    string? lang = doc.RootElement.TryGetProperty("language", out var langProp) ? langProp.GetString() : null;
                    if (!string.IsNullOrWhiteSpace(id))
                    {
                        list.Add((id.Trim(), (lang ?? text).Trim(), string.IsNullOrWhiteSpace(text) ? (lang ?? id).Trim() : text));
                    }
                    continue;
                }
                catch
                {
                    // Fall through to plain value parsing.
                }
            }

            if (rawVal.All(char.IsDigit))
            {
                list.Add((rawVal, text, string.IsNullOrWhiteSpace(text) ? rawVal : text));
            }
        }

        return list;
    }

    internal static IReadOnlyList<(string Url, string Label, string Architecture, string? Sha256)> ParseDownloadLinksHtml(string html)
    {
        var shaByArch = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var shaQueue = new List<string>();

        foreach (Match rowMatch in TableRowRegex.Matches(html))
        {
            string rowHtml = rowMatch.Groups[1].Value;
            string rowText = StripTags(WebUtility.HtmlDecode(rowHtml));
            Match shaMatch = Sha256Regex.Match(rowText);
            if (!shaMatch.Success)
            {
                continue;
            }

            string sha = shaMatch.Groups[1].Value.ToLowerInvariant();
            shaQueue.Add(sha);

            var cells = TableCellRegex.Matches(rowHtml)
                .Select(c => StripTags(WebUtility.HtmlDecode(c.Groups[1].Value)))
                .ToList();
            string rowJoined = string.Join(" ", cells);
            string rowArch = InferArchitecture(rowJoined);
            if (!shaByArch.ContainsKey(rowArch))
            {
                shaByArch[rowArch] = sha;
            }
        }

        if (shaQueue.Count == 0)
        {
            foreach (Match m in Sha256Regex.Matches(StripTags(WebUtility.HtmlDecode(html))))
            {
                shaQueue.Add(m.Groups[1].Value.ToLowerInvariant());
            }
        }

        var links = new List<(string Url, string Label, string Architecture, string? Sha256)>();
        var seenUrls = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (Match linkMatch in IsoAnchorRegex.Matches(html))
        {
            string url = WebUtility.HtmlDecode(linkMatch.Groups["href"].Value).Trim();
            string label = StripTags(WebUtility.HtmlDecode(linkMatch.Groups["text"].Value)).Trim();
            if (!seenUrls.Add(url))
            {
                continue;
            }

            string arch = InferArchitecture($"{label} {url}");
            string? sha = shaByArch.TryGetValue(arch, out string? archSha)
                ? archSha
                : (shaQueue.Count == 1 ? shaQueue[0] : null);

            links.Add((url, label, arch, sha));
        }

        return links;
    }

    private async Task<string?> FetchHtmlSafeAsync(string url, string referer, CancellationToken ct)
    {
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(TimeSpan.FromSeconds(20));

        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        request.Headers.TryAddWithoutValidation("User-Agent", "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/131.0.0.0 Safari/537.36");
        request.Headers.TryAddWithoutValidation("Accept", "text/html,application/xhtml+xml,application/xml;q=0.9,*/*;q=0.8");
        request.Headers.TryAddWithoutValidation("Referer", referer);

        using var response = await _httpClient.SendAsync(request, timeoutCts.Token).ConfigureAwait(false);
        if (response.StatusCode == HttpStatusCode.Forbidden || response.StatusCode == HttpStatusCode.TooManyRequests)
        {
            _log?.Warn("MsIsoApi", $"Microsoft API endpoint '{url}' blocked request with HTTP {(int)response.StatusCode} (WAF/rate limit).");
            return null;
        }

        if (!response.IsSuccessStatusCode)
        {
            _log?.Warn("MsIsoApi", $"Microsoft API endpoint '{url}' returned HTTP {(int)response.StatusCode}.");
            return null;
        }

        string html = await response.Content.ReadAsStringAsync(timeoutCts.Token).ConfigureAwait(false);
        if (IsMicrosoftWafOrErrorPage(html))
        {
            _log?.Warn("MsIsoApi", $"Microsoft API returned an error/WAF notice for '{url}'.");
            return null;
        }

        return html;
    }

    private static bool IsMicrosoftWafOrErrorPage(string html)
    {
        return html.Contains("We are unable to complete your request", StringComparison.OrdinalIgnoreCase) ||
               html.Contains("715-123130", StringComparison.OrdinalIgnoreCase) ||
               html.Contains("Access Denied", StringComparison.OrdinalIgnoreCase);
    }

    private static string NormalizeOsSlug(string osFamily)
    {
        string lower = (osFamily ?? string.Empty).Trim().ToLowerInvariant();
        if (lower.Contains("10", StringComparison.Ordinal))
        {
            return "windows10";
        }

        return "windows11";
    }

    private static string InferArchitecture(string text)
    {
        if (text.Contains("arm64", StringComparison.OrdinalIgnoreCase) ||
            text.Contains("aarch64", StringComparison.OrdinalIgnoreCase))
        {
            return "arm64";
        }

        if (text.Contains("32-bit", StringComparison.OrdinalIgnoreCase) ||
            text.Contains("x86", StringComparison.OrdinalIgnoreCase) ||
            text.Contains("win32", StringComparison.OrdinalIgnoreCase))
        {
            return "x86";
        }

        return "x64";
    }

    private static string StripTags(string input)
    {
        return Regex.Replace(input, "<[^>]+>", " ").Replace("\r", " ").Replace("\n", " ").Trim();
    }

    private static HttpClient CreateSharedHttpClient()
    {
        var handler = new SocketsHttpHandler
        {
            AllowAutoRedirect = true,
            MaxAutomaticRedirections = 5,
            ConnectTimeout = TimeSpan.FromSeconds(10),
            PooledConnectionLifetime = TimeSpan.FromMinutes(5)
        };
        return new HttpClient(handler)
        {
            Timeout = TimeSpan.FromSeconds(25)
        };
    }
}
