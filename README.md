# JSYOS Studio

A clean-room Windows desktop utility for one-click OS deployment, WinPE boot provisioning, driver backup/restore, system imaging, bootable USB media creation, VHDX dual-boot, and user data backup. Built with **.NET 8 WPF (`win-x64`)** and a zero-dependency **Win32/Win64 C++20 native dual-mode PE executor (`JsyOsPeAgent.exe`)**.

---

## Key Capabilities

### 1. 天喵-Style Simple / Auto Mode (`AppMode.Auto`) & Full Mode (`AppMode.Full`)
- **System & Boot Summary Banner**: Displays live OS edition/build, CPU/RAM/GPU hardware summary, UEFI/Legacy BIOS & Secure Boot status, TPM readiness, `SystemDrive` free space, and custom WinPE readiness at a glance, with a one-click switch to **Full Expert Mode**.
- **Four Hero One-Click Workspaces**:
  - **「一键重装系统」**: Online official Microsoft resolution or local `.iso`/`.wim`/`.esd` deployment with plain-language toggle switches, automatic active-`SystemDrive` WinPE offline handoff, and backend SHA-256 confirmation-token gating.
  - **「一键进入PE」**: Builds or reuses custom WinPE with embedded `JsyOsPeAgent.exe`, writes a safe BCD rollback + one-time `/bootsequence`, and reboots straight into the WinPE GUI.
  - **「一键恢复/备份驱动」**: Exports all third-party `.inf` drivers before reinstalling and restores/injects them afterward.
  - **「备份与还原」**: Quick system WIM capture/restore (`.wim`/`.esd`/`.gho`), SHA-256 verified personal data backup (Documents, Desktop, Favorites), and shortcuts to USB / Full Mode tools.
- **Official Microsoft Online Image Resolution**: Resolves official Microsoft ESD/ISO/UUP download links (`OnlineImageResolver`, `MctProductsXmlResolver`, `MicrosoftIsoApiResolver`, `UupDumpResolver`, custom JSON subscriptions, and 2-second mirror speed probing) and downloads directly to the off-`C:` workspace via multi-range resumable transfer or `aria2c`.
- **4 Selectable Desktop Utility Styles**: `Light`, `Dark`, `CompactClassic`, and `HighContrastGraphite`.

### 2. True One-Click WinPE (`IOneClickWinPeService`) & Native Dual-Mode `JsyOsPeAgent.exe`
- **Automatic WinPE Derivation & Lossless Patching (`IWinPeAcquisitionService` / `IWinPePatcherService`)**: Automatically locates or derives clean WinPE from local `Winre.wim`, Windows ADK `winpe.wim`, or local WIM assets (`WEPE64.WIM`, `jsy11pe.wim`, etc.), and injects `JsyOsPeAgent.exe` plus GUID-pinned `pe_task.json` manifests (never relying on volatile WinPE drive letters).
- **Zero-Dependency Native Win32 C++20 Dual-Mode GUI (`JsyOsPeAgent.exe`)**:
  - **Automated Handoff Mode**: Launches with a cancellable countdown progress overlay (supports **Run Now**, **Cancel / Return**, **Switch to Manual Mode**, and **Open CMD**).
  - **Full 4-Tab Interactive PE Installer**:
    1. **1. 一键安装 / 还原系统**: Image & index scanning, target volume selection, optional format, driver injection, OOBE skip, Win11 bypass, classic right-click menu, and auto-reboot.
    2. **2. 一键备份系统**: Offline Windows WIM capture with selectable compression.
    3. **3. 驱动备份与恢复**: Export drivers from an offline Windows volume or inject `.inf` packages into a target OS.
    4. **4. 分区与 BCD 引导管理**: Partition/volume inspection, drive-letter assignment, NTFS/FAT32 formatting, ESP creation, GPT/MBR conversion, UEFI/BIOS BCD repair, temporary PE entry cleanup, CMD/Diskpart launch, and reboot/shutdown.

### 3. Win10 / Win11 (24H2 / 25H2 / 26H2) OOBE Skip, Drivers & Post-Install Customizations
- **Reliable OOBE Skip Straight to Desktop**: Combines `UnattendGenerator` (`unattend.xml`) and `OfflineWindowsPatcher` offline registry/setup patching (`BypassNRO`, `HideOnlineAccountScreens`, `HideLocalAccountScreen`, `HideWirelessSetupInOOBE`, `DisablePrivacyExperience`, `EnableFirstLogonAnimation`, and local Admin auto-logon) for modern Win10/11 builds including 24H2, 25H2, and 26H2.
- **End-to-End One-Click Driver Backup & Restore (`IDriverBackupService`)**: Exports third-party `.inf` packages with `driver_backup_manifest.json` and `latest.json`, then restores online (`pnputil`) or injects offline into Windows/WinPE targets (`dism /Add-Driver /Recurse`).
- **Practical Post-Install Customizations**:
  - Windows 11 hardware requirement bypass (TPM 2.0, RAM, Secure Boot, CPU, and Storage via `LabConfig` / `MoSetup`).
  - Windows 11 classic right-click context menu restoration.
  - WiFi profile preservation across reinstall (`netsh wlan` export + offline provisioning).
  - Optional telemetry disablement (`AllowTelemetry = 0`, `DiagTrack`), consumer bloatware suppression, and best-effort Defender policy controls.

