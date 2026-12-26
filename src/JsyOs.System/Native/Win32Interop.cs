using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Text;
using JsyOs.Core.Models;

namespace JsyOs.System.Native;

public static class Win32Interop
{
    public const string EfiGlobalVariableGuid = "{8BE4DF61-93CA-11D2-AA0D-00E098032B8C}";
    public const string EfiImageSecurityDatabaseGuid = "{D719B2CB-3D3A-4596-A3BC-DAD00E67656F}";

    public const string SeSystemEnvironmentPrivilege = "SeSystemEnvironmentPrivilege";
    public const string SeBackupPrivilege = "SeBackupPrivilege";
    public const string SeRestorePrivilege = "SeRestorePrivilege";

    private const int DwmwaUseImmersiveDarkMode = 20;
    private const int DwmwaWindowCornerPreference = 33;
    private const int DwmwaSystemBackdropType = 38;

    private const int DwmwcpRound = 2;
    private const int DwmsbtNone = 1;
    private const int DwmsbtMainWindowMica = 2;

    private const uint TokenAdjustPrivileges = 0x0020;
    private const uint TokenQuery = 0x0008;
    private const uint SePrivilegeEnabled = 0x00000002;
    private const int ErrorInsufficientBuffer = 122;
    private const int ErrorInvalidFunction = 1;
    private const int ErrorEnvVarNotFound = 203;

    public static void EnableDwmWindowEffects(IntPtr hwnd, bool darkTheme, bool useMica)
    {
        if (hwnd == IntPtr.Zero)
        {
            return;
        }

        try
        {
            int darkValue = darkTheme ? 1 : 0;
            _ = DwmSetWindowAttribute(hwnd, DwmwaUseImmersiveDarkMode, ref darkValue, sizeof(int));

            int cornerPreference = DwmwcpRound;
            _ = DwmSetWindowAttribute(hwnd, DwmwaWindowCornerPreference, ref cornerPreference, sizeof(int));

            int backdropType = useMica ? DwmsbtMainWindowMica : DwmsbtNone;
            _ = DwmSetWindowAttribute(hwnd, DwmwaSystemBackdropType, ref backdropType, sizeof(int));
        }
        catch
        {
            // Ignore on downlevel OS builds where DWM attributes are unavailable.
        }
    }

    public static bool IsAdministrator()
    {
        using var identity = WindowsIdentity.GetCurrent();
        var principal = new WindowsPrincipal(identity);
        return principal.IsInRole(WindowsBuiltInRole.Administrator);
    }

    public static bool EnablePrivilege(string privilegeName)
    {
        if (string.IsNullOrWhiteSpace(privilegeName))
        {
            return false;
        }

        if (!OpenProcessToken(GetCurrentProcess(), TokenAdjustPrivileges | TokenQuery, out IntPtr tokenHandle))
        {
            return false;
        }

        try
        {
            if (!LookupPrivilegeValueW(null, privilegeName, out LUID luid))
            {
                return false;
            }

            var tp = new TOKEN_PRIVILEGES
            {
                PrivilegeCount = 1,
                Luid = luid,
                Attributes = SePrivilegeEnabled
            };

            if (!AdjustTokenPrivileges(tokenHandle, false, ref tp, Marshal.SizeOf<TOKEN_PRIVILEGES>(), IntPtr.Zero, IntPtr.Zero))
            {
                return false;
            }

            return Marshal.GetLastWin32Error() == 0;
        }
        finally
        {
            CloseHandle(tokenHandle);
        }
    }

    public static FirmwareMode GetFirmwareMode()
    {
        if (GetFirmwareType(out uint firmwareType))
        {
            if (firmwareType == 2) return FirmwareMode.Uefi;
            if (firmwareType == 1) return FirmwareMode.LegacyBios;
        }

        byte[] probe = new byte[4];
        _ = GetFirmwareEnvironmentVariableW(string.Empty, "{00000000-0000-0000-0000-000000000000}", probe, (uint)probe.Length);
        int err = Marshal.GetLastWin32Error();
        if (err == ErrorInvalidFunction)
        {
            return FirmwareMode.LegacyBios;
        }

        if (err == ErrorEnvVarNotFound || err == 0)
        {
            return FirmwareMode.Uefi;
        }

        return FirmwareMode.Unknown;
    }

