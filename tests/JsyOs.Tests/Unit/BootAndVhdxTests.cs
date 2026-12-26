using JsyOs.Core.Abstractions;
using JsyOs.Core.Models;
using JsyOs.System.Services;
using Xunit;

namespace JsyOs.Tests.Unit;

public sealed class BootAndVhdxTests
{
    [Fact]
    public async Task PowerService_RebootNowAsync_InvokesExpectedShutdownArguments()
    {
        using var scope = new TempTestScope(nameof(PowerService_RebootNowAsync_InvokesExpectedShutdownArguments));
        var runner = new FakeProcessRunner((_, _) => new ProcessResult(0, string.Empty, string.Empty));
        var power = new PowerService(runner, scope.Log);

        ProcessResult fwRes = await power.RebootNowAsync(toUefiFirmware: true);
        Assert.Equal(0, fwRes.ExitCode);
        Assert.Contains(runner.Calls, c => c.FileName == "shutdown.exe" && c.Args == "/r /fw /t 0");

        ProcessResult normalRes = await power.RebootNowAsync(toUefiFirmware: false);
        Assert.Equal(0, normalRes.ExitCode);
        Assert.Contains(runner.Calls, c => c.FileName == "shutdown.exe" && c.Args == "/r /t 0");
    }

    [Fact]
    public async Task BootControlService_RebootToEntryAsync_ValidatesGuidBlocksBootmgrAndHonorsDryRun()
    {
        using var scope = new TempTestScope(nameof(BootControlService_RebootToEntryAsync_ValidatesGuidBlocksBootmgrAndHonorsDryRun));
        string validGuid = "{11111111-2222-3333-4444-555555555555}";

        var snapshot = new BcdStoreSnapshot(
            StorePath: null,
            BootManagerDefault: "{current}",
            BootManagerTimeout: 10,
            DisplayOrder: new[] { "{current}", validGuid },
            BootSequence: Array.Empty<string>(),
            Entries: new[]
            {
                new BcdEntry("{bootmgr}", "Windows Boot Manager", "Boot Manager", "", "", "", "", "", false, true, null),
                new BcdEntry(validGuid, "Windows Boot Loader", "Target OS", "partition=D:", "partition=D:", @"\Windows\system32\winload.efi", "", "", false, true, null)
            });

        var bcd = new FakeBcdService(snapshot);
        var runner = new FakeProcessRunner((_, _) => new ProcessResult(0, string.Empty, string.Empty));
        var power = new FakePowerService();
        var svc = new BootControlService(runner, bcd, power, scope.Log);

        // 1. Block {bootmgr}
        OperationResult bootmgrRes = await svc.RebootToEntryAsync("{bootmgr}", dryRun: true);
        Assert.False(bootmgrRes.Success);
        Assert.Empty(runner.Calls);
        Assert.Equal(0, power.CallCount);

        // 2. Block invalid GUID
        OperationResult badGuidRes = await svc.RebootToEntryAsync("not-a-guid", dryRun: true);
        Assert.False(badGuidRes.Success);

        // 3. Block missing GUID
        OperationResult missingRes = await svc.RebootToEntryAsync("{aaaaaaaa-bbbb-cccc-dddd-eeeeeeeeeeee}", dryRun: false);
        Assert.False(missingRes.Success);
        Assert.Empty(runner.Calls);
        Assert.Equal(0, power.CallCount);

        // 4. Dry-run succeeds with planned commands and zero side effects
        OperationResult dryRes = await svc.RebootToEntryAsync(validGuid, dryRun: true);
        Assert.True(dryRes.Success);
        Assert.Contains(dryRes.ExecutedCommands, c => c.Contains($"/bootsequence {validGuid}", StringComparison.OrdinalIgnoreCase));
        Assert.Empty(runner.Calls);
        Assert.Equal(0, power.CallCount);

        // 5. Real execution invokes bcdedit /bootsequence then IPowerService.RebootNowAsync(false)
        OperationResult liveRes = await svc.RebootToEntryAsync(validGuid, dryRun: false);
        Assert.True(liveRes.Success, liveRes.ErrorDetail);
        Assert.Contains(runner.Calls, c => c.FileName == "bcdedit.exe" && c.Args == $"/bootsequence {validGuid}");
        Assert.Equal(1, power.CallCount);
        Assert.False(power.LastToUefiFirmware);
    }

