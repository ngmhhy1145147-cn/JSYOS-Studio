using System.Globalization;
using System.Runtime.InteropServices;
using System.Security;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using JsyOs.Core.Abstractions;
using JsyOs.Core.Models;
using JsyOs.System.Native;

namespace JsyOs.System.Services;

public sealed class ImageDeployService(
    IProcessRunner runner,
    IWinPeService winPeService,
    ILogService log,
    IBcdService? bcdService = null,
    IWimImagingEngine? wimEngine = null,
    IDiskGuidResolver? diskGuidResolver = null,
    IPreflightDiagnosticsService? preflightService = null,
    IDiskInspector? diskInspector = null,
    IDriverBackupService? driverBackupService = null,
    IOfflineWindowsPatcher? offlinePatcher = null) : IImageDeployService, IDirectDeployService
{
    private const string DefaultPeLoaderGuid = "{0db61bc1-4b2f-4c2e-b2c2-282841c096b4}";
    private const string DefaultPeSdiGuid = "{97f54654-9745-4b9c-aeab-907558fe1510}";
    private const string EspTypeGuid = "{c12a7328-f81f-11d2-ba4b-00a0c93ec93b}";
    private static readonly byte[] WimMagic = "MSWIM\0\0\0"u8.ToArray();
    private static readonly JsonSerializerOptions PeTaskJsonOptions = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase
    };
    private readonly IBcdService _bcdService = bcdService ?? new BcdService(runner, log);
    private readonly IWimImagingEngine _wimEngine = wimEngine ?? new WimImagingEngine(runner, log);
    private readonly IDiskGuidResolver _diskGuidResolver = diskGuidResolver ?? new DiskGuidResolver(log);
    private readonly IDiskInspector _diskInspector = diskInspector ?? new DiskInspector(runner, log);

    public async Task<WimImageMetadata> InspectImageAsync(string imagePath, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(imagePath) || !File.Exists(imagePath))
        {
            return new WimImageMetadata(imagePath ?? string.Empty, ImageFormat.Unknown, Array.Empty<ImageIndexInfo>(), false, $"镜像文件不存在: {imagePath}");
        }

        string fullPath = Path.GetFullPath(imagePath);
        string ext = Path.GetExtension(fullPath).ToLowerInvariant();

        return ext switch
        {
            ".wim" => await InspectWimOrEsdAsync(fullPath, ImageFormat.Wim, ct).ConfigureAwait(false),
            ".esd" => await InspectWimOrEsdAsync(fullPath, ImageFormat.Esd, ct).ConfigureAwait(false),
            ".iso" => await InspectIsoAsync(fullPath, ct).ConfigureAwait(false),
            ".gho" => InspectGho(fullPath),
            _ => new WimImageMetadata(fullPath, ImageFormat.Unknown, Array.Empty<ImageIndexInfo>(), false, $"不支持的镜像格式: {ext}")
        };
    }

    public string GenerateUnattendXml(string edition, string architecture, string computerName, string locale)
    {
        return UnattendGenerator.Generate(new UnattendOptions(
            Edition: edition ?? string.Empty,
            Architecture: NormalizeArchForUnattend(architecture),
            ComputerName: string.IsNullOrWhiteSpace(computerName) ? "WIN11-PC" : computerName.Trim(),
            Locale: string.IsNullOrWhiteSpace(locale) ? "zh-CN" : locale.Trim(),
            BypassWin11Requirements: false,
            SkipMicrosoftAccountAndForceLocalAdmin: false,
            DisableTelemetry: false,
            RemoveBloatware: false));
    }

    public string GenerateUnattendXml(UnattendOptions options)
    {
        return UnattendGenerator.Generate(options);
    }

    public async Task<OperationPlan> PreviewDeploymentAsync(DeploymentRequest request, CancellationToken ct = default)
    {
        var warnings = new List<string>();
        var targetPaths = new List<string>();
        var plannedCommands = new List<string>();

        if (string.IsNullOrWhiteSpace(request.SourceImagePath) || !File.Exists(request.SourceImagePath))
        {
            return new OperationPlan("OS Deployment Prep", true, true, plannedCommands, targetPaths, warnings, false, $"源镜像不存在: {request.SourceImagePath}");
        }

        if (string.IsNullOrWhiteSpace(request.TargetPartitionRoot))
        {
            return new OperationPlan("OS Deployment Prep", true, true, plannedCommands, targetPaths, warnings, false, "未指定目标系统分区。");
        }

        if (string.IsNullOrWhiteSpace(request.WorkingDirectory))
        {
            return new OperationPlan("OS Deployment Prep", true, true, plannedCommands, targetPaths, warnings, false, "未指定工作目录。");
        }

        string fullSource = Path.GetFullPath(request.SourceImagePath);
        string workDir = Path.GetFullPath(request.WorkingDirectory);
        string ext = Path.GetExtension(fullSource).ToLowerInvariant();
        string stagedImagePath = ext == ".iso"
            ? Path.Combine(workDir, "staged_image", "install.wim")
            : fullSource;

        targetPaths.Add(workDir);
        targetPaths.Add(Path.Combine(workDir, "task.json"));
        targetPaths.Add(Path.Combine(workDir, "task.ini"));

        if (ext == ".iso")
        {
            targetPaths.Add(stagedImagePath);
            plannedCommands.Add($"powershell.exe -NoProfile -Command \"Mount-DiskImage -ImagePath '{fullSource}' -PassThru\"");
            plannedCommands.Add($"Copy-Item <ISO>:\\sources\\install.wim|esd -> \"{stagedImagePath}\"");
            plannedCommands.Add($"powershell.exe -NoProfile -Command \"Dismount-DiskImage -ImagePath '{fullSource}'\"");
        }

        if (request.ExportDrivers)
        {
            string drvDir = Path.Combine(workDir, "driverbackup");
            targetPaths.Add(drvDir);
            plannedCommands.Add($"dism.exe /English /Online /Export-Driver /Destination:\"{drvDir}\"");
        }

        if (request.InjectUnattend)
        {
            string unattendPath = Path.Combine(workDir, "autounattend.xml");
            targetPaths.Add(unattendPath);
            plannedCommands.Add($"Write-File \"{unattendPath}\" (unattend.xml for {request.ComputerName} / {request.Locale})");
        }

        if (request.InjectWin7NvmeUsb3)
        {
            warnings.Add("已启用 Win7 NVMe/USB3 驱动注入标记（将在 WinPE 阶段执行离线驱动注入）。");
        }

        if (request.AutoUnlockBitLocker)
        {
            warnings.Add("已启用重启前自动解除 BitLocker 保护策略。");
        }

        string sysDrive = Path.GetPathRoot(Environment.SystemDirectory)?.TrimEnd('\\') ?? "C:";
        if (request.TargetPartitionRoot.StartsWith(sysDrive, StringComparison.OrdinalIgnoreCase))
        {
            warnings.Add($"目标分区 {request.TargetPartitionRoot} 为当前正在运行的系统盘，仅执行离线 WinPE 部署准备，不会在运行中格式化 {sysDrive}。");
        }

        var peAssets = await winPeService.DiscoverLocalPeAssetsAsync(ct).ConfigureAwait(false);
        bool hasActiveWinPe = await HasActiveWinPeBcdEntryAsync(ct).ConfigureAwait(false);
        if (hasActiveWinPe)
        {
            plannedCommands.Add("Verify existing active WinPE BCD entry (already valid on disk)");
        }
        else if (peAssets.Count == 0)
        {
            warnings.Add("未检测到有效的 WinPE BCD 引导项，且未发现本地 WinPE 镜像（jsy11pe.wim / WEPE64.WIM / Winre.wim），正式执行前需配置 WinPE 资源。");
        }
        else
        {
            plannedCommands.Add($"Provision WinPE BCD entry using {peAssets[0].WimPath} + {peAssets[0].SdiPath}");
        }

        plannedCommands.Add($"Write-File \"{Path.Combine(workDir, "task.json")}\" & \"{Path.Combine(workDir, "task.ini")}\"");

        return new OperationPlan(
            OperationName: "OS Deployment Prep",
            IsDestructive: false,
            DryRun: false,
            PlannedCommands: plannedCommands,
            TargetPaths: targetPaths,
            SafetyWarnings: warnings,
            CanExecute: true,
            BlockingReason: null);
    }

    public Task<OperationResult> PrepareDeploymentAsync(
        DeploymentRequest request,
        bool dryRun,
        IProgress<OperationProgress>? progress = null,
        CancellationToken ct = default) =>
        PrepareDeploymentAsync(request, unattendOptions: null, dryRun, progress, ct);

    public async Task<OperationResult> PrepareDeploymentAsync(
        DeploymentRequest request,
        UnattendOptions? unattendOptions,
        bool dryRun,
        IProgress<OperationProgress>? progress = null,
        CancellationToken ct = default)
    {
        progress?.Report(new OperationProgress("校验部署请求", 5, "Validating deployment configuration..."));
        OperationPlan plan = await PreviewDeploymentAsync(request, ct).ConfigureAwait(false);
        if (!plan.CanExecute)
        {
            return new OperationResult(false, plan.BlockingReason ?? "部署校验失败。", Array.Empty<string>(), Array.Empty<string>(), plan.BlockingReason);
        }

        string fullSource = Path.GetFullPath(request.SourceImagePath);
        string workDir = Path.GetFullPath(request.WorkingDirectory);
        Directory.CreateDirectory(workDir);

        var executed = new List<string>();
        var artifacts = new List<string>();

        string ext = Path.GetExtension(fullSource).ToLowerInvariant();
        string stagedImagePath = ext == ".iso"
            ? Path.Combine(workDir, "staged_image", "install.wim")
            : fullSource;

        string detectedArch = "amd64";
        string detectedEdition = "Windows";

        try
        {
            WimImageMetadata meta = await InspectImageAsync(fullSource, ct).ConfigureAwait(false);
            if (meta.IsValid && meta.Images.Count > 0)
            {
                ImageIndexInfo? idxInfo = meta.Images.FirstOrDefault(i => i.Index == request.ImageIndex) ?? meta.Images[0];
                detectedArch = idxInfo.Architecture;
                detectedEdition = string.IsNullOrWhiteSpace(idxInfo.Edition) ? idxInfo.Name : idxInfo.Edition;
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            log.Warn("ImageDeployService", $"Image inspection before staging skipped: {ex.Message}");
        }

        if (!dryRun && ext == ".iso")
        {
            progress?.Report(new OperationProgress("挂载并提取 ISO 系统镜像", 25, "Mounting ISO and copying install.wim/esd..."));
            stagedImagePath = await StageImageFromIsoAsync(fullSource, Path.Combine(workDir, "staged_image"), executed, ct).ConfigureAwait(false);
            artifacts.Add(stagedImagePath);
        }

        string? driversDir = null;
        if (!dryRun && request.ExportDrivers)
        {
            progress?.Report(new OperationProgress("导出当前系统驱动", 55, "Exporting online drivers..."));
            string drvDir = Path.Combine(workDir, "driverbackup");
            if (driverBackupService is not null)
            {
                OperationResult drvRes = await driverBackupService.BackupDriversAsync(drvDir, dryRun: false, progress, ct).ConfigureAwait(false);
                executed.AddRange(drvRes.ExecutedCommands);
                artifacts.AddRange(drvRes.ProducedArtifacts);
                if (!drvRes.Success)
                {
                    return new OperationResult(false, "导出系统驱动失败。", executed, artifacts, drvRes.ErrorDetail ?? drvRes.Summary);
                }
            }
            else
            {
                Directory.CreateDirectory(drvDir);
                string dismArgs = $"/English /Online /Export-Driver /Destination:\"{drvDir}\"";
                ProcessResult drvRes = await runner.RunAsync("dism.exe", dismArgs, useOemCodePage: false, ct: ct).ConfigureAwait(false);
                executed.Add($"dism.exe {dismArgs}");
                if (drvRes.ExitCode != 0)
                {
                    return new OperationResult(false, "导出系统驱动失败。", executed, artifacts, drvRes.StandardError + drvRes.StandardOutput);
                }
                artifacts.Add(drvDir);
            }
            driversDir = drvDir;
        }

        string? wifiBackupDir = null;
        if (!dryRun && (unattendOptions?.PreserveWifiProfiles ?? false))
        {
            progress?.Report(new OperationProgress("导出 WiFi 网络配置", 65, "Exporting saved WiFi profiles..."));
            string wifiDir = Path.Combine(workDir, "wifibackup");
            if (offlinePatcher is not null)
            {
                OperationResult wifiRes = await offlinePatcher.ExportWifiProfilesAsync(wifiDir, dryRun: false, ct).ConfigureAwait(false);
                executed.AddRange(wifiRes.ExecutedCommands);
                artifacts.AddRange(wifiRes.ProducedArtifacts);
            }
            else
            {
                Directory.CreateDirectory(wifiDir);
                string netshArgs = $"wlan export profile key=clear folder=\"{wifiDir}\"";
                await runner.RunAsync("netsh.exe", netshArgs, useOemCodePage: true, ct: ct).ConfigureAwait(false);
                executed.Add($"netsh.exe {netshArgs}");
            }
            if (Directory.Exists(wifiDir) && Directory.EnumerateFiles(wifiDir, "*.xml", SearchOption.TopDirectoryOnly).Any())
            {
                wifiBackupDir = wifiDir;
            }
        }

        string? unattendPath = null;
        if (request.InjectUnattend || unattendOptions is not null)
        {
            progress?.Report(new OperationProgress("生成无人值守应答文件", 75, "Writing autounattend.xml..."));
            unattendPath = Path.Combine(workDir, "autounattend.xml");
            string xml;
            if (unattendOptions is not null)
            {
                UnattendOptions resolvedOpts = unattendOptions with
                {
                    Edition = string.IsNullOrWhiteSpace(unattendOptions.Edition) ? detectedEdition : unattendOptions.Edition,
                    Architecture = string.IsNullOrWhiteSpace(unattendOptions.Architecture) ? NormalizeArchForUnattend(detectedArch) : NormalizeArchForUnattend(unattendOptions.Architecture),
                    ComputerName = string.IsNullOrWhiteSpace(unattendOptions.ComputerName) ? request.ComputerName : unattendOptions.ComputerName,
                    Locale = string.IsNullOrWhiteSpace(unattendOptions.Locale) ? request.Locale : unattendOptions.Locale
                };
                xml = GenerateUnattendXml(resolvedOpts);
            }
            else
            {
                xml = GenerateUnattendXml(detectedEdition, detectedArch, request.ComputerName, request.Locale);
            }

            await File.WriteAllTextAsync(unattendPath, xml, new UTF8Encoding(false), ct).ConfigureAwait(false);
            executed.Add($"Write-File \"{unattendPath}\"");
            artifacts.Add(unattendPath);
        }

        progress?.Report(new OperationProgress("写入 WinPE 任务配置", 90, "Writing jsyos_pe_task.json, task.json and task.ini..."));
        string taskJsonPath = Path.Combine(workDir, "task.json");
        string taskIniPath = Path.Combine(workDir, "task.ini");
        string peTaskJsonPath = Path.Combine(workDir, "jsyos_pe_task.json");

        var taskPayload = new
        {
            mode = "setup",
            dryRun,
            createdUtc = DateTime.UtcNow,
            sourceImage = fullSource,
            stagedImage = stagedImagePath,
            imageIndex = request.ImageIndex,
            targetPartition = request.TargetPartitionRoot,
            exportDrivers = request.ExportDrivers,
            injectUnattend = request.InjectUnattend,
            injectWin7NvmeUsb3 = request.InjectWin7NvmeUsb3,
            autoUnlockBitLocker = request.AutoUnlockBitLocker,
            computerName = request.ComputerName,
            locale = request.Locale
        };

        await File.WriteAllTextAsync(
            taskJsonPath,
            JsonSerializer.Serialize(taskPayload, new JsonSerializerOptions { WriteIndented = true }),
            new UTF8Encoding(false),
            ct).ConfigureAwait(false);
        artifacts.Add(taskJsonPath);

        string taskIni = $"""
            [task]
            mode=setup
            auto={(request.InjectUnattend ? 1 : 0)}
            image={stagedImagePath}
            index={request.ImageIndex}
            target={request.TargetPartitionRoot}
            nvmeusb3={(request.InjectWin7NvmeUsb3 ? 1 : 0)}
            unattend={(unattendPath ?? "")}
            """;
        await File.WriteAllTextAsync(taskIniPath, taskIni, new UTF8Encoding(false), ct).ConfigureAwait(false);
        artifacts.Add(taskIniPath);

        PeTaskManifest peManifest = await BuildSetupPeTaskManifestAsync(
            request,
            stagedImagePath,
            driversDir,
            unattendPath,
            wifiBackupDir,
            unattendOptions,
            dryRun,
            ct).ConfigureAwait(false);
        await File.WriteAllTextAsync(
            peTaskJsonPath,
            JsonSerializer.Serialize(peManifest, PeTaskJsonOptions),
            new UTF8Encoding(false),
            ct).ConfigureAwait(false);
        artifacts.Add(peTaskJsonPath);

        progress?.Report(new OperationProgress("校验 WinPE BCD 引导环境", 92, "Checking/provisioning WinPE BCD entry..."));
        var peAssets = await winPeService.DiscoverLocalPeAssetsAsync(ct).ConfigureAwait(false);
        BcdEntry? activeWinPe = await FindActiveWinPeBcdEntryAsync(ct).ConfigureAwait(false);

        if (dryRun)
        {
            executed.AddRange(plan.PlannedCommands);
            if (activeWinPe is not null)
            {
                executed.Add($"[Dry-Run] Verified active WinPE BCD entry {activeWinPe.Identifier} ({activeWinPe.Description})");
            }
            else if (peAssets.Count > 0)
            {
                executed.Add($"[Dry-Run] Planned WinPE BCD provision via {peAssets[0].WimPath} + {peAssets[0].SdiPath}");
            }
            else
            {
                executed.Add("[Dry-Run] No active WinPE BCD entry and no local WinPE asset discovered.");
            }

            progress?.Report(new OperationProgress("模拟演练完成 (Dry-Run)", 100, "Deployment artifacts staged safely."));
            return new OperationResult(
                Success: true,
                Summary: $"[Dry-Run] 已在 {workDir} 生成部署清单、应答文件与任务脚本，未重启或改动系统盘。",
                ExecutedCommands: executed,
                ProducedArtifacts: artifacts);
        }

        string winPeSummary;
        if (activeWinPe is not null)
        {
            string verifiedStep = $"Verified active WinPE BCD entry {activeWinPe.Identifier} ({activeWinPe.Description}) -> {activeWinPe.ReferencedAssetPath}";
            executed.Add(verifiedStep);
            winPeSummary = $"已验证现有 WinPE 引导 {activeWinPe.Identifier}";
            log.Info("ImageDeployService", verifiedStep);
        }
        else
        {
            if (peAssets.Count == 0)
            {
                return new OperationResult(
                    Success: false,
                    Summary: "未检测到有效的 WinPE BCD 引导项，且本地未找到可用的 WinPE 镜像（.wim/.sdi）。",
                    ExecutedCommands: executed,
                    ProducedArtifacts: artifacts,
                    ErrorDetail: "No valid WinPE BCD entry exists and DiscoverLocalPeAssetsAsync returned zero local WinPE assets.");
            }

            var pe = peAssets[0];
            var peRequest = new WinPeProvisionRequest(
                WimPath: pe.WimPath,
                SdiPath: pe.SdiPath,
                MenuLabel: "JSYOS WinPE 维护系统",
                TimeoutSeconds: 10,
                BootMode: BcdBootMode.AddLast,
                LoaderGuid: DefaultPeLoaderGuid,
                SdiGuid: DefaultPeSdiGuid);

            OperationResult peResult = await winPeService.ProvisionAsync(peRequest, dryRun: false, progress, ct).ConfigureAwait(false);
            executed.AddRange(peResult.ExecutedCommands);
            artifacts.AddRange(peResult.ProducedArtifacts);
            if (!peResult.Success)
            {
                return new OperationResult(
                    Success: false,
                    Summary: $"自动写入 WinPE BCD 引导失败: {peResult.Summary}",
                    ExecutedCommands: executed,
                    ProducedArtifacts: artifacts,
                    ErrorDetail: peResult.ErrorDetail);
            }

            winPeSummary = $"已自动写入 WinPE 引导 ({pe.Label})";
        }

        progress?.Report(new OperationProgress("就绪", 100, "Deployment staging completed."));
        return new OperationResult(
            Success: true,
            Summary: $"部署任务已就绪（目标 {request.TargetPartitionRoot}，镜像索引 {request.ImageIndex}，{winPeSummary}），请重启进入 WinPE 执行安装。",
            ExecutedCommands: executed,
            ProducedArtifacts: artifacts);
    }

    private async Task<PeTaskManifest> BuildSetupPeTaskManifestAsync(
        DeploymentRequest request,
        string stagedImagePath,
        string? driversDir,
        string? unattendPath,
        string? wifiBackupDir,
        UnattendOptions? unattendOptions,
        bool dryRun,
        CancellationToken ct)
    {
        IReadOnlyList<DiskPartitionGuidInfo> allParts = Array.Empty<DiskPartitionGuidInfo>();
        try
        {
            allParts = await _diskGuidResolver.GetAllPartitionGuidsAsync(ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            log.Warn("ImageDeployService", $"GUID resolution skipped during task manifest build: {ex.Message}");
        }

        string targetDrive = NormalizeDrivePrefix(request.TargetPartitionRoot);
        DiskPartitionGuidInfo? targetPart = allParts.FirstOrDefault(p =>
            string.Equals(p.DriveLetter, targetDrive, StringComparison.OrdinalIgnoreCase));

        string sourceDrive = NormalizeDrivePrefix(Path.GetPathRoot(stagedImagePath));
        DiskPartitionGuidInfo? sourcePart = allParts.FirstOrDefault(p =>
            string.Equals(p.DriveLetter, sourceDrive, StringComparison.OrdinalIgnoreCase));

        string workDir = Path.GetFullPath(request.WorkingDirectory);
        string workDrive = NormalizeDrivePrefix(Path.GetPathRoot(workDir));
        DiskPartitionGuidInfo? assetsPart = string.IsNullOrEmpty(workDrive)
            ? null
            : allParts.FirstOrDefault(p => string.Equals(p.DriveLetter, workDrive, StringComparison.OrdinalIgnoreCase));

        if (assetsPart is null && !string.IsNullOrEmpty(workDrive))
        {
            try
            {
                assetsPart = await _diskGuidResolver.ResolveByDriveLetterAsync(workDrive, ct).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                log.Warn("ImageDeployService", $"Assets drive GUID lookup failed for {workDrive}: {ex.Message}");
            }
        }

        bool hasAssetsGuid = assetsPart is not null &&
            (!string.IsNullOrWhiteSpace(assetsPart.DiskGuid) || !string.IsNullOrWhiteSpace(assetsPart.PartitionGuid));

        string? assetsDiskGuid = hasAssetsGuid ? assetsPart!.DiskGuid : null;
        string? assetsPartitionGuid = hasAssetsGuid ? assetsPart!.PartitionGuid : null;
        string assetsBaseDrive = hasAssetsGuid ? workDrive : sourceDrive;

        string? effectiveDriversDir = driversDir;
        string? effectiveUnattendPath = unattendPath;
        string? effectiveWifiDir = wifiBackupDir;

        if (!hasAssetsGuid && !dryRun && !string.IsNullOrEmpty(sourceDrive) &&
            !string.Equals(workDrive, sourceDrive, StringComparison.OrdinalIgnoreCase))
        {
            string? imageDir = Path.GetDirectoryName(stagedImagePath);
            if (!string.IsNullOrEmpty(imageDir) && Directory.Exists(imageDir))
            {
                string stageAssetsDir = Path.Combine(imageDir, "_jsyos_assets");
                try
                {
                    if (!string.IsNullOrWhiteSpace(driversDir) && Directory.Exists(driversDir))
                    {
                        string dstDrivers = Path.Combine(stageAssetsDir, "driverbackup");
                        CopyDirectoryRecursive(driversDir, dstDrivers);
                        effectiveDriversDir = dstDrivers;
                    }

                    if (!string.IsNullOrWhiteSpace(unattendPath) && File.Exists(unattendPath))
                    {
                        Directory.CreateDirectory(stageAssetsDir);
                        string dstUnattend = Path.Combine(stageAssetsDir, "autounattend.xml");
                        File.Copy(unattendPath, dstUnattend, overwrite: true);
                        effectiveUnattendPath = dstUnattend;
                    }

                    if (!string.IsNullOrWhiteSpace(wifiBackupDir) && Directory.Exists(wifiBackupDir))
                    {
                        string dstWifi = Path.Combine(stageAssetsDir, "wifibackup");
                        CopyDirectoryRecursive(wifiBackupDir, dstWifi);
                        effectiveWifiDir = dstWifi;
                    }
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    log.Warn("ImageDeployService", $"Fallback copy of assets alongside staged image failed: {ex.Message}");
                }
            }
        }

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
            TaskId: $"deploy-{DateTime.UtcNow:yyyyMMddHHmmss}",
            Mode: "setup",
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
            SourceDiskGuid: sourcePart?.DiskGuid ?? string.Empty,
            SourcePartitionGuid: sourcePart?.PartitionGuid ?? string.Empty,
            SourceImageRelativePath: MakeVolumeRelativePath(stagedImagePath, sourceDrive),
            SourceImageFallbackPath: stagedImagePath,
            ImageIndex: Math.Max(1, request.ImageIndex),
            EspDiskGuid: bootMode == "UEFI" ? espPart?.DiskGuid : null,
            EspPartitionGuid: bootMode == "UEFI" ? espPart?.PartitionGuid : null,
            DriversRelativePath: MakeVolumeRelativePathIfSameDrive(effectiveDriversDir, assetsBaseDrive),
            UnattendRelativePath: MakeVolumeRelativePathIfSameDrive(effectiveUnattendPath, assetsBaseDrive),
            BootRepairMode: bootMode,
            AutoRebootAfterComplete: true,
            RemoveTempPeEntryOnComplete: true,
            PeBcdLoaderGuid: DefaultPeLoaderGuid,
            PeBcdSdiGuid: DefaultPeSdiGuid,
            WifiProfilesRelativePath: MakeVolumeRelativePathIfSameDrive(effectiveWifiDir, assetsBaseDrive),
            SkipOobeStraightToDesktop: unattendOptions?.SkipOobeStraightToDesktop ?? false,
            BypassWin11Requirements: unattendOptions?.BypassWin11Requirements ?? true,
            ClassicContextMenu: unattendOptions?.ClassicContextMenu ?? false,
            DisableTelemetry: unattendOptions?.DisableTelemetry ?? false,
            RemoveBloatware: unattendOptions?.RemoveBloatware ?? false,
            DisableDefender: unattendOptions?.DisableDefender ?? false,
            AssetsDiskGuid: assetsDiskGuid,
            AssetsPartitionGuid: assetsPartitionGuid);
    }

    private static void CopyDirectoryRecursive(string sourceDir, string destinationDir)
    {
        Directory.CreateDirectory(destinationDir);
        foreach (string file in Directory.EnumerateFiles(sourceDir, "*", SearchOption.TopDirectoryOnly))
        {
            File.Copy(file, Path.Combine(destinationDir, Path.GetFileName(file)), overwrite: true);
        }

        foreach (string subDir in Directory.EnumerateDirectories(sourceDir, "*", SearchOption.TopDirectoryOnly))
        {
            CopyDirectoryRecursive(subDir, Path.Combine(destinationDir, Path.GetFileName(subDir)));
        }
    }

    private static string MakeVolumeRelativePath(string fullPath, string driveColon)
    {
        if (string.IsNullOrWhiteSpace(fullPath))
        {
            return string.Empty;
        }

        string full = Path.GetFullPath(fullPath);
        if (!string.IsNullOrEmpty(driveColon) &&
            full.StartsWith(driveColon, StringComparison.OrdinalIgnoreCase) &&
            full.Length > 2)
        {
            return "\\" + full[2..].TrimStart('\\');
        }

        return string.Empty;
    }

    private static string? MakeVolumeRelativePathIfSameDrive(string? fullPath, string sourceDriveColon)
    {
        if (string.IsNullOrWhiteSpace(fullPath) || string.IsNullOrWhiteSpace(sourceDriveColon))
        {
            return null;
        }

        string rel = MakeVolumeRelativePath(fullPath, sourceDriveColon);
        return string.IsNullOrWhiteSpace(rel) ? null : rel;
    }

    public async Task<OperationPlan> PreviewDirectDeployAsync(
        DeploymentRequest request,
        UnattendOptions? unattendOptions = null,
        bool formatTarget = false,
        CancellationToken ct = default)
    {
        var warnings = new List<string>();
        var targetPaths = new List<string>();
        var plannedCommands = new List<string>();

        if (string.IsNullOrWhiteSpace(request.SourceImagePath) || !File.Exists(request.SourceImagePath))
        {
            return new OperationPlan("Rebootless Direct Deploy", true, true, plannedCommands, targetPaths, warnings, false, $"源镜像不存在: {request.SourceImagePath}");
        }

        if (!TryNormalizeDriveRoot(request.TargetPartitionRoot, out string targetDrive, out string targetRoot))
        {
            return new OperationPlan("Rebootless Direct Deploy", true, true, plannedCommands, targetPaths, warnings, false, $"无效的目标分区路径: {request.TargetPartitionRoot}");
        }

        if (string.IsNullOrWhiteSpace(request.WorkingDirectory))
        {
            return new OperationPlan("Rebootless Direct Deploy", true, true, plannedCommands, targetPaths, warnings, false, "未指定工作目录。");
        }

        if (request.ImageIndex < 1)
        {
            return new OperationPlan("Rebootless Direct Deploy", true, true, plannedCommands, targetPaths, warnings, false, $"映像索引无效: {request.ImageIndex}");
        }

        string fullSource = Path.GetFullPath(request.SourceImagePath);
        string workDir = Path.GetFullPath(request.WorkingDirectory);

        // Safety checks against protected volumes
        string sysDrive = NormalizeDrivePrefix(Path.GetPathRoot(Environment.SystemDirectory));
        if (!string.IsNullOrEmpty(sysDrive) && string.Equals(targetDrive, sysDrive, StringComparison.OrdinalIgnoreCase))
        {
            return new OperationPlan(
                "Rebootless Direct Deploy",
                true,
                true,
                plannedCommands,
                targetPaths,
                warnings,
                false,
                $"安全拦截: 无法在桌面运行态直接部署到当前活动系统盘 {targetDrive}，请改用其他分区或 WinPE 模式。");
        }

        string appRootDrive = NormalizeDrivePrefix(Path.GetPathRoot(AppPaths.RootDir));
        if (!string.IsNullOrEmpty(appRootDrive) && string.Equals(targetDrive, appRootDrive, StringComparison.OrdinalIgnoreCase))
        {
            return new OperationPlan(
                "Rebootless Direct Deploy",
                true,
                true,
                plannedCommands,
                targetPaths,
                warnings,
                false,
                $"安全拦截: 目标分区 {targetDrive} 承载 JSYOS Studio 运行目录 ({AppPaths.RootDir})，禁止直接部署/格式化。");
        }

        string sourceDrive = NormalizeDrivePrefix(Path.GetPathRoot(fullSource));
        if (!string.IsNullOrEmpty(sourceDrive) && string.Equals(targetDrive, sourceDrive, StringComparison.OrdinalIgnoreCase))
        {
            return new OperationPlan(
                "Rebootless Direct Deploy",
                true,
                true,
                plannedCommands,
                targetPaths,
                warnings,
                false,
                $"安全拦截: 目标分区 {targetDrive} 承载源镜像文件 ({fullSource})，禁止直接部署到同分区。");
        }

        string workDrive = NormalizeDrivePrefix(Path.GetPathRoot(workDir));
        if (!string.IsNullOrEmpty(workDrive) && string.Equals(targetDrive, workDrive, StringComparison.OrdinalIgnoreCase))
        {
            return new OperationPlan(
                "Rebootless Direct Deploy",
                true,
                true,
                plannedCommands,
                targetPaths,
                warnings,
                false,
                $"安全拦截: 目标分区 {targetDrive} 承载工作目录 ({workDir})，禁止直接部署到同分区。");
        }

        string bcdBootMode = Win32Interop.GetFirmwareMode() == FirmwareMode.LegacyBios ? "BIOS" : "UEFI";
        string espDriveHint = "<ESP>";

        try
        {
            IReadOnlyList<DiskInfo> disks = await _diskInspector.GetDisksAsync(ct).ConfigureAwait(false);
            DiskInfo? targetDisk = null;
            PartitionInfo? targetPart = null;
            VolumeInfo? targetVol = null;

            foreach (DiskInfo d in disks)
            {
                PartitionInfo? p = d.Partitions.FirstOrDefault(x => string.Equals(NormalizeDrivePrefix(x.DriveLetter), targetDrive, StringComparison.OrdinalIgnoreCase));
                VolumeInfo? v = d.Volumes.FirstOrDefault(x => string.Equals(NormalizeDrivePrefix(x.DriveLetter), targetDrive, StringComparison.OrdinalIgnoreCase));
                if (p is not null || v is not null)
                {
                    targetDisk = d;
                    targetPart = p;
                    targetVol = v;
                    break;
                }
            }

            if (targetPart is not null)
            {
                if (targetPart.IsSystem || targetPart.IsBoot ||
                    targetPart.PartitionType.Equals("ESP", StringComparison.OrdinalIgnoreCase) ||
                    targetPart.PartitionType.Equals("MSR", StringComparison.OrdinalIgnoreCase) ||
                    targetPart.PartitionType.Equals("Recovery", StringComparison.OrdinalIgnoreCase) ||
                    targetPart.PartitionType.Equals("ESP (MBR)", StringComparison.OrdinalIgnoreCase))
                {
                    return new OperationPlan(
                        "Rebootless Direct Deploy",
                        true,
                        true,
                        plannedCommands,
                        targetPaths,
                        warnings,
                        false,
                        $"安全拦截: 目标分区 {targetDrive} 为系统/引导/保留分区 ({targetPart.PartitionType})，禁止覆盖。");
                }
            }

            if (targetVol is not null && targetVol.BitLockerStatus.Contains("Locked", StringComparison.OrdinalIgnoreCase))
            {
                return new OperationPlan(
                    "Rebootless Direct Deploy",
                    true,
                    true,
                    plannedCommands,
                    targetPaths,
                    warnings,
                    false,
                    $"安全拦截: 目标分区 {targetDrive} 处于 BitLocker 锁定状态，请先解锁后再执行直接部署。");
            }

            if (targetDisk is not null)
            {
                bcdBootMode = targetDisk.PartitionStyle == PartitionStyle.Mbr ? "BIOS" : "UEFI";

                if (targetDisk.PartitionStyle == PartitionStyle.Mbr)
                {
                    espDriveHint = targetDrive;
                }
                else
                {
                    PartitionInfo? esp = targetDisk.Partitions.FirstOrDefault(p => p.PartitionType.Equals("ESP", StringComparison.OrdinalIgnoreCase))
                        ?? disks.SelectMany(d => d.Partitions).FirstOrDefault(p => p.PartitionType.Equals("ESP", StringComparison.OrdinalIgnoreCase));
                    if (esp is not null && !string.IsNullOrWhiteSpace(esp.DriveLetter))
                    {
                        espDriveHint = NormalizeDrivePrefix(esp.DriveLetter);
                    }
                    else
                    {
                        espDriveHint = "<ESP_TEMP_MOUNT>";
                    }
                }
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            warnings.Add($"磁盘结构检查警告: {ex.Message}");
        }

        if (preflightService is not null)
        {
            try
            {
                PreflightReport report = await preflightService.RunAsync(targetRoot, fullSource, request.ImageIndex, ct).ConfigureAwait(false);
                foreach (PreflightCheckItem item in report.Items)
                {
                    if (item.Severity == DiagnosticSeverity.Critical)
                    {
                        return new OperationPlan(
                            "Rebootless Direct Deploy",
                            true,
                            true,
                            plannedCommands,
                            targetPaths,
                            warnings,
                            false,
                            $"预检严重阻断 [{item.Code}]: {item.Title} - {item.Detail}");
                    }

                    if (item.Severity == DiagnosticSeverity.Warning)
                    {
                        warnings.Add($"[预检警告:{item.Code}] {item.Title}: {item.Detail}");
                    }
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                warnings.Add($"预检诊断执行异常: {ex.Message}");
            }
        }

        bool isIso = Path.GetExtension(fullSource).Equals(".iso", StringComparison.OrdinalIgnoreCase);
        string effectiveImage = isIso ? "<ISO>:\\sources\\install.wim|esd" : fullSource;

        targetPaths.Add(targetRoot);
        if (request.InjectUnattend || unattendOptions is not null)
        {
            targetPaths.Add(Path.Combine(targetRoot, "Windows", "Panther", "unattend.xml"));
        }

        if (isIso)
        {
            plannedCommands.Add($"powershell.exe -NoProfile -Command \"Mount-DiskImage -ImagePath '{fullSource}' -PassThru\"");
        }

        if (formatTarget)
        {
            plannedCommands.Add($"format.com {targetDrive} /fs:NTFS /q /y");
            warnings.Add($"已启用快速格式化: 执行前将清空 {targetDrive} 分区数据。");
        }

        bool hasWimlib = await _wimEngine.IsWimlibAvailableAsync(ct).ConfigureAwait(false);
        if (hasWimlib)
        {
            plannedCommands.Add($"wimlib-imagex.exe apply \"{effectiveImage}\" {request.ImageIndex} \"{targetDrive}\"");
        }
        else
        {
            plannedCommands.Add($"dism.exe /English /Apply-Image /ImageFile:\"{effectiveImage}\" /Index:{request.ImageIndex} /ApplyDir:\"{targetRoot}\"");
        }

        if (request.ExportDrivers)
        {
            string drvDir = Path.Combine(workDir, "driverbackup");
            targetPaths.Add(drvDir);
            plannedCommands.Add($"dism.exe /English /Online /Export-Driver /Destination:\"{drvDir}\"");
            plannedCommands.Add($"dism.exe /English /Image:\"{targetDrive}\" /Add-Driver /Driver:\"{drvDir}\" /Recurse");
        }

        if (request.InjectUnattend || unattendOptions is not null)
        {
            plannedCommands.Add($"Write-File \"{Path.Combine(targetRoot, "Windows", "Panther", "unattend.xml")}\"");
        }

        plannedCommands.Add($"bcdboot.exe \"{targetDrive}\\Windows\" /s {espDriveHint} /f {bcdBootMode} /d");

        if (isIso)
        {
            plannedCommands.Add($"powershell.exe -NoProfile -Command \"Dismount-DiskImage -ImagePath '{fullSource}'\"");
        }

        return new OperationPlan(
            OperationName: "Rebootless Direct Deploy",
            IsDestructive: formatTarget,
            DryRun: false,
            PlannedCommands: plannedCommands,
            TargetPaths: targetPaths,
            SafetyWarnings: warnings,
            CanExecute: true,
            BlockingReason: null);
    }

    public async Task<OperationResult> DirectDeployAsync(
        DeploymentRequest request,
        UnattendOptions? unattendOptions,
        bool formatTarget,
        bool setOneTimeBoot,
        bool dryRun,
        IProgress<OperationProgress>? progress = null,
        CancellationToken ct = default)
    {
        progress?.Report(new OperationProgress("执行直接部署安全与预检校验", 5, "Running safety and preflight checks..."));
        OperationPlan plan = await PreviewDirectDeployAsync(request, unattendOptions, formatTarget, ct).ConfigureAwait(false);
        if (!plan.CanExecute)
        {
            return new OperationResult(false, plan.BlockingReason ?? "直接部署校验失败。", Array.Empty<string>(), Array.Empty<string>(), plan.BlockingReason);
        }

        _ = TryNormalizeDriveRoot(request.TargetPartitionRoot, out string targetDrive, out string targetRoot);
        var executed = new List<string>(plan.PlannedCommands);

        if (dryRun)
        {
            if (setOneTimeBoot)
            {
                executed.Add("bcdedit.exe /bootsequence {new_os_guid}");
            }

            progress?.Report(new OperationProgress("模拟演练完成 (Dry-Run)", 100, "Rebootless direct deploy plan validated."));
            return new OperationResult(
                Success: true,
                Summary: $"[Dry-Run] 已完成无重启双系统直接部署规划 ({request.SourceImagePath} -> {targetRoot}, {plan.PlannedCommands.Count} 步)，未修改磁盘或引导。",
                ExecutedCommands: executed,
                ProducedArtifacts: Array.Empty<string>());
        }

        executed.Clear();
        var artifacts = new List<string>();
        string fullSource = Path.GetFullPath(request.SourceImagePath);
        string workDir = Path.GetFullPath(request.WorkingDirectory);
        Directory.CreateDirectory(workDir);

        bool isIso = Path.GetExtension(fullSource).Equals(".iso", StringComparison.OrdinalIgnoreCase);
        string escapedIso = fullSource.Replace("'", "''");
        bool isoMounted = false;
        string? tempEspMountRoot = null;

        try
        {
            string effectiveImagePath = fullSource;
            if (isIso)
            {
                progress?.Report(new OperationProgress("挂载 ISO 镜像", 12, "Mounting ISO..."));
                string mountCmd = $"-NoProfile -Command \"$img = Mount-DiskImage -ImagePath '{escapedIso}' -PassThru; ($img | Get-Volume).DriveLetter\"";
                ProcessResult mountRes = await runner.RunAsync("powershell.exe", mountCmd, useOemCodePage: false, ct: ct).ConfigureAwait(false);
                executed.Add($"powershell.exe {mountCmd}");
                if (mountRes.ExitCode != 0)
                {
                    return new OperationResult(false, "挂载 ISO 失败。", executed, artifacts, mountRes.StandardError + mountRes.StandardOutput);
                }

                isoMounted = true;
                string? drive = mountRes.StandardOutput.Trim().Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries).LastOrDefault()?.Trim();
                if (string.IsNullOrWhiteSpace(drive))
                {
                    return new OperationResult(false, "ISO 挂载成功但未能获取驱动器号。", executed, artifacts);
                }

                string isoRoot = $"{char.ToUpperInvariant(drive[0])}:\\";
                string? inner = new[]
                {
                    Path.Combine(isoRoot, "sources", "install.wim"),
                    Path.Combine(isoRoot, "sources", "install.esd")
                }.FirstOrDefault(File.Exists);

                if (inner is null)
                {
                    return new OperationResult(false, "ISO 中未找到 \\sources\\install.wim 或 install.esd。", executed, artifacts);
                }

                effectiveImagePath = inner;
            }

            if (formatTarget)
            {
                progress?.Report(new OperationProgress("格式化目标分区", 20, $"Quick formatting {targetDrive}..."));
                string fmtArgs = $"{targetDrive} /fs:NTFS /q /y";
                ProcessResult fmtRes = await runner.RunAsync("format.com", fmtArgs, useOemCodePage: true, ct: ct).ConfigureAwait(false);
                executed.Add($"format.com {fmtArgs}");
                if (fmtRes.ExitCode != 0)
                {
                    return new OperationResult(false, $"格式化目标分区 {targetDrive} 失败。", executed, artifacts, fmtRes.StandardError + fmtRes.StandardOutput);
                }
            }

            progress?.Report(new OperationProgress("部署系统映像到目标分区", 30, $"Applying {Path.GetFileName(effectiveImagePath)} -> {targetRoot}..."));
            OperationResult applyRes = await _wimEngine.ApplyImageAsync(effectiveImagePath, request.ImageIndex, targetRoot, dryRun: false, progress, ct).ConfigureAwait(false);
            executed.AddRange(applyRes.ExecutedCommands);
            if (!applyRes.Success)
            {
                return new OperationResult(false, $"应用系统映像失败: {applyRes.Summary}", executed, artifacts, applyRes.ErrorDetail);
            }
            artifacts.Add(targetRoot);

            if (request.ExportDrivers)
            {
                progress?.Report(new OperationProgress("导出并注入主机驱动", 75, "Exporting and injecting drivers..."));
                string drvDir = Path.Combine(workDir, "driverbackup");
                if (driverBackupService is not null)
                {
                    OperationResult exportRes = await driverBackupService.BackupDriversAsync(drvDir, dryRun: false, progress, ct).ConfigureAwait(false);
                    executed.AddRange(exportRes.ExecutedCommands);
                    artifacts.AddRange(exportRes.ProducedArtifacts);
                    if (!exportRes.Success)
                    {
                        return new OperationResult(false, "导出在线驱动失败。", executed, artifacts, exportRes.ErrorDetail ?? exportRes.Summary);
                    }

                    OperationResult restoreRes = await driverBackupService.RestoreDriversAsync(drvDir, targetDrive, dryRun: false, progress, ct).ConfigureAwait(false);
                    executed.AddRange(restoreRes.ExecutedCommands);
                    if (!restoreRes.Success)
                    {
                        log.Warn("ImageDeployService", $"Driver injection warning: {restoreRes.ErrorDetail ?? restoreRes.Summary}");
                    }
                }
                else
                {
                    Directory.CreateDirectory(drvDir);
                    string exportArgs = $"/English /Online /Export-Driver /Destination:\"{drvDir}\"";
                    ProcessResult exportRes = await runner.RunAsync("dism.exe", exportArgs, useOemCodePage: false, ct: ct).ConfigureAwait(false);
                    executed.Add($"dism.exe {exportArgs}");
                    if (exportRes.ExitCode != 0)
                    {
                        return new OperationResult(false, "导出在线驱动失败。", executed, artifacts, exportRes.StandardError + exportRes.StandardOutput);
                    }

                    string addDrvArgs = $"/English /Image:\"{targetDrive}\" /Add-Driver /Driver:\"{drvDir}\" /Recurse";
                    ProcessResult addRes = await runner.RunAsync("dism.exe", addDrvArgs, useOemCodePage: false, ct: ct).ConfigureAwait(false);
                    executed.Add($"dism.exe {addDrvArgs}");
                    if (addRes.ExitCode != 0)
                    {
                        log.Warn("ImageDeployService", $"Driver injection exited with {addRes.ExitCode}: {addRes.StandardOutput}");
                    }
                    artifacts.Add(drvDir);
                }
            }

            if (request.InjectUnattend || unattendOptions is not null)
            {
                progress?.Report(new OperationProgress("写入无人值守应答文件与离线配置", 82, "Writing Panther\\unattend.xml and applying offline registry patches..."));
                UnattendOptions opts = unattendOptions ?? new UnattendOptions(
                    ComputerName: request.ComputerName,
                    Locale: request.Locale);

                if (offlinePatcher is not null)
                {
                    string? wifiDir = null;
                    if (opts.PreserveWifiProfiles)
                    {
                        string candidateWifi = Path.Combine(workDir, "wifibackup");
                        OperationResult wifiRes = await offlinePatcher.ExportWifiProfilesAsync(candidateWifi, dryRun: false, ct).ConfigureAwait(false);
                        executed.AddRange(wifiRes.ExecutedCommands);
                        artifacts.AddRange(wifiRes.ProducedArtifacts);
                        if (Directory.Exists(candidateWifi) && Directory.EnumerateFiles(candidateWifi, "*.xml", SearchOption.TopDirectoryOnly).Any())
                        {
                            wifiDir = candidateWifi;
                        }
                    }

                    OperationResult patchRes = await offlinePatcher.ApplyOfflinePatchesAsync(
                        new OfflineOobePatchRequest(targetRoot, opts, wifiDir),
                        dryRun: false,
                        ct).ConfigureAwait(false);
                    executed.AddRange(patchRes.ExecutedCommands);
                    artifacts.AddRange(patchRes.ProducedArtifacts);
                    if (!patchRes.Success)
                    {
                        log.Warn("ImageDeployService", $"Offline patch warning: {patchRes.ErrorDetail ?? patchRes.Summary}");
                    }
                }
                else
                {
                    string xml = UnattendGenerator.Generate(opts);
                    string pantherDir = Path.Combine(targetRoot, "Windows", "Panther");
                    Directory.CreateDirectory(pantherDir);
                    string targetUnattend = Path.Combine(pantherDir, "unattend.xml");
                    await File.WriteAllTextAsync(targetUnattend, xml, new UTF8Encoding(false), ct).ConfigureAwait(false);
                    executed.Add($"Write-File \"{targetUnattend}\"");
                    artifacts.Add(targetUnattend);
                }
            }

            progress?.Report(new OperationProgress("备份当前系统 BCD 并修复引导", 88, "Exporting BCD backup and running bcdboot /d..."));
            string bcdBackupPath = Path.Combine(AppPaths.LogsDir, $"bcd_backup_direct_{DateTime.Now:yyyyMMdd_HHmmss}.bcd");
            string exportedBcd = await _bcdService.ExportBackupAsync(bcdBackupPath, null, ct).ConfigureAwait(false);
            executed.Add($"bcdedit.exe /export \"{exportedBcd}\"");
            artifacts.Add(exportedBcd);

            HashSet<string>? preGuids = null;
            if (setOneTimeBoot)
            {
                BcdStoreSnapshot preSnap = await _bcdService.EnumerateAsync(null, ct).ConfigureAwait(false);
                preGuids = preSnap.Entries.Select(e => e.Identifier).ToHashSet(StringComparer.OrdinalIgnoreCase);
            }

            (bool espResolved, string espDrive, string bcdMode, string? mountedRoot, string? espError) =
                await ResolveEspAndModeForLiveDeployAsync(targetDrive, ct).ConfigureAwait(false);
            tempEspMountRoot = mountedRoot;
            if (!espResolved)
            {
                return new OperationResult(false, espError ?? "无法定位或挂载 EFI 系统分区 (ESP)。", executed, artifacts, espError);
            }

            string bcdBootArgs = $"\"{targetDrive}\\Windows\" /s {espDrive} /f {bcdMode} /d";
            ProcessResult bcdRes = await runner.RunAsync("bcdboot.exe", bcdBootArgs, useOemCodePage: true, ct: ct).ConfigureAwait(false);
            executed.Add($"bcdboot.exe {bcdBootArgs}");
            if (bcdRes.ExitCode != 0)
            {
                return new OperationResult(false, "bcdboot 写入引导记录失败。", executed, artifacts, bcdRes.StandardError + bcdRes.StandardOutput);
            }

            if (setOneTimeBoot && preGuids is not null)
            {
                progress?.Report(new OperationProgress("设置下次一次性启动新系统", 96, "Setting /bootsequence..."));
                BcdStoreSnapshot postSnap = await _bcdService.EnumerateAsync(null, ct).ConfigureAwait(false);
                BcdEntry? newEntry = postSnap.Entries.FirstOrDefault(e =>
                    !preGuids.Contains(e.Identifier) &&
                    !e.IsWinPe &&
                    e.Identifier.StartsWith('{'));

                if (newEntry is not null)
                {
                    string seqArgs = $"/bootsequence {newEntry.Identifier}";
                    ProcessResult seqRes = await runner.RunAsync("bcdedit.exe", seqArgs, useOemCodePage: true, ct: ct).ConfigureAwait(false);
                    executed.Add($"bcdedit.exe {seqArgs}");
                    if (seqRes.ExitCode != 0)
                    {
                        log.Warn("ImageDeployService", $"Failed to set /bootsequence {newEntry.Identifier}: {seqRes.StandardError}");
                    }
                }
            }

            progress?.Report(new OperationProgress("完成", 100, "Rebootless direct deployment completed."));
            return new OperationResult(
                Success: true,
                Summary: $"已成功无重启部署系统至 {targetRoot} 并写入 BCD 双系统引导（保留现有默认启动项）。",
                ExecutedCommands: executed,
                ProducedArtifacts: artifacts);
        }
        finally
        {
            if (!string.IsNullOrEmpty(tempEspMountRoot))
            {
                _ = DeleteVolumeMountPointW(tempEspMountRoot);
            }

            if (isoMounted)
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
    }

    private async Task<(bool Success, string EspDrive, string BcdMode, string? TempMountedRoot, string? ErrorMessage)> ResolveEspAndModeForLiveDeployAsync(
        string targetDrive,
        CancellationToken ct)
    {
        IReadOnlyList<DiskInfo> disks = await _diskInspector.GetDisksAsync(ct).ConfigureAwait(false);
        DiskInfo? targetDisk = disks.FirstOrDefault(d =>
            d.Partitions.Any(p => string.Equals(NormalizeDrivePrefix(p.DriveLetter), targetDrive, StringComparison.OrdinalIgnoreCase)) ||
            d.Volumes.Any(v => string.Equals(NormalizeDrivePrefix(v.DriveLetter), targetDrive, StringComparison.OrdinalIgnoreCase)));

        if (targetDisk is not null && targetDisk.PartitionStyle == PartitionStyle.Mbr)
        {
            return (true, targetDrive, "BIOS", null, null);
        }

        if (targetDisk is null && Win32Interop.GetFirmwareMode() == FirmwareMode.LegacyBios)
        {
            return (true, targetDrive, "BIOS", null, null);
        }

        const string bcdMode = "UEFI";
        PartitionInfo? esp = targetDisk?.Partitions.FirstOrDefault(p => p.PartitionType.Equals("ESP", StringComparison.OrdinalIgnoreCase))
            ?? disks.SelectMany(d => d.Partitions).FirstOrDefault(p => p.PartitionType.Equals("ESP", StringComparison.OrdinalIgnoreCase));

        if (esp is not null && !string.IsNullOrWhiteSpace(esp.DriveLetter))
        {
            return (true, NormalizeDrivePrefix(esp.DriveLetter), bcdMode, null, null);
        }

        if (esp is not null)
        {
            IReadOnlyList<DiskPartitionGuidInfo> guidEntries = await _diskGuidResolver.GetAllPartitionGuidsAsync(ct).ConfigureAwait(false);
            DiskPartitionGuidInfo? matched = guidEntries.FirstOrDefault(g =>
                g.DiskNumber == esp.DiskNumber && g.OffsetBytes == esp.OffsetBytes);

            if (matched is not null && !string.IsNullOrWhiteSpace(matched.DriveLetter))
            {
                return (true, NormalizeDrivePrefix(matched.DriveLetter), bcdMode, null, null);
            }

            if (matched is not null && !string.IsNullOrWhiteSpace(matched.VolumeGuidPath))
            {
                string? freeRoot = FindFirstFreeDriveRoot();
                if (!string.IsNullOrEmpty(freeRoot))
                {
                    string volGuid = matched.VolumeGuidPath.EndsWith('\\') ? matched.VolumeGuidPath : matched.VolumeGuidPath + "\\";
                    if (SetVolumeMountPointW(freeRoot, volGuid))
                    {
                        return (true, freeRoot.TrimEnd('\\'), bcdMode, freeRoot, null);
                    }
                }
            }
        }

        return (
            false,
            string.Empty,
            bcdMode,
            null,
            "安全拦截：UEFI 模式下未能定位或挂载 EFI 系统分区 (ESP)，已阻止向系统分区写入引导文件。");
    }

    private static string? FindFirstFreeDriveRoot()
    {
        var used = DriveInfo.GetDrives()
            .Select(d => char.ToUpperInvariant(d.Name[0]))
            .ToHashSet();

        for (char c = 'Z'; c >= 'D'; c--)
        {
            if (!used.Contains(c))
            {
                return $"{c}:\\";
            }
        }

        return null;
    }

    private static bool TryNormalizeDriveRoot(string? path, out string driveColon, out string driveRoot)
    {
        driveColon = string.Empty;
        driveRoot = string.Empty;
        if (string.IsNullOrWhiteSpace(path))
        {
            return false;
        }

        string trimmed = path.Trim();
        if (trimmed.Length < 2 || !char.IsLetter(trimmed[0]) || trimmed[1] != ':')
        {
            return false;
        }

        char letter = char.ToUpperInvariant(trimmed[0]);
        driveColon = $"{letter}:";
        driveRoot = $"{letter}:\\";
        return true;
    }

    private static string NormalizeDrivePrefix(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return string.Empty;
        }

        string trimmed = path.Trim();
        return trimmed.Length >= 2 && char.IsLetter(trimmed[0]) && trimmed[1] == ':'
            ? $"{char.ToUpperInvariant(trimmed[0])}:"
            : string.Empty;
    }

    private async Task<bool> HasActiveWinPeBcdEntryAsync(CancellationToken ct)
    {
        try
        {
            return await FindActiveWinPeBcdEntryAsync(ct).ConfigureAwait(false) is not null;
        }
        catch
        {
            return false;
        }
    }

    private async Task<BcdEntry?> FindActiveWinPeBcdEntryAsync(CancellationToken ct)
    {
        try
        {
            BcdStoreSnapshot snapshot = await _bcdService.EnumerateAsync(null, ct).ConfigureAwait(false);
            return snapshot.Entries.FirstOrDefault(e => e.IsWinPe && e.AssetExistsOnDisk);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            log.Warn("ImageDeployService", $"Unable to enumerate BCD store during WinPE check: {ex.Message}");
            return null;
        }
    }

    private async Task<WimImageMetadata> InspectWimOrEsdAsync(string fullPath, ImageFormat format, CancellationToken ct)
    {
        try
        {
            if (TryReadWimHeaderXml(fullPath, out string xmlContent))
            {
                IReadOnlyList<ImageIndexInfo> images = ParseWimXml(xmlContent);
                if (images.Count > 0)
                {
                    return new WimImageMetadata(fullPath, format, images, true, $"从 WIM 头部 XML 成功解析 {images.Count} 个映像。");
                }
            }
        }
        catch (Exception ex)
        {
            log.Warn("ImageDeployService", $"Fast WIM XML header parse failed for {fullPath}, falling back to DISM: {ex.Message}");
        }

        ProcessResult res = await runner.RunAsync("dism.exe", $"/English /Get-ImageInfo /ImageFile:\"{fullPath}\"", useOemCodePage: false, ct: ct).ConfigureAwait(false);
        if (res.ExitCode != 0)
        {
            string msg = string.IsNullOrWhiteSpace(res.StandardError) ? res.StandardOutput : res.StandardError;
            return new WimImageMetadata(fullPath, format, Array.Empty<ImageIndexInfo>(), false, $"DISM 无法读取镜像信息: {msg.Trim()}");
        }

        IReadOnlyList<ImageIndexInfo> parsed = ParseDismGetImageInfo(res.StandardOutput);
        return new WimImageMetadata(
            FilePath: fullPath,
            Format: format,
            Images: parsed,
            IsValid: parsed.Count > 0,
            ValidationMessage: parsed.Count > 0 ? $"通过 DISM 解析 {parsed.Count} 个映像。" : "未在镜像中找到有效索引。");
    }

    private async Task<WimImageMetadata> InspectIsoAsync(string isoPath, CancellationToken ct)
    {
        string escapedIso = isoPath.Replace("'", "''");
        string mountCmd = $"-NoProfile -Command \"$img = Mount-DiskImage -ImagePath '{escapedIso}' -PassThru; ($img | Get-Volume).DriveLetter\"";

        string? mountedDrive = null;
        try
        {
            ProcessResult mountRes = await runner.RunAsync("powershell.exe", mountCmd, useOemCodePage: false, ct: ct).ConfigureAwait(false);
            if (mountRes.ExitCode != 0)
            {
                return new WimImageMetadata(isoPath, ImageFormat.Iso, Array.Empty<ImageIndexInfo>(), false, $"ISO 挂载失败: {mountRes.StandardError.Trim()}");
            }

            mountedDrive = mountRes.StandardOutput.Trim().Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries).LastOrDefault()?.Trim();
            if (string.IsNullOrWhiteSpace(mountedDrive))
            {
                return new WimImageMetadata(isoPath, ImageFormat.Iso, Array.Empty<ImageIndexInfo>(), false, "ISO 挂载成功但未能获取驱动器号。");
            }

            string driveRoot = $"{mountedDrive[0]}:\\";
            string[] candidates =
            {
                Path.Combine(driveRoot, "sources", "install.wim"),
                Path.Combine(driveRoot, "sources", "install.esd"),
                Path.Combine(driveRoot, "sources", "install.swm"),
                Path.Combine(driveRoot, "sources", "boot.wim")
            };

            string? innerImage = candidates.FirstOrDefault(File.Exists);
            if (innerImage is null)
            {
                return new WimImageMetadata(isoPath, ImageFormat.Iso, Array.Empty<ImageIndexInfo>(), false, "ISO 中未找到 \\sources\\install.wim 或 install.esd。");
            }

            WimImageMetadata innerMeta = await InspectWimOrEsdAsync(innerImage, ImageFormat.Iso, ct).ConfigureAwait(false);
            return innerMeta with { FilePath = isoPath, Format = ImageFormat.Iso };
        }
        finally
        {
            string dismountCmd = $"-NoProfile -Command \"Dismount-DiskImage -ImagePath '{escapedIso}' -ErrorAction SilentlyContinue\"";
            try
            {
                await runner.RunAsync("powershell.exe", dismountCmd, useOemCodePage: false, ct: CancellationToken.None).ConfigureAwait(false);
            }
            catch
            {
                // Best effort dismount.
            }
        }
    }

    private async Task<string> StageImageFromIsoAsync(string isoPath, string stagedDir, List<string> executed, CancellationToken ct)
    {
        Directory.CreateDirectory(stagedDir);
        string escapedIso = isoPath.Replace("'", "''");
        string mountCmd = $"-NoProfile -Command \"$img = Mount-DiskImage -ImagePath '{escapedIso}' -PassThru; ($img | Get-Volume).DriveLetter\"";

        try
        {
            ProcessResult mountRes = await runner.RunAsync("powershell.exe", mountCmd, useOemCodePage: false, ct: ct).ConfigureAwait(false);
            executed.Add($"powershell.exe {mountCmd}");
            if (mountRes.ExitCode != 0)
            {
                throw new InvalidOperationException($"挂载 ISO 失败: {mountRes.StandardError}");
            }

            string? drive = mountRes.StandardOutput.Trim().Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries).LastOrDefault()?.Trim();
            if (string.IsNullOrWhiteSpace(drive))
            {
                throw new InvalidOperationException("挂载 ISO 后未获取到盘符。");
            }

            string driveRoot = $"{drive[0]}:\\";
            string? srcWim = new[]
            {
                Path.Combine(driveRoot, "sources", "install.wim"),
                Path.Combine(driveRoot, "sources", "install.esd")
            }.FirstOrDefault(File.Exists);

            if (srcWim is null)
            {
                throw new FileNotFoundException("ISO 中未找到 \\sources\\install.wim 或 install.esd。");
            }

            string destFile = Path.Combine(stagedDir, Path.GetFileName(srcWim));
            await using (var srcStream = new FileStream(srcWim, FileMode.Open, FileAccess.Read, FileShare.Read, 1024 * 1024, useAsync: true))
            await using (var dstStream = new FileStream(destFile, FileMode.Create, FileAccess.Write, FileShare.None, 1024 * 1024, useAsync: true))
            {
                await srcStream.CopyToAsync(dstStream, ct).ConfigureAwait(false);
            }

            executed.Add($"Copy \"{srcWim}\" -> \"{destFile}\"");
            return destFile;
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

    private static WimImageMetadata InspectGho(string fullPath)
    {
        var fi = new FileInfo(fullPath);
        byte[] magic = new byte[4];
        using (var fs = File.OpenRead(fullPath))
        {
            if (fs.Read(magic, 0, 4) < 2)
            {
                return new WimImageMetadata(fullPath, ImageFormat.Gho, Array.Empty<ImageIndexInfo>(), false, "GHO 文件过小，魔数无效。");
            }
        }

        bool validMagic = magic[0] == 0xFE && magic[1] == 0xEF;
        if (!validMagic)
        {
            return new WimImageMetadata(fullPath, ImageFormat.Gho, Array.Empty<ImageIndexInfo>(), false, $"无效的 Symantec Ghost 文件头 (0x{magic[0]:X2} 0x{magic[1]:X2})。");
        }

        var entry = new ImageIndexInfo(
            Index: 1,
            Name: Path.GetFileNameWithoutExtension(fullPath),
            DisplayName: "Symantec Ghost Image",
            Edition: "GHO",
            Architecture: "x64",
            TotalBytes: fi.Length,
            CreatedTime: fi.LastWriteTime.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture));

        return new WimImageMetadata(fullPath, ImageFormat.Gho, new[] { entry }, true, "已验证 Symantec Ghost (.gho) 文件头。");
    }

    public static bool TryReadWimHeaderXml(string wimPath, out string xmlContent)
    {
        xmlContent = string.Empty;
        using var fs = new FileStream(wimPath, FileMode.Open, FileAccess.Read, FileShare.Read);
        if (fs.Length < 208)
        {
            return false;
        }

        using var br = new BinaryReader(fs, Encoding.UTF8, leaveOpen: true);
        byte[] tag = br.ReadBytes(8);
        if (!tag.AsSpan().SequenceEqual(WimMagic))
        {
            return false;
        }

        // Offset 0x48 = rhXmlData (RESHDR_DISK_SHORT: ullSizeAndFlags[8], liOffset[8], liOriginalSize[8])
        fs.Position = 0x48;
        ulong sizeAndFlags = br.ReadUInt64();
        long xmlOffset = br.ReadInt64();
        long xmlOrigSize = br.ReadInt64();

        byte flags = (byte)(sizeAndFlags >> 56);
        long xmlSize = (long)(sizeAndFlags & 0x00FFFFFFFFFFFFFFUL);

        // Bit 0x04 = RESHDR_FLAG_COMPRESSED
        if ((flags & 0x04) != 0 || xmlSize <= 0 || xmlSize != xmlOrigSize || xmlSize > 16 * 1024 * 1024)
        {
            return false;
        }

        if (xmlOffset <= 0 || xmlOffset + xmlSize > fs.Length)
        {
            return false;
        }

        fs.Position = xmlOffset;
        byte[] rawXml = br.ReadBytes((int)xmlSize);
        if (rawXml.Length >= 2 && rawXml[0] == 0xFF && rawXml[1] == 0xFE)
        {
            xmlContent = Encoding.Unicode.GetString(rawXml, 2, rawXml.Length - 2).TrimEnd('\0');
        }
        else
        {
            xmlContent = Encoding.Unicode.GetString(rawXml).TrimEnd('\0');
        }

        return xmlContent.Contains("<WIM", StringComparison.OrdinalIgnoreCase);
    }

    public static IReadOnlyList<ImageIndexInfo> ParseWimXml(string xmlContent)
    {
        if (string.IsNullOrWhiteSpace(xmlContent))
        {
            return Array.Empty<ImageIndexInfo>();
        }

        var list = new List<ImageIndexInfo>();
        XDocument doc = XDocument.Parse(xmlContent);
        foreach (XElement img in doc.Descendants("IMAGE"))
        {
            int index = int.TryParse(img.Attribute("INDEX")?.Value, out int idx) ? idx : list.Count + 1;
            string name = img.Element("NAME")?.Value?.Trim() ?? string.Empty;
            string displayName = img.Element("DISPLAYNAME")?.Value?.Trim() ?? name;
            string edition = img.Element("WINDOWS")?.Element("EDITIONID")?.Value?.Trim()
                ?? img.Element("FLAGS")?.Value?.Trim()
                ?? string.Empty;

            string archCode = img.Element("WINDOWS")?.Element("ARCH")?.Value?.Trim() ?? string.Empty;
            string arch = archCode switch
            {
                "0" => "x86",
                "5" => "arm",
                "6" => "ia64",
                "9" => "x64",
                "12" => "arm64",
                _ => string.IsNullOrWhiteSpace(archCode) ? "x64" : archCode
            };

            long totalBytes = long.TryParse(img.Element("TOTALBYTES")?.Value, out long bytes) ? bytes : 0;

            string createdTime = string.Empty;
            XElement? ctElem = img.Element("CREATIONTIME");
            if (ctElem is not null &&
                TryParseHexUInt(ctElem.Element("HIGHPART")?.Value, out uint high) &&
                TryParseHexUInt(ctElem.Element("LOWPART")?.Value, out uint low))
            {
                long fileTime = ((long)high << 32) | low;
                if (fileTime > 0)
                {
                    createdTime = DateTime.FromFileTimeUtc(fileTime).ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture);
                }
            }

            list.Add(new ImageIndexInfo(index, name, displayName, edition, arch, totalBytes, createdTime));
        }

        return list;
    }

    public static IReadOnlyList<ImageIndexInfo> ParseDismGetImageInfo(string dismOutput)
    {
        if (string.IsNullOrWhiteSpace(dismOutput))
        {
            return Array.Empty<ImageIndexInfo>();
        }

        var list = new List<ImageIndexInfo>();
        int currentIndex = 0;
        string name = string.Empty;
        string description = string.Empty;
        string edition = string.Empty;
        string arch = "x64";
        long sizeBytes = 0;
        string created = string.Empty;

        void Flush()
        {
            if (currentIndex > 0)
            {
                list.Add(new ImageIndexInfo(
                    Index: currentIndex,
                    Name: name,
                    DisplayName: string.IsNullOrWhiteSpace(description) ? name : description,
                    Edition: edition,
                    Architecture: arch,
                    TotalBytes: sizeBytes,
                    CreatedTime: created));
            }

            currentIndex = 0;
            name = string.Empty;
            description = string.Empty;
            edition = string.Empty;
            arch = "x64";
            sizeBytes = 0;
            created = string.Empty;
        }

        foreach (string raw in dismOutput.Split(new[] { "\r\n", "\n" }, StringSplitOptions.None))
        {
            string line = raw.Trim();
            int colon = line.IndexOf(':');
            if (colon <= 0)
            {
                continue;
            }

            string key = line[..colon].Trim();
            string val = line[(colon + 1)..].Trim();

            if (key.Equals("Index", StringComparison.OrdinalIgnoreCase))
            {
                Flush();
                int.TryParse(val, out currentIndex);
            }
            else if (key.Equals("Name", StringComparison.OrdinalIgnoreCase))
            {
                name = val;
            }
            else if (key.Equals("Description", StringComparison.OrdinalIgnoreCase))
            {
                description = val;
            }
            else if (key.Equals("Edition ID", StringComparison.OrdinalIgnoreCase) || key.Equals("Flags", StringComparison.OrdinalIgnoreCase))
            {
                if (string.IsNullOrEmpty(edition)) edition = val;
            }
            else if (key.Equals("Architecture", StringComparison.OrdinalIgnoreCase))
            {
                arch = val;
            }
            else if (key.Equals("Size", StringComparison.OrdinalIgnoreCase))
            {
                Match m = Regex.Match(val.Replace(",", string.Empty), @"(\d+)");
                if (m.Success)
                {
                    long.TryParse(m.Groups[1].Value, out sizeBytes);
                }
            }
            else if (key.Equals("Created", StringComparison.OrdinalIgnoreCase))
            {
                created = val;
            }
        }

        Flush();
        return list;
    }

    private static bool TryParseHexUInt(string? s, out uint value)
    {
        value = 0;
        if (string.IsNullOrWhiteSpace(s)) return false;
        string cleaned = s.Trim();
        if (cleaned.StartsWith("0x", StringComparison.OrdinalIgnoreCase))
        {
            cleaned = cleaned[2..];
        }

        return uint.TryParse(cleaned, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out value);
    }

    private static string NormalizeArchForUnattend(string? arch)
    {
        string a = (arch ?? string.Empty).Trim().ToLowerInvariant();
        return a switch
        {
            "x86" => "x86",
            "arm64" => "arm64",
            _ => "amd64"
        };
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetVolumeMountPointW(string lpszVolumeMountPoint, string lpszVolumeName);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DeleteVolumeMountPointW(string lpszVolumeMountPoint);
}
