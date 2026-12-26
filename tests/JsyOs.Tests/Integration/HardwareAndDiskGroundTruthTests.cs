using System.Text.Json;
using JsyOs.Core.Models;
using JsyOs.System.Services;
using Xunit;

namespace JsyOs.Tests.Integration;

public sealed class HardwareAndDiskGroundTruthTests
{
    [Fact]
    public async Task HardwareInspector_MatchesLiveWindowsPowerShellGroundTruth()
    {
        using var scope = new TempTestScope(nameof(HardwareInspector_MatchesLiveWindowsPowerShellGroundTruth));
        var inspector = new HardwareInspector(scope.Runner, scope.Log);

        SystemOverview overview = await inspector.InspectAsync();

        // Ground truth via PowerShell (works on both UEFI and Legacy BIOS Windows hosts)
        var ps = await scope.Runner.RunAsync(
            "powershell.exe",
            "-NoProfile -Command \"$sb = $null; try { $sb = Confirm-SecureBootUEFI } catch { $sb = $null }; $tpmReady = $false; try { $tpmReady = [bool](Get-Tpm).TpmReady } catch { $tpmReady = $false }; [pscustomobject]@{ Build=[Environment]::OSVersion.Version.Build.ToString(); SecureBoot=$sb; TpmReady=$tpmReady } | ConvertTo-Json -Compress\"");
        Assert.Equal(0, ps.ExitCode);

        using var doc = JsonDocument.Parse(ps.StandardOutput.Trim());
        string expectedBuild = doc.RootElement.GetProperty("Build").GetString()!;
        JsonElement sbProp = doc.RootElement.GetProperty("SecureBoot");
        bool? expectedSecureBoot = sbProp.ValueKind is JsonValueKind.True or JsonValueKind.False
            ? sbProp.GetBoolean()
            : null;
        bool expectedTpmReady = doc.RootElement.GetProperty("TpmReady").GetBoolean();

        Assert.False(string.IsNullOrWhiteSpace(overview.OsName));
        Assert.Equal(expectedBuild, overview.BuildNumber);
        Assert.NotEqual(FirmwareMode.Unknown, overview.FirmwareMode);
        if (overview.FirmwareMode == FirmwareMode.Uefi)
        {
            Assert.Equal(expectedSecureBoot, overview.SecureBootEnabled);
        }
        Assert.Equal(expectedTpmReady, overview.TpmReady);
        Assert.True(overview.TotalRamBytes > 0);
        Assert.True(overview.CpuCores >= 1);
        Assert.True(overview.CpuLogicalProcessors >= overview.CpuCores);
    }

    [Fact]
    public async Task DiskInspector_MatchesLivePowerShellDisksAndVolumes()
    {
        using var scope = new TempTestScope(nameof(DiskInspector_MatchesLivePowerShellDisksAndVolumes));
        var inspector = new DiskInspector(scope.Runner, scope.Log);

        IReadOnlyList<DiskInfo> disks = await inspector.GetDisksAsync();

        var ps = await scope.Runner.RunAsync(
            "powershell.exe",
            "-NoProfile -Command \"$d = @(Get-Disk | Sort-Object Number | Select-Object Number, IsSystem, IsBoot); $v = @(Get-Volume | Where-Object { $_.DriveLetter -and $_.Size -gt 0 } | Select-Object -ExpandProperty DriveLetter); [pscustomobject]@{ Disks=$d; DriveLetters=$v } | ConvertTo-Json -Compress\"");
        Assert.Equal(0, ps.ExitCode);

        using var doc = JsonDocument.Parse(ps.StandardOutput.Trim());
        var psDisks = doc.RootElement.GetProperty("Disks").EnumerateArray().ToList();
        var psLetters = doc.RootElement.GetProperty("DriveLetters").EnumerateArray()
            .Select(e => e.GetString()!.Trim().ToUpperInvariant() + ":")
            .OrderBy(s => s)
            .ToList();

        Assert.Equal(psDisks.Count, disks.Count);
        Assert.Contains(disks, d => (d.IsSystem || d.IsBoot) && d.SizeBytes > 0);

        foreach (var psDisk in psDisks)
        {
            int num = psDisk.GetProperty("Number").GetInt32();
            bool isSys = psDisk.GetProperty("IsSystem").GetBoolean();
            bool isBoot = psDisk.GetProperty("IsBoot").GetBoolean();

            var matched = Assert.Single(disks, d => d.DiskNumber == num);
            Assert.Equal(isSys, matched.IsSystem);
            Assert.Equal(isBoot, matched.IsBoot);
        }

        var actualLetters = disks
            .SelectMany(d => d.Volumes)
            .Select(v => v.DriveLetter.Trim().ToUpperInvariant())
            .Where(l => !string.IsNullOrEmpty(l))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderBy(s => s)
            .ToList();

        foreach (string letter in psLetters)
        {
            Assert.Contains(letter, actualLetters, StringComparer.OrdinalIgnoreCase);
        }

        foreach (DiskInfo zeroSizeDisk in disks.Where(d => d.SizeBytes == 0))
        {
            Assert.Equal(PartitionStyle.Raw, zeroSizeDisk.PartitionStyle);
            Assert.Empty(zeroSizeDisk.Volumes);
        }
    }
}
