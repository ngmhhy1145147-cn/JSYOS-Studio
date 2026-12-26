using System.Diagnostics;
using JsyOs.Core.Abstractions;
using JsyOs.Core.Models;

namespace JsyOs.System.Services;

public sealed class QemuPreviewService(
    IExternalToolManager toolManager,
    ISettingsService settingsService,
    ILogService log) : IQemuPreviewService
{
    public async Task<OperationPlan> PreviewLaunchAsync(QemuPreviewRequest request, CancellationToken ct = default)
    {
        var warnings = new List<string>();
        var targetPaths = new List<string>();

        bool hasFile = !string.IsNullOrWhiteSpace(request.IsoOrWimPath);
        bool hasUsb = request.UsbPhysicalDiskNumber.HasValue;

        if (!hasFile && !hasUsb)
        {
            return new OperationPlan(
                OperationName: "QEMU Preview Launch",
                IsDestructive: false,
                DryRun: true,
                PlannedCommands: Array.Empty<string>(),
                TargetPaths: targetPaths,
                SafetyWarnings: warnings,
                CanExecute: false,
                BlockingReason: "请指定要预览的 ISO/镜像文件路径或 USB 物理磁盘号。");
        }

        if (hasFile)
        {
            string fullIso = Path.GetFullPath(request.IsoOrWimPath!);
            if (!File.Exists(fullIso))
            {
                return new OperationPlan(
                    OperationName: "QEMU Preview Launch",
                    IsDestructive: false,
                    DryRun: true,
                    PlannedCommands: Array.Empty<string>(),
                    TargetPaths: new[] { fullIso },
                    SafetyWarnings: warnings,
                    CanExecute: false,
                    BlockingReason: $"待预览的镜像文件不存在: {fullIso}");
            }

            targetPaths.Add(fullIso);
            if (fullIso.EndsWith(".wim", StringComparison.OrdinalIgnoreCase) ||
                fullIso.EndsWith(".esd", StringComparison.OrdinalIgnoreCase))
            {
                warnings.Add("QEMU 无法直接引导裸 WIM/ESD 文件；建议使用封装后的可启动 WinPE ISO 或已制作完成的 USB 启动盘。");
            }
        }

        if (hasUsb)
        {
            if (request.UsbPhysicalDiskNumber!.Value < 0)
            {
                return new OperationPlan(
                    OperationName: "QEMU Preview Launch",
                    IsDestructive: false,
                    DryRun: true,
                    PlannedCommands: Array.Empty<string>(),
                    TargetPaths: targetPaths,
                    SafetyWarnings: warnings,
                    CanExecute: false,
                    BlockingReason: $"无效的 USB 物理磁盘号: {request.UsbPhysicalDiskNumber.Value}");
            }

            targetPaths.Add($@"\\.\PhysicalDrive{request.UsbPhysicalDiskNumber.Value}");
            warnings.Add("QEMU 将以 -snapshot 只读快照模式挂载物理磁盘（所有虚拟机内写入均在临时快照中丢弃，不会写回实际 U 盘）。");
        }

        ExternalToolStatus qemu = await toolManager.DetectToolAsync(ExternalToolKind.QemuSystemX86_64, ct).ConfigureAwait(false);
        string qemuExe = qemu.IsAvailable && !string.IsNullOrWhiteSpace(qemu.ResolvedPath)
            ? qemu.ResolvedPath
            : "qemu-system-x86_64.exe";

        string? resolvedOvmf = ResolveOvmfCodePath(request, qemu.ResolvedPath);
        if (request.UseUefiOvmf)
        {
            if (!string.IsNullOrWhiteSpace(request.OvmfCodePath) && !File.Exists(request.OvmfCodePath))
            {
                return new OperationPlan(
                    OperationName: "QEMU Preview Launch",
                    IsDestructive: false,
                    DryRun: true,
                    PlannedCommands: Array.Empty<string>(),
                    TargetPaths: targetPaths,
                    SafetyWarnings: warnings,
                    CanExecute: false,
                    BlockingReason: $"指定的 OVMF UEFI 固件文件不存在: {request.OvmfCodePath}");
            }

            if (resolvedOvmf is null)
            {
                warnings.Add("未找到 OVMF UEFI 固件文件 (OVMF_CODE.fd / edk2-x86_64-code.fd)，将回退到 QEMU 默认 BIOS 引导。");
            }
            else
            {
                targetPaths.Add(resolvedOvmf);
            }
        }

        string args = BuildQemuArguments(request, resolvedOvmf);
        string tmpDir = Path.Combine(AppPaths.DefaultWorkspaceDir, "tmp");
        var commands = new[]
        {
            $"SET TEMP={tmpDir}; SET TMP={tmpDir}",
            $"\"{qemuExe}\" {args}"
        };

        if (!qemu.IsAvailable)
        {
            return new OperationPlan(
                OperationName: "QEMU Preview Launch",
                IsDestructive: false,
                DryRun: true,
                PlannedCommands: commands,
                TargetPaths: targetPaths,
                SafetyWarnings: warnings,
                CanExecute: false,
                BlockingReason: $"未检测到 qemu-system-x86_64.exe。请从 {qemu.DownloadGuidanceUrl} 下载安装，或将便携版放入 {AppPaths.ToolsDir}\\qemu\\ 并在设置中配置路径。");
        }

        return new OperationPlan(
            OperationName: "QEMU Preview Launch",
            IsDestructive: false,
            DryRun: false,
            PlannedCommands: commands,
            TargetPaths: targetPaths,
            SafetyWarnings: warnings,
            CanExecute: true,
            BlockingReason: null);
    }

    public async Task<OperationResult> LaunchAsync(QemuPreviewRequest request, bool dryRun, CancellationToken ct = default)
    {
        OperationPlan plan = await PreviewLaunchAsync(request, ct).ConfigureAwait(false);
        if (!plan.CanExecute)
        {
            return new OperationResult(
                Success: false,
                Summary: plan.BlockingReason ?? "QEMU 预览校验失败。",
                ExecutedCommands: plan.PlannedCommands,
                ProducedArtifacts: Array.Empty<string>(),
                ErrorDetail: plan.BlockingReason);
        }

        if (dryRun)
        {
            log.Info("QemuPreviewService", $"[Dry-Run] Planned QEMU command: {string.Join(" | ", plan.PlannedCommands)}");
            return new OperationResult(
                Success: true,
                Summary: "[Dry-Run] 已规划 QEMU 虚拟机启动参数（-snapshot 快照模式，TEMP/TMP 重定向至工作区）。",
                ExecutedCommands: plan.PlannedCommands,
                ProducedArtifacts: Array.Empty<string>());
        }

        ExternalToolStatus qemu = await toolManager.DetectToolAsync(ExternalToolKind.QemuSystemX86_64, ct).ConfigureAwait(false);
        string qemuExe = qemu.ResolvedPath!;
        string? resolvedOvmf = ResolveOvmfCodePath(request, qemuExe);
        ProcessStartInfo psi = BuildStartInfo(qemuExe, request, resolvedOvmf);

        log.Info("QemuPreviewService", $"Launching QEMU: \"{psi.FileName}\" {psi.Arguments} (TEMP={psi.Environment["TEMP"]})");

        var stderrLines = new List<string>();
        using var proc = new Process { StartInfo = psi };
        proc.ErrorDataReceived += (_, args) =>
        {
            if (!string.IsNullOrWhiteSpace(args.Data))
            {
                lock (stderrLines)
                {
                    stderrLines.Add(args.Data);
                }
            }
        };

        if (!proc.Start())
        {
            return new OperationResult(
                Success: false,
                Summary: "启动 QEMU 进程失败。",
                ExecutedCommands: plan.PlannedCommands,
                ProducedArtifacts: Array.Empty<string>());
        }

        proc.BeginErrorReadLine();

        await Task.Delay(400, ct).ConfigureAwait(false);
        if (proc.HasExited && proc.ExitCode != 0)
        {
            await proc.WaitForExitAsync(ct).ConfigureAwait(false);
            string err;
            lock (stderrLines)
            {
                err = string.Join(Environment.NewLine, stderrLines);
            }

            return new OperationResult(
                Success: false,
                Summary: $"QEMU 启动后立即退出 (Exit={proc.ExitCode})。",
                ExecutedCommands: plan.PlannedCommands,
                ProducedArtifacts: Array.Empty<string>(),
                ErrorDetail: err.Trim());
        }

        return new OperationResult(
            Success: true,
            Summary: $"QEMU 预览窗口已启动 (PID={proc.Id}, -snapshot 模式)。",
            ExecutedCommands: plan.PlannedCommands,
            ProducedArtifacts: Array.Empty<string>());
    }

    public ProcessStartInfo BuildStartInfo(string qemuExePath, QemuPreviewRequest request, string? resolvedOvmfPath)
    {
        string tmpDir = Path.Combine(AppPaths.DefaultWorkspaceDir, "tmp");
        Directory.CreateDirectory(tmpDir);

        var psi = new ProcessStartInfo
        {
            FileName = qemuExePath,
            Arguments = BuildQemuArguments(request, resolvedOvmfPath),
            UseShellExecute = false,
            CreateNoWindow = false,
            RedirectStandardError = true,
            WorkingDirectory = Path.GetDirectoryName(qemuExePath) ?? AppPaths.ToolsDir
        };

        psi.Environment["TEMP"] = tmpDir;
        psi.Environment["TMP"] = tmpDir;
        return psi;
    }

    public static string BuildQemuArguments(QemuPreviewRequest request, string? resolvedOvmfPath)
    {
        int memMb = Math.Clamp(request.MemoryMb, 512, 32768);
        int cores = Math.Clamp(request.CpuCores, 1, 16);

        var args = new List<string>
        {
            $"-m {memMb}",
            $"-smp {cores}",
            "-vga std",
            "-snapshot"
        };

        if (request.UseUefiOvmf && !string.IsNullOrWhiteSpace(resolvedOvmfPath))
        {
            args.Add($"-drive if=pflash,format=raw,readonly=on,file=\"{Path.GetFullPath(resolvedOvmfPath)}\"");
        }

        if (!string.IsNullOrWhiteSpace(request.IsoOrWimPath))
        {
            string fullPath = Path.GetFullPath(request.IsoOrWimPath);
            if (fullPath.EndsWith(".iso", StringComparison.OrdinalIgnoreCase))
            {
                args.Add($"-cdrom \"{fullPath}\"");
                args.Add("-boot d");
            }
            else
            {
                args.Add($"-drive format=raw,file=\"{fullPath}\",if=ide");
            }
        }
        else if (request.UsbPhysicalDiskNumber.HasValue)
        {
            args.Add($@"-drive format=raw,file=\\.\PhysicalDrive{request.UsbPhysicalDiskNumber.Value},if=ide");
        }

        return string.Join(" ", args);
    }

    private string? ResolveOvmfCodePath(QemuPreviewRequest request, string? qemuExePath)
    {
        if (!request.UseUefiOvmf)
        {
            return null;
        }

        var candidates = new List<string>();
        if (!string.IsNullOrWhiteSpace(request.OvmfCodePath))
        {
            candidates.Add(request.OvmfCodePath);
        }

        if (!string.IsNullOrWhiteSpace(settingsService.Current.OvmfCodePath))
        {
            candidates.Add(settingsService.Current.OvmfCodePath);
        }

        if (!string.IsNullOrWhiteSpace(qemuExePath))
        {
            string? qemuDir = Path.GetDirectoryName(qemuExePath);
            if (!string.IsNullOrWhiteSpace(qemuDir))
            {
                candidates.Add(Path.Combine(qemuDir, "OVMF_CODE.fd"));
                candidates.Add(Path.Combine(qemuDir, "share", "edk2-x86_64-code.fd"));
                candidates.Add(Path.Combine(qemuDir, "share", "OVMF_CODE.fd"));
            }
        }

        candidates.Add(Path.Combine(AppPaths.ToolsDir, "qemu", "OVMF_CODE.fd"));
        candidates.Add(Path.Combine(AppPaths.ToolsDir, "qemu", "edk2-x86_64-code.fd"));

        foreach (string c in candidates)
        {
            try
            {
                string full = Path.GetFullPath(c);
                if (File.Exists(full))
                {
                    return full;
                }
            }
            catch
            {
                // Ignore invalid paths.
            }
        }

        return null;
    }
}
