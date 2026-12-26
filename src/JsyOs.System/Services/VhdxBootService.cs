using System.Text;
using System.Text.RegularExpressions;
using JsyOs.Core.Abstractions;
using JsyOs.Core.Models;

namespace JsyOs.System.Services;

public sealed class VhdxBootService(
    IProcessRunner runner,
    IDiskInspector diskInspector,
    IBcdService bcdService,
    IWimImagingEngine wimEngine,
    ILogService log) : IVhdxBootService
{
    private const long MinimumRequiredFreeBytes = 10L * 1024 * 1024 * 1024;
    private const string EspGptTypeGuid = "{c12a7328-f81f-11d2-ba4b-00a0c93ec93b}";

    private static readonly Regex VhdDeviceRegex = new(
        @"vhd=\[(?<dev>[^\]]+)\](?<rel>[^,\r\n]+)",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    public async Task<IReadOnlyList<VhdxEntryInfo>> DiscoverVhdxBootEntriesAsync(CancellationToken ct = default)
    {
        BcdStoreSnapshot snapshot = await bcdService.EnumerateAsync(null, ct).ConfigureAwait(false);
        var list = new List<VhdxEntryInfo>();

        foreach (BcdEntry entry in snapshot.Entries)
        {
            string? spec = null;
            if (!string.IsNullOrWhiteSpace(entry.Device) &&
                entry.Device.Contains("vhd=[", StringComparison.OrdinalIgnoreCase))
            {
                spec = entry.Device;
            }
            else if (!string.IsNullOrWhiteSpace(entry.OsDevice) &&
                     entry.OsDevice.Contains("vhd=[", StringComparison.OrdinalIgnoreCase))
            {
                spec = entry.OsDevice;
            }

            if (spec is null)
            {
                continue;
            }

            Match m = VhdDeviceRegex.Match(spec);
            if (!m.Success)
            {
                continue;
            }

            string dev = m.Groups["dev"].Value.Trim();
            string rel = m.Groups["rel"].Value.Trim();
            string resolvedPath = ResolveVhdPath(dev, rel);
            bool exists = !string.IsNullOrWhiteSpace(resolvedPath) &&
                          Path.IsPathRooted(resolvedPath) &&
                          !resolvedPath.StartsWith("\\", StringComparison.Ordinal) &&
                          File.Exists(resolvedPath);

            list.Add(new VhdxEntryInfo(
                BcdGuid: entry.Identifier,
                Description: entry.Description,
                VhdxFilePath: resolvedPath,
                FileExists: exists));
        }

        return list;
    }

    public async Task<OperationPlan> PreviewInstallAsync(VhdxInstallRequest request, CancellationToken ct = default)
    {
        var warnings = new List<string>();
        var targetPaths = new List<string>();
        var commands = new List<string>();

        if (string.IsNullOrWhiteSpace(request.VhdxFilePath) || ContainsUnsafeCliChars(request.VhdxFilePath))
        {
            return BlockPlan("VHDX Native Boot Install", "请指定有效的 .vhdx 文件路径。", warnings);
        }

        string fullVhdx;
        try
        {
            fullVhdx = Path.GetFullPath(request.VhdxFilePath);
        }
        catch (Exception ex)
        {
            return BlockPlan("VHDX Native Boot Install", $"VHDX 路径格式无效: {ex.Message}", warnings);
        }

        if (!fullVhdx.EndsWith(".vhdx", StringComparison.OrdinalIgnoreCase))
        {
            return BlockPlan("VHDX Native Boot Install", $"目标文件必须以 .vhdx 结尾: {fullVhdx}", warnings);
        }

        if (File.Exists(fullVhdx))
        {
            return BlockPlan("VHDX Native Boot Install", $"VHDX 文件已存在，拒绝覆盖: {fullVhdx}", warnings);
        }

        if (request.MaxSizeGb < 10)
        {
            return BlockPlan("VHDX Native Boot Install", $"VHDX 最大容量需至少 10 GB（当前为 {request.MaxSizeGb} GB）。", warnings);
        }

        if (request.MaxSizeGb > 65536)
        {
            return BlockPlan("VHDX Native Boot Install", $"VHDX 最大容量不能超过 65536 GB (64 TiB，当前为 {request.MaxSizeGb} GB)。", warnings);
        }

        if (string.IsNullOrWhiteSpace(request.SourceImagePath) || ContainsUnsafeCliChars(request.SourceImagePath) || !File.Exists(request.SourceImagePath))
        {
            return BlockPlan("VHDX Native Boot Install", $"源系统镜像不存在或路径非法: {request.SourceImagePath}", warnings);
        }

        if (request.ImageIndex < 1)
        {
            return BlockPlan("VHDX Native Boot Install", $"无效的镜像索引: {request.ImageIndex}", warnings);
        }

        if (!string.IsNullOrWhiteSpace(request.DriversDirectory) && ContainsUnsafeCliChars(request.DriversDirectory))
        {
            return BlockPlan("VHDX Native Boot Install", $"驱动目录路径包含非法字符: {request.DriversDirectory}", warnings);
        }

        string safeLabel = SanitizeQuotedLabel(request.BootMenuLabel, string.Empty);
        if (string.IsNullOrWhiteSpace(safeLabel))
        {
            return BlockPlan("VHDX Native Boot Install", "请指定 VHDX 启动菜单名称。", warnings);
        }

        string? root = Path.GetPathRoot(fullVhdx);
        if (string.IsNullOrWhiteSpace(root) || root.Length < 2 || !char.IsLetter(root[0]) || root[1] != ':')
        {
            return BlockPlan("VHDX Native Boot Install", $"VHDX 路径必须位于本地盘符上: {fullVhdx}", warnings);
        }

        string driveLetter = $"{char.ToUpperInvariant(root[0])}:";
        IReadOnlyList<DiskInfo> disks = await diskInspector.GetDisksAsync(ct).ConfigureAwait(false);

        DiskInfo? hostDisk = disks.FirstOrDefault(d =>
            d.Volumes.Any(v => string.Equals(v.DriveLetter.TrimEnd('\\'), driveLetter, StringComparison.OrdinalIgnoreCase)) ||
            d.Partitions.Any(p => string.Equals(p.DriveLetter.TrimEnd('\\'), driveLetter, StringComparison.OrdinalIgnoreCase)));

        if (hostDisk is null)
        {
            return BlockPlan("VHDX Native Boot Install", $"未在系统磁盘列表中找到盘符 {driveLetter} 对应的物理磁盘。", warnings);
        }

        if (hostDisk.PartitionStyle != PartitionStyle.Gpt)
        {
            return BlockPlan("VHDX Native Boot Install", $"VHDX 原生启动要求宿主机磁盘为 GPT 分区表，当前磁盘 {hostDisk.DiskNumber} 为 {hostDisk.PartitionStyle}。", warnings);
        }

        VolumeInfo? hostVolume = hostDisk.Volumes.FirstOrDefault(
            v => string.Equals(v.DriveLetter.TrimEnd('\\'), driveLetter, StringComparison.OrdinalIgnoreCase));

        if (hostVolume is null)
        {
            return BlockPlan("VHDX Native Boot Install", $"未找到盘符 {driveLetter} 的卷信息。", warnings);
        }

        if (!string.Equals(hostVolume.FileSystem, "NTFS", StringComparison.OrdinalIgnoreCase))
        {
            return BlockPlan("VHDX Native Boot Install", $"VHDX 所在卷 {driveLetter} 必须为 NTFS 文件系统（当前为 {hostVolume.FileSystem}）。", warnings);
        }

        if (hostVolume.FreeBytes < MinimumRequiredFreeBytes)
        {
            double freeGb = hostVolume.FreeBytes / (1024.0 * 1024 * 1024);
            return BlockPlan("VHDX Native Boot Install", $"宿主机卷 {driveLetter} 可用空间不足（仅 {freeGb:F2} GB，建议至少 10 GB）。", warnings);
        }

        if (request.MaxSizeGb < 20)
        {
            warnings.Add($"VHDX 最大容量设置为 {request.MaxSizeGb} GB，Windows 11 日常使用建议 40 GB 以上。");
        }

        (DiskInfo? espDisk, PartitionInfo? espPart) = FindEspPartition(disks, hostDisk.DiskNumber);
        if (espPart is null || espDisk is null)
        {
            return BlockPlan("VHDX Native Boot Install", "未检测到 EFI 系统分区 (ESP)，无法通过 bcdboot /f UEFI 注册 VHDX 原生启动项。", warnings);
        }

        List<char> unusedLetters = FindUnusedDriveLetters(disks, 2);
        if (unusedLetters.Count == 0)
        {
            return BlockPlan("VHDX Native Boot Install", "当前没有可用于挂载 VHDX 的空闲驱动器号。", warnings);
        }

        char vhdxMountLetter = unusedLetters[0];
        string espTargetSpec = !string.IsNullOrWhiteSpace(espPart.DriveLetter)
            ? espPart.DriveLetter.TrimEnd('\\')
            : (unusedLetters.Count > 1 ? $"{unusedLetters[1]}:" : "S:");

        long maxMb = request.MaxSizeGb * 1024L;
        string tempScriptPath = Path.Combine(AppPaths.DefaultWorkspaceDir, "tmp", "vhdx_create_plan.txt");
        string detachScriptPath = Path.Combine(AppPaths.DefaultWorkspaceDir, "tmp", "vhdx_detach_plan.txt");

        targetPaths.Add(fullVhdx);
        commands.Add($"diskpart.exe /s \"{tempScriptPath}\" (create vdisk file=\"{fullVhdx}\" maximum={maxMb} type=expandable; attach vdisk; convert gpt; create partition primary; format fs=ntfs quick label=\"JSYOS_VHDX\"; assign letter={vhdxMountLetter})");

        bool useWimlib = await wimEngine.IsWimlibAvailableAsync(ct).ConfigureAwait(false);
        string srcFull = Path.GetFullPath(request.SourceImagePath);
        if (srcFull.EndsWith(".iso", StringComparison.OrdinalIgnoreCase))
        {
            commands.Add($"powershell.exe -NoProfile -Command \"Mount-DiskImage -ImagePath '{srcFull}' -PassThru\"");
        }

        commands.Add(useWimlib
            ? $"wimlib-imagex.exe apply \"{srcFull}\" {request.ImageIndex} {vhdxMountLetter}:\\"
            : $"dism.exe /English /Apply-Image /ImageFile:\"{srcFull}\" /Index:{request.ImageIndex} /ApplyDir:{vhdxMountLetter}:\\");

        if (!string.IsNullOrWhiteSpace(request.UnattendXmlContent))
        {
            commands.Add($"Write-File \"{vhdxMountLetter}:\\Windows\\Panther\\unattend.xml\"");
        }

        if (!string.IsNullOrWhiteSpace(request.DriversDirectory))
        {
            commands.Add($"dism.exe /English /Image:{vhdxMountLetter}:\\ /Add-Driver /Driver:\"{Path.GetFullPath(request.DriversDirectory)}\" /Recurse");
        }

        commands.Add($"bcdboot.exe \"{vhdxMountLetter}:\\Windows\" /s {espTargetSpec} /f UEFI /d");
        commands.Add($"bcdedit.exe /set {{newGuid}} description \"{safeLabel}\"");
        if (request.SetOneTimeBootSequence)
        {
            commands.Add("bcdedit.exe /bootsequence {newGuid}");
        }

        commands.Add($"diskpart.exe /s \"{detachScriptPath}\" (select vdisk file=\"{fullVhdx}\"; detach vdisk)");

        return new OperationPlan(
            OperationName: "VHDX Native Boot Install",
            IsDestructive: true,
            DryRun: false,
            PlannedCommands: commands,
            TargetPaths: targetPaths,
            SafetyWarnings: warnings,
            CanExecute: true,
            BlockingReason: null);
    }

    public async Task<OperationResult> InstallAsync(
        VhdxInstallRequest request,
        bool dryRun,
        IProgress<OperationProgress>? progress = null,
        CancellationToken ct = default)
    {
        progress?.Report(new OperationProgress("校验 VHDX 原生启动条件", 5, "Validating GPT disk, NTFS space, and ESP..."));
        OperationPlan plan = await PreviewInstallAsync(request, ct).ConfigureAwait(false);
        if (!plan.CanExecute)
        {
            return new OperationResult(
                Success: false,
                Summary: plan.BlockingReason ?? "VHDX 原生启动前置检查失败。",
                ExecutedCommands: Array.Empty<string>(),
                ProducedArtifacts: Array.Empty<string>(),
                ErrorDetail: plan.BlockingReason);
        }

        if (dryRun)
        {
            progress?.Report(new OperationProgress("模拟演练完成 (Dry-Run)", 100, "Planned VHDX creation, deployment, and BCD registration."));
            return new OperationResult(
                Success: true,
                Summary: $"[Dry-Run] 已规划在 {request.VhdxFilePath} 创建动态扩展 VHDX 并注册启动项（使用 /d 保留当前默认系统）。",
                ExecutedCommands: plan.PlannedCommands,
                ProducedArtifacts: Array.Empty<string>());
        }

        string fullVhdx = Path.GetFullPath(request.VhdxFilePath);
        string srcFull = Path.GetFullPath(request.SourceImagePath);
        Directory.CreateDirectory(Path.GetDirectoryName(fullVhdx)!);

        string tmpDir = Path.Combine(AppPaths.DefaultWorkspaceDir, "tmp");
        Directory.CreateDirectory(tmpDir);

        string opId = Guid.NewGuid().ToString("N")[..8];
        string createScript = Path.Combine(tmpDir, $"vhdx_create_{opId}.txt");
        string detachScript = Path.Combine(tmpDir, $"vhdx_detach_{opId}.txt");
        string espAssignScript = Path.Combine(tmpDir, $"esp_assign_{opId}.txt");
        string espRemoveScript = Path.Combine(tmpDir, $"esp_remove_{opId}.txt");

        var executed = new List<string>();
        var artifacts = new List<string>();

        IReadOnlyList<DiskInfo> disks = await diskInspector.GetDisksAsync(ct).ConfigureAwait(false);
        string root = Path.GetPathRoot(fullVhdx)!;
        string driveLetter = $"{char.ToUpperInvariant(root[0])}:";
        DiskInfo hostDisk = disks.First(d =>
            d.Volumes.Any(v => string.Equals(v.DriveLetter.TrimEnd('\\'), driveLetter, StringComparison.OrdinalIgnoreCase)) ||
            d.Partitions.Any(p => string.Equals(p.DriveLetter.TrimEnd('\\'), driveLetter, StringComparison.OrdinalIgnoreCase)));

        (DiskInfo? espDisk, PartitionInfo? espPart) = FindEspPartition(disks, hostDisk.DiskNumber);
        List<char> unusedLetters = FindUnusedDriveLetters(disks, 2);
        char vhdxLetter = unusedLetters[0];
        string vhdxRoot = $"{vhdxLetter}:\\";

        bool tempEspMounted = false;
        string espLetter = espPart!.DriveLetter.TrimEnd('\\');
        string? mountedIsoPath = null;
        bool vdiskCreatedOrAttached = false;

        try
        {
            progress?.Report(new OperationProgress("备份当前 BCD", 10, "Exporting BCD backup..."));
            string bcdBackup = Path.Combine(AppPaths.LogsDir, $"bcd_backup_vhdx_{DateTime.Now:yyyyMMdd_HHmmss}.bcd");
            string exported = await bcdService.ExportBackupAsync(bcdBackup, null, ct).ConfigureAwait(false);
            executed.Add($"bcdedit.exe /export \"{exported}\"");
            artifacts.Add(exported);

            long maxMb = request.MaxSizeGb * 1024L;
            string createContent = string.Join(Environment.NewLine, new[]
            {
                $"create vdisk file=\"{fullVhdx}\" maximum={maxMb} type=expandable",
                $"select vdisk file=\"{fullVhdx}\"",
                "attach vdisk",
                "convert gpt",
                "create partition primary",
                "format fs=ntfs quick label=\"JSYOS_VHDX\"",
                $"assign letter={vhdxLetter}"
            });
            await File.WriteAllTextAsync(createScript, createContent, new UTF8Encoding(false), ct).ConfigureAwait(false);

            progress?.Report(new OperationProgress("创建并挂载可扩展 VHDX", 20, $"Creating and mounting {fullVhdx} at {vhdxLetter}:\\..."));
            vdiskCreatedOrAttached = true;
            ProcessResult dpCreate = await runner.RunAsync("diskpart.exe", $"/s \"{createScript}\"", useOemCodePage: true, ct: ct).ConfigureAwait(false);
            executed.Add($"diskpart.exe /s \"{createScript}\"");
            if (dpCreate.ExitCode != 0)
            {
                string detail = string.IsNullOrWhiteSpace(dpCreate.StandardError) ? dpCreate.StandardOutput : dpCreate.StandardError;
                return new OperationResult(false, "创建/挂载 VHDX 失败。", executed, artifacts, detail.Trim());
            }

            artifacts.Add(fullVhdx);

            string applySourceImage = srcFull;
            if (srcFull.EndsWith(".iso", StringComparison.OrdinalIgnoreCase))
            {
                progress?.Report(new OperationProgress("挂载源 ISO 镜像", 28, "Mounting source ISO..."));
                string escapedIso = srcFull.Replace("'", "''");
                string mountCmd = $"-NoProfile -Command \"$img = Mount-DiskImage -ImagePath '{escapedIso}' -PassThru; ($img | Get-Volume).DriveLetter\"";
                ProcessResult isoMount = await runner.RunAsync("powershell.exe", mountCmd, useOemCodePage: false, ct: ct).ConfigureAwait(false);
                executed.Add($"powershell.exe {mountCmd}");
                if (isoMount.ExitCode != 0)
                {
                    return new OperationResult(false, "挂载源 ISO 失败。", executed, artifacts, isoMount.StandardError.Trim());
                }

                mountedIsoPath = srcFull;
                string? isoLetter = isoMount.StandardOutput.Trim().Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries).LastOrDefault()?.Trim();
                if (string.IsNullOrWhiteSpace(isoLetter))
                {
                    return new OperationResult(false, "挂载 ISO 后未能读取盘符。", executed, artifacts);
                }

                string isoRoot = $"{isoLetter[0]}:\\";
                string? wimCandidate = new[]
                {
                    Path.Combine(isoRoot, "sources", "install.wim"),
                    Path.Combine(isoRoot, "sources", "install.esd")
                }.FirstOrDefault(File.Exists);

                if (wimCandidate is null)
                {
                    return new OperationResult(false, "ISO 中未找到 \\sources\\install.wim 或 install.esd。", executed, artifacts);
                }

                applySourceImage = wimCandidate;
            }

            progress?.Report(new OperationProgress("释放 Windows 镜像至 VHDX", 35, $"Applying {Path.GetFileName(applySourceImage)} index {request.ImageIndex}..."));
            OperationResult applyRes = await wimEngine.ApplyImageAsync(applySourceImage, request.ImageIndex, vhdxRoot, dryRun: false, progress, ct).ConfigureAwait(false);
            executed.AddRange(applyRes.ExecutedCommands);
            if (!applyRes.Success)
            {
                return new OperationResult(false, $"释放系统镜像到 VHDX 失败: {applyRes.Summary}", executed, artifacts, applyRes.ErrorDetail);
            }

            if (!string.IsNullOrWhiteSpace(request.UnattendXmlContent))
            {
                progress?.Report(new OperationProgress("写入无人值守应答文件", 80, "Writing unattend.xml..."));
                string pantherDir = Path.Combine(vhdxRoot, "Windows", "Panther");
                Directory.CreateDirectory(pantherDir);
                string unattendPath = Path.Combine(pantherDir, "unattend.xml");
                await File.WriteAllTextAsync(unattendPath, request.UnattendXmlContent, new UTF8Encoding(false), ct).ConfigureAwait(false);
                executed.Add($"Write-File \"{unattendPath}\"");
            }

            if (!string.IsNullOrWhiteSpace(request.DriversDirectory) && Directory.Exists(request.DriversDirectory))
            {
                progress?.Report(new OperationProgress("注入离线驱动", 84, "Injecting drivers into VHDX..."));
                string drvArgs = $"/English /Image:{vhdxRoot} /Add-Driver /Driver:\"{Path.GetFullPath(request.DriversDirectory)}\" /Recurse";
                ProcessResult drvRes = await runner.RunAsync("dism.exe", drvArgs, useOemCodePage: false, ct: ct).ConfigureAwait(false);
                executed.Add($"dism.exe {drvArgs}");
                if (drvRes.ExitCode != 0)
                {
                    log.Warn("VhdxBootService", $"Driver injection warning: {drvRes.StandardError} {drvRes.StandardOutput}");
                }
            }

            if (string.IsNullOrWhiteSpace(espLetter))
            {
                if (unusedLetters.Count < 2)
                {
                    return new OperationResult(false, "ESP 分区未分配盘符且无多余空闲盘符用于临时挂载。", executed, artifacts);
                }

                char tempEspChar = unusedLetters[1];
                espLetter = $"{tempEspChar}:";
                string espScript = string.Join(Environment.NewLine, new[]
                {
                    $"select disk {espDisk!.DiskNumber}",
                    $"select partition {espPart.PartitionNumber}",
                    $"assign letter={tempEspChar}"
                });
                await File.WriteAllTextAsync(espAssignScript, espScript, new UTF8Encoding(false), ct).ConfigureAwait(false);
                ProcessResult espRes = await runner.RunAsync("diskpart.exe", $"/s \"{espAssignScript}\"", useOemCodePage: true, ct: ct).ConfigureAwait(false);
                executed.Add($"diskpart.exe /s \"{espAssignScript}\"");
                if (espRes.ExitCode != 0)
                {
                    return new OperationResult(false, "临时挂载 ESP 分区失败。", executed, artifacts, espRes.StandardError + espRes.StandardOutput);
                }
                tempEspMounted = true;
            }

            progress?.Report(new OperationProgress("注册 VHDX BCD 启动项", 90, "Running bcdboot /d to preserve current default OS..."));
            BcdStoreSnapshot beforeSnap = await bcdService.EnumerateAsync(null, ct).ConfigureAwait(false);

            string bcdbootArgs = $"\"{vhdxLetter}:\\Windows\" /s {espLetter} /f UEFI /d";
            ProcessResult bcdbootRes = await runner.RunAsync("bcdboot.exe", bcdbootArgs, useOemCodePage: true, ct: ct).ConfigureAwait(false);
            executed.Add($"bcdboot.exe {bcdbootArgs}");
            if (bcdbootRes.ExitCode != 0)
            {
                string detail = string.IsNullOrWhiteSpace(bcdbootRes.StandardError) ? bcdbootRes.StandardOutput : bcdbootRes.StandardError;
                return new OperationResult(false, "bcdboot 注册 VHDX 启动项失败。", executed, artifacts, detail.Trim());
            }

            BcdStoreSnapshot afterSnap = await bcdService.EnumerateAsync(null, ct).ConfigureAwait(false);
            BcdEntry? targetEntry = FindTargetVhdxEntry(beforeSnap, afterSnap, fullVhdx);
            if (targetEntry is not null)
            {
                string safeLabel = SanitizeQuotedLabel(request.BootMenuLabel, "JSYOS VHDX");
                string descArgs = $"/set {targetEntry.Identifier} description \"{safeLabel}\"";
                ProcessResult descRes = await runner.RunAsync("bcdedit.exe", descArgs, useOemCodePage: true, ct: ct).ConfigureAwait(false);
                executed.Add($"bcdedit.exe {descArgs}");
                if (descRes.ExitCode != 0)
                {
                    log.Warn("VhdxBootService", $"Failed to update VHDX entry description: {descRes.StandardError}");
                }

                if (request.SetOneTimeBootSequence)
                {
                    string seqArgs = $"/bootsequence {targetEntry.Identifier}";
                    ProcessResult seqRes = await runner.RunAsync("bcdedit.exe", seqArgs, useOemCodePage: true, ct: ct).ConfigureAwait(false);
                    executed.Add($"bcdedit.exe {seqArgs}");
                    if (seqRes.ExitCode != 0)
                    {
                        log.Warn("VhdxBootService", $"Failed to set /bootsequence: {seqRes.StandardError}");
                    }
                }
            }
            else
            {
                log.Warn("VhdxBootService", "bcdboot succeeded, but could not locate target VHDX BCD entry GUID.");
            }

            progress?.Report(new OperationProgress("卸载 VHDX 完成", 100, "Detaching VHDX..."));
            string createdGuidInfo = targetEntry is null ? string.Empty : $" (GUID: {targetEntry.Identifier})";
            return new OperationResult(
                Success: true,
                Summary: $"VHDX 原生启动安装成功: {fullVhdx}{createdGuidInfo}，已使用 /d 保留当前默认启动系统。",
                ExecutedCommands: executed,
                ProducedArtifacts: artifacts);
        }
        finally
        {
            if (vdiskCreatedOrAttached)
            {
                try
                {
                    string detachContent = string.Join(Environment.NewLine, new[]
                    {
                        $"select vdisk file=\"{fullVhdx}\"",
                        "detach vdisk"
                    });
                    await File.WriteAllTextAsync(detachScript, detachContent, new UTF8Encoding(false), CancellationToken.None).ConfigureAwait(false);
                    await runner.RunAsync("diskpart.exe", $"/s \"{detachScript}\"", useOemCodePage: true, ct: CancellationToken.None).ConfigureAwait(false);
                    executed.Add($"diskpart.exe /s \"{detachScript}\"");
                }
                catch (Exception ex)
                {
                    log.Warn("VhdxBootService", $"Cleanup detach vdisk warning: {ex.Message}");
                }
            }

            if (tempEspMounted && espDisk is not null && espPart is not null)
            {
                try
                {
                    string removeContent = string.Join(Environment.NewLine, new[]
                    {
                        $"select disk {espDisk.DiskNumber}",
                        $"select partition {espPart.PartitionNumber}",
                        $"remove letter={espLetter[0]}"
                    });
                    await File.WriteAllTextAsync(espRemoveScript, removeContent, new UTF8Encoding(false), CancellationToken.None).ConfigureAwait(false);
                    await runner.RunAsync("diskpart.exe", $"/s \"{espRemoveScript}\"", useOemCodePage: true, ct: CancellationToken.None).ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    log.Warn("VhdxBootService", $"Cleanup remove temp ESP letter warning: {ex.Message}");
                }
            }

            if (mountedIsoPath is not null)
            {
                try
                {
                    string escapedIso = mountedIsoPath.Replace("'", "''");
                    await runner.RunAsync(
                        "powershell.exe",
                        $"-NoProfile -Command \"Dismount-DiskImage -ImagePath '{escapedIso}' -ErrorAction SilentlyContinue\"",
                        useOemCodePage: false,
                        ct: CancellationToken.None).ConfigureAwait(false);
                }
                catch
                {
                    // Best-effort ISO dismount.
                }
            }

            TryDeleteFile(createScript);
            TryDeleteFile(detachScript);
            TryDeleteFile(espAssignScript);
            TryDeleteFile(espRemoveScript);
        }
    }

    public async Task<OperationPlan> PreviewRemoveAsync(string bcdGuid, string? vhdxFilePath, CancellationToken ct = default)
    {
        var warnings = new List<string>();
        string trimmed = (bcdGuid ?? string.Empty).Trim();

        if (string.Equals(trimmed, "{current}", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(trimmed, "{bootmgr}", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(trimmed, "{default}", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(trimmed, "{ramdiskoptions}", StringComparison.OrdinalIgnoreCase))
        {
            return BlockPlan("VHDX Native Boot Remove", $"安全拦截：禁止删除关键 BCD 条目 {trimmed}。", warnings);
        }

        if (!Guid.TryParse(trimmed, out Guid parsed) || parsed == Guid.Empty)
        {
            return BlockPlan("VHDX Native Boot Remove", $"无效的 VHDX BCD GUID: {bcdGuid}", warnings);
        }

        string normGuid = parsed.ToString("B").ToLowerInvariant();
        if (!string.IsNullOrWhiteSpace(vhdxFilePath) && ContainsUnsafeCliChars(vhdxFilePath))
        {
            return BlockPlan("VHDX Native Boot Remove", $"VHDX 路径包含非法字符: {vhdxFilePath}", warnings);
        }

        BcdStoreSnapshot snapshot;
        try
        {
            snapshot = await bcdService.EnumerateAsync(null, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return BlockPlan("VHDX Native Boot Remove", $"无法枚举 BCD 存储以核验 VHDX 绑定关系: {ex.Message}", warnings);
        }

        BcdEntry? bcdEntry = snapshot.Entries.FirstOrDefault(e => string.Equals(e.Identifier, normGuid, StringComparison.OrdinalIgnoreCase));
        if (bcdEntry is null)
        {
            return BlockPlan("VHDX Native Boot Remove", $"安全拦截：BCD 中不存在引导条目 {normGuid}。", warnings);
        }

        string? entryVhdSpec = ExtractVhdSpec(bcdEntry);
        if (entryVhdSpec is null)
        {
            return BlockPlan("VHDX Native Boot Remove", $"安全拦截：BCD 条目 {normGuid} 不是 VHDX 虚拟磁盘启动项，禁止操作关联文件。", warnings);
        }

        Match vhdMatch = VhdDeviceRegex.Match(entryVhdSpec);
        string? entryResolvedPath = vhdMatch.Success
            ? ResolveVhdPath(vhdMatch.Groups["dev"].Value.Trim(), vhdMatch.Groups["rel"].Value.Trim())
            : null;

        string? resolvedVhdx = vhdxFilePath;
        if (string.IsNullOrWhiteSpace(resolvedVhdx))
        {
            resolvedVhdx = entryResolvedPath;
        }

        if (!string.IsNullOrWhiteSpace(resolvedVhdx))
        {
            string fullVhdx = Path.GetFullPath(resolvedVhdx);
            if (!fullVhdx.EndsWith(".vhdx", StringComparison.OrdinalIgnoreCase))
            {
                return BlockPlan("VHDX Native Boot Remove", $"安全拦截：目标文件必须以 .vhdx 结尾 ({fullVhdx})。", warnings);
            }

            if (!DoesPathMatchBcdVhdEntry(fullVhdx, entryResolvedPath, bcdEntry.ReferencedAssetPath))
            {
                return BlockPlan(
                    "VHDX Native Boot Remove",
                    $"安全拦截：指定文件 {fullVhdx} 与 BCD 条目 {normGuid} 绑定的 VHDX 路径 ({entryResolvedPath ?? bcdEntry.ReferencedAssetPath}) 不匹配。",
                    warnings);
            }

            resolvedVhdx = fullVhdx;
        }

        var commands = new List<string>
        {
            $"bcdedit.exe /export \"{Path.Combine(AppPaths.LogsDir, $"bcd_backup_vhdx_remove_{DateTime.Now:yyyyMMdd_HHmmss}.bcd")}\"",
            $"bcdedit.exe /displayorder {normGuid} /remove",
            $"bcdedit.exe /bootsequence {normGuid} /remove",
            $"bcdedit.exe /delete {normGuid} /f"
        };

        var targets = new List<string> { normGuid };
        if (!string.IsNullOrWhiteSpace(resolvedVhdx))
        {
            string fullVhdx = Path.GetFullPath(resolvedVhdx);
            targets.Add(fullVhdx);
            commands.Add($"diskpart.exe /s \"<detach_vhdx_script>\" (select vdisk file=\"{fullVhdx}\"; detach vdisk)");
            commands.Add($"Delete-File \"{fullVhdx}\" (if deleteFile=true)");
        }

        return new OperationPlan(
            OperationName: "VHDX Native Boot Remove",
            IsDestructive: true,
            DryRun: false,
            PlannedCommands: commands,
            TargetPaths: targets,
            SafetyWarnings: warnings,
            CanExecute: true,
            BlockingReason: null);
    }

    public async Task<OperationResult> RemoveAsync(
        string bcdGuid,
        string? vhdxFilePath,
        bool deleteFile,
        bool dryRun,
        IProgress<OperationProgress>? progress = null,
        CancellationToken ct = default)
    {
        progress?.Report(new OperationProgress("校验 VHDX 移除参数", 10, "Checking BCD GUID and VHDX path..."));
        OperationPlan plan = await PreviewRemoveAsync(bcdGuid, vhdxFilePath, ct).ConfigureAwait(false);
        if (!plan.CanExecute)
        {
            return new OperationResult(
                Success: false,
                Summary: plan.BlockingReason ?? "VHDX 移除校验失败。",
                ExecutedCommands: Array.Empty<string>(),
                ProducedArtifacts: Array.Empty<string>(),
                ErrorDetail: plan.BlockingReason);
        }

        string normGuid = plan.TargetPaths[0];
        string? resolvedVhdx = plan.TargetPaths.Count > 1 ? plan.TargetPaths[1] : null;

        if (dryRun)
        {
            progress?.Report(new OperationProgress("模拟演练完成 (Dry-Run)", 100, "Planned BCD deletion and VHDX detach/delete."));
            return new OperationResult(
                Success: true,
                Summary: $"[Dry-Run] 已规划删除 VHDX 启动项 {normGuid}" + (deleteFile && resolvedVhdx is not null ? $" 并卸载删除 {resolvedVhdx}" : string.Empty),
                ExecutedCommands: plan.PlannedCommands,
                ProducedArtifacts: Array.Empty<string>());
        }

        var executed = new List<string>();
        var artifacts = new List<string>();

        progress?.Report(new OperationProgress("备份当前 BCD", 25, "Exporting BCD backup..."));
        string backupPath = Path.Combine(AppPaths.LogsDir, $"bcd_backup_vhdx_remove_{DateTime.Now:yyyyMMdd_HHmmss}.bcd");
        string exported = await bcdService.ExportBackupAsync(backupPath, null, ct).ConfigureAwait(false);
        executed.Add($"bcdedit.exe /export \"{exported}\"");
        artifacts.Add(exported);

        progress?.Report(new OperationProgress("删除 VHDX BCD 引导项", 50, $"Removing {normGuid}..."));
        foreach (string args in new[] { $"/displayorder {normGuid} /remove", $"/bootsequence {normGuid} /remove" })
        {
            await runner.RunAsync("bcdedit.exe", args, useOemCodePage: true, ct: ct).ConfigureAwait(false);
            executed.Add($"bcdedit.exe {args}");
        }

        string deleteArgs = $"/delete {normGuid} /f";
        ProcessResult delRes = await runner.RunAsync("bcdedit.exe", deleteArgs, useOemCodePage: true, ct: ct).ConfigureAwait(false);
        executed.Add($"bcdedit.exe {deleteArgs}");
        if (delRes.ExitCode != 0)
        {
            string detail = string.IsNullOrWhiteSpace(delRes.StandardError) ? delRes.StandardOutput : delRes.StandardError;
            return new OperationResult(false, $"删除 BCD 条目 {normGuid} 失败。", executed, artifacts, detail.Trim());
        }

        if (!string.IsNullOrWhiteSpace(resolvedVhdx) && File.Exists(resolvedVhdx))
        {
            progress?.Report(new OperationProgress("卸载 VHDX 虚拟磁盘", 75, $"Detaching {resolvedVhdx}..."));
            string tmpDir = Path.Combine(AppPaths.DefaultWorkspaceDir, "tmp");
            Directory.CreateDirectory(tmpDir);
            string detachScript = Path.Combine(tmpDir, $"vhdx_remove_detach_{Guid.NewGuid():N}.txt");
            try
            {
                string scriptText = string.Join(Environment.NewLine, new[]
                {
                    $"select vdisk file=\"{resolvedVhdx}\"",
                    "detach vdisk"
                });
                await File.WriteAllTextAsync(detachScript, scriptText, new UTF8Encoding(false), ct).ConfigureAwait(false);
                await runner.RunAsync("diskpart.exe", $"/s \"{detachScript}\"", useOemCodePage: true, ct: ct).ConfigureAwait(false);
                executed.Add($"diskpart.exe /s \"{detachScript}\"");
            }
            finally
            {
                TryDeleteFile(detachScript);
            }

            if (deleteFile)
            {
                progress?.Report(new OperationProgress("删除 VHDX 文件", 90, $"Deleting {resolvedVhdx}..."));
                try
                {
                    File.Delete(resolvedVhdx);
                    executed.Add($"Delete-File \"{resolvedVhdx}\"");
                }
                catch (Exception ex)
                {
                    return new OperationResult(
                        Success: false,
                        Summary: $"已删除 BCD 条目 {normGuid}，但删除 VHDX 文件失败（可能仍被占用）: {resolvedVhdx}",
                        ExecutedCommands: executed,
                        ProducedArtifacts: artifacts,
                        ErrorDetail: ex.Message);
                }
            }
        }

        progress?.Report(new OperationProgress("完成", 100, "VHDX entry removed."));
        return new OperationResult(
            Success: true,
            Summary: $"已移除 VHDX 引导项 {normGuid}" + (deleteFile && resolvedVhdx is not null ? $" 并清理 {resolvedVhdx}" : string.Empty),
            ExecutedCommands: executed,
            ProducedArtifacts: artifacts);
    }

    private static BcdEntry? FindTargetVhdxEntry(BcdStoreSnapshot before, BcdStoreSnapshot after, string fullVhdx)
    {
        var beforeIds = new HashSet<string>(before.Entries.Select(e => e.Identifier), StringComparer.OrdinalIgnoreCase);
        var added = after.Entries.Where(e => !beforeIds.Contains(e.Identifier)).ToList();

        string fileName = Path.GetFileName(fullVhdx);
        BcdEntry? fromAdded = added.FirstOrDefault(e =>
                                  e.Device.Contains(fileName, StringComparison.OrdinalIgnoreCase) ||
                                  e.OsDevice.Contains(fileName, StringComparison.OrdinalIgnoreCase))
                              ?? added.FirstOrDefault(e =>
                                  e.Device.Contains("vhd=[", StringComparison.OrdinalIgnoreCase) ||
                                  e.OsDevice.Contains("vhd=[", StringComparison.OrdinalIgnoreCase))
                              ?? added.FirstOrDefault(e =>
                                  e.Path.Contains("winload", StringComparison.OrdinalIgnoreCase));
        if (fromAdded is not null)
        {
            return fromAdded;
        }

        // Also match existing VHDX entry if bcdboot updated it in place
        foreach (BcdEntry entry in after.Entries)
        {
            string? spec = ExtractVhdSpec(entry);
            if (spec is null)
            {
                continue;
            }

            Match m = VhdDeviceRegex.Match(spec);
            if (m.Success)
            {
                string resolved = ResolveVhdPath(m.Groups["dev"].Value.Trim(), m.Groups["rel"].Value.Trim());
                if (DoesPathMatchBcdVhdEntry(fullVhdx, resolved, entry.ReferencedAssetPath))
                {
                    return entry;
                }
            }

            if (spec.Contains(fileName, StringComparison.OrdinalIgnoreCase))
            {
                return entry;
            }
        }

        return null;
    }

    private static string? ExtractVhdSpec(BcdEntry entry)
    {
        if (!string.IsNullOrWhiteSpace(entry.Device) &&
            entry.Device.Contains("vhd=[", StringComparison.OrdinalIgnoreCase))
        {
            return entry.Device;
        }

        if (!string.IsNullOrWhiteSpace(entry.OsDevice) &&
            entry.OsDevice.Contains("vhd=[", StringComparison.OrdinalIgnoreCase))
        {
            return entry.OsDevice;
        }

        return null;
    }

    private static bool DoesPathMatchBcdVhdEntry(string fullTargetVhdx, string? resolvedDevicePath, string? referencedAssetPath)
    {
        if (!string.IsNullOrWhiteSpace(resolvedDevicePath) &&
            Path.IsPathRooted(resolvedDevicePath) &&
            !resolvedDevicePath.StartsWith("\\", StringComparison.Ordinal))
        {
            try
            {
                if (string.Equals(Path.GetFullPath(resolvedDevicePath), fullTargetVhdx, StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
            }
            catch
            {
                // Ignore invalid path
            }
        }

        if (!string.IsNullOrWhiteSpace(referencedAssetPath) && Path.IsPathRooted(referencedAssetPath))
        {
            try
            {
                if (string.Equals(Path.GetFullPath(referencedAssetPath), fullTargetVhdx, StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
            }
            catch
            {
                // Ignore invalid path
            }
        }

        return false;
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

    private static (DiskInfo? Disk, PartitionInfo? Partition) FindEspPartition(IReadOnlyList<DiskInfo> disks, int preferredDiskNumber)
    {
        DiskInfo? preferred = disks.FirstOrDefault(d => d.DiskNumber == preferredDiskNumber);
        PartitionInfo? espOnPreferred = preferred?.Partitions.FirstOrDefault(IsEspPartition);
        if (espOnPreferred is not null)
        {
            return (preferred, espOnPreferred);
        }

        foreach (DiskInfo disk in disks.OrderByDescending(d => d.IsSystem))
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

    private static List<char> FindUnusedDriveLetters(IReadOnlyList<DiskInfo> disks, int count)
    {
        var used = new HashSet<char>();
        foreach (DriveInfo d in DriveInfo.GetDrives())
        {
            if (d.Name.Length > 0 && char.IsLetter(d.Name[0]))
            {
                used.Add(char.ToUpperInvariant(d.Name[0]));
            }
        }

        foreach (DiskInfo disk in disks)
        {
            foreach (VolumeInfo vol in disk.Volumes)
            {
                if (!string.IsNullOrWhiteSpace(vol.DriveLetter) && char.IsLetter(vol.DriveLetter[0]))
                {
                    used.Add(char.ToUpperInvariant(vol.DriveLetter[0]));
                }
            }

            foreach (PartitionInfo part in disk.Partitions)
            {
                if (!string.IsNullOrWhiteSpace(part.DriveLetter) && char.IsLetter(part.DriveLetter[0]))
                {
                    used.Add(char.ToUpperInvariant(part.DriveLetter[0]));
                }
            }
        }

        var result = new List<char>(count);
        for (char c = 'Z'; c >= 'D' && result.Count < count; c--)
        {
            if (!used.Contains(c))
            {
                result.Add(c);
            }
        }

        return result;
    }

    private static string ResolveVhdPath(string dev, string rel)
    {
        string cleanRel = rel.Trim().TrimStart('\\', '/').Replace('/', '\\');
        if (dev.Length == 2 && char.IsLetter(dev[0]) && dev[1] == ':')
        {
            return $"{char.ToUpperInvariant(dev[0])}:\\{cleanRel}";
        }

        if (string.Equals(dev, "locate", StringComparison.OrdinalIgnoreCase))
        {
            foreach (DriveInfo d in DriveInfo.GetDrives())
            {
                if (!d.IsReady || (d.DriveType != DriveType.Fixed && d.DriveType != DriveType.Removable))
                {
                    continue;
                }

                string candidate = Path.Combine(d.RootDirectory.FullName, cleanRel);
                if (File.Exists(candidate))
                {
                    return candidate;
                }
            }
        }

        return $"[{dev}]\\{cleanRel}";
    }

    private static OperationPlan BlockPlan(string name, string reason, List<string> warnings) =>
        new(name, true, true, Array.Empty<string>(), Array.Empty<string>(), warnings, false, reason);

    private static void TryDeleteFile(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch
        {
            // Ignore cleanup failure.
        }
    }
}
