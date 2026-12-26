using System.Text;
using JsyOs.Core.Models;
using JsyOs.System.Services;
using Xunit;

namespace JsyOs.Tests.Integration;

public sealed class SystemBackupRoundTripTests
{
    [Fact]
    public async Task SystemBackupAndRestore_RealDismWimRoundTrip_PreservesFilesByteForByte()
    {
        using var scope = new TempTestScope(nameof(SystemBackupAndRestore_RealDismWimRoundTrip_PreservesFilesByteForByte));

        string srcDir = scope.SubPath("sys_src");
        string subDir = Path.Combine(srcDir, "nested", "configs");
        Directory.CreateDirectory(subDir);

        string file1 = Path.Combine(srcDir, "readme.txt");
        string file2 = Path.Combine(subDir, "app.bin");
        await File.WriteAllTextAsync(file1, "JSYOS System Backup Test UTF-8 中文内容", new UTF8Encoding(false));
        byte[] binData = Enumerable.Range(0, 4096).Select(i => (byte)(i % 251)).ToArray();
        await File.WriteAllBytesAsync(file2, binData);

        string wimPath = scope.SubPath("sys_wim", "backup_test.wim");
        string restoreDir = scope.SubPath("sys_restored");
        string workDir = scope.SubPath("work");

        var winPe = new WinPeService(scope.Runner, new BcdService(scope.Runner, scope.Log), scope.Log);
        var backupSvc = new SystemBackupService(scope.Runner, winPe, scope.Log);
        var deploySvc = new ImageDeployService(scope.Runner, winPe, scope.Log);

        var backupReq = new SystemBackupRequest(
            SourcePathOrVolume: srcDir,
            DestinationWimPath: wimPath,
            ImageName: "JSYOS_UnitTest_Backup",
            Compression: BackupCompression.Fast,
            UseWinPeOfflineHandoff: false,
            WorkingDirectory: workDir);

        OperationResult backupRes = await backupSvc.BackupAsync(backupReq, dryRun: false);
        Assert.True(backupRes.Success, backupRes.ErrorDetail);
        Assert.True(File.Exists(wimPath));

        WimImageMetadata meta = await deploySvc.InspectImageAsync(wimPath);
        Assert.True(meta.IsValid, meta.ValidationMessage);
        Assert.Single(meta.Images);
        Assert.Equal("JSYOS_UnitTest_Backup", meta.Images[0].Name);

        var restoreReq = new SystemRestoreRequest(
            SourceImagePath: wimPath,
            ImageIndex: 1,
            TargetPathOrVolume: restoreDir,
            UseWinPeOfflineHandoff: false,
            WorkingDirectory: workDir);

        OperationResult restoreRes = await backupSvc.RestoreAsync(restoreReq, dryRun: false);
        Assert.True(restoreRes.Success, restoreRes.ErrorDetail);

        string restoredFile1 = Path.Combine(restoreDir, "readme.txt");
        string restoredFile2 = Path.Combine(restoreDir, "nested", "configs", "app.bin");
        Assert.True(File.Exists(restoredFile1));
        Assert.True(File.Exists(restoredFile2));

        Assert.Equal(TempTestScope.ComputeSha256Hex(file1), TempTestScope.ComputeSha256Hex(restoredFile1));
        Assert.Equal(TempTestScope.ComputeSha256Hex(file2), TempTestScope.ComputeSha256Hex(restoredFile2));
    }
}
