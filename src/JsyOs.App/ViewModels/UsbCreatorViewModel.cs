using System.Collections.ObjectModel;
using System.IO;
using System.Windows.Input;
using JsyOs.Core.Abstractions;
using JsyOs.Core.Models;

namespace JsyOs.App.ViewModels;

public sealed record UsbDiskOption(DiskInfo Disk)
{
    public int DiskNumber => Disk.DiskNumber;

    public string DisplayLabel
    {
        get
        {
            double gb = Disk.SizeBytes / (1024.0 * 1024 * 1024);
            string vols = Disk.Volumes.Count > 0
                ? string.Join(", ", Disk.Volumes.Select(v => $"{v.DriveLetter}:({v.FileSystem})"))
                : "无分区/未格式化";
            return $"Disk {Disk.DiskNumber}: {Disk.FriendlyName} — {gb:F1} GB [{Disk.PartitionStyle}] ({vols})";
        }
    }

    public override string ToString() => DisplayLabel;
}

public sealed class UsbCreatorViewModel : ObservableObject
{
    private readonly AppContextService _ctx;
    private readonly IDiskInspector _diskInspector;
    private readonly IWinPeService _winPeService;
    private readonly IUsbCreatorService _usbService;
    private readonly IQemuPreviewService? _qemuPreviewService;

    private UsbDiskOption? _selectedUsbDisk;
    private UsbPartitionLayout _selectedLayout = UsbPartitionLayout.UefiPlusData;
    private UsbFileSystem _selectedFileSystem = UsbFileSystem.ExFat;
    private string _volumeLabel = "JSYOS_USB";
    private bool _includeCa2023Boot = true;
    private string _peWimPath = string.Empty;
    private string _bootSdiPath = string.Empty;
    private string _osImagePath = string.Empty;
    private string _stagingDirectory = Path.Combine(AppPaths.DefaultWorkspaceDir, "usb_staging");
    private bool _localDryRunOrStaging;

    private string _qemuPreviewIsoPath = string.Empty;
    private bool _qemuPreviewSelectedUsb;
    private bool _qemuUseUefiOvmf = true;
    private int _qemuMemoryMb = 2048;
    private int _qemuCpuCores = 2;
    private string _qemuOvmfCodePath = string.Empty;

    public UsbCreatorViewModel(
        AppContextService ctx,
        IDiskInspector diskInspector,
        IWinPeService winPeService,
        IUsbCreatorService usbService,
        IQemuPreviewService? qemuPreviewService = null)
    {
        _ctx = ctx;
        _diskInspector = diskInspector;
        _winPeService = winPeService;
        _usbService = usbService;
        _qemuPreviewService = qemuPreviewService;

        _localDryRunOrStaging = ctx.Settings.DryRunMode;
        _qemuOvmfCodePath = ctx.Settings.OvmfCodePath;

        RefreshUsbDisksCommand = new AsyncRelayCommand(RefreshUsbDisksAsync, () => !_ctx.IsBusy, OnError);
        AutoFillLocalPeCommand = new AsyncRelayCommand(AutoFillLocalPeAsync, () => !_ctx.IsBusy, OnError);
        BrowsePeWimCommand = new RelayCommand(BrowsePeWim);
        BrowseBootSdiCommand = new RelayCommand(BrowseBootSdi);
        BrowseOsImageCommand = new RelayCommand(BrowseOsImage);
        BrowseStagingDirCommand = new RelayCommand(BrowseStagingDir);
        PreviewPlanCommand = new AsyncRelayCommand(PreviewPlanAsync, () => !_ctx.IsBusy, OnError);
        CreateUsbCommand = new AsyncRelayCommand(CreateUsbAsync, () => !_ctx.IsBusy, OnError);

        BrowseQemuIsoCommand = new RelayCommand(BrowseQemuIso);
        BrowseQemuOvmfCommand = new RelayCommand(BrowseQemuOvmf);
        PreviewQemuCommand = new AsyncRelayCommand(
            PreviewQemuAsync,
            () => !_ctx.IsBusy && _qemuPreviewService is not null,
            OnError);
        LaunchQemuCommand = new AsyncRelayCommand(
            LaunchQemuAsync,
            () => !_ctx.IsBusy && _qemuPreviewService is not null,
            OnError);

        OpenQemuPreviewCommand = new RelayCommand(() => _ctx.Dialogs.ShowQemuPreview(this));

        _ctx.DisksUpdated += () => SyncUsbDisks(_ctx.Disks);
        _ctx.SettingsApplied += () =>
        {
            LocalDryRunOrStaging = _ctx.Settings.DryRunMode;
            if (!string.IsNullOrWhiteSpace(_ctx.Settings.CustomPeWimPath))
            {
                PeWimPath = _ctx.Settings.CustomPeWimPath;
            }
            if (!string.IsNullOrWhiteSpace(_ctx.Settings.CustomBootSdiPath))
            {
                BootSdiPath = _ctx.Settings.CustomBootSdiPath;
            }
            if (!string.IsNullOrWhiteSpace(_ctx.Settings.OvmfCodePath))
            {
                QemuOvmfCodePath = _ctx.Settings.OvmfCodePath;
            }
            StagingDirectory = Path.Combine(_ctx.Settings.WorkingDirectory, "usb_staging");
        };
    }

