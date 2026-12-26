extern alias JsySystem;

using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Input;
using JsyOs.Core.Abstractions;
using JsyOs.Core.Models;

namespace JsyOs.App.ViewModels;

public sealed record TargetVolumeOption(string RootPath, string DisplayLabel)
{
    public override string ToString() => DisplayLabel;
}

public sealed class OsReinstallViewModel : ObservableObject, IDisposable
{
    private readonly AppContextService _ctx;
    private readonly ICatalogService _catalogService;
    private readonly IResumableDownloader _downloader;
    private readonly IImageDeployService _deployService;
    private readonly IMctProductsXmlResolver? _mctResolver;
    private readonly IMicrosoftIsoApiResolver? _msIsoResolver;
    private readonly IUupDumpResolver? _uupResolver;
    private readonly IMirrorSpeedProber? _speedProber;
    private readonly IMirrorSubscriptionService? _subscriptionService;
    private readonly IAria2DownloadEngine? _aria2Engine;
    private readonly IDirectDeployService? _directDeployService;
    private readonly IVhdxBootService? _vhdxBootService;
    private readonly IPreflightDiagnosticsService? _preflightService;
    private readonly IOnlineImageResolver? _onlineImageResolver;

    private readonly List<CatalogItem> _allCatalogItems = new();
    private CancellationTokenSource? _downloadCts;
    private CancellationTokenSource? _catalogResolveCts;

    private int _selectedTabIndex;
    private string _selectedCategory = "全部";
    private CatalogItem? _selectedCatalogItem;
    private ResolvedDownloadCandidate? _selectedCandidate;
    private UupBuildSummary? _selectedUupBuild;
    private MirrorSubscription? _selectedSubscription;
    private DownloadEngineKind _selectedDownloadEngine = DownloadEngineKind.BuiltInSwarm;
    private string _msIsoOsFamily = "Windows 11";
    private string _msIsoLanguage = "Chinese (Simplified)";
    private string _uupSearchQuery = "Windows 11 24H2";
    private string _subscriptionUrlInput = string.Empty;
    private string _multiSourceStatusText = "可查询微软官方 MCT / ISO API / UUP dump 或导入自定义镜像订阅 JSON";

    private string _customDownloadUrl = string.Empty;
    private string _downloadDirectory = string.Empty;
    private string _downloadFileName = string.Empty;
    private int _downloadThreads = 8;
    private int _watchdogMinKbps = 512;
    private int _watchdogSeconds = 20;
    private bool _isDownloading;
    private double _downloadPercentage;
    private string _downloadSpeedText = "0.0 KB/s";
    private string _downloadStatusText = "选择目录项或输入自定义 HTTPS/HTTP/Magnet 链接以开始下载";
    private string _lastDownloadedFilePath = string.Empty;

    private string _localImagePath = string.Empty;
    private string _imageValidationMessage = "请选择本地 ISO / WIM / ESD / GHO 镜像并点击解析";
    private bool _imageIsValid;
    private ImageIndexInfo? _selectedImageIndex;
    private TargetVolumeOption? _selectedTargetVolume;
    private string _workingDirectory = string.Empty;
    private bool _exportDrivers = true;
    private bool _injectUnattend = true;
    private bool _injectWin7NvmeUsb3;
    private bool _autoUnlockBitLocker;
    private string _computerName = "WIN11-PC";
    private string _locale = "zh-CN";
    private string _timeZone = "China Standard Time";
    private bool _bypassWin11Requirements = true;
    private bool _skipMicrosoftAccountAndForceLocalAdmin = true;
    private string _adminUsername = "Admin";
    private string _adminPassword = string.Empty;
    private bool _autoLogonAdmin;
    private bool _disableTelemetry = true;
    private bool _removeBloatware;
    private bool _skipOobeStraightToDesktop = true;
    private bool _classicContextMenu = true;
    private bool _disableDefender;
    private bool _preserveWifiProfiles = true;
    private string _unattendXmlPreview = string.Empty;

    private bool _directFormatTarget;
    private bool _directSetOneTimeBoot = true;

    private string _vhdxFilePath = Path.Combine(AppPaths.DefaultWorkspaceDir, "vhdx", "Windows11.vhdx");
    private long _vhdxMaxSizeGb = 64;
    private string _vhdxBootMenuLabel = "Windows 11 VHDX Native Boot";
    private bool _vhdxSetOneTimeBoot = true;
    private VhdxEntryInfo? _selectedVhdxEntry;
    private bool _deleteVhdxFileOnUninstall = true;

    public OsReinstallViewModel(
        AppContextService ctx,
        ICatalogService catalogService,
        IResumableDownloader downloader,
        IImageDeployService deployService,
        IMctProductsXmlResolver? mctResolver = null,
        IMicrosoftIsoApiResolver? msIsoResolver = null,
        IUupDumpResolver? uupResolver = null,
        IMirrorSpeedProber? speedProber = null,
        IMirrorSubscriptionService? subscriptionService = null,
        IAria2DownloadEngine? aria2Engine = null,
        IDirectDeployService? directDeployService = null,
        IVhdxBootService? vhdxBootService = null,
        IPreflightDiagnosticsService? preflightService = null,
        IOnlineImageResolver? onlineImageResolver = null)
    {
        _ctx = ctx;
        _catalogService = catalogService;
        _downloader = downloader;
        _deployService = deployService;
        _mctResolver = mctResolver;
        _msIsoResolver = msIsoResolver;
        _uupResolver = uupResolver;
        _speedProber = speedProber;
        _subscriptionService = subscriptionService;
        _aria2Engine = aria2Engine;
        _directDeployService = directDeployService ?? (deployService as IDirectDeployService);
        _vhdxBootService = vhdxBootService;
        _preflightService = preflightService;
        _onlineImageResolver = onlineImageResolver;

        LoadCatalogCommand = new AsyncRelayCommand(LoadCatalogAsync, () => !_ctx.IsBusy && !IsDownloading, OnError);
        BrowseDownloadDirCommand = new RelayCommand(BrowseDownloadDir);
        OpenOfficialPortalCommand = new RelayCommand(OpenOfficialPortal, () => !string.IsNullOrWhiteSpace(SelectedCatalogItem?.OfficialPortalUrl));
        StartDownloadCommand = new AsyncRelayCommand(StartDownloadAsync, () => !IsDownloading && !_ctx.IsBusy, OnError);
        CancelDownloadCommand = new RelayCommand(CancelDownload, () => IsDownloading);
        UseDownloadedImageCommand = new AsyncRelayCommand(UseDownloadedImageAsync, () => !string.IsNullOrWhiteSpace(LastDownloadedFilePath) && File.Exists(LastDownloadedFilePath), OnError);

        FetchMctCatalogCommand = new AsyncRelayCommand(FetchMctCatalogAsync, () => !_ctx.IsBusy && _mctResolver is not null, OnError);
        QueryMsIsoApiCommand = new AsyncRelayCommand(QueryMsIsoApiAsync, () => !_ctx.IsBusy && _msIsoResolver is not null, OnError);
        ResolveSelectedCandidateCommand = new AsyncRelayCommand(
            ResolveSelectedCandidateAsync,
            () => !_ctx.IsBusy && SelectedCandidate is not null,
            OnError);
        SearchUupDumpCommand = new AsyncRelayCommand(SearchUupDumpAsync, () => !_ctx.IsBusy && _uupResolver is not null, OnError);
        ResolveUupFilesCommand = new AsyncRelayCommand(
            ResolveUupFilesAsync,
            () => !_ctx.IsBusy && _uupResolver is not null && SelectedUupBuild is not null,
            OnError);
        ProbeMirrorsCommand = new AsyncRelayCommand(ProbeMirrorsAsync, () => !_ctx.IsBusy && _speedProber is not null, OnError);
        ImportSubscriptionFileCommand = new AsyncRelayCommand(ImportSubscriptionFileAsync, () => !_ctx.IsBusy && _subscriptionService is not null, OnError);
        ImportSubscriptionUrlCommand = new AsyncRelayCommand(
            ImportSubscriptionUrlAsync,
            () => !_ctx.IsBusy && _subscriptionService is not null && !string.IsNullOrWhiteSpace(SubscriptionUrlInput),
            OnError);
        RemoveSubscriptionCommand = new AsyncRelayCommand(
            RemoveSubscriptionAsync,
            () => !_ctx.IsBusy && _subscriptionService is not null && SelectedSubscription is not null,
            OnError);

        BrowseLocalImageCommand = new RelayCommand(BrowseLocalImage);
        BrowseWorkingDirCommand = new RelayCommand(BrowseWorkingDir);
        InspectImageCommand = new AsyncRelayCommand(InspectImageAsync, () => !_ctx.IsBusy && !string.IsNullOrWhiteSpace(LocalImagePath), OnError);
        PreviewUnattendCommand = new RelayCommand(PreviewUnattend);
        CopyUnattendXmlCommand = new RelayCommand(CopyUnattendXml);
        PreviewDeployPlanCommand = new AsyncRelayCommand(PreviewDeployPlanAsync, () => !_ctx.IsBusy, OnError);
        PrepareDeploymentCommand = new AsyncRelayCommand(PrepareDeploymentAsync, () => !_ctx.IsBusy, OnError);
        PreviewDirectDeployCommand = new AsyncRelayCommand(
            PreviewDirectDeployAsync,
            () => !_ctx.IsBusy && _directDeployService is not null,
            OnError);
        ExecuteDirectDeployCommand = new AsyncRelayCommand(
            ExecuteDirectDeployAsync,
            () => !_ctx.IsBusy && _directDeployService is not null,
            OnError);

        BrowseVhdxSavePathCommand = new RelayCommand(BrowseVhdxSavePath);
        DiscoverVhdxEntriesCommand = new AsyncRelayCommand(
            DiscoverVhdxEntriesAsync,
            () => !_ctx.IsBusy && _vhdxBootService is not null,
            OnError);
        PreviewVhdxInstallCommand = new AsyncRelayCommand(
            PreviewVhdxInstallAsync,
            () => !_ctx.IsBusy && _vhdxBootService is not null,
            OnError);
        InstallVhdxCommand = new AsyncRelayCommand(
            InstallVhdxAsync,
            () => !_ctx.IsBusy && _vhdxBootService is not null,
            OnError);
        RemoveVhdxEntryCommand = new AsyncRelayCommand(
            RemoveVhdxEntryAsync,
            () => !_ctx.IsBusy && _vhdxBootService is not null && SelectedVhdxEntry is not null,
            OnError);

        OpenDownloadAdvancedCommand = new RelayCommand(() => _ctx.Dialogs.ShowDownloadAdvanced(this));
        OpenDeployAdvancedCommand = new RelayCommand(() => _ctx.Dialogs.ShowDeployAdvanced(this));

        ApplySettingsToFields();
        RefreshUnattendXmlPreview();
        _ctx.SettingsApplied += ApplySettingsToFields;
        _ctx.DisksUpdated += SyncTargetVolumes;
    }

