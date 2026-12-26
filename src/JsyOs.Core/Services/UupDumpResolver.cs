using System.Globalization;
using System.Text.Json;
using JsyOs.Core.Abstractions;
using JsyOs.Core.Models;

namespace JsyOs.Core.Services;

public sealed class UupDumpResolver : IUupDumpResolver
{
    public const string DefaultBaseUrl = "https://api.uupdump.net";

    private static readonly HttpClient SharedHttpClient = CreateSharedHttpClient();

    private readonly HttpClient _httpClient;
    private readonly string _baseUrl;
    private readonly ILogService? _log;

    public UupDumpResolver(
        HttpClient? httpClient = null,
        string? baseUrl = null,
        ILogService? log = null)
    {
        _httpClient = httpClient ?? SharedHttpClient;
        _baseUrl = (string.IsNullOrWhiteSpace(baseUrl) ? DefaultBaseUrl : baseUrl.Trim()).TrimEnd('/');
        _log = log;
    }

    public UupDumpResolver(
        HttpMessageHandler handler,
        string? baseUrl = null,
        ILogService? log = null)
        : this(new HttpClient(handler ?? throw new ArgumentNullException(nameof(handler))), baseUrl, log)
    {
    }

    public async Task<IReadOnlyList<UupBuildSummary>> SearchBuildsAsync(string searchQuery, CancellationToken ct = default)
    {
        string url = $"{_baseUrl}/listid.php?search={Uri.EscapeDataString(searchQuery ?? string.Empty)}";

        try
        {
            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeoutCts.CancelAfter(TimeSpan.FromSeconds(20));

            using var request = new HttpRequestMessage(HttpMethod.Get, url);
            request.Headers.TryAddWithoutValidation("User-Agent", "JSYOS-Studio/1.0");
            using var response = await _httpClient.SendAsync(request, timeoutCts.Token).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
            {
                _log?.Warn("UupDump", $"UUP dump listid.php returned HTTP {(int)response.StatusCode}.");
                return Array.Empty<UupBuildSummary>();
            }

            string json = await response.Content.ReadAsStringAsync(timeoutCts.Token).ConfigureAwait(false);
            if (TryGetApiError(json, out string? apiError))
            {
                _log?.Warn("UupDump", $"UUP dump listid.php returned API error '{apiError}' for query '{searchQuery}'.");
                return Array.Empty<UupBuildSummary>();
            }

            return ParseSearchResponse(json);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _log?.Warn("UupDump", $"SearchBuildsAsync failed gracefully: {ex.Message}");
            return Array.Empty<UupBuildSummary>();
        }
    }

    public async Task<UupPackageResult> GetBuildFilesAsync(
        string updateId,
        string language = "zh-cn",
        string edition = "professional",
        CancellationToken ct = default)
    {
        string cleanId = (updateId ?? string.Empty).Trim();
        string cleanLang = string.IsNullOrWhiteSpace(language) ? "zh-cn" : language.Trim();
        string cleanEdition = string.IsNullOrWhiteSpace(edition) ? "professional" : edition.Trim();
        string oneClickUrl = $"https://uupdump.net/get.php?id={Uri.EscapeDataString(cleanId)}&pack={Uri.EscapeDataString(cleanLang)}&edition={Uri.EscapeDataString(cleanEdition)}";

        if (string.IsNullOrWhiteSpace(cleanId))
        {
            return new UupPackageResult(
                new UupBuildSummary(string.Empty, string.Empty, string.Empty, string.Empty, string.Empty),
                cleanLang,
                cleanEdition,
                Array.Empty<UupDownloadFile>(),
                oneClickUrl);
        }

        string url = $"{_baseUrl}/get.php?id={Uri.EscapeDataString(cleanId)}&lang={Uri.EscapeDataString(cleanLang)}&edition={Uri.EscapeDataString(cleanEdition)}";

        try
        {
            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeoutCts.CancelAfter(TimeSpan.FromSeconds(25));

            using var request = new HttpRequestMessage(HttpMethod.Get, url);
            request.Headers.TryAddWithoutValidation("User-Agent", "JSYOS-Studio/1.0");
            using var response = await _httpClient.SendAsync(request, timeoutCts.Token).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
            {
                _log?.Warn("UupDump", $"UUP dump get.php returned HTTP {(int)response.StatusCode} for '{cleanId}'.");
                return new UupPackageResult(
                    new UupBuildSummary(cleanId, string.Empty, string.Empty, string.Empty, string.Empty),
                    cleanLang,
                    cleanEdition,
                    Array.Empty<UupDownloadFile>(),
                    oneClickUrl);
            }

            string json = await response.Content.ReadAsStringAsync(timeoutCts.Token).ConfigureAwait(false);
            if (TryGetApiError(json, out string? apiError))
            {
                _log?.Warn("UupDump", $"UUP dump get.php returned API error '{apiError}' for '{cleanId}'.");
                return new UupPackageResult(
                    new UupBuildSummary(cleanId, string.Empty, string.Empty, string.Empty, string.Empty),
                    cleanLang,
                    cleanEdition,
                    Array.Empty<UupDownloadFile>(),
                    oneClickUrl);
            }

            return ParseGetFilesResponse(json, cleanId, cleanLang, cleanEdition, oneClickUrl);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _log?.Warn("UupDump", $"GetBuildFilesAsync failed gracefully for '{cleanId}': {ex.Message}");
            return new UupPackageResult(
                new UupBuildSummary(cleanId, string.Empty, string.Empty, string.Empty, string.Empty),
                cleanLang,
                cleanEdition,
                Array.Empty<UupDownloadFile>(),
                oneClickUrl);
        }
    }

