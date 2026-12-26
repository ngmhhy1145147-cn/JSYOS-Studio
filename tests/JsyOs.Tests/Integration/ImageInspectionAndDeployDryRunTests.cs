using System.Text;
using System.Xml.Linq;
using JsyOs.Core.Models;
using JsyOs.System.Services;
using Xunit;

namespace JsyOs.Tests.Integration;

public sealed class ImageInspectionAndDeployDryRunTests
{
    [Theory]
    [InlineData("test_pe.wim", ImageFormat.Wim, "Synthetic WinPE")]
    [InlineData("test_install.esd", ImageFormat.Esd, "Windows 11 Pro")]
    public async Task InspectImageAsync_InspectsPortableSyntheticWimAndEsdHeaders(string fileName, ImageFormat expectedFormat, string imageName)
    {
        using var scope = new TempTestScope($"{nameof(InspectImageAsync_InspectsPortableSyntheticWimAndEsdHeaders)}_{fileName}");
        string imagePath = scope.SubPath(fileName);
        await CreateSyntheticWimAsync(imagePath, imageName, totalBytes: 2_147_483_648L);

        var winPe = new WinPeService(scope.Runner, new BcdService(scope.Runner, scope.Log), scope.Log);
        var deploy = new ImageDeployService(scope.Runner, winPe, scope.Log);

        WimImageMetadata meta = await deploy.InspectImageAsync(imagePath);
        Assert.True(meta.IsValid, meta.ValidationMessage);
        Assert.Equal(expectedFormat, meta.Format);
        Assert.Single(meta.Images);
        Assert.Equal(1, meta.Images[0].Index);
        Assert.Equal(imageName, meta.Images[0].Name);
        Assert.Equal(2_147_483_648L, meta.Images[0].TotalBytes);
    }

    [Fact]
    public async Task PrepareDeploymentAsync_DryRun_StagesUnattendAndTaskFilesUnderTestTmp()
    {
        using var scope = new TempTestScope(nameof(PrepareDeploymentAsync_DryRun_StagesUnattendAndTaskFilesUnderTestTmp));
        string wimPath = scope.SubPath("install.wim");
        await CreateSyntheticWimAsync(wimPath, "Windows 11 Pro", totalBytes: 4_294_967_296L);

        var winPe = new WinPeService(scope.Runner, new BcdService(scope.Runner, scope.Log), scope.Log);
        var deploy = new ImageDeployService(scope.Runner, winPe, scope.Log);

        string workDir = scope.SubPath("deploy_stage");
        var req = new DeploymentRequest(
            SourceImagePath: wimPath,
            ImageIndex: 1,
            TargetPartitionRoot: Path.GetPathRoot(Environment.SystemDirectory) ?? @"C:\",
            WorkingDirectory: workDir,
            ExportDrivers: true,
            InjectUnattend: true,
            InjectWin7NvmeUsb3: false,
            AutoUnlockBitLocker: false,
            ComputerName: "JSYOS-DRYRUN",
            Locale: "zh-CN");

        OperationResult res = await deploy.PrepareDeploymentAsync(req, dryRun: true);
        Assert.True(res.Success, res.ErrorDetail);

        string unattendPath = Path.Combine(workDir, "autounattend.xml");
        string taskJsonPath = Path.Combine(workDir, "task.json");
        string taskIniPath = Path.Combine(workDir, "task.ini");

        Assert.True(File.Exists(unattendPath));
        Assert.True(File.Exists(taskJsonPath));
        Assert.True(File.Exists(taskIniPath));

        var unattendDoc = XDocument.Parse(await File.ReadAllTextAsync(unattendPath));
        Assert.Equal("unattend", unattendDoc.Root?.Name.LocalName);

        string taskJson = await File.ReadAllTextAsync(taskJsonPath);
        Assert.Contains("JSYOS-DRYRUN", taskJson);

        string taskIni = await File.ReadAllTextAsync(taskIniPath);
        Assert.Contains("mode=setup", taskIni);
    }

    private static async Task CreateSyntheticWimAsync(string path, string imageName, long totalBytes)
    {
        string xml = $"<WIM><IMAGE INDEX=\"1\"><NAME>{imageName}</NAME><DISPLAYNAME>{imageName}</DISPLAYNAME><TOTALBYTES>{totalBytes}</TOTALBYTES></IMAGE></WIM>";
        byte[] bom = { 0xFF, 0xFE };
        byte[] xmlPayload = bom.Concat(Encoding.Unicode.GetBytes(xml)).ToArray();

        byte[] header = new byte[208];
        "MSWIM\0\0\0"u8.CopyTo(header);
        BitConverter.GetBytes((ulong)xmlPayload.Length).CopyTo(header, 0x48);
        BitConverter.GetBytes(208L).CopyTo(header, 0x50);
        BitConverter.GetBytes((long)xmlPayload.Length).CopyTo(header, 0x58);

        await using var fs = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.None);
        await fs.WriteAsync(header);
        await fs.WriteAsync(xmlPayload);
    }
}