    public static byte[]? ReadFirmwareVariable(string variableName, string namespaceGuid, out int lastWin32Error)
    {
        _ = EnablePrivilege(SeSystemEnvironmentPrivilege);

        uint bufferSize = 4096;
        for (int attempt = 0; attempt < 6; attempt++)
        {
            byte[] buffer = new byte[bufferSize];
            uint read = GetFirmwareEnvironmentVariableW(variableName, namespaceGuid, buffer, bufferSize);
            lastWin32Error = Marshal.GetLastWin32Error();
            if (read > 0)
            {
                var exact = new byte[read];
                Buffer.BlockCopy(buffer, 0, exact, 0, (int)read);
                return exact;
            }

            if (lastWin32Error == ErrorInsufficientBuffer)
            {
                bufferSize *= 4;
                continue;
            }

            return null;
        }

        lastWin32Error = ErrorInsufficientBuffer;
        return null;
    }

    public static bool? GetSecureBootEnabled()
    {
        byte[]? data = ReadFirmwareVariable("SecureBoot", EfiGlobalVariableGuid, out _);
        if (data is null || data.Length == 0)
        {
            return null;
        }

        return data[0] != 0;
    }

    public static (bool Ca2011InDb, bool Ca2023InDb, bool Ca2011RevokedInDbx) InspectEfiCertificates()
    {
        byte[]? db = ReadFirmwareVariable("db", EfiImageSecurityDatabaseGuid, out _);
        byte[]? dbx = ReadFirmwareVariable("dbx", EfiImageSecurityDatabaseGuid, out _);

        bool ca2011InDb = ContainsAsciiOrUtf16(db, "Microsoft Windows Production PCA 2011");
        bool ca2023InDb = ContainsAsciiOrUtf16(db, "Windows UEFI CA 2023");
        bool ca2011RevokedInDbx = ContainsAsciiOrUtf16(dbx, "Microsoft Windows Production PCA 2011");

        return (ca2011InDb, ca2023InDb, ca2011RevokedInDbx);
    }

    public static long GetTotalPhysicalMemoryBytes()
    {
        var status = new MEMORYSTATUSEX { dwLength = (uint)Marshal.SizeOf<MEMORYSTATUSEX>() };
        if (GlobalMemoryStatusEx(ref status))
        {
            return (long)status.ullTotalPhys;
        }

        return 0;
    }

    internal static bool ContainsAsciiOrUtf16(byte[]? blob, string needle)
    {
        if (blob is null || blob.Length == 0 || string.IsNullOrEmpty(needle))
        {
            return false;
        }

        byte[] ascii = Encoding.ASCII.GetBytes(needle);
        if (blob.AsSpan().IndexOf(ascii) >= 0)
        {
            return true;
        }

        byte[] utf16 = Encoding.Unicode.GetBytes(needle);
        return blob.AsSpan().IndexOf(utf16) >= 0;
    }

    [DllImport("dwmapi.dll", PreserveSig = true)]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int attrValue, int attrSize);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetFirmwareType(out uint firmwareType);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    public static extern uint GetFirmwareEnvironmentVariableW(
        string lpName,
        string lpGuid,
        [Out] byte[] pBuffer,
        uint nSize);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool GlobalMemoryStatusEx(ref MEMORYSTATUSEX lpBuffer);

    [DllImport("kernel32.dll")]
    private static extern IntPtr GetCurrentProcess();

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CloseHandle(IntPtr hObject);

    [DllImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool OpenProcessToken(IntPtr processHandle, uint desiredAccess, out IntPtr tokenHandle);

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool LookupPrivilegeValueW(string? lpSystemName, string lpName, out LUID lpLuid);

    [DllImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool AdjustTokenPrivileges(
        IntPtr tokenHandle,
        [MarshalAs(UnmanagedType.Bool)] bool disableAllPrivileges,
        ref TOKEN_PRIVILEGES newState,
        int bufferLength,
        IntPtr previousState,
        IntPtr returnLength);

    [StructLayout(LayoutKind.Sequential)]
    public struct MEMORYSTATUSEX
    {
        public uint dwLength;
        public uint dwMemoryLoad;
        public ulong ullTotalPhys;
        public ulong ullAvailPhys;
        public ulong ullTotalPageFile;
        public ulong ullAvailPageFile;
        public ulong ullTotalVirtual;
        public ulong ullAvailVirtual;
        public ulong ullAvailExtendedVirtual;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct LUID
    {
        public uint LowPart;
        public int HighPart;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct TOKEN_PRIVILEGES
    {
        public uint PrivilegeCount;
        public LUID Luid;
        public uint Attributes;
    }
}
