using JsyOs.Core.Models;
using Xunit;

namespace JsyOs.Tests.Unit;

[Collection("SequentialHostState")]
public sealed class AppPathsTests
{
    [Fact]
    public void RootDir_ResolvesToSolutionRoot_EvenWhenCurrentDirectoryIsSystem32()
    {
        string originalCwd = Environment.CurrentDirectory;
        try
        {
            Environment.CurrentDirectory = Environment.SystemDirectory;

            string expectedRoot = Path.GetFullPath(FindSolutionRoot(AppContext.BaseDirectory));
            Assert.Equal(expectedRoot, Path.GetFullPath(AppPaths.RootDir), ignoreCase: true);
            Assert.StartsWith(expectedRoot, Path.GetFullPath(AppPaths.ConfigDir), StringComparison.OrdinalIgnoreCase);
            Assert.StartsWith(expectedRoot, Path.GetFullPath(AppPaths.LogsDir), StringComparison.OrdinalIgnoreCase);
            Assert.StartsWith(expectedRoot, Path.GetFullPath(AppPaths.DefaultWorkspaceDir), StringComparison.OrdinalIgnoreCase);
            Assert.Equal(Path.Combine(expectedRoot, "config", "settings.json"), Path.GetFullPath(AppPaths.SettingsFilePath), ignoreCase: true);
            Assert.Equal(Path.Combine(expectedRoot, "config", "catalog.json"), Path.GetFullPath(AppPaths.CatalogFilePath), ignoreCase: true);

            if (!expectedRoot.StartsWith(@"C:\", StringComparison.OrdinalIgnoreCase))
            {
                Assert.False(AppPaths.RootDir.StartsWith(@"C:\", StringComparison.OrdinalIgnoreCase));
            }
        }
        finally
        {
            Environment.CurrentDirectory = originalCwd;
        }
    }

    private static string FindSolutionRoot(string startDirectory)
    {
        var cursor = new DirectoryInfo(Path.GetFullPath(startDirectory));
        while (cursor is not null)
        {
            if (File.Exists(Path.Combine(cursor.FullName, "JsyOsStudio.sln")))
            {
                return cursor.FullName;
            }

            cursor = cursor.Parent;
        }

        throw new DirectoryNotFoundException($"Could not locate JsyOsStudio.sln above '{startDirectory}'.");
    }
}
