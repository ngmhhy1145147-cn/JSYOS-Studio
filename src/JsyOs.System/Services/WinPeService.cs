using System.Text.RegularExpressions;
using JsyOs.Core.Abstractions;
using JsyOs.Core.Models;
using JsyOs.System.Native;

namespace JsyOs.System.Services;

public sealed class WinPeService(IProcessRunner runner, IBcdService bcdService, ILogService log) : IWinPeService
{
    private static readonly Regex RamdiskSdiGuidRegex = new(
        @"^ramdisk=\[[^\]]+\][^,]+,(\{[^}]+\})$",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    public Task<IReadOnlyList<(string WimPath, string SdiPath, string Label)>> DiscoverLocalPeAssetsAsync(CancellationToken ct = default)
    {
        return Task.Run(() =>
        {
            var found = new List<(string WimPath, string SdiPath, string Label)>();
            var seenWim = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            void TryAdd(string wimPath, string label, params string[] sdiCandidates)
            {
                ct.ThrowIfCancellationRequested();
                if (!File.Exists(wimPath))
                {
                    return;
                }

                string fullWim = Path.GetFullPath(wimPath);
                if (seenWim.Contains(fullWim))
                {
                    return;
                }

                string? matchedSdi = sdiCandidates.FirstOrDefault(File.Exists);
                if (matchedSdi is not null)
                {
                    seenWim.Add(fullWim);
                    found.Add((fullWim, Path.GetFullPath(matchedSdi), label));
                }
            }

            foreach (DriveInfo drive in DriveInfo.GetDrives())
            {
                ct.ThrowIfCancellationRequested();
                if (!drive.IsReady || (drive.DriveType != DriveType.Fixed && drive.DriveType != DriveType.Removable))
                {
                    continue;
                }

                string root = drive.RootDirectory.FullName;
                TryAdd(
                    Path.Combine(root, "JSYOS", "jsy11pe.wim"),
                    "JSYOS WinPE",
                    Path.Combine(root, "JSYOS", "boot.sdi"),
                    Path.Combine(root, "JSYOS", "WEPE.SDI"));

                TryAdd(
                    Path.Combine(root, "WEPE", "WEPE64.WIM"),
                    "微 PE 工具箱 (64位)",
                    Path.Combine(root, "WEPE", "WEPE.SDI"),
                    Path.Combine(root, "WEPE", "boot.sdi"));

                TryAdd(
                    Path.Combine(root, "WEPE", "WEPE32.WIM"),
                    "微 PE 工具箱 (32位)",
                    Path.Combine(root, "WEPE", "WEPE.SDI"),
                    Path.Combine(root, "WEPE", "boot.sdi"));

                TryAdd(
                    Path.Combine(root, "Recovery", "WindowsRE", "Winre.wim"),
                    "Windows Recovery Environment (WinRE)",
                    Path.Combine(root, "Recovery", "WindowsRE", "boot.sdi"));
            }

            string workspacePeDir = Path.Combine(AppPaths.DefaultWorkspaceDir, "pe");
            if (Directory.Exists(workspacePeDir))
            {
                foreach (string wimFile in Directory.EnumerateFiles(workspacePeDir, "*.wim", SearchOption.TopDirectoryOnly))
                {
                    string dir = Path.GetDirectoryName(wimFile) ?? workspacePeDir;
                    string baseName = Path.GetFileNameWithoutExtension(wimFile);
                    TryAdd(
                        wimFile,
                        $"Workspace WinPE ({Path.GetFileName(wimFile)})",
                        Path.Combine(dir, $"{baseName}.sdi"),
                        Path.Combine(dir, "boot.sdi"),
                        Path.Combine(dir, "WEPE.SDI"));
                }
            }

            return (IReadOnlyList<(string WimPath, string SdiPath, string Label)>)found;
        }, ct);
    }

    public async Task<OperationPlan> PreviewProvisionAsync(WinPeProvisionRequest request, CancellationToken ct = default)
    {
        var warnings = new List<string>();
        var targetPaths = new List<string>();

        if (!ValidateRequest(request, out string? blockingReason, out string wimDrive, out string wimRel, out string sdiDrive, out string sdiRel, out string loaderGuid, out string sdiGuid))
        {
            return new OperationPlan(
                OperationName: "WinPE BCD Provision",
                IsDestructive: false,
                DryRun: true,
                PlannedCommands: Array.Empty<string>(),
                TargetPaths: targetPaths,
                SafetyWarnings: warnings,
                CanExecute: false,
                BlockingReason: blockingReason);
        }

        targetPaths.Add(Path.GetFullPath(request.WimPath));
        targetPaths.Add(Path.GetFullPath(request.SdiPath));
        targetPaths.Add(string.IsNullOrWhiteSpace(request.StorePath) ? "<Live System BCD Store>" : Path.GetFullPath(request.StorePath));

        BcdStoreSnapshot? snapshot = null;
        if (string.IsNullOrWhiteSpace(request.StorePath) || File.Exists(request.StorePath))
        {
            try
            {
                snapshot = await bcdService.EnumerateAsync(request.StorePath, ct).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                warnings.Add($"无法提前读取当前 BCD 存储以检查冲突 GUID: {ex.Message}");
            }
        }

        string winloadPath = ResolveWinloadPath(snapshot);
        string backupPath = Path.Combine(AppPaths.LogsDir, $"bcd_backup_{DateTime.Now:yyyyMMdd_HHmmss}.bcd");
        if (string.IsNullOrWhiteSpace(request.StorePath))
        {
            targetPaths.Add(backupPath);
        }

        List<PlannedBcdCommand> structuredCommands = BuildProvisionCommands(
            request, snapshot, wimDrive, wimRel, sdiDrive, sdiRel, loaderGuid, sdiGuid, winloadPath, backupPath);
        List<string> commands = structuredCommands.Select(c => c.Command).ToList();

        if (request.TimeoutSeconds <= 0)
        {
            warnings.Add("BCD 启动菜单超时为 0 秒，可能导致启动时无法手动选择条目。");
        }

        return new OperationPlan(
            OperationName: "WinPE BCD Provision",
            IsDestructive: string.IsNullOrWhiteSpace(request.StorePath),
            DryRun: false,
            PlannedCommands: commands,
            TargetPaths: targetPaths,
            SafetyWarnings: warnings,
            CanExecute: true,
            BlockingReason: null);
    }

    public async Task<OperationResult> ProvisionAsync(
        WinPeProvisionRequest request,
        bool dryRun,
        IProgress<OperationProgress>? progress = null,
        CancellationToken ct = default)
    {
        progress?.Report(new OperationProgress("校验 WinPE 资源与 BCD 参数", 5, "Checking .wim / .sdi and BCD store..."));
        OperationPlan plan = await PreviewProvisionAsync(request, ct).ConfigureAwait(false);
        if (!plan.CanExecute)
        {
            return new OperationResult(
                Success: false,
                Summary: plan.BlockingReason ?? "WinPE BCD 校验失败。",
                ExecutedCommands: Array.Empty<string>(),
                ProducedArtifacts: Array.Empty<string>(),
                ErrorDetail: plan.BlockingReason);
        }

        if (dryRun)
        {
            progress?.Report(new OperationProgress("模拟演练完成 (Dry-Run)", 100, "Planned BCD commands generated without modifying BCD."));
            return new OperationResult(
                Success: true,
                Summary: $"[Dry-Run] 已规划 {plan.PlannedCommands.Count} 条 BCD 写入命令，未修改任何引导存储。",
                ExecutedCommands: plan.PlannedCommands,
                ProducedArtifacts: Array.Empty<string>());
        }

        var executed = new List<string>();
        var artifacts = new List<string>();

        if (!string.IsNullOrWhiteSpace(request.StorePath) && !File.Exists(request.StorePath))
        {
            string fullStore = Path.GetFullPath(request.StorePath);
            string? storeDir = Path.GetDirectoryName(fullStore);
            if (!string.IsNullOrEmpty(storeDir))
            {
                Directory.CreateDirectory(storeDir);
            }

            ProcessResult createStore = await runner.RunAsync("bcdedit.exe", $"/createstore \"{fullStore}\"", useOemCodePage: true, ct: ct).ConfigureAwait(false);
            executed.Add($"bcdedit.exe /createstore \"{fullStore}\"");
            if (createStore.ExitCode != 0)
            {
                return new OperationResult(false, "创建独立 BCD 存储失败。", executed, artifacts, createStore.StandardError + createStore.StandardOutput);
            }

            ProcessResult createMgr = await runner.RunAsync("bcdedit.exe", $"/store \"{fullStore}\" /create {{bootmgr}} /d \"Windows Boot Manager\"", useOemCodePage: true, ct: ct).ConfigureAwait(false);
            executed.Add($"bcdedit.exe /store \"{fullStore}\" /create {{bootmgr}} /d \"Windows Boot Manager\"");
            if (createMgr.ExitCode != 0)
            {
                return new OperationResult(false, "初始化独立 BCD {bootmgr} 失败。", executed, artifacts, createMgr.StandardError + createMgr.StandardOutput);
            }

            artifacts.Add(fullStore);
        }

        if (string.IsNullOrWhiteSpace(request.StorePath))
        {
            progress?.Report(new OperationProgress("备份当前系统 BCD", 15, "Exporting live BCD store backup..."));
            string backupFile = Path.Combine(AppPaths.LogsDir, $"bcd_backup_{DateTime.Now:yyyyMMdd_HHmmss}.bcd");
            string exported = await bcdService.ExportBackupAsync(backupFile, null, ct).ConfigureAwait(false);
            executed.Add($"bcdedit.exe /export \"{exported}\"");
            artifacts.Add(exported);
        }

        BcdStoreSnapshot? snapshot = null;
        if (string.IsNullOrWhiteSpace(request.StorePath) || File.Exists(request.StorePath))
        {
            try
            {
                snapshot = await bcdService.EnumerateAsync(request.StorePath, ct).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                log.Warn("WinPeService", $"Failed to inspect BCD before ProvisionAsync: {ex.Message}");
            }
        }

        _ = ValidateRequest(request, out _, out string wimDrive, out string wimRel, out string sdiDrive, out string sdiRel, out string loaderGuid, out string sdiGuid);
        string winloadPath = ResolveWinloadPath(snapshot);
        string backupPath = Path.Combine(AppPaths.LogsDir, $"bcd_backup_{DateTime.Now:yyyyMMdd_HHmmss}.bcd");
        var bcdCommands = BuildProvisionCommands(
                request, snapshot, wimDrive, wimRel, sdiDrive, sdiRel, loaderGuid, sdiGuid, winloadPath, backupPath)
            .Where(c => !c.IsExportBackup)
            .ToList();

        int total = Math.Max(1, bcdCommands.Count);
        for (int i = 0; i < bcdCommands.Count; i++)
        {
            ct.ThrowIfCancellationRequested();
            PlannedBcdCommand planned = bcdCommands[i];
            string cmd = planned.Command;
            string args = StripExePrefix(cmd, "bcdedit.exe");
            double pct = 20 + (70.0 * (i + 1) / total);
            progress?.Report(new OperationProgress("写入 BCD 引导项", pct, cmd));

            ProcessResult res = await runner.RunAsync("bcdedit.exe", args, useOemCodePage: true, ct: ct).ConfigureAwait(false);
            executed.Add(cmd);

            if (res.ExitCode != 0)
            {
                if (planned.AllowNonZeroExit)
                {
                    continue;
                }

                string detail = string.IsNullOrWhiteSpace(res.StandardError) ? res.StandardOutput : res.StandardError;
                log.Error("WinPeService", $"BCD command failed: {cmd} -> {detail}");
                return new OperationResult(false, $"BCD 命令执行失败: {cmd}", executed, artifacts, detail.Trim());
            }
        }

        progress?.Report(new OperationProgress("验证 BCD 写入结果", 95, "Verifying provisioned BCD entries..."));
        BcdStoreSnapshot verify = await bcdService.EnumerateAsync(request.StorePath, ct).ConfigureAwait(false);
        string normalizedLoader = NormalizeGuid(request.LoaderGuid);
        BcdEntry? created = verify.Entries.FirstOrDefault(e => string.Equals(e.Identifier, normalizedLoader, StringComparison.OrdinalIgnoreCase));
        if (created is null)
        {
            return new OperationResult(false, "BCD 命令已运行但在验证枚举中未找到新建的引导项。", executed, artifacts);
        }

        progress?.Report(new OperationProgress("完成", 100, "WinPE BCD entry provisioned and verified."));
        return new OperationResult(
            Success: true,
            Summary: $"成功写入并验证 WinPE 引导项 {created.Identifier} ({created.Description})。",
            ExecutedCommands: executed,
            ProducedArtifacts: artifacts);
    }

    public async Task<OperationResult> RemoveAsync(
        string loaderGuid,
        string? sdiGuid,
        string? storePath = null,
        bool dryRun = false,
        CancellationToken ct = default)
    {
        if (!TryNormalizeGuid(loaderGuid, out string normLoader))
        {
            return new OperationResult(false, $"无效的 Loader GUID: {loaderGuid}", Array.Empty<string>(), Array.Empty<string>());
        }

        string? normSdi = null;
        if (!string.IsNullOrWhiteSpace(sdiGuid))
        {
            if (!TryNormalizeGuid(sdiGuid, out string parsedSdi))
            {
                return new OperationResult(false, $"无效的 SDI GUID: {sdiGuid}", Array.Empty<string>(), Array.Empty<string>());
            }
            normSdi = parsedSdi;
        }
        else if (string.IsNullOrWhiteSpace(storePath) || File.Exists(storePath))
        {
            try
            {
                BcdStoreSnapshot snap = await bcdService.EnumerateAsync(storePath, ct).ConfigureAwait(false);
                BcdEntry? target = snap.Entries.FirstOrDefault(e => string.Equals(e.Identifier, normLoader, StringComparison.OrdinalIgnoreCase));
                if (target is not null)
                {
                    Match m = RamdiskSdiGuidRegex.Match(target.Device);
                    if (!m.Success)
                    {
                        m = RamdiskSdiGuidRegex.Match(target.OsDevice);
                    }

                    if (m.Success)
                    {
                        normSdi = m.Groups[1].Value;
                    }
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                log.Warn("WinPeService", $"Failed to inspect BCD before RemoveAsync: {ex.Message}");
            }
        }

        if (!string.IsNullOrWhiteSpace(storePath) && ContainsUnsafeCliChars(storePath))
        {
            return new OperationResult(false, "BCD 存储路径包含非法字符。", Array.Empty<string>(), Array.Empty<string>());
        }

        string storePrefix = string.IsNullOrWhiteSpace(storePath) ? string.Empty : $"/store \"{EscapeQuotedTrailingBackslash(Path.GetFullPath(storePath))}\" ";
        var commands = new List<PlannedBcdCommand>
        {
            new($"bcdedit.exe {storePrefix}/displayorder {normLoader} /remove", AllowNonZeroExit: true),
            new($"bcdedit.exe {storePrefix}/bootsequence {normLoader} /remove", AllowNonZeroExit: true),
            new($"bcdedit.exe {storePrefix}/delete {normLoader} /f", AllowNonZeroExit: false)
        };

        if (!string.IsNullOrWhiteSpace(normSdi))
        {
            commands.Add(new PlannedBcdCommand($"bcdedit.exe {storePrefix}/delete {normSdi} /f", AllowNonZeroExit: false));
        }

        if (dryRun)
        {
            return new OperationResult(
                Success: true,
                Summary: $"[Dry-Run] 已规划移除引导项 {normLoader}" + (normSdi is null ? "" : $" 及关联设备项 {normSdi}"),
                ExecutedCommands: commands.Select(c => c.Command).ToList(),
                ProducedArtifacts: Array.Empty<string>());
        }

        var executed = new List<string>();
        var artifacts = new List<string>();

        if (string.IsNullOrWhiteSpace(storePath))
        {
            string backupFile = Path.Combine(AppPaths.LogsDir, $"bcd_backup_remove_{DateTime.Now:yyyyMMdd_HHmmss}.bcd");
            string exported = await bcdService.ExportBackupAsync(backupFile, null, ct).ConfigureAwait(false);
            executed.Add($"bcdedit.exe /export \"{exported}\"");
            artifacts.Add(exported);
        }

        foreach (PlannedBcdCommand planned in commands)
        {
            ct.ThrowIfCancellationRequested();
            string cmd = planned.Command;
            string args = StripExePrefix(cmd, "bcdedit.exe");
            ProcessResult res = await runner.RunAsync("bcdedit.exe", args, useOemCodePage: true, ct: ct).ConfigureAwait(false);
            executed.Add(cmd);

            if (res.ExitCode != 0)
            {
                if (planned.AllowNonZeroExit)
                {
                    continue;
                }

                string detail = string.IsNullOrWhiteSpace(res.StandardError) ? res.StandardOutput : res.StandardError;
                return new OperationResult(false, $"删除 BCD 条目失败: {cmd}", executed, artifacts, detail.Trim());
            }
        }

        return new OperationResult(
            Success: true,
            Summary: $"已成功从 BCD 存储移除 {normLoader}" + (normSdi is null ? "" : $" 和 {normSdi}"),
            ExecutedCommands: executed,
            ProducedArtifacts: artifacts);
    }

    private static List<PlannedBcdCommand> BuildProvisionCommands(
        WinPeProvisionRequest request,
        BcdStoreSnapshot? snapshot,
        string wimDrive,
        string wimRel,
        string sdiDrive,
        string sdiRel,
        string loaderGuid,
        string sdiGuid,
        string winloadPath,
        string backupPath)
    {
        var cmds = new List<PlannedBcdCommand>();
        string storePrefix = string.IsNullOrWhiteSpace(request.StorePath)
            ? string.Empty
            : $"/store \"{EscapeQuotedTrailingBackslash(Path.GetFullPath(request.StorePath))}\" ";

        if (string.IsNullOrWhiteSpace(request.StorePath))
        {
            cmds.Add(new PlannedBcdCommand($"bcdedit.exe /export \"{backupPath}\"", AllowNonZeroExit: false, IsExportBackup: true));
        }

        if (snapshot is not null && snapshot.Entries.Any(e => string.Equals(e.Identifier, sdiGuid, StringComparison.OrdinalIgnoreCase)))
        {
            cmds.Add(new PlannedBcdCommand($"bcdedit.exe {storePrefix}/delete {sdiGuid} /f", AllowNonZeroExit: true));
        }

        string safeLabel = SanitizeQuotedLabel(request.MenuLabel, "JSYOS WinPE");
        cmds.Add(new PlannedBcdCommand($"bcdedit.exe {storePrefix}/create {sdiGuid} /d \"{safeLabel}\" /device", AllowNonZeroExit: false));
        cmds.Add(new PlannedBcdCommand($"bcdedit.exe {storePrefix}/set {sdiGuid} ramdisksdidevice partition={sdiDrive}", AllowNonZeroExit: false));
        cmds.Add(new PlannedBcdCommand($"bcdedit.exe {storePrefix}/set {sdiGuid} ramdisksdipath \"{sdiRel}\"", AllowNonZeroExit: false));

        if (snapshot is not null && snapshot.Entries.Any(e => string.Equals(e.Identifier, loaderGuid, StringComparison.OrdinalIgnoreCase)))
        {
            cmds.Add(new PlannedBcdCommand($"bcdedit.exe {storePrefix}/delete {loaderGuid} /f", AllowNonZeroExit: true));
        }

        cmds.Add(new PlannedBcdCommand($"bcdedit.exe {storePrefix}/create {loaderGuid} /d \"{safeLabel}\" /application OSLOADER", AllowNonZeroExit: false));
        cmds.Add(new PlannedBcdCommand($"bcdedit.exe {storePrefix}/set {loaderGuid} device \"ramdisk=[{wimDrive}]{wimRel},{sdiGuid}\"", AllowNonZeroExit: false));
        cmds.Add(new PlannedBcdCommand($"bcdedit.exe {storePrefix}/set {loaderGuid} osdevice \"ramdisk=[{wimDrive}]{wimRel},{sdiGuid}\"", AllowNonZeroExit: false));
        cmds.Add(new PlannedBcdCommand($"bcdedit.exe {storePrefix}/set {loaderGuid} path {winloadPath}", AllowNonZeroExit: false));
        cmds.Add(new PlannedBcdCommand($"bcdedit.exe {storePrefix}/set {loaderGuid} systemroot \\windows", AllowNonZeroExit: false));
        cmds.Add(new PlannedBcdCommand($"bcdedit.exe {storePrefix}/set {loaderGuid} detecthal yes", AllowNonZeroExit: false));
        cmds.Add(new PlannedBcdCommand($"bcdedit.exe {storePrefix}/set {loaderGuid} winpe yes", AllowNonZeroExit: false));
        cmds.Add(new PlannedBcdCommand($"bcdedit.exe {storePrefix}/set {loaderGuid} nx OptIn", AllowNonZeroExit: false));

        switch (request.BootMode)
        {
            case BcdBootMode.AddLast:
                cmds.Add(new PlannedBcdCommand($"bcdedit.exe {storePrefix}/displayorder {loaderGuid} /addlast", AllowNonZeroExit: false));
                break;
            case BcdBootMode.AddFirst:
                cmds.Add(new PlannedBcdCommand($"bcdedit.exe {storePrefix}/displayorder {loaderGuid} /addfirst", AllowNonZeroExit: false));
                break;
            case BcdBootMode.OneTimeBootSequence:
                cmds.Add(new PlannedBcdCommand($"bcdedit.exe {storePrefix}/displayorder {loaderGuid} /addlast", AllowNonZeroExit: false));
                cmds.Add(new PlannedBcdCommand($"bcdedit.exe {storePrefix}/bootsequence {loaderGuid}", AllowNonZeroExit: false));
                break;
            case BcdBootMode.SetDefault:
                cmds.Add(new PlannedBcdCommand($"bcdedit.exe {storePrefix}/displayorder {loaderGuid} /addfirst", AllowNonZeroExit: false));
                cmds.Add(new PlannedBcdCommand($"bcdedit.exe {storePrefix}/default {loaderGuid}", AllowNonZeroExit: false));
                break;
        }

        cmds.Add(new PlannedBcdCommand($"bcdedit.exe {storePrefix}/timeout {Math.Max(0, request.TimeoutSeconds)}", AllowNonZeroExit: false));
        return cmds;
    }

    private static string ResolveWinloadPath(BcdStoreSnapshot? snapshot)
    {
        if (snapshot is not null)
        {
            BcdEntry? bootMgr = snapshot.Entries.FirstOrDefault(e => string.Equals(e.Identifier, "{bootmgr}", StringComparison.OrdinalIgnoreCase));
            if (bootMgr is not null && !string.IsNullOrWhiteSpace(bootMgr.Path))
            {
                if (bootMgr.Path.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) ||
                    bootMgr.Path.Contains("bootmgr", StringComparison.OrdinalIgnoreCase) && !bootMgr.Path.Contains(".efi", StringComparison.OrdinalIgnoreCase))
                {
                    return "\\windows\\system32\\boot\\winload.exe";
                }

                if (bootMgr.Path.EndsWith(".efi", StringComparison.OrdinalIgnoreCase))
                {
                    return "\\windows\\system32\\boot\\winload.efi";
                }
            }
        }

        return Win32Interop.GetFirmwareMode() == FirmwareMode.LegacyBios
            ? "\\windows\\system32\\boot\\winload.exe"
            : "\\windows\\system32\\boot\\winload.efi";
    }

    private static bool ValidateRequest(
        WinPeProvisionRequest request,
        out string? blockingReason,
        out string wimDrive,
        out string wimRel,
        out string sdiDrive,
        out string sdiRel,
        out string loaderGuid,
        out string sdiGuid)
    {
        wimDrive = string.Empty;
        wimRel = string.Empty;
        sdiDrive = string.Empty;
        sdiRel = string.Empty;
        loaderGuid = string.Empty;
        sdiGuid = string.Empty;

        if (string.IsNullOrWhiteSpace(request.WimPath) || ContainsUnsafeCliChars(request.WimPath) || !File.Exists(request.WimPath))
        {
            blockingReason = $"WinPE WIM 文件不存在或路径非法: {request.WimPath}";
            return false;
        }

        if (string.IsNullOrWhiteSpace(request.SdiPath) || ContainsUnsafeCliChars(request.SdiPath) || !File.Exists(request.SdiPath))
        {
            blockingReason = $"boot.sdi 文件不存在或路径非法: {request.SdiPath}";
            return false;
        }

        if (!string.IsNullOrWhiteSpace(request.StorePath) && ContainsUnsafeCliChars(request.StorePath))
        {
            blockingReason = $"BCD 存储路径包含非法字符: {request.StorePath}";
            return false;
        }

        if (string.IsNullOrWhiteSpace(request.MenuLabel) || string.IsNullOrWhiteSpace(SanitizeQuotedLabel(request.MenuLabel, string.Empty)))
        {
            blockingReason = "BCD 菜单名称不能为空。";
            return false;
        }

        if (!TrySplitDriveAndRelative(request.WimPath, out wimDrive, out wimRel))
        {
            blockingReason = $"WinPE WIM 路径必须位于本地盘符上: {request.WimPath}";
            return false;
        }

        if (!TrySplitDriveAndRelative(request.SdiPath, out sdiDrive, out sdiRel))
        {
            blockingReason = $"SDI 路径必须位于本地盘符上: {request.SdiPath}";
            return false;
        }

        if (!TryNormalizeGuid(request.LoaderGuid, out loaderGuid))
        {
            blockingReason = $"无效的 Loader GUID: {request.LoaderGuid}";
            return false;
        }

        if (!TryNormalizeGuid(request.SdiGuid, out sdiGuid))
        {
            blockingReason = $"无效的 SDI GUID: {request.SdiGuid}";
            return false;
        }

        blockingReason = null;
        return true;
    }

    private static bool TrySplitDriveAndRelative(string filePath, out string drive, out string relative)
    {
        string full = Path.GetFullPath(filePath);
        string? root = Path.GetPathRoot(full);
        if (string.IsNullOrWhiteSpace(root) || root.Length < 2 || !char.IsLetter(root[0]) || root[1] != ':')
        {
            drive = string.Empty;
            relative = string.Empty;
            return false;
        }

        drive = $"{char.ToUpperInvariant(root[0])}:";
        relative = "\\" + full[root.Length..].TrimStart('\\');
        return true;
    }

    private static bool TryNormalizeGuid(string input, out string formatted)
    {
        if (Guid.TryParse(input?.Trim(), out Guid g))
        {
            formatted = g.ToString("B").ToLowerInvariant();
            return true;
        }

        formatted = string.Empty;
        return false;
    }

    private static string NormalizeGuid(string input) =>
        TryNormalizeGuid(input, out string formatted) ? formatted : input.Trim().ToLowerInvariant();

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

    private sealed record PlannedBcdCommand(string Command, bool AllowNonZeroExit, bool IsExportBackup = false);

    private static string StripExePrefix(string command, string exeName)
    {
        if (command.StartsWith(exeName, StringComparison.OrdinalIgnoreCase))
        {
            return command[exeName.Length..].TrimStart();
        }

        return command;
    }
}
