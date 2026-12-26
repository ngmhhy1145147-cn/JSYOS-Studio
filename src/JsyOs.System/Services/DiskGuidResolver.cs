using System.Runtime.InteropServices;
using System.Text;
using JsyOs.Core.Abstractions;
using JsyOs.Core.Models;
using Microsoft.Win32.SafeHandles;

namespace JsyOs.System.Services;

public sealed class DiskGuidResolver(ILogService log) : IDiskGuidResolver
{
    private const uint GenericRead = 0x80000000;
    private const uint FileShareReadWrite = 0x00000001 | 0x00000002;
    private const uint OpenExisting = 3;
    private const uint IoctlDiskGetDriveLayoutEx = 0x00070050;
    private const uint IoctlVolumeGetVolumeDiskExtents = 0x00560000;

    private const uint PartitionStyleMbr = 0;
    private const uint PartitionStyleGpt = 1;
    private const int ErrorInsufficientBuffer = 122;
    private const int ErrorMoreData = 234;
    private const int MaxIoctlBufferBytes = 16 * 1024 * 1024;

    private static readonly IntPtr InvalidHandleValue = new(-1);

    public Task<IReadOnlyList<DiskPartitionGuidInfo>> GetAllPartitionGuidsAsync(CancellationToken ct = default)
    {
        return Task.Run(() => EnumeratePartitionGuids(ct), ct);
    }

    public async Task<DiskPartitionGuidInfo?> ResolveByDriveLetterAsync(string driveLetterOrRoot, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(driveLetterOrRoot))
        {
            return null;
        }

        string trimmed = driveLetterOrRoot.Trim();
        if (trimmed.Length < 1 || !char.IsLetter(trimmed[0]))
        {
            return null;
        }

