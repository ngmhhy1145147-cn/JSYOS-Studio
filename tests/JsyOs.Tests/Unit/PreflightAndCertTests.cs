using System.Formats.Asn1;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using JsyOs.Core.Abstractions;
using JsyOs.Core.Models;
using JsyOs.System.Services;
using Xunit;

namespace JsyOs.Tests.Unit;

public sealed class PreflightAndCertTests
{
    [Fact]
    public void PeCertificateInspector_ParsesRealWindowsEfiSignatures_AndHandlesUnsignedOrMissing()
    {
        var inspector = new PeCertificateInspector();

        string winDir = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
        string bootmgfw = Path.Combine(winDir, "Boot", "EFI", "bootmgfw.efi");
        string winload = Path.Combine(winDir, "System32", "winload.efi");

        if (File.Exists(bootmgfw))
        {
            PeSignatureInfo bootSig = inspector.InspectPeSignature(bootmgfw);
            Assert.True(bootSig.FileExists);
            Assert.True(bootSig.IsSigned, bootSig.Summary);
            Assert.False(string.IsNullOrWhiteSpace(bootSig.Subject));
            Assert.False(string.IsNullOrWhiteSpace(bootSig.Issuer));
            Assert.NotEqual(EfisSigningGeneration.Unknown, bootSig.Generation);
        }

        if (File.Exists(winload))
        {
            PeSignatureInfo winloadSig = inspector.InspectPeSignature(winload);
            Assert.True(winloadSig.FileExists);
            Assert.True(winloadSig.IsSigned, winloadSig.Summary);
            Assert.False(string.IsNullOrWhiteSpace(winloadSig.Subject));
            Assert.NotEqual(EfisSigningGeneration.Unknown, winloadSig.Generation);
        }

        PeSignatureInfo missing = inspector.InspectPeSignature(@"G:\JSYOS_New\_does_not_exist_\fake.efi");
        Assert.False(missing.FileExists);
        Assert.False(missing.IsSigned);
    }

    [Fact]
    public void PeCertificateInspector_ParsesSyntheticSignedPe32Plus_DistinguishingPca2011AndPca2026()
    {
        using var scope = new TempTestScope(nameof(PeCertificateInspector_ParsesSyntheticSignedPe32Plus_DistinguishingPca2011AndPca2026));
        string pe2011 = scope.SubPath("boot_2011.efi");
        string pe2026 = scope.SubPath("winload_2026.efi");

        WriteSyntheticSignedPe(pe2011, "CN=Microsoft Windows Production PCA 2011, O=Microsoft Corporation");
        WriteSyntheticSignedPe(pe2026, "CN=Microsoft Windows Production PCA 2026, O=Microsoft Corporation");

        var inspector = new PeCertificateInspector();
        PeSignatureInfo sig2011 = inspector.InspectPeSignature(pe2011);
        PeSignatureInfo sig2026 = inspector.InspectPeSignature(pe2026);

        Assert.True(sig2011.IsSigned, sig2011.Summary);
        Assert.Equal(EfisSigningGeneration.Pca2011, sig2011.Generation);
        Assert.Contains("PCA 2011", sig2011.Subject ?? string.Empty);

        Assert.True(sig2026.IsSigned, sig2026.Summary);
        Assert.Equal(EfisSigningGeneration.Pca2026OrNewer, sig2026.Generation);
        Assert.Contains("PCA 2026", sig2026.Subject ?? string.Empty);
    }

