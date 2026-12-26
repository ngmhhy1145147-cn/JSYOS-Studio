using JsyOs.Core.Abstractions;
using JsyOs.Core.Models;

namespace JsyOs.Core.Services;

public sealed class OnlineImageResolver : IOnlineImageResolver
{
    private static readonly TimeSpan CacheTtl = TimeSpan.FromMinutes(5);
    private static readonly TimeSpan IsoApiBudget = TimeSpan.FromSeconds(8);

    private readonly IMctProductsXmlResolver _mctResolver;
    private readonly IMicrosoftIsoApiResolver _isoApiResolver;
    private readonly IUupDumpResolver _uupResolver;
    private readonly ILogService? _log;
    private readonly SemaphoreSlim _cacheLock = new(1, 1);

    private IReadOnlyList<ResolvedDownloadCandidate>? _cachedMctCandidates;
    private DateTime _cacheTimestampUtc;

    public OnlineImageResolver(
        IMctProductsXmlResolver? mctResolver = null,
        IMicrosoftIsoApiResolver? isoApiResolver = null,
        IUupDumpResolver? uupResolver = null,
        ILogService? log = null)
    {
        _mctResolver = mctResolver ?? new MctProductsXmlResolver(log: log);
        _isoApiResolver = isoApiResolver ?? new MicrosoftIsoApiResolver(log: log);
        _uupResolver = uupResolver ?? new UupDumpResolver(log: log);
        _log = log;
    }

    public IReadOnlyList<string> LastDiagnostics { get; private set; } = Array.Empty<string>();

    public async Task<IReadOnlyList<ResolvedDownloadCandidate>> FetchRecommendedImagesAsync(
        string? osFilter = null,
        string language = "zh-cn",
        CancellationToken ct = default)
    {
        var diagnostics = new List<string>();
        var results = new List<ResolvedDownloadCandidate>();
        string normalizedLang = NormalizeLanguageCode(language);

        // 1. Primary source: Microsoft MCT products.xml (official direct .esd links with Size & SHA-1)
        IReadOnlyList<ResolvedDownloadCandidate> mctAll = await GetMctCatalogCachedAsync(ct).ConfigureAwait(false);
        if (mctAll.Count == 0)
        {
            diagnostics.Add("MCT products.xml 未返回候选镜像（请检查网络连接）。");
        }
        else
        {
            diagnostics.Add($"MCT products.xml 已加载 {mctAll.Count} 条官方 ESD 记录。");
        }

        var filteredMct = mctAll
            .Where(c => c.MirrorUrls.Count > 0)
            .Where(c => MatchesOsFilter(c, osFilter))
            .Where(c => MatchesLanguage(c.Language, normalizedLang))
            .Where(c => c.Architecture.Equals("x64", StringComparison.OrdinalIgnoreCase))
            .OrderByDescending(c => GetOsRank(c))
            .ThenByDescending(c => GetVersionRank(c.Version, c.Title))
            .ThenBy(c => GetEditionRank(c.Edition))
            .ToList();

        // Deduplicate by primary URL (multiple MCT editions often point to the same multi-edition Consumer ESD).
        var seenPrimaryUrls = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var candidate in filteredMct)
        {
            string primaryUrl = candidate.MirrorUrls[0];
            if (seenPrimaryUrls.Add(primaryUrl))
            {
                results.Add(candidate);
            }
        }

