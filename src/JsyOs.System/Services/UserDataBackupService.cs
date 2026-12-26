using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using JsyOs.Core.Abstractions;
using JsyOs.Core.Models;

namespace JsyOs.System.Services;

public sealed class UserDataBackupService(ILogService log) : IUserDataBackupService
{
    private const string ManifestFileName = "backup_manifest.json";

    public async Task<OperationResult> BackupAsync(
        UserDataSelection selection,
        bool dryRun,
        IProgress<OperationProgress>? progress = null,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(selection.BackupRootDirectory))
        {
            return new OperationResult(false, "未指定用户数据备份根目录。", Array.Empty<string>(), Array.Empty<string>());
        }

        string backupRoot = Path.GetFullPath(selection.BackupRootDirectory);
        var sources = CollectSourceRoots(selection);
        if (sources.Count == 0)
        {
            return new OperationResult(false, "未选择任何有效且存在的用户目录。", Array.Empty<string>(), Array.Empty<string>());
        }

        progress?.Report(new OperationProgress("扫描待备份文件", 5, "Enumerating selected user directories..."));

        var itemsToCopy = new List<(string SubKey, string SourceRoot, string SourceFile, string RelativePath, long Length)>();
        await Task.Run(() =>
        {
            foreach ((string subKey, string rootPath) in sources)
            {
                ct.ThrowIfCancellationRequested();
                EnumerateFilesSafe(rootPath, rootPath, subKey, backupRoot, itemsToCopy, ct);
            }
        }, ct).ConfigureAwait(false);

        if (dryRun)
        {
            long totalBytes = itemsToCopy.Sum(i => i.Length);
            progress?.Report(new OperationProgress("模拟演练完成 (Dry-Run)", 100, $"Found {itemsToCopy.Count} files."));
            return new OperationResult(
                Success: true,
                Summary: $"[Dry-Run] 扫描完成: 共发现 {itemsToCopy.Count} 个文件（{totalBytes / (1024.0 * 1024.0):F2} MB），目标目录 {backupRoot}。",
                ExecutedCommands: new[] { $"Scan {sources.Count} directories -> {backupRoot}" },
                ProducedArtifacts: Array.Empty<string>());
        }

        Directory.CreateDirectory(backupRoot);

        var manifestEntries = new List<BackupFileEntry>(itemsToCopy.Count);
        var artifacts = new List<string>();
        int totalFiles = Math.Max(1, itemsToCopy.Count);

        for (int i = 0; i < itemsToCopy.Count; i++)
        {
            ct.ThrowIfCancellationRequested();
            var item = itemsToCopy[i];
            string backupRelPath = Path.Combine(item.SubKey, item.RelativePath);
            string destFile = Path.Combine(backupRoot, backupRelPath);

            string? destDir = Path.GetDirectoryName(destFile);
            if (!string.IsNullOrEmpty(destDir))
            {
                Directory.CreateDirectory(destDir);
            }

            if (File.Exists(destFile) && !selection.OverwriteExisting)
            {
                string existingHash = await ComputeSha256Async(destFile, ct).ConfigureAwait(false);
                manifestEntries.Add(new BackupFileEntry(
                    item.SubKey,
                    item.RelativePath,
                    backupRelPath,
                    new FileInfo(destFile).Length,
                    existingHash));
            }
            else
            {
                await CopyFileAsync(item.SourceFile, destFile, ct).ConfigureAwait(false);
                string hash = await ComputeSha256Async(destFile, ct).ConfigureAwait(false);
                manifestEntries.Add(new BackupFileEntry(
                    item.SubKey,
                    item.RelativePath,
                    backupRelPath,
                    item.Length,
                    hash));
            }

            double pct = 10 + (85.0 * (i + 1) / totalFiles);
            if (i % 5 == 0 || i == itemsToCopy.Count - 1)
            {
                progress?.Report(new OperationProgress("正在备份用户文件", pct, $"[{i + 1}/{itemsToCopy.Count}] {item.RelativePath}"));
            }
        }

        var manifest = new BackupManifest(
            CreatedUtc: DateTime.UtcNow,
            Sources: sources.ToDictionary(s => s.SubKey, s => s.RootPath, StringComparer.OrdinalIgnoreCase),
            Files: manifestEntries);

        string manifestPath = Path.Combine(backupRoot, ManifestFileName);
        await File.WriteAllTextAsync(
            manifestPath,
            JsonSerializer.Serialize(manifest, new JsonSerializerOptions { WriteIndented = true }),
            new UTF8Encoding(false),
            ct).ConfigureAwait(false);

