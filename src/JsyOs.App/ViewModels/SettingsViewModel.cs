using System.Collections.ObjectModel;
using System.IO;
using System.Windows.Input;
using JsyOs.App.Services;
using JsyOs.Core.Abstractions;
using JsyOs.Core.Models;

namespace JsyOs.App.ViewModels;

public sealed class SettingsViewModel : ObservableObject
{
    private readonly AppContextService _ctx;
    private readonly IExternalToolManager? _toolManager;

    private string _workingDirectory = string.Empty;
    private string _downloadDirectory = string.Empty;
    private string _systemBackupDirectory = string.Empty;
    private string _userBackupDirectory = string.Empty;
    private string _customPeWimPath = string.Empty;
    private string _customBootSdiPath = string.Empty;
    private string _bcdMenuLabel = string.Empty;
    private int _bcdTimeoutSeconds;
    private BcdBootMode _bcdBootMode;
    private bool _useCustomBcdGuids;
    private string _customLoaderGuid = string.Empty;
    private string _customSdiGuid = string.Empty;
    private bool _exportDriversBeforeReinstall;
    private bool _injectUnattendXml;
    private bool _injectWin7NvmeUsb3;
    private bool _autoUnlockBitLocker;
    private int _downloadThreads;
    private int _speedWatchdogMinKbps;
    private int _watchdogTimeoutSeconds;
    private string _catalogUrl = string.Empty;
    private BackupCompression _backupCompression;
    private bool _overwriteExistingOnBackupRestore;
    private string? _selectedExtraBackupPath;
    private UiTheme _uiTheme;
    private AppMode _preferredMode;
    private bool _useMicaBackdrop;
    private bool _dryRunMode;
    private int _selectedTabIndex;

    private DownloadEngineKind _preferredDownloadEngine = DownloadEngineKind.BuiltInSwarm;
    private string _aria2Path = string.Empty;
    private string _wimlibPath = string.Empty;
    private string _qemuPath = string.Empty;
    private string _ovmfCodePath = string.Empty;
    private string _lastVhdxPath = string.Empty;
    private ExternalToolStatus? _selectedExternalTool;
    private string _toolStatusSummary = "点击“检测全部工具”扫描 aria2c / wimlib-imagex / qemu-system-x86_64";

    private bool _defaultBypassWin11 = true;
    private bool _defaultForceLocalAdmin = true;
    private string _defaultAdminUsername = "Admin";
    private string _defaultComputerName = "WIN11-PC";
    private string _defaultLocale = "zh-CN";
    private bool _defaultDisableTelemetry = true;
    private bool _defaultRemoveBloatware;

