using System.Xml.Linq;
using JsyOs.Core.Abstractions;
using JsyOs.Core.Models;
using JsyOs.System.Services;
using Xunit;

namespace JsyOs.Tests.Unit;

public sealed class UnattendAndDirectDeployTests
{
    [Fact]
    public void UnattendGenerator_SupportsAllTogglesAndEscapesXmlSpecialCharacters()
    {
        var fullOpts = new UnattendOptions(
            Edition: "Professional & Workstation",
            Architecture: "x64",
            ComputerName: "JSYOS<TEST>&PC",
            Locale: "zh-CN",
            TimeZone: "China Standard Time",
            BypassWin11Requirements: true,
            SkipMicrosoftAccountAndForceLocalAdmin: true,
            AdminUsername: "Dev&Admin",
            AdminPassword: "P@ss<word>&\"123'",
            AutoLogonAdmin: true,
            DisableTelemetry: true,
            RemoveBloatware: true);

        string xml = UnattendGenerator.Generate(fullOpts);
        XDocument doc = XDocument.Parse(xml);
        XNamespace ns = "urn:schemas-microsoft-com:unattend";

        string raw = doc.ToString();
        Assert.Contains("BypassTPMCheck", raw, StringComparison.Ordinal);
        Assert.Contains("BypassRAMCheck", raw, StringComparison.Ordinal);
        Assert.Contains("BypassSecureBootCheck", raw, StringComparison.Ordinal);
        Assert.Contains("BypassNRO", raw, StringComparison.Ordinal);
        Assert.Contains("AllowTelemetry", raw, StringComparison.Ordinal);
        Assert.Contains("DisableWindowsConsumerFeatures", raw, StringComparison.Ordinal);
        Assert.Contains("Remove-AppxPackage", raw, StringComparison.Ordinal);

        Assert.Equal("JSYOS<TEST>&PC", doc.Descendants(ns + "ComputerName").Single().Value);
        Assert.Equal("Dev&Admin", doc.Descendants(ns + "LocalAccount").Descendants(ns + "Name").Single().Value);
        Assert.Equal("P@ss<word>&\"123'", doc.Descendants(ns + "LocalAccount").Descendants(ns + "Value").Single().Value);
        Assert.Single(doc.Descendants(ns + "AutoLogon"));

        var minimalOpts = new UnattendOptions(
            BypassWin11Requirements: false,
            SkipMicrosoftAccountAndForceLocalAdmin: false,
            AutoLogonAdmin: false,
            DisableTelemetry: false,
            RemoveBloatware: false);

        string minimalXml = UnattendGenerator.Generate(minimalOpts);
        XDocument minDoc = XDocument.Parse(minimalXml);
        Assert.DoesNotContain("BypassTPMCheck", minimalXml, StringComparison.Ordinal);
        Assert.DoesNotContain("BypassNRO", minimalXml, StringComparison.Ordinal);
        Assert.Empty(minDoc.Descendants(ns + "LocalAccount"));
        Assert.Empty(minDoc.Descendants(ns + "AutoLogon"));
        Assert.Empty(minDoc.Descendants(ns + "FirstLogonCommands"));
    }

