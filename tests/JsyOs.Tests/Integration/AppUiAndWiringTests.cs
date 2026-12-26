using System.IO;
using System.Runtime.CompilerServices;
using System.Windows;
using System.Windows.Threading;
using JsyOs.App.Services;
using JsyOs.App.ViewModels;
using JsyOs.App.Views;
using JsyOs.App.Views.Dialogs;
using JsyOs.App.Views.Pages;
using JsyOs.Core.Abstractions;
using JsyOs.Core.Models;
using JsyOs.Core.Services;
using JsyOs.System.Services;
using Xunit;

namespace JsyOs.Tests.Integration;

internal static class WpfTestInitializer
{
    [ModuleInitializer]
    internal static void InitResourceAssembly()
    {
        try
        {
            Application.ResourceAssembly = typeof(JsyOs.App.App).Assembly;
        }
        catch (InvalidOperationException)
        {
        }
    }
}

[Collection("SequentialHostState")]
public sealed class AppUiAndWiringTests
{
    private static class StaWpfHost
    {
        private static readonly object InitLock = new();
        private static Dispatcher? _dispatcher;

        public static Task RunAsync(Func<Task> action)
        {
            Dispatcher dispatcher = EnsureDispatcher();
            var tcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            dispatcher.BeginInvoke(async () =>
            {
                try
                {
                    await action();
                    tcs.SetResult();
                }
                catch (Exception ex)
                {
                    tcs.SetException(ex);
                }
            });
            return tcs.Task;
        }

        private static Dispatcher EnsureDispatcher()
        {
            lock (InitLock)
            {
                if (_dispatcher is not null)
                {
                    return _dispatcher;
                }

                var ready = new ManualResetEventSlim(false);
                var thread = new Thread(() =>
                {
                    try
                    {
                        Application.ResourceAssembly = typeof(JsyOs.App.App).Assembly;
                    }
                    catch (InvalidOperationException)
                    {
                    }

                    var app = Application.Current;
                    if (app is null)
                    {
                        app = new Application
                        {
                            ShutdownMode = ShutdownMode.OnExplicitShutdown
                        };
                        app.Resources.MergedDictionaries.Add(new ResourceDictionary
                        {
                            Source = new Uri("pack://application:,,,/JsyOsStudio;component/Themes/FluentColorsDark.xaml", UriKind.Absolute)
                        });
                        app.Resources.MergedDictionaries.Add(new ResourceDictionary
                        {
                            Source = new Uri("pack://application:,,,/JsyOsStudio;component/Themes/Converters.xaml", UriKind.Absolute)
                        });
                        app.Resources.MergedDictionaries.Add(new ResourceDictionary
                        {
                            Source = new Uri("pack://application:,,,/JsyOsStudio;component/Themes/Controls.xaml", UriKind.Absolute)
                        });
                    }

                    _dispatcher = Dispatcher.CurrentDispatcher;
                    ready.Set();
                    Dispatcher.Run();
                });

                thread.SetApartmentState(ApartmentState.STA);
                thread.IsBackground = true;
                thread.Start();
                ready.Wait();
                return _dispatcher!;
            }
        }
    }

    private sealed class RecordingDialogService : IDialogService
    {
        public List<(string Title, string Message, bool IsDanger)> Confirms { get; } = new();
        public List<(string Title, string Message)> Infos { get; } = new();
        public List<(string Title, string Message)> Errors { get; } = new();
        public List<OperationPlan> Plans { get; } = new();
        public List<(string Title, string Text)> TextPreviews { get; } = new();
        public int WinPeAdvancedCalls { get; private set; }
        public int DownloadAdvancedCalls { get; private set; }
        public int DeployAdvancedCalls { get; private set; }
        public int QemuPreviewCalls { get; private set; }
        public bool ConfirmResult { get; set; } = true;
        public Action<(string Title, string Message)>? OnInfo { get; set; }

        public bool Confirm(string title, string message, string confirmButtonText = "确认执行", bool isDanger = false)
        {
            Confirms.Add((title, message, isDanger));
            return ConfirmResult;
        }

        public void ShowInfo(string title, string message)
        {
            Infos.Add((title, message));
            OnInfo?.Invoke((title, message));
        }
        public void ShowError(string title, string message) => Errors.Add((title, message));
        public void ShowPlanPreview(OperationPlan plan) => Plans.Add(plan);
        public void ShowTextPreview(string title, string subTitle, string text) => TextPreviews.Add((title, text));
        public string? PickOpenFile(string title, string filter, string? initialDirectory = null) => null;
        public string? PickSaveFile(string title, string filter, string defaultExt, string? defaultFileName = null, string? initialDirectory = null) => null;
        public string? PickFolder(string title, string? initialDirectory = null) => null;
        public void ShowWinPeAdvanced(WinPeViewModel vm) => WinPeAdvancedCalls++;
        public void ShowDownloadAdvanced(OsReinstallViewModel vm) => DownloadAdvancedCalls++;
        public void ShowDeployAdvanced(OsReinstallViewModel vm) => DeployAdvancedCalls++;
        public void ShowQemuPreview(UsbCreatorViewModel vm) => QemuPreviewCalls++;
    }

    private sealed class SafeMockProcessRunner : IProcessRunner
    {
        public List<(string FileName, string Arguments)> Invocations { get; } = new();

        public Task<ProcessResult> RunAsync(
            string fileName,
            string arguments,
            string? workingDirectory = null,
            bool useOemCodePage = false,
            IProgress<string>? lineOutput = null,
            CancellationToken ct = default)
        {
            Invocations.Add((fileName, arguments));

            if (fileName.Contains("bcdedit", StringComparison.OrdinalIgnoreCase) &&
                arguments.Contains("/enum", StringComparison.OrdinalIgnoreCase))
            {
                const string sampleBcd = """
                    Windows 启动管理器
                    --------------------
                    标识符                  {bootmgr}
                    device                  partition=\Device\HarddiskVolume1
                    description             Windows Boot Manager
                    default                 {current}
                    timeout                 10

                    Windows 启动加载器
                    -------------------
                    标识符                  {current}
                    device                  partition=C:
                    path                    \WINDOWS\system32\winload.efi
                    description             Windows 11
                    osdevice                partition=C:
                    systemroot              \WINDOWS

                    Windows 启动加载器
                    -------------------
                    标识符                  {11111111-2222-3333-4444-555555555555}
                    device                  ramdisk=[C:]\JSYOS\jsy11pe.wim,{97f54654-9745-4b9c-aeab-907558fe1510}
                    path                    \windows\system32\boot\winload.efi
                    description             JSYOS WinPE
                    osdevice                ramdisk=[C:]\JSYOS\jsy11pe.wim,{97f54654-9745-4b9c-aeab-907558fe1510}
                    systemroot              \windows
                    winpe                   Yes
                    """;
                return Task.FromResult(new ProcessResult(0, sampleBcd, string.Empty));
            }

            return Task.FromResult(new ProcessResult(0, string.Empty, string.Empty));
        }
    }

    private sealed class StubHardwareInspector : IHardwareInspector
    {
        public Task<SystemOverview> InspectAsync(CancellationToken ct = default)
        {
            return Task.FromResult(new SystemOverview(
                OsName: "Windows 11 Pro",
                OsVersion: "10.0.26100",
                BuildNumber: "26100",
                Architecture: "x64",
                SystemDrive: "C:",
                FirmwareMode: FirmwareMode.Uefi,
                SecureBootEnabled: true,
                TpmPresent: true,
                TpmReady: true,
                TpmVersion: "2.0",
                EfiCa2011InDb: true,
                EfiCa2023InDb: true,
                EfiCa2011RevokedInDbx: false,
                CpuName: "Test CPU",
                CpuCores: 8,
                CpuLogicalProcessors: 16,
                TotalRamBytes: 32L * 1024 * 1024 * 1024,
                MotherboardModel: "Test Board",
                GpuNames: new[] { "Test GPU" },
                ActiveNicDescription: "Test NIC",
                NetworkConnected: true,
                Warnings: Array.Empty<string>()));
        }
    }

