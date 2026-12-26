using System.Text;
using System.Text.Json;
using JsyOs.Core.Abstractions;
using JsyOs.Core.Models;

namespace JsyOs.System.Services;

public sealed class SystemBackupService(
    IProcessRunner runner,
    IWinPeService winPeService,
    ILogService log,
    IDiskGuidResolver? diskGuidResolver = null) : ISystemBackupService
{
    private const string DefaultPeLoaderGuid = "{0db61bc1-4b2f-4c2e-b2c2-282841c096b4}";
    private const string DefaultPeSdiGuid = "{97f54654-9745-4b9c-aeab-907558fe1510}";
    private const string EspTypeGuid = "{c12a7328-f81f-11d2-ba4b-00a0c93ec93b}";

    private static readonly JsonSerializerOptions PeTaskJsonOptions = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase
    };

    private readonly IDiskGuidResolver _diskGuidResolver = diskGuidResolver ?? new DiskGuidResolver(log);
    public async Task<OperationPlan> PreviewBackupAsync(SystemBackupRequest request, CancellationToken ct = default)
    {
        var warnings = new List<string>();
        var targetPaths = new List<string>();
        var plannedCommands = new List<string>();

        if (string.IsNullOrWhiteSpace(request.SourcePathOrVolume) || ContainsUnsafeCliChars(request.SourcePathOrVolume))
        {
            return new OperationPlan("System Backup", false, true, plannedCommands, targetPaths, warnings, false, "未指定要备份的源路径或包含非法字符。");
        }

        if (string.IsNullOrWhiteSpace(request.DestinationWimPath) || ContainsUnsafeCliChars(request.DestinationWimPath))
        {
            return new OperationPlan("System Backup", false, true, plannedCommands, targetPaths, warnings, false, "未指定目标 WIM 备份文件路径或包含非法字符。");
        }

        string srcNormalized = NormalizePathForDism(request.SourcePathOrVolume);
        if (!Directory.Exists(srcNormalized))
        {
            return new OperationPlan("System Backup", false, true, plannedCommands, targetPaths, warnings, false, $"源目录或分区不存在: {srcNormalized}");
        }

        string destFull = Path.GetFullPath(request.DestinationWimPath);
        if (IsDestinationBlocked(srcNormalized, destFull, out string? blockReason))
        {
            return new OperationPlan("System Backup", false, true, plannedCommands, targetPaths, warnings, false, blockReason);
        }

        string compressArg = MapCompression(request.Compression);
        string safeName = SanitizeQuotedLabel(request.ImageName, "JSYOS_Backup");
        string dismCmd = $"dism.exe /English /Capture-Image /ImageFile:\"{destFull}\" /CaptureDir:\"{EscapeQuotedTrailingBackslash(srcNormalized)}\" /Name:\"{safeName}\" /Compress:{compressArg}";

        targetPaths.Add(destFull);

        if (request.UseWinPeOfflineHandoff)
        {
            if (string.IsNullOrWhiteSpace(request.WorkingDirectory))
            {
                return new OperationPlan("System Backup", false, true, plannedCommands, targetPaths, warnings, false, "启用 WinPE 离线接管时必须指定工作目录。");
            }

            string workDir = Path.GetFullPath(request.WorkingDirectory);
            targetPaths.Add(Path.Combine(workDir, "jsyos_pe_task.json"));
            targetPaths.Add(Path.Combine(workDir, "backup_task.json"));
            targetPaths.Add(Path.Combine(workDir, "task.ini"));

            var peAssets = await winPeService.DiscoverLocalPeAssetsAsync(ct).ConfigureAwait(false);
            if (peAssets.Count == 0)
            {
                warnings.Add("未发现本地 WinPE 镜像，离线备份任务暂存后需手动配置 WinPE 引导。");
            }

            plannedCommands.Add($"Write-File \"{Path.Combine(workDir, "jsyos_pe_task.json")}\", \"{Path.Combine(workDir, "backup_task.json")}\" & \"{Path.Combine(workDir, "task.ini")}\"");
            plannedCommands.Add($"[WinPE Offline] {dismCmd}");
        }
        else
        {
            if (IsDriveRoot(srcNormalized) && IsLiveSystemRoot(srcNormalized))
            {
                warnings.Add("正在尝试对运行中的系统盘执行在线捕获，建议勾选 WinPE 离线备份以避免被锁定文件跳过。");
            }

            plannedCommands.Add(dismCmd);
        }

        return new OperationPlan(
            OperationName: "System Backup",
            IsDestructive: false,
            DryRun: false,
            PlannedCommands: plannedCommands,
            TargetPaths: targetPaths,
            SafetyWarnings: warnings,
            CanExecute: true,
            BlockingReason: null);
    }

    public async Task<OperationResult> BackupAsync(
        SystemBackupRequest request,
        bool dryRun,
        IProgress<OperationProgress>? progress = null,
        CancellationToken ct = default)
    {
        progress?.Report(new OperationProgress("校验系统备份参数", 5, "Validating backup paths..."));
        OperationPlan plan = await PreviewBackupAsync(request, ct).ConfigureAwait(false);
        if (!plan.CanExecute)
        {
            return new OperationResult(false, plan.BlockingReason ?? "备份校验失败。", Array.Empty<string>(), Array.Empty<string>(), plan.BlockingReason);
        }

        if (dryRun)
        {
            progress?.Report(new OperationProgress("模拟演练完成 (Dry-Run)", 100, "System backup plan ready."));
            return new OperationResult(
                Success: true,
                Summary: $"[Dry-Run] 已生成系统备份计划: {request.SourcePathOrVolume} -> {request.DestinationWimPath} ({request.Compression})。",
                ExecutedCommands: plan.PlannedCommands,
                ProducedArtifacts: Array.Empty<string>());
        }

        string srcNormalized = NormalizePathForDism(request.SourcePathOrVolume);
        string destFull = Path.GetFullPath(request.DestinationWimPath);
        var executed = new List<string>();
        var artifacts = new List<string>();

        if (request.UseWinPeOfflineHandoff)
        {
            progress?.Report(new OperationProgress("生成 WinPE 离线备份任务", 50, "Staging offline WinPE backup task..."));
            string workDir = Path.GetFullPath(request.WorkingDirectory);
            Directory.CreateDirectory(workDir);

            string taskJsonPath = Path.Combine(workDir, "backup_task.json");
            var payload = new
            {
                mode = "backup",
                createdUtc = DateTime.UtcNow,
                source = srcNormalized,
                destinationWim = destFull,
                imageName = request.ImageName,
                compression = MapCompression(request.Compression)
            };

            await File.WriteAllTextAsync(
                taskJsonPath,
                JsonSerializer.Serialize(payload, new JsonSerializerOptions { WriteIndented = true }),
                new UTF8Encoding(false),
                ct).ConfigureAwait(false);
            artifacts.Add(taskJsonPath);

            string taskIniPath = Path.Combine(workDir, "task.ini");
            string ini = $"""
                [task]
                mode=backup
                source={srcNormalized}
                image={destFull}
                name={request.ImageName}
                compress={MapCompression(request.Compression)}
                """;
            await File.WriteAllTextAsync(taskIniPath, ini, new UTF8Encoding(false), ct).ConfigureAwait(false);
            artifacts.Add(taskIniPath);

            string peTaskJsonPath = Path.Combine(workDir, "jsyos_pe_task.json");
            PeTaskManifest peManifest = await BuildBackupPeTaskManifestAsync(request, srcNormalized, destFull, ct).ConfigureAwait(false);
            await File.WriteAllTextAsync(
                peTaskJsonPath,
                JsonSerializer.Serialize(peManifest, PeTaskJsonOptions),
                new UTF8Encoding(false),
                ct).ConfigureAwait(false);
            artifacts.Add(peTaskJsonPath);

            executed.AddRange(plan.PlannedCommands);

            progress?.Report(new OperationProgress("离线任务已就绪", 100, "Offline WinPE backup task staged."));
            return new OperationResult(
                Success: true,
                Summary: $"已暂存 WinPE 离线系统备份任务至 {workDir}，重启进入 WinPE 后将自动捕获 {srcNormalized}。",
                ExecutedCommands: executed,
                ProducedArtifacts: artifacts);
        }

        string? destDir = Path.GetDirectoryName(destFull);
        if (!string.IsNullOrEmpty(destDir))
        {
            Directory.CreateDirectory(destDir);
        }

        string compressArg = MapCompression(request.Compression);
        string safeName = SanitizeQuotedLabel(request.ImageName, "JSYOS_Backup");
        string dismArgs = $"/English /Capture-Image /ImageFile:\"{destFull}\" /CaptureDir:\"{EscapeQuotedTrailingBackslash(srcNormalized)}\" /Name:\"{safeName}\" /Compress:{compressArg}";

        progress?.Report(new OperationProgress("正在执行 DISM 映像捕获", 20, $"Capturing {srcNormalized}..."));
        var lineProgress = new Progress<string>(line =>
        {
            if (line.Contains('%'))
            {
                progress?.Report(new OperationProgress("DISM 捕获中", 55, line.Trim()));
            }
        });

        log.Info("SystemBackupService", $"Running dism.exe {dismArgs}");
        ProcessResult res = await runner.RunAsync("dism.exe", dismArgs, useOemCodePage: false, lineOutput: lineProgress, ct: ct).ConfigureAwait(false);
        executed.Add($"dism.exe {dismArgs}");

        if (res.ExitCode != 0)
        {
            string detail = string.IsNullOrWhiteSpace(res.StandardError) ? res.StandardOutput : res.StandardError;
            return new OperationResult(false, "DISM 系统备份捕获失败。", executed, artifacts, detail.Trim());
        }

        if (File.Exists(destFull))
        {
            artifacts.Add(destFull);
        }

        progress?.Report(new OperationProgress("完成", 100, "WIM capture completed."));
        return new OperationResult(
            Success: true,
            Summary: $"已成功将 {srcNormalized} 捕获为 WIM 映像: {destFull}。",
            ExecutedCommands: executed,
            ProducedArtifacts: artifacts);
    }

    public async Task<OperationPlan> PreviewRestoreAsync(SystemRestoreRequest request, CancellationToken ct = default)
    {
        var warnings = new List<string>();
        var targetPaths = new List<string>();
        var plannedCommands = new List<string>();

        if (string.IsNullOrWhiteSpace(request.SourceImagePath) || ContainsUnsafeCliChars(request.SourceImagePath) || !File.Exists(request.SourceImagePath))
        {
            return new OperationPlan("System Restore", true, true, plannedCommands, targetPaths, warnings, false, $"恢复源映像不存在或路径非法: {request.SourceImagePath}");
        }

        if (string.IsNullOrWhiteSpace(request.TargetPathOrVolume) || ContainsUnsafeCliChars(request.TargetPathOrVolume))
        {
            return new OperationPlan("System Restore", true, true, plannedCommands, targetPaths, warnings, false, "未指定恢复目标目录或路径包含非法字符。");
        }

        if (request.ImageIndex < 1)
        {
            return new OperationPlan("System Restore", true, true, plannedCommands, targetPaths, warnings, false, $"映像索引无效: {request.ImageIndex}");
        }

        string srcFull = Path.GetFullPath(request.SourceImagePath);
        string targetNormalized = NormalizePathForDism(request.TargetPathOrVolume);

        if (!request.UseWinPeOfflineHandoff && IsLiveSystemRoot(targetNormalized))
        {
            return new OperationPlan(
                "System Restore",
                true,
                true,
                plannedCommands,
                targetPaths,
                warnings,
                false,
                $"安全拦截: 无法对当前运行中的系统盘及其目录 {targetNormalized} 执行在线还原，请启用 WinPE 离线恢复模式。");
        }

        string dismCmd = $"dism.exe /English /Apply-Image /ImageFile:\"{srcFull}\" /Index:{request.ImageIndex} /ApplyDir:\"{EscapeQuotedTrailingBackslash(targetNormalized)}\"";
        targetPaths.Add(targetNormalized);

        if (request.UseWinPeOfflineHandoff)
        {
            if (string.IsNullOrWhiteSpace(request.WorkingDirectory))
            {
                return new OperationPlan("System Restore", true, true, plannedCommands, targetPaths, warnings, false, "启用 WinPE 离线接管时必须指定工作目录。");
            }

            string workDir = Path.GetFullPath(request.WorkingDirectory);
            targetPaths.Add(Path.Combine(workDir, "jsyos_pe_task.json"));
            targetPaths.Add(Path.Combine(workDir, "restore_task.json"));
            targetPaths.Add(Path.Combine(workDir, "task.ini"));
            _ = await winPeService.DiscoverLocalPeAssetsAsync(ct).ConfigureAwait(false);

            plannedCommands.Add($"Write-File \"{Path.Combine(workDir, "jsyos_pe_task.json")}\", \"{Path.Combine(workDir, "restore_task.json")}\" & \"{Path.Combine(workDir, "task.ini")}\"");
            plannedCommands.Add($"[WinPE Offline] {dismCmd}");
            warnings.Add($"离线恢复将在 WinPE 环境下向 {targetNormalized} 写入系统映像。");
        }
        else
        {
            plannedCommands.Add(dismCmd);
        }

        return new OperationPlan(
            OperationName: "System Restore",
            IsDestructive: true,
            DryRun: false,
            PlannedCommands: plannedCommands,
            TargetPaths: targetPaths,
            SafetyWarnings: warnings,
            CanExecute: true,
            BlockingReason: null);
    }

    public async Task<OperationResult> RestoreAsync(
        SystemRestoreRequest request,
        bool dryRun,
        IProgress<OperationProgress>? progress = null,
        CancellationToken ct = default)
    {
        progress?.Report(new OperationProgress("校验系统恢复参数", 5, "Validating restore parameters..."));
        OperationPlan plan = await PreviewRestoreAsync(request, ct).ConfigureAwait(false);
        if (!plan.CanExecute)
        {
            return new OperationResult(false, plan.BlockingReason ?? "系统恢复校验失败。", Array.Empty<string>(), Array.Empty<string>(), plan.BlockingReason);
        }

        if (dryRun)
        {
            progress?.Report(new OperationProgress("模拟演练完成 (Dry-Run)", 100, "System restore plan ready."));
            return new OperationResult(
                Success: true,
                Summary: $"[Dry-Run] 已生成系统恢复计划: {request.SourceImagePath} [Index {request.ImageIndex}] -> {request.TargetPathOrVolume}。",
                ExecutedCommands: plan.PlannedCommands,
                ProducedArtifacts: Array.Empty<string>());
        }

        string srcFull = Path.GetFullPath(request.SourceImagePath);
        string targetNormalized = NormalizePathForDism(request.TargetPathOrVolume);
        var executed = new List<string>();
        var artifacts = new List<string>();

        if (request.UseWinPeOfflineHandoff)
        {
            progress?.Report(new OperationProgress("生成 WinPE 离线恢复任务", 50, "Staging offline WinPE restore task..."));
            string workDir = Path.GetFullPath(request.WorkingDirectory);
            Directory.CreateDirectory(workDir);

            string taskJsonPath = Path.Combine(workDir, "restore_task.json");
            var payload = new
            {
                mode = "restore",
                createdUtc = DateTime.UtcNow,
                image = srcFull,
                imageIndex = request.ImageIndex,
                target = targetNormalized
            };

            await File.WriteAllTextAsync(
                taskJsonPath,
                JsonSerializer.Serialize(payload, new JsonSerializerOptions { WriteIndented = true }),
                new UTF8Encoding(false),
                ct).ConfigureAwait(false);
            artifacts.Add(taskJsonPath);

            string taskIniPath = Path.Combine(workDir, "task.ini");
            string ini = $"""
                [task]
                mode=setup
                auto=1
                image={srcFull}
                index={request.ImageIndex}
                target={targetNormalized}
                """;
            await File.WriteAllTextAsync(taskIniPath, ini, new UTF8Encoding(false), ct).ConfigureAwait(false);
            artifacts.Add(taskIniPath);

            string peTaskJsonPath = Path.Combine(workDir, "jsyos_pe_task.json");
            PeTaskManifest peManifest = await BuildRestorePeTaskManifestAsync(request, srcFull, targetNormalized, ct).ConfigureAwait(false);
            await File.WriteAllTextAsync(
                peTaskJsonPath,
                JsonSerializer.Serialize(peManifest, PeTaskJsonOptions),
                new UTF8Encoding(false),
                ct).ConfigureAwait(false);
            artifacts.Add(peTaskJsonPath);

            executed.AddRange(plan.PlannedCommands);

            progress?.Report(new OperationProgress("离线任务已就绪", 100, "Offline WinPE restore task staged."));
            return new OperationResult(
                Success: true,
                Summary: $"已暂存 WinPE 离线系统恢复任务至 {workDir}，重启进入 WinPE 后将还原至 {targetNormalized}。",
                ExecutedCommands: executed,
                ProducedArtifacts: artifacts);
        }

        Directory.CreateDirectory(targetNormalized);
        string dismArgs = $"/English /Apply-Image /ImageFile:\"{srcFull}\" /Index:{request.ImageIndex} /ApplyDir:\"{EscapeQuotedTrailingBackslash(targetNormalized)}\"";

        progress?.Report(new OperationProgress("正在应用 WIM 映像", 20, $"Applying image index {request.ImageIndex} to {targetNormalized}..."));
        var lineProgress = new Progress<string>(line =>
        {
            if (line.Contains('%'))
            {
                progress?.Report(new OperationProgress("DISM 还原中", 60, line.Trim()));
            }
        });

        log.Info("SystemBackupService", $"Running dism.exe {dismArgs}");
        ProcessResult res = await runner.RunAsync("dism.exe", dismArgs, useOemCodePage: false, lineOutput: lineProgress, ct: ct).ConfigureAwait(false);
        executed.Add($"dism.exe {dismArgs}");

        if (res.ExitCode != 0)
        {
            string detail = string.IsNullOrWhiteSpace(res.StandardError) ? res.StandardOutput : res.StandardError;
            return new OperationResult(false, "DISM 系统映像应用失败。", executed, artifacts, detail.Trim());
        }

        artifacts.Add(targetNormalized);
        progress?.Report(new OperationProgress("完成", 100, "WIM apply completed."));
        return new OperationResult(
            Success: true,
            Summary: $"已成功将映像 (Index {request.ImageIndex}) 应用到 {targetNormalized}。",
            ExecutedCommands: executed,
            ProducedArtifacts: artifacts);
    }

    private static bool IsDestinationBlocked(string normalizedSourceDir, string fullDestWim, out string? reason)
    {
        string srcWithSep = normalizedSourceDir.TrimEnd('\\') + "\\";
        if (fullDestWim.StartsWith(srcWithSep, StringComparison.OrdinalIgnoreCase))
        {
            reason = $"安全拦截: 目标备份文件 {fullDestWim} 不能位于被备份目录 {normalizedSourceDir} 内部。";
            return true;
        }

        if (IsDriveRoot(normalizedSourceDir))
        {
            string? srcRoot = Path.GetPathRoot(normalizedSourceDir);
            string? dstRoot = Path.GetPathRoot(fullDestWim);
            if (!string.IsNullOrEmpty(srcRoot) && string.Equals(srcRoot, dstRoot, StringComparison.OrdinalIgnoreCase))
            {
                reason = $"安全拦截: 无法将分区 {srcRoot} 直接备份到同一分区 {dstRoot} 上，请更换其他分区保存备份文件。";
                return true;
            }
        }

        reason = null;
        return false;
    }

    private static string NormalizePathForDism(string pathOrVolume)
    {
        string trimmed = pathOrVolume.Trim();
        if (trimmed.Length == 2 && char.IsLetter(trimmed[0]) && trimmed[1] == ':')
        {
            return $"{char.ToUpperInvariant(trimmed[0])}:\\";
        }

        string full = Path.GetFullPath(trimmed);
        return IsDriveRoot(full) ? full.TrimEnd('\\') + "\\" : full.TrimEnd('\\');
    }

    private static bool IsDriveRoot(string path)
    {
        string? root = Path.GetPathRoot(path);
        return !string.IsNullOrEmpty(root) &&
               string.Equals(root.TrimEnd('\\'), path.TrimEnd('\\'), StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsLiveSystemRoot(string path)
    {
        string? sysRoot = Path.GetPathRoot(Environment.SystemDirectory);
        string? targetRoot = Path.GetPathRoot(path);
        return !string.IsNullOrEmpty(sysRoot) && !string.IsNullOrEmpty(targetRoot) &&
               string.Equals(sysRoot.TrimEnd('\\'), targetRoot.TrimEnd('\\'), StringComparison.OrdinalIgnoreCase);
    }

    private static bool ContainsUnsafeCliChars(string value) =>
        value.IndexOfAny(new[] { '"', '\r', '\n', '\0' }) >= 0;

    private static string SanitizeQuotedLabel(string? value, string fallback)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return fallback;
        }

        string cleaned = value
            .Replace("\"", "'")
            .Replace("\r", string.Empty)
            .Replace("\n", string.Empty)
            .Replace("\0", string.Empty)
            .Trim()
            .TrimEnd('\\');

        return string.IsNullOrWhiteSpace(cleaned) ? fallback : cleaned;
    }

    private static string EscapeQuotedTrailingBackslash(string value)
    {
        int trailing = 0;
        for (int i = value.Length - 1; i >= 0 && value[i] == '\\'; i--)
        {
            trailing++;
        }

        return trailing == 0 ? value : value + new string('\\', trailing);
    }

    private static string MapCompression(BackupCompression compression) => compression switch
    {
        BackupCompression.None => "none",
        BackupCompression.Fast => "fast",
        BackupCompression.Max => "maximum",
        _ => "fast"
    };

    private static string MapPeCompression(BackupCompression compression) => compression switch
    {
        BackupCompression.None => "none",
        BackupCompression.Fast => "fast",
        BackupCompression.Max => "max",
        _ => "fast"
    };

    private async Task<PeTaskManifest> BuildBackupPeTaskManifestAsync(
        SystemBackupRequest request,
        string srcNormalized,
        string destFull,
        CancellationToken ct)
    {
        IReadOnlyList<DiskPartitionGuidInfo> allParts = await SafeGetGuidsAsync(ct).ConfigureAwait(false);

        string srcDrive = ExtractDriveColon(srcNormalized);
        DiskPartitionGuidInfo? targetPart = allParts.FirstOrDefault(p =>
            string.Equals(p.DriveLetter, srcDrive, StringComparison.OrdinalIgnoreCase));

        string destDrive = ExtractDriveColon(destFull);
        DiskPartitionGuidInfo? destPart = allParts.FirstOrDefault(p =>
            string.Equals(p.DriveLetter, destDrive, StringComparison.OrdinalIgnoreCase));

        string destRel = MakeVolumeRelativePath(destFull, destDrive);
        string safeName = SanitizeQuotedLabel(request.ImageName, "JSYOS_Backup");

        return new PeTaskManifest(
            SchemaVersion: 1,
            TaskId: $"backup-{DateTime.UtcNow:yyyyMMddHHmmss}",
            Mode: "backup",
            CreatedUtc: DateTime.UtcNow,
            CountdownSeconds: 5,
            TargetDiskGuid: targetPart?.DiskGuid ?? string.Empty,
            TargetPartitionGuid: targetPart?.PartitionGuid ?? string.Empty,
            TargetDiskNumber: targetPart?.DiskNumber ?? -1,
            TargetPartitionNumber: targetPart?.PartitionNumber ?? 0,
            TargetPartitionOffsetBytes: targetPart?.OffsetBytes ?? 0,
            TargetFallbackDrive: srcDrive,
            FormatTargetBeforeApply: false,
            FormatFileSystem: "NTFS",
            SourceDiskGuid: string.Empty,
            SourcePartitionGuid: string.Empty,
            SourceImageRelativePath: string.Empty,
            SourceImageFallbackPath: string.Empty,
            ImageIndex: 1,
            EspDiskGuid: null,
            EspPartitionGuid: null,
            DriversRelativePath: null,
            UnattendRelativePath: null,
            BootRepairMode: null,
            AutoRebootAfterComplete: true,
            RemoveTempPeEntryOnComplete: true,
            PeBcdLoaderGuid: DefaultPeLoaderGuid,
            PeBcdSdiGuid: DefaultPeSdiGuid,
            BackupDestinationDiskGuid: destPart?.DiskGuid ?? string.Empty,
            BackupDestinationPartitionGuid: destPart?.PartitionGuid ?? string.Empty,
            BackupDestinationRelativePath: destRel,
            BackupCompression: MapPeCompression(request.Compression),
            BackupImageName: safeName);
    }

    private async Task<PeTaskManifest> BuildRestorePeTaskManifestAsync(
        SystemRestoreRequest request,
        string srcFull,
        string targetNormalized,
        CancellationToken ct)
    {
        IReadOnlyList<DiskPartitionGuidInfo> allParts = await SafeGetGuidsAsync(ct).ConfigureAwait(false);

        string targetDrive = ExtractDriveColon(targetNormalized);
        DiskPartitionGuidInfo? targetPart = allParts.FirstOrDefault(p =>
            string.Equals(p.DriveLetter, targetDrive, StringComparison.OrdinalIgnoreCase));

        string srcDrive = ExtractDriveColon(srcFull);
        DiskPartitionGuidInfo? srcPart = allParts.FirstOrDefault(p =>
            string.Equals(p.DriveLetter, srcDrive, StringComparison.OrdinalIgnoreCase));

        DiskPartitionGuidInfo? espPart = null;
        if (targetPart is not null && targetPart.PartitionStyle == PartitionStyle.Gpt)
        {
            espPart = allParts.FirstOrDefault(p =>
                p.DiskNumber == targetPart.DiskNumber &&
                string.Equals(p.GptTypeGuid, EspTypeGuid, StringComparison.OrdinalIgnoreCase))
                ?? allParts.FirstOrDefault(p => string.Equals(p.GptTypeGuid, EspTypeGuid, StringComparison.OrdinalIgnoreCase));
        }

        string bootMode = targetPart?.PartitionStyle == PartitionStyle.Mbr ? "BIOS" : "UEFI";

        return new PeTaskManifest(
            SchemaVersion: 1,
            TaskId: $"restore-{DateTime.UtcNow:yyyyMMddHHmmss}",
            Mode: "restore",
            CreatedUtc: DateTime.UtcNow,
            CountdownSeconds: 5,
            TargetDiskGuid: targetPart?.DiskGuid ?? string.Empty,
            TargetPartitionGuid: targetPart?.PartitionGuid ?? string.Empty,
            TargetDiskNumber: targetPart?.DiskNumber ?? -1,
            TargetPartitionNumber: targetPart?.PartitionNumber ?? 0,
            TargetPartitionOffsetBytes: targetPart?.OffsetBytes ?? 0,
            TargetFallbackDrive: targetDrive,
            FormatTargetBeforeApply: false,
            FormatFileSystem: "NTFS",
            SourceDiskGuid: srcPart?.DiskGuid ?? string.Empty,
            SourcePartitionGuid: srcPart?.PartitionGuid ?? string.Empty,
            SourceImageRelativePath: MakeVolumeRelativePath(srcFull, srcDrive),
            SourceImageFallbackPath: srcFull,
            ImageIndex: Math.Max(1, request.ImageIndex),
            EspDiskGuid: bootMode == "UEFI" ? espPart?.DiskGuid : null,
            EspPartitionGuid: bootMode == "UEFI" ? espPart?.PartitionGuid : null,
            DriversRelativePath: null,
            UnattendRelativePath: null,
            BootRepairMode: bootMode,
            AutoRebootAfterComplete: true,
            RemoveTempPeEntryOnComplete: true,
            PeBcdLoaderGuid: DefaultPeLoaderGuid,
            PeBcdSdiGuid: DefaultPeSdiGuid);
    }

    private async Task<IReadOnlyList<DiskPartitionGuidInfo>> SafeGetGuidsAsync(CancellationToken ct)
    {
        try
        {
            return await _diskGuidResolver.GetAllPartitionGuidsAsync(ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            log.Warn("SystemBackupService", $"GUID resolution skipped during task manifest build: {ex.Message}");
            return Array.Empty<DiskPartitionGuidInfo>();
        }
    }

    private static string ExtractDriveColon(string path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return string.Empty;
        }

        string full = Path.GetFullPath(path);
        return full.Length >= 2 && char.IsLetter(full[0]) && full[1] == ':'
            ? $"{char.ToUpperInvariant(full[0])}:"
            : string.Empty;
    }

    private static string MakeVolumeRelativePath(string fullPath, string driveColon)
    {
        if (string.IsNullOrWhiteSpace(fullPath) || string.IsNullOrWhiteSpace(driveColon))
        {
            return string.Empty;
        }

        string full = Path.GetFullPath(fullPath);
        if (full.StartsWith(driveColon, StringComparison.OrdinalIgnoreCase) && full.Length > 2)
        {
            return "\\" + full[2..].TrimStart('\\');
        }

        return string.Empty;
    }
}
