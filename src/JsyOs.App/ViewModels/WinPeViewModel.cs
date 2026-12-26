using System.Collections.ObjectModel;
using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Input;
using JsyOs.Core.Abstractions;
using JsyOs.Core.Models;

namespace JsyOs.App.ViewModels;

public sealed record DiscoveredPeAsset(string WimPath, string SdiPath, string Label)
{
    public string DisplayText => $"{Label}  ({WimPath})";
}

public sealed class WinPeViewModel : ObservableObject
{
    private const string EspGptTypeGuid = "{c12a7328-f81f-11d2-ba4b-00a0c93ec93b}";

    private static readonly JsonSerializerOptions PreviewJsonOptions = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase
    };

    private readonly AppContextService _ctx;
    private readonly IWinPeService _winPeService;
    private readonly IBcdService _bcdService;
    private readonly IWinPeAcquisitionService? _acquisitionService;
    private readonly IWinPePatcherService? _patcherService;
    private readonly IDiskGuidResolver? _diskGuidResolver;
    private readonly IOneClickWinPeService? _oneClickWinPeService;

    private DiscoveredPeAsset? _selectedAsset;
    private string _wimPath = string.Empty;
    private string _sdiPath = string.Empty;
    private string _menuLabel = "JSYOS WinPE 维护系统";
    private int _timeoutSeconds = 10;
    private BcdBootMode _bootMode = BcdBootMode.AddLast;
    private bool _useCustomGuids;
    private string _loaderGuid = "{0db61bc1-4b2f-4c2e-b2c2-282841c096b4}";
    private string _sdiGuid = "{97f54654-9745-4b9c-aeab-907558fe1510}";
    private string _sessionLoaderGuid = $"{{{Guid.NewGuid()}}}";
    private string _sessionSdiGuid = $"{{{Guid.NewGuid()}}}";
    private string _customStorePath = string.Empty;
    private BcdEntry? _selectedBcdEntry;

    private CatalogItem? _selectedOpenSourceWinPe;
    private string _acquisitionStatusText = "可一键下载开源纯净 WinPE，或从本机 Winre.wim 无损衍生工作区副本";
    private string _peAgentExePath = string.Empty;
    private string _outputPatchedWimName = "jsyos_pe_patched.wim";
    private bool _embedTaskManifest = true;
    private DiskPartitionGuidInfo? _selectedTargetGuidInfo;
    private DiskPartitionGuidInfo? _selectedSourceGuidInfo;
    private string _taskSourceImagePath = string.Empty;
    private int _taskImageIndex = 1;
    private bool _taskFormatTarget;
    private bool _taskAutoReboot = true;
    private string _taskManifestPreviewJson = string.Empty;
    private bool _forceRebuildPatchedPe;
    private bool _oneClickRebootImmediately = true;
    private string _oneClickPeStatusText = "自动检查或从本机 WinRE 派生定制 WinPE（内置图形安装器），写入一次性 /bootsequence 并重启直达 PE。";

    public WinPeViewModel(
        AppContextService ctx,
        IWinPeService winPeService,
        IBcdService bcdService,
        IWinPeAcquisitionService? acquisitionService = null,
        IWinPePatcherService? patcherService = null,
        IDiskGuidResolver? diskGuidResolver = null,
        IOneClickWinPeService? oneClickWinPeService = null)
    {
        _ctx = ctx;
        _winPeService = winPeService;
        _bcdService = bcdService;
        _acquisitionService = acquisitionService;
        _patcherService = patcherService;
        _diskGuidResolver = diskGuidResolver;
        _oneClickWinPeService = oneClickWinPeService;

        _peAgentExePath = ResolveDefaultPeAgentPath();

        DiscoverAssetsCommand = new AsyncRelayCommand(DiscoverAssetsAsync, () => !_ctx.IsBusy, OnError);
        BrowseWimCommand = new RelayCommand(BrowseWim);
        BrowseSdiCommand = new RelayCommand(BrowseSdi);
        BrowseStoreCommand = new RelayCommand(BrowseStore);
        PreviewPlanCommand = new AsyncRelayCommand(PreviewPlanAsync, () => !_ctx.IsBusy, OnError);
        ProvisionCommand = new AsyncRelayCommand(ProvisionAsync, () => !_ctx.IsBusy, OnError);
        RefreshBcdCommand = new AsyncRelayCommand(RefreshBcdAsync, () => !_ctx.IsBusy, OnError);
        RemoveEntryCommand = new AsyncRelayCommand(
            RemoveEntryAsync,
            () => !_ctx.IsBusy && SelectedBcdEntry is not null,
            OnError);

        AcquireOpenSourceWinPeCommand = new AsyncRelayCommand(
            AcquireOpenSourceWinPeAsync,
            () => !_ctx.IsBusy && _acquisitionService is not null && SelectedOpenSourceWinPe is not null,
            OnError);

        DeriveLocalWinReCommand = new AsyncRelayCommand(
            DeriveLocalWinReAsync,
            () => !_ctx.IsBusy && _acquisitionService is not null,
            OnError);

        RefreshPartitionGuidsCommand = new AsyncRelayCommand(
            RefreshPartitionGuidsAsync,
            () => !_ctx.IsBusy && _diskGuidResolver is not null,
            OnError);

        BrowsePeAgentCommand = new RelayCommand(BrowsePeAgent);
        BrowseTaskSourceImageCommand = new RelayCommand(BrowseTaskSourceImage);
        GenerateTaskManifestPreviewCommand = new RelayCommand(UpdateTaskManifestPreview);
        PreviewPePatchCommand = new AsyncRelayCommand(
            PreviewPePatchAsync,
            () => !_ctx.IsBusy && _patcherService is not null,
            OnError);

        CopyAndInjectPeCommand = new AsyncRelayCommand(
            CopyAndInjectPeAsync,
            () => !_ctx.IsBusy && _patcherService is not null,
            OnError);

        OpenWinPeAdvancedCommand = new RelayCommand(() => _ctx.Dialogs.ShowWinPeAdvanced(this));
        CopySelectedBcdGuidCommand = new RelayCommand(CopySelectedBcdGuid, () => SelectedBcdEntry is not null);
        PreviewOneClickEnterWinPeCommand = new AsyncRelayCommand(
            PreviewOneClickEnterWinPeAsync,
            () => !_ctx.IsBusy && _oneClickWinPeService is not null,
            OnError);
        OneClickEnterWinPeCommand = new AsyncRelayCommand(
            OneClickEnterWinPeAsync,
            () => !_ctx.IsBusy && _oneClickWinPeService is not null,
            OnError);

        ApplySettingsToFields();
        _ctx.SettingsApplied += ApplySettingsToFields;
        _ctx.BcdUpdated += SyncBcdEntries;
    }

    public ObservableCollection<DiscoveredPeAsset> DiscoveredAssets { get; } = new();
    public ObservableCollection<BcdEntry> BcdEntries { get; } = new();
    public ObservableCollection<CatalogItem> OpenSourceWinPeCatalog { get; } = new();
    public ObservableCollection<DiskPartitionGuidInfo> PartitionGuids { get; } = new();
    public IReadOnlyList<BcdBootMode> BootModes { get; } = Enum.GetValues<BcdBootMode>();

    public DiscoveredPeAsset? SelectedAsset
    {
        get => _selectedAsset;
        set
        {
            if (SetProperty(ref _selectedAsset, value) && value is not null)
            {
                WimPath = value.WimPath;
                SdiPath = value.SdiPath;
            }
        }
    }

    public string WimPath
    {
        get => _wimPath;
        set => SetProperty(ref _wimPath, value);
    }

    public string SdiPath
    {
        get => _sdiPath;
        set => SetProperty(ref _sdiPath, value);
    }

    public string MenuLabel
    {
        get => _menuLabel;
        set => SetProperty(ref _menuLabel, value);
    }

    public int TimeoutSeconds
    {
        get => _timeoutSeconds;
        set => SetProperty(ref _timeoutSeconds, Math.Clamp(value, 0, 60));
    }

    public BcdBootMode BootMode
    {
        get => _bootMode;
        set => SetProperty(ref _bootMode, value);
    }

    public bool UseCustomGuids
    {
        get => _useCustomGuids;
        set => SetProperty(ref _useCustomGuids, value);
    }

    public string LoaderGuid
    {
        get => _loaderGuid;
        set
        {
            if (SetProperty(ref _loaderGuid, value))
            {
                UpdateTaskManifestPreview();
            }
        }
    }

    public string SdiGuid
    {
        get => _sdiGuid;
        set
        {
            if (SetProperty(ref _sdiGuid, value))
            {
                UpdateTaskManifestPreview();
            }
        }
    }

    public string CustomStorePath
    {
        get => _customStorePath;
        set => SetProperty(ref _customStorePath, value);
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

    public CatalogItem? SelectedOpenSourceWinPe
    {
        get => _selectedOpenSourceWinPe;
        set
        {
            if (SetProperty(ref _selectedOpenSourceWinPe, value))
            {
                CommandManager.InvalidateRequerySuggested();
            }
        }
    }

    public string AcquisitionStatusText
    {
        get => _acquisitionStatusText;
        private set => SetProperty(ref _acquisitionStatusText, value);
    }

    public string PeAgentExePath
    {
        get => _peAgentExePath;
        set => SetProperty(ref _peAgentExePath, value);
    }

    public string OutputPatchedWimName
    {
        get => _outputPatchedWimName;
        set => SetProperty(ref _outputPatchedWimName, value);
    }

    public bool EmbedTaskManifest
    {
        get => _embedTaskManifest;
        set
        {
            if (SetProperty(ref _embedTaskManifest, value))
            {
                UpdateTaskManifestPreview();
            }
        }
    }

    public DiskPartitionGuidInfo? SelectedTargetGuidInfo
    {
        get => _selectedTargetGuidInfo;
        set
        {
            if (SetProperty(ref _selectedTargetGuidInfo, value))
            {
                UpdateTaskManifestPreview();
            }
        }
    }

    public DiskPartitionGuidInfo? SelectedSourceGuidInfo
    {
        get => _selectedSourceGuidInfo;
        set
        {
            if (SetProperty(ref _selectedSourceGuidInfo, value))
            {
                UpdateTaskManifestPreview();
            }
        }
    }

    public string TaskSourceImagePath
    {
        get => _taskSourceImagePath;
        set
        {
            if (SetProperty(ref _taskSourceImagePath, value))
            {
                UpdateTaskManifestPreview();
            }
        }
    }

    public int TaskImageIndex
    {
        get => _taskImageIndex;
        set
        {
            if (SetProperty(ref _taskImageIndex, Math.Max(1, value)))
            {
                UpdateTaskManifestPreview();
            }
        }
    }

    public bool TaskFormatTarget
    {
        get => _taskFormatTarget;
        set
        {
            if (SetProperty(ref _taskFormatTarget, value))
            {
                UpdateTaskManifestPreview();
            }
        }
    }

    public bool TaskAutoReboot
    {
        get => _taskAutoReboot;
        set
        {
            if (SetProperty(ref _taskAutoReboot, value))
            {
                UpdateTaskManifestPreview();
            }
        }
    }

    public string TaskManifestPreviewJson
    {
        get => _taskManifestPreviewJson;
        private set => SetProperty(ref _taskManifestPreviewJson, value);
    }

    public bool ForceRebuildPatchedPe
    {
        get => _forceRebuildPatchedPe;
        set => SetProperty(ref _forceRebuildPatchedPe, value);
    }

    public bool OneClickRebootImmediately
    {
        get => _oneClickRebootImmediately;
        set => SetProperty(ref _oneClickRebootImmediately, value);
    }

    public string OneClickPeStatusText
    {
        get => _oneClickPeStatusText;
        private set => SetProperty(ref _oneClickPeStatusText, value);
    }

    public ICommand DiscoverAssetsCommand { get; }
    public ICommand BrowseWimCommand { get; }
    public ICommand BrowseSdiCommand { get; }
    public ICommand BrowseStoreCommand { get; }
    public ICommand PreviewPlanCommand { get; }
    public ICommand ProvisionCommand { get; }
    public ICommand RefreshBcdCommand { get; }
    public ICommand RemoveEntryCommand { get; }

    public ICommand AcquireOpenSourceWinPeCommand { get; }
    public ICommand DeriveLocalWinReCommand { get; }
    public ICommand RefreshPartitionGuidsCommand { get; }
    public ICommand BrowsePeAgentCommand { get; }
    public ICommand BrowseTaskSourceImageCommand { get; }
    public ICommand GenerateTaskManifestPreviewCommand { get; }
    public ICommand PreviewPePatchCommand { get; }
    public ICommand CopyAndInjectPeCommand { get; }
    public ICommand OpenWinPeAdvancedCommand { get; }
    public ICommand CopySelectedBcdGuidCommand { get; }
    public ICommand PreviewOneClickEnterWinPeCommand { get; }
    public ICommand OneClickEnterWinPeCommand { get; }

    public async Task InitializeAsync()
    {
        await DiscoverAssetsAsync();
        await LoadOpenSourceWinPeCatalogAsync();
        if (_diskGuidResolver is not null)
        {
            await RefreshPartitionGuidsAsync();
        }
        else
        {
            UpdateTaskManifestPreview();
        }
        SyncBcdEntries();
    }

    private void ApplySettingsToFields()
    {
        var s = _ctx.Settings;
        if (!string.IsNullOrWhiteSpace(s.CustomPeWimPath))
        {
            WimPath = s.CustomPeWimPath;
        }
        if (!string.IsNullOrWhiteSpace(s.CustomBootSdiPath))
        {
            SdiPath = s.CustomBootSdiPath;
        }
        MenuLabel = s.BcdMenuLabel;
        TimeoutSeconds = s.BcdTimeoutSeconds;
        BootMode = s.BcdBootMode;
        UseCustomGuids = s.UseCustomBcdGuids;
        LoaderGuid = s.CustomLoaderGuid;
        SdiGuid = s.CustomSdiGuid;
        if (string.IsNullOrWhiteSpace(PeAgentExePath))
        {
            PeAgentExePath = ResolveDefaultPeAgentPath();
        }
    }

    private async Task LoadOpenSourceWinPeCatalogAsync()
    {
        if (_acquisitionService is null) return;
        var items = await _acquisitionService.GetOpenSourceWinPeCatalogAsync();
        AppContextService.RunOnUi(() =>
        {
            OpenSourceWinPeCatalog.Clear();
            foreach (var item in items)
            {
                OpenSourceWinPeCatalog.Add(item);
            }
            SelectedOpenSourceWinPe = OpenSourceWinPeCatalog.FirstOrDefault();
        });
    }

    public async Task DiscoverAssetsAsync()
    {
        _ctx.SetProgress("一键进 PE", 25, "正在自动探测本机 WinPE 镜像与 SDI...");
        var found = await _winPeService.DiscoverLocalPeAssetsAsync();

        AppContextService.RunOnUi(() =>
        {
            DiscoveredAssets.Clear();
            foreach (var (wim, sdi, label) in found)
            {
                DiscoveredAssets.Add(new DiscoveredPeAsset(wim, sdi, label));
            }

            if (string.IsNullOrWhiteSpace(WimPath) && DiscoveredAssets.Count > 0)
            {
                SelectedAsset = DiscoveredAssets[0];
            }
        });

        _ctx.Log.Info("WinPE", $"Discovered {found.Count} local WinPE asset(s).");
        _ctx.SetProgress("一键进 PE", 100, $"探测到 {found.Count} 个可用本机 PE 资产");
        _ctx.RefreshLogs();
    }

    public async Task AcquireOpenSourceWinPeAsync()
    {
        if (_acquisitionService is null || SelectedOpenSourceWinPe is null) return;

        if (_ctx.DryRunMode)
        {
            string targetDir = AppPaths.WorkspacePeDir;
            var dryResult = new OperationResult(
                true,
                $"[Dry-Run] 计划从开源渠道获取 \"{SelectedOpenSourceWinPe.Title}\" 到 {targetDir}。",
                new[] { $"Download {SelectedOpenSourceWinPe.DirectDownloadUrl ?? SelectedOpenSourceWinPe.OfficialPortalUrl} -> {targetDir}" },
                Array.Empty<string>());
            AcquisitionStatusText = dryResult.Summary;
            _ctx.ReportResult(dryResult, "获取开源 WinPE");
            return;
        }

        _ctx.IsBusy = true;
        AcquisitionStatusText = $"正在下载并准备 {SelectedOpenSourceWinPe.Title}...";
        try
        {
            var progress = new Progress<DownloadProgress>(p =>
                _ctx.SetProgress("开源 WinPE 获取", p.Percentage, p.StatusMessage));

            var result = await _acquisitionService.AcquireOpenSourceWinPeAsync(
                SelectedOpenSourceWinPe,
                AppPaths.WorkspacePeDir,
                progress);

            AcquisitionStatusText = result.Summary;
            _ctx.ReportResult(result, "获取开源 WinPE");
            if (result.Success)
            {
                await DiscoverAssetsAsync();
            }
        }
        finally
        {
            _ctx.IsBusy = false;
        }
    }

    public async Task DeriveLocalWinReAsync()
    {
        if (_acquisitionService is null) return;

        if (_ctx.DryRunMode)
        {
            var dryResult = new OperationResult(
                true,
                $"[Dry-Run] 计划通过 reagentc /info 定位本机 Winre.wim 并无损复制到 {AppPaths.WorkspacePeDir}（不修改原文件）。",
                new[] { "reagentc.exe /info", $"Copy Winre.wim + boot.sdi -> {AppPaths.WorkspacePeDir}" },
                Array.Empty<string>());
            AcquisitionStatusText = dryResult.Summary;
            _ctx.ReportResult(dryResult, "WinRE 无损衍生");
            return;
        }

        _ctx.IsBusy = true;
        AcquisitionStatusText = "正在探测并无损衍生本机 Winre.wim 到工作区...";
        _ctx.SetProgress("WinRE 无损衍生", 35, "正在执行 reagentc /info 并无损复制 Winre.wim...");
        try
        {
            var result = await _acquisitionService.DeriveFromLocalWinReAsync(AppPaths.WorkspacePeDir);
            AcquisitionStatusText = result.Summary;
            _ctx.ReportResult(result, "WinRE 无损衍生");
            if (result.Success)
            {
                await DiscoverAssetsAsync();
                string derivedWim = Path.Combine(AppPaths.WorkspacePeDir, "Winre_jsyos.wim");
                string derivedSdi = Path.Combine(AppPaths.WorkspacePeDir, "boot.sdi");
                if (File.Exists(derivedWim)) WimPath = derivedWim;
                if (File.Exists(derivedSdi)) SdiPath = derivedSdi;
            }
        }
        finally
        {
            _ctx.IsBusy = false;
        }
    }

    public async Task RefreshPartitionGuidsAsync()
    {
        if (_diskGuidResolver is null) return;
        var list = await _diskGuidResolver.GetAllPartitionGuidsAsync();
        AppContextService.RunOnUi(() =>
        {
            PartitionGuids.Clear();
            foreach (var item in list)
            {
                PartitionGuids.Add(item);
            }

            SelectedTargetGuidInfo ??= PartitionGuids.FirstOrDefault(p =>
                !string.IsNullOrWhiteSpace(p.DriveLetter) &&
                !p.DriveLetter.StartsWith("C", StringComparison.OrdinalIgnoreCase))
                ?? PartitionGuids.FirstOrDefault();

            SelectedSourceGuidInfo ??= PartitionGuids.FirstOrDefault(p =>
                !string.IsNullOrWhiteSpace(p.DriveLetter) &&
                AppPaths.RootDir.StartsWith(p.DriveLetter, StringComparison.OrdinalIgnoreCase))
                ?? PartitionGuids.FirstOrDefault(p => !string.IsNullOrWhiteSpace(p.DriveLetter));

            UpdateTaskManifestPreview();
        });
    }

    public PeTaskManifest BuildTaskManifest()
    {
        var target = SelectedTargetGuidInfo;
        var source = SelectedSourceGuidInfo;
        var esp = target?.PartitionStyle == PartitionStyle.Mbr
            ? null
            : PartitionGuids.FirstOrDefault(p =>
                    p.PartitionStyle == PartitionStyle.Gpt &&
                    p.DiskNumber == (target?.DiskNumber ?? 0) &&
                    string.Equals(p.GptTypeGuid, EspGptTypeGuid, StringComparison.OrdinalIgnoreCase))
                ?? PartitionGuids.FirstOrDefault(p =>
                    p.PartitionStyle == PartitionStyle.Gpt &&
                    string.Equals(p.GptTypeGuid, EspGptTypeGuid, StringComparison.OrdinalIgnoreCase))
                ?? PartitionGuids.FirstOrDefault(p =>
                    p.PartitionStyle == PartitionStyle.Gpt &&
                    p.DiskNumber == (target?.DiskNumber ?? 0) &&
                    string.IsNullOrWhiteSpace(p.GptTypeGuid) &&
                    string.IsNullOrWhiteSpace(p.DriveLetter))
                ?? PartitionGuids.FirstOrDefault(p =>
                    p.PartitionStyle == PartitionStyle.Gpt &&
                    string.IsNullOrWhiteSpace(p.GptTypeGuid) &&
                    string.IsNullOrWhiteSpace(p.DriveLetter));

        string sourceImg = TaskSourceImagePath.Trim();
        string sourceRel = sourceImg;
        if (!string.IsNullOrWhiteSpace(sourceImg) && Path.IsPathRooted(sourceImg))
        {
            string? root = Path.GetPathRoot(sourceImg);
            if (!string.IsNullOrWhiteSpace(root))
            {
                sourceRel = sourceImg[root.Length..].TrimStart('\\', '/');
            }
        }

        string effectiveLoader = UseCustomGuids && !string.IsNullOrWhiteSpace(LoaderGuid) ? LoaderGuid.Trim() : "{0db61bc1-4b2f-4c2e-b2c2-282841c096b4}";
        string effectiveSdi = UseCustomGuids && !string.IsNullOrWhiteSpace(SdiGuid) ? SdiGuid.Trim() : "{97f54654-9745-4b9c-aeab-907558fe1510}";

        return new PeTaskManifest(
            SchemaVersion: 1,
            TaskId: $"pe_{DateTime.UtcNow:yyyyMMddHHmmss}",
            Mode: "setup",
            CreatedUtc: DateTime.UtcNow,
            CountdownSeconds: 5,
            TargetDiskGuid: target?.DiskGuid ?? string.Empty,
            TargetPartitionGuid: target?.PartitionGuid ?? string.Empty,
            TargetDiskNumber: target?.DiskNumber ?? 0,
            TargetPartitionNumber: target?.PartitionNumber ?? 0,
            TargetPartitionOffsetBytes: target?.OffsetBytes ?? 0,
            TargetFallbackDrive: target?.DriveLetter ?? "D:",
            FormatTargetBeforeApply: TaskFormatTarget,
            FormatFileSystem: "NTFS",
            SourceDiskGuid: source?.DiskGuid ?? string.Empty,
            SourcePartitionGuid: source?.PartitionGuid ?? string.Empty,
            SourceImageRelativePath: sourceRel,
            SourceImageFallbackPath: sourceImg,
            ImageIndex: Math.Max(1, TaskImageIndex),
            EspDiskGuid: esp?.DiskGuid,
            EspPartitionGuid: esp?.PartitionGuid,
            DriversRelativePath: null,
            UnattendRelativePath: null,
            BootRepairMode: target?.PartitionStyle == PartitionStyle.Mbr ? "BIOS" : "UEFI",
            AutoRebootAfterComplete: TaskAutoReboot,
            RemoveTempPeEntryOnComplete: true,
            PeBcdLoaderGuid: effectiveLoader,
            PeBcdSdiGuid: effectiveSdi);
    }

    private void UpdateTaskManifestPreview()
    {
        var manifest = BuildTaskManifest();
        TaskManifestPreviewJson = JsonSerializer.Serialize(manifest, PreviewJsonOptions);
    }

    private PePatchRequest BuildPatchRequest()
    {
        return new PePatchRequest(
            SourceWimPath: WimPath.Trim(),
            SourceSdiPath: SdiPath.Trim(),
            WorkspacePeDirectory: AppPaths.WorkspacePeDir,
            PeAgentExePath: PeAgentExePath.Trim(),
            EmbeddedTaskManifest: EmbedTaskManifest ? BuildTaskManifest() : null,
            OutputWimFileName: string.IsNullOrWhiteSpace(OutputPatchedWimName) ? "jsyos_pe_patched.wim" : OutputPatchedWimName.Trim());
    }

    private async Task PreviewPePatchAsync()
    {
        if (_patcherService is null) return;
        var req = BuildPatchRequest();
        var plan = await _patcherService.PreviewPatchAsync(req);
        _ctx.Dialogs.ShowPlanPreview(plan with { DryRun = _ctx.DryRunMode });
    }

    public async Task CopyAndInjectPeAsync()
    {
        if (_patcherService is null) return;
        var req = BuildPatchRequest();
        var plan = await _patcherService.PreviewPatchAsync(req);
        if (!plan.CanExecute)
        {
            _ctx.Dialogs.ShowError("无损注入参数校验失败", plan.BlockingReason ?? "请检查源 WIM / SDI 与 JsyOsPeAgent.exe 路径。");
            return;
        }

        bool dryRun = _ctx.DryRunMode;
        if (!dryRun)
        {
            bool ok = _ctx.Dialogs.Confirm(
                "确认无损复制并注入 JsyOsPeAgent.exe",
                $"将把源 PE 镜像无损复制到工作区并注入 JsyOsPeAgent.exe + winpeshl.ini：\n\n" +
                $"源 WIM: {req.SourceWimPath} (只读保护，绝不修改原文件)\n" +
                $"目标副本: {Path.Combine(req.WorkspacePeDirectory, req.OutputWimFileName)}\n" +
                $"PE Agent: {req.PeAgentExePath}\n" +
                $"嵌入任务清单: {(req.EmbeddedTaskManifest is not null ? "是" : "否")}",
                "开始复制与注入",
                isDanger: false);
            if (!ok) return;
        }

        _ctx.IsBusy = true;
        try
        {
            var progress = new Progress<OperationProgress>(p => _ctx.SetProgress(p.Stage, p.Percentage, p.Message));
            var result = await _patcherService.CopyAndInjectAsync(req, dryRun, progress);
            _ctx.ReportResult(result, "无损 PE 注入");

            if (result.Success && !dryRun)
            {
                string outWim = Path.Combine(req.WorkspacePeDirectory, req.OutputWimFileName);
                string outSdi = Path.Combine(req.WorkspacePeDirectory, Path.GetFileName(req.SourceSdiPath));
                if (File.Exists(outWim)) WimPath = outWim;
                if (File.Exists(outSdi)) SdiPath = outSdi;
                await DiscoverAssetsAsync();
            }
        }
        finally
        {
            _ctx.IsBusy = false;
        }
    }

    private void BrowseWim()
    {
        string? file = _ctx.Dialogs.PickOpenFile(
            "选择 WinPE WIM 镜像",
            "Windows 映像 (*.wim)|*.wim|所有文件 (*.*)|*.*",
            Path.GetDirectoryName(WimPath));
        if (!string.IsNullOrWhiteSpace(file))
        {
            WimPath = file;
        }
    }

    private void BrowseSdi()
    {
        string? file = _ctx.Dialogs.PickOpenFile(
            "选择 boot.sdi / WEPE.SDI",
            "SDI 描述文件 (*.sdi)|*.sdi|所有文件 (*.*)|*.*",
            Path.GetDirectoryName(SdiPath));
        if (!string.IsNullOrWhiteSpace(file))
        {
            SdiPath = file;
        }
    }

    private void BrowseStore()
    {
        string? file = _ctx.Dialogs.PickOpenFile(
            "选择测试/外部 BCD 存储 (留空则使用当前系统引导存储)",
            "BCD 存储文件 (*.*)|*.*",
            AppPaths.DefaultWorkspaceDir);
        if (!string.IsNullOrWhiteSpace(file))
        {
            CustomStorePath = file;
        }
    }

    private void BrowsePeAgent()
    {
        string? file = _ctx.Dialogs.PickOpenFile(
            "选择 JsyOsPeAgent.exe",
            "可执行文件 (*.exe)|*.exe|所有文件 (*.*)|*.*",
            Path.GetDirectoryName(PeAgentExePath));
        if (!string.IsNullOrWhiteSpace(file))
        {
            PeAgentExePath = file;
        }
    }

    private void BrowseTaskSourceImage()
    {
        string? file = _ctx.Dialogs.PickOpenFile(
            "选择目标系统安装映像 (WIM / ESD)",
            "Windows 映像 (*.wim;*.esd)|*.wim;*.esd|所有文件 (*.*)|*.*",
            _ctx.Settings.DownloadDirectory);
        if (!string.IsNullOrWhiteSpace(file))
        {
            TaskSourceImagePath = file;
        }
    }

    private WinPeProvisionRequest BuildRequest()
    {
        string effectiveLoader = UseCustomGuids && !string.IsNullOrWhiteSpace(LoaderGuid)
            ? LoaderGuid.Trim()
            : _sessionLoaderGuid;
        string effectiveSdi = UseCustomGuids && !string.IsNullOrWhiteSpace(SdiGuid)
            ? SdiGuid.Trim()
            : _sessionSdiGuid;

        return new WinPeProvisionRequest(
            WimPath.Trim(),
            SdiPath.Trim(),
            string.IsNullOrWhiteSpace(MenuLabel) ? "JSYOS WinPE 维护系统" : MenuLabel.Trim(),
            TimeoutSeconds,
            BootMode,
            effectiveLoader,
            effectiveSdi,
            string.IsNullOrWhiteSpace(CustomStorePath) ? null : CustomStorePath.Trim());
    }

    private async Task PreviewPlanAsync()
    {
        var req = BuildRequest();
        var plan = await _winPeService.PreviewProvisionAsync(req);
        _ctx.Dialogs.ShowPlanPreview(plan with { DryRun = _ctx.DryRunMode });
    }

    private async Task ProvisionAsync()
    {
        var req = BuildRequest();
        var plan = await _winPeService.PreviewProvisionAsync(req);
        if (!plan.CanExecute)
        {
            _ctx.Dialogs.ShowError("参数校验未通过", plan.BlockingReason ?? "请检查 WIM / SDI 路径是否有效。");
            return;
        }

        bool dryRun = _ctx.DryRunMode;
        if (!dryRun)
        {
            string storeDesc = string.IsNullOrWhiteSpace(req.StorePath) ? "当前活动系统 BCD 存储" : req.StorePath;
            bool ok = _ctx.Dialogs.Confirm(
                "确认写入 WinPE 引导项",
                $"即将在 [{storeDesc}] 中写入 WinPE 启动菜单：\n\n" +
                $"菜单名称: {req.MenuLabel}\n" +
                $"启动模式: {req.BootMode} (超时 {req.TimeoutSeconds} 秒)\n" +
                $"PE WIM: {req.WimPath}\n" +
                $"Boot SDI: {req.SdiPath}\n\n" +
                "写入前将自动备份原 BCD 到 logs 目录。",
                "确认写入",
                isDanger: false);
            if (!ok) return;
        }

        _ctx.IsBusy = true;
        try
        {
            var progress = new Progress<OperationProgress>(p => _ctx.SetProgress(p.Stage, p.Percentage, p.Message));
            var result = await _winPeService.ProvisionAsync(req, dryRun, progress);
            _ctx.ReportResult(result, "写入 WinPE 引导项");
            if (result.Success && !dryRun)
            {
                _sessionLoaderGuid = $"{{{Guid.NewGuid()}}}";
                _sessionSdiGuid = $"{{{Guid.NewGuid()}}}";
                await RefreshBcdAsync();
            }
        }
        finally
        {
            _ctx.IsBusy = false;
        }
    }

    private async Task RefreshBcdAsync()
    {
        _ctx.IsBusy = true;
        try
        {
            string? store = string.IsNullOrWhiteSpace(CustomStorePath) ? null : CustomStorePath.Trim();
            var snapshot = await _bcdService.EnumerateAsync(store);
            if (store is null)
            {
                _ctx.UpdateBcdSnapshot(snapshot);
            }
            else
            {
                AppContextService.RunOnUi(() =>
                {
                    BcdEntries.Clear();
                    foreach (var entry in snapshot.Entries)
                    {
                        BcdEntries.Add(entry);
                    }
                });
            }
            _ctx.RefreshLogs();
        }
        finally
        {
            _ctx.IsBusy = false;
        }
    }

    private void SyncBcdEntries()
    {
        if (!string.IsNullOrWhiteSpace(CustomStorePath)) return;
        var snap = _ctx.BcdSnapshot;
        AppContextService.RunOnUi(() =>
        {
            BcdEntries.Clear();
            if (snap is null) return;
            foreach (var entry in snap.Entries)
            {
                BcdEntries.Add(entry);
            }
        });
    }

    private async Task RemoveEntryAsync()
    {
        var entry = SelectedBcdEntry;
        if (entry is null) return;

        if (string.Equals(entry.Identifier, "{current}", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(entry.Identifier, "{bootmgr}", StringComparison.OrdinalIgnoreCase))
        {
            _ctx.Dialogs.ShowError("操作禁止", $"受保护引导项 {entry.Identifier} 不允许移除。");
            return;
        }

        bool dryRun = _ctx.DryRunMode;
        if (!dryRun)
        {
            bool ok = _ctx.Dialogs.Confirm(
                "确认移除 / 回滚 BCD 引导项",
                $"确定移除引导项 {entry.Identifier} ({entry.Description}) 吗？\n系统将同步清理关联的 device_options SDI 项并自动备份原 BCD。",
                "确认移除",
                isDanger: true);
            if (!ok) return;
        }

        _ctx.IsBusy = true;
        try
        {
            string? store = string.IsNullOrWhiteSpace(CustomStorePath) ? null : CustomStorePath.Trim();
            string? sdiGuid = ExtractGuidToken(entry.SdiDevice);
            var result = await _winPeService.RemoveAsync(entry.Identifier, sdiGuid, store, dryRun);
            _ctx.ReportResult(result, "移除 WinPE 引导项");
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

    private static string ResolveDefaultPeAgentPath()
    {
        string[] candidates =
        {
            Path.Combine(AppContext.BaseDirectory, "JsyOsPeAgent.exe"),
            Path.Combine(AppPaths.RootDir, "app", "JsyOsPeAgent.exe"),
            Path.Combine(AppPaths.RootDir, "app", "portable", "JsyOsPeAgent.exe")
        };

        return candidates.FirstOrDefault(File.Exists) ?? candidates[1];
    }

    private static string? ExtractGuidToken(string? sdiDevice)
    {
        if (string.IsNullOrWhiteSpace(sdiDevice)) return null;
        int s = sdiDevice.IndexOf('{');
        int e = sdiDevice.IndexOf('}');
        return s >= 0 && e > s ? sdiDevice.Substring(s, e - s + 1) : null;
    }

    private void CopySelectedBcdGuid()
    {
        if (SelectedBcdEntry is null) return;
        try
        {
            Clipboard.SetText(SelectedBcdEntry.Identifier);
            _ctx.SetProgress("WinPE BCD", 100, $"已复制 GUID: {SelectedBcdEntry.Identifier}");
        }
        catch
        {
            // Ignore clipboard contention
        }
    }

    private OneClickWinPeRequest BuildOneClickRequest()
    {
        string workDir = string.IsNullOrWhiteSpace(_ctx.Settings.WorkingDirectory)
            ? AppPaths.DefaultWorkspaceDir
            : _ctx.Settings.WorkingDirectory;
        string agentPath = string.IsNullOrWhiteSpace(PeAgentExePath)
            ? ResolveDefaultPeAgentPath()
            : PeAgentExePath.Trim();
        string label = string.IsNullOrWhiteSpace(MenuLabel) ? "JSYOS WinPE 维护系统" : MenuLabel.Trim();

        return new OneClickWinPeRequest(
            WorkspaceDirectory: workDir,
            PeAgentExePath: agentPath,
            MenuLabel: label,
            TimeoutSeconds: TimeoutSeconds,
            ForceRebuildPatchedPe: ForceRebuildPatchedPe,
            RebootImmediately: OneClickRebootImmediately,
            EmbeddedTaskManifest: null);
    }

    public async Task PreviewOneClickEnterWinPeAsync()
    {
        if (_oneClickWinPeService is null) return;
        var req = BuildOneClickRequest();
        var plan = await _oneClickWinPeService.PreviewEnterWinPeAsync(req);
        _ctx.Dialogs.ShowPlanPreview(plan with { DryRun = _ctx.DryRunMode });
    }

    public async Task OneClickEnterWinPeAsync()
    {
        if (_oneClickWinPeService is null) return;
        var req = BuildOneClickRequest();
        var plan = await _oneClickWinPeService.PreviewEnterWinPeAsync(req);
        if (!plan.CanExecute)
        {
            _ctx.Dialogs.ShowError("一键进入 PE 校验失败", plan.BlockingReason ?? "请检查工作区与 JsyOsPeAgent.exe 路径。");
            return;
        }

        bool dryRun = _ctx.DryRunMode;
        if (!dryRun)
        {
            string rebootNote = req.RebootImmediately
                ? "写入完成后将立即重启电脑，并一次性直接进入 JSYOS 定制 WinPE！"
                : "写入完成后将保持当前桌面，下次手动重启时自动进入 JSYOS 定制 WinPE。";
            bool ok = _ctx.Dialogs.Confirm(
                "确认一键进入 WinPE",
                $"将自动检查/生成内置 JSYOS 图形安装器的定制 WinPE，并写入一次性 /bootsequence 引导：\n\n" +
                $"工作区 PE：{Path.Combine(req.WorkspaceDirectory, "pe", "jsyos_pe_patched.wim")}\n" +
                $"BCD 菜单：{req.MenuLabel}\n" +
                $"强制重建 PE：{(req.ForceRebuildPatchedPe ? "是" : "否（如已最新则复用）")}\n\n" +
                rebootNote,
                req.RebootImmediately ? "准备并立即重启进入 PE" : "仅准备 WinPE 引导",
                isDanger: req.RebootImmediately);
            if (!ok) return;
        }

        _ctx.IsBusy = true;
        OneClickPeStatusText = "正在执行一键进入 WinPE 准备...";
        try
        {
            var progress = new Progress<OperationProgress>(p => _ctx.SetProgress(p.Stage, p.Percentage, p.Message));
            var result = await _oneClickWinPeService.EnterWinPeAsync(req, dryRun, progress);
            OneClickPeStatusText = result.Summary;
            _ctx.ReportResult(result, "一键进入 WinPE");
            if (result.Success && !dryRun)
            {
                await RefreshBcdAsync();
                await DiscoverAssetsAsync();
            }
        }
        finally
        {
            _ctx.IsBusy = false;
        }
    }

    private void OnError(Exception ex)
    {
        _ctx.Log.Error("WinPE", "Operation failed.", ex);
        _ctx.RefreshLogs();
        _ctx.Dialogs.ShowError("WinPE 操作失败", ex.Message);
    }
}
