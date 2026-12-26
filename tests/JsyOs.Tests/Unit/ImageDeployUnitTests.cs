using System.Xml.Linq;
using JsyOs.Core.Abstractions;
using JsyOs.Core.Models;
using JsyOs.System.Services;
using Xunit;

namespace JsyOs.Tests.Unit;

public sealed class ImageDeployUnitTests
{
    [Fact]
    public void GenerateUnattendXml_ProducesValidXml_WithComputerNameLocaleAndAmd64()
    {
        using var scope = new TempTestScope(nameof(GenerateUnattendXml_ProducesValidXml_WithComputerNameLocaleAndAmd64));
        var winPe = new WinPeService(scope.Runner, new BcdService(scope.Runner, scope.Log), scope.Log);
        var service = new ImageDeployService(scope.Runner, winPe, scope.Log);

        string xml = service.GenerateUnattendXml("Professional", "x64", "JSYOS-TEST-PC", "zh-CN");
        var doc = XDocument.Parse(xml);

        XNamespace ns = "urn:schemas-microsoft-com:unattend";
        Assert.Equal("unattend", doc.Root?.Name.LocalName);

        var compNames = doc.Descendants(ns + "ComputerName").Select(e => e.Value).ToList();
        Assert.Contains("JSYOS-TEST-PC", compNames);

        var uiLangs = doc.Descendants(ns + "UILanguage").Select(e => e.Value).ToList();
        Assert.Contains("zh-CN", uiLangs);

        var arches = doc.Descendants(ns + "component").Attributes("processorArchitecture").Select(a => a.Value).ToList();
        Assert.NotEmpty(arches);
        Assert.All(arches, a => Assert.Equal("amd64", a));
    }

    [Fact]
    public async Task InspectImageAsync_ValidatesGhoMagicBytes_AndRejectsInvalidOrMissingFiles()
    {
        using var scope = new TempTestScope(nameof(InspectImageAsync_ValidatesGhoMagicBytes_AndRejectsInvalidOrMissingFiles));
        var winPe = new WinPeService(scope.Runner, new BcdService(scope.Runner, scope.Log), scope.Log);
        var service = new ImageDeployService(scope.Runner, winPe, scope.Log);

        // 1. Valid Ghost magic header (0xFE 0xEF)
        string validGho = scope.SubPath("valid.gho");
        await File.WriteAllBytesAsync(validGho, new byte[] { 0xFE, 0xEF, 0x01, 0x02, 0x00, 0x00 });
        var validMeta = await service.InspectImageAsync(validGho);
        Assert.True(validMeta.IsValid);
        Assert.Equal(ImageFormat.Gho, validMeta.Format);
        Assert.Single(validMeta.Images);

        // 2. Invalid Ghost magic header
        string badGho = scope.SubPath("bad.gho");
        await File.WriteAllBytesAsync(badGho, new byte[] { 0x50, 0x4B, 0x03, 0x04 });
        var badMeta = await service.InspectImageAsync(badGho);
        Assert.False(badMeta.IsValid);
        Assert.Equal(ImageFormat.Gho, badMeta.Format);

        // 3. Unsupported extension
        string txtPath = scope.SubPath("notes.txt");
        await File.WriteAllTextAsync(txtPath, "hello");
        var txtMeta = await service.InspectImageAsync(txtPath);
        Assert.False(txtMeta.IsValid);
        Assert.Equal(ImageFormat.Unknown, txtMeta.Format);

        // 4. Nonexistent file
        var missingMeta = await service.InspectImageAsync(scope.SubPath("does_not_exist.wim"));
        Assert.False(missingMeta.IsValid);
    }