    public SettingsViewModel(AppContextService ctx, IExternalToolManager? toolManager = null)
    {
        _ctx = ctx;
        _toolManager = toolManager;

        BrowseWorkingDirCommand = new RelayCommand(() => { var p = _ctx.Dialogs.PickFolder("选择工作目录", WorkingDirectory); if (p is not null) WorkingDirectory = p; });
        BrowseDownloadDirCommand = new RelayCommand(() => { var p = _ctx.Dialogs.PickFolder("选择下载目录", DownloadDirectory); if (p is not null) DownloadDirectory = p; });
        BrowseSysBackupDirCommand = new RelayCommand(() => { var p = _ctx.Dialogs.PickFolder("选择系统备份目录", SystemBackupDirectory); if (p is not null) SystemBackupDirectory = p; });
        BrowseUserBackupDirCommand = new RelayCommand(() => { var p = _ctx.Dialogs.PickFolder("选择个人备份目录", UserBackupDirectory); if (p is not null) UserBackupDirectory = p; });
        BrowsePeWimCommand = new RelayCommand(() => { var p = _ctx.Dialogs.PickOpenFile("选择默认 WinPE WIM", "WIM 映像 (*.wim)|*.wim|所有文件 (*.*)|*.*"); if (p is not null) CustomPeWimPath = p; });
        BrowseBootSdiCommand = new RelayCommand(() => { var p = _ctx.Dialogs.PickOpenFile("选择默认 Boot SDI", "SDI 文件 (*.sdi)|*.sdi|所有文件 (*.*)|*.*"); if (p is not null) CustomBootSdiPath = p; });

        BrowseAria2Command = new RelayCommand(() => { var p = _ctx.Dialogs.PickOpenFile("选择 aria2c.exe", "aria2c.exe|aria2c.exe|可执行文件 (*.exe)|*.exe"); if (p is not null) Aria2Path = p; });
        BrowseWimlibCommand = new RelayCommand(() => { var p = _ctx.Dialogs.PickOpenFile("选择 wimlib-imagex.exe", "wimlib-imagex.exe|wimlib-imagex.exe|可执行文件 (*.exe)|*.exe"); if (p is not null) WimlibPath = p; });
        BrowseQemuCommand = new RelayCommand(() => { var p = _ctx.Dialogs.PickOpenFile("选择 qemu-system-x86_64.exe", "qemu-system-x86_64.exe|qemu-system-x86_64.exe|可执行文件 (*.exe)|*.exe"); if (p is not null) QemuPath = p; });
        BrowseOvmfCommand = new RelayCommand(() => { var p = _ctx.Dialogs.PickOpenFile("选择 OVMF UEFI 固件 (OVMF_CODE.fd)", "UEFI 固件 (*.fd;*.bin)|*.fd;*.bin|所有文件 (*.*)|*.*"); if (p is not null) OvmfCodePath = p; });
        BrowseLastVhdxCommand = new RelayCommand(() => { var p = _ctx.Dialogs.PickSaveFile("设置默认 VHDX 路径", "VHDX (*.vhdx)|*.vhdx", ".vhdx", "Windows11.vhdx", Path.GetDirectoryName(LastVhdxPath)); if (p is not null) LastVhdxPath = p; });

        DetectAllToolsCommand = new AsyncRelayCommand(DetectAllToolsAsync, () => !_ctx.IsBusy && _toolManager is not null, OnError);
        InstallOrGuideToolCommand = new AsyncRelayCommand(
            InstallOrGuideSelectedToolAsync,
            () => !_ctx.IsBusy && _toolManager is not null && SelectedExternalTool is not null,
            OnError);

        AddExtraBackupPathCommand = new RelayCommand(AddExtraBackupPath);
        RemoveExtraBackupPathCommand = new RelayCommand(RemoveExtraBackupPath, () => !string.IsNullOrWhiteSpace(SelectedExtraBackupPath));

        SaveSettingsCommand = new AsyncRelayCommand(SaveSettingsAsync, () => !_ctx.IsBusy, OnError);
        ResetDefaultsCommand = new AsyncRelayCommand(ResetDefaultsAsync, () => !_ctx.IsBusy, OnError);

        LoadFromSettings();
    }

    public ObservableCollection<string> ExtraUserBackupPaths { get; } = new();
    public ObservableCollection<ExternalToolStatus> ExternalTools { get; } = new();
    public IReadOnlyList<BcdBootMode> BootModes { get; } = Enum.GetValues<BcdBootMode>();
    public IReadOnlyList<BackupCompression> CompressionModes { get; } = Enum.GetValues<BackupCompression>();
    public IReadOnlyList<UiTheme> Themes { get; } = Enum.GetValues<UiTheme>();
    public IReadOnlyList<ThemeDescriptor> AvailableThemes => ThemeManager.AvailableThemes;
    public IReadOnlyList<AppMode> AppModes { get; } = Enum.GetValues<AppMode>();
    public IReadOnlyList<DownloadEngineKind> DownloadEngines { get; } = Enum.GetValues<DownloadEngineKind>();

    public string SettingsFilePath => AppPaths.SettingsFilePath;
    public string CatalogFilePath => AppPaths.CatalogFilePath;
    public string LogsDirPath => AppPaths.LogsDir;

