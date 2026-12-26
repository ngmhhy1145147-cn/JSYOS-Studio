using System.Diagnostics;
using System.Text;
using System.Text.Json;
using JsyOs.App.Services;
using JsyOs.App.ViewModels;
using JsyOs.Core.Abstractions;
using JsyOs.Core.Models;
using JsyOs.Core.Services;
using JsyOs.System.Services;
using Xunit;

namespace JsyOs.Tests.Unit;

public sealed class PeAgentAndPatcherTests
{
    [Fact]
    public async Task DiskGuidResolver_EnumeratesLivePartitions_IncludingUnmountedVolumes()
    {
        using var scope = new TempTestScope(nameof(DiskGuidResolver_EnumeratesLivePartitions_IncludingUnmountedVolumes));
        var resolver = new DiskGuidResolver(scope.Log);

        IReadOnlyList<DiskPartitionGuidInfo> all = await resolver.GetAllPartitionGuidsAsync();
        Assert.NotEmpty(all);

        string sysDrive = Path.GetPathRoot(Environment.SystemDirectory) ?? "C:\\";
        DiskPartitionGuidInfo? sysPart = await resolver.ResolveByDriveLetterAsync(sysDrive);
        Assert.NotNull(sysPart);
        Assert.False(string.IsNullOrWhiteSpace(sysPart!.VolumeGuidPath));
        if (sysPart.PartitionStyle == PartitionStyle.Gpt)
        {
            Assert.False(string.IsNullOrWhiteSpace(sysPart.DiskGuid));
            Assert.False(string.IsNullOrWhiteSpace(sysPart.PartitionGuid));
            Assert.Equal("{ebd0a0a2-b9e5-4433-87c0-68b6b72699c7}", sysPart.GptTypeGuid);
        }

        foreach (DiskPartitionGuidInfo gptPart in all.Where(p => p.PartitionStyle == PartitionStyle.Gpt))
        {
            Assert.False(string.IsNullOrWhiteSpace(gptPart.GptTypeGuid));
            Assert.StartsWith("{", gptPart.GptTypeGuid, StringComparison.Ordinal);
            Assert.EndsWith("}", gptPart.GptTypeGuid, StringComparison.Ordinal);
            Assert.Equal(gptPart.GptTypeGuid.ToLowerInvariant(), gptPart.GptTypeGuid);
            Assert.True(Guid.TryParse(gptPart.GptTypeGuid, out _));
        }
    }

    [Fact]
    public async Task WinPeViewModel_BuildTaskManifest_SelectsEspOverMsrByGptTypeGuid()
    {
        using var scope = new TempTestScope(nameof(WinPeViewModel_BuildTaskManifest_SelectsEspOverMsrByGptTypeGuid));
        var settings = new SettingsService(scope.SubPath("config", "settings.json"), scope.Log);
        await settings.LoadAsync();

        var ctx = new AppContextService(scope.Log, settings, new StubDialogService());
        var runner = new RecordingProcessRunner((_, _) => new ProcessResult(0, string.Empty, string.Empty));
        var bcd = new BcdService(runner, scope.Log);
        var winPe = new WinPeService(runner, bcd, scope.Log);
        var vm = new WinPeViewModel(ctx, winPe, bcd);

        const string disk0Guid = "{aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa}";
        const string disk1Guid = "{bbbbbbbb-bbbb-bbbb-bbbb-bbbbbbbbbbbb}";
        const string msrType = "{e3c9e316-0b5c-4db8-817d-f92df00215ae}";
        const string recoveryType = "{de94bba4-06d1-4d40-a16a-bfd50179d6ac}";
        const string espType = "{c12a7328-f81f-11d2-ba4b-00a0c93ec93b}";
        const string basicDataType = "{ebd0a0a2-b9e5-4433-87c0-68b6b72699c7}";

        var disk0Msr = new DiskPartitionGuidInfo(
            0, 1, "", @"\\?\Volume{00000001-0000-0000-0000-000000000001}\",
            PartitionStyle.Gpt, disk0Guid, "{11111111-1111-1111-1111-111111111111}",
            0, 1048576, 16 * 1024 * 1024, msrType);
        var disk0Recovery = new DiskPartitionGuidInfo(
            0, 2, "", @"\\?\Volume{00000001-0000-0000-0000-000000000002}\",
            PartitionStyle.Gpt, disk0Guid, "{22222222-2222-2222-2222-222222222222}",
            0, 17 * 1024 * 1024, 512 * 1024 * 1024, recoveryType);
        var disk0Esp = new DiskPartitionGuidInfo(
            0, 3, "", @"\\?\Volume{00000001-0000-0000-0000-000000000003}\",
            PartitionStyle.Gpt, disk0Guid, "{33333333-3333-3333-3333-333333333333}",
            0, 529 * 1024 * 1024, 100 * 1024 * 1024, espType);
        var disk0Target = new DiskPartitionGuidInfo(
            0, 4, "D:", @"\\?\Volume{00000001-0000-0000-0000-000000000004}\",
            PartitionStyle.Gpt, disk0Guid, "{44444444-4444-4444-4444-444444444444}",
            0, 629 * 1024 * 1024, 100L * 1024 * 1024 * 1024, basicDataType);

        var disk1Msr = new DiskPartitionGuidInfo(
            1, 1, "", @"\\?\Volume{00000002-0000-0000-0000-000000000001}\",
            PartitionStyle.Gpt, disk1Guid, "{55555555-5555-5555-5555-555555555555}",
            0, 1048576, 16 * 1024 * 1024, msrType);
        var disk1Target = new DiskPartitionGuidInfo(
            1, 2, "E:", @"\\?\Volume{00000002-0000-0000-0000-000000000002}\",
            PartitionStyle.Gpt, disk1Guid, "{66666666-6666-6666-6666-666666666666}",
            0, 17 * 1024 * 1024, 100L * 1024 * 1024 * 1024, basicDataType);

        vm.PartitionGuids.Add(disk0Msr);
        vm.PartitionGuids.Add(disk0Recovery);
        vm.PartitionGuids.Add(disk0Esp);
        vm.PartitionGuids.Add(disk0Target);
        vm.PartitionGuids.Add(disk1Msr);
        vm.PartitionGuids.Add(disk1Target);

        vm.SelectedSourceGuidInfo = disk0Target;
        vm.SelectedTargetGuidInfo = disk0Target;

        PeTaskManifest sameDiskManifest = vm.BuildTaskManifest();
        Assert.Equal(disk0Guid, sameDiskManifest.EspDiskGuid);
        Assert.Equal(disk0Esp.PartitionGuid, sameDiskManifest.EspPartitionGuid);

        // When target is on disk 1 (which only has an unmounted MSR and no ESP),
        // BuildTaskManifest must still pick disk 0's ESP rather than disk 1's MSR.
        vm.SelectedTargetGuidInfo = disk1Target;
        PeTaskManifest crossDiskManifest = vm.BuildTaskManifest();
        Assert.Equal(disk0Guid, crossDiskManifest.EspDiskGuid);
        Assert.Equal(disk0Esp.PartitionGuid, crossDiskManifest.EspPartitionGuid);
    }