    private sealed class StubDiskInspector : IDiskInspector
    {
        public Task<IReadOnlyList<DiskInfo>> GetDisksAsync(CancellationToken ct = default)
        {
            var disks = new List<DiskInfo>
            {
                new(
                    DiskNumber: 0,
                    FriendlyName: "NVMe Test SSD",
                    BusType: 17,
                    BusTypeName: "NVMe",
                    PartitionStyle: PartitionStyle.Gpt,
                    SizeBytes: 512L * 1024 * 1024 * 1024,
                    IsBoot: true,
                    IsSystem: true,
                    IsRemovable: false,
                    MediaType: "SSD",
                    Partitions: new[]
                    {
                        new PartitionInfo(0, 1, "", "System", "{c12a7328-f81f-11d2-ba4b-00a0c93ec93b}", 100 * 1024 * 1024, 1048576, false, true, false),
                        new PartitionInfo(0, 2, "C", "Basic", "{ebd0a0a2-b9e5-4433-87c0-68b6b72699c7}", 200L * 1024 * 1024 * 1024, 120 * 1024 * 1024, true, false, false),
                        new PartitionInfo(0, 3, "D", "Basic", "{ebd0a0a2-b9e5-4433-87c0-68b6b72699c7}", 250L * 1024 * 1024 * 1024, 210L * 1024 * 1024 * 1024, false, false, false)
                    },
                    Volumes: new[]
                    {
                        new VolumeInfo("C", "Windows", "NTFS", "Fixed", 100L * 1024 * 1024 * 1024, 200L * 1024 * 1024 * 1024, "FullyDecrypted"),
                        new VolumeInfo("D", "Data", "NTFS", "Fixed", 180L * 1024 * 1024 * 1024, 250L * 1024 * 1024 * 1024, "FullyDecrypted")
                    })
            };
            return Task.FromResult<IReadOnlyList<DiskInfo>>(disks);
        }
    }

    private sealed record WiredAppBundle(
        AppContextService Ctx,
        RecordingDialogService Dialogs,
        SafeMockProcessRunner Runner,
        MainViewModel MainVm,
        DashboardViewModel DashboardVm,
        WinPeViewModel WinPeVm,
        OsReinstallViewModel OsReinstallVm,
        UsbCreatorViewModel UsbCreatorVm,
        SystemBackupViewModel SystemBackupVm,
        UserDataBackupViewModel UserDataBackupVm,
        SettingsViewModel SettingsVm,
        AutoModeViewModel AutoModeVm);

    private static async Task<WiredAppBundle> CreateWiredBundleAsync(TempTestScope scope)
    {
        var runner = new SafeMockProcessRunner();
        var dialogs = new RecordingDialogService();

        string settingsPath = scope.SubPath("config", "settings.json");
        var settingsService = new SettingsService(settingsPath, scope.Log);
        await settingsService.LoadAsync();
        settingsService.Current.DryRunMode = true;
        settingsService.Current.WorkingDirectory = scope.SubPath("workspace");
        settingsService.Current.DownloadDirectory = scope.SubPath("workspace", "downloads");
        settingsService.Current.SystemBackupDirectory = scope.SubPath("workspace", "system_backups");
        settingsService.Current.UserBackupDirectory = scope.SubPath("workspace", "user_backups");
        settingsService.Current.LastVhdxPath = scope.SubPath("workspace", "vhdx", "Win11Test.vhdx");

        var subService = new MirrorSubscriptionService(scope.SubPath("config", "subscriptions.json"), log: scope.Log);
        var catalogService = new CatalogService(AppPaths.CatalogFilePath, log: scope.Log, subscriptionService: subService);
        var speedProber = new MirrorSpeedProber(log: scope.Log);
        var downloader = new ResumableDownloader(log: scope.Log, speedProber: speedProber);
        var mctResolver = new MctProductsXmlResolver(log: scope.Log, processRunner: runner);
        var msIsoResolver = new MicrosoftIsoApiResolver(log: scope.Log);
        var uupResolver = new UupDumpResolver(log: scope.Log);
        var toolManager = new ExternalToolManager(settingsService, runner, scope.Log, toolsDirectoryOverride: scope.SubPath("tools"));
        var aria2Engine = new Aria2DownloadEngine(toolManager, runner, scope.Log);

        var hwInspector = new StubHardwareInspector();
        var diskInspector = new StubDiskInspector();
        var bcdService = new BcdService(runner, scope.Log);
        var winPeService = new WinPeService(runner, bcdService, scope.Log);
        var winPeAcquisition = new WinPeAcquisitionService(catalogService, downloader, runner, scope.Log);
        var diskGuidResolver = new DiskGuidResolver(scope.Log);
        var wimEngine = new WimImagingEngine(runner, scope.Log, toolManager);
        var winPePatcher = new WinPePatcherService(runner, scope.Log, toolManager);
        var powerService = new PowerService(runner, scope.Log);
        var bootControl = new BootControlService(runner, bcdService, powerService, scope.Log, hwInspector);
        var vhdxBoot = new VhdxBootService(runner, diskInspector, bcdService, wimEngine, scope.Log);
        var preflight = new PreflightDiagnosticsService(hwInspector, diskInspector, scope.Log, diskGuidResolver, wimEngine);
        var imageDeploy = new ImageDeployService(runner, winPeService, scope.Log, bcdService, wimEngine, diskGuidResolver, preflight, diskInspector);
        var usbCreator = new UsbCreatorService(runner, diskInspector, imageDeploy, scope.Log);
        var qemuPreview = new QemuPreviewService(toolManager, settingsService, scope.Log);
        var systemBackup = new SystemBackupService(runner, winPeService, scope.Log);
        var userBackup = new UserDataBackupService(scope.Log);
        var autoModeService = new AutoModeService(diskInspector, winPeService, imageDeploy, imageDeploy, usbCreator, userBackup, scope.Log);

        var ctx = new AppContextService(scope.Log, settingsService, dialogs)
        {
            IsAdmin = true
        };

        var dashboardVm = new DashboardViewModel(ctx, hwInspector, diskInspector, bcdService, winPeService, preflight, bootControl);
        var winPeVm = new WinPeViewModel(ctx, winPeService, bcdService, winPeAcquisition, winPePatcher, diskGuidResolver);
        var osReinstallVm = new OsReinstallViewModel(
            ctx, catalogService, downloader, imageDeploy,
            mctResolver, msIsoResolver, uupResolver, speedProber, subService,
            aria2Engine, imageDeploy, vhdxBoot, preflight);
        var usbCreatorVm = new UsbCreatorViewModel(ctx, diskInspector, winPeService, usbCreator, qemuPreview);
        var systemBackupVm = new SystemBackupViewModel(ctx, systemBackup, imageDeploy);
        var userDataBackupVm = new UserDataBackupViewModel(ctx, userBackup);
        var settingsVm = new SettingsViewModel(ctx, toolManager);
        var autoModeVm = new AutoModeViewModel(ctx, autoModeService, imageDeploy);

        var mainVm = new MainViewModel(
            ctx,
            dashboardVm,
            winPeVm,
            osReinstallVm,
            usbCreatorVm,
            systemBackupVm,
            userDataBackupVm,
            settingsVm,
            autoModeVm);

        return new WiredAppBundle(
            ctx, dialogs, runner, mainVm,
            dashboardVm, winPeVm, osReinstallVm, usbCreatorVm, systemBackupVm, userDataBackupVm, settingsVm, autoModeVm);
    }

    [Fact]
    public async Task MainWindow_And_AllSevenPages_RenderMeasureArrange_WithoutExceptions()
    {
        using var scope = new TempTestScope(nameof(MainWindow_And_AllSevenPages_RenderMeasureArrange_WithoutExceptions));

        await StaWpfHost.RunAsync(async () =>
        {
            WiredAppBundle bundle = await CreateWiredBundleAsync(scope);

            var window = new MainWindow(bundle.MainVm);
            Size layoutSize = new(1280, 860);
            window.Measure(layoutSize);
            window.Arrange(new Rect(new Point(0, 0), layoutSize));
            window.UpdateLayout();

            foreach (NavPage page in Enum.GetValues<NavPage>())
            {
                bundle.MainVm.ActivePage = page;
                window.Measure(layoutSize);
                window.Arrange(new Rect(new Point(0, 0), layoutSize));
                window.UpdateLayout();
            }

            FrameworkElement[] pageViews =
            {
                new DashboardView { DataContext = bundle.DashboardVm },
                new WinPeView { DataContext = bundle.WinPeVm },
                new OsReinstallView { DataContext = bundle.OsReinstallVm },
                new UsbCreatorView { DataContext = bundle.UsbCreatorVm },
                new SystemBackupView { DataContext = bundle.SystemBackupVm },
                new UserDataBackupView { DataContext = bundle.UserDataBackupVm },
                new SettingsView { DataContext = bundle.SettingsVm }
            };

            foreach (FrameworkElement view in pageViews)
            {
                view.Measure(layoutSize);
                view.Arrange(new Rect(new Point(0, 0), layoutSize));
                view.UpdateLayout();
                Assert.True(view.DesiredSize.Width >= 0 && view.DesiredSize.Height >= 0);
            }

            // Verify Light theme ResourceDictionary also binds and lays out cleanly.
            var dicts = Application.Current.Resources.MergedDictionaries;
            dicts[0] = new ResourceDictionary
            {
                Source = new Uri("pack://application:,,,/JsyOsStudio;component/Themes/FluentColorsLight.xaml", UriKind.Absolute)
            };
            window.Measure(layoutSize);
            window.Arrange(new Rect(new Point(0, 0), layoutSize));
            window.UpdateLayout();

            // Restore Dark theme dictionary for subsequent tests.
            dicts[0] = new ResourceDictionary
            {
                Source = new Uri("pack://application:,,,/JsyOsStudio;component/Themes/FluentColorsDark.xaml", UriKind.Absolute)
            };

            Assert.Empty(bundle.Dialogs.Errors);
        });
    }

