using System.Collections.ObjectModel;
using System.IO;
using System.Text;
using System.Windows.Input;
using JsyOs.Core.Abstractions;
using JsyOs.Core.Models;

namespace JsyOs.App.ViewModels;

public sealed class AutoModeViewModel : ObservableObject
{
    private readonly AppContextService _ctx;
    private readonly IAutoModeService? _autoModeService;
    private readonly IImageDeployService? _imageDeployService;
    private readonly Action? _onSwitchToFullMode;

    private AutoModeDetectionResult? _lastDetection;
    private AutoModeSafeDefaults _safeDefaults;
    private AutoWorkflowKind _selectedWorkflow = AutoWorkflowKind.OsReinstall;
    private AutoDetectedImage? _selectedOsImage;
    private AutoDetectedImage? _selectedPeAsset;
    private AutoDetectedTargetVolume? _selectedTargetVolume;
    private DiskInfo? _selectedUsbDisk;
    private ImageIndexInfo? _selectedImageIndexItem;

    private string _selectedImagePath = string.Empty;
    private int _selectedImageIndex = 1;
    private string _selectedTargetRoot = string.Empty;
    private string _selectedPeWimPath = string.Empty;
    private string _selectedPeSdiPath = string.Empty;
    private string _selectedBackupFolder = string.Empty;
    private bool _isExplicitConfirmationChecked;
    private bool _hasScannedOnce;
    private string _scanStatusText = "尚未扫描，点击“重新扫描”可自动发现可用镜像、WinPE、目标卷与 USB 磁盘。";
    private int _imageIndexRefreshVersion;
    private CancellationTokenSource? _imageIndexCts;

