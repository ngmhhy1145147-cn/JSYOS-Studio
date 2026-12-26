using System.IO.Compression;
using System.Security.Cryptography;
using JsyOs.Core.Abstractions;
using JsyOs.Core.Models;

namespace JsyOs.System.Services;

public sealed class ExternalToolManager(
    ISettingsService settingsService,
    IProcessRunner runner,
    ILogService log,
    HttpClient? httpClient = null,
    string? toolsDirectoryOverride = null,
    Func<ExternalToolKind, string?>? expectedSha256Resolver = null) : IExternalToolManager
{
    private const long MaxPortableZipBytes = 128L * 1024 * 1024;
    private const long MaxExtractedUncompressedBytes = 256L * 1024 * 1024;

    private readonly string _toolsDir = string.IsNullOrWhiteSpace(toolsDirectoryOverride)
        ? AppPaths.ToolsDir
        : Path.GetFullPath(toolsDirectoryOverride);
    private readonly Func<ExternalToolKind, string?> _expectedSha256Resolver =
        expectedSha256Resolver ?? GetPinnedSha256;

    public async Task<IReadOnlyList<ExternalToolStatus>> DetectAllAsync(CancellationToken ct = default)
    {
        ExternalToolKind[] kinds =
        {
            ExternalToolKind.Aria2c,
            ExternalToolKind.WimlibImagex,
            ExternalToolKind.QemuSystemX86_64
        };

        var results = new List<ExternalToolStatus>(kinds.Length);
        foreach (ExternalToolKind kind in kinds)
        {
            results.Add(await DetectToolAsync(kind, ct).ConfigureAwait(false));
        }

        return results;
    }

    public async Task<ExternalToolStatus> DetectToolAsync(ExternalToolKind tool, CancellationToken ct = default)
    {
        ToolMetadata meta = GetMetadata(tool);
        AppSettings settings = settingsService.Current;

        string? configuredPath = tool switch
        {
            ExternalToolKind.Aria2c => settings.Aria2Path,
            ExternalToolKind.WimlibImagex => settings.WimlibPath,
            ExternalToolKind.QemuSystemX86_64 => settings.QemuPath,
            _ => null
        };

        (string? resolvedPath, string sourceHint) = FindExecutable(meta, configuredPath);

        if (resolvedPath is null)
        {
            return new ExternalToolStatus(
                Tool: tool,
                ExecutableName: meta.ExecutableName,
                IsAvailable: false,
                ResolvedPath: null,
                VersionText: null,
                SourceHint: "NotFound",
                DownloadGuidanceUrl: meta.GuidanceUrl);
        }

        string? versionText = await ProbeVersionAsync(resolvedPath, meta.VersionArgs, ct).ConfigureAwait(false);
        return new ExternalToolStatus(
            Tool: tool,
            ExecutableName: meta.ExecutableName,
            IsAvailable: true,
            ResolvedPath: resolvedPath,
            VersionText: versionText,
            SourceHint: sourceHint,
            DownloadGuidanceUrl: meta.GuidanceUrl);
    }

    public async Task<OperationResult> InstallOrGuideToolAsync(ExternalToolKind tool, CancellationToken ct = default)
    {
        ExternalToolStatus existing = await DetectToolAsync(tool, ct).ConfigureAwait(false);
        if (existing.IsAvailable && !string.IsNullOrWhiteSpace(existing.ResolvedPath))
        {
            return new OperationResult(
                Success: true,
                Summary: $"已检测到 {existing.ExecutableName}: {existing.ResolvedPath}",
                ExecutedCommands: Array.Empty<string>(),
                ProducedArtifacts: new[] { existing.ResolvedPath });
        }

        ToolMetadata meta = GetMetadata(tool);
        if (string.IsNullOrWhiteSpace(meta.PortableZipUrl))
        {
            return new OperationResult(
                Success: false,
                Summary: $"{meta.ExecutableName} 需手动下载安装。请从官方站点获取并将可执行文件放入 {_toolsDir}\\{meta.SubFolder} 或在设置中指定路径。",
                ExecutedCommands: Array.Empty<string>(),
                ProducedArtifacts: Array.Empty<string>(),
                ErrorDetail: $"DownloadGuidanceUrl: {meta.GuidanceUrl}");
        }

        string tmpDir = Path.Combine(AppPaths.DefaultWorkspaceDir, "tmp");
        Directory.CreateDirectory(tmpDir);
        string zipPath = Path.Combine(tmpDir, $"{meta.SubFolder}_{Guid.NewGuid():N}.zip");
        string extractDir = Path.Combine(_toolsDir, meta.SubFolder);
        Directory.CreateDirectory(extractDir);

        var executed = new List<string>();
        try
        {
            using HttpClient? ownedClient = httpClient is null ? new HttpClient { Timeout = TimeSpan.FromSeconds(45) } : null;
            HttpClient client = httpClient ?? ownedClient!;

            log.Info("ExternalToolManager", $"Downloading {meta.ExecutableName} from {meta.PortableZipUrl}");
            using HttpResponseMessage resp = await client.GetAsync(meta.PortableZipUrl, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
            executed.Add($"GET {meta.PortableZipUrl} -> {(int)resp.StatusCode}");

            if (!resp.IsSuccessStatusCode)
            {
                return new OperationResult(
                    Success: false,
                    Summary: $"自动下载 {meta.ExecutableName} 失败 (HTTP {(int)resp.StatusCode})，请手动访问 {meta.GuidanceUrl} 下载并解压到 {extractDir}。",
                    ExecutedCommands: executed,
                    ProducedArtifacts: Array.Empty<string>(),
                    ErrorDetail: $"HTTP {(int)resp.StatusCode} {resp.ReasonPhrase}");
            }

            if (resp.Content.Headers.ContentLength is > MaxPortableZipBytes)
            {
                return new OperationResult(
                    Success: false,
                    Summary: $"安全拦截：{meta.ExecutableName} 压缩包体积超出安全上限 ({MaxPortableZipBytes / (1024 * 1024)} MB)。",
                    ExecutedCommands: executed,
                    ProducedArtifacts: Array.Empty<string>(),
                    ErrorDetail: "ZipSizeLimitExceeded");
            }

            await using (var remoteStream = await resp.Content.ReadAsStreamAsync(ct).ConfigureAwait(false))
            await using (var fs = new FileStream(zipPath, FileMode.Create, FileAccess.Write, FileShare.None, 81920, useAsync: true))
            {
                byte[] buffer = new byte[81920];
                long totalCopied = 0;
                int read;
                while ((read = await remoteStream.ReadAsync(buffer, ct).ConfigureAwait(false)) > 0)
                {
                    totalCopied += read;
                    if (totalCopied > MaxPortableZipBytes)
                    {
                        return new OperationResult(
                            Success: false,
                            Summary: $"安全拦截：{meta.ExecutableName} 下载流超出安全上限 ({MaxPortableZipBytes / (1024 * 1024)} MB)，已中止。",
                            ExecutedCommands: executed,
                            ProducedArtifacts: Array.Empty<string>(),
                            ErrorDetail: "ZipSizeLimitExceeded");
                    }

                    await fs.WriteAsync(buffer.AsMemory(0, read), ct).ConfigureAwait(false);
                }
            }

            string? expectedSha256 = _expectedSha256Resolver(tool);
            if (!string.IsNullOrWhiteSpace(expectedSha256))
            {
                string actualSha256 = await ComputeSha256HexAsync(zipPath, ct).ConfigureAwait(false);
                if (!string.Equals(actualSha256, expectedSha256.Trim(), StringComparison.OrdinalIgnoreCase))
                {
                    log.Error("ExternalToolManager", $"SHA-256 mismatch for {meta.ExecutableName}: expected {expectedSha256}, actual {actualSha256}");
                    return new OperationResult(
                        Success: false,
                        Summary: $"安全拦截：{meta.ExecutableName} 压缩包 SHA-256 校验失败，已拒绝解压。",
                        ExecutedCommands: executed,
                        ProducedArtifacts: Array.Empty<string>(),
                        ErrorDetail: $"Sha256Mismatch: expected {expectedSha256}, actual {actualSha256}");
                }
            }

            ExtractZipSafely(zipPath, extractDir);
            executed.Add($"Extract-Zip \"{zipPath}\" -> \"{extractDir}\"");

            ExternalToolStatus refreshed = await DetectToolAsync(tool, ct).ConfigureAwait(false);
            if (refreshed.IsAvailable && !string.IsNullOrWhiteSpace(refreshed.ResolvedPath))
            {
                return new OperationResult(
                    Success: true,
                    Summary: $"已下载并就绪 {meta.ExecutableName}: {refreshed.ResolvedPath}",
                    ExecutedCommands: executed,
                    ProducedArtifacts: new[] { refreshed.ResolvedPath });
            }

            return new OperationResult(
                Success: false,
                Summary: $"已解压压缩包到 {extractDir}，但未找到 {meta.ExecutableName}，请检查压缩包结构或手动指定路径。",
                ExecutedCommands: executed,
                ProducedArtifacts: Array.Empty<string>());
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            log.Warn("ExternalToolManager", $"On-demand download for {meta.ExecutableName} failed: {ex.Message}");
            return new OperationResult(
                Success: false,
                Summary: $"无法自动下载 {meta.ExecutableName}（{ex.Message}）。请手动访问 {meta.GuidanceUrl} 下载并放入 {extractDir}。",
                ExecutedCommands: executed,
                ProducedArtifacts: Array.Empty<string>(),
                ErrorDetail: ex.Message);
        }
        finally
        {
            try
            {
                if (File.Exists(zipPath))
                {
                    File.Delete(zipPath);
                }
            }
            catch
            {
                // Best-effort temp archive cleanup.
            }
        }
    }

    private (string? Path, string SourceHint) FindExecutable(ToolMetadata meta, string? configuredPath)
    {
        // 1. Explicit AppSettings path
        if (!string.IsNullOrWhiteSpace(configuredPath))
        {
            string expanded = Environment.ExpandEnvironmentVariables(configuredPath.Trim());
            if (File.Exists(expanded))
            {
                return (Path.GetFullPath(expanded), "AppSettings");
            }

            if (Directory.Exists(expanded))
            {
                string? inDir = FindInDirectoryShallow(expanded, meta.ExecutableName, maxDepth: 2);
                if (inDir is not null)
                {
                    return (inDir, "AppSettings");
                }
            }
        }

        // 2. AppPaths.ToolsDir (portable tools directory)
        if (Directory.Exists(_toolsDir))
        {
            string? inTools = FindInDirectoryShallow(_toolsDir, meta.ExecutableName, maxDepth: 3);
            if (inTools is not null)
            {
                return (inTools, "ToolsDir");
            }
        }

        // 3. AppContext.BaseDirectory\tools
        string baseTools = Path.Combine(AppContext.BaseDirectory, "tools");
        if (Directory.Exists(baseTools) && !string.Equals(Path.GetFullPath(baseTools), _toolsDir, StringComparison.OrdinalIgnoreCase))
        {
            string? inBaseTools = FindInDirectoryShallow(baseTools, meta.ExecutableName, maxDepth: 3);
            if (inBaseTools is not null)
            {
                return (inBaseTools, "BaseDirectory\\tools");
            }
        }

        // 4. %PATH%
        string? pathEnv = Environment.GetEnvironmentVariable("PATH");
        if (!string.IsNullOrWhiteSpace(pathEnv))
        {
            foreach (string segment in pathEnv.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
            {
                string dir = segment.Trim().Trim('"');
                if (string.IsNullOrWhiteSpace(dir)) continue;
                try
                {
                    string candidate = Path.Combine(dir, meta.ExecutableName);
                    if (File.Exists(candidate))
                    {
                        return (Path.GetFullPath(candidate), "PATH");
                    }
                }
                catch
                {
                    // Skip malformed PATH entries.
                }
            }
        }

        // 5. Known local install directories
        foreach (string knownDir in meta.KnownLocalRoots)
        {
            string expandedDir = Environment.ExpandEnvironmentVariables(knownDir);
            if (!Directory.Exists(expandedDir)) continue;

            string? hit = FindInDirectoryShallow(expandedDir, meta.ExecutableName, maxDepth: 3);
            if (hit is not null)
            {
                return (hit, "KnownLocalPath");
            }
        }

        return (null, "NotFound");
    }

    private static string? FindInDirectoryShallow(string rootDir, string fileName, int maxDepth)
    {
        if (maxDepth < 0 || !Directory.Exists(rootDir))
        {
            return null;
        }

        try
        {
            string direct = Path.Combine(rootDir, fileName);
            if (File.Exists(direct))
            {
                return Path.GetFullPath(direct);
            }

            if (maxDepth == 0)
            {
                return null;
            }

            foreach (string subDir in Directory.EnumerateDirectories(rootDir))
            {
                string? found = FindInDirectoryShallow(subDir, fileName, maxDepth - 1);
                if (found is not null)
                {
                    return found;
                }
            }
        }
        catch
        {
            // Ignore unauthorized or inaccessible folders.
        }

        return null;
    }

    private async Task<string?> ProbeVersionAsync(string exePath, string versionArgs, CancellationToken ct)
    {
        try
        {
            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeoutCts.CancelAfter(TimeSpan.FromSeconds(4));

            ProcessResult res = await runner.RunAsync(exePath, versionArgs, useOemCodePage: false, ct: timeoutCts.Token).ConfigureAwait(false);
            string raw = string.IsNullOrWhiteSpace(res.StandardOutput) ? res.StandardError : res.StandardOutput;
            string? firstLine = raw.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries).FirstOrDefault()?.Trim();
            return string.IsNullOrWhiteSpace(firstLine) ? null : firstLine;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            log.Warn("ExternalToolManager", $"Version probe skipped for {exePath}: {ex.Message}");
            return null;
        }
    }

    private static string? GetPinnedSha256(ExternalToolKind tool) => tool switch
    {
        ExternalToolKind.Aria2c => "67d015301eef0b612191212d564c5bb0a14b5b9c4796b76454276a4d28d9b288",
        ExternalToolKind.WimlibImagex => "6d99e242bfbc6d36fc987d433d63772180551b7f2d8de43e9561535a3e2c16d8",
        _ => null
    };

    private static async Task<string> ComputeSha256HexAsync(string filePath, CancellationToken ct)
    {
        await using var fs = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.Read, 81920, useAsync: true);
        byte[] hash = await SHA256.HashDataAsync(fs, ct).ConfigureAwait(false);
        return Convert.ToHexString(hash).ToLowerInvariant();
    }

    private static void ExtractZipSafely(string zipPath, string extractDir)
    {
        string fullExtractRoot = Path.GetFullPath(extractDir);
        string extractRootWithSep = fullExtractRoot.EndsWith(Path.DirectorySeparatorChar)
            ? fullExtractRoot
            : fullExtractRoot + Path.DirectorySeparatorChar;

        using ZipArchive archive = ZipFile.OpenRead(zipPath);
        long totalUncompressed = 0;

        // Pass 1: Validate every entry for ZipSlip traversal and uncompressed size limits before writing anything
        var validated = new List<(ZipArchiveEntry Entry, string DestPath, bool IsDirectory)>(archive.Entries.Count);
        foreach (ZipArchiveEntry entry in archive.Entries)
        {
            if (string.IsNullOrWhiteSpace(entry.FullName) ||
                Path.IsPathRooted(entry.FullName) ||
                entry.FullName.Contains(':'))
            {
                throw new InvalidDataException($"Zip entry contains unsafe rooted path: {entry.FullName}");
            }

            string normalizedRel = entry.FullName.Replace('/', Path.DirectorySeparatorChar);
            bool isDir = normalizedRel.EndsWith(Path.DirectorySeparatorChar) && string.IsNullOrEmpty(entry.Name);
            string combined = Path.GetFullPath(Path.Combine(fullExtractRoot, normalizedRel.TrimEnd(Path.DirectorySeparatorChar)));

            bool isExactRoot = isDir && string.Equals(combined, fullExtractRoot, StringComparison.OrdinalIgnoreCase);
            if (!isExactRoot && !combined.StartsWith(extractRootWithSep, StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidDataException($"ZipSlip path traversal blocked: {entry.FullName}");
            }

            if (!isDir)
            {
                totalUncompressed += Math.Max(0, entry.Length);
                if (totalUncompressed > MaxExtractedUncompressedBytes)
                {
                    throw new InvalidDataException($"Uncompressed archive size exceeds safety cap ({MaxExtractedUncompressedBytes / (1024 * 1024)} MB).");
                }
            }

            validated.Add((entry, combined, isDir));
        }

        // Pass 2: Extract validated entries
        foreach ((ZipArchiveEntry entry, string destPath, bool isDir) in validated)
        {
            if (isDir)
            {
                Directory.CreateDirectory(destPath);
                continue;
            }

            string? parent = Path.GetDirectoryName(destPath);
            if (!string.IsNullOrEmpty(parent))
            {
                Directory.CreateDirectory(parent);
            }

            using Stream src = entry.Open();
            using var dst = new FileStream(destPath, FileMode.Create, FileAccess.Write, FileShare.None, 81920);
            src.CopyTo(dst);
        }
    }

    private static ToolMetadata GetMetadata(ExternalToolKind tool) => tool switch
    {
        ExternalToolKind.Aria2c => new ToolMetadata(
            ExecutableName: "aria2c.exe",
            SubFolder: "aria2",
            VersionArgs: "--version",
            GuidanceUrl: "https://github.com/aria2/aria2/releases/latest",
            PortableZipUrl: "https://github.com/aria2/aria2/releases/download/release-1.37.0/aria2-1.37.0-win-64bit-build1.zip",
            KnownLocalRoots: new[]
            {
                @"%USERPROFILE%\.local\aria2",
                @"%ProgramFiles%\aria2",
                @"%LOCALAPPDATA%\Programs\aria2"
            }),
        ExternalToolKind.WimlibImagex => new ToolMetadata(
            ExecutableName: "wimlib-imagex.exe",
            SubFolder: "wimlib",
            VersionArgs: "--version",
            GuidanceUrl: "https://wimlib.net/downloads/",
            PortableZipUrl: "https://wimlib.net/downloads/wimlib-1.14.4-windows-x86_64-bin.zip",
            KnownLocalRoots: new[]
            {
                @"%ProgramFiles%\wimlib",
                @"%USERPROFILE%\.local\wimlib",
                @"%LOCALAPPDATA%\Programs\wimlib"
            }),
        ExternalToolKind.QemuSystemX86_64 => new ToolMetadata(
            ExecutableName: "qemu-system-x86_64.exe",
            SubFolder: "qemu",
            VersionArgs: "--version",
            GuidanceUrl: "https://qemu.weilnetz.de/w64/",
            PortableZipUrl: null,
            KnownLocalRoots: new[]
            {
                @"%ProgramFiles%\qemu",
                @"%ProgramFiles(x86)%\qemu",
                @"%USERPROFILE%\.local\qemu"
            }),
        _ => throw new ArgumentOutOfRangeException(nameof(tool), tool, "Unknown external tool.")
    };

    private sealed record ToolMetadata(
        string ExecutableName,
        string SubFolder,
        string VersionArgs,
        string GuidanceUrl,
        string? PortableZipUrl,
        IReadOnlyList<string> KnownLocalRoots);
}
