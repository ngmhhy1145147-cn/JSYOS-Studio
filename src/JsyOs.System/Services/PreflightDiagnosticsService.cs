using JsyOs.Core.Abstractions;
using JsyOs.Core.Models;

namespace JsyOs.System.Services;

public sealed class PreflightDiagnosticsService(
    IHardwareInspector hardwareInspector,
    IDiskInspector diskInspector,
    ILogService log,
    IDiskGuidResolver? diskGuidResolver = null,
    IWimImagingEngine? wimEngine = null,
    PeCertificateInspector? certInspector = null) : IPreflightDiagnosticsService
{
    private const string EspGptTypeGuid = "{c12a7328-f81f-11d2-ba4b-00a0c93ec93b}";
    private const int SataBusType = 11;
    private readonly PeCertificateInspector _certInspector = certInspector ?? new PeCertificateInspector();

    public async Task<PreflightReport> RunAsync(
        string? targetPartitionRoot = null,
        string? targetSourceImagePath = null,
        int imageIndex = 1,
        CancellationToken ct = default)
    {
        log.Info("PreflightDiagnostics", $"Running preflight diagnostics (target={targetPartitionRoot ?? "<auto>"}, image={targetSourceImagePath ?? "<none>"})");

        SystemOverview overview = await hardwareInspector.InspectAsync(ct).ConfigureAwait(false);
        IReadOnlyList<DiskInfo> disks = await diskInspector.GetDisksAsync(ct).ConfigureAwait(false);

        var items = new List<PreflightCheckItem>();

        DiskInfo? targetDisk = ResolveTargetDisk(disks, targetPartitionRoot);

        // 1. UEFI_MBR_MISMATCH
        if (overview.FirmwareMode == FirmwareMode.Uefi &&
            targetDisk is not null &&
            targetDisk.PartitionStyle == PartitionStyle.Mbr)
        {
            items.Add(new PreflightCheckItem(
                Code: "UEFI_MBR_MISMATCH",
                Severity: DiagnosticSeverity.Critical,
                Title: "UEFI 引导与 MBR 目标磁盘不兼容",
                Detail: $"当前主机以 UEFI 模式引导，但目标磁盘 {targetDisk.DiskNumber} ({targetDisk.FriendlyName}) 为 MBR 分区表。",
                Recommendation: "UEFI 仅支持从 GPT 磁盘引导 Windows。请先备份数据并通过 mbr2gpt / 磁盘工具将目标磁盘转换为 GPT，或改用 GPT 目标盘。"));
        }

        // 2. CROSS_DISK_ESP
        (DiskInfo? activeEspDisk, PartitionInfo? activeEspPart) = FindPrimaryEsp(disks);
        if (overview.FirmwareMode == FirmwareMode.Uefi &&
            targetDisk is not null &&
            activeEspDisk is not null &&
            activeEspDisk.DiskNumber != targetDisk.DiskNumber &&
            !targetDisk.Partitions.Any(IsEspPartition))
        {
            items.Add(new PreflightCheckItem(
                Code: "CROSS_DISK_ESP",
                Severity: DiagnosticSeverity.Warning,
                Title: "ESP 引导分区与目标系统不在同一物理磁盘",
                Detail: $"系统 ESP 分区位于磁盘 {activeEspDisk.DiskNumber} ({activeEspDisk.FriendlyName})，而目标安装盘为磁盘 {targetDisk.DiskNumber} ({targetDisk.FriendlyName})，且目标盘上没有独立 ESP。",
                Recommendation: "跨盘双系统会将新系统引导写入现有 ESP，若日后拔除/更换主盘将导致系统无法启动。建议在目标盘创建独立 ESP 或确认主板启动顺序。"));
        }

        // 3. EFI_CERT_MISMATCH
        PeSignatureInfo? hostBootmgfw = await InspectHostBootmgfwAsync(activeEspDisk, activeEspPart, ct).ConfigureAwait(false);
        PeSignatureInfo? targetWinload = await InspectTargetWinloadAsync(targetPartitionRoot, targetSourceImagePath, imageIndex, items, ct).ConfigureAwait(false);

        if (overview.FirmwareMode == FirmwareMode.Uefi)
        {
            EvaluateEfiCertificateCompatibility(overview, hostBootmgfw, targetWinload, items);
        }

        // 4. MULTI_SATA_FAST_BOOT_RISK
        var fixedSataDisks = disks.Where(d => d.BusType == SataBusType && !d.IsRemovable && d.SizeBytes > 0).ToList();
        if (fixedSataDisks.Count >= 2)
        {
            bool targetIsSata = targetDisk is not null && targetDisk.BusType == SataBusType;
            bool dualBootOrCrossSata = targetIsSata || fixedSataDisks.Count >= 2;
            if (dualBootOrCrossSata)
            {
                items.Add(new PreflightCheckItem(
                    Code: "MULTI_SATA_FAST_BOOT_RISK",
                    Severity: DiagnosticSeverity.Warning,
                    Title: "多块 SATA 硬盘双系统 Fast Boot 兼容性风险",
                    Detail: $"检测到 {fixedSataDisks.Count} 块内置 SATA 硬盘（磁盘 {string.Join(", ", fixedSataDisks.Select(d => d.DiskNumber))}）。部分主板默认 Fast Boot 仅初始化主启动盘。",
                    Recommendation: "若在多块 SATA 盘间做双系统引导，建议在主板 BIOS 中将 Fast Boot -> SATA Support 设为 \"All SATA Devices\"，避免冷启动找不到副盘分区。"));
            }
        }

        if (items.Count == 0)
        {
            items.Add(new PreflightCheckItem(
                Code: "PREFLIGHT_OK",
                Severity: DiagnosticSeverity.Info,
                Title: "固件与磁盘预检通过",
                Detail: $"当前固件为 {overview.FirmwareMode}，未检测到 UEFI/MBR 冲突、跨盘 ESP、EFI 证书代际冲突或多 SATA 风险。",
                Recommendation: "可安全继续执行部署或引导配置操作。"));
        }

        bool hasCritical = items.Any(i => i.Severity == DiagnosticSeverity.Critical);
        bool hasWarnings = items.Any(i => i.Severity == DiagnosticSeverity.Warning);

        return new PreflightReport(
            CheckedUtc: DateTime.UtcNow,
            HasCriticalIssues: hasCritical,
            HasWarnings: hasWarnings,
            Items: items,
            HostBootmgfwSignature: hostBootmgfw,
            TargetWinloadSignature: targetWinload);
    }

    private async Task<PeSignatureInfo?> InspectHostBootmgfwAsync(
        DiskInfo? activeEspDisk,
        PartitionInfo? activeEspPart,
        CancellationToken ct)
    {
        if (diskGuidResolver is not null && activeEspDisk is not null && activeEspPart is not null)
        {
            try
            {
                IReadOnlyList<DiskPartitionGuidInfo> guidInfos = await diskGuidResolver.GetAllPartitionGuidsAsync(ct).ConfigureAwait(false);
                DiskPartitionGuidInfo? espGuidInfo = guidInfos.FirstOrDefault(
                    g => g.DiskNumber == activeEspDisk.DiskNumber && g.PartitionNumber == activeEspPart.PartitionNumber);

                if (espGuidInfo is not null && !string.IsNullOrWhiteSpace(espGuidInfo.VolumeGuidPath))
                {
                    string volRoot = espGuidInfo.VolumeGuidPath.EndsWith('\\')
                        ? espGuidInfo.VolumeGuidPath
                        : espGuidInfo.VolumeGuidPath + "\\";
                    string espBootmgfw = Path.Combine(volRoot, "EFI", "Microsoft", "Boot", "bootmgfw.efi");
                    if (File.Exists(espBootmgfw))
                    {
                        PeSignatureInfo espSig = _certInspector.InspectPeSignature(espBootmgfw);
                        if (espSig.FileExists)
                        {
                            return espSig;
                        }
                    }
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                log.Warn("PreflightDiagnostics", $"Unable to inspect ESP bootmgfw.efi via VolumeGuidPath: {ex.Message}");
            }
        }

        string? espLetter = activeEspPart?.DriveLetter?.TrimEnd('\\');
        if (!string.IsNullOrWhiteSpace(espLetter))
        {
            string mountedBootmgfw = Path.Combine(espLetter + "\\", "EFI", "Microsoft", "Boot", "bootmgfw.efi");
            if (File.Exists(mountedBootmgfw))
            {
                return _certInspector.InspectPeSignature(mountedBootmgfw);
            }
        }

        string windir = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
        if (!string.IsNullOrWhiteSpace(windir))
        {
            string fallbackBootmgfw = Path.Combine(windir, "Boot", "EFI", "bootmgfw.efi");
            if (File.Exists(fallbackBootmgfw))
            {
                return _certInspector.InspectPeSignature(fallbackBootmgfw);
            }
        }

        return null;
    }

    private async Task<PeSignatureInfo?> InspectTargetWinloadAsync(
        string? targetPartitionRoot,
        string? targetSourceImagePath,
        int imageIndex,
        List<PreflightCheckItem> items,
        CancellationToken ct)
    {
        if (!string.IsNullOrWhiteSpace(targetSourceImagePath))
        {
            if (!File.Exists(targetSourceImagePath))
            {
                items.Add(new PreflightCheckItem(
                    Code: "TARGET_IMAGE_NOT_FOUND",
                    Severity: DiagnosticSeverity.Warning,
                    Title: "指定的目标源镜像文件不存在",
                    Detail: $"无法找到指定的目标源镜像: {targetSourceImagePath}，已跳过目标 winload.efi 签名检查。",
                    Recommendation: "请检查目标镜像文件路径是否正确，确认文件存在后再执行预检或部署。"));
                return null;
            }

            string fullSrc = Path.GetFullPath(targetSourceImagePath);
            string ext = Path.GetExtension(fullSrc).ToLowerInvariant();

            if (ext == ".efi")
            {
                return _certInspector.InspectPeSignature(fullSrc);
            }

            if (ext == ".iso")
            {
                items.Add(new PreflightCheckItem(
                    Code: "EFI_CERT_ISO_SKIPPED",
                    Severity: DiagnosticSeverity.Info,
                    Title: "已跳过离线 ISO 的 winload.efi 证书预检",
                    Detail: $"目标镜像 {Path.GetFileName(fullSrc)} 为 ISO 镜像，预检阶段不会在挂载前离线提取内部 winload.efi。",
                    Recommendation: "可在部署挂载 ISO 后检查内部 sources\\install.wim，或于部署完成后复查 EFI 证书一致性。"));
                return null;
            }

            if (ext is ".wim" or ".esd")
            {
                if (wimEngine is not null && await wimEngine.IsWimlibAvailableAsync(ct).ConfigureAwait(false))
                {
                    string extractDir = Path.Combine(AppPaths.DefaultWorkspaceDir, "tmp", $"preflight_{Guid.NewGuid():N}");
                    try
                    {
                        Directory.CreateDirectory(extractDir);
                        OperationResult extRes = await wimEngine.ExtractFileAsync(
                            fullSrc,
                            Math.Max(1, imageIndex),
                            @"Windows\System32\winload.efi",
                            extractDir,
                            ct).ConfigureAwait(false);

                        string extractedFile = Path.Combine(extractDir, "winload.efi");
                        if (!File.Exists(extractedFile))
                        {
                            extractedFile = Directory.EnumerateFiles(extractDir, "winload.efi", SearchOption.AllDirectories).FirstOrDefault() ?? extractedFile;
                        }

                        if (extRes.Success && File.Exists(extractedFile))
                        {
                            return _certInspector.InspectPeSignature(extractedFile);
                        }

                        items.Add(new PreflightCheckItem(
                            Code: "EFI_CERT_IMAGE_EXTRACT_UNAVAILABLE",
                            Severity: DiagnosticSeverity.Info,
                            Title: "未能从源 WIM/ESD 提取 winload.efi",
                            Detail: $"尝试使用 wimlib 从 {Path.GetFileName(fullSrc)} (索引 {imageIndex}) 提取 Windows\\System32\\winload.efi 未成功: {extRes.Summary}",
                            Recommendation: "可确认镜像索引是否为完整 Windows 安装卷，或部署后复查 EFI 证书一致性。"));
                    }
                    catch (Exception ex) when (ex is not OperationCanceledException)
                    {
                        log.Warn("PreflightDiagnostics", $"Offline WIM winload.efi extraction failed: {ex.Message}");
                    }
                    finally
                    {
                        try
                        {
                            if (Directory.Exists(extractDir))
                            {
                                Directory.Delete(extractDir, recursive: true);
                            }
                        }
                        catch
                        {
                            // Best-effort cleanup.
                        }
                    }
                }
                else
                {
                    items.Add(new PreflightCheckItem(
                        Code: "EFI_CERT_WIMLIB_OPTIONAL",
                        Severity: DiagnosticSeverity.Info,
                        Title: "未检测到 wimlib，跳过离线 WIM 内部 winload.efi 证书预检",
                        Detail: $"当前未配置 wimlib-imagex，无法在不解包的情况下从 {Path.GetFileName(fullSrc)} 预提取 winload.efi 验证签名代际。",
                        Recommendation: "如需在部署前提前比对 PCA 2011 / CA 2023 / PCA 2026 证书代际，请在设置中配置或下载 wimlib-imagex。"));
                }

                // Do not misattribute the existing partition/host winload.efi to an offline WIM/ESD image.
                return null;
            }

            return null;
        }

        if (!string.IsNullOrWhiteSpace(targetPartitionRoot))
        {
            string[] candidates =
            {
                Path.Combine(targetPartitionRoot, "Windows", "System32", "winload.efi"),
                Path.Combine(targetPartitionRoot, "Windows", "System32", "boot", "winload.efi")
            };

            string? existing = candidates.FirstOrDefault(File.Exists);
            if (existing is not null)
            {
                return _certInspector.InspectPeSignature(existing);
            }
        }

        string hostWinDir = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
        if (!string.IsNullOrWhiteSpace(hostWinDir))
        {
            string hostWinload = Path.Combine(hostWinDir, "System32", "winload.efi");
            if (File.Exists(hostWinload))
            {
                return _certInspector.InspectPeSignature(hostWinload);
            }
        }

        return null;
    }

    private static void EvaluateEfiCertificateCompatibility(
        SystemOverview overview,
        PeSignatureInfo? hostBootmgfw,
        PeSignatureInfo? targetWinload,
        List<PreflightCheckItem> items)
    {
        if (hostBootmgfw is not null && targetWinload is not null &&
            hostBootmgfw.IsSigned && targetWinload.IsSigned &&
            hostBootmgfw.Generation != EfisSigningGeneration.Unknown &&
            targetWinload.Generation != EfisSigningGeneration.Unknown &&
            hostBootmgfw.Generation != targetWinload.Generation)
        {
            if (hostBootmgfw.Generation == EfisSigningGeneration.UefiCa2023 &&
                targetWinload.Generation == EfisSigningGeneration.Pca2026OrNewer &&
                HasCa2023InChain(targetWinload.ChainSubjects))
            {
                items.Add(new PreflightCheckItem(
                    Code: "EFI_CERT_DUAL_SIGNED_COMPATIBLE",
                    Severity: DiagnosticSeverity.Info,
                    Title: "目标 winload.efi 包含双签名 (PCA 2026 + CA 2023)，与当前 ESP 兼容",
                    Detail: $"当前 ESP bootmgfw.efi 签名代际为 {hostBootmgfw.Generation}，目标 winload.efi 为 {targetWinload.Generation} 且证书链包含 2023 CA，可与 Windows UEFI CA 2023 正常协同引导。",
                    Recommendation: "无需额外操作，可安全继续。"));
                return;
            }

            bool highRisk =
                overview.SecureBootEnabled == true &&
                overview.EfiCa2011RevokedInDbx &&
                (hostBootmgfw.Generation == EfisSigningGeneration.Pca2011 ||
                 targetWinload.Generation == EfisSigningGeneration.Pca2011);

            items.Add(new PreflightCheckItem(
                Code: "EFI_CERT_MISMATCH",
                Severity: highRisk ? DiagnosticSeverity.Critical : DiagnosticSeverity.Warning,
                Title: "bootmgfw.efi 与目标 winload.efi 签名证书代际不一致",
                Detail: $"当前 ESP bootmgfw.efi 签名代际为 {hostBootmgfw.Generation} ({hostBootmgfw.Issuer ?? hostBootmgfw.Subject})，而目标 winload.efi 为 {targetWinload.Generation} ({targetWinload.Issuer ?? targetWinload.Subject})。",
                Recommendation: "若双系统或升级镜像与当前 ESP 引导管理器证书代际不一致（例如 PCA 2011 与 CA 2023 / PCA 2026），开启 Secure Boot 时可能无法验证。请更新 ESP 引导文件（bcdboot）或更新主板 UEFI db 证书。"));
            return;
        }

        if (targetWinload is not null && targetWinload.IsSigned)
        {
            if (targetWinload.Generation == EfisSigningGeneration.Pca2011 && overview.EfiCa2011RevokedInDbx)
            {
                items.Add(new PreflightCheckItem(
                    Code: "EFI_CERT_MISMATCH",
                    Severity: overview.SecureBootEnabled == true ? DiagnosticSeverity.Critical : DiagnosticSeverity.Warning,
                    Title: "目标 winload.efi 仅使用已被 UEFI dbx 吊销的 PCA 2011 签名",
                    Detail: "主板 UEFI dbx 变量已吊销 Microsoft Windows Production PCA 2011，而目标 winload.efi 签名属于 PCA 2011。",
                    Recommendation: "请更换已集成 CA 2023 / 新版安全更新的 Windows 镜像，或在安装/引导期间临时关闭 Secure Boot。"));
            }
            else if ((targetWinload.Generation == EfisSigningGeneration.UefiCa2023 ||
                      targetWinload.Generation == EfisSigningGeneration.Pca2026OrNewer) &&
                     !overview.EfiCa2023InDb)
            {
                items.Add(new PreflightCheckItem(
                    Code: "EFI_CERT_MISMATCH",
                    Severity: DiagnosticSeverity.Warning,
                    Title: "主板 UEFI db 缺少新代际 CA 证书",
                    Detail: $"目标 winload.efi 使用 {targetWinload.Generation} 签名，但当前主板 UEFI db 变量未检测到 Windows UEFI CA 2023 证书。",
                    Recommendation: "建议更新主板 BIOS 或安装 Windows UEFI CA 2023 引导证书更新，以免在启用 Secure Boot 时引导失败。"));
            }
        }
    }

    private static DiskInfo? ResolveTargetDisk(IReadOnlyList<DiskInfo> disks, string? targetPartitionRoot)
    {
        if (!string.IsNullOrWhiteSpace(targetPartitionRoot))
        {
            string trimmed = targetPartitionRoot.Trim().TrimEnd('\\');
            if (trimmed.Length >= 2 && char.IsLetter(trimmed[0]) && trimmed[1] == ':')
            {
                string drive = $"{char.ToUpperInvariant(trimmed[0])}:";
                DiskInfo? matched = disks.FirstOrDefault(d =>
                    d.Volumes.Any(v => string.Equals(v.DriveLetter.TrimEnd('\\'), drive, StringComparison.OrdinalIgnoreCase)) ||
                    d.Partitions.Any(p => string.Equals(p.DriveLetter.TrimEnd('\\'), drive, StringComparison.OrdinalIgnoreCase)));
                if (matched is not null)
                {
                    return matched;
                }
            }
        }

        return disks.FirstOrDefault(d => d.IsBoot) ?? disks.FirstOrDefault(d => d.IsSystem);
    }

    private static (DiskInfo? Disk, PartitionInfo? Partition) FindPrimaryEsp(IReadOnlyList<DiskInfo> disks)
    {
        foreach (DiskInfo disk in disks.OrderByDescending(d => d.IsSystem).ThenBy(d => d.DiskNumber))
        {
            PartitionInfo? esp = disk.Partitions.FirstOrDefault(IsEspPartition);
            if (esp is not null)
            {
                return (disk, esp);
            }
        }

        return (null, null);
    }

    private static bool IsEspPartition(PartitionInfo p) =>
        string.Equals(p.PartitionType, "ESP", StringComparison.OrdinalIgnoreCase) ||
        string.Equals(p.GptTypeGuid, EspGptTypeGuid, StringComparison.OrdinalIgnoreCase);

    private static bool HasCa2023InChain(IReadOnlyList<string>? chainSubjects)
    {
        if (chainSubjects is null || chainSubjects.Count == 0)
        {
            return false;
        }

        foreach (string subject in chainSubjects)
        {
            if (string.IsNullOrWhiteSpace(subject))
            {
                continue;
            }

            if (subject.Contains("Windows UEFI CA 2023", StringComparison.OrdinalIgnoreCase) ||
                subject.Contains("UEFI CA 2023", StringComparison.OrdinalIgnoreCase) ||
                subject.Contains("PCA 2023", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }
}
