using System.Diagnostics;
using System.Text;
using JsyOs.Core.Abstractions;
using JsyOs.Core.Models;

namespace JsyOs.System.Services;

public sealed class ProcessRunner(ILogService log) : IProcessRunner
{
    private static readonly HashSet<string> BuiltInSystemExecutables = new(StringComparer.OrdinalIgnoreCase)
    {
        "bcdedit.exe",
        "dism.exe",
        "diskpart.exe",
        "bcdboot.exe",
        "bootsect.exe",
        "format.com",
        "reagentc.exe",
        "manage-bde.exe",
        "shutdown.exe",
        "powershell.exe"
    };

    static ProcessRunner()
    {
        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
    }

    public async Task<ProcessResult> RunAsync(
        string fileName,
        string arguments,
        string? workingDirectory = null,
        bool useOemCodePage = false,
        IProgress<string>? lineOutput = null,
        CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(fileName);

        string resolvedFileName = ResolveExecutablePath(fileName);
        Encoding encoding = ResolveEncoding(useOemCodePage);

        var startInfo = new ProcessStartInfo
        {
            FileName = resolvedFileName,
            Arguments = arguments,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = encoding,
            StandardErrorEncoding = encoding
        };

        if (!string.IsNullOrWhiteSpace(workingDirectory) && Directory.Exists(workingDirectory))
        {
            startInfo.WorkingDirectory = workingDirectory;
        }

        using var process = new Process { StartInfo = startInfo };
        log.Info("ProcessRunner", $"Exec: {fileName} {arguments}");

        if (!process.Start())
        {
            throw new InvalidOperationException($"Failed to start process: {fileName}");
        }

        using var reg = ct.Register(() =>
        {
            try
            {
                if (!process.HasExited)
                {
                    process.Kill(entireProcessTree: true);
                }
            }
            catch
            {
                // Best effort termination on cancellation.
            }
        });

        var stdoutBuilder = new StringBuilder();
        var stderrBuilder = new StringBuilder();

        Task stdoutTask = ReadStreamLinesAsync(process.StandardOutput, stdoutBuilder, lineOutput, ct);
        Task stderrTask = ReadStreamLinesAsync(process.StandardError, stderrBuilder, lineOutput, ct);

        await Task.WhenAll(stdoutTask, stderrTask, process.WaitForExitAsync(ct)).ConfigureAwait(false);

        int exitCode = process.ExitCode;
        string stdout = stdoutBuilder.ToString();
        string stderr = stderrBuilder.ToString();

        if (exitCode != 0)
        {
            log.Warn("ProcessRunner", $"Exit={exitCode}: {fileName} {arguments} | stderr={TrimSingleLine(stderr)}");
        }
        else
        {
            log.Info("ProcessRunner", $"Exit=0: {fileName}");
        }

        return new ProcessResult(exitCode, stdout, stderr);
    }

    private static string ResolveExecutablePath(string fileName)
    {
        string trimmed = fileName.Trim();
        if (trimmed.Contains(Path.DirectorySeparatorChar) || trimmed.Contains(Path.AltDirectorySeparatorChar))
        {
            return trimmed;
        }

        if (!BuiltInSystemExecutables.Contains(trimmed))
        {
            return trimmed;
        }

        string sysDir = Environment.SystemDirectory;
        if (string.IsNullOrWhiteSpace(sysDir))
        {
            return trimmed;
        }

        string candidate = string.Equals(trimmed, "powershell.exe", StringComparison.OrdinalIgnoreCase)
            ? Path.Combine(sysDir, "WindowsPowerShell", "v1.0", "powershell.exe")
            : Path.Combine(sysDir, trimmed);

        return File.Exists(candidate) ? candidate : trimmed;
    }

    private static Encoding ResolveEncoding(bool useOemCodePage)
    {
        if (!useOemCodePage)
        {
            return new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);
        }

        try
        {
            return Encoding.GetEncoding(936);
        }
        catch
        {
            try
            {
                return Console.OutputEncoding;
            }
            catch
            {
                return Encoding.UTF8;
            }
        }
    }

    private static async Task ReadStreamLinesAsync(
        StreamReader reader,
        StringBuilder capture,
        IProgress<string>? lineOutput,
        CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            string? line = await reader.ReadLineAsync(ct).ConfigureAwait(false);
            if (line is null)
            {
                break;
            }

            capture.AppendLine(line);
            lineOutput?.Report(line);
        }
    }

    private static string TrimSingleLine(string text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return string.Empty;
        }

        string single = text.ReplaceLineEndings(" ").Trim();
        return single.Length <= 300 ? single : single[..300] + "...";
    }
}