    [Fact]
    public async Task DryRun_CommandWiring_Preflight_BootControl_Unattend_Vhdx_Qemu_WorkCleanly()
    {
        using var scope = new TempTestScope(nameof(DryRun_CommandWiring_Preflight_BootControl_Unattend_Vhdx_Qemu_WorkCleanly));

        await StaWpfHost.RunAsync(async () =>
        {
            WiredAppBundle bundle = await CreateWiredBundleAsync(scope);

            // 1. Preflight + BCD + Boot control dry-run
            await bundle.DashboardVm.RefreshAllAsync();
            Assert.NotEmpty(bundle.DashboardVm.PreflightItems);
            Assert.NotEmpty(bundle.DashboardVm.BcdEntries);
            Assert.Contains("bootmgfw.efi", bundle.DashboardVm.HostCertSummary, StringComparison.OrdinalIgnoreCase);

            bundle.DashboardVm.SelectedBcdEntry = bundle.DashboardVm.BcdEntries
                .First(e => Guid.TryParse(e.Identifier, out _));
            await bundle.DashboardVm.RebootToSelectedBcdAsync();
            await bundle.DashboardVm.RebootToFirmwareAsync();

            Assert.DoesNotContain(bundle.Runner.Invocations, i =>
                i.FileName.Contains("shutdown", StringComparison.OrdinalIgnoreCase) ||
                i.Arguments.Contains("/bootsequence", StringComparison.OrdinalIgnoreCase));
            Assert.Contains(bundle.Dialogs.Infos, i => i.Title.Contains("一次性重启", StringComparison.Ordinal));
            Assert.Contains(bundle.Dialogs.Infos, i => i.Title.Contains("UEFI", StringComparison.Ordinal));

            // 2. Visual autounattend.xml live XML preview
            bundle.OsReinstallVm.BypassWin11Requirements = true;
            bundle.OsReinstallVm.SkipMicrosoftAccountAndForceLocalAdmin = true;
            bundle.OsReinstallVm.AdminUsername = "JsyTester";
            bundle.OsReinstallVm.DisableTelemetry = true;
            bundle.OsReinstallVm.RemoveBloatware = true;
            Assert.Contains("BypassTPMCheck", bundle.OsReinstallVm.UnattendXmlPreview);
            Assert.Contains("BypassNRO", bundle.OsReinstallVm.UnattendXmlPreview);
            Assert.Contains("JsyTester", bundle.OsReinstallVm.UnattendXmlPreview);
            Assert.Contains("AllowTelemetry", bundle.OsReinstallVm.UnattendXmlPreview);

            // 3. VHDX Preview wiring (with temp dummy WIM path)
            string dummyWim = scope.SubPath("install.wim");
            await File.WriteAllBytesAsync(dummyWim, new byte[] { 0x4D, 0x53, 0x57, 0x49, 0x4D, 0, 0, 0 });
            bundle.OsReinstallVm.LocalImagePath = dummyWim;
            bundle.OsReinstallVm.VhdxFilePath = scope.SubPath("vhdx", "TestOs.vhdx");
            await bundle.OsReinstallVm.PreviewVhdxInstallAsync();
            Assert.Contains(bundle.Dialogs.Plans, p => p.OperationName.Contains("VHDX", StringComparison.OrdinalIgnoreCase));

            // 4. WinPE TaskManifest preview wiring
            bundle.WinPeVm.TaskSourceImagePath = dummyWim;
            var manifest = bundle.WinPeVm.BuildTaskManifest();
            Assert.Equal(1, manifest.SchemaVersion);
            Assert.Contains("schemaVersion", bundle.WinPeVm.TaskManifestPreviewJson);

            // 5. QEMU Preview wiring (dry-run, with staged dummy qemu executable in scope tools dir)
            string dummyQemu = scope.SubPath("tools", "qemu", "qemu-system-x86_64.exe");
            Directory.CreateDirectory(Path.GetDirectoryName(dummyQemu)!);
            await File.WriteAllBytesAsync(dummyQemu, Array.Empty<byte>());
            bundle.Ctx.Settings.QemuPath = dummyQemu;

            string dummyIso = scope.SubPath("pe.iso");
            await File.WriteAllBytesAsync(dummyIso, new byte[64]);
            bundle.UsbCreatorVm.QemuPreviewIsoPath = dummyIso;
            await bundle.UsbCreatorVm.PreviewQemuAsync();
            await bundle.UsbCreatorVm.LaunchQemuAsync();
            Assert.Contains(bundle.Dialogs.Plans, p => p.OperationName.Contains("QEMU", StringComparison.OrdinalIgnoreCase));
            Assert.Contains(bundle.Dialogs.Infos, i => i.Title.Contains("QEMU", StringComparison.OrdinalIgnoreCase));

            // 6. Settings tool detection wiring
            await bundle.SettingsVm.DetectAllToolsAsync();
            Assert.Equal(3, bundle.SettingsVm.ExternalTools.Count);

            Assert.Empty(bundle.Dialogs.Errors);
        });
    }

    [Fact]
    public async Task AllFourThemes_And_AllPagesAndDialogs_RenderMeasureArrange_WithoutExceptions()
    {
        using var scope = new TempTestScope(nameof(AllFourThemes_And_AllPagesAndDialogs_RenderMeasureArrange_WithoutExceptions));

        await StaWpfHost.RunAsync(async () =>
        {
            WiredAppBundle bundle = await CreateWiredBundleAsync(scope);
            Size layoutSize = new(1280, 860);
            Size dialogSize = new(820, 620);

            try
            {
                foreach (UiTheme theme in new[] { UiTheme.Light, UiTheme.Dark, UiTheme.CompactClassic, UiTheme.HighContrastGraphite })
                {
                    bool useMica = theme is UiTheme.Dark or UiTheme.Light;
                    ThemeManager.ApplyTheme(theme, useMica);
                    Assert.Equal(theme, ThemeManager.CurrentTheme);
                    Assert.NotNull(Application.Current.TryFindResource("CardCornerRadius"));
                    Assert.NotNull(Application.Current.TryFindResource("MenuBarBrush"));
                    Assert.NotNull(Application.Current.TryFindResource("PrimaryAccentButton"));

                    var window = new MainWindow(bundle.MainVm);

                    // Full Mode: all 7 NavPages
                    await bundle.MainVm.SwitchModeAsync(AppMode.Full);
                    foreach (NavPage page in Enum.GetValues<NavPage>())
                    {
                        bundle.MainVm.ActivePage = page;
                        window.Measure(layoutSize);
                        window.Arrange(new Rect(new Point(0, 0), layoutSize));
                        window.UpdateLayout();
                    }

                    // Auto Mode
                    await bundle.MainVm.SwitchModeAsync(AppMode.Auto);
                    window.Measure(layoutSize);
                    window.Arrange(new Rect(new Point(0, 0), layoutSize));
                    window.UpdateLayout();
                    window.Close();

                    // All 8 pages individually
                    FrameworkElement[] pageViews =
                    {
                        new DashboardView { DataContext = bundle.DashboardVm },
                        new WinPeView { DataContext = bundle.WinPeVm },
                        new OsReinstallView { DataContext = bundle.OsReinstallVm },
                        new UsbCreatorView { DataContext = bundle.UsbCreatorVm },
                        new SystemBackupView { DataContext = bundle.SystemBackupVm },
                        new UserDataBackupView { DataContext = bundle.UserDataBackupVm },
                        new SettingsView { DataContext = bundle.SettingsVm },
                        new AutoModeView { DataContext = bundle.AutoModeVm }
                    };

                    foreach (FrameworkElement view in pageViews)
                    {
                        view.Measure(layoutSize);
                        view.Arrange(new Rect(new Point(0, 0), layoutSize));
                        view.UpdateLayout();
                        Assert.True(view.DesiredSize.Width >= 0 && view.DesiredSize.Height >= 0);
                    }

                    // All 6 dialogs
                    Window[] dialogs =
                    {
                        new ConfirmDialog("确认", "测试确认内容", "确认", isDanger: true),
                        new PlanPreviewDialog("计划预览", "副标题", "命令内容"),
                        new WinPeAdvancedDialog { DataContext = bundle.WinPeVm },
                        new DownloadAdvancedDialog { DataContext = bundle.OsReinstallVm },
                        new DeployAdvancedDialog { DataContext = bundle.OsReinstallVm },
                        new QemuPreviewDialog { DataContext = bundle.UsbCreatorVm }
                    };

                    foreach (Window dlg in dialogs)
                    {
                        dlg.Measure(dialogSize);
                        dlg.Arrange(new Rect(new Point(0, 0), dialogSize));
                        dlg.UpdateLayout();
                        Assert.True(dlg.DesiredSize.Width >= 0 && dlg.DesiredSize.Height >= 0);
                        dlg.Close();
                    }
                }

                Assert.Empty(bundle.Dialogs.Errors);
            }
            finally
            {
                ThemeManager.ApplyTheme(UiTheme.Dark, true);
            }
        });
    }