    public ObservableCollection<string> Categories { get; } = new() { "全部", "Windows 11", "Windows 10", "WinPE" };
    public ObservableCollection<CatalogItem> CatalogItems { get; } = new();
    public ObservableCollection<ResolvedDownloadCandidate> ResolvedCandidates { get; } = new();
    public ObservableCollection<MirrorProbeResult> ProbedMirrors { get; } = new();
    public ObservableCollection<UupBuildSummary> UupBuilds { get; } = new();
    public ObservableCollection<MirrorSubscription> Subscriptions { get; } = new();
    public ObservableCollection<ImageIndexInfo> ImageIndexes { get; } = new();
    public ObservableCollection<TargetVolumeOption> TargetVolumes { get; } = new();
    public ObservableCollection<VhdxEntryInfo> VhdxEntries { get; } = new();
    public IReadOnlyList<DownloadEngineKind> DownloadEngines { get; } = Enum.GetValues<DownloadEngineKind>();
    public IReadOnlyList<string> MsIsoOsFamilies { get; } = new[] { "Windows 11", "Windows 10" };

    public int SelectedTabIndex
    {
        get => _selectedTabIndex;
        set => SetProperty(ref _selectedTabIndex, value);
    }

    public string SelectedCategory
    {
        get => _selectedCategory;
        set
        {
            if (SetProperty(ref _selectedCategory, value))
            {
                ApplyCategoryFilter();
            }
        }
    }

    public CatalogItem? SelectedCatalogItem
    {
        get => _selectedCatalogItem;
        set
        {
            if (SetProperty(ref _selectedCatalogItem, value) && value is not null)
            {
                SelectedCandidate = null;
                CustomDownloadUrl = value.DirectDownloadUrl ?? value.MirrorUrls.FirstOrDefault() ?? string.Empty;
                string ext = value.IsWinPe && value.Id.Contains("sdi", StringComparison.OrdinalIgnoreCase)
                    ? ".sdi"
                    : value.IsWinPe ? ".wim" : ".iso";
                string safeId = SanitizeFileName(value.Id, "catalog_image");
                DownloadFileName = $"{safeId}{ext}";
                CommandManager.InvalidateRequerySuggested();

                if (string.IsNullOrWhiteSpace(CustomDownloadUrl) && !value.IsWinPe && _onlineImageResolver is not null)
                {
                    _ = ResolveSelectedCatalogItemAsync(value);
                }
            }
        }
    }

    public ResolvedDownloadCandidate? SelectedCandidate
    {
        get => _selectedCandidate;
        set
        {
            if (SetProperty(ref _selectedCandidate, value) && value is not null)
            {
                if (value.MirrorUrls.Count > 0)
                {
                    CustomDownloadUrl = value.MirrorUrls[0];
                }
                string ext = value.Title.Contains(".esd", StringComparison.OrdinalIgnoreCase) ? ".esd" : ".iso";
                string safeId = SanitizeFileName(value.Id, "resolved_image");
                DownloadFileName = $"{safeId}{ext}";
                if (value.ProbedMirrors.Count > 0)
                {
                    AppContextService.RunOnUi(() =>
                    {
                        ProbedMirrors.Clear();
                        foreach (var p in value.ProbedMirrors) ProbedMirrors.Add(p);
                    });
                }
                CommandManager.InvalidateRequerySuggested();
            }
        }
    }

    public UupBuildSummary? SelectedUupBuild
    {
        get => _selectedUupBuild;
        set
        {
            if (SetProperty(ref _selectedUupBuild, value))
            {
                CommandManager.InvalidateRequerySuggested();
            }
        }
    }

    public MirrorSubscription? SelectedSubscription
    {
        get => _selectedSubscription;
        set
        {
            if (SetProperty(ref _selectedSubscription, value))
            {
                CommandManager.InvalidateRequerySuggested();
            }
        }
    }

    public DownloadEngineKind SelectedDownloadEngine
    {
        get => _selectedDownloadEngine;
        set => SetProperty(ref _selectedDownloadEngine, value);
    }

    public string MsIsoOsFamily
    {
        get => _msIsoOsFamily;
        set => SetProperty(ref _msIsoOsFamily, value);
    }

    public string MsIsoLanguage
    {
        get => _msIsoLanguage;
        set => SetProperty(ref _msIsoLanguage, value);
    }

    public string UupSearchQuery
    {
        get => _uupSearchQuery;
        set => SetProperty(ref _uupSearchQuery, value);
    }

    public string SubscriptionUrlInput
    {
        get => _subscriptionUrlInput;
        set
        {
            if (SetProperty(ref _subscriptionUrlInput, value))
            {
                CommandManager.InvalidateRequerySuggested();
            }
        }
    }

    public string MultiSourceStatusText
    {
        get => _multiSourceStatusText;
        private set => SetProperty(ref _multiSourceStatusText, value);
    }

    public string CustomDownloadUrl
    {
        get => _customDownloadUrl;
        set => SetProperty(ref _customDownloadUrl, value);
    }

    public string DownloadDirectory
    {
        get => _downloadDirectory;
        set => SetProperty(ref _downloadDirectory, value);
    }

    public string DownloadFileName
    {
        get => _downloadFileName;
        set => SetProperty(ref _downloadFileName, value);
    }

    public int DownloadThreads
    {
        get => _downloadThreads;
        set => SetProperty(ref _downloadThreads, Math.Clamp(value, 1, 16));
    }

    public int WatchdogMinKbps
    {
        get => _watchdogMinKbps;
        set => SetProperty(ref _watchdogMinKbps, Math.Max(0, value));
    }

    public int WatchdogSeconds
    {
        get => _watchdogSeconds;
        set => SetProperty(ref _watchdogSeconds, Math.Clamp(value, 5, 120));
    }

    public bool IsDownloading
    {
        get => _isDownloading;
        private set => SetProperty(ref _isDownloading, value);
    }

    public double DownloadPercentage
    {
        get => _downloadPercentage;
        private set => SetProperty(ref _downloadPercentage, value);
    }

    public string DownloadSpeedText
    {
        get => _downloadSpeedText;
        private set => SetProperty(ref _downloadSpeedText, value);
    }

    public string DownloadStatusText
    {
        get => _downloadStatusText;
        private set => SetProperty(ref _downloadStatusText, value);
    }

    public string LastDownloadedFilePath
    {
        get => _lastDownloadedFilePath;
        private set => SetProperty(ref _lastDownloadedFilePath, value);
    }

    public string LocalImagePath
    {
        get => _localImagePath;
        set => SetProperty(ref _localImagePath, value);
    }

    public string ImageValidationMessage
    {
        get => _imageValidationMessage;
        private set => SetProperty(ref _imageValidationMessage, value);
    }

