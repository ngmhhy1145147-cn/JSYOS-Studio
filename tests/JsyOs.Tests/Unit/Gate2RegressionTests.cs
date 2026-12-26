using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Xml.Linq;
using JsyOs.Core.Models;
using JsyOs.Core.Services;
using JsyOs.System.Services;
using Xunit;

namespace JsyOs.Tests.Unit;

public sealed class Gate2RegressionTests
{
    [Fact]
    public void MctProductsXmlResolver_InfersWindows10Version22H2_WhenCatalogVersionIsManifestNumber()
    {
        using var scope = new TempTestScope(nameof(MctProductsXmlResolver_InfersWindows10Version22H2_WhenCatalogVersionIsManifestNumber));

        // Live Win10 MCT products.xml (LinkId=841361) reports <Catalog version="1.4.1">
        const string win10Xml = """
            <?xml version="1.0" encoding="utf-8"?>
            <MCT>
              <Catalogs>
                <Catalog version="1.4.1">
                  <PublishedMedia>
                    <Files>
                      <File id="win10-22h2-pro-zhcn">
                        <FileName>19045.3803.231204-0204.22h2_release_svc_refresh_CLIENTCONSUMER_RET_x64FRE_zh-cn.esd</FileName>
                        <LanguageCode>zh-cn</LanguageCode>
                        <Architecture>amd64</Architecture>
                        <Edition>Professional</Edition>
                        <Size>4185785021</Size>
                        <Sha1>b4c440e96bd81efc6245d5fcc4682440d738e51a</Sha1>
                        <FilePath>http://dl.delivery.mp.microsoft.com/filestreamingservice/files/04dcfb20-5583-43e7-8be1-30501b0a1c6e/19045.3803.231204-0204.22h2_release_svc_refresh_CLIENTCONSUMER_RET_x64FRE_zh-cn.esd</FilePath>
                      </File>
                    </Files>
                  </PublishedMedia>
                </Catalog>
              </Catalogs>
            </MCT>
            """;

        var resolver = new MctProductsXmlResolver(log: scope.Log);
        var candidates = resolver.ParseProductsXml(win10Xml);
        var win10 = Assert.Single(candidates);

        Assert.Equal("22H2", win10.Version);
    }