    [Fact]
    public async Task MainViewModel_MenuNavigation_ModeSwitching_And_SecondaryDialogs_WorkCleanly()
    {
        using var scope = new TempTestScope(nameof(MainViewModel_MenuNavigation_ModeSwitching_And_SecondaryDialogs_WorkCleanly));

        await StaWpfHost.RunAsync(async () =>
        {
            WiredAppBundle bundle = await CreateWiredBundleAsync(scope);
            MainViewModel main = bundle.MainVm;

            try
            {
                Assert.Equal(AppMode.Full, main.ActiveMode);
                Assert.True(main.IsFullMode);
                Assert.False(main.IsAutoMode);
                Assert.Same(bundle.DashboardVm, main.CurrentPageViewModel);

                // Navigate to OsReinstall, switch to Auto, then back to Full -> restores OsReinstall
                main.NavigateCommand.Execute(NavPage.OsReinstall);
                Assert.Equal(NavPage.OsReinstall, main.ActivePage);
                Assert.Same(bundle.OsReinstallVm, main.CurrentPageViewModel);

                await main.SwitchModeAsync(AppMode.Auto);
                Assert.Equal(AppMode.Auto, main.ActiveMode);
                Assert.True(main.IsAutoMode);
                Assert.False(main.IsFullMode);
                Assert.Equal(AppMode.Auto, bundle.Ctx.Settings.PreferredMode);
                Assert.Same(bundle.AutoModeVm, main.CurrentPageViewModel);

                main.ToggleAutoModeCommand.Execute(null);
                Assert.Equal(AppMode.Full, main.ActiveMode);
                Assert.Equal(NavPage.OsReinstall, main.ActivePage);
                Assert.Same(bundle.OsReinstallVm, main.CurrentPageViewModel);

                // NavigateCommand while in Auto Mode switches back to Full and selects target page
                await main.SwitchModeAsync(AppMode.Auto);
                main.NavigateCommand.Execute(NavPage.UsbCreator);
                Assert.Equal(AppMode.Full, main.ActiveMode);
                Assert.Equal(NavPage.UsbCreator, main.ActivePage);
                Assert.Same(bundle.UsbCreatorVm, main.CurrentPageViewModel);

                // Theme selection & cycling
                await main.SelectThemeAsync(UiTheme.CompactClassic);
                Assert.Equal(UiTheme.CompactClassic, bundle.Ctx.Settings.UiTheme);
                Assert.Equal(UiTheme.CompactClassic, ThemeManager.CurrentTheme);

                await main.SelectThemeAsync(UiTheme.HighContrastGraphite);
                Assert.Equal(UiTheme.HighContrastGraphite, bundle.Ctx.Settings.UiTheme);
                Assert.Equal(UiTheme.HighContrastGraphite, ThemeManager.CurrentTheme);

                main.CycleThemeCommand.Execute(null);
                Assert.Equal(UiTheme.Dark, bundle.Ctx.Settings.UiTheme);

                // Secondary advanced dialog commands delegate to IDialogService
                main.OpenWinPeAdvancedCommand.Execute(null);
                main.OpenDownloadAdvancedCommand.Execute(null);
                main.OpenDeployAdvancedCommand.Execute(null);
                main.OpenQemuPreviewCommand.Execute(null);

                Assert.Equal(1, bundle.Dialogs.WinPeAdvancedCalls);
                Assert.Equal(1, bundle.Dialogs.DownloadAdvancedCalls);
                Assert.Equal(1, bundle.Dialogs.DeployAdvancedCalls);
                Assert.Equal(1, bundle.Dialogs.QemuPreviewCalls);
                Assert.Empty(bundle.Dialogs.Errors);
            }
            finally
            {
                ThemeManager.ApplyTheme(UiTheme.Dark, true);
            }
        });
    }

    [Fact]
    public async Task AutoModeViewModel_ConfirmationGate_And_StaleConfirmationReset_WorkCleanly()
    {
        using var scope = new TempTestScope(nameof(AutoModeViewModel_ConfirmationGate_And_StaleConfirmationReset_WorkCleanly));

        await StaWpfHost.RunAsync(async () =>
        {
            string settingsPath = scope.SubPath("config", "settings.json");
            var settingsService = new SettingsService(settingsPath, scope.Log);
            await settingsService.LoadAsync();
            settingsService.Current.DryRunMode = false;

            var dialogs = new RecordingDialogService();
            var ctx = new AppContextService(scope.Log, settingsService, dialogs) { IsAdmin = true };
            var spyService = new SpyAutoModeService();
            var vm = new AutoModeViewModel(ctx, spyService);

            string isoA = scope.SubPath("a.iso");
            string isoB = scope.SubPath("b.iso");
            await File.WriteAllBytesAsync(isoA, new byte[64]);
            await File.WriteAllBytesAsync(isoB, new byte[64]);

            vm.SelectedWorkflow = AutoWorkflowKind.OsReinstall;
            vm.SelectedImagePath = isoA;
            vm.SelectedTargetRoot = @"C:\";

            // 1. Stale confirmation reset across workflow / image / target / USB / DryRun edits
            vm.IsExplicitConfirmationChecked = true;
            vm.SelectedWorkflow = AutoWorkflowKind.WinPeProvision;
            Assert.False(vm.IsExplicitConfirmationChecked);

            vm.SelectedWorkflow = AutoWorkflowKind.OsReinstall;
            vm.IsExplicitConfirmationChecked = true;
            vm.SelectedImagePath = isoB;
            Assert.False(vm.IsExplicitConfirmationChecked);

            vm.IsExplicitConfirmationChecked = true;
            vm.SelectedTargetRoot = @"D:\";
            Assert.False(vm.IsExplicitConfirmationChecked);

            vm.IsExplicitConfirmationChecked = true;
            vm.SelectedUsbDisk = new DiskInfo(8, "USB 64G", 7, "USB", PartitionStyle.Mbr, 64L * 1024 * 1024 * 1024, false, false, true, "Removable", Array.Empty<PartitionInfo>(), Array.Empty<VolumeInfo>());
            Assert.False(vm.IsExplicitConfirmationChecked);

            vm.IsExplicitConfirmationChecked = true;
            ctx.DryRunMode = true;
            Assert.False(vm.IsExplicitConfirmationChecked);

            // 2. Live destructive mode blocks without checkbox
            ctx.DryRunMode = false;
            vm.SelectedWorkflow = AutoWorkflowKind.OsReinstall;
            vm.SelectedImagePath = isoA;
            vm.SelectedTargetRoot = @"C:\";
            Assert.False(vm.CanExecuteNow);
            Assert.False(vm.ExecuteCommand.CanExecute(null));

            await vm.ExecuteAsync();
            Assert.Empty(spyService.ExecutedRequests);
            Assert.NotEmpty(dialogs.Errors);
            dialogs.Errors.Clear();

            // 3. Live destructive mode blocks when Confirm dialog is declined
            vm.IsExplicitConfirmationChecked = true;
            Assert.True(vm.CanExecuteNow);
            dialogs.ConfirmResult = false;
            await vm.ExecuteAsync();
            Assert.Single(dialogs.Confirms);
            Assert.True(dialogs.Confirms[0].IsDanger);
            Assert.Empty(spyService.ExecutedRequests);

            // 4. Live destructive mode succeeds when Confirm dialog is approved and sends valid matching token
            dialogs.Confirms.Clear();
            dialogs.ConfirmResult = true;
            vm.IsExplicitConfirmationChecked = true;
            await vm.ExecuteAsync();

            Assert.Single(dialogs.Confirms);
            var liveReq = Assert.Single(spyService.ExecutedRequests);
            Assert.False(liveReq.DryRun);
            Assert.True(liveReq.ExplicitConfirmationAccepted);
            Assert.Equal(spyService.ComputeConfirmationToken(liveReq), liveReq.ConfirmationToken);
            Assert.False(vm.IsExplicitConfirmationChecked);

            // 5. Dry-Run allows execution without checkbox or danger Confirm dialog
            spyService.ExecutedRequests.Clear();
            dialogs.Confirms.Clear();
            ctx.DryRunMode = true;
            Assert.False(vm.IsExplicitConfirmationChecked);
            Assert.True(vm.CanExecuteNow);
            await vm.ExecuteAsync();

            Assert.Empty(dialogs.Confirms);
            var dryReq = Assert.Single(spyService.ExecutedRequests);
            Assert.True(dryReq.DryRun);
            Assert.Empty(dialogs.Errors);
        });
    }

