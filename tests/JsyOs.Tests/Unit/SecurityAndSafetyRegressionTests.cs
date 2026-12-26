using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using JsyOs.Core.Abstractions;
using JsyOs.Core.Models;
using JsyOs.Core.Services;
using JsyOs.System.Services;
using Xunit;

namespace JsyOs.Tests.Unit;

[Collection("SequentialHostState")]
public sealed class SecurityAndSafetyRegressionTests
{
    private static string SystemDriveRoot() =>
        Path.GetPathRoot(Environment.SystemDirectory) ?? @"C:\";

    private static string NonSystemNonAppDriveRoot()
    {
        string sysDrive = SystemDriveRoot().TrimEnd('\\');
        string appDrive = (Path.GetPathRoot(AppPaths.RootDir) ?? @"G:\").TrimEnd('\\');
        foreach (char letter in new[] { 'Z', 'Y', 'X', 'W', 'V', 'D', 'E', 'F' })
        {
            string candidate = $"{letter}:";
            if (!string.Equals(candidate, sysDrive, StringComparison.OrdinalIgnoreCase) &&
                !string.Equals(candidate, appDrive, StringComparison.OrdinalIgnoreCase))
            {
                return candidate + "\\";
            }
        }

        return @"Z:\";
    }

    // -------------------------------------------------------------------------
    // 1. Aria2DownloadEngine CLI Argument Injection & Positive Case
    // -------------------------------------------------------------------------

    [Theory]
    [InlineData("magnet:?xt=urn:btih:1234\" --on-download-complete=calc.exe \"")]
    [InlineData("magnet:?xt=urn:btih:1234\r\n--on-download-start=calc.exe")]
    [InlineData("magnet:?xt=urn:btih:1234 --conf-path=C:\\evil.conf")]
    [InlineData("https://example.com/win.iso\" --on-download-complete=calc.exe")]
    [InlineData("https://example.com/win.iso\n--seed-time=999")]
    public async Task Aria2DownloadEngine_RejectsQuoteNewlineOrWhitespaceInjection_WithoutInvokingRunner(string maliciousUrl)
    {
        using var scope = new TempTestScope(nameof(Aria2DownloadEngine_RejectsQuoteNewlineOrWhitespaceInjection_WithoutInvokingRunner));
        var runner = new RecordingProcessRunner();
        var engine = new Aria2DownloadEngine(new FakeAria2ToolManager(), runner, scope.Log);

        OperationResult res = await engine.DownloadWithHashesAsync(
            new[] { maliciousUrl },
            scope.SubPath("downloads", "image.iso"),
            expectedSha256: null,
            expectedSha1: null,
            expectedMd5: null);

        Assert.False(res.Success);
        Assert.Empty(runner.Invocations);
    }

    [Fact]
    public async Task Aria2DownloadEngine_ValidMagnet_UsesOptionTerminatorAndSucceeds()
    {
        using var scope = new TempTestScope(nameof(Aria2DownloadEngine_ValidMagnet_UsesOptionTerminatorAndSucceeds));
        var runner = new RecordingProcessRunner();
        var engine = new Aria2DownloadEngine(new FakeAria2ToolManager(), runner, scope.Log);

        const string magnet = "magnet:?xt=urn:btih:0123456789abcdef0123456789abcdef01234567&dn=Win11";
        OperationResult res = await engine.DownloadWithHashesAsync(
            new[] { magnet },
            scope.SubPath("downloads"),
            expectedSha256: null,
            expectedSha1: null,
            expectedMd5: null);

        Assert.True(res.Success, res.ErrorDetail);
        var call = Assert.Single(runner.Invocations);
        Assert.Contains($" -- {magnet}", call.Arguments, StringComparison.Ordinal);
    }

    // -------------------------------------------------------------------------
    // 2. UserDataBackupService.RestoreAsync ZipSlip / Manifest Path Traversal
    // -------------------------------------------------------------------------

    [Theory]
    [InlineData("Documents", @"..\..\ESCAPED_WRITE.txt", @"Documents\payload.txt", null)]
    [InlineData("Documents", @"C:\Windows\Temp\escaped.txt", @"Documents\payload.txt", null)]
    [InlineData("Documents", "clean.txt", @"..\..\outside_payload.txt", null)]
    [InlineData(@"..\..\BadSubKey", "clean.txt", @"Documents\payload.txt", null)]
    [InlineData("Documents", "clean.txt", @"Documents\payload.txt", @"relative\not_rooted")]
    public async Task UserDataBackupService_RestoreAsync_BlocksManifestPathTraversalAndInvalidSources(
        string subKey,
        string relativePath,
        string backupRelativePath,
        string? customOriginalSourceRoot)
    {
        using var scope = new TempTestScope(nameof(UserDataBackupService_RestoreAsync_BlocksManifestPathTraversalAndInvalidSources));
        string backupDir = scope.SubPath("backup");
        string restoreDir = scope.SubPath("restore");
        string escapedFile = scope.SubPath("ESCAPED_WRITE.txt");
        string outsideSource = scope.SubPath("outside_payload.txt");
        Directory.CreateDirectory(Path.Combine(backupDir, "Documents"));
        Directory.CreateDirectory(restoreDir);

        string payloadFile = Path.Combine(backupDir, "Documents", "payload.txt");
        await File.WriteAllTextAsync(payloadFile, "secret-payload");
        await File.WriteAllTextAsync(outsideSource, "outside-secret");
        string sha256 = TempTestScope.ComputeSha256Hex(payloadFile);

        string sourceRoot = customOriginalSourceRoot ?? restoreDir;
        string manifestJson = JsonSerializer.Serialize(new
        {
            CreatedUtc = DateTime.UtcNow,
            Sources = new Dictionary<string, string> { [subKey] = sourceRoot },
            Files = new[]
            {
                new
                {
                    SubKey = subKey,
                    RelativePath = relativePath,
                    BackupRelativePath = backupRelativePath,
                    SizeBytes = 14L,
                    Sha256 = sha256
                }
            }
        });

        await File.WriteAllTextAsync(Path.Combine(backupDir, "backup_manifest.json"), manifestJson);

        var svc = new UserDataBackupService(scope.Log);
        string? restoreTarget = customOriginalSourceRoot is null ? restoreDir : null;
        OperationResult res = await svc.RestoreAsync(backupDir, restoreTarget, overwriteExisting: true, dryRun: false);

        Assert.False(res.Success);
        Assert.False(File.Exists(escapedFile));
    }

    [Fact]
    public async Task UserDataBackupService_BackupAndRestoreRoundTrip_SucceedsWithSafeContainedManifest()
    {
        using var scope = new TempTestScope(nameof(UserDataBackupService_BackupAndRestoreRoundTrip_SucceedsWithSafeContainedManifest));
        string extraSrc = scope.SubPath("extra_src");
        string backupDir = scope.SubPath("backup_out");
        string restoreDir = scope.SubPath("restore_out");
        Directory.CreateDirectory(Path.Combine(extraSrc, "sub"));
        await File.WriteAllTextAsync(Path.Combine(extraSrc, "sub", "notes.txt"), "hello-safe-backup");

        var svc = new UserDataBackupService(scope.Log);
        var selection = new UserDataSelection(
            IncludeDocuments: false,
            IncludeDesktop: false,
            IncludePublicDesktop: false,
            IncludeFavorites: false,
            ExtraDirectories: new[] { extraSrc },
            BackupRootDirectory: backupDir,
            OverwriteExisting: true);

        OperationResult backupRes = await svc.BackupAsync(selection, dryRun: false);
        Assert.True(backupRes.Success, backupRes.ErrorDetail);

        OperationResult restoreRes = await svc.RestoreAsync(backupDir, restoreDir, overwriteExisting: true, dryRun: false);
        Assert.True(restoreRes.Success, restoreRes.ErrorDetail);

        string restoredFile = Path.Combine(restoreDir, "Extra_0_extra_src", "sub", "notes.txt");
        Assert.True(File.Exists(restoredFile));
        Assert.Equal("hello-safe-backup", await File.ReadAllTextAsync(restoredFile));
    }

    // -------------------------------------------------------------------------
    // 3. WinPeService, VhdxBootService, SystemBackupService, WinPePatcherService
    // -------------------------------------------------------------------------

    [Fact]
    public async Task WinPeService_SanitizesTrailingBackslashInLabel_QuotesRamdiskPaths_AndDoesNotMaskCreateErrors()
    {
        using var scope = new TempTestScope(nameof(WinPeService_SanitizesTrailingBackslashInLabel_QuotesRamdiskPaths_AndDoesNotMaskCreateErrors));
        string peDir = scope.SubPath("pe dir with spaces");
        Directory.CreateDirectory(peDir);
        string wim = Path.Combine(peDir, "boot pe.wim");
        string sdi = Path.Combine(peDir, "boot sdi.sdi");
        await File.WriteAllBytesAsync(wim, new byte[] { 1, 2, 3, 4 });
        await File.WriteAllBytesAsync(sdi, new byte[] { 5, 6, 7, 8 });

        // StorePath containing " /delete " must NOT cause /create failure to be ignored!
        string storeDir = scope.SubPath("dir /delete test");
        Directory.CreateDirectory(storeDir);
        string storePath = Path.Combine(storeDir, "TestBCD");
        await File.WriteAllBytesAsync(storePath, new byte[] { 1 });

        string loaderGuid = "{11111111-2222-3333-4444-555555555555}";
        string sdiGuid = "{99999999-8888-7777-6666-555555555555}";

        var runner = new RecordingProcessRunner((exe, args) =>
        {
            if (args.Contains("/enum", StringComparison.OrdinalIgnoreCase))
            {
                return new ProcessResult(0, "Windows Boot Manager\n--------------------\nidentifier {bootmgr}\n", string.Empty);
            }
            if (args.Contains("/create", StringComparison.OrdinalIgnoreCase))
            {
                return new ProcessResult(1, string.Empty, "Simulated create failure");
            }
            return new ProcessResult(0, string.Empty, string.Empty);
        });

        var svc = new WinPeService(runner, new BcdService(runner, scope.Log), scope.Log);
        var req = new WinPeProvisionRequest(wim, sdi, "MyLabel\\", 10, BcdBootMode.AddLast, loaderGuid, sdiGuid, storePath);

        OperationPlan plan = await svc.PreviewProvisionAsync(req);
        Assert.True(plan.CanExecute, plan.BlockingReason);
        Assert.Contains(plan.PlannedCommands, c => c.Contains("/d \"MyLabel\"", StringComparison.Ordinal));
        Assert.DoesNotContain(plan.PlannedCommands, c => c.Contains("MyLabel\\", StringComparison.Ordinal));
        Assert.Contains(plan.PlannedCommands, c => c.Contains("\"ramdisk=[", StringComparison.Ordinal));
        Assert.Contains(plan.PlannedCommands, c => c.Contains("ramdisksdipath \"\\", StringComparison.Ordinal));

        OperationResult res = await svc.ProvisionAsync(req, dryRun: false);
        Assert.False(res.Success);
        Assert.Contains("Simulated create failure", res.ErrorDetail);
    }

    [Fact]
    public async Task WinPePatcherService_RejectsQuotesInPathsAndTraversalInOutputName()
    {
        using var scope = new TempTestScope(nameof(WinPePatcherService_RejectsQuotesInPathsAndTraversalInOutputName));
        string wimDir = scope.SubPath("bob's pe");
        Directory.CreateDirectory(wimDir);
        string srcWim = Path.Combine(wimDir, "winre.wim");
        string srcSdi = Path.Combine(wimDir, "boot.sdi");
        string safeDir = scope.SubPath("safe_pe");
        Directory.CreateDirectory(safeDir);
        string safeWim = Path.Combine(safeDir, "winre.wim");
        string safeSdi = Path.Combine(safeDir, "boot.sdi");
        string agentExe = Path.Combine(safeDir, "JsyOsPeAgent.exe");
        await File.WriteAllBytesAsync(srcWim, new byte[] { 1, 2 });
        await File.WriteAllBytesAsync(srcSdi, new byte[] { 1, 2 });
        await File.WriteAllBytesAsync(safeWim, new byte[] { 1, 2 });
        await File.WriteAllBytesAsync(safeSdi, new byte[] { 1, 2 });
        await File.WriteAllBytesAsync(agentExe, new byte[] { 0x4D, 0x5A });

        var runner = new RecordingProcessRunner();
        var patcher = new WinPePatcherService(runner, scope.Log);

        // 1. Source path containing single quote '
        OperationPlan quotePlan = await patcher.PreviewPatchAsync(new PePatchRequest(srcWim, safeSdi, safeDir, agentExe, null, "out.wim"));
        Assert.False(quotePlan.CanExecute);

        // 2. Output filename traversal
        OperationPlan travPlan = await patcher.PreviewPatchAsync(new PePatchRequest(safeWim, safeSdi, safeDir, agentExe, null, @"..\evil.wim"));
        Assert.False(travPlan.CanExecute);

        OperationResult travRes = await patcher.CopyAndInjectAsync(new PePatchRequest(safeWim, safeSdi, safeDir, agentExe, null, @"..\evil.wim"), dryRun: false);
        Assert.False(travRes.Success);
        Assert.Empty(runner.Invocations);
    }

    [Fact]
    public async Task SystemBackupService_SanitizesImageName_AndBlocksLiveSystemSubdirRestoreUnlessOffline()
    {
        using var scope = new TempTestScope(nameof(SystemBackupService_SanitizesImageName_AndBlocksLiveSystemSubdirRestoreUnlessOffline));
        string srcDir = scope.SubPath("src");
        Directory.CreateDirectory(srcDir);
        string dummyWim = scope.SubPath("backup.wim");
        await File.WriteAllBytesAsync(dummyWim, new byte[] { 1, 2, 3, 4 });

        var runner = new RecordingProcessRunner();
        var winPe = new WinPeService(runner, new BcdService(runner, scope.Log), scope.Log);
        var backupSvc = new SystemBackupService(runner, winPe, scope.Log);

        // 1. Trailing backslash in ImageName must not escape closing quote
        OperationPlan backupPlan = await backupSvc.PreviewBackupAsync(
            new SystemBackupRequest(srcDir, dummyWim, "WinBackup\\", BackupCompression.Fast, false, scope.SubPath("work")));
        Assert.True(backupPlan.CanExecute, backupPlan.BlockingReason);
        Assert.Contains(backupPlan.PlannedCommands, c => c.Contains("/Name:\"WinBackup\"", StringComparison.Ordinal));

        // 2. Live C:\Windows restore without WinPE offline handoff must be blocked
        string sysWinDir = Path.Combine(SystemDriveRoot(), "Windows");
        OperationPlan liveWinRestore = await backupSvc.PreviewRestoreAsync(
            new SystemRestoreRequest(dummyWim, 1, sysWinDir, UseWinPeOfflineHandoff: false, scope.SubPath("work")));
        Assert.False(liveWinRestore.CanExecute);
        Assert.Contains("安全拦截", liveWinRestore.BlockingReason ?? string.Empty);

        // 3. Offline WinPE handoff for C:\Windows is allowed
        OperationPlan offlineWinRestore = await backupSvc.PreviewRestoreAsync(
            new SystemRestoreRequest(dummyWim, 1, sysWinDir, UseWinPeOfflineHandoff: true, scope.SubPath("work")));
        Assert.True(offlineWinRestore.CanExecute, offlineWinRestore.BlockingReason);
    }

    [Fact]
    public async Task VhdxBootService_RemoveAsync_ProtectsNonVhdxAndMismatchedFiles_AndInstallUpdatesExistingEntry()
    {
        using var scope = new TempTestScope(nameof(VhdxBootService_RemoveAsync_ProtectsNonVhdxAndMismatchedFiles_AndInstallUpdatesExistingEntry));
        string victimTxt = scope.SubPath("victim_important.txt");
        string otherVhdx = scope.SubPath("other.vhdx");
        string boundVhdx = scope.SubPath("bound.vhdx");
        await File.WriteAllTextAsync(victimTxt, "keep-me");
        await File.WriteAllBytesAsync(otherVhdx, new byte[] { 1, 2, 3 });
        await File.WriteAllBytesAsync(boundVhdx, new byte[] { 1, 2, 3 });

        const string vhdxGuid = "{22222222-3333-4444-5555-666666666666}";
        const string normalOsGuid = "{33333333-4444-5555-6666-777777777777}";
        string boundDrive = boundVhdx[..2];
        string boundRel = boundVhdx[2..];

        string bcdText = $$"""
            Windows Boot Manager
            --------------------
            identifier              {bootmgr}
            description             Windows Boot Manager

            Windows Boot Loader
            -------------------
            identifier              {{vhdxGuid}}
            device                  vhd=[{{boundDrive}}]{{boundRel}}
            path                    \Windows\system32\winload.efi
            description             Existing VHDX
            osdevice                vhd=[{{boundDrive}}]{{boundRel}}

            Windows Boot Loader
            -------------------
            identifier              {{normalOsGuid}}
            device                  partition=C:
            path                    \Windows\system32\winload.efi
            description             Normal OS
            """;

        var runner = new RecordingProcessRunner((_, args) =>
        {
            if (args.Contains("/enum", StringComparison.OrdinalIgnoreCase))
            {
                return new ProcessResult(0, bcdText, string.Empty);
            }
            return new ProcessResult(0, string.Empty, string.Empty);
        });

        var bcd = new BcdService(runner, scope.Log);
        var disks = new FakeDiskInspector(new[] { CreateGptSystemDiskWithEsp() });
        var wimEngine = new FakeWimEngine();
        var vhdxSvc = new VhdxBootService(runner, disks, bcd, wimEngine, scope.Log);

        // 1. Refuse non-.vhdx file even if deleteFile=true
        OperationResult nonVhdxRes = await vhdxSvc.RemoveAsync(vhdxGuid, victimTxt, deleteFile: true, dryRun: false);
        Assert.False(nonVhdxRes.Success);
        Assert.True(File.Exists(victimTxt));

        // 2. Refuse mismatched .vhdx path
        OperationResult mismatchRes = await vhdxSvc.RemoveAsync(vhdxGuid, otherVhdx, deleteFile: true, dryRun: false);
        Assert.False(mismatchRes.Success);
        Assert.True(File.Exists(otherVhdx));

        // 3. Refuse non-VHDX BCD entry
        OperationResult nonVhdEntryRes = await vhdxSvc.RemoveAsync(normalOsGuid, boundVhdx, deleteFile: true, dryRun: false);
        Assert.False(nonVhdEntryRes.Success);
        Assert.True(File.Exists(boundVhdx));

        // 4. InstallAsync updating an EXISTING VHDX entry still updates description and /bootsequence
        string srcWim = scope.SubPath("install.wim");
        await File.WriteAllBytesAsync(srcWim, new byte[] { 0x4D, 0x53, 0x57, 0x49, 0x4D, 0, 0, 0 });
        string existingVhdxTarget = Path.Combine(SystemDriveRoot(), "TempProbe_" + Guid.NewGuid().ToString("N"), "bound.vhdx");
        // Ensure PreviewInstallAsync finds existing entry in afterSnap matching filename/path
        string targetDrive = SystemDriveRoot().TrimEnd('\\');
        string existingRel = existingVhdxTarget[2..];
        bcdText = $$"""
            Windows Boot Manager
            --------------------
            identifier              {bootmgr}
            description             Windows Boot Manager

            Windows Boot Loader
            -------------------
            identifier              {{vhdxGuid}}
            device                  vhd=[{{targetDrive}}]{{existingRel}}
            path                    \Windows\system32\winload.efi
            description             Old Label
            osdevice                vhd=[{{targetDrive}}]{{existingRel}}
            """;

        string installTarget = scope.SubPath("new_existing_entry.vhdx");
        // Point fake disk at G: (or AppPaths.RootDir drive) with GPT + ESP + >10GB free
        string scopeDrive = (Path.GetPathRoot(installTarget) ?? @"G:\").TrimEnd('\\');
        string scopeRel = installTarget[2..];
        bcdText = $$"""
            Windows Boot Manager
            --------------------
            identifier              {bootmgr}
            description             Windows Boot Manager

            Windows Boot Loader
            -------------------
            identifier              {{vhdxGuid}}
            device                  vhd=[{{scopeDrive}}]{{scopeRel}}
            path                    \Windows\system32\winload.efi
            description             Old Label
            osdevice                vhd=[{{scopeDrive}}]{{scopeRel}}
            """;

        var gptScopeDisk = CreateGptDiskWithEspForDrive(scopeDrive);
        var vhdxInstallSvc = new VhdxBootService(runner, new FakeDiskInspector(new[] { gptScopeDisk }), bcd, wimEngine, scope.Log);
        runner.Invocations.Clear();

        OperationResult installRes = await vhdxInstallSvc.InstallAsync(
            new VhdxInstallRequest(installTarget, 40, srcWim, 1, "Updated Label\\", null, null, SetOneTimeBootSequence: true),
            dryRun: false);

        Assert.True(installRes.Success, installRes.ErrorDetail);
        Assert.Contains(runner.Invocations, i => i.FileName.Contains("bcdedit", StringComparison.OrdinalIgnoreCase) && i.Arguments.Contains($"/set {vhdxGuid} description \"Updated Label\"", StringComparison.Ordinal));
        Assert.Contains(runner.Invocations, i => i.FileName.Contains("bcdedit", StringComparison.OrdinalIgnoreCase) && i.Arguments.Contains($"/bootsequence {vhdxGuid}", StringComparison.Ordinal));
    }

    // -------------------------------------------------------------------------
    // 4. ImageDeployService.DirectDeployAsync BCD Backup & UEFI Fail-Closed ESP
    // -------------------------------------------------------------------------

    [Fact]
    public async Task ImageDeployService_DirectDeployAsync_FailsClosedOnUefiWithoutEsp_AndExportsBcdBackupBeforeBcdboot()
    {
        using var scope = new TempTestScope(nameof(ImageDeployService_DirectDeployAsync_FailsClosedOnUefiWithoutEsp_AndExportsBcdBackupBeforeBcdboot));
        string srcWim = scope.SubPath("install.wim");
        await File.WriteAllBytesAsync(srcWim, new byte[] { 0x4D, 0x53, 0x57, 0x49, 0x4D, 0, 0, 0 });
        string targetRoot = NonSystemNonAppDriveRoot();
        string targetDrive = targetRoot.TrimEnd('\\');

        var deployReq = new DeploymentRequest(
            SourceImagePath: srcWim,
            ImageIndex: 1,
            TargetPartitionRoot: targetRoot,
            WorkingDirectory: scope.SubPath("work"),
            ExportDrivers: false,
            InjectUnattend: false,
            InjectWin7NvmeUsb3: false,
            AutoUnlockBitLocker: false);

        // Case A: UEFI GPT disk WITHOUT an ESP partition -> must fail closed, never invoke bcdboot
        var runnerNoEsp = new RecordingProcessRunner();
        var gptNoEsp = new DiskInfo(
            DiskNumber: 1,
            FriendlyName: "GPT No ESP",
            BusType: 17,
            BusTypeName: "NVMe",
            PartitionStyle: PartitionStyle.Gpt,
            SizeBytes: 200L * 1024 * 1024 * 1024,
            IsBoot: false,
            IsSystem: false,
            IsRemovable: false,
            MediaType: "SSD",
            Partitions: new[]
            {
                new PartitionInfo(1, 1, targetDrive, "Basic", "{ebd0a0a2-b9e5-4433-87c0-68b6b72699c7}", 100L * 1024 * 1024 * 1024, 1048576, false, false, false)
            },
            Volumes: new[]
            {
                new VolumeInfo(targetDrive, "Target", "NTFS", "Fixed", 80L * 1024 * 1024 * 1024, 100L * 1024 * 1024 * 1024, "Off")
            });

        var bcdNoEsp = new BcdService(runnerNoEsp, scope.Log);
        var deployNoEsp = new ImageDeployService(
            runnerNoEsp,
            new WinPeService(runnerNoEsp, bcdNoEsp, scope.Log),
            scope.Log,
            bcdNoEsp,
            new FakeWimEngine(),
            new FakeDiskGuidResolver(),
            preflightService: null,
            diskInspector: new FakeDiskInspector(new[] { gptNoEsp }));

        OperationResult noEspRes = await deployNoEsp.DirectDeployAsync(deployReq, null, formatTarget: false, setOneTimeBoot: false, dryRun: false);
        Assert.False(noEspRes.Success);
        Assert.DoesNotContain(runnerNoEsp.Invocations, i => i.FileName.Contains("bcdboot", StringComparison.OrdinalIgnoreCase));

        // Case B: UEFI GPT disk WITH an ESP -> exports BCD backup BEFORE running bcdboot
        var runnerWithEsp = new RecordingProcessRunner();
        var gptWithEsp = CreateGptDiskWithEspForDrive(targetDrive);
        var bcdWithEsp = new BcdService(runnerWithEsp, scope.Log);
        var deployWithEsp = new ImageDeployService(
            runnerWithEsp,
            new WinPeService(runnerWithEsp, bcdWithEsp, scope.Log),
            scope.Log,
            bcdWithEsp,
            new FakeWimEngine(),
            new FakeDiskGuidResolver(),
            preflightService: null,
            diskInspector: new FakeDiskInspector(new[] { gptWithEsp }));

        OperationResult withEspRes = await deployWithEsp.DirectDeployAsync(deployReq, null, formatTarget: false, setOneTimeBoot: false, dryRun: false);
        Assert.True(withEspRes.Success, withEspRes.ErrorDetail);

        int exportIdx = runnerWithEsp.Invocations.FindIndex(i =>
            i.FileName.Contains("bcdedit", StringComparison.OrdinalIgnoreCase) &&
            i.Arguments.Contains("/export", StringComparison.OrdinalIgnoreCase));
        int bcdbootIdx = runnerWithEsp.Invocations.FindIndex(i =>
            i.FileName.Contains("bcdboot", StringComparison.OrdinalIgnoreCase));

        Assert.True(exportIdx >= 0, "Expected bcdedit /export backup before bcdboot.");
        Assert.True(bcdbootIdx > exportIdx, "Expected bcdedit /export to run strictly before bcdboot.");
    }

    // -------------------------------------------------------------------------
    // 5. UsbCreatorService.CreateAsync Live Re-Verification & Script Cleanup
    // -------------------------------------------------------------------------

    [Fact]
    public async Task UsbCreatorService_CreateAsync_ReVerifiesDiskBeforeDiskpart_AndCleansUpTempScript()
    {
        using var scope = new TempTestScope(nameof(UsbCreatorService_CreateAsync_ReVerifiesDiskBeforeDiskpart_AndCleansUpTempScript));
        var runner = new RecordingProcessRunner();

        DiskInfo eligibleUsb = new(
            DiskNumber: 99,
            FriendlyName: "USB 64GB",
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
                new VolumeInfo("U:", "JSYOS_USB", "exFAT", "Removable", 60L * 1024 * 1024 * 1024, 64L * 1024 * 1024 * 1024, "Off")
            });

        DiskInfo flippedFixedSystem = eligibleUsb with
        {
            BusType = 11,
            BusTypeName = "SATA",
            IsSystem = true,
            IsBoot = true,
            IsRemovable = false
        };

        // 1. Preview returns eligibleUsb, live re-verify returns flippedFixedSystem -> must block diskpart!
        var flippingInspector = new SequenceDiskInspector(eligibleUsb, flippedFixedSystem);
        var usbBlocked = new UsbCreatorService(runner, flippingInspector, new FakeImageDeployService(), scope.Log);
        var req = new UsbCreationRequest(99, UsbPartitionLayout.UefiPlusData, UsbFileSystem.ExFat, "JSYOS_USB", null, null, null, false, StagingDirectory: null);

        OperationResult blockedRes = await usbBlocked.CreateAsync(req, dryRun: false);
        Assert.False(blockedRes.Success);
        Assert.Contains("安全拦截", blockedRes.Summary);
        Assert.DoesNotContain(runner.Invocations, i => i.FileName.Contains("diskpart", StringComparison.OrdinalIgnoreCase));

        // 2. When eligible throughout, diskpart runs and temp script is deleted afterwards
        string usbTmpDir = Path.Combine(AppPaths.DefaultWorkspaceDir, "usb_tmp");
        var beforeScripts = Directory.Exists(usbTmpDir)
            ? Directory.GetFiles(usbTmpDir, "diskpart_disk99_*.txt").ToHashSet(StringComparer.OrdinalIgnoreCase)
            : new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        var stableInspector = new FakeDiskInspector(new[] { eligibleUsb });
        var usbOk = new UsbCreatorService(runner, stableInspector, new FakeImageDeployService(), scope.Log);
        OperationResult okRes = await usbOk.CreateAsync(req, dryRun: false);

        Assert.True(okRes.Success, okRes.ErrorDetail);
        Assert.Contains(runner.Invocations, i => i.FileName.Contains("diskpart", StringComparison.OrdinalIgnoreCase));

        var afterScripts = Directory.Exists(usbTmpDir)
            ? Directory.GetFiles(usbTmpDir, "diskpart_disk99_*.txt").Where(f => !beforeScripts.Contains(f)).ToList()
            : new List<string>();
        Assert.Empty(afterScripts);
    }

    // -------------------------------------------------------------------------
    // 6. AutoModeService.ComputeConfirmationToken Binds All SafeDefaults Fields
    // -------------------------------------------------------------------------

    [Fact]
    public void AutoModeService_ComputeConfirmationToken_ChangesWhenAnySafeDefaultChanges()
    {
        using var scope = new TempTestScope(nameof(AutoModeService_ComputeConfirmationToken_ChangesWhenAnySafeDefaultChanges));
        var svc = new AutoModeService(
            new FakeDiskInspector(Array.Empty<DiskInfo>()),
            new FakeWinPeStub(),
            new FakeImageDeployService(),
            new FakeDirectDeployStub(),
            new FakeUsbCreatorStub(),
            new UserDataBackupService(scope.Log),
            scope.Log);

        var baseDefaults = new AutoModeSafeDefaults(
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

        var baseReq = new AutoModeExecutionRequest(
            AutoWorkflowKind.UsbBootCreator,
            @"G:\img\win11.iso",
            1,
            @"C:\",
            5,
            @"G:\pe\boot.wim",
            @"G:\pe\boot.sdi",
            baseDefaults,
            DryRun: false,
            ExplicitConfirmationAccepted: true,
            ConfirmationToken: null);

        string baseToken = svc.ComputeConfirmationToken(baseReq);

        AutoModeSafeDefaults[] mutations =
        {
            baseDefaults with { ExportDrivers = false },
            baseDefaults with { InjectUnattend = false },
            baseDefaults with { BypassWin11Requirements = false },
            baseDefaults with { ForceLocalAdmin = false },
            baseDefaults with { FormatTargetBeforeDeploy = true },
            baseDefaults with { IncludeCa2023Boot = false },
            baseDefaults with { UsbLayout = UsbPartitionLayout.SingleDualBoot },
            baseDefaults with { UsbFileSystem = UsbFileSystem.Ntfs },
            baseDefaults with { BcdBootMode = BcdBootMode.AddFirst },
            baseDefaults with { BcdTimeoutSeconds = 3 },
            baseDefaults with { UseOfflineWinPeForSystemDrive = false }
        };

        var tokens = new HashSet<string>(StringComparer.Ordinal) { baseToken };
        foreach (var mutated in mutations)
        {
            string tok = svc.ComputeConfirmationToken(baseReq with { Defaults = mutated });
            Assert.NotEqual(baseToken, tok);
            Assert.True(tokens.Add(tok), $"Collision for defaults mutation: {mutated}");
        }
    }

    // -------------------------------------------------------------------------
    // 7. ResumableDownloader Downgrade Redirect Block, Swarm Cleanup & Chunk Validation
    // -------------------------------------------------------------------------

    [Fact]
    public async Task ResumableDownloader_BlocksHttpsToHttpDowngradeRedirect()
    {
        using var scope = new TempTestScope(nameof(ResumableDownloader_BlocksHttpsToHttpDowngradeRedirect));
        var handler = new DelegateHttpHandler(req =>
        {
            var resp = new HttpResponseMessage(HttpStatusCode.Found);
            resp.Headers.Location = new Uri("http://insecure.example.com/payload.iso");
            return Task.FromResult(resp);
        });

        using var client = new HttpClient(handler);
        var downloader = new ResumableDownloader(client, scope.Log);
        var item = new CatalogItem(
            "https-downgrade", "Downgrade Test", "Win11", "x64", "24H2",
            0, string.Empty, null, "https://secure.example.com/payload.iso",
            Array.Empty<string>(), null, false);

        OperationResult res = await downloader.DownloadAsync(item, scope.SubPath("out.iso"), 1, 0, 5);
        Assert.False(res.Success);
        Assert.Contains("downgrade", res.ErrorDetail ?? res.Summary, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task ResumableDownloader_CleansUpDirtyPartAndMeta_OnSwarmFallback_AndRejectsCorruptChunks()
    {
        using var scope = new TempTestScope(nameof(ResumableDownloader_CleansUpDirtyPartAndMeta_OnSwarmFallback_AndRejectsCorruptChunks));
        byte[] goodPayload = new byte[300 * 1024];
        new Random(42).NextBytes(goodPayload);
        string expectedSha256 = Convert.ToHexString(global::System.Security.Cryptography.SHA256.HashData(goodPayload)).ToLowerInvariant();

        // Mirrors: mirror1 & mirror2 both return valid 206 initially, then swarm fails mid-download or hash mismatch;
        // fallback sequential mirror3 serves clean payload.
        var handler = new DelegateHttpHandler(req =>
        {
            string url = req.RequestUri!.AbsoluteUri;
            if (req.Method == HttpMethod.Head)
            {
                var h = new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(Array.Empty<byte>()) };
                h.Content.Headers.ContentLength = goodPayload.Length;
                h.Headers.AcceptRanges.Add("bytes");
                return Task.FromResult(h);
            }

            if (url.Contains("mirror1") || url.Contains("mirror2"))
            {
                if (req.Headers.Range is { Ranges.Count: > 0 } r)
                {
                    long from = r.Ranges.First().From ?? 0;
                    long to = r.Ranges.First().To ?? (goodPayload.Length - 1);
                    if (from == 0 && to == 0)
                    {
                        var probeResp = new HttpResponseMessage(HttpStatusCode.PartialContent)
                        {
                            Content = new ByteArrayContent(new[] { goodPayload[0] })
                        };
                        probeResp.Content.Headers.ContentRange = new ContentRangeHeaderValue(0, 0, goodPayload.Length);
                        return Task.FromResult(probeResp);
                    }

                    // Corrupt swarm byte so swarm fails SHA-256 verification and cleans .part/.part.json before fallback
                    if (url.Contains("mirror2"))
                    {
                        return Task.FromResult(new HttpResponseMessage(HttpStatusCode.InternalServerError));
                    }

                    int len = (int)(to - from + 1);
                    byte[] slice = new byte[len];
                    Array.Copy(goodPayload, from, slice, 0, len);
                    slice[0] ^= 0xFF;
                    var partResp = new HttpResponseMessage(HttpStatusCode.PartialContent) { Content = new ByteArrayContent(slice) };
                    partResp.Content.Headers.ContentRange = new ContentRangeHeaderValue(from, to, goodPayload.Length);
                    return Task.FromResult(partResp);
                }

                // Sequential attempt on mirror1 after swarm cleanup: fail so mirror3 handles cleanly
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.ServiceUnavailable));
            }

            // mirror3: clean full response
            if (req.Headers.Range is { Ranges.Count: > 0 } r3)
            {
                long from = r3.Ranges.First().From ?? 0;
                long to = r3.Ranges.First().To ?? (goodPayload.Length - 1);
                int len = (int)(to - from + 1);
                byte[] slice = new byte[len];
                Array.Copy(goodPayload, from, slice, 0, len);
                var partResp = new HttpResponseMessage(HttpStatusCode.PartialContent) { Content = new ByteArrayContent(slice) };
                partResp.Content.Headers.ContentRange = new ContentRangeHeaderValue(from, to, goodPayload.Length);
                return Task.FromResult(partResp);
            }

            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(goodPayload) });
        });