    [Fact]
    public async Task WinPeViewModel_BuildTaskManifest_LeavesEspNullForMbrTarget()
    {
        using var scope = new TempTestScope(nameof(WinPeViewModel_BuildTaskManifest_LeavesEspNullForMbrTarget));
        var settings = new SettingsService(scope.SubPath("config", "settings.json"), scope.Log);
        await settings.LoadAsync();

        var ctx = new AppContextService(scope.Log, settings, new StubDialogService());
        var runner = new RecordingProcessRunner((_, _) => new ProcessResult(0, string.Empty, string.Empty));
        var bcd = new BcdService(runner, scope.Log);
        var winPe = new WinPeService(runner, bcd, scope.Log);
        var vm = new WinPeViewModel(ctx, winPe, bcd);

        const string disk0Guid = "{aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa}";
        const string espType = "{c12a7328-f81f-11d2-ba4b-00a0c93ec93b}";
        const string basicDataType = "{ebd0a0a2-b9e5-4433-87c0-68b6b72699c7}";

        var disk0Esp = new DiskPartitionGuidInfo(
            0, 1, "", @"\\?\Volume{00000001-0000-0000-0000-000000000001}\",
            PartitionStyle.Gpt, disk0Guid, "{11111111-1111-1111-1111-111111111111}",
            0, 1048576, 100 * 1024 * 1024, espType);
        var disk0Source = new DiskPartitionGuidInfo(
            0, 2, "C:", @"\\?\Volume{00000001-0000-0000-0000-000000000002}\",
            PartitionStyle.Gpt, disk0Guid, "{22222222-2222-2222-2222-222222222222}",
            0, 105 * 1024 * 1024, 100L * 1024 * 1024 * 1024, basicDataType);
        var disk1MbrTarget = new DiskPartitionGuidInfo(
            1, 1, "E:", @"\\?\Volume{00000002-0000-0000-0000-000000000001}\",
            PartitionStyle.Mbr, "", "",
            0x12345678u, 1048576, 100L * 1024 * 1024 * 1024, "");

        vm.PartitionGuids.Add(disk0Esp);
        vm.PartitionGuids.Add(disk0Source);
        vm.PartitionGuids.Add(disk1MbrTarget);

        vm.SelectedSourceGuidInfo = disk0Source;
        vm.SelectedTargetGuidInfo = disk1MbrTarget;

        PeTaskManifest mbrManifest = vm.BuildTaskManifest();
        Assert.Equal("BIOS", mbrManifest.BootRepairMode);
        Assert.Null(mbrManifest.EspDiskGuid);
        Assert.Null(mbrManifest.EspPartitionGuid);
    }

