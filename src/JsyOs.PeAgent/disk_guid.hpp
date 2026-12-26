#pragma once

#include "pe_task.hpp"
#include <winioctl.h>
#include <iostream>
#include <optional>
#include <set>
#include <string>
#include <vector>

namespace jsyos::pe {

struct DiskPartitionGuidEntry {
    int diskNumber = -1;
    int partitionNumber = 0;
    std::wstring partitionStyle; // L"GPT" | L"MBR" | L"RAW"
    std::wstring diskGuid;       // {xxxxxxxx-...} lowercase or empty
    std::wstring partitionGuid;  // {xxxxxxxx-...} lowercase or empty
    std::wstring gptTypeGuid;    // {xxxxxxxx-...} lowercase or empty
    DWORD mbrSignature = 0;
    long long offsetBytes = 0;
    long long sizeBytes = 0;
    std::wstring volumeGuidPath; // Volume GUID path (with trailing backslash)
    std::wstring driveLetter;    // e.g. L"C:" (empty if unmounted)
    std::vector<std::wstring> mountPaths;

    // Extended volume metadata for interactive GUI
    std::wstring volumeLabel;
    std::wstring fileSystem;
    long long freeBytes = 0;
    bool hasWindowsInstall = false;
    bool isWinPeRamDisk = false;
};

struct TempMountGuard {
    std::wstring mountRoot; // e.g. L"M:\\"
    bool createdByGuard = false;

    ~TempMountGuard() {
        Release();
    }

