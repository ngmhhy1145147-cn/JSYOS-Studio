using System.Collections.ObjectModel;
using System.Windows;
using System.Windows.Input;
using JsyOs.Core.Abstractions;
using JsyOs.Core.Models;

namespace JsyOs.App.ViewModels;

public sealed record VolumeDisplayItem(
    int DiskNumber,
    string DiskName,
    string DriveLetter,
    string Label,
    string FileSystem,
    string DriveType,
    long FreeBytes,
    long TotalBytes,
    string BitLockerStatus);

public sealed class DashboardViewModel : ObservableObject
{
    private readonly AppContextService _ctx;
    private readonly IHardwareInspector _hardwareInspector;
    private readonly IDiskInspector _diskInspector;
    private readonly IBcdService _bcdService;
    private readonly IWinPeService _winPeService;
    private readonly IPreflightDiagnosticsService? _preflightService;
    private readonly IBootControlService? _bootControlService;

    private SystemOverview? _overview;
    private BcdStoreSnapshot? _bcdSnapshot;
    private BcdEntry? _selectedBcdEntry;
    private DiskInfo? _selectedDisk;
    private string _bcdSummaryText = "尚未加载 BCD 引导存储";

    private PreflightReport? _preflightReport;
    private string _preflightStatusText = "尚未运行固件与双系统预检";
    private string _hostCertSummary = "Host bootmgfw.efi: 未检测";
    private string _targetCertSummary = "Target winload.efi: 未检测";

    public DashboardViewModel(
        AppContextService ctx,
        IHardwareInspector hardwareInspector,
        IDiskInspector diskInspector,
        IBcdService bcdService,
        IWinPeService winPeService,
        IPreflightDiagnosticsService? preflightService = null,
        IBootControlService? bootControlService = null)
    {
        _ctx = ctx;
        _hardwareInspector = hardwareInspector;
        _diskInspector = diskInspector;
        _bcdService = bcdService;
        _winPeService = winPeService;
        _preflightService = preflightService;
        _bootControlService = bootControlService;

        RefreshAllCommand = new AsyncRelayCommand(RefreshAllAsync, () => !_ctx.IsBusy, OnError);
        RefreshBcdCommand = new AsyncRelayCommand(RefreshBcdAsync, () => !_ctx.IsBusy, OnError);
        BackupBcdCommand = new AsyncRelayCommand(BackupBcdAsync, () => !_ctx.IsBusy, OnError);
        RemoveSelectedBcdCommand = new AsyncRelayCommand(
            RemoveSelectedBcdAsync,
            () => !_ctx.IsBusy && SelectedBcdEntry is not null,
            OnError);

        RunPreflightCommand = new AsyncRelayCommand(
            RunPreflightAsync,
            () => !_ctx.IsBusy && _preflightService is not null,
            OnError);

        RebootToSelectedBcdCommand = new AsyncRelayCommand(
            RebootToSelectedBcdAsync,
            () => !_ctx.IsBusy && _bootControlService is not null && SelectedBcdEntry is not null,
            OnError);

        RebootToFirmwareCommand = new AsyncRelayCommand(
            RebootToFirmwareAsync,
            () => !_ctx.IsBusy && _bootControlService is not null,
            OnError);

        CopySelectedBcdGuidCommand = new RelayCommand(
            CopySelectedBcdGuid,
            () => SelectedBcdEntry is not null);

        _ctx.BcdUpdated += () =>
        {
            BcdSnapshot = _ctx.BcdSnapshot;
            SyncBcdEntries();
        };
    }

    public ObservableCollection<string> Warnings { get; } = new();
    public ObservableCollection<DiskInfo> Disks { get; } = new();
    public ObservableCollection<VolumeDisplayItem> Volumes { get; } = new();
    public ObservableCollection<BcdEntry> BcdEntries { get; } = new();
    public ObservableCollection<PreflightCheckItem> PreflightItems { get; } = new();

    public SystemOverview? Overview
    {
        get => _overview;
        private set
        {
            if (SetProperty(ref _overview, value))
            {
                OnPropertyChanged(nameof(GpuDisplay));
                OnPropertyChanged(nameof(RamDisplayGb));
            }
        }
    }

    public BcdStoreSnapshot? BcdSnapshot
    {
        get => _bcdSnapshot;
        private set => SetProperty(ref _bcdSnapshot, value);
    }

    public BcdEntry? SelectedBcdEntry
    {
        get => _selectedBcdEntry;
        set
        {
            if (SetProperty(ref _selectedBcdEntry, value))
            {
                CommandManager.InvalidateRequerySuggested();
            }
        }
    }

    public DiskInfo? SelectedDisk
    {
        get => _selectedDisk;
        set => SetProperty(ref _selectedDisk, value);
    }

