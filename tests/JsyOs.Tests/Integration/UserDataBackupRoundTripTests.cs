using System.Text;
using System.Text.Json;
using JsyOs.Core.Models;
using JsyOs.System.Services;
using Xunit;

namespace JsyOs.Tests.Integration;

public sealed class UserDataBackupRoundTripTests
{
    [Fact]
    public async Task UserDataBackupAndRestore_VerifiesManifestSha256_RoundTrip_AndOverwriteToggle()
    {
        using var scope = new TempTestScope(nameof(UserDataBackupAndRestore_VerifiesManifestSha256_RoundTrip_AndOverwriteToggle));

        string srcDir = scope.SubPath("user_src");
        string nestedDir = Path.Combine(srcDir, "projects");
        Directory.CreateDirectory(nestedDir);

        string docPath = Path.Combine(srcDir, "notes.txt");
        string dataPath = Path.Combine(nestedDir, "sample.dat");
        await File.WriteAllTextAsync(docPath, "Original user notes 中文", new UTF8Encoding(false));
        await File.WriteAllBytesAsync(dataPath, Enumerable.Range(0, 2048).Select(i => (byte)(i * 13)).ToArray());

        string expectedDocSha = TempTestScope.ComputeSha256Hex(docPath);
        string expectedDataSha = TempTestScope.ComputeSha256Hex(dataPath);

        string backupRoot = scope.SubPath("user_backup");
        string restoreRoot = scope.SubPath("user_restored");

        var svc = new UserDataBackupService(scope.Log);
        var selection = new UserDataSelection(
            IncludeDocuments: false,
            IncludeDesktop: false,
            IncludePublicDesktop: false,
            IncludeFavorites: false,
            ExtraDirectories: new[] { srcDir },
            BackupRootDirectory: backupRoot,
            OverwriteExisting: true);

        OperationResult backupRes = await svc.BackupAsync(selection, dryRun: false);
        Assert.True(backupRes.Success, backupRes.ErrorDetail);

        string manifestPath = Path.Combine(backupRoot, "backup_manifest.json");
        Assert.True(File.Exists(manifestPath));

        using var manifestDoc = JsonDocument.Parse(await File.ReadAllTextAsync(manifestPath));
        var files = manifestDoc.RootElement.GetProperty("Files").EnumerateArray().ToList();
        Assert.Equal(2, files.Count);
        Assert.Contains(files, f => f.GetProperty("Sha256").GetString() == expectedDocSha);
        Assert.Contains(files, f => f.GetProperty("Sha256").GetString() == expectedDataSha);

        // 1. Restore to custom restore root
        OperationResult restoreRes = await svc.RestoreAsync(backupRoot, restoreRoot, overwriteExisting: true, dryRun: false);
        Assert.True(restoreRes.Success, restoreRes.ErrorDetail);

        string restoredDoc = Path.Combine(restoreRoot, "Extra_0_user_src", "notes.txt");
        string restoredData = Path.Combine(restoreRoot, "Extra_0_user_src", "projects", "sample.dat");
        Assert.True(File.Exists(restoredDoc));
        Assert.True(File.Exists(restoredData));
        Assert.Equal(expectedDocSha, TempTestScope.ComputeSha256Hex(restoredDoc));
        Assert.Equal(expectedDataSha, TempTestScope.ComputeSha256Hex(restoredData));

        // 2. Test overwriteExisting: false preserves modified target file
        await File.WriteAllTextAsync(restoredDoc, "Modified locally", new UTF8Encoding(false));
        OperationResult noOverwriteRes = await svc.RestoreAsync(backupRoot, restoreRoot, overwriteExisting: false, dryRun: false);
        Assert.True(noOverwriteRes.Success, noOverwriteRes.ErrorDetail);
        Assert.Equal("Modified locally", await File.ReadAllTextAsync(restoredDoc));

        // 3. Test overwriteExisting: true restores original file content
        OperationResult overwriteRes = await svc.RestoreAsync(backupRoot, restoreRoot, overwriteExisting: true, dryRun: false);
        Assert.True(overwriteRes.Success, overwriteRes.ErrorDetail);
        Assert.Equal(expectedDocSha, TempTestScope.ComputeSha256Hex(restoredDoc));
    }
}
