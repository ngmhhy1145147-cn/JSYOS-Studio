using System.Text;
using System.Text.Json;
using JsyOs.Core.Abstractions;
using JsyOs.Core.Models;
using JsyOs.System.Services;
using Xunit;

namespace JsyOs.Tests.Unit;

public sealed class DriverBackupAndOfflinePatcherTests
{
    [Fact]
    public async Task DriverBackupService_BackupInspectAndRestore_LiveAndOffline_WorkCleanly()
    {
        using var scope = new TempTestScope(nameof(DriverBackupService_BackupInspectAndRestore_LiveAndOffline_WorkCleanly));
        string driverRoot = scope.SubPath("workspace", "driverbackup");
        string destDir = Path.Combine(driverRoot, "win_26100_X64");
        string offlineTarget = scope.SubPath("offline_win");
        Directory.CreateDirectory(offlineTarget);

        var runner = new RecordingProcessRunner((exe, args) =>
        {
            if (exe.Equals("dism.exe", StringComparison.OrdinalIgnoreCase) &&
                args.Contains("/Export-Driver", StringComparison.OrdinalIgnoreCase))
            {
                Directory.CreateDirectory(destDir);
                string pkgDir = Path.Combine(destDir, "netcard.inf_amd64_1234");
                Directory.CreateDirectory(pkgDir);
                File.WriteAllText(Path.Combine(pkgDir, "netcard.inf"), "[Version]\r\nSignature=\"$WINDOWS NT$\"\r\n");
                File.WriteAllBytes(Path.Combine(pkgDir, "netcard.sys"), new byte[1024]);
            }

            return new ProcessResult(0, "Operation completed successfully.", string.Empty);
        });

        var svc = new DriverBackupService(runner, scope.Log);

        // No backup yet
        Assert.Null(await svc.InspectLatestBackupAsync(scope.SubPath("workspace")));

        // Dry-run backup
        OperationPlan backupPlan = await svc.PreviewBackupAsync(destDir);
        Assert.True(backupPlan.CanExecute);
        Assert.Contains(backupPlan.PlannedCommands, c => c.Contains("/Online /Export-Driver", StringComparison.OrdinalIgnoreCase));

        OperationResult backupDry = await svc.BackupDriversAsync(destDir, dryRun: true);
        Assert.True(backupDry.Success);
        Assert.Empty(runner.Commands);

        // Live mocked backup creates driver files, manifest, and latest.json
        OperationResult backupLive = await svc.BackupDriversAsync(destDir, dryRun: false);
        Assert.True(backupLive.Success, backupLive.ErrorDetail);
        Assert.Contains(runner.Commands, c => c.Contains("dism.exe", StringComparison.OrdinalIgnoreCase) && c.Contains("/Export-Driver", StringComparison.OrdinalIgnoreCase));
        Assert.True(File.Exists(Path.Combine(destDir, "driver_backup_manifest.json")));
        Assert.True(File.Exists(Path.Combine(driverRoot, "latest.json")));

        // InspectLatestBackupAsync finds it from either workspace root or driverbackup root
        DriverBackupSummary? summary = await svc.InspectLatestBackupAsync(scope.SubPath("workspace"));
        Assert.NotNull(summary);
        Assert.Equal(1, summary!.InfCount);
        Assert.True(summary.TotalBytes >= 1024);

        // Dry-run restore (online & offline)
        OperationPlan onlineRestorePlan = await svc.PreviewRestoreAsync(destDir, offlineTargetRoot: null);
        Assert.True(onlineRestorePlan.CanExecute);
        Assert.Contains(onlineRestorePlan.PlannedCommands, c => c.Contains("pnputil.exe /add-driver", StringComparison.OrdinalIgnoreCase));

        OperationPlan offlineRestorePlan = await svc.PreviewRestoreAsync(destDir, offlineTargetRoot: offlineTarget);
        Assert.True(offlineRestorePlan.CanExecute);
        Assert.Contains(offlineRestorePlan.PlannedCommands, c => c.Contains($"/Image:\"{offlineTarget}\" /Add-Driver /Driver:\"{destDir}\" /Recurse", StringComparison.OrdinalIgnoreCase));

        runner.Commands.Clear();
        OperationResult restoreDry = await svc.RestoreDriversAsync(destDir, offlineTarget, dryRun: true);
        Assert.True(restoreDry.Success);
        Assert.Empty(runner.Commands);

        // Live restore invokes pnputil.exe
        OperationResult restoreOnline = await svc.RestoreDriversAsync(destDir, offlineTargetRoot: null, dryRun: false);
        Assert.True(restoreOnline.Success, restoreOnline.ErrorDetail);
        Assert.Contains(runner.Commands, c => c.Contains("pnputil.exe /add-driver", StringComparison.OrdinalIgnoreCase) && c.Contains("/subdirs /install", StringComparison.OrdinalIgnoreCase));

        // Offline restore invokes dism.exe /Image:... /Add-Driver ... /Recurse
        runner.Commands.Clear();
        OperationResult restoreOffline = await svc.RestoreDriversAsync(destDir, offlineTargetRoot: offlineTarget, dryRun: false);
        Assert.True(restoreOffline.Success, restoreOffline.ErrorDetail);
        Assert.Contains(runner.Commands, c => c.Contains("dism.exe", StringComparison.OrdinalIgnoreCase) && c.Contains($"/Image:\"{offlineTarget}\"", StringComparison.OrdinalIgnoreCase) && c.Contains("/Add-Driver", StringComparison.OrdinalIgnoreCase));

        // Empty folder blocks restore cleanly
        string emptyDir = scope.SubPath("empty_drv");
        Directory.CreateDirectory(emptyDir);
        OperationPlan emptyPlan = await svc.PreviewRestoreAsync(emptyDir);
        Assert.False(emptyPlan.CanExecute);
    }

