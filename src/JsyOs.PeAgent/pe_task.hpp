#pragma once

#include <windows.h>
#include <algorithm>
#include <cctype>
#include <cwctype>
#include <fstream>
#include <map>
#include <sstream>
#include <string>
#include <vector>

namespace jsyos::pe {

struct PeTaskManifest {
    int schemaVersion = 0;
    std::wstring taskId;
    std::wstring mode;
    std::wstring createdUtc;
    int countdownSeconds = 5;

    std::wstring targetDiskGuid;
    std::wstring targetPartitionGuid;
    int targetDiskNumber = -1;
    int targetPartitionNumber = 0;
    long long targetPartitionOffsetBytes = 0;
    std::wstring targetFallbackDrive;
    bool formatTargetBeforeApply = false;
    std::wstring formatFileSystem = L"NTFS";

    std::wstring sourceDiskGuid;
    std::wstring sourcePartitionGuid;
    std::wstring sourceImageRelativePath;
    std::wstring sourceImageFallbackPath;
    int imageIndex = 1;

    std::wstring espDiskGuid;
    std::wstring espPartitionGuid;
    std::wstring driversRelativePath;
    std::wstring unattendRelativePath;
    std::wstring bootRepairMode;

    bool autoRebootAfterComplete = false;
    bool removeTempPeEntryOnComplete = false;
    std::wstring peBcdLoaderGuid;
    std::wstring peBcdSdiGuid;