    public bool ImageIsValid
    {
        get => _imageIsValid;
        private set => SetProperty(ref _imageIsValid, value);
    }

    public ImageIndexInfo? SelectedImageIndex
    {
        get => _selectedImageIndex;
        set
        {
            if (SetProperty(ref _selectedImageIndex, value))
            {
                RefreshUnattendXmlPreview();
            }
        }
    }

    public TargetVolumeOption? SelectedTargetVolume
    {
        get => _selectedTargetVolume;
        set => SetProperty(ref _selectedTargetVolume, value);
    }

    public string WorkingDirectory
    {
        get => _workingDirectory;
        set => SetProperty(ref _workingDirectory, value);
    }

    public bool ExportDrivers
    {
        get => _exportDrivers;
        set => SetProperty(ref _exportDrivers, value);
    }

    public bool InjectUnattend
    {
        get => _injectUnattend;
        set => SetProperty(ref _injectUnattend, value);
    }

    public bool InjectWin7NvmeUsb3
    {
        get => _injectWin7NvmeUsb3;
        set => SetProperty(ref _injectWin7NvmeUsb3, value);
    }

    public bool AutoUnlockBitLocker
    {
        get => _autoUnlockBitLocker;
        set => SetProperty(ref _autoUnlockBitLocker, value);
    }

    public string ComputerName
    {
        get => _computerName;
        set { if (SetProperty(ref _computerName, value)) RefreshUnattendXmlPreview(); }
    }

    public string Locale
    {
        get => _locale;
        set { if (SetProperty(ref _locale, value)) RefreshUnattendXmlPreview(); }
    }

    public string TimeZone
    {
        get => _timeZone;
        set { if (SetProperty(ref _timeZone, value)) RefreshUnattendXmlPreview(); }
    }

    public bool BypassWin11Requirements
    {
        get => _bypassWin11Requirements;
        set { if (SetProperty(ref _bypassWin11Requirements, value)) RefreshUnattendXmlPreview(); }
    }

    public bool SkipMicrosoftAccountAndForceLocalAdmin
    {
        get => _skipMicrosoftAccountAndForceLocalAdmin;
        set { if (SetProperty(ref _skipMicrosoftAccountAndForceLocalAdmin, value)) RefreshUnattendXmlPreview(); }
    }

    public string AdminUsername
    {
        get => _adminUsername;
        set { if (SetProperty(ref _adminUsername, value)) RefreshUnattendXmlPreview(); }
    }

    public string AdminPassword
    {
        get => _adminPassword;
        set { if (SetProperty(ref _adminPassword, value)) RefreshUnattendXmlPreview(); }
    }

    public bool AutoLogonAdmin
    {
        get => _autoLogonAdmin;
        set { if (SetProperty(ref _autoLogonAdmin, value)) RefreshUnattendXmlPreview(); }
    }

    public bool DisableTelemetry
    {
        get => _disableTelemetry;
        set { if (SetProperty(ref _disableTelemetry, value)) RefreshUnattendXmlPreview(); }
    }

    public bool RemoveBloatware
    {
        get => _removeBloatware;
        set { if (SetProperty(ref _removeBloatware, value)) RefreshUnattendXmlPreview(); }
    }

    public bool SkipOobeStraightToDesktop
    {
        get => _skipOobeStraightToDesktop;
        set { if (SetProperty(ref _skipOobeStraightToDesktop, value)) RefreshUnattendXmlPreview(); }
    }

    public bool ClassicContextMenu
    {
        get => _classicContextMenu;
        set { if (SetProperty(ref _classicContextMenu, value)) RefreshUnattendXmlPreview(); }
    }

    public bool DisableDefender
    {
        get => _disableDefender;
        set { if (SetProperty(ref _disableDefender, value)) RefreshUnattendXmlPreview(); }
    }

    public bool PreserveWifiProfiles
    {
        get => _preserveWifiProfiles;
        set { if (SetProperty(ref _preserveWifiProfiles, value)) RefreshUnattendXmlPreview(); }
    }

    public string UnattendXmlPreview
    {
        get => _unattendXmlPreview;
        private set => SetProperty(ref _unattendXmlPreview, value);
    }

    public bool DirectFormatTarget
    {
        get => _directFormatTarget;
        set => SetProperty(ref _directFormatTarget, value);
    }

    public bool DirectSetOneTimeBoot
    {
        get => _directSetOneTimeBoot;
        set => SetProperty(ref _directSetOneTimeBoot, value);
    }

    public string VhdxFilePath
    {
        get => _vhdxFilePath;
        set => SetProperty(ref _vhdxFilePath, value);
    }

    public long VhdxMaxSizeGb
    {
        get => _vhdxMaxSizeGb;
        set => SetProperty(ref _vhdxMaxSizeGb, Math.Clamp(value, 10, 4096));
    }

    public string VhdxBootMenuLabel
    {
        get => _vhdxBootMenuLabel;
        set => SetProperty(ref _vhdxBootMenuLabel, value);
    }

    public bool VhdxSetOneTimeBoot
    {
        get => _vhdxSetOneTimeBoot;
        set => SetProperty(ref _vhdxSetOneTimeBoot, value);
    }

    public VhdxEntryInfo? SelectedVhdxEntry
    {
        get => _selectedVhdxEntry;
        set
        {
            if (SetProperty(ref _selectedVhdxEntry, value))
            {
                CommandManager.InvalidateRequerySuggested();
            }
        }
    }

    public bool DeleteVhdxFileOnUninstall
    {
        get => _deleteVhdxFileOnUninstall;
        set => SetProperty(ref _deleteVhdxFileOnUninstall, value);
    }

    public ICommand LoadCatalogCommand { get; }
    public ICommand BrowseDownloadDirCommand { get; }
    public ICommand OpenOfficialPortalCommand { get; }
    public ICommand StartDownloadCommand { get; }
    public ICommand CancelDownloadCommand { get; }
    public ICommand UseDownloadedImageCommand { get; }

    public ICommand FetchMctCatalogCommand { get; }
    public ICommand QueryMsIsoApiCommand { get; }
    public ICommand ResolveSelectedCandidateCommand { get; }
    public ICommand SearchUupDumpCommand { get; }
    public ICommand ResolveUupFilesCommand { get; }
    public ICommand ProbeMirrorsCommand { get; }
    public ICommand ImportSubscriptionFileCommand { get; }
    public ICommand ImportSubscriptionUrlCommand { get; }
    public ICommand RemoveSubscriptionCommand { get; }

    public ICommand BrowseLocalImageCommand { get; }
    public ICommand BrowseWorkingDirCommand { get; }
    public ICommand InspectImageCommand { get; }
    public ICommand PreviewUnattendCommand { get; }
    public ICommand CopyUnattendXmlCommand { get; }
    public ICommand PreviewDeployPlanCommand { get; }
    public ICommand PrepareDeploymentCommand { get; }
    public ICommand PreviewDirectDeployCommand { get; }
    public ICommand ExecuteDirectDeployCommand { get; }

    public ICommand BrowseVhdxSavePathCommand { get; }
    public ICommand DiscoverVhdxEntriesCommand { get; }
    public ICommand PreviewVhdxInstallCommand { get; }
    public ICommand InstallVhdxCommand { get; }
    public ICommand RemoveVhdxEntryCommand { get; }
    public ICommand OpenDownloadAdvancedCommand { get; }
    public ICommand OpenDeployAdvancedCommand { get; }

    public string UnattendSummaryText =>
        $"计算机名: {ComputerName} | 区域: {Locale} | 管理员: {AdminUsername} | " +
        $"Win11 硬件绕过: {(BypassWin11Requirements ? "是" : "否")} | 强制本地账号: {(SkipMicrosoftAccountAndForceLocalAdmin ? "是" : "否")}";

    public async Task InitializeAsync()
    {
        SyncTargetVolumes();
        await LoadCatalogAsync();
        await LoadSubscriptionsAsync();
        await DiscoverVhdxEntriesAsync();
    }

