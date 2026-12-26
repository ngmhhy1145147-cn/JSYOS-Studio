using System.Management;
using System.Net.NetworkInformation;
using System.Runtime.InteropServices;
using JsyOs.Core.Abstractions;
using JsyOs.Core.Models;
using JsyOs.System.Native;

namespace JsyOs.System.Services;

public sealed class HardwareInspector(IProcessRunner runner, ILogService log) : IHardwareInspector
{
    public async Task<SystemOverview> InspectAsync(CancellationToken ct = default)
    {
        log.Info("HardwareInspector", "Starting hardware and firmware inspection.");

        SystemOverview overview = await Task.Run(() => InspectWmiAndFirmware(ct), ct).ConfigureAwait(false);

        // Enrich warnings with BCD orphaned-entry check using runner.
        var warnings = new List<string>(overview.Warnings);
        try
        {
            ProcessResult bcdResult = await runner.RunAsync("bcdedit.exe", "/enum all", useOemCodePage: true, ct: ct).ConfigureAwait(false);
            if (bcdResult.ExitCode == 0 && !string.IsNullOrWhiteSpace(bcdResult.StandardOutput))
            {
                BcdStoreSnapshot snapshot = BcdService.ParseBcdEnumOutput(bcdResult.StandardOutput, null);
                foreach (BcdEntry entry in snapshot.Entries)
                {
                    if (entry.IsWinPe && !entry.AssetExistsOnDisk && !string.IsNullOrWhiteSpace(entry.ReferencedAssetPath))
                    {
                        warnings.Add($"失效的 WinPE BCD 引导项 {entry.Identifier} ({entry.Description}) 指向不存在的文件: {entry.ReferencedAssetPath}");
                    }
                }
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            log.Warn("HardwareInspector", $"BCD quick-check skipped: {ex.Message}");
        }

        return overview with { Warnings = warnings };
    }

    private SystemOverview InspectWmiAndFirmware(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();

        string osName = Environment.OSVersion.VersionString;
        string osVersion = Environment.OSVersion.Version.ToString();
        string buildNumber = Environment.OSVersion.Version.Build.ToString();
        string architecture = RuntimeInformation.OSArchitecture.ToString();
        string systemDrive = Path.GetPathRoot(Environment.SystemDirectory)?.TrimEnd('\\') ?? "C:";

        try
        {
            using var osSearcher = new ManagementObjectSearcher("root\\cimv2", "SELECT Caption, Version, BuildNumber, OSArchitecture, SystemDrive FROM Win32_OperatingSystem");
            foreach (ManagementObject obj in osSearcher.Get())
            {
                osName = GetString(obj, "Caption", osName);
                osVersion = GetString(obj, "Version", osVersion);
                buildNumber = GetString(obj, "BuildNumber", buildNumber);
                architecture = GetString(obj, "OSArchitecture", architecture);
                systemDrive = GetString(obj, "SystemDrive", systemDrive);
                break;
            }
        }
        catch (Exception ex)
        {
            log.Warn("HardwareInspector", $"Win32_OperatingSystem query failed: {ex.Message}");
        }

        string cpuName = "Unknown CPU";
        int cpuCores = 0;
        int cpuLogical = Environment.ProcessorCount;
        try
        {
            using var cpuSearcher = new ManagementObjectSearcher("root\\cimv2", "SELECT Name, NumberOfCores, NumberOfLogicalProcessors FROM Win32_Processor");
            int totalCores = 0;
            int totalLogical = 0;
            foreach (ManagementObject obj in cpuSearcher.Get())
            {
                if (cpuName == "Unknown CPU")
                {
                    cpuName = GetString(obj, "Name", cpuName).Trim();
                }

                totalCores += GetInt(obj, "NumberOfCores");
                totalLogical += GetInt(obj, "NumberOfLogicalProcessors");
            }

            if (totalCores > 0) cpuCores = totalCores;
            if (totalLogical > 0) cpuLogical = totalLogical;
        }
        catch (Exception ex)
        {
            log.Warn("HardwareInspector", $"Win32_Processor query failed: {ex.Message}");
        }

        long totalRamBytes = Win32Interop.GetTotalPhysicalMemoryBytes();

        string motherboard = "Unknown Motherboard";
        try
        {
            using var mbSearcher = new ManagementObjectSearcher("root\\cimv2", "SELECT Manufacturer, Product FROM Win32_BaseBoard");
            foreach (ManagementObject obj in mbSearcher.Get())
            {
                string mfg = GetString(obj, "Manufacturer", string.Empty).Trim();
                string prod = GetString(obj, "Product", string.Empty).Trim();
                motherboard = string.Join(" ", new[] { mfg, prod }.Where(s => !string.IsNullOrWhiteSpace(s)));
                if (string.IsNullOrWhiteSpace(motherboard))
                {
                    motherboard = "Unknown Motherboard";
                }
                break;
            }
        }
        catch (Exception ex)
        {
            log.Warn("HardwareInspector", $"Win32_BaseBoard query failed: {ex.Message}");
        }

        var gpus = new List<string>();
        try
        {
            using var gpuSearcher = new ManagementObjectSearcher("root\\cimv2", "SELECT Name FROM Win32_VideoController");
            foreach (ManagementObject obj in gpuSearcher.Get())
            {
                string name = GetString(obj, "Name", string.Empty).Trim();
                if (!string.IsNullOrWhiteSpace(name))
                {
                    gpus.Add(name);
                }
            }
        }
        catch (Exception ex)
        {
            log.Warn("HardwareInspector", $"Win32_VideoController query failed: {ex.Message}");
        }

        string activeNic = "None";
        try
        {
            using var nicSearcher = new ManagementObjectSearcher("root\\cimv2", "SELECT Name, Description, NetConnectionStatus FROM Win32_NetworkAdapter WHERE NetConnectionStatus = 2");
            foreach (ManagementObject obj in nicSearcher.Get())
            {
                activeNic = GetString(obj, "Description", GetString(obj, "Name", "Connected Adapter")).Trim();
                break;
            }
        }
        catch (Exception ex)
        {
            log.Warn("HardwareInspector", $"Win32_NetworkAdapter query failed: {ex.Message}");
        }

        bool networkConnected = NetworkInterface.GetIsNetworkAvailable();

        bool tpmPresent = false;
        bool tpmReady = false;
        string tpmVersion = "N/A";
        try
        {
            using var tpmSearcher = new ManagementObjectSearcher("root\\cimv2\\security\\microsofttpm", "SELECT IsEnabled_InitialValue, IsActivated_InitialValue, IsOwned_InitialValue, SpecVersion, ManufacturerVersion, ManufacturerIdTxt FROM Win32_Tpm");
            foreach (ManagementObject obj in tpmSearcher.Get())
            {
                tpmPresent = true;
                bool enabled = GetBool(obj, "IsEnabled_InitialValue");
                bool activated = GetBool(obj, "IsActivated_InitialValue");
                bool owned = GetBool(obj, "IsOwned_InitialValue");
                tpmReady = enabled && activated && owned;

                string spec = GetString(obj, "SpecVersion", string.Empty).Trim();
                string mfgTxt = GetString(obj, "ManufacturerIdTxt", string.Empty).Trim();
                string mfgVer = GetString(obj, "ManufacturerVersion", string.Empty).Trim();
                string shortSpec = spec.Split(',').FirstOrDefault()?.Trim() ?? spec;
                tpmVersion = string.IsNullOrWhiteSpace(mfgTxt)
                    ? shortSpec
                    : $"{shortSpec} ({mfgTxt} {mfgVer})".Trim();
                break;
            }
        }
        catch (Exception ex)
        {
            log.Warn("HardwareInspector", $"Win32_Tpm query failed: {ex.Message}");
        }

        FirmwareMode firmwareMode = Win32Interop.GetFirmwareMode();
        bool? secureBootEnabled = firmwareMode == FirmwareMode.Uefi ? Win32Interop.GetSecureBootEnabled() : null;
        (bool ca2011InDb, bool ca2023InDb, bool ca2011RevokedInDbx) =
            firmwareMode == FirmwareMode.Uefi ? Win32Interop.InspectEfiCertificates() : (false, false, false);

        var warnings = new List<string>();
        if (firmwareMode == FirmwareMode.Uefi && secureBootEnabled == false)
        {
            warnings.Add("UEFI Secure Boot 当前处于关闭状态（启动第三方 WinPE 时通常需保持关闭，正式运行 Windows 11 建议评估开启）。");
        }

        if (firmwareMode == FirmwareMode.Uefi && !ca2023InDb)
        {
            warnings.Add("UEFI db 变量中未检测到 Windows UEFI CA 2023 证书，建议更新主板 BIOS 或安装 2023 CA 引导更新。");
        }

        if (ca2011RevokedInDbx && !ca2023InDb)
        {
            warnings.Add("UEFI dbx 已吊销 PCA 2011 证书且缺少 CA 2023，旧版引导镜像可能无法通过安全启动验证。");
        }

        if (!tpmPresent || !tpmReady)
        {
            warnings.Add("TPM 2.0 未检测到或尚未就绪，Windows 11 原版安装检查可能受阻。");
        }

        if (!networkConnected)
        {
            warnings.Add("当前未检测到可用网络连接，在线系统目录和镜像下载功能暂不可用。");
        }

        try
        {
            var sysDriveInfo = new DriveInfo(systemDrive.TrimEnd('\\') + "\\");
            if (sysDriveInfo.IsReady && sysDriveInfo.AvailableFreeSpace < 12L * 1024 * 1024 * 1024)
            {
                double freeGb = sysDriveInfo.AvailableFreeSpace / (1024.0 * 1024.0 * 1024.0);
                warnings.Add($"系统盘 {systemDrive} 剩余空间偏低（仅 {freeGb:F1} GB），请勿将临时文件或系统备份存放在系统盘。");
            }
        }
        catch
        {
            // Ignore DriveInfo error.
        }

        return new SystemOverview(
            OsName: osName,
            OsVersion: osVersion,
            BuildNumber: buildNumber,
            Architecture: architecture,
            SystemDrive: systemDrive,
            FirmwareMode: firmwareMode,
            SecureBootEnabled: secureBootEnabled,
            TpmPresent: tpmPresent,
            TpmReady: tpmReady,
            TpmVersion: tpmVersion,
            EfiCa2011InDb: ca2011InDb,
            EfiCa2023InDb: ca2023InDb,
            EfiCa2011RevokedInDbx: ca2011RevokedInDbx,
            CpuName: cpuName,
            CpuCores: cpuCores,
            CpuLogicalProcessors: cpuLogical,
            TotalRamBytes: totalRamBytes,
            MotherboardModel: motherboard,
            GpuNames: gpus,
            ActiveNicDescription: activeNic,
            NetworkConnected: networkConnected,
            Warnings: warnings);
    }

    private static string GetString(ManagementBaseObject obj, string prop, string fallback)
    {
        try
        {
            object? val = obj[prop];
            return val?.ToString() ?? fallback;
        }
        catch
        {
            return fallback;
        }
    }

    private static int GetInt(ManagementBaseObject obj, string prop)
    {
        try
        {
            object? val = obj[prop];
            return val is null ? 0 : Convert.ToInt32(val);
        }
        catch
        {
            return 0;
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