    // Extended trailing fields (M3 / SPEC §4.2)
    std::wstring backupDestinationDiskGuid;
    std::wstring backupDestinationPartitionGuid;
    std::wstring backupDestinationRelativePath;
    std::wstring backupCompression;
    std::wstring backupImageName;
    std::wstring wifiProfilesRelativePath;
    bool skipOobeStraightToDesktop = false;
    bool bypassWin11Requirements = true;
    bool classicContextMenu = false;
    bool disableTelemetry = false;
    bool removeBloatware = false;
    bool disableDefender = false;
    std::wstring assetsDiskGuid;
    std::wstring assetsPartitionGuid;
};

inline std::wstring ToLower(std::wstring s) {
    for (auto& ch : s) {
        ch = static_cast<wchar_t>(std::towlower(ch));
    }
    return s;
}

inline std::wstring ToUpper(std::wstring s) {
    for (auto& ch : s) {
        ch = static_cast<wchar_t>(std::towupper(ch));
    }
    return s;
}

inline std::wstring Trim(const std::wstring& s) {
    size_t start = 0;
    while (start < s.size() && std::iswspace(s[start])) {
        ++start;
    }
    size_t end = s.size();
    while (end > start && std::iswspace(s[end - 1])) {
        --end;
    }
    return s.substr(start, end - start);
}

inline std::wstring NormalizeGuidKey(const std::wstring& input) {
    std::wstring out;
    out.reserve(32);
    for (wchar_t ch : input) {
        if ((ch >= L'0' && ch <= L'9') ||
            (ch >= L'a' && ch <= L'f') ||
            (ch >= L'A' && ch <= L'F')) {
            out.push_back(static_cast<wchar_t>(std::towlower(ch)));
        }
    }
    return out;
}

inline bool IsZeroOrEmptyGuid(const std::wstring& input) {
    std::wstring norm = NormalizeGuidKey(input);
    if (norm.empty()) return true;
    for (wchar_t ch : norm) {
        if (ch != L'0') return false;
    }
    return true;
}

inline std::wstring FormatGuidBraced(const GUID& g) {
    wchar_t buf[64]{};
    swprintf_s(
        buf,
        L"{%08lx-%04x-%04x-%02x%02x-%02x%02x%02x%02x%02x%02x}",
        g.Data1, g.Data2, g.Data3,
        g.Data4[0], g.Data4[1], g.Data4[2], g.Data4[3],
        g.Data4[4], g.Data4[5], g.Data4[6], g.Data4[7]);
    return ToLower(buf);
}

inline bool HasUnsafeCliChars(const std::wstring& s) {
    for (wchar_t ch : s) {
        if (ch == L'"' || ch == L'\r' || ch == L'\n' || ch == L'\0' || static_cast<unsigned int>(ch) < 0x20u) {
            return true;
        }
    }
    return false;
}

inline bool IsProtectedBcdAlias(const std::wstring& s) {
    std::wstring low = ToLower(Trim(s));
    return low == L"{bootmgr}" ||
           low == L"{current}" ||
           low == L"{default}" ||
           low == L"{ramdiskoptions}" ||
           low == L"{ntldr}" ||
           low == L"{fwbootmgr}" ||
           low == L"{memdiag}";
}

inline bool IsValidBracedGuid(const std::wstring& input) {
    std::wstring s = Trim(input);
    if (s.size() != 38 || IsProtectedBcdAlias(s) || IsZeroOrEmptyGuid(s)) {
        return false;
    }
    if (s[0] != L'{' || s[37] != L'}') {
        return false;
    }
    for (size_t i = 1; i < 37; ++i) {
        if (i == 9 || i == 14 || i == 19 || i == 24) {
            if (s[i] != L'-') return false;
        } else {
            wchar_t ch = s[i];
            bool isHex = (ch >= L'0' && ch <= L'9') ||
                         (ch >= L'a' && ch <= L'f') ||
                         (ch >= L'A' && ch <= L'F');
            if (!isHex) return false;
        }
    }
    return true;
}

inline bool IsAllowedFormatFileSystem(const std::wstring& fs, std::wstring& outNormalized) {
    std::wstring low = ToLower(Trim(fs));
    if (low == L"ntfs") {
        outNormalized = L"NTFS";
        return true;
    }
    if (low == L"fat32") {
        outNormalized = L"FAT32";
        return true;
    }
    if (low == L"exfat") {
        outNormalized = L"exFAT";
        return true;
    }
    return false;
}

inline bool IsAllowedBootRepairMode(const std::wstring& mode, std::wstring& outNormalized) {
    std::wstring low = ToLower(Trim(mode));
    if (low == L"uefi") {
        outNormalized = L"UEFI";
        return true;
    }
    if (low == L"bios") {
        outNormalized = L"BIOS";
        return true;
    }
    if (low == L"all") {
        outNormalized = L"ALL";
        return true;
    }
    return false;
}

inline bool IsAllowedTaskMode(const std::wstring& mode, std::wstring& outNormalized) {
    std::wstring low = ToLower(Trim(mode));
    if (low.empty() || low == L"setup") {
        outNormalized = L"setup";
        return true;
    }
    if (low == L"backup") {
        outNormalized = L"backup";
        return true;
    }
    if (low == L"restore") {
        outNormalized = L"restore";
        return true;
    }
    return false;
}

inline bool IsAllowedBackupCompression(const std::wstring& comp, std::wstring& outNormalized) {
    std::wstring low = ToLower(Trim(comp));
    if (low.empty() || low == L"fast" || low == L"xpress") {
        outNormalized = L"fast";
        return true;
    }
    if (low == L"max" || low == L"maximum" || low == L"lzx") {
        outNormalized = L"max";
        return true;
    }
    if (low == L"none") {
        outNormalized = L"none";
        return true;
    }
    return false;
}

inline std::wstring Utf8ToWide(const std::string& utf8) {
    if (utf8.empty()) return {};
    int needed = MultiByteToWideChar(CP_UTF8, 0, utf8.data(), static_cast<int>(utf8.size()), nullptr, 0);
    if (needed <= 0) return {};
    std::wstring out(static_cast<size_t>(needed), L'\0');
    MultiByteToWideChar(CP_UTF8, 0, utf8.data(), static_cast<int>(utf8.size()), out.data(), needed);
    return out;
}

inline std::string WideToUtf8(const std::wstring& wide) {
    if (wide.empty()) return {};
    int needed = WideCharToMultiByte(CP_UTF8, 0, wide.data(), static_cast<int>(wide.size()), nullptr, 0, nullptr, nullptr);
    if (needed <= 0) return {};
    std::string out(static_cast<size_t>(needed), '\0');
    WideCharToMultiByte(CP_UTF8, 0, wide.data(), static_cast<int>(wide.size()), out.data(), needed, nullptr, nullptr);
    return out;
}

inline bool ReadTextFileAsWide(const std::wstring& path, std::wstring& outText, std::wstring& err) {
    HANDLE h = CreateFileW(path.c_str(), GENERIC_READ, FILE_SHARE_READ | FILE_SHARE_WRITE, nullptr, OPEN_EXISTING, FILE_ATTRIBUTE_NORMAL, nullptr);
    if (h == INVALID_HANDLE_VALUE) {
        err = L"Failed to open file: " + path + L" (Win32=" + std::to_wstring(GetLastError()) + L")";
        return false;
    }

    LARGE_INTEGER sizeLi{};
    if (!GetFileSizeEx(h, &sizeLi) || sizeLi.QuadPart <= 0 || sizeLi.QuadPart > 16 * 1024 * 1024) {
        CloseHandle(h);
        err = L"File is empty or exceeds 16 MiB limit: " + path;
        return false;
    }

    std::string raw(static_cast<size_t>(sizeLi.QuadPart), '\0');
    DWORD totalRead = 0;
    while (totalRead < raw.size()) {
        DWORD chunk = 0;
        if (!ReadFile(h, raw.data() + totalRead, static_cast<DWORD>(raw.size() - totalRead), &chunk, nullptr)) {
            CloseHandle(h);
            err = L"ReadFile failed on: " + path;
            return false;
        }
        if (chunk == 0) break;
        totalRead += chunk;
    }
    CloseHandle(h);
    raw.resize(totalRead);

    if (raw.size() >= 2 && static_cast<unsigned char>(raw[0]) == 0xFF && static_cast<unsigned char>(raw[1]) == 0xFE) {
        size_t wcharCount = (raw.size() - 2) / 2;
        outText.resize(wcharCount);
        memcpy(outText.data(), raw.data() + 2, wcharCount * 2);
        return true;
    }

    if (raw.size() >= 3 &&
        static_cast<unsigned char>(raw[0]) == 0xEF &&
        static_cast<unsigned char>(raw[1]) == 0xBB &&
        static_cast<unsigned char>(raw[2]) == 0xBF) {
        raw.erase(0, 3);
    }

    outText = Utf8ToWide(raw);
    return !outText.empty();
}

inline bool WriteUtf8TextFile(const std::wstring& path, const std::string& utf8, std::wstring& err) {
    HANDLE h = CreateFileW(path.c_str(), GENERIC_WRITE, 0, nullptr, CREATE_ALWAYS, FILE_ATTRIBUTE_NORMAL, nullptr);
    if (h == INVALID_HANDLE_VALUE) {
        err = L"Failed to create file: " + path + L" (Win32=" + std::to_wstring(GetLastError()) + L")";
        return false;
    }
    DWORD written = 0;
    BOOL ok = WriteFile(h, utf8.data(), static_cast<DWORD>(utf8.size()), &written, nullptr);
    DWORD gle = GetLastError();
    CloseHandle(h);
    if (!ok || written != utf8.size()) {
        err = L"WriteFile failed on: " + path + L" (Win32=" + std::to_wstring(gle) + L")";
        return false;
    }
    return true;
}

namespace detail {

class JsonScanner {
public:
    explicit JsonScanner(const std::wstring& src) : src_(src), pos_(0) {}

