using System.Text.RegularExpressions;
using JsyOs.Core.Abstractions;
using JsyOs.Core.Models;

namespace JsyOs.System.Services;

public sealed class WinPeAcquisitionService(
    ICatalogService catalogService,
    IResumableDownloader downloader,
    IProcessRunner runner,
    ILogService log) : IWinPeAcquisitionService
{
    private static readonly Regex ReagentcGlobalRootRegex = new(
        @"(\\\\\?\\GLOBALROOT\\device\\harddisk\d+\\partition\d+[^\r\n]*)",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex ReagentcDrivePathRegex = new(
        @"([A-Za-z]:\\[^\r\n]*WindowsRE[^\r\n]*)",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly CatalogItem FallbackOpenSourceWinPe = new(
        Id: "winpe-hbcd-x64-open",
        Title: "Hiren's BootCD PE x64 (开源纯净 Win11 PE 维护环境)",
        Category: "WinPE",
        Architecture: "x64",
        Version: "1.0.8 (Win11 x64 PE)",
        ExpectedSizeBytes: 0,
        ExpectedSha256: "",
        ExpectedMd5: null,
        DirectDownloadUrl: "https://www.hirensbootcd.org/files/HBCD_PE_x64.iso",
        MirrorUrls: Array.Empty<string>(),
        OfficialPortalUrl: "https://www.hirensbootcd.org/download/",
        IsWinPe: true);

    public async Task<IReadOnlyList<CatalogItem>> GetOpenSourceWinPeCatalogAsync(CancellationToken ct = default)
    {
        var items = await catalogService.LoadCatalogAsync(ct: ct).ConfigureAwait(false);
        var winPeItems = items.Where(i => i.IsWinPe).ToList();

        if (!winPeItems.Any(i => !string.IsNullOrWhiteSpace(i.DirectDownloadUrl) || i.MirrorUrls.Count > 0))
        {
            winPeItems.Insert(0, FallbackOpenSourceWinPe);
        }

        return winPeItems;
    }

    public async Task<OperationResult> AcquireOpenSourceWinPeAsync(
        CatalogItem item,
        string workspacePeDir,
        IProgress<DownloadProgress>? progress = null,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(item);

        string fullPeDir = Path.GetFullPath(
            string.IsNullOrWhiteSpace(workspacePeDir) ? AppPaths.WorkspacePeDir : workspacePeDir);
        Directory.CreateDirectory(fullPeDir);

        string primaryUrl = item.DirectDownloadUrl ?? item.MirrorUrls.FirstOrDefault() ?? string.Empty;
        string ext = GuessExtensionFromUrl(primaryUrl, item);
        string safeFileBase = SanitizeFileName(string.IsNullOrWhiteSpace(item.Id) ? "open_winpe" : item.Id);
        string downloadTarget = Path.Combine(fullPeDir, $"{safeFileBase}{ext}");

        OperationResult dlResult = await downloader.DownloadAsync(
            item,
            downloadTarget,
            threads: 8,
            minWatchdogKbps: 128,
            watchdogSeconds: 20,
            progress: progress,
            ct: ct).ConfigureAwait(false);

        if (!dlResult.Success)
        {
            return dlResult;
        }

        var executed = new List<string>(dlResult.ExecutedCommands);
        var artifacts = new List<string>();

        if (ext.Equals(".iso", StringComparison.OrdinalIgnoreCase))
        {
            var extracted = await ExtractBootAssetsFromIsoAsync(downloadTarget, fullPeDir, executed, ct).ConfigureAwait(false);
            if (extracted.Count == 0)
            {
                return new OperationResult(
                    false,
                    "已下载 WinPE ISO，但未能从 ISO 中提取 boot.wim。",
                    executed,
                    new[] { downloadTarget },
                    "NoBootWimFoundInIso");
            }

            artifacts.AddRange(extracted);
            return new OperationResult(
                true,
                $"已下载并提取开源 WinPE 镜像到工作区：{fullPeDir}",
                executed,
                artifacts);
        }

        ClearRestrictiveAttributes(downloadTarget);
        artifacts.Add(downloadTarget);
        return new OperationResult(
            true,
            $"已获取开源 WinPE 资源：{downloadTarget}",
            executed,
            artifacts);
    }

    public async Task<OperationResult> DeriveFromLocalWinReAsync(string workspacePeDir, CancellationToken ct = default)
    {
        string fullPeDir = Path.GetFullPath(
            string.IsNullOrWhiteSpace(workspacePeDir) ? AppPaths.WorkspacePeDir : workspacePeDir);
        Directory.CreateDirectory(fullPeDir);

        var executed = new List<string>();
        var candidateWinReDirs = new List<string>();

        // 1. Query reagentc.exe /info to locate active local WinRE directory.
        try
        {
            ProcessResult reagentRes = await runner.RunAsync("reagentc.exe", "/info", useOemCodePage: true, ct: ct).ConfigureAwait(false);
            executed.Add("reagentc.exe /info");
            if (reagentRes.ExitCode == 0 && !string.IsNullOrWhiteSpace(reagentRes.StandardOutput))
            {
                foreach (Match m in ReagentcGlobalRootRegex.Matches(reagentRes.StandardOutput))
                {
                    string path = m.Groups[1].Value.Trim();
                    if (!string.IsNullOrWhiteSpace(path))
                    {
                        candidateWinReDirs.Add(path);
                    }
                }

                foreach (Match m in ReagentcDrivePathRegex.Matches(reagentRes.StandardOutput))
                {
                    string path = m.Groups[1].Value.Trim();
                    if (!string.IsNullOrWhiteSpace(path))
                    {
                        candidateWinReDirs.Add(path);
                    }
                }
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            log.Warn("WinPeAcquisition", $"reagentc.exe /info failed ({ex.Message}); falling back to local filesystem scan.");
        }

        // 2. Fallback drive scan for Recovery\WindowsRE and System32\Recovery.
        foreach (DriveInfo drive in DriveInfo.GetDrives())
        {
            if (!drive.IsReady || drive.DriveType != DriveType.Fixed)
            {
                continue;
            }

            candidateWinReDirs.Add(Path.Combine(drive.RootDirectory.FullName, "Recovery", "WindowsRE"));
        }

        candidateWinReDirs.Add(Path.Combine(Environment.SystemDirectory, "Recovery"));

        string? sourceWim = null;
        string? sourceSdi = null;

        foreach (string dir in candidateWinReDirs.Distinct(StringComparer.OrdinalIgnoreCase))
        {
            ct.ThrowIfCancellationRequested();
            string wimCandidate = dir.EndsWith(".wim", StringComparison.OrdinalIgnoreCase)
                ? dir
                : Path.Combine(dir, "Winre.wim");

            if (CanOpenReadOnly(wimCandidate))
            {
                sourceWim = wimCandidate;
                string? parentDir = Path.GetDirectoryName(wimCandidate);
                if (!string.IsNullOrEmpty(parentDir))
                {
                    string sdiNextToWim = Path.Combine(parentDir, "boot.sdi");
                    if (CanOpenReadOnly(sdiNextToWim))
                    {
                        sourceSdi = sdiNextToWim;
                    }
                }
                break;
            }
        }

        if (sourceWim is null)
        {
            return new OperationResult(
                false,
                "未在本机找到可读取的 Winre.wim（可能 WinRE 未启用或需要管理员权限）。建议使用“开源纯净 WinPE 一键获取”或手动导入外部 WIM。",
                executed,
                Array.Empty<string>(),
                "WinReWimNotFound");
        }

        sourceSdi ??= FindLocalBootSdi(candidateWinReDirs);

        string destWim = Path.Combine(fullPeDir, "Winre_jsyos.wim");
        await CopyLosslessReadOnlySourceAsync(sourceWim, destWim, ct).ConfigureAwait(false);
        ClearRestrictiveAttributes(destWim);
        executed.Add($"LosslessCopy \"{sourceWim}\" -> \"{destWim}\"");

        var artifacts = new List<string> { destWim };

        if (!string.IsNullOrWhiteSpace(sourceSdi))
        {
            string destSdi = Path.Combine(fullPeDir, "boot.sdi");
            await CopyLosslessReadOnlySourceAsync(sourceSdi, destSdi, ct).ConfigureAwait(false);
            ClearRestrictiveAttributes(destSdi);
            executed.Add($"LosslessCopy \"{sourceSdi}\" -> \"{destSdi}\"");
            artifacts.Add(destSdi);
        }

        log.Info("WinPeAcquisition", $"Derived local WinRE PE copy into '{fullPeDir}' without modifying '{sourceWim}'.");
        return new OperationResult(
            true,
            $"已无损派生本地 WinRE 镜像到工作区：{destWim}" + (sourceSdi is null ? "（未找到 boot.sdi，需单独指定）" : " + boot.sdi"),
            executed,
            artifacts);
    }

    private async Task<List<string>> ExtractBootAssetsFromIsoAsync(
        string isoPath,
        string fullPeDir,
        List<string> executed,
        CancellationToken ct)
    {
        var extracted = new List<string>();
        string escapedIso = isoPath.Replace("'", "''");
        string mountCmd = $"-NoProfile -Command \"$img = Mount-DiskImage -ImagePath '{escapedIso}' -PassThru; ($img | Get-Volume).DriveLetter\"";

        try
        {
            ProcessResult mountRes = await runner.RunAsync("powershell.exe", mountCmd, useOemCodePage: false, ct: ct).ConfigureAwait(false);
            executed.Add($"powershell.exe {mountCmd}");
            if (mountRes.ExitCode != 0)
            {
                log.Warn("WinPeAcquisition", $"Mount-DiskImage failed for '{isoPath}': {mountRes.StandardError}");
                return extracted;
            }

            string? drive = mountRes.StandardOutput.Trim()
                .Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries)
                .LastOrDefault()?.Trim();
            if (string.IsNullOrWhiteSpace(drive))
            {
                return extracted;
            }

            string driveRoot = $"{drive[0]}:\\";
            string? srcWim = new[]
            {
                Path.Combine(driveRoot, "sources", "boot.wim"),
                Path.Combine(driveRoot, "boot", "boot.wim"),
                Path.Combine(driveRoot, "HBCD", "boot.wim")
            }.FirstOrDefault(File.Exists);

            if (srcWim is not null)
            {
                string destWim = Path.Combine(fullPeDir, "boot.wim");
                await CopyLosslessReadOnlySourceAsync(srcWim, destWim, ct).ConfigureAwait(false);
                ClearRestrictiveAttributes(destWim);
                executed.Add($"Copy \"{srcWim}\" -> \"{destWim}\"");
                extracted.Add(destWim);
            }

            string? srcSdi = new[]
            {
                Path.Combine(driveRoot, "boot", "boot.sdi"),
                Path.Combine(driveRoot, "sources", "boot.sdi"),
                Path.Combine(driveRoot, "boot.sdi")
            }.FirstOrDefault(File.Exists);

            if (srcSdi is not null)
            {
                string destSdi = Path.Combine(fullPeDir, "boot.sdi");
                await CopyLosslessReadOnlySourceAsync(srcSdi, destSdi, ct).ConfigureAwait(false);
                ClearRestrictiveAttributes(destSdi);
                executed.Add($"Copy \"{srcSdi}\" -> \"{destSdi}\"");
                extracted.Add(destSdi);
            }
        }
        finally
        {
            string dismountCmd = $"-NoProfile -Command \"Dismount-DiskImage -ImagePath '{escapedIso}' -ErrorAction SilentlyContinue\"";
            try
            {
                await runner.RunAsync("powershell.exe", dismountCmd, useOemCodePage: false, ct: CancellationToken.None).ConfigureAwait(false);
                executed.Add($"powershell.exe {dismountCmd}");
            }
            catch
            {
                // Best effort dismount.
            }
        }

        return extracted;
    }

    private static string? FindLocalBootSdi(IEnumerable<string> winReDirs)
    {
        var candidates = new List<string>();
        foreach (string dir in winReDirs)
        {
            string folder = dir.EndsWith(".wim", StringComparison.OrdinalIgnoreCase)
                ? (Path.GetDirectoryName(dir) ?? string.Empty)
                : dir;
            if (!string.IsNullOrWhiteSpace(folder))
            {
                candidates.Add(Path.Combine(folder, "boot.sdi"));
            }
        }

        string winDir = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
        if (!string.IsNullOrWhiteSpace(winDir))
        {
            candidates.Add(Path.Combine(winDir, "Boot", "DVD", "EFI", "boot.sdi"));
            candidates.Add(Path.Combine(winDir, "Boot", "DVD", "PCAT", "boot.sdi"));
            candidates.Add(Path.Combine(winDir, "System32", "boot.sdi"));
        }

        return candidates.FirstOrDefault(CanOpenReadOnly);
    }

    private static bool CanOpenReadOnly(string path)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(path))
            {
                return false;
            }

            using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            return fs.Length > 0;
        }
        catch
        {
            return false;
        }
    }

    private static async Task CopyLosslessReadOnlySourceAsync(string sourcePath, string destPath, CancellationToken ct)
    {
        if (File.Exists(destPath))
        {
            ClearRestrictiveAttributes(destPath);
        }

        await using var src = new FileStream(sourcePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite, 1024 * 1024, useAsync: true);
        await using var dst = new FileStream(destPath, FileMode.Create, FileAccess.Write, FileShare.None, 1024 * 1024, useAsync: true);
        await src.CopyToAsync(dst, ct).ConfigureAwait(false);
    }

    private static void ClearRestrictiveAttributes(string filePath)
    {
        if (!File.Exists(filePath))
        {
            return;
        }

        FileAttributes attrs = File.GetAttributes(filePath);
        FileAttributes cleaned = attrs & ~(FileAttributes.ReadOnly | FileAttributes.System | FileAttributes.Hidden);
        if (cleaned == 0)
        {
            cleaned = FileAttributes.Normal;
        }

        if (cleaned != attrs)
        {
            File.SetAttributes(filePath, cleaned);
        }
    }

    private static string GuessExtensionFromUrl(string url, CatalogItem item)
    {
        if (Uri.TryCreate(url, UriKind.Absolute, out var uri))
        {
            string ext = Path.GetExtension(uri.AbsolutePath);
            if (ext.Equals(".iso", StringComparison.OrdinalIgnoreCase) ||
                ext.Equals(".wim", StringComparison.OrdinalIgnoreCase) ||
                ext.Equals(".sdi", StringComparison.OrdinalIgnoreCase))
            {
                return ext.ToLowerInvariant();
            }
        }

        if (item.Id.Contains("sdi", StringComparison.OrdinalIgnoreCase))
        {
            return ".sdi";
        }

        return item.Title.Contains("ISO", StringComparison.OrdinalIgnoreCase) ? ".iso" : ".wim";
    }

    private static string SanitizeFileName(string name)
    {
        char[] invalid = Path.GetInvalidFileNameChars();
        return string.Concat(name.Select(c => invalid.Contains(c) ? '_' : c));
    }
}
