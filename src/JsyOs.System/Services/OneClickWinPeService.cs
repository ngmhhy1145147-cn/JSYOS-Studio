using System.Diagnostics;
using System.Text;
using JsyOs.Core.Abstractions;
using JsyOs.Core.Models;

namespace JsyOs.System.Services;

public sealed class OneClickWinPeService(
    IWinPeAcquisitionService acquisitionService,
    IWinPePatcherService patcherService,
    IWinPeService winPeService,
    IPowerService powerService,
    ILogService log,
    IProcessRunner? runner = null) : IOneClickWinPeService
{
    public const string DefaultLoaderGuid = "{0db61bc1-4b2f-4c2e-b2c2-282841c096b4}";
    public const string DefaultSdiGuid = "{97f54654-9745-4b9c-aeab-907558fe1510}";
    private const string PatchedWimFileName = "jsyos_pe_patched.wim";
    private const string ManifestStateClean = "clean";
    private const string ManifestStateEmbedded = "embedded";

    public async Task<OperationPlan> PreviewEnterWinPeAsync(OneClickWinPeRequest request, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);

        var warnings = new List<string>();
        var targetPaths = new List<string>();
        var plannedCommands = new List<string>();

        if (string.IsNullOrWhiteSpace(request.WorkspaceDirectory))
        {
            return Blocked("One-Click Enter WinPE", "未指定工作区目录 (WorkspaceDirectory)。");
        }

        if (string.IsNullOrWhiteSpace(request.PeAgentExePath) || !File.Exists(request.PeAgentExePath))
        {
            return Blocked("One-Click Enter WinPE", $"未找到 JsyOsPeAgent.exe: {request.PeAgentExePath}");
        }

        if (string.IsNullOrWhiteSpace(request.MenuLabel))
        {
            return Blocked("One-Click Enter WinPE", "BCD 启动菜单标题不能为空。");
        }

        string workspacePeDir = Path.Combine(Path.GetFullPath(request.WorkspaceDirectory), "pe");
        string patchedWim = Path.Combine(workspacePeDir, PatchedWimFileName);
        string patchedSdi = Path.Combine(workspacePeDir, "boot.sdi");

        targetPaths.Add(patchedWim);
        targetPaths.Add(patchedSdi);

        bool needsBuild = await NeedsRebuildAsync(request, patchedWim, patchedSdi, ct).ConfigureAwait(false);
        if (needsBuild)
        {
            (string? baseWim, string? baseSdi, string sourceLabel) = await FindExistingBasePeAsync(workspacePeDir, ct).ConfigureAwait(false);
            if (string.IsNullOrWhiteSpace(baseWim) || string.IsNullOrWhiteSpace(baseSdi))
            {
                plannedCommands.Add($"DeriveFromLocalWinReAsync -> \"{Path.Combine(workspacePeDir, "Winre_jsyos.wim")}\" + \"boot.sdi\"");
                warnings.Add("工作区尚未生成定制 WinPE，将自动从本机 WinRE 无损派生并注入 JsyOsPeAgent.exe。");
            }
            else
            {
                plannedCommands.Add($"Use Base WinPE ({sourceLabel}): \"{baseWim}\" + \"{baseSdi}\"");
                OperationPlan patchPlan = await patcherService.PreviewPatchAsync(
                    new PePatchRequest(baseWim, baseSdi, workspacePeDir, request.PeAgentExePath, request.EmbeddedTaskManifest, PatchedWimFileName),
                    ct).ConfigureAwait(false);
                if (!patchPlan.CanExecute)
                {
                    return Blocked("One-Click Enter WinPE", patchPlan.BlockingReason ?? "WinPE 注入预览失败。");
                }

                plannedCommands.AddRange(patchPlan.PlannedCommands);
                warnings.AddRange(patchPlan.SafetyWarnings);
            }
        }
        else
        {
            plannedCommands.Add($"Reuse up-to-date custom WinPE: \"{patchedWim}\"");
        }

        plannedCommands.Add($"bcdedit.exe /create {DefaultSdiGuid} /d \"{request.MenuLabel}\" /device");
        plannedCommands.Add($"bcdedit.exe /create {DefaultLoaderGuid} /d \"{request.MenuLabel}\" /application OSLOADER");
        plannedCommands.Add($"bcdedit.exe /displayorder {DefaultLoaderGuid} /addlast");
        plannedCommands.Add($"bcdedit.exe /bootsequence {DefaultLoaderGuid}");

        if (request.RebootImmediately)
        {
            plannedCommands.Add("shutdown.exe /r /t 0 /c \"JSYOS 正在重启进入 WinPE 维护系统\"");
            warnings.Add("确认执行后将写入一次性 /bootsequence 引导并立即重启电脑进入 JSYOS WinPE。");
        }

        return new OperationPlan(
            OperationName: "One-Click Enter WinPE",
            IsDestructive: true,
            DryRun: false,
            PlannedCommands: plannedCommands,
            TargetPaths: targetPaths,
            SafetyWarnings: warnings,
            CanExecute: true,
            BlockingReason: null);
    }

    public async Task<OperationResult> EnterWinPeAsync(
        OneClickWinPeRequest request,
        bool dryRun,
        IProgress<OperationProgress>? progress = null,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);

        progress?.Report(new OperationProgress("检查定制 WinPE 与引导配置", 5, "Validating one-click WinPE request..."));
        OperationPlan plan = await PreviewEnterWinPeAsync(request, ct).ConfigureAwait(false);
        if (!plan.CanExecute)
        {
            return new OperationResult(false, plan.BlockingReason ?? "一键进入 WinPE 参数校验失败。", Array.Empty<string>(), Array.Empty<string>(), plan.BlockingReason);
        }

        if (dryRun)
        {
            progress?.Report(new OperationProgress("模拟演练完成 (Dry-Run)", 100, "One-click WinPE dry-run plan ready."));
            return new OperationResult(
                Success: true,
                Summary: $"[Dry-Run] 已规划一键制作定制 WinPE 并写入一次性 /bootsequence 引导（未修改 BCD 或重启）。",
                ExecutedCommands: plan.PlannedCommands,
                ProducedArtifacts: Array.Empty<string>());
        }

        string workspacePeDir = Path.Combine(Path.GetFullPath(request.WorkspaceDirectory), "pe");
        Directory.CreateDirectory(workspacePeDir);

        string patchedWim = Path.Combine(workspacePeDir, PatchedWimFileName);
        string patchedSdi = Path.Combine(workspacePeDir, "boot.sdi");

        var executed = new List<string>();
        var artifacts = new List<string>();

        string stateFile = GetManifestStatePath(patchedWim);

        if (await NeedsRebuildAsync(request, patchedWim, patchedSdi, ct).ConfigureAwait(false))
        {
            progress?.Report(new OperationProgress("定位基础 WinPE 镜像", 15, "Resolving base WinPE WIM/SDI..."));
            (string? baseWim, string? baseSdi, _) = await FindExistingBasePeAsync(workspacePeDir, ct).ConfigureAwait(false);

            bool shouldDeriveWinRe = string.IsNullOrWhiteSpace(baseWim) ||
                                     string.IsNullOrWhiteSpace(baseSdi) ||
                                     baseWim.Contains(@"\Recovery\WindowsRE\", StringComparison.OrdinalIgnoreCase);

            if (shouldDeriveWinRe)
            {
                progress?.Report(new OperationProgress("从本机 WinRE 无损派生基础 PE", 22, "Deriving clean Winre_jsyos.wim copy to workspace\\pe..."));
                OperationResult deriveRes = await acquisitionService.DeriveFromLocalWinReAsync(workspacePeDir, ct).ConfigureAwait(false);
                executed.AddRange(deriveRes.ExecutedCommands);
                artifacts.AddRange(deriveRes.ProducedArtifacts);

                if (deriveRes.Success)
                {
                    string derivedWim = Path.Combine(workspacePeDir, "Winre_jsyos.wim");
                    string derivedSdi = Path.Combine(workspacePeDir, "boot.sdi");
                    if (File.Exists(derivedWim) && File.Exists(derivedSdi))
                    {
                        baseWim = derivedWim;
                        baseSdi = derivedSdi;
                    }
                }
                else if (string.IsNullOrWhiteSpace(baseWim) || string.IsNullOrWhiteSpace(baseSdi))
                {
                    return new OperationResult(
                        false,
                        $"自动准备基础 WinPE 失败: {deriveRes.Summary}",
                        executed,
                        artifacts,
                        deriveRes.ErrorDetail);
                }
            }

            if (string.IsNullOrWhiteSpace(baseWim) || string.IsNullOrWhiteSpace(baseSdi))
            {
                return new OperationResult(false, "未能找到有效的 WinPE WIM 与 boot.sdi 基础镜像。", executed, artifacts, "BaseWinPeNotFound");
            }

            progress?.Report(new OperationProgress("注入 JSYOS WinPE 图形安装器", 40, $"Patching {PatchedWimFileName} with JsyOsPeAgent.exe..."));
            var patchRequest = new PePatchRequest(
                SourceWimPath: baseWim,
                SourceSdiPath: baseSdi,
                WorkspacePeDirectory: workspacePeDir,
                PeAgentExePath: request.PeAgentExePath,
                EmbeddedTaskManifest: request.EmbeddedTaskManifest,
                OutputWimFileName: PatchedWimFileName);

            OperationResult patchRes = await patcherService.CopyAndInjectAsync(patchRequest, dryRun: false, progress, ct).ConfigureAwait(false);
            executed.AddRange(patchRes.ExecutedCommands);
            artifacts.AddRange(patchRes.ProducedArtifacts);

            if (!patchRes.Success)
            {
                return new OperationResult(
                    false,
                    $"定制 WinPE 注入失败: {patchRes.Summary}",
                    executed,
                    artifacts,
                    patchRes.ErrorDetail);
            }

            string stateValue = request.EmbeddedTaskManifest is not null ? ManifestStateEmbedded : ManifestStateClean;
            await File.WriteAllTextAsync(stateFile, stateValue, new UTF8Encoding(false), ct).ConfigureAwait(false);
            artifacts.Add(stateFile);
        }
        else
        {
            log.Info("OneClickWinPeService", $"Reusing existing up-to-date patched WinPE: {patchedWim}");
            artifacts.Add(patchedWim);
            artifacts.Add(patchedSdi);
        }

        if (!File.Exists(patchedSdi))
        {
            string? fallbackSdi = Directory.EnumerateFiles(workspacePeDir, "*.sdi", SearchOption.TopDirectoryOnly).FirstOrDefault();
            if (!string.IsNullOrEmpty(fallbackSdi))
            {
                patchedSdi = fallbackSdi;
            }
        }

        progress?.Report(new OperationProgress("写入一次性 WinPE BCD 引导 (/bootsequence)", 80, "Provisioning BCD /bootsequence..."));
        var bcdRequest = new WinPeProvisionRequest(
            WimPath: patchedWim,
            SdiPath: patchedSdi,
            MenuLabel: request.MenuLabel,
            TimeoutSeconds: Math.Max(0, request.TimeoutSeconds),
            BootMode: BcdBootMode.OneTimeBootSequence,
            LoaderGuid: DefaultLoaderGuid,
            SdiGuid: DefaultSdiGuid);

        OperationResult bcdRes = await winPeService.ProvisionAsync(bcdRequest, dryRun: false, progress, ct).ConfigureAwait(false);
        executed.AddRange(bcdRes.ExecutedCommands);
        artifacts.AddRange(bcdRes.ProducedArtifacts);

        if (!bcdRes.Success)
        {
            return new OperationResult(
                false,
                $"写入 WinPE BCD 引导失败: {bcdRes.Summary}",
                executed,
                artifacts,
                bcdRes.ErrorDetail);
        }

        if (request.RebootImmediately)
        {
            progress?.Report(new OperationProgress("正在重启进入 WinPE", 98, "Triggering system reboot into WinPE..."));
            ProcessResult rebootRes = await powerService.RebootNowAsync(false, "JSYOS 正在重启进入 WinPE 维护系统", ct).ConfigureAwait(false);
            executed.Add("shutdown.exe /r /t 0 /c \"JSYOS 正在重启进入 WinPE 维护系统\"");

            if (rebootRes.ExitCode != 0)
            {
                string detail = string.IsNullOrWhiteSpace(rebootRes.StandardError) ? rebootRes.StandardOutput : rebootRes.StandardError;
                return new OperationResult(
                    false,
                    "WinPE BCD 引导已写入，但触发重启失败，请手动重启电脑。",
                    executed,
                    artifacts,
                    detail.Trim());
            }
        }

        progress?.Report(new OperationProgress("完成", 100, "One-click WinPE entry ready."));
        return new OperationResult(
            true,
            request.RebootImmediately
                ? $"已准备定制 WinPE ({patchedWim})、设置一次性 /bootsequence 并触发重启。"
                : $"已准备定制 WinPE ({patchedWim}) 并写入一次性 /bootsequence 引导，重启后将直接进入 JSYOS WinPE。",
            executed,
            artifacts);
    }

    private static string GetManifestStatePath(string patchedWim) => patchedWim + ".manifest.state";

    private async Task<bool> NeedsRebuildAsync(
        OneClickWinPeRequest request,
        string patchedWim,
        string patchedSdi,
        CancellationToken ct)
    {
        if (request.ForceRebuildPatchedPe || request.EmbeddedTaskManifest is not null)
        {
            return true;
        }

        if (!File.Exists(patchedWim) || !File.Exists(patchedSdi))
        {
            return true;
        }

        try
        {
            var wimInfo = new FileInfo(patchedWim);
            var sdiInfo = new FileInfo(patchedSdi);
            if (wimInfo.Length == 0 || sdiInfo.Length == 0)
            {
                return true;
            }

            if (File.Exists(request.PeAgentExePath) &&
                File.GetLastWriteTimeUtc(request.PeAgentExePath) > wimInfo.LastWriteTimeUtc)
            {
                return true;
            }

            // request.EmbeddedTaskManifest is null here: ensure we never reuse a WIM that contains a stale embedded task.
            string stateFile = GetManifestStatePath(patchedWim);
            if (File.Exists(stateFile))
            {
                string state = (await File.ReadAllTextAsync(stateFile, ct).ConfigureAwait(false)).Trim();
                return !string.Equals(state, ManifestStateClean, StringComparison.OrdinalIgnoreCase);
            }

            // Sidecar missing: inspect WIM contents with 7z.exe if available.
            string? sevenZip = ResolveSevenZipPath();
            if (!string.IsNullOrWhiteSpace(sevenZip))
            {
                string listArgs = $"l \"{patchedWim}\"";
                ProcessResult listRes = runner is not null
                    ? await runner.RunAsync(sevenZip, listArgs, useOemCodePage: false, ct: ct).ConfigureAwait(false)
                    : await RunSimpleProcessAsync(sevenZip, listArgs, ct).ConfigureAwait(false);

                if (listRes.ExitCode == 0)
                {
                    bool hasEmbeddedTask = listRes.StandardOutput.Contains("jsyos_pe_task.json", StringComparison.OrdinalIgnoreCase);
                    return hasEmbeddedTask;
                }
            }

            // Without sidecar or reliable WIM listing, rebuild cleanly rather than risking a stale embedded task.
            return true;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            log.Warn("OneClickWinPeService", $"NeedsRebuildAsync fallback to rebuild: {ex.Message}");
            return true;
        }
    }

    private static string? ResolveSevenZipPath()
    {
        string[] candidates =
        {
            Path.Combine(AppPaths.ToolsDir, "7z.exe"),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "7-Zip", "7z.exe"),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86), "7-Zip", "7z.exe")
        };

        foreach (string cand in candidates)
        {
            if (File.Exists(cand))
            {
                return cand;
            }
        }

        string? pathEnv = Environment.GetEnvironmentVariable("PATH");
        if (!string.IsNullOrWhiteSpace(pathEnv))
        {
            foreach (string dir in pathEnv.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
            {
                try
                {
                    string cand = Path.Combine(dir.Trim(), "7z.exe");
                    if (File.Exists(cand))
                    {
                        return cand;
                    }
                }
                catch
                {
                    // Ignore malformed PATH entry.
                }
            }
        }

        return null;
    }

    private static async Task<ProcessResult> RunSimpleProcessAsync(string exePath, string arguments, CancellationToken ct)
    {
        using var proc = new Process
        {
            StartInfo = new ProcessStartInfo
            {
                FileName = exePath,
                Arguments = arguments,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true
            }
        };

        proc.Start();
        Task<string> stdoutTask = proc.StandardOutput.ReadToEndAsync(ct);
        Task<string> stderrTask = proc.StandardError.ReadToEndAsync(ct);
        await proc.WaitForExitAsync(ct).ConfigureAwait(false);
        return new ProcessResult(proc.ExitCode, await stdoutTask.ConfigureAwait(false), await stderrTask.ConfigureAwait(false));
    }

    private async Task<(string? WimPath, string? SdiPath, string Label)> FindExistingBasePeAsync(string workspacePeDir, CancellationToken ct)
    {
        string localDerived = Path.Combine(workspacePeDir, "Winre_jsyos.wim");
        string localSdi = Path.Combine(workspacePeDir, "boot.sdi");
        if (File.Exists(localDerived) && File.Exists(localSdi))
        {
            return (localDerived, localSdi, "Workspace WinRE");
        }

        try
        {
            IReadOnlyList<(string WimPath, string SdiPath, string Label)> discovered =
                await winPeService.DiscoverLocalPeAssetsAsync(ct).ConfigureAwait(false);

            foreach (var item in discovered)
            {
                if (!Path.GetFileName(item.WimPath).Equals(PatchedWimFileName, StringComparison.OrdinalIgnoreCase) &&
                    File.Exists(item.WimPath) &&
                    File.Exists(item.SdiPath))
                {
                    return item;
                }
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            log.Warn("OneClickWinPeService", $"DiscoverLocalPeAssetsAsync warning: {ex.Message}");
        }

        return (null, null, string.Empty);
    }

    private static OperationPlan Blocked(string name, string reason) =>
        new(name, IsDestructive: true, DryRun: true, Array.Empty<string>(), Array.Empty<string>(), Array.Empty<string>(), CanExecute: false, BlockingReason: reason);
}