        using var client = new HttpClient(handler);
        var downloader = new ResumableDownloader(client, scope.Log);
        string dest = scope.SubPath("swarm_fallback.iso");
        string part = dest + ".part";
        string meta = dest + ".part.json";

        // Seed corrupted chunk bounds in .part / .part.json (End < Start) -> must be discarded cleanly
        await File.WriteAllBytesAsync(part, new byte[128]);
        await File.WriteAllTextAsync(meta, JsonSerializer.Serialize(new
        {
            TotalBytes = (long)goodPayload.Length,
            Chunks = new[] { new { Start = 100L, End = 50L, Completed = 0L } }
        }));

        var item = new CatalogItem(
            "swarm-test", "Swarm Fallback", "Win11", "x64", "24H2",
            goodPayload.Length, expectedSha256, null,
            "https://mirror1.example.com/a.iso",
            new[] { "https://mirror2.example.com/a.iso", "https://mirror3.example.com/a.iso" },
            null, false);

        OperationResult res = await downloader.DownloadAsync(item, dest, threads: 4, minWatchdogKbps: 0, watchdogSeconds: 5);
        Assert.True(res.Success, res.ErrorDetail);
        Assert.Equal(goodPayload, await File.ReadAllBytesAsync(dest));
        Assert.False(File.Exists(part));
        Assert.False(File.Exists(meta));
    }

    // -------------------------------------------------------------------------
    // 8. JsyOsPeAgent.exe Negative --dry-run & Non-Interactive Stdin Tests
    // -------------------------------------------------------------------------

    [Fact]
    public async Task PeAgent_RejectsDisallowedFileSystemBootModeProtectedGuidAndTraversal_WithoutHangingOnStdin()
    {
        string agentExe = Path.Combine(AppPaths.RootDir, "app", "JsyOsPeAgent.exe");
        if (!File.Exists(agentExe))
        {
            return;
        }

        using var scope = new TempTestScope(nameof(PeAgent_RejectsDisallowedFileSystemBootModeProtectedGuidAndTraversal_WithoutHangingOnStdin));
        var resolver = new DiskGuidResolver(scope.Log);
        IReadOnlyList<DiskPartitionGuidInfo> all = await resolver.GetAllPartitionGuidsAsync();
        var gptVolumes = all
            .Where(p => p.PartitionStyle == PartitionStyle.Gpt &&
                        !string.IsNullOrWhiteSpace(p.DriveLetter) &&
                        !string.IsNullOrWhiteSpace(p.DiskGuid) &&
                        !string.IsNullOrWhiteSpace(p.PartitionGuid))
            .ToList();

        if (gptVolumes.Count < 2)
        {
            return;
        }

        DiskPartitionGuidInfo sourcePart = gptVolumes[0];
        DiskPartitionGuidInfo targetPart = gptVolumes[1];

        string dummyWim = scope.SubPath("dummy.wim");
        await File.WriteAllBytesAsync(dummyWim, new byte[] { 0x4D, 0x53, 0x57, 0x49, 0x4D });
        string sourceRoot = sourcePart.DriveLetter + "\\";
        string relWim = dummyWim.StartsWith(sourceRoot, StringComparison.OrdinalIgnoreCase)
            ? "\\" + dummyWim[sourceRoot.Length..]
            : "\\dummy.wim";

        var baseManifest = new PeTaskManifest(
            SchemaVersion: 1,
            TaskId: "neg-test",
            Mode: "setup",
            CreatedUtc: DateTime.UtcNow,
            CountdownSeconds: 0,
            TargetDiskGuid: targetPart.DiskGuid,
            TargetPartitionGuid: targetPart.PartitionGuid,
            TargetDiskNumber: targetPart.DiskNumber,
            TargetPartitionNumber: targetPart.PartitionNumber,
            TargetPartitionOffsetBytes: targetPart.OffsetBytes,
            TargetFallbackDrive: targetPart.DriveLetter,
            FormatTargetBeforeApply: false,
            FormatFileSystem: "NTFS",
            SourceDiskGuid: sourcePart.DiskGuid,
            SourcePartitionGuid: sourcePart.PartitionGuid,
            SourceImageRelativePath: relWim,
            SourceImageFallbackPath: dummyWim,
            ImageIndex: 1,
            EspDiskGuid: null,
            EspPartitionGuid: null,
            DriversRelativePath: null,
            UnattendRelativePath: null,
            BootRepairMode: "UEFI",
            AutoRebootAfterComplete: false,
            RemoveTempPeEntryOnComplete: true,
            PeBcdLoaderGuid: "{11111111-2222-3333-4444-555555555555}",
            PeBcdSdiGuid: null);

        var cases = new (string Name, PeTaskManifest Manifest)[]
        {
            ("bad_fs", baseManifest with { FormatFileSystem = "BADFS" }),
            ("bad_bootmode", baseManifest with { BootRepairMode = "INVALID_MODE" }),
            ("protected_guid", baseManifest with { PeBcdLoaderGuid = "{bootmgr}" }),
            ("traversal_rel", baseManifest with { SourceImageRelativePath = @"..\..\evil.wim", SourceImageFallbackPath = string.Empty })
        };

        var jsonOpts = new JsonSerializerOptions
        {
            WriteIndented = true,
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase
        };

        foreach ((string name, PeTaskManifest manifest) in cases)
        {
            string taskFile = scope.SubPath($"task_{name}.json");
            await File.WriteAllTextAsync(taskFile, JsonSerializer.Serialize(manifest, jsonOpts), new UTF8Encoding(false));

            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            ProcessResult res = await scope.Runner.RunAsync(agentExe, $"--dry-run --task \"{taskFile}\"", ct: cts.Token);
            Assert.NotEqual(0, res.ExitCode);
        }
    }

    // -------------------------------------------------------------------------
    // Helpers
    // -------------------------------------------------------------------------

    private static DiskInfo CreateGptSystemDiskWithEsp() => CreateGptDiskWithEspForDrive(SystemDriveRoot().TrimEnd('\\'));

    private static DiskInfo CreateGptDiskWithEspForDrive(string driveColon) => new(
        DiskNumber: 0,
        FriendlyName: "GPT Test Disk",
        BusType: 17,
        BusTypeName: "NVMe",
        PartitionStyle: PartitionStyle.Gpt,
        SizeBytes: 256L * 1024 * 1024 * 1024,
        IsBoot: false,
        IsSystem: false,
        IsRemovable: false,
        MediaType: "SSD",
        Partitions: new[]
        {
            new PartitionInfo(0, 1, "S:", "ESP", "{c12a7328-f81f-11d2-ba4b-00a0c93ec93b}", 260L * 1024 * 1024, 1048576, false, true, false),
            new PartitionInfo(0, 2, driveColon, "Basic", "{ebd0a0a2-b9e5-4433-87c0-68b6b72699c7}", 200L * 1024 * 1024 * 1024, 300L * 1024 * 1024, false, false, false)
        },
        Volumes: new[]
        {
            new VolumeInfo("S:", "SYSTEM", "FAT32", "Fixed", 200L * 1024 * 1024, 260L * 1024 * 1024, "Off"),
            new VolumeInfo(driveColon, "Data", "NTFS", "Fixed", 100L * 1024 * 1024 * 1024, 200L * 1024 * 1024 * 1024, "Off")
        });

    private sealed class RecordingProcessRunner(Func<string, string, ProcessResult>? responder = null) : IProcessRunner
    {
        public List<(string FileName, string Arguments)> Invocations { get; } = new();

        public Task<ProcessResult> RunAsync(
            string fileName,
            string arguments,
            string? workingDirectory = null,
            bool useOemCodePage = false,
            IProgress<string>? lineOutput = null,
            CancellationToken ct = default)
        {
            Invocations.Add((fileName, arguments));
            if (responder is not null)
            {
                return Task.FromResult(responder(fileName, arguments));
            }
            return Task.FromResult(new ProcessResult(0, string.Empty, string.Empty));
        }
    }

    private sealed class FakeAria2ToolManager : IExternalToolManager
    {
        public Task<IReadOnlyList<ExternalToolStatus>> DetectAllAsync(CancellationToken ct = default) =>
            Task.FromResult<IReadOnlyList<ExternalToolStatus>>(Array.Empty<ExternalToolStatus>());

        public Task<ExternalToolStatus> DetectToolAsync(ExternalToolKind tool, CancellationToken ct = default) =>
            Task.FromResult(new ExternalToolStatus(ExternalToolKind.Aria2c, "aria2c.exe", true, @"C:\tools\aria2c.exe", "1.37.0", "Fake", ""));

        public Task<OperationResult> InstallOrGuideToolAsync(ExternalToolKind tool, CancellationToken ct = default) =>
            throw new NotSupportedException();
    }

    private sealed class FakeDiskInspector(IReadOnlyList<DiskInfo> disks) : IDiskInspector
    {
        public Task<IReadOnlyList<DiskInfo>> GetDisksAsync(CancellationToken ct = default) => Task.FromResult(disks);
    }

    private sealed class SequenceDiskInspector(params DiskInfo[] sequence) : IDiskInspector
    {
        private int _index;
        public Task<IReadOnlyList<DiskInfo>> GetDisksAsync(CancellationToken ct = default)
        {
            int idx = Math.Min(_index++, sequence.Length - 1);
            return Task.FromResult<IReadOnlyList<DiskInfo>>(new[] { sequence[idx] });
        }
    }

    private sealed class FakeDiskGuidResolver : IDiskGuidResolver
    {
        public Task<IReadOnlyList<DiskPartitionGuidInfo>> GetAllPartitionGuidsAsync(CancellationToken ct = default) =>
            Task.FromResult<IReadOnlyList<DiskPartitionGuidInfo>>(Array.Empty<DiskPartitionGuidInfo>());

        public Task<DiskPartitionGuidInfo?> ResolveByDriveLetterAsync(string driveLetterOrRoot, CancellationToken ct = default) =>
            Task.FromResult<DiskPartitionGuidInfo?>(null);
    }

    private sealed class FakeWimEngine : IWimImagingEngine
    {
        public Task<bool> IsWimlibAvailableAsync(CancellationToken ct = default) => Task.FromResult(false);
        public Task<OperationResult> ApplyImageAsync(string imagePath, int index, string targetDirectory, bool dryRun, IProgress<OperationProgress>? progress = null, CancellationToken ct = default) =>
            Task.FromResult(new OperationResult(true, "Applied", new[] { "dism /Apply-Image" }, Array.Empty<string>()));
        public Task<OperationResult> CaptureImageAsync(string sourceDirectory, string destinationWimPath, string imageName, BackupCompression compression, bool dryRun, IProgress<OperationProgress>? progress = null, CancellationToken ct = default) =>
            throw new NotSupportedException();
        public Task<OperationResult> ExtractFileAsync(string imagePath, int index, string internalPath, string destinationDirectory, CancellationToken ct = default) =>
            throw new NotSupportedException();
    }

    private sealed class FakeImageDeployService : IImageDeployService
    {
        public Task<WimImageMetadata> InspectImageAsync(string imagePath, CancellationToken ct = default) =>
            Task.FromResult(new WimImageMetadata(imagePath, ImageFormat.Wim, Array.Empty<ImageIndexInfo>(), true, "Fake"));
        public string GenerateUnattendXml(string edition, string architecture, string computerName, string locale) => "<unattend />";
        public Task<OperationPlan> PreviewDeploymentAsync(DeploymentRequest request, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<OperationResult> PrepareDeploymentAsync(DeploymentRequest request, bool dryRun, IProgress<OperationProgress>? progress = null, CancellationToken ct = default) => throw new NotSupportedException();
    }

    private sealed class FakeDirectDeployStub : IDirectDeployService
    {
        public string GenerateUnattendXml(UnattendOptions options) => "<unattend />";
        public Task<OperationPlan> PreviewDirectDeployAsync(DeploymentRequest request, UnattendOptions? unattendOptions = null, bool formatTarget = false, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<OperationResult> DirectDeployAsync(DeploymentRequest request, UnattendOptions? unattendOptions, bool formatTarget, bool setOneTimeBoot, bool dryRun, IProgress<OperationProgress>? progress = null, CancellationToken ct = default) => throw new NotSupportedException();
    }

    private sealed class FakeWinPeStub : IWinPeService
    {
        public Task<IReadOnlyList<(string WimPath, string SdiPath, string Label)>> DiscoverLocalPeAssetsAsync(CancellationToken ct = default) =>
            Task.FromResult<IReadOnlyList<(string, string, string)>>(Array.Empty<(string, string, string)>());
        public Task<OperationPlan> PreviewProvisionAsync(WinPeProvisionRequest request, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<OperationResult> ProvisionAsync(WinPeProvisionRequest request, bool dryRun, IProgress<OperationProgress>? progress = null, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<OperationResult> RemoveAsync(string loaderGuid, string? sdiGuid, string? storePath = null, bool dryRun = false, CancellationToken ct = default) => throw new NotSupportedException();
    }

    private sealed class FakeUsbCreatorStub : IUsbCreatorService
    {
        public Task<OperationPlan> PreviewAsync(UsbCreationRequest request, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<OperationResult> CreateAsync(UsbCreationRequest request, bool dryRun, IProgress<OperationProgress>? progress = null, CancellationToken ct = default) => throw new NotSupportedException();
    }

    private sealed class DelegateHttpHandler(Func<HttpRequestMessage, Task<HttpResponseMessage>> handler) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            handler(request);
    }
}