    private void ApplySettingsToFields()
    {
        var s = _ctx.Settings;
        DownloadDirectory = s.DownloadDirectory;
        WorkingDirectory = s.WorkingDirectory;
        DownloadThreads = s.DownloadThreads;
        WatchdogMinKbps = s.SpeedWatchdogMinKbps;
        WatchdogSeconds = s.WatchdogTimeoutSeconds;
        ExportDrivers = s.ExportDriversBeforeReinstall;
        InjectUnattend = s.InjectUnattendXml;
        InjectWin7NvmeUsb3 = s.InjectWin7NvmeUsb3;
        AutoUnlockBitLocker = s.AutoUnlockBitLocker;
        SelectedDownloadEngine = s.PreferredDownloadEngine;
        if (!string.IsNullOrWhiteSpace(s.LastVhdxPath))
        {
            VhdxFilePath = s.LastVhdxPath;
        }

        if (s.DefaultUnattend is not null)
        {
            ComputerName = s.DefaultUnattend.ComputerName;
            Locale = s.DefaultUnattend.Locale;
            TimeZone = s.DefaultUnattend.TimeZone;
            BypassWin11Requirements = s.DefaultUnattend.BypassWin11Requirements;
            SkipMicrosoftAccountAndForceLocalAdmin = s.DefaultUnattend.SkipMicrosoftAccountAndForceLocalAdmin;
            AdminUsername = s.DefaultUnattend.AdminUsername;
            AdminPassword = s.DefaultUnattend.AdminPassword;
            AutoLogonAdmin = s.DefaultUnattend.AutoLogonAdmin;
            DisableTelemetry = s.DefaultUnattend.DisableTelemetry;
            RemoveBloatware = s.DefaultUnattend.RemoveBloatware;
            SkipOobeStraightToDesktop = s.DefaultUnattend.SkipOobeStraightToDesktop;
            ClassicContextMenu = s.DefaultUnattend.ClassicContextMenu;
            DisableDefender = s.DefaultUnattend.DisableDefender;
            PreserveWifiProfiles = s.DefaultUnattend.PreserveWifiProfiles;
        }
    }

    private void SyncTargetVolumes()
    {
        var disks = _ctx.Disks.ToList();
        AppContextService.RunOnUi(() =>
        {
            string? previousRoot = SelectedTargetVolume?.RootPath;
            TargetVolumes.Clear();
            foreach (var disk in disks)
            {
                if (disk.IsRemovable) continue;
                foreach (var vol in disk.Volumes)
                {
                    if (string.IsNullOrWhiteSpace(vol.DriveLetter)) continue;
                    string letter = vol.DriveLetter.TrimEnd('\\', ':');
                    string root = $"{letter}:\\";
                    string label = string.IsNullOrWhiteSpace(vol.Label) ? "本地磁盘" : vol.Label;
                    double freeGb = vol.FreeBytes / (1024.0 * 1024 * 1024);
                    TargetVolumes.Add(new TargetVolumeOption(
                        root,
                        $"{root} [{label}] ({vol.FileSystem}, 可用 {freeGb:F1} GB, BitLocker: {vol.BitLockerStatus})"));
                }
            }

            SelectedTargetVolume = TargetVolumes.FirstOrDefault(v => string.Equals(v.RootPath, previousRoot, StringComparison.OrdinalIgnoreCase))
                ?? TargetVolumes.FirstOrDefault(v => v.RootPath.StartsWith("C:", StringComparison.OrdinalIgnoreCase))
                ?? TargetVolumes.FirstOrDefault();
        });
    }

    public async Task LoadCatalogAsync()
    {
        string? remote = string.IsNullOrWhiteSpace(_ctx.Settings.CatalogUrl) ? null : _ctx.Settings.CatalogUrl;
        var items = await _catalogService.LoadCatalogAsync(remote);
        _allCatalogItems.Clear();
        _allCatalogItems.AddRange(items);
        ApplyCategoryFilter();
        _ctx.Log.Info("Catalog", $"Loaded {items.Count} catalog items.");
        _ctx.RefreshLogs();
    }

    private void ApplyCategoryFilter()
    {
        AppContextService.RunOnUi(() =>
        {
            CatalogItems.Clear();
            foreach (var item in _allCatalogItems)
            {
                if (SelectedCategory == "全部" ||
                    string.Equals(item.Category, SelectedCategory, StringComparison.OrdinalIgnoreCase))
                {
                    CatalogItems.Add(item);
                }
            }
            if (SelectedCatalogItem is null && CatalogItems.Count > 0)
            {
                SelectedCatalogItem = CatalogItems[0];
            }
        });
    }

    private async Task LoadSubscriptionsAsync()
    {
        if (_subscriptionService is null) return;
        var subs = await _subscriptionService.LoadSubscriptionsAsync();
        AppContextService.RunOnUi(() =>
        {
            Subscriptions.Clear();
            foreach (var sub in subs)
            {
                Subscriptions.Add(sub);
            }
            SelectedSubscription ??= Subscriptions.FirstOrDefault();
        });
    }

    public async Task FetchMctCatalogAsync()
    {
        if (_mctResolver is null) return;
        _ctx.IsBusy = true;
        MultiSourceStatusText = "正在拉取微软 MCT products.xml 官方清单...";
        _ctx.SetProgress("MCT 清单", 30, MultiSourceStatusText);
        try
        {
            var candidates = await _mctResolver.FetchCatalogAsync();
            AppContextService.RunOnUi(() =>
            {
                ResolvedCandidates.Clear();
                foreach (var c in candidates) ResolvedCandidates.Add(c);
                SelectedCandidate = ResolvedCandidates.FirstOrDefault();
            });
            MultiSourceStatusText = candidates.Count > 0
                ? $"已从微软 MCT products.xml 解析 {candidates.Count} 个官方 ESD/镜像直链"
                : "未获取到 MCT 清单（请检查网络连接或微软节点可达性）";
            _ctx.SetProgress("MCT 清单", 100, MultiSourceStatusText);
            _ctx.RefreshLogs();
        }
        finally
        {
            _ctx.IsBusy = false;
        }
    }

    public async Task QueryMsIsoApiAsync()
    {
        if (_msIsoResolver is null) return;
        _ctx.IsBusy = true;
        MultiSourceStatusText = $"正在查询微软官方 ISO API ({MsIsoOsFamily} / {MsIsoLanguage})...";
        _ctx.SetProgress("Microsoft ISO API", 30, MultiSourceStatusText);
        try
        {
            var candidates = await _msIsoResolver.QueryAvailableEditionsAsync(MsIsoOsFamily, MsIsoLanguage);
            AppContextService.RunOnUi(() =>
            {
                ResolvedCandidates.Clear();
                foreach (var c in candidates) ResolvedCandidates.Add(c);
                SelectedCandidate = ResolvedCandidates.FirstOrDefault();
            });
            MultiSourceStatusText = candidates.Count > 0
                ? $"已查询到 {candidates.Count} 个官方 ISO 版本 SKU（选中后点击“解析直链”获取 24h CDN 地址）"
                : "微软官方 ISO API 未返回结果（可能受 WAF 限制或网络不可达，可改用 MCT 或 UUP dump）";
            _ctx.SetProgress("Microsoft ISO API", 100, MultiSourceStatusText);
            _ctx.RefreshLogs();
        }
        finally
        {
            _ctx.IsBusy = false;
        }
    }

    public async Task ResolveSelectedCandidateAsync()
    {
        if (SelectedCandidate is null) return;
        if (SelectedCandidate.SourceKind == DownloadSourceKind.MicrosoftIsoApi &&
            SelectedCandidate.MirrorUrls.Count == 0 &&
            _msIsoResolver is not null)
        {
            string[] parts = SelectedCandidate.Id.Split(':', 2);
            if (parts.Length == 2)
            {
                _ctx.IsBusy = true;
                try
                {
                    var resolved = await _msIsoResolver.ResolveDirectLinkAsync(parts[0], parts[1], SelectedCandidate.Language);
                    if (resolved is not null)
                    {
                        AppContextService.RunOnUi(() =>
                        {
                            int idx = ResolvedCandidates.IndexOf(SelectedCandidate);
                            if (idx >= 0) ResolvedCandidates[idx] = resolved;
                            SelectedCandidate = resolved;
                        });
                        MultiSourceStatusText = $"已解析官方 ISO 24h 直链 ({resolved.MirrorUrls.Count} 个)";
                    }
                    else
                    {
                        MultiSourceStatusText = "微软 ISO API 未能解析出该 SKU 的下载直链";
                    }
                }
                finally
                {
                    _ctx.IsBusy = false;
                }
            }
        }
        else if (SelectedCandidate.MirrorUrls.Count > 0)
        {
            CustomDownloadUrl = SelectedCandidate.MirrorUrls[0];
            MultiSourceStatusText = $"已填入候选直链: {CustomDownloadUrl}";
        }
    }

    public async Task SearchUupDumpAsync()
    {
        if (_uupResolver is null) return;
        _ctx.IsBusy = true;
        MultiSourceStatusText = $"正在搜索 UUP dump: {UupSearchQuery}...";
        _ctx.SetProgress("UUP dump", 30, MultiSourceStatusText);
        try
        {
            var builds = await _uupResolver.SearchBuildsAsync(UupSearchQuery);
            AppContextService.RunOnUi(() =>
            {
                UupBuilds.Clear();
                foreach (var b in builds) UupBuilds.Add(b);
                SelectedUupBuild = UupBuilds.FirstOrDefault();
            });
            MultiSourceStatusText = builds.Count > 0
                ? $"UUP dump 检索到 {builds.Count} 个内部构建，选中后可获取文件列表"
                : "UUP dump 未返回匹配构建（请检查网络或更换关键词）";
            _ctx.SetProgress("UUP dump", 100, MultiSourceStatusText);
            _ctx.RefreshLogs();
        }
        finally
        {
            _ctx.IsBusy = false;
        }
    }