    [Fact]
    public async Task BootControlService_RebootToFirmwareAsync_BlocksLegacyBios_AndExecutesOnUefi()
    {
        using var scope = new TempTestScope(nameof(BootControlService_RebootToFirmwareAsync_BlocksLegacyBios_AndExecutesOnUefi));
        var runner = new FakeProcessRunner((_, _) => new ProcessResult(0, string.Empty, string.Empty));
        var bcd = new FakeBcdService(new BcdStoreSnapshot(null, "{current}", 10, Array.Empty<string>(), Array.Empty<string>(), Array.Empty<BcdEntry>()));

        // 1. Legacy BIOS -> blocked cleanly
        var biosPower = new FakePowerService();
        var biosSvc = new BootControlService(runner, bcd, biosPower, scope.Log, new FakeHardwareInspector(FirmwareMode.LegacyBios));
        OperationPlan biosPlan = await biosSvc.PreviewRebootToFirmwareAsync();
        Assert.False(biosPlan.CanExecute);
        OperationResult biosRes = await biosSvc.RebootToFirmwareAsync(dryRun: false);
        Assert.False(biosRes.Success);
        Assert.Equal(0, biosPower.CallCount);

        // 2. UEFI dryRun -> planned /fw without rebooting
        var uefiPower = new FakePowerService();
        var uefiSvc = new BootControlService(runner, bcd, uefiPower, scope.Log, new FakeHardwareInspector(FirmwareMode.Uefi));
        OperationResult uefiDry = await uefiSvc.RebootToFirmwareAsync(dryRun: true);
        Assert.True(uefiDry.Success);
        Assert.Contains(uefiDry.ExecutedCommands, c => c.Contains("/r /fw /t 0", StringComparison.OrdinalIgnoreCase));
        Assert.Equal(0, uefiPower.CallCount);

        // 3. UEFI live -> calls RebootNowAsync(true)
        OperationResult uefiLive = await uefiSvc.RebootToFirmwareAsync(dryRun: false);
        Assert.True(uefiLive.Success);
        Assert.Equal(1, uefiPower.CallCount);
        Assert.True(uefiPower.LastToUefiFirmware);
    }