    public string WorkingDirectory { get => _workingDirectory; set => SetProperty(ref _workingDirectory, value); }
    public string DownloadDirectory { get => _downloadDirectory; set => SetProperty(ref _downloadDirectory, value); }
    public string SystemBackupDirectory { get => _systemBackupDirectory; set => SetProperty(ref _systemBackupDirectory, value); }
    public string UserBackupDirectory { get => _userBackupDirectory; set => SetProperty(ref _userBackupDirectory, value); }
    public string CustomPeWimPath { get => _customPeWimPath; set => SetProperty(ref _customPeWimPath, value); }
    public string CustomBootSdiPath { get => _customBootSdiPath; set => SetProperty(ref _customBootSdiPath, value); }
    public string BcdMenuLabel { get => _bcdMenuLabel; set => SetProperty(ref _bcdMenuLabel, value); }
    public int BcdTimeoutSeconds { get => _bcdTimeoutSeconds; set => SetProperty(ref _bcdTimeoutSeconds, Math.Clamp(value, 0, 60)); }
    public BcdBootMode BcdBootMode { get => _bcdBootMode; set => SetProperty(ref _bcdBootMode, value); }
    public bool UseCustomBcdGuids { get => _useCustomBcdGuids; set => SetProperty(ref _useCustomBcdGuids, value); }
    public string CustomLoaderGuid { get => _customLoaderGuid; set => SetProperty(ref _customLoaderGuid, value); }
    public string CustomSdiGuid { get => _customSdiGuid; set => SetProperty(ref _customSdiGuid, value); }
    public bool ExportDriversBeforeReinstall { get => _exportDriversBeforeReinstall; set => SetProperty(ref _exportDriversBeforeReinstall, value); }
    public bool InjectUnattendXml { get => _injectUnattendXml; set => SetProperty(ref _injectUnattendXml, value); }
    public bool InjectWin7NvmeUsb3 { get => _injectWin7NvmeUsb3; set => SetProperty(ref _injectWin7NvmeUsb3, value); }
    public bool AutoUnlockBitLocker { get => _autoUnlockBitLocker; set => SetProperty(ref _autoUnlockBitLocker, value); }
    public int DownloadThreads { get => _downloadThreads; set => SetProperty(ref _downloadThreads, Math.Clamp(value, 1, 16)); }
    public int SpeedWatchdogMinKbps { get => _speedWatchdogMinKbps; set => SetProperty(ref _speedWatchdogMinKbps, Math.Max(0, value)); }
    public int WatchdogTimeoutSeconds { get => _watchdogTimeoutSeconds; set => SetProperty(ref _watchdogTimeoutSeconds, Math.Clamp(value, 5, 120)); }
    public string CatalogUrl { get => _catalogUrl; set => SetProperty(ref _catalogUrl, value); }
    public BackupCompression BackupCompression { get => _backupCompression; set => SetProperty(ref _backupCompression, value); }
    public bool OverwriteExistingOnBackupRestore { get => _overwriteExistingOnBackupRestore; set => SetProperty(ref _overwriteExistingOnBackupRestore, value); }
    public string? SelectedExtraBackupPath { get => _selectedExtraBackupPath; set => SetProperty(ref _selectedExtraBackupPath, value); }

    public DownloadEngineKind PreferredDownloadEngine { get => _preferredDownloadEngine; set => SetProperty(ref _preferredDownloadEngine, value); }
    public string Aria2Path { get => _aria2Path; set => SetProperty(ref _aria2Path, value); }
    public string WimlibPath { get => _wimlibPath; set => SetProperty(ref _wimlibPath, value); }
    public string QemuPath { get => _qemuPath; set => SetProperty(ref _qemuPath, value); }
    public string OvmfCodePath { get => _ovmfCodePath; set => SetProperty(ref _ovmfCodePath, value); }
    public string LastVhdxPath { get => _lastVhdxPath; set => SetProperty(ref _lastVhdxPath, value); }

    public ExternalToolStatus? SelectedExternalTool
    {
        get => _selectedExternalTool;
        set
        {
            if (SetProperty(ref _selectedExternalTool, value))
            {
                CommandManager.InvalidateRequerySuggested();
            }
        }
    }

    public string ToolStatusSummary
    {
        get => _toolStatusSummary;
        private set => SetProperty(ref _toolStatusSummary, value);
    }

    public bool DefaultBypassWin11 { get => _defaultBypassWin11; set => SetProperty(ref _defaultBypassWin11, value); }
    public bool DefaultForceLocalAdmin { get => _defaultForceLocalAdmin; set => SetProperty(ref _defaultForceLocalAdmin, value); }
    public string DefaultAdminUsername { get => _defaultAdminUsername; set => SetProperty(ref _defaultAdminUsername, value); }
    public string DefaultComputerName { get => _defaultComputerName; set => SetProperty(ref _defaultComputerName, value); }
    public string DefaultLocale { get => _defaultLocale; set => SetProperty(ref _defaultLocale, value); }
    public bool DefaultDisableTelemetry { get => _defaultDisableTelemetry; set => SetProperty(ref _defaultDisableTelemetry, value); }
    public bool DefaultRemoveBloatware { get => _defaultRemoveBloatware; set => SetProperty(ref _defaultRemoveBloatware, value); }