    public async Task ResolveUupFilesAsync()
    {
        if (_uupResolver is null || SelectedUupBuild is null) return;
        _ctx.IsBusy = true;
        try
        {
            var pkg = await _uupResolver.GetBuildFilesAsync(SelectedUupBuild.UpdateId);
            AppContextService.RunOnUi(() =>
            {
                ResolvedCandidates.Clear();
                foreach (var f in pkg.Files)
                {
                    ResolvedCandidates.Add(new ResolvedDownloadCandidate(
                        Id: $"uup-{SelectedUupBuild.Build}-{f.FileName}",
                        Title: $"[UUP] {f.FileName} ({SelectedUupBuild.Build})",
                        Edition: pkg.Edition,
                        Architecture: SelectedUupBuild.Architecture,
                        Language: pkg.Language,
                        Version: SelectedUupBuild.Build,
                        SourceKind: DownloadSourceKind.UupDump,
                        ExpectedSizeBytes: f.SizeBytes,
                        ExpectedSha256: f.Sha256,
                        ExpectedSha1: f.Sha1,
                        ExpectedMd5: null,
                        MirrorUrls: new[] { f.Url },
                        ProbedMirrors: Array.Empty<MirrorProbeResult>()));
                }
                SelectedCandidate = ResolvedCandidates.FirstOrDefault();
            });
            MultiSourceStatusText = pkg.Files.Count > 0
                ? $"已解析 UUP 构建 {SelectedUupBuild.Build} 的 {pkg.Files.Count} 个文件直链"
                : $"未返回文件列表；可访问一键转换包: {pkg.OneClickPackageUrl}";
        }
        finally
        {
            _ctx.IsBusy = false;
        }
    }

    public async Task ProbeMirrorsAsync()
    {
        if (_speedProber is null) return;
        var urls = CollectCandidateUrlsForProbing();
        if (urls.Count == 0)
        {
            _ctx.Dialogs.ShowInfo("镜像测速", "请先选择目录项/解析候选或输入至少一个 HTTP/HTTPS 镜像地址。");
            return;
        }

        _ctx.IsBusy = true;
        MultiSourceStatusText = $"正在对 {urls.Count} 个镜像节点执行 2s 并发 Range 测速...";
        _ctx.SetProgress("镜像测速", 35, MultiSourceStatusText);
        try
        {
            var results = await _speedProber.ProbeMirrorsAsync(urls, TimeSpan.FromSeconds(2));
            AppContextService.RunOnUi(() =>
            {
                ProbedMirrors.Clear();
                foreach (var r in results) ProbedMirrors.Add(r);
            });

            var best = results.FirstOrDefault(r => r.IsReachable);
            if (best is not null)
            {
                CustomDownloadUrl = best.Url;
                MultiSourceStatusText = $"测速完成：最快节点 {best.Label} ({best.SpeedKbps:F1} KB/s, {best.LatencyMs:F0} ms, Range={(best.SupportsRanges ? "支持" : "不支持")})";
            }
            else
            {
                MultiSourceStatusText = $"已探测 {results.Count} 个节点，均不可达或超时";
            }
            _ctx.SetProgress("镜像测速", 100, MultiSourceStatusText);
            _ctx.RefreshLogs();
        }
        finally
        {
            _ctx.IsBusy = false;
        }
    }

    private async Task ImportSubscriptionFileAsync()
    {
        if (_subscriptionService is null) return;
        string? file = _ctx.Dialogs.PickOpenFile("导入自定义镜像订阅 JSON", "JSON 文件 (*.json)|*.json|所有文件 (*.*)|*.*");
        if (string.IsNullOrWhiteSpace(file)) return;

        _ctx.IsBusy = true;
        try
        {
            var sub = await _subscriptionService.ImportFromFileAsync(file);
            await LoadSubscriptionsAsync();
            await LoadCatalogAsync();
            MultiSourceStatusText = $"已导入镜像订阅 \"{sub.Name}\" ({sub.Items.Count} 项) 并合并到目录";
        }
        finally
        {
            _ctx.IsBusy = false;
        }
    }

    private async Task ImportSubscriptionUrlAsync()
    {
        if (_subscriptionService is null || string.IsNullOrWhiteSpace(SubscriptionUrlInput)) return;
        _ctx.IsBusy = true;
        try
        {
            var sub = await _subscriptionService.ImportFromUrlAsync(SubscriptionUrlInput.Trim());
            SubscriptionUrlInput = string.Empty;
            await LoadSubscriptionsAsync();
            await LoadCatalogAsync();
            MultiSourceStatusText = $"已从远程订阅导入 \"{sub.Name}\" ({sub.Items.Count} 项)";
        }
        finally
        {
            _ctx.IsBusy = false;
        }
    }

    private async Task RemoveSubscriptionAsync()
    {
        if (_subscriptionService is null || SelectedSubscription is null) return;
        _ctx.IsBusy = true;
        try
        {
            await _subscriptionService.RemoveSubscriptionAsync(SelectedSubscription.Id);
            await LoadSubscriptionsAsync();
            await LoadCatalogAsync();
            MultiSourceStatusText = "已移除选中订阅并刷新目录";
        }
        finally
        {
            _ctx.IsBusy = false;
        }
    }

    private List<string> CollectCandidateUrlsForProbing()
    {
        var urls = new List<string>();
        void AddIfHttp(string? u)
        {
            if (!string.IsNullOrWhiteSpace(u) &&
                (u.StartsWith("http://", StringComparison.OrdinalIgnoreCase) ||
                 u.StartsWith("https://", StringComparison.OrdinalIgnoreCase)) &&
                !urls.Contains(u, StringComparer.OrdinalIgnoreCase))
            {
                urls.Add(u.Trim());
            }
        }

        AddIfHttp(CustomDownloadUrl);
        if (SelectedCandidate is not null)
        {
            foreach (var m in SelectedCandidate.MirrorUrls) AddIfHttp(m);
        }
        if (SelectedCatalogItem is not null)
        {
            AddIfHttp(SelectedCatalogItem.DirectDownloadUrl);
            foreach (var m in SelectedCatalogItem.MirrorUrls) AddIfHttp(m);
        }
        return urls;
    }

    private void BrowseDownloadDir()
    {
        string? dir = _ctx.Dialogs.PickFolder("选择下载保存目录", DownloadDirectory);
        if (!string.IsNullOrWhiteSpace(dir))
        {
            DownloadDirectory = dir;
        }
    }

