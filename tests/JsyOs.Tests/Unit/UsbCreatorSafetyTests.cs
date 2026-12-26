using JsyOs.Core.Abstractions;
using JsyOs.Core.Models;
using JsyOs.System.Services;
using Xunit;

namespace JsyOs.Tests.Unit;

public sealed class UsbCreatorSafetyTests
{
    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(4)]
    public async Task UsbCreator_RefusesSystemBootFixedAndMissingDisks(int diskNumber)
    {
        using var scope = new TempTestScope($"{nameof(UsbCreator_RefusesSystemBootFixedAndMissingDisks)}_{diskNumber}");
        var fakeDisks = new FakeDiskInspector(new[]
        {
            new DiskInfo(0, "NVMe System", 17, "NVMe", PartitionStyle.Gpt, 512L * 1024 * 1024 * 1024, IsBoot: true, IsSystem: true, IsRemovable: false, "SSD", Array.Empty<PartitionInfo>(), Array.Empty<VolumeInfo>()),
            new DiskInfo(1, "SATA Fixed", 11, "SATA", PartitionStyle.Gpt, 1000L * 1024 * 1024 * 1024, IsBoot: false, IsSystem: false, IsRemovable: false, "HDD", Array.Empty<PartitionInfo>(), Array.Empty<VolumeInfo>()),
            new DiskInfo(2, "System USB", 7, "USB", PartitionStyle.Gpt, 64L * 1024 * 1024 * 1024, IsBoot: false, IsSystem: true, IsRemovable: true, "Removable Media", Array.Empty<PartitionInfo>(), Array.Empty<VolumeInfo>()),
            new DiskInfo(3, "Zero-Byte Card Reader", 7, "USB", PartitionStyle.Raw, 0L, IsBoot: false, IsSystem: false, IsRemovable: true, "Unspecified", Array.Empty<PartitionInfo>(), Array.Empty<VolumeInfo>())
            // Disk 4 intentionally absent (missing disk)
        });
        var usb = new UsbCreatorService(scope.Runner, fakeDisks, new FakeImageDeployService(), scope.Log);

        var req = new UsbCreationRequest(
            TargetDiskNumber: diskNumber,
            Layout: UsbPartitionLayout.UefiPlusData,
            DataFileSystem: UsbFileSystem.ExFat,
            VolumeLabel: "SAFE_TEST",
            PeWimPath: null,
            BootSdiPath: null,
            OsImagePath: null,
            IncludeCa2023Boot: true,
            StagingDirectory: scope.SubPath("stage"));

        var plan = await usb.PreviewAsync(req);
        Assert.False(plan.CanExecute);
        Assert.False(string.IsNullOrWhiteSpace(plan.BlockingReason));

        var result = await usb.CreateAsync(req, dryRun: true);
        Assert.False(result.Success);
    }

    [Fact]
    public async Task UsbCreator_RefusesLiveHostSystemAndBootDisks()
    {
        using var scope = new TempTestScope(nameof(UsbCreator_RefusesLiveHostSystemAndBootDisks));
        var diskInspector = new DiskInspector(scope.Runner, scope.Log);
        var hostDisks = await diskInspector.GetDisksAsync();
        var protectedDisks = hostDisks.Where(d => d.IsSystem || d.IsBoot || (!d.IsRemovable && d.BusType != 7)).ToList();
        Assert.NotEmpty(protectedDisks);

        var usb = new UsbCreatorService(scope.Runner, diskInspector, new FakeImageDeployService(), scope.Log);
        foreach (DiskInfo disk in protectedDisks)
        {
            var req = new UsbCreationRequest(
                TargetDiskNumber: disk.DiskNumber,
                Layout: UsbPartitionLayout.UefiPlusData,
                DataFileSystem: UsbFileSystem.ExFat,
                VolumeLabel: "SAFE_TEST",
                PeWimPath: null,
                BootSdiPath: null,
                OsImagePath: null,
                IncludeCa2023Boot: true,
                StagingDirectory: scope.SubPath("stage"));

            var plan = await usb.PreviewAsync(req);
            Assert.False(plan.CanExecute);
            Assert.False(string.IsNullOrWhiteSpace(plan.BlockingReason));
        }
    }

    [Fact]
    public async Task UsbCreator_DryRunAndStaging_PlansUefiPlusData_AndFat32Over4GbWimSplit_WithoutTouchingPhysicalDisk()
    {
        using var scope = new TempTestScope(nameof(UsbCreator_DryRunAndStaging_PlansUefiPlusData_AndFat32Over4GbWimSplit_WithoutTouchingPhysicalDisk));

        // Create a >4 GiB sparse dummy .wim in _test_tmp (0 clusters allocated on NTFS, cleaned on Dispose)
        string bigWimPath = scope.SubPath("install_large.wim");
        await using (var fs = new FileStream(bigWimPath, FileMode.Create, FileAccess.Write, FileShare.None))
        {
            fs.SetLength(4_500_000_000L);
        }

        string peWim = scope.SubPath("pe", "wepe64.wim");
        string peSdi = scope.SubPath("pe", "wepe.sdi");
        Directory.CreateDirectory(Path.GetDirectoryName(peWim)!);
        await File.WriteAllBytesAsync(peWim, new byte[] { 1, 2, 3, 4 });
        await File.WriteAllBytesAsync(peSdi, new byte[] { 1, 2, 3, 4 });

        string stageDir = scope.SubPath("usb_stage");
        var fakeDisks = new FakeDiskInspector(new[]
        {
            new DiskInfo(
                DiskNumber: 99,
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
                Volumes: Array.Empty<VolumeInfo>())
        });

        var usb = new UsbCreatorService(scope.Runner, fakeDisks, new FakeImageDeployService(), scope.Log);
        var req = new UsbCreationRequest(
            TargetDiskNumber: 99,
            Layout: UsbPartitionLayout.UefiPlusData,
            DataFileSystem: UsbFileSystem.Fat32,
            VolumeLabel: "JSYOS_PE",
            PeWimPath: peWim,
            BootSdiPath: peSdi,
            OsImagePath: bigWimPath,
            IncludeCa2023Boot: true,
            StagingDirectory: stageDir);

        var plan = await usb.PreviewAsync(req);
        Assert.True(plan.CanExecute, plan.BlockingReason);
        Assert.Contains(plan.PlannedCommands, c => c.Contains("convert gpt", StringComparison.OrdinalIgnoreCase));
        Assert.Contains(plan.PlannedCommands, c => c.Contains("create partition efi size=512", StringComparison.OrdinalIgnoreCase));
        Assert.Contains(plan.PlannedCommands, c => c.Contains("/Split-Image", StringComparison.OrdinalIgnoreCase) && c.Contains("install.swm", StringComparison.OrdinalIgnoreCase));
        Assert.Contains(plan.SafetyWarnings, w => w.Contains("4 GiB", StringComparison.OrdinalIgnoreCase) || w.Contains(".swm", StringComparison.OrdinalIgnoreCase));

        var result = await usb.CreateAsync(req, dryRun: true);
        Assert.True(result.Success, result.ErrorDetail);
        Assert.True(File.Exists(Path.Combine(stageDir, "diskpart_plan.txt")));
        Assert.True(File.Exists(Path.Combine(stageDir, "staging_manifest.json")));
        Assert.True(File.Exists(Path.Combine(stageDir, "boot_stage", "prepare_boot.cmd")));

        string diskpartText = await File.ReadAllTextAsync(Path.Combine(stageDir, "diskpart_plan.txt"));
        Assert.Contains("select disk 99", diskpartText);
        Assert.Contains("format fs=fat32 quick label=\"JSYEFI\"", diskpartText);
        Assert.Contains("format fs=fat32 quick label=\"JSYOS_PE\"", diskpartText);
    }

    [Fact]
    public async Task UsbCreator_DualCa2011AndCa2023_StagesDualEfiAndBootmgfwEx()
    {
        using var scope = new TempTestScope(nameof(UsbCreator_DualCa2011AndCa2023_StagesDualEfiAndBootmgfwEx));
        string peWim = scope.SubPath("pe", "wepe64.wim");
        string peSdi = scope.SubPath("pe", "wepe.sdi");
        Directory.CreateDirectory(Path.GetDirectoryName(peWim)!);
        await File.WriteAllBytesAsync(peWim, new byte[] { 1, 2, 3, 4 });
        await File.WriteAllBytesAsync(peSdi, new byte[] { 1, 2, 3, 4 });

        string stageDir = scope.SubPath("dual_ca_stage");
        var usb = new UsbCreatorService(scope.Runner, CreateFakeUsbDiskInspector(98), new FakeImageDeployService(), scope.Log);

        var req = new UsbCreationRequest(
            TargetDiskNumber: 98,
            Layout: UsbPartitionLayout.DualCa2011AndCa2023,
            DataFileSystem: UsbFileSystem.ExFat,
            VolumeLabel: "JSYOS_CA",
            PeWimPath: peWim,
            BootSdiPath: peSdi,
            OsImagePath: null,
            IncludeCa2023Boot: true,
            StagingDirectory: stageDir);

        var plan = await usb.PreviewAsync(req);
        Assert.True(plan.CanExecute, plan.BlockingReason);
        Assert.Contains(plan.PlannedCommands, c => c.Contains("<EFI_CA2011>", StringComparison.Ordinal));
        Assert.Contains(plan.PlannedCommands, c => c.Contains("<EFI_CA2023>", StringComparison.Ordinal));
        Assert.Contains(plan.PlannedCommands, c => c.Contains("bootmgfw_EX.efi", StringComparison.OrdinalIgnoreCase));

        var result = await usb.CreateAsync(req, dryRun: true);
        Assert.True(result.Success, result.ErrorDetail);

        string diskpartText = await File.ReadAllTextAsync(Path.Combine(stageDir, "diskpart_plan.txt"));
        Assert.Contains("format fs=fat32 quick label=\"EFI_CA2011\"", diskpartText);
        Assert.Contains("format fs=fat32 quick label=\"EFI_CA2023\"", diskpartText);

        string prepareBootCmd = await File.ReadAllTextAsync(Path.Combine(stageDir, "boot_stage", "prepare_boot.cmd"));
        Assert.Contains("<EFI_CA2011>", prepareBootCmd);
        Assert.Contains("<EFI_CA2023>", prepareBootCmd);
        Assert.Contains("bootmgfw_EX.efi", prepareBootCmd, StringComparison.OrdinalIgnoreCase);

        string manifestJson = await File.ReadAllTextAsync(Path.Combine(stageDir, "staging_manifest.json"));
        Assert.Contains("DualCa2011AndCa2023", manifestJson);
        Assert.Contains("\"includeCa2023Boot\": true", manifestJson);
        Assert.Contains("bootmgfw_EX.efi", manifestJson, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task UsbCreator_Over4GbIsoOnFat32_PlansMountSkipAndDismSplitWithoutTouchingDisk()
    {
        using var scope = new TempTestScope(nameof(UsbCreator_Over4GbIsoOnFat32_PlansMountSkipAndDismSplitWithoutTouchingDisk));
        string bigIsoPath = scope.SubPath("win11_large.iso");
        await using (var fs = new FileStream(bigIsoPath, FileMode.Create, FileAccess.Write, FileShare.None))
        {
            fs.SetLength(4_500_000_000L);
        }

        string peWim = scope.SubPath("pe", "wepe64.wim");
        string peSdi = scope.SubPath("pe", "wepe.sdi");
        Directory.CreateDirectory(Path.GetDirectoryName(peWim)!);
        await File.WriteAllBytesAsync(peWim, new byte[] { 1, 2, 3, 4 });
        await File.WriteAllBytesAsync(peSdi, new byte[] { 1, 2, 3, 4 });

        string stageDir = scope.SubPath("iso_fat32_stage");
        var req = new UsbCreationRequest(
            TargetDiskNumber: 97,
            Layout: UsbPartitionLayout.UefiPlusData,
            DataFileSystem: UsbFileSystem.Fat32,
            VolumeLabel: "JSYOS_ISO",
            PeWimPath: peWim,
            BootSdiPath: peSdi,
            OsImagePath: bigIsoPath,
            IncludeCa2023Boot: false,
            StagingDirectory: stageDir);

        var details = UsbCreatorService.AnalyzePlanDetails(req, "Simulated USB");
        Assert.True(details.TargetDataIsFat32);
        Assert.True(details.RequiresFat32WimSplit);
        Assert.False(details.IsFat32UnsupportedOversizedEsd);
        Assert.Contains(details.PlannedCommands, c => c.Contains("Mount-DiskImage", StringComparison.OrdinalIgnoreCase));
        Assert.Contains(details.PlannedCommands, c => c.Contains("excluding >4 GiB", StringComparison.OrdinalIgnoreCase));
        Assert.Contains(details.PlannedCommands, c => c.Contains("/Split-Image", StringComparison.OrdinalIgnoreCase) && c.Contains("install.swm", StringComparison.OrdinalIgnoreCase));

        var usb = new UsbCreatorService(scope.Runner, CreateFakeUsbDiskInspector(97), new FakeImageDeployService(), scope.Log);
        var plan = await usb.PreviewAsync(req);
        Assert.True(plan.CanExecute, plan.BlockingReason);
        Assert.Contains(plan.SafetyWarnings, w => w.Contains("ISO", StringComparison.OrdinalIgnoreCase) && w.Contains(".swm", StringComparison.OrdinalIgnoreCase));

        var result = await usb.CreateAsync(req, dryRun: true);
        Assert.True(result.Success, result.ErrorDetail);
        string manifestJson = await File.ReadAllTextAsync(Path.Combine(stageDir, "staging_manifest.json"));
        Assert.Contains("\"requiresFat32WimSplit\": true", manifestJson);
        string prepareBootCmd = await File.ReadAllTextAsync(Path.Combine(stageDir, "boot_stage", "prepare_boot.cmd"));
        Assert.Contains("/Split-Image", prepareBootCmd);
    }

    private static FakeDiskInspector CreateFakeUsbDiskInspector(int diskNumber) => new(new[]
    {
        new DiskInfo(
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
            Volumes: Array.Empty<VolumeInfo>())
    });

    private sealed class FakeDiskInspector(IReadOnlyList<DiskInfo> disks) : IDiskInspector
    {
        public Task<IReadOnlyList<DiskInfo>> GetDisksAsync(CancellationToken ct = default) => Task.FromResult(disks);
    }

    private sealed class FakeImageDeployService : IImageDeployService
    {
        public Task<WimImageMetadata> InspectImageAsync(string imagePath, CancellationToken ct = default) =>
            Task.FromResult(new WimImageMetadata(imagePath, ImageFormat.Wim, Array.Empty<ImageIndexInfo>(), true, "Fake"));

        public string GenerateUnattendXml(string edition, string architecture, string computerName, string locale) => "<unattend />";
        public Task<OperationPlan> PreviewDeploymentAsync(DeploymentRequest request, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<OperationResult> PrepareDeploymentAsync(DeploymentRequest request, bool dryRun, IProgress<OperationProgress>? progress = null, CancellationToken ct = default) => throw new NotSupportedException();
    }
}
