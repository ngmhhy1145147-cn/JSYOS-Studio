using System.Collections.ObjectModel;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Windows.Input;
using JsyOs.Core.Abstractions;
using JsyOs.Core.Models;

namespace JsyOs.App.ViewModels;

public enum SimpleHeroSection
{
    OsReinstall,
    WinPeEntry,
    DriverBackupRestore,
    BackupAndRestore,
    UsbCreator
}

public sealed class AutoModeViewModel : ObservableObject, IDisposable
{
    private readonly AppContextService _ctx;
    private readonly IAutoModeService? _autoModeService;
    private readonly IImageDeployService? _imageDeployService;
    private readonly Action? _onSwitchToFullMode;
    private readonly IOnlineImageResolver? _onlineImageResolver;
    private readonly IResumableDownloader? _downloader;
    private readonly IOneClickWinPeService? _oneClickWinPeService;
    private readonly IDriverBackupService? _driverBackupService;
    private readonly IOfflineWindowsPatcher? _offlinePatcher;
    private readonly IUserDataBackupService? _userDataBackupService;
    private readonly ISystemBackupService? _systemBackupService;
    private readonly IHardwareInspector? _hardwareInspector;
    private readonly Action<NavPage>? _onNavigateToFullPage;

    private AutoModeDetectionResult? _lastDetection;
    private AutoModeSafeDefaults _safeDefaults;
    private AutoWorkflowKind _selectedWorkflow = AutoWorkflowKind.OsReinstall;
    private SimpleHeroSection _selectedHeroSection = SimpleHeroSection.OsReinstall;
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
    private string _scanStatusText = "尚未扫描，点击“重新检测”可自动发现本机镜像、WinPE、NTFS 分区与驱动备份状态。";
    private int _imageIndexRefreshVersion;
    private CancellationTokenSource? _imageIndexCts;
    private CancellationTokenSource? _onlineDownloadCts;

    // Simple Mode: Online OS Fetcher
    private bool _useOnlineImageSource = true;
    private string _selectedOnlineOsChoice = "Windows 11 最新官方版 (26H2/25H2/24H2 简体中文)";
    private ResolvedDownloadCandidate? _selectedOnlineCandidate;
    private string _onlineFetchStatusText = "点击“一键获取官方直链”，自动解析微软官方 ESD/ISO 下载地址。";
    private bool _isOnlineDownloading;
    private double _onlineDownloadPercentage;
    private string _onlineDownloadStatusText = "尚未开始下载";

    // Simple Mode: Plain Chinese Reinstall Toggles
    private bool _skipOobeStraightToDesktop = true;
    private bool _autoBackupDrivers = true;
    private bool _bypassWin11Requirements = true;
    private bool _optimizePostInstall = true;
    private bool _classicContextMenu = true;
    private bool _preserveWifiProfiles = true;
    private bool _removeBloatware = true;
    private bool _disableTelemetry = true;
    private bool _disableDefender;
    private bool _showAdvancedOptimizeOptions;

    // Simple Mode: One-Click WinPE
    private bool _oneClickPeRebootImmediately = true;
    private bool _isCustomWinPeReady;
    private string _winPeReadinessText = "将自动从本机 WinRE 无损生成定制 WinPE";
    private string _oneClickPeStatusText = "点击下方按钮将自动准备内置图形安装器的定制 WinPE，写入一次性 /bootsequence 并重启直达 PE。";

    // Simple Mode: Driver Backup & Restore
    private string _driverBackupDirectory = string.Empty;
    private DriverBackupSummary? _latestDriverBackup;
    private string _driverBackupStatusText = "尚未检测到本机驱动备份（建议在重装系统前一键备份当前驱动）。";

    // Simple Mode: Quick System Backup & Restore
    private string _quickSystemBackupPath = string.Empty;
    private BackupCompression _quickSystemBackupCompression = BackupCompression.Fast;
    private string _quickSystemRestoreImagePath = string.Empty;

    public AutoModeViewModel(
        AppContextService ctx,
        IAutoModeService? autoModeService = null,
        IImageDeployService? imageDeployService = null,
        Action? onSwitchToFullMode = null,
        IOnlineImageResolver? onlineImageResolver = null,
        IResumableDownloader? downloader = null,
        IOneClickWinPeService? oneClickWinPeService = null,
        IDriverBackupService? driverBackupService = null,
        IOfflineWindowsPatcher? offlinePatcher = null,
        IUserDataBackupService? userDataBackupService = null,
        ISystemBackupService? systemBackupService = null,
        IHardwareInspector? hardwareInspector = null,
        Action<NavPage>? onNavigateToFullPage = null)
    {
        _ctx = ctx ?? throw new ArgumentNullException(nameof(ctx));
        _autoModeService = autoModeService;
        _imageDeployService = imageDeployService;
        _onSwitchToFullMode = onSwitchToFullMode;
        _onlineImageResolver = onlineImageResolver;
        _downloader = downloader;
        _oneClickWinPeService = oneClickWinPeService;
        _driverBackupService = driverBackupService;
        _offlinePatcher = offlinePatcher;
        _userDataBackupService = userDataBackupService;
        _systemBackupService = systemBackupService;
        _hardwareInspector = hardwareInspector;
        _onNavigateToFullPage = onNavigateToFullPage;

        string workDir = GetWorkspaceDirectory();
        _selectedBackupFolder = string.IsNullOrWhiteSpace(_ctx.Settings.UserBackupDirectory)
            ? Path.Combine(workDir, "user_backups")
            : _ctx.Settings.UserBackupDirectory;
        _driverBackupDirectory = Path.Combine(workDir, "driverbackup");
        _quickSystemBackupPath = Path.Combine(
            string.IsNullOrWhiteSpace(_ctx.Settings.SystemBackupDirectory)
                ? Path.Combine(workDir, "system_backups")
                : _ctx.Settings.SystemBackupDirectory,
            $"sys_backup_{DateTime.Now:yyyyMMdd}.wim");

        _safeDefaults = CreateFallbackDefaults();
        SyncUnattendOptionsFromToggles();
        RefreshWinPeReadiness();

        SelectHeroSectionCommand = new RelayCommand(p =>
        {
            if (p is SimpleHeroSection section)
            {
                SelectedHeroSection = section;
            }
            else if (p is string s && Enum.TryParse<SimpleHeroSection>(s, true, out var parsed))
            {
                SelectedHeroSection = parsed;
            }
        });

        SelectWorkflowCommand = new RelayCommand(p =>
        {
            if (p is AutoWorkflowKind kind) SelectedWorkflow = kind;
            else if (p is string s && Enum.TryParse<AutoWorkflowKind>(s, true, out var parsed)) SelectedWorkflow = parsed;
        });

        ScanCommand = new AsyncRelayCommand(
            ScanAsync,
            () => !_ctx.IsBusy && (_autoModeService is not null || _driverBackupService is not null),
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

        GoToUsbCreatorCommand = new RelayCommand(() => RequestNavigateToFullPage(NavPage.UsbCreator));
        GoToSystemBackupCommand = new RelayCommand(() => RequestNavigateToFullPage(NavPage.SystemBackup));
        GoToUserDataBackupCommand = new RelayCommand(() => RequestNavigateToFullPage(NavPage.UserDataBackup));

        FetchOnlineImagesCommand = new AsyncRelayCommand(
            FetchOnlineImagesAsync,
            () => !_ctx.IsBusy && !IsOnlineDownloading && _onlineImageResolver is not null,
            OnError);

        DownloadOnlineImageCommand = new AsyncRelayCommand(
            DownloadOnlineImageAsync,
            () => !_ctx.IsBusy && !IsOnlineDownloading && _downloader is not null && SelectedOnlineCandidate is not null,
            OnError);

        CancelOnlineDownloadCommand = new RelayCommand(CancelOnlineDownload, () => IsOnlineDownloading);

        PreviewOneClickWinPeCommand = new AsyncRelayCommand(
            PreviewOneClickWinPeAsync,
            () => !_ctx.IsBusy && (_oneClickWinPeService is not null || _autoModeService is not null),
            OnError);

        OneClickEnterWinPeCommand = new AsyncRelayCommand(
            OneClickEnterWinPeAsync,
            () => CanExecuteOneClickWinPe,
            OnError);

        RefreshDriverBackupStatusCommand = new AsyncRelayCommand(
            RefreshDriverBackupStatusAsync,
            () => !_ctx.IsBusy && _driverBackupService is not null,
            OnError);

        BrowseDriverBackupDirCommand = new RelayCommand(BrowseDriverBackupDir);

        BackupDriversCommand = new AsyncRelayCommand(
            BackupDriversAsync,
            () => !_ctx.IsBusy && _driverBackupService is not null,
            OnError);

        RestoreDriversCommand = new AsyncRelayCommand(
            RestoreDriversAsync,
            () => !_ctx.IsBusy && _driverBackupService is not null,
            OnError);

        BrowseQuickBackupDestCommand = new RelayCommand(BrowseQuickBackupDest);
        BrowseQuickRestoreImageCommand = new RelayCommand(BrowseQuickRestoreImage);

        QuickSystemBackupCommand = new AsyncRelayCommand(
            QuickSystemBackupAsync,
            () => !_ctx.IsBusy && _systemBackupService is not null,
            OnError);

        QuickSystemRestoreCommand = new AsyncRelayCommand(
            QuickSystemRestoreAsync,
            () => !_ctx.IsBusy && _systemBackupService is not null,
            OnError);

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
                OnPropertyChanged(nameof(CanExecuteOneClickWinPe));
                CommandManager.InvalidateRequerySuggested();
            }
            else if (e.PropertyName == nameof(AppContextService.SystemOverview))
            {
                NotifySystemSummaryChanged();
            }
        };