    public UiTheme UiTheme
    {
        get => _uiTheme;
        set
        {
            if (SetProperty(ref _uiTheme, value))
            {
                ThemeManager.ApplyTheme(value, UseMicaBackdrop);
            }
        }
    }

    public AppMode PreferredMode
    {
        get => _preferredMode;
        set => SetProperty(ref _preferredMode, value);
    }

    public bool UseMicaBackdrop
    {
        get => _useMicaBackdrop;
        set
        {
            if (SetProperty(ref _useMicaBackdrop, value))
            {
                ThemeManager.ApplyTheme(UiTheme, value);
            }
        }
    }

    public bool DryRunMode
    {
        get => _dryRunMode;
        set => SetProperty(ref _dryRunMode, value);
    }

    public int SelectedTabIndex
    {
        get => _selectedTabIndex;
        set => SetProperty(ref _selectedTabIndex, Math.Clamp(value, 0, 3));
    }

    public ICommand BrowseWorkingDirCommand { get; }
    public ICommand BrowseDownloadDirCommand { get; }
    public ICommand BrowseSysBackupDirCommand { get; }
    public ICommand BrowseUserBackupDirCommand { get; }
    public ICommand BrowsePeWimCommand { get; }
    public ICommand BrowseBootSdiCommand { get; }
    public ICommand BrowseAria2Command { get; }
    public ICommand BrowseWimlibCommand { get; }
    public ICommand BrowseQemuCommand { get; }
    public ICommand BrowseOvmfCommand { get; }
    public ICommand BrowseLastVhdxCommand { get; }
    public ICommand DetectAllToolsCommand { get; }
    public ICommand InstallOrGuideToolCommand { get; }
    public ICommand AddExtraBackupPathCommand { get; }
    public ICommand RemoveExtraBackupPathCommand { get; }
    public ICommand SaveSettingsCommand { get; }
    public ICommand ResetDefaultsCommand { get; }

    public void LoadFromSettings()
    {
        var s = _ctx.Settings;
        WorkingDirectory = s.WorkingDirectory;
        DownloadDirectory = s.DownloadDirectory;
        SystemBackupDirectory = s.SystemBackupDirectory;
        UserBackupDirectory = s.UserBackupDirectory;
        CustomPeWimPath = s.CustomPeWimPath;
        CustomBootSdiPath = s.CustomBootSdiPath;
        BcdMenuLabel = s.BcdMenuLabel;
        BcdTimeoutSeconds = s.BcdTimeoutSeconds;
        BcdBootMode = s.BcdBootMode;
        UseCustomBcdGuids = s.UseCustomBcdGuids;
        CustomLoaderGuid = s.CustomLoaderGuid;
        CustomSdiGuid = s.CustomSdiGuid;
        ExportDriversBeforeReinstall = s.ExportDriversBeforeReinstall;
        InjectUnattendXml = s.InjectUnattendXml;
        InjectWin7NvmeUsb3 = s.InjectWin7NvmeUsb3;
        AutoUnlockBitLocker = s.AutoUnlockBitLocker;
        DownloadThreads = s.DownloadThreads;
        SpeedWatchdogMinKbps = s.SpeedWatchdogMinKbps;
        WatchdogTimeoutSeconds = s.WatchdogTimeoutSeconds;
        CatalogUrl = s.CatalogUrl;
        BackupCompression = s.BackupCompression;
        OverwriteExistingOnBackupRestore = s.OverwriteExistingOnBackupRestore;

        PreferredDownloadEngine = s.PreferredDownloadEngine;
        Aria2Path = s.Aria2Path;
        WimlibPath = s.WimlibPath;
        QemuPath = s.QemuPath;
        OvmfCodePath = s.OvmfCodePath;
        LastVhdxPath = s.LastVhdxPath;

        var u = s.DefaultUnattend ?? new UnattendOptions();
        DefaultBypassWin11 = u.BypassWin11Requirements;
        DefaultForceLocalAdmin = u.SkipMicrosoftAccountAndForceLocalAdmin;
        DefaultAdminUsername = u.AdminUsername;
        DefaultComputerName = u.ComputerName;
        DefaultLocale = u.Locale;
        DefaultDisableTelemetry = u.DisableTelemetry;
        DefaultRemoveBloatware = u.RemoveBloatware;

        ExtraUserBackupPaths.Clear();
        foreach (string p in s.ExtraUserBackupPaths)
        {
            ExtraUserBackupPaths.Add(p);
        }

        _uiTheme = s.UiTheme;
        OnPropertyChanged(nameof(UiTheme));
        _preferredMode = s.PreferredMode;
        OnPropertyChanged(nameof(PreferredMode));
        _useMicaBackdrop = s.UseMicaBackdrop;
        OnPropertyChanged(nameof(UseMicaBackdrop));
        _dryRunMode = s.DryRunMode;
        OnPropertyChanged(nameof(DryRunMode));

        ThemeManager.ApplyTheme(_uiTheme, _useMicaBackdrop);
    }

