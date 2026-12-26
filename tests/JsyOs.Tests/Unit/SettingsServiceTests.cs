using JsyOs.Core.Models;
using JsyOs.Core.Services;
using JsyOs.System.Services;
using Xunit;

namespace JsyOs.Tests.Unit;

[Collection("SequentialHostState")]
public sealed class SettingsServiceTests
{
    [Fact]
    public async Task LiveSettingsFile_RoundTrip_PreservesCustomFields_AndRestoresOriginal()
    {
        string livePath = AppPaths.SettingsFilePath;
        bool existed = File.Exists(livePath);
        byte[]? originalBytes = existed ? await File.ReadAllBytesAsync(livePath) : null;

        try
        {
            var svc = new SettingsService();
            var baseline = await svc.LoadAsync();
            Assert.NotNull(baseline);

            var updated = new AppSettings
            {
                WorkingDirectory = baseline.WorkingDirectory,
                DownloadDirectory = baseline.DownloadDirectory,
                SystemBackupDirectory = baseline.SystemBackupDirectory,
                UserBackupDirectory = baseline.UserBackupDirectory,
                CustomPeWimPath = @"C:\WEPE\WEPE64.WIM",
                CustomBootSdiPath = @"C:\WEPE\WEPE.SDI",
                BcdMenuLabel = "Custom JSYOS Test Label",
                BcdTimeoutSeconds = 22,
                BcdBootMode = BcdBootMode.AddFirst,
                DownloadThreads = 12,
                SpeedWatchdogMinKbps = 1024,
                WatchdogTimeoutSeconds = 15,
                BackupCompression = BackupCompression.Max,
                OverwriteExistingOnBackupRestore = false,
                ExtraUserBackupPaths = new List<string> { @"G:\JSYOS_New\_test_tmp\custom" },
                UiTheme = UiTheme.Light,
                UseMicaBackdrop = false,
                DryRunMode = true
            };

            await svc.SaveAsync(updated);

            var reloadedSvc = new SettingsService();
            var reloaded = await reloadedSvc.LoadAsync();

            Assert.Equal("Custom JSYOS Test Label", reloaded.BcdMenuLabel);
            Assert.Equal(22, reloaded.BcdTimeoutSeconds);
            Assert.Equal(BcdBootMode.AddFirst, reloaded.BcdBootMode);
            Assert.Equal(12, reloaded.DownloadThreads);
            Assert.Equal(UiTheme.Light, reloaded.UiTheme);
            Assert.True(reloaded.DryRunMode);
            Assert.False(reloaded.UseMicaBackdrop);
            Assert.Equal(BackupCompression.Max, reloaded.BackupCompression);
            Assert.False(reloaded.OverwriteExistingOnBackupRestore);
            Assert.Single(reloaded.ExtraUserBackupPaths);
        }
        finally
        {
            if (existed && originalBytes is not null)
            {
                await File.WriteAllBytesAsync(livePath, originalBytes);
            }
            else if (!existed && File.Exists(livePath))
            {
                File.Delete(livePath);
            }
        }
    }

    [Fact]
    public async Task SettingsValues_AlterExecutionBehavior_AndResetToDefaultsWorks()
    {
        using var scope = new TempTestScope(nameof(SettingsValues_AlterExecutionBehavior_AndResetToDefaultsWorks));
        string settingsPath = scope.SubPath("settings.json");

        var svc = new SettingsService(settingsPath, scope.Log);
        var initial = await svc.LoadAsync();
        Assert.Equal("JSYOS WinPE 维护系统", initial.BcdMenuLabel);
        Assert.Equal(10, initial.BcdTimeoutSeconds);
        Assert.Equal(8, initial.DownloadThreads);
        Assert.Equal(UiTheme.Dark, initial.UiTheme);
        Assert.False(initial.DryRunMode);

        initial.BcdMenuLabel = "Custom PE Override";
        initial.BcdTimeoutSeconds = 18;
        initial.DryRunMode = true;
        await svc.SaveAsync(initial);

        var loaded = await svc.LoadAsync();
        var winPe = new WinPeService(scope.Runner, new BcdService(scope.Runner, scope.Log), scope.Log);
        var req = new WinPeProvisionRequest(
            WimPath: @"C:\WEPE\WEPE64.WIM",
            SdiPath: @"C:\WEPE\WEPE.SDI",
            MenuLabel: loaded.BcdMenuLabel,
            TimeoutSeconds: loaded.BcdTimeoutSeconds,
            BootMode: loaded.BcdBootMode,
            LoaderGuid: $"{{{Guid.NewGuid()}}}",
            SdiGuid: $"{{{Guid.NewGuid()}}}",
            StorePath: scope.SubPath("bcd", "UnusedDryRunBCD"));

        var res = await winPe.ProvisionAsync(req, dryRun: loaded.DryRunMode);
        Assert.True(res.Success);
        Assert.Contains(res.ExecutedCommands, c => c.Contains("Custom PE Override", StringComparison.Ordinal));
        Assert.Contains(res.ExecutedCommands, c => c.Contains("/timeout 18", StringComparison.Ordinal));
        Assert.False(File.Exists(req.StorePath));

        svc.ResetToDefaults();
        Assert.Equal("JSYOS WinPE 维护系统", svc.Current.BcdMenuLabel);
        Assert.Equal(10, svc.Current.BcdTimeoutSeconds);
        Assert.False(svc.Current.DryRunMode);
    }
}
