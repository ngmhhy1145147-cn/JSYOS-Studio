using System.Management;
using System.Text.RegularExpressions;
using JsyOs.Core.Abstractions;
using JsyOs.Core.Models;

namespace JsyOs.System.Services;

public sealed class DiskInspector(IProcessRunner runner, ILogService log) : IDiskInspector
{
    public async Task<IReadOnlyList<DiskInfo>> GetDisksAsync(CancellationToken ct = default)
    {
        log.Info("DiskInspector", "Querying physical disks, partitions, and volumes.");

        Dictionary<string, string> bitLockerMap = await GetBitLockerStatusMapAsync(ct).ConfigureAwait(false);

        return await Task.Run(() => QueryStorageWmi(bitLockerMap, ct), ct).ConfigureAwait(false);
    }

    private IReadOnlyList<DiskInfo> QueryStorageWmi(Dictionary<string, string> bitLockerMap, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();

        // 1. Query Win32_DiskDrive for MediaType (since MSFT_Disk lacks IsRemovable)
        var mediaTypesByDisk = new Dictionary<int, string>();
        try
        {
            using var driveSearcher = new ManagementObjectSearcher("root\\cimv2", "SELECT Index, MediaType FROM Win32_DiskDrive");
            foreach (ManagementObject obj in driveSearcher.Get())
            {
                int idx = GetInt(obj, "Index", -1);
                string media = GetString(obj, "MediaType", string.Empty).Trim();
                if (idx >= 0)
                {
                    mediaTypesByDisk[idx] = media;
                }
            }
        }
        catch (Exception ex)
        {
            log.Warn("DiskInspector", $"Win32_DiskDrive query failed: {ex.Message}");
        }

        // 2. Query MSFT_Volume
        var volumesByPath = new Dictionary<string, VolumeInfo>(StringComparer.OrdinalIgnoreCase);
        var volumesByLetter = new Dictionary<string, VolumeInfo>(StringComparer.OrdinalIgnoreCase);
        try
        {
            using var volSearcher = new ManagementObjectSearcher(
                "root\\microsoft\\windows\\storage",
                "SELECT DriveLetter, FileSystemLabel, FileSystem, DriveType, SizeRemaining, Size, Path FROM MSFT_Volume");

            foreach (ManagementObject obj in volSearcher.Get())
            {
                string driveLetter = NormalizeDriveLetter(obj["DriveLetter"]);
                string label = GetString(obj, "FileSystemLabel", string.Empty);
                string fs = GetString(obj, "FileSystem", string.Empty);
                int driveTypeInt = GetInt(obj, "DriveType", 0);
                long freeBytes = GetLong(obj, "SizeRemaining", 0);
                long totalBytes = GetLong(obj, "Size", 0);
                string volumePath = GetString(obj, "Path", string.Empty).Trim();

                string blStatus = "Unknown";
                if (!string.IsNullOrEmpty(driveLetter) && bitLockerMap.TryGetValue(driveLetter, out string? status))
                {
                    blStatus = status;
                }
                else if (string.IsNullOrEmpty(driveLetter))
                {
                    blStatus = "Off";
                }

                var vol = new VolumeInfo(
                    DriveLetter: driveLetter,
                    Label: label,
                    FileSystem: fs,
                    DriveType: MapDriveType(driveTypeInt),
                    FreeBytes: freeBytes,
                    TotalBytes: totalBytes,
                    BitLockerStatus: blStatus);

                if (!string.IsNullOrWhiteSpace(volumePath))
                {
                    volumesByPath[NormalizeVolumePath(volumePath)] = vol;
                }

                if (!string.IsNullOrWhiteSpace(driveLetter))
                {
                    volumesByLetter[driveLetter] = vol;
                }
            }
        }
        catch (Exception ex)
        {
            log.Warn("DiskInspector", $"MSFT_Volume query failed: {ex.Message}");
        }

        // 3. Query MSFT_Partition
        var partitionsByDisk = new Dictionary<int, List<PartitionInfo>>();
        var volumesByDisk = new Dictionary<int, List<VolumeInfo>>();
        var seenVolumeKeysPerDisk = new Dictionary<int, HashSet<string>>();

        try
        {
            using var partSearcher = new ManagementObjectSearcher(
                "root\\microsoft\\windows\\storage",
                "SELECT DiskNumber, PartitionNumber, DriveLetter, MbrType, GptType, Size, Offset, IsBoot, IsSystem, IsActive, AccessPaths FROM MSFT_Partition");

            foreach (ManagementObject obj in partSearcher.Get())
            {
                int diskNum = GetInt(obj, "DiskNumber", -1);
                if (diskNum < 0) continue;

                int partNum = GetInt(obj, "PartitionNumber", 0);
                string driveLetter = NormalizeDriveLetter(obj["DriveLetter"]);
                string gptType = GetString(obj, "GptType", string.Empty).Trim();
                int mbrType = GetInt(obj, "MbrType", -1);
                long sizeBytes = GetLong(obj, "Size", 0);
                long offsetBytes = GetLong(obj, "Offset", 0);
                bool isBoot = GetBool(obj, "IsBoot");
                bool isSystem = GetBool(obj, "IsSystem");
                bool isActive = GetBool(obj, "IsActive");

                string partType = ResolvePartitionType(gptType, mbrType);

                var partInfo = new PartitionInfo(
                    DiskNumber: diskNum,
                    PartitionNumber: partNum,
                    DriveLetter: driveLetter,
                    PartitionType: partType,
                    GptTypeGuid: gptType,
                    SizeBytes: sizeBytes,
                    OffsetBytes: offsetBytes,
                    IsBoot: isBoot,
                    IsSystem: isSystem,
                    IsActive: isActive);

                if (!partitionsByDisk.TryGetValue(diskNum, out var partList))
                {
                    partList = new List<PartitionInfo>();
                    partitionsByDisk[diskNum] = partList;
                }
                partList.Add(partInfo);

                // Match associated volume via AccessPaths or DriveLetter
                VolumeInfo? matchedVol = null;
                string? matchedKey = null;
                if (obj["AccessPaths"] is string[] paths)
                {
                    foreach (string p in paths)
                    {
                        string norm = NormalizeVolumePath(p);
                        if (volumesByPath.TryGetValue(norm, out VolumeInfo? v))
                        {
                            matchedVol = v;
                            matchedKey = norm;
                            break;
                        }
                    }
                }

                if (matchedVol is null && !string.IsNullOrWhiteSpace(driveLetter) &&
                    volumesByLetter.TryGetValue(driveLetter, out VolumeInfo? vByLetter))
                {
                    matchedVol = vByLetter;
                    matchedKey = driveLetter;
                }

                if (matchedVol is not null && matchedKey is not null)
                {
                    if (!volumesByDisk.TryGetValue(diskNum, out var volList))
                    {
                        volList = new List<VolumeInfo>();
                        volumesByDisk[diskNum] = volList;
                        seenVolumeKeysPerDisk[diskNum] = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                    }

                    if (seenVolumeKeysPerDisk[diskNum].Add(matchedKey))
                    {
                        volList.Add(matchedVol);
                    }
                }
            }
        }
        catch (Exception ex)
        {
            log.Warn("DiskInspector", $"MSFT_Partition query failed: {ex.Message}");
        }

        // 4. Query MSFT_Disk
        var disks = new List<DiskInfo>();
        try
        {
            using var diskSearcher = new ManagementObjectSearcher(
                "root\\microsoft\\windows\\storage",
                "SELECT Number, FriendlyName, BusType, PartitionStyle, Size, IsBoot, IsSystem FROM MSFT_Disk");

            foreach (ManagementObject obj in diskSearcher.Get())
            {
                ct.ThrowIfCancellationRequested();

                int diskNumber = GetInt(obj, "Number", -1);
                if (diskNumber < 0) continue;

                string friendlyName = GetString(obj, "FriendlyName", $"Disk {diskNumber}").Trim();
                int busType = GetInt(obj, "BusType", 0);
                string busTypeName = MapBusType(busType);
                PartitionStyle style = MapPartitionStyle(GetInt(obj, "PartitionStyle", 0));
                long sizeBytes = GetLong(obj, "Size", 0);
                bool isBoot = GetBool(obj, "IsBoot");
                bool isSystem = GetBool(obj, "IsSystem");

                string mediaType = mediaTypesByDisk.TryGetValue(diskNumber, out string? mt) ? mt : string.Empty;
                bool isRemovable =
                    (busType == 7 && mediaType.Contains("Removable", StringComparison.OrdinalIgnoreCase)) ||
                    mediaType.Contains("Removable", StringComparison.OrdinalIgnoreCase);

                IReadOnlyList<PartitionInfo> parts = partitionsByDisk.TryGetValue(diskNumber, out var pList)
                    ? pList.OrderBy(p => p.PartitionNumber).ToList()
                    : Array.Empty<PartitionInfo>();

                IReadOnlyList<VolumeInfo> vols = volumesByDisk.TryGetValue(diskNumber, out var vList)
                    ? vList.OrderBy(v => string.IsNullOrEmpty(v.DriveLetter) ? "ZZ" : v.DriveLetter, StringComparer.OrdinalIgnoreCase).ToList()
                    : Array.Empty<VolumeInfo>();

                disks.Add(new DiskInfo(
                    DiskNumber: diskNumber,
                    FriendlyName: friendlyName,
                    BusType: busType,
                    BusTypeName: busTypeName,
                    PartitionStyle: style,
                    SizeBytes: sizeBytes,
                    IsBoot: isBoot,
                    IsSystem: isSystem,
                    IsRemovable: isRemovable,
                    MediaType: mediaType,
                    Partitions: parts,
                    Volumes: vols));
            }
        }
        catch (Exception ex)
        {
            log.Error("DiskInspector", "MSFT_Disk query failed.", ex);
        }

        return disks.OrderBy(d => d.DiskNumber).ToList();
    }

