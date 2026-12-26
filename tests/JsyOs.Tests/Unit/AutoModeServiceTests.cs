using JsyOs.Core.Abstractions;
using JsyOs.Core.Models;
using JsyOs.Core.Services;
using JsyOs.System.Services;
using Xunit;

namespace JsyOs.Tests.Unit;

public sealed class AutoModeServiceTests
{
    private static string SystemDriveRoot() =>
        Path.GetPathRoot(Environment.SystemDirectory) ?? @"C:\";

    private static string NonSystemDriveRoot() =>
        string.Equals(SystemDriveRoot(), @"D:\", StringComparison.OrdinalIgnoreCase) ? @"E:\" : @"D:\";

    [Fact]
    public async Task DetectAsync_FiltersUsbDisks_MarksSystemVolumes_AndDiscoversOsImagesWithExclusions()
    {
        using var scope = new TempTestScope(nameof(DetectAsync_FiltersUsbDisks_MarksSystemVolumes_AndDiscoversOsImagesWithExclusions));

        string downloadDir = scope.SubPath("downloads");
        string workDir = scope.SubPath("workspace");
        Directory.CreateDirectory(downloadDir);
        Directory.CreateDirectory(workDir);

        // Valid OS images
        string validIso = Path.Combine(downloadDir, "Win11_24H2_x64.iso");
        string validEsd = Path.Combine(downloadDir, "nested", "install.esd");
        string validWim = Path.Combine(workDir, "custom_images", "install.wim");
        Directory.CreateDirectory(Path.GetDirectoryName(validEsd)!);
        Directory.CreateDirectory(Path.GetDirectoryName(validWim)!);

        await File.WriteAllBytesAsync(validIso, new byte[2048]);
        await File.WriteAllBytesAsync(validEsd, new byte[1024]);
        await File.WriteAllBytesAsync(validWim, new byte[4096]);
        File.SetLastWriteTimeUtc(validIso, DateTime.UtcNow.AddMinutes(-1));
        File.SetLastWriteTimeUtc(validEsd, DateTime.UtcNow.AddMinutes(-10));
        File.SetLastWriteTimeUtc(validWim, DateTime.UtcNow.AddMinutes(-5));

        // Excluded PE/WinRE/zero-byte WIMs & non-image files
        string bootWim = Path.Combine(downloadDir, "boot.wim");
        string winreWim = Path.Combine(downloadDir, "Winre.wim");
        string peNamedWim = Path.Combine(downloadDir, "WePE_64.wim");
        string zeroIso = Path.Combine(downloadDir, "empty.iso");
        string nonImage = Path.Combine(downloadDir, "readme.txt");
        await File.WriteAllBytesAsync(bootWim, new byte[512]);
        await File.WriteAllBytesAsync(winreWim, new byte[512]);
        await File.WriteAllBytesAsync(peNamedWim, new byte[512]);
        await File.WriteAllBytesAsync(zeroIso, Array.Empty<byte>());
        await File.WriteAllTextAsync(nonImage, "ignore");

        // Excluded internal workspace subdirectories
        string[] excludedWorkSubdirs = { "staged_image", "system_backups", "pe", "tmp" };
        var excludedWorkspaceFiles = new List<string>();
        foreach (string sub in excludedWorkSubdirs)
        {
            string dir = Path.Combine(workDir, sub);
            Directory.CreateDirectory(dir);
            string f = Path.Combine(dir, $"ignored_{sub}.wim");
            await File.WriteAllBytesAsync(f, new byte[512]);
            excludedWorkspaceFiles.Add(Path.GetFullPath(f));
        }

        // Valid custom WinPE assets
        string peWim = scope.SubPath("pe_assets", "wepe64.wim");
        string peSdi = scope.SubPath("pe_assets", "wepe.sdi");
        Directory.CreateDirectory(Path.GetDirectoryName(peWim)!);
        await File.WriteAllBytesAsync(peWim, new byte[256]);
        await File.WriteAllBytesAsync(peSdi, new byte[128]);

        string sysRoot = SystemDriveRoot();
        string dataRoot = NonSystemDriveRoot();

        var disks = new[]
        {
            // Disk 0: NVMe System/Boot fixed disk (must NOT be in EligibleUsbDisks; sysRoot must have IsSystemOrBoot=true)
            new DiskInfo(
                DiskNumber: 0,
                FriendlyName: "NVMe System SSD",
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
                    new PartitionInfo(0, 1, string.Empty, "ESP", "{c12a7328-f81f-11d2-ba4b-00a0c93ec93b}", 260L * 1024 * 1024, 1024 * 1024, IsBoot: false, IsSystem: true, IsActive: false),
                    new PartitionInfo(0, 2, sysRoot.TrimEnd('\\'), "Basic", "{ebd0a0a2-b9e5-4433-87c0-68b6b72699c7}", 200L * 1024 * 1024 * 1024, 300L * 1024 * 1024, IsBoot: true, IsSystem: false, IsActive: false),
                    new PartitionInfo(0, 3, dataRoot.TrimEnd('\\'), "Basic", "{ebd0a0a2-b9e5-4433-87c0-68b6b72699c7}", 250L * 1024 * 1024 * 1024, 210L * 1024 * 1024 * 1024, IsBoot: false, IsSystem: false, IsActive: false)
                },
                Volumes: new[]
                {
                    new VolumeInfo(sysRoot.TrimEnd('\\'), "Windows", "NTFS", "Fixed", 80L * 1024 * 1024 * 1024, 200L * 1024 * 1024 * 1024, "Off"),
                    new VolumeInfo(dataRoot.TrimEnd('\\'), "Data", "NTFS", "Fixed", 150L * 1024 * 1024 * 1024, 250L * 1024 * 1024 * 1024, "Off"),
                    new VolumeInfo("F:", "FAT32_Data", "FAT32", "Fixed", 10L * 1024 * 1024 * 1024, 20L * 1024 * 1024 * 1024, "Off")
                }),
            // Disk 1: Fixed SATA disk (must NOT be in EligibleUsbDisks)
            new DiskInfo(
                DiskNumber: 1,
                FriendlyName: "Fixed SATA HDD",
                BusType: 11,
                BusTypeName: "SATA",
                PartitionStyle: PartitionStyle.Gpt,
                SizeBytes: 1000L * 1024 * 1024 * 1024,
                IsBoot: false,
                IsSystem: false,
                IsRemovable: false,
                MediaType: "HDD",
                Partitions: Array.Empty<PartitionInfo>(),
                Volumes: Array.Empty<VolumeInfo>()),
            // Disk 2: USB disk flagged IsSystem (must NOT be in EligibleUsbDisks)
            new DiskInfo(
                DiskNumber: 2,
                FriendlyName: "System USB Boot",
                BusType: 7,
                BusTypeName: "USB",
                PartitionStyle: PartitionStyle.Gpt,
                SizeBytes: 64L * 1024 * 1024 * 1024,
                IsBoot: false,
                IsSystem: true,
                IsRemovable: true,
                MediaType: "Removable Media",
                Partitions: Array.Empty<PartitionInfo>(),
                Volumes: Array.Empty<VolumeInfo>()),
            // Disk 3: USB disk containing a boot partition (must NOT be in EligibleUsbDisks)
            new DiskInfo(
                DiskNumber: 3,
                FriendlyName: "USB With Boot Partition",
                BusType: 7,
                BusTypeName: "USB",
                PartitionStyle: PartitionStyle.Mbr,
                SizeBytes: 32L * 1024 * 1024 * 1024,
                IsBoot: false,
                IsSystem: false,
                IsRemovable: true,
                MediaType: "Removable Media",
                Partitions: new[]
                {
                    new PartitionInfo(3, 1, "U:", "IFS", "", 30L * 1024 * 1024 * 1024, 1024 * 1024, IsBoot: true, IsSystem: false, IsActive: true)
                },
                Volumes: Array.Empty<VolumeInfo>()),
            // Disk 4: Eligible removable USB disk
            new DiskInfo(
                DiskNumber: 4,
                FriendlyName: "SanDisk Extreme 64GB",
                BusType: 7,
                BusTypeName: "USB",
                PartitionStyle: PartitionStyle.Mbr,
                SizeBytes: 64L * 1024 * 1024 * 1024,
                IsBoot: false,
                IsSystem: false,
                IsRemovable: true,
                MediaType: "Removable Media",
                Partitions: Array.Empty<PartitionInfo>(),
                Volumes: new[]
                {
                    new VolumeInfo("U:", "USB_DRIVE", "FAT32", "Removable", 60L * 1024 * 1024 * 1024, 64L * 1024 * 1024 * 1024, "Off")
                })
        };

        var harness = new ServiceHarness(scope, disks)
        {
            PeAssets = new[] { (peWim, peSdi, "本地 WinPE") }
        };

        var settings = new AppSettings
        {
            DownloadDirectory = downloadDir,
            WorkingDirectory = workDir
        };

        AutoModeDetectionResult result = await harness.Service.DetectAsync(settings);

        // Eligible USB disks: ONLY Disk 4
        Assert.Single(result.EligibleUsbDisks);
        Assert.Equal(4, result.EligibleUsbDisks[0].DiskNumber);
        Assert.Equal(4, result.RecommendedUsbDiskNumber);

        // Target volumes: sysRoot (IsSystemOrBoot=true) and dataRoot (IsSystemOrBoot=false); FAT32 and USB excluded
        var sysVol = Assert.Single(result.TargetVolumes, v => string.Equals(v.RootPath, sysRoot, StringComparison.OrdinalIgnoreCase));
        Assert.True(sysVol.IsSystemOrBoot);
        var dataVol = Assert.Single(result.TargetVolumes, v => string.Equals(v.RootPath, dataRoot, StringComparison.OrdinalIgnoreCase));
        Assert.False(dataVol.IsSystemOrBoot);
        Assert.DoesNotContain(result.TargetVolumes, v => v.RootPath.StartsWith("F:", StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(result.TargetVolumes, v => v.RootPath.StartsWith("U:", StringComparison.OrdinalIgnoreCase));
        Assert.Equal(sysRoot, result.RecommendedTargetRoot, ignoreCase: true);

        // Discovered OS images include valid ones and exclude PE/WinRE/empty/internal workspace subdirs
        Assert.Contains(result.OsImages, i => string.Equals(i.FilePath, Path.GetFullPath(validIso), StringComparison.OrdinalIgnoreCase) && i.Format == ImageFormat.Iso);
        Assert.Contains(result.OsImages, i => string.Equals(i.FilePath, Path.GetFullPath(validEsd), StringComparison.OrdinalIgnoreCase) && i.Format == ImageFormat.Esd);
        Assert.Contains(result.OsImages, i => string.Equals(i.FilePath, Path.GetFullPath(validWim), StringComparison.OrdinalIgnoreCase) && i.Format == ImageFormat.Wim);

        Assert.DoesNotContain(result.OsImages, i => string.Equals(i.FilePath, Path.GetFullPath(bootWim), StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(result.OsImages, i => string.Equals(i.FilePath, Path.GetFullPath(winreWim), StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(result.OsImages, i => string.Equals(i.FilePath, Path.GetFullPath(peNamedWim), StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(result.OsImages, i => string.Equals(i.FilePath, Path.GetFullPath(zeroIso), StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(result.OsImages, i => string.Equals(i.FilePath, Path.GetFullPath(nonImage), StringComparison.OrdinalIgnoreCase));
        foreach (string excluded in excludedWorkspaceFiles)
        {
            Assert.DoesNotContain(result.OsImages, i => string.Equals(i.FilePath, excluded, StringComparison.OrdinalIgnoreCase));
        }

        // WinPE assets
        Assert.Single(result.PeAssets);
        Assert.Equal(Path.GetFullPath(peWim), result.RecommendedPeWimPath, ignoreCase: true);
        Assert.Equal(Path.GetFullPath(peSdi), result.RecommendedPeSdiPath, ignoreCase: true);
    }

    [Fact]
    public async Task DetectAsync_HandlesMissingAndInvalidPathsGracefully_AndFallsBackToCustomPeSettings()
    {
        using var scope = new TempTestScope(nameof(DetectAsync_HandlesMissingAndInvalidPathsGracefully_AndFallsBackToCustomPeSettings));
        string customWim = scope.SubPath("custom_pe", "custom_boot.wim");
        string customSdi = scope.SubPath("custom_pe", "boot.sdi");
        Directory.CreateDirectory(Path.GetDirectoryName(customWim)!);
        await File.WriteAllBytesAsync(customWim, new byte[128]);
        await File.WriteAllBytesAsync(customSdi, new byte[64]);

        var harness = new ServiceHarness(scope, Array.Empty<DiskInfo>())
        {
            PeAssets = Array.Empty<(string, string, string)>()
        };

        var settings = new AppSettings
        {
            DownloadDirectory = scope.SubPath("nonexistent_downloads"),
            WorkingDirectory = scope.SubPath("nonexistent_workspace"),
            CustomPeWimPath = customWim,
            CustomBootSdiPath = customSdi
        };

        AutoModeDetectionResult result = await harness.Service.DetectAsync(settings);

        Assert.NotNull(result);
        Assert.Empty(result.EligibleUsbDisks);
        Assert.Equal(Path.GetFullPath(customWim), result.RecommendedPeWimPath, ignoreCase: true);
        Assert.Equal(Path.GetFullPath(customSdi), result.RecommendedPeSdiPath, ignoreCase: true);
        Assert.Single(result.PeAssets);
    }

    [Theory]
    [InlineData(AutoWorkflowKind.OsReinstall)]
    [InlineData(AutoWorkflowKind.WinPeProvision)]
    [InlineData(AutoWorkflowKind.UsbBootCreator)]
    [InlineData(AutoWorkflowKind.UserDataBackup)]
    public void GetSafeDefaults_AlwaysDisablesTargetFormatting_AndAppliesSafePreset(AutoWorkflowKind workflow)
    {
        using var scope = new TempTestScope($"{nameof(GetSafeDefaults_AlwaysDisablesTargetFormatting_AndAppliesSafePreset)}_{workflow}");
        var harness = new ServiceHarness(scope, Array.Empty<DiskInfo>());
        var emptyDetection = new AutoModeDetectionResult(
            Array.Empty<AutoDetectedImage>(),
            Array.Empty<AutoDetectedImage>(),
            Array.Empty<AutoDetectedTargetVolume>(),
            Array.Empty<DiskInfo>(),
            null,
            null,
            null,
            null,
            null,
            Array.Empty<string>());

        AutoModeSafeDefaults defaults = harness.Service.GetSafeDefaults(workflow, emptyDetection);

        Assert.False(defaults.FormatTargetBeforeDeploy);
        Assert.True(defaults.ExportDrivers);
        Assert.True(defaults.InjectUnattend);
        Assert.True(defaults.BypassWin11Requirements);
        Assert.True(defaults.ForceLocalAdmin);
        Assert.True(defaults.IncludeCa2023Boot);
        Assert.True(defaults.UseOfflineWinPeForSystemDrive);
        Assert.Equal(UsbPartitionLayout.UefiPlusData, defaults.UsbLayout);
        Assert.Equal(UsbFileSystem.ExFat, defaults.UsbFileSystem);
        Assert.Equal(BcdBootMode.AddLast, defaults.BcdBootMode);
        Assert.Equal(10, defaults.BcdTimeoutSeconds);
    }

    [Fact]
    public async Task PreviewExecutionAsync_ReflectsDestructiveness_AndBlocksUnsafeOrMissingInputs()
    {
        using var scope = new TempTestScope(nameof(PreviewExecutionAsync_ReflectsDestructiveness_AndBlocksUnsafeOrMissingInputs));
        string validIso = scope.SubPath("win11.iso");
        string peWim = scope.SubPath("wepe.wim");
        string peSdi = scope.SubPath("wepe.sdi");
        await File.WriteAllBytesAsync(validIso, new byte[1024]);
        await File.WriteAllBytesAsync(peWim, new byte[512]);
        await File.WriteAllBytesAsync(peSdi, new byte[128]);

        string sysRoot = SystemDriveRoot();
        var disks = new[]
        {
            CreateSystemDisk(0, sysRoot),
            CreateEligibleUsbDisk(5)
        };
        var harness = new ServiceHarness(scope, disks);
        var settings = CreateTestSettings(scope);
        AutoModeSafeDefaults safeDefaults = CreateSafeDefaults();

        // 1. UserDataBackup is non-destructive and allowed
        OperationPlan backupPlan = await harness.Service.PreviewExecutionAsync(
            new AutoModeExecutionRequest(AutoWorkflowKind.UserDataBackup, null, 1, scope.SubPath("user_bak"), null, null, null, safeDefaults, DryRun: true, false, null),
            settings);
        Assert.False(backupPlan.IsDestructive);
        Assert.True(backupPlan.CanExecute, backupPlan.BlockingReason);

        // 2. OsReinstall, WinPeProvision, UsbBootCreator are all IsDestructive = true
        OperationPlan osPlan = await harness.Service.PreviewExecutionAsync(
            new AutoModeExecutionRequest(AutoWorkflowKind.OsReinstall, validIso, 1, sysRoot, null, null, null, safeDefaults, DryRun: false, false, null),
            settings);
        Assert.True(osPlan.IsDestructive);
        Assert.True(osPlan.CanExecute, osPlan.BlockingReason);

        OperationPlan pePlan = await harness.Service.PreviewExecutionAsync(
            new AutoModeExecutionRequest(AutoWorkflowKind.WinPeProvision, null, 1, null, null, peWim, peSdi, safeDefaults, DryRun: false, false, null),
            settings);
        Assert.True(pePlan.IsDestructive);
        Assert.True(pePlan.CanExecute, pePlan.BlockingReason);

        OperationPlan usbPlan = await harness.Service.PreviewExecutionAsync(
            new AutoModeExecutionRequest(AutoWorkflowKind.UsbBootCreator, validIso, 1, null, 5, peWim, peSdi, safeDefaults, DryRun: false, false, null),
            settings);
        Assert.True(usbPlan.IsDestructive);
        Assert.True(usbPlan.CanExecute, usbPlan.BlockingReason);

        // 3. Blocks fixed/system disk as USB target
        OperationPlan blockedFixedUsb = await harness.Service.PreviewExecutionAsync(
            new AutoModeExecutionRequest(AutoWorkflowKind.UsbBootCreator, validIso, 1, null, 0, peWim, peSdi, safeDefaults, DryRun: false, false, null),
            settings);
        Assert.True(blockedFixedUsb.IsDestructive);
        Assert.False(blockedFixedUsb.CanExecute);
        Assert.False(string.IsNullOrWhiteSpace(blockedFixedUsb.BlockingReason));

        // 4. Blocks missing OS image
        OperationPlan blockedMissingImage = await harness.Service.PreviewExecutionAsync(
            new AutoModeExecutionRequest(AutoWorkflowKind.OsReinstall, scope.SubPath("missing.iso"), 1, sysRoot, null, null, null, safeDefaults, DryRun: false, false, null),
            settings);
        Assert.True(blockedMissingImage.IsDestructive);
        Assert.False(blockedMissingImage.CanExecute);
        Assert.False(string.IsNullOrWhiteSpace(blockedMissingImage.BlockingReason));

        // 5. Blocks missing PE files
        OperationPlan blockedMissingPe = await harness.Service.PreviewExecutionAsync(
            new AutoModeExecutionRequest(AutoWorkflowKind.WinPeProvision, null, 1, null, null, scope.SubPath("missing.wim"), peSdi, safeDefaults, DryRun: false, false, null),
            settings);
        Assert.True(blockedMissingPe.IsDestructive);
        Assert.False(blockedMissingPe.CanExecute);
        Assert.False(string.IsNullOrWhiteSpace(blockedMissingPe.BlockingReason));

        // 6. Blocks FormatTargetBeforeDeploy == true
        var unsafeDefaults = safeDefaults with { FormatTargetBeforeDeploy = true };
        OperationPlan blockedFormat = await harness.Service.PreviewExecutionAsync(
            new AutoModeExecutionRequest(AutoWorkflowKind.OsReinstall, validIso, 1, sysRoot, null, null, null, unsafeDefaults, DryRun: false, false, null),
            settings);
        Assert.True(blockedFormat.IsDestructive);
        Assert.False(blockedFormat.CanExecute);
        Assert.Contains("FormatTargetBeforeDeploy", blockedFormat.BlockingReason, StringComparison.OrdinalIgnoreCase);
    }

    [Theory]
    [InlineData(AutoWorkflowKind.OsReinstall)]
    [InlineData(AutoWorkflowKind.WinPeProvision)]
    [InlineData(AutoWorkflowKind.UsbBootCreator)]
    public async Task ExecuteAsync_BlocksDestructiveWorkflow_WhenNotConfirmedInLiveMode_AndNeverInvokesUnderlyingServices(AutoWorkflowKind workflow)
    {
        using var scope = new TempTestScope($"{nameof(ExecuteAsync_BlocksDestructiveWorkflow_WhenNotConfirmedInLiveMode_AndNeverInvokesUnderlyingServices)}_{workflow}");
        string validIso = scope.SubPath("win11.iso");
        string peWim = scope.SubPath("wepe.wim");
        string peSdi = scope.SubPath("wepe.sdi");
        await File.WriteAllBytesAsync(validIso, new byte[1024]);
        await File.WriteAllBytesAsync(peWim, new byte[512]);
        await File.WriteAllBytesAsync(peSdi, new byte[128]);

        string sysRoot = SystemDriveRoot();
        var harness = new ServiceHarness(scope, new[] { CreateSystemDisk(0, sysRoot), CreateEligibleUsbDisk(5) });
        var settings = CreateTestSettings(scope);

        var unconfirmed = new AutoModeExecutionRequest(
            Workflow: workflow,
            ImagePath: validIso,
            ImageIndex: 1,
            TargetRootOrFolder: sysRoot,
            TargetUsbDiskNumber: 5,
            PeWimPath: peWim,
            PeSdiPath: peSdi,
            Defaults: CreateSafeDefaults(),
            DryRun: false,
            ExplicitConfirmationAccepted: false,
            ConfirmationToken: null);

        OperationResult res = await harness.Service.ExecuteAsync(unconfirmed, settings);
        Assert.False(res.Success);
        Assert.Contains("安全拦截", res.Summary);
        Assert.Equal(0, harness.TotalExecutionCalls);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("INVALID_TOKEN_0000")]
    public async Task ExecuteAsync_BlocksDestructiveWorkflow_WhenTokenIsMissingOrMismatched_EvenIfCheckboxAccepted(string? badToken)
    {
        using var scope = new TempTestScope(nameof(ExecuteAsync_BlocksDestructiveWorkflow_WhenTokenIsMissingOrMismatched_EvenIfCheckboxAccepted));
        string validIso = scope.SubPath("win11.iso");
        string peWim = scope.SubPath("wepe.wim");
        string peSdi = scope.SubPath("wepe.sdi");
        await File.WriteAllBytesAsync(validIso, new byte[1024]);
        await File.WriteAllBytesAsync(peWim, new byte[512]);
        await File.WriteAllBytesAsync(peSdi, new byte[128]);

        string sysRoot = SystemDriveRoot();
        var harness = new ServiceHarness(scope, new[] { CreateSystemDisk(0, sysRoot), CreateEligibleUsbDisk(5) });
        var settings = CreateTestSettings(scope);

        // Compute token for a DIFFERENT target/workflow to test mismatch
        var otherRequest = new AutoModeExecutionRequest(
            AutoWorkflowKind.OsReinstall, validIso, 1, NonSystemDriveRoot(), null, null, null, CreateSafeDefaults(), DryRun: false, true, null);
        string mismatchedToken = badToken ?? harness.Service.ComputeConfirmationToken(otherRequest);

        var targetRequest = new AutoModeExecutionRequest(
            Workflow: AutoWorkflowKind.UsbBootCreator,
            ImagePath: validIso,
            ImageIndex: 1,
            TargetRootOrFolder: sysRoot,
            TargetUsbDiskNumber: 5,
            PeWimPath: peWim,
            PeSdiPath: peSdi,
            Defaults: CreateSafeDefaults(),
            DryRun: false,
            ExplicitConfirmationAccepted: true,
            ConfirmationToken: badToken is null ? mismatchedToken : badToken);

        OperationResult res = await harness.Service.ExecuteAsync(targetRequest, settings);
        Assert.False(res.Success);
        Assert.Contains("安全拦截", res.Summary);
        Assert.Equal(0, harness.TotalExecutionCalls);

        // Also test same workflow with token computed for a different target disk number
        string disk6Token = harness.Service.ComputeConfirmationToken(targetRequest with { TargetUsbDiskNumber = 6 });
        OperationResult resMismatch = await harness.Service.ExecuteAsync(targetRequest with { ConfirmationToken = disk6Token }, settings);
        Assert.False(resMismatch.Success);
        Assert.Equal(0, harness.TotalExecutionCalls);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ExecuteAsync_BlocksFormatTargetBeforeDeploy_OnFixedPartitions_EvenWhenConfirmed(bool dryRun)
    {
        using var scope = new TempTestScope($"{nameof(ExecuteAsync_BlocksFormatTargetBeforeDeploy_OnFixedPartitions_EvenWhenConfirmed)}_{dryRun}");
        string validIso = scope.SubPath("win11.iso");
        await File.WriteAllBytesAsync(validIso, new byte[1024]);

        string sysRoot = SystemDriveRoot();
        string dataRoot = NonSystemDriveRoot();
        var harness = new ServiceHarness(scope, new[] { CreateSystemDisk(0, sysRoot, dataRoot) });
        var settings = CreateTestSettings(scope);

        var unsafeDefaults = CreateSafeDefaults() with { FormatTargetBeforeDeploy = true };
        var req = new AutoModeExecutionRequest(
            Workflow: AutoWorkflowKind.OsReinstall,
            ImagePath: validIso,
            ImageIndex: 1,
            TargetRootOrFolder: dataRoot,
            TargetUsbDiskNumber: null,
            PeWimPath: null,
            PeSdiPath: null,
            Defaults: unsafeDefaults,
            DryRun: dryRun,
            ExplicitConfirmationAccepted: true,
            ConfirmationToken: null);

        req = req with { ConfirmationToken = harness.Service.ComputeConfirmationToken(req) };

        OperationResult res = await harness.Service.ExecuteAsync(req, settings);
        Assert.False(res.Success);
        Assert.Contains("安全拦截", res.Summary);
        Assert.Equal(0, harness.TotalExecutionCalls);
    }

    [Fact]
    public async Task ExecuteAsync_UsbBootCreator_ReVerifiesUsbEligibilityBeforeExecution()
    {
        using var scope = new TempTestScope(nameof(ExecuteAsync_UsbBootCreator_ReVerifiesUsbEligibilityBeforeExecution));
        string peWim = scope.SubPath("wepe.wim");
        string peSdi = scope.SubPath("wepe.sdi");
        await File.WriteAllBytesAsync(peWim, new byte[512]);
        await File.WriteAllBytesAsync(peSdi, new byte[128]);

        var harness = new ServiceHarness(scope, new[] { CreateEligibleUsbDisk(7) });
        var settings = CreateTestSettings(scope);

        var req = new AutoModeExecutionRequest(
            Workflow: AutoWorkflowKind.UsbBootCreator,
            ImagePath: null,
            ImageIndex: 1,
            TargetRootOrFolder: null,
            TargetUsbDiskNumber: 7,
            PeWimPath: peWim,
            PeSdiPath: peSdi,
            Defaults: CreateSafeDefaults(),
            DryRun: false,
            ExplicitConfirmationAccepted: true,
            ConfirmationToken: null);
        req = req with { ConfirmationToken = harness.Service.ComputeConfirmationToken(req) };

        // Simulate disk 7 becoming a non-removable system/fixed disk right before ExecuteAsync
        harness.DiskInspector.Disks = new[]
        {
            new DiskInfo(
                DiskNumber: 7,
                FriendlyName: "Fixed SATA Disk",
                BusType: 11,
                BusTypeName: "SATA",
                PartitionStyle: PartitionStyle.Gpt,
                SizeBytes: 500L * 1024 * 1024 * 1024,
                IsBoot: true,
                IsSystem: true,
                IsRemovable: false,
                MediaType: "SSD",
                Partitions: Array.Empty<PartitionInfo>(),
                Volumes: Array.Empty<VolumeInfo>())
        };

        OperationResult res = await harness.Service.ExecuteAsync(req, settings);
        Assert.False(res.Success);
        Assert.Contains("安全拦截", res.Summary);
        Assert.Equal(0, harness.UsbCreator.CreateCalls);
    }

    [Fact]
    public async Task ExecuteAsync_OsReinstall_RoutesSystemDriveToPrepareDeployment_AndNonSystemToDirectDeployWithoutFormat()
    {
        using var scope = new TempTestScope(nameof(ExecuteAsync_OsReinstall_RoutesSystemDriveToPrepareDeployment_AndNonSystemToDirectDeployWithoutFormat));
        string validIso = scope.SubPath("win11.iso");
        await File.WriteAllBytesAsync(validIso, new byte[1024]);

        string sysRoot = SystemDriveRoot();
        string dataRoot = NonSystemDriveRoot();
        var harness = new ServiceHarness(scope, new[] { CreateSystemDisk(0, sysRoot, dataRoot) });
        var settings = CreateTestSettings(scope);

        // 1. SystemDrive -> must call PrepareDeploymentAsync, NEVER DirectDeployAsync
        var sysReq = new AutoModeExecutionRequest(
            Workflow: AutoWorkflowKind.OsReinstall,
            ImagePath: validIso,
            ImageIndex: 1,
            TargetRootOrFolder: sysRoot,
            TargetUsbDiskNumber: null,
            PeWimPath: null,
            PeSdiPath: null,
            Defaults: CreateSafeDefaults(),
            DryRun: false,
            ExplicitConfirmationAccepted: true,
            ConfirmationToken: null);
        sysReq = sysReq with { ConfirmationToken = harness.Service.ComputeConfirmationToken(sysReq) };

        OperationResult sysRes = await harness.Service.ExecuteAsync(sysReq, settings);
        Assert.True(sysRes.Success, sysRes.ErrorDetail);
        Assert.Equal(1, harness.ImageDeploy.PrepareCalls);
        Assert.Equal(0, harness.DirectDeploy.DirectDeployCalls);

        // 2. Non-system NTFS partition -> calls DirectDeployAsync with formatTarget: false
        var dataReq = sysReq with { TargetRootOrFolder = dataRoot };
        dataReq = dataReq with { ConfirmationToken = harness.Service.ComputeConfirmationToken(dataReq) };

        OperationResult dataRes = await harness.Service.ExecuteAsync(dataReq, settings);
        Assert.True(dataRes.Success, dataRes.ErrorDetail);
        Assert.Equal(1, harness.DirectDeploy.DirectDeployCalls);
        Assert.False(harness.DirectDeploy.LastFormatTarget);
        Assert.False(harness.DirectDeploy.LastSetOneTimeBoot);
    }

    [Theory]
    [InlineData(AutoWorkflowKind.OsReinstall)]
    [InlineData(AutoWorkflowKind.WinPeProvision)]
    [InlineData(AutoWorkflowKind.UsbBootCreator)]
    public async Task ExecuteAsync_AllowsExecution_InDryRunOrWithMatchingConfirmationToken(AutoWorkflowKind workflow)
    {
        using var scope = new TempTestScope($"{nameof(ExecuteAsync_AllowsExecution_InDryRunOrWithMatchingConfirmationToken)}_{workflow}");
        string validIso = scope.SubPath("win11.iso");
        string peWim = scope.SubPath("wepe.wim");
        string peSdi = scope.SubPath("wepe.sdi");
        await File.WriteAllBytesAsync(validIso, new byte[1024]);
        await File.WriteAllBytesAsync(peWim, new byte[512]);
        await File.WriteAllBytesAsync(peSdi, new byte[128]);

        string sysRoot = SystemDriveRoot();
        var harness = new ServiceHarness(scope, new[] { CreateSystemDisk(0, sysRoot), CreateEligibleUsbDisk(5) });
        var settings = CreateTestSettings(scope);

        // DryRun=true does not require explicit confirmation
        var dryReq = new AutoModeExecutionRequest(
            Workflow: workflow,
            ImagePath: validIso,
            ImageIndex: 1,
            TargetRootOrFolder: sysRoot,
            TargetUsbDiskNumber: 5,
            PeWimPath: peWim,
            PeSdiPath: peSdi,
            Defaults: CreateSafeDefaults(),
            DryRun: true,
            ExplicitConfirmationAccepted: false,
            ConfirmationToken: null);

        OperationResult dryRes = await harness.Service.ExecuteAsync(dryReq, settings);
        Assert.True(dryRes.Success, dryRes.ErrorDetail);
        Assert.Equal(1, harness.TotalExecutionCalls);

        // Live mode with matching confirmation token succeeds
        var liveBase = dryReq with { DryRun = false, ExplicitConfirmationAccepted = true };
        var liveReq = liveBase with { ConfirmationToken = harness.Service.ComputeConfirmationToken(liveBase) };

        OperationResult liveRes = await harness.Service.ExecuteAsync(liveReq, settings);
        Assert.True(liveRes.Success, liveRes.ErrorDetail);
        Assert.Equal(2, harness.TotalExecutionCalls);
    }

    [Fact]
    public async Task SettingsService_RoundTrip_PreservesAllFourThemesAndPreferredMode()
    {
        using var scope = new TempTestScope(nameof(SettingsService_RoundTrip_PreservesAllFourThemesAndPreferredMode));
        string settingsPath = scope.SubPath("settings.json");

        var svc = new SettingsService(settingsPath, scope.Log);
        AppSettings initial = await svc.LoadAsync();
        Assert.Equal(AppMode.Full, initial.PreferredMode);
        Assert.Equal(UiTheme.Dark, initial.UiTheme);

        foreach (UiTheme theme in new[] { UiTheme.CompactClassic, UiTheme.HighContrastGraphite, UiTheme.Light, UiTheme.Dark })
        {
            AppMode expectedMode = theme is UiTheme.CompactClassic or UiTheme.HighContrastGraphite
                ? AppMode.Auto
                : AppMode.Full;

            var updated = new AppSettings
            {
                WorkingDirectory = initial.WorkingDirectory,
                DownloadDirectory = initial.DownloadDirectory,
                SystemBackupDirectory = initial.SystemBackupDirectory,
                UserBackupDirectory = initial.UserBackupDirectory,
                UiTheme = theme,
                PreferredMode = expectedMode
            };

            await svc.SaveAsync(updated);

            var reloadedSvc = new SettingsService(settingsPath, scope.Log);
            AppSettings reloaded = await reloadedSvc.LoadAsync();
            Assert.Equal(theme, reloaded.UiTheme);
            Assert.Equal(expectedMode, reloaded.PreferredMode);
        }
    }

    private static AppSettings CreateTestSettings(TempTestScope scope) => new()
    {
        WorkingDirectory = scope.SubPath("workspace"),
        DownloadDirectory = scope.SubPath("downloads"),
        SystemBackupDirectory = scope.SubPath("sys_backups"),
        UserBackupDirectory = scope.SubPath("user_backups")
    };

    private static AutoModeSafeDefaults CreateSafeDefaults() => new(
        ExportDrivers: true,
        InjectUnattend: true,
        BypassWin11Requirements: true,
        ForceLocalAdmin: true,
        FormatTargetBeforeDeploy: false,
        IncludeCa2023Boot: true,
        UsbLayout: UsbPartitionLayout.UefiPlusData,
        UsbFileSystem: UsbFileSystem.ExFat,
        BcdBootMode: BcdBootMode.AddLast,
        BcdTimeoutSeconds: 10,
        UseOfflineWinPeForSystemDrive: true);

    private static DiskInfo CreateSystemDisk(int diskNumber, string sysRoot, string? dataRoot = null)
    {
        var partitions = new List<PartitionInfo>
        {
            new(diskNumber, 1, sysRoot.TrimEnd('\\'), "Basic", "", 200L * 1024 * 1024 * 1024, 1024 * 1024, IsBoot: true, IsSystem: true, IsActive: false)
        };
        var volumes = new List<VolumeInfo>
        {
            new(sysRoot.TrimEnd('\\'), "Windows", "NTFS", "Fixed", 100L * 1024 * 1024 * 1024, 200L * 1024 * 1024 * 1024, "Off")
        };

        if (!string.IsNullOrWhiteSpace(dataRoot))
        {
            partitions.Add(new PartitionInfo(diskNumber, 2, dataRoot.TrimEnd('\\'), "Basic", "", 200L * 1024 * 1024 * 1024, 210L * 1024 * 1024 * 1024, IsBoot: false, IsSystem: false, IsActive: false));
            volumes.Add(new VolumeInfo(dataRoot.TrimEnd('\\'), "Data", "NTFS", "Fixed", 150L * 1024 * 1024 * 1024, 200L * 1024 * 1024 * 1024, "Off"));
        }

        return new DiskInfo(
            DiskNumber: diskNumber,
            FriendlyName: "NVMe SSD",
            BusType: 17,
            BusTypeName: "NVMe",
            PartitionStyle: PartitionStyle.Gpt,
            SizeBytes: 512L * 1024 * 1024 * 1024,
            IsBoot: true,
            IsSystem: true,
            IsRemovable: false,
            MediaType: "SSD",
            Partitions: partitions,
            Volumes: volumes);
    }

    private static DiskInfo CreateEligibleUsbDisk(int diskNumber) => new(
        DiskNumber: diskNumber,
        FriendlyName: "Simulated USB 64GB",
        BusType: 7,
        BusTypeName: "USB",
        PartitionStyle: PartitionStyle.Mbr,
        SizeBytes: 64L * 1024 * 1024 * 1024,
        IsBoot: false,
        IsSystem: false,
        IsRemovable: true,
        MediaType: "Removable Media",
        Partitions: Array.Empty<PartitionInfo>(),
        Volumes: Array.Empty<VolumeInfo>());

    private sealed class ServiceHarness
    {
        public FakeDiskInspector DiskInspector { get; }
        public FakeWinPeService WinPe { get; }
        public FakeImageDeployService ImageDeploy { get; }
        public FakeDirectDeployService DirectDeploy { get; }
        public FakeUsbCreatorService UsbCreator { get; }
        public FakeUserDataBackupService UserDataBackup { get; }
        public AutoModeService Service { get; }

        public IReadOnlyList<(string WimPath, string SdiPath, string Label)> PeAssets
        {
            get => WinPe.Assets;
            set => WinPe.Assets = value;
        }

        public int TotalExecutionCalls =>
            WinPe.ProvisionCalls +
            ImageDeploy.PrepareCalls +
            DirectDeploy.DirectDeployCalls +
            UsbCreator.CreateCalls +
            UserDataBackup.BackupCalls;

        public ServiceHarness(TempTestScope scope, IReadOnlyList<DiskInfo> initialDisks)
        {
            DiskInspector = new FakeDiskInspector(initialDisks);
            WinPe = new FakeWinPeService();
            ImageDeploy = new FakeImageDeployService();
            DirectDeploy = new FakeDirectDeployService();
            UsbCreator = new FakeUsbCreatorService();
            UserDataBackup = new FakeUserDataBackupService();
            Service = new AutoModeService(
                DiskInspector,
                WinPe,
                ImageDeploy,
                DirectDeploy,
                UsbCreator,
                UserDataBackup,
                scope.Log);
        }
    }

    private sealed class FakeDiskInspector(IReadOnlyList<DiskInfo> disks) : IDiskInspector
    {
        public IReadOnlyList<DiskInfo> Disks { get; set; } = disks;
        public Task<IReadOnlyList<DiskInfo>> GetDisksAsync(CancellationToken ct = default) => Task.FromResult(Disks);
    }

    private sealed class FakeWinPeService : IWinPeService
    {
        public IReadOnlyList<(string WimPath, string SdiPath, string Label)> Assets { get; set; } = Array.Empty<(string, string, string)>();
        public int ProvisionCalls { get; private set; }

        public Task<IReadOnlyList<(string WimPath, string SdiPath, string Label)>> DiscoverLocalPeAssetsAsync(CancellationToken ct = default) =>
            Task.FromResult(Assets);

        public Task<OperationPlan> PreviewProvisionAsync(WinPeProvisionRequest request, CancellationToken ct = default)
        {
            bool ok = !string.IsNullOrWhiteSpace(request.WimPath) && File.Exists(request.WimPath) &&
                      !string.IsNullOrWhiteSpace(request.SdiPath) && File.Exists(request.SdiPath);
            return Task.FromResult(new OperationPlan(
                "WinPE Provision",
                IsDestructive: true,
                DryRun: false,
                PlannedCommands: ok ? new[] { $"bcdedit /create {request.LoaderGuid}" } : Array.Empty<string>(),
                TargetPaths: ok ? new[] { request.WimPath, request.SdiPath } : Array.Empty<string>(),
                SafetyWarnings: Array.Empty<string>(),
                CanExecute: ok,
                BlockingReason: ok ? null : "未找到有效的 WinPE WIM/SDI 文件。"));
        }

        public Task<OperationResult> ProvisionAsync(WinPeProvisionRequest request, bool dryRun, IProgress<OperationProgress>? progress = null, CancellationToken ct = default)
        {
            ProvisionCalls++;
            return Task.FromResult(new OperationResult(true, $"WinPE Provisioned (dryRun={dryRun})", Array.Empty<string>(), Array.Empty<string>()));
        }

        public Task<OperationResult> RemoveAsync(string loaderGuid, string? sdiGuid, string? storePath = null, bool dryRun = false, CancellationToken ct = default) =>
            Task.FromResult(new OperationResult(true, "Removed", Array.Empty<string>(), Array.Empty<string>()));
    }

    private sealed class FakeImageDeployService : IImageDeployService
    {
        public int PrepareCalls { get; private set; }

        public Task<WimImageMetadata> InspectImageAsync(string imagePath, CancellationToken ct = default) =>
            Task.FromResult(new WimImageMetadata(imagePath, ImageFormat.Iso, Array.Empty<ImageIndexInfo>(), true, "Fake"));

        public string GenerateUnattendXml(string edition, string architecture, string computerName, string locale) => "<unattend />";

        public Task<OperationPlan> PreviewDeploymentAsync(DeploymentRequest request, CancellationToken ct = default) =>
            Task.FromResult(new OperationPlan(
                "Prepare Deployment",
                IsDestructive: true,
                DryRun: false,
                PlannedCommands: new[] { $"dism /Prepare -> {request.TargetPartitionRoot}" },
                TargetPaths: new[] { request.TargetPartitionRoot },
                SafetyWarnings: Array.Empty<string>(),
                CanExecute: true,
                BlockingReason: null));

        public Task<OperationResult> PrepareDeploymentAsync(DeploymentRequest request, bool dryRun, IProgress<OperationProgress>? progress = null, CancellationToken ct = default)
        {
            PrepareCalls++;
            return Task.FromResult(new OperationResult(true, $"Prepared (dryRun={dryRun})", Array.Empty<string>(), Array.Empty<string>()));
        }
    }

    private sealed class FakeDirectDeployService : IDirectDeployService
    {
        public int DirectDeployCalls { get; private set; }
        public bool LastFormatTarget { get; private set; }
        public bool LastSetOneTimeBoot { get; private set; }

        public string GenerateUnattendXml(UnattendOptions options) => "<unattend />";

        public Task<OperationPlan> PreviewDirectDeployAsync(DeploymentRequest request, UnattendOptions? unattendOptions = null, bool formatTarget = false, CancellationToken ct = default) =>
            Task.FromResult(new OperationPlan(
                "Direct Deploy",
                IsDestructive: true,
                DryRun: false,
                PlannedCommands: new[] { $"dism /Apply-Image -> {request.TargetPartitionRoot}" },
                TargetPaths: new[] { request.TargetPartitionRoot },
                SafetyWarnings: Array.Empty<string>(),
                CanExecute: true,
                BlockingReason: null));

        public Task<OperationResult> DirectDeployAsync(DeploymentRequest request, UnattendOptions? unattendOptions, bool formatTarget, bool setOneTimeBoot, bool dryRun, IProgress<OperationProgress>? progress = null, CancellationToken ct = default)
        {
            DirectDeployCalls++;
            LastFormatTarget = formatTarget;
            LastSetOneTimeBoot = setOneTimeBoot;
            return Task.FromResult(new OperationResult(true, $"Direct Deployed (dryRun={dryRun})", Array.Empty<string>(), Array.Empty<string>()));
        }
    }

    private sealed class FakeUsbCreatorService : IUsbCreatorService
    {
        public int CreateCalls { get; private set; }

        public Task<OperationPlan> PreviewAsync(UsbCreationRequest request, CancellationToken ct = default) =>
            Task.FromResult(new OperationPlan(
                "USB Boot Creator",
                IsDestructive: true,
                DryRun: false,
                PlannedCommands: new[] { $"diskpart select disk {request.TargetDiskNumber}" },
                TargetPaths: new[] { $"Disk {request.TargetDiskNumber}" },
                SafetyWarnings: Array.Empty<string>(),
                CanExecute: true,
                BlockingReason: null));

        public Task<OperationResult> CreateAsync(UsbCreationRequest request, bool dryRun, IProgress<OperationProgress>? progress = null, CancellationToken ct = default)
        {
            CreateCalls++;
            return Task.FromResult(new OperationResult(true, $"USB Created (dryRun={dryRun})", Array.Empty<string>(), Array.Empty<string>()));
        }
    }

    private sealed class FakeUserDataBackupService : IUserDataBackupService
    {
        public int BackupCalls { get; private set; }

        public Task<OperationResult> BackupAsync(UserDataSelection selection, bool dryRun, IProgress<OperationProgress>? progress = null, CancellationToken ct = default)
        {
            BackupCalls++;
            return Task.FromResult(new OperationResult(true, $"Backup Done (dryRun={dryRun})", Array.Empty<string>(), Array.Empty<string>()));
        }

        public Task<OperationResult> RestoreAsync(string backupRootDirectory, string? customRestoreRoot = null, bool overwriteExisting = true, bool dryRun = false, IProgress<OperationProgress>? progress = null, CancellationToken ct = default) =>
            Task.FromResult(new OperationResult(true, "Restore Done", Array.Empty<string>(), Array.Empty<string>()));
    }
}