        artifacts.Add(manifestPath);
        log.Info("UserDataBackupService", $"Backed up {manifestEntries.Count} files to {backupRoot}");
        progress?.Report(new OperationProgress("完成", 100, $"Backup finished ({manifestEntries.Count} files)."));

        return new OperationResult(
            Success: true,
            Summary: $"用户数据备份完成：共备份 {manifestEntries.Count} 个文件并生成 SHA-256 校验清单 {manifestPath}。",
            ExecutedCommands: new[] { $"Backup {manifestEntries.Count} files -> {backupRoot}" },
            ProducedArtifacts: artifacts);
    }

    public async Task<OperationResult> RestoreAsync(
        string backupRootDirectory,
        string? customRestoreRoot = null,
        bool overwriteExisting = true,
        bool dryRun = false,
        IProgress<OperationProgress>? progress = null,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(backupRootDirectory))
        {
            return new OperationResult(false, "未指定用户数据备份目录。", Array.Empty<string>(), Array.Empty<string>());
        }

        string backupRoot = Path.GetFullPath(backupRootDirectory);
        string backupRootWithSep = EnsureTrailingSeparator(backupRoot);
        string manifestPath = Path.Combine(backupRoot, ManifestFileName);
        if (!File.Exists(manifestPath))
        {
            return new OperationResult(false, $"未找到备份校验清单: {manifestPath}", Array.Empty<string>(), Array.Empty<string>());
        }

        string json = await File.ReadAllTextAsync(manifestPath, Encoding.UTF8, ct).ConfigureAwait(false);
        BackupManifest? manifest = JsonSerializer.Deserialize<BackupManifest>(json);
        if (manifest is null || manifest.Files is null || manifest.Sources is null)
        {
            return new OperationResult(false, "备份清单 JSON 格式无效。", Array.Empty<string>(), Array.Empty<string>());
        }

        string? normalizedCustomRoot = string.IsNullOrWhiteSpace(customRestoreRoot)
            ? null
            : Path.GetFullPath(customRestoreRoot);
        string? customRootWithSep = normalizedCustomRoot is null
            ? null
            : EnsureTrailingSeparator(normalizedCustomRoot);

        if (dryRun)
        {
            progress?.Report(new OperationProgress("模拟演练完成 (Dry-Run)", 100, $"Planned restore of {manifest.Files.Count} files."));
            return new OperationResult(
                Success: true,
                Summary: $"[Dry-Run] 校验清单读取成功，计划还原 {manifest.Files.Count} 个文件到 {(normalizedCustomRoot ?? "原始用户目录")}。",
                ExecutedCommands: new[] { $"Restore {manifest.Files.Count} files from {manifestPath}" },
                ProducedArtifacts: Array.Empty<string>());
        }

        int restoredCount = 0;
        int skippedCount = 0;
        int totalFiles = Math.Max(1, manifest.Files.Count);
        var restoredSamples = new List<string>();

        for (int i = 0; i < manifest.Files.Count; i++)
        {
            ct.ThrowIfCancellationRequested();
            BackupFileEntry entry = manifest.Files[i];

            if (!TryResolveContainedRelativePath(backupRoot, backupRootWithSep, entry.BackupRelativePath, out string srcFile))
            {
                return new OperationResult(
                    false,
                    $"安全拦截：备份清单包含非法或越界的源路径 ({entry.BackupRelativePath})。",
                    Array.Empty<string>(),
                    restoredSamples,
                    "ManifestPathTraversal");
            }

            if (!File.Exists(srcFile))
            {
                return new OperationResult(false, $"备份文件缺失: {srcFile}", Array.Empty<string>(), restoredSamples);
            }

            if (!IsSafeSingleSegmentKey(entry.SubKey))
            {
                return new OperationResult(
                    false,
                    $"安全拦截：备份清单包含非法的源标识 ({entry.SubKey})。",
                    Array.Empty<string>(),
                    restoredSamples,
                    "InvalidManifestSubKey");
            }

            string targetBaseDir;
            if (normalizedCustomRoot is not null)
            {
                if (!TryResolveContainedRelativePath(normalizedCustomRoot, customRootWithSep!, entry.SubKey, out targetBaseDir))
                {
                    return new OperationResult(
                        false,
                        $"安全拦截：目标子目录超出还原根目录 ({entry.SubKey})。",
                        Array.Empty<string>(),
                        restoredSamples,
                        "ManifestPathTraversal");
                }
            }
            else if (manifest.Sources.TryGetValue(entry.SubKey, out string? originalRoot) &&
                     !string.IsNullOrWhiteSpace(originalRoot) &&
                     Path.IsPathRooted(originalRoot))
            {
                try
                {
                    targetBaseDir = Path.GetFullPath(originalRoot);
                }
                catch
                {
                    return new OperationResult(
                        false,
                        $"安全拦截：备份清单中原始目标路径无效 ({originalRoot})。",
                        Array.Empty<string>(),
                        restoredSamples,
                        "InvalidSourceRoot");
                }
            }
            else
            {
                return new OperationResult(false, $"无法解析条目 {entry.SubKey} 的原始目标路径，请指定自定义还原目录。", Array.Empty<string>(), restoredSamples);
            }

            string targetBaseWithSep = EnsureTrailingSeparator(targetBaseDir);
            if (!TryResolveContainedRelativePath(targetBaseDir, targetBaseWithSep, entry.RelativePath, out string destFile))
            {
                return new OperationResult(
                    false,
                    $"安全拦截：备份清单包含非法或越界的目标路径 ({entry.RelativePath})。",
                    Array.Empty<string>(),
                    restoredSamples,
                    "ManifestPathTraversal");
            }

            if (File.Exists(destFile) && !overwriteExisting)
            {
                skippedCount++;
                continue;
            }

            string? destDir = Path.GetDirectoryName(destFile);
            if (!string.IsNullOrEmpty(destDir))
            {
                Directory.CreateDirectory(destDir);
            }

            await CopyFileAsync(srcFile, destFile, ct).ConfigureAwait(false);
            string actualHash = await ComputeSha256Async(destFile, ct).ConfigureAwait(false);
            if (!string.Equals(actualHash, entry.Sha256, StringComparison.OrdinalIgnoreCase))
            {
                return new OperationResult(
                    false,
                    $"还原后 SHA-256 校验失败: {destFile} (期望 {entry.Sha256}, 实际 {actualHash})",
                    Array.Empty<string>(),
                    restoredSamples);
            }

            restoredCount++;
            if (restoredSamples.Count < 20)
            {
                restoredSamples.Add(destFile);
            }

            double pct = 10 + (88.0 * (i + 1) / totalFiles);
            if (i % 5 == 0 || i == manifest.Files.Count - 1)
            {
                progress?.Report(new OperationProgress("正在还原并校验文件", pct, $"[{i + 1}/{manifest.Files.Count}] {entry.RelativePath}"));
            }
        }

        log.Info("UserDataBackupService", $"Restored {restoredCount} files (skipped {skippedCount}) from {backupRoot}");
        progress?.Report(new OperationProgress("完成", 100, $"Restored {restoredCount} files with SHA-256 verified."));

        return new OperationResult(
            Success: true,
            Summary: $"用户数据还原完成：成功还原并校验 {restoredCount} 个文件（跳过已存在 {skippedCount} 个）。",
            ExecutedCommands: new[] { $"Restore & verify SHA-256 from {manifestPath}" },
            ProducedArtifacts: restoredSamples);
    }

    private static List<(string SubKey, string RootPath)> CollectSourceRoots(UserDataSelection selection)
    {
        var list = new List<(string SubKey, string RootPath)>();
        var seenPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        void TryAdd(string subKey, string? path)
        {
            if (string.IsNullOrWhiteSpace(path) || !Directory.Exists(path))
            {
                return;
            }

            string full = Path.GetFullPath(path);
            if (seenPaths.Add(full))
            {
                list.Add((subKey, full));
            }
        }

        if (selection.IncludeDocuments)
        {
            TryAdd("Documents", Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments));
        }

        if (selection.IncludeDesktop)
        {
            TryAdd("Desktop", Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory));
        }

        if (selection.IncludePublicDesktop)
        {
            TryAdd("PublicDesktop", Environment.GetFolderPath(Environment.SpecialFolder.CommonDesktopDirectory));
        }

        if (selection.IncludeFavorites)
        {
            TryAdd("Favorites", Environment.GetFolderPath(Environment.SpecialFolder.Favorites));
        }

        int extraIdx = 0;
        foreach (string extra in selection.ExtraDirectories)
        {
            if (string.IsNullOrWhiteSpace(extra) || !Directory.Exists(extra))
            {
                continue;
            }

            string full = Path.GetFullPath(extra);
            string folderName = new DirectoryInfo(full).Name;
            string safeName = string.Concat(folderName.Select(c => Path.GetInvalidFileNameChars().Contains(c) ? '_' : c));
            if (string.IsNullOrWhiteSpace(safeName))
            {
                safeName = "Dir";
            }

            TryAdd($"Extra_{extraIdx++}_{safeName}", full);
        }

        return list;
    }

    private void EnumerateFilesSafe(
        string rootPath,
        string currentDir,
        string subKey,
        string backupRoot,
        List<(string SubKey, string SourceRoot, string SourceFile, string RelativePath, long Length)> output,
        CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();

        // Prevent infinite recursion if BackupRootDirectory happens to reside inside a source directory
        string fullCurrent = Path.GetFullPath(currentDir);
        if (string.Equals(fullCurrent.TrimEnd('\\'), backupRoot.TrimEnd('\\'), StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        try
        {
            foreach (string file in Directory.EnumerateFiles(currentDir))
            {
                ct.ThrowIfCancellationRequested();
                try
                {
                    var fi = new FileInfo(file);
                    if ((fi.Attributes & FileAttributes.ReparsePoint) != 0)
                    {
                        continue;
                    }

                    string rel = Path.GetRelativePath(rootPath, file);
                    output.Add((subKey, rootPath, file, rel, fi.Length));
                }
                catch (Exception ex) when (ex is UnauthorizedAccessException or IOException)
                {
                    log.Warn("UserDataBackupService", $"Skipped inaccessible file {file}: {ex.Message}");
                }
            }

            foreach (string dir in Directory.EnumerateDirectories(currentDir))
            {
                ct.ThrowIfCancellationRequested();
                try
                {
                    var di = new DirectoryInfo(dir);
                    if ((di.Attributes & FileAttributes.ReparsePoint) != 0)
                    {
                        continue;
                    }

                    EnumerateFilesSafe(rootPath, dir, subKey, backupRoot, output, ct);
                }
                catch (Exception ex) when (ex is UnauthorizedAccessException or IOException)
                {
                    log.Warn("UserDataBackupService", $"Skipped inaccessible directory {dir}: {ex.Message}");
                }
            }
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or IOException)
        {
            log.Warn("UserDataBackupService", $"Skipped directory enumeration {currentDir}: {ex.Message}");
        }
    }

    private static string EnsureTrailingSeparator(string fullPath)
    {
        string normalized = Path.GetFullPath(fullPath);
        return normalized.EndsWith(Path.DirectorySeparatorChar)
            ? normalized
            : normalized + Path.DirectorySeparatorChar;
    }

    private static bool IsSafeSingleSegmentKey(string? subKey)
    {
        if (string.IsNullOrWhiteSpace(subKey) ||
            Path.IsPathRooted(subKey) ||
            subKey.Contains(':') ||
            subKey.Contains('\\') ||
            subKey.Contains('/') ||
            subKey == "." ||
            subKey == "..")
        {
            return false;
        }

        return subKey.IndexOfAny(Path.GetInvalidFileNameChars()) < 0;
    }

    private static bool TryResolveContainedRelativePath(
        string rootDir,
        string rootDirWithSep,
        string? relativePath,
        out string fullResolved)
    {
        fullResolved = string.Empty;
        if (string.IsNullOrWhiteSpace(relativePath) ||
            Path.IsPathRooted(relativePath) ||
            relativePath.Contains(':') ||
            relativePath.StartsWith('\\') ||
            relativePath.StartsWith('/'))
        {
            return false;
        }

        string[] segments = relativePath.Split(new[] { '\\', '/' }, StringSplitOptions.None);
        if (segments.Any(s => s is "." or ".."))
        {
            return false;
        }

        try
        {
            string candidate = Path.GetFullPath(Path.Combine(rootDir, relativePath));
            if (!candidate.StartsWith(rootDirWithSep, StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }

            fullResolved = candidate;
            return true;
        }
        catch
        {
            return false;
        }
    }

    private static async Task CopyFileAsync(string source, string destination, CancellationToken ct)
    {
        await using var src = new FileStream(source, FileMode.Open, FileAccess.Read, FileShare.ReadWrite, 1024 * 128, useAsync: true);
        await using var dst = new FileStream(destination, FileMode.Create, FileAccess.Write, FileShare.None, 1024 * 128, useAsync: true);
        await src.CopyToAsync(dst, ct).ConfigureAwait(false);
    }

    private static async Task<string> ComputeSha256Async(string filePath, CancellationToken ct)
    {
        await using var fs = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite, 1024 * 128, useAsync: true);
        byte[] hash = await SHA256.HashDataAsync(fs, ct).ConfigureAwait(false);
        return Convert.ToHexString(hash).ToLowerInvariant();
    }

    private sealed record BackupFileEntry(
        string SubKey,
        string RelativePath,
        string BackupRelativePath,
        long SizeBytes,
        string Sha256);

    private sealed record BackupManifest(
        DateTime CreatedUtc,
        Dictionary<string, string> Sources,
        List<BackupFileEntry> Files);
}
