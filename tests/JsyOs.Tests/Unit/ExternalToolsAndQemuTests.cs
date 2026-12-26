using System.Diagnostics;
using System.IO.Compression;
using System.Net;
using System.Security.Cryptography;
using JsyOs.Core.Abstractions;
using JsyOs.Core.Models;
using JsyOs.Core.Services;
using JsyOs.System.Services;
using Xunit;

namespace JsyOs.Tests.Unit;

public sealed class ExternalToolsAndQemuTests
{
    [Fact]
    public async Task ExternalToolManager_DetectsConfiguredAndToolsDirExecutables_AndGuidesWhenMissing()
    {
        using var scope = new TempTestScope(nameof(ExternalToolManager_DetectsConfiguredAndToolsDirExecutables_AndGuidesWhenMissing));
        string toolsDir = scope.SubPath("tools");
        string wimlibDir = Path.Combine(toolsDir, "wimlib");
        Directory.CreateDirectory(wimlibDir);
        string fakeWimlib = Path.Combine(wimlibDir, "wimlib-imagex.exe");
        await File.WriteAllBytesAsync(fakeWimlib, new byte[] { 0x4D, 0x5A });

        string customAria2 = scope.SubPath("custom", "aria2c.exe");
        Directory.CreateDirectory(Path.GetDirectoryName(customAria2)!);
        await File.WriteAllBytesAsync(customAria2, new byte[] { 0x4D, 0x5A });

        var settingsSvc = new SettingsService(scope.SubPath("settings.json"), scope.Log);
        settingsSvc.Current.Aria2Path = customAria2;
        settingsSvc.Current.QemuPath = @"G:\nonexistent_qemu\qemu-system-x86_64.exe";

        var runner = new FakeProcessRunner((exe, _) =>
        {
            if (exe.EndsWith("wimlib-imagex.exe", StringComparison.OrdinalIgnoreCase))
            {
                return new ProcessResult(0, "wimlib-imagex 1.14.4", string.Empty);
            }
            if (exe.EndsWith("aria2c.exe", StringComparison.OrdinalIgnoreCase))
            {
                return new ProcessResult(0, "aria2 version 1.37.0", string.Empty);
            }
            return new ProcessResult(1, string.Empty, "not found");
        });

        var mgr = new ExternalToolManager(settingsSvc, runner, scope.Log, toolsDirectoryOverride: toolsDir);

        ExternalToolStatus ariaStatus = await mgr.DetectToolAsync(ExternalToolKind.Aria2c);
        Assert.True(ariaStatus.IsAvailable);
        Assert.Equal("AppSettings", ariaStatus.SourceHint);
        Assert.Equal("aria2 version 1.37.0", ariaStatus.VersionText);

        ExternalToolStatus wimStatus = await mgr.DetectToolAsync(ExternalToolKind.WimlibImagex);
        Assert.True(wimStatus.IsAvailable);
        Assert.Equal("ToolsDir", wimStatus.SourceHint);
        Assert.Equal("wimlib-imagex 1.14.4", wimStatus.VersionText);

        ExternalToolStatus qemuStatus = await mgr.DetectToolAsync(ExternalToolKind.QemuSystemX86_64);
        Assert.False(qemuStatus.IsAvailable);
        Assert.Contains("qemu.weilnetz.de", qemuStatus.DownloadGuidanceUrl, StringComparison.OrdinalIgnoreCase);

        OperationResult qemuGuide = await mgr.InstallOrGuideToolAsync(ExternalToolKind.QemuSystemX86_64);
        Assert.False(qemuGuide.Success);
        Assert.Contains("qemu.weilnetz.de", qemuGuide.ErrorDetail ?? qemuGuide.Summary, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task ExternalToolManager_InstallOrGuideToolAsync_ExtractsPortableZipIntoToolsDir()
    {
        using var scope = new TempTestScope(nameof(ExternalToolManager_InstallOrGuideToolAsync_ExtractsPortableZipIntoToolsDir));
        string toolsDir = scope.SubPath("tools");

        byte[] zipBytes;
        await using (var ms = new MemoryStream())
        {
            using (var archive = new ZipArchive(ms, ZipArchiveMode.Create, leaveOpen: true))
            {
                ZipArchiveEntry entry = archive.CreateEntry("wimlib-imagex.exe");
                await using Stream es = entry.Open();
                await es.WriteAsync(new byte[] { 0x4D, 0x5A, 0x90, 0x00 });
            }
            zipBytes = ms.ToArray();
        }

        string expectedSha256 = Convert.ToHexString(SHA256.HashData(zipBytes)).ToLowerInvariant();
        using var http = new HttpClient(new FakeHttpHandler(zipBytes));
        var settingsSvc = new SettingsService(scope.SubPath("settings.json"), scope.Log);
        var runner = new FakeProcessRunner((_, _) => new ProcessResult(0, "wimlib-imagex 1.14.4", string.Empty));

        var mgr = new ExternalToolManager(
            settingsSvc,
            runner,
            scope.Log,
            http,
            toolsDir,
            expectedSha256Resolver: _ => expectedSha256);
        OperationResult res = await mgr.InstallOrGuideToolAsync(ExternalToolKind.WimlibImagex);

        Assert.True(res.Success, res.ErrorDetail);
        Assert.True(File.Exists(Path.Combine(toolsDir, "wimlib", "wimlib-imagex.exe")));
    }

    [Fact]
    public async Task ExternalToolManager_InstallOrGuideToolAsync_RejectsSha256Mismatch()
    {
        using var scope = new TempTestScope(nameof(ExternalToolManager_InstallOrGuideToolAsync_RejectsSha256Mismatch));
        string toolsDir = scope.SubPath("tools");

        byte[] zipBytes;
        await using (var ms = new MemoryStream())
        {
            using (var archive = new ZipArchive(ms, ZipArchiveMode.Create, leaveOpen: true))
            {
                ZipArchiveEntry entry = archive.CreateEntry("wimlib-imagex.exe");
                await using Stream es = entry.Open();
                await es.WriteAsync(new byte[] { 0x4D, 0x5A, 0x90, 0x00 });
            }
            zipBytes = ms.ToArray();
        }

        using var http = new HttpClient(new FakeHttpHandler(zipBytes));
        var settingsSvc = new SettingsService(scope.SubPath("settings.json"), scope.Log);
        var runner = new FakeProcessRunner((_, _) => new ProcessResult(0, "wimlib-imagex 1.14.4", string.Empty));

        var mgr = new ExternalToolManager(
            settingsSvc,
            runner,
            scope.Log,
            http,
            toolsDir,
            expectedSha256Resolver: _ => new string('0', 64));

        OperationResult res = await mgr.InstallOrGuideToolAsync(ExternalToolKind.WimlibImagex);

        Assert.False(res.Success);
        Assert.Contains("SHA-256", res.Summary, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("Sha256Mismatch", res.ErrorDetail ?? string.Empty, StringComparison.OrdinalIgnoreCase);
        Assert.False(File.Exists(Path.Combine(toolsDir, "wimlib", "wimlib-imagex.exe")));
    }

    [Fact]
    public async Task ExternalToolManager_InstallOrGuideToolAsync_RejectsZipSlipTraversalEntry()
    {
        using var scope = new TempTestScope(nameof(ExternalToolManager_InstallOrGuideToolAsync_RejectsZipSlipTraversalEntry));
        string toolsDir = scope.SubPath("tools");

        byte[] zipBytes;
        await using (var ms = new MemoryStream())
        {
            using (var archive = new ZipArchive(ms, ZipArchiveMode.Create, leaveOpen: true))
            {
                ZipArchiveEntry safeEntry = archive.CreateEntry("wimlib-imagex.exe");
                await using (Stream es = safeEntry.Open())
                {
                    await es.WriteAsync(new byte[] { 0x4D, 0x5A });
                }

                ZipArchiveEntry traversalEntry = archive.CreateEntry("../../escaped_evil.exe");
                await using (Stream es = traversalEntry.Open())
                {
                    await es.WriteAsync(new byte[] { 0x4D, 0x5A });
                }
            }
            zipBytes = ms.ToArray();
        }

        string matchingSha256 = Convert.ToHexString(SHA256.HashData(zipBytes)).ToLowerInvariant();
        using var http = new HttpClient(new FakeHttpHandler(zipBytes));
        var settingsSvc = new SettingsService(scope.SubPath("settings.json"), scope.Log);
        var runner = new FakeProcessRunner((_, _) => new ProcessResult(0, "wimlib-imagex 1.14.4", string.Empty));

        var mgr = new ExternalToolManager(
            settingsSvc,
            runner,
            scope.Log,
            http,
            toolsDir,
            expectedSha256Resolver: _ => matchingSha256);

        OperationResult res = await mgr.InstallOrGuideToolAsync(ExternalToolKind.WimlibImagex);

        Assert.False(res.Success);
        Assert.Contains("ZipSlip", res.ErrorDetail ?? string.Empty, StringComparison.OrdinalIgnoreCase);
        Assert.False(File.Exists(scope.SubPath("escaped_evil.exe")));
        Assert.False(File.Exists(Path.Combine(toolsDir, "wimlib", "wimlib-imagex.exe")));
    }

    [Fact]
    public async Task QemuPreviewService_BuildsSnapshotAndOvmfArgs_AndRedirectsTempToWorkspace()
    {
        using var scope = new TempTestScope(nameof(QemuPreviewService_BuildsSnapshotAndOvmfArgs_AndRedirectsTempToWorkspace));
        string isoPath = scope.SubPath("winpe.iso");
        string ovmfPath = scope.SubPath("OVMF_CODE.fd");
        await File.WriteAllBytesAsync(isoPath, new byte[] { 1, 2, 3, 4 });
        await File.WriteAllBytesAsync(ovmfPath, new byte[] { 5, 6, 7, 8 });

        var settingsSvc = new SettingsService(scope.SubPath("settings.json"), scope.Log);
        var toolMgr = new FakeToolManager(new ExternalToolStatus(
            ExternalToolKind.QemuSystemX86_64,
            "qemu-system-x86_64.exe",
            true,
            @"G:\JSYOS_New\tools\qemu\qemu-system-x86_64.exe",
            "QEMU 9.0",
            "ToolsDir",
            "https://qemu.weilnetz.de/w64/"));

        var qemu = new QemuPreviewService(toolMgr, settingsSvc, scope.Log);

        // 1. ISO + OVMF dry-run
        var isoReq = new QemuPreviewRequest(isoPath, null, UseUefiOvmf: true, MemoryMb: 4096, CpuCores: 4, OvmfCodePath: ovmfPath);
        OperationResult isoDry = await qemu.LaunchAsync(isoReq, dryRun: true);
        Assert.True(isoDry.Success, isoDry.ErrorDetail);
        Assert.Contains(isoDry.ExecutedCommands, c => c.Contains("-snapshot", StringComparison.Ordinal) && c.Contains("-cdrom", StringComparison.Ordinal) && c.Contains("if=pflash,format=raw,readonly=on", StringComparison.Ordinal));

        // 2. USB PhysicalDrive preview
        var usbReq = new QemuPreviewRequest(null, UsbPhysicalDiskNumber: 7, UseUefiOvmf: false);
        OperationPlan usbPlan = await qemu.PreviewLaunchAsync(usbReq);
        Assert.True(usbPlan.CanExecute, usbPlan.BlockingReason);
        Assert.Contains(usbPlan.PlannedCommands, c => c.Contains(@"\\.\PhysicalDrive7", StringComparison.Ordinal) && c.Contains("-snapshot", StringComparison.Ordinal));

        // 3. ProcessStartInfo TEMP/TMP redirection off C:
        ProcessStartInfo psi = qemu.BuildStartInfo(@"G:\JSYOS_New\tools\qemu\qemu-system-x86_64.exe", isoReq, ovmfPath);
        string expectedTmp = Path.Combine(AppPaths.DefaultWorkspaceDir, "tmp");
        Assert.Equal(expectedTmp, psi.Environment["TEMP"], ignoreCase: true);
        Assert.Equal(expectedTmp, psi.Environment["TMP"], ignoreCase: true);
        Assert.False(psi.Environment["TEMP"]!.StartsWith(@"C:\", StringComparison.OrdinalIgnoreCase));

        // 4. Missing QEMU blocks cleanly with download guidance
        var missingMgr = new FakeToolManager(new ExternalToolStatus(
            ExternalToolKind.QemuSystemX86_64,
            "qemu-system-x86_64.exe",
            false,
            null,
            null,
            "NotFound",
            "https://qemu.weilnetz.de/w64/"));
        var missingQemuSvc = new QemuPreviewService(missingMgr, settingsSvc, scope.Log);
        OperationPlan missingPlan = await missingQemuSvc.PreviewLaunchAsync(usbReq);
        Assert.False(missingPlan.CanExecute);
        Assert.Contains("qemu.weilnetz.de", missingPlan.BlockingReason ?? string.Empty, StringComparison.OrdinalIgnoreCase);
    }

    private sealed class FakeProcessRunner(Func<string, string, ProcessResult> handler) : IProcessRunner
    {
        public Task<ProcessResult> RunAsync(string fileName, string arguments, string? workingDirectory = null, bool useOemCodePage = false, IProgress<string>? lineOutput = null, CancellationToken ct = default) =>
            Task.FromResult(handler(fileName, arguments));
    }

    private sealed class FakeHttpHandler(byte[] payload) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new ByteArrayContent(payload)
            });
    }

    private sealed class FakeToolManager(ExternalToolStatus status) : IExternalToolManager
    {
        public Task<IReadOnlyList<ExternalToolStatus>> DetectAllAsync(CancellationToken ct = default) =>
            Task.FromResult<IReadOnlyList<ExternalToolStatus>>(new[] { status });

        public Task<ExternalToolStatus> DetectToolAsync(ExternalToolKind tool, CancellationToken ct = default) =>
            Task.FromResult(status);

        public Task<OperationResult> InstallOrGuideToolAsync(ExternalToolKind tool, CancellationToken ct = default) =>
            throw new NotSupportedException();
    }
}
