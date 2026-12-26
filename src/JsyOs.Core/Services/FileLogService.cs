using JsyOs.Core.Abstractions;
using JsyOs.Core.Models;

namespace JsyOs.Core.Services;

public sealed class FileLogService : ILogService
{
    private readonly string _logsDirectory;
    private readonly object _sync = new();

    public FileLogService(string? logsDirectory = null)
    {
        _logsDirectory = string.IsNullOrWhiteSpace(logsDirectory)
            ? AppPaths.LogsDir
            : Path.GetFullPath(logsDirectory);
    }

    public string CurrentLogPath =>
        Path.Combine(_logsDirectory, $"jsyos_{DateTime.Now:yyyyMMdd}.log");

    public void Info(string category, string message) =>
        WriteEntry("INFO", category, message, null);

    public void Warn(string category, string message) =>
        WriteEntry("WARN", category, message, null);

    public void Error(string category, string message, Exception? ex = null) =>
        WriteEntry("ERROR", category, message, ex);

    public IReadOnlyList<string> ReadRecentLines(int maxLines = 200)
    {
        if (maxLines <= 0)
        {
            return Array.Empty<string>();
        }

        string path = CurrentLogPath;
        if (!File.Exists(path))
        {
            return Array.Empty<string>();
        }

        lock (_sync)
        {
            if (!File.Exists(path))
            {
                return Array.Empty<string>();
            }

            var queue = new Queue<string>(Math.Min(maxLines, 1024));
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            using var reader = new StreamReader(stream);

            while (reader.ReadLine() is { } line)
            {
                if (queue.Count == maxLines)
                {
                    queue.Dequeue();
                }

                queue.Enqueue(line);
            }

            return queue.ToArray();
        }
    }

    private void WriteEntry(string level, string category, string message, Exception? ex)
    {
        string safeCategory = string.IsNullOrWhiteSpace(category) ? "General" : category.Trim();
        string timestamp = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss.fff");
        string line = $"[{timestamp}] [{level}] [{safeCategory}] {message}";
        if (ex is not null)
        {
            line += $"{Environment.NewLine}  Exception: {ex.GetType().FullName}: {ex.Message}{Environment.NewLine}{ex.StackTrace}";
        }

        lock (_sync)
        {
            Directory.CreateDirectory(_logsDirectory);
            File.AppendAllText(CurrentLogPath, line + Environment.NewLine);
        }
    }
}
