#pragma once

#include "disk_guid.hpp"
#include "pe_task.hpp"
#include <conio.h>
#include <io.h>
#include <stdio.h>
#include <atomic>
#include <filesystem>
#include <functional>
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
    bool forceGui = false;
    bool forceCli = false;
};

struct ResolvedPathsPlan {
    DiskPartitionGuidEntry targetPart;
    DiskPartitionGuidEntry sourcePart;
    bool hasSourcePart = false;
    DiskPartitionGuidEntry espPart;
    bool hasEspPart = false;

    std::wstring targetRoot;      // e.g. D:\ or temporary mount root
    std::wstring sourceImagePath; // resolved full path to WIM/ESD/ISO/GHO
    std::wstring driversPath;     // optional full path
    std::wstring unattendPath;    // optional full path
    std::wstring wifiProfilesPath;// optional full path
    std::wstring espRoot;         // e.g. E:\ or temporary mount root
    std::wstring bootRepairMode;  // UEFI, BIOS, ALL
    std::wstring imagingTool;     // wimlib-imagex.exe or dism.exe

    // Backup mode fields
    DiskPartitionGuidEntry backupDestPart;
    bool hasBackupDestPart = false;
    std::wstring backupDestPath;  // full .wim path (may not exist yet)
    std::wstring backupCompression;
    std::wstring backupImageName;

    bool isIsoSource = false;
    bool isGhoSource = false;
};