        _ctx.DisksUpdated += NotifySystemSummaryChanged;

        _ctx.SettingsApplied += () =>
        {
            ResetConfirmation();
            if (string.IsNullOrWhiteSpace(_selectedBackupFolder) &&
                !string.IsNullOrWhiteSpace(_ctx.Settings.UserBackupDirectory))
            {
                _selectedBackupFolder = _ctx.Settings.UserBackupDirectory;
                OnPropertyChanged(nameof(SelectedBackupFolder));
            }
            RefreshWinPeReadiness();
            NotifySafetyStateChanged();
        };
    }

    public AppContextService Ctx => _ctx;

    public event Action? SwitchToFullModeRequested;
    public event Action<NavPage>? SwitchToFullPageRequested;

    public ObservableCollection<AutoDetectedImage> DetectedOsImages { get; } = new();
    public ObservableCollection<AutoDetectedImage> DetectedPeAssets { get; } = new();
    public ObservableCollection<AutoDetectedTargetVolume> DetectedTargetVolumes { get; } = new();
    public ObservableCollection<DiskInfo> EligibleUsbDisks { get; } = new();
    public ObservableCollection<ImageIndexInfo> ImageIndexes { get; } = new();
    public ObservableCollection<string> Diagnostics { get; } = new();
    public ObservableCollection<ResolvedDownloadCandidate> OnlineCandidates { get; } = new();

    public IReadOnlyList<string> OnlineOsChoices { get; } = new[]
    {
        "Windows 11 最新官方版 (26H2/25H2/24H2 简体中文)",
        "Windows 10 22H2 (简体中文)"
    };

    public IReadOnlyList<BackupCompression> QuickBackupCompressions { get; } = Enum.GetValues<BackupCompression>();

    public bool HasScannedOnce
    {
        get => _hasScannedOnce;
        private set => SetProperty(ref _hasScannedOnce, value);
    }

    public SimpleHeroSection SelectedHeroSection
    {
        get => _selectedHeroSection;
        set
        {
            if (SetProperty(ref _selectedHeroSection, value))
            {
                AutoWorkflowKind? mapped = value switch
                {
                    SimpleHeroSection.OsReinstall => AutoWorkflowKind.OsReinstall,
                    SimpleHeroSection.WinPeEntry => AutoWorkflowKind.WinPeProvision,
                    SimpleHeroSection.BackupAndRestore => AutoWorkflowKind.UserDataBackup,
                    SimpleHeroSection.UsbCreator => AutoWorkflowKind.UsbBootCreator,
                    _ => null
                };

                if (mapped.HasValue && _selectedWorkflow != mapped.Value)
                {
                    SelectedWorkflow = mapped.Value;
                }

                NotifyHeroSectionProperties();
            }
        }
    }

    public bool IsOsReinstallSection
    {
        get => SelectedHeroSection == SimpleHeroSection.OsReinstall;
        set { if (value) SelectedHeroSection = SimpleHeroSection.OsReinstall; }
    }

    public bool IsWinPeEntrySection
    {
        get => SelectedHeroSection == SimpleHeroSection.WinPeEntry;
        set { if (value) SelectedHeroSection = SimpleHeroSection.WinPeEntry; }
    }

    public bool IsDriverSection
    {
        get => SelectedHeroSection == SimpleHeroSection.DriverBackupRestore;
        set { if (value) SelectedHeroSection = SimpleHeroSection.DriverBackupRestore; }
    }

    public bool IsBackupRestoreSection
    {
        get => SelectedHeroSection == SimpleHeroSection.BackupAndRestore;
        set { if (value) SelectedHeroSection = SimpleHeroSection.BackupAndRestore; }
    }

    public bool IsUsbCreatorSection
    {
        get => SelectedHeroSection == SimpleHeroSection.UsbCreator;
        set { if (value) SelectedHeroSection = SimpleHeroSection.UsbCreator; }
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
                    SafeDefaults = ApplyToggleOverrides(_autoModeService.GetSafeDefaults(value, _lastDetection));
                }

                SimpleHeroSection mappedHero = value switch
                {
                    AutoWorkflowKind.OsReinstall => SimpleHeroSection.OsReinstall,
                    AutoWorkflowKind.WinPeProvision => SimpleHeroSection.WinPeEntry,
                    AutoWorkflowKind.UsbBootCreator => SimpleHeroSection.UsbCreator,
                    AutoWorkflowKind.UserDataBackup => SimpleHeroSection.BackupAndRestore,
                    _ => SimpleHeroSection.OsReinstall
                };
                if (_selectedHeroSection != mappedHero)
                {
                    _selectedHeroSection = mappedHero;
                    NotifyHeroSectionProperties();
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
                RefreshWinPeReadiness();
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
                OnPropertyChanged(nameof(CanExecuteOneClickWinPe));
                CommandManager.InvalidateRequerySuggested();
            }
        }
    }

    public string ScanStatusText
    {
        get => _scanStatusText;
        private set => SetProperty(ref _scanStatusText, value);
    }

    // Online OS Fetcher Properties
    public bool UseOnlineImageSource
    {
        get => _useOnlineImageSource;
        set
        {
            if (SetProperty(ref _useOnlineImageSource, value))
            {
                OnPropertyChanged(nameof(UseLocalImageSource));
            }
        }
    }

    public bool UseLocalImageSource
    {
        get => !_useOnlineImageSource;
        set { if (value) UseOnlineImageSource = false; }
    }

    public string SelectedOnlineOsChoice
    {
        get => _selectedOnlineOsChoice;
        set => SetProperty(ref _selectedOnlineOsChoice, value);
    }

    public ResolvedDownloadCandidate? SelectedOnlineCandidate
    {
        get => _selectedOnlineCandidate;
        set
        {
            if (SetProperty(ref _selectedOnlineCandidate, value))
            {
                OnPropertyChanged(nameof(SelectedOnlineCandidateInfoText));
                CommandManager.InvalidateRequerySuggested();
            }
        }
    }

    public string SelectedOnlineCandidateInfoText
    {
        get
        {
            if (SelectedOnlineCandidate is null)
            {
                return "尚未选择在线官方镜像，请点击“一键获取官方直链”。";
            }

            string sizeText = SelectedOnlineCandidate.ExpectedSizeBytes > 0
                ? $"{SelectedOnlineCandidate.ExpectedSizeBytes / (1024.0 * 1024 * 1024):F2} GB"
                : "未知大小";
            string sha1 = string.IsNullOrWhiteSpace(SelectedOnlineCandidate.ExpectedSha1)
                ? "无"
                : SelectedOnlineCandidate.ExpectedSha1;
            string url = SelectedOnlineCandidate.MirrorUrls.FirstOrDefault() ?? "(无直链)";
            return $"版本：{SelectedOnlineCandidate.Title} · 大小：{sizeText} · SHA-1：{sha1}\n官方直链：{url}";
        }
    }

    public string OnlineFetchStatusText
    {
        get => _onlineFetchStatusText;
        private set => SetProperty(ref _onlineFetchStatusText, value);
    }

    public bool IsOnlineDownloading
    {
        get => _isOnlineDownloading;
        private set
        {
            if (SetProperty(ref _isOnlineDownloading, value))
            {
                CommandManager.InvalidateRequerySuggested();
            }
        }
    }

    public double OnlineDownloadPercentage
    {
        get => _onlineDownloadPercentage;
        private set => SetProperty(ref _onlineDownloadPercentage, value);
    }

    public string OnlineDownloadStatusText
    {
        get => _onlineDownloadStatusText;
        private set => SetProperty(ref _onlineDownloadStatusText, value);
    }

    // Plain Chinese Toggles
    public bool SkipOobeStraightToDesktop
    {
        get => _skipOobeStraightToDesktop;
        set
        {
            if (SetProperty(ref _skipOobeStraightToDesktop, value))
            {
                _safeDefaults = _safeDefaults with { ForceLocalAdmin = value, InjectUnattend = true };
                SyncUnattendOptionsFromToggles();
                ResetConfirmation();
                NotifySafetyStateChanged();
            }
        }
    }

    public bool AutoBackupDrivers
    {
        get => _autoBackupDrivers;
        set
        {
            if (SetProperty(ref _autoBackupDrivers, value))
            {
                _safeDefaults = _safeDefaults with { ExportDrivers = value };
                OnPropertyChanged(nameof(SafeDefaults));
                OnPropertyChanged(nameof(SafeDefaultsSummaryText));
                ResetConfirmation();
                NotifySafetyStateChanged();
            }
        }
    }

    public bool BypassWin11Requirements
    {
        get => _bypassWin11Requirements;
        set
        {
            if (SetProperty(ref _bypassWin11Requirements, value))
            {
                _safeDefaults = _safeDefaults with { BypassWin11Requirements = value };
                SyncUnattendOptionsFromToggles();
                ResetConfirmation();
                NotifySafetyStateChanged();
            }
        }
    }

    public bool OptimizePostInstall
    {
        get => _optimizePostInstall;
        set
        {
            if (SetProperty(ref _optimizePostInstall, value))
            {
                _classicContextMenu = value;
                _preserveWifiProfiles = value;
                _removeBloatware = value;
                _disableTelemetry = value;
                OnPropertyChanged(nameof(ClassicContextMenu));
                OnPropertyChanged(nameof(PreserveWifiProfiles));
                OnPropertyChanged(nameof(RemoveBloatware));
                OnPropertyChanged(nameof(DisableTelemetry));
                SyncUnattendOptionsFromToggles();
                ResetConfirmation();
            }
        }
    }

    public bool ClassicContextMenu
    {
        get => _classicContextMenu;
        set
        {
            if (SetProperty(ref _classicContextMenu, value))
            {
                SyncOptimizeParentFlag();
                SyncUnattendOptionsFromToggles();
                ResetConfirmation();
            }
        }
    }

    public bool PreserveWifiProfiles
    {
        get => _preserveWifiProfiles;
        set
        {
            if (SetProperty(ref _preserveWifiProfiles, value))
            {
                SyncOptimizeParentFlag();
                SyncUnattendOptionsFromToggles();
                ResetConfirmation();
            }
        }
    }

    public bool RemoveBloatware
    {
        get => _removeBloatware;
        set
        {
            if (SetProperty(ref _removeBloatware, value))
            {
                SyncOptimizeParentFlag();
                SyncUnattendOptionsFromToggles();
                ResetConfirmation();
            }
        }
    }

    public bool DisableTelemetry
    {
        get => _disableTelemetry;
        set
        {
            if (SetProperty(ref _disableTelemetry, value))
            {
                SyncOptimizeParentFlag();
                SyncUnattendOptionsFromToggles();
                ResetConfirmation();
            }
        }
    }

    public bool DisableDefender
    {
        get => _disableDefender;
        set
        {
            if (SetProperty(ref _disableDefender, value))
            {
                SyncUnattendOptionsFromToggles();
                ResetConfirmation();
            }
        }
    }

    public bool ShowAdvancedOptimizeOptions
    {
        get => _showAdvancedOptimizeOptions;
        set => SetProperty(ref _showAdvancedOptimizeOptions, value);
    }

    // One-Click WinPE Properties
    public bool OneClickPeRebootImmediately
    {
        get => _oneClickPeRebootImmediately;
        set
        {
            if (SetProperty(ref _oneClickPeRebootImmediately, value))
            {
                ResetConfirmation();
                NotifySafetyStateChanged();
            }
        }
    }

    public bool IsCustomWinPeReady
    {
        get => _isCustomWinPeReady;
        private set => SetProperty(ref _isCustomWinPeReady, value);
    }

    public string WinPeReadinessText
    {
        get => _winPeReadinessText;
        private set => SetProperty(ref _winPeReadinessText, value);
    }

    public string OneClickPeStatusText
    {
        get => _oneClickPeStatusText;
        private set => SetProperty(ref _oneClickPeStatusText, value);
    }

    // Driver Backup/Restore Properties
    public string DriverBackupDirectory
    {
        get => _driverBackupDirectory;
        set => SetProperty(ref _driverBackupDirectory, value ?? string.Empty);
    }

    public DriverBackupSummary? LatestDriverBackup
    {
        get => _latestDriverBackup;
        private set => SetProperty(ref _latestDriverBackup, value);
    }

    public string DriverBackupStatusText
    {
        get => _driverBackupStatusText;
        private set => SetProperty(ref _driverBackupStatusText, value);
    }

    // Quick Backup/Restore Properties
    public string QuickSystemBackupPath
    {
        get => _quickSystemBackupPath;
        set => SetProperty(ref _quickSystemBackupPath, value ?? string.Empty);
    }

    public BackupCompression QuickSystemBackupCompression
    {
        get => _quickSystemBackupCompression;
        set => SetProperty(ref _quickSystemBackupCompression, value);
    }

    public string QuickSystemRestoreImagePath
    {
        get => _quickSystemRestoreImagePath;
        set => SetProperty(ref _quickSystemRestoreImagePath, value ?? string.Empty);
    }

    // System & Boot Summary Banner Properties
    public string OsSummaryText => _ctx.SystemOverview is { } ov
        ? $"{ov.OsName} (Build {ov.BuildNumber})"
        : "正在检测本机系统...";

    public string HardwareSummaryText => _ctx.SystemOverview is { } ov
        ? $"{ov.CpuCores} 核 {ov.CpuLogicalProcessors} 线程 · {ov.TotalRamBytes / (1024.0 * 1024 * 1024):F0} GB 内存"
        : "CPU / 内存检测中...";

    public string FirmwareSummaryText => _ctx.SystemOverview is { } ov
        ? $"{(ov.FirmwareMode == FirmwareMode.Uefi ? "UEFI" : ov.FirmwareMode == FirmwareMode.LegacyBios ? "Legacy BIOS" : "未知固件")} · {(ov.SecureBootEnabled == true ? "安全启动 开" : ov.SecureBootEnabled == false ? "安全启动 关" : "安全启动 未知")}"
        : "固件检测中...";

    public string TpmSummaryText => _ctx.SystemOverview is { } ov
        ? (ov.TpmReady ? $"TPM {ov.TpmVersion} 就绪" : ov.TpmPresent ? "TPM 存在但未就绪" : "未检测到 TPM")
        : "TPM 检测中...";

    public string SystemDriveFreeSummaryText
    {
        get
        {
            var sysVol = DetectedTargetVolumes.FirstOrDefault(v => v.IsSystemOrBoot)
                ?? DetectedTargetVolumes.FirstOrDefault();
            if (sysVol is not null && sysVol.TotalBytes > 0)
            {
                return $"{sysVol.RootPath.TrimEnd('\\')} 可用 {FormatBytes(sysVol.FreeBytes)} / {FormatBytes(sysVol.TotalBytes)}";
            }

            try
            {
                string? sysRoot = Path.GetPathRoot(Environment.SystemDirectory);
                if (!string.IsNullOrWhiteSpace(sysRoot))
                {
                    var di = new DriveInfo(sysRoot);
                    if (di.IsReady)
                    {
                        return $"{sysRoot.TrimEnd('\\')} 可用 {FormatBytes(di.AvailableFreeSpace)} / {FormatBytes(di.TotalSize)}";
                    }
                }
            }
            catch
            {
                // Ignore restricted drive info.
            }

            return "系统盘空间检测中...";
        }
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

    public bool CanExecuteOneClickWinPe =>
        !_ctx.IsBusy &&
        (_oneClickWinPeService is not null || _autoModeService is not null) &&
        (_ctx.DryRunMode || IsExplicitConfirmationChecked);

    public string SelectedWorkflowTitle => SelectedWorkflow switch
    {
        AutoWorkflowKind.OsReinstall => "一键重装系统",
        AutoWorkflowKind.WinPeProvision => "一键进入 PE",
        AutoWorkflowKind.UsbBootCreator => "一键制作启动 U 盘",
        AutoWorkflowKind.UserDataBackup => "备份与还原",
        _ => "自动模式任务"
    };

    public string SelectedWorkflowDescription => SelectedWorkflow switch
    {
        AutoWorkflowKind.OsReinstall => "支持在线自动解析微软官方原版 ESD/ISO 或选择本地镜像，智能识别系统分区并自动启用 WinPE 离线安装、OOBE 跳过与驱动备份还原。",
        AutoWorkflowKind.WinPeProvision => "自动准备内置图形安装器的定制 WinPE，写入一次性 /bootsequence 引导并重启直接进入 PE 维护系统。",
        AutoWorkflowKind.UsbBootCreator => "严格过滤系统盘与固定磁盘，仅允许选择合规 USB 移动设备，按 UEFI + exFAT 双分区安全方案制作启动盘。",
        AutoWorkflowKind.UserDataBackup => "一站式备份个人重要数据（文档/桌面/收藏夹）、离线捕获系统 WIM 备份及系统映像还原。",
        _ => string.Empty
    };

    public string SafeDefaultsSummaryText => SelectedWorkflow switch
    {
        AutoWorkflowKind.OsReinstall =>
            $"当前策略：跳过 OOBE 直达桌面 ({BoolLabel(SkipOobeStraightToDesktop)}) · 自动备份/还原驱动 ({BoolLabel(SafeDefaults.ExportDrivers)}) · 绕过 Win11 检查 ({BoolLabel(SafeDefaults.BypassWin11Requirements)}) · 固定分区格式化已禁用 (FormatTarget=False)。",
        AutoWorkflowKind.WinPeProvision =>
            $"引导策略：菜单“{GetBcdLabel()}” · 自动构建定制 WinPE (jsyos_pe_patched.wim) · 写入前自动导出 BCD 备份。",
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
                    $"真实部署确认：目标分区 {(string.IsNullOrWhiteSpace(SelectedTargetRoot) ? "(未选择)" : SelectedTargetRoot)} · 镜像 {(string.IsNullOrWhiteSpace(SelectedImagePath) ? "(请先下载或选择镜像)" : SelectedImagePath)} (索引 #{SelectedImageIndex})。系统盘采用 WinPE 离线安全部署，不格式化运行中分区。",
                AutoWorkflowKind.WinPeProvision =>
                    $"真实写入确认：将准备定制 WinPE 并写入 BCD 菜单“{GetBcdLabel()}”，{(OneClickPeRebootImmediately ? "写入一次性引导后立即重启进入 PE。" : "仅配置引导，不立即重启。")}",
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
        : (IsDestructiveWorkflow ? $"执行：{SelectedWorkflowTitle}" : $"开始执行：{SelectedWorkflowTitle}");

    public ICommand SelectHeroSectionCommand { get; }
    public ICommand SelectWorkflowCommand { get; }
    public ICommand ScanCommand { get; }
    public ICommand BrowseImageCommand { get; }
    public ICommand BrowseTargetFolderCommand { get; }
    public ICommand BrowsePeWimCommand { get; }
    public ICommand BrowsePeSdiCommand { get; }
    public ICommand PreviewPlanCommand { get; }
    public ICommand ExecuteCommand { get; }
    public ICommand SwitchToFullModeCommand { get; }
    public ICommand GoToUsbCreatorCommand { get; }
    public ICommand GoToSystemBackupCommand { get; }
    public ICommand GoToUserDataBackupCommand { get; }

    public ICommand FetchOnlineImagesCommand { get; }
    public ICommand DownloadOnlineImageCommand { get; }
    public ICommand CancelOnlineDownloadCommand { get; }

    public ICommand PreviewOneClickWinPeCommand { get; }
    public ICommand OneClickEnterWinPeCommand { get; }

    public ICommand RefreshDriverBackupStatusCommand { get; }
    public ICommand BrowseDriverBackupDirCommand { get; }
    public ICommand BackupDriversCommand { get; }
    public ICommand RestoreDriversCommand { get; }

    public ICommand BrowseQuickBackupDestCommand { get; }
    public ICommand BrowseQuickRestoreImageCommand { get; }
    public ICommand QuickSystemBackupCommand { get; }
    public ICommand QuickSystemRestoreCommand { get; }

    public async Task ScanAsync()
    {
        if (_autoModeService is null)
        {
            await RefreshDriverBackupStatusAsync();
            ScanStatusText = "自动检测服务不可用，已刷新驱动备份状态。";
            return;
        }

        _ctx.IsBusy = true;
        _ctx.SetProgress("极简模式", 25, "正在检测本机硬件、镜像、WinPE、NTFS 分区与驱动备份...");
        try
        {
            if (_ctx.SystemOverview is null && _hardwareInspector is not null)
            {
                try
                {
                    _ctx.SystemOverview = await _hardwareInspector.InspectAsync();
                }
                catch (Exception ex)
                {
                    _ctx.Log.Warn("AutoMode", $"Hardware inspect warning: {ex.Message}");
                }
            }

            AutoModeDetectionResult detection = await _autoModeService.DetectAsync(_ctx.Settings);
            _lastDetection = detection;
            AutoModeSafeDefaults defaults = ApplyToggleOverrides(_autoModeService.GetSafeDefaults(SelectedWorkflow, detection));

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
                    if (string.IsNullOrWhiteSpace(QuickSystemRestoreImagePath))
                    {
                        QuickSystemRestoreImagePath = recOs.FilePath;
                    }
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
                RefreshWinPeReadiness();
                NotifySystemSummaryChanged();
                ScanStatusText =
                    $"系统扫描就绪：本地镜像 {detection.OsImages.Count} 个 · WinPE 资产 {detection.PeAssets.Count} 个 · NTFS 分区 {detection.TargetVolumes.Count} 个 · USB 设备 {detection.EligibleUsbDisks.Count} 个";
            });

            await RefreshDriverBackupStatusCoreAsync();

            _ctx.Log.Info("AutoMode", ScanStatusText);
            _ctx.SetProgress("极简模式", 100, ScanStatusText);
            _ctx.RefreshLogs();
        }
        finally
        {
            _ctx.IsBusy = false;
        }
    }

    public async Task FetchOnlineImagesAsync()
    {
        if (_onlineImageResolver is null)
        {
            OnlineFetchStatusText = "在线镜像解析服务未注入。";
            return;
        }

        _ctx.IsBusy = true;
        string osFilter = SelectedOnlineOsChoice.Contains("10", StringComparison.OrdinalIgnoreCase)
            ? "Windows 10"
            : "Windows 11";
        OnlineFetchStatusText = $"正在从微软官方渠道解析 {osFilter} (简体中文 x64) 下载直链...";
        _ctx.SetProgress("在线镜像解析", 35, OnlineFetchStatusText);

        try
        {
            IReadOnlyList<ResolvedDownloadCandidate> candidates =
                await _onlineImageResolver.FetchRecommendedImagesAsync(osFilter, "zh-cn");

            AppContextService.RunOnUi(() =>
            {
                OnlineCandidates.Clear();
                foreach (var c in candidates)
                {
                    OnlineCandidates.Add(c);
                }

                SelectedOnlineCandidate = OnlineCandidates.FirstOrDefault();
                if (SelectedOnlineCandidate is not null)
                {
                    string sizeText = SelectedOnlineCandidate.ExpectedSizeBytes > 0
                        ? $"{SelectedOnlineCandidate.ExpectedSizeBytes / (1024.0 * 1024 * 1024):F2} GB"
                        : "未知大小";
                    OnlineFetchStatusText = $"已解析 {candidates.Count} 个官方直链：当前选中 {SelectedOnlineCandidate.Title} ({sizeText})";
                }
                else
                {
                    OnlineFetchStatusText = "未解析到可用官方直链，请检查网络连接或切换到本地镜像。";
                }
            });

            _ctx.SetProgress("在线镜像解析", 100, OnlineFetchStatusText);
            _ctx.RefreshLogs();
        }
        finally
        {
            _ctx.IsBusy = false;
        }
    }

    public async Task DownloadOnlineImageAsync()
    {
        if (_downloader is null || SelectedOnlineCandidate is null)
        {
            return;
        }

        if (SelectedOnlineCandidate.MirrorUrls.Count == 0)
        {
            _ctx.Dialogs.ShowError("无可用直链", "当前选中的在线候选项没有可下载的直链地址。");
            return;
        }

        string downloadDir = string.IsNullOrWhiteSpace(_ctx.Settings.DownloadDirectory)
            ? Path.Combine(GetWorkspaceDirectory(), "downloads")
            : _ctx.Settings.DownloadDirectory;
        Directory.CreateDirectory(downloadDir);

        string primaryUrl = SelectedOnlineCandidate.MirrorUrls[0];
        string ext = primaryUrl.Contains(".esd", StringComparison.OrdinalIgnoreCase) ||
                     SelectedOnlineCandidate.Title.Contains(".esd", StringComparison.OrdinalIgnoreCase)
            ? ".esd"
            : ".iso";
        string safeId = SanitizeFileName(SelectedOnlineCandidate.Id, "windows_official");
        string destPath = Path.Combine(downloadDir, $"{safeId}{ext}");

        if (_ctx.DryRunMode)
        {
            OnlineDownloadPercentage = 100;
            OnlineDownloadStatusText = $"[Dry-Run] 计划下载 {SelectedOnlineCandidate.Title} -> {destPath}";
            _ctx.ReportResult(
                new OperationResult(
                    true,
                    OnlineDownloadStatusText,
                    new[] { $"Download {primaryUrl} -> \"{destPath}\"" },
                    Array.Empty<string>()),
                "在线镜像下载");
            return;
        }

        _onlineDownloadCts?.Cancel();
        _onlineDownloadCts?.Dispose();
        var cts = new CancellationTokenSource();
        _onlineDownloadCts = cts;
        IsOnlineDownloading = true;
        OnlineDownloadPercentage = 0;
        OnlineDownloadStatusText = $"正在下载 {SelectedOnlineCandidate.Title} -> {destPath} ...";

        try
        {
            var item = new CatalogItem(
                Id: SelectedOnlineCandidate.Id,
                Title: SelectedOnlineCandidate.Title,
                Category: SelectedOnlineCandidate.Edition,
                Architecture: SelectedOnlineCandidate.Architecture,
                Version: SelectedOnlineCandidate.Version,
                ExpectedSizeBytes: SelectedOnlineCandidate.ExpectedSizeBytes,
                ExpectedSha256: SelectedOnlineCandidate.ExpectedSha256 ?? string.Empty,
                ExpectedMd5: SelectedOnlineCandidate.ExpectedMd5,
                DirectDownloadUrl: primaryUrl,
                MirrorUrls: SelectedOnlineCandidate.MirrorUrls.Skip(1).ToList(),
                OfficialPortalUrl: null,
                IsWinPe: false,
                ExpectedSha1: SelectedOnlineCandidate.ExpectedSha1);

            var progress = new Progress<DownloadProgress>(p =>
            {
                OnlineDownloadPercentage = p.Percentage;
                string totalStr = p.TotalBytes is > 0 ? $" / {p.TotalBytes.Value / (1024.0 * 1024):F1} MB" : "";
                OnlineDownloadStatusText = $"{p.StatusMessage} · {p.SpeedKbps:F1} KB/s ({p.BytesReceived / (1024.0 * 1024):F1} MB{totalStr})";
                _ctx.SetProgress("下载官方镜像", p.Percentage, OnlineDownloadStatusText);
            });

            OperationResult result = await _downloader.DownloadAsync(
                item,
                destPath,
                Math.Clamp(_ctx.Settings.DownloadThreads, 1, 16),
                _ctx.Settings.SpeedWatchdogMinKbps,
                _ctx.Settings.WatchdogTimeoutSeconds,
                progress,
                cts.Token);

            if (result.Success)
            {
                string finalFile = result.ProducedArtifacts.FirstOrDefault() ?? destPath;
                OnlineDownloadPercentage = 100;
                OnlineDownloadStatusText = $"下载并校验完成：{finalFile}";
                SelectedImagePath = finalFile;
                UseLocalImageSource = true;
            }
            else
            {
                OnlineDownloadStatusText = result.Summary;
            }

            _ctx.ReportResult(result, "下载官方系统镜像");
        }
        catch (OperationCanceledException)
        {
            OnlineDownloadStatusText = "已暂停下载（保留 .part 断点文件，可随时续传）。";
            _ctx.Log.Warn("AutoMode", $"Online download cancelled for {destPath}.");
            _ctx.RefreshLogs();
        }
        finally
        {
            if (ReferenceEquals(_onlineDownloadCts, cts))
            {
                _onlineDownloadCts = null;
            }
            cts.Dispose();
            IsOnlineDownloading = false;
        }
    }

    private void CancelOnlineDownload()
    {
        try
        {
            _onlineDownloadCts?.Cancel();
        }
        catch (ObjectDisposedException)
        {
            // Ignore already disposed CTS.
        }
    }

    public async Task PreviewOneClickWinPeAsync()
    {
        if (_oneClickWinPeService is null)
        {
            await PreviewPlanAsync();
            return;
        }

        OneClickWinPeRequest req = BuildOneClickWinPeRequest();
        OperationPlan plan = await _oneClickWinPeService.PreviewEnterWinPeAsync(req);
        _ctx.Dialogs.ShowPlanPreview(plan with { DryRun = _ctx.DryRunMode });
    }

    public async Task OneClickEnterWinPeAsync()
    {
        if (_oneClickWinPeService is null)
        {
            SelectedWorkflow = AutoWorkflowKind.WinPeProvision;
            await ExecuteAsync();
            return;
        }

        OneClickWinPeRequest req = BuildOneClickWinPeRequest();
        OperationPlan plan = await _oneClickWinPeService.PreviewEnterWinPeAsync(req);
        if (!plan.CanExecute)
        {
            _ctx.Dialogs.ShowError("一键进入 PE 参数未就绪", plan.BlockingReason ?? "请检查工作区与 JsyOsPeAgent.exe。");
            return;
        }

        if (!_ctx.DryRunMode)
        {
            if (!IsExplicitConfirmationChecked)
            {
                _ctx.Dialogs.ShowError(
                    "需要显式安全确认",
                    "当前为真实写入模式，请先勾选下方安全确认复选框后再点击“一键进入 PE”。");
                return;
            }

            string rebootHint = req.RebootImmediately
                ? "确认后将写入一次性 /bootsequence 并立即重启电脑直达 WinPE！"
                : "确认后将准备定制 WinPE 并写入一次性 /bootsequence（暂不自动重启）。";

            bool confirmed = _ctx.Dialogs.Confirm(
                "确认一键进入 WinPE",
                $"即将准备内置 JSYOS 图形安装器的定制 WinPE 并写入一次性引导：\n\n" +
                $"工作区 PE：{Path.Combine(req.WorkspaceDirectory, "pe", "jsyos_pe_patched.wim")}\n" +
                $"引导菜单：{req.MenuLabel}\n\n" +
                rebootHint,
                req.RebootImmediately ? "立即准备并重启进 PE" : "仅准备引导",
                isDanger: req.RebootImmediately);

            if (!confirmed)
            {
                return;
            }
        }

        _ctx.IsBusy = true;
        OneClickPeStatusText = "正在自动准备定制 WinPE 并写入一次性引导...";
        _ctx.SetProgress("一键进入 PE", 10, OneClickPeStatusText);
        try
        {
            var progress = new Progress<OperationProgress>(p => _ctx.SetProgress(p.Stage, p.Percentage, p.Message));
            OperationResult result = await _oneClickWinPeService.EnterWinPeAsync(req, _ctx.DryRunMode, progress);
            OneClickPeStatusText = result.Summary;
            RefreshWinPeReadiness();
            _ctx.ReportResult(result, "一键进入 WinPE");
        }
        finally
        {
            ResetConfirmation();
            _ctx.IsBusy = false;
        }
    }

    public async Task RefreshDriverBackupStatusAsync()
    {
        if (_driverBackupService is null) return;
        await RefreshDriverBackupStatusCoreAsync();
    }

    private async Task RefreshDriverBackupStatusCoreAsync()
    {
        if (_driverBackupService is null) return;
        try
        {
            string inspectRoot = string.IsNullOrWhiteSpace(DriverBackupDirectory)
                ? GetWorkspaceDirectory()
                : DriverBackupDirectory;
            DriverBackupSummary? summary = await _driverBackupService.InspectLatestBackupAsync(inspectRoot);
            if (summary is null && !string.Equals(inspectRoot, GetWorkspaceDirectory(), StringComparison.OrdinalIgnoreCase))
            {
                summary = await _driverBackupService.InspectLatestBackupAsync(GetWorkspaceDirectory());
            }

            AppContextService.RunOnUi(() =>
            {
                LatestDriverBackup = summary;
                DriverBackupStatusText = summary is not null
                    ? $"已发现驱动备份：{summary.InfCount} 个驱动包 ({FormatBytes(summary.TotalBytes)}) · 路径 {summary.BackupDirectory} · 备份时间 {summary.CreatedUtc.ToLocalTime():yyyy-MM-dd HH:mm}"
                    : "尚未检测到驱动备份（点击“一键备份当前驱动”将导出全部第三方硬件驱动到工作区）。";
            });
        }
        catch (Exception ex)
        {
            _ctx.Log.Warn("AutoMode", $"Inspect driver backup warning: {ex.Message}");
        }
    }

    public async Task BackupDriversAsync()
    {
        if (_driverBackupService is null)
        {
            _ctx.Dialogs.ShowError("驱动服务未就绪", "DriverBackupService 未注入。");
            return;
        }

        string osTag = _ctx.SystemOverview?.BuildNumber ?? "Win";
        string archTag = RuntimeInformation.OSArchitecture.ToString();
        string baseRoot = string.IsNullOrWhiteSpace(DriverBackupDirectory)
            ? Path.Combine(GetWorkspaceDirectory(), "driverbackup")
            : DriverBackupDirectory.Trim();
        string destDir = Path.GetFileName(baseRoot.TrimEnd('\\', '/')).Equals("driverbackup", StringComparison.OrdinalIgnoreCase)
            ? Path.Combine(baseRoot, $"win_{osTag}_{archTag}")
            : baseRoot;

        _ctx.IsBusy = true;
        _ctx.SetProgress("驱动备份", 15, $"正在导出当前系统驱动到 {destDir}...");
        try
        {
            var progress = new Progress<OperationProgress>(p => _ctx.SetProgress(p.Stage, p.Percentage, p.Message));
            OperationResult result = await _driverBackupService.BackupDriversAsync(destDir, _ctx.DryRunMode, progress);
            await RefreshDriverBackupStatusCoreAsync();
            _ctx.ReportResult(result, "一键备份驱动");
        }
        finally
        {
            _ctx.IsBusy = false;
        }
    }

    public async Task RestoreDriversAsync()
    {
        if (_driverBackupService is null)
        {
            _ctx.Dialogs.ShowError("驱动服务未就绪", "DriverBackupService 未注入。");
            return;
        }

        string? sourceDir = LatestDriverBackup?.BackupDirectory;
        if (string.IsNullOrWhiteSpace(sourceDir) || !Directory.Exists(sourceDir))
        {
            sourceDir = DriverBackupDirectory;
        }

        OperationPlan plan = await _driverBackupService.PreviewRestoreAsync(sourceDir, offlineTargetRoot: null);
        if (!plan.CanExecute)
        {
            _ctx.Dialogs.ShowError("无法恢复驱动", plan.BlockingReason ?? "请先备份驱动或选择包含 .inf 驱动包的目录。");
            return;
        }

        if (!_ctx.DryRunMode)
        {
            bool ok = _ctx.Dialogs.Confirm(
                "确认一键恢复/安装驱动",
                $"将从以下目录扫描并安装驱动到当前系统：\n{sourceDir}\n\n部分显卡或芯片组驱动安装完成后可能需要重启生效。",
                "开始恢复驱动",
                isDanger: false);
            if (!ok) return;
        }

        _ctx.IsBusy = true;
        _ctx.SetProgress("驱动恢复", 15, $"正在从 {sourceDir} 恢复驱动...");
        try
        {
            var progress = new Progress<OperationProgress>(p => _ctx.SetProgress(p.Stage, p.Percentage, p.Message));
            OperationResult result = await _driverBackupService.RestoreDriversAsync(sourceDir, offlineTargetRoot: null, _ctx.DryRunMode, progress);
            _ctx.ReportResult(result, "一键恢复驱动");
        }
        finally
        {
            _ctx.IsBusy = false;
        }
    }

    public async Task QuickSystemBackupAsync()
    {
        if (_systemBackupService is null)
        {
            _ctx.Dialogs.ShowError("系统备份服务未就绪", "SystemBackupService 未注入。");
            return;
        }

        string sourceRoot = SelectedTargetVolume?.RootPath ?? (Path.GetPathRoot(Environment.SystemDirectory) ?? "C:\\");
        string destWim = string.IsNullOrWhiteSpace(QuickSystemBackupPath)
            ? Path.Combine(GetWorkspaceDirectory(), "system_backups", $"sys_backup_{DateTime.Now:yyyyMMdd}.wim")
            : QuickSystemBackupPath.Trim();

        var req = new SystemBackupRequest(
            SourcePathOrVolume: sourceRoot,
            DestinationWimPath: destWim,
            ImageName: $"JSYOS_System_{DateTime.Now:yyyyMMdd}",
            Compression: QuickSystemBackupCompression,
            UseWinPeOfflineHandoff: true,
            WorkingDirectory: GetWorkspaceDirectory());

        OperationPlan plan = await _systemBackupService.PreviewBackupAsync(req);
        if (!plan.CanExecute)
        {
            _ctx.Dialogs.ShowError("系统备份参数受阻", plan.BlockingReason ?? "请检查源盘与备份输出路径（禁止备份到同一分区）。");
            return;
        }

        if (!_ctx.DryRunMode)
        {
            bool ok = _ctx.Dialogs.Confirm(
                "确认生成系统离线备份任务",
                $"源系统分区：{req.SourcePathOrVolume}\n" +
                $"备份输出 WIM：{req.DestinationWimPath}\n" +
                $"模式：WinPE 离线安全捕获（自动生成 jsyos_pe_task.json）\n\n" +
                "任务生成后，进入“一键进入 PE”重启即可自动完成全盘系统捕获。",
                "生成系统备份任务",
                isDanger: false);
            if (!ok) return;
        }

        _ctx.IsBusy = true;
        try
        {
            var progress = new Progress<OperationProgress>(p => _ctx.SetProgress(p.Stage, p.Percentage, p.Message));
            OperationResult result = await _systemBackupService.BackupAsync(req, _ctx.DryRunMode, progress);
            _ctx.ReportResult(result, "一键备份系统");
        }
        finally
        {
            _ctx.IsBusy = false;
        }
    }

    public async Task QuickSystemRestoreAsync()
    {
        if (_systemBackupService is null)
        {
            _ctx.Dialogs.ShowError("系统还原服务未就绪", "SystemBackupService 未注入。");
            return;
        }

        string targetRoot = string.IsNullOrWhiteSpace(SelectedTargetRoot)
            ? (Path.GetPathRoot(Environment.SystemDirectory) ?? "C:\\")
            : SelectedTargetRoot;

        var req = new SystemRestoreRequest(
            SourceImagePath: QuickSystemRestoreImagePath.Trim(),
            ImageIndex: 1,
            TargetPathOrVolume: targetRoot,
            UseWinPeOfflineHandoff: true,
            WorkingDirectory: GetWorkspaceDirectory());

        OperationPlan plan = await _systemBackupService.PreviewRestoreAsync(req);
        if (!plan.CanExecute)
        {
            _ctx.Dialogs.ShowError("系统还原参数受阻", plan.BlockingReason ?? "请先选择有效的 .wim / .esd / .gho 备份文件。");
            return;
        }

        if (!_ctx.DryRunMode)
        {
            bool ok = _ctx.Dialogs.Confirm(
                "确认生成系统离线还原任务",
                $"备份映像：{req.SourceImagePath}\n" +
                $"目标分区：{req.TargetPathOrVolume}\n" +
                $"模式：WinPE 离线安全还原（自动生成 jsyos_pe_task.json）\n\n" +
                "确认继续生成离线还原任务吗？",
                "生成系统还原任务",
                isDanger: true);
            if (!ok) return;
        }

        _ctx.IsBusy = true;
        try
        {
            var progress = new Progress<OperationProgress>(p => _ctx.SetProgress(p.Stage, p.Percentage, p.Message));
            OperationResult result = await _systemBackupService.RestoreAsync(req, _ctx.DryRunMode, progress);
            _ctx.ReportResult(result, "一键还原系统");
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
                    "当前为真实写入模式，请先勾选安全确认复选框，核对目标磁盘/分区与映像后再执行。");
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
        _ctx.SetProgress("极简模式", 10, $"正在执行 {SelectedWorkflowTitle}...");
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

    public void Dispose()
    {
        CancelOnlineDownload();
        _imageIndexCts?.Cancel();
        _imageIndexCts?.Dispose();
    }

    private void RequestNavigateToFullPage(NavPage page)
    {
        if (_onNavigateToFullPage is not null)
        {
            _onNavigateToFullPage(page);
        }
        else if (SwitchToFullPageRequested is not null)
        {
            SwitchToFullPageRequested.Invoke(page);
        }
        else
        {
            _onSwitchToFullMode?.Invoke();
            SwitchToFullModeRequested?.Invoke();
        }
    }

    private void NotifyHeroSectionProperties()
    {
        OnPropertyChanged(nameof(IsOsReinstallSection));
        OnPropertyChanged(nameof(IsWinPeEntrySection));
        OnPropertyChanged(nameof(IsDriverSection));
        OnPropertyChanged(nameof(IsBackupRestoreSection));
        OnPropertyChanged(nameof(IsUsbCreatorSection));
    }

    private void NotifySystemSummaryChanged()
    {
        OnPropertyChanged(nameof(OsSummaryText));
        OnPropertyChanged(nameof(HardwareSummaryText));
        OnPropertyChanged(nameof(FirmwareSummaryText));
        OnPropertyChanged(nameof(TpmSummaryText));
        OnPropertyChanged(nameof(SystemDriveFreeSummaryText));
    }

    private void RefreshWinPeReadiness()
    {
        string peDir = Path.Combine(GetWorkspaceDirectory(), "pe");
        string patchedWim = Path.Combine(peDir, "jsyos_pe_patched.wim");
        string patchedSdi = Path.Combine(peDir, "boot.sdi");

        if (File.Exists(patchedWim) && File.Exists(patchedSdi))
        {
            IsCustomWinPeReady = true;
            WinPeReadinessText = "定制 WinPE 已就绪 (jsyos_pe_patched.wim)";
        }
        else if (!string.IsNullOrWhiteSpace(SelectedPeWimPath) && File.Exists(SelectedPeWimPath))
        {
            IsCustomWinPeReady = true;
            WinPeReadinessText = $"已探测 PE 基础镜像 ({Path.GetFileName(SelectedPeWimPath)})";
        }
        else
        {
            IsCustomWinPeReady = false;
            WinPeReadinessText = "将自动从本机 WinRE 生成定制 WinPE";
        }
    }

    private void SyncOptimizeParentFlag()
    {
        bool anyEnabled = ClassicContextMenu || PreserveWifiProfiles || RemoveBloatware || DisableTelemetry;
        if (_optimizePostInstall != anyEnabled)
        {
            _optimizePostInstall = anyEnabled;
            OnPropertyChanged(nameof(OptimizePostInstall));
        }
    }

    private void SyncUnattendOptionsFromToggles()
    {
        UnattendOptions current = _ctx.Settings.DefaultUnattend ?? new UnattendOptions();
        _ctx.Settings.DefaultUnattend = current with
        {
            BypassWin11Requirements = _bypassWin11Requirements,
            SkipMicrosoftAccountAndForceLocalAdmin = _skipOobeStraightToDesktop,
            AutoLogonAdmin = _skipOobeStraightToDesktop,
            SkipOobeStraightToDesktop = _skipOobeStraightToDesktop,
            ClassicContextMenu = _classicContextMenu,
            PreserveWifiProfiles = _preserveWifiProfiles,
            RemoveBloatware = _removeBloatware,
            DisableTelemetry = _disableTelemetry,
            DisableDefender = _disableDefender
        };
    }

    private AutoModeSafeDefaults ApplyToggleOverrides(AutoModeSafeDefaults defaults) => defaults with
    {
        ExportDrivers = _autoBackupDrivers,
        BypassWin11Requirements = _bypassWin11Requirements,
        ForceLocalAdmin = _skipOobeStraightToDesktop,
        InjectUnattend = true,
        FormatTargetBeforeDeploy = false
    };

    private OneClickWinPeRequest BuildOneClickWinPeRequest()
    {
        string workDir = GetWorkspaceDirectory();
        string agentPath = new[]
        {
            Path.Combine(AppContext.BaseDirectory, "JsyOsPeAgent.exe"),
            Path.Combine(AppPaths.RootDir, "app", "JsyOsPeAgent.exe"),
            Path.Combine(AppPaths.RootDir, "app", "portable", "JsyOsPeAgent.exe")
        }.FirstOrDefault(File.Exists) ?? Path.Combine(AppPaths.RootDir, "app", "JsyOsPeAgent.exe");

        return new OneClickWinPeRequest(
            WorkspaceDirectory: workDir,
            PeAgentExePath: agentPath,
            MenuLabel: GetBcdLabel(),
            TimeoutSeconds: Math.Max(0, _ctx.Settings.BcdTimeoutSeconds),
            ForceRebuildPatchedPe: false,
            RebootImmediately: OneClickPeRebootImmediately,
            EmbeddedTaskManifest: null);
    }

    private string GetWorkspaceDirectory() => string.IsNullOrWhiteSpace(_ctx.Settings.WorkingDirectory)
        ? AppPaths.DefaultWorkspaceDir
        : _ctx.Settings.WorkingDirectory;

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
        OnPropertyChanged(nameof(CanExecuteOneClickWinPe));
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
                sb.AppendLine($"跳过 OOBE 直达桌面：{BoolLabel(SkipOobeStraightToDesktop)}");
                sb.AppendLine($"自动备份并还原驱动：{BoolLabel(request.Defaults.ExportDrivers)}");
                sb.AppendLine($"绕过 Win11 硬件限制：{BoolLabel(request.Defaults.BypassWin11Requirements)}");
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
            UseLocalImageSource = true;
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

    private void BrowseDriverBackupDir()
    {
        string? folder = _ctx.Dialogs.PickFolder("选择驱动备份目录", DriverBackupDirectory);
        if (!string.IsNullOrWhiteSpace(folder))
        {
            DriverBackupDirectory = folder;
            _ = RefreshDriverBackupStatusAsync();
        }
    }

    private void BrowseQuickBackupDest()
    {
        string? file = _ctx.Dialogs.PickSaveFile(
            "选择系统备份 WIM 保存位置",
            "Windows 映像 (*.wim)|*.wim",
            ".wim",
            $"sys_backup_{DateTime.Now:yyyyMMdd_HHmm}.wim",
            _ctx.Settings.SystemBackupDirectory);
        if (!string.IsNullOrWhiteSpace(file))
        {
            QuickSystemBackupPath = file;
        }
    }

    private void BrowseQuickRestoreImage()
    {
        string? file = _ctx.Dialogs.PickOpenFile(
            "选择用于还原的系统备份映像 (.wim / .esd / .gho)",
            "系统映像 (*.wim;*.esd;*.gho)|*.wim;*.esd;*.gho|所有文件 (*.*)|*.*",
            _ctx.Settings.SystemBackupDirectory);
        if (!string.IsNullOrWhiteSpace(file))
        {
            QuickSystemRestoreImagePath = file;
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

    private static string SanitizeFileName(string? rawName, string fallback)
    {
        if (string.IsNullOrWhiteSpace(rawName))
        {
            return fallback;
        }

        char[] invalidChars = Path.GetInvalidFileNameChars();
        string cleaned = string.Concat(rawName.Trim().Select(c =>
            c == '/' || c == '\\' || invalidChars.Contains(c) ? '_' : c));
        cleaned = cleaned.Replace("..", "_", StringComparison.Ordinal).Trim('.', ' ');
        return string.IsNullOrWhiteSpace(cleaned) ? fallback : cleaned;
    }

    private static string FormatBytes(long bytes)
    {
        if (bytes <= 0) return "0 B";
        string[] units = { "B", "KB", "MB", "GB", "TB" };
        double val = bytes;
        int idx = 0;
        while (val >= 1024 && idx < units.Length - 1)
        {
            val /= 1024;
            idx++;
        }

        return $"{val:F1} {units[idx]}";
    }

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

    private void OnError(Exception ex)
    {
        _ctx.Log.Error("AutoMode", "Auto mode operation failed.", ex);
        _ctx.SetProgress("极简模式", 0, $"错误: {ex.Message}");
        _ctx.RefreshLogs();
        _ctx.Dialogs.ShowError("极简模式操作失败", ex.Message);
    }
}