        // 2. Secondary source: Microsoft Software Download ISO API (best-effort short timeout; WAF often blocks)
        try
        {
            using var isoCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            isoCts.CancelAfter(IsoApiBudget);

            string isoFamily = string.IsNullOrWhiteSpace(osFilter) || osFilter.Contains("11", StringComparison.OrdinalIgnoreCase)
                ? "windows11"
                : "windows10";
            string isoLang = normalizedLang.StartsWith("zh", StringComparison.OrdinalIgnoreCase)
                ? "Chinese (Simplified)"
                : "English";

            var isoEditions = await _isoApiResolver
                .QueryAvailableEditionsAsync(isoFamily, isoLang, isoCts.Token)
                .ConfigureAwait(false);

            if (isoEditions.Count > 0)
            {
                string[] parts = isoEditions[0].Id.Split(':', 2);
                if (parts.Length == 2)
                {
                    var directIso = await _isoApiResolver
                        .ResolveDirectLinkAsync(parts[0], parts[1], isoLang, isoCts.Token)
                        .ConfigureAwait(false);

                    if (directIso is not null && directIso.MirrorUrls.Count > 0 && seenPrimaryUrls.Add(directIso.MirrorUrls[0]))
                    {
                        results.Add(directIso);
                        diagnostics.Add($"Microsoft ISO API 解析成功：{directIso.Title}。");
                    }
                }
            }
            else
            {
                diagnostics.Add("Microsoft ISO API 被边缘 WAF 限制或无返回，已优先使用 MCT 官方直链。");
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            string msg = $"Microsoft ISO API 探测已跳过（{ex.Message}）。";
            diagnostics.Add(msg);
            _log?.Info("OnlineResolver", msg);
        }

        // 3. Tertiary source: UUP dump metadata probe (never masquerade multi-file UUP lists as a single deployable ESD/ISO)
        if (results.Count == 0)
        {
            try
            {
                string query = string.IsNullOrWhiteSpace(osFilter) || osFilter.Contains("11", StringComparison.OrdinalIgnoreCase)
                    ? "Windows 11"
                    : "Windows 10";
                var uupBuilds = await _uupResolver.SearchBuildsAsync(query, ct).ConfigureAwait(false);
                if (uupBuilds.Count > 0)
                {
                    diagnostics.Add($"UUP dump 已检索到 {uupBuilds.Count} 个构建（多文件 UUP 集合需在高级下载页按一键包转换，不作为单文件 ESD 直接部署）。");
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                diagnostics.Add($"UUP dump 检索不可用：{ex.Message}");
            }
        }

        LastDiagnostics = diagnostics;
        return results;
    }

    public async Task<ResolvedDownloadCandidate?> ResolveCatalogItemAsync(
        CatalogItem item,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(item);

        // If item already specifies a direct URL (e.g., open-source Hiren's BootCD PE or custom subscription), wrap it directly.
        if (!string.IsNullOrWhiteSpace(item.DirectDownloadUrl) &&
            Uri.TryCreate(item.DirectDownloadUrl.Trim(), UriKind.Absolute, out var directUri) &&
            (directUri.Scheme == Uri.UriSchemeHttp || directUri.Scheme == Uri.UriSchemeHttps))
        {
            var mirrors = new List<string> { directUri.AbsoluteUri };
            if (item.MirrorUrls is not null)
            {
                foreach (string m in item.MirrorUrls)
                {
                    if (!string.IsNullOrWhiteSpace(m) && !mirrors.Contains(m, StringComparer.OrdinalIgnoreCase))
                    {
                        mirrors.Add(m.Trim());
                    }
                }
            }

            return new ResolvedDownloadCandidate(
                Id: item.Id,
                Title: item.Title,
                Edition: item.Category,
                Architecture: item.Architecture,
                Language: InferLanguageFromCatalogItem(item),
                Version: item.Version,
                SourceKind: DownloadSourceKind.Catalog,
                ExpectedSizeBytes: item.ExpectedSizeBytes,
                ExpectedSha256: string.IsNullOrWhiteSpace(item.ExpectedSha256) ? null : item.ExpectedSha256,
                ExpectedSha1: item.ExpectedSha1,
                ExpectedMd5: item.ExpectedMd5,
                MirrorUrls: mirrors,
                ProbedMirrors: Array.Empty<MirrorProbeResult>());
        }

        if (item.IsWinPe)
        {
            return null;
        }

        string desiredOs = InferOsFamily(item);
        string desiredArch = NormalizeArchitecture(item.Architecture);
        string desiredLang = InferLanguageFromCatalogItem(item);
        string desiredVersion = ExtractVersionTag(item.Version, item.Id, item.Title);

        IReadOnlyList<ResolvedDownloadCandidate> mctAll = await GetMctCatalogCachedAsync(ct).ConfigureAwait(false);
        var familyCandidates = mctAll
            .Where(c => c.MirrorUrls.Count > 0)
            .Where(c => MatchesOsFilter(c, desiredOs))
            .Where(c => NormalizeArchitecture(c.Architecture).Equals(desiredArch, StringComparison.OrdinalIgnoreCase))
            .Where(c => MatchesLanguage(c.Language, desiredLang))
            .OrderByDescending(c => GetVersionRank(c.Version, c.Title))
            .ThenBy(c => GetEditionRank(c.Edition))
            .ToList();

        if (familyCandidates.Count > 0)
        {
            var exactVersionMatch = !string.IsNullOrWhiteSpace(desiredVersion)
                ? familyCandidates.FirstOrDefault(c =>
                    c.Version.Contains(desiredVersion, StringComparison.OrdinalIgnoreCase) ||
                    c.Title.Contains(desiredVersion, StringComparison.OrdinalIgnoreCase))
                : null;

            if (exactVersionMatch is not null)
            {
                LastDiagnostics = new[] { $"已通过 Microsoft MCT 解析 {item.Id} -> {exactVersionMatch.Title} ({exactVersionMatch.MirrorUrls[0]})" };
                return exactVersionMatch;
            }

            // Honest fallback to latest GA build for that OS family when requested version (e.g., 26H2) is not in live MCT XML yet.
            ResolvedDownloadCandidate latestGa = familyCandidates[0];
            string actualVersion = string.IsNullOrWhiteSpace(latestGa.Version) ? "GA" : latestGa.Version;
            string honestTitle = string.IsNullOrWhiteSpace(desiredVersion)
                ? latestGa.Title
                : $"{latestGa.Title}（微软 MCT 当前最新正式版 {actualVersion}，替代 {desiredVersion}）";

            var honestCandidate = latestGa with
            {
                Title = honestTitle,
                Version = actualVersion
            };

            LastDiagnostics = new[]
            {
                $"Microsoft MCT 暂未发布 {desiredOs} {desiredVersion}，已诚实回退至最新正式版：{actualVersion} ({latestGa.MirrorUrls[0]})"
            };
            return honestCandidate;
        }

        // Best-effort fallback to Microsoft ISO API (short timeout)
        try
        {
            using var isoCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            isoCts.CancelAfter(IsoApiBudget);

            string isoLang = desiredLang.StartsWith("zh", StringComparison.OrdinalIgnoreCase)
                ? "Chinese (Simplified)"
                : "English";
            var editions = await _isoApiResolver.QueryAvailableEditionsAsync(desiredOs, isoLang, isoCts.Token).ConfigureAwait(false);
            if (editions.Count > 0)
            {
                string[] parts = editions[0].Id.Split(':', 2);
                if (parts.Length == 2)
                {
                    var direct = await _isoApiResolver.ResolveDirectLinkAsync(parts[0], parts[1], isoLang, isoCts.Token).ConfigureAwait(false);
                    if (direct is not null && direct.MirrorUrls.Count > 0)
                    {
                        LastDiagnostics = new[] { $"已通过 Microsoft ISO API 解析 {item.Id}。" };
                        return direct;
                    }
                }
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _log?.Warn("OnlineResolver", $"ISO API fallback failed for '{item.Id}': {ex.Message}");
        }

        LastDiagnostics = new[] { $"未能为 '{item.Title}' 解析到可直连下载的官方 ESD/ISO 镜像。" };
        return null;
    }

    public async Task<IReadOnlyList<UupBuildSummary>> SearchUupBuildsAsync(
        string query,
        CancellationToken ct = default)
    {
        return await _uupResolver.SearchBuildsAsync(query, ct).ConfigureAwait(false);
    }

    public async Task<UupPackageResult> GetUupPackageAsync(
        string updateId,
        string language = "zh-cn",
        string edition = "professional",
        CancellationToken ct = default)
    {
        return await _uupResolver.GetBuildFilesAsync(updateId, language, edition, ct).ConfigureAwait(false);
    }

    private async Task<IReadOnlyList<ResolvedDownloadCandidate>> GetMctCatalogCachedAsync(CancellationToken ct)
    {
        if (_cachedMctCandidates is not null &&
            _cachedMctCandidates.Count > 0 &&
            DateTime.UtcNow - _cacheTimestampUtc < CacheTtl)
        {
            return _cachedMctCandidates;
        }

        await _cacheLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (_cachedMctCandidates is not null &&
                _cachedMctCandidates.Count > 0 &&
                DateTime.UtcNow - _cacheTimestampUtc < CacheTtl)
            {
                return _cachedMctCandidates;
            }

            IReadOnlyList<ResolvedDownloadCandidate> fetched = await _mctResolver.FetchCatalogAsync(null, ct).ConfigureAwait(false);
            if (fetched.Count > 0)
            {
                _cachedMctCandidates = fetched;
                _cacheTimestampUtc = DateTime.UtcNow;
            }

            return fetched;
        }
        finally
        {
            _cacheLock.Release();
        }
    }

    private static bool MatchesOsFilter(ResolvedDownloadCandidate candidate, string? osFilter)
    {
        if (string.IsNullOrWhiteSpace(osFilter))
        {
            return true;
        }

        string combined = $"{candidate.Id} {candidate.Title} {candidate.Version} {string.Join(' ', candidate.MirrorUrls)}";
        bool wantWin10 = osFilter.Contains("10", StringComparison.OrdinalIgnoreCase);
        bool wantWin11 = osFilter.Contains("11", StringComparison.OrdinalIgnoreCase);

        bool looksWin10 = IsWin10Candidate(combined);
        bool looksWin11 = IsWin11Candidate(combined);

        if (wantWin10 && !wantWin11)
        {
            return looksWin10 && !looksWin11;
        }

        if (wantWin11 && !wantWin10)
        {
            return looksWin11 || !looksWin10;
        }

        return true;
    }

    private static bool IsWin10Candidate(string text) =>
        text.Contains("windows10", StringComparison.OrdinalIgnoreCase) ||
        text.Contains("win10", StringComparison.OrdinalIgnoreCase) ||
        text.Contains("19045", StringComparison.OrdinalIgnoreCase) ||
        text.Contains("19044", StringComparison.OrdinalIgnoreCase) ||
        text.Contains("19043", StringComparison.OrdinalIgnoreCase) ||
        text.Contains("19042", StringComparison.OrdinalIgnoreCase) ||
        text.Contains("19041", StringComparison.OrdinalIgnoreCase) ||
        text.Contains("vb_release", StringComparison.OrdinalIgnoreCase);

    private static bool IsWin11Candidate(string text) =>
        text.Contains("windows11", StringComparison.OrdinalIgnoreCase) ||
        text.Contains("win11", StringComparison.OrdinalIgnoreCase) ||
        text.Contains("26300", StringComparison.OrdinalIgnoreCase) ||
        text.Contains("26200", StringComparison.OrdinalIgnoreCase) ||
        text.Contains("26100", StringComparison.OrdinalIgnoreCase) ||
        text.Contains("22631", StringComparison.OrdinalIgnoreCase) ||
        text.Contains("22621", StringComparison.OrdinalIgnoreCase) ||
        text.Contains("26h2", StringComparison.OrdinalIgnoreCase) ||
        text.Contains("25h2", StringComparison.OrdinalIgnoreCase) ||
        text.Contains("24h2", StringComparison.OrdinalIgnoreCase) ||
        text.Contains("23h2", StringComparison.OrdinalIgnoreCase) ||
        text.Contains("ge_release", StringComparison.OrdinalIgnoreCase) ||
        text.Contains("ni_release", StringComparison.OrdinalIgnoreCase);

    private static int GetOsRank(ResolvedDownloadCandidate c)
    {
        string combined = $"{c.Id} {c.Title} {c.Version} {string.Join(' ', c.MirrorUrls)}";
        if (IsWin11Candidate(combined)) return 2;
        if (IsWin10Candidate(combined)) return 1;
        return 0;
    }

    private static int GetVersionRank(string version, string title)
    {
        string combined = $"{version} {title}";
        if (combined.Contains("26H2", StringComparison.OrdinalIgnoreCase) || combined.Contains("26300", StringComparison.OrdinalIgnoreCase)) return 26300;
        if (combined.Contains("25H2", StringComparison.OrdinalIgnoreCase) || combined.Contains("26200", StringComparison.OrdinalIgnoreCase)) return 26200;
        if (combined.Contains("24H2", StringComparison.OrdinalIgnoreCase) || combined.Contains("26100", StringComparison.OrdinalIgnoreCase)) return 26100;
        if (combined.Contains("23H2", StringComparison.OrdinalIgnoreCase) || combined.Contains("22631", StringComparison.OrdinalIgnoreCase)) return 22631;
        if (combined.Contains("22621", StringComparison.OrdinalIgnoreCase)) return 22621;
        if (combined.Contains("22H2", StringComparison.OrdinalIgnoreCase) || combined.Contains("19045", StringComparison.OrdinalIgnoreCase)) return 19045;
        return 0;
    }

    private static int GetEditionRank(string edition)
    {
        string lower = (edition ?? string.Empty).Trim().ToLowerInvariant();
        if (lower.Contains("professional")) return 0;
        if (lower.Contains("corecountryspecific") || lower.Equals("core", StringComparison.Ordinal) || lower.Contains("home")) return 1;
        if (lower.Contains("education")) return 2;
        return 3;
    }

    private static bool MatchesLanguage(string candidateLang, string targetLang)
    {
        if (string.IsNullOrWhiteSpace(targetLang))
        {
            return true;
        }

        string normCandidate = NormalizeLanguageCode(candidateLang);
        if (normCandidate.Equals(targetLang, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        if (targetLang.Equals("zh-cn", StringComparison.OrdinalIgnoreCase))
        {
            return normCandidate.Equals("zh-hans", StringComparison.OrdinalIgnoreCase) ||
                   candidateLang.Contains("Chinese (Simplified)", StringComparison.OrdinalIgnoreCase) ||
                   candidateLang.Contains("zh-cn", StringComparison.OrdinalIgnoreCase);
        }

        return false;
    }

    private static string NormalizeLanguageCode(string? lang)
    {
        string l = (lang ?? string.Empty).Trim().ToLowerInvariant();
        if (string.IsNullOrWhiteSpace(l) || l.Contains("simplified", StringComparison.Ordinal) || l.Contains("zh-cn", StringComparison.Ordinal) || l.Contains("zhcn", StringComparison.Ordinal))
        {
            return "zh-cn";
        }

        return l;
    }

    private static string InferLanguageFromCatalogItem(CatalogItem item)
    {
        string combined = $"{item.Id} {item.Title}";
        if (combined.Contains("zh-cn", StringComparison.OrdinalIgnoreCase) ||
            combined.Contains("zhcn", StringComparison.OrdinalIgnoreCase) ||
            combined.Contains("简体中文", StringComparison.OrdinalIgnoreCase))
        {
            return "zh-cn";
        }

        if (combined.Contains("en-us", StringComparison.OrdinalIgnoreCase) ||
            combined.Contains("enus", StringComparison.OrdinalIgnoreCase))
        {
            return "en-us";
        }

        return "zh-cn";
    }

    private static string InferOsFamily(CatalogItem item)
    {
        string combined = $"{item.Id} {item.Category} {item.Title}";
        if (combined.Contains("10", StringComparison.OrdinalIgnoreCase) &&
            !combined.Contains("11", StringComparison.OrdinalIgnoreCase))
        {
            return "windows10";
        }

        return "windows11";
    }

    private static string ExtractVersionTag(string version, string id, string title)
    {
        string combined = $"{version} {id} {title}";
        if (combined.Contains("26H2", StringComparison.OrdinalIgnoreCase)) return "26H2";
        if (combined.Contains("25H2", StringComparison.OrdinalIgnoreCase)) return "25H2";
        if (combined.Contains("24H2", StringComparison.OrdinalIgnoreCase)) return "24H2";
        if (combined.Contains("23H2", StringComparison.OrdinalIgnoreCase)) return "23H2";
        if (combined.Contains("22H2", StringComparison.OrdinalIgnoreCase)) return "22H2";
        return string.Empty;
    }

    private static string NormalizeArchitecture(string? arch)
    {
        string lower = (arch ?? string.Empty).Trim().ToLowerInvariant();
        return lower switch
        {
            "amd64" or "x64" or "64" => "x64",
            "x86" or "32" => "x86",
            "arm64" or "aarch64" => "arm64",
            _ => "x64"
        };
    }
}
