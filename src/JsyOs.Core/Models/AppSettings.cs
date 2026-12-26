namespace JsyOs.Core.Models;

public sealed class AppSettings
{
    public string WorkingDirectory { get; set; } = Path.Combine(AppPaths.DefaultWorkspaceDir);
    public string DownloadDirectory { get; set; } = Path.Combine(AppPaths.DefaultWorkspaceDir, "downloads");
    public string SystemBackupDirectory { get; set; } = Path.Combine(AppPaths.DefaultWorkspaceDir, "system_backups");
    public string UserBackupDirectory { get; set; } = Path.Combine(AppPaths.DefaultWorkspaceDir, "user_backups");
    public string CustomPeWimPath { get; set; } = "";
    public string CustomBootSdiPath { get; set; } = "";
    public string BcdMenuLabel { get; set; } = "JSYOS WinPE 维护系统";
    public int BcdTimeoutSeconds { get; set; } = 10;
    public BcdBootMode BcdBootMode { get; set; } = BcdBootMode.AddLast;
    public bool UseCustomBcdGuids { get; set; } = false;
    public string CustomLoaderGuid { get; set; } = "{0db61bc1-4b2f-4c2e-b2c2-282841c096b4}";
    public string CustomSdiGuid { get; set; } = "{97f54654-9745-4b9c-aeab-907558fe1510}";
    public bool ExportDriversBeforeReinstall { get; set; } = true;
    public bool InjectUnattendXml { get; set; } = true;
    public bool InjectWin7NvmeUsb3 { get; set; } = false;
    public bool AutoUnlockBitLocker { get; set; } = false;
    public int DownloadThreads { get; set; } = 8;
    public int SpeedWatchdogMinKbps { get; set; } = 512;
    public int WatchdogTimeoutSeconds { get; set; } = 20;
    public string CatalogUrl { get; set; } = "";
    public BackupCompression BackupCompression { get; set; } = BackupCompression.Fast;
    public bool OverwriteExistingOnBackupRestore { get; set; } = true;
    public List<string> ExtraUserBackupPaths { get; set; } = new();
    public UiTheme UiTheme { get; set; } = UiTheme.Dark;
    public AppMode PreferredMode { get; set; } = AppMode.Full;
    public bool UseMicaBackdrop { get; set; } = true;
    public bool DryRunMode { get; set; } = false;
    public DownloadEngineKind PreferredDownloadEngine { get; set; } = DownloadEngineKind.BuiltInSwarm;
    public string Aria2Path { get; set; } = "";
    public string WimlibPath { get; set; } = "";
    public string QemuPath { get; set; } = "";
    public string OvmfCodePath { get; set; } = "";
    public string LastVhdxPath { get; set; } = Path.Combine(AppPaths.DefaultWorkspaceDir, "vhdx", "Windows11.vhdx");
    public UnattendOptions DefaultUnattend { get; set; } = new();
}
