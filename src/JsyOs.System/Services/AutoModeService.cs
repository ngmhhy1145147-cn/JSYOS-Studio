using System.Globalization;
using System.Security;
using System.Security.Cryptography;
using System.Text;
using JsyOs.Core.Abstractions;
using JsyOs.Core.Models;

namespace JsyOs.System.Services;

public sealed class AutoModeService(
    IDiskInspector diskInspector,
    IWinPeService winPeService,
    IImageDeployService imageDeployService,
    IDirectDeployService directDeployService,
    IUsbCreatorService usbCreatorService,
    IUserDataBackupService userDataBackupService,
    ILogService log,
    IOneClickWinPeService? oneClickWinPeService = null,
    IDriverBackupService? driverBackupService = null,
    IOfflineWindowsPatcher? offlinePatcher = null) : IAutoModeService
{
    private const string DefaultLoaderGuid = "{0db61bc1-4b2f-4c2e-b2c2-282841c096b4}";
    private const string DefaultSdiGuid = "{97f54654-9745-4b9c-aeab-907558fe1510}";
    private const long RecommendedMinFreeBytes = 20L * 1024 * 1024 * 1024;

    private static readonly HashSet<string> ExcludedDirectoryNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "Windows",
        "$Recycle.Bin",
        "System Volume Information",
        "_test_tmp",
        "_tmp",
        "_nuget",
        "_dotnet_home",
        "staged_image",
        "system_backups",
        "pe",
        "tmp",
        "usb_tmp",
        "driverbackup",
        "user_backups",
        "Program Files",
        "Program Files (x86)",
        "ProgramData",
        "AppData",
        ".git",
        "node_modules"
    };

    private static readonly string[] ExcludedRelativeSubpaths =
    {
        @"workspace\staged_image",
        @"workspace\system_backups",
        @"workspace\pe",
        @"workspace\tmp"
    };

    public async Task<AutoModeDetectionResult> DetectAsync(AppSettings settings, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(settings);

        var diagnostics = new List<string>();
        IReadOnlyList<DiskInfo> disks = await diskInspector.GetDisksAsync(ct).ConfigureAwait(false);

        string systemDriveRoot = NormalizeDriveRoot(Path.GetPathRoot(Environment.SystemDirectory));

        // 1. Eligible USB disks: strict filter
        var eligibleUsbDisks = disks
            .Where(IsEligibleUsbDisk)
            .OrderBy(d => d.DiskNumber)
            .ToList();

        // 2. Non-removable NTFS volumes
        var targetVolumes = new List<AutoDetectedTargetVolume>();
        var seenRoots = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (DiskInfo disk in disks)
        {
            ct.ThrowIfCancellationRequested();
            if (disk.BusType == 7 || disk.IsRemovable)
            {
                continue;
            }

            foreach (VolumeInfo vol in disk.Volumes)
            {
                if (string.IsNullOrWhiteSpace(vol.DriveLetter) ||
                    vol.TotalBytes <= 0 ||
                    !string.Equals(vol.FileSystem, "NTFS", StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(vol.DriveType, "Removable", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                string rootPath = NormalizeDriveRoot(vol.DriveLetter);
                if (string.IsNullOrEmpty(rootPath) || !seenRoots.Add(rootPath))
                {
                    continue;
                }

                PartitionInfo? matchingPart = disk.Partitions.FirstOrDefault(p =>
                    string.Equals(NormalizeDriveRoot(p.DriveLetter), rootPath, StringComparison.OrdinalIgnoreCase));

                bool matchesSystemDrive = !string.IsNullOrEmpty(systemDriveRoot) &&
                                          string.Equals(rootPath, systemDriveRoot, StringComparison.OrdinalIgnoreCase);

                bool isSystemOrBoot = matchesSystemDrive ||
                    (matchingPart is not null
                        ? (matchingPart.IsSystem || matchingPart.IsBoot)
                        : (disk.Partitions.Count == 0 && (disk.IsSystem || disk.IsBoot)));

                string volLabel = string.IsNullOrWhiteSpace(vol.Label) ? "本地磁盘" : vol.Label.Trim();
                string sysTag = isSystemOrBoot ? ", 系统/引导盘" : string.Empty;
                string display = $"{rootPath.TrimEnd('\\')} ({volLabel}, {FormatBytes(vol.FreeBytes)} 可用 / {FormatBytes(vol.TotalBytes)}{sysTag})";

                targetVolumes.Add(new AutoDetectedTargetVolume(
                    RootPath: rootPath,
                    DiskNumber: disk.DiskNumber,
                    Label: volLabel,
                    FileSystem: vol.FileSystem,
                    FreeBytes: vol.FreeBytes,
                    TotalBytes: vol.TotalBytes,
                    IsSystemOrBoot: isSystemOrBoot,
                    DiskPartitionStyle: disk.PartitionStyle,
                    DisplayLabel: display));
            }
        }

        // Fallback if WMI returned zero disks (e.g. restricted environment)
        if (disks.Count == 0)
        {
            foreach (DriveInfo drive in DriveInfo.GetDrives())
            {
                ct.ThrowIfCancellationRequested();
                try
                {
                    if (!drive.IsReady || drive.DriveType != DriveType.Fixed ||
                        !string.Equals(drive.DriveFormat, "NTFS", StringComparison.OrdinalIgnoreCase))
                    {
                        continue;
                    }

                    string rootPath = NormalizeDriveRoot(drive.RootDirectory.FullName);
                    if (string.IsNullOrEmpty(rootPath) || !seenRoots.Add(rootPath))
                    {
                        continue;
                    }

                    bool isSys = !string.IsNullOrEmpty(systemDriveRoot) &&
                                 string.Equals(rootPath, systemDriveRoot, StringComparison.OrdinalIgnoreCase);
                    string label = string.IsNullOrWhiteSpace(drive.VolumeLabel) ? "本地磁盘" : drive.VolumeLabel.Trim();
                    string sysTag = isSys ? ", 系统/引导盘" : string.Empty;
                    string display = $"{rootPath.TrimEnd('\\')} ({label}, {FormatBytes(drive.AvailableFreeSpace)} 可用 / {FormatBytes(drive.TotalSize)}{sysTag})";

                    targetVolumes.Add(new AutoDetectedTargetVolume(
                        RootPath: rootPath,
                        DiskNumber: -1,
                        Label: label,
                        FileSystem: drive.DriveFormat,
                        FreeBytes: drive.AvailableFreeSpace,
                        TotalBytes: drive.TotalSize,
                        IsSystemOrBoot: isSys,
                        DiskPartitionStyle: PartitionStyle.Unknown,
                        DisplayLabel: display));
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or SecurityException)
                {
                    diagnostics.Add($"跳过不可访问驱动器 {drive.Name}: {ex.Message}");
                }
            }
        }

        targetVolumes = targetVolumes
            .OrderByDescending(v => v.IsSystemOrBoot)
            .ThenBy(v => v.RootPath, StringComparer.OrdinalIgnoreCase)
            .ToList();

        // 3. WinPE assets
        IReadOnlyList<(string WimPath, string SdiPath, string Label)> discoveredPe =
            await winPeService.DiscoverLocalPeAssetsAsync(ct).ConfigureAwait(false);

        var peAssets = new List<AutoDetectedImage>();
        var seenPeWims = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        void AddPeAsset(string wimPath, string label)
        {
            if (string.IsNullOrWhiteSpace(wimPath) || !File.Exists(wimPath))
            {
                return;
            }

            string full = Path.GetFullPath(wimPath);
            if (!seenPeWims.Add(full))
            {
                return;
            }

            long size = 0;
            DateTime mtime = DateTime.MinValue;
            try
            {
                var fi = new FileInfo(full);
                size = fi.Length;
                mtime = fi.LastWriteTimeUtc;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or SecurityException)
            {
                diagnostics.Add($"无法读取 WinPE 文件信息 {full}: {ex.Message}");
            }

            string display = $"{label} ({Path.GetFileName(full)}, {FormatBytes(size)})";
            peAssets.Add(new AutoDetectedImage(
                FilePath: full,
                Format: ImageFormat.Wim,
                SizeBytes: size,
                LastWriteTimeUtc: mtime,
                DisplayLabel: display,
                IsWinPe: true));
        }

        foreach ((string wimPath, string _, string label) in discoveredPe)
        {
            AddPeAsset(wimPath, label);
        }

        string? recommendedPeWim = discoveredPe.FirstOrDefault().WimPath;
        string? recommendedPeSdi = discoveredPe.FirstOrDefault().SdiPath;

        if (string.IsNullOrWhiteSpace(recommendedPeWim) &&
            !string.IsNullOrWhiteSpace(settings.CustomPeWimPath) &&
            File.Exists(settings.CustomPeWimPath) &&
            !string.IsNullOrWhiteSpace(settings.CustomBootSdiPath) &&
            File.Exists(settings.CustomBootSdiPath))
        {
            recommendedPeWim = Path.GetFullPath(settings.CustomPeWimPath);
            recommendedPeSdi = Path.GetFullPath(settings.CustomBootSdiPath);
            AddPeAsset(recommendedPeWim, "自定义 WinPE");
        }

        // 4. OS Image discovery (.iso, .wim, .esd)
        List<AutoDetectedImage> osImages = await Task.Run(
            () => DiscoverOsImages(settings, targetVolumes, diagnostics, ct),
            ct).ConfigureAwait(false);

        string? recommendedTargetRoot =
            targetVolumes.FirstOrDefault(v =>
                v.IsSystemOrBoot &&
                !string.IsNullOrEmpty(systemDriveRoot) &&
                string.Equals(v.RootPath, systemDriveRoot, StringComparison.OrdinalIgnoreCase))?.RootPath
            ?? targetVolumes.FirstOrDefault(v => v.IsSystemOrBoot)?.RootPath
            ?? targetVolumes.FirstOrDefault(v => v.FreeBytes >= RecommendedMinFreeBytes)?.RootPath
            ?? targetVolumes.FirstOrDefault()?.RootPath;

        diagnostics.Add(
            $"检测汇总: 系统镜像 {osImages.Count} 个, WinPE 资源 {peAssets.Count} 个, NTFS 卷 {targetVolumes.Count} 个, 合规 USB 磁盘 {eligibleUsbDisks.Count} 个。");

        return new AutoModeDetectionResult(
            OsImages: osImages,
            PeAssets: peAssets,
            TargetVolumes: targetVolumes,
            EligibleUsbDisks: eligibleUsbDisks,
            RecommendedOsImagePath: osImages.FirstOrDefault()?.FilePath,
            RecommendedPeWimPath: recommendedPeWim,
            RecommendedPeSdiPath: recommendedPeSdi,
            RecommendedTargetRoot: recommendedTargetRoot,
            RecommendedUsbDiskNumber: eligibleUsbDisks.FirstOrDefault()?.DiskNumber,
            Diagnostics: diagnostics);
    }

    public AutoModeSafeDefaults GetSafeDefaults(AutoWorkflowKind workflow, AutoModeDetectionResult detection)
    {
        return new AutoModeSafeDefaults(
            ExportDrivers: true,
            InjectUnattend: true,
            BypassWin11Requirements: true,
            ForceLocalAdmin: true,
            FormatTargetBeforeDeploy: false,
            IncludeCa2023Boot: true,
            UsbLayout: UsbPartitionLayout.UefiPlusData,
            UsbFileSystem: UsbFileSystem.ExFat,
            BcdBootMode: BcdBootMode.AddLast,
            BcdTimeoutSeconds: 10,
            UseOfflineWinPeForSystemDrive: true);
    }

    public string ComputeConfirmationToken(AutoModeExecutionRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);

        string canonical = string.Join(
            "|",
            request.Workflow.ToString(),
            NormalizeTokenPath(request.ImagePath),
            request.ImageIndex.ToString(CultureInfo.InvariantCulture),
            NormalizeTokenPath(request.TargetRootOrFolder),
            request.TargetUsbDiskNumber?.ToString(CultureInfo.InvariantCulture) ?? string.Empty,
            NormalizeTokenPath(request.PeWimPath),
            NormalizeTokenPath(request.PeSdiPath),
            request.Defaults.ExportDrivers ? "1" : "0",
            request.Defaults.InjectUnattend ? "1" : "0",
            request.Defaults.BypassWin11Requirements ? "1" : "0",
            request.Defaults.ForceLocalAdmin ? "1" : "0",
            request.Defaults.FormatTargetBeforeDeploy ? "1" : "0",
            request.Defaults.IncludeCa2023Boot ? "1" : "0",
            request.Defaults.UsbLayout.ToString(),
            request.Defaults.UsbFileSystem.ToString(),
            request.Defaults.BcdBootMode.ToString(),
            request.Defaults.BcdTimeoutSeconds.ToString(CultureInfo.InvariantCulture),
            request.Defaults.UseOfflineWinPeForSystemDrive ? "1" : "0",
            request.DryRun ? "1" : "0");

        byte[] hash = SHA256.HashData(Encoding.UTF8.GetBytes(canonical));
        return Convert.ToHexString(hash);
    }

    public async Task<OperationPlan> PreviewExecutionAsync(
        AutoModeExecutionRequest request,
        AppSettings settings,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(settings);

        switch (request.Workflow)
        {
            case AutoWorkflowKind.OsReinstall:
                return await PreviewOsReinstallAsync(request, settings, ct).ConfigureAwait(false);

            case AutoWorkflowKind.WinPeProvision:
                return await PreviewWinPeProvisionAsync(request, settings, ct).ConfigureAwait(false);

            case AutoWorkflowKind.UsbBootCreator:
                return await PreviewUsbCreationAsync(request, settings, ct).ConfigureAwait(false);

            case AutoWorkflowKind.UserDataBackup:
                return PreviewUserDataBackup(request, settings);

            default:
                return new OperationPlan(
                    OperationName: "Auto Mode Operation",
                    IsDestructive: false,
                    DryRun: request.DryRun,
                    PlannedCommands: Array.Empty<string>(),
                    TargetPaths: Array.Empty<string>(),
                    SafetyWarnings: Array.Empty<string>(),
                    CanExecute: false,
                    BlockingReason: $"不支持的自动模式任务类型: {request.Workflow}");
        }
    }

    public async Task<OperationResult> ExecuteAsync(
        AutoModeExecutionRequest request,
        AppSettings settings,
        IProgress<OperationProgress>? progress = null,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(settings);

        // 1. Mandatory Backend Confirmation Gate for destructive workflows when !DryRun
        if (IsDestructiveWorkflow(request.Workflow) && !request.DryRun)
        {
            string expectedToken = ComputeConfirmationToken(request);
            if (!request.ExplicitConfirmationAccepted ||
                string.IsNullOrWhiteSpace(request.ConfirmationToken) ||
                !string.Equals(request.ConfirmationToken, expectedToken, StringComparison.Ordinal))
            {
                string blockedMsg = "安全拦截：破坏性磁盘/引导写入操作未获得匹配的显式确认令牌，已阻止执行。";
                log.Warn("AutoModeService", $"{blockedMsg} Workflow={request.Workflow}, Accepted={request.ExplicitConfirmationAccepted}");
                return new OperationResult(
                    Success: false,
                    Summary: blockedMsg,
                    ExecutedCommands: Array.Empty<string>(),
                    ProducedArtifacts: Array.Empty<string>(),
                    ErrorDetail: "ExplicitConfirmationAccepted must be true and ConfirmationToken must match ComputeConfirmationToken(request).");
            }
        }

        // 2. Unconditionally block FormatTargetBeforeDeploy == true on fixed partitions in Auto Mode
        if (request.Workflow != AutoWorkflowKind.UsbBootCreator && request.Defaults.FormatTargetBeforeDeploy)
        {
            string msg = "安全拦截：Auto Mode 严禁对固定磁盘分区执行格式化操作 (FormatTargetBeforeDeploy 必须为 false)。";
            log.Warn("AutoModeService", msg);
            return new OperationResult(false, msg, Array.Empty<string>(), Array.Empty<string>(), msg);
        }

        switch (request.Workflow)
        {
            case AutoWorkflowKind.OsReinstall:
                return await ExecuteOsReinstallAsync(request, settings, progress, ct).ConfigureAwait(false);

            case AutoWorkflowKind.WinPeProvision:
                return await ExecuteWinPeProvisionAsync(request, settings, progress, ct).ConfigureAwait(false);

            case AutoWorkflowKind.UsbBootCreator:
                return await ExecuteUsbCreationAsync(request, progress, ct).ConfigureAwait(false);

            case AutoWorkflowKind.UserDataBackup:
                return await ExecuteUserDataBackupAsync(request, settings, progress, ct).ConfigureAwait(false);

            default:
                return new OperationResult(false, $"不支持的自动模式任务类型: {request.Workflow}", Array.Empty<string>(), Array.Empty<string>());
        }
    }

    private async Task<OperationPlan> PreviewOsReinstallAsync(
        AutoModeExecutionRequest request,
        AppSettings settings,
        CancellationToken ct)
    {
        if (request.Defaults.FormatTargetBeforeDeploy)
        {
            return BlockedPlan(
                "Auto Mode OS Reinstall",
                isDestructive: true,
                request.DryRun,
                "安全拦截：Auto Mode 禁止在系统重装时格式化固定磁盘分区 (FormatTargetBeforeDeploy=true)。");
        }

        if (string.IsNullOrWhiteSpace(request.ImagePath) || !File.Exists(request.ImagePath))
        {
            return BlockedPlan(
                "Auto Mode OS Reinstall",
                isDestructive: true,
                request.DryRun,
                $"未找到有效的系统镜像文件: {request.ImagePath}");
        }

        if (request.ImageIndex < 1)
        {
            return BlockedPlan(
                "Auto Mode OS Reinstall",
                isDestructive: true,
                request.DryRun,
                $"系统映像索引无效: {request.ImageIndex}");
        }

        string targetRoot = NormalizeDriveRoot(request.TargetRootOrFolder);
        if (string.IsNullOrEmpty(targetRoot))
        {
            return BlockedPlan(
                "Auto Mode OS Reinstall",
                isDestructive: true,
                request.DryRun,
                $"无效的目标系统分区: {request.TargetRootOrFolder}");
        }

        IReadOnlyList<DiskInfo> disks = await diskInspector.GetDisksAsync(ct).ConfigureAwait(false);
        if (IsProtectedNonTargetPartition(targetRoot, disks, out string? protectionReason))
        {
            return BlockedPlan("Auto Mode OS Reinstall", isDestructive: true, request.DryRun, protectionReason!);
        }

        DeploymentRequest deployReq = BuildDeploymentRequest(request, settings, targetRoot);
        bool isSystemTarget = IsSystemOrBootTarget(targetRoot, disks);

        if (isSystemTarget)
        {
            OperationPlan prepPlan = await imageDeployService.PreviewDeploymentAsync(deployReq, ct).ConfigureAwait(false);
            var warnings = new List<string>(prepPlan.SafetyWarnings)
            {
                $"目标 {targetRoot} 为当前系统/引导分区，Auto Mode 将自动采用安全 WinPE 离线部署准备流程，不会在运行中格式化 {targetRoot.TrimEnd('\\')}。"
            };

            return prepPlan with
            {
                OperationName = "Auto Mode OS Reinstall (WinPE Offline Prep)",
                IsDestructive = true,
                DryRun = request.DryRun,
                SafetyWarnings = warnings
            };
        }

        UnattendOptions unattend = BuildAutoUnattendOptions(settings, request.Defaults);
        OperationPlan directPlan = await directDeployService.PreviewDirectDeployAsync(
            deployReq,
            request.Defaults.InjectUnattend ? unattend : null,
            formatTarget: false,
            ct).ConfigureAwait(false);

        return directPlan with
        {
            OperationName = "Auto Mode OS Reinstall (Non-System NTFS Direct Deploy)",
            IsDestructive = true,
            DryRun = request.DryRun
        };
    }

    private async Task<OperationResult> ExecuteOsReinstallAsync(
        AutoModeExecutionRequest request,
        AppSettings settings,
        IProgress<OperationProgress>? progress,
        CancellationToken ct)
    {
        OperationPlan plan = await PreviewOsReinstallAsync(request, settings, ct).ConfigureAwait(false);
        if (!plan.CanExecute)
        {
            return new OperationResult(false, plan.BlockingReason ?? "系统重装参数校验失败。", Array.Empty<string>(), Array.Empty<string>(), plan.BlockingReason);
        }

        string targetRoot = NormalizeDriveRoot(request.TargetRootOrFolder);
        IReadOnlyList<DiskInfo> disks = await diskInspector.GetDisksAsync(ct).ConfigureAwait(false);
        DeploymentRequest deployReq = BuildDeploymentRequest(request, settings, targetRoot);

        if (IsSystemOrBootTarget(targetRoot, disks))
        {
            UnattendOptions autoUnattend = BuildAutoUnattendOptions(settings, request.Defaults);
            if (imageDeployService is ImageDeployService concreteDeploy)
            {
                return await concreteDeploy.PrepareDeploymentAsync(deployReq, autoUnattend, request.DryRun, progress, ct).ConfigureAwait(false);
            }

            if (!request.DryRun && request.Defaults.ExportDrivers && driverBackupService is not null)
            {
                string drvDir = Path.Combine(deployReq.WorkingDirectory, "driverbackup");
                OperationResult drvRes = await driverBackupService.BackupDriversAsync(drvDir, dryRun: false, progress, ct).ConfigureAwait(false);
                if (!drvRes.Success)
                {
                    return drvRes;
                }
            }

            if (!request.DryRun && autoUnattend.PreserveWifiProfiles && offlinePatcher is not null)
            {
                string wifiDir = Path.Combine(deployReq.WorkingDirectory, "wifibackup");
                await offlinePatcher.ExportWifiProfilesAsync(wifiDir, dryRun: false, ct).ConfigureAwait(false);
            }

            return await imageDeployService.PrepareDeploymentAsync(deployReq, request.DryRun, progress, ct).ConfigureAwait(false);
        }

        UnattendOptions? unattend = request.Defaults.InjectUnattend
            ? BuildAutoUnattendOptions(settings, request.Defaults)
            : null;

        // Strictly never format target in Auto Mode
        return await directDeployService.DirectDeployAsync(
            deployReq,
            unattend,
            formatTarget: false,
            setOneTimeBoot: false,
            dryRun: request.DryRun,
            progress,
            ct).ConfigureAwait(false);
    }

    private async Task<OperationPlan> PreviewWinPeProvisionAsync(
        AutoModeExecutionRequest request,
        AppSettings settings,
        CancellationToken ct)
    {
        if (oneClickWinPeService is not null && string.IsNullOrWhiteSpace(request.PeWimPath))
        {
            OneClickWinPeRequest oneClickReq = BuildOneClickWinPeRequest(request, settings);
            OperationPlan oneClickPlan = await oneClickWinPeService.PreviewEnterWinPeAsync(oneClickReq, ct).ConfigureAwait(false);
            return oneClickPlan with
            {
                OperationName = "Auto Mode One-Click WinPE Provision",
                IsDestructive = true,
                DryRun = request.DryRun
            };
        }

        WinPeProvisionRequest peReq = BuildWinPeProvisionRequest(request, settings);
        OperationPlan plan = await winPeService.PreviewProvisionAsync(peReq, ct).ConfigureAwait(false);
        return plan with
        {
            OperationName = "Auto Mode WinPE Boot Provision",
            IsDestructive = true,
            DryRun = request.DryRun
        };
    }

    private async Task<OperationResult> ExecuteWinPeProvisionAsync(
        AutoModeExecutionRequest request,
        AppSettings settings,
        IProgress<OperationProgress>? progress,
        CancellationToken ct)
    {
        OperationPlan plan = await PreviewWinPeProvisionAsync(request, settings, ct).ConfigureAwait(false);
        if (!plan.CanExecute)
        {
            return new OperationResult(false, plan.BlockingReason ?? "WinPE 配置校验失败。", Array.Empty<string>(), Array.Empty<string>(), plan.BlockingReason);
        }

        if (oneClickWinPeService is not null && string.IsNullOrWhiteSpace(request.PeWimPath))
        {
            OneClickWinPeRequest oneClickReq = BuildOneClickWinPeRequest(request, settings);
            return await oneClickWinPeService.EnterWinPeAsync(oneClickReq, request.DryRun, progress, ct).ConfigureAwait(false);
        }

        WinPeProvisionRequest peReq = BuildWinPeProvisionRequest(request, settings);
        return await winPeService.ProvisionAsync(peReq, request.DryRun, progress, ct).ConfigureAwait(false);
    }

    private async Task<OperationPlan> PreviewUsbCreationAsync(
        AutoModeExecutionRequest request,
        AppSettings settings,
        CancellationToken ct)
    {
        if (!request.TargetUsbDiskNumber.HasValue)
        {
            return BlockedPlan("Auto Mode USB Boot Creator", isDestructive: true, request.DryRun, "未选择目标 USB 移动磁盘。");
        }

        IReadOnlyList<DiskInfo> disks = await diskInspector.GetDisksAsync(ct).ConfigureAwait(false);
        DiskInfo? usbDisk = disks.FirstOrDefault(d => d.DiskNumber == request.TargetUsbDiskNumber.Value);
        if (usbDisk is null)
        {
            return BlockedPlan("Auto Mode USB Boot Creator", isDestructive: true, request.DryRun, $"未检测到目标磁盘 Disk {request.TargetUsbDiskNumber.Value}。");
        }

        if (!IsEligibleUsbDisk(usbDisk))
        {
            return BlockedPlan(
                "Auto Mode USB Boot Creator",
                isDestructive: true,
                request.DryRun,
                $"安全拦截：Disk {usbDisk.DiskNumber} ({usbDisk.FriendlyName}) 不是合规的非系统/非引导 USB 移动设备，已禁止操作。");
        }

        UsbCreationRequest usbReq = BuildUsbCreationRequest(request);
        OperationPlan plan = await usbCreatorService.PreviewAsync(usbReq, ct).ConfigureAwait(false);
        return plan with
        {
            OperationName = "Auto Mode USB Boot Creator",
            IsDestructive = true,
            DryRun = request.DryRun
        };
    }

    private async Task<OperationResult> ExecuteUsbCreationAsync(
        AutoModeExecutionRequest request,
        IProgress<OperationProgress>? progress,
        CancellationToken ct)
    {
        if (!request.TargetUsbDiskNumber.HasValue)
        {
            return new OperationResult(false, "未选择目标 USB 移动磁盘。", Array.Empty<string>(), Array.Empty<string>());
        }

        // Re-verify live USB disk eligibility immediately before execution
        IReadOnlyList<DiskInfo> liveDisks = await diskInspector.GetDisksAsync(ct).ConfigureAwait(false);
        DiskInfo? liveDisk = liveDisks.FirstOrDefault(d => d.DiskNumber == request.TargetUsbDiskNumber.Value);
        if (liveDisk is null || !IsEligibleUsbDisk(liveDisk))
        {
            string msg = liveDisk is null
                ? $"安全拦截：目标 USB 磁盘 Disk {request.TargetUsbDiskNumber.Value} 已离线或不存在。"
                : $"安全拦截：Disk {liveDisk.DiskNumber} ({liveDisk.FriendlyName}) 未通过实时 USB 移动设备合规校验 (BusType={liveDisk.BusTypeName}, IsSystem={liveDisk.IsSystem}, IsBoot={liveDisk.IsBoot}, IsRemovable={liveDisk.IsRemovable})。";
            log.Warn("AutoModeService", msg);
            return new OperationResult(false, msg, Array.Empty<string>(), Array.Empty<string>(), msg);
        }

        UsbCreationRequest usbReq = BuildUsbCreationRequest(request);
        return await usbCreatorService.CreateAsync(usbReq, request.DryRun, progress, ct).ConfigureAwait(false);
    }

    private static OperationPlan PreviewUserDataBackup(AutoModeExecutionRequest request, AppSettings settings)
    {
        string backupRoot = string.IsNullOrWhiteSpace(request.TargetRootOrFolder)
            ? settings.UserBackupDirectory
            : request.TargetRootOrFolder.Trim();

        if (string.IsNullOrWhiteSpace(backupRoot))
        {
            return BlockedPlan("Auto Mode User Data Backup", isDestructive: false, request.DryRun, "未指定个人数据备份目标目录。");
        }

        string fullBackupRoot = Path.GetFullPath(backupRoot);
        var commands = new List<string>
        {
            $"Collect Known Folders (Documents, Desktop, PublicDesktop, Favorites + {settings.ExtraUserBackupPaths.Count} extra paths)",
            $"Copy files & generate SHA-256 backup_manifest.json -> \"{fullBackupRoot}\""
        };

        return new OperationPlan(
            OperationName: "Auto Mode User Data Backup",
            IsDestructive: false,
            DryRun: request.DryRun,
            PlannedCommands: commands,
            TargetPaths: new[] { fullBackupRoot },
            SafetyWarnings: Array.Empty<string>(),
            CanExecute: true,
            BlockingReason: null);
    }

    private async Task<OperationResult> ExecuteUserDataBackupAsync(
        AutoModeExecutionRequest request,
        AppSettings settings,
        IProgress<OperationProgress>? progress,
        CancellationToken ct)
    {
        string backupRoot = string.IsNullOrWhiteSpace(request.TargetRootOrFolder)
            ? settings.UserBackupDirectory
            : request.TargetRootOrFolder.Trim();

        if (string.IsNullOrWhiteSpace(backupRoot))
        {
            return new OperationResult(false, "未指定个人数据备份目标目录。", Array.Empty<string>(), Array.Empty<string>());
        }

        var selection = new UserDataSelection(
            IncludeDocuments: true,
            IncludeDesktop: true,
            IncludePublicDesktop: true,
            IncludeFavorites: true,
            ExtraDirectories: settings.ExtraUserBackupPaths,
            BackupRootDirectory: Path.GetFullPath(backupRoot),
            OverwriteExisting: settings.OverwriteExistingOnBackupRestore);

        return await userDataBackupService.BackupAsync(selection, request.DryRun, progress, ct).ConfigureAwait(false);
    }

    private static bool IsDestructiveWorkflow(AutoWorkflowKind workflow) => workflow is
        AutoWorkflowKind.OsReinstall or
        AutoWorkflowKind.WinPeProvision or
        AutoWorkflowKind.UsbBootCreator;

    private static bool IsEligibleUsbDisk(DiskInfo d) =>
        (d.BusType == 7 || d.IsRemovable) &&
        !d.IsSystem &&
        !d.IsBoot &&
        d.SizeBytes > 0 &&
        !d.Partitions.Any(p => p.IsSystem || p.IsBoot);

    private static bool IsSystemOrBootTarget(string targetRoot, IReadOnlyList<DiskInfo> disks)
    {
        string systemDriveRoot = NormalizeDriveRoot(Path.GetPathRoot(Environment.SystemDirectory));
        if (!string.IsNullOrEmpty(systemDriveRoot) &&
            string.Equals(targetRoot, systemDriveRoot, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        foreach (DiskInfo disk in disks)
        {
            PartitionInfo? part = disk.Partitions.FirstOrDefault(p =>
                string.Equals(NormalizeDriveRoot(p.DriveLetter), targetRoot, StringComparison.OrdinalIgnoreCase));
            if (part is not null)
            {
                return part.IsSystem || part.IsBoot;
            }

            if (disk.Volumes.Any(v => string.Equals(NormalizeDriveRoot(v.DriveLetter), targetRoot, StringComparison.OrdinalIgnoreCase)))
            {
                return disk.Partitions.Count == 0 && (disk.IsSystem || disk.IsBoot);
            }
        }

        return false;
    }

    private static bool IsProtectedNonTargetPartition(string targetRoot, IReadOnlyList<DiskInfo> disks, out string? reason)
    {
        foreach (DiskInfo disk in disks)
        {
            bool hasVol = disk.Volumes.Any(v =>
                string.Equals(NormalizeDriveRoot(v.DriveLetter), targetRoot, StringComparison.OrdinalIgnoreCase));
            PartitionInfo? part = disk.Partitions.FirstOrDefault(p =>
                string.Equals(NormalizeDriveRoot(p.DriveLetter), targetRoot, StringComparison.OrdinalIgnoreCase));

            if (!hasVol && part is null)
            {
                continue;
            }

            if (disk.BusType == 7 || disk.IsRemovable)
            {
                reason = $"安全拦截：目标卷 {targetRoot} 位于可移动 USB 设备 (Disk {disk.DiskNumber})，不能作为系统重装目标分区。";
                return true;
            }

            if (part is not null && (
                part.PartitionType.Equals("ESP", StringComparison.OrdinalIgnoreCase) ||
                part.PartitionType.Equals("MSR", StringComparison.OrdinalIgnoreCase) ||
                part.PartitionType.Equals("Recovery", StringComparison.OrdinalIgnoreCase) ||
                part.PartitionType.Equals("ESP (MBR)", StringComparison.OrdinalIgnoreCase)))
            {
                reason = $"安全拦截：目标卷 {targetRoot} 为引导/保留分区 ({part.PartitionType})，禁止部署。";
                return true;
            }

            VolumeInfo? vol = disk.Volumes.FirstOrDefault(v =>
                string.Equals(NormalizeDriveRoot(v.DriveLetter), targetRoot, StringComparison.OrdinalIgnoreCase));
            if (vol is not null && !string.IsNullOrWhiteSpace(vol.FileSystem) &&
                !string.Equals(vol.FileSystem, "NTFS", StringComparison.OrdinalIgnoreCase))
            {
                reason = $"安全拦截：目标卷 {targetRoot} 文件系统为 {vol.FileSystem}，Windows 系统部署仅支持 NTFS 分区。";
                return true;
            }
        }

        reason = null;
        return false;
    }

    private static DeploymentRequest BuildDeploymentRequest(
        AutoModeExecutionRequest request,
        AppSettings settings,
        string targetRoot)
    {
        string workDir = string.IsNullOrWhiteSpace(settings.WorkingDirectory)
            ? AppPaths.DefaultWorkspaceDir
            : settings.WorkingDirectory;

        return new DeploymentRequest(
            SourceImagePath: Path.GetFullPath(request.ImagePath!),
            ImageIndex: Math.Max(1, request.ImageIndex),
            TargetPartitionRoot: targetRoot,
            WorkingDirectory: workDir,
            ExportDrivers: request.Defaults.ExportDrivers,
            InjectUnattend: request.Defaults.InjectUnattend,
            InjectWin7NvmeUsb3: settings.InjectWin7NvmeUsb3,
            AutoUnlockBitLocker: settings.AutoUnlockBitLocker,
            ComputerName: string.IsNullOrWhiteSpace(settings.DefaultUnattend.ComputerName) ? "WIN11-PC" : settings.DefaultUnattend.ComputerName,
            Locale: string.IsNullOrWhiteSpace(settings.DefaultUnattend.Locale) ? "zh-CN" : settings.DefaultUnattend.Locale);
    }

    private static UnattendOptions BuildAutoUnattendOptions(AppSettings settings, AutoModeSafeDefaults defaults)
    {
        UnattendOptions baseOpts = settings.DefaultUnattend ?? new UnattendOptions();
        return baseOpts with
        {
            BypassWin11Requirements = defaults.BypassWin11Requirements,
            SkipMicrosoftAccountAndForceLocalAdmin = defaults.ForceLocalAdmin
        };
    }

    private static OneClickWinPeRequest BuildOneClickWinPeRequest(AutoModeExecutionRequest request, AppSettings settings)
    {
        string workDir = string.IsNullOrWhiteSpace(settings.WorkingDirectory)
            ? AppPaths.DefaultWorkspaceDir
            : settings.WorkingDirectory;
        string label = string.IsNullOrWhiteSpace(settings.BcdMenuLabel) ? "JSYOS WinPE 维护系统" : settings.BcdMenuLabel;
        string agentExe = new[]
        {
            Path.Combine(AppContext.BaseDirectory, "JsyOsPeAgent.exe"),
            Path.Combine(AppPaths.RootDir, "app", "JsyOsPeAgent.exe")
        }.FirstOrDefault(File.Exists) ?? Path.Combine(AppPaths.RootDir, "app", "JsyOsPeAgent.exe");

        return new OneClickWinPeRequest(
            WorkspaceDirectory: workDir,
            PeAgentExePath: agentExe,
            MenuLabel: label,
            TimeoutSeconds: Math.Max(0, request.Defaults.BcdTimeoutSeconds),
            ForceRebuildPatchedPe: false,
            RebootImmediately: false);
    }

    private static WinPeProvisionRequest BuildWinPeProvisionRequest(AutoModeExecutionRequest request, AppSettings settings)
    {
        string label = string.IsNullOrWhiteSpace(settings.BcdMenuLabel) ? "JSYOS WinPE 维护系统" : settings.BcdMenuLabel;
        string loaderGuid = settings.UseCustomBcdGuids && !string.IsNullOrWhiteSpace(settings.CustomLoaderGuid)
            ? settings.CustomLoaderGuid
            : DefaultLoaderGuid;
        string sdiGuid = settings.UseCustomBcdGuids && !string.IsNullOrWhiteSpace(settings.CustomSdiGuid)
            ? settings.CustomSdiGuid
            : DefaultSdiGuid;

        return new WinPeProvisionRequest(
            WimPath: request.PeWimPath ?? string.Empty,
            SdiPath: request.PeSdiPath ?? string.Empty,
            MenuLabel: label,
            TimeoutSeconds: Math.Max(0, request.Defaults.BcdTimeoutSeconds),
            BootMode: request.Defaults.BcdBootMode,
            LoaderGuid: loaderGuid,
            SdiGuid: sdiGuid);
    }

    private static UsbCreationRequest BuildUsbCreationRequest(AutoModeExecutionRequest request)
    {
        return new UsbCreationRequest(
            TargetDiskNumber: request.TargetUsbDiskNumber ?? -1,
            Layout: request.Defaults.UsbLayout,
            DataFileSystem: request.Defaults.UsbFileSystem,
            VolumeLabel: "JSYOS_USB",
            PeWimPath: string.IsNullOrWhiteSpace(request.PeWimPath) ? null : Path.GetFullPath(request.PeWimPath),
            BootSdiPath: string.IsNullOrWhiteSpace(request.PeSdiPath) ? null : Path.GetFullPath(request.PeSdiPath),
            OsImagePath: string.IsNullOrWhiteSpace(request.ImagePath) ? null : Path.GetFullPath(request.ImagePath),
            IncludeCa2023Boot: request.Defaults.IncludeCa2023Boot);
    }

    private List<AutoDetectedImage> DiscoverOsImages(
        AppSettings settings,
        IReadOnlyList<AutoDetectedTargetVolume> targetVolumes,
        List<string> diagnostics,
        CancellationToken ct)
    {
        var results = new List<AutoDetectedImage>();
        var seenFiles = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var scannedDirs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var searchRoots = new List<(string Path, int MaxDepth)>();

        void QueueRoot(string? dirPath, int maxDepth)
        {
            if (string.IsNullOrWhiteSpace(dirPath))
            {
                return;
            }

            try
            {
                string full = Path.GetFullPath(dirPath.Trim());
                if (Directory.Exists(full) && scannedDirs.Add($"{full}|{maxDepth}"))
                {
                    searchRoots.Add((full, maxDepth));
                }
            }
            catch (Exception ex) when (ex is ArgumentException or IOException or UnauthorizedAccessException or SecurityException)
            {
                diagnostics.Add($"跳过无效目录 {dirPath}: {ex.Message}");
            }
        }

        QueueRoot(settings.DownloadDirectory, maxDepth: 3);
        QueueRoot(settings.WorkingDirectory, maxDepth: 3);

        string userProfile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        if (!string.IsNullOrWhiteSpace(userProfile))
        {
            QueueRoot(Path.Combine(userProfile, "Downloads"), maxDepth: 3);
        }

        var driveRoots = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (DriveInfo drive in DriveInfo.GetDrives())
        {
            try
            {
                if (drive.IsReady && drive.DriveType == DriveType.Fixed)
                {
                    driveRoots.Add(NormalizeDriveRoot(drive.RootDirectory.FullName));
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or SecurityException)
            {
                diagnostics.Add($"读取驱动器失败 {drive.Name}: {ex.Message}");
            }
        }

        foreach (AutoDetectedTargetVolume vol in targetVolumes)
        {
            string norm = NormalizeDriveRoot(vol.RootPath);
            if (!string.IsNullOrEmpty(norm))
            {
                driveRoots.Add(norm);
            }
        }

        foreach (string driveRoot in driveRoots)
        {
            QueueRoot(driveRoot, maxDepth: 0);
            QueueRoot(Path.Combine(driveRoot, "Downloads"), maxDepth: 3);
            QueueRoot(Path.Combine(driveRoot, "ISO"), maxDepth: 3);
            QueueRoot(Path.Combine(driveRoot, "ISOs"), maxDepth: 3);
            QueueRoot(Path.Combine(driveRoot, "SystemImages"), maxDepth: 3);
        }

        string normalizedWorkDir = string.Empty;
        if (!string.IsNullOrWhiteSpace(settings.WorkingDirectory))
        {
            try
            {
                normalizedWorkDir = Path.GetFullPath(settings.WorkingDirectory).TrimEnd('\\');
            }
            catch
            {
                normalizedWorkDir = string.Empty;
            }
        }

        foreach ((string root, int maxDepth) in searchRoots)
        {
            ct.ThrowIfCancellationRequested();
            ScanDirectoryForOsImages(root, currentDepth: 0, maxDepth, normalizedWorkDir, results, seenFiles, diagnostics, ct);
        }

        return results
            .OrderByDescending(i => i.LastWriteTimeUtc)
            .ThenByDescending(i => i.SizeBytes)
            .ToList();
    }

    private void ScanDirectoryForOsImages(
        string directory,
        int currentDepth,
        int maxDepth,
        string normalizedWorkDir,
        List<AutoDetectedImage> results,
        HashSet<string> seenFiles,
        List<string> diagnostics,
        CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();

        try
        {
            foreach (string file in Directory.EnumerateFiles(directory))
            {
                ct.ThrowIfCancellationRequested();
                try
                {
                    string fileName = Path.GetFileName(file);
                    string ext = Path.GetExtension(fileName).ToLowerInvariant();
                    ImageFormat fmt = ext switch
                    {
                        ".iso" => ImageFormat.Iso,
                        ".wim" => ImageFormat.Wim,
                        ".esd" => ImageFormat.Esd,
                        _ => ImageFormat.Unknown
                    };

                    if (fmt == ImageFormat.Unknown || IsExcludedImageFileName(fileName))
                    {
                        continue;
                    }

                    string fullFile = Path.GetFullPath(file);
                    if (seenFiles.Contains(fullFile))
                    {
                        continue;
                    }

                    var fi = new FileInfo(fullFile);
                    if ((fi.Attributes & FileAttributes.ReparsePoint) != 0 || fi.Length <= 0)
                    {
                        continue;
                    }

                    seenFiles.Add(fullFile);
                    string display = $"{fileName} ({FormatBytes(fi.Length)}, {Path.GetDirectoryName(fullFile)})";
                    results.Add(new AutoDetectedImage(
                        FilePath: fullFile,
                        Format: fmt,
                        SizeBytes: fi.Length,
                        LastWriteTimeUtc: fi.LastWriteTimeUtc,
                        DisplayLabel: display,
                        IsWinPe: false));
                }
                catch (Exception ex) when (ex is UnauthorizedAccessException or IOException or SecurityException)
                {
                    diagnostics.Add($"跳过受限文件 {file}: {ex.Message}");
                }
            }
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or IOException or SecurityException)
        {
            diagnostics.Add($"跳过受限目录文件枚举 {directory}: {ex.Message}");
            return;
        }

        if (currentDepth >= maxDepth)
        {
            return;
        }

        try
        {
            foreach (string subDir in Directory.EnumerateDirectories(directory))
            {
                ct.ThrowIfCancellationRequested();
                try
                {
                    if (IsExcludedDirectory(subDir, normalizedWorkDir))
                    {
                        continue;
                    }

                    var di = new DirectoryInfo(subDir);
                    if ((di.Attributes & FileAttributes.ReparsePoint) != 0)
                    {
                        continue;
                    }

                    ScanDirectoryForOsImages(subDir, currentDepth + 1, maxDepth, normalizedWorkDir, results, seenFiles, diagnostics, ct);
                }
                catch (Exception ex) when (ex is UnauthorizedAccessException or IOException or SecurityException)
                {
                    diagnostics.Add($"跳过受限子目录 {subDir}: {ex.Message}");
                }
            }
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or IOException or SecurityException)
        {
            diagnostics.Add($"跳过受限子目录列表 {directory}: {ex.Message}");
        }
    }

    private static bool IsExcludedDirectory(string subDirPath, string normalizedWorkDir)
    {
        string dirName = Path.GetFileName(subDirPath.TrimEnd('\\', '/'));
        if (ExcludedDirectoryNames.Contains(dirName))
        {
            return true;
        }

        string fullSub = Path.GetFullPath(subDirPath).TrimEnd('\\');
        foreach (string rel in ExcludedRelativeSubpaths)
        {
            if (fullSub.EndsWith("\\" + rel, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        if (!string.IsNullOrEmpty(normalizedWorkDir) &&
            fullSub.StartsWith(normalizedWorkDir + "\\", StringComparison.OrdinalIgnoreCase))
        {
            string relToWork = fullSub[(normalizedWorkDir.Length + 1)..];
            string firstSeg = relToWork.Split(new[] { '\\', '/' }, StringSplitOptions.RemoveEmptyEntries).FirstOrDefault() ?? string.Empty;
            if (firstSeg.Equals("staged_image", StringComparison.OrdinalIgnoreCase) ||
                firstSeg.Equals("system_backups", StringComparison.OrdinalIgnoreCase) ||
                firstSeg.Equals("pe", StringComparison.OrdinalIgnoreCase) ||
                firstSeg.Equals("tmp", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    private static bool IsExcludedImageFileName(string fileName)
    {
        if (fileName.Equals("boot.wim", StringComparison.OrdinalIgnoreCase) ||
            fileName.Equals("Winre.wim", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        return fileName.EndsWith(".wim", StringComparison.OrdinalIgnoreCase) &&
               fileName.Contains("pe", StringComparison.OrdinalIgnoreCase);
    }

    private static OperationPlan BlockedPlan(string name, bool isDestructive, bool dryRun, string reason) =>
        new(
            OperationName: name,
            IsDestructive: isDestructive,
            DryRun: dryRun,
            PlannedCommands: Array.Empty<string>(),
            TargetPaths: Array.Empty<string>(),
            SafetyWarnings: Array.Empty<string>(),
            CanExecute: false,
            BlockingReason: reason);

    private static string NormalizeDriveRoot(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return string.Empty;
        }

        string trimmed = path.Trim();
        if (trimmed.Length >= 2 && char.IsLetter(trimmed[0]) && trimmed[1] == ':')
        {
            return $"{char.ToUpperInvariant(trimmed[0])}:\\";
        }

        return string.Empty;
    }

    private static string NormalizeTokenPath(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return string.Empty;
        }

        string trimmed = path.Trim();
        if (trimmed.Length == 2 && char.IsLetter(trimmed[0]) && trimmed[1] == ':')
        {
            return $"{char.ToUpperInvariant(trimmed[0])}:\\";
        }

        try
        {
            string normalized = Path.IsPathRooted(trimmed)
                ? Path.GetFullPath(trimmed)
                : trimmed;

            if (normalized.Length > 3)
            {
                normalized = normalized.TrimEnd('\\', '/');
            }

            return normalized.ToUpperInvariant();
        }
        catch
        {
            return trimmed.ToUpperInvariant();
        }
    }

    private static string FormatBytes(long bytes)
    {
        if (bytes <= 0) return "0 B";
        string[] units = { "B", "KB", "MB", "GB", "TB" };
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
