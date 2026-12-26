using System.Text;
using JsyOs.Core.Abstractions;
using JsyOs.Core.Models;

namespace JsyOs.System.Services;

public sealed class OfflineWindowsPatcher(IProcessRunner runner, ILogService log) : IOfflineWindowsPatcher
{
    public async Task<OperationResult> ExportWifiProfilesAsync(
        string destinationDir,
        bool dryRun,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(destinationDir) || ContainsUnsafeCliChars(destinationDir))
        {
            return new OperationResult(false, "WiFi 配置导出目录无效或包含非法字符。", Array.Empty<string>(), Array.Empty<string>(), "InvalidWifiExportDir");
        }

        string fullDest = Path.GetFullPath(destinationDir.Trim()).TrimEnd('\\', '/');
        string netshArgs = $"wlan export profile key=clear folder=\"{fullDest}\"";

        if (dryRun)
        {
            return new OperationResult(
                true,
                $"[Dry-Run] 已规划导出 WiFi 配置到 {fullDest}。",
                new[] { $"netsh.exe {netshArgs}" },
                Array.Empty<string>());
        }

        Directory.CreateDirectory(fullDest);
        var executed = new List<string>();
        var artifacts = new List<string>();

        log.Info("OfflineWindowsPatcher", $"Exporting WiFi profiles: netsh.exe {netshArgs}");
        ProcessResult res = await runner.RunAsync("netsh.exe", netshArgs, useOemCodePage: true, ct: ct).ConfigureAwait(false);
        executed.Add($"netsh.exe {netshArgs}");

        string[] xmlFiles = Directory.Exists(fullDest)
            ? Directory.GetFiles(fullDest, "*.xml", SearchOption.TopDirectoryOnly)
            : Array.Empty<string>();

        if (res.ExitCode != 0 && xmlFiles.Length == 0)
        {
            string combined = $"{res.StandardOutput}\n{res.StandardError}".Trim();
            log.Warn("OfflineWindowsPatcher", $"netsh wlan export returned {res.ExitCode}: {combined}");
            return new OperationResult(
                true,
                "未检测到无线网卡或已保存的 WiFi 配置，已跳过 WiFi 备份。",
                executed,
                artifacts);
        }

        artifacts.Add(fullDest);
        artifacts.AddRange(xmlFiles);