    internal static IReadOnlyList<UupBuildSummary> ParseSearchResponse(string json)
    {
        if (string.IsNullOrWhiteSpace(json))
        {
            return Array.Empty<UupBuildSummary>();
        }

        using var doc = JsonDocument.Parse(json);
        JsonElement root = doc.RootElement;
        JsonElement container = root.TryGetProperty("response", out var respProp) ? respProp : root;

        if (!container.TryGetProperty("builds", out var buildsProp))
        {
            return Array.Empty<UupBuildSummary>();
        }

        var list = new List<UupBuildSummary>();

        if (buildsProp.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in buildsProp.EnumerateArray())
            {
                var summary = ParseBuildElement(item, fallbackUuid: null);
                if (summary is not null)
                {
                    list.Add(summary);
                }
            }
        }
        else if (buildsProp.ValueKind == JsonValueKind.Object)
        {
            foreach (var prop in buildsProp.EnumerateObject())
            {
                var summary = ParseBuildElement(prop.Value, fallbackUuid: prop.Name);
                if (summary is not null)
                {
                    list.Add(summary);
                }
            }
        }

        return list;
    }

    internal static UupPackageResult ParseGetFilesResponse(
        string json,
        string updateId,
        string language,
        string edition,
        string defaultOneClickUrl)
    {
        using var doc = JsonDocument.Parse(json);
        JsonElement root = doc.RootElement;
        JsonElement container = root.TryGetProperty("response", out var respProp) ? respProp : root;

        string title = GetString(container, "updateTitle", "title") ?? string.Empty;
        string build = GetString(container, "build") ?? string.Empty;
        string arch = GetString(container, "arch", "architecture") ?? string.Empty;
        string createdUtc = FormatCreatedTimestamp(container);
        string oneClickUrl = GetString(container, "oneClickPackageUrl") ?? defaultOneClickUrl;

        var files = new List<UupDownloadFile>();
        if (container.TryGetProperty("files", out var filesProp))
        {
            if (filesProp.ValueKind == JsonValueKind.Object)
            {
                foreach (var prop in filesProp.EnumerateObject())
                {
                    var file = ParseFileElement(prop.Value, fallbackFileName: prop.Name);
                    if (file is not null)
                    {
                        files.Add(file);
                    }
                }
            }
            else if (filesProp.ValueKind == JsonValueKind.Array)
            {
                foreach (var item in filesProp.EnumerateArray())
                {
                    var file = ParseFileElement(item, fallbackFileName: null);
                    if (file is not null)
                    {
                        files.Add(file);
                    }
                }
            }
        }

        var summary = new UupBuildSummary(updateId, title, build, arch, createdUtc);
        return new UupPackageResult(summary, language, edition, files, oneClickUrl);
    }

    private static UupBuildSummary? ParseBuildElement(JsonElement el, string? fallbackUuid)
    {
        if (el.ValueKind != JsonValueKind.Object)
        {
            return null;
        }

        string uuid = GetString(el, "uuid", "updateId") ?? fallbackUuid ?? string.Empty;
        if (string.IsNullOrWhiteSpace(uuid))
        {
            return null;
        }

        string title = GetString(el, "title") ?? string.Empty;
        string build = GetString(el, "build") ?? string.Empty;
        string arch = GetString(el, "arch", "architecture") ?? string.Empty;
        string created = FormatCreatedTimestamp(el);

        return new UupBuildSummary(uuid, title, build, arch, created);
    }

    private static UupDownloadFile? ParseFileElement(JsonElement el, string? fallbackFileName)
    {
        if (el.ValueKind != JsonValueKind.Object)
        {
            return null;
        }

        string fileName = GetString(el, "fileName", "name") ?? fallbackFileName ?? string.Empty;
        string url = GetString(el, "url") ?? string.Empty;
        if (string.IsNullOrWhiteSpace(url))
        {
            return null;
        }

        long sizeBytes = GetInt64(el, "size", "sizeBytes");
        string? sha1 = GetString(el, "sha1")?.ToLowerInvariant();
        string? sha256 = GetString(el, "sha256")?.ToLowerInvariant();

        return new UupDownloadFile(
            FileName: fileName,
            Url: url,
            SizeBytes: sizeBytes,
            Sha1: string.IsNullOrWhiteSpace(sha1) ? null : sha1,
            Sha256: string.IsNullOrWhiteSpace(sha256) ? null : sha256);
    }

    private static string? GetString(JsonElement el, params string[] keys)
    {
        foreach (string key in keys)
        {
            if (el.TryGetProperty(key, out var prop))
            {
                if (prop.ValueKind == JsonValueKind.String)
                {
                    return prop.GetString();
                }

                if (prop.ValueKind == JsonValueKind.Number)
                {
                    return prop.GetRawText();
                }
            }
        }

        return null;
    }

    private static long GetInt64(JsonElement el, params string[] keys)
    {
        foreach (string key in keys)
        {
            if (el.TryGetProperty(key, out var prop))
            {
                if (prop.ValueKind == JsonValueKind.Number && prop.TryGetInt64(out long val))
                {
                    return val;
                }

                if (prop.ValueKind == JsonValueKind.String && long.TryParse(prop.GetString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out long parsed))
                {
                    return parsed;
                }
            }
        }

        return 0;
    }

    private static string FormatCreatedTimestamp(JsonElement el)
    {
        if (el.TryGetProperty("createdUtc", out var createdUtcProp) && createdUtcProp.ValueKind == JsonValueKind.String)
        {
            return createdUtcProp.GetString() ?? string.Empty;
        }

        if (el.TryGetProperty("created", out var createdProp))
        {
            if (createdProp.ValueKind == JsonValueKind.Number && createdProp.TryGetInt64(out long unix))
            {
                return DateTimeOffset.FromUnixTimeSeconds(unix).UtcDateTime.ToString("O", CultureInfo.InvariantCulture);
            }

            if (createdProp.ValueKind == JsonValueKind.String)
            {
                string s = createdProp.GetString() ?? string.Empty;
                if (long.TryParse(s, NumberStyles.Integer, CultureInfo.InvariantCulture, out long unixStr))
                {
                    return DateTimeOffset.FromUnixTimeSeconds(unixStr).UtcDateTime.ToString("O", CultureInfo.InvariantCulture);
                }
                return s;
            }
        }

        return string.Empty;
    }

    /// <summary>
    /// UUP dump responses represent multi-file UUP update sets that require uup-converter/aria2 assembly
    /// into an ISO/WIM rather than a single directly deployable ESD/ISO file.
    /// </summary>
    public static bool IsMultiFileUupSet(UupPackageResult package) =>
        package is not null && package.Files.Count > 1;

    private static bool TryGetApiError(string json, out string? errorCode)
    {
        errorCode = null;
        if (string.IsNullOrWhiteSpace(json))
        {
            return false;
        }

        try
        {
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.TryGetProperty("response", out var respProp) &&
                respProp.ValueKind == JsonValueKind.Object &&
                respProp.TryGetProperty("error", out var errProp) &&
                errProp.ValueKind == JsonValueKind.String)
            {
                errorCode = errProp.GetString();
                return !string.IsNullOrWhiteSpace(errorCode);
            }
        }
        catch
        {
            // Let downstream parser handle invalid JSON.
        }

        return false;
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