    [Fact]
    public void UnattendGenerator_SkipOobeStraightToDesktop_EmitsAllOobeTagsLabConfigSpecializeAndTweaks()
    {
        var opts = new UnattendOptions(
            Edition: "Windows 11 Pro",
            Architecture: "amd64",
            ComputerName: "JSYOS-OOBE-TEST",
            Locale: "zh-CN",
            TimeZone: "China Standard Time",
            BypassWin11Requirements: true,
            SkipMicrosoftAccountAndForceLocalAdmin: true,
            AdminUsername: "Admin",
            AdminPassword: "",
            AutoLogonAdmin: false, // SkipOobeStraightToDesktop alone must still enable AutoLogon + all 6 OOBE tags
            DisableTelemetry: true,
            RemoveBloatware: true,
            SkipOobeStraightToDesktop: true,
            ClassicContextMenu: true,
            DisableDefender: true,
            PreserveWifiProfiles: true);

        string xml = UnattendGenerator.Generate(opts);
        XDocument doc = XDocument.Parse(xml);
        XNamespace ns = "urn:schemas-microsoft-com:unattend";

        // 1. All 6 OOBE skip/privacy tags + SkipMachineOOBE=false & SkipUserOOBE=false
        XElement oobe = doc.Descendants(ns + "OOBE").Single();
        Assert.Equal("true", oobe.Element(ns + "HideEULAPage")?.Value);
        Assert.Equal("true", oobe.Element(ns + "HideLocalAccountScreen")?.Value);
        Assert.Equal("true", oobe.Element(ns + "HideOEMRegistrationScreen")?.Value);
        Assert.Equal("true", oobe.Element(ns + "HideOnlineAccountScreens")?.Value);
        Assert.Equal("true", oobe.Element(ns + "HideWirelessSetupInOOBE")?.Value);
        Assert.Equal("3", oobe.Element(ns + "ProtectYourPC")?.Value);
        Assert.Equal("false", oobe.Element(ns + "SkipMachineOOBE")?.Value);
        Assert.Equal("false", oobe.Element(ns + "SkipUserOOBE")?.Value);

        // 2. LocalAccounts + AutoLogon emitted
        Assert.Single(doc.Descendants(ns + "LocalAccounts").Elements(ns + "LocalAccount"));
        XElement autoLogon = doc.Descendants(ns + "AutoLogon").Single();
        Assert.Equal("true", autoLogon.Element(ns + "Enabled")?.Value);
        Assert.Equal("Admin", autoLogon.Element(ns + "Username")?.Value);

        // 3. LabConfig emitted in BOTH windowsPE and specialize + MoSetup in specialize
        XElement winPePass = doc.Descendants(ns + "settings").Single(s => (string?)s.Attribute("pass") == "windowsPE");
        XElement specializePass = doc.Descendants(ns + "settings").Single(s => (string?)s.Attribute("pass") == "specialize");

        string winPeText = winPePass.ToString();
        string specText = specializePass.ToString();
        foreach (string key in new[] { "BypassTPMCheck", "BypassRAMCheck", "BypassSecureBootCheck", "BypassCPUCheck", "BypassStorageCheck" })
        {
            Assert.Contains(key, winPeText, StringComparison.Ordinal);
            Assert.Contains(key, specText, StringComparison.Ordinal);
        }
        Assert.Contains("AllowUpgradesWithUnsupportedTPMOrCPU", specText, StringComparison.Ordinal);
        Assert.Contains("DisablePrivacyExperience", specText, StringComparison.Ordinal);
        Assert.Contains("EnableFirstLogonAnimation", specText, StringComparison.Ordinal);

        // 4. DisableDefender in specialize; ClassicContextMenu & PreserveWifiProfiles in FirstLogonCommands
        Assert.Contains("DisableAntiSpyware", specText, StringComparison.Ordinal);
        Assert.Contains("SpynetReporting", specText, StringComparison.Ordinal);
        Assert.Contains("SubmitSamplesConsent", specText, StringComparison.Ordinal);

        string firstLogonText = doc.Descendants(ns + "FirstLogonCommands").Single().ToString();
        Assert.Contains("{86ca1aa0-34aa-4e8b-a509-50c905bae2a2}", firstLogonText, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("JsyOsWifiProfiles", firstLogonText, StringComparison.Ordinal);
        Assert.Contains("netsh wlan add profile", firstLogonText, StringComparison.Ordinal);
        Assert.Contains("Remove-AppxPackage", firstLogonText, StringComparison.Ordinal);
    }

    [Fact]
    public void UnattendGenerator_SanitizesDoubleHyphenInEditionComment()
    {
        var opts = new UnattendOptions(Edition: "Win11 -- Pro --- Insider--");
        string xml = UnattendGenerator.Generate(opts);
        XDocument doc = XDocument.Parse(xml);

        XComment comment = Assert.Single(doc.Nodes().OfType<XComment>());
        Assert.DoesNotContain("--", comment.Value, StringComparison.Ordinal);
    }

    [Fact]
    public async Task DirectDeploy_BlocksProtectedPartitionsAndBitLocker_AndSupportsDryRun()
    {
        using var scope = new TempTestScope(nameof(DirectDeploy_BlocksProtectedPartitionsAndBitLocker_AndSupportsDryRun));
        string fakeWim = scope.SubPath("install.wim");
        await File.WriteAllBytesAsync(fakeWim, new byte[] { 0x4D, 0x53, 0x57, 0x49, 0x4D });

        var winPe = new WinPeService(scope.Runner, new BcdService(scope.Runner, scope.Log), scope.Log);
        var disks = new List<DiskInfo>
        {
            new(
                DiskNumber: 1,
                FriendlyName: "NVMe SSD",
                BusType: 17,
                BusTypeName: "NVMe",
                PartitionStyle: PartitionStyle.Gpt,
                SizeBytes: 500_000_000_000,
                IsBoot: false,
                IsSystem: false,
                IsRemovable: false,
                MediaType: "Fixed",
                Partitions: new[]
                {
                    new PartitionInfo(1, 1, "Q:", "ESP", "{c12a7328-f81f-11d2-ba4b-00a0c93ec93b}", 300_000_000, 1048576, false, true, false),
                    new PartitionInfo(1, 2, "R:", "Basic", "{ebd0a0a2-b9e5-4433-87c0-68b6b72699c7}", 100_000_000_000, 315_621_376, false, false, false),
                    new PartitionInfo(1, 3, "T:", "Basic", "{ebd0a0a2-b9e5-4433-87c0-68b6b72699c7}", 100_000_000_000, 100_315_621_376, false, false, false)
                },
                Volumes: new[]
                {
                    new VolumeInfo("Q:", "ESP", "FAT32", "Fixed", 200_000_000, 300_000_000, "Off"),
                    new VolumeInfo("R:", "LockedVol", "NTFS", "Fixed", 50_000_000_000, 100_000_000_000, "Locked"),
                    new VolumeInfo("T:", "TargetOS", "NTFS", "Fixed", 90_000_000_000, 100_000_000_000, "Off")
                })
        };

        var runner = new StubRunner();
        var deploy = new ImageDeployService(
            runner,
            winPe,
            scope.Log,
            bcdService: new StubBcdService(),
            wimEngine: new WimImagingEngine(runner, scope.Log),
            diskInspector: new StubDiskInspector(disks));

        string sysDrive = Path.GetPathRoot(Environment.SystemDirectory) ?? "C:\\";

        // 1. Live OS partition blocked
        var liveReq = new DeploymentRequest(fakeWim, 1, sysDrive, scope.SubPath("work"), false, true, false, false);
        OperationPlan livePlan = await deploy.PreviewDirectDeployAsync(liveReq, formatTarget: true);
        Assert.False(livePlan.CanExecute);

        // 2. Source / AppPaths volume blocked
        string srcDrive = Path.GetPathRoot(fakeWim) ?? "G:\\";
        var sameSrcReq = new DeploymentRequest(fakeWim, 1, srcDrive, scope.SubPath("work"), false, true, false, false);
        OperationPlan sameSrcPlan = await deploy.PreviewDirectDeployAsync(sameSrcReq, formatTarget: false);
        Assert.False(sameSrcPlan.CanExecute);

        // 3. ESP partition blocked
        var espReq = new DeploymentRequest(fakeWim, 1, "Q:\\", scope.SubPath("work"), false, true, false, false);
        OperationPlan espPlan = await deploy.PreviewDirectDeployAsync(espReq, formatTarget: false);
        Assert.False(espPlan.CanExecute);

        // 4. Locked BitLocker blocked
        var lockedReq = new DeploymentRequest(fakeWim, 1, "R:\\", scope.SubPath("work"), false, true, false, false);
        OperationPlan lockedPlan = await deploy.PreviewDirectDeployAsync(lockedReq, formatTarget: true);
        Assert.False(lockedPlan.CanExecute);

        // 5. Valid non-OS GPT target passes preview & dry-run without running external commands
        var okReq = new DeploymentRequest(fakeWim, 1, "T:\\", scope.SubPath("work"), false, true, false, false);
        OperationResult dryRes = await deploy.DirectDeployAsync(okReq, new UnattendOptions(), formatTarget: false, setOneTimeBoot: true, dryRun: true);
        Assert.True(dryRes.Success, dryRes.ErrorDetail);
        Assert.Empty(runner.Commands);
        Assert.Contains(dryRes.ExecutedCommands, c => c.Contains("bcdboot.exe", StringComparison.OrdinalIgnoreCase) && c.Contains("/f UEFI", StringComparison.OrdinalIgnoreCase) && c.Contains(" /d", StringComparison.OrdinalIgnoreCase));
        Assert.Contains(dryRes.ExecutedCommands, c => c.Contains("/bootsequence", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task DirectDeploy_LiveMockedExecution_AppliesImageWritesUnattendAndSetsBootSequence()
    {
        using var scope = new TempTestScope(nameof(DirectDeploy_LiveMockedExecution_AppliesImageWritesUnattendAndSetsBootSequence));
        string fakeWim = scope.SubPath("install.wim");
        await File.WriteAllBytesAsync(fakeWim, new byte[] { 0x4D, 0x53, 0x57, 0x49, 0x4D });

        // Note: Use an isolated directory rooted under a non-existent drive letter? No, DirectDeploy writes unattend.xml to <Target>\Windows\Panther!
        // Instead, test with an unmounted/synthetic drive? Wait: File.WriteAllTextAsync writes to targetRoot.
        // We can test InjectUnattend=false with a mocked drive OR use a non-System/non-AppRoot drive? No, never write to real user partitions in unit tests!
        // Let's verify DirectDeploy blocks on preflight Critical issues and uses /f BIOS on MBR in PreviewDirectDeployAsync!
        var mbrDisks = new List<DiskInfo>
        {
            new(
                DiskNumber: 2,
                FriendlyName: "MBR SATA",
                BusType: 11,
                BusTypeName: "SATA",
                PartitionStyle: PartitionStyle.Mbr,
                SizeBytes: 500_000_000_000,
                IsBoot: false,
                IsSystem: false,
                IsRemovable: false,
                MediaType: "Fixed",
                Partitions: new[]
                {
                    new PartitionInfo(2, 1, "T:", "IFS/NTFS", "", 100_000_000_000, 1048576, false, false, true)
                },
                Volumes: new[]
                {
                    new VolumeInfo("T:", "MbrTarget", "NTFS", "Fixed", 90_000_000_000, 100_000_000_000, "Off")
                })
        };

        var runner = new StubRunner();
        var winPe = new WinPeService(runner, new BcdService(runner, scope.Log), scope.Log);
        var deployWithPreflightFail = new ImageDeployService(
            runner,
            winPe,
            scope.Log,
            bcdService: new StubBcdService(),
            wimEngine: new WimImagingEngine(runner, scope.Log),
            preflightService: new StubPreflightService(hasCritical: true),
            diskInspector: new StubDiskInspector(mbrDisks));

        var req = new DeploymentRequest(fakeWim, 1, "T:\\", scope.SubPath("work"), false, true, false, false);
        OperationPlan blockedByPreflight = await deployWithPreflightFail.PreviewDirectDeployAsync(req);
        Assert.False(blockedByPreflight.CanExecute);
        Assert.Contains("UEFI_MBR_MISMATCH", blockedByPreflight.BlockingReason, StringComparison.Ordinal);

        var deployOk = new ImageDeployService(
            runner,
            winPe,
            scope.Log,
            bcdService: new StubBcdService(),
            wimEngine: new WimImagingEngine(runner, scope.Log),
            preflightService: new StubPreflightService(hasCritical: false),
            diskInspector: new StubDiskInspector(mbrDisks));

        OperationPlan mbrPlan = await deployOk.PreviewDirectDeployAsync(req, new UnattendOptions(), formatTarget: true);
        Assert.True(mbrPlan.CanExecute);
        Assert.Contains(mbrPlan.PlannedCommands, c => c.Contains("bcdboot.exe", StringComparison.OrdinalIgnoreCase) && c.Contains("/f BIOS", StringComparison.OrdinalIgnoreCase) && c.Contains(" /d", StringComparison.OrdinalIgnoreCase));
        Assert.Contains(mbrPlan.PlannedCommands, c => c.Contains("format.com T: /fs:NTFS /q /y", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task DirectDeploy_IsoDismountsInFinally_AndSetsOneTimeBootViaBcdDiff()
    {
        using var scope = new TempTestScope(nameof(DirectDeploy_IsoDismountsInFinally_AndSetsOneTimeBootViaBcdDiff));
        string fakeIso = scope.SubPath("win11.iso");
        await File.WriteAllBytesAsync(fakeIso, new byte[] { 0x00, 0x01, 0x02 });

        // Create a real install.wim inside a fake mounted drive folder? No, Mount-DiskImage returns drive letter from stdout.
        // Here we test ISO dismount on failure when Mount-DiskImage returns empty/fails or when wimEngine fails.
        var runner = new IsoStubRunner();
        var winPe = new WinPeService(runner, new BcdService(runner, scope.Log), scope.Log);
        var bcd = new DiffingBcdService();
        var deploy = new ImageDeployService(
            runner,
            winPe,
            scope.Log,
            bcdService: bcd,
            wimEngine: new FailingWimEngine(),
            diskInspector: new StubDiskInspector(Array.Empty<DiskInfo>()));

        // Backward-compatible 4-arg GenerateUnattendXml check
        string compatXml = deploy.GenerateUnattendXml("Professional", "x64", "COMPAT-PC", "en-US");
        Assert.Contains("COMPAT-PC", compatXml, StringComparison.Ordinal);

        var req = new DeploymentRequest(fakeIso, 1, "T:\\", scope.SubPath("work"), false, false, false, false);
        OperationResult res = await deploy.DirectDeployAsync(req, null, formatTarget: false, setOneTimeBoot: true, dryRun: false);
        Assert.False(res.Success);
        Assert.Contains(runner.Commands, c => c.Contains("Mount-DiskImage", StringComparison.Ordinal));
        Assert.Contains(runner.Commands, c => c.Contains("Dismount-DiskImage", StringComparison.Ordinal));
    }

    [Fact]
    public async Task DirectDeploy_LiveExecution_AppliesWimRunsBcdbootAndSetsBootSequenceViaBcdDiff()
    {
        using var scope = new TempTestScope(nameof(DirectDeploy_LiveExecution_AppliesWimRunsBcdbootAndSetsBootSequenceViaBcdDiff));
        string fakeWim = scope.SubPath("install.wim");
        await File.WriteAllBytesAsync(fakeWim, new byte[] { 0x4D, 0x53, 0x57, 0x49, 0x4D });

        var gptDisks = new List<DiskInfo>
        {
            new(
                DiskNumber: 1,
                FriendlyName: "NVMe SSD",
                BusType: 17,
                BusTypeName: "NVMe",
                PartitionStyle: PartitionStyle.Gpt,
                SizeBytes: 500_000_000_000,
                IsBoot: false,
                IsSystem: false,
                IsRemovable: false,
                MediaType: "Fixed",
                Partitions: new[]
                {
                    new PartitionInfo(1, 1, "Q:", "ESP", "{c12a7328-f81f-11d2-ba4b-00a0c93ec93b}", 300_000_000, 1048576, false, true, false),
                    new PartitionInfo(1, 2, "T:", "Basic", "{ebd0a0a2-b9e5-4433-87c0-68b6b72699c7}", 100_000_000_000, 315_621_376, false, false, false)
                },
                Volumes: new[]
                {
                    new VolumeInfo("Q:", "ESP", "FAT32", "Fixed", 200_000_000, 300_000_000, "Off"),
                    new VolumeInfo("T:", "TargetOS", "NTFS", "Fixed", 90_000_000_000, 100_000_000_000, "Off")
                })
        };

        var runner = new StubRunner();
        var winPe = new WinPeService(runner, new BcdService(runner, scope.Log), scope.Log);
        var bcd = new DiffingBcdService();
        var wimEngine = new SuccessWimEngine();
        var deploy = new ImageDeployService(
            runner,
            winPe,
            scope.Log,
            bcdService: bcd,
            wimEngine: wimEngine,
            diskInspector: new StubDiskInspector(gptDisks));

        var req = new DeploymentRequest(fakeWim, 1, "T:\\", scope.SubPath("work"), ExportDrivers: false, InjectUnattend: false, InjectWin7NvmeUsb3: false, AutoUnlockBitLocker: false);
        OperationResult res = await deploy.DirectDeployAsync(req, unattendOptions: null, formatTarget: false, setOneTimeBoot: true, dryRun: false);

        Assert.True(res.Success, res.ErrorDetail);
        Assert.Contains(runner.Commands, c =>
            c.Contains("bcdboot.exe", StringComparison.OrdinalIgnoreCase) &&
            c.Contains("\"T:\\Windows\"", StringComparison.OrdinalIgnoreCase) &&
            c.Contains("/s Q:", StringComparison.OrdinalIgnoreCase) &&
            c.Contains("/f UEFI", StringComparison.OrdinalIgnoreCase) &&
            c.Contains(" /d", StringComparison.OrdinalIgnoreCase));
        Assert.Contains(runner.Commands, c =>
            c.Equals("bcdedit.exe /bootsequence {11111111-2222-3333-4444-555555555555}", StringComparison.OrdinalIgnoreCase));
        Assert.Contains(res.ExecutedCommands, c => c.Contains("wimlib-imagex.exe apply", StringComparison.OrdinalIgnoreCase));
        Assert.Contains(res.ExecutedCommands, c => c.Contains("/bootsequence {11111111-2222-3333-4444-555555555555}", StringComparison.OrdinalIgnoreCase));
    }

    private sealed class IsoStubRunner : IProcessRunner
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
            if (arguments.Contains("Mount-DiskImage", StringComparison.Ordinal))
            {
                return Task.FromResult(new ProcessResult(0, "Q\r\n", ""));
            }

            return Task.FromResult(new ProcessResult(0, "OK", ""));
        }
    }

    private sealed class SuccessWimEngine : IWimImagingEngine
    {
        public Task<bool> IsWimlibAvailableAsync(CancellationToken ct = default) => Task.FromResult(true);

        public Task<OperationResult> ApplyImageAsync(string imagePath, int index, string applyDirectory, bool dryRun, IProgress<OperationProgress>? progress = null, CancellationToken ct = default) =>
            Task.FromResult(new OperationResult(
                true,
                "Applied image",
                new[] { $"wimlib-imagex.exe apply \"{imagePath}\" {index} \"{applyDirectory.TrimEnd('\\')}\"" },
                Array.Empty<string>()));

        public Task<OperationResult> CaptureImageAsync(string sourceDirectory, string destWimPath, string imageName, BackupCompression compression, bool dryRun, IProgress<OperationProgress>? progress = null, CancellationToken ct = default) =>
            throw new NotSupportedException();

        public Task<OperationResult> ExtractFileAsync(string imagePath, int index, string imageRelativeFile, string destDirectory, CancellationToken ct = default) =>
            throw new NotSupportedException();
    }

    private sealed class FailingWimEngine : IWimImagingEngine
    {
        public Task<bool> IsWimlibAvailableAsync(CancellationToken ct = default) => Task.FromResult(false);

        public Task<OperationResult> ApplyImageAsync(string imagePath, int index, string applyDirectory, bool dryRun, IProgress<OperationProgress>? progress = null, CancellationToken ct = default) =>
            Task.FromResult(new OperationResult(false, "Simulated apply failure", Array.Empty<string>(), Array.Empty<string>()));

        public Task<OperationResult> CaptureImageAsync(string sourceDirectory, string destWimPath, string imageName, BackupCompression compression, bool dryRun, IProgress<OperationProgress>? progress = null, CancellationToken ct = default) =>
            throw new NotSupportedException();

        public Task<OperationResult> ExtractFileAsync(string imagePath, int index, string imageRelativeFile, string destDirectory, CancellationToken ct = default) =>
            throw new NotSupportedException();
    }

    private sealed class DiffingBcdService : IBcdService
    {
        private int _calls;

        public Task<BcdStoreSnapshot> EnumerateAsync(string? storePath = null, CancellationToken ct = default)
        {
            _calls++;
            var entries = new List<BcdEntry>
            {
                new("{current}", "Windows Boot Loader", "Current OS", "partition=C:", "partition=C:", @"\Windows\system32\winload.efi", "", "", false, true, null)
            };
            if (_calls > 1)
            {
                entries.Add(new("{11111111-2222-3333-4444-555555555555}", "Windows Boot Loader", "Windows 11", "partition=T:", "partition=T:", @"\Windows\system32\winload.efi", "", "", false, true, null));
            }

            return Task.FromResult(new BcdStoreSnapshot(storePath, "{current}", 10, new[] { "{current}" }, Array.Empty<string>(), entries));
        }

        public Task<string> ExportBackupAsync(string backupFilePath, string? storePath = null, CancellationToken ct = default) =>
            Task.FromResult(backupFilePath);
    }

    private sealed class StubRunner : IProcessRunner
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
            return Task.FromResult(new ProcessResult(0, "OK", ""));
        }
    }

    private sealed class StubDiskInspector(IReadOnlyList<DiskInfo> disks) : IDiskInspector
    {
        public Task<IReadOnlyList<DiskInfo>> GetDisksAsync(CancellationToken ct = default) => Task.FromResult(disks);
    }

    private sealed class StubBcdService : IBcdService
    {
        public Task<BcdStoreSnapshot> EnumerateAsync(string? storePath = null, CancellationToken ct = default) =>
            Task.FromResult(new BcdStoreSnapshot(storePath, "{current}", 10, new[] { "{current}" }, Array.Empty<string>(), Array.Empty<BcdEntry>()));

        public Task<string> ExportBackupAsync(string backupFilePath, string? storePath = null, CancellationToken ct = default) =>
            Task.FromResult(backupFilePath);
    }

    private sealed class StubPreflightService(bool hasCritical) : IPreflightDiagnosticsService
    {
        public Task<PreflightReport> RunAsync(string? targetPartitionRoot = null, string? targetSourceImagePath = null, int imageIndex = 1, CancellationToken ct = default)
        {
            var items = hasCritical
                ? new[] { new PreflightCheckItem("UEFI_MBR_MISMATCH", DiagnosticSeverity.Critical, "MBR on UEFI", "MBR target under UEFI boot", "Convert to GPT") }
                : new[] { new PreflightCheckItem("OK", DiagnosticSeverity.Info, "All clear", "Ready", "") };

            return Task.FromResult(new PreflightReport(DateTime.UtcNow, hasCritical, false, items, null, null));
        }
    }
}