    public async Task DetectAllToolsAsync()
    {
        if (_toolManager is null) return;
        string origAria2 = _ctx.Settings.Aria2Path;
        string origWimlib = _ctx.Settings.WimlibPath;
        string origQemu = _ctx.Settings.QemuPath;
        string origOvmf = _ctx.Settings.OvmfCodePath;

        _ctx.Settings.Aria2Path = Aria2Path.Trim();
        _ctx.Settings.WimlibPath = WimlibPath.Trim();
        _ctx.Settings.QemuPath = QemuPath.Trim();
        _ctx.Settings.OvmfCodePath = OvmfCodePath.Trim();

        _ctx.IsBusy = true;
        _ctx.SetProgress("工具检测", 35, "正在探测 aria2c / wimlib-imagex / qemu-system-x86_64...");
        try
        {
            var statuses = await _toolManager.DetectAllAsync();
            AppContextService.RunOnUi(() =>
            {
                ExternalTools.Clear();
                foreach (var st in statuses) ExternalTools.Add(st);
                SelectedExternalTool = ExternalTools.FirstOrDefault();
                int availableCount = statuses.Count(s => s.IsAvailable);
                ToolStatusSummary = $"已检测到 {availableCount}/{statuses.Count} 个外部加速/预览工具";
            });
            _ctx.SetProgress("工具检测", 100, ToolStatusSummary);
            _ctx.RefreshLogs();
        }
        finally
        {
            _ctx.Settings.Aria2Path = origAria2;
            _ctx.Settings.WimlibPath = origWimlib;
            _ctx.Settings.QemuPath = origQemu;
            _ctx.Settings.OvmfCodePath = origOvmf;
            _ctx.IsBusy = false;
        }
    }

    private async Task InstallOrGuideSelectedToolAsync()
    {
        if (_toolManager is null || SelectedExternalTool is null) return;
        var tool = SelectedExternalTool.Tool;
        _ctx.IsBusy = true;
        _ctx.SetProgress("工具获取", 30, $"正在检查并按需获取 {SelectedExternalTool.ExecutableName}...");
        try
        {
            var result = await _toolManager.InstallOrGuideToolAsync(tool);
            _ctx.ReportResult(result, $"工具获取 ({SelectedExternalTool.ExecutableName})");
            await DetectAllToolsAsync();
        }
        finally
        {
            _ctx.IsBusy = false;
        }
    }

    private void AddExtraBackupPath()
    {
        string? dir = _ctx.Dialogs.PickFolder("添加默认个人数据附加备份目录");
        if (!string.IsNullOrWhiteSpace(dir))
        {
            string full = Path.GetFullPath(dir);
            if (!ExtraUserBackupPaths.Contains(full, StringComparer.OrdinalIgnoreCase))
            {
                ExtraUserBackupPaths.Add(full);
            }
        }
    }

    private void RemoveExtraBackupPath()
    {
        if (!string.IsNullOrWhiteSpace(SelectedExtraBackupPath))
        {
            ExtraUserBackupPaths.Remove(SelectedExtraBackupPath);
        }
    }