    [Fact]
    public async Task PrepareDeploymentAsync_WhenNoValidWinPeEntryExists_InvokesProvisionAsync()
    {
        using var scope = new TempTestScope(nameof(PrepareDeploymentAsync_WhenNoValidWinPeEntryExists_InvokesProvisionAsync));
        var orphanedEntry = new BcdEntry(
            Identifier: "{0db61bc1-4b2f-4c2e-b2c2-282841c096b4}",
            EntryType: "Windows Boot Loader",
            Description: "Orphaned PE",
            Device: @"ramdisk=[G:]\JSYOS\jsy11pe.wim,{97f54654-9745-4b9c-aeab-907558fe1510}",
            OsDevice: @"ramdisk=[G:]\JSYOS\jsy11pe.wim,{97f54654-9745-4b9c-aeab-907558fe1510}",
            Path: @"\windows\system32\boot\winload.efi",
            SdiDevice: "partition=G:",
            SdiPath: @"\JSYOS\boot.sdi",
            IsWinPe: true,
            AssetExistsOnDisk: false,
            ReferencedAssetPath: @"G:\JSYOS\jsy11pe.wim");

        var stubBcd = new StubBcdService(new BcdStoreSnapshot(
            StorePath: null,
            BootManagerDefault: "{current}",
            BootManagerTimeout: 10,
            DisplayOrder: new[] { "{current}", orphanedEntry.Identifier },
            BootSequence: Array.Empty<string>(),
            Entries: new[] { orphanedEntry }));

        var stubWinPe = new StubWinPeService(new[] { (@"C:\WEPE\WEPE64.WIM", @"C:\WEPE\WEPE.SDI", "WEPE x64") });
        var deploy = new ImageDeployService(scope.Runner, stubWinPe, scope.Log, stubBcd);

        var req = new DeploymentRequest(
            SourceImagePath: @"C:\WEPE\WEPE64.WIM",
            ImageIndex: 1,
            TargetPartitionRoot: @"C:\",
            WorkingDirectory: scope.SubPath("work"),
            ExportDrivers: false,
            InjectUnattend: true,
            InjectWin7NvmeUsb3: false,
            AutoUnlockBitLocker: false);

        OperationResult res = await deploy.PrepareDeploymentAsync(req, dryRun: false);
        Assert.True(res.Success, res.ErrorDetail);
        Assert.Equal(1, stubWinPe.ProvisionCallCount);
        Assert.NotNull(stubWinPe.LastProvisionRequest);
        Assert.Equal(@"C:\WEPE\WEPE64.WIM", stubWinPe.LastProvisionRequest!.WimPath);
        Assert.Contains(res.ExecutedCommands, c => c.Contains("StubProvision", StringComparison.Ordinal));
    }

