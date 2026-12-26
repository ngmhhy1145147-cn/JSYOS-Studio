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
};

inline std::wstring ToLower(std::wstring s) {
    for (auto& ch : s) {
        ch = static_cast<wchar_t>(std::towlower(ch));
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

inline std::wstring Utf8ToWide(const std::string& utf8) {
    if (utf8.empty()) return {};
    int needed = MultiByteToWideChar(CP_UTF8, 0, utf8.data(), static_cast<int>(utf8.size()), nullptr, 0);
    if (needed <= 0) return {};
    std::wstring out(static_cast<size_t>(needed), L'\0');
    MultiByteToWideChar(CP_UTF8, 0, utf8.data(), static_cast<int>(utf8.size()), out.data(), needed);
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

    if (manifest.schemaVersion != 1) {
        err = L"Unsupported or missing PeTaskManifest schemaVersion (expected 1, got " +
              std::to_wstring(manifest.schemaVersion) + L").";
        return false;
    }

    if (manifest.imageIndex < 1) {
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
        HasUnsafeCliChars(manifest.unattendRelativePath)) {
        err = L"Unsafe CLI characters detected in PeTaskManifest path fields.";
        return false;
    }

    return true;
}

} // namespace jsyos::pe
