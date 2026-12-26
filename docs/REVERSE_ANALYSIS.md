# Clean-Room Functional Reverse Analysis: `<legacy_installer.exe>`

**Scope & Ethics Statement**: This document records a strictly clean-room functional reverse engineering analysis of `<WORK_DIR>\<legacy_installer.exe>` (v8.26.11.26) and its companion runtime artifacts (`<WORK_DIR>\init.txt`, `<WORK_DIR>\softinfo.ini`, `<WORK_DIR>\task.ini`, `<WORK_DIR>\日志.txt`, and unpacked tool directory) solely to recover legitimate OS deployment, WinPE provisioning, hardware/BCD inspection, USB creation, and backup/restore workflows for a clean-room replacement. No DRM circumvention, license bypass, anti-tamper cracking, or remote server probing/exploitation was performed.

---

## 1. Binary Profile, Toolchain & Packaging Architecture

### 1.1 PE Metadata & Linked Subsystems
- **Target File**: `<WORK_DIR>\<legacy_installer.exe>` (`33,725,952` bytes; `InternalName: 一键重装.exe`, `FileVersion: 8.26.11.26`, build timestamp `2026-12-16 14:04:23`).
- **Compiler / Framework**: 32-bit x86 (`Machine: 0x14c`) Microsoft Visual C++ (`Linker 14.0`, VS 2015–2022) **MFC GUI** application (`CWinAppEx`, `CDialogEx` owner-drawn GDI+ UI with `AQUA`/`OFFICE2007` style templates and custom PNG/GIF skinning).
- **PE Sections**: `.text` (`4.27 MB`), `.rdata` (`3.59 MB`), `.data` (`77 KB`), `.gfids`, `.giats`, `.tls`, `.detourc`/`.detourd` (Microsoft Detours), `.rsrc` (`25.38 MB`), `.reloc`. Zero PE overlay (`Max section end == file size`).
- **Manifest**: `requireAdministrator` (`uiAccess='false'`) + Common Controls v6.
- **Static & Dynamic Libraries**:
  - Networking & Telemetry: `libcurl` + `OpenSSL 1.0.2u`, `WinHTTP.dll` (delay-loaded), `WinINet.dll`, `WS2_32.dll`, `JsonCpp`, Piwik Desktop Client.
  - System & Security APIs: `SetupAPI.dll`, `Crypt32.dll`, `Advapi32.dll`, `Shell32.dll`, `Wlanapi.dll` (delay-loaded), `GdiPlus.dll`, `DbgHelp.dll` (`MiniDumpWriteDump`).
- **String & Resource Protection**:
  - Internal `.rdata` UI/command strings (`~5,700` call sites) are decoded on demand by helper functions (`0x416ee0` for UTF-16LE, `0x417000` for UTF-8/ASCII) using a nibble-packing layer + 4-byte `srand(seed)`-derived 32-byte key + AES-256-ECB decryption.
  - Task configuration secrets (`mode` in `task.ini`) use CryptoAPI `CALG_MD5` + `CALG_RC4` (`0x439dd0`) with key `"123456789"`.

### 1.2 Embedded Resources & Three-Mode Extraction Engine
- **Key `.rsrc\2052\BINARY` Payloads**:
  - `BINARY\156` (`1,141,248` bytes): `7z.dll` (x86, 2019-02-22).
  - `BINARY\174` (`292,864` bytes): `7z.exe` (x86, 2019-02-22).
  - `BINARY\155` (`22,491,472` bytes): XTEA-encrypted (`0x4444e0`, 32 rounds, 8-byte blocks) `.7z` archive containing all UI skins (`res\*`) and external utility toolchains.
