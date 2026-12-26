using System.Diagnostics;
using System.Text;
using System.Xml.Linq;
using JsyOs.Core.Abstractions;
using JsyOs.Core.Models;

namespace JsyOs.Core.Services;

public sealed class MctProductsXmlResolver : IMctProductsXmlResolver
{
    public static readonly IReadOnlyList<string> DefaultCatalogUrls = new[]
    {
        "https://go.microsoft.com/fwlink/?LinkId=2156292", // Windows 11 MCT catalog CAB
        "https://go.microsoft.com/fwlink/?LinkId=841361"   // Windows 10 MCT catalog CAB
    };

    private static readonly HttpClient SharedHttpClient = CreateSharedHttpClient();

    private readonly HttpClient _httpClient;
    private readonly ILogService? _log;
    private readonly IProcessRunner? _processRunner;

    public MctProductsXmlResolver(
        HttpClient? httpClient = null,
        ILogService? log = null,
        IProcessRunner? processRunner = null)
    {
        _httpClient = httpClient ?? SharedHttpClient;
        _log = log;
        _processRunner = processRunner;
    }

    public MctProductsXmlResolver(
        HttpMessageHandler handler,
        ILogService? log = null,
        IProcessRunner? processRunner = null)
        : this(new HttpClient(handler ?? throw new ArgumentNullException(nameof(handler))), log, processRunner)
    {
    }