struct ExecutionCallbacks {
    std::function<void(const std::wstring& line)> onLog;
    std::function<void(int percent, const std::wstring& stage)> onProgress;
    std::atomic<bool>* cancelRequested = nullptr;
    bool hideChildWindows = false;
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

inline std::wstring GetExtensionLower(const std::wstring& path) {
    size_t dot = path.find_last_of(L'.');
    size_t slash = path.find_last_of(L"\\/");
    if (dot == std::wstring::npos || (slash != std::wstring::npos && dot < slash)) {
        return L"";
    }
    return ToLower(path.substr(dot));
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

inline bool IsStdoutRedirected() {
    return _isatty(_fileno(stdout)) == 0;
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

inline bool IsRunningInWinPe() {
    return FileExistsW(L"X:\\Windows\\System32\\wpeutil.exe");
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

    std::wstring ghostSibling = exeDir + L"\\..\\tools\\ghost\\" + exeName;
    if (FileExistsW(ghostSibling)) return ghostSibling;

    std::wstring workspaceTools = exeDir + L"\\..\\workspace\\tools\\" + exeName;
    if (FileExistsW(workspaceTools)) return workspaceTools;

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

    bool inWinPe = IsRunningInWinPe();
    DWORD drives = GetLogicalDrives();
    for (int i = 2; i < 26; ++i) { // C..Z
        if ((drives & (1u << i)) == 0) continue;
        wchar_t root[4] = { static_cast<wchar_t>(L'A' + i), L':', L'\\', L'\0' };
        UINT dt = GetDriveTypeW(root);
        if (dt != DRIVE_FIXED && !(inWinPe && dt == DRIVE_REMOVABLE)) continue;

        std::wstring base(root);
        const wchar_t* rels[] = {
            L"JSYOS_New\\workspace\\jsyos_pe_task.json",
            L"JSYOS\\workspace\\jsyos_pe_task.json",
            L"workspace\\jsyos_pe_task.json",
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
        std::wstring sysCand = EnsureTrailingSlash(std::wstring(sysDir, len)) + exe;
        if (FileExistsW(sysCand)) return sysCand;
    }

    std::wstring found = FindToolInPathOrSibling(exe.c_str());
    return found.empty() ? exe : found;
}

inline int TryExtractPercentFromLine(const std::wstring& line) {
    size_t pctPos = line.find(L'%');
    if (pctPos == std::wstring::npos || pctPos == 0) return -1;
    size_t start = pctPos;
    while (start > 0 && (std::iswdigit(line[start - 1]) || line[start - 1] == L'.')) {
        --start;
    }
    if (start == pctPos) return -1;
    try {
        double v = std::stod(line.substr(start, pctPos - start));
        if (v < 0.0) v = 0.0;
        if (v > 100.0) v = 100.0;
        return static_cast<int>(v);
    } catch (...) {
        return -1;
    }
}

inline int RunExternalCommandEx(
    const std::wstring& exe,
    const std::wstring& args,
    const ExecutionCallbacks& cb,
    std::wstring* capturedOutput = nullptr,
    bool echoCommand = true) {

    std::wstring appPath = ResolveApplicationPath(exe);
    std::wstring cmdLine = args.empty()
        ? (L"\"" + appPath + L"\"")
        : (L"\"" + appPath + L"\" " + args);

    if (echoCommand) {
        std::wstring execLine = L"[EXEC] " + cmdLine;
        if (cb.onLog) cb.onLog(execLine);
        else std::wcout << execLine << L"\n";
    }

    bool capturePipes = static_cast<bool>(cb.onLog) || capturedOutput != nullptr || cb.hideChildWindows;
    if (!capturePipes) {
        STARTUPINFOW si{};
        si.cb = sizeof(si);
        PROCESS_INFORMATION pi{};
        std::vector<wchar_t> mutableCmd(cmdLine.begin(), cmdLine.end());
        mutableCmd.push_back(L'\0');

        if (!CreateProcessW(appPath.c_str(), mutableCmd.data(), nullptr, nullptr, FALSE, 0, nullptr, nullptr, &si, &pi)) {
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

    SECURITY_ATTRIBUTES sa{};
    sa.nLength = sizeof(sa);
    sa.bInheritHandle = TRUE;
    HANDLE hRead = nullptr, hWrite = nullptr;
    if (!CreatePipe(&hRead, &hWrite, &sa, 0)) {
        return static_cast<int>(GetLastError());
    }
    SetHandleInformation(hRead, HANDLE_FLAG_INHERIT, 0);

    STARTUPINFOW si{};
    si.cb = sizeof(si);
    si.dwFlags = STARTF_USESTDHANDLES | (cb.hideChildWindows ? STARTF_USESHOWWINDOW : 0);
    si.wShowWindow = cb.hideChildWindows ? SW_HIDE : SW_SHOWDEFAULT;
    si.hStdOutput = hWrite;
    si.hStdError = hWrite;
    si.hStdInput = nullptr;

    PROCESS_INFORMATION pi{};
    std::vector<wchar_t> mutableCmd(cmdLine.begin(), cmdLine.end());
    mutableCmd.push_back(L'\0');

    DWORD createFlags = cb.hideChildWindows ? CREATE_NO_WINDOW : 0;
    if (!CreateProcessW(
            appPath.c_str(),
            mutableCmd.data(),
            nullptr,
            nullptr,
            TRUE,
            createFlags,
            nullptr,
            nullptr,
            &si,
            &pi)) {
        DWORD err = GetLastError();
        CloseHandle(hWrite);
        CloseHandle(hRead);
        std::wstring msg = L"[ERROR] CreateProcessW failed for " + appPath + L" (Win32=" + std::to_wstring(err) + L")";
        if (cb.onLog) cb.onLog(msg);
        else std::wcerr << msg << L"\n";
        return static_cast<int>(err == 0 ? 1 : err);
    }
    CloseHandle(hWrite);

    std::string pending;
    char buf[4096]{};
    DWORD bytesRead = 0;

    auto flushLine = [&](const std::string& rawLine) {
        if (rawLine.empty()) return;
        // Convert UTF-8 or OEM/ACP cleanly
        int needed = MultiByteToWideChar(CP_UTF8, MB_ERR_INVALID_CHARS, rawLine.data(), static_cast<int>(rawLine.size()), nullptr, 0);
        UINT cp = CP_UTF8;
        if (needed <= 0) {
            cp = GetOEMCP();
            needed = MultiByteToWideChar(cp, 0, rawLine.data(), static_cast<int>(rawLine.size()), nullptr, 0);
        }
        std::wstring wline;
        if (needed > 0) {
            wline.resize(static_cast<size_t>(needed));
            MultiByteToWideChar(cp, 0, rawLine.data(), static_cast<int>(rawLine.size()), wline.data(), needed);
        }
        wline = Trim(wline);
        if (wline.empty()) return;

        if (capturedOutput) {
            *capturedOutput += wline + L"\r\n";
        }

        int pct = TryExtractPercentFromLine(wline);
        if (pct >= 0 && cb.onProgress) {
            cb.onProgress(pct, wline);
        }
        if (cb.onLog) {
            cb.onLog(wline);
        }
    };

    while (true) {
        if (cb.cancelRequested && cb.cancelRequested->load()) {
            TerminateProcess(pi.hProcess, 1223);
            break;
        }
        DWORD avail = 0;
        if (!PeekNamedPipe(hRead, nullptr, 0, nullptr, &avail, nullptr)) {
            break;
        }
        if (avail == 0) {
            if (WaitForSingleObject(pi.hProcess, 50) == WAIT_OBJECT_0) {
                // Drain remaining bytes
                while (PeekNamedPipe(hRead, nullptr, 0, nullptr, &avail, nullptr) && avail > 0) {
                    if (!ReadFile(hRead, buf, sizeof(buf), &bytesRead, nullptr) || bytesRead == 0) break;
                    pending.append(buf, bytesRead);
                }
                break;
            }
            continue;
        }
        if (!ReadFile(hRead, buf, sizeof(buf), &bytesRead, nullptr) || bytesRead == 0) {
            break;
        }
        pending.append(buf, bytesRead);
        size_t pos = 0;
        while (pos < pending.size()) {
            size_t nl = pending.find_first_of("\r\n", pos);
            if (nl == std::string::npos) break;
            flushLine(pending.substr(pos, nl - pos));
            pos = nl + 1;
        }
        if (pos > 0) {
            pending.erase(0, pos);
        }
    }
    if (!pending.empty()) {
        flushLine(pending);
    }

    CloseHandle(hRead);
    WaitForSingleObject(pi.hProcess, INFINITE);
    DWORD exitCode = 1;
    GetExitCodeProcess(pi.hProcess, &exitCode);
    CloseHandle(pi.hThread);
    CloseHandle(pi.hProcess);
    return static_cast<int>(exitCode);
}

inline int RunExternalCommand(const std::wstring& exe, const std::wstring& args, bool echoCommand = true) {
    ExecutionCallbacks cb;
    return RunExternalCommandEx(exe, args, cb, nullptr, echoCommand);
}

inline bool RunCancellableCountdown(int seconds) {
    if (seconds <= 0) return true;
    bool interactive = IsInteractiveConsoleInput();
    std::wcout << L"\nStarting unattended OS task in " << seconds << L" seconds...\n";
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

// ============================================================================
// RAII ISO Mount Guard (dynamically loads virtdisk.dll, fallback PowerShell)
// ============================================================================
struct IsoMountGuard {
    HANDLE hVhd = INVALID_HANDLE_VALUE;
    std::wstring mountedIsoPath;
    std::wstring mountedDriveRoot; // e.g. L"G:\\"
    bool usedPowerShell = false;

    ~IsoMountGuard() {
        Release();
    }

    void Release() {
        if (hVhd != INVALID_HANDLE_VALUE) {
            HMODULE hVirt = LoadLibraryW(L"virtdisk.dll");
            if (hVirt) {
                using FnDetachVirtualDisk = DWORD(WINAPI*)(HANDLE, DWORD, ULONG);
                auto pDetach = reinterpret_cast<FnDetachVirtualDisk>(GetProcAddress(hVirt, "DetachVirtualDisk"));
                if (pDetach) {
                    pDetach(hVhd, 0, 0);
                }
                FreeLibrary(hVirt);
            }
            CloseHandle(hVhd);
            hVhd = INVALID_HANDLE_VALUE;
        } else if (usedPowerShell && !mountedIsoPath.empty()) {
            ExecutionCallbacks cb;
            cb.hideChildWindows = true;
            std::wstring psArgs = L"-NoProfile -ExecutionPolicy Bypass -Command \"Dismount-DiskImage -ImagePath '" +
                mountedIsoPath + L"' -ErrorAction SilentlyContinue\"";
            RunExternalCommandEx(L"powershell.exe", psArgs, cb, nullptr, false);
        }
        usedPowerShell = false;
        mountedIsoPath.clear();
        mountedDriveRoot.clear();
    }

    bool MountAndFindWim(std::wstring isoPath, std::wstring& outWimOrEsdPath, const ExecutionCallbacks& cb, std::wstring& err) {
        Release();
        mountedIsoPath = isoPath;

        // Snapshot existing drive letters
        DWORD beforeMask = GetLogicalDrives();

        bool virtMounted = false;
        HMODULE hVirt = LoadLibraryW(L"virtdisk.dll");
        if (hVirt) {
            struct VIRTUAL_STORAGE_TYPE_MIN {
                ULONG DeviceId;
                GUID VendorId;
            };
            // VIRTUAL_STORAGE_TYPE_DEVICE_ISO = 1, VIRTUAL_STORAGE_TYPE_VENDOR_MICROSOFT = {ec984aec-a0f9-47e9-901f-71415a66345b}
            static const GUID kMsVendor = { 0xec984aec, 0xa0f9, 0x47e9, { 0x90, 0x1f, 0x71, 0x41, 0x5a, 0x66, 0x34, 0x5b } };
            VIRTUAL_STORAGE_TYPE_MIN vst{ 1, kMsVendor };

            using FnOpenVirtualDisk = DWORD(WINAPI*)(const void*, PCWSTR, DWORD, DWORD, const void*, HANDLE*);
            using FnAttachVirtualDisk = DWORD(WINAPI*)(HANDLE, void*, DWORD, ULONG, const void*, void*);

            auto pOpen = reinterpret_cast<FnOpenVirtualDisk>(GetProcAddress(hVirt, "OpenVirtualDisk"));
            auto pAttach = reinterpret_cast<FnAttachVirtualDisk>(GetProcAddress(hVirt, "AttachVirtualDisk"));
            if (pOpen && pAttach) {
                // VIRTUAL_DISK_ACCESS_READ = 0x000d0000, VIRTUAL_DISK_ACCESS_ATTACH_RO = 0x00010000 -> 0x000d0000 | 0x00010000
                // ATTACH_VIRTUAL_DISK_FLAG_READ_ONLY = 0x00000001
                HANDLE hDisk = INVALID_HANDLE_VALUE;
                DWORD rc = pOpen(&vst, isoPath.c_str(), 0x000f0000 /*READ|ATTACH_RO|GET_INFO*/, 0, nullptr, &hDisk);
                if (rc == ERROR_SUCCESS && hDisk != INVALID_HANDLE_VALUE) {
                    DWORD attachRc = pAttach(hDisk, nullptr, 0x00000001 /*READ_ONLY*/, 0, nullptr, nullptr);
                    if (attachRc == ERROR_SUCCESS) {
                        hVhd = hDisk;
                        virtMounted = true;
                        for (int wait = 0; wait < 20; ++wait) {
                            DWORD afterMask = GetLogicalDrives();
                            DWORD diff = afterMask & ~beforeMask;
                            if (diff != 0) break;
                            Sleep(250);
                        }
                    } else {
                        CloseHandle(hDisk);
                    }
                }
            }
            FreeLibrary(hVirt);
        }

        if (!virtMounted) {
            std::wstring psOut;
            std::wstring safeIso = isoPath;
            for (size_t pos = 0; (pos = safeIso.find(L'\'', pos)) != std::wstring::npos; pos += 2) {
                safeIso.replace(pos, 1, L"''");
            }
            std::wstring psArgs = L"-NoProfile -ExecutionPolicy Bypass -Command \""
                "$img = Mount-DiskImage -ImagePath '" + safeIso + L"' -PassThru; "
                "($img | Get-Volume).DriveLetter\"";
            ExecutionCallbacks psCb = cb;
            psCb.hideChildWindows = true;
            int rc = RunExternalCommandEx(L"powershell.exe", psArgs, psCb, &psOut, false);
            if (rc == 0) {
                usedPowerShell = true;
                std::wstring letter = Trim(psOut);
                if (!letter.empty() && std::iswalpha(letter[0])) {
                    mountedDriveRoot = std::wstring(1, static_cast<wchar_t>(std::towupper(letter[0]))) + L":\\";
                }
            }
        }

        // Locate drive letter (either newly added or any CDROM containing \sources\install.wim|esd)
        if (mountedDriveRoot.empty()) {
            DWORD afterMask = GetLogicalDrives();
            DWORD diff = afterMask & ~beforeMask;
            for (int pass = 0; pass < 2 && mountedDriveRoot.empty(); ++pass) {
                DWORD mask = (pass == 0) ? diff : afterMask;
                for (int i = 2; i < 26; ++i) {
                    if ((mask & (1u << i)) == 0) continue;
                    wchar_t root[4] = { static_cast<wchar_t>(L'A' + i), L':', L'\\', L'\0' };
                    if (pass == 1 && GetDriveTypeW(root) != DRIVE_CDROM) continue;
                    std::wstring wimCand = std::wstring(root) + L"sources\\install.wim";
                    std::wstring esdCand = std::wstring(root) + L"sources\\install.esd";
                    if (FileExistsW(wimCand) || FileExistsW(esdCand)) {
                        mountedDriveRoot = root;
                        break;
                    }
                }
            }
        }

        if (mountedDriveRoot.empty()) {
            err = L"无法挂载 ISO 或在挂载盘符中未找到 \\sources\\install.wim / install.esd: " + isoPath;
            Release();
            return false;
        }

        std::wstring wimPath = mountedDriveRoot + L"sources\\install.wim";
        std::wstring esdPath = mountedDriveRoot + L"sources\\install.esd";
        if (FileExistsW(wimPath)) {
            outWimOrEsdPath = wimPath;
            return true;
        }
        if (FileExistsW(esdPath)) {
            outWimOrEsdPath = esdPath;
            return true;
        }

        err = L"已挂载 ISO (" + mountedDriveRoot + L")，但缺少 sources\\install.wim 或 install.esd。";
        Release();
        return false;
    }
};

// ============================================================================
// RAII Offline Registry Hive Patcher (deterministic reg load / unload)
// ============================================================================
struct RegHiveGuard {
    std::wstring subkeyName;
    bool loaded = false;

    ~RegHiveGuard() {
        Unload();
    }

    bool Load(const std::wstring& hiveFilePath, const std::wstring& mountName, const ExecutionCallbacks& cb) {
        Unload();
        if (!FileExistsW(hiveFilePath)) return false;
        subkeyName = mountName;
        ExecutionCallbacks quiet = cb;
        quiet.hideChildWindows = true;
        std::wstring args = L"load HKLM\\" + subkeyName + L" \"" + hiveFilePath + L"\"";
        int rc = RunExternalCommandEx(L"reg.exe", args, quiet, nullptr, false);
        loaded = (rc == 0);
        return loaded;
    }

    void Unload() {
        if (!loaded || subkeyName.empty()) return;
        ExecutionCallbacks quiet;
        quiet.hideChildWindows = true;
        for (int attempt = 0; attempt < 3; ++attempt) {
            int rc = RunExternalCommandEx(L"reg.exe", L"unload HKLM\\" + subkeyName, quiet, nullptr, false);
            if (rc == 0) break;
            Sleep(150);
        }
        loaded = false;
        subkeyName.clear();
    }

    bool SetDword(const std::wstring& relativePath, const wchar_t* valueName, DWORD val) const {
        if (!loaded) return false;
        std::wstring full = subkeyName + L"\\" + relativePath;
        HKEY hKey = nullptr;
        LONG rc = RegCreateKeyExW(HKEY_LOCAL_MACHINE, full.c_str(), 0, nullptr, REG_OPTION_NON_VOLATILE, KEY_SET_VALUE, nullptr, &hKey, nullptr);
        if (rc != ERROR_SUCCESS) return false;
        rc = RegSetValueExW(hKey, valueName, 0, REG_DWORD, reinterpret_cast<const BYTE*>(&val), sizeof(val));
        RegCloseKey(hKey);
        return rc == ERROR_SUCCESS;
    }

    bool SetString(const std::wstring& relativePath, const wchar_t* valueName, const std::wstring& val) const {
        if (!loaded) return false;
        std::wstring full = subkeyName + L"\\" + relativePath;
        HKEY hKey = nullptr;
        LONG rc = RegCreateKeyExW(HKEY_LOCAL_MACHINE, full.c_str(), 0, nullptr, REG_OPTION_NON_VOLATILE, KEY_SET_VALUE, nullptr, &hKey, nullptr);
        if (rc != ERROR_SUCCESS) return false;
        DWORD cb = static_cast<DWORD>((val.size() + 1) * sizeof(wchar_t));
        rc = RegSetValueExW(hKey, valueName, 0, REG_SZ, reinterpret_cast<const BYTE*>(val.c_str()), cb);
        RegCloseKey(hKey);
        return rc == ERROR_SUCCESS;
    }
};

inline void ApplyOfflineRegistryPatches(
    const std::wstring& targetRoot,
    bool skipOobeStraightToDesktop,
    bool bypassWin11Requirements,
    bool classicContextMenu,
    bool disableTelemetry,
    bool removeBloatware,
    bool disableDefender,
    const ExecutionCallbacks& cb) {

    auto log = [&](const std::wstring& s) {
        if (cb.onLog) cb.onLog(s);
        else std::wcout << s << L"\n";
    };

    std::wstring cleanTarget = EnsureTrailingSlash(targetRoot);

    if (skipOobeStraightToDesktop || disableTelemetry || removeBloatware || disableDefender) {
        std::wstring swHive = cleanTarget + L"Windows\\System32\\config\\SOFTWARE";
        RegHiveGuard swGuard;
        if (swGuard.Load(swHive, L"JSYOS_OFFLINE_SW", cb)) {
            if (skipOobeStraightToDesktop) {
                swGuard.SetDword(L"Microsoft\\Windows\\CurrentVersion\\OOBE", L"BypassNRO", 1);
                swGuard.SetDword(L"Policies\\Microsoft\\Windows\\OOBE", L"DisablePrivacyExperience", 1);
                swGuard.SetDword(L"Microsoft\\Windows\\CurrentVersion\\Policies\\System", L"EnableFirstLogonAnimation", 0);
                log(L"[OK] Stamped offline OOBE BypassNRO / DisablePrivacyExperience in SOFTWARE hive.");
            }
            if (disableTelemetry) {
                swGuard.SetDword(L"Policies\\Microsoft\\Windows\\DataCollection", L"AllowTelemetry", 0);
            }
            if (removeBloatware) {
                swGuard.SetDword(L"Policies\\Microsoft\\Windows\\CloudContent", L"DisableWindowsConsumerFeatures", 1);
            }
            if (disableDefender) {
                swGuard.SetDword(L"Policies\\Microsoft\\Windows Defender", L"DisableAntiSpyware", 1);
                swGuard.SetDword(L"Policies\\Microsoft\\Windows Defender\\Spynet", L"SpynetReporting", 0);
                swGuard.SetDword(L"Policies\\Microsoft\\Windows Defender\\Spynet", L"SubmitSamplesConsent", 2);
            }
        }
    }

    if (bypassWin11Requirements) {
        std::wstring sysHive = cleanTarget + L"Windows\\System32\\config\\SYSTEM";
        RegHiveGuard sysGuard;
        if (sysGuard.Load(sysHive, L"JSYOS_OFFLINE_SYS", cb)) {
            sysGuard.SetDword(L"Setup\\LabConfig", L"BypassTPMCheck", 1);
            sysGuard.SetDword(L"Setup\\LabConfig", L"BypassRAMCheck", 1);
            sysGuard.SetDword(L"Setup\\LabConfig", L"BypassSecureBootCheck", 1);
            sysGuard.SetDword(L"Setup\\LabConfig", L"BypassCPUCheck", 1);
            sysGuard.SetDword(L"Setup\\LabConfig", L"BypassStorageCheck", 1);
            sysGuard.SetDword(L"Setup\\MoSetup", L"AllowUpgradesWithUnsupportedTPMOrCPU", 1);
            log(L"[OK] Stamped offline LabConfig / MoSetup Win11 bypass keys in SYSTEM hive.");
        }
    }

    if (classicContextMenu) {
        std::wstring ntUserHive = cleanTarget + L"Users\\Default\\NTUSER.DAT";
        RegHiveGuard userGuard;
        if (userGuard.Load(ntUserHive, L"JSYOS_OFFLINE_DEFUSER", cb)) {
            userGuard.SetString(L"Software\\Classes\\CLSID\\{86ca1aa0-34aa-4e8b-a509-50c905bae2a2}\\InprocServer32", nullptr, L"");
            log(L"[OK] Stamped classic Win11 right-click menu in Default NTUSER.DAT.");
        }
    }
}

inline void CopyWifiProfilesToOfflineTarget(
    const std::wstring& wifiSrcDir,
    const std::wstring& targetRoot,
    const ExecutionCallbacks& cb) {
    if (wifiSrcDir.empty() || !DirExistsW(wifiSrcDir)) return;
    std::wstring destDir = EnsureTrailingSlash(targetRoot) + L"Windows\\Temp\\JsyOsWifiProfiles";
    std::error_code ec;
    std::filesystem::create_directories(destDir, ec);
    int copied = 0;
    for (const auto& entry : std::filesystem::directory_iterator(wifiSrcDir, ec)) {
        if (!entry.is_regular_file()) continue;
        if (ToLower(entry.path().extension().wstring()) != L".xml") continue;
        std::filesystem::path destFile = std::filesystem::path(destDir) / entry.path().filename();
        if (std::filesystem::copy_file(entry.path(), destFile, std::filesystem::copy_options::overwrite_existing, ec)) {
            ++copied;
        }
    }
    if (copied > 0) {
        std::wstring msg = L"[OK] Copied " + std::to_wstring(copied) + L" WiFi profile(s) -> " + destDir;
        if (cb.onLog) cb.onLog(msg);
        else std::wcout << msg << L"\n";
    }
}

inline bool ValidateAndResolvePlan(
    const PeTaskManifest& manifest,
    const std::vector<DiskPartitionGuidEntry>& allPartitions,
    TempMountGuard& targetMountGuard,
    TempMountGuard& sourceMountGuard,
    TempMountGuard& espMountGuard,
    TempMountGuard& assetsMountGuard,
    ResolvedPathsPlan& plan,
    bool dryRun,
    std::wstring& err) {

    std::wstring normalizedFs;
    if (!IsAllowedFormatFileSystem(manifest.formatFileSystem, normalizedFs)) {
        err = L"Disallowed formatFileSystem: " + manifest.formatFileSystem;
        return false;
    }

    std::wstring normalizedMode;
    if (!IsAllowedTaskMode(manifest.mode, normalizedMode)) {
        err = L"Disallowed task mode: " + manifest.mode;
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

    std::wstring wimlib = FindToolInPathOrSibling(L"wimlib-imagex.exe");
    plan.imagingTool = wimlib.empty() ? L"dism.exe" : wimlib;

    // =========================================================================
    // Backup Mode Validation & Resolution
    // =========================================================================
    if (normalizedMode == L"backup") {
        const DiskPartitionGuidEntry* dest = FindPartitionByGuidOrFallback(
            allPartitions,
            manifest.backupDestinationDiskGuid,
            manifest.backupDestinationPartitionGuid);

        if (!dest) {
            err = L"Failed to resolve Backup destination partition by BackupDestinationDiskGuid=" +
                  manifest.backupDestinationDiskGuid + L", BackupDestinationPartitionGuid=" +
                  manifest.backupDestinationPartitionGuid + L".";
            return false;
        }
        plan.backupDestPart = *dest;
        plan.hasBackupDestPart = true;

        std::wstring destRoot;
        if (!EnsureVolumeMountedRoot(*dest, sourceMountGuard, destRoot, err)) {
            return false;
        }

        if (ToLower(destRoot).starts_with(L"x:")) {
            err = L"Safety guard blocked: Backup destination cannot be WinPE RAMDisk (X:\\).";
            return false;
        }

        if (manifest.backupDestinationRelativePath.empty()) {
            err = L"BackupDestinationRelativePath is required in backup mode.";
            return false;
        }

        if (!CombineRelPathSafe(destRoot, manifest.backupDestinationRelativePath, plan.backupDestPath, err)) {
            return false;
        }

        // Same-partition guard (Target == BackupDestination)
        if (!plan.targetPart.volumeGuidPath.empty() &&
            ToLower(plan.targetPart.volumeGuidPath) == ToLower(plan.backupDestPart.volumeGuidPath)) {
            err = L"Safety guard blocked: Target backup source volume equals Backup destination volume (" +
                  plan.targetPart.volumeGuidPath + L").";
            return false;
        }
        if (ToLower(StripTrailingSlash(plan.targetRoot)) == ToLower(StripTrailingSlash(destRoot))) {
            err = L"Safety guard blocked: Target root equals Backup destination root (" + plan.targetRoot + L").";
            return false;
        }

        plan.backupCompression = manifest.backupCompression.empty() ? L"fast" : manifest.backupCompression;
        plan.backupImageName = manifest.backupImageName.empty() ? L"JSYOS_System_Backup" : manifest.backupImageName;
        if (HasUnsafeCliChars(plan.backupImageName)) {
            err = L"Unsafe CLI characters in backupImageName.";
            return false;
        }
        return true;
    }

    // =========================================================================
    // Setup / Restore Mode Validation & Resolution
    // =========================================================================
    if (!dryRun && !IsRunningInWinPe()) {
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

    std::wstring sourceRoot;
    if (source) {
        plan.sourcePart = *source;
        plan.hasSourcePart = true;

        if (!EnsureVolumeMountedRoot(*source, sourceMountGuard, sourceRoot, err)) {
            return false;
        }

        if (!manifest.sourceImageRelativePath.empty()) {
            if (!CombineRelPathSafe(sourceRoot, manifest.sourceImageRelativePath, plan.sourceImagePath, err)) {
                return false;
            }
        }
    }

    // 2b. Resolve Assets partition (AssetsDiskGuid/AssetsPartitionGuid, falling back to Source partition)
    std::wstring assetsRoot;
    bool hasCustomAssetsPart = !IsZeroOrEmptyGuid(manifest.assetsDiskGuid) || !IsZeroOrEmptyGuid(manifest.assetsPartitionGuid);
    if (hasCustomAssetsPart) {
        const DiskPartitionGuidEntry* assetsPart = FindPartitionByGuidOrFallback(
            allPartitions,
            manifest.assetsDiskGuid,
            manifest.assetsPartitionGuid);
        if (!assetsPart) {
            err = L"Failed to resolve Assets partition by AssetsDiskGuid=" + manifest.assetsDiskGuid +
                  L", AssetsPartitionGuid=" + manifest.assetsPartitionGuid + L".";
            return false;
        }
        if (!EnsureVolumeMountedRoot(*assetsPart, assetsMountGuard, assetsRoot, err)) {
            return false;
        }
    } else {
        assetsRoot = sourceRoot;
    }

    if (!assetsRoot.empty()) {
        if (!manifest.driversRelativePath.empty()) {
            if (!CombineRelPathSafe(assetsRoot, manifest.driversRelativePath, plan.driversPath, err)) {
                return false;
            }
        }
        if (!manifest.unattendRelativePath.empty()) {
            if (!CombineRelPathSafe(assetsRoot, manifest.unattendRelativePath, plan.unattendPath, err)) {
                return false;
            }
        }
        if (!manifest.wifiProfilesRelativePath.empty()) {
            if (!CombineRelPathSafe(assetsRoot, manifest.wifiProfilesRelativePath, plan.wifiProfilesPath, err)) {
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

    std::wstring ext = GetExtensionLower(plan.sourceImagePath);
    plan.isIsoSource = (ext == L".iso");
    plan.isGhoSource = (ext == L".gho");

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

    return true;
}

inline int ExecutePlanWithCallbacks(
    const PeTaskManifest& manifest,
    const ResolvedPathsPlan& plan,
    const ExecutionCallbacks& cb,
    std::wstring& outError) {

    auto log = [&](const std::wstring& s) {
        if (cb.onLog) cb.onLog(s);
        else std::wcout << s << L"\n";
    };
    auto progress = [&](int pct, const std::wstring& stage) {
        if (cb.onProgress) cb.onProgress(pct, stage);
    };
    auto isCancelled = [&]() -> bool {
        return cb.cancelRequested && cb.cancelRequested->load();
    };

    // =========================================================================
    // BACKUP EXECUTION PATH
    // =========================================================================
    if (manifest.mode == L"backup") {
        progress(5, L"准备系统镜像备份...");
        std::filesystem::path destParent = std::filesystem::path(plan.backupDestPath).parent_path();
        if (!destParent.empty()) {
            std::error_code ec;
            std::filesystem::create_directories(destParent, ec);
        }

        std::wstring captureSrc = StripTrailingSlash(plan.targetRoot);
        if (captureSrc.size() == 2 && captureSrc[1] == L':') {
            captureSrc += L"\\";
        }

        int rc = 1;
        if (ToLower(plan.imagingTool).find(L"wimlib") != std::wstring::npos) {
            std::wstring compArg = plan.backupCompression == L"max" ? L"LZX" :
                                   (plan.backupCompression == L"none" ? L"NONE" : L"XPRESS");
            std::wstring args = L"capture \"" + StripTrailingSlash(plan.targetRoot) + L"\" \"" +
                                plan.backupDestPath + L"\" \"" + plan.backupImageName +
                                L"\" --compress=" + compArg;
            rc = RunExternalCommandEx(plan.imagingTool, args, cb);
        } else {
            std::wstring args = L"/English /Capture-Image /ImageFile:\"" + plan.backupDestPath +
                                L"\" /CaptureDir:\"" + captureSrc +
                                L"\" /Name:\"" + plan.backupImageName +
                                L"\" /Compress:" + plan.backupCompression;
            rc = RunExternalCommandEx(L"dism.exe", args, cb);
        }

        if (isCancelled()) {
            outError = L"用户已取消备份任务。";
            return 1223;
        }
        if (rc != 0) {
            outError = L"系统镜像捕获 (Capture-Image) 失败，退出码: " + std::to_wstring(rc);
            return rc;
        }

        progress(95, L"清理临时 PE 启动项...");
        if (manifest.removeTempPeEntryOnComplete && !manifest.peBcdLoaderGuid.empty()) {
            RunExternalCommandEx(L"bcdedit.exe", L"/displayorder " + manifest.peBcdLoaderGuid + L" /remove", cb);
            RunExternalCommandEx(L"bcdedit.exe", L"/bootsequence " + manifest.peBcdLoaderGuid + L" /remove", cb);
            RunExternalCommandEx(L"bcdedit.exe", L"/delete " + manifest.peBcdLoaderGuid + L" /f", cb);
            if (!manifest.peBcdSdiGuid.empty()) {
                RunExternalCommandEx(L"bcdedit.exe", L"/delete " + manifest.peBcdSdiGuid + L" /f", cb);
            }
        }

        progress(100, L"系统备份完成！");
        log(L"[SUCCESS] 系统备份成功: " + plan.backupDestPath);
        return 0;
    }

    // =========================================================================
    // SETUP / RESTORE EXECUTION PATH
    // =========================================================================
    if (plan.isGhoSource) {
        std::wstring ghostExe = FindToolInPathOrSibling(L"ghost64.exe");
        if (ghostExe.empty()) ghostExe = FindToolInPathOrSibling(L"ghost32.exe");
        if (ghostExe.empty()) {
            outError = L"未找到 Ghost 工具 (ghost64.exe / ghost32.exe)，无法直接还原 .gho 镜像。\n"
                       L"请将 ghost64.exe 放到 JsyOsPeAgent.exe 同目录，或改用 .wim / .esd / .iso 镜像。";
            return 2;
        }
        progress(10, L"调用 Ghost 还原 .gho 镜像...");
        int dstDisk = plan.targetPart.diskNumber + 1;
        int dstPart = plan.targetPart.partitionNumber > 0 ? plan.targetPart.partitionNumber : 1;
        std::wstring ghostArgs = L"-clone,mode=pload,src=\"" + plan.sourceImagePath + L":1\",dst=" +
                                 std::to_wstring(dstDisk) + L":" + std::to_wstring(dstPart) + L" -sure -batch";
        int rc = RunExternalCommandEx(ghostExe, ghostArgs, cb);
        if (rc != 0) {
            outError = L"Ghost 还原失败，退出码: " + std::to_wstring(rc);
            return rc;
        }
    } else {
        // Handle .iso mounting if needed
        IsoMountGuard isoGuard;
        std::wstring applyImagePath = plan.sourceImagePath;
        if (plan.isIsoSource) {
            progress(5, L"正在挂载 ISO 镜像...");
            std::wstring mountErr;
            if (!isoGuard.MountAndFindWim(plan.sourceImagePath, applyImagePath, cb, mountErr)) {
                outError = mountErr;
                return 2;
            }
            log(L"[OK] ISO 挂载成功 (" + isoGuard.mountedDriveRoot + L") -> " + applyImagePath);
        }

        // Step 1: Optional quick format
        if (manifest.formatTargetBeforeApply) {
            progress(10, L"正在快速格式化目标分区...");
            std::wstring fmtArgs = StripTrailingSlash(plan.targetRoot) + L" /fs:" + manifest.formatFileSystem + L" /q /y";
            int rc = RunExternalCommandEx(L"format.com", fmtArgs, cb);
            if (isCancelled()) {
                outError = L"用户已取消安装。";
                return 1223;
            }
            if (rc != 0) {
                outError = L"Quick format failed with exit code " + std::to_wstring(rc);
                return rc;
            }
        }

        // Step 2: Apply WIM/ESD image
        progress(15, L"正在写入 Windows 系统镜像...");
        int rc = 1;
        if (ToLower(plan.imagingTool).find(L"wimlib") != std::wstring::npos) {
            std::wstring args = L"apply \"" + applyImagePath + L"\" " + std::to_wstring(manifest.imageIndex) +
                                L" \"" + StripTrailingSlash(plan.targetRoot) + L"\"";
            rc = RunExternalCommandEx(plan.imagingTool, args, cb);
        } else {
            std::wstring args = L"/English /Apply-Image /ImageFile:\"" + applyImagePath +
                                L"\" /Index:" + std::to_wstring(manifest.imageIndex) +
                                L" /ApplyDir:\"" + plan.targetRoot + L"\"";
            rc = RunExternalCommandEx(L"dism.exe", args, cb);
        }
        if (isCancelled()) {
            outError = L"用户已取消系统写入。";
            return 1223;
        }
        if (rc != 0) {
            outError = L"Image apply failed with exit code " + std::to_wstring(rc);
            return rc;
        }
    }

    // Step 3: Inject drivers (optional)
    if (!plan.driversPath.empty() && DirExistsW(plan.driversPath)) {
        progress(80, L"正在注入离线驱动程序...");
        std::wstring drvArgs = L"/English /Image:\"" + StripTrailingSlash(plan.targetRoot) +
                               L"\" /Add-Driver /Driver:\"" + plan.driversPath + L"\" /Recurse";
        int rc = RunExternalCommandEx(L"dism.exe", drvArgs, cb);
        if (rc != 0) {
            outError = L"Driver injection failed with exit code " + std::to_wstring(rc);
            return rc;
        }
    }

    // Step 4 & 5 & 6: Setup-only unattend.xml, WiFi profiles, and offline registry hive patching
    // (Skip for mode == "restore" so existing user OS state/credentials are preserved untouched)
    if (manifest.mode != L"restore") {
        // Step 4: Copy WiFi profiles if provided
        if (!plan.wifiProfilesPath.empty()) {
            CopyWifiProfilesToOfflineTarget(plan.wifiProfilesPath, plan.targetRoot, cb);
        }

        // Step 5: Copy or generate autounattend.xml -> <target>\Windows\Panther\unattend.xml
        if (!plan.unattendPath.empty() && FileExistsW(plan.unattendPath)) {
            progress(86, L"写入无人值守应答文件 unattend.xml...");
            std::wstring pantherDir = EnsureTrailingSlash(plan.targetRoot) + L"Windows\\Panther";
            std::error_code ec;
            std::filesystem::create_directories(pantherDir, ec);
            std::wstring destUnattend = pantherDir + L"\\unattend.xml";
            if (!CopyFileW(plan.unattendPath.c_str(), destUnattend.c_str(), FALSE)) {
                DWORD gle = GetLastError();
                outError = L"Failed to copy unattend.xml to " + destUnattend;
                return static_cast<int>(gle == 0 ? 1 : gle);
            }
            log(L"[OK] Copied unattend.xml -> " + destUnattend);
        } else if (manifest.skipOobeStraightToDesktop || manifest.bypassWin11Requirements || manifest.classicContextMenu) {
            progress(86, L"生成并写入无人值守应答文件 unattend.xml...");
            std::wstring pantherDir = EnsureTrailingSlash(plan.targetRoot) + L"Windows\\Panther";
            std::error_code ec;
            std::filesystem::create_directories(pantherDir, ec);
            std::wstring destUnattend = pantherDir + L"\\unattend.xml";
            std::string xml = GenerateStandaloneUnattendXml(
                manifest.bypassWin11Requirements,
                manifest.skipOobeStraightToDesktop,
                manifest.classicContextMenu,
                manifest.disableTelemetry,
                manifest.removeBloatware,
                manifest.disableDefender,
                !plan.wifiProfilesPath.empty());
            std::wstring writeErr;
            if (!WriteUtf8TextFile(destUnattend, xml, writeErr)) {
                log(L"[WARN] " + writeErr);
            } else {
                log(L"[OK] Generated unattend.xml -> " + destUnattend);
            }
        }

        // Step 6: Offline registry hive patching (OOBE BypassNRO / LabConfig / ClassicContextMenu / Defender)
        if (manifest.skipOobeStraightToDesktop || manifest.bypassWin11Requirements ||
            manifest.classicContextMenu || manifest.disableTelemetry || manifest.removeBloatware || manifest.disableDefender) {
            progress(89, L"正在写入离线注册表配置 (OOBE/绕过检测/系统优化)...");
            ApplyOfflineRegistryPatches(
                plan.targetRoot,
                manifest.skipOobeStraightToDesktop,
                manifest.bypassWin11Requirements,
                manifest.classicContextMenu,
                manifest.disableTelemetry,
                manifest.removeBloatware,
                manifest.disableDefender,
                cb);
        }
    }

    // Step 7: Repair boot via bcdboot
    progress(93, L"正在修复系统启动引导 (bcdboot)...");
    {
        std::wstring winDir = StripTrailingSlash(plan.targetRoot) + L"\\Windows";
        std::wstring bcdArgs = L"\"" + winDir + L"\" /s " + StripTrailingSlash(plan.espRoot) + L" /f " + plan.bootRepairMode;
        int rc = RunExternalCommandEx(L"bcdboot.exe", bcdArgs, cb);
        if (rc != 0) {
            outError = L"bcdboot.exe failed with exit code " + std::to_wstring(rc);
            return rc;
        }
    }

    // Step 8: Clean temporary PE BCD entry only after full success
    if (manifest.removeTempPeEntryOnComplete && !manifest.peBcdLoaderGuid.empty()) {
        progress(97, L"清理临时 WinPE 引导项...");
        RunExternalCommandEx(L"bcdedit.exe", L"/displayorder " + manifest.peBcdLoaderGuid + L" /remove", cb);
        RunExternalCommandEx(L"bcdedit.exe", L"/bootsequence " + manifest.peBcdLoaderGuid + L" /remove", cb);
        RunExternalCommandEx(L"bcdedit.exe", L"/delete " + manifest.peBcdLoaderGuid + L" /f", cb);
        if (!manifest.peBcdSdiGuid.empty()) {
            RunExternalCommandEx(L"bcdedit.exe", L"/delete " + manifest.peBcdSdiGuid + L" /f", cb);
        }
    }

    progress(100, L"操作已全部完成！");
    log(L"[SUCCESS] OS deployment and boot repair completed successfully!");
    return 0;
}

inline void TriggerRebootOrShutdown(bool isShutdown = false) {
    if (IsRunningInWinPe()) {
        RunExternalCommand(L"wpeutil.exe", isShutdown ? L"shutdown" : L"reboot");
    } else {
        RunExternalCommand(L"shutdown.exe", isShutdown ? L"/s /t 0" : L"/r /t 0");
    }
}

inline void MarkExternalTaskManifestDone(const std::wstring& taskFilePath, const ExecutionCallbacks& cb = ExecutionCallbacks{}) {
    if (taskFilePath.empty()) return;
    std::wstring low = ToLower(taskFilePath);
    if (low.starts_with(L"x:\\windows\\system32\\")) return;
    std::wstring donePath = taskFilePath + L".done";
    if (MoveFileExW(taskFilePath.c_str(), donePath.c_str(), MOVEFILE_REPLACE_EXISTING)) {
        std::wstring msg = L"[OK] Marked task manifest complete -> " + donePath;
        if (cb.onLog) cb.onLog(msg);
        else std::wcout << msg << L"\n";
    }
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
    TempMountGuard unusedAssetsGuard;
    return ValidateAndResolvePlan(
        manifest, allPartitions, targetMountGuard, sourceMountGuard, espMountGuard, unusedAssetsGuard,
        plan, dryRun, err);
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
    TempMountGuard assetsGuard;
    ResolvedPathsPlan plan;

    if (!ValidateAndResolvePlan(manifest, allPartitions, targetGuard, sourceGuard, espGuard, assetsGuard, plan, opts.dryRun, err)) {
        std::wcerr << L"[ERROR] " << err << L"\n";
        return 1;
    }

    std::wcout << L"=== JSYOS PE Unattended Agent ===\n"
               << L"Task ID      : " << manifest.taskId << L" (mode=" << manifest.mode << L")\n"
               << L"Target       : Disk " << plan.targetPart.diskNumber << L" Part " << plan.targetPart.partitionNumber
               << L" [" << plan.targetPart.partitionStyle << L"] -> " << plan.targetRoot << L"\n"
               << L"  TargetGUID : " << plan.targetPart.partitionGuid << L"\n";

    if (manifest.mode == L"backup") {
        std::wcout << L"Backup Dest  : " << plan.backupDestPath << L" (Compress=" << plan.backupCompression << L")\n"
                   << L"Image Name   : " << plan.backupImageName << L"\n";
    } else {
        std::wcout << L"Source Image : " << plan.sourceImagePath << L" (Index " << manifest.imageIndex << L")\n"
                   << L"ESP / Boot   : " << plan.espRoot << L" (bcdboot /f " << plan.bootRepairMode << L")\n"
                   << L"Format Target: " << (manifest.formatTargetBeforeApply ? L"YES" : L"NO") << L"\n";
    }
    std::wcout << L"Imaging Tool : " << plan.imagingTool << L"\n"
               << L"Auto Reboot  : " << (manifest.autoRebootAfterComplete ? L"YES" : L"NO") << L"\n";

    if (opts.dryRun) {
        std::wcout << L"[DRY-RUN] Manifest and Disk/Partition GUID resolution succeeded. Planned commands:\n";
        if (manifest.mode == L"backup") {
            std::wcout << L"  dism.exe /English /Capture-Image /ImageFile:\"" << plan.backupDestPath
                       << L"\" /CaptureDir:\"" << StripTrailingSlash(plan.targetRoot) << L"\\\" /Name:\""
                       << plan.backupImageName << L"\" /Compress:" << plan.backupCompression << L"\n";
        } else {
            if (manifest.formatTargetBeforeApply) {
                std::wcout << L"  format.com " << StripTrailingSlash(plan.targetRoot) << L" /fs:" << manifest.formatFileSystem << L" /q /y\n";
            }
            if (plan.isIsoSource) {
                std::wcout << L"  Mount ISO \"" << plan.sourceImagePath << L"\" -> locate \\sources\\install.wim|install.esd\n";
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
        }
        if (manifest.removeTempPeEntryOnComplete && !manifest.peBcdLoaderGuid.empty()) {
            std::wcout << L"  bcdedit.exe /delete " << manifest.peBcdLoaderGuid << L" /f\n";
        }
        return 0;
    }

    int countdown = opts.countdownOverride >= 0 ? opts.countdownOverride : manifest.countdownSeconds;
    if (!RunCancellableCountdown(countdown)) {
        return 2;
    }

    ExecutionCallbacks cb;
    std::wstring execErr;
    int rc = ExecutePlanWithCallbacks(manifest, plan, cb, execErr);
    if (rc != 0) {
        std::wcerr << L"\n[FATAL] " << execErr << L"\n";
        std::wcerr << L"Task halted. Auto-reboot is DISABLED on error.\n";
        if (countdown > 0 && IsInteractiveConsoleInput()) {
            std::wcout << L"Press any key to exit to shell...\n";
            _getwch();
        }
        return rc;
    }

    MarkExternalTaskManifestDone(taskFile, cb);

    assetsGuard.Release();
    espGuard.Release();
    sourceGuard.Release();
    targetGuard.Release();

    if (manifest.autoRebootAfterComplete) {
        std::wcout << L"[REBOOT] Rebooting system...\n";
        TriggerRebootOrShutdown(false);
    }

    return 0;
}

} // namespace jsyos::pe
