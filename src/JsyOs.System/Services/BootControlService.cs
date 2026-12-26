using JsyOs.Core.Abstractions;
using JsyOs.Core.Models;
using JsyOs.System.Native;

namespace JsyOs.System.Services;

public sealed class BootControlService(
    IProcessRunner runner,
    IBcdService bcdService,
    IPowerService powerService,
    ILogService log,
    IHardwareInspector? hardwareInspector = null) : IBootControlService
{
    public async Task<OperationPlan> PreviewBootOnceAsync(string bcdGuid, CancellationToken ct = default)
    {
        var warnings = new List<string>();
        string trimmed = (bcdGuid ?? string.Empty).Trim();

        if (string.Equals(trimmed, "{bootmgr}", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(trimmed, "bootmgr", StringComparison.OrdinalIgnoreCase))
        {
            return new OperationPlan(
                OperationName: "One-Time Boot Sequence",
                IsDestructive: true,
                DryRun: true,
                PlannedCommands: Array.Empty<string>(),
                TargetPaths: Array.Empty<string>(),
                SafetyWarnings: warnings,
                CanExecute: false,
                BlockingReason: "不能将 {bootmgr} 作为一次性引导目标。");
        }

        if (!Guid.TryParse(trimmed, out Guid parsedGuid))
        {
            return new OperationPlan(
                OperationName: "One-Time Boot Sequence",
                IsDestructive: true,
                DryRun: true,
                PlannedCommands: Array.Empty<string>(),
                TargetPaths: Array.Empty<string>(),
                SafetyWarnings: warnings,
                CanExecute: false,
                BlockingReason: $"无效的 BCD 引导项 GUID: {bcdGuid}");
        }

        string normGuid = parsedGuid.ToString("B").ToLowerInvariant();
        BcdStoreSnapshot snapshot;
        try
        {
            snapshot = await bcdService.EnumerateAsync(null, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return new OperationPlan(
                OperationName: "One-Time Boot Sequence",
                IsDestructive: true,
                DryRun: true,
                PlannedCommands: Array.Empty<string>(),
                TargetPaths: new[] { normGuid },
                SafetyWarnings: warnings,
                CanExecute: false,
                BlockingReason: $"无法枚举当前系统 BCD 存储: {ex.Message}");
        }

        BcdEntry? targetEntry = snapshot.Entries.FirstOrDefault(
            e => string.Equals(e.Identifier, normGuid, StringComparison.OrdinalIgnoreCase));

        if (targetEntry is null)
        {
            return new OperationPlan(
                OperationName: "One-Time Boot Sequence",
                IsDestructive: true,
                DryRun: true,
                PlannedCommands: Array.Empty<string>(),
                TargetPaths: new[] { normGuid },
                SafetyWarnings: warnings,
                CanExecute: false,
                BlockingReason: $"在当前 BCD 存储中未找到引导项 {normGuid}。");
        }

        if (string.Equals(targetEntry.Identifier, "{bootmgr}", StringComparison.OrdinalIgnoreCase))
        {
            return new OperationPlan(
                OperationName: "One-Time Boot Sequence",
                IsDestructive: true,
                DryRun: true,
                PlannedCommands: Array.Empty<string>(),
                TargetPaths: new[] { normGuid },
                SafetyWarnings: warnings,
                CanExecute: false,
                BlockingReason: "不能将 {bootmgr} 作为一次性引导目标。");
        }

        if (!targetEntry.AssetExistsOnDisk && !string.IsNullOrWhiteSpace(targetEntry.ReferencedAssetPath))
        {
            warnings.Add($"引导项 {normGuid} ({targetEntry.Description}) 关联的磁盘文件当前可能不存在: {targetEntry.ReferencedAssetPath}");
        }

        var commands = new[]
        {
            $"bcdedit.exe /bootsequence {normGuid}",
            "shutdown.exe /r /t 0"
        };

        return new OperationPlan(
            OperationName: "One-Time Boot Sequence",
            IsDestructive: true,
            DryRun: false,
            PlannedCommands: commands,
            TargetPaths: new[] { normGuid },
            SafetyWarnings: warnings,
            CanExecute: true,
            BlockingReason: null);
    }

    public async Task<OperationResult> RebootToEntryAsync(string bcdGuid, bool dryRun, CancellationToken ct = default)
    {
        OperationPlan plan = await PreviewBootOnceAsync(bcdGuid, ct).ConfigureAwait(false);
        if (!plan.CanExecute)
        {
            return new OperationResult(
                Success: false,
                Summary: plan.BlockingReason ?? "一次性引导校验失败。",
                ExecutedCommands: Array.Empty<string>(),
                ProducedArtifacts: Array.Empty<string>(),
                ErrorDetail: plan.BlockingReason);
        }

        string normGuid = plan.TargetPaths[0];
        if (dryRun)
        {
            log.Info("BootControlService", $"[Dry-Run] Planned one-time reboot to {normGuid}");
            return new OperationResult(
                Success: true,
                Summary: $"[Dry-Run] 已规划设置一次性启动项 {normGuid} 并重启，未改动 BCD 或重启系统。",
                ExecutedCommands: plan.PlannedCommands,
                ProducedArtifacts: Array.Empty<string>());
        }

        var executed = new List<string>();
        string bcdArgs = $"/bootsequence {normGuid}";
        ProcessResult bcdRes = await runner.RunAsync("bcdedit.exe", bcdArgs, useOemCodePage: true, ct: ct).ConfigureAwait(false);
        executed.Add($"bcdedit.exe {bcdArgs}");

        if (bcdRes.ExitCode != 0)
        {
            string detail = string.IsNullOrWhiteSpace(bcdRes.StandardError) ? bcdRes.StandardOutput : bcdRes.StandardError;
            return new OperationResult(
                Success: false,
                Summary: $"设置 bcdedit /bootsequence {normGuid} 失败。",
                ExecutedCommands: executed,
                ProducedArtifacts: Array.Empty<string>(),
                ErrorDetail: detail.Trim());
        }

        ProcessResult rebootRes = await powerService.RebootNowAsync(toUefiFirmware: false, comment: null, ct: ct).ConfigureAwait(false);
        executed.Add("shutdown.exe /r /t 0");

        if (rebootRes.ExitCode != 0)
        {
            string detail = string.IsNullOrWhiteSpace(rebootRes.StandardError) ? rebootRes.StandardOutput : rebootRes.StandardError;
            return new OperationResult(
                Success: false,
                Summary: "已设置一次性启动项，但触发系统重启失败。",
                ExecutedCommands: executed,
                ProducedArtifacts: Array.Empty<string>(),
                ErrorDetail: detail.Trim());
        }

        return new OperationResult(
            Success: true,
            Summary: $"已设置下次启动引导至 {normGuid} 并触发重启。",
            ExecutedCommands: executed,
            ProducedArtifacts: Array.Empty<string>());
    }

    public async Task<OperationPlan> PreviewRebootToFirmwareAsync(CancellationToken ct = default)
    {
        FirmwareMode firmwareMode;
        if (hardwareInspector is not null)
        {
            SystemOverview overview = await hardwareInspector.InspectAsync(ct).ConfigureAwait(false);
            firmwareMode = overview.FirmwareMode;
        }
        else
        {
            firmwareMode = Win32Interop.GetFirmwareMode();
        }

        if (firmwareMode != FirmwareMode.Uefi)
        {
            return new OperationPlan(
                OperationName: "Reboot To UEFI Firmware",
                IsDestructive: true,
                DryRun: true,
                PlannedCommands: Array.Empty<string>(),
                TargetPaths: Array.Empty<string>(),
                SafetyWarnings: Array.Empty<string>(),
                CanExecute: false,
                BlockingReason: $"当前固件模式为 {firmwareMode}，仅 UEFI 模式支持直接重启进入主板固件设置 (shutdown /r /fw)。");
        }

        return new OperationPlan(
            OperationName: "Reboot To UEFI Firmware",
            IsDestructive: true,
            DryRun: false,
            PlannedCommands: new[] { "shutdown.exe /r /fw /t 0" },
            TargetPaths: new[] { "UEFI Firmware Setup" },
            SafetyWarnings: new[] { "系统将立即重启并进入主板 UEFI BIOS 设置界面，请确保已保存未保存的工作。" },
            CanExecute: true,
            BlockingReason: null);
    }

    public async Task<OperationResult> RebootToFirmwareAsync(bool dryRun, CancellationToken ct = default)
    {
        OperationPlan plan = await PreviewRebootToFirmwareAsync(ct).ConfigureAwait(false);
        if (!plan.CanExecute)
        {
            return new OperationResult(
                Success: false,
                Summary: plan.BlockingReason ?? "当前环境不支持重启至 UEFI 固件。",
                ExecutedCommands: Array.Empty<string>(),
                ProducedArtifacts: Array.Empty<string>(),
                ErrorDetail: plan.BlockingReason);
        }

        if (dryRun)
        {
            log.Info("BootControlService", "[Dry-Run] Planned reboot to UEFI firmware.");
            return new OperationResult(
                Success: true,
                Summary: "[Dry-Run] 已验证系统处于 UEFI 模式并规划重启进入主板固件 (shutdown.exe /r /fw /t 0)。",
                ExecutedCommands: plan.PlannedCommands,
                ProducedArtifacts: Array.Empty<string>());
        }

        ProcessResult res = await powerService.RebootNowAsync(toUefiFirmware: true, comment: null, ct: ct).ConfigureAwait(false);
        var executed = new[] { "shutdown.exe /r /fw /t 0" };

        if (res.ExitCode != 0)
        {
            string detail = string.IsNullOrWhiteSpace(res.StandardError) ? res.StandardOutput : res.StandardError;
            return new OperationResult(
                Success: false,
                Summary: "重启进入 UEFI 固件命令执行失败。",
                ExecutedCommands: executed,
                ProducedArtifacts: Array.Empty<string>(),
                ErrorDetail: detail.Trim());
        }

        return new OperationResult(
            Success: true,
            Summary: "已触发重启进入主板 UEFI 固件设置。",
            ExecutedCommands: executed,
            ProducedArtifacts: Array.Empty<string>());
    }
}