    public async Task<IReadOnlyList<ResolvedDownloadCandidate>> FetchCatalogAsync(
        string? xmlOrCabUrl = null,
        CancellationToken ct = default)
    {
        var targetUrls = string.IsNullOrWhiteSpace(xmlOrCabUrl)
            ? DefaultCatalogUrls
            : new[] { xmlOrCabUrl.Trim() };

        var allCandidates = new List<ResolvedDownloadCandidate>();
        var seenIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (string url in targetUrls)
        {
            ct.ThrowIfCancellationRequested();

            if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) ||
                (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
            {
                _log?.Warn("MctResolver", $"Invalid MCT catalog URL skipped: '{url}'.");
                continue;
            }

            try
            {
                using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                timeoutCts.CancelAfter(TimeSpan.FromSeconds(30));

                using var response = await _httpClient.GetAsync(uri, timeoutCts.Token).ConfigureAwait(false);
                if (!response.IsSuccessStatusCode)
                {
                    _log?.Warn("MctResolver", $"MCT catalog endpoint '{uri}' returned HTTP {(int)response.StatusCode}.");
                    continue;
                }

                byte[] payload = await response.Content.ReadAsByteArrayAsync(timeoutCts.Token).ConfigureAwait(false);
                if (payload.Length == 0)
                {
                    continue;
                }

                string xmlContent = IsCabArchive(payload)
                    ? await ExtractProductsXmlFromCabAsync(payload, timeoutCts.Token).ConfigureAwait(false)
                    : DecodeXmlPayload(payload);

                if (string.IsNullOrWhiteSpace(xmlContent))
                {
                    _log?.Warn("MctResolver", $"MCT catalog '{uri}' did not yield valid products.xml content.");
                    continue;
                }

                foreach (var candidate in ParseProductsXml(xmlContent))
                {
                    if (seenIds.Add(candidate.Id))
                    {
                        allCandidates.Add(candidate);
                    }
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                _log?.Warn("MctResolver", $"Failed to fetch/parse MCT catalog '{url}': {ex.Message}");
            }
        }

        return allCandidates;
    }

    public IReadOnlyList<ResolvedDownloadCandidate> ParseProductsXml(string xmlContent)
    {
        if (string.IsNullOrWhiteSpace(xmlContent))
        {
            return Array.Empty<ResolvedDownloadCandidate>();
        }

        XDocument doc;
        try
        {
            string trimmed = xmlContent.TrimStart('\uFEFF', '\u200B', ' ', '\t', '\r', '\n');
            doc = XDocument.Parse(trimmed);
        }
        catch (Exception ex)
        {
            _log?.Warn("MctResolver", $"Failed to parse MCT XML: {ex.Message}");
            return Array.Empty<ResolvedDownloadCandidate>();
        }

        var results = new List<ResolvedDownloadCandidate>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (XElement catalogEl in doc.Descendants().Where(e => e.Name.LocalName.Equals("Catalog", StringComparison.OrdinalIgnoreCase)))
        {
            string catalogVersion = GetAttrOrElement(catalogEl, "version", "Version", "Build") ?? string.Empty;

            var fileElements = catalogEl
                .Descendants()
                .Where(e => e.Name.LocalName.Equals("File", StringComparison.OrdinalIgnoreCase));

            foreach (XElement fileEl in fileElements)
            {
                string fileName = GetAttrOrElement(fileEl, "FileName", "Name") ?? string.Empty;
                string filePath = GetAttrOrElement(fileEl, "FilePath", "Url", "Uri") ?? string.Empty;
                if (string.IsNullOrWhiteSpace(filePath))
                {
                    continue;
                }

                string arch = NormalizeArchitecture(GetAttrOrElement(fileEl, "Architecture", "Arch") ?? InferArchFromName(fileName));
                string language = GetAttrOrElement(fileEl, "LanguageCode", "Language", "Lang") ?? "unknown";
                string edition = GetAttrOrElement(fileEl, "Edition", "Edition_DisplayName", "EditionDisplayName") ?? "Windows";
                string sizeRaw = GetAttrOrElement(fileEl, "Size", "FileSize") ?? "0";
                long sizeBytes = long.TryParse(sizeRaw, out long parsedSize) && parsedSize >= 0 ? parsedSize : 0;

                string? sha256 = NormalizeHash(GetAttrOrElement(fileEl, "Sha256", "SHA256Hash"), 64);
                string? sha1 = NormalizeHash(GetAttrOrElement(fileEl, "Sha1", "SHA1Hash", "Hash"), 40);
                string? md5 = NormalizeHash(GetAttrOrElement(fileEl, "Md5", "MD5Hash"), 32);

                string version = !string.IsNullOrWhiteSpace(catalogVersion) && !IsGenericManifestVersion(catalogVersion)
                    ? catalogVersion
                    : InferVersionFromPathOrName(fileName, filePath);

                IReadOnlyList<string> mirrors = BuildMirrorUrls(filePath);
                if (mirrors.Count == 0)
                {
                    continue;
                }

                string id = GetAttrOrElement(fileEl, "Id")
                    ?? $"mct-{arch}-{language}-{edition}-{fileName}".ToLowerInvariant().Replace(' ', '-');

                if (!seen.Add(id))
                {
                    id = $"{id}-{results.Count + 1}";
                    seen.Add(id);
                }

                string title = string.IsNullOrWhiteSpace(fileName)
                    ? $"{edition} ({arch} / {language})"
                    : $"{edition} ({arch} / {language}) - {fileName}";

                results.Add(new ResolvedDownloadCandidate(
                    Id: id,
                    Title: title,
                    Edition: edition,
                    Architecture: arch,
                    Language: language,
                    Version: version,
                    SourceKind: DownloadSourceKind.MctProductsXml,
                    ExpectedSizeBytes: sizeBytes,
                    ExpectedSha256: sha256,
                    ExpectedSha1: sha1,
                    ExpectedMd5: md5,
                    MirrorUrls: mirrors,
                    ProbedMirrors: Array.Empty<MirrorProbeResult>()));
            }
        }

        // Fallback if XML has <Files><File> directly without <Catalog> wrapper
        if (results.Count == 0)
        {
            foreach (XElement fileEl in doc.Descendants().Where(e => e.Name.LocalName.Equals("File", StringComparison.OrdinalIgnoreCase)))
            {
                string fileName = GetAttrOrElement(fileEl, "FileName", "Name") ?? string.Empty;
                string filePath = GetAttrOrElement(fileEl, "FilePath", "Url", "Uri") ?? string.Empty;
                if (string.IsNullOrWhiteSpace(filePath))
                {
                    continue;
                }

                string arch = NormalizeArchitecture(GetAttrOrElement(fileEl, "Architecture", "Arch") ?? InferArchFromName(fileName));
                string language = GetAttrOrElement(fileEl, "LanguageCode", "Language", "Lang") ?? "unknown";
                string edition = GetAttrOrElement(fileEl, "Edition", "Edition_DisplayName", "EditionDisplayName") ?? "Windows";
                long sizeBytes = long.TryParse(GetAttrOrElement(fileEl, "Size", "FileSize"), out long s) && s >= 0 ? s : 0;
                string? sha256 = NormalizeHash(GetAttrOrElement(fileEl, "Sha256", "SHA256Hash"), 64);
                string? sha1 = NormalizeHash(GetAttrOrElement(fileEl, "Sha1", "SHA1Hash", "Hash"), 40);
                string? md5 = NormalizeHash(GetAttrOrElement(fileEl, "Md5", "MD5Hash"), 32);
                IReadOnlyList<string> mirrors = BuildMirrorUrls(filePath);
                if (mirrors.Count == 0)
                {
                    continue;
                }

                string id = $"mct-{arch}-{language}-{edition}-{fileName}".ToLowerInvariant().Replace(' ', '-');
                if (!seen.Add(id))
                {
                    id = $"{id}-{results.Count + 1}";
                    seen.Add(id);
                }

                results.Add(new ResolvedDownloadCandidate(
                    Id: id,
                    Title: string.IsNullOrWhiteSpace(fileName) ? $"{edition} ({arch} / {language})" : $"{edition} ({arch} / {language}) - {fileName}",
                    Edition: edition,
                    Architecture: arch,
                    Language: language,
                    Version: InferVersionFromPathOrName(fileName, filePath),
                    SourceKind: DownloadSourceKind.MctProductsXml,
                    ExpectedSizeBytes: sizeBytes,
                    ExpectedSha256: sha256,
                    ExpectedSha1: sha1,
                    ExpectedMd5: md5,
                    MirrorUrls: mirrors,
                    ProbedMirrors: Array.Empty<MirrorProbeResult>()));
            }
        }

        return results;
    }

    internal static IReadOnlyList<string> BuildMirrorUrls(string primaryUrl)
    {
        var urls = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        void TryAdd(string candidate)
        {
            if (Uri.TryCreate(candidate.Trim(), UriKind.Absolute, out var uri) &&
                (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps) &&
                seen.Add(uri.AbsoluteUri))
            {
                urls.Add(uri.AbsoluteUri);
            }
        }

        if (!Uri.TryCreate(primaryUrl.Trim(), UriKind.Absolute, out var baseUri) ||
            (baseUri.Scheme != Uri.UriSchemeHttp && baseUri.Scheme != Uri.UriSchemeHttps))
        {
            return urls;
        }

        TryAdd(baseUri.AbsoluteUri);

        // Synthesize Global CDN <-> China Edge node mirror variants.
        string host = baseUri.Host.ToLowerInvariant();
        bool isFileStreamingService = baseUri.AbsolutePath.Contains("/filestreamingservice/", StringComparison.OrdinalIgnoreCase);

        if (host.Equals("software-static.download.prss.microsoft.com", StringComparison.OrdinalIgnoreCase))
        {
            TryAdd(ReplaceHost(baseUri, "software.download.prss.microsoft.com"));
            TryAdd(ReplaceHost(baseUri, "dl.delivery.mp.microsoft.com"));
        }
        else if (host.Equals("software.download.prss.microsoft.com", StringComparison.OrdinalIgnoreCase))
        {
            TryAdd(ReplaceHost(baseUri, "software-static.download.prss.microsoft.com"));
            TryAdd(ReplaceHost(baseUri, "dl.delivery.mp.microsoft.com"));
        }
        else if (host.Equals("dl.delivery.mp.microsoft.com", StringComparison.OrdinalIgnoreCase))
        {
            if (!isFileStreamingService)
            {
                TryAdd(ReplaceHost(baseUri, "tlu.dl.delivery.mp.microsoft.com"));
                if (baseUri.Scheme == Uri.UriSchemeHttp)
                {
                    TryAdd(ReplaceSchemeHttps(baseUri, "dl.delivery.mp.microsoft.com"));
                }

                TryAdd(ReplaceHost(baseUri, "software-static.download.prss.microsoft.com"));
                TryAdd(ReplaceHost(baseUri, "software.download.prss.microsoft.com"));
            }
        }
        else if (host.Equals("tlu.dl.delivery.mp.microsoft.com", StringComparison.OrdinalIgnoreCase))
        {
            TryAdd(ReplaceHost(baseUri, "dl.delivery.mp.microsoft.com"));
            if (!isFileStreamingService)
            {
                if (baseUri.Scheme == Uri.UriSchemeHttp)
                {
                    TryAdd(ReplaceSchemeHttps(baseUri, "dl.delivery.mp.microsoft.com"));
                }

                TryAdd(ReplaceHost(baseUri, "software.download.prss.microsoft.com"));
            }
        }

        return urls;
    }

    private static string ReplaceHost(Uri uri, string newHost)
    {
        var builder = new UriBuilder(uri) { Host = newHost };
        return builder.Uri.AbsoluteUri;
    }

    private static string ReplaceSchemeHttps(Uri uri, string newHost)
    {
        var builder = new UriBuilder(uri)
        {
            Scheme = Uri.UriSchemeHttps,
            Host = newHost,
            Port = -1
        };
        return builder.Uri.AbsoluteUri;
    }

    private async Task<string> ExtractProductsXmlFromCabAsync(byte[] cabBytes, CancellationToken ct)
    {
        string tmpRoot = Path.Combine(AppPaths.DefaultWorkspaceDir, "tmp");
        string workDir = Path.Combine(tmpRoot, $"mct_{Guid.NewGuid():N}");
        string extractDir = Path.Combine(workDir, "out");
        Directory.CreateDirectory(extractDir);

        string cabPath = Path.Combine(workDir, "products.cab");
        try
        {
            await File.WriteAllBytesAsync(cabPath, cabBytes, ct).ConfigureAwait(false);

            string expandExe = Path.Combine(Environment.SystemDirectory, "expand.exe");
            if (!File.Exists(expandExe))
            {
                expandExe = "expand.exe";
            }

            string args = $"-r \"{cabPath}\" -F:products.xml \"{extractDir}\"";
            int exitCode = await RunExpandAsync(expandExe, args, workDir, tmpRoot, ct).ConfigureAwait(false);

            string? xmlFile = FindExtractedXmlFile(extractDir);

            if (xmlFile is null)
            {
                args = $"-r \"{cabPath}\" -F:* \"{extractDir}\"";
                await RunExpandAsync(expandExe, args, workDir, tmpRoot, ct).ConfigureAwait(false);
                xmlFile = FindExtractedXmlFile(extractDir);
            }

            if (xmlFile is null)
            {
                args = $"\"{cabPath}\" \"{Path.Combine(extractDir, "products.xml")}\"";
                await RunExpandAsync(expandExe, args, workDir, tmpRoot, ct).ConfigureAwait(false);
                xmlFile = FindExtractedXmlFile(extractDir);
            }

            if (xmlFile is null || !File.Exists(xmlFile))
            {
                _log?.Warn("MctResolver", $"expand.exe did not extract products.xml from CAB payload (exit={exitCode}).");
                return string.Empty;
            }

            byte[] xmlBytes = await File.ReadAllBytesAsync(xmlFile, ct).ConfigureAwait(false);
            return DecodeXmlPayload(xmlBytes);
        }
        finally
        {
            try
            {
                if (Directory.Exists(workDir))
                {
                    Directory.Delete(workDir, recursive: true);
                }
            }
            catch
            {
                // Best effort cleanup of workspace tmp directory.
            }
        }
    }

    private static string? FindExtractedXmlFile(string extractDir)
    {
        if (!Directory.Exists(extractDir))
        {
            return null;
        }

        string? exact = Directory.EnumerateFiles(extractDir, "*.xml", SearchOption.AllDirectories)
            .FirstOrDefault(f => Path.GetFileName(f).Equals("products.xml", StringComparison.OrdinalIgnoreCase))
            ?? Directory.EnumerateFiles(extractDir, "*.xml", SearchOption.AllDirectories).FirstOrDefault();

        if (exact is not null)
        {
            return exact;
        }

        foreach (string file in Directory.EnumerateFiles(extractDir, "*", SearchOption.AllDirectories))
        {
            try
            {
                using var fs = File.OpenRead(file);
                byte[] head = new byte[Math.Min(128, (int)fs.Length)];
                int read = fs.Read(head, 0, head.Length);
                if (read > 0)
                {
                    string preview = DecodeXmlPayload(head[..read]);
                    if (preview.Contains("<MCT", StringComparison.OrdinalIgnoreCase) ||
                        preview.Contains("<?xml", StringComparison.OrdinalIgnoreCase))
                    {
                        return file;
                    }
                }
            }
            catch
            {
                // Ignore unreadable candidate.
            }
        }

        return null;
    }

    private async Task<int> RunExpandAsync(string expandExe, string args, string workDir, string tmpRoot, CancellationToken ct)
    {
        if (_processRunner is not null)
        {
            var result = await _processRunner.RunAsync(expandExe, args, workDir, useOemCodePage: true, ct: ct).ConfigureAwait(false);
            return result.ExitCode;
        }

        var psi = new ProcessStartInfo
        {
            FileName = expandExe,
            Arguments = args,
            WorkingDirectory = workDir,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        psi.Environment["TEMP"] = tmpRoot;
        psi.Environment["TMP"] = tmpRoot;

        using var proc = new Process { StartInfo = psi };
        if (!proc.Start())
        {
            return -1;
        }

        using var reg = ct.Register(() =>
        {
            try
            {
                if (!proc.HasExited)
                {
                    proc.Kill(entireProcessTree: true);
                }
            }
            catch
            {
                // Ignore kill errors on cancellation.
            }
        });

        await proc.WaitForExitAsync(ct).ConfigureAwait(false);
        return proc.ExitCode;
    }

    private static bool IsCabArchive(ReadOnlySpan<byte> payload)
    {
        return payload.Length >= 4 &&
               payload[0] == (byte)'M' &&
               payload[1] == (byte)'S' &&
               payload[2] == (byte)'C' &&
               payload[3] == (byte)'F';
    }

    private static string DecodeXmlPayload(byte[] bytes)
    {
        if (bytes.Length >= 2 && bytes[0] == 0xFF && bytes[1] == 0xFE)
        {
            return Encoding.Unicode.GetString(bytes, 2, bytes.Length - 2);
        }

        if (bytes.Length >= 2 && bytes[0] == 0xFE && bytes[1] == 0xFF)
        {
            return Encoding.BigEndianUnicode.GetString(bytes, 2, bytes.Length - 2);
        }

        if (bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF)
        {
            return Encoding.UTF8.GetString(bytes, 3, bytes.Length - 3);
        }

        return Encoding.UTF8.GetString(bytes);
    }

    private static string? GetAttrOrElement(XElement parent, params string[] names)
    {
        foreach (string name in names)
        {
            var attr = parent.Attributes()
                .FirstOrDefault(a => a.Name.LocalName.Equals(name, StringComparison.OrdinalIgnoreCase));
            if (attr is not null && !string.IsNullOrWhiteSpace(attr.Value))
            {
                return attr.Value.Trim();
            }

            var child = parent.Elements()
                .FirstOrDefault(e => e.Name.LocalName.Equals(name, StringComparison.OrdinalIgnoreCase));
            if (child is not null && !string.IsNullOrWhiteSpace(child.Value))
            {
                return child.Value.Trim();
            }
        }

        return null;
    }

    private static string? NormalizeHash(string? value, int expectedLength)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return null;
        }

        string cleaned = value.Trim().ToLowerInvariant();
        if (cleaned.Length != expectedLength)
        {
            return null;
        }

        foreach (char c in cleaned)
        {
            bool isHex = (c >= '0' && c <= '9') || (c >= 'a' && c <= 'f');
            if (!isHex)
            {
                return null;
            }
        }

        return cleaned;
    }

