using System.Globalization;
using System.Text.RegularExpressions;
using JsyOs.Core.Abstractions;
using JsyOs.Core.Models;

namespace JsyOs.System.Services;

public sealed class WimImagingEngine(
    IProcessRunner runner,
    ILogService log,
    IExternalToolManager? toolManager = null) : IWimImagingEngine
{
    private static readonly Regex PercentRegex = new(@"(\d{1,3}(?:\.\d+)?)\s*%", RegexOptions.Compiled);

    public async Task<bool> IsWimlibAvailableAsync(CancellationToken ct = default)
    {
        return !string.IsNullOrWhiteSpace(await ResolveWimlibPathAsync(ct).ConfigureAwait(false));
    }

    public async Task<OperationResult> ApplyImageAsync(
        string imagePath,
        int index,
        string applyDirectory,
        bool dryRun,
        IProgress<OperationProgress>? progress = null,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(imagePath) || (!dryRun && !File.Exists(imagePath)))
        {
            return new OperationResult(false, $"源映像文件不存在: {imagePath}", Array.Empty<string>(), Array.Empty<string>(), "Missing image file.");
        }

        if (index < 1)
        {
            return new OperationResult(false, $"无效的映像索引: {index}", Array.Empty<string>(), Array.Empty<string>(), "Index must be >= 1.");
        }

        if (string.IsNullOrWhiteSpace(applyDirectory))
        {
            return new OperationResult(false, "未指定应用目标目录。", Array.Empty<string>(), Array.Empty<string>(), "Empty apply directory.");
        }

        string fullImage = Path.GetFullPath(imagePath);
        string fullTarget = NormalizeDirArg(applyDirectory);
        string? wimlib = await ResolveWimlibPathAsync(ct).ConfigureAwait(false);

        string exe;
        string args;
        if (!string.IsNullOrWhiteSpace(wimlib))
        {
            exe = wimlib;
            args = $"apply \"{fullImage}\" {index} \"{fullTarget.TrimEnd('\\')}\"";
        }
        else
        {
            exe = "dism.exe";
            args = $"/English /Apply-Image /ImageFile:\"{fullImage}\" /Index:{index} /ApplyDir:\"{EnsureDriveRootSlash(fullTarget)}\"";
        }

        string commandLine = $"{exe} {args}";
        if (dryRun)
        {
            progress?.Report(new OperationProgress("Dry-Run 映像应用预览", 100, commandLine));
            return new OperationResult(
                true,
                $"[Dry-Run] 已规划映像应用: {commandLine}",
                new[] { commandLine },
                Array.Empty<string>());
        }

        Directory.CreateDirectory(fullTarget);
        progress?.Report(new OperationProgress("正在应用系统映像", 5, $"Using {Path.GetFileName(exe)}..."));

        var lineProgress = new Progress<string>(line =>
        {
            if (TryParsePercent(line, out double pct))
            {
                progress?.Report(new OperationProgress("正在应用系统映像", Math.Clamp(pct, 5, 99), line.Trim()));
            }
        });

        log.Info("WimImagingEngine", $"Applying image: {commandLine}");
        ProcessResult res = await runner.RunAsync(exe, args, useOemCodePage: false, lineOutput: lineProgress, ct: ct).ConfigureAwait(false);
        if (res.ExitCode != 0)
        {
            string detail = string.IsNullOrWhiteSpace(res.StandardError) ? res.StandardOutput : res.StandardError;
            return new OperationResult(false, $"映像应用失败 ({Path.GetFileName(exe)} Exit={res.ExitCode})。", new[] { commandLine }, Array.Empty<string>(), detail.Trim());
        }

        progress?.Report(new OperationProgress("映像应用完成", 100, $"Applied index {index} to {fullTarget}."));
        return new OperationResult(true, $"已通过 {Path.GetFileName(exe)} 成功应用映像 (Index {index}) 到 {fullTarget}。", new[] { commandLine }, new[] { fullTarget });
    }

    public async Task<OperationResult> CaptureImageAsync(
        string sourceDirectory,
        string destWimPath,
        string imageName,
        BackupCompression compression,
        bool dryRun,
        IProgress<OperationProgress>? progress = null,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(sourceDirectory) || (!dryRun && !Directory.Exists(sourceDirectory)))
        {
            return new OperationResult(false, $"捕获源目录不存在: {sourceDirectory}", Array.Empty<string>(), Array.Empty<string>(), "Missing source directory.");
        }

        if (string.IsNullOrWhiteSpace(destWimPath))
        {
            return new OperationResult(false, "未指定目标 WIM 文件路径。", Array.Empty<string>(), Array.Empty<string>(), "Empty destination WIM path.");
        }

        string fullSrc = NormalizeDirArg(sourceDirectory);
        string fullDest = Path.GetFullPath(destWimPath);
        string safeName = string.IsNullOrWhiteSpace(imageName) ? "JSYOS_Image" : imageName.Replace("\"", "'");
        string? wimlib = await ResolveWimlibPathAsync(ct).ConfigureAwait(false);

        string exe;
        string args;
        if (!string.IsNullOrWhiteSpace(wimlib))
        {
            string comp = compression switch
            {
                BackupCompression.None => "none",
                BackupCompression.Fast => "fast",
                BackupCompression.Max => "LZX",
                _ => "fast"
            };
            exe = wimlib;
            args = $"capture \"{fullSrc.TrimEnd('\\')}\" \"{fullDest}\" \"{safeName}\" --compress={comp}";
        }
        else
        {
            string comp = compression switch
            {
                BackupCompression.None => "none",
                BackupCompression.Fast => "fast",
                BackupCompression.Max => "maximum",
                _ => "fast"
            };
            exe = "dism.exe";
            args = $"/English /Capture-Image /ImageFile:\"{fullDest}\" /CaptureDir:\"{EnsureDriveRootSlash(fullSrc)}\" /Name:\"{safeName}\" /Compress:{comp}";
        }

        string commandLine = $"{exe} {args}";
        if (dryRun)
        {
            progress?.Report(new OperationProgress("Dry-Run 映像捕获预览", 100, commandLine));
            return new OperationResult(true, $"[Dry-Run] 已规划映像捕获: {commandLine}", new[] { commandLine }, Array.Empty<string>());
        }

        string? destDir = Path.GetDirectoryName(fullDest);
        if (!string.IsNullOrEmpty(destDir))
        {
            Directory.CreateDirectory(destDir);
        }

        progress?.Report(new OperationProgress("正在捕获系统映像", 5, $"Using {Path.GetFileName(exe)}..."));
        var lineProgress = new Progress<string>(line =>
        {
            if (TryParsePercent(line, out double pct))
            {
                progress?.Report(new OperationProgress("正在捕获系统映像", Math.Clamp(pct, 5, 99), line.Trim()));
            }
        });

        log.Info("WimImagingEngine", $"Capturing image: {commandLine}");
        ProcessResult res = await runner.RunAsync(exe, args, useOemCodePage: false, lineOutput: lineProgress, ct: ct).ConfigureAwait(false);
        if (res.ExitCode != 0)
        {
            string detail = string.IsNullOrWhiteSpace(res.StandardError) ? res.StandardOutput : res.StandardError;
            return new OperationResult(false, $"映像捕获失败 ({Path.GetFileName(exe)} Exit={res.ExitCode})。", new[] { commandLine }, Array.Empty<string>(), detail.Trim());
        }

        progress?.Report(new OperationProgress("映像捕获完成", 100, fullDest));
        return new OperationResult(true, $"已通过 {Path.GetFileName(exe)} 成功捕获映像至 {fullDest}。", new[] { commandLine }, new[] { fullDest });
    }

    public async Task<OperationResult> ExtractFileAsync(
        string imagePath,
        int index,
        string imageRelativeFile,
        string destDirectory,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(imagePath) || !File.Exists(imagePath))
        {
            return new OperationResult(false, $"源映像文件不存在: {imagePath}", Array.Empty<string>(), Array.Empty<string>());
        }

        if (index < 1 || string.IsNullOrWhiteSpace(imageRelativeFile) || string.IsNullOrWhiteSpace(destDirectory))
        {
            return new OperationResult(false, "映像单文件提取参数无效。", Array.Empty<string>(), Array.Empty<string>());
        }

        string? wimlib = await ResolveWimlibPathAsync(ct).ConfigureAwait(false);
        if (string.IsNullOrWhiteSpace(wimlib))
        {
            return new OperationResult(
                false,
                "未检测到 wimlib-imagex.exe，无法执行单文件快速提取（跳过离线 WIM 内部文件提取）。",
                Array.Empty<string>(),
                Array.Empty<string>(),
                "wimlib-imagex.exe unavailable.");
        }

        string fullImage = Path.GetFullPath(imagePath);
        string fullDest = Path.GetFullPath(destDirectory);
        Directory.CreateDirectory(fullDest);

        string rel = "\\" + imageRelativeFile.Trim().TrimStart('\\', '/').Replace('/', '\\');
        string args = $"extract \"{fullImage}\" {index} \"{rel}\" --dest-dir=\"{fullDest}\" --no-acls";
        string cmd = $"{wimlib} {args}";

        ProcessResult res = await runner.RunAsync(wimlib, args, useOemCodePage: false, ct: ct).ConfigureAwait(false);
        if (res.ExitCode != 0)
        {
            string detail = string.IsNullOrWhiteSpace(res.StandardError) ? res.StandardOutput : res.StandardError;
            return new OperationResult(false, $"wimlib 提取文件失败: {rel}", new[] { cmd }, Array.Empty<string>(), detail.Trim());
        }

        string fileName = Path.GetFileName(rel);
        string expectedOut = Path.Combine(fullDest, fileName);
        var produced = File.Exists(expectedOut) ? new[] { expectedOut } : Array.Empty<string>();
        return new OperationResult(true, $"已成功提取 {rel} 到 {fullDest}。", new[] { cmd }, produced);
    }

    private async Task<string?> ResolveWimlibPathAsync(CancellationToken ct)
    {
        if (toolManager is not null)
        {
            try
            {
                ExternalToolStatus status = await toolManager.DetectToolAsync(ExternalToolKind.WimlibImagex, ct).ConfigureAwait(false);
                if (status.IsAvailable && !string.IsNullOrWhiteSpace(status.ResolvedPath))
                {
                    return status.ResolvedPath;
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                log.Warn("WimImagingEngine", $"ExternalToolManager detection failed: {ex.Message}");
            }
        }

        string[] candidates =
        {
            Path.Combine(AppPaths.ToolsDir, "wimlib-imagex.exe"),
            Path.Combine(AppPaths.ToolsDir, "wimlib", "wimlib-imagex.exe"),
            Path.Combine(AppContext.BaseDirectory, "wimlib-imagex.exe"),
            Path.Combine(AppContext.BaseDirectory, "tools", "wimlib-imagex.exe")
        };

        foreach (string c in candidates)
        {
            if (File.Exists(c))
            {
                return c;
            }
        }

        string? pathEnv = Environment.GetEnvironmentVariable("PATH");
        if (!string.IsNullOrWhiteSpace(pathEnv))
        {
            foreach (string dir in pathEnv.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                try
                {
                    string cand = Path.Combine(dir, "wimlib-imagex.exe");
                    if (File.Exists(cand))
                    {
                        return cand;
                    }
                }
                catch
                {
                    // Ignore malformed PATH entries.
                }
            }
        }

        return null;
    }

    private static bool TryParsePercent(string line, out double pct)
    {
        pct = 0;
        if (string.IsNullOrWhiteSpace(line))
        {
            return false;
        }

        Match m = PercentRegex.Match(line);
        if (!m.Success)
        {
            return false;
        }

        return double.TryParse(m.Groups[1].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out pct);
    }

    private static string NormalizeDirArg(string dir)
    {
        string full = Path.GetFullPath(dir.Trim());
        string? root = Path.GetPathRoot(full);
        if (!string.IsNullOrEmpty(root) && string.Equals(full.TrimEnd('\\'), root.TrimEnd('\\'), StringComparison.OrdinalIgnoreCase))
        {
            return root.TrimEnd('\\') + "\\";
        }
        return full.TrimEnd('\\');
    }

    private static string EnsureDriveRootSlash(string path)
    {
        string? root = Path.GetPathRoot(path);
        if (!string.IsNullOrEmpty(root) && string.Equals(path.TrimEnd('\\'), root.TrimEnd('\\'), StringComparison.OrdinalIgnoreCase))
        {
            return root.TrimEnd('\\') + "\\";
        }
        return path.TrimEnd('\\');
    }
}
