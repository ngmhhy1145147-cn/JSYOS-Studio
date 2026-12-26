using System.Text.RegularExpressions;
using JsyOs.Core.Abstractions;
using JsyOs.Core.Models;

namespace JsyOs.System.Services;

public sealed class BcdService(IProcessRunner runner, ILogService log) : IBcdService
{
    private static readonly Regex RamdiskRegex = new(
        @"^ramdisk=\[([^\]]+)\]([^,]+)(?:,(\{[^}]+\}))?$",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex PartitionDriveRegex = new(
        @"^partition=([A-Za-z]:)$",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    public async Task<BcdStoreSnapshot> EnumerateAsync(string? storePath = null, CancellationToken ct = default)
    {
        string args = string.IsNullOrWhiteSpace(storePath)
            ? "/enum all"
            : $"/store \"{storePath}\" /enum all";

        log.Info("BcdService", $"Enumerating BCD store: {(storePath ?? "<live>")}");
        ProcessResult result = await runner.RunAsync("bcdedit.exe", args, useOemCodePage: true, ct: ct).ConfigureAwait(false);
        if (result.ExitCode != 0)
        {
            string msg = string.IsNullOrWhiteSpace(result.StandardError) ? result.StandardOutput : result.StandardError;
            throw new InvalidOperationException($"bcdedit {args} failed (exit {result.ExitCode}): {msg.Trim()}");
        }

        return ParseBcdEnumOutput(result.StandardOutput, storePath);
    }

    public async Task<string> ExportBackupAsync(string backupFilePath, string? storePath = null, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(backupFilePath);

        string fullPath = Path.GetFullPath(backupFilePath);
        string? dir = Path.GetDirectoryName(fullPath);
        if (!string.IsNullOrEmpty(dir))
        {
            Directory.CreateDirectory(dir);
        }

        if (File.Exists(fullPath))
        {
            File.Delete(fullPath);
        }

        string args = string.IsNullOrWhiteSpace(storePath)
            ? $"/export \"{fullPath}\""
            : $"/store \"{storePath}\" /export \"{fullPath}\"";

        log.Info("BcdService", $"Exporting BCD backup to {fullPath}");
        ProcessResult result = await runner.RunAsync("bcdedit.exe", args, useOemCodePage: true, ct: ct).ConfigureAwait(false);
        if (result.ExitCode != 0)
        {
            string msg = string.IsNullOrWhiteSpace(result.StandardError) ? result.StandardOutput : result.StandardError;
            throw new InvalidOperationException($"bcdedit {args} failed (exit {result.ExitCode}): {msg.Trim()}");
        }

        return fullPath;
    }

    public static BcdStoreSnapshot ParseBcdEnumOutput(string output, string? storePath)
    {
        var blocks = SplitIntoBlocks(output);

        var deviceOptionsMap = new Dictionary<string, (string SdiDevice, string SdiPath)>(StringComparer.OrdinalIgnoreCase);
        var rawEntries = new List<ParsedBlock>();

        foreach (ParsedBlock block in blocks)
        {
            rawEntries.Add(block);
            if (IsDeviceOptionsBlock(block.EntryType, block.Properties))
            {
                string sdiDev = block.GetFirst("ramdisksdidevice");
                string sdiPath = block.GetFirst("ramdisksdipath");
                if (!string.IsNullOrWhiteSpace(block.Identifier))
                {
                    deviceOptionsMap[block.Identifier] = (sdiDev, sdiPath);
                }
            }
        }

        string bootMgrDefault = string.Empty;
        int bootMgrTimeout = 30;
        IReadOnlyList<string> displayOrder = Array.Empty<string>();
        IReadOnlyList<string> bootSequence = Array.Empty<string>();

        var entries = new List<BcdEntry>();

        foreach (ParsedBlock block in rawEntries)
        {
            if (string.Equals(block.Identifier, "{bootmgr}", StringComparison.OrdinalIgnoreCase))
            {
                bootMgrDefault = block.GetFirst("default");
                if (int.TryParse(block.GetFirst("timeout"), out int parsedTimeout))
                {
                    bootMgrTimeout = parsedTimeout;
                }

                displayOrder = block.GetValues("displayorder");
                bootSequence = block.GetValues("bootsequence");
            }

            string device = block.GetFirst("device");
            string osDevice = block.GetFirst("osdevice");
            string path = block.GetFirst("path");
            string description = block.GetFirst("description");
            string winpeVal = block.GetFirst("winpe");

            string sdiDevice = block.GetFirst("ramdisksdidevice");
            string sdiPath = block.GetFirst("ramdisksdipath");

            bool isWinPe = string.Equals(winpeVal, "Yes", StringComparison.OrdinalIgnoreCase) ||
                           device.StartsWith("ramdisk=", StringComparison.OrdinalIgnoreCase) ||
                           osDevice.StartsWith("ramdisk=", StringComparison.OrdinalIgnoreCase);

            bool assetExists = true;
            string? referencedAssetPath = null;

            string ramdiskTarget = !string.IsNullOrWhiteSpace(device) && device.StartsWith("ramdisk=", StringComparison.OrdinalIgnoreCase)
                ? device
                : osDevice;

            if (!string.IsNullOrWhiteSpace(ramdiskTarget) &&
                ramdiskTarget.StartsWith("ramdisk=", StringComparison.OrdinalIgnoreCase))
            {
                Match m = RamdiskRegex.Match(ramdiskTarget);
                if (m.Success)
                {
                    string wimDrive = m.Groups[1].Value.Trim();
                    string wimRel = m.Groups[2].Value.Trim();
                    string sdiGuid = m.Groups[3].Success ? m.Groups[3].Value.Trim() : string.Empty;

                    string? wimFull = CombineDriveAndRelativePath(wimDrive, wimRel);
                    referencedAssetPath = wimFull ?? $"{wimDrive}{wimRel}";
                    bool wimExists = wimFull is not null && File.Exists(wimFull);

                    bool sdiExists = true;
                    if (!string.IsNullOrWhiteSpace(sdiGuid))
                    {
                        if (deviceOptionsMap.TryGetValue(sdiGuid, out var sdiOpts))
                        {
                            sdiDevice = sdiOpts.SdiDevice;
                            sdiPath = sdiOpts.SdiPath;
                            string? sdiDrive = ExtractDriveFromPartitionSpec(sdiDevice);
                            if (sdiDrive is null &&
                                (string.Equals(sdiDevice, "locate", StringComparison.OrdinalIgnoreCase) ||
                                 string.Equals(sdiDevice, "boot", StringComparison.OrdinalIgnoreCase)))
                            {
                                sdiDrive = wimDrive;
                            }

                            string? sdiFull = sdiDrive is not null ? CombineDriveAndRelativePath(sdiDrive, sdiPath) : null;
                            sdiExists = sdiFull is not null && File.Exists(sdiFull);
                        }
                        else
                        {
                            sdiExists = false;
                        }
                    }

                    assetExists = wimExists && sdiExists;
                }
                else
                {
                    assetExists = false;
                }
            }
            else if (IsDeviceOptionsBlock(block.EntryType, block.Properties))
            {
                string? sdiDrive = ExtractDriveFromPartitionSpec(sdiDevice);
                string? sdiFull = sdiDrive is not null ? CombineDriveAndRelativePath(sdiDrive, sdiPath) : null;
                if (sdiFull is not null)
                {
                    referencedAssetPath = sdiFull;
                    assetExists = File.Exists(sdiFull);
                }
            }
            else
            {
                string? partDrive = ExtractDriveFromPartitionSpec(device);
                if (partDrive is not null && !string.IsNullOrWhiteSpace(path) && path.StartsWith('\\'))
                {
                    string? fullExe = CombineDriveAndRelativePath(partDrive, path);
                    if (fullExe is not null)
                    {
                        referencedAssetPath = fullExe;
                        assetExists = File.Exists(fullExe);
                    }
                }
            }

            entries.Add(new BcdEntry(
                Identifier: block.Identifier,
                EntryType: block.EntryType,
                Description: description,
                Device: device,
                OsDevice: osDevice,
                Path: path,
                SdiDevice: sdiDevice,
                SdiPath: sdiPath,
                IsWinPe: isWinPe,
                AssetExistsOnDisk: assetExists,
                ReferencedAssetPath: referencedAssetPath));
        }

        return new BcdStoreSnapshot(
            StorePath: storePath,
            BootManagerDefault: bootMgrDefault,
            BootManagerTimeout: bootMgrTimeout,
            DisplayOrder: displayOrder,
            BootSequence: bootSequence,
            Entries: entries);
    }

    private static List<ParsedBlock> SplitIntoBlocks(string output)
    {
        var blocks = new List<ParsedBlock>();
        if (string.IsNullOrWhiteSpace(output))
        {
            return blocks;
        }

        string[] lines = output.Split(new[] { "\r\n", "\n" }, StringSplitOptions.None);
        var currentLines = new List<string>();

        foreach (string rawLine in lines)
        {
            if (string.IsNullOrWhiteSpace(rawLine))
            {
                if (currentLines.Count > 0)
                {
                    ParsedBlock? parsed = ParseSingleBlock(currentLines);
                    if (parsed is not null)
                    {
                        blocks.Add(parsed);
                    }
                    currentLines.Clear();
                }
                continue;
            }

            currentLines.Add(rawLine);
        }

        if (currentLines.Count > 0)
        {
            ParsedBlock? parsed = ParseSingleBlock(currentLines);
            if (parsed is not null)
            {
                blocks.Add(parsed);
            }
        }

        return blocks;
    }

    private static ParsedBlock? ParseSingleBlock(List<string> lines)
    {
        string entryType = string.Empty;
        int startIndex = 0;

        // Detect header + separator dashes ("----")
        for (int i = 0; i < lines.Count - 1; i++)
        {
            string trimmedNext = lines[i + 1].Trim();
            if (trimmedNext.Length >= 3 && trimmedNext.All(c => c == '-'))
            {
                entryType = lines[i].Trim();
                startIndex = i + 2;
                break;
            }
        }

        var props = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
        string identifier = string.Empty;
        string? lastKey = null;

        for (int i = startIndex; i < lines.Count; i++)
        {
            string line = lines[i];
            if (string.IsNullOrWhiteSpace(line))
            {
                continue;
            }

            if (char.IsWhiteSpace(line[0]))
            {
                if (lastKey is not null)
                {
                    props[lastKey].Add(line.Trim());
                }
                continue;
            }

            string trimmed = line.Trim();
            int wsIdx = -1;
            for (int c = 0; c < trimmed.Length; c++)
            {
                if (char.IsWhiteSpace(trimmed[c]))
                {
                    wsIdx = c;
                    break;
                }
            }

            if (wsIdx <= 0)
            {
                continue;
            }

            string key = trimmed[..wsIdx].Trim();
            string val = trimmed[wsIdx..].Trim();

            if (string.IsNullOrEmpty(identifier) &&
                (string.Equals(key, "identifier", StringComparison.OrdinalIgnoreCase) ||
                 key.Contains("标识", StringComparison.Ordinal) ||
                 val.StartsWith('{') && val.EndsWith('}')))
            {
                identifier = val;
                key = "identifier";
            }

            if (!props.TryGetValue(key, out var list))
            {
                list = new List<string>();
                props[key] = list;
            }

            if (!string.IsNullOrEmpty(val))
            {
                list.Add(val);
            }

            lastKey = key;
        }

        if (string.IsNullOrEmpty(identifier) && props.Count == 0)
        {
            return null;
        }

        return new ParsedBlock(entryType, identifier, props);
    }

    private static bool IsDeviceOptionsBlock(string entryType, Dictionary<string, List<string>> props)
    {
        return entryType.Contains("Device options", StringComparison.OrdinalIgnoreCase) ||
               entryType.Contains("设备选项", StringComparison.Ordinal) ||
               props.ContainsKey("ramdisksdidevice") ||
               props.ContainsKey("ramdisksdipath");
    }

    private static string? ExtractDriveFromPartitionSpec(string spec)
    {
        if (string.IsNullOrWhiteSpace(spec))
        {
            return null;
        }

        Match m = PartitionDriveRegex.Match(spec.Trim());
        return m.Success ? m.Groups[1].Value.ToUpperInvariant() : null;
    }

    private static string? CombineDriveAndRelativePath(string driveSpec, string relativePath)
    {
        if (string.IsNullOrWhiteSpace(driveSpec) || string.IsNullOrWhiteSpace(relativePath))
        {
            return null;
        }

        string d = driveSpec.Trim().TrimEnd('\\');
        if (d.Length != 2 || !char.IsLetter(d[0]) || d[1] != ':')
        {
            return null;
        }

        string rel = relativePath.Trim().TrimStart('\\', '/').Replace('/', '\\');
        return $"{d}\\{rel}";
    }

    private sealed class ParsedBlock(string entryType, string identifier, Dictionary<string, List<string>> properties)
    {
        public string EntryType { get; } = entryType;
        public string Identifier { get; } = identifier;
        public Dictionary<string, List<string>> Properties { get; } = properties;

        public string GetFirst(string key) =>
            Properties.TryGetValue(key, out var list) && list.Count > 0 ? list[0] : string.Empty;

        public IReadOnlyList<string> GetValues(string key) =>
            Properties.TryGetValue(key, out var list) ? list : Array.Empty<string>();
    }
}