    [Fact]
    public void MergeWinpeshlIni_DeduplicatesAgentAndCmd_WhenSpaceSeparatedArgsPresent()
    {
        const string existingWithSpaceArgs =
            "[LaunchApps]\n" +
            "%SYSTEMROOT%\\System32\\wpeinit.exe  \r\n" +
            "%SYSTEMROOT%\\System32\\JsyOsPeAgent.exe --gui \n" +
            "%SYSTEMROOT%\\System32\\cmd.exe /k echo ready  \r\n";

        string merged = WinPePatcherService.MergeWinpeshlIni(existingWithSpaceArgs);
        string[] lines = merged.Split("\r\n", StringSplitOptions.RemoveEmptyEntries);

        Assert.Single(lines, l => l.Contains("JsyOsPeAgent.exe", StringComparison.OrdinalIgnoreCase));
        Assert.Single(lines, l => l.Contains("wpeinit.exe", StringComparison.OrdinalIgnoreCase));
        Assert.Single(lines, l => l.Contains("cmd.exe", StringComparison.OrdinalIgnoreCase));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   \r\n\t\n ")]
    [InlineData("[LaunchApp]\nAppPath=X:\\sources\\recovery\\recenv.exe\r\n")]
    [InlineData("  [launchapp]  \r\n  AppPath=X:\\Sources\\Recovery\\RECENV.EXE  \n")]
    public void MergeWinpeshlIni_HandlesEmptyWhitespaceAndLaunchAppRecenv(string? input)
    {
        string merged = WinPePatcherService.MergeWinpeshlIni(input);
        Assert.DoesNotContain("\n", merged.Replace("\r\n", "", StringComparison.Ordinal), StringComparison.Ordinal);

        string[] lines = merged.Split("\r\n", StringSplitOptions.RemoveEmptyEntries);
        Assert.Equal(4, lines.Length);
        Assert.Equal("[LaunchApps]", lines[0]);
        Assert.Equal(@"%SYSTEMROOT%\System32\wpeinit.exe", lines[1]);
        Assert.Equal(@"%SYSTEMROOT%\System32\JsyOsPeAgent.exe", lines[2]);
        Assert.Equal(@"%SYSTEMROOT%\System32\cmd.exe", lines[3]);
    }

    [Fact]
    public void UnattendGenerator_OptionMatrix_ProducesValidXmlAndUniqueOrders()
    {
        XNamespace ns = "urn:schemas-microsoft-com:unattend";
        bool[] bools = { false, true };

        foreach (bool skipOobe in bools)
        foreach (bool autoLogon in bools)
        foreach (bool bypass in bools)
        foreach (bool classic in bools)
        foreach (bool defender in bools)
        foreach (bool wifi in bools)
        foreach (string pass in new[] { "", "P@ss<>&\"'!--123" })
        {
            var opts = new UnattendOptions(
                Edition: "Win11 -- <Pro> & \"Test\"",
                Architecture: "x64",
                ComputerName: "JSYOS<1>&PC",
                Locale: "zh-CN",
                TimeZone: "China Standard Time",
                BypassWin11Requirements: bypass,
                SkipMicrosoftAccountAndForceLocalAdmin: true,
                AdminUsername: "Adm<>&\"'1",
                AdminPassword: pass,
                AutoLogonAdmin: autoLogon,
                DisableTelemetry: true,
                RemoveBloatware: true,
                SkipOobeStraightToDesktop: skipOobe,
                ClassicContextMenu: classic,
                DisableDefender: defender,
                PreserveWifiProfiles: wifi);

            string xml = UnattendGenerator.Generate(opts);
            XDocument doc = XDocument.Parse(xml);
            Assert.Equal(ns + "unattend", doc.Root?.Name);
            Assert.Equal("JSYOS<1>&PC", doc.Descendants(ns + "ComputerName").Single().Value);
            Assert.Equal("Adm<>&\"'1", doc.Descendants(ns + "LocalAccount").Descendants(ns + "Name").Single().Value);
            Assert.Equal(pass, doc.Descendants(ns + "LocalAccount").Descendants(ns + "Value").Single().Value);

            foreach (XElement container in doc.Descendants().Where(e => e.Name.LocalName is "RunSynchronous" or "FirstLogonCommands"))
            {
                List<string?> orders = container.Elements().Select(c => c.Element(ns + "Order")?.Value).ToList();
                Assert.Equal(orders.Count, orders.Distinct().Count());
            }
        }
    }

    [Fact]
    public async Task PeAgent_BoundaryManifests_RejectsTraversalInvalidCompressionProtectedGuid_AndSupportsUnicodePaths()
    {
        string agentExe = Path.Combine(AppPaths.RootDir, "app", "JsyOsPeAgent.exe");
        Assert.True(File.Exists(agentExe), $"Expected built native agent at {agentExe}");

        using var scope = new TempTestScope(nameof(PeAgent_BoundaryManifests_RejectsTraversalInvalidCompressionProtectedGuid_AndSupportsUnicodePaths));
        var resolver = new DiskGuidResolver(scope.Log);
        var all = await resolver.GetAllPartitionGuidsAsync();
        var gptVols = all
            .Where(p => p.PartitionStyle == PartitionStyle.Gpt &&
                        !string.IsNullOrWhiteSpace(p.DriveLetter) &&
                        !string.IsNullOrWhiteSpace(p.DiskGuid) &&
                        !string.IsNullOrWhiteSpace(p.PartitionGuid))
            .ToList();

        if (gptVols.Count < 2)
        {
            return;
        }

        var srcVol = gptVols.FirstOrDefault(p => p.DriveLetter.Equals("G:", StringComparison.OrdinalIgnoreCase)) ?? gptVols[0];
        var dstVol = gptVols.First(p => !p.VolumeGuidPath.Equals(srcVol.VolumeGuidPath, StringComparison.OrdinalIgnoreCase));

        string cnDir = scope.SubPath("中文测试目录");
        Directory.CreateDirectory(cnDir);
        string cnWim = Path.Combine(cnDir, "系统镜像.wim");
        await File.WriteAllBytesAsync(cnWim, new byte[] { 0x4D, 0x53, 0x57, 0x49, 0x4D });

        string srcRoot = srcVol.DriveLetter + "\\";
        string cnRel = cnWim.StartsWith(srcRoot, StringComparison.OrdinalIgnoreCase)
            ? "\\" + cnWim[srcRoot.Length..]
            : string.Empty;

        var jsonOpts = new JsonSerializerOptions { WriteIndented = true, PropertyNamingPolicy = JsonNamingPolicy.CamelCase };

        var baseBackup = new PeTaskManifest(
            SchemaVersion: 1,
            TaskId: "reg-backup-01",
            Mode: "backup",
            CreatedUtc: DateTime.UtcNow,
            CountdownSeconds: 0,
            TargetDiskGuid: srcVol.DiskGuid,
            TargetPartitionGuid: srcVol.PartitionGuid,
            TargetDiskNumber: srcVol.DiskNumber,
            TargetPartitionNumber: srcVol.PartitionNumber,
            TargetPartitionOffsetBytes: srcVol.OffsetBytes,
            TargetFallbackDrive: srcVol.DriveLetter,
            FormatTargetBeforeApply: false,
            FormatFileSystem: "NTFS",
            SourceDiskGuid: string.Empty,
            SourcePartitionGuid: string.Empty,
            SourceImageRelativePath: string.Empty,
            SourceImageFallbackPath: string.Empty,
            ImageIndex: 1,
            EspDiskGuid: null,
            EspPartitionGuid: null,
            DriversRelativePath: null,
            UnattendRelativePath: null,
            BootRepairMode: null,
            AutoRebootAfterComplete: false,
            RemoveTempPeEntryOnComplete: false,
            PeBcdLoaderGuid: null,
            PeBcdSdiGuid: null,
            BackupDestinationDiskGuid: dstVol.DiskGuid,
            BackupDestinationPartitionGuid: dstVol.PartitionGuid,
            BackupDestinationRelativePath: @"\备份目录\系统备份.wim",
            BackupCompression: "fast",
            BackupImageName: "测试备份");

        async Task<ProcessResult> RunTaskAsync(string name, PeTaskManifest manifest)
        {
            string p = scope.SubPath($"{name}.json");
            await File.WriteAllTextAsync(p, JsonSerializer.Serialize(manifest, jsonOpts), new UTF8Encoding(false));
            return await scope.Runner.RunAsync(agentExe, $"--cli --dry-run --task \"{p}\"");
        }

        // 1. Path traversal in backupDestinationRelativePath must fail
        foreach (string badPath in new[] { @"\foo\..\escape.wim", @"..\escape.wim", @"foo/../../escape.wim", @"C:\evil.wim", @"\.." })
        {
            var res = await RunTaskAsync("bad_path", baseBackup with { BackupDestinationRelativePath = badPath });
            Assert.NotEqual(0, res.ExitCode);
        }

        // 2. Invalid backupCompression must fail
        var badComp = await RunTaskAsync("bad_comp", baseBackup with { BackupCompression = "ultra_invalid" });
        Assert.NotEqual(0, badComp.ExitCode);

        // 3. Protected BCD GUIDs must fail
        var badBootmgr = await RunTaskAsync("bad_bootmgr", baseBackup with { PeBcdLoaderGuid = "{bootmgr}" });
        Assert.NotEqual(0, badBootmgr.ExitCode);
        var badCurrent = await RunTaskAsync("bad_current", baseBackup with { PeBcdSdiGuid = "{current}" });
        Assert.NotEqual(0, badCurrent.ExitCode);

        // 4. Chinese Unicode paths succeed in both backup and setup modes
        var cnBackup = await RunTaskAsync("cn_backup", baseBackup);
        Assert.Equal(0, cnBackup.ExitCode);
        Assert.Contains("系统备份.wim", cnBackup.StandardOutput, StringComparison.Ordinal);

        if (!string.IsNullOrEmpty(cnRel))
        {
            var cnSetup = await RunTaskAsync("cn_setup", baseBackup with
            {
                Mode = "setup",
                TargetDiskGuid = dstVol.DiskGuid,
                TargetPartitionGuid = dstVol.PartitionGuid,
                TargetDiskNumber = dstVol.DiskNumber,
                TargetPartitionNumber = dstVol.PartitionNumber,
                TargetPartitionOffsetBytes = dstVol.OffsetBytes,
                TargetFallbackDrive = dstVol.DriveLetter,
                SourceDiskGuid = srcVol.DiskGuid,
                SourcePartitionGuid = srcVol.PartitionGuid,
                SourceImageRelativePath = cnRel,
                BootRepairMode = "UEFI",
                BackupDestinationDiskGuid = null,
                BackupDestinationPartitionGuid = null,
                BackupDestinationRelativePath = null
            });
            Assert.Equal(0, cnSetup.ExitCode);
            Assert.Contains("系统镜像.wim", cnSetup.StandardOutput, StringComparison.Ordinal);
        }
    }
}