    public ObservableCollection<UsbDiskOption> EligibleUsbDisks { get; } = new();
    public IReadOnlyList<UsbPartitionLayout> PartitionLayouts { get; } = Enum.GetValues<UsbPartitionLayout>();
    public IReadOnlyList<UsbFileSystem> FileSystems { get; } = Enum.GetValues<UsbFileSystem>();

    public UsbDiskOption? SelectedUsbDisk
    {
        get => _selectedUsbDisk;
        set => SetProperty(ref _selectedUsbDisk, value);
    }

    public UsbPartitionLayout SelectedLayout
    {
        get => _selectedLayout;
        set => SetProperty(ref _selectedLayout, value);
    }

    public UsbFileSystem SelectedFileSystem
    {
        get => _selectedFileSystem;
        set => SetProperty(ref _selectedFileSystem, value);
    }

    public string VolumeLabel
    {
        get => _volumeLabel;
        set => SetProperty(ref _volumeLabel, value);
    }

    public bool IncludeCa2023Boot
    {
        get => _includeCa2023Boot;
        set => SetProperty(ref _includeCa2023Boot, value);
    }

    public string PeWimPath
    {
        get => _peWimPath;
        set => SetProperty(ref _peWimPath, value);
    }

    public string BootSdiPath
    {
        get => _bootSdiPath;
        set => SetProperty(ref _bootSdiPath, value);
    }

    public string OsImagePath
    {
        get => _osImagePath;
        set => SetProperty(ref _osImagePath, value);
    }

    public string StagingDirectory
    {
        get => _stagingDirectory;
        set => SetProperty(ref _stagingDirectory, value);
    }

    public bool LocalDryRunOrStaging
    {
        get => _localDryRunOrStaging;
        set => SetProperty(ref _localDryRunOrStaging, value);
    }

    public string QemuPreviewIsoPath
    {
        get => _qemuPreviewIsoPath;
        set => SetProperty(ref _qemuPreviewIsoPath, value);
    }

    public bool QemuPreviewSelectedUsb
    {
        get => _qemuPreviewSelectedUsb;
        set => SetProperty(ref _qemuPreviewSelectedUsb, value);
    }

    public bool QemuUseUefiOvmf
    {
        get => _qemuUseUefiOvmf;
        set => SetProperty(ref _qemuUseUefiOvmf, value);
    }

    public int QemuMemoryMb
    {
        get => _qemuMemoryMb;
        set => SetProperty(ref _qemuMemoryMb, Math.Clamp(value, 512, 16384));
    }

    public int QemuCpuCores
    {
        get => _qemuCpuCores;
        set => SetProperty(ref _qemuCpuCores, Math.Clamp(value, 1, 16));
    }

    public string QemuOvmfCodePath
    {
        get => _qemuOvmfCodePath;
        set => SetProperty(ref _qemuOvmfCodePath, value);
    }

    public ICommand RefreshUsbDisksCommand { get; }
    public ICommand AutoFillLocalPeCommand { get; }
    public ICommand BrowsePeWimCommand { get; }
    public ICommand BrowseBootSdiCommand { get; }
    public ICommand BrowseOsImageCommand { get; }
    public ICommand BrowseStagingDirCommand { get; }
    public ICommand PreviewPlanCommand { get; }
    public ICommand CreateUsbCommand { get; }
    public ICommand BrowseQemuIsoCommand { get; }
    public ICommand BrowseQemuOvmfCommand { get; }
    public ICommand PreviewQemuCommand { get; }
    public ICommand LaunchQemuCommand { get; }
    public ICommand OpenQemuPreviewCommand { get; }

    public async Task InitializeAsync()
    {
        SyncUsbDisks(_ctx.Disks);
        await AutoFillLocalPeAsync();
    }