    void Release() {
        if (createdByGuard && !mountRoot.empty()) {
            DeleteVolumeMountPointW(mountRoot.c_str());
            createdByGuard = false;
            mountRoot.clear();
        }
    }
};

inline std::wstring FormatBytesHuman(long long bytes) {
    if (bytes <= 0) return L"0 B";
    wchar_t buf[64]{};
    const double d = static_cast<double>(bytes);
    if (bytes >= 1024LL * 1024 * 1024 * 1024) {
        swprintf_s(buf, L"%.2f TB", d / (1024.0 * 1024.0 * 1024.0 * 1024.0));
    } else if (bytes >= 1024LL * 1024 * 1024) {
        swprintf_s(buf, L"%.1f GB", d / (1024.0 * 1024.0 * 1024.0));
    } else if (bytes >= 1024LL * 1024) {
        swprintf_s(buf, L"%.0f MB", d / (1024.0 * 1024.0));
    } else {
        swprintf_s(buf, L"%.0f KB", d / 1024.0);
    }
    return buf;
}

inline std::wstring FindFirstAvailableDriveRoot() {
    DWORD mask = GetLogicalDrives();
    // Prefer M..Z backwards, then D..L
    for (int i = 25; i >= 3; --i) { // Z(25) down to D(3)
        if ((mask & (1u << i)) == 0) {
            wchar_t root[4] = { static_cast<wchar_t>(L'A' + i), L':', L'\\', L'\0' };
            return root;
        }
    }
    return L"";
}

inline bool EnsureVolumeMountedRoot(const DiskPartitionGuidEntry& entry, TempMountGuard& guard, std::wstring& outRoot, std::wstring& err) {
    if (!entry.driveLetter.empty()) {
        outRoot = entry.driveLetter;
        if (outRoot.back() != L'\\') outRoot.push_back(L'\\');
        return true;
    }

    for (const auto& mp : entry.mountPaths) {
        if (mp.size() >= 2 && mp[1] == L':') {
            outRoot = mp;
            if (outRoot.back() != L'\\') outRoot.push_back(L'\\');
            return true;
        }
    }

    if (entry.volumeGuidPath.empty()) {
        err = L"Partition has neither a drive letter nor a Volume GUID path.";
        return false;
    }

    std::wstring freeRoot = FindFirstAvailableDriveRoot();
    if (freeRoot.empty()) {
        err = L"No free drive letters available to temporarily mount volume " + entry.volumeGuidPath;
        return false;
    }

    std::wstring volGuid = entry.volumeGuidPath;
    if (volGuid.back() != L'\\') volGuid.push_back(L'\\');

    if (!SetVolumeMountPointW(freeRoot.c_str(), volGuid.c_str())) {
        err = L"SetVolumeMountPointW(" + freeRoot + L", " + volGuid + L") failed (Win32=" + std::to_wstring(GetLastError()) + L")";
        return false;
    }

    guard.mountRoot = freeRoot;
    guard.createdByGuard = true;
    outRoot = freeRoot;
    return true;
}

inline bool TryDeviceIoControlWithRetry(
    HANDLE hDevice,
    DWORD ioctlCode,
    DWORD initialSize,
    std::vector<BYTE>& outBuf,
    DWORD& outBytesReturned) {
    constexpr DWORD maxBufSize = 16u * 1024u * 1024u;
    DWORD size = initialSize < 64u ? 64u : initialSize;

    for (int attempt = 0; attempt < 6; ++attempt) {
        outBuf.assign(size, 0);
        outBytesReturned = 0;
        if (DeviceIoControl(
                hDevice,
                ioctlCode,
                nullptr,
                0,
                outBuf.data(),
                size,
                &outBytesReturned,
                nullptr)) {
            return true;
        }

        DWORD err = GetLastError();
        if (err != ERROR_MORE_DATA && err != ERROR_INSUFFICIENT_BUFFER) {
            return false;
        }

        if (size >= maxBufSize) {
            return false;
        }

        size = (size > maxBufSize / 2) ? maxBufSize : size * 2;
    }

    return false;
}

inline void PopulateVolumeUiMetadata(DiskPartitionGuidEntry& entry) {
    if (entry.driveLetter.empty() && entry.volumeGuidPath.empty()) return;

    std::wstring root = !entry.driveLetter.empty()
        ? (entry.driveLetter + L"\\")
        : entry.volumeGuidPath;

    if (!entry.driveLetter.empty() && ToLower(entry.driveLetter) == L"x:") {
        entry.isWinPeRamDisk = true;
    }

    UINT dt = GetDriveTypeW(root.c_str());
    if (dt == DRIVE_CDROM || dt == DRIVE_NO_ROOT_DIR) {
        return;
    }

    wchar_t labelBuf[MAX_PATH]{};
    wchar_t fsBuf[64]{};
    if (GetVolumeInformationW(
            root.c_str(),
            labelBuf,
            ARRAYSIZE(labelBuf),
            nullptr,
            nullptr,
            nullptr,
            fsBuf,
            ARRAYSIZE(fsBuf))) {
        entry.volumeLabel = labelBuf;
        entry.fileSystem = fsBuf;
    }

    ULARGE_INTEGER freeAvail{}, totalBytes{}, freeBytes{};
    if (GetDiskFreeSpaceExW(root.c_str(), &freeAvail, &totalBytes, &freeBytes)) {
        entry.freeBytes = static_cast<long long>(freeBytes.QuadPart);
    }

    if (!entry.driveLetter.empty() && !entry.isWinPeRamDisk) {
        std::wstring winCheck1 = root + L"Windows\\System32\\ntoskrnl.exe";
        std::wstring winCheck2 = root + L"Windows\\System32\\config\\SOFTWARE";
        DWORD a1 = GetFileAttributesW(winCheck1.c_str());
        DWORD a2 = GetFileAttributesW(winCheck2.c_str());
        entry.hasWindowsInstall =
            (a1 != INVALID_FILE_ATTRIBUTES && (a1 & FILE_ATTRIBUTE_DIRECTORY) == 0) ||
            (a2 != INVALID_FILE_ATTRIBUTES && (a2 & FILE_ATTRIBUTE_DIRECTORY) == 0);
    }
}

inline std::vector<DiskPartitionGuidEntry> EnumerateAllDiskPartitionGuids(bool withVolumeDetails = false) {
    std::vector<DiskPartitionGuidEntry> results;

    struct VolumeExtentInfo {
        std::wstring volumeGuidPath;
        std::wstring driveLetter;
        std::vector<std::wstring> mountPaths;
        DWORD diskNumber = 0;
        long long offsetBytes = 0;
        long long extentLength = 0;
    };

    std::vector<VolumeExtentInfo> volumeExtents;

    wchar_t volBuf[MAX_PATH]{};
    HANDLE hFind = FindFirstVolumeW(volBuf, ARRAYSIZE(volBuf));
    if (hFind != INVALID_HANDLE_VALUE) {
        do {
            std::wstring volGuid = volBuf;
            std::wstring queryVol = volGuid;
            if (!queryVol.empty() && queryVol.back() == L'\\') {
                queryVol.pop_back();
            }

            std::vector<std::wstring> mountPaths;
            std::wstring driveLetter;
            DWORD pathLen = 0;
            GetVolumePathNamesForVolumeNameW(volGuid.c_str(), nullptr, 0, &pathLen);
            if (pathLen > 0) {
                std::wstring multi(pathLen, L'\0');
                if (GetVolumePathNamesForVolumeNameW(volGuid.c_str(), multi.data(), pathLen, &pathLen)) {
                    const wchar_t* p = multi.c_str();
                    while (*p != L'\0') {
                        std::wstring mp = p;
                        mountPaths.push_back(mp);
                        if (driveLetter.empty() && mp.size() >= 2 && mp[1] == L':') {
                            driveLetter = std::wstring(1, static_cast<wchar_t>(std::towupper(mp[0]))) + L":";
                        }
                        p += mp.size() + 1;
                    }
                }
            }

            HANDLE hVol = CreateFileW(
                queryVol.c_str(),
                0,
                FILE_SHARE_READ | FILE_SHARE_WRITE,
                nullptr,
                OPEN_EXISTING,
                0,
                nullptr);

            if (hVol != INVALID_HANDLE_VALUE) {
                std::vector<BYTE> extBuf;
                DWORD bytesReturned = 0;
                if (TryDeviceIoControlWithRetry(
                        hVol,
                        IOCTL_VOLUME_GET_VOLUME_DISK_EXTENTS,
                        static_cast<DWORD>(sizeof(VOLUME_DISK_EXTENTS) + 8 * sizeof(DISK_EXTENT)),
                        extBuf,
                        bytesReturned) &&
                    bytesReturned >= sizeof(DWORD)) {
                    auto* extents = reinterpret_cast<const VOLUME_DISK_EXTENTS*>(extBuf.data());
                    DWORD maxExtents = (bytesReturned - offsetof(VOLUME_DISK_EXTENTS, Extents)) / sizeof(DISK_EXTENT);
                    DWORD count = (std::min)(extents->NumberOfDiskExtents, maxExtents);
                    for (DWORD e = 0; e < count; ++e) {
                        VolumeExtentInfo info;
                        info.volumeGuidPath = volGuid;
                        info.driveLetter = driveLetter;
                        info.mountPaths = mountPaths;
                        info.diskNumber = extents->Extents[e].DiskNumber;
                        info.offsetBytes = extents->Extents[e].StartingOffset.QuadPart;
                        info.extentLength = extents->Extents[e].ExtentLength.QuadPart;
                        volumeExtents.push_back(std::move(info));
                    }
                }
                CloseHandle(hVol);
            }
        } while (FindNextVolumeW(hFind, volBuf, ARRAYSIZE(volBuf)));
        FindVolumeClose(hFind);
    }

    for (int diskNum = 0; diskNum < 32; ++diskNum) {
        std::wstring physPath = L"\\\\.\\PhysicalDrive" + std::to_wstring(diskNum);
        HANDLE hDisk = CreateFileW(
            physPath.c_str(),
            GENERIC_READ,
            FILE_SHARE_READ | FILE_SHARE_WRITE,
            nullptr,
            OPEN_EXISTING,
            0,
            nullptr);

        if (hDisk == INVALID_HANDLE_VALUE) {
            continue;
        }

        std::vector<BYTE> layoutBuf;
        DWORD bytesReturned = 0;

        if (TryDeviceIoControlWithRetry(
                hDisk,
                IOCTL_DISK_GET_DRIVE_LAYOUT_EX,
                static_cast<DWORD>(sizeof(DRIVE_LAYOUT_INFORMATION_EX) + 128 * sizeof(PARTITION_INFORMATION_EX)),
                layoutBuf,
                bytesReturned) &&
            bytesReturned >= offsetof(DRIVE_LAYOUT_INFORMATION_EX, PartitionEntry)) {
            auto* layout = reinterpret_cast<const DRIVE_LAYOUT_INFORMATION_EX*>(layoutBuf.data());

            std::wstring styleStr = L"RAW";
            std::wstring diskGuid;
            DWORD mbrSig = 0;

            if (layout->PartitionStyle == PARTITION_STYLE_GPT) {
                styleStr = L"GPT";
                diskGuid = FormatGuidBraced(layout->Gpt.DiskId);
            } else if (layout->PartitionStyle == PARTITION_STYLE_MBR) {
                styleStr = L"MBR";
                mbrSig = layout->Mbr.Signature;
            }

            DWORD maxParts = (bytesReturned - offsetof(DRIVE_LAYOUT_INFORMATION_EX, PartitionEntry)) / sizeof(PARTITION_INFORMATION_EX);
            DWORD count = (std::min)(layout->PartitionCount, maxParts);
            for (DWORD i = 0; i < count; ++i) {
                const PARTITION_INFORMATION_EX& part = layout->PartitionEntry[i];
                if (part.PartitionLength.QuadPart <= 0) continue;
                if (part.PartitionNumber == 0 && layout->PartitionStyle == PARTITION_STYLE_MBR) continue;

                DiskPartitionGuidEntry entry;
                entry.diskNumber = diskNum;
                entry.partitionNumber = static_cast<int>(part.PartitionNumber);
                entry.partitionStyle = styleStr;
                entry.diskGuid = diskGuid;
                entry.mbrSignature = mbrSig;
                entry.offsetBytes = part.StartingOffset.QuadPart;
                entry.sizeBytes = part.PartitionLength.QuadPart;

                if (part.PartitionStyle == PARTITION_STYLE_GPT) {
                    entry.partitionGuid = FormatGuidBraced(part.Gpt.PartitionId);
                    entry.gptTypeGuid = FormatGuidBraced(part.Gpt.PartitionType);
                }

                for (const auto& vx : volumeExtents) {
                    if (static_cast<int>(vx.diskNumber) == diskNum &&
                        vx.offsetBytes == entry.offsetBytes) {
                        entry.volumeGuidPath = vx.volumeGuidPath;
                        entry.driveLetter = vx.driveLetter;
                        entry.mountPaths = vx.mountPaths;
                        break;
                    }
                }

                if (withVolumeDetails) {
                    PopulateVolumeUiMetadata(entry);
                }

                results.push_back(std::move(entry));
            }
        }

        CloseHandle(hDisk);
    }

    return results;
}

inline const DiskPartitionGuidEntry* FindPartitionByGuidOrFallback(
    const std::vector<DiskPartitionGuidEntry>& entries,
    const std::wstring& diskGuid,
    const std::wstring& partGuid,
    int fallbackDiskNumber = -1,
    long long fallbackOffsetBytes = 0,
    int fallbackPartitionNumber = 0) {

    const std::wstring normDisk = NormalizeGuidKey(diskGuid);
    const std::wstring normPart = NormalizeGuidKey(partGuid);

    // 1. Strict match: DiskGuid + PartitionGuid (never fall through to PartitionGuid-only if DiskGuid was explicitly given)
    if (!IsZeroOrEmptyGuid(diskGuid) && !IsZeroOrEmptyGuid(partGuid)) {
        for (const auto& e : entries) {
            if (NormalizeGuidKey(e.diskGuid) == normDisk &&
                NormalizeGuidKey(e.partitionGuid) == normPart) {
                return &e;
            }
        }
        return nullptr;
    }

    // 2. PartitionGuid-only match (only when DiskGuid is zero/empty)
    if (IsZeroOrEmptyGuid(diskGuid) && !IsZeroOrEmptyGuid(partGuid)) {
        for (const auto& e : entries) {
            if (NormalizeGuidKey(e.partitionGuid) == normPart) {
                return &e;
            }
        }
    }

    // 3. MBR / explicit offset fallback when DiskGuid is empty (MBR disks)
    if (IsZeroOrEmptyGuid(diskGuid) && IsZeroOrEmptyGuid(partGuid) && fallbackDiskNumber >= 0) {
        if (fallbackOffsetBytes > 0) {
            for (const auto& e : entries) {
                if (e.diskNumber == fallbackDiskNumber && e.offsetBytes == fallbackOffsetBytes) {
                    return &e;
                }
            }
        }
        if (fallbackPartitionNumber > 0) {
            for (const auto& e : entries) {
                if (e.diskNumber == fallbackDiskNumber && e.partitionNumber == fallbackPartitionNumber) {
                    return &e;
                }
            }
        }
    }

    return nullptr;
}

inline const DiskPartitionGuidEntry* FindFirstEspOnDisk(
    const std::vector<DiskPartitionGuidEntry>& entries,
    int diskNumber) {
    static const std::wstring EspTypeKey = L"c12a7328f81f11d2ba4b00a0c93ec93b";
    for (const auto& e : entries) {
        if (e.diskNumber == diskNumber && NormalizeGuidKey(e.gptTypeGuid) == EspTypeKey) {
            return &e;
        }
    }
    for (const auto& e : entries) {
        if (NormalizeGuidKey(e.gptTypeGuid) == EspTypeKey) {
            return &e;
        }
    }
    return nullptr;
}

inline std::wstring DescribePartitionForUi(const DiskPartitionGuidEntry& e) {
    std::wstring drv = e.driveLetter.empty() ? L"(未分配盘符)" : e.driveLetter;
    std::wstring label = e.volumeLabel.empty() ? L"本地卷" : e.volumeLabel;
    std::wstring fs = e.fileSystem.empty() ? L"-" : e.fileSystem;
    std::wstring winTag = e.hasWindowsInstall ? L" [含Windows系统]" : L"";
    std::wstring espTag = (NormalizeGuidKey(e.gptTypeGuid) == L"c12a7328f81f11d2ba4b00a0c93ec93b") ? L" [EFI引导]" : L"";
    return drv + L"  " + label + L"  (" + fs + L", " + FormatBytesHuman(e.sizeBytes) +
           L", 磁盘" + std::to_wstring(e.diskNumber) + L" 分区" + std::to_wstring(e.partitionNumber) +
           L" " + e.partitionStyle + L")" + espTag + winTag;
}

inline void PrintGuidTable(const std::vector<DiskPartitionGuidEntry>& entries) {
    std::wcout << L"=== JSYOS PE Agent Disk & Partition GUID Table (" << entries.size() << L" partitions) ===\n";
    for (const auto& e : entries) {
        std::wcout << L"Disk " << e.diskNumber
                   << L" Part " << e.partitionNumber
                   << L" [" << e.partitionStyle << L"]"
                   << L" Offset=" << e.offsetBytes
                   << L" SizeMB=" << (e.sizeBytes / (1024LL * 1024LL))
                   << L" Drive=" << (e.driveLetter.empty() ? L"(unmounted)" : e.driveLetter)
                   << L"\n  DiskGuid     : " << (e.diskGuid.empty() ? L"N/A" : e.diskGuid)
                   << L"\n  PartitionGuid: " << (e.partitionGuid.empty() ? L"N/A" : e.partitionGuid)
                   << L"\n  GptTypeGuid  : " << (e.gptTypeGuid.empty() ? L"N/A" : e.gptTypeGuid)
                   << L"\n  MbrSignature : 0x" << std::hex << e.mbrSignature << std::dec
                   << L"\n  VolumeGuid   : " << (e.volumeGuidPath.empty() ? L"N/A" : e.volumeGuidPath)
                   << L"\n";
    }
}

} // namespace jsyos::pe
