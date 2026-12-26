extern alias JsySystem;

using System.IO;
using System.Windows;
using JsyOs.App.Services;
using JsyOs.App.ViewModels;
using JsyOs.App.Views;
using JsyOs.Core.Models;
using JsyOs.Core.Services;
using JsySystem::JsyOs.System.Native;
using JsySystem::JsyOs.System.Services;

namespace JsyOs.App;

public partial class App : Application
{
    protected override async void OnStartup(StartupEventArgs e)
    {
        // Enforce off-C: temporary directory before any child tools (dism, expand, wimlib, qemu) run.
        string tmpDir = Path.Combine(AppPaths.DefaultWorkspaceDir, "tmp");
        Directory.CreateDirectory(tmpDir);
        Environment.SetEnvironmentVariable("TEMP", tmpDir);
        Environment.SetEnvironmentVariable("TMP", tmpDir);

        base.OnStartup(e);

        var log = new FileLogService();
        log.Info("App", $"Starting JSYOS Studio... TEMP/TMP={tmpDir}");

        DispatcherUnhandledException += (_, args) =>
        {
            log.Error("App", "Unhandled UI exception.", args.Exception);
            MessageBox.Show(
                $"发生未处理异常：{args.Exception.Message}\n详情已写入日志：{log.CurrentLogPath}",
                "JSYOS Studio 错误",
                MessageBoxButton.OK,
                MessageBoxImage.Error);
            args.Handled = true;
        };

        var settingsService = new SettingsService(log: log);
        var settings = await settingsService.LoadAsync();
        ThemeManager.ApplyTheme(settings.UiTheme, settings.UseMicaBackdrop);

        var runner = new ProcessRunner(log);
        var subscriptionService = new MirrorSubscriptionService(log: log);
        var speedProber = new MirrorSpeedProber(log: log);
        var downloader = new ResumableDownloader(log: log, speedProber: speedProber);
        var mctResolver = new MctProductsXmlResolver(log: log, processRunner: runner);
        var msIsoResolver = new MicrosoftIsoApiResolver(log: log);
        var uupResolver = new UupDumpResolver(log: log);
        var onlineImageResolver = new OnlineImageResolver(mctResolver, msIsoResolver, uupResolver, log);
        var catalogService = new CatalogService(log: log, subscriptionService: subscriptionService, onlineResolver: onlineImageResolver);
        var externalToolManager = new ExternalToolManager(settingsService, runner, log);
        var aria2Engine = new Aria2DownloadEngine(externalToolManager, runner, log);

        var hardwareInspector = new HardwareInspector(runner, log);
        var diskInspector = new DiskInspector(runner, log);
        var bcdService = new BcdService(runner, log);
        var winPeService = new WinPeService(runner, bcdService, log);
        var winPeAcquisitionService = new WinPeAcquisitionService(catalogService, downloader, runner, log);
        var diskGuidResolver = new DiskGuidResolver(log);
        var wimImagingEngine = new WimImagingEngine(runner, log, externalToolManager);
        var winPePatcherService = new WinPePatcherService(runner, log, externalToolManager);
        var powerService = new PowerService(runner, log);
        var oneClickWinPeService = new OneClickWinPeService(winPeAcquisitionService, winPePatcherService, winPeService, powerService, log);
        var driverBackupService = new DriverBackupService(runner, log);
        var offlineWindowsPatcher = new OfflineWindowsPatcher(runner, log);
        var bootControlService = new BootControlService(runner, bcdService, powerService, log, hardwareInspector);
        var vhdxBootService = new VhdxBootService(runner, diskInspector, bcdService, wimImagingEngine, log);
        var preflightService = new PreflightDiagnosticsService(hardwareInspector, diskInspector, log, diskGuidResolver, wimImagingEngine);
        var imageDeployService = new ImageDeployService(
            runner,
            winPeService,
            log,
            bcdService,
            wimImagingEngine,
            diskGuidResolver,
            preflightService,
            diskInspector,
            driverBackupService,
            offlineWindowsPatcher);
        var usbCreatorService = new UsbCreatorService(runner, diskInspector, imageDeployService, log);
        var qemuPreviewService = new QemuPreviewService(externalToolManager, settingsService, log);
        var systemBackupService = new SystemBackupService(runner, winPeService, log, diskGuidResolver);
        var userDataBackupService = new UserDataBackupService(log);
        var autoModeService = new AutoModeService(
            diskInspector,
            winPeService,
            imageDeployService,
            imageDeployService,
            usbCreatorService,
            userDataBackupService,
            log,
            oneClickWinPeService,
            driverBackupService,
            offlineWindowsPatcher);

        var dialogService = new DialogService();
        var ctx = new AppContextService(log, settingsService, dialogService)
        {
            IsAdmin = Win32Interop.IsAdministrator()
        };

        var dashboardVm = new DashboardViewModel(
            ctx,
            hardwareInspector,
            diskInspector,
            bcdService,
            winPeService,
            preflightService,
            bootControlService);

        var winPeVm = new WinPeViewModel(
            ctx,
            winPeService,
            bcdService,
            winPeAcquisitionService,
            winPePatcherService,
            diskGuidResolver,
            oneClickWinPeService);

        var osReinstallVm = new OsReinstallViewModel(
            ctx,
            catalogService,
            downloader,
            imageDeployService,
            mctResolver,
            msIsoResolver,
            uupResolver,
            speedProber,
            subscriptionService,
            aria2Engine,
            imageDeployService,
            vhdxBootService,
            preflightService,
            onlineImageResolver);

        var usbCreatorVm = new UsbCreatorViewModel(
            ctx,
            diskInspector,
            winPeService,
            usbCreatorService,
            qemuPreviewService);

        var systemBackupVm = new SystemBackupViewModel(ctx, systemBackupService, imageDeployService, diskGuidResolver);
        var userDataBackupVm = new UserDataBackupViewModel(ctx, userDataBackupService);
        var settingsVm = new SettingsViewModel(ctx, externalToolManager);
        var autoModeVm = new AutoModeViewModel(
            ctx,
            autoModeService,
            imageDeployService,
            onSwitchToFullMode: null,
            onlineImageResolver: onlineImageResolver,
            downloader: downloader,
            oneClickWinPeService: oneClickWinPeService,
            driverBackupService: driverBackupService,
            offlinePatcher: offlineWindowsPatcher,
            userDataBackupService: userDataBackupService,
            systemBackupService: systemBackupService,
            hardwareInspector: hardwareInspector);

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

        var mainWindow = new MainWindow(mainVm);
        MainWindow = mainWindow;
        mainWindow.Show();
    }
}
