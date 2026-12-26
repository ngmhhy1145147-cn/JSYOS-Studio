using JsyOs.Core.Abstractions;
using JsyOs.Core.Models;
using JsyOs.System.Services;
using Xunit;

namespace JsyOs.Tests.Unit;

public sealed class BoundaryAndRegressionTests
{
    [Fact]
    public async Task InspectImageAsync_TruncatedOrCorruptWimAndMissingIso_ReturnsInvalidWithoutThrowing()
    {
        using var scope = new TempTestScope(nameof(InspectImageAsync_TruncatedOrCorruptWimAndMissingIso_ReturnsInvalidWithoutThrowing));
        var winPe = new WinPeService(scope.Runner, new BcdService(scope.Runner, scope.Log), scope.Log);
        var deploy = new ImageDeployService(scope.Runner, winPe, scope.Log);

        // 1. Truncated WIM header with valid MSWIM magic
        string truncatedWim = scope.SubPath("truncated.wim");
        byte[] headerOnly = new byte[128];
        "MSWIM\0\0\0"u8.CopyTo(headerOnly);
        await File.WriteAllBytesAsync(truncatedWim, headerOnly);

        WimImageMetadata truncMeta = await deploy.InspectImageAsync(truncatedWim);
        Assert.False(truncMeta.IsValid);
        Assert.Equal(ImageFormat.Wim, truncMeta.Format);
        Assert.Empty(truncMeta.Images);

        // 2. Corrupt WIM with random bytes >= 208 bytes
        string corruptWim = scope.SubPath("corrupt.wim");
        byte[] garbage = Enumerable.Range(0, 512).Select(i => (byte)(i & 0xFF)).ToArray();
        await File.WriteAllBytesAsync(corruptWim, garbage);

        WimImageMetadata corruptMeta = await deploy.InspectImageAsync(corruptWim);
        Assert.False(corruptMeta.IsValid);
        Assert.Equal(ImageFormat.Wim, corruptMeta.Format);

        // 3. Non-existent ISO
        WimImageMetadata missingIsoMeta = await deploy.InspectImageAsync(scope.SubPath("nonexistent_win11.iso"));
        Assert.False(missingIsoMeta.IsValid);
        Assert.Equal(ImageFormat.Unknown, missingIsoMeta.Format);
    }

    [Fact]
    public async Task PrepareDeploymentAsync_MissingIso_IsBlockedCleanly()
    {
        using var scope = new TempTestScope(nameof(PrepareDeploymentAsync_MissingIso_IsBlockedCleanly));
        var winPe = new WinPeService(scope.Runner, new BcdService(scope.Runner, scope.Log), scope.Log);
        var deploy = new ImageDeployService(scope.Runner, winPe, scope.Log);

        var req = new DeploymentRequest(
            SourceImagePath: scope.SubPath("missing.iso"),
            ImageIndex: 1,
            TargetPartitionRoot: @"C:\",
            WorkingDirectory: scope.SubPath("work"),
            ExportDrivers: false,
            InjectUnattend: true,
            InjectWin7NvmeUsb3: false,
            AutoUnlockBitLocker: false);

        OperationPlan plan = await deploy.PreviewDeploymentAsync(req);
        Assert.False(plan.CanExecute);

        OperationResult res = await deploy.PrepareDeploymentAsync(req, dryRun: true);
        Assert.False(res.Success);
    }

    [Fact]
    public async Task WinPeService_ProvisionAsync_MissingWimOrSdiOrInvalidGuid_RefusesCleanly()
    {
        using var scope = new TempTestScope(nameof(WinPeService_ProvisionAsync_MissingWimOrSdiOrInvalidGuid_RefusesCleanly));
        var bcd = new BcdService(scope.Runner, scope.Log);
        var winPe = new WinPeService(scope.Runner, bcd, scope.Log);
        string storePath = scope.SubPath("bcd", "StagedBCD");

        string fakeWim = scope.SubPath("pe", "fake.wim");
        string fakeSdi = scope.SubPath("pe", "boot.sdi");
        Directory.CreateDirectory(Path.GetDirectoryName(fakeWim)!);
        await File.WriteAllBytesAsync(fakeWim, new byte[] { 1, 2, 3, 4 });
        await File.WriteAllBytesAsync(fakeSdi, new byte[] { 1, 2, 3, 4 });

        // 1. Missing .wim
        var missingWimReq = new WinPeProvisionRequest(
            WimPath: scope.SubPath("pe", "missing.wim"),
            SdiPath: fakeSdi,
            MenuLabel: "Missing WIM Test",
            TimeoutSeconds: 10,
            BootMode: BcdBootMode.AddLast,
            LoaderGuid: $"{{{Guid.NewGuid()}}}",
            SdiGuid: $"{{{Guid.NewGuid()}}}",
            StorePath: storePath);

        OperationResult r1 = await winPe.ProvisionAsync(missingWimReq, dryRun: false);
        Assert.False(r1.Success);
        Assert.False(File.Exists(storePath));

        // 2. Missing .sdi
        var missingSdiReq = missingWimReq with { WimPath = fakeWim, SdiPath = scope.SubPath("pe", "missing.sdi") };
        OperationResult r2 = await winPe.ProvisionAsync(missingSdiReq, dryRun: false);
        Assert.False(r2.Success);
        Assert.False(File.Exists(storePath));

        // 3. Invalid GUID
        var badGuidReq = missingWimReq with { WimPath = fakeWim, SdiPath = fakeSdi, LoaderGuid = "not-a-guid" };
        OperationResult r3 = await winPe.ProvisionAsync(badGuidReq, dryRun: false);
        Assert.False(r3.Success);
    }