### 4. USB Bootable Media, VHDX Dual-Boot, QEMU Preview & Data Backup
- **USB Bootable Media (`UsbCreatorService`)**: Strict USB-only filter (`(BusType == 7 || IsRemovable) && !IsSystem && !IsBoot`), Single Dual-Boot / UEFI+Data / Dual CA 2011+2023 EFI layouts, automatic FAT32 >4 GiB `.wim` splitting, and non-destructive QEMU snapshot preview (`-snapshot`).
- **VHDX Dual-Boot & Preflight Diagnostics**: Dynamic/fixed VHDX OS deployment (`VhdxBootService`), EFI CA 2011/2023 signature inspection (`PeCertificateInspector`), and preflight checks.
- **System & User Data Backup / Restore**: Offline/online WIM system backup/restore (`dism` / `wimlib-imagex`) and Known Folders user backup/restore with SHA-256 manifest verification.

---

## Off-`C:` Build, Cache & Runtime Storage Layout

JSYOS Studio is engineered to avoid filling `C:\Users\...` or `C:\Windows\Temp` during both development and runtime:
- **Build & Packaging Caches**: Configured via `Directory.Build.props`, `NuGet.Config`, and `scripts\build_and_package.ps1` to store `.NET` CLI state (`_dotnet_home/`), NuGet packages (`_nuget/`), and build temps (`_tmp/`) strictly inside the repository root.
- **Runtime Storage (`AppPaths`)**: Resolves `RootDir` from the executable/repository location (e.g., `G:\JSYOS_New\`) and stores `config\` (`settings.json`, `catalog.json`, `subscriptions.json`), `logs\`, `tools\`, and `workspace\` (`workspace\pe\`, `workspace\driverbackup\`, downloaded images) alongside the app instead of on `C:\`.

---

## Architecture

| Project / Directory | Target | Responsibility |
|---|---|---|
| `src\JsyOs.Core` | `net8.0` | Domain models, enums, service interfaces (`IAutoModeService`, `IOneClickWinPeService`, `IDriverBackupService`, `IOfflineWindowsPatcher`, etc.), settings, catalog, and online Microsoft/UUP resolvers |
| `src\JsyOs.System` | `net8.0-windows` | Windows storage/BCD/firmware interop, `AutoModeService`, `OneClickWinPeService`, `DriverBackupService`, `OfflineWindowsPatcher`, `UnattendGenerator`, `WinPeAcquisitionService`, `WinPePatcherService`, `UsbCreatorService`, `SystemBackupService`, `UserDataBackupService` |
| `src\JsyOs.App` | `net8.0-windows` (WPF) | Multi-theme UI shell, `MainWindow`, `AutoModeView`, Full Mode pages, secondary advanced dialogs, ViewModels |
| `src\JsyOs.PeAgent` | Native C++20 (`win-x64`) | Zero-dependency dual-mode console + 4-tab Win32 GUI WinPE executor (`JsyOsPeAgent.exe`) using Disk/Partition GUID resolution |
| `tests\JsyOs.Tests` | `net8.0-windows` (xUnit) | Unit and STA WPF UI integration test suite |
| `config\` | JSON | `catalog.json` and portable `settings.template.json` |
| `scripts\` | PowerShell | `build_and_package.ps1` for deterministic native + .NET build, artifact verification, and safe intermediate cleanup |

---

## Build, Test & Packaging

### Build & Run Tests

```powershell
$repo = (Get-Location).Path
$env:DOTNET_CLI_HOME = Join-Path $repo "_dotnet_home"
$env:NUGET_PACKAGES  = Join-Path $repo "_nuget"
$env:TEMP            = Join-Path $repo "_tmp"
$env:TMP             = Join-Path $repo "_tmp"

dotnet restore .\JsyOsStudio.sln --packages $env:NUGET_PACKAGES
dotnet build .\JsyOsStudio.sln --no-restore
dotnet test .\JsyOsStudio.sln --no-restore --verbosity normal
```

### Package (`app\JsyOsStudio.exe` & `app\portable\JsyOsStudio.exe`)

Requires .NET 8 SDK (`win-x64`) and Visual Studio C++ Build Tools (for `JsyOsPeAgent.exe`). The script builds and verifies `app\JsyOsStudio.exe`, `app\JsyOsPeAgent.exe`, `app\portable\JsyOsStudio.exe`, and `app\portable\JsyOsPeAgent.exe`:

```powershell
powershell.exe -NoProfile -ExecutionPolicy Bypass -File .\scripts\build_and_package.ps1
```

To clean intermediate `bin\`, `obj\`, and `_*` directories (`_dotnet_home`, `_nuget`, `_tmp`, etc.) while safely excluding `.git\`:

```powershell
powershell.exe -NoProfile -ExecutionPolicy Bypass -File .\scripts\build_and_package.ps1 -SkipRestore -CleanIntermediates
```

---

## Safety Protections

1. **Dry-Run Mode**: Previews all planned `bcdedit`, `diskpart`, `dism`, and file operations without modifying disks or firmware boot entries.
2. **Active System Drive Guard**: Never formats or directly overwrites the running `SystemDrive`; routes system-drive reinstalls to WinPE offline staging.
3. **USB Eligibility Guard**: `UsbCreatorService` and `AutoModeService` strictly require `(BusType == 7 || IsRemovable) && !IsSystem && !IsBoot && SizeBytes > 0`, re-verifying live disk state immediately before execution.
4. **Auto Mode Confirmation Gate**: `AutoModeService.ExecuteAsync` enforces `ExplicitConfirmationAccepted == true` and a deterministic SHA-256 `ConfirmationToken` bound to workflow, normalized paths, USB disk number, and `DryRun`, and unconditionally blocks `FormatTargetBeforeDeploy` on fixed partitions.
5. **BCD Rollback Backups**: Every live BCD modification exports a timestamped `.bcd` rollback snapshot prior to applying changes.