    public string BcdSummaryText
    {
        get => _bcdSummaryText;
        private set => SetProperty(ref _bcdSummaryText, value);
    }

    public PreflightReport? PreflightReport
    {
        get => _preflightReport;
        private set => SetProperty(ref _preflightReport, value);
    }

    public string PreflightStatusText
    {
        get => _preflightStatusText;
        private set => SetProperty(ref _preflightStatusText, value);
    }

    public string HostCertSummary
    {
        get => _hostCertSummary;
        private set => SetProperty(ref _hostCertSummary, value);
    }

    public string TargetCertSummary
    {
        get => _targetCertSummary;
        private set => SetProperty(ref _targetCertSummary, value);
    }

    public string GpuDisplay => Overview?.GpuNames is { Count: > 0 }
        ? string.Join(" / ", Overview.GpuNames)
        : "未检测到显卡信息";

    public string RamDisplayGb => Overview is not null
        ? $"{Overview.TotalRamBytes / (1024.0 * 1024 * 1024):F2} GiB"
        : "--";

    public ICommand RefreshAllCommand { get; }
    public ICommand RefreshBcdCommand { get; }
    public ICommand BackupBcdCommand { get; }
    public ICommand RemoveSelectedBcdCommand { get; }
    public ICommand RunPreflightCommand { get; }
    public ICommand RebootToSelectedBcdCommand { get; }
    public ICommand RebootToFirmwareCommand { get; }
    public ICommand CopySelectedBcdGuidCommand { get; }

    public async Task RefreshAllAsync()
    {
        _ctx.IsBusy = true;
        _ctx.SetProgress("系统概览", 15, "正在采集硬件、固件与安全启动信息...");
        try
        {
            var overviewTask = _hardwareInspector.InspectAsync();
            var disksTask = _diskInspector.GetDisksAsync();
            var bcdTask = _bcdService.EnumerateAsync();

            await Task.WhenAll(overviewTask, disksTask, bcdTask);

            var overview = await overviewTask;
            var disks = await disksTask;
            var bcd = await bcdTask;

            _ctx.SystemOverview = overview;
            _ctx.UpdateDisks(disks);
            _ctx.UpdateBcdSnapshot(bcd);

            AppContextService.RunOnUi(() =>
            {
                Overview = overview;

                Disks.Clear();
                Volumes.Clear();
                foreach (var disk in disks)
                {
                    Disks.Add(disk);
                    foreach (var vol in disk.Volumes)
                    {
                        Volumes.Add(new VolumeDisplayItem(
                            disk.DiskNumber,
                            disk.FriendlyName,
                            vol.DriveLetter,
                            vol.Label,
                            vol.FileSystem,
                            vol.DriveType,
                            vol.FreeBytes,
                            vol.TotalBytes,
                            vol.BitLockerStatus));
                    }
                }

                Warnings.Clear();
                foreach (string w in overview.Warnings)
                {
                    Warnings.Add(w);
                }
                foreach (var entry in bcd.Entries.Where(e => !e.AssetExistsOnDisk && !string.IsNullOrWhiteSpace(e.ReferencedAssetPath)))
                {
                    string warn = $"发现失效 BCD 引导项：{entry.Description} ({entry.Identifier}) 指向不存在的路径 {entry.ReferencedAssetPath}";
                    if (!Warnings.Contains(warn))
                    {
                        Warnings.Add(warn);
                    }
                }
            });

            if (_preflightService is not null)
            {
                await RunPreflightCoreAsync();
            }

            _ctx.Log.Info("Dashboard", $"Refreshed overview ({overview.OsName} Build {overview.BuildNumber}), {disks.Count} disks, {bcd.Entries.Count} BCD entries.");
            _ctx.SetProgress("系统概览", 100, $"已刷新：{disks.Count} 块磁盘，{bcd.Entries.Count} 个引导项");
            _ctx.RefreshLogs();
        }
        finally
        {
            _ctx.IsBusy = false;
        }
    }

    public async Task RunPreflightAsync()
    {
        if (_preflightService is null) return;
        _ctx.IsBusy = true;
        _ctx.SetProgress("预检诊断", 35, "正在检查 UEFI/MBR、跨盘 ESP、EFI 证书代际与多 SATA 风险...");
        try
        {
            await RunPreflightCoreAsync();
            _ctx.SetProgress("预检诊断", 100, PreflightStatusText);
            _ctx.RefreshLogs();
        }
        finally
        {
            _ctx.IsBusy = false;
        }
    }