    [Fact]
    public async Task R3_UiAndViewModel_SecurityAndStateRegressionTests_Pass()
    {
        using var scope = new TempTestScope(nameof(R3_UiAndViewModel_SecurityAndStateRegressionTests_Pass));

        await StaWpfHost.RunAsync(async () =>
        {
            WiredAppBundle bundle = await CreateWiredBundleAsync(scope);

            // 1. OsReinstallViewModel sanitizes malicious CatalogItem.Id
            bundle.OsReinstallVm.SelectedCatalogItem = new CatalogItem(
                Id: "../../evil/..\\payload",
                Title: "Malicious Catalog",
                Category: "Windows 11",
                Architecture: "x64",
                Version: "24H2",
                ExpectedSizeBytes: 1024,
                ExpectedSha256: string.Empty,
                ExpectedMd5: null,
                DirectDownloadUrl: "https://example.com/win.iso",
                MirrorUrls: Array.Empty<string>(),
                OfficialPortalUrl: null,
                IsWinPe: false);
            Assert.DoesNotContain("..", bundle.OsReinstallVm.DownloadFileName, StringComparison.Ordinal);
            Assert.DoesNotContain("/", bundle.OsReinstallVm.DownloadFileName, StringComparison.Ordinal);
            Assert.DoesNotContain("\\", bundle.OsReinstallVm.DownloadFileName, StringComparison.Ordinal);
            Assert.EndsWith(".iso", bundle.OsReinstallVm.DownloadFileName, StringComparison.OrdinalIgnoreCase);

            // 2. UsbCreatorViewModel: live mode (LocalDryRunOrStaging=false, DryRunMode=false) passes StagingDirectory == null
            var usbCtx = new AppContextService(scope.Log, bundle.Ctx.SettingsService, bundle.Dialogs) { IsAdmin = true, DryRunMode = false };
            var spyUsb = new SpyUsbCreatorService();
            var usbVm = new UsbCreatorViewModel(usbCtx, new StubDiskInspector(), new SpyWinPeService(), spyUsb)
            {
                LocalDryRunOrStaging = false,
                StagingDirectory = scope.SubPath("unused_stage")
            };
            var livePreviewTask = spyUsb.WaitForNextPreviewAsync();
            usbVm.PreviewPlanCommand.Execute(null);
            UsbCreationRequest liveUsbReq = await livePreviewTask.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Null(liveUsbReq.StagingDirectory);

            usbVm.LocalDryRunOrStaging = true;
            var dryPreviewTask = spyUsb.WaitForNextPreviewAsync();
            usbVm.PreviewPlanCommand.Execute(null);
            UsbCreationRequest dryUsbReq = await dryPreviewTask.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal(scope.SubPath("unused_stage"), dryUsbReq.StagingDirectory);

            // 3. WinPeViewModel: BuildRequest yields stable Loader/SDI GUIDs across consecutive preview/execute calls when UseCustomGuids == false
            string peDir1 = scope.SubPath("pe1");
            string peDir2 = scope.SubPath("pe2");
            string peDir3 = scope.SubPath("pe3");
            Directory.CreateDirectory(peDir1);
            Directory.CreateDirectory(peDir2);
            Directory.CreateDirectory(peDir3);
            string peWim1 = Path.Combine(peDir1, "wepe.wim");
            string peSdi1 = Path.Combine(peDir1, "boot.sdi");
            string peWim2 = Path.Combine(peDir2, "winre.wim");
            string peSdi2 = Path.Combine(peDir2, "boot.sdi");
            string peWim3 = Path.Combine(peDir3, "nosdi.wim");
            await File.WriteAllBytesAsync(peWim1, new byte[] { 1, 2, 3, 4 });
            await File.WriteAllBytesAsync(peSdi1, new byte[] { 1, 2, 3, 4 });
            await File.WriteAllBytesAsync(peWim2, new byte[] { 1, 2, 3, 4 });
            await File.WriteAllBytesAsync(peSdi2, new byte[] { 1, 2, 3, 4 });
            await File.WriteAllBytesAsync(peWim3, new byte[] { 1, 2, 3, 4 });

            var peCtx = new AppContextService(scope.Log, bundle.Ctx.SettingsService, bundle.Dialogs) { IsAdmin = true, DryRunMode = true };
            var spyWinPe = new SpyWinPeService();
            var winPeVm = new WinPeViewModel(peCtx, spyWinPe, new BcdService(bundle.Runner, scope.Log))
            {
                UseCustomGuids = false,
                WimPath = peWim1,
                SdiPath = peSdi1
            };
            var pePreviewTask = spyWinPe.WaitForNextPreviewAsync();
            winPeVm.PreviewPlanCommand.Execute(null);
            WinPeProvisionRequest pePreviewReq = await pePreviewTask.WaitAsync(TimeSpan.FromSeconds(5));

            var peProvisionTask = spyWinPe.WaitForNextProvisionAsync();
            winPeVm.ProvisionCommand.Execute(null);
            WinPeProvisionRequest peExecReq = await peProvisionTask.WaitAsync(TimeSpan.FromSeconds(5));

            Assert.Equal(pePreviewReq.LoaderGuid, peExecReq.LoaderGuid, ignoreCase: true);
            Assert.Equal(pePreviewReq.SdiGuid, peExecReq.SdiGuid, ignoreCase: true);

            // 4. AutoModeViewModel: SelectedTargetRoot syncs SelectedTargetVolume, SelectedPeAsset updates SelectedPeSdiPath, SelectedImageIndex resets confirmation
            var spyAuto = new SpyAutoModeService
            {
                NextDetection = new AutoModeDetectionResult(
                    OsImages: Array.Empty<AutoDetectedImage>(),
                    PeAssets: new[]
                    {
                        new AutoDetectedImage(peWim1, ImageFormat.Wim, 4, DateTime.UtcNow, "PE1", true),
                        new AutoDetectedImage(peWim2, ImageFormat.Wim, 4, DateTime.UtcNow, "PE2", true),
                        new AutoDetectedImage(peWim3, ImageFormat.Wim, 4, DateTime.UtcNow, "PE3", true)
                    },
                    TargetVolumes: new[]
                    {
                        new AutoDetectedTargetVolume(@"C:\", 0, "Windows", "NTFS", 100L << 30, 200L << 30, true, PartitionStyle.Gpt, "C: (Windows)"),
                        new AutoDetectedTargetVolume(@"D:\", 0, "Data", "NTFS", 150L << 30, 250L << 30, false, PartitionStyle.Gpt, "D: (Data)")
                    },
                    EligibleUsbDisks: Array.Empty<DiskInfo>(),
                    RecommendedOsImagePath: null,
                    RecommendedPeWimPath: peWim1,
                    RecommendedPeSdiPath: peSdi1,
                    RecommendedTargetRoot: @"C:\",
                    RecommendedUsbDiskNumber: null,
                    Diagnostics: Array.Empty<string>())
            };
            var autoVm = new AutoModeViewModel(peCtx, spyAuto);
            await autoVm.ScanAsync();

            autoVm.SelectedTargetRoot = "d:";
            Assert.Equal(@"D:\", autoVm.SelectedTargetRoot);
            Assert.NotNull(autoVm.SelectedTargetVolume);
            Assert.Equal(@"D:\", autoVm.SelectedTargetVolume!.RootPath);

            autoVm.SelectedTargetRoot = @"E:\";
            Assert.Equal(@"E:\", autoVm.SelectedTargetVolume?.RootPath);

            autoVm.SelectedPeAsset = autoVm.DetectedPeAssets[1];
            Assert.Equal(peSdi2, autoVm.SelectedPeSdiPath, ignoreCase: true);
            autoVm.SelectedPeAsset = autoVm.DetectedPeAssets[2];
            Assert.NotEqual(peSdi2, autoVm.SelectedPeSdiPath, StringComparer.OrdinalIgnoreCase);

            autoVm.IsExplicitConfirmationChecked = true;
            autoVm.SelectedImageIndex = 2;
            Assert.False(autoVm.IsExplicitConfirmationChecked);

            // 5. MainViewModel + SettingsViewModel: tab index 3, AdminPassword not persisted, DetectAllToolsAsync does not dirty Ctx.Settings
            bundle.MainVm.OpenExternalToolsSettingsCommand.Execute(null);
            Assert.Equal(NavPage.Settings, bundle.MainVm.ActivePage);
            Assert.Equal(3, bundle.SettingsVm.SelectedTabIndex);

            bundle.Ctx.Settings.Aria2Path = @"G:\saved\aria2c.exe";
            bundle.Ctx.Settings.WimlibPath = @"G:\saved\wimlib.exe";
            bundle.Ctx.Settings.QemuPath = @"G:\saved\qemu.exe";
            bundle.Ctx.Settings.OvmfCodePath = @"G:\saved\ovmf.fd";
            bundle.SettingsVm.Aria2Path = scope.SubPath("unsaved", "aria2c.exe");
            bundle.SettingsVm.WimlibPath = scope.SubPath("unsaved", "wimlib-imagex.exe");
            bundle.SettingsVm.QemuPath = scope.SubPath("unsaved", "qemu-system-x86_64.exe");
            bundle.SettingsVm.OvmfCodePath = scope.SubPath("unsaved", "OVMF_CODE.fd");

            await bundle.SettingsVm.DetectAllToolsAsync();
            Assert.Equal(@"G:\saved\aria2c.exe", bundle.Ctx.Settings.Aria2Path);
            Assert.Equal(@"G:\saved\wimlib.exe", bundle.Ctx.Settings.WimlibPath);
            Assert.Equal(@"G:\saved\qemu.exe", bundle.Ctx.Settings.QemuPath);
            Assert.Equal(@"G:\saved\ovmf.fd", bundle.Ctx.Settings.OvmfCodePath);

            bundle.Ctx.Settings.DefaultUnattend = new UnattendOptions { AdminPassword = "TopSecretPassword!" };
            var infoTcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            bundle.Dialogs.OnInfo = _ => infoTcs.TrySetResult();
            try
            {
                bundle.SettingsVm.SaveSettingsCommand.Execute(null);
                await infoTcs.Task.WaitAsync(TimeSpan.FromSeconds(5));
            }
            finally
            {
                bundle.Dialogs.OnInfo = null;
            }

            string savedSettingsPath = scope.SubPath("config", "settings.json");
            string savedJson = await File.ReadAllTextAsync(savedSettingsPath);
            Assert.DoesNotContain("TopSecretPassword!", savedJson, StringComparison.Ordinal);

            var reloadedSvc = new SettingsService(savedSettingsPath, scope.Log);
            AppSettings reloaded = await reloadedSvc.LoadAsync();
            Assert.Equal(string.Empty, reloaded.DefaultUnattend.AdminPassword);
        });
    }

    [Fact]
    public async Task AutoModeViewModel_HeroWorkflows_PlainChineseToggles_And_FourThemeRendering_WorkCleanly()
    {
        using var scope = new TempTestScope(nameof(AutoModeViewModel_HeroWorkflows_PlainChineseToggles_And_FourThemeRendering_WorkCleanly));

        await StaWpfHost.RunAsync(async () =>
        {
            string settingsPath = scope.SubPath("config", "settings.json");
            var settingsService = new SettingsService(settingsPath, scope.Log);
            await settingsService.LoadAsync();
            settingsService.Current.DryRunMode = true;
            settingsService.Current.WorkingDirectory = scope.SubPath("workspace");
            settingsService.Current.DownloadDirectory = scope.SubPath("workspace", "downloads");
            settingsService.Current.SystemBackupDirectory = scope.SubPath("workspace", "system_backups");
            settingsService.Current.UserBackupDirectory = scope.SubPath("workspace", "user_backups");

            var dialogs = new RecordingDialogService();
            var ctx = new AppContextService(scope.Log, settingsService, dialogs) { IsAdmin = true };

            string fakeAgent = Path.Combine(AppPaths.RootDir, "app", "JsyOsPeAgent.exe");
            string driverDir = scope.SubPath("workspace", "driverbackup", "win_26100_X64");
            Directory.CreateDirectory(driverDir);
            await File.WriteAllTextAsync(Path.Combine(driverDir, "drv.inf"), "[Version]\r\nSignature=\"$WINDOWS NT$\"\r\n");

            string restoreWim = scope.SubPath("workspace", "system_backups", "sys_test.wim");
            Directory.CreateDirectory(Path.GetDirectoryName(restoreWim)!);
            await File.WriteAllBytesAsync(restoreWim, new byte[] { 0x4D, 0x53, 0x57, 0x49, 0x4D });

            var spyAuto = new SpyAutoModeService();
            var spyOnline = new SpyOnlineImageResolver();
            var spyDownloader = new SpyResumableDownloader();
            var spyOneClickPe = new SpyOneClickWinPeService();
            var spyDrivers = new SpyDriverBackupService(driverDir);
            var spySysBackup = new SpySystemBackupService();
            var hwInspector = new StubHardwareInspector();

            var vm = new AutoModeViewModel(
                ctx,
                autoModeService: spyAuto,
                imageDeployService: null,
                onSwitchToFullMode: null,
                onlineImageResolver: spyOnline,
                downloader: spyDownloader,
                oneClickWinPeService: spyOneClickPe,
                driverBackupService: spyDrivers,
                offlinePatcher: null,
                userDataBackupService: null,
                systemBackupService: spySysBackup,
                hardwareInspector: hwInspector);

            // 1. Plain Chinese toggles wire cleanly to UnattendOptions & AutoModeExecutionRequest
            vm.SkipOobeStraightToDesktop = true;
            vm.AutoBackupDrivers = false;
            vm.BypassWin11Requirements = true;
            vm.OptimizePostInstall = false;
            Assert.False(vm.ClassicContextMenu);
            Assert.False(vm.PreserveWifiProfiles);
            Assert.False(vm.RemoveBloatware);
            Assert.False(vm.DisableTelemetry);

            vm.ClassicContextMenu = true;
            vm.PreserveWifiProfiles = true;
            vm.DisableDefender = true;
            Assert.True(vm.OptimizePostInstall);

            Assert.True(ctx.Settings.DefaultUnattend.SkipOobeStraightToDesktop);
            Assert.True(ctx.Settings.DefaultUnattend.SkipMicrosoftAccountAndForceLocalAdmin);
            Assert.True(ctx.Settings.DefaultUnattend.AutoLogonAdmin);
            Assert.True(ctx.Settings.DefaultUnattend.BypassWin11Requirements);
            Assert.True(ctx.Settings.DefaultUnattend.ClassicContextMenu);
            Assert.True(ctx.Settings.DefaultUnattend.PreserveWifiProfiles);
            Assert.True(ctx.Settings.DefaultUnattend.DisableDefender);

            AutoModeExecutionRequest req = vm.BuildExecutionRequest(accepted: false, confirmationToken: null);
            Assert.False(req.Defaults.ExportDrivers);
            Assert.True(req.Defaults.ForceLocalAdmin);
            Assert.True(req.Defaults.BypassWin11Requirements);
            Assert.False(req.Defaults.FormatTargetBeforeDeploy);

            // 2. Hero command 1 & 2: FetchOnlineImagesCommand + DownloadOnlineImageCommand
            Assert.True(vm.FetchOnlineImagesCommand.CanExecute(null));
            vm.FetchOnlineImagesCommand.Execute(null);
            await spyOnline.WaitAsync().WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Single(vm.OnlineCandidates);
            Assert.NotNull(vm.SelectedOnlineCandidate);
            Assert.True(vm.DownloadOnlineImageCommand.CanExecute(null));

            vm.DownloadOnlineImageCommand.Execute(null);
            Assert.Contains("Dry-Run", vm.OnlineDownloadStatusText, StringComparison.OrdinalIgnoreCase);

            // Live DownloadOnlineImageCommand invokes IResumableDownloader
            ctx.DryRunMode = false;
            vm.DownloadOnlineImageCommand.Execute(null);
            await spyDownloader.WaitAsync().WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal(1, spyDownloader.DownloadCalls);

            // 3. Hero command 3: OneClickEnterWinPeCommand (dryRun)
            ctx.DryRunMode = true;
            Assert.True(vm.OneClickEnterWinPeCommand.CanExecute(null));
            vm.OneClickEnterWinPeCommand.Execute(null);
            await spyOneClickPe.WaitAsync().WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal(1, spyOneClickPe.EnterCalls);
            Assert.True(spyOneClickPe.LastDryRun);
            if (File.Exists(fakeAgent))
            {
                Assert.Equal(fakeAgent, spyOneClickPe.LastRequest!.PeAgentExePath, ignoreCase: true);
            }

            // 4. Hero commands 4 & 5: BackupDriversCommand + RestoreDriversCommand
            Assert.True(vm.BackupDriversCommand.CanExecute(null));
            vm.BackupDriversCommand.Execute(null);
            await spyDrivers.WaitBackupAsync().WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal(1, spyDrivers.BackupCalls);

            Assert.True(vm.RestoreDriversCommand.CanExecute(null));
            vm.RestoreDriversCommand.Execute(null);
            await spyDrivers.WaitRestoreAsync().WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal(1, spyDrivers.RestoreCalls);

            // 5. Hero commands 6 & 7: QuickSystemBackupCommand + QuickSystemRestoreCommand
            vm.QuickSystemBackupPath = scope.SubPath("ext_backup", "sys_out.wim");
            vm.QuickSystemRestoreImagePath = restoreWim;

            Assert.True(vm.QuickSystemBackupCommand.CanExecute(null));
            vm.QuickSystemBackupCommand.Execute(null);
            await spySysBackup.WaitBackupAsync().WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal(1, spySysBackup.BackupCalls);
            Assert.True(spySysBackup.LastBackupRequest!.UseWinPeOfflineHandoff);

            Assert.True(vm.QuickSystemRestoreCommand.CanExecute(null));
            vm.QuickSystemRestoreCommand.Execute(null);
            await spySysBackup.WaitRestoreAsync().WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal(1, spySysBackup.RestoreCalls);
            Assert.True(spySysBackup.LastRestoreRequest!.UseWinPeOfflineHandoff);

            // 6. All 4 themes render AutoModeView, WinPeView, and DeployAdvancedDialog without exceptions
            WiredAppBundle bundle = await CreateWiredBundleAsync(scope);
            Size layoutSize = new(1280, 860);
            Size dialogSize = new(820, 620);

            try
            {
                foreach (UiTheme theme in new[] { UiTheme.Light, UiTheme.Dark, UiTheme.CompactClassic, UiTheme.HighContrastGraphite })
                {
                    ThemeManager.ApplyTheme(theme, theme is UiTheme.Dark or UiTheme.Light);

                    foreach (SimpleHeroSection section in Enum.GetValues<SimpleHeroSection>())
                    {
                        vm.SelectedHeroSection = section;
                        var autoView = new AutoModeView { DataContext = vm };
                        autoView.Measure(layoutSize);
                        autoView.Arrange(new Rect(new Point(0, 0), layoutSize));
                        autoView.UpdateLayout();
                        Assert.True(autoView.DesiredSize.Width >= 0 && autoView.DesiredSize.Height >= 0);
                    }

                    var winPeView = new WinPeView { DataContext = bundle.WinPeVm };
                    winPeView.Measure(layoutSize);
                    winPeView.Arrange(new Rect(new Point(0, 0), layoutSize));
                    winPeView.UpdateLayout();
                    Assert.True(winPeView.DesiredSize.Width >= 0 && winPeView.DesiredSize.Height >= 0);

                    var deployDlg = new DeployAdvancedDialog { DataContext = bundle.OsReinstallVm };
                    deployDlg.Measure(dialogSize);
                    deployDlg.Arrange(new Rect(new Point(0, 0), dialogSize));
                    deployDlg.UpdateLayout();
                    Assert.True(deployDlg.DesiredSize.Width >= 0 && deployDlg.DesiredSize.Height >= 0);
                    deployDlg.Close();
                }

                Assert.Empty(dialogs.Errors);
            }
            finally
            {
                ThemeManager.ApplyTheme(UiTheme.Dark, true);
                vm.Dispose();
            }
        });
    }

    private sealed class SpyUsbCreatorService : IUsbCreatorService
    {
        private TaskCompletionSource<UsbCreationRequest>? _nextPreview;

        public Task<UsbCreationRequest> WaitForNextPreviewAsync()
        {
            _nextPreview = new TaskCompletionSource<UsbCreationRequest>(TaskCreationOptions.RunContinuationsAsynchronously);
            return _nextPreview.Task;
        }

        public Task<OperationPlan> PreviewAsync(UsbCreationRequest request, CancellationToken ct = default)
        {
            _nextPreview?.TrySetResult(request);
            return Task.FromResult(new OperationPlan("Spy USB", true, true, new[] { "diskpart" }, Array.Empty<string>(), Array.Empty<string>(), true, null));
        }

        public Task<OperationResult> CreateAsync(UsbCreationRequest request, bool dryRun, IProgress<OperationProgress>? progress = null, CancellationToken ct = default) =>
            Task.FromResult(new OperationResult(true, "Spy USB Created", Array.Empty<string>(), Array.Empty<string>()));
    }

    private sealed class SpyWinPeService : IWinPeService
    {
        private TaskCompletionSource<WinPeProvisionRequest>? _nextPreview;
        private TaskCompletionSource<WinPeProvisionRequest>? _nextProvision;

        public Task<WinPeProvisionRequest> WaitForNextPreviewAsync()
        {
            _nextPreview = new TaskCompletionSource<WinPeProvisionRequest>(TaskCreationOptions.RunContinuationsAsynchronously);
            return _nextPreview.Task;
        }

        public Task<WinPeProvisionRequest> WaitForNextProvisionAsync()
        {
            _nextProvision = new TaskCompletionSource<WinPeProvisionRequest>(TaskCreationOptions.RunContinuationsAsynchronously);
            return _nextProvision.Task;
        }

        public Task<IReadOnlyList<(string WimPath, string SdiPath, string Label)>> DiscoverLocalPeAssetsAsync(CancellationToken ct = default) =>
            Task.FromResult<IReadOnlyList<(string, string, string)>>(Array.Empty<(string, string, string)>());

        public Task<OperationPlan> PreviewProvisionAsync(WinPeProvisionRequest request, CancellationToken ct = default)
        {
            _nextPreview?.TrySetResult(request);
            return Task.FromResult(new OperationPlan("Spy WinPE", true, true, new[] { $"bcdedit /create {request.LoaderGuid}" }, Array.Empty<string>(), Array.Empty<string>(), true, null));
        }

        public Task<OperationResult> ProvisionAsync(WinPeProvisionRequest request, bool dryRun, IProgress<OperationProgress>? progress = null, CancellationToken ct = default)
        {
            _nextProvision?.TrySetResult(request);
            return Task.FromResult(new OperationResult(true, "Spy WinPE Provisioned", Array.Empty<string>(), Array.Empty<string>()));
        }

        public Task<OperationResult> RemoveAsync(string loaderGuid, string? sdiGuid, string? storePath = null, bool dryRun = false, CancellationToken ct = default) =>
            Task.FromResult(new OperationResult(true, "Spy Removed", Array.Empty<string>(), Array.Empty<string>()));
    }

    private sealed class SpyAutoModeService : IAutoModeService
    {
        public List<AutoModeExecutionRequest> ExecutedRequests { get; } = new();
        public AutoModeDetectionResult? NextDetection { get; set; }

        public Task<AutoModeDetectionResult> DetectAsync(AppSettings settings, CancellationToken ct = default) =>
            Task.FromResult(NextDetection ?? new AutoModeDetectionResult(
                Array.Empty<AutoDetectedImage>(),
                Array.Empty<AutoDetectedImage>(),
                Array.Empty<AutoDetectedTargetVolume>(),
                Array.Empty<DiskInfo>(),
                null, null, null, null, null,
                Array.Empty<string>()));

        public AutoModeSafeDefaults GetSafeDefaults(AutoWorkflowKind workflow, AutoModeDetectionResult detection) =>
            new(true, true, true, true, false, true, UsbPartitionLayout.UefiPlusData, UsbFileSystem.ExFat, BcdBootMode.AddLast, 10, true);

        public string ComputeConfirmationToken(AutoModeExecutionRequest request) =>
            $"{request.Workflow}|{request.ImagePath}|{request.TargetRootOrFolder}|{request.TargetUsbDiskNumber}|{request.DryRun}";

        public Task<OperationPlan> PreviewExecutionAsync(AutoModeExecutionRequest request, AppSettings settings, CancellationToken ct = default) =>
            Task.FromResult(new OperationPlan(
                $"Spy {request.Workflow}",
                IsDestructive: request.Workflow != AutoWorkflowKind.UserDataBackup,
                DryRun: request.DryRun,
                PlannedCommands: new[] { "spy-cmd" },
                TargetPaths: new[] { request.TargetRootOrFolder ?? string.Empty },
                SafetyWarnings: Array.Empty<string>(),
                CanExecute: true,
                BlockingReason: null));

        public Task<OperationResult> ExecuteAsync(AutoModeExecutionRequest request, AppSettings settings, IProgress<OperationProgress>? progress = null, CancellationToken ct = default)
        {
            ExecutedRequests.Add(request);
            return Task.FromResult(new OperationResult(true, "Spy Executed", Array.Empty<string>(), Array.Empty<string>()));
        }
    }

    private sealed class SpyOnlineImageResolver : IOnlineImageResolver
    {
        private readonly TaskCompletionSource _tcs = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public Task WaitAsync() => _tcs.Task;

        public Task<IReadOnlyList<ResolvedDownloadCandidate>> FetchRecommendedImagesAsync(string? osFilter = null, string language = "zh-cn", CancellationToken ct = default)
        {
            IReadOnlyList<ResolvedDownloadCandidate> list = new[]
            {
                new ResolvedDownloadCandidate(
                    Id: "win11-mct-test",
                    Title: "Windows 11 25H2 简体中文官方 ESD",
                    Edition: "Professional",
                    Architecture: "x64",
                    Language: "zh-cn",
                    Version: "25H2",
                    SourceKind: DownloadSourceKind.MctProductsXml,
                    ExpectedSizeBytes: 4_700_000_000L,
                    ExpectedSha256: null,
                    ExpectedSha1: "0123456789abcdef0123456789abcdef01234567",
                    ExpectedMd5: null,
                    MirrorUrls: new[] { "http://dl.delivery.mp.microsoft.com/filestreamingservice/files/test/win11.esd" },
                    ProbedMirrors: Array.Empty<MirrorProbeResult>())
            };
            _tcs.TrySetResult();
            return Task.FromResult(list);
        }

        public Task<ResolvedDownloadCandidate?> ResolveCatalogItemAsync(CatalogItem item, CancellationToken ct = default) =>
            Task.FromResult<ResolvedDownloadCandidate?>(null);
    }

    private sealed class SpyResumableDownloader : IResumableDownloader
    {
        private readonly TaskCompletionSource _tcs = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public int DownloadCalls { get; private set; }
        public Task WaitAsync() => _tcs.Task;

        public Task<OperationResult> DownloadAsync(CatalogItem item, string destinationPath, int threads, int minWatchdogKbps, int watchdogSeconds, IProgress<DownloadProgress>? progress = null, CancellationToken ct = default)
        {
            DownloadCalls++;
            _tcs.TrySetResult();
            return Task.FromResult(new OperationResult(true, "Spy Downloaded", new[] { destinationPath }, new[] { destinationPath }));
        }
    }

    private sealed class SpyOneClickWinPeService : IOneClickWinPeService
    {
        private readonly TaskCompletionSource _tcs = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public int EnterCalls { get; private set; }
        public bool LastDryRun { get; private set; }
        public OneClickWinPeRequest? LastRequest { get; private set; }
        public Task WaitAsync() => _tcs.Task;

        public Task<OperationPlan> PreviewEnterWinPeAsync(OneClickWinPeRequest request, CancellationToken ct = default) =>
            Task.FromResult(new OperationPlan("Spy OneClick PE", true, true, new[] { "bcdedit /bootsequence" }, Array.Empty<string>(), Array.Empty<string>(), true, null));

        public Task<OperationResult> EnterWinPeAsync(OneClickWinPeRequest request, bool dryRun, IProgress<OperationProgress>? progress = null, CancellationToken ct = default)
        {
            EnterCalls++;
            LastDryRun = dryRun;
            LastRequest = request;
            _tcs.TrySetResult();
            return Task.FromResult(new OperationResult(true, "Spy OneClick PE Ready", new[] { "bcdedit /bootsequence" }, Array.Empty<string>()));
        }
    }

    private sealed class SpyDriverBackupService(string backupDir) : IDriverBackupService
    {
        private readonly TaskCompletionSource _backupTcs = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _restoreTcs = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public int BackupCalls { get; private set; }
        public int RestoreCalls { get; private set; }
        public Task WaitBackupAsync() => _backupTcs.Task;
        public Task WaitRestoreAsync() => _restoreTcs.Task;

        public Task<DriverBackupSummary?> InspectLatestBackupAsync(string workingDirectory, CancellationToken ct = default) =>
            Task.FromResult<DriverBackupSummary?>(new DriverBackupSummary(backupDir, 1, 2048, DateTime.UtcNow, "Windows 11", "X64"));

        public Task<OperationPlan> PreviewBackupAsync(string destinationDir, CancellationToken ct = default) =>
            Task.FromResult(new OperationPlan("Spy Driver Backup", false, true, new[] { "dism /Export-Driver" }, new[] { destinationDir }, Array.Empty<string>(), true, null));

        public Task<OperationResult> BackupDriversAsync(string destinationDir, bool dryRun, IProgress<OperationProgress>? progress = null, CancellationToken ct = default)
        {
            BackupCalls++;
            _backupTcs.TrySetResult();
            return Task.FromResult(new OperationResult(true, "Spy Driver Backup OK", new[] { "dism /Export-Driver" }, Array.Empty<string>()));
        }

        public Task<OperationPlan> PreviewRestoreAsync(string sourceDriverDir, string? offlineTargetRoot = null, CancellationToken ct = default) =>
            Task.FromResult(new OperationPlan("Spy Driver Restore", false, true, new[] { "pnputil /add-driver" }, new[] { sourceDriverDir }, Array.Empty<string>(), true, null));

        public Task<OperationResult> RestoreDriversAsync(string sourceDriverDir, string? offlineTargetRoot, bool dryRun, IProgress<OperationProgress>? progress = null, CancellationToken ct = default)
        {
            RestoreCalls++;
            _restoreTcs.TrySetResult();
            return Task.FromResult(new OperationResult(true, "Spy Driver Restore OK", new[] { "pnputil /add-driver" }, Array.Empty<string>()));
        }
    }

    private sealed class SpySystemBackupService : ISystemBackupService
    {
        private readonly TaskCompletionSource _backupTcs = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _restoreTcs = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public int BackupCalls { get; private set; }
        public int RestoreCalls { get; private set; }
        public SystemBackupRequest? LastBackupRequest { get; private set; }
        public SystemRestoreRequest? LastRestoreRequest { get; private set; }
        public Task WaitBackupAsync() => _backupTcs.Task;
        public Task WaitRestoreAsync() => _restoreTcs.Task;

        public Task<OperationPlan> PreviewBackupAsync(SystemBackupRequest request, CancellationToken ct = default) =>
            Task.FromResult(new OperationPlan("Spy System Backup", false, true, new[] { "dism /Capture-Image" }, new[] { request.DestinationWimPath }, Array.Empty<string>(), true, null));

        public Task<OperationResult> BackupAsync(SystemBackupRequest request, bool dryRun, IProgress<OperationProgress>? progress = null, CancellationToken ct = default)
        {
            BackupCalls++;
            LastBackupRequest = request;
            _backupTcs.TrySetResult();
            return Task.FromResult(new OperationResult(true, "Spy System Backup OK", new[] { "dism /Capture-Image" }, Array.Empty<string>()));
        }

        public Task<OperationPlan> PreviewRestoreAsync(SystemRestoreRequest request, CancellationToken ct = default) =>
            Task.FromResult(new OperationPlan("Spy System Restore", true, true, new[] { "dism /Apply-Image" }, new[] { request.TargetPathOrVolume }, Array.Empty<string>(), true, null));

        public Task<OperationResult> RestoreAsync(SystemRestoreRequest request, bool dryRun, IProgress<OperationProgress>? progress = null, CancellationToken ct = default)
        {
            RestoreCalls++;
            LastRestoreRequest = request;
            _restoreTcs.TrySetResult();
            return Task.FromResult(new OperationResult(true, "Spy System Restore OK", new[] { "dism /Apply-Image" }, Array.Empty<string>()));
        }
    }
}