    private void OpenOfficialPortal()
    {
        string? url = SelectedCatalogItem?.OfficialPortalUrl;
        if (string.IsNullOrWhiteSpace(url)) return;
        try
        {
            Process.Start(new ProcessStartInfo(url) { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            _ctx.Dialogs.ShowError("打开浏览器失败", ex.Message);
        }
    }

    private async Task StartDownloadAsync()
    {
        if (string.IsNullOrWhiteSpace(CustomDownloadUrl) &&
            SelectedCatalogItem is { IsWinPe: false } pendingItem &&
            _onlineImageResolver is not null)
        {
            await ResolveSelectedCatalogItemAsync(pendingItem);
        }

        string url = CustomDownloadUrl.Trim();
        bool isMagnet = url.StartsWith("magnet:?", StringComparison.OrdinalIgnoreCase);

        string fileName = string.IsNullOrWhiteSpace(DownloadFileName)
            ? "downloaded_image.iso"
            : DownloadFileName.Trim();
        string destDir = string.IsNullOrWhiteSpace(DownloadDirectory)
            ? _ctx.Settings.DownloadDirectory
            : DownloadDirectory.Trim();

        string baseDirFull;
        string destPath;
        try
        {
            baseDirFull = Path.GetFullPath(destDir);
            if (isMagnet)
            {
                destPath = baseDirFull;
            }
            else
            {
                if (Path.IsPathRooted(fileName) ||
                    fileName.Contains('/') ||
                    fileName.Contains('\\') ||
                    fileName is "." or ".." ||
                    !string.Equals(fileName, Path.GetFileName(fileName), StringComparison.Ordinal))
                {
                    _ctx.Dialogs.ShowError("下载文件名安全拦截", $"文件名包含非法路径字符或目录遍历片段：{fileName}");
                    return;
                }

                string candidateFull = Path.GetFullPath(Path.Combine(baseDirFull, fileName));
                string baseDirWithSep = baseDirFull.EndsWith(Path.DirectorySeparatorChar)
                    ? baseDirFull
                    : baseDirFull + Path.DirectorySeparatorChar;
                if (!candidateFull.StartsWith(baseDirWithSep, StringComparison.OrdinalIgnoreCase))
                {
                    _ctx.Dialogs.ShowError("下载路径安全拦截", $"目标路径超出下载目录边界：{candidateFull}");
                    return;
                }

                destPath = candidateFull;
            }
        }
        catch (Exception ex)
        {
            _ctx.Dialogs.ShowError("下载路径无效", ex.Message);
            return;
        }

        _downloadCts?.Cancel();
        _downloadCts?.Dispose();
        var cts = new CancellationTokenSource();
        _downloadCts = cts;
        IsDownloading = true;
        DownloadPercentage = 0;
        DownloadSpeedText = "0.0 KB/s";
        DownloadStatusText = "正在初始化下载任务...";

        try
        {
            var progress = new Progress<DownloadProgress>(p =>
            {
                DownloadPercentage = p.Percentage;
                DownloadSpeedText = $"{p.SpeedKbps:F1} KB/s";
                string totalStr = p.TotalBytes is > 0 ? $" / {p.TotalBytes.Value / (1024.0 * 1024):F1} MB" : "";
                DownloadStatusText = $"{p.StatusMessage} ({p.BytesReceived / (1024.0 * 1024):F2} MB{totalStr})";
                _ctx.SetProgress("镜像下载", p.Percentage, p.StatusMessage);
            });

            OperationResult result;
            if (isMagnet || SelectedDownloadEngine == DownloadEngineKind.Aria2c)
            {
                if (_aria2Engine is null)
                {
                    result = new OperationResult(false, "未注入 Aria2 下载引擎服务。", Array.Empty<string>(), Array.Empty<string>(), "Aria2ServiceMissing");
                }
                else
                {
                    var sources = new List<string>();
                    if (!string.IsNullOrWhiteSpace(url)) sources.Add(url);
                    if (!isMagnet && SelectedCandidate is not null) sources.AddRange(SelectedCandidate.MirrorUrls);
                    else if (!isMagnet && SelectedCatalogItem is not null)
                    {
                        if (!string.IsNullOrWhiteSpace(SelectedCatalogItem.DirectDownloadUrl)) sources.Add(SelectedCatalogItem.DirectDownloadUrl);
                        sources.AddRange(SelectedCatalogItem.MirrorUrls);
                    }

                    string? sha256 = SelectedCandidate?.ExpectedSha256 ?? SelectedCatalogItem?.ExpectedSha256;
                    string? sha1 = SelectedCandidate?.ExpectedSha1 ?? SelectedCatalogItem?.ExpectedSha1;
                    string? md5 = SelectedCandidate?.ExpectedMd5 ?? SelectedCatalogItem?.ExpectedMd5;
                    result = await _aria2Engine.DownloadWithHashesAsync(
                        sources.Distinct(StringComparer.OrdinalIgnoreCase).ToList(),
                        destPath,
                        string.IsNullOrWhiteSpace(sha256) ? null : sha256,
                        string.IsNullOrWhiteSpace(sha1) ? null : sha1,
                        string.IsNullOrWhiteSpace(md5) ? null : md5,
                        DownloadThreads,
                        progress,
                        cts.Token);
                }
            }
            else
            {
                CatalogItem effectiveItem;
                if (SelectedCandidate is not null && SelectedCandidate.MirrorUrls.Count > 0)
                {
                    effectiveItem = new CatalogItem(
                        SelectedCandidate.Id,
                        SelectedCandidate.Title,
                        "Resolved",
                        SelectedCandidate.Architecture,
                        SelectedCandidate.Version,
                        SelectedCandidate.ExpectedSizeBytes,
                        SelectedCandidate.ExpectedSha256 ?? string.Empty,
                        SelectedCandidate.ExpectedMd5,
                        string.IsNullOrWhiteSpace(url) ? SelectedCandidate.MirrorUrls[0] : url,
                        SelectedCandidate.MirrorUrls,
                        null,
                        false,
                        SelectedCandidate.ExpectedSha1);
                }
                else
                {
                    var baseItem = SelectedCatalogItem ?? new CatalogItem(
                        "custom-download",
                        "自定义直链镜像",
                        "Custom",
                        "x64",
                        "Custom",
                        0,
                        string.Empty,
                        null,
                        url,
                        Array.Empty<string>(),
                        null,
                        false);

                    effectiveItem = baseItem with
                    {
                        DirectDownloadUrl = string.IsNullOrWhiteSpace(url) ? baseItem.DirectDownloadUrl : url
                    };
                }

                result = await _downloader.DownloadAsync(
                    effectiveItem,
                    destPath,
                    DownloadThreads,
                    WatchdogMinKbps,
                    WatchdogSeconds,
                    progress,
                    cts.Token);
            }

            if (result.Success)
            {
                LastDownloadedFilePath = result.ProducedArtifacts.FirstOrDefault() ?? destPath;
                DownloadStatusText = result.Summary;
            }
            else
            {
                DownloadStatusText = result.Summary;
            }
            _ctx.ReportResult(result, "镜像断点下载");
        }
        catch (OperationCanceledException)
        {
            DownloadStatusText = "下载已取消，已保留 .part 断点文件以便续传。";
            _ctx.Log.Warn("Downloader", $"Download paused/cancelled for '{destPath}'.");
            _ctx.RefreshLogs();
        }
        finally
        {
            if (ReferenceEquals(_downloadCts, cts))
            {
                _downloadCts = null;
            }
            cts.Dispose();
            IsDownloading = false;
            CommandManager.InvalidateRequerySuggested();
        }
    }

    private void CancelDownload()
    {
        try
        {
            _downloadCts?.Cancel();
        }
        catch (ObjectDisposedException)
        {
            // Already disposed after completion
        }
    }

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

    public void Dispose()
    {
        var cts = Interlocked.Exchange(ref _downloadCts, null);
        if (cts is not null)
        {
            try { cts.Cancel(); } catch (ObjectDisposedException) { }
            cts.Dispose();
        }

        var resolveCts = Interlocked.Exchange(ref _catalogResolveCts, null);
        if (resolveCts is not null)
        {
            try { resolveCts.Cancel(); } catch (ObjectDisposedException) { }
            resolveCts.Dispose();
        }
    }

    private async Task ResolveSelectedCatalogItemAsync(CatalogItem item)
    {
        if (_onlineImageResolver is null)
        {
            return;
        }

        var nextCts = new CancellationTokenSource();
        var prevCts = Interlocked.Exchange(ref _catalogResolveCts, nextCts);
        if (prevCts is not null)
        {
            try { prevCts.Cancel(); } catch (ObjectDisposedException) { }
            prevCts.Dispose();
        }

        try
        {
            DownloadStatusText = $"正在自动解析 \"{item.Title}\" 的官方下载直链...";
            ResolvedDownloadCandidate? resolved = await _onlineImageResolver.ResolveCatalogItemAsync(item, nextCts.Token);
            if (nextCts.Token.IsCancellationRequested || !ReferenceEquals(SelectedCatalogItem, item))
            {
                return;
            }

            if (resolved is not null && resolved.MirrorUrls.Count > 0)
            {
                AppContextService.RunOnUi(() =>
                {
                    if (!ReferenceEquals(SelectedCatalogItem, item))
                    {
                        return;
                    }

                    SelectedCandidate = resolved;
                    string sizeText = resolved.ExpectedSizeBytes > 0
                        ? $"{resolved.ExpectedSizeBytes / (1024.0 * 1024 * 1024):F2} GB"
                        : "大小未知";
                    string sha1Text = string.IsNullOrWhiteSpace(resolved.ExpectedSha1)
                        ? string.Empty
                        : $" · SHA-1: {resolved.ExpectedSha1[..Math.Min(10, resolved.ExpectedSha1.Length)]}...";
                    DownloadStatusText = $"已就绪：{resolved.Title} ({sizeText}{sha1Text})";
                });
            }
            else
            {
                AppContextService.RunOnUi(() =>
                {
                    if (ReferenceEquals(SelectedCatalogItem, item))
                    {
                        DownloadStatusText = $"未能自动解析 \"{item.Title}\" 的官方直链，可点击“多源解析与高级下载...”手动查询。";
                    }
                });
            }
        }
        catch (OperationCanceledException)
        {
            // Superseded by another selection.
        }
        catch (Exception ex)
        {
            _ctx.Log.Warn("OsReinstall", $"Auto-resolve catalog item '{item.Id}' failed: {ex.Message}");
        }
    }

    private async Task UseDownloadedImageAsync()
    {
        if (string.IsNullOrWhiteSpace(LastDownloadedFilePath)) return;
        LocalImagePath = LastDownloadedFilePath;
        SelectedTabIndex = 1;
        await InspectImageAsync();
    }

    private void BrowseLocalImage()
    {
        string? file = _ctx.Dialogs.PickOpenFile(
            "选择本地系统镜像 (ISO / WIM / ESD / GHO)",
            "系统镜像 (*.iso;*.wim;*.esd;*.gho)|*.iso;*.wim;*.esd;*.gho|所有文件 (*.*)|*.*",
            DownloadDirectory);
        if (!string.IsNullOrWhiteSpace(file))
        {
            LocalImagePath = file;
        }
    }

    private void BrowseWorkingDir()
    {
        string? dir = _ctx.Dialogs.PickFolder("选择部署工作/暂存目录", WorkingDirectory);
        if (!string.IsNullOrWhiteSpace(dir))
        {
            WorkingDirectory = dir;
        }
    }

    public async Task InspectImageAsync()
    {
        if (string.IsNullOrWhiteSpace(LocalImagePath)) return;
        _ctx.IsBusy = true;
        _ctx.SetProgress("解析镜像", 25, $"正在读取 {Path.GetFileName(LocalImagePath)} 的版本索引...");
        try
        {
            var meta = await _deployService.InspectImageAsync(LocalImagePath.Trim());
            AppContextService.RunOnUi(() =>
            {
                ImageIsValid = meta.IsValid;
                ImageValidationMessage = meta.ValidationMessage;
                ImageIndexes.Clear();
                foreach (var idx in meta.Images)
                {
                    ImageIndexes.Add(idx);
                }
                SelectedImageIndex = ImageIndexes.FirstOrDefault();
            });
            _ctx.Log.Info("ImageDeploy", $"Inspected '{LocalImagePath}': Valid={meta.IsValid}, Indexes={meta.Images.Count}.");
            _ctx.SetProgress("解析镜像", 100, meta.ValidationMessage);
            _ctx.RefreshLogs();
        }
        finally
        {
            _ctx.IsBusy = false;
        }
    }

    public UnattendOptions BuildUnattendOptions()
    {
        string edition = SelectedImageIndex?.Edition ?? SelectedImageIndex?.Name ?? "Professional";
        string arch = SelectedImageIndex?.Architecture ?? "amd64";
        return new UnattendOptions(
            Edition: edition,
            Architecture: arch,
            ComputerName: string.IsNullOrWhiteSpace(ComputerName) ? "WIN11-PC" : ComputerName.Trim(),
            Locale: string.IsNullOrWhiteSpace(Locale) ? "zh-CN" : Locale.Trim(),
            TimeZone: string.IsNullOrWhiteSpace(TimeZone) ? "China Standard Time" : TimeZone.Trim(),
            BypassWin11Requirements: BypassWin11Requirements,
            SkipMicrosoftAccountAndForceLocalAdmin: SkipMicrosoftAccountAndForceLocalAdmin,
            AdminUsername: string.IsNullOrWhiteSpace(AdminUsername) ? "Admin" : AdminUsername.Trim(),
            AdminPassword: AdminPassword ?? string.Empty,
            AutoLogonAdmin: AutoLogonAdmin,
            DisableTelemetry: DisableTelemetry,
            RemoveBloatware: RemoveBloatware,
            SkipOobeStraightToDesktop: SkipOobeStraightToDesktop,
            ClassicContextMenu: ClassicContextMenu,
            DisableDefender: DisableDefender,
            PreserveWifiProfiles: PreserveWifiProfiles);
    }

    private void RefreshUnattendXmlPreview()
    {
        var opts = BuildUnattendOptions();
        UnattendXmlPreview = _directDeployService is not null
            ? _directDeployService.GenerateUnattendXml(opts)
            : _deployService.GenerateUnattendXml(opts.Edition, opts.Architecture, opts.ComputerName, opts.Locale);
        OnPropertyChanged(nameof(UnattendSummaryText));
    }

    private void PreviewUnattend()
    {
        RefreshUnattendXmlPreview();
        var opts = BuildUnattendOptions();
        _ctx.Dialogs.ShowTextPreview(
            "应答文件预览 (autounattend.xml)",
            $"目标版本: {opts.Edition} | 架构: {opts.Architecture} | 绕过 Win11 硬件限制: {opts.BypassWin11Requirements} | 强制本地管理员: {opts.SkipMicrosoftAccountAndForceLocalAdmin}",
            UnattendXmlPreview);
    }

    private void CopyUnattendXml()
    {
        RefreshUnattendXmlPreview();
        try
        {
            Clipboard.SetText(UnattendXmlPreview);
            _ctx.SetProgress("应答文件", 100, "已复制 autounattend.xml 内容到剪贴板");
        }
        catch (Exception ex)
        {
            _ctx.Dialogs.ShowError("复制失败", ex.Message);
        }
    }

    private DeploymentRequest BuildDeployRequest()
    {
        string targetRoot = SelectedTargetVolume?.RootPath ?? "C:\\";
        int index = SelectedImageIndex?.Index ?? 1;
        string workDir = string.IsNullOrWhiteSpace(WorkingDirectory)
            ? _ctx.Settings.WorkingDirectory
            : WorkingDirectory.Trim();

        return new DeploymentRequest(
            LocalImagePath.Trim(),
            index,
            targetRoot,
            workDir,
            ExportDrivers,
            InjectUnattend,
            InjectWin7NvmeUsb3,
            AutoUnlockBitLocker,
            string.IsNullOrWhiteSpace(ComputerName) ? "WIN11-PC" : ComputerName.Trim(),
            string.IsNullOrWhiteSpace(Locale) ? "zh-CN" : Locale.Trim());
    }

    private async Task PreviewDeployPlanAsync()
    {
        var req = BuildDeployRequest();
        var plan = await _deployService.PreviewDeploymentAsync(req);
        _ctx.Dialogs.ShowPlanPreview(plan with { DryRun = _ctx.DryRunMode });
    }

    private async Task PrepareDeploymentAsync()
    {
        var req = BuildDeployRequest();
        var plan = await _deployService.PreviewDeploymentAsync(req);
        if (!plan.CanExecute)
        {
            _ctx.Dialogs.ShowError("部署参数受阻", plan.BlockingReason ?? "请先选择有效的系统镜像与目标分区。");
            return;
        }

        string? preflightSummary = await CheckPreflightBeforeDeployAsync(req.TargetPartitionRoot, req.SourceImagePath, req.ImageIndex);
        if (preflightSummary == "__BLOCK__") return;

        bool dryRun = _ctx.DryRunMode;
        if (!dryRun)
        {
            bool ok = _ctx.Dialogs.Confirm(
                "确认准备系统重装部署",
                $"即将准备以下离线重装任务：\n\n" +
                $"源镜像: {req.SourceImagePath} (Index {req.ImageIndex})\n" +
                $"目标分区: {req.TargetPartitionRoot}\n" +
                $"工作目录: {req.WorkingDirectory}\n" +
                $"导出本机驱动: {(req.ExportDrivers ? "是" : "否")}\n" +
                $"注入 autounattend.xml: {(req.InjectUnattend ? "是" : "否")}\n" +
                (string.IsNullOrWhiteSpace(preflightSummary) ? "" : $"\n预检提示:\n{preflightSummary}\n") +
                "\n注意：此步骤会在工作目录生成离线任务清单与 WinPE 启动项，不会自动强制重启或立即格式化分区。",
                "确认准备",
                isDanger: true);
            if (!ok) return;
        }

        _ctx.IsBusy = true;
        try
        {
            var progress = new Progress<OperationProgress>(p => _ctx.SetProgress(p.Stage, p.Percentage, p.Message));
            OperationResult result = _deployService is JsySystem::JsyOs.System.Services.ImageDeployService concreteDeploy
                ? await concreteDeploy.PrepareDeploymentAsync(req, InjectUnattend ? BuildUnattendOptions() : null, dryRun, progress)
                : await _deployService.PrepareDeploymentAsync(req, dryRun, progress);
            _ctx.ReportResult(result, "准备系统重装");
        }
        finally
        {
            _ctx.IsBusy = false;
        }
    }

    private async Task PreviewDirectDeployAsync()
    {
        if (_directDeployService is null) return;
        var req = BuildDeployRequest();
        var opts = InjectUnattend ? BuildUnattendOptions() : null;
        var plan = await _directDeployService.PreviewDirectDeployAsync(req, opts, DirectFormatTarget);
        _ctx.Dialogs.ShowPlanPreview(plan with { DryRun = _ctx.DryRunMode });
    }

    public async Task ExecuteDirectDeployAsync()
    {
        if (_directDeployService is null) return;
        var req = BuildDeployRequest();
        var opts = InjectUnattend ? BuildUnattendOptions() : null;
        var plan = await _directDeployService.PreviewDirectDeployAsync(req, opts, DirectFormatTarget);

        if (!plan.CanExecute)
        {
            _ctx.Dialogs.ShowError("直接部署参数受阻", plan.BlockingReason ?? "请先选择有效的系统镜像与非当前系统目标分区。");
            return;
        }

        string? preflightSummary = await CheckPreflightBeforeDeployAsync(req.TargetPartitionRoot, req.SourceImagePath, req.ImageIndex);
        if (preflightSummary == "__BLOCK__") return;

        bool dryRun = _ctx.DryRunMode;
        if (!dryRun)
        {
            bool ok = _ctx.Dialogs.Confirm(
                "确认执行无重启直接部署 (双系统)",
                $"即将从桌面端直接向非当前系统分区写入 Windows 映像：\n\n" +
                $"源镜像: {req.SourceImagePath} (Index {req.ImageIndex})\n" +
                $"目标分区: {req.TargetPartitionRoot}\n" +
                $"部署前格式化目标分区: {(DirectFormatTarget ? "是 (将清除该分区数据!)" : "否")}\n" +
                $"设置一次性引导: {(DirectSetOneTimeBoot ? "是 (/bootsequence)" : "否 (仅追加菜单)")}\n" +
                $"绕过 Win11 硬件限制: {(BypassWin11Requirements ? "是" : "否")}\n" +
                (string.IsNullOrWhiteSpace(preflightSummary) ? "" : $"\n预检提示:\n{preflightSummary}\n") +
                "\n当前主系统不会被重启或覆盖。",
                "开始直接部署",
                isDanger: true);
            if (!ok) return;
        }

        _ctx.IsBusy = true;
        try
        {
            var progress = new Progress<OperationProgress>(p => _ctx.SetProgress(p.Stage, p.Percentage, p.Message));
            var result = await _directDeployService.DirectDeployAsync(
                req,
                opts,
                DirectFormatTarget,
                DirectSetOneTimeBoot,
                dryRun,
                progress);
            _ctx.ReportResult(result, "无重启直接部署");
        }
        finally
        {
            _ctx.IsBusy = false;
        }
    }

    private void BrowseVhdxSavePath()
    {
        string? file = _ctx.Dialogs.PickSaveFile(
            "选择或新建 VHDX 虚拟磁盘路径 (必须位于 GPT 磁盘的 NTFS 分区)",
            "VHDX 虚拟磁盘 (*.vhdx)|*.vhdx",
            ".vhdx",
            Path.GetFileName(VhdxFilePath),
            Path.GetDirectoryName(VhdxFilePath));
        if (!string.IsNullOrWhiteSpace(file))
        {
            VhdxFilePath = file;
        }
    }

    public async Task DiscoverVhdxEntriesAsync()
    {
        if (_vhdxBootService is null) return;
        var entries = await _vhdxBootService.DiscoverVhdxBootEntriesAsync();
        AppContextService.RunOnUi(() =>
        {
            VhdxEntries.Clear();
            foreach (var e in entries) VhdxEntries.Add(e);
            SelectedVhdxEntry = VhdxEntries.FirstOrDefault();
        });
    }

    private VhdxInstallRequest BuildVhdxRequest()
    {
        return new VhdxInstallRequest(
            VhdxFilePath: VhdxFilePath.Trim(),
            MaxSizeGb: VhdxMaxSizeGb,
            SourceImagePath: LocalImagePath.Trim(),
            ImageIndex: SelectedImageIndex?.Index ?? 1,
            BootMenuLabel: string.IsNullOrWhiteSpace(VhdxBootMenuLabel) ? "Windows 11 VHDX Native Boot" : VhdxBootMenuLabel.Trim(),
            UnattendXmlContent: InjectUnattend ? _directDeployService?.GenerateUnattendXml(BuildUnattendOptions()) ?? UnattendXmlPreview : null,
            DriversDirectory: null,
            SetOneTimeBootSequence: VhdxSetOneTimeBoot);
    }

    public async Task PreviewVhdxInstallAsync()
    {
        if (_vhdxBootService is null) return;
        var req = BuildVhdxRequest();
        var plan = await _vhdxBootService.PreviewInstallAsync(req);
        _ctx.Dialogs.ShowPlanPreview(plan with { DryRun = _ctx.DryRunMode });
    }

    public async Task InstallVhdxAsync()
    {
        if (_vhdxBootService is null) return;
        var req = BuildVhdxRequest();
        var plan = await _vhdxBootService.PreviewInstallAsync(req);
        if (!plan.CanExecute)
        {
            _ctx.Dialogs.ShowError("VHDX 安装参数受阻", plan.BlockingReason ?? "请检查 VHDX 路径与源镜像。");
            return;
        }

        string? vhdxRoot = Path.GetPathRoot(req.VhdxFilePath);
        string? preflightSummary = await CheckPreflightBeforeDeployAsync(vhdxRoot, req.SourceImagePath, req.ImageIndex);
        if (preflightSummary == "__BLOCK__") return;

        bool dryRun = _ctx.DryRunMode;
        if (!dryRun)
        {
            bool ok = _ctx.Dialogs.Confirm(
                "确认 VHDX 原生启动安装",
                $"即将创建动态扩展 VHDX 并注册为 BCD 原生启动项：\n\n" +
                $"VHDX 路径: {req.VhdxFilePath} (最大 {req.MaxSizeGb} GB)\n" +
                $"源镜像: {req.SourceImagePath} (Index {req.ImageIndex})\n" +
                $"引导菜单名称: {req.BootMenuLabel}\n" +
                (string.IsNullOrWhiteSpace(preflightSummary) ? "" : $"\n预检提示:\n{preflightSummary}\n") +
                "\n不会修改当前主系统的任何系统文件。",
                "开始 VHDX 安装",
                isDanger: false);
            if (!ok) return;
        }

        _ctx.IsBusy = true;
        try
        {
            var progress = new Progress<OperationProgress>(p => _ctx.SetProgress(p.Stage, p.Percentage, p.Message));
            var result = await _vhdxBootService.InstallAsync(req, dryRun, progress);
            _ctx.ReportResult(result, "VHDX 原生启动安装");
            if (result.Success && !dryRun)
            {
                await DiscoverVhdxEntriesAsync();
            }
        }
        finally
        {
            _ctx.IsBusy = false;
        }
    }

    public async Task RemoveVhdxEntryAsync()
    {
        if (_vhdxBootService is null || SelectedVhdxEntry is null) return;
        var entry = SelectedVhdxEntry;

        var plan = await _vhdxBootService.PreviewRemoveAsync(entry.BcdGuid, entry.VhdxFilePath);
        if (!plan.CanExecute)
        {
            _ctx.Dialogs.ShowError("无法卸载 VHDX 引导项", plan.BlockingReason ?? "该项受保护或参数无效。");
            return;
        }

        bool dryRun = _ctx.DryRunMode;
        if (!dryRun)
        {
            bool ok = _ctx.Dialogs.Confirm(
                "确认卸载 VHDX 启动项",
                $"确定移除 VHDX 启动项吗？\n\n" +
                $"BCD GUID: {entry.BcdGuid}\n" +
                $"描述: {entry.Description}\n" +
                $"VHDX 文件: {entry.VhdxFilePath}\n" +
                $"同时删除 .vhdx 磁盘文件: {(DeleteVhdxFileOnUninstall ? "是 (永久删除)" : "否 (仅移除 BCD 菜单)")}",
                "确认卸载",
                isDanger: DeleteVhdxFileOnUninstall);
            if (!ok) return;
        }

        _ctx.IsBusy = true;
        try
        {
            var progress = new Progress<OperationProgress>(p => _ctx.SetProgress(p.Stage, p.Percentage, p.Message));
            var result = await _vhdxBootService.RemoveAsync(
                entry.BcdGuid,
                entry.VhdxFilePath,
                DeleteVhdxFileOnUninstall,
                dryRun,
                progress);
            _ctx.ReportResult(result, "卸载 VHDX 启动项");
            if (result.Success && !dryRun)
            {
                await DiscoverVhdxEntriesAsync();
            }
        }
        finally
        {
            _ctx.IsBusy = false;
        }
    }

    private async Task<string?> CheckPreflightBeforeDeployAsync(string? targetRoot, string? sourceImagePath, int imageIndex)
    {
        if (_preflightService is null) return null;
        try
        {
            var report = await _preflightService.RunAsync(targetRoot, sourceImagePath, imageIndex);
            var criticals = report.Items.Where(i => i.Severity == DiagnosticSeverity.Critical).ToList();
            var warnings = report.Items.Where(i => i.Severity == DiagnosticSeverity.Warning).ToList();

            if (criticals.Count > 0 && !_ctx.DryRunMode)
            {
                string msg = string.Join("\n\n", criticals.Select(c => $"[{c.Code}] {c.Title}\n{c.Detail}\n建议: {c.Recommendation}"));
                _ctx.Dialogs.ShowError("部署前预检拦截 (Critical)", msg);
                return "__BLOCK__";
            }

            if (warnings.Count > 0)
            {
                return string.Join("\n", warnings.Select(w => $"• [{w.Code}] {w.Title}: {w.Detail}"));
            }
        }
        catch (Exception ex)
        {
            _ctx.Log.Warn("Preflight", $"Preflight check skipped due to error: {ex.Message}");
        }
        return null;
    }

    private void OnError(Exception ex)
    {
        _ctx.Log.Error("OsReinstall", "Operation failed.", ex);
        _ctx.RefreshLogs();
        _ctx.Dialogs.ShowError("重装系统操作失败", ex.Message);
    }
}