    [Theory]
    [InlineData(@"C:\", @"C:\backup.wim")]
    [InlineData(@"C:", @"c:\sub\backup.wim")]
    public async Task SystemBackupService_SameVolumeGuard_BlocksBackupToSameDrive(string sourceVol, string destWim)
    {
        using var scope = new TempTestScope(nameof(SystemBackupService_SameVolumeGuard_BlocksBackupToSameDrive));
        var winPe = new WinPeService(scope.Runner, new BcdService(scope.Runner, scope.Log), scope.Log);
        var backupSvc = new SystemBackupService(scope.Runner, winPe, scope.Log);

        var req = new SystemBackupRequest(
            SourcePathOrVolume: sourceVol,
            DestinationWimPath: destWim,
            ImageName: "SameVolumeTest",
            Compression: BackupCompression.Fast,
            UseWinPeOfflineHandoff: false,
            WorkingDirectory: scope.SubPath("work"));

        OperationPlan plan = await backupSvc.PreviewBackupAsync(req);
        Assert.False(plan.CanExecute);
        Assert.Contains("安全拦截", plan.BlockingReason ?? string.Empty);

        OperationResult res = await backupSvc.BackupAsync(req, dryRun: true);
        Assert.False(res.Success);
    }

    [Fact]
    public async Task SystemBackupService_BlocksNestedDestinationInsideSourceFolder_AndLiveRestoreWithoutOfflineHandoff()
    {
        using var scope = new TempTestScope(nameof(SystemBackupService_BlocksNestedDestinationInsideSourceFolder_AndLiveRestoreWithoutOfflineHandoff));
        var winPe = new WinPeService(scope.Runner, new BcdService(scope.Runner, scope.Log), scope.Log);
        var backupSvc = new SystemBackupService(scope.Runner, winPe, scope.Log);

        string srcDir = scope.SubPath("src_dir");
        Directory.CreateDirectory(srcDir);

        // 1. Nested destination inside source folder
        var nestedReq = new SystemBackupRequest(
            SourcePathOrVolume: srcDir,
            DestinationWimPath: Path.Combine(srcDir, "inside.wim"),
            ImageName: "NestedTest",
            Compression: BackupCompression.Fast,
            UseWinPeOfflineHandoff: false,
            WorkingDirectory: scope.SubPath("work"));

        OperationPlan nestedPlan = await backupSvc.PreviewBackupAsync(nestedReq);
        Assert.False(nestedPlan.CanExecute);

        // 2. Live C: restore without WinPE offline handoff must be blocked
        string dummyWim = scope.SubPath("dummy.wim");
        await File.WriteAllBytesAsync(dummyWim, new byte[] { 1, 2, 3, 4 });

        var liveRestoreReq = new SystemRestoreRequest(
            SourceImagePath: dummyWim,
            ImageIndex: 1,
            TargetPathOrVolume: @"C:",
            UseWinPeOfflineHandoff: false,
            WorkingDirectory: scope.SubPath("work"));

        OperationPlan restorePlan = await backupSvc.PreviewRestoreAsync(liveRestoreReq);
        Assert.False(restorePlan.CanExecute);
        Assert.Contains("WinPE", restorePlan.BlockingReason ?? string.Empty);
    }

    [Fact]
    public async Task UsbCreatorService_RefusesZeroSizeNoMediaDisk()
    {
        using var scope = new TempTestScope(nameof(UsbCreatorService_RefusesZeroSizeNoMediaDisk));
        var fakeDisks = new FakeDiskInspector(new[]
        {
            new DiskInfo(
                DiskNumber: 6,
                FriendlyName: "USB Card Reader No-Media",
                BusType: 7,
                BusTypeName: "USB",
                PartitionStyle: PartitionStyle.Raw,
                SizeBytes: 0,
                IsBoot: false,
                IsSystem: false,
                IsRemovable: true,
                MediaType: "Unspecified",
                Partitions: Array.Empty<PartitionInfo>(),
                Volumes: Array.Empty<VolumeInfo>())
        });
        var winPe = new WinPeService(scope.Runner, new BcdService(scope.Runner, scope.Log), scope.Log);
        var deploy = new ImageDeployService(scope.Runner, winPe, scope.Log);
        var usb = new UsbCreatorService(scope.Runner, fakeDisks, deploy, scope.Log);

        var req = new UsbCreationRequest(
            TargetDiskNumber: 6,
            Layout: UsbPartitionLayout.UefiPlusData,
            DataFileSystem: UsbFileSystem.ExFat,
            VolumeLabel: "NO_MEDIA",
            PeWimPath: null,
            BootSdiPath: null,
            OsImagePath: null,
            IncludeCa2023Boot: true,
            StagingDirectory: scope.SubPath("stage"));

        OperationPlan plan = await usb.PreviewAsync(req);
        Assert.False(plan.CanExecute);
        Assert.False(string.IsNullOrWhiteSpace(plan.BlockingReason));

        OperationResult result = await usb.CreateAsync(req, dryRun: true);
        Assert.False(result.Success);
    }

    private sealed class FakeDiskInspector(IReadOnlyList<DiskInfo> disks) : IDiskInspector
    {
        public Task<IReadOnlyList<DiskInfo>> GetDisksAsync(CancellationToken ct = default) => Task.FromResult(disks);
    }
}
