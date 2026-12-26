namespace JsyOs.Core.Models;

public static class AppPaths
{
    private static readonly Lazy<string> LazyRootDir = new(ResolveRootDirectory);

    public static string RootDir => LazyRootDir.Value;
    public static string ConfigDir => Path.Combine(RootDir, "config");
    public static string LogsDir => Path.Combine(RootDir, "logs");
    public static string DefaultWorkspaceDir => Path.Combine(RootDir, "workspace");
    public static string WorkspacePeDir => Path.Combine(DefaultWorkspaceDir, "pe");
    public static string ToolsDir => Path.Combine(RootDir, "tools");
    public static string SettingsFilePath => Path.Combine(ConfigDir, "settings.json");
    public static string CatalogFilePath => Path.Combine(ConfigDir, "catalog.json");
    public static string SubscriptionsFilePath => Path.Combine(ConfigDir, "subscriptions.json");

    public static string ResolveRootDirectory()
    {
        return ResolveRootDirectoryFrom(AppContext.BaseDirectory);
    }

    internal static string ResolveRootDirectoryFrom(string baseDirectory)
    {
        var fullBase = Path.GetFullPath(
            string.IsNullOrWhiteSpace(baseDirectory) ? AppContext.BaseDirectory : baseDirectory)
            .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);

        // 1. Walk up from BaseDirectory looking for JsyOsStudio.sln or a config\ directory.
        var cursor = new DirectoryInfo(fullBase);
        for (int i = 0; i < 8 && cursor is not null; i++)
        {
            if (File.Exists(Path.Combine(cursor.FullName, "JsyOsStudio.sln")) ||
                Directory.Exists(Path.Combine(cursor.FullName, "config")))
            {
                return cursor.FullName;
            }

            cursor = cursor.Parent;
        }

        // 2. Fallback: strip trailing app\portable\, app\, or bin\... segments without using Environment.CurrentDirectory.
        var dir = new DirectoryInfo(fullBase);
        if (string.Equals(dir.Name, "portable", StringComparison.OrdinalIgnoreCase) &&
            dir.Parent is not null &&
            string.Equals(dir.Parent.Name, "app", StringComparison.OrdinalIgnoreCase) &&
            dir.Parent.Parent is not null)
        {
            return dir.Parent.Parent.FullName;
        }

        if (string.Equals(dir.Name, "app", StringComparison.OrdinalIgnoreCase) && dir.Parent is not null)
        {
            return dir.Parent.FullName;
        }

        var probe = dir;
        while (probe is not null)
        {
            if (string.Equals(probe.Name, "bin", StringComparison.OrdinalIgnoreCase) && probe.Parent is not null)
            {
                var projectDir = probe.Parent;
                if (projectDir.Parent is not null &&
                    (string.Equals(projectDir.Parent.Name, "src", StringComparison.OrdinalIgnoreCase) ||
                     string.Equals(projectDir.Parent.Name, "tests", StringComparison.OrdinalIgnoreCase)) &&
                    projectDir.Parent.Parent is not null)
                {
                    return projectDir.Parent.Parent.FullName;
                }

                return projectDir.FullName;
            }

            probe = probe.Parent;
        }

        return fullBase;
    }
}