    private static string NormalizeArchitecture(string raw)
    {
        string lower = raw.Trim().ToLowerInvariant();
        return lower switch
        {
            "amd64" or "x64" or "64" or "x86_64" => "x64",
            "x86" or "i386" or "32" => "x86",
            "arm64" or "aarch64" => "arm64",
            _ => string.IsNullOrWhiteSpace(raw) ? "x64" : raw.Trim()
        };
    }

    private static string InferArchFromName(string fileName)
    {
        if (fileName.Contains("arm64", StringComparison.OrdinalIgnoreCase)) return "arm64";
        if (fileName.Contains("x86", StringComparison.OrdinalIgnoreCase)) return "x86";
        return "x64";
    }

    private static bool IsGenericManifestVersion(string version)
    {
        return global::System.Text.RegularExpressions.Regex.IsMatch(
            version.Trim(),
            @"^\d+(\.\d+)+$");
    }

    private static string InferVersionFromPathOrName(string fileName, string filePath)
    {
        string combined = $"{fileName} {filePath}";
        if (combined.Contains("26300", StringComparison.OrdinalIgnoreCase) || combined.Contains("26H2", StringComparison.OrdinalIgnoreCase)) return "26H2";
        if (combined.Contains("26200", StringComparison.OrdinalIgnoreCase) || combined.Contains("25H2", StringComparison.OrdinalIgnoreCase)) return "25H2";
        if (combined.Contains("26100", StringComparison.OrdinalIgnoreCase) || combined.Contains("24H2", StringComparison.OrdinalIgnoreCase)) return "24H2";
        if (combined.Contains("22631", StringComparison.OrdinalIgnoreCase) || combined.Contains("23H2", StringComparison.OrdinalIgnoreCase)) return "23H2";
        if (combined.Contains("22621", StringComparison.OrdinalIgnoreCase)) return "22H2 (Win11)";
        if (combined.Contains("19045", StringComparison.OrdinalIgnoreCase) || combined.Contains("22H2", StringComparison.OrdinalIgnoreCase)) return "22H2";
        return "MCT";
    }

    private static HttpClient CreateSharedHttpClient()
    {
        var handler = new SocketsHttpHandler
        {
            AllowAutoRedirect = true,
            MaxAutomaticRedirections = 10,
            ConnectTimeout = TimeSpan.FromSeconds(10),
            PooledConnectionLifetime = TimeSpan.FromMinutes(5)
        };
        return new HttpClient(handler)
        {
            Timeout = TimeSpan.FromSeconds(30)
        };
    }
}