    [Fact]
    public async Task VhdxBootService_DiscoverAndPreviewInstall_EnforcesGptNtfsSpaceAndExistingFile()
    {
        using var scope = new TempTestScope(nameof(VhdxBootService_DiscoverAndPreviewInstall_EnforcesGptNtfsSpaceAndExistingFile));
        string existingVhdx = scope.SubPath("existing.vhdx");
        await File.WriteAllBytesAsync(existingVhdx, new byte[] { 1, 2, 3, 4 });

        string missingVhdx = scope.SubPath("win11_native.vhdx");
        string sourceWim = scope.SubPath("install.wim");
        await File.WriteAllBytesAsync(sourceWim, new byte[] { 1, 2, 3, 4 });

        string rootDrive = Path.GetPathRoot(scope.RootDir)!.TrimEnd('\\');
        var bcdSnap = new BcdStoreSnapshot(
            null,
            "{current}",
            10,
            new[] { "{current}", "{22222222-3333-4444-5555-666666666666}" },
            Array.Empty<string>(),
            new[]
            {
                new BcdEntry("{22222222-3333-4444-5555-666666666666}", "Windows Boot Loader", "VHDX Win11", $"vhd=[{rootDrive}]\\{Path.GetRelativePath(rootDrive + "\\", existingVhdx)}", $"vhd=[{rootDrive}]\\{Path.GetRelativePath(rootDrive + "\\", existingVhdx)}", @"\Windows\system32\winload.efi", "", "", false, true, existingVhdx)
            });

        var runner = new FakeProcessRunner((_, _) => new ProcessResult(0, string.Empty, string.Empty));
        var bcd = new FakeBcdService(bcdSnap);
        var wim = new FakeWimEngine();

        // Discover VHDX entries
        var discoverSvc = new VhdxBootService(runner, CreateDisks(rootDrive, PartitionStyle.Gpt, "NTFS", 100L << 30), bcd, wim, scope.Log);
        IReadOnlyList<VhdxEntryInfo> found = await discoverSvc.DiscoverVhdxBootEntriesAsync();
        Assert.Single(found);
        Assert.Equal("{22222222-3333-4444-5555-666666666666}", found[0].BcdGuid);
        Assert.True(found[0].FileExists);

        // 1. Existing VHDX blocked
        var existingPlan = await discoverSvc.PreviewInstallAsync(new VhdxInstallRequest(existingVhdx, 40, sourceWim, 1, "Win11 VHDX"));
        Assert.False(existingPlan.CanExecute);

        // 2. MBR disk blocked
        var mbrSvc = new VhdxBootService(runner, CreateDisks(rootDrive, PartitionStyle.Mbr, "NTFS", 100L << 30), bcd, wim, scope.Log);
        var mbrPlan = await mbrSvc.PreviewInstallAsync(new VhdxInstallRequest(missingVhdx, 40, sourceWim, 1, "Win11 VHDX"));
        Assert.False(mbrPlan.CanExecute);

        // 3. Non-NTFS blocked
        var exfatSvc = new VhdxBootService(runner, CreateDisks(rootDrive, PartitionStyle.Gpt, "exFAT", 100L << 30), bcd, wim, scope.Log);
        var exfatPlan = await exfatSvc.PreviewInstallAsync(new VhdxInstallRequest(missingVhdx, 40, sourceWim, 1, "Win11 VHDX"));
        Assert.False(exfatPlan.CanExecute);

        // 4. Insufficient free space blocked
        var lowSpaceSvc = new VhdxBootService(runner, CreateDisks(rootDrive, PartitionStyle.Gpt, "NTFS", 2L << 30), bcd, wim, scope.Log);
        var lowSpacePlan = await lowSpaceSvc.PreviewInstallAsync(new VhdxInstallRequest(missingVhdx, 40, sourceWim, 1, "Win11 VHDX"));
        Assert.False(lowSpacePlan.CanExecute);

        // 5. Valid GPT + NTFS + free space plans expandable VHDX + /d preservation + detach
        var validPlan = await discoverSvc.PreviewInstallAsync(new VhdxInstallRequest(missingVhdx, 40, sourceWim, 1, "Win11 VHDX", SetOneTimeBootSequence: true));
        Assert.True(validPlan.CanExecute, validPlan.BlockingReason);
        Assert.Contains(validPlan.PlannedCommands, c => c.Contains("type=expandable", StringComparison.OrdinalIgnoreCase));
        Assert.Contains(validPlan.PlannedCommands, c => c.Contains("bcdboot.exe", StringComparison.OrdinalIgnoreCase) && c.Contains(" /f UEFI /d", StringComparison.OrdinalIgnoreCase));
        Assert.Contains(validPlan.PlannedCommands, c => c.Contains("/bootsequence {newGuid}", StringComparison.OrdinalIgnoreCase));
        Assert.Contains(validPlan.PlannedCommands, c => c.Contains("detach vdisk", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task VhdxBootService_PreviewInstallAsync_RejectsOverflowAndExcessiveMaxSizeGb()
    {
        using var scope = new TempTestScope(nameof(VhdxBootService_PreviewInstallAsync_RejectsOverflowAndExcessiveMaxSizeGb));
        string missingVhdx = scope.SubPath("win11_overflow.vhdx");
        string sourceWim = scope.SubPath("install.wim");
        await File.WriteAllBytesAsync(sourceWim, new byte[] { 1, 2, 3, 4 });

        string rootDrive = Path.GetPathRoot(scope.RootDir)!.TrimEnd('\\');
        var runner = new FakeProcessRunner((_, _) => new ProcessResult(0, string.Empty, string.Empty));
        var bcd = new FakeBcdService(new BcdStoreSnapshot(null, "{current}", 10, Array.Empty<string>(), Array.Empty<string>(), Array.Empty<BcdEntry>()));
        var svc = new VhdxBootService(runner, CreateDisks(rootDrive, PartitionStyle.Gpt, "NTFS", 100L << 30), bcd, new FakeWimEngine(), scope.Log);

        OperationPlan maxValuePlan = await svc.PreviewInstallAsync(
            new VhdxInstallRequest(missingVhdx, long.MaxValue, sourceWim, 1, "Win11 VHDX"));
        Assert.False(maxValuePlan.CanExecute);
        Assert.Contains("65536", maxValuePlan.BlockingReason ?? string.Empty, StringComparison.Ordinal);

        OperationPlan overLimitPlan = await svc.PreviewInstallAsync(
            new VhdxInstallRequest(missingVhdx, 100_000, sourceWim, 1, "Win11 VHDX"));
        Assert.False(overLimitPlan.CanExecute);
        Assert.Contains("65536", overLimitPlan.BlockingReason ?? string.Empty, StringComparison.Ordinal);
    }

    [Fact]
    public async Task VhdxBootService_InstallAndRemove_DiffsBcdAndDetachesInFinally()
    {
        using var scope = new TempTestScope(nameof(VhdxBootService_InstallAndRemove_DiffsBcdAndDetachesInFinally));
        string vhdxPath = scope.SubPath("vhdx", "TestNative.vhdx");
        string sourceWim = scope.SubPath("install.wim");
        await File.WriteAllBytesAsync(sourceWim, new byte[] { 1, 2, 3 });

        string rootDrive = Path.GetPathRoot(scope.RootDir)!.TrimEnd('\\');
        string newGuid = "{33333333-4444-5555-6666-777777777777}";

        int enumCount = 0;
        var bcd = new DynamicBcdService(() =>
        {
            enumCount++;
            if (enumCount == 1)
            {
                return new BcdStoreSnapshot(null, "{current}", 10, new[] { "{current}" }, Array.Empty<string>(), new[]
                {
                    new BcdEntry("{current}", "Windows Boot Loader", "Host", "partition=C:", "partition=C:", @"\Windows\system32\winload.efi", "", "", false, true, null)
                });
            }

            return new BcdStoreSnapshot(null, "{current}", 10, new[] { "{current}", newGuid }, Array.Empty<string>(), new[]
            {
                new BcdEntry("{current}", "Windows Boot Loader", "Host", "partition=C:", "partition=C:", @"\Windows\system32\winload.efi", "", "", false, true, null),
                new BcdEntry(newGuid, "Windows Boot Loader", "Windows 11", $"vhd=[{rootDrive}]\\TestNative.vhdx", $"vhd=[{rootDrive}]\\TestNative.vhdx", @"\Windows\system32\winload.efi", "", "", false, true, vhdxPath)
            });
        });

        var runner = new FakeProcessRunner((exe, args) =>
        {
            if (exe.Equals("diskpart.exe", StringComparison.OrdinalIgnoreCase) && args.Contains("vhdx_create", StringComparison.OrdinalIgnoreCase))
            {
                // Simulate diskpart creating the vhdx file
                Directory.CreateDirectory(Path.GetDirectoryName(vhdxPath)!);
                File.WriteAllBytes(vhdxPath, new byte[] { 0x76, 0x68, 0x64, 0x78 });
            }
            return new ProcessResult(0, string.Empty, string.Empty);
        });

        var wim = new FakeWimEngine();
        var svc = new VhdxBootService(runner, CreateDisks(rootDrive, PartitionStyle.Gpt, "NTFS", 100L << 30), bcd, wim, scope.Log);

        OperationResult installRes = await svc.InstallAsync(
            new VhdxInstallRequest(vhdxPath, 40, sourceWim, 1, "My VHDX OS", SetOneTimeBootSequence: true),
            dryRun: false);

        Assert.True(installRes.Success, installRes.ErrorDetail);
        Assert.Contains(installRes.ExecutedCommands, c => c.Contains("bcdboot.exe", StringComparison.OrdinalIgnoreCase) && c.Contains("/f UEFI /d", StringComparison.OrdinalIgnoreCase));
        Assert.Contains(installRes.ExecutedCommands, c => c.Contains($"/set {newGuid} description \"My VHDX OS\"", StringComparison.OrdinalIgnoreCase));
        Assert.Contains(installRes.ExecutedCommands, c => c.Contains($"/bootsequence {newGuid}", StringComparison.OrdinalIgnoreCase));
        Assert.Contains(installRes.ExecutedCommands, c => c.Contains("vhdx_detach", StringComparison.OrdinalIgnoreCase));

        // Remove blocks {current} and {bootmgr}
        OperationResult blockCurrent = await svc.RemoveAsync("{current}", vhdxPath, deleteFile: true, dryRun: false);
        Assert.False(blockCurrent.Success);
        OperationResult blockMgr = await svc.RemoveAsync("{bootmgr}", vhdxPath, deleteFile: true, dryRun: false);
        Assert.False(blockMgr.Success);

        // Remove deletes BCD entry, detaches VHDX, then deletes file
        OperationResult removeRes = await svc.RemoveAsync(newGuid, vhdxPath, deleteFile: true, dryRun: false);
        Assert.True(removeRes.Success, removeRes.ErrorDetail);
        Assert.Contains(removeRes.ExecutedCommands, c => c.Contains($"/delete {newGuid} /f", StringComparison.OrdinalIgnoreCase));
        Assert.Contains(removeRes.ExecutedCommands, c => c.Contains("vhdx_remove_detach", StringComparison.OrdinalIgnoreCase));
        Assert.False(File.Exists(vhdxPath));
    }

    private static FakeDiskInspector CreateDisks(string driveLetter, PartitionStyle style, string fs, long freeBytes) =>
        new(new[]
        {
            new DiskInfo(
                DiskNumber: 0,
                FriendlyName: "Test NVMe",
                BusType: 17,
                BusTypeName: "NVMe",
                PartitionStyle: style,
                SizeBytes: 500L << 30,
                IsBoot: true,
                IsSystem: true,
                IsRemovable: false,
                MediaType: "Fixed",
                Partitions: new[]
                {
                    new PartitionInfo(0, 1, "S:", "ESP", "{c12a7328-f81f-11d2-ba4b-00a0c93ec93b}", 260L << 20, 1024 * 1024, false, true, false),
                    new PartitionInfo(0, 2, driveLetter, "Basic", "{ebd0a0a2-b9e5-4433-87c0-68b6b72699c7}", 200L << 30, 300L << 20, true, false, false)
                },
                Volumes: new[]
                {
                    new VolumeInfo(driveLetter, "Data", fs, "Fixed", freeBytes, 200L << 30, "Off")
                })
        });

    private sealed class FakeProcessRunner(Func<string, string, ProcessResult> handler) : IProcessRunner
    {
        public List<(string FileName, string Args)> Calls { get; } = new();

        public Task<ProcessResult> RunAsync(string fileName, string arguments, string? workingDirectory = null, bool useOemCodePage = false, IProgress<string>? lineOutput = null, CancellationToken ct = default)
        {
            Calls.Add((fileName, arguments));
            return Task.FromResult(handler(fileName, arguments));
        }
    }

    private sealed class FakeBcdService(BcdStoreSnapshot snapshot) : IBcdService
    {
        public Task<BcdStoreSnapshot> EnumerateAsync(string? storePath = null, CancellationToken ct = default) => Task.FromResult(snapshot);
        public Task<string> ExportBackupAsync(string backupFilePath, string? storePath = null, CancellationToken ct = default) => Task.FromResult(backupFilePath);
    }

    private sealed class DynamicBcdService(Func<BcdStoreSnapshot> factory) : IBcdService
    {
        public Task<BcdStoreSnapshot> EnumerateAsync(string? storePath = null, CancellationToken ct = default) => Task.FromResult(factory());
        public Task<string> ExportBackupAsync(string backupFilePath, string? storePath = null, CancellationToken ct = default) => Task.FromResult(backupFilePath);
    }

    private sealed class FakePowerService : IPowerService
    {
        public int CallCount { get; private set; }
        public bool LastToUefiFirmware { get; private set; }

        public Task<ProcessResult> RebootNowAsync(bool toUefiFirmware, string? comment = null, CancellationToken ct = default)
        {
            CallCount++;
            LastToUefiFirmware = toUefiFirmware;
            return Task.FromResult(new ProcessResult(0, string.Empty, string.Empty));
        }
    }

    private sealed class FakeHardwareInspector(FirmwareMode firmwareMode) : IHardwareInspector
    {
        public Task<SystemOverview> InspectAsync(CancellationToken ct = default) =>
            Task.FromResult(new SystemOverview(
                "Windows 11", "10.0.26300", "26300", "X64", "C:",
                firmwareMode, true, true, true, "2.0",
                true, true, false,
                "Test CPU", 8, 16, 32L << 30,
                "Test Board", Array.Empty<string>(), "NIC", true, Array.Empty<string>()));
    }

    private sealed class FakeDiskInspector(IReadOnlyList<DiskInfo> disks) : IDiskInspector
    {
        public Task<IReadOnlyList<DiskInfo>> GetDisksAsync(CancellationToken ct = default) => Task.FromResult(disks);
    }

    private sealed class FakeWimEngine : IWimImagingEngine
    {
        public Task<bool> IsWimlibAvailableAsync(CancellationToken ct = default) => Task.FromResult(false);

        public Task<OperationResult> ApplyImageAsync(string imagePath, int index, string applyDirectory, bool dryRun, IProgress<OperationProgress>? progress = null, CancellationToken ct = default) =>
            Task.FromResult(new OperationResult(true, "Applied", new[] { $"dism.exe /Apply-Image /ImageFile:\"{imagePath}\" /Index:{index} /ApplyDir:{applyDirectory}" }, Array.Empty<string>()));

        public Task<OperationResult> CaptureImageAsync(string sourceDirectory, string destWimPath, string imageName, BackupCompression compression, bool dryRun, IProgress<OperationProgress>? progress = null, CancellationToken ct = default) =>
            throw new NotSupportedException();

        public Task<OperationResult> ExtractFileAsync(string imagePath, int index, string imageRelativeFile, string destDirectory, CancellationToken ct = default) =>
            throw new NotSupportedException();
    }
}