    private async Task SaveSettingsAsync()
    {
        var baseUnattend = _ctx.Settings.DefaultUnattend ?? new UnattendOptions();
        var updated = new AppSettings
        {
            WorkingDirectory = string.IsNullOrWhiteSpace(WorkingDirectory) ? AppPaths.DefaultWorkspaceDir : WorkingDirectory.Trim(),
            DownloadDirectory = string.IsNullOrWhiteSpace(DownloadDirectory) ? Path.Combine(AppPaths.DefaultWorkspaceDir, "downloads") : DownloadDirectory.Trim(),
            SystemBackupDirectory = string.IsNullOrWhiteSpace(SystemBackupDirectory) ? Path.Combine(AppPaths.DefaultWorkspaceDir, "system_backups") : SystemBackupDirectory.Trim(),
            UserBackupDirectory = string.IsNullOrWhiteSpace(UserBackupDirectory) ? Path.Combine(AppPaths.DefaultWorkspaceDir, "user_backups") : UserBackupDirectory.Trim(),
            CustomPeWimPath = CustomPeWimPath.Trim(),
            CustomBootSdiPath = CustomBootSdiPath.Trim(),
            BcdMenuLabel = string.IsNullOrWhiteSpace(BcdMenuLabel) ? "JSYOS WinPE 维护系统" : BcdMenuLabel.Trim(),
            BcdTimeoutSeconds = BcdTimeoutSeconds,
            BcdBootMode = BcdBootMode,
            UseCustomBcdGuids = UseCustomBcdGuids,
            CustomLoaderGuid = CustomLoaderGuid.Trim(),
            CustomSdiGuid = CustomSdiGuid.Trim(),
            ExportDriversBeforeReinstall = ExportDriversBeforeReinstall,
            InjectUnattendXml = InjectUnattendXml,
            InjectWin7NvmeUsb3 = InjectWin7NvmeUsb3,
            AutoUnlockBitLocker = AutoUnlockBitLocker,
            DownloadThreads = DownloadThreads,
            SpeedWatchdogMinKbps = SpeedWatchdogMinKbps,
            WatchdogTimeoutSeconds = WatchdogTimeoutSeconds,
            CatalogUrl = CatalogUrl.Trim(),
            BackupCompression = BackupCompression,
            OverwriteExistingOnBackupRestore = OverwriteExistingOnBackupRestore,
            ExtraUserBackupPaths = ExtraUserBackupPaths.ToList(),
            UiTheme = UiTheme,
            PreferredMode = PreferredMode,
            UseMicaBackdrop = UseMicaBackdrop,
            DryRunMode = DryRunMode,
            PreferredDownloadEngine = PreferredDownloadEngine,
            Aria2Path = Aria2Path.Trim(),
            WimlibPath = WimlibPath.Trim(),
            QemuPath = QemuPath.Trim(),
            OvmfCodePath = OvmfCodePath.Trim(),
            LastVhdxPath = string.IsNullOrWhiteSpace(LastVhdxPath)
                ? Path.Combine(AppPaths.DefaultWorkspaceDir, "vhdx", "Windows11.vhdx")
                : LastVhdxPath.Trim(),
            DefaultUnattend = baseUnattend with
            {
                BypassWin11Requirements = DefaultBypassWin11,
                SkipMicrosoftAccountAndForceLocalAdmin = DefaultForceLocalAdmin,
                AdminUsername = string.IsNullOrWhiteSpace(DefaultAdminUsername) ? "Admin" : DefaultAdminUsername.Trim(),
                AdminPassword = string.Empty,
                ComputerName = string.IsNullOrWhiteSpace(DefaultComputerName) ? "WIN11-PC" : DefaultComputerName.Trim(),
                Locale = string.IsNullOrWhiteSpace(DefaultLocale) ? "zh-CN" : DefaultLocale.Trim(),
                DisableTelemetry = DefaultDisableTelemetry,
                RemoveBloatware = DefaultRemoveBloatware
            }
        };

        await _ctx.SettingsService.SaveAsync(updated);
        _ctx.NotifySettingsApplied();
        _ctx.SetProgress("系统设置", 100, $"设置已保存至 {AppPaths.SettingsFilePath}");
        _ctx.RefreshLogs();
        _ctx.Dialogs.ShowInfo("设置已保存", $"配置已持久化至：\n{AppPaths.SettingsFilePath}\n\n主题与各项运行参数已立即生效。");
    }

    private Task ResetDefaultsAsync()
    {
        bool ok = _ctx.Dialogs.Confirm(
            "恢复默认设置",
            "确定要将所有路径、BCD 参数、下载参数、外部工具路径与主题设置重置为默认值吗？",
            "确认重置",
            isDanger: true);
        if (!ok) return Task.CompletedTask;

        _ctx.SettingsService.ResetToDefaults();
        LoadFromSettings();
        _ctx.NotifySettingsApplied();
        _ctx.SetProgress("系统设置", 100, "已恢复默认设置");
        _ctx.RefreshLogs();
        return Task.CompletedTask;
    }

    private void OnError(Exception ex)
    {
        _ctx.Log.Error("Settings", "Failed to save settings.", ex);
        _ctx.RefreshLogs();
        _ctx.Dialogs.ShowError("保存设置失败", ex.Message);
    }
}