    [Fact]
    public async Task PeAgent_ListGuidsAndDryRunTask_ResolvesStrictGuidsAndBlocksSameVolume()
    {
        string agentExe = Path.Combine(AppPaths.RootDir, "app", "JsyOsPeAgent.exe");
        if (!File.Exists(agentExe))
        {
            // Also check relative to test bin if needed
            Assert.Fail($"Expected built native agent at {agentExe}");
        }

        using var scope = new TempTestScope(nameof(PeAgent_ListGuidsAndDryRunTask_ResolvesStrictGuidsAndBlocksSameVolume));
        ProcessResult listRes = await scope.Runner.RunAsync(agentExe, "--list-guids");
        Assert.Equal(0, listRes.ExitCode);
        Assert.Contains("JSYOS PE Agent Disk & Partition GUID Table", listRes.StandardOutput, StringComparison.Ordinal);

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

        DiskPartitionGuidInfo sourcePart = gptVolumes.FirstOrDefault(p => p.DriveLetter.Equals("G:", StringComparison.OrdinalIgnoreCase))
            ?? gptVolumes[0];
        DiskPartitionGuidInfo targetPart = gptVolumes.First(p => !p.VolumeGuidPath.Equals(sourcePart.VolumeGuidPath, StringComparison.OrdinalIgnoreCase));

        string fakeWim = scope.SubPath("dummy_install.wim");
        await File.WriteAllBytesAsync(fakeWim, new byte[] { (byte)'M', (byte)'S', (byte)'W', (byte)'I', (byte)'M' });

        string sourceRoot = sourcePart.DriveLetter + "\\";
        string relPath = fakeWim.StartsWith(sourceRoot, StringComparison.OrdinalIgnoreCase)
            ? "\\" + fakeWim[sourceRoot.Length..]
            : "\\JSYOS_New\\workspace\\dummy.wim";

        var manifest = new PeTaskManifest(
            SchemaVersion: 1,
            TaskId: "test-dryrun-01",
            Mode: "setup",
            CreatedUtc: DateTime.UtcNow,
            CountdownSeconds: 0,
            TargetDiskGuid: targetPart.DiskGuid,
            TargetPartitionGuid: targetPart.PartitionGuid,
            TargetDiskNumber: targetPart.DiskNumber,
            TargetPartitionNumber: targetPart.PartitionNumber,
            TargetPartitionOffsetBytes: targetPart.OffsetBytes,
            TargetFallbackDrive: "Z:", // Deliberately wrong letter to prove GUID resolution wins
            FormatTargetBeforeApply: false,
            FormatFileSystem: "NTFS",
            SourceDiskGuid: sourcePart.DiskGuid,
            SourcePartitionGuid: sourcePart.PartitionGuid,
            SourceImageRelativePath: relPath,
            SourceImageFallbackPath: fakeWim,
            ImageIndex: 1,
            EspDiskGuid: null,
            EspPartitionGuid: null,
            DriversRelativePath: null,
            UnattendRelativePath: null,
            BootRepairMode: "UEFI",
            AutoRebootAfterComplete: false,
            RemoveTempPeEntryOnComplete: false,
            PeBcdLoaderGuid: null,
            PeBcdSdiGuid: null);

        string taskFile = scope.SubPath("pe_task.json");
        await File.WriteAllTextAsync(taskFile, JsonSerializer.Serialize(manifest, new JsonSerializerOptions
        {
            WriteIndented = true,
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase
        }), new UTF8Encoding(false));

        ProcessResult dryRes = await scope.Runner.RunAsync(agentExe, $"--dry-run --task \"{taskFile}\"");
        Assert.Equal(0, dryRes.ExitCode);
        Assert.Contains(targetPart.PartitionGuid, dryRes.StandardOutput, StringComparison.OrdinalIgnoreCase);
        Assert.Contains(targetPart.DriveLetter, dryRes.StandardOutput, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("[DRY-RUN]", dryRes.StandardOutput, StringComparison.Ordinal);

        // Same-volume guard must fail cleanly
        var sameVolManifest = manifest with
        {
            TargetDiskGuid = sourcePart.DiskGuid,
            TargetPartitionGuid = sourcePart.PartitionGuid,
            TargetDiskNumber = sourcePart.DiskNumber,
            TargetPartitionNumber = sourcePart.PartitionNumber,
            TargetPartitionOffsetBytes = sourcePart.OffsetBytes
        };
        string badTaskFile = scope.SubPath("pe_task_same_vol.json");
        await File.WriteAllTextAsync(badTaskFile, JsonSerializer.Serialize(sameVolManifest, new JsonSerializerOptions
        {
            WriteIndented = true,
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase
        }), new UTF8Encoding(false));

        ProcessResult sameVolRes = await scope.Runner.RunAsync(agentExe, $"--dry-run --task \"{badTaskFile}\"");
        Assert.NotEqual(0, sameVolRes.ExitCode);

        // Mismatched TargetDiskGuid must NOT fall through to PartitionGuid-only match
        string mismatchedDiskGuid = targetPart.DiskGuid.Equals("{deadbeef-dead-beef-dead-beefdeadbeef}", StringComparison.OrdinalIgnoreCase)
            ? "{cafebabe-cafe-babe-cafe-babecafebabe}"
            : "{deadbeef-dead-beef-dead-beefdeadbeef}";
        var mismatchManifest = manifest with
        {
            TargetDiskGuid = mismatchedDiskGuid,
            TargetPartitionGuid = targetPart.PartitionGuid
        };
        string mismatchTaskFile = scope.SubPath("pe_task_mismatched_disk.json");
        await File.WriteAllTextAsync(mismatchTaskFile, JsonSerializer.Serialize(mismatchManifest, new JsonSerializerOptions
        {
            WriteIndented = true,
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase
        }), new UTF8Encoding(false));

        ProcessResult mismatchRes = await scope.Runner.RunAsync(agentExe, $"--dry-run --task \"{mismatchTaskFile}\"");
        Assert.NotEqual(0, mismatchRes.ExitCode);

        // Missing sourceImageRelativePath on valid sourcePartitionGuid (without fallback) must fail even in --dry-run
        var missingSourceManifest = manifest with
        {
            SourceImageRelativePath = $"\\__jsyos_missing_{Guid.NewGuid():N}\\install.wim",
            SourceImageFallbackPath = string.Empty
        };
        string missingSourceTaskFile = scope.SubPath("pe_task_missing_source.json");
        await File.WriteAllTextAsync(missingSourceTaskFile, JsonSerializer.Serialize(missingSourceManifest, new JsonSerializerOptions
        {
            WriteIndented = true,
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase
        }), new UTF8Encoding(false));

        ProcessResult missingSourceRes = await scope.Runner.RunAsync(agentExe, $"--dry-run --task \"{missingSourceTaskFile}\"");
        Assert.NotEqual(0, missingSourceRes.ExitCode);
        Assert.Contains("does not exist", missingSourceRes.StandardError, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void MergeWinpeshlIni_PreservesExistingLaunchAppsAfterAgent_AndRunsWpeinitFirst()
    {
        string existing = """
            [LaunchApps]
            %SYSTEMROOT%\System32\recenv.exe
            %SYSTEMROOT%\System32\PECMD.EXE, %SYSTEMROOT%\System32\PECMD.INI
            %SYSTEMROOT%\System32\wpeinit.exe
            """;

        string merged = WinPePatcherService.MergeWinpeshlIni(existing);
        string[] lines = merged.Split(new[] { "\r\n", "\n" }, StringSplitOptions.RemoveEmptyEntries);

        Assert.Equal("[LaunchApps]", lines[0]);
        Assert.Equal(@"%SYSTEMROOT%\System32\wpeinit.exe", lines[1]);
        Assert.Equal(@"%SYSTEMROOT%\System32\JsyOsPeAgent.exe", lines[2]);
        Assert.Equal(@"%SYSTEMROOT%\System32\recenv.exe", lines[3]);
        Assert.Equal(@"%SYSTEMROOT%\System32\PECMD.EXE, %SYSTEMROOT%\System32\PECMD.INI", lines[4]);
        Assert.Equal(@"%SYSTEMROOT%\System32\cmd.exe", lines[5]);
        Assert.Single(lines, l => l.Contains("wpeinit.exe", StringComparison.OrdinalIgnoreCase));
        Assert.Single(lines, l => l.Contains("JsyOsPeAgent.exe", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void MergeWinpeshlIni_StripsLaunchAppRecenv_AndAddsCmdFallbackWhenAbsent()
    {
        string winReIni = """
            [LaunchApp]
            AppPath=X:\sources\recovery\recenv.exe
            """;

        string merged = WinPePatcherService.MergeWinpeshlIni(winReIni);
        string[] lines = merged.Split(new[] { "\r\n", "\n" }, StringSplitOptions.RemoveEmptyEntries);

        Assert.Equal("[LaunchApps]", lines[0]);
        Assert.Equal(@"%SYSTEMROOT%\System32\wpeinit.exe", lines[1]);
        Assert.Equal(@"%SYSTEMROOT%\System32\JsyOsPeAgent.exe", lines[2]);
        Assert.Equal(@"%SYSTEMROOT%\System32\cmd.exe", lines[3]);
        Assert.DoesNotContain(lines, l => l.Contains("recenv.exe", StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(lines, l => l.Equals("[LaunchApp]", StringComparison.OrdinalIgnoreCase));

        // When [LaunchApps] already contains custom apps + cmd.exe, preserve them without duplicating cmd.exe
        string withCmd = """
            [LaunchApps]
            %SYSTEMROOT%\System32\custom_tool.exe
            %SYSTEMROOT%\System32\cmd.exe
            """;
        string mergedWithCmd = WinPePatcherService.MergeWinpeshlIni(withCmd);
        string[] cmdLines = mergedWithCmd.Split(new[] { "\r\n", "\n" }, StringSplitOptions.RemoveEmptyEntries);
        Assert.Equal(@"%SYSTEMROOT%\System32\JsyOsPeAgent.exe", cmdLines[2]);
        Assert.Equal(@"%SYSTEMROOT%\System32\custom_tool.exe", cmdLines[3]);
        Assert.Single(cmdLines, l => l.EndsWith("cmd.exe", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task PeAgent_BackupModeDryRun_AllowsNonExistentDestWim_RejectsSamePartition_AndParsesTrailingFields()
    {
        string agentExe = Path.Combine(AppPaths.RootDir, "app", "JsyOsPeAgent.exe");
        Assert.True(File.Exists(agentExe), $"Expected built native agent at {agentExe}");

        using var scope = new TempTestScope(nameof(PeAgent_BackupModeDryRun_AllowsNonExistentDestWim_RejectsSamePartition_AndParsesTrailingFields));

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

        DiskPartitionGuidInfo srcVol = gptVolumes[0];
        DiskPartitionGuidInfo dstVol = gptVolumes.First(p => !p.VolumeGuidPath.Equals(srcVol.VolumeGuidPath, StringComparison.OrdinalIgnoreCase));

        // 1. mode=backup with non-existent destination .wim and trailing OOBE/tweak JSON fields succeeds in --dry-run
        string nonExistentRelPath = $"\\__jsyos_nonexistent_{Guid.NewGuid():N}\\backup_test.wim";
        var backupManifest = new PeTaskManifest(
            SchemaVersion: 1,
            TaskId: "test-backup-dryrun-01",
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
            BackupDestinationRelativePath: nonExistentRelPath,
            BackupCompression: "max",
            BackupImageName: "JSYOS_Test_Backup",
            WifiProfilesRelativePath: @"\wifibackup",
            SkipOobeStraightToDesktop: true,
            BypassWin11Requirements: true,
            ClassicContextMenu: true,
            DisableTelemetry: true,
            RemoveBloatware: true,
            DisableDefender: true);

        string backupTaskFile = scope.SubPath("pe_task_backup.json");
        await File.WriteAllTextAsync(backupTaskFile, JsonSerializer.Serialize(backupManifest, new JsonSerializerOptions
        {
            WriteIndented = true,
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase
        }), new UTF8Encoding(false));

        ProcessResult backupDryRes = await scope.Runner.RunAsync(agentExe, $"--dry-run --task \"{backupTaskFile}\"");
        Assert.Equal(0, backupDryRes.ExitCode);
        Assert.Contains("mode=backup", backupDryRes.StandardOutput, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("backup_test.wim", backupDryRes.StandardOutput, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("Compress=max", backupDryRes.StandardOutput, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("[DRY-RUN]", backupDryRes.StandardOutput, StringComparison.Ordinal);

        // 2. Same-partition backup rejection (BackupDestination == Target)
        var samePartBackup = backupManifest with
        {
            BackupDestinationDiskGuid = srcVol.DiskGuid,
            BackupDestinationPartitionGuid = srcVol.PartitionGuid
        };
        string samePartTaskFile = scope.SubPath("pe_task_backup_same_part.json");
        await File.WriteAllTextAsync(samePartTaskFile, JsonSerializer.Serialize(samePartBackup, new JsonSerializerOptions
        {
            WriteIndented = true,
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase
        }), new UTF8Encoding(false));

        ProcessResult samePartRes = await scope.Runner.RunAsync(agentExe, $"--dry-run --task \"{samePartTaskFile}\"");
        Assert.NotEqual(0, samePartRes.ExitCode);
        Assert.Contains("Safety guard blocked", samePartRes.StandardError, StringComparison.OrdinalIgnoreCase);

        // 3. Setup mode with trailing OOBE/tweak JSON fields parses cleanly in --dry-run
        string fakeWim = scope.SubPath("setup_install.wim");
        await File.WriteAllBytesAsync(fakeWim, new byte[] { 0x4D, 0x53, 0x57, 0x49, 0x4D });
        DiskPartitionGuidInfo setupSource = gptVolumes.FirstOrDefault(p => p.DriveLetter.Equals("G:", StringComparison.OrdinalIgnoreCase)) ?? srcVol;
        DiskPartitionGuidInfo setupTarget = gptVolumes.First(p => !p.VolumeGuidPath.Equals(setupSource.VolumeGuidPath, StringComparison.OrdinalIgnoreCase));

        string setupSrcRoot = setupSource.DriveLetter + "\\";
        string setupRel = fakeWim.StartsWith(setupSrcRoot, StringComparison.OrdinalIgnoreCase)
            ? "\\" + fakeWim[setupSrcRoot.Length..]
            : string.Empty;

        var setupTrailingManifest = backupManifest with
        {
            TaskId = "test-setup-trailing-01",
            Mode = "setup",
            TargetDiskGuid = setupTarget.DiskGuid,
            TargetPartitionGuid = setupTarget.PartitionGuid,
            TargetDiskNumber = setupTarget.DiskNumber,
            TargetPartitionNumber = setupTarget.PartitionNumber,
            TargetPartitionOffsetBytes = setupTarget.OffsetBytes,
            TargetFallbackDrive = setupTarget.DriveLetter,
            SourceDiskGuid = setupSource.DiskGuid,
            SourcePartitionGuid = setupSource.PartitionGuid,
            SourceImageRelativePath = setupRel,
            SourceImageFallbackPath = fakeWim,
            BootRepairMode = "UEFI",
            BackupDestinationDiskGuid = null,
            BackupDestinationPartitionGuid = null,
            BackupDestinationRelativePath = null
        };
        string setupTaskFile = scope.SubPath("pe_task_setup_trailing.json");
        await File.WriteAllTextAsync(setupTaskFile, JsonSerializer.Serialize(setupTrailingManifest, new JsonSerializerOptions
        {
            WriteIndented = true,
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase
        }), new UTF8Encoding(false));

        ProcessResult setupDryRes = await scope.Runner.RunAsync(agentExe, $"--dry-run --task \"{setupTaskFile}\"");
        Assert.Equal(0, setupDryRes.ExitCode);
        Assert.Contains("[DRY-RUN]", setupDryRes.StandardOutput, StringComparison.Ordinal);
    }

    [Fact]
    public async Task OneClickWinPeService_PreviewAndExecute_HandlesDryRunDerivePatchBootSequenceAndReboot()
    {
        using var scope = new TempTestScope(nameof(OneClickWinPeService_PreviewAndExecute_HandlesDryRunDerivePatchBootSequenceAndReboot));
        string workDir = scope.SubPath("workspace");
        string peDir = Path.Combine(workDir, "pe");
        Directory.CreateDirectory(workDir);

        string fakeAgent = scope.SubPath("JsyOsPeAgent.exe");
        await File.WriteAllBytesAsync(fakeAgent, new byte[] { 0x4D, 0x5A });

        var spyAcq = new SpyWinPeAcquisitionService();
        var spyPatcher = new SpyWinPePatcherService();
        var spyWinPe = new SpyWinPeProvisionService();
        var spyPower = new SpyPowerService();

        var service = new OneClickWinPeService(spyAcq, spyPatcher, spyWinPe, spyPower, scope.Log);
        var req = new OneClickWinPeRequest(
            WorkspaceDirectory: workDir,
            PeAgentExePath: fakeAgent,
            MenuLabel: "JSYOS 一键维护 PE",
            TimeoutSeconds: 5,
            ForceRebuildPatchedPe: false,
            RebootImmediately: true);

        // 1. Preview + Dry-Run when no patched PE exists yet
        OperationPlan plan = await service.PreviewEnterWinPeAsync(req);
        Assert.True(plan.CanExecute);
        Assert.Contains(plan.PlannedCommands, c => c.Contains("DeriveFromLocalWinReAsync", StringComparison.Ordinal));
        Assert.Contains(plan.PlannedCommands, c => c.Contains("/bootsequence", StringComparison.OrdinalIgnoreCase));
        Assert.Contains(plan.PlannedCommands, c => c.Contains("shutdown.exe /r", StringComparison.OrdinalIgnoreCase));

        OperationResult dryRes = await service.EnterWinPeAsync(req, dryRun: true);
        Assert.True(dryRes.Success);
        Assert.Equal(0, spyAcq.DeriveCalls);
        Assert.Equal(0, spyPatcher.PatchCalls);
        Assert.Equal(0, spyWinPe.ProvisionCalls);
        Assert.Equal(0, spyPower.RebootCalls);

        // 2. Live run derives WinRE, patches PE, provisions OneTimeBootSequence, and triggers reboot
        OperationResult liveRebootRes = await service.EnterWinPeAsync(req, dryRun: false);
        Assert.True(liveRebootRes.Success, liveRebootRes.ErrorDetail);
        Assert.Equal(1, spyAcq.DeriveCalls);
        Assert.Equal(1, spyPatcher.PatchCalls);
        Assert.Equal(1, spyWinPe.ProvisionCalls);
        Assert.Equal(BcdBootMode.OneTimeBootSequence, spyWinPe.LastProvisionRequest!.BootMode);
        Assert.Equal(Path.Combine(peDir, "jsyos_pe_patched.wim"), spyWinPe.LastProvisionRequest.WimPath);
        Assert.Equal(1, spyPower.RebootCalls);

        // 3. Second live run with up-to-date patched PE and RebootImmediately=false reuses PE and skips reboot
        var noRebootReq = req with { RebootImmediately = false };
        OperationResult liveReuseRes = await service.EnterWinPeAsync(noRebootReq, dryRun: false);
        Assert.True(liveReuseRes.Success, liveReuseRes.ErrorDetail);
        Assert.Equal(1, spyAcq.DeriveCalls);
        Assert.Equal(1, spyPatcher.PatchCalls);
        Assert.Equal(2, spyWinPe.ProvisionCalls);
        Assert.Equal(1, spyPower.RebootCalls);

        // 4. Embedded manifest build writes manifest.state == "embedded", and subsequent call with EmbeddedTaskManifest=null must rebuild clean
        string stateFile = Path.Combine(peDir, "jsyos_pe_patched.wim.manifest.state");
        Assert.True(File.Exists(stateFile));
        Assert.Equal("clean", (await File.ReadAllTextAsync(stateFile)).Trim());

        var embeddedManifest = new PeTaskManifest(
            SchemaVersion: 1,
            TaskId: "embedded-01",
            Mode: "setup",
            CreatedUtc: DateTime.UtcNow,
            CountdownSeconds: 5,
            TargetDiskGuid: "{11111111-1111-1111-1111-111111111111}",
            TargetPartitionGuid: "{22222222-2222-2222-2222-222222222222}",
            TargetDiskNumber: 0,
            TargetPartitionNumber: 1,
            TargetPartitionOffsetBytes: 1048576,
            TargetFallbackDrive: "C:",
            FormatTargetBeforeApply: false,
            FormatFileSystem: "NTFS",
            SourceDiskGuid: "{11111111-1111-1111-1111-111111111111}",
            SourcePartitionGuid: "{33333333-3333-3333-3333-333333333333}",
            SourceImageRelativePath: @"\install.wim",
            SourceImageFallbackPath: @"D:\install.wim",
            ImageIndex: 1,
            EspDiskGuid: null,
            EspPartitionGuid: null,
            DriversRelativePath: null,
            UnattendRelativePath: null,
            BootRepairMode: "UEFI",
            AutoRebootAfterComplete: false,
            RemoveTempPeEntryOnComplete: false,
            PeBcdLoaderGuid: null,
            PeBcdSdiGuid: null);

        OperationResult embeddedRes = await service.EnterWinPeAsync(noRebootReq with { EmbeddedTaskManifest = embeddedManifest }, dryRun: false);
        Assert.True(embeddedRes.Success, embeddedRes.ErrorDetail);
        Assert.Equal(2, spyPatcher.PatchCalls);
        Assert.Equal("embedded", (await File.ReadAllTextAsync(stateFile)).Trim());

        // Subsequent call with EmbeddedTaskManifest == null MUST rebuild instead of reusing stale embedded WIM
        OperationResult cleanAfterEmbeddedRes = await service.EnterWinPeAsync(noRebootReq with { EmbeddedTaskManifest = null }, dryRun: false);
        Assert.True(cleanAfterEmbeddedRes.Success, cleanAfterEmbeddedRes.ErrorDetail);
        Assert.Equal(3, spyPatcher.PatchCalls);
        Assert.Equal("clean", (await File.ReadAllTextAsync(stateFile)).Trim());
    }

    [Fact]
    public async Task WinPePatcherService_LosslesslyCopiesProtectedWinRe_AndDiscardsOnDismFailure()
    {
        using var scope = new TempTestScope(nameof(WinPePatcherService_LosslesslyCopiesProtectedWinRe_AndDiscardsOnDismFailure));
        string srcDir = scope.SubPath("orig_recovery");
        Directory.CreateDirectory(srcDir);

        string srcWim = Path.Combine(srcDir, "Winre.wim");
        string srcSdi = Path.Combine(srcDir, "boot.sdi");
        string fakeAgent = scope.SubPath("JsyOsPeAgent.exe");
        string workspacePe = scope.SubPath("workspace_pe");

        await File.WriteAllBytesAsync(srcWim, new byte[] { 1, 2, 3, 4 });
        await File.WriteAllBytesAsync(srcSdi, new byte[] { 5, 6, 7, 8 });
        await File.WriteAllBytesAsync(fakeAgent, new byte[] { 0x4D, 0x5A });

        File.SetAttributes(srcWim, FileAttributes.ReadOnly | FileAttributes.Hidden | FileAttributes.System);
        try
        {
            var stubRunner = new RecordingProcessRunner((exe, args) =>
            {
                if (args.Contains("/Commit", StringComparison.OrdinalIgnoreCase))
                {
                    return new ProcessResult(1, "", "Simulated commit failure");
                }

                return new ProcessResult(0, "OK", "");
            });

            var patcher = new WinPePatcherService(stubRunner, scope.Log, new NoToolManager());
            var req = new PePatchRequest(srcWim, srcSdi, workspacePe, fakeAgent);

            OperationPlan preview = await patcher.PreviewPatchAsync(req);
            Assert.True(preview.CanExecute);

            OperationResult dryRes = await patcher.CopyAndInjectAsync(req, dryRun: true);
            Assert.True(dryRes.Success);
            Assert.Empty(stubRunner.Commands);

            OperationResult failRes = await patcher.CopyAndInjectAsync(req, dryRun: false);
            Assert.False(failRes.Success);

            // Original Winre.wim MUST remain untouched with ReadOnly|Hidden|System
            FileAttributes origAttrs = File.GetAttributes(srcWim);
            Assert.True(origAttrs.HasFlag(FileAttributes.ReadOnly));
            Assert.True(origAttrs.HasFlag(FileAttributes.Hidden));
            Assert.True(origAttrs.HasFlag(FileAttributes.System));

            // Copied workspace file must have protected attributes cleared
            string copiedWim = Path.Combine(workspacePe, "jsyos_pe_patched.wim");
            Assert.True(File.Exists(copiedWim));
            FileAttributes copyAttrs = File.GetAttributes(copiedWim);
            Assert.False(copyAttrs.HasFlag(FileAttributes.ReadOnly));
            Assert.False(copyAttrs.HasFlag(FileAttributes.Hidden));
            Assert.False(copyAttrs.HasFlag(FileAttributes.System));

            // Failure after mount must invoke /Discard
            Assert.Contains(stubRunner.Commands, c => c.Contains("/Mount-Wim", StringComparison.OrdinalIgnoreCase));
            Assert.Contains(stubRunner.Commands, c => c.Contains("/Unmount-Wim", StringComparison.OrdinalIgnoreCase) && c.Contains("/Discard", StringComparison.OrdinalIgnoreCase));
        }
        finally
        {
            File.SetAttributes(srcWim, FileAttributes.Normal);
        }
    }

    [Fact]
    public async Task WimImagingEngine_PrefersWimlibWhenAvailable_AndFallsBackToDism()
    {
        using var scope = new TempTestScope(nameof(WimImagingEngine_PrefersWimlibWhenAvailable_AndFallsBackToDism));
        string wimPath = scope.SubPath("install.wim");
        await File.WriteAllBytesAsync(wimPath, new byte[] { 0x4D, 0x53, 0x57, 0x49, 0x4D });
        string targetDir = scope.SubPath("apply_out");

        string fakeWimlib = scope.SubPath("wimlib-imagex.exe");
        await File.WriteAllBytesAsync(fakeWimlib, new byte[] { 0x4D, 0x5A });

        var wimlibRunner = new RecordingProcessRunner((_, _) => new ProcessResult(0, "100% complete", ""));
        var engineWithWimlib = new WimImagingEngine(wimlibRunner, scope.Log, new StubToolManager(fakeWimlib));

        Assert.True(await engineWithWimlib.IsWimlibAvailableAsync());
        OperationResult res1 = await engineWithWimlib.ApplyImageAsync(wimPath, 1, targetDir, dryRun: false);
        Assert.True(res1.Success);
        Assert.Contains(wimlibRunner.Commands, c => c.Contains("wimlib-imagex.exe", StringComparison.OrdinalIgnoreCase) && c.Contains("apply", StringComparison.OrdinalIgnoreCase));

        var dismRunner = new RecordingProcessRunner((_, _) => new ProcessResult(0, "100.0%", ""));
        var engineNoWimlib = new WimImagingEngine(dismRunner, scope.Log, new NoToolManager());

        Assert.False(await engineNoWimlib.IsWimlibAvailableAsync());
        OperationResult res2 = await engineNoWimlib.ApplyImageAsync(wimPath, 1, targetDir, dryRun: false);
        Assert.True(res2.Success);
        Assert.Contains(dismRunner.Commands, c => c.Contains("dism.exe", StringComparison.OrdinalIgnoreCase) && c.Contains("/Apply-Image", StringComparison.OrdinalIgnoreCase));

        OperationResult extractRes = await engineNoWimlib.ExtractFileAsync(wimPath, 1, @"\Windows\System32\winload.efi", scope.SubPath("ext"));
        Assert.False(extractRes.Success);
        Assert.Contains("wimlib", extractRes.Summary, StringComparison.OrdinalIgnoreCase);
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
            ProcessResult res = handler(fileName, arguments);
            lineOutput?.Report(res.StandardOutput);
            return Task.FromResult(res);
        }
    }

    private sealed class StubDialogService : IDialogService
    {
        public bool Confirm(string title, string message, string confirmButtonText = "确认执行", bool isDanger = false) => true;
        public void ShowInfo(string title, string message) { }
        public void ShowError(string title, string message) { }
        public void ShowPlanPreview(OperationPlan plan) { }
        public void ShowTextPreview(string title, string subTitle, string text) { }
        public string? PickOpenFile(string title, string filter, string? initialDirectory = null) => null;
        public string? PickSaveFile(string title, string filter, string defaultExt, string? defaultFileName = null, string? initialDirectory = null) => null;
        public string? PickFolder(string title, string? initialDirectory = null) => null;
    }

    private sealed class NoToolManager : IExternalToolManager
    {
        public Task<IReadOnlyList<ExternalToolStatus>> DetectAllAsync(CancellationToken ct = default) =>
            Task.FromResult<IReadOnlyList<ExternalToolStatus>>(Array.Empty<ExternalToolStatus>());

        public Task<ExternalToolStatus> DetectToolAsync(ExternalToolKind tool, CancellationToken ct = default) =>
            Task.FromResult(new ExternalToolStatus(tool, tool.ToString(), false, null, null, "", ""));

        public Task<OperationResult> InstallOrGuideToolAsync(ExternalToolKind tool, CancellationToken ct = default) =>
            Task.FromResult(new OperationResult(false, "Unavailable", Array.Empty<string>(), Array.Empty<string>()));
    }

    private sealed class StubToolManager(string wimlibPath) : IExternalToolManager
    {
        public Task<IReadOnlyList<ExternalToolStatus>> DetectAllAsync(CancellationToken ct = default) =>
            Task.FromResult<IReadOnlyList<ExternalToolStatus>>(Array.Empty<ExternalToolStatus>());

        public Task<ExternalToolStatus> DetectToolAsync(ExternalToolKind tool, CancellationToken ct = default)
        {
            if (tool == ExternalToolKind.WimlibImagex)
            {
                return Task.FromResult(new ExternalToolStatus(tool, "wimlib-imagex.exe", true, wimlibPath, "1.14", "Test", ""));
            }

            return Task.FromResult(new ExternalToolStatus(tool, tool.ToString(), false, null, null, "", ""));
        }

        public Task<OperationResult> InstallOrGuideToolAsync(ExternalToolKind tool, CancellationToken ct = default) =>
            Task.FromResult(new OperationResult(false, "Unavailable", Array.Empty<string>(), Array.Empty<string>()));
    }

    private sealed class SpyWinPeAcquisitionService : IWinPeAcquisitionService
    {
        public int DeriveCalls { get; private set; }

        public Task<IReadOnlyList<CatalogItem>> GetOpenSourceWinPeCatalogAsync(CancellationToken ct = default) =>
            Task.FromResult<IReadOnlyList<CatalogItem>>(Array.Empty<CatalogItem>());

        public Task<OperationResult> AcquireOpenSourceWinPeAsync(CatalogItem item, string workspacePeDir, IProgress<DownloadProgress>? progress = null, CancellationToken ct = default) =>
            throw new NotSupportedException();

        public async Task<OperationResult> DeriveFromLocalWinReAsync(string workspacePeDir, CancellationToken ct = default)
        {
            DeriveCalls++;
            Directory.CreateDirectory(workspacePeDir);
            string wim = Path.Combine(workspacePeDir, "Winre_jsyos.wim");
            string sdi = Path.Combine(workspacePeDir, "boot.sdi");
            await File.WriteAllBytesAsync(wim, new byte[] { 1, 2, 3, 4 }, ct);
            await File.WriteAllBytesAsync(sdi, new byte[] { 5, 6, 7, 8 }, ct);
            return new OperationResult(true, "Derived mock WinRE", new[] { "reagentc" }, new[] { wim, sdi });
        }
    }

    private sealed class SpyWinPePatcherService : IWinPePatcherService
    {
        public int PatchCalls { get; private set; }

        public Task<OperationPlan> PreviewPatchAsync(PePatchRequest request, CancellationToken ct = default) =>
            Task.FromResult(new OperationPlan("Spy Patch", false, true, new[] { "patch-pe" }, new[] { request.WorkspacePeDirectory }, Array.Empty<string>(), true, null));

        public async Task<OperationResult> CopyAndInjectAsync(PePatchRequest request, bool dryRun, IProgress<OperationProgress>? progress = null, CancellationToken ct = default)
        {
            PatchCalls++;
            Directory.CreateDirectory(request.WorkspacePeDirectory);
            string outWim = Path.Combine(request.WorkspacePeDirectory, request.OutputWimFileName);
            string outSdi = Path.Combine(request.WorkspacePeDirectory, "boot.sdi");
            await File.WriteAllBytesAsync(outWim, new byte[] { 1, 2, 3, 4, 5 }, ct);
            if (!File.Exists(outSdi))
            {
                await File.WriteAllBytesAsync(outSdi, new byte[] { 6, 7, 8, 9 }, ct);
            }
            return new OperationResult(true, "Patched mock PE", new[] { "dism /Commit" }, new[] { outWim, outSdi });
        }
    }

    private sealed class SpyWinPeProvisionService : IWinPeService
    {
        public int ProvisionCalls { get; private set; }
        public WinPeProvisionRequest? LastProvisionRequest { get; private set; }

        public Task<IReadOnlyList<(string WimPath, string SdiPath, string Label)>> DiscoverLocalPeAssetsAsync(CancellationToken ct = default) =>
            Task.FromResult<IReadOnlyList<(string, string, string)>>(Array.Empty<(string, string, string)>());

        public Task<OperationPlan> PreviewProvisionAsync(WinPeProvisionRequest request, CancellationToken ct = default) =>
            Task.FromResult(new OperationPlan("Spy BCD", true, true, new[] { $"bcdedit /bootsequence {request.LoaderGuid}" }, Array.Empty<string>(), Array.Empty<string>(), true, null));

        public Task<OperationResult> ProvisionAsync(WinPeProvisionRequest request, bool dryRun, IProgress<OperationProgress>? progress = null, CancellationToken ct = default)
        {
            ProvisionCalls++;
            LastProvisionRequest = request;
            return Task.FromResult(new OperationResult(true, "Provisioned mock BCD", new[] { $"bcdedit /bootsequence {request.LoaderGuid}" }, Array.Empty<string>()));
        }

        public Task<OperationResult> RemoveAsync(string loaderGuid, string? sdiGuid, string? storePath = null, bool dryRun = false, CancellationToken ct = default) =>
            Task.FromResult(new OperationResult(true, "Removed", Array.Empty<string>(), Array.Empty<string>()));
    }

    private sealed class SpyPowerService : IPowerService
    {
        public int RebootCalls { get; private set; }

        public Task<ProcessResult> RebootNowAsync(bool toUefiFirmware, string? comment = null, CancellationToken ct = default)
        {
            RebootCalls++;
            return Task.FromResult(new ProcessResult(0, "Rebooting", string.Empty));
        }
    }
}