    bool ParseTopObject(std::map<std::wstring, std::wstring>& outValues, std::wstring& err) {
        SkipWs();
        if (!Consume(L'{')) {
            err = L"Expected '{' at start of JSON task manifest.";
            return false;
        }
        SkipWs();
        if (Peek() == L'}') {
            ++pos_;
            return true;
        }

        while (pos_ < src_.size()) {
            SkipWs();
            std::wstring key;
            if (!ParseString(key, err)) return false;

            SkipWs();
            if (!Consume(L':')) {
                err = L"Expected ':' after JSON key '" + key + L"'.";
                return false;
            }

            SkipWs();
            std::wstring val;
            if (!ParseScalarOrSkipValue(val, err)) return false;
            outValues[ToLower(key)] = val;

            SkipWs();
            if (Consume(L',')) {
                continue;
            }
            if (Consume(L'}')) {
                return true;
            }
            err = L"Expected ',' or '}' in JSON object.";
            return false;
        }

        err = L"Unexpected end of JSON input.";
        return false;
    }

private:
    const std::wstring& src_;
    size_t pos_;

    wchar_t Peek() const { return pos_ < src_.size() ? src_[pos_] : L'\0'; }

    bool Consume(wchar_t expected) {
        if (Peek() == expected) {
            ++pos_;
            return true;
        }
        return false;
    }

    void SkipWs() {
        while (pos_ < src_.size() && std::iswspace(src_[pos_])) {
            ++pos_;
        }
    }