    private async Task RunPreflightCoreAsync()
    {
        if (_preflightService is null) return;
        string sysRoot = Overview?.SystemDrive ?? Environment.GetEnvironmentVariable("SystemDrive") ?? "C:";
        if (!sysRoot.EndsWith('\\')) sysRoot += "\\";

        var report = await _preflightService.RunAsync(targetPartitionRoot: sysRoot);
        AppContextService.RunOnUi(() =>
        {
            PreflightReport = report;
            PreflightItems.Clear();
            foreach (var item in report.Items)
            {
                PreflightItems.Add(item);
            }

            HostCertSummary = report.HostBootmgfwSignature is { } h
                ? $"Host bootmgfw.efi: [{h.Generation}] {h.Summary}"
                : "Host bootmgfw.efi: 未检测到签名或非 UEFI 引导";

            TargetCertSummary = report.TargetWinloadSignature is { } t
                ? $"Target winload.efi: [{t.Generation}] {t.Summary}"
                : "Target winload.efi: 未检测";

            int crit = report.Items.Count(i => i.Severity == DiagnosticSeverity.Critical);
            int warn = report.Items.Count(i => i.Severity == DiagnosticSeverity.Warning);
            PreflightStatusText = crit > 0
                ? $"预检发现 {crit} 项严重阻塞，{warn} 项警告"
                : warn > 0
                    ? $"预检完成：{warn} 项双系统/固件注意事项"
                    : $"预检全部通过 ({report.CheckedUtc.ToLocalTime():HH:mm:ss})";
        });
    }

    private async Task RefreshBcdAsync()
    {
        _ctx.IsBusy = true;
        _ctx.SetProgress("BCD 检查", 30, "正在枚举系统 BCD 存储...");
        try
        {
            var bcd = await _bcdService.EnumerateAsync();
            _ctx.UpdateBcdSnapshot(bcd);
            _ctx.SetProgress("BCD 检查", 100, $"已加载 {bcd.Entries.Count} 个 BCD 项");
            _ctx.RefreshLogs();
        }
        finally
        {
            _ctx.IsBusy = false;
        }
    }

    private void SyncBcdEntries()
    {
        var snap = _ctx.BcdSnapshot;
        AppContextService.RunOnUi(() =>
        {
            BcdSnapshot = snap;
            BcdEntries.Clear();
            if (snap is null)
            {
                BcdSummaryText = "尚未加载 BCD 引导存储";
                return;
            }

            foreach (var entry in snap.Entries)
            {
                BcdEntries.Add(entry);
            }

            int orphaned = snap.Entries.Count(e => !e.AssetExistsOnDisk && !string.IsNullOrWhiteSpace(e.ReferencedAssetPath));
            BcdSummaryText = $"默认项: {snap.BootManagerDefault} | 超时: {snap.BootManagerTimeout}s | 共 {snap.Entries.Count} 项" +
                             (orphaned > 0 ? $" | 异常失效项: {orphaned} 个" : " | 全部资源路径有效");
        });
    }

    private async Task BackupBcdAsync()
    {
        string defaultName = $"bcd_backup_{DateTime.Now:yyyyMMdd_HHmmss}.bcd";
        string? targetPath = _ctx.Dialogs.PickSaveFile(
            "导出 BCD 引导存储备份",
            "BCD 备份文件 (*.bcd)|*.bcd|所有文件 (*.*)|*.*",
            ".bcd",
            defaultName,
            AppPaths.LogsDir);

        if (string.IsNullOrWhiteSpace(targetPath))
        {
            return;
        }

        _ctx.IsBusy = true;
        _ctx.SetProgress("BCD 备份", 40, $"正在导出 BCD 到 {targetPath}...");
        try
        {
            string exported = await _bcdService.ExportBackupAsync(targetPath);
            _ctx.Log.Info("Dashboard", $"Exported BCD backup to '{exported}'.");
            _ctx.SetProgress("BCD 备份", 100, $"BCD 已备份至 {exported}");
            _ctx.RefreshLogs();
            _ctx.Dialogs.ShowInfo("BCD 备份成功", $"已将当前系统 BCD 存储导出到：\n{exported}");
        }
        finally
        {
            _ctx.IsBusy = false;
        }
    }