    [Fact]
    public async Task OfflineWindowsPatcher_BlocksLiveSystemDrive_SupportsDryRun_AndPatchesHivesAndWifi()
    {
        using var scope = new TempTestScope(nameof(OfflineWindowsPatcher_BlocksLiveSystemDrive_SupportsDryRun_AndPatchesHivesAndWifi));
        string wifiDir = scope.SubPath("wifibackup");
        string offlineTarget = scope.SubPath("offline_os");
        Directory.CreateDirectory(Path.Combine(offlineTarget, "Windows", "System32", "config"));
        Directory.CreateDirectory(Path.Combine(offlineTarget, "Users", "Default"));

        // Create dummy hive files so PatchHiveAsync exercises reg load / add / unload
        await File.WriteAllBytesAsync(Path.Combine(offlineTarget, "Windows", "System32", "config", "SOFTWARE"), new byte[] { 1, 2, 3 });
        await File.WriteAllBytesAsync(Path.Combine(offlineTarget, "Windows", "System32", "config", "SYSTEM"), new byte[] { 1, 2, 3 });
        await File.WriteAllBytesAsync(Path.Combine(offlineTarget, "Users", "Default", "NTUSER.DAT"), new byte[] { 1, 2, 3 });

        var runner = new RecordingProcessRunner((exe, args) =>
        {
            if (exe.Equals("netsh.exe", StringComparison.OrdinalIgnoreCase) && args.Contains("export profile", StringComparison.OrdinalIgnoreCase))
            {
                Directory.CreateDirectory(wifiDir);
                File.WriteAllText(Path.Combine(wifiDir, "WiFi-Home.xml"), "<WLANProfile><name>Home</name></WLANProfile>");
            }
            return new ProcessResult(0, "OK", string.Empty);
        });

        var patcher = new OfflineWindowsPatcher(runner, scope.Log);

        // 1. ExportWifiProfilesAsync dryRun vs live
        OperationResult wifiDry = await patcher.ExportWifiProfilesAsync(wifiDir, dryRun: true);
        Assert.True(wifiDry.Success);
        Assert.Empty(runner.Commands);
        Assert.Contains(wifiDry.ExecutedCommands, c => c.Contains("netsh.exe wlan export profile key=clear", StringComparison.OrdinalIgnoreCase));

        OperationResult wifiLive = await patcher.ExportWifiProfilesAsync(wifiDir, dryRun: false);
        Assert.True(wifiLive.Success);
        Assert.Contains(runner.Commands, c => c.Contains("netsh.exe wlan export profile key=clear", StringComparison.OrdinalIgnoreCase));
        Assert.True(File.Exists(Path.Combine(wifiDir, "WiFi-Home.xml")));

        // 2. Live system drive guard blocks patching C:\ outside WinPE
        string sysRoot = Path.GetPathRoot(Environment.SystemDirectory) ?? @"C:\";
        var liveReq = new OfflineOobePatchRequest(sysRoot, new UnattendOptions(SkipOobeStraightToDesktop: true));
        OperationResult blockedLive = await patcher.ApplyOfflinePatchesAsync(liveReq, dryRun: true);
        Assert.False(blockedLive.Success);
        Assert.Contains("安全拦截", blockedLive.Summary, StringComparison.Ordinal);

        // 3. Dry-run offline patch verifies planned commands without touching disk or reg.exe
        var opts = new UnattendOptions(
            BypassWin11Requirements: true,
            SkipMicrosoftAccountAndForceLocalAdmin: true,
            AutoLogonAdmin: true,
            DisableTelemetry: true,
            RemoveBloatware: true,
            SkipOobeStraightToDesktop: true,
            ClassicContextMenu: true,
            DisableDefender: true,
            PreserveWifiProfiles: true);
        var patchReq = new OfflineOobePatchRequest(offlineTarget, opts, wifiDir);

        runner.Commands.Clear();
        OperationResult patchDry = await patcher.ApplyOfflinePatchesAsync(patchReq, dryRun: true);
        Assert.True(patchDry.Success, patchDry.ErrorDetail);
        Assert.Empty(runner.Commands);
        Assert.Contains(patchDry.ExecutedCommands, c => c.Contains("unattend.xml", StringComparison.OrdinalIgnoreCase));
        Assert.Contains(patchDry.ExecutedCommands, c => c.Contains("JSYOS_OFFLINE_SW", StringComparison.Ordinal));
        Assert.Contains(patchDry.ExecutedCommands, c => c.Contains("JSYOS_OFFLINE_SYS", StringComparison.Ordinal));
        Assert.Contains(patchDry.ExecutedCommands, c => c.Contains("JSYOS_OFFLINE_DEFUSER", StringComparison.Ordinal));

        // 4. Live mocked execution writes unattend.xml, copies WiFi XML, and loads/updates/unloads all 3 hives
        OperationResult patchLive = await patcher.ApplyOfflinePatchesAsync(patchReq, dryRun: false);
        Assert.True(patchLive.Success, patchLive.ErrorDetail);

        string unattendOut = Path.Combine(offlineTarget, "Windows", "Panther", "unattend.xml");
        Assert.True(File.Exists(unattendOut));
        string unattendXml = await File.ReadAllTextAsync(unattendOut, Encoding.UTF8);
        Assert.Contains("<HideWirelessSetupInOOBE>true</HideWirelessSetupInOOBE>", unattendXml, StringComparison.Ordinal);
        Assert.True(File.Exists(Path.Combine(offlineTarget, "Windows", "Temp", "JsyOsWifiProfiles", "WiFi-Home.xml")));

        Assert.Contains(runner.Commands, c => c.StartsWith("reg.exe load HKLM\\JSYOS_OFFLINE_SW_", StringComparison.Ordinal));
        Assert.Contains(runner.Commands, c => c.Contains("BypassNRO", StringComparison.Ordinal));
        Assert.Contains(runner.Commands, c => c.Contains("DisableAntiSpyware", StringComparison.Ordinal));
        Assert.Contains(runner.Commands, c => c.StartsWith("reg.exe unload HKLM\\JSYOS_OFFLINE_SW_", StringComparison.Ordinal));

        Assert.Contains(runner.Commands, c => c.StartsWith("reg.exe load HKLM\\JSYOS_OFFLINE_SYS_", StringComparison.Ordinal));
        Assert.Contains(runner.Commands, c => c.Contains("BypassTPMCheck", StringComparison.Ordinal));
        Assert.Contains(runner.Commands, c => c.Contains("AllowUpgradesWithUnsupportedTPMOrCPU", StringComparison.Ordinal));
        Assert.Contains(runner.Commands, c => c.StartsWith("reg.exe unload HKLM\\JSYOS_OFFLINE_SYS_", StringComparison.Ordinal));

        Assert.Contains(runner.Commands, c => c.StartsWith("reg.exe load HKLM\\JSYOS_OFFLINE_DEFUSER_", StringComparison.Ordinal));
        Assert.Contains(runner.Commands, c => c.Contains("{86ca1aa0-34aa-4e8b-a509-50c905bae2a2}", StringComparison.OrdinalIgnoreCase));
        Assert.Contains(runner.Commands, c => c.StartsWith("reg.exe unload HKLM\\JSYOS_OFFLINE_DEFUSER_", StringComparison.Ordinal));
    }