    public async Task RefreshUsbDisksAsync()
    {
        _ctx.IsBusy = true;
        _ctx.SetProgress("U 盘检测", 30, "正在扫描可移动 USB 存储设备...");
        try
        {
            var disks = await _diskInspector.GetDisksAsync();
            _ctx.UpdateDisks(disks);
            _ctx.SetProgress("U 盘检测", 100, $"发现 {EligibleUsbDisks.Count} 个合规 USB 设备");
            _ctx.RefreshLogs();
        }
        finally
        {
            _ctx.IsBusy = false;
        }
    }

    private void SyncUsbDisks(IReadOnlyList<DiskInfo> allDisks)
    {
        var eligible = allDisks
            .Where(d => (d.BusType == 7 || d.IsRemovable) && !d.IsSystem && !d.IsBoot && d.SizeBytes > 0)
            .ToList();

        AppContextService.RunOnUi(() =>
        {
            int? prevNum = SelectedUsbDisk?.DiskNumber;
            EligibleUsbDisks.Clear();
            foreach (var d in eligible)
            {
                EligibleUsbDisks.Add(new UsbDiskOption(d));
            }
            SelectedUsbDisk = EligibleUsbDisks.FirstOrDefault(x => x.DiskNumber == prevNum)
                ?? EligibleUsbDisks.FirstOrDefault();
        });
    }

    private async Task AutoFillLocalPeAsync()
    {
        var assets = await _winPeService.DiscoverLocalPeAssetsAsync();
        if (assets.Count > 0)
        {
            if (string.IsNullOrWhiteSpace(PeWimPath))
            {
                PeWimPath = assets[0].WimPath;
            }
            if (string.IsNullOrWhiteSpace(BootSdiPath))
            {
                BootSdiPath = assets[0].SdiPath;
            }
        }
    }

    private void BrowsePeWim()
    {
        string? file = _ctx.Dialogs.PickOpenFile("选择 WinPE WIM (可选)", "WIM 映像 (*.wim)|*.wim|所有文件 (*.*)|*.*");
        if (!string.IsNullOrWhiteSpace(file)) PeWimPath = file;
    }

    private void BrowseBootSdi()
    {
        string? file = _ctx.Dialogs.PickOpenFile("选择 boot.sdi (可选)", "SDI 文件 (*.sdi)|*.sdi|所有文件 (*.*)|*.*");
        if (!string.IsNullOrWhiteSpace(file)) BootSdiPath = file;
    }

    private void BrowseOsImage()
    {
        string? file = _ctx.Dialogs.PickOpenFile("选择系统安装镜像 ISO / WIM (可选)", "系统镜像 (*.iso;*.wim;*.esd)|*.iso;*.wim;*.esd|所有文件 (*.*)|*.*");
        if (!string.IsNullOrWhiteSpace(file))
        {
            OsImagePath = file;
            if (string.IsNullOrWhiteSpace(QemuPreviewIsoPath))
            {
                QemuPreviewIsoPath = file;
            }
        }
    }

    private void BrowseStagingDir()
    {
        string? dir = _ctx.Dialogs.PickFolder("选择演练/暂存输出目录", StagingDirectory);
        if (!string.IsNullOrWhiteSpace(dir)) StagingDirectory = dir;
    }

    private void BrowseQemuIso()
    {
        string? file = _ctx.Dialogs.PickOpenFile("选择待预览的 ISO / WIM 镜像", "镜像文件 (*.iso;*.wim;*.esd)|*.iso;*.wim;*.esd|所有文件 (*.*)|*.*");
        if (!string.IsNullOrWhiteSpace(file)) QemuPreviewIsoPath = file;
    }

    private void BrowseQemuOvmf()
    {
        string? file = _ctx.Dialogs.PickOpenFile("选择 OVMF UEFI 固件 (OVMF_CODE.fd)", "UEFI 固件 (*.fd;*.bin)|*.fd;*.bin|所有文件 (*.*)|*.*");
        if (!string.IsNullOrWhiteSpace(file)) QemuOvmfCodePath = file;
    }

    public QemuPreviewRequest BuildQemuRequest()
    {
        string? isoOrWim = QemuPreviewSelectedUsb
            ? null
            : string.IsNullOrWhiteSpace(QemuPreviewIsoPath)
                ? (string.IsNullOrWhiteSpace(OsImagePath) ? null : OsImagePath.Trim())
                : QemuPreviewIsoPath.Trim();

        int? usbDiskNum = QemuPreviewSelectedUsb ? SelectedUsbDisk?.DiskNumber : null;

        return new QemuPreviewRequest(
            IsoOrWimPath: isoOrWim,
            UsbPhysicalDiskNumber: usbDiskNum,
            UseUefiOvmf: QemuUseUefiOvmf,
            MemoryMb: QemuMemoryMb,
            CpuCores: QemuCpuCores,
            OvmfCodePath: string.IsNullOrWhiteSpace(QemuOvmfCodePath) ? null : QemuOvmfCodePath.Trim());
    }