    private async Task<Dictionary<string, string>> GetBitLockerStatusMapAsync(CancellationToken ct)
    {
        var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        bool wmiSucceeded = await Task.Run(() =>
        {
            try
            {
                using var blSearcher = new ManagementObjectSearcher(
                    "root\\cimv2\\Security\\MicrosoftVolumeEncryption",
                    "SELECT DriveLetter, ProtectionStatus, ConversionStatus FROM Win32_EncryptableVolume");

                foreach (ManagementObject obj in blSearcher.Get())
                {
                    string dl = NormalizeDriveLetter(obj["DriveLetter"]);
                    if (string.IsNullOrEmpty(dl)) continue;

                    int prot = GetInt(obj, "ProtectionStatus", -1);
                    int conv = GetInt(obj, "ConversionStatus", -1);

                    string status = (prot, conv) switch
                    {
                        (1, _) => "Protected",
                        (2, _) => "Locked",
                        (0, 1) => "Suspended (Encrypted)",
                        (0, 2) => "Encrypting",
                        (0, 3) => "Decrypting",
                        (0, 0) => "Off",
                        _ => "Unknown"
                    };

                    map[dl] = status;
                }

                return map.Count > 0;
            }
            catch
            {
                return false;
            }
        }, ct).ConfigureAwait(false);

        if (wmiSucceeded)
        {
            return map;
        }

        try
        {
            ProcessResult res = await runner.RunAsync("manage-bde.exe", "-status", useOemCodePage: true, ct: ct).ConfigureAwait(false);
            if (res.ExitCode == 0 && !string.IsNullOrWhiteSpace(res.StandardOutput))
            {
                string? currentDrive = null;
                foreach (string rawLine in res.StandardOutput.Split(new[] { "\r\n", "\n" }, StringSplitOptions.None))
                {
                    string line = rawLine.Trim();
                    Match drvMatch = Regex.Match(line, @"([A-Z]:)\s*$", RegexOptions.IgnoreCase);
                    if (drvMatch.Success && (line.StartsWith("Volume", StringComparison.OrdinalIgnoreCase) || line.Contains("卷")))
                    {
                        currentDrive = drvMatch.Groups[1].Value.ToUpperInvariant();
                        continue;
                    }

                    if (currentDrive is not null &&
                        (line.Contains("Protection Status", StringComparison.OrdinalIgnoreCase) || line.Contains("保护状态")))
                    {
                        bool on = line.Contains("Protection On", StringComparison.OrdinalIgnoreCase) || line.Contains("已启用");
                        bool locked = line.Contains("Locked", StringComparison.OrdinalIgnoreCase) || line.Contains("已锁定");
                        map[currentDrive] = locked ? "Locked" : on ? "Protected" : "Off";
                    }
                }
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            log.Warn("DiskInspector", $"manage-bde fallback skipped: {ex.Message}");
        }

        return map;
    }

    private static string NormalizeDriveLetter(object? raw)
    {
        if (raw is null) return string.Empty;

        if (raw is char ch)
        {
            return char.IsLetter(ch) ? $"{char.ToUpperInvariant(ch)}:" : string.Empty;
        }

        if (raw is ushort u)
        {
            char c = (char)u;
            return char.IsLetter(c) ? $"{char.ToUpperInvariant(c)}:" : string.Empty;
        }

        string s = raw.ToString()?.Trim() ?? string.Empty;
        if (s.Length >= 1 && char.IsLetter(s[0]))
        {
            return $"{char.ToUpperInvariant(s[0])}:";
        }

        return string.Empty;
    }

    private static string NormalizeVolumePath(string path) =>
        path.Trim().TrimEnd('\\').ToLowerInvariant();

    private static string MapBusType(int busType) => busType switch
    {
        0 => "Unknown",
        1 => "SCSI",
        2 => "ATAPI",
        3 => "ATA",
        4 => "1394",
        5 => "SSA",
        6 => "Fibre Channel",
        7 => "USB",
        8 => "RAID",
        9 => "iSCSI",
        10 => "SAS",
        11 => "SATA",
        12 => "SD",
        13 => "MMC",
        14 => "Virtual",
        15 => "FileBackedVirtual",
        16 => "StorageSpaces",
        17 => "NVMe",
        18 => "SCM",
        19 => "UFS",
        _ => $"Bus({busType})"
    };

    private static PartitionStyle MapPartitionStyle(int style) => style switch
    {
        0 => PartitionStyle.Raw,
        1 => PartitionStyle.Mbr,
        2 => PartitionStyle.Gpt,
        _ => PartitionStyle.Unknown
    };

    private static string MapDriveType(int driveType) => driveType switch
    {
        1 => "NoRootDir",
        2 => "Removable",
        3 => "Fixed",
        4 => "Network",
        5 => "CD-ROM",
        6 => "RAM",
        _ => "Unknown"
    };

    private static string ResolvePartitionType(string gptTypeGuid, int mbrType)
    {
        if (!string.IsNullOrWhiteSpace(gptTypeGuid))
        {
            return gptTypeGuid.ToLowerInvariant() switch
            {
                "{c12a7328-f81f-11d2-ba4b-00a0c93ec93b}" => "ESP",
                "{e3c9e316-0b5c-4db8-817d-f92df00215ae}" => "MSR",
                "{ebd0a0a2-b9e5-4433-87c0-68b6b72699c7}" => "Basic",
                "{de94bba4-06d1-4d40-a16a-bfd50179d6ac}" => "Recovery",
                "{5808c8aa-7e8f-42e0-85d2-e1e90434cfb3}" => "LDM Metadata",
                "{af9b60a0-1431-4f62-bc68-3311714a69ad}" => "LDM Data",
                _ => "GPT"
            };
        }

        return mbrType switch
        {
            0x07 => "IFS/NTFS",
            0x0B or 0x0C => "FAT32",
            0x0E or 0x06 => "FAT16",
            0xEF => "ESP (MBR)",
            0x27 => "Recovery",
            > 0 => $"MBR(0x{mbrType:X2})",
            _ => "Unknown"
        };
    }

    private static string GetString(ManagementBaseObject obj, string prop, string fallback)
    {
        try
        {
            return obj[prop]?.ToString() ?? fallback;
        }
        catch
        {
            return fallback;
        }
    }

    private static int GetInt(ManagementBaseObject obj, string prop, int fallback)
    {
        try
        {
            object? val = obj[prop];
            return val is null ? fallback : Convert.ToInt32(val);
        }
        catch
        {
            return fallback;
        }
    }

    private static long GetLong(ManagementBaseObject obj, string prop, long fallback)
    {
        try
        {
            object? val = obj[prop];
            return val is null ? fallback : Convert.ToInt64(val);
        }
        catch
        {
            return fallback;
        }
    }

    private static bool GetBool(ManagementBaseObject obj, string prop)
    {
        try
        {
            object? val = obj[prop];
            return val is not null && Convert.ToBoolean(val);
        }
        catch
        {
            return false;
        }
    }
}
