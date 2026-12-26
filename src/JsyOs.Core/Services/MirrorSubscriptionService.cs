using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using JsyOs.Core.Abstractions;
using JsyOs.Core.Models;

namespace JsyOs.Core.Services;

public sealed class MirrorSubscriptionService : IMirrorSubscriptionService
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter() }
    };

    private static readonly HttpClient SharedHttpClient = CreateSharedHttpClient();

    private readonly string _subscriptionsFilePath;
    private readonly HttpClient _httpClient;
    private readonly ILogService? _log;
    private readonly SemaphoreSlim _fileLock = new(1, 1);

    public MirrorSubscriptionService(
        string? subscriptionsFilePath = null,
        HttpClient? httpClient = null,
        ILogService? log = null)
    {
        _subscriptionsFilePath = string.IsNullOrWhiteSpace(subscriptionsFilePath)
            ? AppPaths.SubscriptionsFilePath
            : Path.GetFullPath(subscriptionsFilePath);
        _httpClient = httpClient ?? SharedHttpClient;
        _log = log;
    }

    public MirrorSubscriptionService(
        HttpMessageHandler handler,
        string? subscriptionsFilePath = null,
        ILogService? log = null)
        : this(subscriptionsFilePath, new HttpClient(handler ?? throw new ArgumentNullException(nameof(handler))), log)
    {
    }

    public async Task<IReadOnlyList<MirrorSubscription>> LoadSubscriptionsAsync(CancellationToken ct = default)
    {
        await _fileLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var list = await ReadStoreUnsafeAsync(ct).ConfigureAwait(false);
            return list;
        }
        finally
        {
            _fileLock.Release();
        }
    }

    public async Task<MirrorSubscription> ImportFromFileAsync(string jsonFilePath, string? name = null, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(jsonFilePath))
        {
            throw new ArgumentException("Subscription JSON file path cannot be empty.", nameof(jsonFilePath));
        }

        string fullPath = Path.GetFullPath(jsonFilePath);
        if (!File.Exists(fullPath))
        {
            throw new FileNotFoundException($"Subscription file not found: {fullPath}", fullPath);
        }

        string json = await File.ReadAllTextAsync(fullPath, ct).ConfigureAwait(false);
        string fallbackName = string.IsNullOrWhiteSpace(name)
            ? Path.GetFileNameWithoutExtension(fullPath)
            : name.Trim();

        var imported = ParseSubscriptionPayload(json, fallbackName, sourceUrl: null);
        await UpsertSubscriptionAsync(imported, ct).ConfigureAwait(false);
        _log?.Info("Subscriptions", $"Imported subscription '{imported.Name}' ({imported.Items.Count} items) from '{fullPath}'.");
        return imported;
    }

    public async Task<MirrorSubscription> ImportFromUrlAsync(string url, string? name = null, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(url) ||
            !Uri.TryCreate(url.Trim(), UriKind.Absolute, out var uri) ||
            (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
        {
            throw new ArgumentException($"Invalid HTTP/HTTPS subscription URL: {url}", nameof(url));
        }

        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(TimeSpan.FromSeconds(20));

        using var response = await _httpClient.GetAsync(uri, timeoutCts.Token).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        string json = await response.Content.ReadAsStringAsync(timeoutCts.Token).ConfigureAwait(false);

        string fallbackName = string.IsNullOrWhiteSpace(name)
            ? uri.Host
            : name.Trim();

        var imported = ParseSubscriptionPayload(json, fallbackName, sourceUrl: uri.AbsoluteUri);
        await UpsertSubscriptionAsync(imported, ct).ConfigureAwait(false);
        _log?.Info("Subscriptions", $"Imported subscription '{imported.Name}' ({imported.Items.Count} items) from '{uri}'.");
        return imported;
    }

    public async Task RemoveSubscriptionAsync(string id, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(id))
        {
            return;
        }

        await _fileLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var list = await ReadStoreUnsafeAsync(ct).ConfigureAwait(false);
            int removed = list.RemoveAll(s => string.Equals(s.Id, id.Trim(), StringComparison.OrdinalIgnoreCase));
            if (removed > 0)
            {
                await WriteStoreUnsafeAsync(list, ct).ConfigureAwait(false);
                _log?.Info("Subscriptions", $"Removed subscription '{id}'.");
            }
        }
        finally
        {
            _fileLock.Release();
        }
    }

    private async Task UpsertSubscriptionAsync(MirrorSubscription subscription, CancellationToken ct)
    {
        await _fileLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var list = await ReadStoreUnsafeAsync(ct).ConfigureAwait(false);
            int idx = list.FindIndex(s => string.Equals(s.Id, subscription.Id, StringComparison.OrdinalIgnoreCase));
            if (idx >= 0)
            {
                list[idx] = subscription;
            }
            else
            {
                list.Add(subscription);
            }

            await WriteStoreUnsafeAsync(list, ct).ConfigureAwait(false);
        }
        finally
        {
            _fileLock.Release();
        }
    }

    private async Task<List<MirrorSubscription>> ReadStoreUnsafeAsync(CancellationToken ct)
    {
        if (!File.Exists(_subscriptionsFilePath))
        {
            return new List<MirrorSubscription>();
        }

        try
        {
            string json = await File.ReadAllTextAsync(_subscriptionsFilePath, ct).ConfigureAwait(false);
            if (string.IsNullOrWhiteSpace(json))
            {
                return new List<MirrorSubscription>();
            }

            var parsed = JsonSerializer.Deserialize<List<MirrorSubscription>>(json, JsonOptions);
            if (parsed is null)
            {
                return new List<MirrorSubscription>();
            }

            return parsed.Select(NormalizeSubscription).ToList();
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _log?.Warn("Subscriptions", $"Failed to read subscriptions store '{_subscriptionsFilePath}': {ex.Message}");
            return new List<MirrorSubscription>();
        }
    }

    private async Task WriteStoreUnsafeAsync(List<MirrorSubscription> list, CancellationToken ct)
    {
        string? dir = Path.GetDirectoryName(_subscriptionsFilePath);
        if (!string.IsNullOrWhiteSpace(dir))
        {
            Directory.CreateDirectory(dir);
        }

        string json = JsonSerializer.Serialize(list, JsonOptions);
        await File.WriteAllTextAsync(_subscriptionsFilePath, json, new UTF8Encoding(false), ct).ConfigureAwait(false);
    }

    private static MirrorSubscription ParseSubscriptionPayload(string json, string fallbackName, string? sourceUrl)
    {
        if (string.IsNullOrWhiteSpace(json))
        {
            throw new InvalidDataException("Subscription JSON payload is empty.");
        }

        using var doc = JsonDocument.Parse(json);
        if (doc.RootElement.ValueKind == JsonValueKind.Array)
        {
            var items = DeserializeItems(doc.RootElement);
            if (items.Count == 0)
            {
                throw new InvalidDataException("Subscription JSON does not contain any valid catalog items (each item must specify a Title or at least one download URL).");
            }

            return new MirrorSubscription(
                Id: $"sub-{Guid.NewGuid():N}"[..16],
                Name: fallbackName,
                SourceUrl: sourceUrl,
                Enabled: true,
                UpdatedUtc: DateTime.UtcNow,
                Items: items);
        }

        if (doc.RootElement.ValueKind == JsonValueKind.Object)
        {
            var sub = JsonSerializer.Deserialize<MirrorSubscription>(json, JsonOptions)
                ?? throw new InvalidDataException("Invalid MirrorSubscription JSON object.");

            string id = string.IsNullOrWhiteSpace(sub.Id) ? $"sub-{Guid.NewGuid():N}"[..16] : sub.Id.Trim();
            string finalName = !string.IsNullOrWhiteSpace(sub.Name) ? sub.Name.Trim() : fallbackName;
            string? finalSource = !string.IsNullOrWhiteSpace(sourceUrl) ? sourceUrl : sub.SourceUrl;

            var normalized = NormalizeSubscription(sub with
            {
                Id = id,
                Name = finalName,
                SourceUrl = finalSource,
                Enabled = true,
                UpdatedUtc = DateTime.UtcNow
            });

            if (normalized.Items.Count == 0)
            {
                throw new InvalidDataException("Subscription JSON object does not contain any valid catalog items (each item must specify a Title or at least one download URL).");
            }

            return normalized;
        }

        throw new InvalidDataException("Subscription JSON must be a MirrorSubscription object or CatalogItem array.");
    }

    private static MirrorSubscription NormalizeSubscription(MirrorSubscription sub)
    {
        var normalizedItems = (sub.Items ?? Array.Empty<CatalogItem>())
            .Where(IsValidImportedItem)
            .Select(NormalizeItem)
            .ToList();

        return sub with
        {
            Id = string.IsNullOrWhiteSpace(sub.Id) ? $"sub-{Guid.NewGuid():N}"[..16] : sub.Id.Trim(),
            Name = string.IsNullOrWhiteSpace(sub.Name) ? "Custom Mirror Subscription" : sub.Name.Trim(),
            Items = normalizedItems
        };
    }

    private static IReadOnlyList<CatalogItem> DeserializeItems(JsonElement arrayElement)
    {
        var raw = JsonSerializer.Deserialize<List<CatalogItem?>>(arrayElement.GetRawText(), JsonOptions)
            ?? new List<CatalogItem?>();
        return raw
            .Where(IsValidImportedItem)
            .Select(i => NormalizeItem(i!))
            .ToList();
    }

    private static bool IsValidImportedItem(CatalogItem? item)
    {
        if (item is null)
        {
            return false;
        }

        bool hasTitle = !string.IsNullOrWhiteSpace(item.Title);
        bool hasDirectUrl = !string.IsNullOrWhiteSpace(item.DirectDownloadUrl);
        bool hasMirrorUrl = item.MirrorUrls is not null && item.MirrorUrls.Any(u => !string.IsNullOrWhiteSpace(u));
        return hasTitle || hasDirectUrl || hasMirrorUrl;
    }

    private static CatalogItem NormalizeItem(CatalogItem item)
    {
        var cleanMirrors = (item.MirrorUrls ?? Array.Empty<string>())
            .Where(u => !string.IsNullOrWhiteSpace(u))
            .Select(u => u.Trim())
            .ToList();

        string? directUrl = string.IsNullOrWhiteSpace(item.DirectDownloadUrl) ? null : item.DirectDownloadUrl.Trim();
        string id = string.IsNullOrWhiteSpace(item.Id) ? $"item-{Guid.NewGuid():N}"[..16] : item.Id.Trim();
        string title = string.IsNullOrWhiteSpace(item.Title)
            ? (directUrl ?? cleanMirrors.FirstOrDefault() ?? id)
            : item.Title.Trim();

        return item with
        {
            Id = id,
            Title = title,
            Category = string.IsNullOrWhiteSpace(item.Category) ? "Custom" : item.Category.Trim(),
            Architecture = string.IsNullOrWhiteSpace(item.Architecture) ? "x64" : item.Architecture.Trim(),
            Version = string.IsNullOrWhiteSpace(item.Version) ? "Custom" : item.Version.Trim(),
            DirectDownloadUrl = directUrl,
            MirrorUrls = cleanMirrors,
            ExpectedSha256 = string.IsNullOrWhiteSpace(item.ExpectedSha256) ? string.Empty : item.ExpectedSha256.Trim()
        };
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