- **Extraction Strategy** (`0x4433f0`):
  1. **Mode 1 (In-Memory)**: Decrypts `BINARY\155` in RAM and opens it via `7z.dll` `IInStream` (`内存模式解压成功`). UI assets (`res\oeminfo`, PNG/GIF) remain in memory; runtime tools extract to `%LOCALAPPDATA%\<random_temp_dir>\`.
  2. **Mode 2 (Temp File + `7z.dll`)**: Fallback (`开始换第二种解压模式`) writes decrypted `.7z` to disk and invokes `7z.dll`.
  3. **Mode 3 (`7z.exe` CLI)**: Final fallback (`开始换第三种解压模式`) invokes `7z.exe x "<archive>" -y -o"<dir>" -p"<pwd>"`.
- **Extracted Runtime Tool Inventory** (verified against `%LOCALAPPDATA%\<random_temp_dir>\`):
  - **Downloaders**: `aria2c.exe` (`5.95 MB`), `xldl.dll` + `download\` (Xunlei Thunder SDK: `download_engine.dll`, `MiniThunderPlatform.exe`, `ThunderFW.exe`).
  - **WIM/ESD Imaging**: `wimlib-imagex.exe` + `libwim-15.dll` + `oem\update.txt`, `oemres.dat`, `wallpaper.jpg`, `oemicon.ico`.
  - **Boot/BCD/Partitioning**: `bcdedit.exe`, `bootsect.exe`, `bootice.exe`, `boot.sdi` (`983,040` bytes), template BCD stores (`bcd`, `7bcd`, `8BCD`, `8efibcd`, `10BCD`, `10efibcd`, `11BCD`, `11efibcd`), `bootmgr`, `bootmgfw.efi`, `bootm7r`, `bootmhr`, `chs_boot.ttf`, `wgl4_boot.ttf`.
  - **UEFI CA 2023 Boot Assets (`tools\CA2023\`)**: `bcdca2023`, `boot.stl`, `bootmgfw.efi` (`3.05 MB`), `bootmgr.efi` (`3.04 MB`), `efisysca2023.bin`, fonts, and `zh-CN\bootmgfw.efi.mui`.
  - **USB / ISO / Virtualization**: `fbinst.exe`, `fbinsttweak.exe`, `oscdimg.exe`, `UltraISO.exe`, `ISOCmd\` (`ISOCmd.exe`, `ISODrive.sys`, `ISODrv64.sys`), `grldr`, `waldr`, `MENU.LST`, `MENUUD3.LST`, `ventoy.dat`, `iwll.dat` (Fbinst `FBAR` archive containing `BOOTHARD`, `RUN`, `SISO`, `GHOST.IMG`, `DGDOS.IMG`, `MT501.IMG`, `PASSWORD.IMG`, `BOOTFIX.ISO`), `devcon.exe`/`devconx86.exe`, and `QEMU\` (`QEMU.exe`, `bios.bin`, `efi32.bin`, `efi64.bin`, `hd.vmdk`).

---

## 2. Hardware, Firmware, Disk, Network & BCD Inspection

### 2.1 System & Hardware Enumeration
- **WMI (`ROOT\CIMV2`, `ROOT\WMI`)**:
  - `Win32_OperatingSystem` (`Caption`, `Csdversion`, build number mapping `5.0..10.0.22000.1` -> Windows 11).
  - `Win32_Processor` (`Name`), `Win32_BaseBoard` (`Product`), `Win32_VideoController` (`description`), `Win32_ComputerSystem` (`Model`, RAM), `Win32_ComputerSystemProduct` (`Name`), `Win32_SystemEnclosure` (`ChassisTypes` mapped to Desktop/Laptop/All-in-One/VM/etc.), `MSSMBios_RawSMBiosTables`.
- **Network & WiFi Credentials**:
  - Detects internet connectivity via WinHTTP/WinINet.
  - Uses `wlanapi.dll` (`WlanOpenHandle`, `WlanEnumInterfaces`, `WlanGetAvailableNetworkList`, `WlanGetProfile`) to extract `<keyMaterial>` WiFi passwords for optional PE network handoff.

### 2.2 Firmware, Secure Boot & UEFI CA Certificate Inspection
- Acquires `SeSystemEnvironmentPrivilege` (`AdjustTokenPrivileges`).
- Calls `GetFirmwareEnvironmentVariableW`:
  - `SecureBoot` under `{8BE4DF61-93CA-11D2-AA0D-00E098032B8C}` -> detects UEFI vs Legacy BIOS and Secure Boot On/Off.
  - `db` and `dbx` under `{D719B2CB-3D3A-4596-A3BC-DAD00E67656F}` (`EFI_IMAGE_SECURITY_DATABASE_GUID`), scanning raw EFI signature list bytes for ASCII substrings `"PCA 2011"`, `"UEFI CA 2011"`, and `"UEFI CA 2023"` to display CA2011/CA2023 presence and revocation status (`0x4175b0`–`0x41782a`).

### 2.3 Disk, Partition, Volume & BitLocker Layout (`init.txt` Trace)
- Combines:
  1. `FindFirstVolumeW` / `FindNextVolumeW` + `GetVolumeNameForVolumeMountPointW` + `GetLogicalDriveStringsW`
  2. `SetupDiGetClassDevsW` (`GUID_DEVINTERFACE_DISK` `{53f56307-b6bf-11d0-94f2-00a0c91efb8b}`)
  3. `CreateFileW(\\.\PhysicalDriveN)` + `DeviceIoControl` (`IOCTL_DISK_GET_DRIVE_GEOMETRY_EX`, `IOCTL_DISK_GET_DRIVE_LAYOUT_EX`, `IOCTL_STORAGE_GET_DEVICE_NUMBER`, `IOCTL_STORAGE_QUERY_PROPERTY`)
  4. `SYSTEM\MountedDevices` and `SYSTEM\CurrentControlSet\Services\disk\Enum`
- Maps GPT Partition Type GUIDs (`ESP`, `MSR`, `Basic`, `Hidden_Basic`, `LDM`, `Recovery`, `BIOS Boot`, `Sony/Lenovo Boot`) and MBR signatures.
- **Boot-Partition Mismatch Guard**: Flags `"UEFI启动 (MBR分区)"` (`启动模式与分区类型不匹配,容易造成系统安装失败,请进PE调整!`).
- **BitLocker Check**: Queries Shell property `System.Volume.BitLockerProtection` and invokes `manage-bde.exe -status <drive>` / `manage-bde.exe -off <drive>`, polling decryption percentage (`(?i)([\d\.]+)%`) before rebooting into WinPE so target/data volumes are not locked out.
- **Working Directory Selection**: Prefers the largest non-system, non-removable NTFS fixed volume (`\JSYOS` or user-selected path), writing diagnostic output to `init.txt` and runtime errors to `日志.txt`.

### 2.4 BCD Store Inspection & Cross-Verification
- Runs `bcdedit /enum {bootmgr} /v` and `bcdedit /enum {current} /v` AND reads `HKLM\BCD00000000\Objects\...` directly (`SeBackupPrivilege` / `SeRestorePrivilege`):
  - Element `11000001`: Application Device (disk GUID + partition GUID / MBR signature + offset)
  - Element `12000002`: Application Path (`\EFI\Microsoft\Boot\bootmgfw.efi` or `\Windows\system32\winload.efi` / `winload.exe`)
  - Element `21000001`: OS Device
  - Element `24000001`: DisplayOrder
  - Element `31000003`: Ramdisk SDI Device
- Detects MBR-to-GPT or GPT-to-MBR mismatches (`bootmgrbcd:mbr2gpt`, `currentosbcd:efi2mbr`) and repairs/guesses ESP when missing.

---

## 3. Automated One-Click WinPE Provisioning & Handoff Workflow

### 3.1 Provisioning (`0x465bd0`–`0x484000`)
1. **Asset Staging**: Locates or downloads `jsy11pe.wim` (or user-selected local `.wim`) and stages `boot.sdi` (`\tools\boot.sdi`) into the working directory (e.g., `<WORK_DIR>\`).
2. **Rollback Snapshot**: Exports existing BCD (`bcdedit /export <path>_rollback`).
3. **BCD Entry Creation**:
   - Uses fixed UUIDs `{0DB61BC1-4B2F-4C2E-B2C2-282841C096B4}` (OS Loader) and `{97F54654-9745-4B9C-AEAB-907558FE1510}` (Device Options) — with alternate fallback UUIDs (`AEAC`, `AEBC`, `AEDC`) in safe/odd/reg modes.
   - Executes `bcdedit`:
     - `/create {sdi_guid} /d "<label>" /device`
     - `/set {sdi_guid} ramdisksdidevice partition=<drv>`
     - `/set {sdi_guid} ramdisksdipath \<dir>\boot.sdi`
     - `/create {wim_guid} /d "<label>" /application OSLOADER`
     - `/set {wim_guid} device ramdisk=[<drv>]\<dir>\<wim>,{sdi_guid}`
     - `/set {wim_guid} osdevice ramdisk=[<drv>]\<dir>\<wim>,{sdi_guid}`
     - `/set {wim_guid} path \windows\system32\boot\winload.efi` (or `winload.exe` on BIOS)
     - `/set {wim_guid} systemroot \windows`
     - `/set {wim_guid} detecthal yes`
     - `/set {wim_guid} nx optin`
     - `/set {wim_guid} winpe yes`
     - `/displayorder {wim_guid} /addlast` (or `/addfirst` / `/default` / `/timeout <sec>`)
4. **Multi-Tier Fallback**:
   - `new main efi/mbr add` -> `new safe efi/mbr add` -> `odd efi/mbr add` -> `only reg efi/mbr add` (direct `HKLM\BCD00000000\Objects\...\Elements\11000001|21000001|31000003` binary patching + `cacls` ACL preservation for `TrustedInstaller`).
   - Legacy NT5/XP fallback writes `C:\waldr` and patches `C:\boot.ini` (`boot.ini_rollback`).
5. **Cleanup / Removal** (`清除PE引导...`): Deletes `{wim_guid}` and `{sdi_guid}` from BCD, removes PE staged files if requested, and restores default boot order.

### 3.2 WinPE Automation Handoff (`0x40f100`–`0x40fe00`)
- Before rebooting into WinPE (for OS reinstall, system backup, or system restore):
  1. Optional host driver export: `dism /online /export-driver /destination:<WorkDir>\driverbackup\<os>_<arch>\` + writes `log.ini` (`[info] os=..., time=...`).
  2. Writes `<WorkDir>\hotrrll.dat` containing timestamp `%Y-%m-%d-%H-%M`.
  3. Writes `<WorkDir>\task.ini` under section `[task]`:
     - `mode` = RC4(MD5(`"123456789"`)) hex of `"setup"` (`BD925E2F8B`) or `"backup"` (`AC9649318E4F`)
     - `auto` = `1` (unattended) or `0` (prompt in PE)
     - `image` = target OS/backup image path
     - `net` = `1` (online) or `0` (local)
     - `source` = source indicator
     - `index` = WIM/ESD image index
     - `_backuptag` = optional tag for system backup
  4. Triggers system reboot (`InitiateSystemShutdownEx` / `ExitWindowsEx`).

---

## 4. Online OS Reinstall & Image Catalog / Download Protocol

### 4.1 Catalog & Configuration Files
- Embedded `res/oeminfo` supplies OEM config (`softname`, `teakey`, `7zpassword`, `update` endpoint, `homepage`, `helpurl`, `piwikfeedbacklink`, `skiptime`, `skipzombietime`, `limitspeed`).
- Local state persists in hidden `softinfo.ini` (`[info]` `info1..info6`, `diysetpath` custom download path) and `task.ini` (`[jsy11pe] md5=..., downengine=xunlei|aria2`).
- Online catalog responses (parsed via `JsonCpp`) classify OS builds into 4 categories: `zj` (极速装机), `yx` (游戏专用), `cj` (极速纯净), `msdn` (MSDN原版), plus driver packs (`万能网卡驱动.exe`), `pesoft.dat`, `dat1.dat`, `tools.dat`.
- Each downloadable item exposes multi-mirror metadata: `http_count`, `http%d`, `_url`, `_type`, `_speedlimt`, `_downengine`, `_filename`, `_ext`, `_md5`, `_verify`, `_limitsize`, `osarch`, `osbuild`.

### 4.2 Dual Download Engine & Failover Watchdog
- **Engines**:
  - `aria2c.exe`: Multi-connection HTTP/HTTPS with `.aria2` resume state; stdout regex parses progress/speed/ETA (`\[#[0-9a-z]+\h([^/]+)/([^\(]+)\((\d+%)\)\hcn:\d+\hdl:([0-9\.a-z]+)`). Exit codes logged in `日志.txt`: `22` (HTTP/server error), `7` (timeout/interrupted).
  - `xldl.dll` (Xunlei SDK): `XL_Init`, `XL_CreateTask`, `XL_StartTask`, `XL_QueryTaskInfoEx`, `XL_SetSpeedLimit`, `XL_ParseThunderPrivateUrl`, `.td` / `.td.cfg` resume files.
- **Mirror Rotation**: Observed in `日志.txt` — if a mirror stays in `StartPending` ("zombie") > `20s`, or speed remains `< limitspeed` (`1024 KB/s` for PE, `3072 KB/s` for OS/update) for `20s`, the watchdog skips to the next mirror link (`切换链接...`).
- **Verification**: Verifies MD5 against catalog/`task.ini` and optionally runs `wimlib-imagex.exe verify "<file>"`.

### 4.3 Local ISO / WIM / ESD / GHO Inspection & Deployment Prep
- **WIM / ESD**: Runs `wimlib-imagex.exe info "<path>" --extract-xml="<tmp>.xml"`, parsing `<IMAGE INDEX="N">` (`NAME`, `DISPLAYNAME`, `TOTALBYTES`, `FLAGS`, `FILECOUNT`, `PRODUCTNAME`, `CREATIONTIME`).
- **ISO**: Mounts via `ISOCmd.exe` (`ISODrive.sys`/`ISODrv64.sys`) or OS mount, filters out non-OS ISOs (`*boot*;*pe*;winre*;*drv.iso;drvceo_*;easyU*;easydrv*`), scans for `\sources\install.wim|install.esd|install.gho` or legacy `\I386\WINNT32.EXE` + `LAYOUT.INF`.
- **GHO**: Validates `.gho` image header.
- **Deployment Options**: `autoanswer` (unattend XML injection), `nvmeusb3` (Win7 NVMe/USB3 driver injection), `driverstep` (driver pack during deployment vs post-desktop), `oem` (`wimlib-imagex.exe update "<wim>" < <WorkDir>\oem\update.txt`), `driverbackup` (`dism /online /export-driver`).

---

## 5. USB Bootable Media Creation (`0x4a7dc2`–`0x4bfd28`)

### 5.1 Three Partitioning / Boot Topologies
1. **Standard UD Three-Partition (`usb_3p`)**: Hidden UD partition (`fbinst.exe format` + `iwll.dat` + `MENUUD3.LST` + `message` + `hx64.iso` + `7x86.iso`) + User Data partition (`NTFS`/`exFAT`/`FAT32`) + Trailing UEFI EFI partition (`JSYEFI` / `CA2023EFI`).
2. **Dual-Partition UEFI+BIOS (`usb_2p`)**: No UD partition; User Data partition + EFI partition (`bootmgfw.efi`, `boot.sdi`, `bootmhr`, `bootm7r`, `11efibcd`/`10efibcd`/`8efibcd`/`7bcd`).
3. **UltraISO Direct Write (`usb_iso`)**: Generates bootable ISO via `oscdimg` (`-bootdata:2#p0,e,bEtfsboot.com#pEF,e,befisys.bin -m -o -u2 -udfver102 -h`) and invokes `UltraISO.exe "<iso>" -writeusb` (no NTFS >4GB file support).

### 5.2 UEFI CA 2023 Support & Utilities
- **4 EFI Signing Schemes**: `仅CA2011引导分区`, `仅CA2023引导分区`, `双分区双签名单PE分区`, `双分区双签名双PE分区` (using `tools\CA2023\*` and `efisysca2023.bin`).
- **Auxiliary USB Operations**:
  - Lossless USB PE upgrade (`无损升级`) when existing partition layout meets size thresholds.
  - Non-destructive `FAT32 -> NTFS` conversion (`convert <drv> /fs:NTFS /x`) and `FAT32 >4GB` file size warning.
  - USB re-enumeration via `devcon.exe restart` and `IOCTL_DISK_UPDATE_PROPERTIES`.
  - Virtual boot test via `QEMU\qemu.exe` (`-L "<dir>" -m 768 -localtime -vga std -snapshot -hda \\.\PhysicalDriveN -boot c -hdb hd.vmdk` / `efi64.bin`).
  - Optional OS ISO/WIM copy to `<USB_DATA>\系统镜像\`.

---

## 6. System Backup & Restore & User Data Backup

### 6.1 System Backup & Restore (`CGhostDlg` / `CSBackupDlg`)
- **Backup Formats**: `.GHO` and `.WIM` (defaults to `<WorkDir>\系统备份目录\<OS>_<arch>_<timestamp>.wim|.gho`).
- **Restore Formats**: `.gho`, `.iso`, `.wim`, `.esd`.
- **Guards**: Blocks choosing the active system partition (`C:`) as backup destination or restore image source (`当前系统跟备份文件在同一个分区`).
- **Execution**: Optionally exports host drivers (`dism /online /export-driver`), provisions WinPE BCD entry, unlocks BitLocker if present, writes `task.ini` (`mode=backup` or `setup`), and reboots into WinPE for offline capture/apply.

### 6.2 User Data Backup & Restore (`CbackupDlg`)
- Uses `SHELL32!SHGetFolderPathW` for Known Folders:
  - `CSIDL_PERSONAL` (`0x05`) -> `<BackupRoot>\用户文件备份目录\我的文档备份`
  - `CSIDL_DESKTOPDIRECTORY` (`0x10`) -> `<BackupRoot>\用户文件备份目录\桌面备份`
  - `CSIDL_COMMON_DESKTOPDIRECTORY` (`0x19`) -> `<BackupRoot>\用户文件备份目录\通用桌面备份`
  - `CSIDL_FAVORITES` (`0x06`) -> `<BackupRoot>\用户文件备份目录\收藏夹备份`
- Supports selectable item checkboxes, custom backup/restore root path, and overwrite toggle (`覆盖已存在的同名文件`).
