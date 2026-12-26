using System.Text;
using System.Text.Json;
using JsyOs.Core.Abstractions;
using JsyOs.Core.Models;

namespace JsyOs.System.Services;

public sealed class UsbCreatorService(
    IProcessRunner runner,
    IDiskInspector diskInspector,
    IImageDeployService imageDeployService,
    ILogService log) : IUsbCreatorService
{
    public const long Fat32MaxFileBytes = 4_294_967_295L; // 4 GiB - 1

    public sealed record HostEfiExAssets(string? BootMgfwExPath, string? BootMgrExPath);

    public sealed record UsbPlanDetails(
        string DiskpartScript,
        bool TargetDataIsFat32,
        bool RequiresFat32WimSplit,
        bool IsFat32UnsupportedOversizedEsd,
        HostEfiExAssets EfiExAssets,
        IReadOnlyList<string> PlannedCommands,
        IReadOnlyList<string> SafetyWarnings);

    public async Task<OperationPlan> PreviewAsync(UsbCreationRequest request, CancellationToken ct = default)
    {
        var warnings = new List<string>();
        var targetPaths = new List<string>();
        var plannedCommands = new List<string>();

        IReadOnlyList<DiskInfo> disks = await diskInspector.GetDisksAsync(ct).ConfigureAwait(false);
        DiskInfo? targetDisk = disks.FirstOrDefault(d => d.DiskNumber == request.TargetDiskNumber);

        if (targetDisk is null)
        {
            return new OperationPlan(
                OperationName: "USB Media Creation",
                IsDestructive: true,
                DryRun: true,
                PlannedCommands: plannedCommands,
                TargetPaths: targetPaths,
                SafetyWarnings: warnings,
                CanExecute: false,
                BlockingReason: $"未找到目标磁盘 Disk {request.TargetDiskNumber}。");
        }

        if (targetDisk.IsSystem || targetDisk.IsBoot || (targetDisk.BusType != 7 && !targetDisk.IsRemovable))
        {
            string reason = $"安全拦截: Disk {targetDisk.DiskNumber} ({targetDisk.FriendlyName}, BusType={targetDisk.BusTypeName}, IsSystem={targetDisk.IsSystem}, IsBoot={targetDisk.IsBoot}, IsRemovable={targetDisk.IsRemovable}) 不是可写入的 USB 移动存储设备，严禁格式化！";
            log.Warn("UsbCreatorService", reason);
            return new OperationPlan(
                OperationName: "USB Media Creation",
                IsDestructive: true,
                DryRun: true,
                PlannedCommands: plannedCommands,
                TargetPaths: targetPaths,
                SafetyWarnings: warnings,
                CanExecute: false,
                BlockingReason: reason);
        }

        if (targetDisk.SizeBytes <= 0)
        {
            return new OperationPlan(
                OperationName: "USB Media Creation",
                IsDestructive: true,
                DryRun: true,
                PlannedCommands: plannedCommands,
                TargetPaths: targetPaths,
                SafetyWarnings: warnings,
                CanExecute: false,
                BlockingReason: $"Disk {targetDisk.DiskNumber} ({targetDisk.FriendlyName}) 容量为 0 或未插入介质。");
        }

        if (!string.IsNullOrWhiteSpace(request.PeWimPath) && !File.Exists(request.PeWimPath))
        {
            return new OperationPlan(
                OperationName: "USB Media Creation",
                IsDestructive: true,
                DryRun: true,
                PlannedCommands: plannedCommands,
                TargetPaths: targetPaths,
                SafetyWarnings: warnings,
                CanExecute: false,
                BlockingReason: $"指定的 WinPE WIM 文件不存在: {request.PeWimPath}");
        }

        if (!string.IsNullOrWhiteSpace(request.BootSdiPath) && !File.Exists(request.BootSdiPath))
        {
            return new OperationPlan(
                OperationName: "USB Media Creation",
                IsDestructive: true,
                DryRun: true,
                PlannedCommands: plannedCommands,
                TargetPaths: targetPaths,
                SafetyWarnings: warnings,
                CanExecute: false,
                BlockingReason: $"指定的 boot.sdi 文件不存在: {request.BootSdiPath}");
        }

        if (!string.IsNullOrWhiteSpace(request.OsImagePath) && !File.Exists(request.OsImagePath))
        {
            return new OperationPlan(
                OperationName: "USB Media Creation",
                IsDestructive: true,
                DryRun: true,
                PlannedCommands: plannedCommands,
                TargetPaths: targetPaths,
                SafetyWarnings: warnings,
                CanExecute: false,
                BlockingReason: $"指定的系统镜像文件不存在: {request.OsImagePath}");
        }

        UsbPlanDetails details = AnalyzePlanDetails(request, targetDisk.FriendlyName);
        plannedCommands.AddRange(details.PlannedCommands);
        warnings.AddRange(details.SafetyWarnings);

        if (details.IsFat32UnsupportedOversizedEsd)
        {
            return new OperationPlan(
                OperationName: "USB Media Creation",
                IsDestructive: true,
                DryRun: true,
                PlannedCommands: plannedCommands,
                TargetPaths: targetPaths,
                SafetyWarnings: warnings,
                CanExecute: false,
                BlockingReason: "超过 4 GiB 的 .esd 无法直接写入 FAT32 且 DISM /Split-Image 不支持拆分 .esd，请改用 exFAT 或 NTFS 数据分区。");
        }

        if (targetDisk.Partitions.Count > 0)
        {
            string vols = string.Join(", ", targetDisk.Volumes.Select(v => string.IsNullOrEmpty(v.DriveLetter) ? "(无盘符)" : $"{v.DriveLetter} {v.Label}"));
            warnings.Add($"目标 Disk {targetDisk.DiskNumber} ({targetDisk.FriendlyName}) 现有卷 [{vols}] 的数据将在 clean 时被清空！");
        }

        if (!string.IsNullOrWhiteSpace(request.StagingDirectory))
        {
            string stageDir = Path.GetFullPath(request.StagingDirectory);
            targetPaths.Add(Path.Combine(stageDir, "diskpart_plan.txt"));
            targetPaths.Add(Path.Combine(stageDir, "staging_manifest.json"));
            targetPaths.Add(Path.Combine(stageDir, "boot_stage", "prepare_boot.cmd"));
        }

        targetPaths.Add($"\\\\.\\PhysicalDrive{targetDisk.DiskNumber}");

        return new OperationPlan(
            OperationName: "USB Media Creation",
            IsDestructive: true,
            DryRun: false,
            PlannedCommands: plannedCommands,
            TargetPaths: targetPaths,
            SafetyWarnings: warnings,
            CanExecute: true,
            BlockingReason: null);
    }

    public async Task<OperationResult> CreateAsync(
        UsbCreationRequest request,
        bool dryRun,
        IProgress<OperationProgress>? progress = null,
        CancellationToken ct = default)
    {
        progress?.Report(new OperationProgress("安全检查与 USB 布局规划", 10, $"Validating Disk {request.TargetDiskNumber}..."));
        OperationPlan plan = await PreviewAsync(request, ct).ConfigureAwait(false);
        if (!plan.CanExecute)
        {
            return new OperationResult(false, plan.BlockingReason ?? "USB 启动盘校验失败。", Array.Empty<string>(), Array.Empty<string>(), plan.BlockingReason);
        }

        if (!string.IsNullOrWhiteSpace(request.OsImagePath) &&
            (request.OsImagePath.EndsWith(".wim", StringComparison.OrdinalIgnoreCase) ||
             request.OsImagePath.EndsWith(".esd", StringComparison.OrdinalIgnoreCase)))
        {
            _ = await imageDeployService.InspectImageAsync(request.OsImagePath, ct).ConfigureAwait(false);
        }

        UsbPlanDetails details = AnalyzePlanDetails(request, $"Disk {request.TargetDiskNumber}");

        // Safe staging / dry-run path: never touches any physical disk!
        if (dryRun || !string.IsNullOrWhiteSpace(request.StagingDirectory))
        {
            var artifacts = new List<string>();
            if (!string.IsNullOrWhiteSpace(request.StagingDirectory))
            {
                progress?.Report(new OperationProgress("生成安全演练与脚本文件", 60, "Writing staging artifacts..."));
                string stageDir = Path.GetFullPath(request.StagingDirectory);
                Directory.CreateDirectory(stageDir);

                string diskpartPath = Path.Combine(stageDir, "diskpart_plan.txt");
                await File.WriteAllTextAsync(diskpartPath, details.DiskpartScript, Encoding.ASCII, ct).ConfigureAwait(false);
                artifacts.Add(diskpartPath);

                string bootStageDir = Path.Combine(stageDir, "boot_stage");
                Directory.CreateDirectory(bootStageDir);
                string bootCmdPath = Path.Combine(bootStageDir, "prepare_boot.cmd");
                string bootCmdContent = BuildBootStagingScript(request, details);
                await File.WriteAllTextAsync(bootCmdPath, bootCmdContent, new UTF8Encoding(false), ct).ConfigureAwait(false);
                artifacts.Add(bootCmdPath);

                string manifestPath = Path.Combine(stageDir, "staging_manifest.json");
                var manifest = new
                {
                    createdUtc = DateTime.UtcNow,
                    dryRun,
                    targetDiskNumber = request.TargetDiskNumber,
                    layout = request.Layout.ToString(),
                    dataFileSystem = request.DataFileSystem.ToString(),
                    volumeLabel = request.VolumeLabel,
                    includeCa2023Boot = request.IncludeCa2023Boot,
                    requiresFat32WimSplit = details.RequiresFat32WimSplit,
                    hostEfiExBootmgfw = details.EfiExAssets.BootMgfwExPath,
                    hostEfiExBootmgr = details.EfiExAssets.BootMgrExPath,
                    peWimPath = request.PeWimPath,
                    bootSdiPath = request.BootSdiPath,
                    osImagePath = request.OsImagePath,
                    plannedCommands = plan.PlannedCommands,
                    safetyWarnings = plan.SafetyWarnings
                };

                await File.WriteAllTextAsync(
                    manifestPath,
                    JsonSerializer.Serialize(manifest, new JsonSerializerOptions { WriteIndented = true }),
                    new UTF8Encoding(false),
                    ct).ConfigureAwait(false);
                artifacts.Add(manifestPath);
            }

            progress?.Report(new OperationProgress("安全演练完成", 100, "Staged USB plan without modifying any physical disk."));
            return new OperationResult(
                Success: true,
                Summary: !string.IsNullOrWhiteSpace(request.StagingDirectory)
                    ? $"[安全演练/暂存] 已将 diskpart_plan.txt、staging_manifest.json 及引导脚本写入 {Path.GetFullPath(request.StagingDirectory)}，未修改任何物理磁盘。"
                    : $"[Dry-Run] 已完成 Disk {request.TargetDiskNumber} USB 制作命令规划，未执行格式化。",
                ExecutedCommands: plan.PlannedCommands,
                ProducedArtifacts: artifacts);
        }

        // Destructive physical USB execution path (only when dryRun == false AND StagingDirectory == null)
        var executed = new List<string>();
        var produced = new List<string>();

        // Re-verify live USB disk eligibility immediately before running diskpart.exe
        IReadOnlyList<DiskInfo> liveDisks = await diskInspector.GetDisksAsync(ct).ConfigureAwait(false);
        DiskInfo? liveTarget = liveDisks.FirstOrDefault(d => d.DiskNumber == request.TargetDiskNumber);
        if (liveTarget is null ||
            liveTarget.IsSystem ||
            liveTarget.IsBoot ||
            (liveTarget.BusType != 7 && !liveTarget.IsRemovable) ||
            liveTarget.SizeBytes <= 0 ||
            liveTarget.Partitions.Any(p => p.IsSystem || p.IsBoot))
        {
            string reason = liveTarget is null
                ? $"安全拦截: 执行前复检未找到目标磁盘 Disk {request.TargetDiskNumber}。"
                : $"安全拦截: Disk {liveTarget.DiskNumber} ({liveTarget.FriendlyName}, BusType={liveTarget.BusTypeName}, IsSystem={liveTarget.IsSystem}, IsBoot={liveTarget.IsBoot}, IsRemovable={liveTarget.IsRemovable}) 未通过执行前 USB 合规复检，已阻止 diskpart！";
            log.Warn("UsbCreatorService", reason);
            return new OperationResult(false, reason, executed, produced, reason);
        }

        string tempDir = Path.Combine(AppPaths.DefaultWorkspaceDir, "usb_tmp");
        Directory.CreateDirectory(tempDir);
        string scriptFile = Path.Combine(tempDir, $"diskpart_disk{request.TargetDiskNumber}_{Guid.NewGuid():N}.txt");
        try
        {
            await File.WriteAllTextAsync(scriptFile, details.DiskpartScript, Encoding.ASCII, ct).ConfigureAwait(false);

            progress?.Report(new OperationProgress("执行 DiskPart 分区与格式化", 30, $"Running diskpart on Disk {request.TargetDiskNumber}..."));
            ProcessResult dpRes = await runner.RunAsync("diskpart.exe", $"/s \"{scriptFile}\"", useOemCodePage: true, ct: ct).ConfigureAwait(false);
            executed.Add($"diskpart.exe /s \"{scriptFile}\"");
            if (dpRes.ExitCode != 0)
            {
                return new OperationResult(false, "DiskPart 分区执行失败。", executed, produced, dpRes.StandardError + dpRes.StandardOutput);
            }
        }
        finally
        {
            try
            {
                if (File.Exists(scriptFile))
                {
                    File.Delete(scriptFile);
                }
            }
            catch
            {
                // Best-effort temp script cleanup.
            }
        }

        IReadOnlyList<DiskInfo> updatedDisks = await diskInspector.GetDisksAsync(ct).ConfigureAwait(false);
        DiskInfo? updated = updatedDisks.FirstOrDefault(d => d.DiskNumber == request.TargetDiskNumber);
        if (updated is null || updated.Volumes.Count == 0)
        {
            return new OperationResult(false, "分区完成但未能识别 USB 盘符，请在磁盘管理检查。", executed, produced);
        }

        (List<string> efiDrives, string? ca2023EfiDrive, string? dataDrive) = ResolveTargetDriveLetters(updated, request.Layout);
        if (string.IsNullOrEmpty(dataDrive))
        {
            return new OperationResult(false, "分区完成但未能识别 USB 数据分区盘符，请在磁盘管理检查。", executed, produced);
        }

        string dataRoot = dataDrive + "\\";
        string primaryBootRoot = (efiDrives.FirstOrDefault() ?? dataDrive) + "\\";
        string winDir = Path.GetDirectoryName(Environment.SystemDirectory) ?? @"C:\Windows";

        progress?.Report(new OperationProgress("部署 UEFI/BIOS 引导文件", 50, "Writing host EFI boot files via bcdboot..."));

        if (efiDrives.Count > 0)
        {
            foreach (string efiDrive in efiDrives)
            {
                string efiRoot = efiDrive + "\\";
                string bcdbootArgs = $"\"{winDir}\" /s {efiRoot.TrimEnd('\\')} /f UEFI";
                ProcessResult bcdBootRes = await runner.RunAsync("bcdboot.exe", bcdbootArgs, useOemCodePage: true, ct: ct).ConfigureAwait(false);
                executed.Add($"bcdboot.exe {bcdbootArgs}");
                if (bcdBootRes.ExitCode != 0)
                {
                    log.Warn("UsbCreatorService", $"bcdboot warning/error on {efiDrive}: {bcdBootRes.StandardOutput} {bcdBootRes.StandardError}");
                }
            }
        }
        else
        {
            string bcdbootArgs = request.Layout == UsbPartitionLayout.SingleDualBoot
                ? $"\"{winDir}\" /s {primaryBootRoot.TrimEnd('\\')} /f ALL"
                : $"\"{winDir}\" /s {primaryBootRoot.TrimEnd('\\')} /f UEFI";

            ProcessResult bcdBootRes = await runner.RunAsync("bcdboot.exe", bcdbootArgs, useOemCodePage: true, ct: ct).ConfigureAwait(false);
            executed.Add($"bcdboot.exe {bcdbootArgs}");
            if (bcdBootRes.ExitCode != 0)
            {
                log.Warn("UsbCreatorService", $"bcdboot warning/error: {bcdBootRes.StandardOutput} {bcdBootRes.StandardError}");
            }
        }

        if (request.Layout == UsbPartitionLayout.SingleDualBoot)
        {
            ProcessResult bootsectRes = await runner.RunAsync("bootsect.exe", $"/nt60 {primaryBootRoot.TrimEnd('\\')} /mbr", useOemCodePage: true, ct: ct).ConfigureAwait(false);
            executed.Add($"bootsect.exe /nt60 {primaryBootRoot.TrimEnd('\\')} /mbr");
            if (bootsectRes.ExitCode != 0)
            {
                log.Warn("UsbCreatorService", $"bootsect warning: {bootsectRes.StandardOutput}");
            }
        }

        if (request.IncludeCa2023Boot || request.Layout == UsbPartitionLayout.DualCa2011AndCa2023)
        {
            string ca2023Root = (ca2023EfiDrive ?? efiDrives.LastOrDefault() ?? dataDrive) + "\\";
            StageCa2023BootFilesToPartition(ca2023Root, details.EfiExAssets, executed, produced);
        }

        if (!string.IsNullOrWhiteSpace(request.PeWimPath))
        {
            progress?.Report(new OperationProgress("写入 WinPE 启动镜像", 65, "Copying WinPE WIM and SDI..."));
            string sourcesDir = Path.Combine(primaryBootRoot, "sources");
            Directory.CreateDirectory(sourcesDir);
            string destPe = Path.Combine(sourcesDir, "boot.wim");
            File.Copy(request.PeWimPath, destPe, overwrite: true);
            produced.Add(destPe);
            executed.Add($"Copy \"{request.PeWimPath}\" -> \"{destPe}\"");
        }

        if (!string.IsNullOrWhiteSpace(request.BootSdiPath))
        {
            string bootDir = Path.Combine(primaryBootRoot, "boot");
            Directory.CreateDirectory(bootDir);
            string destSdi = Path.Combine(bootDir, "boot.sdi");
            File.Copy(request.BootSdiPath, destSdi, overwrite: true);
            produced.Add(destSdi);
            executed.Add($"Copy \"{request.BootSdiPath}\" -> \"{destSdi}\"");
        }

        if (!string.IsNullOrWhiteSpace(request.OsImagePath))
        {
            progress?.Report(new OperationProgress("复制系统镜像到 USB 数据区", 80, "Staging OS image..."));
            string osFull = Path.GetFullPath(request.OsImagePath);
            string osDestDir = Path.Combine(dataRoot, "sources");
            Directory.CreateDirectory(osDestDir);

            long osSize = new FileInfo(osFull).Length;
            bool isFat32 = details.TargetDataIsFat32;

            if (osFull.EndsWith(".iso", StringComparison.OrdinalIgnoreCase))
            {
                OperationResult? isoResult = await StageIsoToUsbDataAsync(osFull, dataRoot, isFat32, executed, produced, ct).ConfigureAwait(false);
                if (isoResult is not null)
                {
                    return isoResult;
                }
            }
            else if (isFat32 && osSize > Fat32MaxFileBytes)
            {
                if (osFull.EndsWith(".esd", StringComparison.OrdinalIgnoreCase))
                {
                    return new OperationResult(
                        false,
                        "超过 4 GiB 的 .esd 无法直接写入 FAT32 且 DISM /Split-Image 不支持拆分 .esd，请改用 exFAT 或 NTFS。",
                        executed,
                        produced);
                }

                string swmDest = Path.Combine(osDestDir, "install.swm");
                string splitArgs = $"/English /Split-Image /ImageFile:\"{osFull}\" /SWMFile:\"{swmDest}\" /FileSize:3800";
                ProcessResult splitRes = await runner.RunAsync("dism.exe", splitArgs, ct: ct).ConfigureAwait(false);
                executed.Add($"dism.exe {splitArgs}");
                if (splitRes.ExitCode != 0)
                {
                    return new OperationResult(false, "DISM WIM 分卷拆分失败。", executed, produced, splitRes.StandardError + splitRes.StandardOutput);
                }
                produced.Add(swmDest);
            }
            else
            {
                string osDest = Path.Combine(osDestDir, Path.GetFileName(osFull));
                File.Copy(osFull, osDest, overwrite: true);
                produced.Add(osDest);
                executed.Add($"Copy \"{osFull}\" -> \"{osDest}\"");
            }
        }

        progress?.Report(new OperationProgress("完成", 100, "USB bootable media created."));
        return new OperationResult(
            Success: true,
            Summary: $"已成功制作 USB 启动盘 (Disk {request.TargetDiskNumber}, {request.Layout})。",
            ExecutedCommands: executed,
            ProducedArtifacts: produced);
    }

    public static UsbPlanDetails AnalyzePlanDetails(UsbCreationRequest request, string diskLabelForLog = "")
    {
        var plannedCommands = new List<string>();
        var warnings = new List<string>();

        string diskpartScript = BuildDiskpartScript(request);
        plannedCommands.Add($"diskpart.exe /s <diskpart_plan.txt> (Target: Disk {request.TargetDiskNumber}{(string.IsNullOrWhiteSpace(diskLabelForLog) ? "" : $" - {diskLabelForLog}")})");

        foreach (string line in diskpartScript.Split(new[] { "\r\n", "\n" }, StringSplitOptions.RemoveEmptyEntries))
        {
            plannedCommands.Add($"  [diskpart] {line}");
        }

        string winDir = Path.GetDirectoryName(Environment.SystemDirectory) ?? @"C:\Windows";
        if (request.Layout == UsbPartitionLayout.DualCa2011AndCa2023)
        {
            plannedCommands.Add($"bcdboot.exe \"{winDir}\" /s <EFI_CA2011> /f UEFI");
            plannedCommands.Add($"bcdboot.exe \"{winDir}\" /s <EFI_CA2023> /f UEFI");
        }
        else if (request.Layout == UsbPartitionLayout.UefiPlusData)
        {
            plannedCommands.Add($"bcdboot.exe \"{winDir}\" /s <EFI_VOL> /f UEFI");
        }
        else
        {
            plannedCommands.Add($"bcdboot.exe \"{winDir}\" /s <USB_VOL> /f ALL");
            plannedCommands.Add("bootsect.exe /nt60 <USB_VOL> /mbr");
        }

        HostEfiExAssets efiEx = FindHostEfiExAssets(winDir);
        if (request.IncludeCa2023Boot || request.Layout == UsbPartitionLayout.DualCa2011AndCa2023)
        {
            if (!string.IsNullOrEmpty(efiEx.BootMgfwExPath))
            {
                plannedCommands.Add($"Copy \"{efiEx.BootMgfwExPath}\" -> <EFI_CA2023>\\EFI\\Microsoft\\Boot\\bootmgfw.efi & \\EFI\\Boot\\bootx64.efi");
            }
            else
            {
                warnings.Add($"未在主机 {winDir}\\Boot\\EFI_EX 检测到 bootmgfw_EX.efi，CA 2023 引导替换将被跳过。");
            }

            if (!string.IsNullOrEmpty(efiEx.BootMgrExPath))
            {
                plannedCommands.Add($"Copy \"{efiEx.BootMgrExPath}\" -> <EFI_CA2023>\\EFI\\Microsoft\\Boot\\bootmgr.efi");
            }
        }

        if (!string.IsNullOrWhiteSpace(request.PeWimPath))
        {
            plannedCommands.Add($"Copy WinPE \"{Path.GetFullPath(request.PeWimPath)}\" -> <USB_EFI>:\\sources\\boot.wim");
        }

        if (!string.IsNullOrWhiteSpace(request.BootSdiPath))
        {
            plannedCommands.Add($"Copy SDI \"{Path.GetFullPath(request.BootSdiPath)}\" -> <USB_EFI>:\\boot\\boot.sdi");
        }

        bool targetIsFat32 = request.DataFileSystem == UsbFileSystem.Fat32;
        bool requiresFat32WimSplit = false;
        bool unsupportedOversizedEsd = false;

        if (!string.IsNullOrWhiteSpace(request.OsImagePath) && File.Exists(request.OsImagePath))
        {
            string osFull = Path.GetFullPath(request.OsImagePath);
            long osSize = new FileInfo(osFull).Length;
            bool isIso = osFull.EndsWith(".iso", StringComparison.OrdinalIgnoreCase);
            bool isEsd = osFull.EndsWith(".esd", StringComparison.OrdinalIgnoreCase);

            if (targetIsFat32 && osSize > Fat32MaxFileBytes)
            {
                if (isEsd)
                {
                    unsupportedOversizedEsd = true;
                    warnings.Add($"镜像 {Path.GetFileName(osFull)} ({osSize / (1024.0 * 1024 * 1024):F2} GiB) 为 >4 GiB 的 .esd 文件，DISM /Split-Image 不支持拆分 .esd，请改用 exFAT 或 NTFS。");
                }
                else if (isIso)
                {
                    requiresFat32WimSplit = true;
                    warnings.Add($"ISO 镜像 {Path.GetFileName(osFull)} ({osSize / (1024.0 * 1024 * 1024):F2} GiB) 超过 FAT32 4 GiB 上限：将挂载 ISO，跳过超大 install.wim 并使用 DISM /Split-Image 拆分为 <= 3800 MB .swm 分卷。");
                    plannedCommands.Add($"powershell.exe -NoProfile -Command \"Mount-DiskImage -ImagePath '{osFull}' -PassThru\"");
                    plannedCommands.Add("Copy ISO contents (excluding >4 GiB \\sources\\install.wim) -> <USB_DATA>\\");
                    plannedCommands.Add("dism.exe /English /Split-Image /ImageFile:\"<ISO>\\sources\\install.wim\" /SWMFile:\"<USB_DATA>\\sources\\install.swm\" /FileSize:3800");
                    plannedCommands.Add($"powershell.exe -NoProfile -Command \"Dismount-DiskImage -ImagePath '{osFull}'\"");
                }
                else
                {
                    requiresFat32WimSplit = true;
                    warnings.Add($"镜像 {Path.GetFileName(osFull)} ({osSize / (1024.0 * 1024 * 1024):F2} GiB) 超过 FAT32 单文件 4 GiB 上限，将自动使用 DISM 拆分为 <= 3800 MB 的 .swm 分卷。");
                    plannedCommands.Add($"dism.exe /English /Split-Image /ImageFile:\"{osFull}\" /SWMFile:\"<USB_DATA>\\sources\\install.swm\" /FileSize:3800");
                }
            }
            else if (isIso)
            {
                plannedCommands.Add($"powershell.exe -NoProfile -Command \"Mount-DiskImage -ImagePath '{osFull}' -PassThru\"");
                plannedCommands.Add("Copy ISO contents -> <USB_DATA>\\");
                plannedCommands.Add($"powershell.exe -NoProfile -Command \"Dismount-DiskImage -ImagePath '{osFull}'\"");
            }
            else
            {
                plannedCommands.Add($"Copy OS Image \"{osFull}\" -> <USB_DATA>\\sources\\{Path.GetFileName(osFull)}");
            }
        }

        return new UsbPlanDetails(
            DiskpartScript: diskpartScript,
            TargetDataIsFat32: targetIsFat32,
            RequiresFat32WimSplit: requiresFat32WimSplit,
            IsFat32UnsupportedOversizedEsd: unsupportedOversizedEsd,
            EfiExAssets: efiEx,
            PlannedCommands: plannedCommands,
            SafetyWarnings: warnings);
    }

    public static HostEfiExAssets FindHostEfiExAssets(string? windowsDirectory = null)
    {
        string winDir = string.IsNullOrWhiteSpace(windowsDirectory)
            ? (Path.GetDirectoryName(Environment.SystemDirectory) ?? @"C:\Windows")
            : windowsDirectory;
        string efiExDir = Path.Combine(winDir, "Boot", "EFI_EX");
        if (!Directory.Exists(efiExDir))
        {
            return new HostEfiExAssets(null, null);
        }

        string mgfw = Path.Combine(efiExDir, "bootmgfw_EX.efi");
        string mgr = Path.Combine(efiExDir, "bootmgr_EX.efi");

        return new HostEfiExAssets(
            File.Exists(mgfw) ? mgfw : null,
            File.Exists(mgr) ? mgr : null);
    }

    private void StageCa2023BootFilesToPartition(
        string ca2023Root,
        HostEfiExAssets efiEx,
        List<string> executed,
        List<string> produced)
    {
        string msBootDir = Path.Combine(ca2023Root, "EFI", "Microsoft", "Boot");
        string fallbackBootDir = Path.Combine(ca2023Root, "EFI", "Boot");

        if (!string.IsNullOrEmpty(efiEx.BootMgfwExPath) && File.Exists(efiEx.BootMgfwExPath))
        {
            Directory.CreateDirectory(msBootDir);
            Directory.CreateDirectory(fallbackBootDir);

            string destMs = Path.Combine(msBootDir, "bootmgfw.efi");
            File.Copy(efiEx.BootMgfwExPath, destMs, overwrite: true);
            produced.Add(destMs);
            executed.Add($"Copy \"{efiEx.BootMgfwExPath}\" -> \"{destMs}\"");

            string destFallback = Path.Combine(fallbackBootDir, "bootx64.efi");
            File.Copy(efiEx.BootMgfwExPath, destFallback, overwrite: true);
            produced.Add(destFallback);
            executed.Add($"Copy \"{efiEx.BootMgfwExPath}\" -> \"{destFallback}\"");
        }
        else
        {
            log.Warn("UsbCreatorService", "Host bootmgfw_EX.efi not found under %WINDIR%\\Boot\\EFI_EX; skipping CA 2023 bootmgfw override.");
        }

        if (!string.IsNullOrEmpty(efiEx.BootMgrExPath) && File.Exists(efiEx.BootMgrExPath))
        {
            Directory.CreateDirectory(msBootDir);
            string destMgr = Path.Combine(msBootDir, "bootmgr.efi");
            File.Copy(efiEx.BootMgrExPath, destMgr, overwrite: true);
            produced.Add(destMgr);
            executed.Add($"Copy \"{efiEx.BootMgrExPath}\" -> \"{destMgr}\"");
        }
        else
        {
            log.Info("UsbCreatorService", "Host bootmgr_EX.efi not present under %WINDIR%\\Boot\\EFI_EX; skipping optional bootmgr_EX copy.");
        }
    }

    private async Task<OperationResult?> StageIsoToUsbDataAsync(
        string isoPath,
        string dataRoot,
        bool isFat32,
        List<string> executed,
        List<string> produced,
        CancellationToken ct)
    {
        string escapedIso = isoPath.Replace("'", "''");
        string mountCmd = $"-NoProfile -Command \"$img = Mount-DiskImage -ImagePath '{escapedIso}' -PassThru; ($img | Get-Volume).DriveLetter\"";

        try
        {
            ProcessResult mountRes = await runner.RunAsync("powershell.exe", mountCmd, useOemCodePage: false, ct: ct).ConfigureAwait(false);
            executed.Add($"powershell.exe {mountCmd}");
            if (mountRes.ExitCode != 0)
            {
                return new OperationResult(false, "挂载 ISO 失败。", executed, produced, mountRes.StandardError + mountRes.StandardOutput);
            }

            string? drive = mountRes.StandardOutput.Trim().Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries).LastOrDefault()?.Trim();
            if (string.IsNullOrWhiteSpace(drive))
            {
                return new OperationResult(false, "ISO 挂载成功但未能获取盘符。", executed, produced);
            }

            string isoRoot = $"{drive[0]}:\\";
            string installWim = Path.Combine(isoRoot, "sources", "install.wim");
            string installEsd = Path.Combine(isoRoot, "sources", "install.esd");

            bool skipOversizedWim = false;
            if (isFat32 && File.Exists(installEsd) && new FileInfo(installEsd).Length > Fat32MaxFileBytes)
            {
                return new OperationResult(
                    false,
                    "ISO 内的 \\sources\\install.esd 超过 4 GiB，DISM /Split-Image 不支持拆分 .esd，请改用 exFAT/NTFS 数据分区 (UefiPlusData)。",
                    executed,
                    produced);
            }

            if (isFat32 && File.Exists(installWim) && new FileInfo(installWim).Length > Fat32MaxFileBytes)
            {
                skipOversizedWim = true;
            }

            foreach (string srcFile in Directory.EnumerateFiles(isoRoot, "*", SearchOption.AllDirectories))
            {
                ct.ThrowIfCancellationRequested();
                if (skipOversizedWim && string.Equals(srcFile, installWim, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                string rel = Path.GetRelativePath(isoRoot, srcFile);
                string dstFile = Path.Combine(dataRoot, rel);
                string? dstDir = Path.GetDirectoryName(dstFile);
                if (!string.IsNullOrEmpty(dstDir))
                {
                    Directory.CreateDirectory(dstDir);
                }

                File.Copy(srcFile, dstFile, overwrite: true);
            }

            executed.Add($"Copy ISO tree from {isoRoot} -> {dataRoot}" + (skipOversizedWim ? " (skipped >4 GiB install.wim)" : ""));

            if (skipOversizedWim)
            {
                string swmDest = Path.Combine(dataRoot, "sources", "install.swm");
                Directory.CreateDirectory(Path.GetDirectoryName(swmDest)!);
                string splitArgs = $"/English /Split-Image /ImageFile:\"{installWim}\" /SWMFile:\"{swmDest}\" /FileSize:3800";
                ProcessResult splitRes = await runner.RunAsync("dism.exe", splitArgs, ct: ct).ConfigureAwait(false);
                executed.Add($"dism.exe {splitArgs}");
                if (splitRes.ExitCode != 0)
                {
                    return new OperationResult(false, "DISM ISO install.wim 分卷拆分失败。", executed, produced, splitRes.StandardError + splitRes.StandardOutput);
                }

                produced.Add(swmDest);
            }
            else
            {
                produced.Add(dataRoot);
            }

            return null;
        }
        finally
        {
            string dismountCmd = $"-NoProfile -Command \"Dismount-DiskImage -ImagePath '{escapedIso}' -ErrorAction SilentlyContinue\"";
            try
            {
                await runner.RunAsync("powershell.exe", dismountCmd, useOemCodePage: false, ct: CancellationToken.None).ConfigureAwait(false);
                executed.Add($"powershell.exe {dismountCmd}");
            }
            catch
            {
                // Best effort dismount.
            }
        }
    }

    private static (List<string> EfiDrives, string? Ca2023EfiDrive, string? DataDrive) ResolveTargetDriveLetters(
        DiskInfo disk,
        UsbPartitionLayout layout)
    {
        var efiDrives = new List<string>();
        string? ca2023EfiDrive = null;

        if (layout == UsbPartitionLayout.SingleDualBoot)
        {
            string? onlyDrive = disk.Volumes.FirstOrDefault(v => !string.IsNullOrEmpty(v.DriveLetter))?.DriveLetter;
            if (!string.IsNullOrEmpty(onlyDrive))
            {
                efiDrives.Add(onlyDrive);
            }
            return (efiDrives, onlyDrive, onlyDrive);
        }

        foreach (VolumeInfo v in disk.Volumes)
        {
            if (string.IsNullOrEmpty(v.DriveLetter))
            {
                continue;
            }

            bool isLabeledEfi = v.Label.Equals("JSYEFI", StringComparison.OrdinalIgnoreCase) ||
                                v.Label.Equals("EFI_CA2011", StringComparison.OrdinalIgnoreCase) ||
                                v.Label.Equals("EFI_CA2023", StringComparison.OrdinalIgnoreCase);

            if (isLabeledEfi)
            {
                efiDrives.Add(v.DriveLetter);
                if (v.Label.Equals("EFI_CA2023", StringComparison.OrdinalIgnoreCase))
                {
                    ca2023EfiDrive = v.DriveLetter;
                }
            }
        }

        // Fallback if labels weren't preserved
        if (efiDrives.Count == 0)
        {
            var espLetters = disk.Partitions
                .Where(p => p.PartitionType.Equals("ESP", StringComparison.OrdinalIgnoreCase) && !string.IsNullOrEmpty(p.DriveLetter))
                .Select(p => p.DriveLetter)
                .ToList();
            efiDrives.AddRange(espLetters);
        }

        string? dataDrive = disk.Volumes
            .Where(v => !string.IsNullOrEmpty(v.DriveLetter) && !efiDrives.Contains(v.DriveLetter, StringComparer.OrdinalIgnoreCase))
            .Select(v => v.DriveLetter)
            .LastOrDefault()
            ?? disk.Volumes.LastOrDefault(v => !string.IsNullOrEmpty(v.DriveLetter))?.DriveLetter;

        ca2023EfiDrive ??= efiDrives.LastOrDefault();
        return (efiDrives, ca2023EfiDrive, dataDrive);
    }

    public static string BuildDiskpartScript(UsbCreationRequest request)
    {
        string label = SanitizeLabel(string.IsNullOrWhiteSpace(request.VolumeLabel) ? "JSYOS_USB" : request.VolumeLabel);
        string dataFs = request.DataFileSystem switch
        {
            UsbFileSystem.Fat32 => "fat32",
            UsbFileSystem.ExFat => "exfat",
            UsbFileSystem.Ntfs => "ntfs",
            _ => "exfat"
        };

        var sb = new StringBuilder();
        sb.AppendLine($"select disk {request.TargetDiskNumber}");
        sb.AppendLine("clean");

        switch (request.Layout)
        {
            case UsbPartitionLayout.SingleDualBoot:
                sb.AppendLine("convert mbr");
                sb.AppendLine("create partition primary");
                sb.AppendLine($"format fs={dataFs} quick label=\"{label}\"");
                sb.AppendLine("active");
                sb.AppendLine("assign");
                break;

            case UsbPartitionLayout.UefiPlusData:
                sb.AppendLine("convert gpt");
                sb.AppendLine("create partition efi size=512");
                sb.AppendLine("format fs=fat32 quick label=\"JSYEFI\"");
                sb.AppendLine("assign");
                sb.AppendLine("create partition primary");
                sb.AppendLine($"format fs={dataFs} quick label=\"{label}\"");
                sb.AppendLine("assign");
                break;

            case UsbPartitionLayout.DualCa2011AndCa2023:
                sb.AppendLine("convert gpt");
                sb.AppendLine("create partition efi size=512");
                sb.AppendLine("format fs=fat32 quick label=\"EFI_CA2011\"");
                sb.AppendLine("assign");
                sb.AppendLine("create partition efi size=512");
                sb.AppendLine("format fs=fat32 quick label=\"EFI_CA2023\"");
                sb.AppendLine("assign");
                sb.AppendLine("create partition primary");
                sb.AppendLine($"format fs={dataFs} quick label=\"{label}\"");
                sb.AppendLine("assign");
                break;
        }

        sb.AppendLine("exit");
        return sb.ToString();
    }

    public static string BuildBootStagingScript(UsbCreationRequest request, UsbPlanDetails? details = null)
    {
        details ??= AnalyzePlanDetails(request);
        string winDir = Path.GetDirectoryName(Environment.SystemDirectory) ?? @"C:\Windows";

        var sb = new StringBuilder();
        sb.AppendLine("@echo off");
        sb.AppendLine("REM JSYOS Studio USB Boot Staging Script (Safe Preview)");
        sb.AppendLine($"REM Layout: {request.Layout}, DataFS: {request.DataFileSystem}, CA2023: {request.IncludeCa2023Boot}");
        sb.AppendLine("REM Uses host Windows Boot EFI files and bcdboot/bootsect (no oscdimg.exe required).");
        sb.AppendLine($"echo Target Disk: {request.TargetDiskNumber}");

        if (request.Layout == UsbPartitionLayout.DualCa2011AndCa2023)
        {
            sb.AppendLine($"REM bcdboot.exe \"{winDir}\" /s <EFI_CA2011> /f UEFI");
            sb.AppendLine($"REM bcdboot.exe \"{winDir}\" /s <EFI_CA2023> /f UEFI");
        }
        else if (request.Layout == UsbPartitionLayout.UefiPlusData)
        {
            sb.AppendLine($"REM bcdboot.exe \"{winDir}\" /s <EFI_VOL> /f UEFI");
        }
        else
        {
            sb.AppendLine($"REM bcdboot.exe \"{winDir}\" /s <USB_VOL> /f ALL");
            sb.AppendLine("REM bootsect.exe /nt60 <USB_VOL> /mbr");
        }

        if (request.IncludeCa2023Boot || request.Layout == UsbPartitionLayout.DualCa2011AndCa2023)
        {
            if (!string.IsNullOrEmpty(details.EfiExAssets.BootMgfwExPath))
            {
                sb.AppendLine($"REM copy /Y \"{details.EfiExAssets.BootMgfwExPath}\" <EFI_CA2023>\\EFI\\Microsoft\\Boot\\bootmgfw.efi");
                sb.AppendLine($"REM copy /Y \"{details.EfiExAssets.BootMgfwExPath}\" <EFI_CA2023>\\EFI\\Boot\\bootx64.efi");
            }
            if (!string.IsNullOrEmpty(details.EfiExAssets.BootMgrExPath))
            {
                sb.AppendLine($"REM copy /Y \"{details.EfiExAssets.BootMgrExPath}\" <EFI_CA2023>\\EFI\\Microsoft\\Boot\\bootmgr.efi");
            }
        }

        if (!string.IsNullOrWhiteSpace(request.PeWimPath))
        {
            sb.AppendLine($"echo PE WIM: \"{request.PeWimPath}\"");
        }
        if (!string.IsNullOrWhiteSpace(request.BootSdiPath))
        {
            sb.AppendLine($"echo Boot SDI: \"{request.BootSdiPath}\"");
        }
        if (!string.IsNullOrWhiteSpace(request.OsImagePath))
        {
            sb.AppendLine($"echo OS Image: \"{request.OsImagePath}\"");
            if (details.RequiresFat32WimSplit)
            {
                sb.AppendLine("REM dism.exe /English /Split-Image /ImageFile:\"<SOURCE>\\install.wim\" /SWMFile:\"<USB_DATA>\\sources\\install.swm\" /FileSize:3800");
            }
        }

        return sb.ToString();
    }

    private static string SanitizeLabel(string label)
    {
        var chars = label.Where(c => char.IsLetterOrDigit(c) || c == '_' || c == '-').Take(11).ToArray();
        return chars.Length == 0 ? "JSYOS_USB" : new string(chars);
    }
}
