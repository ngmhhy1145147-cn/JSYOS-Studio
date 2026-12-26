#pragma once

#include "disk_guid.hpp"
#include "pe_task.hpp"
#include <conio.h>
#include <io.h>
#include <stdio.h>
#include <filesystem>
#include <iostream>
#include <string>
#include <vector>

namespace jsyos::pe {

struct AgentOptions {
    std::wstring taskPath;
    bool dryRun = false;
    bool listGuids = false;
    int countdownOverride = -1; // -1 = use manifest value (default 5)
    bool showHelp = false;
};

struct ResolvedPathsPlan {
    DiskPartitionGuidEntry targetPart;
    DiskPartitionGuidEntry sourcePart;
    bool hasSourcePart = false;
    DiskPartitionGuidEntry espPart;
    bool hasEspPart = false;

    std::wstring targetRoot;      // e.g. D: root or temporary mount root
    std::wstring sourceImagePath; // resolved full path to WIM/ESD
    std::wstring driversPath;     // optional full path
    std::wstring unattendPath;    // optional full path
    std::wstring espRoot;         // e.g. E: root or temporary mount root
    std::wstring bootRepairMode;  // UEFI or BIOS
    std::wstring imagingTool;     // wimlib-imagex.exe or dism.exe
};

inline std::wstring StripTrailingSlash(std::wstring p) {
    while (p.size() > 2 && (p.back() == L'\\' || p.back() == L'/')) {
        p.pop_back();
    }
    if (p.size() == 3 && p[1] == L':' && (p[2] == L'\\' || p[2] == L'/')) {
        p.pop_back();
    }
    return p;
}

inline std::wstring EnsureTrailingSlash(std::wstring p) {
    if (!p.empty() && p.back() != L'\\' && p.back() != L'/') {
        p.push_back(L'\\');
    }
    return p;
}

inline bool IsSafeRelativePath(const std::wstring& rel) {
    if (rel.empty() || HasUnsafeCliChars(rel)) {
        return false;
    }
    if (rel.find(L':') != std::wstring::npos) {
        return false;
    }
    if (rel.starts_with(L"\\\\") || rel.starts_with(L"//")) {
        return false;
    }
    size_t i = 0;
    while (i < rel.size()) {
        while (i < rel.size() && (rel[i] == L'\\' || rel[i] == L'/')) {
            ++i;
        }
        if (i >= rel.size()) break;
        size_t j = i;
        while (j < rel.size() && rel[j] != L'\\' && rel[j] != L'/') {
            ++j;
        }
        std::wstring seg = rel.substr(i, j - i);
        if (seg == L"." || seg == L"..") {
            return false;
        }
        i = j;
    }
    return true;
}

inline bool CombineRelPathSafe(
    const std::wstring& root,
    const std::wstring& rel,
    std::wstring& outCombined,
    std::wstring& err) {
    if (!IsSafeRelativePath(rel)) {
        err = L"Unsafe relative path rejected: " + rel;
        return false;
    }

    std::wstring cleanRoot = EnsureTrailingSlash(root);
    std::wstring cleanRel = rel;
    while (!cleanRel.empty() && (cleanRel.front() == L'\\' || cleanRel.front() == L'/')) {
        cleanRel.erase(cleanRel.begin());
    }
    if (cleanRel.empty()) {
        err = L"Relative path resolved to empty segment: " + rel;
        return false;
    }

    std::filesystem::path normRoot = std::filesystem::path(cleanRoot).lexically_normal();
    std::filesystem::path normCombined = (normRoot / std::filesystem::path(cleanRel)).lexically_normal();

    std::wstring rootStr = ToLower(EnsureTrailingSlash(normRoot.wstring()));
    std::wstring combinedStr = ToLower(normCombined.wstring());
    if (!combinedStr.starts_with(rootStr)) {
        err = L"Path traversal outside volume root rejected: " + rel;
        return false;
    }

    outCombined = StripTrailingSlash(normCombined.wstring());
    if (HasUnsafeCliChars(outCombined)) {
        err = L"Unsafe characters in resolved path: " + outCombined;
        return false;
    }
    return true;
}

inline bool IsInteractiveConsoleInput() {
    if (_isatty(_fileno(stdin)) == 0) {
        return false;
    }
    HANDLE hIn = GetStdHandle(STD_INPUT_HANDLE);
    DWORD mode = 0;
    return hIn != INVALID_HANDLE_VALUE && hIn != nullptr && GetConsoleMode(hIn, &mode) != 0;
}

inline bool FileExistsW(const std::wstring& path) {
    if (path.empty()) return false;
    DWORD attr = GetFileAttributesW(path.c_str());
    return attr != INVALID_FILE_ATTRIBUTES && (attr & FILE_ATTRIBUTE_DIRECTORY) == 0;
}

inline bool DirExistsW(const std::wstring& path) {
    if (path.empty()) return false;
    DWORD attr = GetFileAttributesW(path.c_str());
    return attr != INVALID_FILE_ATTRIBUTES && (attr & FILE_ATTRIBUTE_DIRECTORY) != 0;
}

inline std::wstring GetExecutableDirectory() {
    wchar_t buf[MAX_PATH]{};
    DWORD len = GetModuleFileNameW(nullptr, buf, ARRAYSIZE(buf));
    std::wstring full(buf, len);
    size_t pos = full.find_last_of(L"\\/");
    return pos == std::wstring::npos ? L"." : full.substr(0, pos);
}

inline std::wstring FindToolInPathOrSibling(const wchar_t* exeName) {
    std::wstring exeDir = GetExecutableDirectory();
    std::wstring sibling = exeDir + L"\\" + exeName;
    if (FileExistsW(sibling)) return sibling;

    std::wstring toolsSibling = exeDir + L"\\..\\tools\\wimlib\\" + exeName;
    if (FileExistsW(toolsSibling)) return toolsSibling;

    std::wstring sys32 = L"X:\\Windows\\System32\\";
    if (FileExistsW(sys32 + exeName)) return sys32 + exeName;

    wchar_t found[MAX_PATH]{};
    DWORD n = SearchPathW(nullptr, exeName, nullptr, ARRAYSIZE(found), found, nullptr);
    if (n > 0 && n < ARRAYSIZE(found)) {
        return std::wstring(found, n);
    }
    return L"";
}

inline std::wstring DiscoverDefaultTaskPath() {
    const wchar_t* fixedCandidates[] = {
        L"X:\\Windows\\System32\\jsyos_pe_task.json",
    };
    for (const auto* c : fixedCandidates) {
        if (FileExistsW(c)) return c;
    }

    std::wstring sibling = GetExecutableDirectory() + L"\\jsyos_pe_task.json";
    if (FileExistsW(sibling)) return sibling;

    bool inWinPe = FileExistsW(L"X:\\Windows\\System32\\wpeutil.exe");
    DWORD drives = GetLogicalDrives();
    for (int i = 2; i < 26; ++i) { // C..Z
        if ((drives & (1u << i)) == 0) continue;
        wchar_t root[4] = { static_cast<wchar_t>(L'A' + i), L':', L'\\', L'\0' };
        UINT dt = GetDriveTypeW(root);
        if (dt != DRIVE_FIXED && !(inWinPe && dt == DRIVE_REMOVABLE)) continue;

        std::wstring base(root);
        const wchar_t* rels[] = {
            L"JSYOS\\workspace\\pe_task.json",
            L"workspace\\pe_task.json",
            L"jsyos_pe_task.json",
            L"pe_task.json"
        };
        for (const auto* r : rels) {
            std::wstring cand = base + r;
            if (FileExistsW(cand)) return cand;
        }
    }
    return L"";
}

inline std::wstring ResolveApplicationPath(const std::wstring& exe) {
    if (exe.find(L'\\') != std::wstring::npos || exe.find(L'/') != std::wstring::npos) {
        return exe;
    }

    wchar_t sysDir[MAX_PATH]{};
    UINT len = GetSystemDirectoryW(sysDir, ARRAYSIZE(sysDir));
    if (len > 0 && len < ARRAYSIZE(sysDir)) {
        return EnsureTrailingSlash(std::wstring(sysDir, len)) + exe;
    }
    return exe;
}

inline int RunExternalCommand(const std::wstring& exe, const std::wstring& args, bool echoCommand = true) {
    std::wstring appPath = ResolveApplicationPath(exe);
    std::wstring cmdLine = L"\"" + appPath + L"\" " + args;
    if (echoCommand) {
        std::wcout << L"[EXEC] " << cmdLine << L"\n";
    }

    STARTUPINFOW si{};
    si.cb = sizeof(si);
    PROCESS_INFORMATION pi{};

    std::vector<wchar_t> mutableCmd(cmdLine.begin(), cmdLine.end());
    mutableCmd.push_back(L'\0');

    if (!CreateProcessW(
            appPath.c_str(),
            mutableCmd.data(),
            nullptr,
            nullptr,
            FALSE,
            0,
            nullptr,
            nullptr,
            &si,
            &pi)) {
        DWORD err = GetLastError();
        std::wcerr << L"[ERROR] CreateProcessW failed for " << appPath << L" (Win32=" << err << L")\n";
        return static_cast<int>(err == 0 ? 1 : err);
    }

    WaitForSingleObject(pi.hProcess, INFINITE);
    DWORD exitCode = 1;
    GetExitCodeProcess(pi.hProcess, &exitCode);
    CloseHandle(pi.hThread);
    CloseHandle(pi.hProcess);
    return static_cast<int>(exitCode);
}

inline bool RunCancellableCountdown(int seconds) {
    if (seconds <= 0) return true;
    bool interactive = IsInteractiveConsoleInput();
    std::wcout << L"\nStarting unattended OS deployment in " << seconds << L" seconds...\n";
    if (interactive) {
        std::wcout << L"Press ESC, 'C', or 'Q' to cancel and exit safely.\n";
    }

    for (int rem = seconds; rem > 0; --rem) {
        std::wcout << L"  Countdown: " << rem << L"s ... \r" << std::flush;
        for (int slice = 0; slice < 10; ++slice) {
            if (interactive && _kbhit()) {
                wint_t ch = _getwch();
                if (ch == 27 || ch == L'c' || ch == L'C' || ch == L'q' || ch == L'Q') {
                    std::wcout << L"\n[ABORTED] User cancelled execution during countdown.\n";
                    return false;
                }
            }
            Sleep(100);
        }
    }
    std::wcout << L"  Countdown: 0s - Proceeding!          \n";
    return true;
}

inline bool ValidateAndResolvePlan(
    const PeTaskManifest& manifest,
    const std::vector<DiskPartitionGuidEntry>& allPartitions,
    TempMountGuard& targetMountGuard,
    TempMountGuard& sourceMountGuard,
    TempMountGuard& espMountGuard,
    ResolvedPathsPlan& plan,
    bool dryRun,
    std::wstring& err) {

    std::wstring normalizedFs;
    if (!IsAllowedFormatFileSystem(manifest.formatFileSystem, normalizedFs)) {
        err = L"Disallowed formatFileSystem: " + manifest.formatFileSystem;
        return false;
    }

    if (!manifest.peBcdLoaderGuid.empty() && !IsValidBracedGuid(manifest.peBcdLoaderGuid)) {
        err = L"Invalid or protected peBcdLoaderGuid: " + manifest.peBcdLoaderGuid;
        return false;
    }
    if (!manifest.peBcdSdiGuid.empty() && !IsValidBracedGuid(manifest.peBcdSdiGuid)) {
        err = L"Invalid or protected peBcdSdiGuid: " + manifest.peBcdSdiGuid;
        return false;
    }

    // 1. Resolve Target strictly by DiskGuid + PartitionGuid (or MBR offset fallback)
    const DiskPartitionGuidEntry* target = FindPartitionByGuidOrFallback(
        allPartitions,
        manifest.targetDiskGuid,
        manifest.targetPartitionGuid,
        manifest.targetDiskNumber,
        manifest.targetPartitionOffsetBytes,
        manifest.targetPartitionNumber);

    if (!target) {
        err = L"Failed to resolve Target partition by DiskGuid=" + manifest.targetDiskGuid +
              L", PartitionGuid=" + manifest.targetPartitionGuid + L".";
        return false;
    }
    plan.targetPart = *target;

    if (!EnsureVolumeMountedRoot(*target, targetMountGuard, plan.targetRoot, err)) {
        return false;
    }

    if (ToLower(plan.targetRoot).starts_with(L"x:")) {
        err = L"Safety guard blocked: Target partition resolved to WinPE RAMDisk (X:\\).";
        return false;
    }

    if (!dryRun && !FileExistsW(L"X:\\Windows\\System32\\wpeutil.exe")) {
        wchar_t sysDriveBuf[16]{};
        DWORD sdLen = GetEnvironmentVariableW(L"SystemDrive", sysDriveBuf, ARRAYSIZE(sysDriveBuf));
        if (sdLen >= 2 && ToLower(StripTrailingSlash(plan.targetRoot)) == ToLower(StripTrailingSlash(sysDriveBuf))) {
            err = L"Safety guard blocked: Cannot overwrite live desktop SystemDrive (" + std::wstring(sysDriveBuf) + L") outside WinPE.";
            return false;
        }
    }

    // 2. Resolve Source partition by DiskGuid + PartitionGuid
    const DiskPartitionGuidEntry* source = FindPartitionByGuidOrFallback(
        allPartitions,
        manifest.sourceDiskGuid,
        manifest.sourcePartitionGuid);

    if (source) {
        plan.sourcePart = *source;
        plan.hasSourcePart = true;

        std::wstring sourceRoot;
        if (!EnsureVolumeMountedRoot(*source, sourceMountGuard, sourceRoot, err)) {
            return false;
        }

        if (!manifest.sourceImageRelativePath.empty()) {
            if (!CombineRelPathSafe(sourceRoot, manifest.sourceImageRelativePath, plan.sourceImagePath, err)) {
                return false;
            }
        }
        if (!manifest.driversRelativePath.empty()) {
            if (!CombineRelPathSafe(sourceRoot, manifest.driversRelativePath, plan.driversPath, err)) {
                return false;
            }
        }
        if (!manifest.unattendRelativePath.empty()) {
            if (!CombineRelPathSafe(sourceRoot, manifest.unattendRelativePath, plan.unattendPath, err)) {
                return false;
            }
        }
    }

    if ((plan.sourceImagePath.empty() || !FileExistsW(plan.sourceImagePath)) &&
        !manifest.sourceImageFallbackPath.empty() &&
        !HasUnsafeCliChars(manifest.sourceImageFallbackPath) &&
        FileExistsW(manifest.sourceImageFallbackPath)) {
        plan.sourceImagePath = StripTrailingSlash(manifest.sourceImageFallbackPath);
    }

    if (plan.sourceImagePath.empty()) {
        err = L"Source image path could not be resolved from SourceDiskGuid/SourcePartitionGuid or fallback path.";
        return false;
    }

    if (!FileExistsW(plan.sourceImagePath)) {
        err = L"Resolved source image file does not exist: " + plan.sourceImagePath;
        return false;
    }

    // Safety guard: block if Target Volume == Source Volume
    if (plan.hasSourcePart &&
        !plan.targetPart.volumeGuidPath.empty() &&
        ToLower(plan.targetPart.volumeGuidPath) == ToLower(plan.sourcePart.volumeGuidPath)) {
        err = L"Safety guard blocked: Resolved Target volume equals Source volume (" + plan.targetPart.volumeGuidPath + L").";
        return false;
    }
    if (plan.sourceImagePath.size() >= 2 && plan.sourceImagePath[1] == L':' &&
        ToLower(StripTrailingSlash(plan.targetRoot)) ==
        ToLower(StripTrailingSlash(plan.sourceImagePath.substr(0, 2)))) {
        err = L"Safety guard blocked: Target root equals Source image volume (" + plan.targetRoot + L").";
        return false;
    }

    // 3. Determine bcdboot /f mode
    if (!manifest.bootRepairMode.empty()) {
        std::wstring modeUpper;
        if (!IsAllowedBootRepairMode(manifest.bootRepairMode, modeUpper)) {
            err = L"Disallowed bootRepairMode: " + manifest.bootRepairMode;
            return false;
        }
        plan.bootRepairMode = modeUpper;
    } else {
        plan.bootRepairMode = (target->partitionStyle == L"MBR") ? L"BIOS" : L"UEFI";
    }

    // 4. Resolve ESP partition (UEFI only) or active system partition (BIOS / MBR)
    plan.hasEspPart = false;
    if (plan.bootRepairMode == L"UEFI" && target->partitionStyle != L"MBR") {
        const DiskPartitionGuidEntry* esp = nullptr;
        if (!IsZeroOrEmptyGuid(manifest.espDiskGuid) || !IsZeroOrEmptyGuid(manifest.espPartitionGuid)) {
            esp = FindPartitionByGuidOrFallback(allPartitions, manifest.espDiskGuid, manifest.espPartitionGuid);
        }
        if (!esp && target->partitionStyle == L"GPT") {
            esp = FindFirstEspOnDisk(allPartitions, target->diskNumber);
        }

        if (esp) {
            plan.espPart = *esp;
            plan.hasEspPart = true;
            if (!EnsureVolumeMountedRoot(*esp, espMountGuard, plan.espRoot, err)) {
                return false;
            }
        } else {
            err = L"Failed to resolve EFI System Partition (ESP) on GPT target disk.";
            return false;
        }
    } else {
        plan.espRoot = plan.targetRoot;
    }

    // 5. Imaging tool selection (wimlib-imagex preferred, dism fallback)
    std::wstring wimlib = FindToolInPathOrSibling(L"wimlib-imagex.exe");
    plan.imagingTool = wimlib.empty() ? L"dism.exe" : wimlib;

    return true;
}

inline int ExecuteAgent(const AgentOptions& opts) {
    auto allPartitions = EnumerateAllDiskPartitionGuids();

    if (opts.listGuids) {
        PrintGuidTable(allPartitions);
        return 0;
    }

    std::wstring taskFile = opts.taskPath.empty() ? DiscoverDefaultTaskPath() : opts.taskPath;
    if (taskFile.empty() || !FileExistsW(taskFile)) {
        std::wcerr << L"[ERROR] Task manifest not found. Pass --task \"<path>\" or place jsyos_pe_task.json in workspace.\n";
        return 1;
    }

    PeTaskManifest manifest;
    std::wstring err;
    if (!LoadPeTaskManifest(taskFile, manifest, err)) {
        std::wcerr << L"[ERROR] Invalid task manifest (" << taskFile << L"): " << err << L"\n";
        return 1;
    }

    TempMountGuard targetGuard;
    TempMountGuard sourceGuard;
    TempMountGuard espGuard;
    ResolvedPathsPlan plan;

    if (!ValidateAndResolvePlan(manifest, allPartitions, targetGuard, sourceGuard, espGuard, plan, opts.dryRun, err)) {
        std::wcerr << L"[ERROR] " << err << L"\n";
        return 1;
    }

    std::wcout << L"=== JSYOS PE Unattended Agent ===\n"
               << L"Task ID      : " << manifest.taskId << L" (mode=" << manifest.mode << L")\n"
               << L"Target       : Disk " << plan.targetPart.diskNumber << L" Part " << plan.targetPart.partitionNumber
               << L" [" << plan.targetPart.partitionStyle << L"] -> " << plan.targetRoot << L"\n"
               << L"  TargetGUID : " << plan.targetPart.partitionGuid << L"\n"
               << L"Source Image : " << plan.sourceImagePath << L" (Index " << manifest.imageIndex << L")\n"
               << L"ESP / Boot   : " << plan.espRoot << L" (bcdboot /f " << plan.bootRepairMode << L")\n"
               << L"Imaging Tool : " << plan.imagingTool << L"\n"
               << L"Format Target: " << (manifest.formatTargetBeforeApply ? L"YES" : L"NO") << L"\n"
               << L"Auto Reboot  : " << (manifest.autoRebootAfterComplete ? L"YES" : L"NO") << L"\n";

    if (opts.dryRun) {
        std::wcout << L"[DRY-RUN] Manifest and Disk/Partition GUID resolution succeeded. Planned commands:\n";
        if (manifest.formatTargetBeforeApply) {
            std::wcout << L"  format.com " << StripTrailingSlash(plan.targetRoot) << L" /fs:" << manifest.formatFileSystem << L" /q /y\n";
        }
        if (ToLower(plan.imagingTool).find(L"wimlib") != std::wstring::npos) {
            std::wcout << L"  \"" << plan.imagingTool << L"\" apply \"" << plan.sourceImagePath << L"\" "
                       << manifest.imageIndex << L" \"" << StripTrailingSlash(plan.targetRoot) << L"\"\n";
        } else {
            std::wcout << L"  dism.exe /English /Apply-Image /ImageFile:\"" << plan.sourceImagePath
                       << L"\" /Index:" << manifest.imageIndex << L" /ApplyDir:\"" << plan.targetRoot << L"\"\n";
        }
        if (!plan.driversPath.empty()) {
            std::wcout << L"  dism.exe /English /Image:\"" << StripTrailingSlash(plan.targetRoot)
                       << L"\" /Add-Driver /Driver:\"" << plan.driversPath << L"\" /Recurse\n";
        }
        if (!plan.unattendPath.empty()) {
            std::wcout << L"  copy \"" << plan.unattendPath << L"\" -> \"" << plan.targetRoot << L"Windows\\Panther\\unattend.xml\"\n";
        }
        std::wcout << L"  bcdboot.exe \"" << StripTrailingSlash(plan.targetRoot) << L"\\Windows\" /s "
                   << StripTrailingSlash(plan.espRoot) << L" /f " << plan.bootRepairMode << L"\n";
        if (manifest.removeTempPeEntryOnComplete && !manifest.peBcdLoaderGuid.empty()) {
            std::wcout << L"  bcdedit.exe /delete " << manifest.peBcdLoaderGuid << L" /f\n";
        }
        return 0;
    }

    int countdown = opts.countdownOverride >= 0 ? opts.countdownOverride : manifest.countdownSeconds;
    if (!RunCancellableCountdown(countdown)) {
        return 2;
    }

    auto failNoReboot = [&](const std::wstring& msg, int code) -> int {
        std::wcerr << L"\n[FATAL] " << msg << L"\n";
        std::wcerr << L"Deployment halted. Auto-reboot is DISABLED on error.\n";
        if (countdown > 0 && IsInteractiveConsoleInput()) {
            std::wcout << L"Press any key to exit to shell...\n";
            _getwch();
        }
        return code == 0 ? 1 : code;
    };

    // Step 1: Optional quick format
    if (manifest.formatTargetBeforeApply) {
        std::wstring fmtArgs = StripTrailingSlash(plan.targetRoot) + L" /fs:" + manifest.formatFileSystem + L" /q /y";
        int rc = RunExternalCommand(L"format.com", fmtArgs);
        if (rc != 0) {
            return failNoReboot(L"Quick format failed with exit code " + std::to_wstring(rc), rc);
        }
    }

    // Step 2: Apply WIM/ESD image
    {
        int rc = 1;
        if (ToLower(plan.imagingTool).find(L"wimlib") != std::wstring::npos) {
            std::wstring args = L"apply \"" + plan.sourceImagePath + L"\" " + std::to_wstring(manifest.imageIndex) +
                                L" \"" + StripTrailingSlash(plan.targetRoot) + L"\"";
            rc = RunExternalCommand(plan.imagingTool, args);
        } else {
            std::wstring args = L"/English /Apply-Image /ImageFile:\"" + plan.sourceImagePath +
                                L"\" /Index:" + std::to_wstring(manifest.imageIndex) +
                                L" /ApplyDir:\"" + plan.targetRoot + L"\"";
            rc = RunExternalCommand(L"dism.exe", args);
        }
        if (rc != 0) {
            return failNoReboot(L"Image apply failed with exit code " + std::to_wstring(rc), rc);
        }
    }

    // Step 3: Inject drivers (optional)
    if (!plan.driversPath.empty() && DirExistsW(plan.driversPath)) {
        std::wstring drvArgs = L"/English /Image:\"" + StripTrailingSlash(plan.targetRoot) +
                               L"\" /Add-Driver /Driver:\"" + plan.driversPath + L"\" /Recurse";
        int rc = RunExternalCommand(L"dism.exe", drvArgs);
        if (rc != 0) {
            return failNoReboot(L"Driver injection failed with exit code " + std::to_wstring(rc), rc);
        }
    }

    // Step 4: Copy autounattend.xml -> <target>\Windows\Panther\unattend.xml
    if (!plan.unattendPath.empty() && FileExistsW(plan.unattendPath)) {
        std::wstring pantherDir = plan.targetRoot + L"Windows\\Panther";
        std::error_code ec;
        std::filesystem::create_directories(pantherDir, ec);
        std::wstring destUnattend = pantherDir + L"\\unattend.xml";
        if (!CopyFileW(plan.unattendPath.c_str(), destUnattend.c_str(), FALSE)) {
            return failNoReboot(L"Failed to copy unattend.xml to " + destUnattend, static_cast<int>(GetLastError()));
        }
        std::wcout << L"[OK] Copied unattend.xml -> " << destUnattend << L"\n";
    }

    // Step 5: Repair boot via bcdboot
    {
        std::wstring winDir = StripTrailingSlash(plan.targetRoot) + L"\\Windows";
        std::wstring bcdArgs = L"\"" + winDir + L"\" /s " + StripTrailingSlash(plan.espRoot) + L" /f " + plan.bootRepairMode;
        int rc = RunExternalCommand(L"bcdboot.exe", bcdArgs);
        if (rc != 0) {
            return failNoReboot(L"bcdboot.exe failed with exit code " + std::to_wstring(rc), rc);
        }
    }

    // Step 6: Clean temporary PE BCD entry only after full success
    if (manifest.removeTempPeEntryOnComplete && !manifest.peBcdLoaderGuid.empty()) {
        RunExternalCommand(L"bcdedit.exe", L"/displayorder " + manifest.peBcdLoaderGuid + L" /remove");
        RunExternalCommand(L"bcdedit.exe", L"/bootsequence " + manifest.peBcdLoaderGuid + L" /remove");
        RunExternalCommand(L"bcdedit.exe", L"/delete " + manifest.peBcdLoaderGuid + L" /f");
        if (!manifest.peBcdSdiGuid.empty()) {
            RunExternalCommand(L"bcdedit.exe", L"/delete " + manifest.peBcdSdiGuid + L" /f");
        }
    }

    espGuard.Release();
    sourceGuard.Release();
    targetGuard.Release();

    std::wcout << L"\n[SUCCESS] OS deployment and boot repair completed successfully!\n";
    if (manifest.autoRebootAfterComplete) {
        std::wcout << L"[REBOOT] Rebooting system...\n";
        if (FileExistsW(L"X:\\Windows\\System32\\wpeutil.exe")) {
            RunExternalCommand(L"wpeutil.exe", L"reboot");
        } else {
            RunExternalCommand(L"shutdown.exe", L"/r /t 0");
        }
    }

    return 0;
}

} // namespace jsyos::pe