    [Fact]
    public async Task SystemBackupService_OfflineWinPeHandoff_EmitsJsyOsPeTaskJsonForBackupAndRestore()
    {
        using var scope = new TempTestScope(nameof(SystemBackupService_OfflineWinPeHandoff_EmitsJsyOsPeTaskJsonForBackupAndRestore));

        string workDir = scope.SubPath("work");
        var runner = new RecordingProcessRunner((_, _) => new ProcessResult(0, string.Empty, string.Empty));
        var winPe = new WinPeService(runner, new BcdService(runner, scope.Log), scope.Log);
        var stubGuids = new StubDiskGuidResolver();
        var backupSvc = new SystemBackupService(runner, winPe, scope.Log, stubGuids);

        // 1. Offline backup handoff emits jsyos_pe_task.json with Mode="backup" & BackupDestination* fields
        var backupReq = new SystemBackupRequest(
            SourcePathOrVolume: @"C:\",
            DestinationWimPath: @"D:\backups\win11_sys.wim",
            ImageName: "Win11_System_Backup",
            Compression: BackupCompression.Max,
            UseWinPeOfflineHandoff: true,
            WorkingDirectory: workDir);

        OperationResult backupRes = await backupSvc.BackupAsync(backupReq, dryRun: false);
        Assert.True(backupRes.Success, backupRes.ErrorDetail);
        string peTaskPath = Path.Combine(workDir, "jsyos_pe_task.json");
        Assert.True(File.Exists(peTaskPath));

        string backupJson = await File.ReadAllTextAsync(peTaskPath, Encoding.UTF8);
        PeTaskManifest? backupManifest = JsonSerializer.Deserialize<PeTaskManifest>(backupJson, new JsonSerializerOptions
        {
            PropertyNameCaseInsensitive = true
        });
        Assert.NotNull(backupManifest);
        Assert.Equal("backup", backupManifest!.Mode);
        Assert.Equal("{11111111-1111-1111-1111-111111111111}", backupManifest.TargetDiskGuid);
        Assert.Equal("{22222222-2222-2222-2222-222222222222}", backupManifest.TargetPartitionGuid);
        Assert.Equal("{11111111-1111-1111-1111-111111111111}", backupManifest.BackupDestinationDiskGuid);
        Assert.Equal("{33333333-3333-3333-3333-333333333333}", backupManifest.BackupDestinationPartitionGuid);
        Assert.Equal(@"\backups\win11_sys.wim", backupManifest.BackupDestinationRelativePath);
        Assert.Equal("max", backupManifest.BackupCompression);
        Assert.Equal("Win11_System_Backup", backupManifest.BackupImageName);

        // 2. Offline restore handoff emits jsyos_pe_task.json with Mode="restore"
        string dummyWim = scope.SubPath("restore_src.wim");
        await File.WriteAllBytesAsync(dummyWim, new byte[] { 0x4D, 0x53, 0x57, 0x49, 0x4D });
        string restoreWork = scope.SubPath("work_restore");

        var restoreReq = new SystemRestoreRequest(
            SourceImagePath: dummyWim,
            ImageIndex: 1,
            TargetPathOrVolume: @"C:\",
            UseWinPeOfflineHandoff: true,
            WorkingDirectory: restoreWork);

        OperationResult restoreRes = await backupSvc.RestoreAsync(restoreReq, dryRun: false);
        Assert.True(restoreRes.Success, restoreRes.ErrorDetail);
        string restoreTaskPath = Path.Combine(restoreWork, "jsyos_pe_task.json");
        Assert.True(File.Exists(restoreTaskPath));

        string restoreJson = await File.ReadAllTextAsync(restoreTaskPath, Encoding.UTF8);
        PeTaskManifest? restoreManifest = JsonSerializer.Deserialize<PeTaskManifest>(restoreJson, new JsonSerializerOptions
        {
            PropertyNameCaseInsensitive = true
        });
        Assert.NotNull(restoreManifest);
        Assert.Equal("restore", restoreManifest!.Mode);
        Assert.Equal("{11111111-1111-1111-1111-111111111111}", restoreManifest.TargetDiskGuid);
        Assert.Equal("{22222222-2222-2222-2222-222222222222}", restoreManifest.TargetPartitionGuid);
        Assert.Equal("UEFI", restoreManifest.BootRepairMode);
        Assert.Equal("{44444444-4444-4444-4444-444444444444}", restoreManifest.EspPartitionGuid);
    }

