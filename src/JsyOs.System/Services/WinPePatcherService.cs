using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using JsyOs.Core.Abstractions;
using JsyOs.Core.Models;

namespace JsyOs.System.Services;

public sealed class WinPePatcherService(
    IProcessRunner runner,
    ILogService log,
    IExternalToolManager? toolManager = null) : IWinPePatcherService
{
    private const string ShortcutFileName = "JSYOS 一键装机与维护.lnk";
    private const string ShortcutCmdFallbackName = "JSYOS 一键装机与维护.cmd";

    private static readonly JsonSerializerOptions TaskJsonOptions = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase
    };

    public async Task<OperationPlan> PreviewPatchAsync(PePatchRequest request, CancellationToken ct = default)
    {
        var warnings = new List<string>();
        var targetPaths = new List<string>();
        var plannedCommands = new List<string>();

        if (!ValidateRequest(request, out string? blockingReason))
        {
            return new OperationPlan("WinPE Lossless Patch", false, true, plannedCommands, targetPaths, warnings, false, blockingReason);
        }

        string srcWim = Path.GetFullPath(request.SourceWimPath);
        string srcSdi = Path.GetFullPath(request.SourceSdiPath);
        string workspacePe = Path.GetFullPath(request.WorkspacePeDirectory);
        string agentExe = Path.GetFullPath(request.PeAgentExePath);

        string outWimName = string.IsNullOrWhiteSpace(request.OutputWimFileName)
            ? "jsyos_pe_patched.wim"
            : Path.GetFileName(request.OutputWimFileName);
        string destWim = Path.Combine(workspacePe, outWimName);
        string destSdi = Path.Combine(workspacePe, Path.GetFileName(srcSdi));

        if (string.Equals(srcWim, destWim, StringComparison.OrdinalIgnoreCase) ||
            IsProtectedSystemWinRePath(destWim))
        {
            return new OperationPlan(
                "WinPE Lossless Patch",
                false,
                true,
                plannedCommands,
                targetPaths,
                warnings,
                false,
                $"安全拦截: 输出 WIM 路径 {destWim} 不能覆盖原始 PE 文件或系统 Recovery\\WindowsRE 目录，请使用独立的 workspace\\pe 目标名。");
        }

        targetPaths.Add(destWim);
        targetPaths.Add(destSdi);

        plannedCommands.Add($"Copy-Item (ReadOnly-Safe) \"{srcWim}\" -> \"{destWim}\" (clear R/S/H attributes on copy only)");
        if (!string.Equals(srcSdi, destSdi, StringComparison.OrdinalIgnoreCase))
        {
            plannedCommands.Add($"Copy-Item \"{srcSdi}\" -> \"{destSdi}\" (clear R/S/H attributes on copy only)");
        }

        string? wimlib = await ResolveWimlibPathAsync(ct).ConfigureAwait(false);
        if (!string.IsNullOrWhiteSpace(wimlib))
        {
            plannedCommands.Add($"\"{wimlib}\" extract \"{destWim}\" 1 \"\\Windows\\System32\\winpeshl.ini\" --dest-dir=\"<stage>\" --no-acls");
            plannedCommands.Add($"Merge [LaunchApps] in winpeshl.ini (wpeinit.exe -> JsyOsPeAgent.exe -> preserved existing entries)");
            plannedCommands.Add($"\"{wimlib}\" update \"{destWim}\" 1 --command=\"add ... \\Windows\\System32\\JsyOsPeAgent.exe\" --command=\"add ... \\Windows\\System32\\winpeshl.ini\" --command=\"add ... \\Windows\\System32\\startnet.cmd\" --command=\"add ... \\Users\\Default\\Desktop\\{ShortcutFileName}\"");
        }
        else
        {
            string mountDir = Path.Combine(workspacePe, "mount_<id>");
            targetPaths.Add(mountDir);
            plannedCommands.Add($"Cleanup stale DISM mount points under \"{workspacePe}\" if present");
            plannedCommands.Add($"dism.exe /English /Mount-Wim /WimFile:\"{destWim}\" /Index:1 /MountDir:\"{mountDir}\"");
            plannedCommands.Add($"Copy \"{agentExe}\" -> \"{mountDir}\\Windows\\System32\\JsyOsPeAgent.exe\"");
            plannedCommands.Add($"Merge [LaunchApps] in \"{mountDir}\\Windows\\System32\\winpeshl.ini\" (wpeinit.exe -> JsyOsPeAgent.exe -> preserved existing entries)");
            plannedCommands.Add($"Write-File \"{mountDir}\\Windows\\System32\\startnet.cmd\"");
            plannedCommands.Add($"Create-Shortcut \"{mountDir}\\Users\\Default\\Desktop\\{ShortcutFileName}\" (+ .cmd fallback)");
            if (request.EmbeddedTaskManifest is not null)
            {
                plannedCommands.Add($"Write-File \"{mountDir}\\Windows\\System32\\jsyos_pe_task.json\"");
            }
            plannedCommands.Add($"dism.exe /English /Unmount-Wim /MountDir:\"{mountDir}\" /Commit");
            warnings.Add("未检测到 wimlib-imagex.exe，将回退使用 DISM /Mount-Wim 进行无损注入。");
        }

        return new OperationPlan(
            OperationName: "WinPE Lossless Patch",
            IsDestructive: false,
            DryRun: false,
            PlannedCommands: plannedCommands,
            TargetPaths: targetPaths,
            SafetyWarnings: warnings,
            CanExecute: true,
            BlockingReason: null);
    }

    public async Task<OperationResult> CopyAndInjectAsync(
        PePatchRequest request,
        bool dryRun,
        IProgress<OperationProgress>? progress = null,
        CancellationToken ct = default)
    {
        progress?.Report(new OperationProgress("校验无损 PE 注入参数", 5, "Validating source WIM, SDI, and JsyOsPeAgent.exe..."));
        OperationPlan plan = await PreviewPatchAsync(request, ct).ConfigureAwait(false);
        if (!plan.CanExecute)
        {
            return new OperationResult(false, plan.BlockingReason ?? "PE 注入参数校验失败。", Array.Empty<string>(), Array.Empty<string>(), plan.BlockingReason);
        }

        if (dryRun)
        {
            progress?.Report(new OperationProgress("模拟演练完成 (Dry-Run)", 100, "Planned lossless PE copy & injection without touching disk."));
            return new OperationResult(
                Success: true,
                Summary: $"[Dry-Run] 已规划无损复制与注入 {Path.GetFileName(request.SourceWimPath)} -> {Path.Combine(request.WorkspacePeDirectory, request.OutputWimFileName)}。",
                ExecutedCommands: plan.PlannedCommands,
                ProducedArtifacts: Array.Empty<string>());
        }

        string srcWim = Path.GetFullPath(request.SourceWimPath);
        string srcSdi = Path.GetFullPath(request.SourceSdiPath);
        string workspacePe = Path.GetFullPath(request.WorkspacePeDirectory);
        string agentExe = Path.GetFullPath(request.PeAgentExePath);
        string outWimName = string.IsNullOrWhiteSpace(request.OutputWimFileName)
            ? "jsyos_pe_patched.wim"
            : Path.GetFileName(request.OutputWimFileName);
        string destWim = Path.Combine(workspacePe, outWimName);
        string destSdi = Path.Combine(workspacePe, Path.GetFileName(srcSdi));

        var executed = new List<string>();
        var artifacts = new List<string>();

        Directory.CreateDirectory(workspacePe);

        progress?.Report(new OperationProgress("无损复制原始 PE 镜像到工作区", 15, $"Copying {Path.GetFileName(srcWim)} -> {destWim}..."));
        await CopyFileReadOnlySafeAsync(srcWim, destWim, ct).ConfigureAwait(false);
        ClearProtectedAttributes(destWim);
        executed.Add($"Copy \"{srcWim}\" -> \"{destWim}\" (cleared R/S/H on copy)");
        artifacts.Add(destWim);

        if (!string.Equals(srcSdi, destSdi, StringComparison.OrdinalIgnoreCase))
        {
            await CopyFileReadOnlySafeAsync(srcSdi, destSdi, ct).ConfigureAwait(false);
            ClearProtectedAttributes(destSdi);
            executed.Add($"Copy \"{srcSdi}\" -> \"{destSdi}\" (cleared R/S/H on copy)");
        }
        artifacts.Add(destSdi);

        string? wimlib = await ResolveWimlibPathAsync(ct).ConfigureAwait(false);
        if (!string.IsNullOrWhiteSpace(wimlib))
        {
            return await InjectViaWimlibAsync(wimlib, destWim, agentExe, workspacePe, request.EmbeddedTaskManifest, executed, artifacts, progress, ct).ConfigureAwait(false);
        }

        return await InjectViaDismAsync(destWim, agentExe, workspacePe, request.EmbeddedTaskManifest, executed, artifacts, progress, ct).ConfigureAwait(false);
    }

    public static string MergeWinpeshlIni(string? existingContent)
    {
        var preserved = new List<string>();
        if (!string.IsNullOrWhiteSpace(existingContent))
        {
            bool inLaunchApp = false;
            bool inLaunchApps = false;
            bool sawSectionHeader = false;

            foreach (string raw in existingContent.Split(new[] { "\r\n", "\n" }, StringSplitOptions.None))
            {
                string line = raw.Trim();
                if (string.IsNullOrWhiteSpace(line) || line.StartsWith(';') || line.StartsWith('#'))
                {
                    continue;
                }

                if (line.StartsWith('[') && line.EndsWith(']'))
                {
                    sawSectionHeader = true;
                    inLaunchApp = line.Equals("[LaunchApp]", StringComparison.OrdinalIgnoreCase);
                    inLaunchApps = line.Equals("[LaunchApps]", StringComparison.OrdinalIgnoreCase);
                    continue;
                }

                if (inLaunchApp)
                {
                    // [LaunchApp] (singular) uses AppPath=...; strip WinRE default recenv.exe only here.
                    string entry = line;
                    if (entry.StartsWith("AppPath=", StringComparison.OrdinalIgnoreCase))
                    {
                        entry = entry["AppPath=".Length..].Trim();
                    }

                    if (string.IsNullOrWhiteSpace(entry) ||
                        IsSameLaunchTarget(entry, "recenv.exe") ||
                        IsSameLaunchTarget(entry, "wpeinit.exe") ||
                        IsSameLaunchTarget(entry, "JsyOsPeAgent.exe"))
                    {
                        continue;
                    }

                    if (!preserved.Any(p => string.Equals(p, entry, StringComparison.OrdinalIgnoreCase)))
                    {
                        preserved.Add(entry);
                    }
                    continue;
                }

                if (inLaunchApps || !sawSectionHeader)
                {
                    if (IsSameLaunchTarget(line, "wpeinit.exe") ||
                        IsSameLaunchTarget(line, "JsyOsPeAgent.exe"))
                    {
                        continue;
                    }

                    if (!preserved.Any(p => string.Equals(p, line, StringComparison.OrdinalIgnoreCase)))
                    {
                        preserved.Add(line);
                    }
                }
            }
        }

        var lines = new List<string>
        {
            "[LaunchApps]",
            @"%SYSTEMROOT%\System32\wpeinit.exe",
            @"%SYSTEMROOT%\System32\JsyOsPeAgent.exe"
        };

        foreach (string entry in preserved)
        {
            lines.Add(entry);
        }

        if (!preserved.Any(p => IsSameLaunchTarget(p, "cmd.exe")))
        {
            lines.Add(@"%SYSTEMROOT%\System32\cmd.exe");
        }

        return string.Join("\r\n", lines) + "\r\n";
    }

    private async Task<OperationResult> InjectViaWimlibAsync(
        string wimlibPath,
        string destWim,
        string agentExe,
        string workspacePe,
        PeTaskManifest? taskManifest,
        List<string> executed,
        List<string> artifacts,
        IProgress<OperationProgress>? progress,
        CancellationToken ct)
    {
        string stageDir = Path.Combine(workspacePe, $"stage_{Guid.NewGuid():N}"[..14]);
        if (HasUnsafeWimlibPathChars(destWim) || HasUnsafeWimlibPathChars(agentExe) || HasUnsafeWimlibPathChars(stageDir))
        {
            return new OperationResult(false, "工作路径包含 wimlib 命令禁止的引号或换行字符。", executed, artifacts, "UnsafeWimlibPathChars");
        }
        Directory.CreateDirectory(stageDir);

        try
        {
            progress?.Report(new OperationProgress("检查现有 winpeshl.ini", 35, "Extracting existing winpeshl.ini if present..."));
            string extractArgs = $"extract \"{destWim}\" 1 \"\\Windows\\System32\\winpeshl.ini\" --dest-dir=\"{stageDir}\" --no-acls";
            ProcessResult extractRes = await runner.RunAsync(wimlibPath, extractArgs, useOemCodePage: false, ct: ct).ConfigureAwait(false);
            executed.Add($"{wimlibPath} {extractArgs}");

            string extractedIni = Path.Combine(stageDir, "winpeshl.ini");
            string? existingIni = extractRes.ExitCode == 0 && File.Exists(extractedIni)
                ? await File.ReadAllTextAsync(extractedIni, ct).ConfigureAwait(false)
                : null;

            string mergedIni = MergeWinpeshlIni(existingIni);
            await File.WriteAllTextAsync(extractedIni, mergedIni, new UTF8Encoding(false), ct).ConfigureAwait(false);

            string startnetStage = Path.Combine(stageDir, "startnet.cmd");
            await File.WriteAllTextAsync(startnetStage, BuildStartnetCmdContent(), new UTF8Encoding(false), ct).ConfigureAwait(false);

            string desktopCmdStage = Path.Combine(stageDir, ShortcutCmdFallbackName);
            await File.WriteAllTextAsync(desktopCmdStage, BuildDesktopFallbackCmdContent(), new UTF8Encoding(false), ct).ConfigureAwait(false);

            string desktopLnkStage = Path.Combine(stageDir, ShortcutFileName);
            bool lnkCreated = TryCreateAgentShortcut(desktopLnkStage);

            var cmdBuilder = new StringBuilder();
            cmdBuilder.Append($"update \"{destWim}\" 1 ");
            cmdBuilder.Append($"--command=\"add '{agentExe}' '\\Windows\\System32\\JsyOsPeAgent.exe'\" ");
            cmdBuilder.Append($"--command=\"add '{extractedIni}' '\\Windows\\System32\\winpeshl.ini'\" ");
            cmdBuilder.Append($"--command=\"add '{startnetStage}' '\\Windows\\System32\\startnet.cmd'\" ");
            cmdBuilder.Append($"--command=\"add '{desktopCmdStage}' '\\Users\\Default\\Desktop\\{ShortcutCmdFallbackName}'\"");

            if (lnkCreated && File.Exists(desktopLnkStage))
            {
                cmdBuilder.Append($" --command=\"add '{desktopLnkStage}' '\\Users\\Default\\Desktop\\{ShortcutFileName}'\"");
            }

            if (taskManifest is not null)
            {
                string taskPath = Path.Combine(stageDir, "jsyos_pe_task.json");
                string taskJson = JsonSerializer.Serialize(taskManifest, TaskJsonOptions);
                await File.WriteAllTextAsync(taskPath, taskJson, new UTF8Encoding(false), ct).ConfigureAwait(false);
                cmdBuilder.Append($" --command=\"add '{taskPath}' '\\Windows\\System32\\jsyos_pe_task.json'\"");
            }

            progress?.Report(new OperationProgress("使用 wimlib 无损注入 PE Agent", 65, "Updating copied WIM image..."));
            string updateArgs = cmdBuilder.ToString();
            ProcessResult updateRes = await runner.RunAsync(wimlibPath, updateArgs, useOemCodePage: false, ct: ct).ConfigureAwait(false);
            executed.Add($"{wimlibPath} {updateArgs}");

            if (updateRes.ExitCode != 0)
            {
                string detail = string.IsNullOrWhiteSpace(updateRes.StandardError) ? updateRes.StandardOutput : updateRes.StandardError;
                return new OperationResult(false, "wimlib 注入 PE 失败。", executed, artifacts, detail.Trim());
            }

            progress?.Report(new OperationProgress("完成", 100, "Lossless PE injection completed via wimlib."));
            return new OperationResult(true, $"已通过 wimlib 无损复制并注入 JsyOsPeAgent.exe 到 {destWim}。", executed, artifacts);
        }
        finally
        {
            TryDeleteDirectory(stageDir);
        }
    }

    private async Task<OperationResult> InjectViaDismAsync(
        string destWim,
        string agentExe,
        string workspacePe,
        PeTaskManifest? taskManifest,
        List<string> executed,
        List<string> artifacts,
        IProgress<OperationProgress>? progress,
        CancellationToken ct)
    {
        await CleanupStaleDismMountsAsync(workspacePe, executed, ct).ConfigureAwait(false);

        string mountDir = Path.Combine(workspacePe, $"mount_{Guid.NewGuid():N}"[..14]);
        Directory.CreateDirectory(mountDir);
        bool mounted = false;
        bool committed = false;

        try
        {
            progress?.Report(new OperationProgress("挂载复制后的 PE WIM", 30, $"Mounting {Path.GetFileName(destWim)} via DISM..."));
            string mountArgs = $"/English /Mount-Wim /WimFile:\"{destWim}\" /Index:1 /MountDir:\"{mountDir}\"";
            ProcessResult mountRes = await runner.RunAsync("dism.exe", mountArgs, useOemCodePage: false, ct: ct).ConfigureAwait(false);
            executed.Add($"dism.exe {mountArgs}");

            if (mountRes.ExitCode != 0)
            {
                string detail = string.IsNullOrWhiteSpace(mountRes.StandardError) ? mountRes.StandardOutput : mountRes.StandardError;
                return new OperationResult(false, "DISM 挂载 PE WIM 失败。", executed, artifacts, detail.Trim());
            }

            mounted = true;
            progress?.Report(new OperationProgress("注入 JsyOsPeAgent.exe 与 winpeshl.ini", 60, "Injecting agent, winpeshl.ini, startnet.cmd, and desktop shortcut..."));

            string sys32Dir = Path.Combine(mountDir, "Windows", "System32");
            Directory.CreateDirectory(sys32Dir);

            string destAgent = Path.Combine(sys32Dir, "JsyOsPeAgent.exe");
            File.Copy(agentExe, destAgent, overwrite: true);
            executed.Add($"Copy \"{agentExe}\" -> \"{destAgent}\"");

            string iniPath = Path.Combine(sys32Dir, "winpeshl.ini");
            string? existingIni = File.Exists(iniPath)
                ? await File.ReadAllTextAsync(iniPath, ct).ConfigureAwait(false)
                : null;
            string mergedIni = MergeWinpeshlIni(existingIni);
            await File.WriteAllTextAsync(iniPath, mergedIni, new UTF8Encoding(false), ct).ConfigureAwait(false);
            executed.Add($"Write-File \"{iniPath}\" (merged [LaunchApps])");

            string startnetPath = Path.Combine(sys32Dir, "startnet.cmd");
            await File.WriteAllTextAsync(startnetPath, BuildStartnetCmdContent(), new UTF8Encoding(false), ct).ConfigureAwait(false);
            executed.Add($"Write-File \"{startnetPath}\"");

            string defaultDesktopDir = Path.Combine(mountDir, "Users", "Default", "Desktop");
            Directory.CreateDirectory(defaultDesktopDir);

            string desktopCmdPath = Path.Combine(defaultDesktopDir, ShortcutCmdFallbackName);
            await File.WriteAllTextAsync(desktopCmdPath, BuildDesktopFallbackCmdContent(), new UTF8Encoding(false), ct).ConfigureAwait(false);
            executed.Add($"Write-File \"{desktopCmdPath}\"");

            string desktopLnkPath = Path.Combine(defaultDesktopDir, ShortcutFileName);
            if (TryCreateAgentShortcut(desktopLnkPath))
            {
                executed.Add($"Create-Shortcut \"{desktopLnkPath}\"");
            }

            if (taskManifest is not null)
            {
                string taskPath = Path.Combine(sys32Dir, "jsyos_pe_task.json");
                string taskJson = JsonSerializer.Serialize(taskManifest, TaskJsonOptions);
                await File.WriteAllTextAsync(taskPath, taskJson, new UTF8Encoding(false), ct).ConfigureAwait(false);
                executed.Add($"Write-File \"{taskPath}\"");
            }

            progress?.Report(new OperationProgress("提交并卸载 PE WIM", 85, "Committing changes to copied WIM..."));
            string commitArgs = $"/English /Unmount-Wim /MountDir:\"{mountDir}\" /Commit";
            ProcessResult commitRes = await runner.RunAsync("dism.exe", commitArgs, useOemCodePage: false, ct: ct).ConfigureAwait(false);
            executed.Add($"dism.exe {commitArgs}");

            if (commitRes.ExitCode != 0)
            {
                string detail = string.IsNullOrWhiteSpace(commitRes.StandardError) ? commitRes.StandardOutput : commitRes.StandardError;
                return new OperationResult(false, "DISM 提交卸载 PE WIM 失败。", executed, artifacts, detail.Trim());
            }

            committed = true;
            progress?.Report(new OperationProgress("完成", 100, "Lossless PE injection completed via DISM."));
            return new OperationResult(true, $"已通过 DISM 无损复制并注入 JsyOsPeAgent.exe 到 {destWim}。", executed, artifacts);
        }
        finally
        {
            if (!committed)
            {
                if (mounted)
                {
                    try
                    {
                        string discardArgs = $"/English /Unmount-Wim /MountDir:\"{mountDir}\" /Discard";
                        await runner.RunAsync("dism.exe", discardArgs, useOemCodePage: false, ct: CancellationToken.None).ConfigureAwait(false);
                        executed.Add($"dism.exe {discardArgs}");
                    }
                    catch (Exception ex)
                    {
                        log.Warn("WinPePatcherService", $"Failed to discard WIM mount {mountDir}: {ex.Message}");
                    }
                }

                try
                {
                    const string cleanupArgs = "/English /Cleanup-Mountpoints";
                    await runner.RunAsync("dism.exe", cleanupArgs, useOemCodePage: false, ct: CancellationToken.None).ConfigureAwait(false);
                    executed.Add($"dism.exe {cleanupArgs}");
                }
                catch (Exception ex)
                {
                    log.Warn("WinPePatcherService", $"Failed to cleanup DISM mountpoints: {ex.Message}");
                }
            }

            TryDeleteDirectory(mountDir);
        }
    }

    private async Task CleanupStaleDismMountsAsync(string workspacePe, List<string> executed, CancellationToken ct)
    {
        if (!Directory.Exists(workspacePe))
        {
            return;
        }

        string[] staleMountDirs;
        try
        {
            staleMountDirs = Directory.GetDirectories(workspacePe, "mount_*", SearchOption.TopDirectoryOnly);
        }
        catch (Exception ex)
        {
            log.Warn("WinPePatcherService", $"Unable to enumerate stale mount dirs in {workspacePe}: {ex.Message}");
            return;
        }

        if (staleMountDirs.Length == 0)
        {
            return;
        }

        foreach (string staleDir in staleMountDirs)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                string discardArgs = $"/English /Unmount-Wim /MountDir:\"{staleDir}\" /Discard";
                await runner.RunAsync("dism.exe", discardArgs, useOemCodePage: false, ct: ct).ConfigureAwait(false);
                executed.Add($"dism.exe {discardArgs}");
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                log.Warn("WinPePatcherService", $"Stale mount discard warning for {staleDir}: {ex.Message}");
            }
        }

        try
        {
            const string cleanupArgs = "/English /Cleanup-Mountpoints";
            await runner.RunAsync("dism.exe", cleanupArgs, useOemCodePage: false, ct: ct).ConfigureAwait(false);
            executed.Add($"dism.exe {cleanupArgs}");
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            log.Warn("WinPePatcherService", $"Cleanup-Mountpoints warning: {ex.Message}");
        }

        foreach (string staleDir in staleMountDirs)
        {
            TryDeleteDirectory(staleDir);
        }
    }

    private static string BuildStartnetCmdContent() =>
        "@echo off\r\nwpeinit\r\nstart \"\" \"%SYSTEMROOT%\\System32\\JsyOsPeAgent.exe\"\r\n";

    private static string BuildDesktopFallbackCmdContent() =>
        "@echo off\r\nstart \"\" \"%SYSTEMROOT%\\System32\\JsyOsPeAgent.exe\" --gui\r\n";

    private bool TryCreateAgentShortcut(string lnkPath)
    {
        try
        {
            string? dir = Path.GetDirectoryName(lnkPath);
            if (!string.IsNullOrEmpty(dir))
            {
                Directory.CreateDirectory(dir);
            }

            Type? shellType = Type.GetTypeFromProgID("WScript.Shell");
            if (shellType is null)
            {
                return false;
            }

            object? shell = Activator.CreateInstance(shellType);
            if (shell is null)
            {
                return false;
            }

            object? shortcut = shellType.InvokeMember(
                "CreateShortcut",
                global::System.Reflection.BindingFlags.InvokeMethod,
                null,
                shell,
                new object[] { lnkPath });

            if (shortcut is null)
            {
                return false;
            }

            Type scType = shortcut.GetType();
            scType.InvokeMember("TargetPath", global::System.Reflection.BindingFlags.SetProperty, null, shortcut, new object[] { @"%SYSTEMROOT%\System32\JsyOsPeAgent.exe" });
            scType.InvokeMember("Arguments", global::System.Reflection.BindingFlags.SetProperty, null, shortcut, new object[] { "--gui" });
            scType.InvokeMember("WorkingDirectory", global::System.Reflection.BindingFlags.SetProperty, null, shortcut, new object[] { @"%SYSTEMROOT%\System32" });
            scType.InvokeMember("Description", global::System.Reflection.BindingFlags.SetProperty, null, shortcut, new object[] { "JSYOS 一键装机与维护工具" });
            scType.InvokeMember("IconLocation", global::System.Reflection.BindingFlags.SetProperty, null, shortcut, new object[] { @"%SYSTEMROOT%\System32\JsyOsPeAgent.exe,0" });
            scType.InvokeMember("Save", global::System.Reflection.BindingFlags.InvokeMethod, null, shortcut, null);

            if (Marshal.IsComObject(shortcut)) Marshal.ReleaseComObject(shortcut);
            if (Marshal.IsComObject(shell)) Marshal.ReleaseComObject(shell);
            return File.Exists(lnkPath);
        }
        catch (Exception ex)
        {
            log.Warn("WinPePatcherService", $"Failed to create Windows shortcut {lnkPath}: {ex.Message}");
            return false;
        }
    }

    private static bool IsProtectedSystemWinRePath(string path)
    {
        try
        {
            string full = Path.GetFullPath(path);
            return full.Contains(@"\Recovery\WindowsRE\", StringComparison.OrdinalIgnoreCase);
        }
        catch
        {
            return false;
        }
    }

    private async Task<string?> ResolveWimlibPathAsync(CancellationToken ct)
    {
        if (toolManager is not null)
        {
            try
            {
                ExternalToolStatus status = await toolManager.DetectToolAsync(ExternalToolKind.WimlibImagex, ct).ConfigureAwait(false);
                if (status.IsAvailable && !string.IsNullOrWhiteSpace(status.ResolvedPath))
                {
                    return status.ResolvedPath;
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                log.Warn("WinPePatcherService", $"Tool detection failed: {ex.Message}");
            }
        }

        string[] candidates =
        {
            Path.Combine(AppPaths.ToolsDir, "wimlib-imagex.exe"),
            Path.Combine(AppPaths.ToolsDir, "wimlib", "wimlib-imagex.exe"),
            Path.Combine(AppContext.BaseDirectory, "wimlib-imagex.exe")
        };

        return candidates.FirstOrDefault(File.Exists);
    }

    private static bool ValidateRequest(PePatchRequest request, out string? blockingReason)
    {
        if (string.IsNullOrWhiteSpace(request.SourceWimPath) || HasUnsafeWimlibPathChars(request.SourceWimPath) || !File.Exists(request.SourceWimPath))
        {
            blockingReason = $"源 PE WIM 文件不存在或包含非法字符: {request.SourceWimPath}";
            return false;
        }

        if (string.IsNullOrWhiteSpace(request.SourceSdiPath) || HasUnsafeWimlibPathChars(request.SourceSdiPath) || !File.Exists(request.SourceSdiPath))
        {
            blockingReason = $"源 SDI 文件不存在或包含非法字符: {request.SourceSdiPath}";
            return false;
        }

        if (string.IsNullOrWhiteSpace(request.PeAgentExePath) || HasUnsafeWimlibPathChars(request.PeAgentExePath) || !File.Exists(request.PeAgentExePath))
        {
            blockingReason = $"JsyOsPeAgent.exe 不存在或包含非法字符: {request.PeAgentExePath}";
            return false;
        }

        if (string.IsNullOrWhiteSpace(request.WorkspacePeDirectory) || HasUnsafeWimlibPathChars(request.WorkspacePeDirectory))
        {
            blockingReason = "未指定 Workspace PE 输出目录或目录包含非法字符。";
            return false;
        }

        if (!string.IsNullOrWhiteSpace(request.OutputWimFileName))
        {
            string trimmedOut = request.OutputWimFileName.Trim();
            if (HasUnsafeWimlibPathChars(trimmedOut) ||
                trimmedOut.Contains('\\') ||
                trimmedOut.Contains('/') ||
                trimmedOut.Contains("..", StringComparison.Ordinal) ||
                !string.Equals(Path.GetFileName(trimmedOut), trimmedOut, StringComparison.Ordinal))
            {
                blockingReason = $"输出 WIM 文件名非法: {request.OutputWimFileName}";
                return false;
            }
        }

        blockingReason = null;
        return true;
    }

    private static bool HasUnsafeWimlibPathChars(string path) =>
        path.IndexOfAny(new[] { '\'', '"', '\r', '\n', '\0' }) >= 0;

    private static bool IsSameLaunchTarget(string entryLine, string exeFileName)
    {
        string trimmed = entryLine.Trim();
        string firstToken;
        if (trimmed.StartsWith('"'))
        {
            int endQuote = trimmed.IndexOf('"', 1);
            firstToken = endQuote > 1 ? trimmed[1..endQuote] : trimmed.Trim('"');
        }
        else
        {
            int sep = trimmed.IndexOfAny(new[] { ',', ' ', '\t' });
            firstToken = sep >= 0 ? trimmed[..sep] : trimmed;
        }

        firstToken = firstToken.Trim().Trim('"');
        return firstToken.EndsWith("\\" + exeFileName, StringComparison.OrdinalIgnoreCase) ||
               string.Equals(firstToken, exeFileName, StringComparison.OrdinalIgnoreCase);
    }

    private static async Task CopyFileReadOnlySafeAsync(string src, string dst, CancellationToken ct)
    {
        if (File.Exists(dst))
        {
            ClearProtectedAttributes(dst);
        }

        await using var srcStream = new FileStream(src, FileMode.Open, FileAccess.Read, FileShare.Read, 1024 * 1024, useAsync: true);
        await using var dstStream = new FileStream(dst, FileMode.Create, FileAccess.Write, FileShare.None, 1024 * 1024, useAsync: true);
        await srcStream.CopyToAsync(dstStream, ct).ConfigureAwait(false);
    }

    private static void ClearProtectedAttributes(string filePath)
    {
        try
        {
            FileAttributes attrs = File.GetAttributes(filePath);
            FileAttributes cleaned = attrs & ~(FileAttributes.ReadOnly | FileAttributes.System | FileAttributes.Hidden);
            if (cleaned != attrs)
            {
                File.SetAttributes(filePath, cleaned == 0 ? FileAttributes.Normal : cleaned);
            }
        }
        catch
        {
            // Best effort attribute cleanup on copied workspace file.
        }
    }

    private static void TryDeleteDirectory(string dir)
    {
        try
        {
            if (Directory.Exists(dir))
            {
                Directory.Delete(dir, recursive: true);
            }
        }
        catch
        {
            // Best effort cleanup.
        }
    }
}