    bool ParseString(std::wstring& out, std::wstring& err) {
        if (!Consume(L'"')) {
            err = L"Expected '\"' starting JSON string.";
            return false;
        }
        out.clear();
        while (pos_ < src_.size()) {
            wchar_t ch = src_[pos_++];
            if (ch == L'"') {
                return true;
            }
            if (ch == L'\\') {
                if (pos_ >= src_.size()) {
                    err = L"Unterminated escape in JSON string.";
                    return false;
                }
                wchar_t esc = src_[pos_++];
                switch (esc) {
                    case L'"': out.push_back(L'"'); break;
                    case L'\\': out.push_back(L'\\'); break;
                    case L'/': out.push_back(L'/'); break;
                    case L'b': out.push_back(L'\b'); break;
                    case L'f': out.push_back(L'\f'); break;
                    case L'n': out.push_back(L'\n'); break;
                    case L'r': out.push_back(L'\r'); break;
                    case L't': out.push_back(L'\t'); break;
                    case L'u': {
                        if (pos_ + 4 > src_.size()) {
                            err = L"Incomplete \\uXXXX escape.";
                            return false;
                        }
                        unsigned int code = 0;
                        for (int i = 0; i < 4; ++i) {
                            wchar_t h = src_[pos_++];
                            code <<= 4;
                            if (h >= L'0' && h <= L'9') code |= (h - L'0');
                            else if (h >= L'a' && h <= L'f') code |= (h - L'a' + 10);
                            else if (h >= L'A' && h <= L'F') code |= (h - L'A' + 10);
                            else {
                                err = L"Invalid hex digit in \\uXXXX escape.";
                                return false;
                            }
                        }
                        out.push_back(static_cast<wchar_t>(code));
                        break;
                    }
                    default:
                        out.push_back(esc);
                        break;
                }
            } else {
                out.push_back(ch);
            }
        }
        err = L"Unterminated JSON string.";
        return false;
    }

    bool ParseScalarOrSkipValue(std::wstring& out, std::wstring& err) {
        wchar_t ch = Peek();
        if (ch == L'"') {
            return ParseString(out, err);
        }
        if (ch == L'{' || ch == L'[') {
            return SkipCompound(out, err);
        }
        size_t start = pos_;
        while (pos_ < src_.size()) {
            wchar_t c = src_[pos_];
            if (c == L',' || c == L'}' || c == L']' || std::iswspace(c)) {
                break;
            }
            ++pos_;
        }
        if (pos_ == start) {
            err = L"Empty JSON value.";
            return false;
        }
        std::wstring token = src_.substr(start, pos_ - start);
        if (token == L"null") {
            out.clear();
        } else {
            out = token;
        }
        return true;
    }