    private sealed class RecordingProcessRunner(Func<string, string, ProcessResult> handler) : IProcessRunner
    {
        public List<string> Commands { get; } = new();

        public Task<ProcessResult> RunAsync(
            string fileName,
            string arguments,
            string? workingDirectory = null,
            bool useOemCodePage = false,
            IProgress<string>? lineOutput = null,
            CancellationToken ct = default)
        {
            Commands.Add($"{fileName} {arguments}");
            return Task.FromResult(handler(fileName, arguments));
        }
    }

    private sealed class StubDiskGuidResolver : IDiskGuidResolver
    {
        private static readonly IReadOnlyList<DiskPartitionGuidInfo> Parts = new[]
        {
            new DiskPartitionGuidInfo(0, 1, "", @"\\?\Volume{00000000-0000-0000-0000-000000000001}\", PartitionStyle.Gpt, "{11111111-1111-1111-1111-111111111111}", "{44444444-4444-4444-4444-444444444444}", 0, 1048576, 100 << 20, "{c12a7328-f81f-11d2-ba4b-00a0c93ec93b}"),
            new DiskPartitionGuidInfo(0, 2, "C:", @"\\?\Volume{00000000-0000-0000-0000-000000000002}\", PartitionStyle.Gpt, "{11111111-1111-1111-1111-111111111111}", "{22222222-2222-2222-2222-222222222222}", 0, 105 << 20, 200L << 30, "{ebd0a0a2-b9e5-4433-87c0-68b6b72699c7}"),
            new DiskPartitionGuidInfo(0, 3, "D:", @"\\?\Volume{00000000-0000-0000-0000-000000000003}\", PartitionStyle.Gpt, "{11111111-1111-1111-1111-111111111111}", "{33333333-3333-3333-3333-333333333333}", 0, 201L << 30, 200L << 30, "{ebd0a0a2-b9e5-4433-87c0-68b6b72699c7}")
        };

        public Task<IReadOnlyList<DiskPartitionGuidInfo>> GetAllPartitionGuidsAsync(CancellationToken ct = default) =>
            Task.FromResult(Parts);

        public Task<DiskPartitionGuidInfo?> ResolveByDriveLetterAsync(string driveLetterOrRoot, CancellationToken ct = default) =>
            Task.FromResult(Parts.FirstOrDefault(p => p.DriveLetter.Equals(driveLetterOrRoot.TrimEnd('\\'), StringComparison.OrdinalIgnoreCase)));
    }
}