        return new OperationResult(
            true,
            $"已导出 {xmlFiles.Length} 个 WiFi 配置文件到 {fullDest}。",
            executed,
            artifacts);
    }

    public async Task<OperationResult> ApplyOfflinePatchesAsync(
        OfflineOobePatchRequest request,
        bool dryRun,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);

        if (string.IsNullOrWhiteSpace(request.TargetWindowsRoot) || ContainsUnsafeCliChars(request.TargetWindowsRoot))
        {
            return new OperationResult(false, "离线目标 Windows 根目录无效或包含非法字符。", Array.Empty<string>(), Array.Empty<string>(), "InvalidTargetRoot");
        }

        string targetRoot = Path.GetFullPath(request.TargetWindowsRoot.Trim());
        if (!targetRoot.EndsWith('\\'))
        {
            targetRoot += "\\";
        }

        if (IsLiveRunningSystemDrive(targetRoot) && !IsRunningInWinPe())
        {
            string blocked = $"安全拦截: 禁止对当前正在运行的系统盘 {targetRoot} 执行离线注册表修补。";
            return new OperationResult(false, blocked, Array.Empty<string>(), Array.Empty<string>(), blocked);
        }

        UnattendOptions opts = request.Unattend ?? new UnattendOptions();
        string pantherDir = Path.Combine(targetRoot, "Windows", "Panther");
        string unattendPath = Path.Combine(pantherDir, "unattend.xml");

        string swHivePath = Path.Combine(targetRoot, "Windows", "System32", "config", "SOFTWARE");
        string sysHivePath = Path.Combine(targetRoot, "Windows", "System32", "config", "SYSTEM");
        string ntUserHivePath = Path.Combine(targetRoot, "Users", "Default", "NTUSER.DAT");

        bool skipOobe = opts.SkipOobeStraightToDesktop || (opts.SkipMicrosoftAccountAndForceLocalAdmin && opts.AutoLogonAdmin);
        bool bypassNro = skipOobe || opts.SkipMicrosoftAccountAndForceLocalAdmin;
        bool needSoftwareHive = bypassNro || skipOobe || opts.DisableTelemetry || opts.RemoveBloatware || opts.DisableDefender;
        bool needSystemHive = opts.BypassWin11Requirements;
        bool needDefaultUserHive = opts.ClassicContextMenu;

        var executed = new List<string>();
        var artifacts = new List<string>();

        if (dryRun)
        {
            executed.Add($"Write-File \"{unattendPath}\"");
            if (!string.IsNullOrWhiteSpace(request.WifiProfilesDirectory))
            {
                executed.Add($"Copy-WifiProfiles \"{request.WifiProfilesDirectory}\" -> \"{Path.Combine(targetRoot, "Windows", "Temp", "JsyOsWifiProfiles")}\"");
            }
            if (needSoftwareHive)
            {
                executed.Add($"reg.exe load HKLM\\JSYOS_OFFLINE_SW \"{swHivePath}\" ... reg.exe unload");
            }
            if (needSystemHive)
            {
                executed.Add($"reg.exe load HKLM\\JSYOS_OFFLINE_SYS \"{sysHivePath}\" ... reg.exe unload");
            }
            if (needDefaultUserHive)
            {
                executed.Add($"reg.exe load HKLM\\JSYOS_OFFLINE_DEFUSER \"{ntUserHivePath}\" ... reg.exe unload");
            }

            return new OperationResult(
                true,
                $"[Dry-Run] 已规划写入 unattend.xml 及离线注册表修补 ({targetRoot})。",
                executed,
                Array.Empty<string>());
        }

        if (!Directory.Exists(targetRoot))
        {
            return new OperationResult(false, $"离线目标目录不存在: {targetRoot}", executed, artifacts, "TargetRootNotFound");
        }

        Directory.CreateDirectory(pantherDir);
        string unattendXml = UnattendGenerator.Generate(opts);
        await File.WriteAllTextAsync(unattendPath, unattendXml, new UTF8Encoding(false), ct).ConfigureAwait(false);
        executed.Add($"Write-File \"{unattendPath}\"");
        artifacts.Add(unattendPath);

        if (!string.IsNullOrWhiteSpace(request.WifiProfilesDirectory) && Directory.Exists(request.WifiProfilesDirectory))
        {
            string wifiDestDir = Path.Combine(targetRoot, "Windows", "Temp", "JsyOsWifiProfiles");
            Directory.CreateDirectory(wifiDestDir);
            int copiedCount = 0;
            foreach (string xmlFile in Directory.EnumerateFiles(request.WifiProfilesDirectory, "*.xml", SearchOption.TopDirectoryOnly))
            {
                ct.ThrowIfCancellationRequested();
                string destFile = Path.Combine(wifiDestDir, Path.GetFileName(xmlFile));
                File.Copy(xmlFile, destFile, overwrite: true);
                artifacts.Add(destFile);
                copiedCount++;
            }

            if (copiedCount > 0)
            {
                executed.Add($"Copy {copiedCount} WiFi profile(s) -> \"{wifiDestDir}\"");
            }
        }

        string runId = Guid.NewGuid().ToString("N")[..8].ToUpperInvariant();

        if (needSoftwareHive && File.Exists(swHivePath))
        {
            var swAdds = new List<string>();
            if (bypassNro)
            {
                swAdds.Add(@"Microsoft\Windows\CurrentVersion\OOBE /v BypassNRO /t REG_DWORD /d 1 /f");
            }
            if (skipOobe)
            {
                swAdds.Add(@"Policies\Microsoft\Windows\OOBE /v DisablePrivacyExperience /t REG_DWORD /d 1 /f");
                swAdds.Add(@"Microsoft\Windows\CurrentVersion\Policies\System /v EnableFirstLogonAnimation /t REG_DWORD /d 0 /f");
            }
            if (opts.DisableTelemetry)
            {
                swAdds.Add(@"Policies\Microsoft\Windows\DataCollection /v AllowTelemetry /t REG_DWORD /d 0 /f");
            }
            if (opts.RemoveBloatware)
            {
                swAdds.Add(@"Policies\Microsoft\Windows\CloudContent /v DisableWindowsConsumerFeatures /t REG_DWORD /d 1 /f");
            }
            if (opts.DisableDefender)
            {
                swAdds.Add(@"""Policies\Microsoft\Windows Defender"" /v DisableAntiSpyware /t REG_DWORD /d 1 /f");
                swAdds.Add(@"""Policies\Microsoft\Windows Defender\Spynet"" /v SpynetReporting /t REG_DWORD /d 0 /f");
                swAdds.Add(@"""Policies\Microsoft\Windows Defender\Spynet"" /v SubmitSamplesConsent /t REG_DWORD /d 2 /f");
            }

            OperationResult swRes = await PatchHiveAsync(
                swHivePath,
                $"JSYOS_OFFLINE_SW_{runId}",
                swAdds,
                executed,
                ct).ConfigureAwait(false);
            if (!swRes.Success)
            {
                return swRes;
            }
        }

        if (needSystemHive && File.Exists(sysHivePath))
        {
            var sysAdds = new List<string>
            {
                @"Setup\LabConfig /v BypassTPMCheck /t REG_DWORD /d 1 /f",
                @"Setup\LabConfig /v BypassRAMCheck /t REG_DWORD /d 1 /f",
                @"Setup\LabConfig /v BypassSecureBootCheck /t REG_DWORD /d 1 /f",
                @"Setup\LabConfig /v BypassCPUCheck /t REG_DWORD /d 1 /f",
                @"Setup\LabConfig /v BypassStorageCheck /t REG_DWORD /d 1 /f",
                @"Setup\MoSetup /v AllowUpgradesWithUnsupportedTPMOrCPU /t REG_DWORD /d 1 /f"
            };

            OperationResult sysRes = await PatchHiveAsync(
                sysHivePath,
                $"JSYOS_OFFLINE_SYS_{runId}",
                sysAdds,
                executed,
                ct).ConfigureAwait(false);
            if (!sysRes.Success)
            {
                return sysRes;
            }
        }

        if (needDefaultUserHive && File.Exists(ntUserHivePath))
        {
            var usrAdds = new List<string>
            {
                @"Software\Classes\CLSID\{86ca1aa0-34aa-4e8b-a509-50c905bae2a2}\InprocServer32 /ve /t REG_SZ /d """" /f"
            };

            OperationResult usrRes = await PatchHiveAsync(
                ntUserHivePath,
                $"JSYOS_OFFLINE_DEFUSER_{runId}",
                usrAdds,
                executed,
                ct).ConfigureAwait(false);
            if (!usrRes.Success)
            {
                return usrRes;
            }
        }

        return new OperationResult(
            true,
            $"已完成离线系统应答文件与注册表配置写入 ({targetRoot})。",
            executed,
            artifacts);
    }

    private async Task<OperationResult> PatchHiveAsync(
        string hiveFilePath,
        string mountKeyName,
        IReadOnlyList<string> relativeAddCommands,
        List<string> executed,
        CancellationToken ct)
    {
        if (relativeAddCommands.Count == 0)
        {
            return new OperationResult(true, "No hive keys requested.", executed, Array.Empty<string>());
        }

        string rootKey = $@"HKLM\{mountKeyName}";
        string loadArgs = $"load {rootKey} \"{hiveFilePath}\"";
        ProcessResult loadRes = await runner.RunAsync("reg.exe", loadArgs, useOemCodePage: true, ct: ct).ConfigureAwait(false);
        executed.Add($"reg.exe {loadArgs}");

        if (loadRes.ExitCode != 0)
        {
            string detail = string.IsNullOrWhiteSpace(loadRes.StandardError) ? loadRes.StandardOutput : loadRes.StandardError;
            return new OperationResult(false, $"加载离线注册表配置单元失败: {hiveFilePath}", executed, Array.Empty<string>(), detail.Trim());
        }

        try
        {
            foreach (string relCmd in relativeAddCommands)
            {
                ct.ThrowIfCancellationRequested();
                string fullAddArgs = BuildRegAddArgs(rootKey, relCmd);
                ProcessResult addRes = await runner.RunAsync("reg.exe", fullAddArgs, useOemCodePage: true, ct: ct).ConfigureAwait(false);
                executed.Add($"reg.exe {fullAddArgs}");

                if (addRes.ExitCode != 0)
                {
                    string detail = string.IsNullOrWhiteSpace(addRes.StandardError) ? addRes.StandardOutput : addRes.StandardError;
                    return new OperationResult(false, $"写入离线注册表项失败: {fullAddArgs}", executed, Array.Empty<string>(), detail.Trim());
                }
            }

            return new OperationResult(true, $"Updated hive {hiveFilePath}", executed, Array.Empty<string>());
        }
        finally
        {
            string unloadArgs = $"unload {rootKey}";
            for (int attempt = 0; attempt < 3; attempt++)
            {
                try
                {
                    ProcessResult unloadRes = await runner.RunAsync("reg.exe", unloadArgs, useOemCodePage: true, ct: CancellationToken.None).ConfigureAwait(false);
                    executed.Add($"reg.exe {unloadArgs}");
                    if (unloadRes.ExitCode == 0)
                    {
                        break;
                    }
                }
                catch (Exception ex)
                {
                    log.Warn("OfflineWindowsPatcher", $"reg unload attempt {attempt + 1} failed for {rootKey}: {ex.Message}");
                }

                await Task.Delay(150, CancellationToken.None).ConfigureAwait(false);
            }
        }
    }

    private static string BuildRegAddArgs(string rootKey, string relCmd)
    {
        if (relCmd.StartsWith('"'))
        {
            int secondQuote = relCmd.IndexOf('"', 1);
            if (secondQuote > 1)
            {
                string subPath = relCmd[1..secondQuote];
                string rest = relCmd[(secondQuote + 1)..];
                return $"add \"{rootKey}\\{subPath}\"{rest}";
            }
        }

        int space = relCmd.IndexOf(' ');
        if (space > 0)
        {
            string subPath = relCmd[..space];
            string rest = relCmd[space..];
            return $"add \"{rootKey}\\{subPath}\"{rest}";
        }

        return $"add \"{rootKey}\\{relCmd}\"";
    }

    private static bool IsLiveRunningSystemDrive(string targetRoot)
    {
        string? sysRoot = Path.GetPathRoot(Environment.SystemDirectory);
        string? tgtRoot = Path.GetPathRoot(targetRoot);
        return !string.IsNullOrEmpty(sysRoot) && !string.IsNullOrEmpty(tgtRoot) &&
               string.Equals(sysRoot.TrimEnd('\\'), tgtRoot.TrimEnd('\\'), StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsRunningInWinPe() =>
        File.Exists(@"X:\Windows\System32\wpeutil.exe");

    private static bool ContainsUnsafeCliChars(string value) =>
        value.IndexOfAny(new[] { '"', '\r', '\n', '\0' }) >= 0;
}
