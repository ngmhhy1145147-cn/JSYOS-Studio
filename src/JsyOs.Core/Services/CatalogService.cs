using System.Text.Json;
using System.Text.Json.Serialization;
using JsyOs.Core.Abstractions;
using JsyOs.Core.Models;

namespace JsyOs.Core.Services;

public sealed class CatalogService : ICatalogService
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        Converters = { new JsonStringEnumConverter() }
    };

    private static readonly HttpClient SharedHttpClient = CreateSharedHttpClient();

    private readonly string _catalogFilePath;
    private readonly HttpClient _httpClient;
    private readonly ILogService? _log;
    private readonly IMirrorSubscriptionService? _subscriptionService;
    private readonly IOnlineImageResolver? _onlineResolver;

    public CatalogService(
        string? catalogFilePath = null,
        HttpClient? httpClient = null,
        ILogService? log = null,
        IMirrorSubscriptionService? subscriptionService = null,
        IOnlineImageResolver? onlineResolver = null)
    {
        bool useDefaultCatalog = string.IsNullOrWhiteSpace(catalogFilePath);
        _catalogFilePath = useDefaultCatalog
            ? AppPaths.CatalogFilePath
            : Path.GetFullPath(catalogFilePath!);
        _httpClient = httpClient ?? SharedHttpClient;
        _log = log;
        _subscriptionService = subscriptionService ?? (useDefaultCatalog
            ? new MirrorSubscriptionService(AppPaths.SubscriptionsFilePath, _httpClient, _log)
            : null);
        _onlineResolver = onlineResolver;
    }

    public async Task<IReadOnlyList<CatalogItem>> LoadCatalogAsync(string? remoteOverrideUrl = null, CancellationToken ct = default)
    {
        var items = new List<CatalogItem>();

        if (File.Exists(_catalogFilePath))
        {
            try
            {
                string localJson = await File.ReadAllTextAsync(_catalogFilePath, ct).ConfigureAwait(false);
                items.AddRange(ParseCatalogJson(localJson));
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _log?.Warn("Catalog", $"Failed to parse local catalog '{_catalogFilePath}': {ex.Message}");
            }
        }
        else
        {
            _log?.Warn("Catalog", $"Local catalog file not found at '{_catalogFilePath}'.");
        }

        if (_subscriptionService is not null)
        {
            try
            {
                var subscriptions = await _subscriptionService.LoadSubscriptionsAsync(ct).ConfigureAwait(false);
                foreach (var sub in subscriptions.Where(s => s.Enabled && s.Items.Count > 0))
                {
                    items = MergeCatalog(items, sub.Items.ToList());
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _log?.Warn("Catalog", $"Failed to merge mirror subscriptions: {ex.Message}");
            }
        }

        if (!string.IsNullOrWhiteSpace(remoteOverrideUrl) &&
            Uri.TryCreate(remoteOverrideUrl.Trim(), UriKind.Absolute, out var uri) &&
            (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps))
        {
            try
            {
                using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                timeoutCts.CancelAfter(TimeSpan.FromSeconds(15));

                using var response = await _httpClient.GetAsync(uri, timeoutCts.Token).ConfigureAwait(false);
                response.EnsureSuccessStatusCode();
                string remoteJson = await response.Content.ReadAsStringAsync(timeoutCts.Token).ConfigureAwait(false);
                var remoteItems = ParseCatalogJson(remoteJson);

                if (remoteItems.Count > 0)
                {
                    items = MergeCatalog(items, remoteItems);
                    _log?.Info("Catalog", $"Merged {remoteItems.Count} remote catalog entries from '{uri}'.");
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
            {
                _log?.Warn("Catalog", $"Remote catalog override '{remoteOverrideUrl}' unavailable ({ex.Message}); using local catalog.");
            }
        }

        return items;
    }

    public async Task<CatalogItem> ResolveItemOnlineAsync(CatalogItem item, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(item);

        if (!string.IsNullOrWhiteSpace(item.DirectDownloadUrl) || item.IsWinPe)
        {
            return item;
        }

        IOnlineImageResolver resolver = _onlineResolver ?? new OnlineImageResolver(log: _log);
        ResolvedDownloadCandidate? resolved = await resolver.ResolveCatalogItemAsync(item, ct).ConfigureAwait(false);
        if (resolved is null || resolved.MirrorUrls.Count == 0)
        {
            return item;
        }

        return item with
        {
            Title = resolved.Title,
            Version = resolved.Version,
            ExpectedSizeBytes = resolved.ExpectedSizeBytes > 0 ? resolved.ExpectedSizeBytes : item.ExpectedSizeBytes,
            ExpectedSha256 = resolved.ExpectedSha256 ?? item.ExpectedSha256,
            ExpectedSha1 = resolved.ExpectedSha1 ?? item.ExpectedSha1,
            ExpectedMd5 = resolved.ExpectedMd5 ?? item.ExpectedMd5,
            DirectDownloadUrl = resolved.MirrorUrls[0],
            MirrorUrls = resolved.MirrorUrls.Skip(1).ToList()
        };
    }

    private static List<CatalogItem> ParseCatalogJson(string json)
    {
        if (string.IsNullOrWhiteSpace(json))
        {
            return new List<CatalogItem>();
        }

        using var doc = JsonDocument.Parse(json);
        if (doc.RootElement.ValueKind == JsonValueKind.Array)
        {
            return DeserializeArray(doc.RootElement);
        }

        if (doc.RootElement.ValueKind == JsonValueKind.Object)
        {
            if (doc.RootElement.TryGetProperty("items", out var itemsProp) && itemsProp.ValueKind == JsonValueKind.Array)
            {
                return DeserializeArray(itemsProp);
            }

            if (doc.RootElement.TryGetProperty("Items", out var pascalItemsProp) && pascalItemsProp.ValueKind == JsonValueKind.Array)
            {
                return DeserializeArray(pascalItemsProp);
            }
        }

        return new List<CatalogItem>();
    }

    private static List<CatalogItem> DeserializeArray(JsonElement arrayElement)
    {
        var raw = JsonSerializer.Deserialize<List<CatalogItem>>(arrayElement.GetRawText(), JsonOptions)
            ?? new List<CatalogItem>();

        return raw.Select(item => item with
        {
            MirrorUrls = item.MirrorUrls ?? Array.Empty<string>(),
            ExpectedSha256 = item.ExpectedSha256 ?? string.Empty
        }).ToList();
    }

    private static List<CatalogItem> MergeCatalog(List<CatalogItem> localItems, List<CatalogItem> remoteItems)
    {
        var merged = new List<CatalogItem>(localItems.Count + remoteItems.Count);
        var indexById = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);

        foreach (var item in localItems)
        {
            if (!string.IsNullOrWhiteSpace(item.Id) && !indexById.ContainsKey(item.Id))
            {
                indexById[item.Id] = merged.Count;
            }
            merged.Add(item);
        }

        foreach (var remote in remoteItems)
        {
            if (!string.IsNullOrWhiteSpace(remote.Id) && indexById.TryGetValue(remote.Id, out int existingIndex))
            {
                merged[existingIndex] = remote;
            }
            else
            {
                if (!string.IsNullOrWhiteSpace(remote.Id))
                {
                    indexById[remote.Id] = merged.Count;
                }
                merged.Add(remote);
            }
        }

        return merged;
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
            Timeout = TimeSpan.FromSeconds(20)
        };
    }
}
