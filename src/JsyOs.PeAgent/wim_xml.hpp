#pragma once

#include "pe_task.hpp"
#include "disk_guid.hpp"
#include <cstdint>
#include <cstring>
#include <string>
#include <vector>

namespace jsyos::pe {

struct WimImageEntry {
    int index = 1;
    std::wstring name;
    std::wstring description;
    std::wstring architecture;
    std::wstring version;
    long long totalBytes = 0;

    std::wstring FormatDisplayLine() const {
        std::wstring title = !name.empty() ? name : (!description.empty() ? description : (L"映像 " + std::to_wstring(index)));
        std::wstring extra;
        if (!architecture.empty()) extra += architecture;
        if (!version.empty()) {
            if (!extra.empty()) extra += L", ";
            extra += version;
        }
        if (totalBytes > 0) {
            if (!extra.empty()) extra += L", ";
            extra += FormatBytesHuman(totalBytes);
        }
        if (extra.empty()) {
            return L"[" + std::to_wstring(index) + L"] " + title;
        }
        return L"[" + std::to_wstring(index) + L"] " + title + L" (" + extra + L")";
    }
};

namespace detail {

inline std::wstring ExtractXmlTagText(const std::wstring& block, const wchar_t* tagName) {
    std::wstring openTag = std::wstring(L"<") + tagName;
    std::wstring closeTag = std::wstring(L"</") + tagName + L">";
    size_t pos = 0;
    while (pos < block.size()) {
        size_t start = block.find(openTag, pos);
        if (start == std::wstring::npos) return L"";
        size_t afterName = start + openTag.size();
        if (afterName >= block.size()) return L"";
        wchar_t nextCh = block[afterName];
        if (nextCh != L'>' && !std::iswspace(nextCh) && nextCh != L'/') {
            pos = afterName;
            continue;
        }
        size_t gt = block.find(L'>', afterName);
        if (gt == std::wstring::npos) return L"";
        if (gt > 0 && block[gt - 1] == L'/') return L"";
        size_t end = block.find(closeTag, gt + 1);
        if (end == std::wstring::npos) return L"";
        return Trim(block.substr(gt + 1, end - (gt + 1)));
    }
    return L"";
}

inline int ExtractImageIndexAttr(const std::wstring& imageOpenTag) {
    std::wstring low = ToLower(imageOpenTag);
    size_t idxPos = low.find(L"index");
    if (idxPos == std::wstring::npos) return 0;
    size_t eq = low.find(L'=', idxPos);
    if (eq == std::wstring::npos) return 0;
    size_t q1 = low.find_first_of(L"\"'", eq + 1);
    if (q1 == std::wstring::npos) return 0;
    size_t q2 = low.find(low[q1], q1 + 1);
    if (q2 == std::wstring::npos) return 0;
    return TryParseInt(imageOpenTag.substr(q1 + 1, q2 - q1 - 1), 0);
}

inline std::wstring MapWimArchCode(const std::wstring& code) {
    std::wstring c = Trim(code);
    if (c == L"0") return L"x86";
    if (c == L"9") return L"x64";
    if (c == L"12") return L"ARM64";
    if (c == L"5") return L"ARM";
    return c;
}

inline bool ReadWimEmbeddedXml(const std::wstring& filePath, std::wstring& outXml) {
    outXml.clear();
    HANDLE h = CreateFileW(
        filePath.c_str(),
        GENERIC_READ,
        FILE_SHARE_READ | FILE_SHARE_WRITE,
        nullptr,
        OPEN_EXISTING,
        FILE_ATTRIBUTE_NORMAL,
        nullptr);
    if (h == INVALID_HANDLE_VALUE) {
        return false;
    }

    BYTE header[208]{};
    DWORD readBytes = 0;
    BOOL ok = ReadFile(h, header, sizeof(header), &readBytes, nullptr);
    if (!ok || readBytes < 96) {
        CloseHandle(h);
        return false;
    }

    static const char kMagic[8] = { 'M', 'S', 'W', 'I', 'M', 0, 0, 0 };
    if (std::memcmp(header, kMagic, 8) != 0) {
        CloseHandle(h);
        return false;
    }

    uint64_t sizeAndFlags = 0;
    uint64_t xmlOffset = 0;
    uint64_t originalSize = 0;
    std::memcpy(&sizeAndFlags, header + 72, sizeof(uint64_t));
    std::memcpy(&xmlOffset, header + 80, sizeof(uint64_t));
    std::memcpy(&originalSize, header + 88, sizeof(uint64_t));

    uint8_t flags = static_cast<uint8_t>(sizeAndFlags >> 56);
    uint64_t xmlSize = sizeAndFlags & 0x00FFFFFFFFFFFFFFULL;

    // Bit 2 (0x04) = WIM_RESHDR_FLAG_COMPRESSED
    if ((flags & 0x04u) != 0 || xmlSize == 0 || xmlSize > 8ULL * 1024ULL * 1024ULL || xmlOffset < 96) {
        CloseHandle(h);
        return false;
    }

    LARGE_INTEGER fileSize{};
    if (!GetFileSizeEx(h, &fileSize) || static_cast<uint64_t>(fileSize.QuadPart) < xmlOffset + xmlSize) {
        CloseHandle(h);
        return false;
    }

    LARGE_INTEGER movePos{};
    movePos.QuadPart = static_cast<LONGLONG>(xmlOffset);
    if (!SetFilePointerEx(h, movePos, nullptr, FILE_BEGIN)) {
        CloseHandle(h);
        return false;
    }

    std::vector<BYTE> buf(static_cast<size_t>(xmlSize));
    DWORD total = 0;
    while (total < buf.size()) {
        DWORD chunk = 0;
        if (!ReadFile(h, buf.data() + total, static_cast<DWORD>(buf.size() - total), &chunk, nullptr) || chunk == 0) {
            break;
        }
        total += chunk;
    }
    CloseHandle(h);
    if (total != buf.size() || buf.size() < 4) {
        return false;
    }

    size_t offset = 0;
    if (buf[0] == 0xFF && buf[1] == 0xFE) {
        offset = 2;
    }
    size_t wcharCount = (buf.size() - offset) / 2;
    outXml.resize(wcharCount);
    std::memcpy(outXml.data(), buf.data() + offset, wcharCount * 2);
    return outXml.find(L"<WIM") != std::wstring::npos || outXml.find(L"<IMAGE") != std::wstring::npos;
}

inline std::vector<WimImageEntry> ParseWimXmlText(const std::wstring& xml) {
    std::vector<WimImageEntry> out;
    size_t pos = 0;
    while (pos < xml.size()) {
        size_t imgStart = xml.find(L"<IMAGE", pos);
        if (imgStart == std::wstring::npos) break;
        size_t openGt = xml.find(L'>', imgStart);
        if (openGt == std::wstring::npos) break;
        size_t imgEnd = xml.find(L"</IMAGE>", openGt);
        if (imgEnd == std::wstring::npos) break;

        std::wstring openTag = xml.substr(imgStart, openGt - imgStart + 1);
        std::wstring body = xml.substr(openGt + 1, imgEnd - (openGt + 1));

        WimImageEntry item;
        item.index = ExtractImageIndexAttr(openTag);
        if (item.index <= 0) item.index = static_cast<int>(out.size()) + 1;

        item.name = ExtractXmlTagText(body, L"DISPLAYNAME");
        if (item.name.empty()) item.name = ExtractXmlTagText(body, L"NAME");
        item.description = ExtractXmlTagText(body, L"DISPLAYDESCRIPTION");
        if (item.description.empty()) item.description = ExtractXmlTagText(body, L"DESCRIPTION");
        item.totalBytes = TryParseInt64(ExtractXmlTagText(body, L"TOTALBYTES"), 0);

        std::wstring winBlock = ExtractXmlTagText(body, L"WINDOWS");
        if (!winBlock.empty()) {
            item.architecture = MapWimArchCode(ExtractXmlTagText(winBlock, L"ARCH"));
            std::wstring verBlock = ExtractXmlTagText(winBlock, L"VERSION");
            if (!verBlock.empty()) {
                std::wstring maj = ExtractXmlTagText(verBlock, L"MAJOR");
                std::wstring min = ExtractXmlTagText(verBlock, L"MINOR");
                std::wstring bld = ExtractXmlTagText(verBlock, L"BUILD");
                if (!maj.empty() && !bld.empty()) {
                    item.version = maj + L"." + (min.empty() ? L"0" : min) + L"." + bld;
                }
            }
        }

        out.push_back(std::move(item));
        pos = imgEnd + 8;
    }
    return out;
}

inline std::vector<WimImageEntry> InspectWimViaDism(const std::wstring& imagePath) {
    std::vector<WimImageEntry> out;
    wchar_t sysDir[MAX_PATH]{};
    UINT sysLen = GetSystemDirectoryW(sysDir, ARRAYSIZE(sysDir));
    std::wstring dism = (sysLen > 0 && sysLen < ARRAYSIZE(sysDir))
        ? (std::wstring(sysDir, sysLen) + L"\\dism.exe")
        : L"dism.exe";

    std::wstring cmdLine = L"\"" + dism + L"\" /English /Get-ImageInfo /ImageFile:\"" + imagePath + L"\"";

    SECURITY_ATTRIBUTES sa{};
    sa.nLength = sizeof(sa);
    sa.bInheritHandle = TRUE;
    HANDLE hRead = nullptr, hWrite = nullptr;
    if (!CreatePipe(&hRead, &hWrite, &sa, 0)) {
        return out;
    }
    SetHandleInformation(hRead, HANDLE_FLAG_INHERIT, 0);

    STARTUPINFOW si{};
    si.cb = sizeof(si);
    si.dwFlags = STARTF_USESTDHANDLES | STARTF_USESHOWWINDOW;
    si.wShowWindow = SW_HIDE;
    si.hStdOutput = hWrite;
    si.hStdError = hWrite;
    si.hStdInput = nullptr;

    PROCESS_INFORMATION pi{};
    std::vector<wchar_t> mutableCmd(cmdLine.begin(), cmdLine.end());
    mutableCmd.push_back(L'\0');

    BOOL started = CreateProcessW(
        dism.c_str(),
        mutableCmd.data(),
        nullptr,
        nullptr,
        TRUE,
        CREATE_NO_WINDOW,
        nullptr,
        nullptr,
        &si,
        &pi);
    CloseHandle(hWrite);

    std::string rawOut;
    if (started) {
        char buf[4096]{};
        DWORD bytesRead = 0;
        while (ReadFile(hRead, buf, sizeof(buf), &bytesRead, nullptr) && bytesRead > 0) {
            rawOut.append(buf, bytesRead);
            if (rawOut.size() > 512 * 1024) break;
        }
        WaitForSingleObject(pi.hProcess, 15000);
        CloseHandle(pi.hThread);
        CloseHandle(pi.hProcess);
    }
    CloseHandle(hRead);

    std::wstring text = Utf8ToWide(rawOut);
    std::wistringstream iss(text);
    std::wstring line;
    WimImageEntry current;
    bool inEntry = false;

    while (std::getline(iss, line)) {
        std::wstring trimmed = Trim(line);
        std::wstring low = ToLower(trimmed);
        if (low.rfind(L"index :", 0) == 0) {
            if (inEntry) out.push_back(current);
            current = WimImageEntry{};
            current.index = TryParseInt(Trim(trimmed.substr(7)), 1);
            inEntry = true;
        } else if (inEntry && low.rfind(L"name :", 0) == 0) {
            current.name = Trim(trimmed.substr(6));
        } else if (inEntry && low.rfind(L"description :", 0) == 0) {
            current.description = Trim(trimmed.substr(13));
        } else if (inEntry && low.rfind(L"size :", 0) == 0) {
            std::wstring sz = Trim(trimmed.substr(6));
            std::wstring digits;
            for (wchar_t c : sz) {
                if (c >= L'0' && c <= L'9') digits.push_back(c);
            }
            current.totalBytes = TryParseInt64(digits, 0);
        }
    }
    if (inEntry) out.push_back(current);
    return out;
}

} // namespace detail

inline std::vector<WimImageEntry> InspectWimOrEsdImages(const std::wstring& imagePath) {
    std::wstring xml;
    if (detail::ReadWimEmbeddedXml(imagePath, xml)) {
        auto parsed = detail::ParseWimXmlText(xml);
        if (!parsed.empty()) {
            return parsed;
        }
    }
    auto dismParsed = detail::InspectWimViaDism(imagePath);
    if (!dismParsed.empty()) {
        return dismParsed;
    }
    WimImageEntry fallback;
    fallback.index = 1;
    fallback.name = L"默认映像 (Index 1)";
    return { fallback };
}

} // namespace jsyos::pe
