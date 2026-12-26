using JsyOs.Core.Models;
using JsyOs.System.Services;
using Xunit;

namespace JsyOs.Tests.Integration;

public sealed class BcdStagedProvisioningTests
{
    [Fact]
    public async Task BcdService_LiveEnumerate_MatchesLiveBcdeditOutput()
    {
        using var scope = new TempTestScope(nameof(BcdService_LiveEnumerate_MatchesLiveBcdeditOutput));
        var bcdService = new BcdService(scope.Runner, scope.Log);

        BcdStoreSnapshot snapshot = await bcdService.EnumerateAsync(null);
        var raw = await scope.Runner.RunAsync("bcdedit.exe", "/enum all", useOemCodePage: true);
        Assert.Equal(0, raw.ExitCode);

        Assert.Contains(snapshot.Entries, e => e.Identifier.Equals("{bootmgr}", StringComparison.OrdinalIgnoreCase));
        Assert.Contains(snapshot.Entries, e => e.Identifier.Equals("{current}", StringComparison.OrdinalIgnoreCase));
        Assert.Contains("{current}", raw.StandardOutput, StringComparison.OrdinalIgnoreCase);
        Assert.All(snapshot.Entries, e => Assert.Contains(e.Identifier, raw.StandardOutput, StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task WinPeService_StagedTestBcdStore_CreateVerifyAndRollback()
    {
        using var scope = new TempTestScope(nameof(WinPeService_StagedTestBcdStore_CreateVerifyAndRollback));
        string bcdDir = scope.SubPath("bcd");
        Directory.CreateDirectory(bcdDir);
        string storePath = Path.Combine(bcdDir, "TestBCD");

        // 1. Explicitly create isolated staged BCD store + {bootmgr}
        var createStore = await scope.Runner.RunAsync("bcdedit.exe", $"/createstore \"{storePath}\"", useOemCodePage: true);
        Assert.Equal(0, createStore.ExitCode);

        var createMgr = await scope.Runner.RunAsync("bcdedit.exe", $"/store \"{storePath}\" /create {{bootmgr}} /d \"Windows Boot Manager\"", useOemCodePage: true);
        Assert.Equal(0, createMgr.ExitCode);

        var bcdService = new BcdService(scope.Runner, scope.Log);
        var winPeService = new WinPeService(scope.Runner, bcdService, scope.Log);

        string peDir = scope.SubPath("pe");
        Directory.CreateDirectory(peDir);
        string wimPath = Path.Combine(peDir, "TESTPE64.WIM");
        string sdiPath = Path.Combine(peDir, "TESTPE.SDI");
        await File.WriteAllBytesAsync(wimPath, new byte[] { 0x4D, 0x53, 0x57, 0x49, 0x4D, 0, 0, 0 });
        await File.WriteAllBytesAsync(sdiPath, new byte[] { 0x24, 0x53, 0x44, 0x49, 0x30, 0x30, 0x30, 0x31 });

        string loaderGuid = $"{{{Guid.NewGuid()}}}".ToLowerInvariant();
        string sdiGuid = $"{{{Guid.NewGuid()}}}".ToLowerInvariant();

        var req = new WinPeProvisionRequest(
            WimPath: wimPath,
            SdiPath: sdiPath,
            MenuLabel: "Test JSYOS PE",
            TimeoutSeconds: 15,
            BootMode: BcdBootMode.AddLast,
            LoaderGuid: loaderGuid,
            SdiGuid: sdiGuid,
            StorePath: storePath);

        // 2. Provision real WinPE entry into isolated TestBCD
        OperationResult provisionResult = await winPeService.ProvisionAsync(req, dryRun: false);
        Assert.True(provisionResult.Success, provisionResult.ErrorDetail);

        // 3. Verify via raw bcdedit /store "<tmp>\TestBCD" /enum all
        var rawEnum = await scope.Runner.RunAsync("bcdedit.exe", $"/store \"{storePath}\" /enum all", useOemCodePage: true);
        Assert.Equal(0, rawEnum.ExitCode);
        Assert.Contains("Test JSYOS PE", rawEnum.StandardOutput);
        Assert.Contains("TESTPE64.WIM", rawEnum.StandardOutput, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("TESTPE.SDI", rawEnum.StandardOutput, StringComparison.OrdinalIgnoreCase);

        // 4. Verify via BcdService.EnumerateAsync(storePath)
        BcdStoreSnapshot afterProvision = await bcdService.EnumerateAsync(storePath);
        Assert.Equal(15, afterProvision.BootManagerTimeout);
        Assert.Contains(afterProvision.DisplayOrder, id => id.Equals(loaderGuid, StringComparison.OrdinalIgnoreCase));

        BcdEntry loaderEntry = Assert.Single(afterProvision.Entries, e => e.Identifier.Equals(loaderGuid, StringComparison.OrdinalIgnoreCase));
        Assert.Equal("Test JSYOS PE", loaderEntry.Description);
        Assert.True(loaderEntry.IsWinPe);
        Assert.True(loaderEntry.AssetExistsOnDisk);
        Assert.Contains(afterProvision.Entries, e => e.Identifier.Equals(sdiGuid, StringComparison.OrdinalIgnoreCase));

        // 5. Rollback via WinPeService.RemoveAsync and verify clean removal
        OperationResult removeResult = await winPeService.RemoveAsync(loaderGuid, sdiGuid, storePath, dryRun: false);
        Assert.True(removeResult.Success, removeResult.ErrorDetail);

        BcdStoreSnapshot afterRemove = await bcdService.EnumerateAsync(storePath);
        Assert.DoesNotContain(afterRemove.Entries, e => e.Identifier.Equals(loaderGuid, StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(afterRemove.Entries, e => e.Identifier.Equals(sdiGuid, StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(afterRemove.DisplayOrder, id => id.Equals(loaderGuid, StringComparison.OrdinalIgnoreCase));
    }
}
