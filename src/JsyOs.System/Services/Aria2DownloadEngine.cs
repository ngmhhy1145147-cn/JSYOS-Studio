using System.Globalization;
using System.Security.Cryptography;
using System.Text.RegularExpressions;
using JsyOs.Core.Abstractions;
using JsyOs.Core.Models;

namespace JsyOs.System.Services;

public sealed class Aria2DownloadEngine(
    IExternalToolManager toolManager,
    IProcessRunner runner,
    ILogService log) : IAria2DownloadEngine
{
    private const int IoBufferSize = 81920;

    private static readonly HashSet<string> KnownDownloadFileExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".iso", ".wim", ".esd", ".img", ".vhdx", ".zip", ".7z", ".cab", ".bin", ".exe"
    };

    private static readonly Regex ProgressRegex = new(
        @"\[#[^\s]+\s+(?<down>[0-9.]+)(?<downUnit>[KMGT]?i?B)/(?<total>[0-9.]+)(?<totalUnit>[KMGT]?i?B)\((?<pct>[0-9.]+)%\).*?DL:(?<dl>[0-9.]+)(?<dlUnit>[KMGT]?i?B)",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    public Task<OperationResult> DownloadAsync(
        IReadOnlyList<string> sourceUrlsOrMagnet,
        string destinationPath,
        string? expectedSha256,
        string? expectedMd5,
        int maxConnectionsPerServer = 8,
        IProgress<DownloadProgress>? progress = null,
        CancellationToken ct = default)
    {
        return DownloadWithHashesAsync(
            sourceUrlsOrMagnet,
            destinationPath,
            expectedSha256,
            expectedSha1: null,
            expectedMd5,
            maxConnectionsPerServer,
            progress,
            ct);
    }

    public async Task<OperationResult> DownloadWithHashesAsync(
        IReadOnlyList<string> sourceUrlsOrMagnet,
        string destinationPath,
        string? expectedSha256,
        string? expectedSha1,
        string? expectedMd5,
        int maxConnectionsPerServer = 8,
        IProgress<DownloadProgress>? progress = null,
        CancellationToken ct = default)
    {
        if (sourceUrlsOrMagnet is null || sourceUrlsOrMagnet.Count == 0)
        {
            return new OperationResult(false, "未提供有效的下载链接或磁力链接。", Array.Empty<string>(), Array.Empty<string>(), "MissingDownloadUrl");
        }

        if (string.IsNullOrWhiteSpace(destinationPath))
        {
            return new OperationResult(false, "下载目标路径不能为空。", Array.Empty<string>(), Array.Empty<string>(), "InvalidDestinationPath");
        }

        var validSources = sourceUrlsOrMagnet
            .Where(s => !string.IsNullOrWhiteSpace(s))
            .Select(s => NormalizeSupportedSource(s.Trim()))
            .Where(s => s is not null)
            .Select(s => s!)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        if (validSources.Count == 0)
        {
            return new OperationResult(false, "未找到有效的 http/https 或 magnet:? 下载链接。", Array.Empty<string>(), Array.Empty<string>(), "InvalidDownloadUrl");
        }

        ExternalToolStatus aria2Status = await toolManager.DetectToolAsync(ExternalToolKind.Aria2c, ct).ConfigureAwait(false);
        if (!aria2Status.IsAvailable || string.IsNullOrWhiteSpace(aria2Status.ResolvedPath))
        {
            string msg = $"未检测到 aria2c.exe，无法使用 aria2c 引擎。请在设置中配置路径或下载安装：{aria2Status.DownloadGuidanceUrl}";
            log.Warn("Aria2", msg);
            return new OperationResult(false, msg, Array.Empty<string>(), Array.Empty<string>(), "Aria2cNotAvailable");
        }

        bool hasMagnet = validSources.Any(s => s.StartsWith("magnet:?", StringComparison.OrdinalIgnoreCase));
        string fullDest = Path.GetFullPath(destinationPath);
        string targetDir;
        string? outputFileName = null;

        bool isMagnetFileTarget = hasMagnet &&
            !Directory.Exists(fullDest) &&
            (File.Exists(fullDest) || KnownDownloadFileExtensions.Contains(Path.GetExtension(fullDest)));

        if (hasMagnet && !isMagnetFileTarget)
        {
            targetDir = fullDest;
        }
        else
        {
            targetDir = Path.GetDirectoryName(fullDest) ?? AppPaths.DefaultWorkspaceDir;
            if (!hasMagnet)
            {
                outputFileName = Path.GetFileName(fullDest);
            }
        }

        if (ContainsUnsafeCliChars(targetDir) || (!string.IsNullOrWhiteSpace(outputFileName) && ContainsUnsafeCliChars(outputFileName)))
        {
            return new OperationResult(false, "下载目标路径包含非法字符。", Array.Empty<string>(), Array.Empty<string>(), "InvalidDestinationPath");
        }

        Directory.CreateDirectory(targetDir);

        int conn = Math.Clamp(maxConnectionsPerServer, 1, 16);
        string safeDirArg = EscapeQuotedArgTrailingBackslash(targetDir);
        var argParts = new List<string>
        {
            $"--dir=\"{safeDirArg}\"",
            $"-x {conn}",
            $"-s {conn}",
            "-k 4M",
            "-c",
            "--allow-overwrite=true",
            "--summary-interval=1",
            "--console-log-level=notice"
        };

        if (!string.IsNullOrWhiteSpace(outputFileName))
        {
            argParts.Add($"--out=\"{EscapeQuotedArgTrailingBackslash(outputFileName)}\"");
        }

        if (hasMagnet)
        {
            argParts.Add("--seed-time=0");
        }

        argParts.Add("--");
        foreach (string src in validSources)
        {
            argParts.Add(src);
        }

        string arguments = string.Join(' ', argParts);
        string commandLine = $"\"{aria2Status.ResolvedPath}\" {arguments}";
        var executedCommands = new List<string> { commandLine };

        string displaySource = validSources[0];
        progress?.Report(new DownloadProgress(displaySource, 0, null, 0, 0, "正在启动 aria2c 多源引擎..."));

        var lineProgress = new InlineProgress<string>(line =>
        {
            if (TryParseAria2ProgressLine(line, displaySource, out var parsed))
            {
                progress?.Report(parsed);
            }
        });

        ProcessResult procResult = await runner.RunAsync(
            aria2Status.ResolvedPath,
            arguments,
            workingDirectory: targetDir,
            useOemCodePage: false,
            lineOutput: lineProgress,
            ct: ct).ConfigureAwait(false);

        if (procResult.ExitCode != 0)
        {
            string err = string.IsNullOrWhiteSpace(procResult.StandardError)
                ? procResult.StandardOutput
                : procResult.StandardError;
            log.Error("Aria2", $"aria2c failed (Exit={procResult.ExitCode}): {err}");
            return new OperationResult(
                false,
                $"aria2c 下载失败 (退出码 {procResult.ExitCode})。",
                executedCommands,
                Array.Empty<string>(),
                err.Trim());
        }

        string? verifyFilePath = !hasMagnet && !string.IsNullOrWhiteSpace(outputFileName)
            ? fullDest
            : (File.Exists(fullDest) ? fullDest : null);

        if (!string.IsNullOrWhiteSpace(verifyFilePath))
        {
            if (!File.Exists(verifyFilePath))
            {
                return new OperationResult(false, $"aria2c 返回成功但目标文件不存在: {verifyFilePath}", executedCommands, Array.Empty<string>(), "MissingDownloadedFile");
            }

            if (!string.IsNullOrWhiteSpace(expectedSha256))
            {
                string actualSha256 = await ComputeHashHexAsync(verifyFilePath, SHA256.Create, ct).ConfigureAwait(false);
                if (!string.Equals(actualSha256, expectedSha256.Trim(), StringComparison.OrdinalIgnoreCase))
                {
                    DeleteIfExists(verifyFilePath);
                    return new OperationResult(false, $"SHA-256 校验失败: 期望 {expectedSha256}, 实际 {actualSha256}", executedCommands, Array.Empty<string>(), "Sha256Mismatch");
                }
            }

            if (!string.IsNullOrWhiteSpace(expectedSha1))
            {
                string actualSha1 = await ComputeHashHexAsync(verifyFilePath, SHA1.Create, ct).ConfigureAwait(false);
                if (!string.Equals(actualSha1, expectedSha1.Trim(), StringComparison.OrdinalIgnoreCase))
                {
                    DeleteIfExists(verifyFilePath);
                    return new OperationResult(false, $"SHA-1 校验失败: 期望 {expectedSha1}, 实际 {actualSha1}", executedCommands, Array.Empty<string>(), "Sha1Mismatch");
                }
            }

            if (!string.IsNullOrWhiteSpace(expectedMd5))
            {
                string actualMd5 = await ComputeHashHexAsync(verifyFilePath, MD5.Create, ct).ConfigureAwait(false);
                if (!string.Equals(actualMd5, expectedMd5.Trim(), StringComparison.OrdinalIgnoreCase))
                {
                    DeleteIfExists(verifyFilePath);
                    return new OperationResult(false, $"MD5 校验失败: 期望 {expectedMd5}, 实际 {actualMd5}", executedCommands, Array.Empty<string>(), "Md5Mismatch");
                }
            }

            long size = new FileInfo(verifyFilePath).Length;
            progress?.Report(new DownloadProgress(displaySource, size, size, 0, 100.0, "aria2c 下载并校验完成"));
            return new OperationResult(
                true,
                $"aria2c 下载完成：{Path.GetFileName(verifyFilePath)} ({size:N0} bytes)",
                executedCommands,
                new[] { verifyFilePath });
        }

        progress?.Report(new DownloadProgress(displaySource, 0, null, 0, 100.0, "aria2c 磁力/目录任务已完成"));
        return new OperationResult(
            true,
            $"aria2c 下载完成，文件已保存至：{targetDir}",
            executedCommands,
            new[] { targetDir });
    }

    internal static bool TryParseAria2ProgressLine(string? line, string displayUrl, out DownloadProgress progress)
    {
        progress = default!;
        if (string.IsNullOrWhiteSpace(line))
        {
            return false;
        }

        Match m = ProgressRegex.Match(line);
        if (!m.Success)
        {
            return false;
        }

        long downBytes = ParseByteSize(m.Groups["down"].Value, m.Groups["downUnit"].Value);
        long totalBytes = ParseByteSize(m.Groups["total"].Value, m.Groups["totalUnit"].Value);
        double pct = double.TryParse(m.Groups["pct"].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out double p) ? p : 0;
        double dlBytesPerSec = ParseByteSizeDouble(m.Groups["dl"].Value, m.Groups["dlUnit"].Value);
        double speedKbps = Math.Round(dlBytesPerSec / 1024.0, 1);

        progress = new DownloadProgress(
            Url: displayUrl,
            BytesReceived: downBytes,
            TotalBytes: totalBytes > 0 ? totalBytes : null,
            SpeedKbps: speedKbps,
            Percentage: Math.Clamp(pct, 0, 100),
            StatusMessage: $"aria2c 下载中 ({speedKbps:F1} KB/s)...");
        return true;
    }

    private static bool IsSupportedSource(string source) =>
        NormalizeSupportedSource(source) is not null;

    private static string? NormalizeSupportedSource(string source)
    {
        if (string.IsNullOrWhiteSpace(source) || ContainsUnsafeSourceChars(source))
        {
            return null;
        }

        if (source.StartsWith("magnet:?", StringComparison.OrdinalIgnoreCase))
        {
            return source.EndsWith('\\') ? null : source;
        }

        if (!Uri.TryCreate(source, UriKind.Absolute, out var uri) ||
            (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
        {
            return null;
        }

        string normalized = uri.AbsoluteUri;
        if (ContainsUnsafeSourceChars(normalized) || normalized.EndsWith('\\'))
        {
            return null;
        }

        return normalized;
    }

    private static bool ContainsUnsafeSourceChars(string value)
    {
        foreach (char ch in value)
        {
            if (ch == '"' || ch == '\r' || ch == '\n' || ch == '\0' || char.IsWhiteSpace(ch) || char.IsControl(ch))
            {
                return true;
            }
        }

        return false;
    }

    private static bool ContainsUnsafeCliChars(string value) =>
        value.IndexOfAny(new[] { '"', '\r', '\n', '\0' }) >= 0;

    private static string EscapeQuotedArgTrailingBackslash(string value)
    {
        int trailingBackslashes = 0;
        for (int i = value.Length - 1; i >= 0 && value[i] == '\\'; i--)
        {
            trailingBackslashes++;
        }

        return trailingBackslashes == 0
            ? value
            : value + new string('\\', trailingBackslashes);
    }

    private static long ParseByteSize(string valueStr, string unit) =>
        (long)Math.Round(ParseByteSizeDouble(valueStr, unit));

    private static double ParseByteSizeDouble(string valueStr, string unit)
    {
        if (!double.TryParse(valueStr, NumberStyles.Float, CultureInfo.InvariantCulture, out double value))
        {
            return 0;
        }

        return unit.ToUpperInvariant() switch
        {
            "B" => value,
            "KIB" or "KB" => value * 1024.0,
            "MIB" or "MB" => value * 1024.0 * 1024.0,
            "GIB" or "GB" => value * 1024.0 * 1024.0 * 1024.0,
            "TIB" or "TB" => value * 1024.0 * 1024.0 * 1024.0 * 1024.0,
            _ => value
        };
    }

    private static async Task<string> ComputeHashHexAsync(string filePath, Func<HashAlgorithm> factory, CancellationToken ct)
    {
        using var hasher = factory();
        await using var stream = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.Read, IoBufferSize, useAsync: true);
        byte[] hash = await hasher.ComputeHashAsync(stream, ct).ConfigureAwait(false);
        return Convert.ToHexString(hash).ToLowerInvariant();
    }

    private static void DeleteIfExists(string path)
    {
        if (File.Exists(path))
        {
            try { File.Delete(path); } catch { /* ignore */ }
        }
    }

    private sealed class InlineProgress<T>(Action<T> onReport) : IProgress<T>
    {
        public void Report(T value) => onReport(value);
    }
}