        string normalized = $"{char.ToUpperInvariant(trimmed[0])}:";
        IReadOnlyList<DiskPartitionGuidInfo> all = await GetAllPartitionGuidsAsync(ct).ConfigureAwait(false);
        return all.FirstOrDefault(p => string.Equals(p.DriveLetter, normalized, StringComparison.OrdinalIgnoreCase));
    }

    private IReadOnlyList<DiskPartitionGuidInfo> EnumeratePartitionGuids(CancellationToken ct)
    {
        var volumeExtents = EnumerateVolumeExtents(ct);
        var results = new List<DiskPartitionGuidInfo>();

        for (int diskNum = 0; diskNum < 32; diskNum++)
        {
            ct.ThrowIfCancellationRequested();
            string physPath = $@"\\.\PhysicalDrive{diskNum}";

            using SafeFileHandle hDisk = CreateFileW(
                physPath,
                GenericRead,
                FileShareReadWrite,
                IntPtr.Zero,
                OpenExisting,
                0,
                IntPtr.Zero);

            if (hDisk.IsInvalid)
            {
                continue;
            }

            if (!TryDeviceIoControlWithRetry(
                    hDisk,
                    IoctlDiskGetDriveLayoutEx,
                    initialSize: 48 + 128 * 144,
                    out byte[] buffer,
                    out uint bytesReturned,
                    out int err))
            {
                log.Warn("DiskGuidResolver", $"IOCTL_DISK_GET_DRIVE_LAYOUT_EX failed on {physPath} (Win32={err}).");
                continue;
            }

            if (bytesReturned < 48)
            {
                continue;
            }

            uint layoutStyle = BitConverter.ToUInt32(buffer, 0);
            uint partitionCount = BitConverter.ToUInt32(buffer, 4);

            PartitionStyle style = layoutStyle switch
            {
                PartitionStyleGpt => PartitionStyle.Gpt,
                PartitionStyleMbr => PartitionStyle.Mbr,
                _ => PartitionStyle.Raw
            };

            string diskGuid = string.Empty;
            uint mbrSignature = 0;

            if (layoutStyle == PartitionStyleGpt)
            {
                var g = new Guid(buffer.AsSpan(8, 16));
                diskGuid = g.ToString("B").ToLowerInvariant();
            }
            else if (layoutStyle == PartitionStyleMbr)
            {
                mbrSignature = BitConverter.ToUInt32(buffer, 8);
            }

            uint maxFit = (bytesReturned - 48) / 144;
            uint count = Math.Min(partitionCount, maxFit);

            for (int i = 0; i < count; i++)
            {
                int entryOffset = 48 + i * 144;
                uint partStyle = BitConverter.ToUInt32(buffer, entryOffset);
                long startOffset = BitConverter.ToInt64(buffer, entryOffset + 8);
                long partLength = BitConverter.ToInt64(buffer, entryOffset + 16);
                uint partNumber = BitConverter.ToUInt32(buffer, entryOffset + 24);

                if (partLength <= 0)
                {
                    continue;
                }

                if (layoutStyle == PartitionStyleMbr && partNumber == 0)
                {
                    continue;
                }

                string partGuid = string.Empty;
                string gptTypeGuid = string.Empty;
                if (partStyle == PartitionStyleGpt)
                {
                    var ptg = new Guid(buffer.AsSpan(entryOffset + 32, 16));
                    gptTypeGuid = ptg.ToString("B").ToLowerInvariant();
                    var pg = new Guid(buffer.AsSpan(entryOffset + 48, 16));
                    partGuid = pg.ToString("B").ToLowerInvariant();
                }

                VolumeExtentMatch? matchedVol = volumeExtents.FirstOrDefault(
                    v => v.DiskNumber == diskNum && v.StartingOffset == startOffset);

                results.Add(new DiskPartitionGuidInfo(
                    DiskNumber: diskNum,
                    PartitionNumber: (int)partNumber,
                    DriveLetter: matchedVol?.DriveLetter ?? string.Empty,
                    VolumeGuidPath: matchedVol?.VolumeGuidPath ?? string.Empty,
                    PartitionStyle: style,
                    DiskGuid: diskGuid,
                    PartitionGuid: partGuid,
                    MbrSignature: mbrSignature,
                    OffsetBytes: startOffset,
                    SizeBytes: partLength,
                    GptTypeGuid: gptTypeGuid));
            }
        }

        return results;
    }

    private List<VolumeExtentMatch> EnumerateVolumeExtents(CancellationToken ct)
    {
        var matches = new List<VolumeExtentMatch>();
        var sb = new StringBuilder(512);

        IntPtr hFind = FindFirstVolumeW(sb, (uint)sb.Capacity);
        if (hFind == InvalidHandleValue || hFind == IntPtr.Zero)
        {
            return matches;
        }

        try
        {
            do
            {
                ct.ThrowIfCancellationRequested();
                string volGuidPath = sb.ToString();
                string queryPath = volGuidPath.TrimEnd('\\');
                string driveLetter = ResolveDriveLetterFromVolume(volGuidPath);

                using SafeFileHandle hVol = CreateFileW(
                    queryPath,
                    0,
                    FileShareReadWrite,
                    IntPtr.Zero,
                    OpenExisting,
                    0,
                    IntPtr.Zero);

                if (hVol.IsInvalid)
                {
                    continue;
                }

                if (!TryDeviceIoControlWithRetry(
                        hVol,
                        IoctlVolumeGetVolumeDiskExtents,
                        initialSize: 8 + 8 * 24,
                        out byte[] extBuf,
                        out uint bytesReturned,
                        out _) || bytesReturned < 32)
                {
                    continue;
                }

                uint extentCount = BitConverter.ToUInt32(extBuf, 0);
                uint maxExtents = (bytesReturned - 8) / 24;
                uint count = Math.Min(extentCount, maxExtents);

                for (int i = 0; i < count; i++)
                {
                    int off = 8 + i * 24;
                    uint diskNum = BitConverter.ToUInt32(extBuf, off);
                    long startOffset = BitConverter.ToInt64(extBuf, off + 8);

                    matches.Add(new VolumeExtentMatch(
                        VolumeGuidPath: volGuidPath,
                        DriveLetter: driveLetter,
                        DiskNumber: (int)diskNum,
                        StartingOffset: startOffset));
                }
            }
            while (FindNextVolumeW(hFind, sb, (uint)sb.Capacity));
        }
        finally
        {
            FindVolumeClose(hFind);
        }

        return matches;
    }

    private static string ResolveDriveLetterFromVolume(string volumeGuidPath)
    {
        uint needed = 0;
        _ = GetVolumePathNamesForVolumeNameW(volumeGuidPath, null, 0, ref needed);
        if (needed == 0)
        {
            return string.Empty;
        }

        char[] buf = new char[needed];
        if (!GetVolumePathNamesForVolumeNameW(volumeGuidPath, buf, needed, ref needed))
        {
            return string.Empty;
        }

        int idx = 0;
        while (idx < buf.Length && buf[idx] != '\0')
        {
            int end = Array.IndexOf(buf, '\0', idx);
            if (end < 0)
            {
                end = buf.Length;
            }

            string path = new(buf, idx, end - idx);
            if (path.Length >= 2 && char.IsLetter(path[0]) && path[1] == ':')
            {
                return $"{char.ToUpperInvariant(path[0])}:";
            }

            idx = end + 1;
        }

        return string.Empty;
    }

    private static bool TryDeviceIoControlWithRetry(
        SafeFileHandle handle,
        uint ioctlCode,
        int initialSize,
        out byte[] buffer,
        out uint bytesReturned,
        out int lastError)
    {
        int size = Math.Max(64, initialSize);
        for (int attempt = 0; attempt < 6; attempt++)
        {
            buffer = new byte[size];
            if (DeviceIoControl(handle, ioctlCode, IntPtr.Zero, 0, buffer, (uint)buffer.Length, out bytesReturned, IntPtr.Zero))
            {
                lastError = 0;
                return true;
            }

            lastError = Marshal.GetLastWin32Error();
            if (lastError != ErrorMoreData && lastError != ErrorInsufficientBuffer)
            {
                return false;
            }

            if (size >= MaxIoctlBufferBytes)
            {
                return false;
            }

            size = Math.Min(MaxIoctlBufferBytes, size * 2);
        }

        buffer = Array.Empty<byte>();
        bytesReturned = 0;
        lastError = ErrorMoreData;
        return false;
    }

    private sealed record VolumeExtentMatch(string VolumeGuidPath, string DriveLetter, int DiskNumber, long StartingOffset);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern SafeFileHandle CreateFileW(
        string lpFileName,
        uint dwDesiredAccess,
        uint dwShareMode,
        IntPtr lpSecurityAttributes,
        uint dwCreationDisposition,
        uint dwFlagsAndAttributes,
        IntPtr hTemplateFile);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DeviceIoControl(
        SafeFileHandle hDevice,
        uint dwIoControlCode,
        IntPtr lpInBuffer,
        uint nInBufferSize,
        [Out] byte[] lpOutBuffer,
        uint nOutBufferSize,
        out uint lpBytesReturned,
        IntPtr lpOverlapped);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr FindFirstVolumeW(
        [Out] StringBuilder lpszVolumeName,
        uint cchBufferLength);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool FindNextVolumeW(
        IntPtr hFindVolume,
        [Out] StringBuilder lpszVolumeName,
        uint cchBufferLength);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool FindVolumeClose(IntPtr hFindVolume);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetVolumePathNamesForVolumeNameW(
        string lpszVolumeName,
        [Out] char[]? lpszVolumePathNames,
        uint cchBufferLength,
        ref uint lpcchReturnLength);
}