    private async Task RemoveSelectedBcdAsync()
    {
        var entry = SelectedBcdEntry;
        if (entry is null) return;

        if (string.Equals(entry.Identifier, "{current}", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(entry.Identifier, "{bootmgr}", StringComparison.OrdinalIgnoreCase))
        {
            _ctx.Dialogs.ShowError("操作禁止", $"受保护的引导项 {entry.Identifier} ({entry.Description}) 不允许直接删除。");
            return;
        }

        bool dryRun = _ctx.DryRunMode;
        if (!dryRun)
        {
            bool confirmed = _ctx.Dialogs.Confirm(
                "确认移除 BCD 引导项",
                $"确定要从系统 BCD 存储中移除以下引导项吗？\n\n" +
                $"标识符: {entry.Identifier}\n" +
                $"描述: {entry.Description}\n" +
                $"关联路径: {entry.ReferencedAssetPath ?? entry.Path}\n" +
                $"关联 SDI: {(string.IsNullOrWhiteSpace(entry.SdiDevice) ? "无" : entry.SdiDevice)}\n\n" +
                "系统将自动先导出 BCD 备份到 logs 目录。",
                "确认移除",
                isDanger: true);

            if (!confirmed) return;
        }

        _ctx.IsBusy = true;
        _ctx.SetProgress("移除 BCD 项", 40, $"正在移除 {entry.Identifier}...");
        try
        {
            string? sdiGuid = ExtractGuidToken(entry.SdiDevice);
            var result = await _winPeService.RemoveAsync(entry.Identifier, sdiGuid, null, dryRun);
            _ctx.ReportResult(result, "移除 BCD 引导项");
            if (result.Success && !dryRun)
            {
                await RefreshBcdAsync();
            }
        }
        finally
        {
            _ctx.IsBusy = false;
        }
    }

    public async Task RebootToSelectedBcdAsync()
    {
        if (_bootControlService is null || SelectedBcdEntry is null) return;
        var entry = SelectedBcdEntry;

        var plan = await _bootControlService.PreviewBootOnceAsync(entry.Identifier);
        if (!plan.CanExecute)
        {
            _ctx.Dialogs.ShowError("无法设置一次性引导", plan.BlockingReason ?? "所选 BCD 条目不可用于一次性重启。");
            return;
        }

        bool dryRun = _ctx.DryRunMode;
        if (!dryRun)
        {
            string warnBlock = plan.SafetyWarnings.Count > 0
                ? $"\n\n警告：\n{string.Join("\n", plan.SafetyWarnings)}"
                : string.Empty;

            bool confirmed = _ctx.Dialogs.Confirm(
                "确认一次性重启至指定引导项",
                $"即将执行 bcdedit /bootsequence {entry.Identifier} 并立即重启计算机：\n\n" +
                $"目标描述: {entry.Description}\n" +
                $"标识符: {entry.Identifier}\n" +
                $"仅生效一次，下次正常开机仍恢复原默认启动项。{warnBlock}",
                "立即设置并重启",
                isDanger: true);
            if (!confirmed) return;
        }

        _ctx.IsBusy = true;
        try
        {
            var result = await _bootControlService.RebootToEntryAsync(entry.Identifier, dryRun);
            _ctx.ReportResult(result, "一次性重启至 BCD 引导项");
        }
        finally
        {
            _ctx.IsBusy = false;
        }
    }

    public async Task RebootToFirmwareAsync()
    {
        if (_bootControlService is null) return;

        var plan = await _bootControlService.PreviewRebootToFirmwareAsync();
        if (!plan.CanExecute)
        {
            _ctx.Dialogs.ShowError("无法重启至 UEFI 固件", plan.BlockingReason ?? "当前主机不支持 UEFI 固件重启。");
            return;
        }

        bool dryRun = _ctx.DryRunMode;
        if (!dryRun)
        {
            bool confirmed = _ctx.Dialogs.Confirm(
                "确认重启至主板 UEFI 固件设置",
                "即将执行 shutdown /r /fw /t 0 立即重启并进入主板 UEFI BIOS 设置界面。\n请确认已保存所有未保存的工作。",
                "立即重启至 UEFI",
                isDanger: true);
            if (!confirmed) return;
        }

        _ctx.IsBusy = true;
        try
        {
            var result = await _bootControlService.RebootToFirmwareAsync(dryRun);
            _ctx.ReportResult(result, "重启至 UEFI 固件");
        }
        finally
        {
            _ctx.IsBusy = false;
        }
    }

    private static string? ExtractGuidToken(string? sdiDevice)
    {
        if (string.IsNullOrWhiteSpace(sdiDevice)) return null;
        int start = sdiDevice.IndexOf('{');
        int end = sdiDevice.IndexOf('}');
        if (start >= 0 && end > start)
        {
            return sdiDevice.Substring(start, end - start + 1);
        }
        return null;
    }

    private void CopySelectedBcdGuid()
    {
        if (SelectedBcdEntry is null) return;
        try
        {
            Clipboard.SetText(SelectedBcdEntry.Identifier);
            _ctx.SetProgress("BCD 管理", 100, $"已复制 GUID: {SelectedBcdEntry.Identifier}");
        }
        catch
        {
            // Ignore clipboard contention
        }
    }

    private void OnError(Exception ex)
    {
        _ctx.Log.Error("Dashboard", "Operation failed.", ex);
        _ctx.SetProgress("系统概览", 0, $"错误: {ex.Message}");
        _ctx.RefreshLogs();
        _ctx.Dialogs.ShowError("系统概览操作失败", ex.Message);
    }
}