    public async Task PreviewQemuAsync()
    {
        if (_qemuPreviewService is null) return;
        var req = BuildQemuRequest();
        var plan = await _qemuPreviewService.PreviewLaunchAsync(req);
        _ctx.Dialogs.ShowPlanPreview(plan with { DryRun = LocalDryRunOrStaging || _ctx.DryRunMode });
    }

    public async Task LaunchQemuAsync()
    {
        if (_qemuPreviewService is null) return;
        bool dryRun = LocalDryRunOrStaging || _ctx.DryRunMode;
        var req = BuildQemuRequest();
        var result = await _qemuPreviewService.LaunchAsync(req, dryRun);
        _ctx.ReportResult(result, "QEMU 虚拟启动预览");
    }

    private UsbCreationRequest BuildRequest()
    {
        int diskNum = SelectedUsbDisk?.DiskNumber ?? -1;
        bool useStaging = LocalDryRunOrStaging || _ctx.DryRunMode;
        string? staging = useStaging && !string.IsNullOrWhiteSpace(StagingDirectory)
            ? StagingDirectory.Trim()
            : null;
        return new UsbCreationRequest(
            diskNum,
            SelectedLayout,
            SelectedFileSystem,
            string.IsNullOrWhiteSpace(VolumeLabel) ? "JSYOS_USB" : VolumeLabel.Trim(),
            string.IsNullOrWhiteSpace(PeWimPath) ? null : PeWimPath.Trim(),
            string.IsNullOrWhiteSpace(BootSdiPath) ? null : BootSdiPath.Trim(),
            string.IsNullOrWhiteSpace(OsImagePath) ? null : OsImagePath.Trim(),
            IncludeCa2023Boot,
            staging);
    }

    private async Task PreviewPlanAsync()
    {
        var req = BuildRequest();
        bool dryRun = LocalDryRunOrStaging || _ctx.DryRunMode;
        var plan = await _usbService.PreviewAsync(req);
        _ctx.Dialogs.ShowPlanPreview(plan with { DryRun = dryRun });
    }

    private async Task CreateUsbAsync()
    {
        bool dryRun = LocalDryRunOrStaging || _ctx.DryRunMode;
        var req = BuildRequest();
        var plan = await _usbService.PreviewAsync(req);

        if (!plan.CanExecute && !dryRun)
        {
            _ctx.Dialogs.ShowError("制作参数受阻", plan.BlockingReason ?? "请选择有效的 USB 可移动磁盘。");
            return;
        }

        if (!dryRun)
        {
            if (SelectedUsbDisk is null)
            {
                _ctx.Dialogs.ShowError("未选择磁盘", "请先选择一块非系统、非引导的 USB 可移动磁盘。");
                return;
            }

            bool firstConfirm = _ctx.Dialogs.Confirm(
                "高危操作警告 (1/2) — 即将格式化 U 盘",
                $"您即将对以下磁盘执行清空、重新分区与格式化操作：\n\n" +
                $"{SelectedUsbDisk.DisplayLabel}\n" +
                $"分区布局: {req.Layout} | 数据区文件系统: {req.DataFileSystem}\n\n" +
                "该磁盘上的所有现有数据将被永久擦除且无法恢复！确定继续吗？",
                "我已知晓，继续",
                isDanger: true);

            if (!firstConfirm) return;

            bool secondConfirm = _ctx.Dialogs.Confirm(
                "最终写入确认 (2/2) — 不可逆操作",
                $"请再次确认目标设备为 Disk {SelectedUsbDisk.DiskNumber} ({SelectedUsbDisk.Disk.FriendlyName})。\n" +
                "点击“立即写入 U 盘”后将立即执行 diskpart 清理与启动文件写入。",
                "立即写入 U 盘",
                isDanger: true);

            if (!secondConfirm) return;
        }

        _ctx.IsBusy = true;
        try
        {
            var progress = new Progress<OperationProgress>(p => _ctx.SetProgress(p.Stage, p.Percentage, p.Message));
            var result = await _usbService.CreateAsync(req, dryRun, progress);
            _ctx.ReportResult(result, dryRun ? "U 盘启动盘演练/暂存" : "制作 U 盘启动盘");
        }
        finally
        {
            _ctx.IsBusy = false;
        }
    }

    private void OnError(Exception ex)
    {
        _ctx.Log.Error("UsbCreator", "Operation failed.", ex);
        _ctx.RefreshLogs();
        _ctx.Dialogs.ShowError("U 盘启动盘操作失败", ex.Message);
    }
}
