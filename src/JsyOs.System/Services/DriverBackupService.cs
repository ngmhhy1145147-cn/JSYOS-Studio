using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using JsyOs.Core.Abstractions;
using JsyOs.Core.Models;

namespace JsyOs.System.Services;

public sealed class DriverBackupService(IProcessRunner runner, ILogService log) : IDriverBackupService
{
    private const string ManifestFileName = "driver_backup_manifest.json";
    private const string LatestPointerFileName = "latest.json";

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true
    };

    public async Task<DriverBackupSummary?> InspectLatestBackupAsync(string workingDirectory, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(workingDirectory))
        {
            return null;
        }

        string fullWork = Path.GetFullPath(workingDirectory);
        string driverRoot = string.Equals(Path.GetFileName(fullWork.TrimEnd('\\', '/')), "driverbackup", StringComparison.OrdinalIgnoreCase)
            ? fullWork
            : Path.Combine(fullWork, "driverbackup");

        if (!Directory.Exists(driverRoot))
        {
            return null;
        }

        string latestFile = Path.Combine(driverRoot, LatestPointerFileName);
        if (File.Exists(latestFile))
        {
            try
            {
                string json = await File.ReadAllTextAsync(latestFile, ct).ConfigureAwait(false);
                DriverBackupSummary? summary = JsonSerializer.Deserialize<DriverBackupSummary>(json, JsonOptions);
                if (summary is not null &&
                    !string.IsNullOrWhiteSpace(summary.BackupDirectory) &&
                    Directory.Exists(summary.BackupDirectory))
                {
                    (int infCount, long totalBytes) = MeasureDriverFolder(summary.BackupDirectory, ct);
                    if (infCount > 0)
                    {
                        return summary with { InfCount = infCount, TotalBytes = totalBytes };
                    }
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                log.Warn("DriverBackupService", $"Failed to read {latestFile}: {ex.Message}");
            }
        }

        var candidateDirs = new List<string> { driverRoot };
        try
        {
            candidateDirs.AddRange(Directory.EnumerateDirectories(driverRoot, "*", SearchOption.TopDirectoryOnly));
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            log.Warn("DriverBackupService", $"Failed to enumerate {driverRoot}: {ex.Message}");
        }

        DriverBackupSummary? newest = null;
        foreach (string dir in candidateDirs)
        {
            ct.ThrowIfCancellationRequested();
            string manifestFile = Path.Combine(dir, ManifestFileName);
            if (File.Exists(manifestFile))
            {
                try
                {
                    string json = await File.ReadAllTextAsync(manifestFile, ct).ConfigureAwait(false);
                    DriverBackupSummary? manifest = JsonSerializer.Deserialize<DriverBackupSummary>(json, JsonOptions);
                    if (manifest is not null)
                    {
                        (int infCount, long totalBytes) = MeasureDriverFolder(dir, ct);
                        if (infCount > 0)
                        {
                            DriverBackupSummary refreshed = manifest with
                            {
                                BackupDirectory = dir,
                                InfCount = infCount,
                                TotalBytes = totalBytes
                            };
                            if (newest is null || refreshed.CreatedUtc > newest.CreatedUtc)
                            {
                                newest = refreshed;
                            }
                            continue;
                        }
                    }
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    log.Warn("DriverBackupService", $"Failed to read manifest {manifestFile}: {ex.Message}");
                }
            }

            (int directInfCount, long directBytes) = MeasureDriverFolder(dir, ct);
            if (directInfCount > 0)
            {
                DateTime created = Directory.GetLastWriteTimeUtc(dir);
                var inferred = new DriverBackupSummary(
                    BackupDirectory: dir,
                    InfCount: directInfCount,
                    TotalBytes: directBytes,
                    CreatedUtc: created,
                    OsCaption: Environment.OSVersion.VersionString,
                    Architecture: RuntimeInformation.OSArchitecture.ToString());

                if (newest is null || inferred.CreatedUtc > newest.CreatedUtc)
                {
                    newest = inferred;
                }
            }
        }

        return newest;
    }

    public Task<OperationPlan> PreviewBackupAsync(string destinationDir, CancellationToken ct = default)
    {
        var planned = new List<string>();
        var targets = new List<string>();
        var warnings = new List<string>();

        if (string.IsNullOrWhiteSpace(destinationDir) || ContainsUnsafeCliChars(destinationDir))
        {
            return Task.FromResult(new OperationPlan(
                "Driver Backup",
                IsDestructive: false,
                DryRun: true,
                planned,
                targets,
                warnings,
                CanExecute: false,
                BlockingReason: "驱动备份输出目录无效或包含非法字符。"));
        }

        string fullDest = Path.GetFullPath(destinationDir.Trim()).TrimEnd('\\', '/');
        targets.Add(fullDest);
        targets.Add(Path.Combine(fullDest, ManifestFileName));

        string latestFile = ResolveLatestPointerPath(fullDest);
        targets.Add(latestFile);

        planned.Add($"dism.exe /English /Online /Export-Driver /Destination:\"{fullDest}\"");
        planned.Add($"Write-File \"{Path.Combine(fullDest, ManifestFileName)}\"");
        planned.Add($"Write-File \"{latestFile}\"");

        return Task.FromResult(new OperationPlan(
            OperationName: "Driver Backup",
            IsDestructive: false,
            DryRun: false,
            PlannedCommands: planned,
            TargetPaths: targets,
            SafetyWarnings: warnings,
            CanExecute: true,
            BlockingReason: null));
    }

    public async Task<OperationResult> BackupDriversAsync(
        string destinationDir,
        bool dryRun,
        IProgress<OperationProgress>? progress = null,
        CancellationToken ct = default)
    {
        progress?.Report(new OperationProgress("校验驱动备份目录", 5, "Validating driver backup destination..."));
        OperationPlan plan = await PreviewBackupAsync(destinationDir, ct).ConfigureAwait(false);
        if (!plan.CanExecute)
        {
            return new OperationResult(false, plan.BlockingReason ?? "驱动备份参数无效。", Array.Empty<string>(), Array.Empty<string>(), plan.BlockingReason);
        }

        if (dryRun)
        {
            progress?.Report(new OperationProgress("模拟演练完成 (Dry-Run)", 100, "Driver export planned without running DISM."));
            return new OperationResult(
                Success: true,
                Summary: $"[Dry-Run] 已规划导出当前系统第三方驱动至 {Path.GetFullPath(destinationDir)}。",
                ExecutedCommands: plan.PlannedCommands,
                ProducedArtifacts: Array.Empty<string>());
        }

        string fullDest = Path.GetFullPath(destinationDir.Trim()).TrimEnd('\\', '/');
        Directory.CreateDirectory(fullDest);

        var executed = new List<string>();
        var artifacts = new List<string>();

        string dismArgs = $"/English /Online /Export-Driver /Destination:\"{fullDest}\"";
        progress?.Report(new OperationProgress("正在导出系统驱动", 30, $"Exporting host drivers -> {fullDest}..."));

        var lineProgress = new Progress<string>(line =>
        {
            if (line.Contains('%') || line.Contains("Exporting", StringComparison.OrdinalIgnoreCase))
            {
                progress?.Report(new OperationProgress("DISM 导出驱动中", 60, line.Trim()));
            }
        });

        log.Info("DriverBackupService", $"Running dism.exe {dismArgs}");
        ProcessResult res = await runner.RunAsync("dism.exe", dismArgs, useOemCodePage: false, lineOutput: lineProgress, ct: ct).ConfigureAwait(false);
        executed.Add($"dism.exe {dismArgs}");

        if (res.ExitCode != 0)
        {
            string detail = string.IsNullOrWhiteSpace(res.StandardError) ? res.StandardOutput : res.StandardError;
            return new OperationResult(false, "DISM 导出当前系统驱动失败。", executed, artifacts, detail.Trim());
        }

        (int infCount, long totalBytes) = MeasureDriverFolder(fullDest, ct);
        var summary = new DriverBackupSummary(
            BackupDirectory: fullDest,
            InfCount: infCount,
            TotalBytes: totalBytes,
            CreatedUtc: DateTime.UtcNow,
            OsCaption: Environment.OSVersion.VersionString,
            Architecture: RuntimeInformation.OSArchitecture.ToString());

        string json = JsonSerializer.Serialize(summary, JsonOptions);

        string manifestPath = Path.Combine(fullDest, ManifestFileName);
        await File.WriteAllTextAsync(manifestPath, json, new UTF8Encoding(false), ct).ConfigureAwait(false);
        executed.Add($"Write-File \"{manifestPath}\"");
        artifacts.Add(fullDest);
        artifacts.Add(manifestPath);

        string latestPath = ResolveLatestPointerPath(fullDest);
        string? latestDir = Path.GetDirectoryName(latestPath);
        if (!string.IsNullOrEmpty(latestDir))
        {
            Directory.CreateDirectory(latestDir);
        }
        await File.WriteAllTextAsync(latestPath, json, new UTF8Encoding(false), ct).ConfigureAwait(false);
        executed.Add($"Write-File \"{latestPath}\"");
        if (!artifacts.Contains(latestPath, StringComparer.OrdinalIgnoreCase))
        {
            artifacts.Add(latestPath);
        }

        progress?.Report(new OperationProgress("完成", 100, $"Exported {infCount} INF driver packages."));
        return new OperationResult(
            Success: true,
            Summary: $"已成功备份 {infCount} 个驱动程序包 ({FormatBytes(totalBytes)}) 到 {fullDest}。",
            ExecutedCommands: executed,
            ProducedArtifacts: artifacts);
    }

    public Task<OperationPlan> PreviewRestoreAsync(string sourceDriverDir, string? offlineTargetRoot = null, CancellationToken ct = default)
    {
        var planned = new List<string>();
        var targets = new List<string>();
        var warnings = new List<string>();

        if (string.IsNullOrWhiteSpace(sourceDriverDir) || ContainsUnsafeCliChars(sourceDriverDir) || !Directory.Exists(sourceDriverDir))
        {
            return Task.FromResult(new OperationPlan(
                "Driver Restore",
                IsDestructive: false,
                DryRun: true,
                planned,
                targets,
                warnings,
                CanExecute: false,
                BlockingReason: $"驱动备份目录不存在或路径非法: {sourceDriverDir}"));
        }

        string fullSrc = Path.GetFullPath(sourceDriverDir.Trim()).TrimEnd('\\', '/');
        (int infCount, _) = MeasureDriverFolder(fullSrc, ct);
        if (infCount == 0)
        {
            return Task.FromResult(new OperationPlan(
                "Driver Restore",
                IsDestructive: false,
                DryRun: true,
                planned,
                targets,
                warnings,
                CanExecute: false,
                BlockingReason: $"目录 {fullSrc} 中未找到任何 .inf 驱动文件。"));
        }

        targets.Add(fullSrc);

        if (string.IsNullOrWhiteSpace(offlineTargetRoot))
        {
            planned.Add($"pnputil.exe /add-driver \"{fullSrc}\\*.inf\" /subdirs /install");
            warnings.Add("将在当前运行的 Windows 系统上批量安装并恢复驱动（部分硬件驱动可能需要重启生效）。");
        }
        else
        {
            if (ContainsUnsafeCliChars(offlineTargetRoot) || !Directory.Exists(offlineTargetRoot))
            {
                return Task.FromResult(new OperationPlan(
                    "Driver Restore (Offline)",
                    IsDestructive: false,
                    DryRun: true,
                    planned,
                    targets,
                    warnings,
                    CanExecute: false,
                    BlockingReason: $"离线目标 Windows 根目录不存在或包含非法字符: {offlineTargetRoot}"));
            }

            string normalizedTarget = NormalizeOfflineTarget(offlineTargetRoot);
            targets.Add(normalizedTarget);
            planned.Add($"dism.exe /English /Image:\"{normalizedTarget}\" /Add-Driver /Driver:\"{fullSrc}\" /Recurse");
        }

        return Task.FromResult(new OperationPlan(
            OperationName: string.IsNullOrWhiteSpace(offlineTargetRoot) ? "Driver Restore (Online)" : "Driver Restore (Offline)",
            IsDestructive: false,
            DryRun: false,
            PlannedCommands: planned,
            TargetPaths: targets,
            SafetyWarnings: warnings,
            CanExecute: true,
            BlockingReason: null));
    }

    public async Task<OperationResult> RestoreDriversAsync(
        string sourceDriverDir,
        string? offlineTargetRoot,
        bool dryRun,
        IProgress<OperationProgress>? progress = null,
        CancellationToken ct = default)
    {
        progress?.Report(new OperationProgress("校验驱动恢复来源", 5, "Validating driver source folder..."));
        OperationPlan plan = await PreviewRestoreAsync(sourceDriverDir, offlineTargetRoot, ct).ConfigureAwait(false);
        if (!plan.CanExecute)
        {
            return new OperationResult(false, plan.BlockingReason ?? "驱动恢复参数校验失败。", Array.Empty<string>(), Array.Empty<string>(), plan.BlockingReason);
        }

        if (dryRun)
        {
            progress?.Report(new OperationProgress("模拟演练完成 (Dry-Run)", 100, "Driver restore plan ready."));
            return new OperationResult(
                Success: true,
                Summary: $"[Dry-Run] 已规划从 {Path.GetFullPath(sourceDriverDir)} 恢复驱动。",
                ExecutedCommands: plan.PlannedCommands,
                ProducedArtifacts: Array.Empty<string>());
        }

        string fullSrc = Path.GetFullPath(sourceDriverDir.Trim()).TrimEnd('\\', '/');
        (int infCount, _) = MeasureDriverFolder(fullSrc, ct);
        var executed = new List<string>();
        var artifacts = new List<string>();

        if (string.IsNullOrWhiteSpace(offlineTargetRoot))
        {
            string pnpArgs = $"/add-driver \"{fullSrc}\\*.inf\" /subdirs /install";
            progress?.Report(new OperationProgress("正在在线安装恢复驱动", 40, $"Installing {infCount} driver INF(s) via pnputil..."));
            log.Info("DriverBackupService", $"Running pnputil.exe {pnpArgs}");

            ProcessResult res = await runner.RunAsync("pnputil.exe", pnpArgs, useOemCodePage: true, ct: ct).ConfigureAwait(false);
            executed.Add($"pnputil.exe {pnpArgs}");

            // 0 = success, 259 = ERROR_NO_MORE_ITEMS (already up-to-date/installed), 3010 = reboot required
            if (res.ExitCode is not (0 or 259 or 3010))
            {
                string detail = string.IsNullOrWhiteSpace(res.StandardError) ? res.StandardOutput : res.StandardError;
                return new OperationResult(false, "pnputil 恢复驱动失败。", executed, artifacts, detail.Trim());
            }

            string rebootHint = res.ExitCode == 3010 ? "（部分驱动需要重启后生效）" : string.Empty;
            progress?.Report(new OperationProgress("完成", 100, "Online driver restore completed."));
            return new OperationResult(
                Success: true,
                Summary: $"已通过 pnputil 扫描并恢复 {infCount} 个驱动包{rebootHint}。",
                ExecutedCommands: executed,
                ProducedArtifacts: artifacts);
        }

        string normalizedTarget = NormalizeOfflineTarget(offlineTargetRoot);
        string dismArgs = $"/English /Image:\"{normalizedTarget}\" /Add-Driver /Driver:\"{fullSrc}\" /Recurse";
        progress?.Report(new OperationProgress("正在离线注入驱动", 40, $"Injecting {infCount} driver INF(s) into {normalizedTarget}..."));
        log.Info("DriverBackupService", $"Running dism.exe {dismArgs}");

        ProcessResult dismRes = await runner.RunAsync("dism.exe", dismArgs, useOemCodePage: false, ct: ct).ConfigureAwait(false);
        executed.Add($"dism.exe {dismArgs}");

        if (dismRes.ExitCode is not (0 or 3010))
        {
            string detail = string.IsNullOrWhiteSpace(dismRes.StandardError) ? dismRes.StandardOutput : dismRes.StandardError;
            return new OperationResult(false, $"DISM 离线注入驱动到 {normalizedTarget} 失败。", executed, artifacts, detail.Trim());
        }

        artifacts.Add(normalizedTarget);
        progress?.Report(new OperationProgress("完成", 100, "Offline driver injection completed."));
        return new OperationResult(
            Success: true,
            Summary: $"已将 {infCount} 个驱动包离线注入到 {normalizedTarget}。",
            ExecutedCommands: executed,
            ProducedArtifacts: artifacts);
    }

    private static string ResolveLatestPointerPath(string fullDest)
    {
        string dirName = Path.GetFileName(fullDest.TrimEnd('\\', '/'));
        if (string.Equals(dirName, "driverbackup", StringComparison.OrdinalIgnoreCase))
        {
            return Path.Combine(fullDest, LatestPointerFileName);
        }

        string? parent = Path.GetDirectoryName(fullDest);
        if (!string.IsNullOrEmpty(parent))
        {
            return Path.Combine(parent, LatestPointerFileName);
        }

        return Path.Combine(fullDest, LatestPointerFileName);
    }

    private static (int InfCount, long TotalBytes) MeasureDriverFolder(string dir, CancellationToken ct)
    {
        int infCount = 0;
        long totalBytes = 0;
        try
        {
            foreach (string file in Directory.EnumerateFiles(dir, "*", SearchOption.AllDirectories))
            {
                ct.ThrowIfCancellationRequested();
                if (file.EndsWith(".inf", StringComparison.OrdinalIgnoreCase))
                {
                    infCount++;
                }

                try
                {
                    totalBytes += new FileInfo(file).Length;
                }
                catch
                {
                    // Ignore inaccessible single file size.
                }
            }
        }
        catch
        {
            return (0, 0);
        }

        return (infCount, totalBytes);
    }

    private static string NormalizeOfflineTarget(string targetRoot)
    {
        string trimmed = targetRoot.Trim();
        if (trimmed.Length >= 2 && char.IsLetter(trimmed[0]) && trimmed[1] == ':')
        {
            return trimmed.Length <= 3 ? $"{char.ToUpperInvariant(trimmed[0])}:\\" : Path.GetFullPath(trimmed).TrimEnd('\\');
        }

        return Path.GetFullPath(trimmed).TrimEnd('\\');
    }

    private static bool ContainsUnsafeCliChars(string value) =>
        value.IndexOfAny(new[] { '"', '\r', '\n', '\0' }) >= 0;

    private static string FormatBytes(long bytes)
    {
        if (bytes <= 0) return "0 B";
        string[] units = { "B", "KB", "MB", "GB" };
        double val = bytes;
        int idx = 0;
        while (val >= 1024 && idx < units.Length - 1)
        {
            val /= 1024;
            idx++;
        }

        return $"{val:F1} {units[idx]}";
    }
}