    bool SkipCompound(std::wstring& out, std::wstring& err) {
        wchar_t open = src_[pos_++];
        wchar_t close = (open == L'{') ? L'}' : L']';
        int depth = 1;
        out.clear();
        while (pos_ < src_.size() && depth > 0) {
            wchar_t c = src_[pos_++];
            if (c == L'"') {
                --pos_;
                std::wstring dummy;
                if (!ParseString(dummy, err)) return false;
                continue;
            }
            if (c == open) ++depth;
            else if (c == close) --depth;
        }
        if (depth != 0) {
            err = L"Unterminated nested JSON object/array.";
            return false;
        }
        return true;
    }
};

inline bool TryParseBool(const std::wstring& s, bool defaultVal) {
    std::wstring l = ToLower(Trim(s));
    if (l == L"true" || l == L"1") return true;
    if (l == L"false" || l == L"0") return false;
    return defaultVal;
}

inline int TryParseInt(const std::wstring& s, int defaultVal) {
    if (s.empty()) return defaultVal;
    try {
        return std::stoi(s);
    } catch (...) {
        return defaultVal;
    }
}

inline long long TryParseInt64(const std::wstring& s, long long defaultVal) {
    if (s.empty()) return defaultVal;
    try {
        return std::stoll(s);
    } catch (...) {
        return defaultVal;
    }
}

} // namespace detail

inline bool LoadPeTaskManifest(const std::wstring& path, PeTaskManifest& manifest, std::wstring& err) {
    std::wstring jsonText;
    if (!ReadTextFileAsWide(path, jsonText, err)) {
        return false;
    }

    std::map<std::wstring, std::wstring> kv;
    detail::JsonScanner scanner(jsonText);
    if (!scanner.ParseTopObject(kv, err)) {
        return false;
    }

    auto get = [&](const wchar_t* key) -> std::wstring {
        auto it = kv.find(key);
        return it != kv.end() ? it->second : L"";
    };
    auto hasKey = [&](const wchar_t* key) -> bool {
        return kv.find(key) != kv.end();
    };

    manifest = PeTaskManifest{};
    manifest.schemaVersion = detail::TryParseInt(get(L"schemaversion"), 0);
    manifest.taskId = get(L"taskid");
    manifest.mode = ToLower(get(L"mode"));
    manifest.createdUtc = get(L"createdutc");
    manifest.countdownSeconds = detail::TryParseInt(get(L"countdownseconds"), 5);

    manifest.targetDiskGuid = get(L"targetdiskguid");
    manifest.targetPartitionGuid = get(L"targetpartitionguid");
    manifest.targetDiskNumber = detail::TryParseInt(get(L"targetdisknumber"), -1);
    manifest.targetPartitionNumber = detail::TryParseInt(get(L"targetpartitionnumber"), 0);
    manifest.targetPartitionOffsetBytes = detail::TryParseInt64(get(L"targetpartitionoffsetbytes"), 0);
    manifest.targetFallbackDrive = get(L"targetfallbackdrive");
    manifest.formatTargetBeforeApply = detail::TryParseBool(get(L"formattargetbeforeapply"), false);
    std::wstring fmtFs = get(L"formatfilesystem");
    manifest.formatFileSystem = fmtFs.empty() ? L"NTFS" : fmtFs;

    manifest.sourceDiskGuid = get(L"sourcediskguid");
    manifest.sourcePartitionGuid = get(L"sourcepartitionguid");
    manifest.sourceImageRelativePath = get(L"sourceimagerelativepath");
    manifest.sourceImageFallbackPath = get(L"sourceimagefallbackpath");
    manifest.imageIndex = detail::TryParseInt(get(L"imageindex"), 1);

    manifest.espDiskGuid = get(L"espdiskguid");
    manifest.espPartitionGuid = get(L"esppartitionguid");
    manifest.driversRelativePath = get(L"driversrelativepath");
    manifest.unattendRelativePath = get(L"unattendrelativepath");
    manifest.bootRepairMode = get(L"bootrepairmode");

    manifest.autoRebootAfterComplete = detail::TryParseBool(get(L"autorebootaftercomplete"), false);
    manifest.removeTempPeEntryOnComplete = detail::TryParseBool(get(L"removetemppeentryoncomplete"), false);
    manifest.peBcdLoaderGuid = get(L"pebcdloaderguid");
    manifest.peBcdSdiGuid = get(L"pebcdsdiguid");

    // Trailing fields
    manifest.backupDestinationDiskGuid = get(L"backupdestinationdiskguid");
    manifest.backupDestinationPartitionGuid = get(L"backupdestinationpartitionguid");
    manifest.backupDestinationRelativePath = get(L"backupdestinationrelativepath");
    manifest.backupCompression = get(L"backupcompression");
    manifest.backupImageName = get(L"backupimagename");
    manifest.wifiProfilesRelativePath = get(L"wifiprofilesrelativepath");
    manifest.skipOobeStraightToDesktop = detail::TryParseBool(get(L"skipoobestraighttodesktop"), false);
    manifest.bypassWin11Requirements = hasKey(L"bypasswin11requirements")
        ? detail::TryParseBool(get(L"bypasswin11requirements"), true)
        : true;
    manifest.classicContextMenu = detail::TryParseBool(get(L"classiccontextmenu"), false);
    manifest.disableTelemetry = detail::TryParseBool(get(L"disabletelemetry"), false);
    manifest.removeBloatware = detail::TryParseBool(get(L"removebloatware"), false);
    manifest.disableDefender = detail::TryParseBool(get(L"disabledefender"), false);
    manifest.assetsDiskGuid = get(L"assetsdiskguid");
    manifest.assetsPartitionGuid = get(L"assetspartitionguid");

    if (manifest.schemaVersion != 1) {
        err = L"Unsupported or missing PeTaskManifest schemaVersion (expected 1, got " +
              std::to_wstring(manifest.schemaVersion) + L").";
        return false;
    }

    std::wstring normalizedTaskMode;
    if (!IsAllowedTaskMode(manifest.mode, normalizedTaskMode)) {
        err = L"Disallowed mode in PeTaskManifest (allowed: setup, backup, restore): " + manifest.mode;
        return false;
    }
    manifest.mode = normalizedTaskMode;

    if (manifest.mode != L"backup" && manifest.imageIndex < 1) {
        err = L"Invalid imageIndex in PeTaskManifest (must be >= 1).";
        return false;
    }

    std::wstring normalizedFs;
    if (!IsAllowedFormatFileSystem(manifest.formatFileSystem, normalizedFs)) {
        err = L"Disallowed formatFileSystem in PeTaskManifest (allowed: NTFS, FAT32, exFAT): " + manifest.formatFileSystem;
        return false;
    }
    manifest.formatFileSystem = normalizedFs;

    if (!manifest.bootRepairMode.empty()) {
        std::wstring normalizedMode;
        if (!IsAllowedBootRepairMode(manifest.bootRepairMode, normalizedMode)) {
            err = L"Disallowed bootRepairMode in PeTaskManifest (allowed: UEFI, BIOS, ALL): " + manifest.bootRepairMode;
            return false;
        }
        manifest.bootRepairMode = normalizedMode;
    }

    std::wstring normalizedComp;
    if (!IsAllowedBackupCompression(manifest.backupCompression, normalizedComp)) {
        err = L"Disallowed backupCompression in PeTaskManifest (allowed: fast, max, none): " + manifest.backupCompression;
        return false;
    }
    manifest.backupCompression = normalizedComp;

    if (!manifest.peBcdLoaderGuid.empty() && !IsValidBracedGuid(manifest.peBcdLoaderGuid)) {
        err = L"Invalid or protected peBcdLoaderGuid in PeTaskManifest: " + manifest.peBcdLoaderGuid;
        return false;
    }

    if (!manifest.peBcdSdiGuid.empty() && !IsValidBracedGuid(manifest.peBcdSdiGuid)) {
        err = L"Invalid or protected peBcdSdiGuid in PeTaskManifest: " + manifest.peBcdSdiGuid;
        return false;
    }

    if (HasUnsafeCliChars(manifest.sourceImageRelativePath) ||
        HasUnsafeCliChars(manifest.sourceImageFallbackPath) ||
        HasUnsafeCliChars(manifest.driversRelativePath) ||
        HasUnsafeCliChars(manifest.unattendRelativePath) ||
        HasUnsafeCliChars(manifest.backupDestinationRelativePath) ||
        HasUnsafeCliChars(manifest.backupImageName) ||
        HasUnsafeCliChars(manifest.wifiProfilesRelativePath)) {
        err = L"Unsafe CLI characters detected in PeTaskManifest path fields.";
        return false;
    }

    return true;
}

inline std::string GenerateStandaloneUnattendXml(
    bool bypassWin11,
    bool skipOobeStraightToDesktop,
    bool classicContextMenu,
    bool disableTelemetry,
    bool removeBloatware,
    bool disableDefender,
    bool importWifiProfiles) {

    std::ostringstream oss;
    oss << "<?xml version=\"1.0\" encoding=\"utf-8\"?>\r\n"
        << "<!-- Generated by JSYOS PeAgent -->\r\n"
        << "<unattend xmlns=\"urn:schemas-microsoft-com:unattend\">\r\n";

    if (bypassWin11) {
        oss << "  <settings pass=\"windowsPE\">\r\n"
            << "    <component name=\"Microsoft-Windows-Setup\" processorArchitecture=\"amd64\" publicKeyToken=\"31bf3856ad364e35\" language=\"neutral\" versionScope=\"nonSxS\" xmlns:wcm=\"http://schemas.microsoft.com/WMIConfig/2002/State\" xmlns:xsi=\"http://www.w3.org/2001/XMLSchema-instance\">\r\n"
            << "      <RunSynchronous>\r\n"
            << "        <RunSynchronousCommand wcm:action=\"add\"><Order>1</Order><Description>Bypass TPM</Description><Path>reg add HKLM\\SYSTEM\\Setup\\LabConfig /v BypassTPMCheck /t REG_DWORD /d 1 /f</Path></RunSynchronousCommand>\r\n"
            << "        <RunSynchronousCommand wcm:action=\"add\"><Order>2</Order><Description>Bypass RAM</Description><Path>reg add HKLM\\SYSTEM\\Setup\\LabConfig /v BypassRAMCheck /t REG_DWORD /d 1 /f</Path></RunSynchronousCommand>\r\n"
            << "        <RunSynchronousCommand wcm:action=\"add\"><Order>3</Order><Description>Bypass SecureBoot</Description><Path>reg add HKLM\\SYSTEM\\Setup\\LabConfig /v BypassSecureBootCheck /t REG_DWORD /d 1 /f</Path></RunSynchronousCommand>\r\n"
            << "        <RunSynchronousCommand wcm:action=\"add\"><Order>4</Order><Description>Bypass CPU</Description><Path>reg add HKLM\\SYSTEM\\Setup\\LabConfig /v BypassCPUCheck /t REG_DWORD /d 1 /f</Path></RunSynchronousCommand>\r\n"
            << "        <RunSynchronousCommand wcm:action=\"add\"><Order>5</Order><Description>Bypass Storage</Description><Path>reg add HKLM\\SYSTEM\\Setup\\LabConfig /v BypassStorageCheck /t REG_DWORD /d 1 /f</Path></RunSynchronousCommand>\r\n"
            << "      </RunSynchronous>\r\n"
            << "    </component>\r\n"
            << "  </settings>\r\n";
    }

    oss << "  <settings pass=\"specialize\">\r\n"
        << "    <component name=\"Microsoft-Windows-Shell-Setup\" processorArchitecture=\"amd64\" publicKeyToken=\"31bf3856ad364e35\" language=\"neutral\" versionScope=\"nonSxS\" xmlns:wcm=\"http://schemas.microsoft.com/WMIConfig/2002/State\" xmlns:xsi=\"http://www.w3.org/2001/XMLSchema-instance\">\r\n"
        << "      <ComputerName>WIN11-PC</ComputerName>\r\n"
        << "      <TimeZone>China Standard Time</TimeZone>\r\n"
        << "    </component>\r\n";

    std::vector<std::string> specCmds;
    if (bypassWin11) {
        specCmds.push_back("reg add HKLM\\SYSTEM\\Setup\\LabConfig /v BypassTPMCheck /t REG_DWORD /d 1 /f");
        specCmds.push_back("reg add HKLM\\SYSTEM\\Setup\\LabConfig /v BypassRAMCheck /t REG_DWORD /d 1 /f");
        specCmds.push_back("reg add HKLM\\SYSTEM\\Setup\\LabConfig /v BypassSecureBootCheck /t REG_DWORD /d 1 /f");
        specCmds.push_back("reg add HKLM\\SYSTEM\\Setup\\LabConfig /v BypassCPUCheck /t REG_DWORD /d 1 /f");
        specCmds.push_back("reg add HKLM\\SYSTEM\\Setup\\LabConfig /v BypassStorageCheck /t REG_DWORD /d 1 /f");
        specCmds.push_back("reg add HKLM\\SYSTEM\\Setup\\MoSetup /v AllowUpgradesWithUnsupportedTPMOrCPU /t REG_DWORD /d 1 /f");
    }
    if (skipOobeStraightToDesktop) {
        specCmds.push_back("reg add HKLM\\SOFTWARE\\Microsoft\\Windows\\CurrentVersion\\OOBE /v BypassNRO /t REG_DWORD /d 1 /f");
        specCmds.push_back("reg add HKLM\\SOFTWARE\\Policies\\Microsoft\\Windows\\OOBE /v DisablePrivacyExperience /t REG_DWORD /d 1 /f");
    }
    if (disableTelemetry) {
        specCmds.push_back("reg add HKLM\\SOFTWARE\\Policies\\Microsoft\\Windows\\DataCollection /v AllowTelemetry /t REG_DWORD /d 0 /f");
    }
    if (removeBloatware) {
        specCmds.push_back("reg add HKLM\\SOFTWARE\\Policies\\Microsoft\\Windows\\CloudContent /v DisableWindowsConsumerFeatures /t REG_DWORD /d 1 /f");
    }
    if (disableDefender) {
        specCmds.push_back("reg add \"HKLM\\SOFTWARE\\Policies\\Microsoft\\Windows Defender\" /v DisableAntiSpyware /t REG_DWORD /d 1 /f");
    }
    if (!specCmds.empty()) {
        oss << "    <component name=\"Microsoft-Windows-Deployment\" processorArchitecture=\"amd64\" publicKeyToken=\"31bf3856ad364e35\" language=\"neutral\" versionScope=\"nonSxS\" xmlns:wcm=\"http://schemas.microsoft.com/WMIConfig/2002/State\" xmlns:xsi=\"http://www.w3.org/2001/XMLSchema-instance\">\r\n"
            << "      <RunSynchronous>\r\n";
        for (size_t i = 0; i < specCmds.size(); ++i) {
            oss << "        <RunSynchronousCommand wcm:action=\"add\"><Order>" << (i + 1)
                << "</Order><Path>" << specCmds[i] << "</Path></RunSynchronousCommand>\r\n";
        }
        oss << "      </RunSynchronous>\r\n"
            << "    </component>\r\n";
    }
    oss << "  </settings>\r\n";

    oss << "  <settings pass=\"oobeSystem\">\r\n"
        << "    <component name=\"Microsoft-Windows-International-Core\" processorArchitecture=\"amd64\" publicKeyToken=\"31bf3856ad364e35\" language=\"neutral\" versionScope=\"nonSxS\" xmlns:wcm=\"http://schemas.microsoft.com/WMIConfig/2002/State\" xmlns:xsi=\"http://www.w3.org/2001/XMLSchema-instance\">\r\n"
        << "      <InputLocale>zh-CN</InputLocale>\r\n"
        << "      <SystemLocale>zh-CN</SystemLocale>\r\n"
        << "      <UILanguage>zh-CN</UILanguage>\r\n"
        << "      <UserLocale>zh-CN</UserLocale>\r\n"
        << "    </component>\r\n"
        << "    <component name=\"Microsoft-Windows-Shell-Setup\" processorArchitecture=\"amd64\" publicKeyToken=\"31bf3856ad364e35\" language=\"neutral\" versionScope=\"nonSxS\" xmlns:wcm=\"http://schemas.microsoft.com/WMIConfig/2002/State\" xmlns:xsi=\"http://www.w3.org/2001/XMLSchema-instance\">\r\n"
        << "      <OOBE>\r\n"
        << "        <HideEULAPage>true</HideEULAPage>\r\n"
        << "        <HideLocalAccountScreen>" << (skipOobeStraightToDesktop ? "true" : "false") << "</HideLocalAccountScreen>\r\n"
        << "        <HideOEMRegistrationScreen>true</HideOEMRegistrationScreen>\r\n"
        << "        <HideOnlineAccountScreens>" << (skipOobeStraightToDesktop ? "true" : "false") << "</HideOnlineAccountScreens>\r\n"
        << "        <HideWirelessSetupInOOBE>" << (skipOobeStraightToDesktop ? "true" : "false") << "</HideWirelessSetupInOOBE>\r\n"
        << "        <ProtectYourPC>3</ProtectYourPC>\r\n"
        << "        <SkipMachineOOBE>false</SkipMachineOOBE>\r\n"
        << "        <SkipUserOOBE>false</SkipUserOOBE>\r\n"
        << "      </OOBE>\r\n";

    if (skipOobeStraightToDesktop) {
        oss << "      <UserAccounts>\r\n"
            << "        <LocalAccounts>\r\n"
            << "          <LocalAccount wcm:action=\"add\">\r\n"
            << "            <Password><Value></Value><PlainText>true</PlainText></Password>\r\n"
            << "            <Description>JSYOS Local Administrator</Description>\r\n"
            << "            <DisplayName>Admin</DisplayName>\r\n"
            << "            <Group>Administrators</Group>\r\n"
            << "            <Name>Admin</Name>\r\n"
            << "          </LocalAccount>\r\n"
            << "        </LocalAccounts>\r\n"
            << "      </UserAccounts>\r\n"
            << "      <AutoLogon>\r\n"
            << "        <Password><Value></Value><PlainText>true</PlainText></Password>\r\n"
            << "        <Enabled>true</Enabled>\r\n"
            << "        <LogonCount>9999999</LogonCount>\r\n"
            << "        <Username>Admin</Username>\r\n"
            << "      </AutoLogon>\r\n";
    }

    std::vector<std::string> firstLogon;
    if (classicContextMenu) {
        firstLogon.push_back("reg add \"HKCU\\Software\\Classes\\CLSID\\{86ca1aa0-34aa-4e8b-a509-50c905bae2a2}\\InprocServer32\" /f /ve");
    }
    if (importWifiProfiles) {
        firstLogon.push_back("cmd.exe /c for %f in (\"%WINDIR%\\Temp\\JsyOsWifiProfiles\\*.xml\") do netsh wlan add profile filename=\"%f\" user=all &amp;&amp; rmdir /s /q \"%WINDIR%\\Temp\\JsyOsWifiProfiles\"");
    }
    if (removeBloatware) {
        firstLogon.push_back("powershell.exe -NoProfile -ExecutionPolicy Bypass -Command \"@('*BingNews*','*BingWeather*','*Clipchamp*','*Disney*','*MicrosoftSolitaireCollection*','*Spotify*','*TikTok*','*XboxGamingOverlay*','*ZuneVideo*') | ForEach-Object { Get-AppxPackage -Name $_ -AllUsers | Remove-AppxPackage -AllUsers -ErrorAction SilentlyContinue }\"");
    }

    if (!firstLogon.empty()) {
        oss << "      <FirstLogonCommands>\r\n";
        for (size_t i = 0; i < firstLogon.size(); ++i) {
            oss << "        <SynchronousCommand wcm:action=\"add\">\r\n"
                << "          <Order>" << (i + 1) << "</Order>\r\n"
                << "          <CommandLine>" << firstLogon[i] << "</CommandLine>\r\n"
                << "        </SynchronousCommand>\r\n";
        }
        oss << "      </FirstLogonCommands>\r\n";
    }

    oss << "    </component>\r\n"
        << "  </settings>\r\n"
        << "</unattend>\r\n";
    return oss.str();
}

} // namespace jsyos::pe
