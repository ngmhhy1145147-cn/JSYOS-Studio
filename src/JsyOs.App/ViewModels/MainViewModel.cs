using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Input;
using JsyOs.App.Services;
using JsyOs.Core.Models;

namespace JsyOs.App.ViewModels;

public enum NavPage
{
    Dashboard,
    WinPe,
    OsReinstall,
    UsbCreator,
    SystemBackup,
    UserDataBackup,
    Settings
}

public sealed class MainViewModel : ObservableObject
{
    private NavPage _activePage = NavPage.Dashboard;
    private AppMode _activeMode;
    private object? _currentPageViewModel;
    private bool _isLogDrawerOpen;
    private string _firmwarePillText = "Firmware: 检测中...";
    private string _securityPillText = "TPM / SecureBoot: 检测中...";
    private bool _isInitialized;
    private readonly SemaphoreSlim _settingsSaveLock = new(1, 1);

    public MainViewModel(
        AppContextService ctx,
        DashboardViewModel dashboard,
        WinPeViewModel winPe,
        OsReinstallViewModel osReinstall,
        UsbCreatorViewModel usbCreator,
        SystemBackupViewModel systemBackup,
        UserDataBackupViewModel userDataBackup,
        SettingsViewModel settings,
        AutoModeViewModel? autoMode = null)
    {
        Ctx = ctx;
        Dashboard = dashboard;
        WinPe = winPe;
        OsReinstall = osReinstall;
        UsbCreator = usbCreator;
        SystemBackup = systemBackup;
        UserDataBackup = userDataBackup;
        Settings = settings;
        AutoMode = autoMode;

        _activeMode = ctx.Settings.PreferredMode;
        _currentPageViewModel = _activeMode == AppMode.Auto
            ? (object?)AutoMode ?? Dashboard
            : Dashboard;

        if (AutoMode is not null)
        {
            AutoMode.SwitchToFullModeRequested += () => QueueModeSwitch(AppMode.Full);
            AutoMode.SwitchToFullPageRequested += page =>
            {
                if (ActiveMode != AppMode.Full)
                {
                    QueueModeSwitch(AppMode.Full);
                }
                ActivePage = page;
            };
        }

        NavigateCommand = new RelayCommand(p =>
        {
            NavPage? target = p switch
            {
                NavPage page => page,
                string s when Enum.TryParse<NavPage>(s, out var parsed) => parsed,
                _ => null
            };
            if (target is null) return;

            if (ActiveMode != AppMode.Full)
            {
                QueueModeSwitch(AppMode.Full);
            }

            ActivePage = target.Value;
        });

        SwitchModeCommand = new AsyncRelayCommand(async p =>
        {
            AppMode? targetMode = p switch
            {
                AppMode m => m,
                string s when Enum.TryParse<AppMode>(s, true, out var parsed) => parsed,
                _ => null
            };
            if (targetMode is not null)
            {
                await SwitchModeAsync(targetMode.Value);
            }
        });

        ToggleAutoModeCommand = new AsyncRelayCommand(() =>
            SwitchModeAsync(IsAutoMode ? AppMode.Full : AppMode.Auto));

        SelectThemeCommand = new AsyncRelayCommand(async p =>
        {
            UiTheme? targetTheme = p switch
            {
                UiTheme t => t,
                string s when Enum.TryParse<UiTheme>(s, true, out var parsed) => parsed,
                _ => null
            };
            if (targetTheme is not null)
            {
                await SelectThemeAsync(targetTheme.Value);
            }
        });

        CycleThemeCommand = new AsyncRelayCommand(CycleThemeAsync);
        ToggleThemeCommand = new AsyncRelayCommand(CycleThemeAsync);

        QuickRefreshCommand = new AsyncRelayCommand(RefreshGlobalStateAsync, () => !Ctx.IsBusy);
        ToggleLogDrawerCommand = new RelayCommand(() => IsLogDrawerOpen = !IsLogDrawerOpen);
        RefreshLogsCommand = new RelayCommand(() => Ctx.RefreshLogs());
        OpenLogsFolderCommand = new RelayCommand(OpenLogsFolder);
        ClearLogViewCommand = new RelayCommand(() => Ctx.LogLines.Clear());
        CopyLatestLogsCommand = new RelayCommand(CopyLatestLogs);
        ToggleDryRunCommand = new AsyncRelayCommand(ToggleDryRunAsync);

        OpenWinPeAdvancedCommand = new RelayCommand(() => Ctx.Dialogs.ShowWinPeAdvanced(WinPe));
        OpenDownloadAdvancedCommand = new RelayCommand(() => Ctx.Dialogs.ShowDownloadAdvanced(OsReinstall));
        OpenDeployAdvancedCommand = new RelayCommand(() => Ctx.Dialogs.ShowDeployAdvanced(OsReinstall));
        OpenQemuPreviewCommand = new RelayCommand(() => Ctx.Dialogs.ShowQemuPreview(UsbCreator));
        OpenExternalToolsSettingsCommand = new RelayCommand(() =>
        {
            if (ActiveMode != AppMode.Full)
            {
                QueueModeSwitch(AppMode.Full);
            }
            ActivePage = NavPage.Settings;
            Settings.SelectedTabIndex = 3;
            if (Settings.DetectAllToolsCommand.CanExecute(null))
            {
                Settings.DetectAllToolsCommand.Execute(null);
            }
        });

        ShowWorkflowGuideCommand = new RelayCommand(ShowWorkflowGuide);
        ShowAboutCommand = new RelayCommand(ShowAbout);
        ExitCommand = new RelayCommand(() => Application.Current?.Shutdown());

        Settings.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName is nameof(SettingsViewModel.UiTheme) or nameof(SettingsViewModel.UseMicaBackdrop))
            {
                OnPropertyChanged(nameof(CurrentTheme));
                OnPropertyChanged(nameof(CurrentThemeName));
            }
        };

        Ctx.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(AppContextService.SystemOverview))
            {
                UpdateHeaderPills();
            }
        };

        Ctx.SettingsApplied += () =>
        {
            OnPropertyChanged(nameof(CurrentTheme));
            OnPropertyChanged(nameof(CurrentThemeName));
            OnPropertyChanged(nameof(WorkspaceAnchorTooltip));
            if (Ctx.Settings.PreferredMode != ActiveMode)
            {
                ActiveMode = Ctx.Settings.PreferredMode;
            }
        };
    }

    public AppContextService Ctx { get; }
    public DashboardViewModel Dashboard { get; }
    public WinPeViewModel WinPe { get; }
    public OsReinstallViewModel OsReinstall { get; }
    public UsbCreatorViewModel UsbCreator { get; }
    public SystemBackupViewModel SystemBackup { get; }
    public UserDataBackupViewModel UserDataBackup { get; }
    public SettingsViewModel Settings { get; }
    public AutoModeViewModel? AutoMode { get; }

    public NavPage ActivePage
    {
        get => _activePage;
        set
        {
            NavPage previous = _activePage;
            if (SetProperty(ref _activePage, value))
            {
                if (previous == NavPage.Settings && value != NavPage.Settings)
                {
                    RevertUnsavedThemePreviewIfNeeded();
                }

                if (ActiveMode == AppMode.Full)
                {
                    CurrentPageViewModel = GetPageViewModel(value);
                }
            }
        }
    }

    public AppMode ActiveMode
    {
        get => _activeMode;
        set
        {
            if (SetProperty(ref _activeMode, value))
            {
                if (value == AppMode.Auto && _activePage == NavPage.Settings)
                {
                    RevertUnsavedThemePreviewIfNeeded();
                }

                OnPropertyChanged(nameof(IsAutoMode));
                OnPropertyChanged(nameof(IsFullMode));
                OnPropertyChanged(nameof(ActiveModeBadgeText));
                CurrentPageViewModel = value == AppMode.Auto
                    ? (object?)AutoMode ?? GetPageViewModel(ActivePage)
                    : GetPageViewModel(ActivePage);
                Ctx.NotifyModeChanged();

                if (value == AppMode.Auto && AutoMode is not null && !AutoMode.HasScannedOnce && !Ctx.IsBusy)
                {
                    _ = ScanAutoModeSafeAsync();
                }
            }
        }
    }

    public bool IsAutoMode
    {
        get => ActiveMode == AppMode.Auto;
        set
        {
            if (value) QueueModeSwitch(AppMode.Auto);
            else if (ActiveMode == AppMode.Auto) QueueModeSwitch(AppMode.Full);
        }
    }

    public bool IsFullMode
    {
        get => ActiveMode == AppMode.Full;
        set
        {
            if (value) QueueModeSwitch(AppMode.Full);
        }
    }

    public object? CurrentPageViewModel
    {
        get => _currentPageViewModel;
        private set => SetProperty(ref _currentPageViewModel, value);
    }

    public bool IsLogDrawerOpen
    {
        get => _isLogDrawerOpen;
        set => SetProperty(ref _isLogDrawerOpen, value);
    }

    public string FirmwarePillText
    {
        get => _firmwarePillText;
        private set => SetProperty(ref _firmwarePillText, value);
    }

    public string SecurityPillText
    {
        get => _securityPillText;
        private set => SetProperty(ref _securityPillText, value);
    }

    public string AdminBadgeText => Ctx.IsAdmin ? "管理员权限" : "非管理员 (受限)";
    public string ActiveModeBadgeText => IsAutoMode ? "简易自动模式" : "完整专业模式";
    public UiTheme CurrentTheme => Settings.UiTheme;
    public string CurrentThemeName => ThemeManager.GetDisplayName(CurrentTheme);

    public string WorkspaceAnchorTooltip =>
        $"工作区目录 (Off-C): {Ctx.WorkspacePath}\n日志目录: {AppPaths.LogsDir}\n当前日志: {Ctx.Log.CurrentLogPath}";

    public ICommand NavigateCommand { get; }
    public ICommand SwitchModeCommand { get; }
    public ICommand ToggleAutoModeCommand { get; }
    public ICommand SelectThemeCommand { get; }
    public ICommand CycleThemeCommand { get; }
    public ICommand ToggleThemeCommand { get; }
    public ICommand QuickRefreshCommand { get; }
    public ICommand ToggleLogDrawerCommand { get; }
    public ICommand RefreshLogsCommand { get; }
    public ICommand OpenLogsFolderCommand { get; }
    public ICommand ClearLogViewCommand { get; }
    public ICommand CopyLatestLogsCommand { get; }
    public ICommand ToggleDryRunCommand { get; }
    public ICommand OpenWinPeAdvancedCommand { get; }
    public ICommand OpenDownloadAdvancedCommand { get; }
    public ICommand OpenDeployAdvancedCommand { get; }
    public ICommand OpenQemuPreviewCommand { get; }
    public ICommand OpenExternalToolsSettingsCommand { get; }
    public ICommand ShowWorkflowGuideCommand { get; }
    public ICommand ShowAboutCommand { get; }
    public ICommand ExitCommand { get; }

    public bool IsSelectedTheme(UiTheme theme) => CurrentTheme == theme;

    public async Task InitializeAsync()
    {
        if (_isInitialized) return;
        _isInitialized = true;

        try
        {
            await Dashboard.RefreshAllAsync();
            await WinPe.InitializeAsync();
            await OsReinstall.InitializeAsync();
            await UsbCreator.InitializeAsync();
            SystemBackup.Initialize();
            if (IsAutoMode && AutoMode is not null)
            {
                await AutoMode.ScanAsync();
            }
            Ctx.RefreshLogs();
        }
        catch (Exception ex)
        {
            Ctx.Log.Error("MainViewModel", "Initial load error.", ex);
            Ctx.RefreshLogs();
        }
    }

    public async Task SwitchModeAsync(AppMode mode)
    {
        bool changed = ActiveMode != mode || Ctx.Settings.PreferredMode != mode;
        ActiveMode = mode;
        Ctx.Settings.PreferredMode = mode;
        Settings.PreferredMode = mode;
        if (changed)
        {
            await PersistSettingsSafeAsync("Mode");
            Ctx.Log.Info("Mode", $"Switched UI mode to {mode}.");
            Ctx.RefreshLogs();
        }
    }

    public async Task SelectThemeAsync(UiTheme theme)
    {
        Ctx.Settings.UiTheme = theme;
        Settings.UiTheme = theme;
        await PersistSettingsSafeAsync("Theme");
        Ctx.NotifySettingsApplied();
        OnPropertyChanged(nameof(CurrentTheme));
        OnPropertyChanged(nameof(CurrentThemeName));
        Ctx.Log.Info("Theme", $"Applied UI style: {theme}.");
        Ctx.RefreshLogs();
    }

    private Task CycleThemeAsync()
    {
        var themes = ThemeManager.AvailableThemes;
        int idx = -1;
        for (int i = 0; i < themes.Count; i++)
        {
            if (themes[i].Theme == CurrentTheme)
            {
                idx = i;
                break;
            }
        }
        UiTheme nextTheme = themes[(idx + 1) % themes.Count].Theme;
        return SelectThemeAsync(nextTheme);
    }

    private async void QueueModeSwitch(AppMode mode)
    {
        try
        {
            await SwitchModeAsync(mode);
        }
        catch (Exception ex)
        {
            Ctx.Log.Error("Mode", $"Failed to switch mode to {mode}.", ex);
            Ctx.RefreshLogs();
        }
    }

    private async Task ScanAutoModeSafeAsync()
    {
        if (AutoMode is null) return;
        try
        {
            await AutoMode.ScanAsync();
        }
        catch (Exception ex)
        {
            Ctx.Log.Error("AutoMode", "Auto mode initial scan failed.", ex);
            Ctx.RefreshLogs();
        }
    }

    private async Task PersistSettingsSafeAsync(string category)
    {
        await _settingsSaveLock.WaitAsync();
        try
        {
            await Ctx.SettingsService.SaveAsync(Ctx.Settings);
        }
        catch (Exception ex)
        {
            Ctx.Log.Error(category, "Failed to persist settings.", ex);
            Ctx.RefreshLogs();
        }
        finally
        {
            _settingsSaveLock.Release();
        }
    }

    private void RevertUnsavedThemePreviewIfNeeded()
    {
        if (Settings.UiTheme != Ctx.Settings.UiTheme || Settings.UseMicaBackdrop != Ctx.Settings.UseMicaBackdrop)
        {
            Settings.UseMicaBackdrop = Ctx.Settings.UseMicaBackdrop;
            Settings.UiTheme = Ctx.Settings.UiTheme;
            ThemeManager.ApplyTheme(Ctx.Settings.UiTheme, Ctx.Settings.UseMicaBackdrop);
            OnPropertyChanged(nameof(CurrentTheme));
            OnPropertyChanged(nameof(CurrentThemeName));
        }
    }

    private object GetPageViewModel(NavPage page) => page switch
    {
        NavPage.Dashboard => Dashboard,
        NavPage.WinPe => WinPe,
        NavPage.OsReinstall => OsReinstall,
        NavPage.UsbCreator => UsbCreator,
        NavPage.SystemBackup => SystemBackup,
        NavPage.UserDataBackup => UserDataBackup,
        NavPage.Settings => Settings,
        _ => Dashboard
    };

    private async Task RefreshGlobalStateAsync()
    {
        await Dashboard.RefreshAllAsync();
        await WinPe.DiscoverAssetsAsync();
        if (IsAutoMode && AutoMode is not null)
        {
            await AutoMode.ScanAsync();
        }
    }

    private void UpdateHeaderPills()
    {
        var ov = Ctx.SystemOverview;
        if (ov is null) return;

        string fw = ov.FirmwareMode == FirmwareMode.Uefi ? "UEFI" : ov.FirmwareMode == FirmwareMode.LegacyBios ? "Legacy BIOS" : "Unknown";
        string sb = ov.SecureBootEnabled == true ? "SecureBoot 开" : ov.SecureBootEnabled == false ? "SecureBoot 关" : "SecureBoot 未知";
        string ca2023 = ov.EfiCa2023InDb ? "CA2023 ✓" : "CA2023 ✗";
        FirmwarePillText = $"{fw} · {sb} · {ca2023}";

        string tpm = ov.TpmReady ? $"TPM 2.0 就绪 ({ov.TpmVersion})" : ov.TpmPresent ? "TPM 存在但未就绪" : "无 TPM";
        SecurityPillText = tpm;
    }

    private async Task ToggleDryRunAsync()
    {
        bool next = !Ctx.Settings.DryRunMode;
        Ctx.Settings.DryRunMode = next;
        Settings.DryRunMode = next;
        await PersistSettingsSafeAsync("Mode");
        Ctx.NotifySettingsApplied();
        Ctx.Log.Info("Mode", $"Dry-Run mode switched to {(next ? "ON" : "OFF")}.");
        Ctx.RefreshLogs();
    }

    private void OpenLogsFolder()
    {
        Directory.CreateDirectory(AppPaths.LogsDir);
        Process.Start(new ProcessStartInfo("explorer.exe", AppPaths.LogsDir) { UseShellExecute = true });
    }

    private void CopyLatestLogs()
    {
        if (Ctx.LogLines.Count == 0)
        {
            Ctx.StatusMessage = "当前日志视图为空，无可复制内容";
            return;
        }

        try
        {
            Clipboard.SetText(string.Join(Environment.NewLine, Ctx.LogLines));
            Ctx.StatusMessage = $"已复制最近 {Ctx.LogLines.Count} 行日志到剪贴板";
        }
        catch (Exception ex)
        {
            Ctx.Log.Warn("LogCopy", $"Clipboard copy failed: {ex.Message}");
        }
    }

    private void ShowWorkflowGuide()
    {
        const string guide = """
            JSYOS Studio — 安全操作流程与使用说明

            1. 模式选择（菜单栏“模式”或顶部状态栏模式胶囊）
               • 简易自动模式 (Auto Mode)：3 步引导式向导，自动探测可用镜像、WinPE 资产、目标 NTFS 分区与合规 USB 设备，预填保守安全默认参数，并在任何真实写入前执行复选框 + 二次弹窗双重确认。
               • 完整专业模式 (Full Mode)：完整功能工作台，支持系统概览与固件预检、BCD 管理、多源镜像解析、无人值守应答定制、VHDX 原生启动、U 盘启动盘与 QEMU 虚拟启动预览。

            2. 风格切换（菜单栏“风格”或右上角风格按钮）
               • 支持 Windows 浅色 (Light)、Windows 深色 (Dark)、经典紧凑 (Compact Classic)、高对比度石墨 (High-Contrast Graphite) 四种经典桌面风格实时切换。

            3. 核心安全边界
               • 模拟演练 (Dry-Run)：开启后所有写盘/BCD 操作仅演练预览与记录命令，不修改真实系统或磁盘。
               • Auto Mode 固定磁盘保护：Auto Mode 严禁格式化固定磁盘分区；系统盘重装默认使用 WinPE 离线准备流程。
               • USB 严格过滤：制作启动 U 盘时强制排除系统盘、引导盘与非移动固定磁盘。
               • 工作区隔离：所有临时文件、缓存、日志与备份均锚定于工作区目录，隔离系统盘 C:。
            """;

        Ctx.Dialogs.ShowTextPreview("使用流程与安全说明", "JSYOS Studio 操作安全准则与标准维护流程", guide);
    }

    private void ShowAbout()
    {
        string about =
            "JSYOS Studio — Windows 11 系统维护与部署套件\n\n" +
            "运行架构：.NET 8 WPF (win-x64) + 原生 Win64 C++20 JsyOsPeAgent\n" +
            $"当前模式：{ActiveModeBadgeText}\n" +
            $"当前风格：{CurrentThemeName}\n" +
            $"工作区路径：{Ctx.WorkspacePath}\n" +
            $"日志目录：{AppPaths.LogsDir}\n\n" +
            "特性：双模式界面 (Auto / Full)、四套经典桌面风格、BCD 自动备份与回滚、UEFI CA 2023 预检、Dry-Run 模拟演练与双层确认保护。";

        Ctx.Dialogs.ShowInfo("关于 JSYOS Studio", about);
    }
}