    [Fact]
    public async Task PrepareDeploymentAsync_WhenNoValidWinPeAndNoLocalAssets_FailsCleanly()
    {
        using var scope = new TempTestScope(nameof(PrepareDeploymentAsync_WhenNoValidWinPeAndNoLocalAssets_FailsCleanly));
        var stubBcd = new StubBcdService(new BcdStoreSnapshot(
            StorePath: null,
            BootManagerDefault: "{current}",
            BootManagerTimeout: 10,
            DisplayOrder: new[] { "{current}" },
            BootSequence: Array.Empty<string>(),
            Entries: Array.Empty<BcdEntry>()));

        var stubWinPe = new StubWinPeService(Array.Empty<(string, string, string)>());
        var deploy = new ImageDeployService(scope.Runner, stubWinPe, scope.Log, stubBcd);

        var req = new DeploymentRequest(
            SourceImagePath: @"C:\WEPE\WEPE64.WIM",
            ImageIndex: 1,
            TargetPartitionRoot: @"C:\",
            WorkingDirectory: scope.SubPath("work"),
            ExportDrivers: false,
            InjectUnattend: false,
            InjectWin7NvmeUsb3: false,
            AutoUnlockBitLocker: false);

        OperationResult res = await deploy.PrepareDeploymentAsync(req, dryRun: false);
        Assert.False(res.Success);
        Assert.Equal(0, stubWinPe.ProvisionCallCount);
        Assert.Contains("WinPE", res.Summary, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task PrepareDeploymentAsync_WhenActiveValidWinPeExists_VerifiesWithoutDuplicating()
    {
        using var scope = new TempTestScope(nameof(PrepareDeploymentAsync_WhenActiveValidWinPeExists_VerifiesWithoutDuplicating));
        var activeEntry = new BcdEntry(
            Identifier: "{88888866-7880-46de-8439-4fc3d0fb4ce6}",
            EntryType: "Windows Boot Loader",
            Description: "微 PE 工具箱",
            Device: @"ramdisk=[C:]\WEPE\WEPE64.WIM,{888885bd-e62a-4d9f-b133-f2551f11e866}",
            OsDevice: @"ramdisk=[C:]\WEPE\WEPE64.WIM,{888885bd-e62a-4d9f-b133-f2551f11e866}",
            Path: @"\windows\system32\boot\winload.efi",
            SdiDevice: "partition=C:",
            SdiPath: @"\WEPE\WEPE.SDI",
            IsWinPe: true,
            AssetExistsOnDisk: true,
            ReferencedAssetPath: @"C:\WEPE\WEPE64.WIM");

        var stubBcd = new StubBcdService(new BcdStoreSnapshot(
            StorePath: null,
            BootManagerDefault: "{current}",
            BootManagerTimeout: 10,
            DisplayOrder: new[] { "{current}", activeEntry.Identifier },
            BootSequence: Array.Empty<string>(),
            Entries: new[] { activeEntry }));

        var stubWinPe = new StubWinPeService(new[] { (@"C:\WEPE\WEPE64.WIM", @"C:\WEPE\WEPE.SDI", "WEPE x64") });
        var deploy = new ImageDeployService(scope.Runner, stubWinPe, scope.Log, stubBcd);

        var req = new DeploymentRequest(
            SourceImagePath: @"C:\WEPE\WEPE64.WIM",
            ImageIndex: 1,
            TargetPartitionRoot: @"C:\",
            WorkingDirectory: scope.SubPath("work"),
            ExportDrivers: false,
            InjectUnattend: false,
            InjectWin7NvmeUsb3: false,
            AutoUnlockBitLocker: false);

        OperationResult res = await deploy.PrepareDeploymentAsync(req, dryRun: false);
        Assert.True(res.Success, res.ErrorDetail);
        Assert.Equal(0, stubWinPe.ProvisionCallCount);
        Assert.Contains(res.ExecutedCommands, c => c.Contains("Verified active WinPE BCD entry", StringComparison.Ordinal) && c.Contains(activeEntry.Identifier, StringComparison.OrdinalIgnoreCase));
    }

    private sealed class StubBcdService(BcdStoreSnapshot snapshot) : IBcdService
    {
        public Task<BcdStoreSnapshot> EnumerateAsync(string? storePath = null, CancellationToken ct = default) =>
            Task.FromResult(snapshot);

        public Task<string> ExportBackupAsync(string backupFilePath, string? storePath = null, CancellationToken ct = default) =>
            Task.FromResult(backupFilePath);
    }

    private sealed class StubWinPeService(IReadOnlyList<(string WimPath, string SdiPath, string Label)> assets) : IWinPeService
    {
        public int ProvisionCallCount { get; private set; }
        public WinPeProvisionRequest? LastProvisionRequest { get; private set; }

        public Task<IReadOnlyList<(string WimPath, string SdiPath, string Label)>> DiscoverLocalPeAssetsAsync(CancellationToken ct = default) =>
            Task.FromResult(assets);

        public Task<OperationPlan> PreviewProvisionAsync(WinPeProvisionRequest request, CancellationToken ct = default) =>
            throw new NotSupportedException();

        public Task<OperationResult> ProvisionAsync(
            WinPeProvisionRequest request,
            bool dryRun,
            IProgress<OperationProgress>? progress = null,
            CancellationToken ct = default)
        {
            ProvisionCallCount++;
            LastProvisionRequest = request;
            return Task.FromResult(new OperationResult(
                true,
                "Stub provisioned",
                new[] { $"StubProvision {request.LoaderGuid} -> {request.WimPath}" },
                Array.Empty<string>()));
        }

        public Task<OperationResult> RemoveAsync(string loaderGuid, string? sdiGuid, string? storePath = null, bool dryRun = false, CancellationToken ct = default) =>
            throw new NotSupportedException();
    }
}