    [Fact]
    public async Task PreflightDiagnosticsService_DetectsUefiMbrCrossEspMultiSataAndCertMismatch()
    {
        using var scope = new TempTestScope(nameof(PreflightDiagnosticsService_DetectsUefiMbrCrossEspMultiSataAndCertMismatch));

        string syntheticWinload2026 = scope.SubPath("winload_2026.efi");
        WriteSyntheticSignedPe(syntheticWinload2026, "CN=Microsoft Windows Production PCA 2026, O=Microsoft Corporation");

        var overview = new SystemOverview(
            OsName: "Windows 11",
            OsVersion: "10.0.26300",
            BuildNumber: "26300",
            Architecture: "X64",
            SystemDrive: "C:",
            FirmwareMode: FirmwareMode.Uefi,
            SecureBootEnabled: true,
            TpmPresent: true,
            TpmReady: true,
            TpmVersion: "2.0",
            EfiCa2011InDb: true,
            EfiCa2023InDb: false,
            EfiCa2011RevokedInDbx: false,
            CpuName: "CPU",
            CpuCores: 8,
            CpuLogicalProcessors: 16,
            TotalRamBytes: 32L << 30,
            MotherboardModel: "Board",
            GpuNames: Array.Empty<string>(),
            ActiveNicDescription: "NIC",
            NetworkConnected: true,
            Warnings: Array.Empty<string>());

        var disks = new[]
        {
            new DiskInfo(
                DiskNumber: 0,
                FriendlyName: "SATA Disk 0 (Host ESP)",
                BusType: 11,
                BusTypeName: "SATA",
                PartitionStyle: PartitionStyle.Gpt,
                SizeBytes: 500L << 30,
                IsBoot: true,
                IsSystem: true,
                IsRemovable: false,
                MediaType: "Fixed",
                Partitions: new[]
                {
                    new PartitionInfo(0, 1, "", "ESP", "{c12a7328-f81f-11d2-ba4b-00a0c93ec93b}", 260L << 20, 1024 * 1024, false, true, false),
                    new PartitionInfo(0, 2, "C:", "Basic", "{ebd0a0a2-b9e5-4433-87c0-68b6b72699c7}", 400L << 30, 300L << 20, true, false, false)
                },
                Volumes: new[]
                {
                    new VolumeInfo("C:", "OS", "NTFS", "Fixed", 100L << 30, 400L << 30, "Off")
                }),
            new DiskInfo(
                DiskNumber: 1,
                FriendlyName: "SATA Disk 1 (MBR Target)",
                BusType: 11,
                BusTypeName: "SATA",
                PartitionStyle: PartitionStyle.Mbr,
                SizeBytes: 500L << 30,
                IsBoot: false,
                IsSystem: false,
                IsRemovable: false,
                MediaType: "Fixed",
                Partitions: new[]
                {
                    new PartitionInfo(1, 1, "D:", "IFS/NTFS", "", 500L << 30, 1024 * 1024, false, false, true)
                },
                Volumes: new[]
                {
                    new VolumeInfo("D:", "Target", "NTFS", "Fixed", 400L << 30, 500L << 30, "Off")
                })
        };

        var fakeCertInspector = new StubCertInspector(
            bootmgfw: new PeSignatureInfo(@"\\?\Volume{esp}\EFI\Microsoft\Boot\bootmgfw.efi", true, true, "CN=Microsoft Windows", "CN=Microsoft Windows Production PCA 2011", "AA11", new[] { "CN=Microsoft Windows Production PCA 2011" }, EfisSigningGeneration.Pca2011, "PCA 2011"),
            realInspector: new PeCertificateInspector());

        var svc = new PreflightDiagnosticsService(
            new FakeHardwareInspector(overview),
            new FakeDiskInspector(disks),
            scope.Log,
            certInspector: fakeCertInspector);

        PreflightReport report = await svc.RunAsync(targetPartitionRoot: "D:\\", targetSourceImagePath: syntheticWinload2026);

        Assert.True(report.HasCriticalIssues);
        Assert.True(report.HasWarnings);
        Assert.Contains(report.Items, i => i.Code == "UEFI_MBR_MISMATCH" && i.Severity == DiagnosticSeverity.Critical);
        Assert.Contains(report.Items, i => i.Code == "CROSS_DISK_ESP" && i.Severity == DiagnosticSeverity.Warning);
        Assert.Contains(report.Items, i => i.Code == "MULTI_SATA_FAST_BOOT_RISK" && i.Severity == DiagnosticSeverity.Warning && i.Recommendation.Contains("All SATA Devices", StringComparison.OrdinalIgnoreCase));
        Assert.Contains(report.Items, i => i.Code == "EFI_CERT_MISMATCH" && i.Detail.Contains("Pca2011", StringComparison.OrdinalIgnoreCase) && i.Detail.Contains("Pca2026OrNewer", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task PreflightDiagnosticsService_DegradesGracefullyWithoutWimlibForOfflineWim()
    {
        using var scope = new TempTestScope(nameof(PreflightDiagnosticsService_DegradesGracefullyWithoutWimlibForOfflineWim));
        string dummyWim = scope.SubPath("install.wim");
        await File.WriteAllBytesAsync(dummyWim, new byte[] { 1, 2, 3, 4 });

        var overview = new SystemOverview(
            "Windows 11", "10.0.26300", "26300", "X64", "C:",
            FirmwareMode.Uefi, true, true, true, "2.0",
            true, true, false,
            "CPU", 8, 16, 32L << 30,
            "Board", Array.Empty<string>(), "NIC", true, Array.Empty<string>());

        var disks = new[]
        {
            new DiskInfo(
                0, "NVMe 0", 17, "NVMe", PartitionStyle.Gpt, 1000L << 30, true, true, false, "Fixed",
                new[]
                {
                    new PartitionInfo(0, 1, "", "ESP", "{c12a7328-f81f-11d2-ba4b-00a0c93ec93b}", 260L << 20, 1024 * 1024, false, true, false),
                    new PartitionInfo(0, 2, "C:", "Basic", "{ebd0a0a2-b9e5-4433-87c0-68b6b72699c7}", 500L << 30, 300L << 20, true, false, false)
                },
                new[]
                {
                    new VolumeInfo("C:", "OS", "NTFS", "Fixed", 200L << 30, 500L << 30, "Off")
                })
        };

        var svc = new PreflightDiagnosticsService(
            new FakeHardwareInspector(overview),
            new FakeDiskInspector(disks),
            scope.Log,
            wimEngine: new UnavailableWimEngine());

        PreflightReport report = await svc.RunAsync(targetPartitionRoot: "C:\\", targetSourceImagePath: dummyWim);
        Assert.False(report.HasCriticalIssues);
        Assert.Contains(report.Items, i => i.Code == "EFI_CERT_WIMLIB_OPTIONAL" && i.Severity == DiagnosticSeverity.Info);
    }

    [Fact]
    public async Task PreflightDiagnosticsService_IsoOrMissingSourceImage_DoesNotFallBackToHostWinload()
    {
        using var scope = new TempTestScope(nameof(PreflightDiagnosticsService_IsoOrMissingSourceImage_DoesNotFallBackToHostWinload));
        string dummyIso = scope.SubPath("win11.iso");
        await File.WriteAllBytesAsync(dummyIso, new byte[] { 1, 2, 3, 4 });
        string missingImage = scope.SubPath("missing_install.wim");

        var overview = new SystemOverview(
            "Windows 11", "10.0.26300", "26300", "X64", "C:",
            FirmwareMode.Uefi, true, true, true, "2.0",
            true, true, false,
            "CPU", 8, 16, 32L << 30,
            "Board", Array.Empty<string>(), "NIC", true, Array.Empty<string>());

        var disks = new[]
        {
            new DiskInfo(
                0, "NVMe 0", 17, "NVMe", PartitionStyle.Gpt, 1000L << 30, true, true, false, "Fixed",
                new[]
                {
                    new PartitionInfo(0, 1, "", "ESP", "{c12a7328-f81f-11d2-ba4b-00a0c93ec93b}", 260L << 20, 1024 * 1024, false, true, false),
                    new PartitionInfo(0, 2, "C:", "Basic", "{ebd0a0a2-b9e5-4433-87c0-68b6b72699c7}", 500L << 30, 300L << 20, true, false, false)
                },
                new[]
                {
                    new VolumeInfo("C:", "OS", "NTFS", "Fixed", 200L << 30, 500L << 30, "Off")
                })
        };

        var fakeCertInspector = new StubCertInspector(
            bootmgfw: new PeSignatureInfo(@"\\?\Volume{esp}\EFI\Microsoft\Boot\bootmgfw.efi", true, true, "CN=Microsoft Windows", "CN=Microsoft Windows Production PCA 2011", "AA11", new[] { "CN=Microsoft Windows Production PCA 2011" }, EfisSigningGeneration.Pca2011, "PCA 2011"),
            realInspector: new PeCertificateInspector());

        var svc = new PreflightDiagnosticsService(
            new FakeHardwareInspector(overview),
            new FakeDiskInspector(disks),
            scope.Log,
            certInspector: fakeCertInspector);

        PreflightReport isoReport = await svc.RunAsync(targetPartitionRoot: "C:\\", targetSourceImagePath: dummyIso);
        Assert.Null(isoReport.TargetWinloadSignature);
        Assert.Contains(isoReport.Items, i => i.Code == "EFI_CERT_ISO_SKIPPED" && i.Severity == DiagnosticSeverity.Info);
        Assert.DoesNotContain(isoReport.Items, i => i.Code == "EFI_CERT_MISMATCH");

        PreflightReport missingReport = await svc.RunAsync(targetPartitionRoot: "C:\\", targetSourceImagePath: missingImage);
        Assert.Null(missingReport.TargetWinloadSignature);
        Assert.Contains(missingReport.Items, i => i.Code == "TARGET_IMAGE_NOT_FOUND" && i.Severity == DiagnosticSeverity.Warning);
        Assert.True(missingReport.HasWarnings);
        Assert.False(missingReport.HasCriticalIssues);
        Assert.DoesNotContain(missingReport.Items, i => i.Code == "EFI_CERT_MISMATCH");
    }

    [Fact]
    public async Task PreflightDiagnosticsService_DualSigned2026And2023Winload_IsCompatibleWithUefiCa2023Host()
    {
        using var scope = new TempTestScope(nameof(PreflightDiagnosticsService_DualSigned2026And2023Winload_IsCompatibleWithUefiCa2023Host));
        string dummyWinloadEfi = scope.SubPath("target_winload.efi");
        await File.WriteAllBytesAsync(dummyWinloadEfi, new byte[] { 1, 2, 3, 4 });

        var overview = new SystemOverview(
            "Windows 11", "10.0.26300", "26300", "X64", "C:",
            FirmwareMode.Uefi, true, true, true, "2.0",
            true, true, false,
            "CPU", 8, 16, 32L << 30,
            "Board", Array.Empty<string>(), "NIC", true, Array.Empty<string>());

        var disks = new[]
        {
            new DiskInfo(
                0, "NVMe 0", 17, "NVMe", PartitionStyle.Gpt, 1000L << 30, true, true, false, "Fixed",
                new[]
                {
                    new PartitionInfo(0, 1, "", "ESP", "{c12a7328-f81f-11d2-ba4b-00a0c93ec93b}", 260L << 20, 1024 * 1024, false, true, false),
                    new PartitionInfo(0, 2, "C:", "Basic", "{ebd0a0a2-b9e5-4433-87c0-68b6b72699c7}", 500L << 30, 300L << 20, true, false, false)
                },
                new[]
                {
                    new VolumeInfo("C:", "OS", "NTFS", "Fixed", 200L << 30, 500L << 30, "Off")
                })
        };

        var hostBoot2023 = new PeSignatureInfo(
            @"\\?\Volume{esp}\EFI\Microsoft\Boot\bootmgfw.efi",
            true,
            true,
            "CN=Microsoft Windows",
            "CN=Windows UEFI CA 2023",
            "2023AA",
            new[] { "CN=Windows UEFI CA 2023" },
            EfisSigningGeneration.UefiCa2023,
            "CA 2023");

        var dualSignedWinload = new PeSignatureInfo(
            dummyWinloadEfi,
            true,
            true,
            "CN=Microsoft Windows",
            "CN=Microsoft Windows Production PCA 2026",
            "2026AA",
            new[] { "CN=Microsoft Windows Production PCA 2026", "CN=Windows UEFI CA 2023" },
            EfisSigningGeneration.Pca2026OrNewer,
            "Dual-signed 2026 + 2023");

        var dualSvc = new PreflightDiagnosticsService(
            new FakeHardwareInspector(overview),
            new FakeDiskInspector(disks),
            scope.Log,
            certInspector: new StubCertInspector(hostBoot2023, new PeCertificateInspector(), dualSignedWinload));

        PreflightReport dualReport = await dualSvc.RunAsync(targetPartitionRoot: "C:\\", targetSourceImagePath: dummyWinloadEfi);
        Assert.False(dualReport.HasCriticalIssues);
        Assert.False(dualReport.HasWarnings);
        Assert.Contains(dualReport.Items, i => i.Code == "EFI_CERT_DUAL_SIGNED_COMPATIBLE" && i.Severity == DiagnosticSeverity.Info);
        Assert.DoesNotContain(dualReport.Items, i => i.Code == "EFI_CERT_MISMATCH");

        var pure2026Winload = new PeSignatureInfo(
            dummyWinloadEfi,
            true,
            true,
            "CN=Microsoft Windows",
            "CN=Microsoft Windows Production PCA 2026",
            "2026BB",
            new[] { "CN=Microsoft Windows Production PCA 2026" },
            EfisSigningGeneration.Pca2026OrNewer,
            "2026 only");

        var mismatchSvc = new PreflightDiagnosticsService(
            new FakeHardwareInspector(overview),
            new FakeDiskInspector(disks),
            scope.Log,
            certInspector: new StubCertInspector(hostBoot2023, new PeCertificateInspector(), pure2026Winload));

        PreflightReport mismatchReport = await mismatchSvc.RunAsync(targetPartitionRoot: "C:\\", targetSourceImagePath: dummyWinloadEfi);
        Assert.True(mismatchReport.HasWarnings);
        Assert.Contains(mismatchReport.Items, i => i.Code == "EFI_CERT_MISMATCH" && i.Severity == DiagnosticSeverity.Warning);
        Assert.DoesNotContain(mismatchReport.Items, i => i.Code == "EFI_CERT_DUAL_SIGNED_COMPATIBLE");
    }

    private static void WriteSyntheticSignedPe(string outputPath, string subjectDn)
    {
        using var rsa = RSA.Create(2048);
        var req = new CertificateRequest(subjectDn, rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        using X509Certificate2 cert = req.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddYears(5));

        byte[] pkcs7 = BuildMinimalPkcs7SignedData(cert);
        int certTableSize = 8 + pkcs7.Length;

        const int peOffset = 0x80;
        const int secFileOffset = 0x200;
        byte[] pe = new byte[secFileOffset + certTableSize];

        // DOS header
        pe[0] = (byte)'M';
        pe[1] = (byte)'Z';
        BitConverter.GetBytes(peOffset).CopyTo(pe, 0x3C);

        // PE\0\0 + COFF
        pe[peOffset] = (byte)'P';
        pe[peOffset + 1] = (byte)'E';
        BitConverter.GetBytes((ushort)0x8664).CopyTo(pe, peOffset + 4); // Machine = AMD64
        BitConverter.GetBytes((ushort)240).CopyTo(pe, peOffset + 20);  // SizeOfOptionalHeader

        // Optional header (PE32+)
        int optStart = peOffset + 24;
        BitConverter.GetBytes((ushort)0x020B).CopyTo(pe, optStart);
        BitConverter.GetBytes((uint)16).CopyTo(pe, optStart + 108); // NumberOfRvaAndSizes

        // DataDirectory[4] (IMAGE_DIRECTORY_ENTRY_SECURITY)
        int secDirEntry = optStart + 112 + (4 * 8);
        BitConverter.GetBytes((uint)secFileOffset).CopyTo(pe, secDirEntry);
        BitConverter.GetBytes((uint)certTableSize).CopyTo(pe, secDirEntry + 4);

        // WIN_CERTIFICATE
        BitConverter.GetBytes((uint)certTableSize).CopyTo(pe, secFileOffset);
        BitConverter.GetBytes((ushort)0x0200).CopyTo(pe, secFileOffset + 4);
        BitConverter.GetBytes((ushort)0x0002).CopyTo(pe, secFileOffset + 6);
        Buffer.BlockCopy(pkcs7, 0, pe, secFileOffset + 8, pkcs7.Length);

        File.WriteAllBytes(outputPath, pe);
    }

    private static byte[] BuildMinimalPkcs7SignedData(X509Certificate2 cert)
    {
        var writer = new AsnWriter(AsnEncodingRules.DER);
        using (writer.PushSequence()) // ContentInfo
        {
            writer.WriteObjectIdentifier("1.2.840.113549.1.7.2");
            using (writer.PushSequence(new Asn1Tag(TagClass.ContextSpecific, 0, true)))
            using (writer.PushSequence()) // SignedData
            {
                writer.WriteInteger(1);
                using (writer.PushSetOf())
                using (writer.PushSequence())
                {
                    writer.WriteObjectIdentifier("2.16.840.1.101.3.4.2.1");
                }
                using (writer.PushSequence())
                {
                    writer.WriteObjectIdentifier("1.2.840.113549.1.7.1");
                }
                using (writer.PushSetOf(new Asn1Tag(TagClass.ContextSpecific, 0, true)))
                {
                    writer.WriteEncodedValue(cert.RawData);
                }
                using (writer.PushSetOf()) // signerInfos
                using (writer.PushSequence())
                {
                    writer.WriteInteger(1);
                    using (writer.PushSequence())
                    {
                        writer.WriteEncodedValue(cert.IssuerName.RawData);
                        byte[] bigEndianSerial = cert.GetSerialNumber().Reverse().ToArray();
                        writer.WriteInteger(bigEndianSerial);
                    }
                    using (writer.PushSequence())
                    {
                        writer.WriteObjectIdentifier("2.16.840.1.101.3.4.2.1");
                    }
                    using (writer.PushSequence())
                    {
                        writer.WriteObjectIdentifier("1.2.840.113549.1.1.1");
                    }
                    writer.WriteOctetString(new byte[32]);
                }
            }
        }

        return writer.Encode();
    }

    private sealed class StubCertInspector(
        PeSignatureInfo bootmgfw,
        PeCertificateInspector realInspector,
        PeSignatureInfo? targetWinload = null) : PeCertificateInspector
    {
        public override PeSignatureInfo InspectPeSignature(string filePath)
        {
            if (filePath.EndsWith("bootmgfw.efi", StringComparison.OrdinalIgnoreCase))
            {
                return bootmgfw;
            }

            if (targetWinload is not null && filePath.EndsWith("winload.efi", StringComparison.OrdinalIgnoreCase))
            {
                return targetWinload;
            }

            return realInspector.InspectPeSignature(filePath);
        }
    }

    private sealed class FakeHardwareInspector(SystemOverview overview) : IHardwareInspector
    {
        public Task<SystemOverview> InspectAsync(CancellationToken ct = default) => Task.FromResult(overview);
    }

    private sealed class FakeDiskInspector(IReadOnlyList<DiskInfo> disks) : IDiskInspector
    {
        public Task<IReadOnlyList<DiskInfo>> GetDisksAsync(CancellationToken ct = default) => Task.FromResult(disks);
    }

    private sealed class UnavailableWimEngine : IWimImagingEngine
    {
        public Task<bool> IsWimlibAvailableAsync(CancellationToken ct = default) => Task.FromResult(false);
        public Task<OperationResult> ApplyImageAsync(string imagePath, int index, string applyDirectory, bool dryRun, IProgress<OperationProgress>? progress = null, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<OperationResult> CaptureImageAsync(string sourceDirectory, string destWimPath, string imageName, BackupCompression compression, bool dryRun, IProgress<OperationProgress>? progress = null, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<OperationResult> ExtractFileAsync(string imagePath, int index, string imageRelativeFile, string destDirectory, CancellationToken ct = default) => throw new NotSupportedException();
    }
}