    public AutoModeViewModel(
        AppContextService ctx,
        IAutoModeService? autoModeService = null,
        IImageDeployService? imageDeployService = null,
        Action? onSwitchToFullMode = null)
    {
        _ctx = ctx ?? throw new ArgumentNullException(nameof(ctx));
        _autoModeService = autoModeService;
        _imageDeployService = imageDeployService;
        _onSwitchToFullMode = onSwitchToFullMode;

        _selectedBackupFolder = string.IsNullOrWhiteSpace(_ctx.Settings.UserBackupDirectory)
            ? Path.Combine(AppPaths.DefaultWorkspaceDir, "user_backups")
            : _ctx.Settings.UserBackupDirectory;

        _safeDefaults = CreateFallbackDefaults();

        SelectWorkflowCommand = new RelayCommand(p =>
        {
            if (p is AutoWorkflowKind kind) SelectedWorkflow = kind;
            else if (p is string s && Enum.TryParse<AutoWorkflowKind>(s, true, out var parsed)) SelectedWorkflow = parsed;
        });

        ScanCommand = new AsyncRelayCommand(
            ScanAsync,
            () => !_ctx.IsBusy && _autoModeService is not null,
            OnError);

        BrowseImageCommand = new RelayCommand(BrowseImage);
        BrowseTargetFolderCommand = new RelayCommand(BrowseTargetFolder);
        BrowsePeWimCommand = new RelayCommand(BrowsePeWim);
        BrowsePeSdiCommand = new RelayCommand(BrowsePeSdi);

        PreviewPlanCommand = new AsyncRelayCommand(
            PreviewPlanAsync,
            () => !_ctx.IsBusy && _autoModeService is not null,
            OnError);

        ExecuteCommand = new AsyncRelayCommand(
            ExecuteAsync,
            () => CanExecuteNow,
            OnError);

        SwitchToFullModeCommand = new RelayCommand(() =>
        {
            _onSwitchToFullMode?.Invoke();
            SwitchToFullModeRequested?.Invoke();
        });

        _ctx.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(AppContextService.DryRunMode))
            {
                ResetConfirmation();
                NotifySafetyStateChanged();
            }
            else if (e.PropertyName == nameof(AppContextService.IsBusy))
            {
                OnPropertyChanged(nameof(CanExecuteNow));
                CommandManager.InvalidateRequerySuggested();
            }
        };

        _ctx.SettingsApplied += () =>
        {
            ResetConfirmation();
            if (string.IsNullOrWhiteSpace(_selectedBackupFolder) &&
                !string.IsNullOrWhiteSpace(_ctx.Settings.UserBackupDirectory))
            {
                _selectedBackupFolder = _ctx.Settings.UserBackupDirectory;
                OnPropertyChanged(nameof(SelectedBackupFolder));
            }
            NotifySafetyStateChanged();
        };
    }

    public AppContextService Ctx => _ctx;

    public event Action? SwitchToFullModeRequested;

    public ObservableCollection<AutoDetectedImage> DetectedOsImages { get; } = new();
    public ObservableCollection<AutoDetectedImage> DetectedPeAssets { get; } = new();
    public ObservableCollection<AutoDetectedTargetVolume> DetectedTargetVolumes { get; } = new();
    public ObservableCollection<DiskInfo> EligibleUsbDisks { get; } = new();
    public ObservableCollection<ImageIndexInfo> ImageIndexes { get; } = new();
    public ObservableCollection<string> Diagnostics { get; } = new();

    public bool HasScannedOnce
    {
        get => _hasScannedOnce;
        private set => SetProperty(ref _hasScannedOnce, value);
    }

    public AutoWorkflowKind SelectedWorkflow
    {
        get => _selectedWorkflow;
        set
        {
            if (SetProperty(ref _selectedWorkflow, value))
            {
                ResetConfirmation();
                if (_autoModeService is not null && _lastDetection is not null)
                {
                    SafeDefaults = _autoModeService.GetSafeDefaults(value, _lastDetection);
                }
                OnPropertyChanged(nameof(IsOsReinstallWorkflow));
                OnPropertyChanged(nameof(IsWinPeProvisionWorkflow));
                OnPropertyChanged(nameof(IsUsbBootCreatorWorkflow));
                OnPropertyChanged(nameof(IsUserDataBackupWorkflow));
                OnPropertyChanged(nameof(SelectedWorkflowTitle));
                OnPropertyChanged(nameof(SelectedWorkflowDescription));
                OnPropertyChanged(nameof(SafeDefaultsSummaryText));
                NotifySafetyStateChanged();
            }
        }
    }

    public bool IsOsReinstallWorkflow
    {
        get => SelectedWorkflow == AutoWorkflowKind.OsReinstall;
        set { if (value) SelectedWorkflow = AutoWorkflowKind.OsReinstall; }
    }

    public bool IsWinPeProvisionWorkflow
    {
        get => SelectedWorkflow == AutoWorkflowKind.WinPeProvision;
        set { if (value) SelectedWorkflow = AutoWorkflowKind.WinPeProvision; }
    }

    public bool IsUsbBootCreatorWorkflow
    {
        get => SelectedWorkflow == AutoWorkflowKind.UsbBootCreator;
        set { if (value) SelectedWorkflow = AutoWorkflowKind.UsbBootCreator; }
    }

    public bool IsUserDataBackupWorkflow
    {
        get => SelectedWorkflow == AutoWorkflowKind.UserDataBackup;
        set { if (value) SelectedWorkflow = AutoWorkflowKind.UserDataBackup; }
    }

    public AutoDetectedImage? SelectedOsImage
    {
        get => _selectedOsImage;
        set
        {
            if (SetProperty(ref _selectedOsImage, value) && value is not null)
            {
                SelectedImagePath = value.FilePath;
            }
        }
    }

    public AutoDetectedImage? SelectedPeAsset
    {
        get => _selectedPeAsset;
        set
        {
            if (SetProperty(ref _selectedPeAsset, value) && value is not null)
            {
                SelectedPeWimPath = value.FilePath;
                SelectedPeSdiPath = ResolveSdiForWim(value.FilePath) ?? string.Empty;
            }
        }
    }

    public AutoDetectedTargetVolume? SelectedTargetVolume
    {
        get => _selectedTargetVolume;
        set
        {
            if (SetProperty(ref _selectedTargetVolume, value) && value is not null)
            {
                SelectedTargetRoot = value.RootPath;
            }
        }
    }

    public DiskInfo? SelectedUsbDisk
    {
        get => _selectedUsbDisk;
        set
        {
            if (SetProperty(ref _selectedUsbDisk, value))
            {
                ResetConfirmation();
                NotifySafetyStateChanged();
            }
        }
    }

    public string SelectedImagePath
    {
        get => _selectedImagePath;
        set
        {
            string normalized = value ?? string.Empty;
            if (SetProperty(ref _selectedImagePath, normalized))
            {
                ResetConfirmation();
                NotifySafetyStateChanged();

                int version = Interlocked.Increment(ref _imageIndexRefreshVersion);
                _imageIndexCts?.Cancel();
                _imageIndexCts?.Dispose();
                _imageIndexCts = new CancellationTokenSource();
                _ = RefreshImageIndexesSafeAsync(normalized, version, _imageIndexCts.Token);
            }
        }
    }

    public int SelectedImageIndex
    {
        get => _selectedImageIndex;
        set
        {
            int clamped = Math.Max(1, value);
            if (SetProperty(ref _selectedImageIndex, clamped))
            {
                ResetConfirmation();
                NotifySafetyStateChanged();
            }
        }
    }

    public ImageIndexInfo? SelectedImageIndexItem
    {
        get => _selectedImageIndexItem;
        set
        {
            if (SetProperty(ref _selectedImageIndexItem, value) && value is not null)
            {
                SelectedImageIndex = value.Index;
            }
        }
    }

    public string SelectedTargetRoot
    {
        get => _selectedTargetRoot;
        set
        {
            string normalized = NormalizeTargetRoot(value);
            if (SetProperty(ref _selectedTargetRoot, normalized))
            {
                SyncTargetVolumeFromRoot(normalized);
                ResetConfirmation();
                NotifySafetyStateChanged();
            }
        }
    }

    public string SelectedPeWimPath
    {
        get => _selectedPeWimPath;
        set
        {
            string normalized = value ?? string.Empty;
            if (SetProperty(ref _selectedPeWimPath, normalized))
            {
                ResetConfirmation();
                NotifySafetyStateChanged();
            }
        }
    }

    public string SelectedPeSdiPath
    {
        get => _selectedPeSdiPath;
        set
        {
            string normalized = value ?? string.Empty;
            if (SetProperty(ref _selectedPeSdiPath, normalized))
            {
                ResetConfirmation();
                NotifySafetyStateChanged();
            }
        }
    }

    public string SelectedBackupFolder
    {
        get => _selectedBackupFolder;
        set
        {
            string normalized = value ?? string.Empty;
            if (SetProperty(ref _selectedBackupFolder, normalized))
            {
                ResetConfirmation();
                NotifySafetyStateChanged();
            }
        }
    }

    public AutoModeSafeDefaults SafeDefaults
    {
        get => _safeDefaults;
        private set
        {
            if (SetProperty(ref _safeDefaults, value))
            {
                OnPropertyChanged(nameof(SafeDefaultsSummaryText));
            }
        }
    }

    public bool IsExplicitConfirmationChecked
    {
        get => _isExplicitConfirmationChecked;
        set
        {
            if (SetProperty(ref _isExplicitConfirmationChecked, value))
            {
                OnPropertyChanged(nameof(CanExecuteNow));
                CommandManager.InvalidateRequerySuggested();
            }
        }
    }

    public string ScanStatusText
    {
        get => _scanStatusText;
        private set => SetProperty(ref _scanStatusText, value);
    }

    public bool IsDestructiveWorkflow => SelectedWorkflow is
        AutoWorkflowKind.OsReinstall or
        AutoWorkflowKind.WinPeProvision or
        AutoWorkflowKind.UsbBootCreator;

    public bool RequiresConfirmationCheck => IsDestructiveWorkflow && !_ctx.DryRunMode;

    public bool CanExecuteNow =>
        !_ctx.IsBusy &&
        _autoModeService is not null &&
        (!RequiresConfirmationCheck || IsExplicitConfirmationChecked);

    public string SelectedWorkflowTitle => SelectedWorkflow switch
    {
        AutoWorkflowKind.OsReinstall => "一键重装系统",
        AutoWorkflowKind.WinPeProvision => "一键配置 WinPE",
        AutoWorkflowKind.UsbBootCreator => "一键制作启动 U 盘",
        AutoWorkflowKind.UserDataBackup => "一键备份个人数据",
        _ => "自动模式任务"
    };

    public string SelectedWorkflowDescription => SelectedWorkflow switch
    {
        AutoWorkflowKind.OsReinstall => "自动识别本机系统镜像与目标 NTFS 分区；若目标为当前系统盘，将自动采用安全的 WinPE 离线准备流程，严禁运行时格式化。",
        AutoWorkflowKind.WinPeProvision => "自动发现本机可用的 WinPE/WinRE 映像与 boot.sdi，以非覆盖增量方式写入系统 BCD 引导菜单。",
        AutoWorkflowKind.UsbBootCreator => "严格过滤系统盘与固定磁盘，仅允许选择合规 USB 移动设备，按 UEFI + exFAT 双分区安全方案制作启动盘。",
        AutoWorkflowKind.UserDataBackup => "一键备份文档、桌面、公共桌面与收藏夹（含配置中的附加目录）到隔离工作区，并生成 SHA-256 校验清单。",
        _ => string.Empty
    };

    public string SafeDefaultsSummaryText => SelectedWorkflow switch
    {
        AutoWorkflowKind.OsReinstall =>
            $"安全默认参数：自动导出当前主机驱动 ({BoolLabel(SafeDefaults.ExportDrivers)}) · 注入 Win11 兼容性无人值守应答 ({BoolLabel(SafeDefaults.InjectUnattend)} / 绕过检查={BoolLabel(SafeDefaults.BypassWin11Requirements)}) · 固定分区格式化已强制禁用 (FormatTarget=False)。",
        AutoWorkflowKind.WinPeProvision =>
            $"安全默认参数：BCD 菜单名称“{GetBcdLabel()}” · 菜单超时 {SafeDefaults.BcdTimeoutSeconds} 秒 · 引导顺序 {SafeDefaults.BcdBootMode} · 写入前自动导出 BCD 备份。",
        AutoWorkflowKind.UsbBootCreator =>
            $"安全默认参数：分区布局 {SafeDefaults.UsbLayout} · 数据分区 {SafeDefaults.UsbFileSystem} · 启用 UEFI CA 2023 启动兼容 ({BoolLabel(SafeDefaults.IncludeCa2023Boot)})。",
        AutoWorkflowKind.UserDataBackup =>
            "安全默认参数：备份 Documents / Desktop / PublicDesktop / Favorites 与配置附加目录，并生成 SHA-256 backup_manifest.json 清单。",
        _ => string.Empty
    };

    public string RiskSummaryText
    {
        get
        {
            if (_ctx.DryRunMode)
            {
                return $"[Dry-Run 模拟演练模式] 当前任务：{SelectedWorkflowTitle}。演练模式不会对物理磁盘分区、U 盘或 BCD 引导存储执行真实写入，可直接预览或运行演练。";
            }

            return SelectedWorkflow switch
            {
                AutoWorkflowKind.OsReinstall =>
                    $"风险提示 [真实写入]：目标分区 {(string.IsNullOrWhiteSpace(SelectedTargetRoot) ? "(未选择)" : SelectedTargetRoot)} · 镜像 {(string.IsNullOrWhiteSpace(SelectedImagePath) ? "(未选择)" : SelectedImagePath)} (索引 #{SelectedImageIndex})。系统盘将使用 WinPE 离线准备，不直接格式化运行中分区。",
                AutoWorkflowKind.WinPeProvision =>
                    $"风险提示 [真实写入 BCD]：将向系统 BCD 写入 WinPE 启动项“{GetBcdLabel()}”，PE WIM={(string.IsNullOrWhiteSpace(SelectedPeWimPath) ? "(未选择)" : SelectedPeWimPath)}。",
                AutoWorkflowKind.UsbBootCreator =>
                    $"高危磁盘写入 [真实格式化 U 盘]：{(SelectedUsbDisk is null ? "尚未选择合规 USB 设备" : $"Disk {SelectedUsbDisk.DiskNumber} ({SelectedUsbDisk.FriendlyName}) 将被重新分区并格式化，U 盘现有数据将被清空！")} ",
                AutoWorkflowKind.UserDataBackup =>
                    $"安全只读备份：将从标准个人目录复制文件到 {(string.IsNullOrWhiteSpace(SelectedBackupFolder) ? "(未指定)" : SelectedBackupFolder)}，不会修改源盘或引导区。",
                _ => string.Empty
            };
        }
    }

    public string ExecuteButtonText => _ctx.DryRunMode
        ? $"演练执行：{SelectedWorkflowTitle}"
        : (IsDestructiveWorkflow ? $"执行写入：{SelectedWorkflowTitle}" : $"开始执行：{SelectedWorkflowTitle}");

    public ICommand SelectWorkflowCommand { get; }
    public ICommand ScanCommand { get; }
    public ICommand BrowseImageCommand { get; }
    public ICommand BrowseTargetFolderCommand { get; }
    public ICommand BrowsePeWimCommand { get; }
    public ICommand BrowsePeSdiCommand { get; }
    public ICommand PreviewPlanCommand { get; }
    public ICommand ExecuteCommand { get; }
    public ICommand SwitchToFullModeCommand { get; }

    public async Task ScanAsync()
    {
        if (_autoModeService is null)
        {
            ScanStatusText = "自动检测服务不可用。";
            return;
        }

        _ctx.IsBusy = true;
        _ctx.SetProgress("自动模式", 25, "正在扫描系统镜像、WinPE 资产、NTFS 卷与合规 USB 设备...");
        try
        {
            AutoModeDetectionResult detection = await _autoModeService.DetectAsync(_ctx.Settings);
            _lastDetection = detection;
            AutoModeSafeDefaults defaults = _autoModeService.GetSafeDefaults(SelectedWorkflow, detection);

            AppContextService.RunOnUi(() =>
            {
                DetectedOsImages.Clear();
                foreach (var img in detection.OsImages) DetectedOsImages.Add(img);

                DetectedPeAssets.Clear();
                foreach (var pe in detection.PeAssets) DetectedPeAssets.Add(pe);

                DetectedTargetVolumes.Clear();
                foreach (var vol in detection.TargetVolumes) DetectedTargetVolumes.Add(vol);

                EligibleUsbDisks.Clear();
                foreach (var usb in detection.EligibleUsbDisks) EligibleUsbDisks.Add(usb);

                Diagnostics.Clear();
                foreach (var diag in detection.Diagnostics) Diagnostics.Add(diag);

                SafeDefaults = defaults;

                var recOs = detection.OsImages.FirstOrDefault(i =>
                    string.Equals(i.FilePath, detection.RecommendedOsImagePath, StringComparison.OrdinalIgnoreCase))
                    ?? detection.OsImages.FirstOrDefault();
                if (recOs is not null)
                {
                    _selectedOsImage = recOs;
                    OnPropertyChanged(nameof(SelectedOsImage));
                    SelectedImagePath = recOs.FilePath;
                }
                else if (!string.IsNullOrWhiteSpace(detection.RecommendedOsImagePath))
                {
                    SelectedImagePath = detection.RecommendedOsImagePath;
                }

                var recPe = detection.PeAssets.FirstOrDefault(p =>
                    string.Equals(p.FilePath, detection.RecommendedPeWimPath, StringComparison.OrdinalIgnoreCase))
                    ?? detection.PeAssets.FirstOrDefault();
                if (recPe is not null)
                {
                    _selectedPeAsset = recPe;
                    OnPropertyChanged(nameof(SelectedPeAsset));
                    SelectedPeWimPath = recPe.FilePath;
                    SelectedPeSdiPath = !string.IsNullOrWhiteSpace(detection.RecommendedPeSdiPath) &&
                                        string.Equals(recPe.FilePath, detection.RecommendedPeWimPath, StringComparison.OrdinalIgnoreCase)
                        ? detection.RecommendedPeSdiPath
                        : (ResolveSdiForWim(recPe.FilePath) ?? string.Empty);
                }
                else
                {
                    _selectedPeAsset = null;
                    OnPropertyChanged(nameof(SelectedPeAsset));
                    SelectedPeWimPath = detection.RecommendedPeWimPath ?? string.Empty;
                    SelectedPeSdiPath = !string.IsNullOrWhiteSpace(detection.RecommendedPeSdiPath)
                        ? detection.RecommendedPeSdiPath
                        : (string.IsNullOrWhiteSpace(SelectedPeWimPath) ? string.Empty : ResolveSdiForWim(SelectedPeWimPath) ?? string.Empty);
                }

                var recVol = detection.TargetVolumes.FirstOrDefault(v =>
                    string.Equals(v.RootPath, detection.RecommendedTargetRoot, StringComparison.OrdinalIgnoreCase))
                    ?? detection.TargetVolumes.FirstOrDefault();
                if (recVol is not null)
                {
                    SelectedTargetRoot = recVol.RootPath;
                }
                else if (!string.IsNullOrWhiteSpace(detection.RecommendedTargetRoot))
                {
                    SelectedTargetRoot = detection.RecommendedTargetRoot;
                }

                var recUsb = detection.EligibleUsbDisks.FirstOrDefault(d => d.DiskNumber == detection.RecommendedUsbDiskNumber)
                    ?? detection.EligibleUsbDisks.FirstOrDefault();
                SelectedUsbDisk = recUsb;

                if (string.IsNullOrWhiteSpace(SelectedBackupFolder) &&
                    !string.IsNullOrWhiteSpace(_ctx.Settings.UserBackupDirectory))
                {
                    SelectedBackupFolder = _ctx.Settings.UserBackupDirectory;
                }

                HasScannedOnce = true;
                ResetConfirmation();
                ScanStatusText =
                    $"自动识别完成：系统镜像 {detection.OsImages.Count} 个 · WinPE 资产 {detection.PeAssets.Count} 个 · NTFS 卷 {detection.TargetVolumes.Count} 个 · 合规 USB 磁盘 {detection.EligibleUsbDisks.Count} 个";
            });

            _ctx.Log.Info("AutoMode", ScanStatusText);
            _ctx.SetProgress("自动模式", 100, ScanStatusText);
            _ctx.RefreshLogs();
        }
        finally
        {
            _ctx.IsBusy = false;
        }
    }

    public async Task PreviewPlanAsync()
    {
        if (_autoModeService is null)
        {
            _ctx.Dialogs.ShowError("自动模式未就绪", "AutoModeService 未初始化。");
            return;
        }

        AutoModeExecutionRequest request = BuildExecutionRequest(accepted: false, confirmationToken: null);
        OperationPlan plan = await _autoModeService.PreviewExecutionAsync(request, _ctx.Settings);
        _ctx.Dialogs.ShowPlanPreview(plan);
    }

    public async Task ExecuteAsync()
    {
        if (_autoModeService is null)
        {
            _ctx.Dialogs.ShowError("自动模式未就绪", "AutoModeService 未初始化。");
            return;
        }

        AutoModeExecutionRequest request = BuildExecutionRequest(accepted: false, confirmationToken: null);
        OperationPlan plan = await _autoModeService.PreviewExecutionAsync(request, _ctx.Settings);
        if (!plan.CanExecute)
        {
            _ctx.Dialogs.ShowError("无法执行自动模式任务", plan.BlockingReason ?? "当前任务参数未就绪，请检查目标与镜像选择。");
            return;
        }

        if (IsDestructiveWorkflow && !_ctx.DryRunMode)
        {
            if (!IsExplicitConfirmationChecked)
            {
                _ctx.Dialogs.ShowError(
                    "需要显式安全确认",
                    "当前为真实写入模式，请先勾选步骤 3 的确认复选框，核对目标磁盘/分区与映像后再执行。");
                return;
            }

            string summary = BuildConfirmationSummary(request, plan);
            bool confirmed = _ctx.Dialogs.Confirm(
                $"确认执行 — {SelectedWorkflowTitle}",
                summary,
                "确认授权写入",
                isDanger: true);

            if (!confirmed)
            {
                return;
            }

            string token = _autoModeService.ComputeConfirmationToken(request);
            request = request with
            {
                ExplicitConfirmationAccepted = true,
                ConfirmationToken = token
            };
        }

        _ctx.IsBusy = true;
        _ctx.SetProgress("自动模式", 10, $"正在执行 {SelectedWorkflowTitle}...");
        try
        {
            var progress = new Progress<OperationProgress>(p => _ctx.SetProgress(p.Stage, p.Percentage, p.Message));
            OperationResult result = await _autoModeService.ExecuteAsync(request, _ctx.Settings, progress);
            _ctx.ReportResult(result, SelectedWorkflowTitle);
        }
        finally
        {
            ResetConfirmation();
            _ctx.IsBusy = false;
        }
    }

    public AutoModeExecutionRequest BuildExecutionRequest(bool accepted, string? confirmationToken)
    {
        string? targetRootOrFolder = SelectedWorkflow == AutoWorkflowKind.UserDataBackup
            ? SelectedBackupFolder
            : SelectedTargetRoot;

        return new AutoModeExecutionRequest(
            Workflow: SelectedWorkflow,
            ImagePath: string.IsNullOrWhiteSpace(SelectedImagePath) ? null : SelectedImagePath.Trim(),
            ImageIndex: Math.Max(1, SelectedImageIndex),
            TargetRootOrFolder: string.IsNullOrWhiteSpace(targetRootOrFolder) ? null : targetRootOrFolder.Trim(),
            TargetUsbDiskNumber: SelectedUsbDisk?.DiskNumber,
            PeWimPath: string.IsNullOrWhiteSpace(SelectedPeWimPath) ? null : SelectedPeWimPath.Trim(),
            PeSdiPath: string.IsNullOrWhiteSpace(SelectedPeSdiPath) ? null : SelectedPeSdiPath.Trim(),
            Defaults: SafeDefaults,
            DryRun: _ctx.DryRunMode,
            ExplicitConfirmationAccepted: accepted,
            ConfirmationToken: confirmationToken);
    }

    private void ResetConfirmation()
    {
        if (_isExplicitConfirmationChecked)
        {
            _isExplicitConfirmationChecked = false;
            OnPropertyChanged(nameof(IsExplicitConfirmationChecked));
        }
    }

    private void NotifySafetyStateChanged()
    {
        OnPropertyChanged(nameof(IsDestructiveWorkflow));
        OnPropertyChanged(nameof(RequiresConfirmationCheck));
        OnPropertyChanged(nameof(CanExecuteNow));
        OnPropertyChanged(nameof(RiskSummaryText));
        OnPropertyChanged(nameof(ExecuteButtonText));
        CommandManager.InvalidateRequerySuggested();
    }

    private string BuildConfirmationSummary(AutoModeExecutionRequest request, OperationPlan plan)
    {
        var sb = new StringBuilder();
        sb.AppendLine($"任务类型：{SelectedWorkflowTitle}");

        switch (request.Workflow)
        {
            case AutoWorkflowKind.OsReinstall:
                sb.AppendLine($"目标系统分区：{request.TargetRootOrFolder}");
                sb.AppendLine($"系统镜像：{request.ImagePath} (索引 #{request.ImageIndex})");
                sb.AppendLine("写入方式：系统盘将自动使用 WinPE 离线准备流程（不格式化固定分区）。");
                break;

            case AutoWorkflowKind.WinPeProvision:
                sb.AppendLine($"BCD 菜单名称：{GetBcdLabel()}");
                sb.AppendLine($"WinPE WIM：{request.PeWimPath}");
                sb.AppendLine($"Boot SDI：{request.PeSdiPath}");
                break;

            case AutoWorkflowKind.UsbBootCreator:
                sb.AppendLine($"目标 USB 磁盘：Disk {SelectedUsbDisk?.DiskNumber} ({SelectedUsbDisk?.FriendlyName})");
                sb.AppendLine($"布局/文件系统：{request.Defaults.UsbLayout} / {request.Defaults.UsbFileSystem}");
                if (!string.IsNullOrWhiteSpace(request.PeWimPath))
                    sb.AppendLine($"WinPE WIM：{request.PeWimPath}");
                if (!string.IsNullOrWhiteSpace(request.ImagePath))
                    sb.AppendLine($"附带系统镜像：{request.ImagePath}");
                sb.AppendLine("警告：目标 U 盘上的所有现有分区与数据将被清空！");
                break;
        }

        if (plan.SafetyWarnings.Count > 0)
        {
            sb.AppendLine();
            sb.AppendLine("安全提示：");
            foreach (string w in plan.SafetyWarnings)
            {
                sb.AppendLine($"• {w}");
            }
        }

        return sb.ToString();
    }

    private async Task RefreshImageIndexesSafeAsync(string imagePath, int version, CancellationToken ct)
    {
        if (ct.IsCancellationRequested || version != Volatile.Read(ref _imageIndexRefreshVersion))
        {
            return;
        }

        if (_imageDeployService is null || string.IsNullOrWhiteSpace(imagePath) || !File.Exists(imagePath))
        {
            AppContextService.RunOnUi(() =>
            {
                if (ct.IsCancellationRequested || version != Volatile.Read(ref _imageIndexRefreshVersion))
                {
                    return;
                }

                ImageIndexes.Clear();
                _selectedImageIndexItem = null;
                OnPropertyChanged(nameof(SelectedImageIndexItem));
            });
            return;
        }

        try
        {
            WimImageMetadata meta = await _imageDeployService.InspectImageAsync(imagePath, ct);
            if (ct.IsCancellationRequested || version != Volatile.Read(ref _imageIndexRefreshVersion))
            {
                return;
            }

            AppContextService.RunOnUi(() =>
            {
                if (ct.IsCancellationRequested || version != Volatile.Read(ref _imageIndexRefreshVersion))
                {
                    return;
                }

                ImageIndexes.Clear();
                foreach (var idx in meta.Images)
                {
                    ImageIndexes.Add(idx);
                }

                if (ImageIndexes.Count > 0)
                {
                    var match = ImageIndexes.FirstOrDefault(i => i.Index == SelectedImageIndex) ?? ImageIndexes[0];
                    _selectedImageIndexItem = match;
                    OnPropertyChanged(nameof(SelectedImageIndexItem));
                    if (_selectedImageIndex != match.Index)
                    {
                        SelectedImageIndex = match.Index;
                    }
                }
                else
                {
                    _selectedImageIndexItem = null;
                    OnPropertyChanged(nameof(SelectedImageIndexItem));
                }
            });
        }
        catch (OperationCanceledException)
        {
            // Superseded by a newer SelectedImagePath edit.
        }
        catch
        {
            // Non-fatal; manual ImageIndex=1 remains usable.
        }
    }

    private void BrowseImage()
    {
        string? file = _ctx.Dialogs.PickOpenFile(
            "选择 Windows 系统镜像 (ISO / WIM / ESD)",
            "系统镜像 (*.iso;*.wim;*.esd)|*.iso;*.wim;*.esd|所有文件 (*.*)|*.*",
            _ctx.Settings.DownloadDirectory);
        if (!string.IsNullOrWhiteSpace(file))
        {
            SelectedImagePath = file;
        }
    }

    private void BrowseTargetFolder()
    {
        string? folder = _ctx.Dialogs.PickFolder(
            SelectedWorkflow == AutoWorkflowKind.UserDataBackup ? "选择个人数据备份目标目录" : "选择目标分区根目录",
            SelectedWorkflow == AutoWorkflowKind.UserDataBackup ? SelectedBackupFolder : SelectedTargetRoot);
        if (string.IsNullOrWhiteSpace(folder))
        {
            return;
        }

        if (SelectedWorkflow == AutoWorkflowKind.UserDataBackup)
        {
            SelectedBackupFolder = folder;
        }
        else
        {
            SelectedTargetRoot = Path.GetPathRoot(folder) ?? folder;
        }
    }

    private void BrowsePeWim()
    {
        string? file = _ctx.Dialogs.PickOpenFile(
            "选择 WinPE WIM 映像",
            "WinPE WIM (*.wim)|*.wim|所有文件 (*.*)|*.*",
            AppPaths.WorkspacePeDir);
        if (!string.IsNullOrWhiteSpace(file))
        {
            SelectedPeWimPath = file;
            SelectedPeSdiPath = ResolveSdiForWim(file) ?? string.Empty;
        }
    }

    private void BrowsePeSdi()
    {
        string? file = _ctx.Dialogs.PickOpenFile(
            "选择 Boot SDI 文件",
            "Boot SDI (*.sdi)|*.sdi|所有文件 (*.*)|*.*",
            AppPaths.WorkspacePeDir);
        if (!string.IsNullOrWhiteSpace(file))
        {
            SelectedPeSdiPath = file;
        }
    }

    private string? ResolveSdiForWim(string wimPath)
    {
        if (string.IsNullOrWhiteSpace(wimPath))
        {
            return null;
        }

        string? dir = Path.GetDirectoryName(wimPath);
        if (!string.IsNullOrWhiteSpace(dir))
        {
            string sibling = Path.Combine(dir, "boot.sdi");
            if (File.Exists(sibling)) return sibling;

            string? parentDir = Path.GetDirectoryName(dir);
            if (!string.IsNullOrWhiteSpace(parentDir))
            {
                string parentBootSdi = Path.Combine(parentDir, "boot", "boot.sdi");
                if (File.Exists(parentBootSdi)) return parentBootSdi;

                string parentDirectSdi = Path.Combine(parentDir, "boot.sdi");
                if (File.Exists(parentDirectSdi)) return parentDirectSdi;
            }
        }

        if (!string.IsNullOrWhiteSpace(_lastDetection?.RecommendedPeWimPath) &&
            string.Equals(wimPath, _lastDetection.RecommendedPeWimPath, StringComparison.OrdinalIgnoreCase) &&
            !string.IsNullOrWhiteSpace(_lastDetection.RecommendedPeSdiPath) &&
            File.Exists(_lastDetection.RecommendedPeSdiPath))
        {
            return _lastDetection.RecommendedPeSdiPath;
        }

        if (!string.IsNullOrWhiteSpace(_ctx.Settings.CustomBootSdiPath) && File.Exists(_ctx.Settings.CustomBootSdiPath))
        {
            return _ctx.Settings.CustomBootSdiPath;
        }

        string sysSdi = Path.Combine(Environment.SystemDirectory, "boot.sdi");
        return File.Exists(sysSdi) ? sysSdi : null;
    }

    private static string NormalizeTargetRoot(string? root)
    {
        if (string.IsNullOrWhiteSpace(root))
        {
            return string.Empty;
        }

        string trimmed = root.Trim();
        if (trimmed.Length == 2 && char.IsLetter(trimmed[0]) && trimmed[1] == ':')
        {
            return char.ToUpperInvariant(trimmed[0]) + ":\\";
        }

        if (trimmed.Length >= 3 && char.IsLetter(trimmed[0]) && trimmed[1] == ':' && trimmed[2] == '\\')
        {
            return char.ToUpperInvariant(trimmed[0]) + trimmed[1..];
        }

        return trimmed;
    }

    private void SyncTargetVolumeFromRoot(string targetRoot)
    {
        if (string.IsNullOrWhiteSpace(targetRoot))
        {
            if (_selectedTargetVolume is not null)
            {
                _selectedTargetVolume = null;
                OnPropertyChanged(nameof(SelectedTargetVolume));
            }
            return;
        }

        AutoDetectedTargetVolume? match = DetectedTargetVolumes.FirstOrDefault(v =>
            string.Equals(v.RootPath, targetRoot, StringComparison.OrdinalIgnoreCase));

        if (match is null)
        {
            string label = "手动选择";
            string fs = "NTFS";
            long freeBytes = 0;
            long totalBytes = 0;
            bool isSystem = false;

            try
            {
                string? driveRoot = Path.GetPathRoot(targetRoot);
                if (!string.IsNullOrWhiteSpace(driveRoot))
                {
                    var di = new DriveInfo(driveRoot);
                    if (di.IsReady)
                    {
                        label = string.IsNullOrWhiteSpace(di.VolumeLabel) ? "本地磁盘" : di.VolumeLabel;
                        fs = string.IsNullOrWhiteSpace(di.DriveFormat) ? "NTFS" : di.DriveFormat;
                        freeBytes = di.AvailableFreeSpace;
                        totalBytes = di.TotalSize;
                    }
                    string sysRoot = NormalizeTargetRoot(Path.GetPathRoot(Environment.SystemDirectory));
                    isSystem = string.Equals(NormalizeTargetRoot(driveRoot), sysRoot, StringComparison.OrdinalIgnoreCase);
                }
            }
            catch
            {
                // Keep safe fallback display metadata.
            }

            string display = totalBytes > 0
                ? $"{targetRoot.TrimEnd('\\')} ({label}, 手动选择)"
                : $"{targetRoot} (手动选择)";

            match = new AutoDetectedTargetVolume(
                RootPath: targetRoot,
                DiskNumber: -1,
                Label: label,
                FileSystem: fs,
                FreeBytes: freeBytes,
                TotalBytes: totalBytes,
                IsSystemOrBoot: isSystem,
                DiskPartitionStyle: PartitionStyle.Unknown,
                DisplayLabel: display);

            AppContextService.RunOnUi(() => DetectedTargetVolumes.Add(match));
        }

        if (!ReferenceEquals(_selectedTargetVolume, match))
        {
            _selectedTargetVolume = match;
            OnPropertyChanged(nameof(SelectedTargetVolume));
        }
    }

    private string GetBcdLabel() => string.IsNullOrWhiteSpace(_ctx.Settings.BcdMenuLabel)
        ? "JSYOS WinPE 维护系统"
        : _ctx.Settings.BcdMenuLabel;

    private static string BoolLabel(bool v) => v ? "开启" : "关闭";

    private static AutoModeSafeDefaults CreateFallbackDefaults() => new(
        ExportDrivers: true,
        InjectUnattend: true,
        BypassWin11Requirements: true,
        ForceLocalAdmin: true,
        FormatTargetBeforeDeploy: false,
        IncludeCa2023Boot: true,
        UsbLayout: UsbPartitionLayout.UefiPlusData,
        UsbFileSystem: UsbFileSystem.ExFat,
        BcdBootMode: BcdBootMode.AddLast,
        BcdTimeoutSeconds: 10,
        UseOfflineWinPeForSystemDrive: true);

    private static AutoModeDetectionResult EmptyDetection() => new(
        Array.Empty<AutoDetectedImage>(),
        Array.Empty<AutoDetectedImage>(),
        Array.Empty<AutoDetectedTargetVolume>(),
        Array.Empty<DiskInfo>(),
        null, null, null, null, null,
        Array.Empty<string>());

    private void OnError(Exception ex)
    {
        _ctx.Log.Error("AutoMode", "Auto mode operation failed.", ex);
        _ctx.SetProgress("自动模式", 0, $"错误: {ex.Message}");
        _ctx.RefreshLogs();
        _ctx.Dialogs.ShowError("自动模式执行失败", ex.Message);
    }
}
