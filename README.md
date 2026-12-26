# JSYOS Studio

A clean-room Windows desktop utility for OS deployment, WinPE boot provisioning, bootable USB media creation, VHDX dual-boot installation, system imaging/backup, and user data backup. Built with **.NET 8 WPF (`win-x64`)** and a zero-dependency **Win64 C++20 native PE executor (`JsyOsPeAgent.exe`)**.

---

## Key Capabilities

- **Hardware, Firmware, Disk & BCD Inspection**:
  - UEFI / Legacy BIOS firmware detection, Secure Boot state, TPM readiness, and UEFI `db`/`dbx` certificate inspection (PCA 2011 & UEFI CA 2023).
  - Full physical disk, partition GUID/MBR offset, volume, and BitLocker status inspection.
  - Safe BCD store enumeration, automatic rollback backup before edits, and one-time `/bootsequence` reboot control.
- **One-Click WinPE Provisioning & Offline Agent**:
  - Discovers local WinPE assets (`Winre.wim`, `WEPE64.WIM`, `jsy11pe.wim`) or derives/acquires clean WinPE media.
  - Lossless WinPE patching (`IWinPePatcherService`) injecting `JsyOsPeAgent.exe` and GUID-pinned `pe_task.json` manifests (never relying on volatile drive letters inside WinPE).
- **OS Reinstall & Multi-Source Image Download**:
  - Supports **WinPE Offline Deployment Prep** (mandatory for active `SystemDrive`) and **Rebootless Direct Deploy** (for non-system NTFS partitions).
  - Visual `autounattend.xml` generator (Win11 hardware check bypass, local admin creation, telemetry/bloatware controls).
  - Multi-source image discovery and downloading (built-in multi-range downloader, `aria2c`, MCT `products.xml`, Microsoft ISO API, UUP dump, custom JSON subscriptions, and 2-second mirror speed probing).
- **USB Bootable Media Creation & QEMU Preview**:
  - Strict USB-only safety filtering (`(BusType == 7 || IsRemovable) && !IsSystem && !IsBoot`).
  - Supports Single Dual-Boot, UEFI + Data, and Dual CA 2011 / CA 2023 EFI layouts with automatic FAT32 >4 GiB `.wim` splitting and safe dry-run/staging output.
  - Non-destructive QEMU snapshot preview (`-snapshot`).
- **System & User Data Backup / Restore**:
  - Offline/online WIM system backup & restore (`dism` / `wimlib-imagex`).
  - Known Folders user data backup & restore with SHA-256 manifest verification.
- **Switchable Auto Mode (Simple Mode) & Full Mode**:
  - **Auto Mode (`AppMode.Auto`)**: Automatically detects eligible OS images (`.iso`/`.wim`/`.esd`), WinPE assets, NTFS target volumes, and USB drives; populates conservative safe defaults (`FormatTargetBeforeDeploy = false`); routes active `SystemDrive` deployments to safe WinPE offline prep; and enforces a backend confirmation token gate before any destructive disk or boot write.
  - **Full Mode (`AppMode.Full`)**: Complete multi-page expert workspace with secondary modal dialogs for advanced tuning.
- **4 Selectable Desktop Utility Styles**:
  - `Light` (Windows Light), `Dark` (Windows Dark), `CompactClassic` (dense classic Win32 utility layout), and `HighContrastGraphite` (high-visibility dark theme).

---

## Architecture

| Project / Directory | Target | Responsibility |
|---|---|---|
| `src\JsyOs.Core` | `net8.0` | Domain models, enums (`UiTheme`, `AppMode`, `AutoWorkflowKind`), service interfaces (`IAutoModeService`, etc.), settings, catalog, and download resolvers |
| `src\JsyOs.System` | `net8.0-windows` | Windows storage/BCD/firmware interop, `AutoModeService`, deployment, WinPE patching, USB creator, backup/restore, external tool management |
| `src\JsyOs.App` | `net8.0-windows` (WPF) | Multi-theme UI shell, `MainWindow`, `AutoModeView`, Full Mode pages, secondary advanced dialogs, ViewModels |
| `src\JsyOs.PeAgent` | Native C++20 (`win-x64`) | Zero-dependency WinPE unattended executor (`JsyOsPeAgent.exe`) using Disk/Partition GUID resolution |
| `tests\JsyOs.Tests` | `net8.0-windows` (xUnit) | Unit and STA WPF UI integration test suite |
| `config\` | JSON | `catalog.json` and portable `settings.template.json` |
| `scripts\` | PowerShell | `build_and_package.ps1` for deterministic build, test packaging, and intermediate cleanup |

---

## Build, Test & Packaging

All build caches, NuGet packages, and temporary directories are configured to stay self-contained inside the repository root (`_dotnet_home/`, `_nuget/`, `_tmp/`) via `Directory.Build.props` and `NuGet.Config`.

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

Requires .NET 8 SDK (`win-x64`) and Visual Studio C++ Build Tools (for `JsyOsPeAgent.exe`):

```powershell
powershell.exe -NoProfile -ExecutionPolicy Bypass -File .\scripts\build_and_package.ps1
```

To clean intermediate `bin\`, `obj\`, and `_*` directories after packaging:

```powershell
powershell.exe -NoProfile -ExecutionPolicy Bypass -File .\scripts\build_and_package.ps1 -SkipRestore -CleanIntermediates
```

---

## Safety Protections

1. **Dry-Run Mode**: Previews all planned `bcdedit`, `diskpart`, `dism`, and file operations without modifying disks or firmware boot entries.
2. **Active System Drive Guard**: Never formats or directly overwrites the running `SystemDrive`; routes system-drive reinstalls to WinPE offline staging.
3. **USB Eligibility Guard**: `UsbCreatorService` and `AutoModeService` strictly require `(BusType == 7 || IsRemovable) && !IsSystem && !IsBoot && SizeBytes > 0`, re-verifying live disk state immediately before execution.
4. **Auto Mode Confirmation Gate**: `AutoModeService.ExecuteAsync` enforces `ExplicitConfirmationAccepted == true` and a deterministic SHA-256 `ConfirmationToken` bound to workflow, normalized paths, USB disk number, and `DryRun` before executing any destructive workflow, and unconditionally blocks `FormatTargetBeforeDeploy` on fixed partitions.
5. **BCD Rollback Backups**: Every live BCD modification exports a timestamped `.bcd` rollback snapshot prior to applying changes.
