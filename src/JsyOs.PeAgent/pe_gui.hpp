#pragma once

#include "executor.hpp"
#include "wim_xml.hpp"
#include <commctrl.h>
#include <shlobj.h>
#include <shellapi.h>
#include <atomic>
#include <mutex>
#include <sstream>
#include <string>
#include <thread>
#include <vector>

namespace jsyos::pe {

namespace gui {

constexpr UINT WM_PE_LOG_LINE    = WM_APP + 101;
constexpr UINT WM_PE_PROGRESS    = WM_APP + 102;
constexpr UINT WM_PE_TASK_DONE   = WM_APP + 103;
constexpr UINT WM_PE_IMG_SCANNED = WM_APP + 104;

// Control IDs
enum ControlId : int {
    IDC_HEADER_TITLE = 1001,
    IDC_HEADER_SUB   = 1002,
    IDC_MAIN_TAB     = 1003,
    IDC_STATUS_LABEL = 1004,
    IDC_PROGRESS_BAR = 1005,
    IDC_LOG_EDIT     = 1006,

    // Auto handoff overlay panel
    IDC_AUTO_SUMMARY      = 1101,
    IDC_AUTO_COUNTDOWN    = 1102,
    IDC_AUTO_BTN_CANCEL   = 1103,
    IDC_AUTO_BTN_RUN_NOW  = 1104,
    IDC_AUTO_BTN_MANUAL   = 1105,
    IDC_AUTO_BTN_CMD      = 1106,

    // Tab 1: Install / Restore
    IDC_T1_IMG_COMBO      = 1201,
    IDC_T1_BTN_BROWSE     = 1202,
    IDC_T1_BTN_SCAN       = 1203,
    IDC_T1_INDEX_COMBO    = 1204,
    IDC_T1_TARGET_COMBO   = 1205,
    IDC_T1_BTN_REFRESH    = 1206,
    IDC_T1_CHK_FORMAT     = 1207,
    IDC_T1_CHK_DRIVERS    = 1208,
    IDC_T1_DRV_EDIT       = 1209,
    IDC_T1_BTN_DRV_BROWSE = 1210,
    IDC_T1_CHK_OOBE       = 1211,
    IDC_T1_CHK_BYPASS11   = 1212,
    IDC_T1_CHK_CLASSIC    = 1213,
    IDC_T1_CHK_REBOOT     = 1214,
    IDC_T1_BTN_START      = 1215,

    // Tab 2: System Backup
    IDC_T2_SRC_COMBO      = 1301,
    IDC_T2_DEST_EDIT      = 1302,
    IDC_T2_BTN_BROWSE     = 1303,
    IDC_T2_NAME_EDIT      = 1304,
    IDC_T2_COMP_COMBO     = 1305,
    IDC_T2_BTN_BACKUP     = 1306,

    // Tab 3: Drivers Backup / Restore
    IDC_T3_WIN_COMBO      = 1401,
    IDC_T3_DIR_EDIT       = 1402,
    IDC_T3_BTN_BROWSE     = 1403,
    IDC_T3_BTN_EXPORT     = 1404,
    IDC_T3_BTN_IMPORT     = 1405,

    // Tab 4: Partitions & BCD
    IDC_T4_LIST           = 1501,
    IDC_T4_BTN_REFRESH    = 1502,
    IDC_T4_LETTER_COMBO   = 1503,
    IDC_T4_BTN_ASSIGN     = 1504,
    IDC_T4_BTN_FMT_NTFS   = 1505,
    IDC_T4_BTN_FMT_FAT32  = 1506,
    IDC_T4_BTN_CREATE_ESP = 1507,
    IDC_T4_BTN_TO_GPT     = 1508,
    IDC_T4_BTN_TO_MBR     = 1509,
    IDC_T4_BTN_BOOT_UEFI  = 1510,
    IDC_T4_BTN_BOOT_BIOS  = 1511,
    IDC_T4_BTN_BCD_ENUM   = 1512,
    IDC_T4_BTN_DEL_PEBCD  = 1513,
    IDC_T4_BTN_CMD        = 1514,
    IDC_T4_BTN_DISKPART   = 1515,
    IDC_T4_BTN_REBOOT     = 1516,
    IDC_T4_BTN_SHUTDOWN   = 1517
};

constexpr UINT_PTR TIMER_COUNTDOWN_ID = 1;

struct AsyncTaskResult {
    int exitCode = 0;
    bool cancelled = false;
    bool autoReboot = false;
    std::wstring summary;
    std::wstring errorDetail;
};

struct UiPalette {
    COLORREF bg = RGB(245, 247, 250);
    COLORREF headerBg = RGB(18, 52, 102);
    COLORREF headerText = RGB(255, 255, 255);
    COLORREF cardBg = RGB(255, 255, 255);
    COLORREF textPrimary = RGB(25, 32, 42);
    COLORREF textMuted = RGB(96, 108, 122);
    HBRUSH hBgBrush = nullptr;
    HBRUSH hHeaderBrush = nullptr;
    HBRUSH hCardBrush = nullptr;
    HFONT hTitleFont = nullptr;
    HFONT hSubFont = nullptr;
    HFONT hBodyFont = nullptr;
    HFONT hBoldFont = nullptr;
    HFONT hMonoFont = nullptr;

    void Init(int dpi) {
        auto scale = [dpi](int px) { return MulDiv(px, dpi, 96); };
        hBgBrush = CreateSolidBrush(bg);
        hHeaderBrush = CreateSolidBrush(headerBg);
        hCardBrush = CreateSolidBrush(cardBg);

        auto makeFont = [&](int pt, int weight, const wchar_t* face) -> HFONT {
            return CreateFontW(
                -scale(pt), 0, 0, 0, weight, FALSE, FALSE, FALSE,
                DEFAULT_CHARSET, OUT_DEFAULT_PRECIS, CLIP_DEFAULT_PRECIS,
                CLEARTYPE_QUALITY, DEFAULT_PITCH | FF_DONTCARE, face);
        };

        hTitleFont = makeFont(19, FW_BOLD, L"Microsoft YaHei UI");
        hSubFont   = makeFont(12, FW_NORMAL, L"Microsoft YaHei UI");
        hBodyFont  = makeFont(13, FW_NORMAL, L"Microsoft YaHei UI");
        hBoldFont  = makeFont(13, FW_SEMIBOLD, L"Microsoft YaHei UI");
        hMonoFont  = makeFont(12, FW_NORMAL, L"Consolas");
    }

    void Destroy() {
        auto del = [](HGDIOBJ& obj) {
            if (obj) { DeleteObject(obj); obj = nullptr; }
        };
        del(reinterpret_cast<HGDIOBJ&>(hBgBrush));
        del(reinterpret_cast<HGDIOBJ&>(hHeaderBrush));
        del(reinterpret_cast<HGDIOBJ&>(hCardBrush));
        del(reinterpret_cast<HGDIOBJ&>(hTitleFont));
        del(reinterpret_cast<HGDIOBJ&>(hSubFont));
        del(reinterpret_cast<HGDIOBJ&>(hBodyFont));
        del(reinterpret_cast<HGDIOBJ&>(hBoldFont));
        del(reinterpret_cast<HGDIOBJ&>(hMonoFont));
    }
};

// Dynamic DLL wrappers so minimal ADK winpe.wim never fails with STATUS_DLL_NOT_FOUND
inline bool DynamicPickOpenFile(HWND owner, const wchar_t* title, const wchar_t* filter, std::wstring& outPath) {
    HMODULE hComdlg = LoadLibraryW(L"comdlg32.dll");
    if (!hComdlg) return false;

    struct OPENFILENAMEW_DYN {
        DWORD        lStructSize;
        HWND         hwndOwner;
        HINSTANCE    hInstance;
        LPCWSTR      lpstrFilter;
        LPWSTR       lpstrCustomFilter;
        DWORD        nMaxCustFilter;
        DWORD        nFilterIndex;
        LPWSTR       lpstrFile;
        DWORD        nMaxFile;
        LPWSTR       lpstrFileTitle;
        DWORD        nMaxFileTitle;
        LPCWSTR      lpstrInitialDir;
        LPCWSTR      lpstrTitle;
        DWORD        Flags;
        WORD         nFileOffset;
        WORD         nFileExtension;
        LPCWSTR      lpstrDefExt;
        LPARAM       lCustData;
        LPVOID       lpfnHook;
        LPCWSTR      lpTemplateName;
        void*        pvReserved;
        DWORD        dwReserved;
        DWORD        FlagsEx;
    };

    using FnGetOpenFileNameW = BOOL(WINAPI*)(OPENFILENAMEW_DYN*);
    auto pGetOpen = reinterpret_cast<FnGetOpenFileNameW>(GetProcAddress(hComdlg, "GetOpenFileNameW"));
    bool ok = false;
    if (pGetOpen) {
        wchar_t buf[1024]{};
        OPENFILENAMEW_DYN ofn{};
        ofn.lStructSize = sizeof(ofn);
        ofn.hwndOwner = owner;
        ofn.lpstrFilter = filter;
        ofn.lpstrFile = buf;
        ofn.nMaxFile = ARRAYSIZE(buf);
        ofn.lpstrTitle = title;
        ofn.Flags = 0x00080000 | 0x00001000 | 0x00000800; // EXPLORER | FILEMUSTEXIST | PATHMUSTEXIST
        if (pGetOpen(&ofn)) {
            outPath = buf;
            ok = true;
        }
    }
    FreeLibrary(hComdlg);
    return ok;
}

inline bool DynamicPickSaveFile(HWND owner, const wchar_t* title, const wchar_t* filter, const wchar_t* defExt, std::wstring& outPath) {
    HMODULE hComdlg = LoadLibraryW(L"comdlg32.dll");
    if (!hComdlg) return false;

    struct OPENFILENAMEW_DYN {
        DWORD        lStructSize;
        HWND         hwndOwner;
        HINSTANCE    hInstance;
        LPCWSTR      lpstrFilter;
        LPWSTR       lpstrCustomFilter;
        DWORD        nMaxCustFilter;
        DWORD        nFilterIndex;
        LPWSTR       lpstrFile;
        DWORD        nMaxFile;
        LPWSTR       lpstrFileTitle;
        DWORD        nMaxFileTitle;
        LPCWSTR      lpstrInitialDir;
        LPCWSTR      lpstrTitle;
        DWORD        Flags;
        WORD         nFileOffset;
        WORD         nFileExtension;
        LPCWSTR      lpstrDefExt;
        LPARAM       lCustData;
        LPVOID       lpfnHook;
        LPCWSTR      lpTemplateName;
        void*        pvReserved;
        DWORD        dwReserved;
        DWORD        FlagsEx;
    };

    using FnGetSaveFileNameW = BOOL(WINAPI*)(OPENFILENAMEW_DYN*);
    auto pGetSave = reinterpret_cast<FnGetSaveFileNameW>(GetProcAddress(hComdlg, "GetSaveFileNameW"));
    bool ok = false;
    if (pGetSave) {
        wchar_t buf[1024] = L"jsyos_system_backup.wim";
        OPENFILENAMEW_DYN ofn{};
        ofn.lStructSize = sizeof(ofn);
        ofn.hwndOwner = owner;
        ofn.lpstrFilter = filter;
        ofn.lpstrFile = buf;
        ofn.nMaxFile = ARRAYSIZE(buf);
        ofn.lpstrTitle = title;
        ofn.lpstrDefExt = defExt;
        ofn.Flags = 0x00080000 | 0x00000002; // EXPLORER | OVERWRITEPROMPT
        if (pGetSave(&ofn)) {
            outPath = buf;
            ok = true;
        }
    }
    FreeLibrary(hComdlg);
    return ok;
}

inline bool DynamicPickFolder(HWND owner, const wchar_t* title, std::wstring& outPath) {
    HMODULE hShell = LoadLibraryW(L"shell32.dll");
    if (!hShell) return false;

    struct BROWSEINFOW_DYN {
        HWND         hwndOwner;
        PCIDLIST_ABSOLUTE pidlRoot;
        LPWSTR       pszDisplayName;
        LPCWSTR      lpszTitle;
        UINT         ulFlags;
        BFFCALLBACK  lpfn;
        LPARAM       lParam;
        int          iImage;
    };
    using FnSHBrowse = PIDLIST_ABSOLUTE(WINAPI*)(BROWSEINFOW_DYN*);
    using FnSHGetPath = BOOL(WINAPI*)(PCIDLIST_ABSOLUTE, LPWSTR);
    auto pBrowse = reinterpret_cast<FnSHBrowse>(GetProcAddress(hShell, "SHBrowseForFolderW"));
    auto pGetPath = reinterpret_cast<FnSHGetPath>(GetProcAddress(hShell, "SHGetPathFromIDListW"));

    bool ok = false;
    if (pBrowse && pGetPath) {
        wchar_t disp[MAX_PATH]{};
        BROWSEINFOW_DYN bi{};
        bi.hwndOwner = owner;
        bi.pszDisplayName = disp;
        bi.lpszTitle = title;
        bi.ulFlags = 0x00000001 | 0x00000040; // BIF_RETURNONLYFSDIRS | BIF_NEWDIALOGSTYLE
        PIDLIST_ABSOLUTE pidl = pBrowse(&bi);
        if (pidl) {
            wchar_t pathBuf[MAX_PATH]{};
            if (pGetPath(pidl, pathBuf)) {
                outPath = pathBuf;
                ok = true;
            }
            CoTaskMemFree(const_cast<LPITEMIDLIST>(pidl));
        }
    }
    FreeLibrary(hShell);
    return ok;
}

inline void TryApplyWindowVisualPolish(HWND hwnd) {
    HMODULE hDwm = LoadLibraryW(L"dwmapi.dll");
    if (hDwm) {
        using FnDwmSetAttr = HRESULT(WINAPI*)(HWND, DWORD, LPCVOID, DWORD);
        auto pSet = reinterpret_cast<FnDwmSetAttr>(GetProcAddress(hDwm, "DwmSetWindowAttribute"));
        if (pSet) {
            COLORREF hdr = RGB(18, 52, 102);
            pSet(hwnd, 35 /*DWMWA_CAPTION_COLOR*/, &hdr, sizeof(hdr));
            COLORREF txt = RGB(255, 255, 255);
            pSet(hwnd, 36 /*DWMWA_TEXT_COLOR*/, &txt, sizeof(txt));
        }
        FreeLibrary(hDwm);
    }
}

class PeInstallerApp {
public:
    PeInstallerApp(const AgentOptions& opts) : opts_(opts) {}

    ~PeInstallerApp() {
        JoinWorker();
        palette_.Destroy();
    }

    int Run() {
        // DPI Awareness (optional dynamic lookup for older/minimal PE)
        HMODULE hUser = GetModuleHandleW(L"user32.dll");
        if (hUser) {
            using FnSetDpiCtx = BOOL(WINAPI*)(HANDLE);
            auto pDpi = reinterpret_cast<FnSetDpiCtx>(GetProcAddress(hUser, "SetProcessDpiAwarenessContext"));
            if (pDpi) {
                pDpi(reinterpret_cast<HANDLE>(-4) /*DPI_AWARENESS_CONTEXT_PER_MONITOR_AWARE_V2*/);
            } else {
                using FnSetAware = BOOL(WINAPI*)();
                auto pOld = reinterpret_cast<FnSetAware>(GetProcAddress(hUser, "SetProcessDPIAware"));
                if (pOld) pOld();
            }
        }

        CoInitializeEx(nullptr, COINIT_APARTMENTTHREADED);

        INITCOMMONCONTROLSEX icc{ sizeof(icc), ICC_TAB_CLASSES | ICC_PROGRESS_CLASS | ICC_LISTVIEW_CLASSES | ICC_STANDARD_CLASSES };
        InitCommonControlsEx(&icc);

        // Determine if an automated task manifest exists
        std::wstring discoveredTask = opts_.taskPath.empty() ? DiscoverDefaultTaskPath() : opts_.taskPath;
        if (!discoveredTask.empty() && FileExistsW(discoveredTask)) {
            std::wstring err;
            if (LoadPeTaskManifest(discoveredTask, autoManifest_, err)) {
                hasAutoTask_ = true;
                autoTaskPath_ = discoveredTask;
                autoCountdownRem_ = opts_.countdownOverride >= 0 ? opts_.countdownOverride : autoManifest_.countdownSeconds;
                if (autoCountdownRem_ < 0) autoCountdownRem_ = 0;
            } else {
                startupWarning_ = L"发现任务清单但校验失败: " + err;
            }
        }

        const wchar_t* clsName = L"JsyOsPeAgentMainWnd";
        WNDCLASSEXW wc{};
        wc.cbSize = sizeof(wc);
        wc.style = CS_HREDRAW | CS_VREDRAW;
        wc.lpfnWndProc = StaticWndProc;
        wc.hInstance = GetModuleHandleW(nullptr);
        wc.hCursor = LoadCursorW(nullptr, IDC_ARROW);
        wc.hIcon = LoadIconW(nullptr, IDI_APPLICATION);
        wc.hbrBackground = reinterpret_cast<HBRUSH>(COLOR_WINDOW + 1);
        wc.lpszClassName = clsName;
        RegisterClassExW(&wc);

        HDC screenDc = GetDC(nullptr);
        dpi_ = screenDc ? GetDeviceCaps(screenDc, LOGPIXELSX) : 96;
        if (screenDc) ReleaseDC(nullptr, screenDc);
        if (dpi_ < 96) dpi_ = 96;
        palette_.Init(dpi_);

        int winW = S(960);
        int winH = S(680);
        int scrW = GetSystemMetrics(SM_CXSCREEN);
        int scrH = GetSystemMetrics(SM_CYSCREEN);
        int posX = (scrW > winW) ? (scrW - winW) / 2 : 0;
        int posY = (scrH > winH) ? (scrH - winH) / 2 : 0;

        std::wstring title = IsRunningInWinPe()
            ? L"JSYOS Studio — WinPE 智能装机与系统维护中心"
            : L"JSYOS Studio — PE Agent 维护界面 (桌面预览)";

        hwnd_ = CreateWindowExW(
            WS_EX_APPWINDOW,
            clsName,
            title.c_str(),
            WS_OVERLAPPEDWINDOW | WS_CLIPCHILDREN,
            posX, posY, winW, winH,
            nullptr, nullptr, GetModuleHandleW(nullptr), this);

        if (!hwnd_) {
            CoUninitialize();
            return 1;
        }

        TryApplyWindowVisualPolish(hwnd_);
        ShowWindow(hwnd_, SW_SHOW);
        UpdateWindow(hwnd_);

        MSG msg{};
        while (GetMessageW(&msg, nullptr, 0, 0) > 0) {
            if (!IsDialogMessageW(hwnd_, &msg)) {
                TranslateMessage(&msg);
                DispatchMessageW(&msg);
            }
        }

        JoinWorker();
        CoUninitialize();
        return 0;
    }

private:
    AgentOptions opts_;
    HWND hwnd_ = nullptr;
    UiPalette palette_;
    int dpi_ = 96;

    bool hasAutoTask_ = false;
    bool inAutoMode_ = false;
    std::wstring autoTaskPath_;
    std::wstring startupWarning_;
    PeTaskManifest autoManifest_;
    int autoCountdownRem_ = 0;

    std::atomic<bool> workerRunning_{ false };
    std::atomic<bool> cancelRequested_{ false };
    std::thread workerThread_;

    // Shared chrome controls
    HWND hHeaderTitle_ = nullptr;
    HWND hHeaderSub_ = nullptr;
    HWND hTab_ = nullptr;
    HWND hStatus_ = nullptr;
    HWND hProgress_ = nullptr;
    HWND hLog_ = nullptr;

    // Auto mode controls
    std::vector<HWND> autoControls_;
    HWND hAutoSummary_ = nullptr;
    HWND hAutoCountdown_ = nullptr;
    HWND hAutoBtnCancel_ = nullptr;
    HWND hAutoBtnRunNow_ = nullptr;
    HWND hAutoBtnManual_ = nullptr;
    HWND hAutoBtnCmd_ = nullptr;

    // Interactive tab control groups
    std::vector<HWND> tabPages_[4];

    // Tab 1 controls
    HWND hT1ImgCombo_ = nullptr;
    HWND hT1IndexCombo_ = nullptr;
    HWND hT1TargetCombo_ = nullptr;
    HWND hT1ChkFormat_ = nullptr;
    HWND hT1ChkDrivers_ = nullptr;
    HWND hT1DrvEdit_ = nullptr;
    HWND hT1ChkOobe_ = nullptr;
    HWND hT1ChkBypass11_ = nullptr;
    HWND hT1ChkClassic_ = nullptr;
    HWND hT1ChkReboot_ = nullptr;
    HWND hT1BtnStart_ = nullptr;

    // Tab 2 controls
    HWND hT2SrcCombo_ = nullptr;
    HWND hT2DestEdit_ = nullptr;
    HWND hT2NameEdit_ = nullptr;
    HWND hT2CompCombo_ = nullptr;
    HWND hT2BtnBackup_ = nullptr;

    // Tab 3 controls
    HWND hT3WinCombo_ = nullptr;
    HWND hT3DirEdit_ = nullptr;
    HWND hT3BtnExport_ = nullptr;
    HWND hT3BtnImport_ = nullptr;

    // Tab 4 controls
    HWND hT4List_ = nullptr;
    HWND hT4LetterCombo_ = nullptr;

    // Live data models
    std::vector<DiskPartitionGuidEntry> allPartitions_;
    std::vector<DiskPartitionGuidEntry> targetVolumes_;
    std::vector<DiskPartitionGuidEntry> windowsVolumes_;
    std::vector<std::wstring> detectedImages_;
    std::vector<WimImageEntry> currentImageIndexes_;
    std::vector<std::wstring> detectedDriverDirs_;

    int S(int px) const { return MulDiv(px, dpi_, 96); }

    void JoinWorker() {
        cancelRequested_.store(true);
        if (workerThread_.joinable()) {
            workerThread_.join();
        }
    }

    static LRESULT CALLBACK StaticWndProc(HWND hwnd, UINT msg, WPARAM wParam, LPARAM lParam) {
        PeInstallerApp* self = nullptr;
        if (msg == WM_NCCREATE) {
            auto* cs = reinterpret_cast<CREATESTRUCTW*>(lParam);
            self = reinterpret_cast<PeInstallerApp*>(cs->lpCreateParams);
            SetWindowLongPtrW(hwnd, GWLP_USERDATA, reinterpret_cast<LONG_PTR>(self));
            self->hwnd_ = hwnd;
        } else {
            self = reinterpret_cast<PeInstallerApp*>(GetWindowLongPtrW(hwnd, GWLP_USERDATA));
        }
        return self ? self->HandleMessage(hwnd, msg, wParam, lParam)
                    : DefWindowProcW(hwnd, msg, wParam, lParam);
    }

    HWND MakeCtrl(
        const wchar_t* cls,
        const wchar_t* text,
        DWORD style,
        DWORD exStyle,
        int x, int y, int w, int h,
        int id,
        HFONT font = nullptr) {
        HWND c = CreateWindowExW(
            exStyle, cls, text, WS_CHILD | style,
            S(x), S(y), S(w), S(h),
            hwnd_, reinterpret_cast<HMENU>(static_cast<INT_PTR>(id)),
            GetModuleHandleW(nullptr), nullptr);
        if (c) {
            SendMessageW(c, WM_SETFONT, reinterpret_cast<WPARAM>(font ? font : palette_.hBodyFont), TRUE);
        }
        return c;
    }

    void AppendLog(const std::wstring& line) {
        if (!hLog_) return;
        int len = GetWindowTextLengthW(hLog_);
        if (len > 200000) {
            SetWindowTextW(hLog_, L"");
            len = 0;
        }
        SendMessageW(hLog_, EM_SETSEL, len, len);
        std::wstring formatted = line + L"\r\n";
        SendMessageW(hLog_, EM_REPLACESEL, FALSE, reinterpret_cast<LPARAM>(formatted.c_str()));
        SendMessageW(hLog_, EM_SCROLLCARET, 0, 0);
    }

    void PostLog(const std::wstring& line) {
        if (!hwnd_) return;
        auto* p = new std::wstring(line);
        if (!PostMessageW(hwnd_, WM_PE_LOG_LINE, 0, reinterpret_cast<LPARAM>(p))) {
            delete p;
        }
    }

    void PostProgress(int pct, const std::wstring& stage) {
        if (!hwnd_) return;
        auto* p = new std::wstring(stage);
        if (!PostMessageW(hwnd_, WM_PE_PROGRESS, static_cast<WPARAM>(pct), reinterpret_cast<LPARAM>(p))) {
            delete p;
        }
    }

    void PostTaskDone(AsyncTaskResult* res) {
        if (!hwnd_ || !PostMessageW(hwnd_, WM_PE_TASK_DONE, 0, reinterpret_cast<LPARAM>(res))) {
            delete res;
        }
    }

    std::wstring GetControlText(HWND h) const {
        if (!h) return L"";
        int len = GetWindowTextLengthW(h);
        if (len <= 0) return L"";
        std::wstring buf(static_cast<size_t>(len) + 1, L'\0');
        GetWindowTextW(h, buf.data(), len + 1);
        buf.resize(static_cast<size_t>(len));
        return Trim(buf);
    }

    void BuildUi() {
        // Header labels (painted on top banner)
        hHeaderTitle_ = MakeCtrl(L"STATIC", L"JSYOS Studio · WinPE 智能装机与系统维护", WS_VISIBLE | SS_LEFT, 0, 20, 12, 620, 26, IDC_HEADER_TITLE, palette_.hTitleFont);
        hHeaderSub_   = MakeCtrl(L"STATIC",
            IsRunningInWinPe()
                ? L"当前环境: Windows PE 维护模式 · 原生零依赖 C++20 控制台/GUI 双引擎"
                : L"当前环境: Windows 桌面预览模式 · 修改系统盘请进入 WinPE 执行",
            WS_VISIBLE | SS_LEFT, 0, 20, 40, 740, 20, IDC_HEADER_SUB, palette_.hSubFont);

        // Main 4-Tab control
        hTab_ = MakeCtrl(WC_TABCONTROLW, L"", WS_VISIBLE | WS_CLIPSIBLINGS | TCS_TABS, 0, 16, 74, 912, 360, IDC_MAIN_TAB, palette_.hBoldFont);
        auto addTab = [&](int idx, const wchar_t* title) {
            TCITEMW tie{};
            tie.mask = TCIF_TEXT;
            tie.pszText = const_cast<LPWSTR>(title);
            TabCtrl_InsertItem(hTab_, idx, &tie);
        };
        addTab(0, L"  1. 一键安装 / 还原系统  ");
        addTab(1, L"  2. 一键备份系统  ");
        addTab(2, L"  3. 驱动备份与恢复  ");
        addTab(3, L"  4. 分区与 BCD 引导管理  ");

        BuildAutoOverlayControls();
        BuildTab1Controls();
        BuildTab2Controls();
        BuildTab3Controls();
        BuildTab4Controls();

        // Ensure TabControl sits behind tab page child controls in Z-order so clicks on Tab 1-4 controls are never obscured
        SetWindowPos(hTab_, HWND_BOTTOM, 0, 0, 0, 0, SWP_NOMOVE | SWP_NOSIZE | SWP_NOACTIVATE);

        // Bottom shared status + progress + scrolling log
        hStatus_ = MakeCtrl(L"STATIC", L"就绪。", WS_VISIBLE | SS_LEFT, 0, 18, 444, 908, 22, IDC_STATUS_LABEL, palette_.hBoldFont);
        hProgress_ = MakeCtrl(PROGRESS_CLASSW, L"", WS_VISIBLE | PBS_SMOOTH, 0, 18, 470, 908, 18, IDC_PROGRESS_BAR);
        SendMessageW(hProgress_, PBM_SETRANGE, 0, MAKELPARAM(0, 100));

        hLog_ = MakeCtrl(
            L"EDIT",
            L"",
            WS_VISIBLE | WS_VSCROLL | ES_MULTILINE | ES_AUTOVSCROLL | ES_READONLY,
            WS_EX_CLIENTEDGE,
            18, 496, 908, 134,
            IDC_LOG_EDIT,
            palette_.hMonoFont);

        RefreshDiskAndImageData();

        if (hasAutoTask_) {
            EnterAutoHandoffMode();
        } else {
            EnterInteractiveMode(0);
        }

        if (!startupWarning_.empty()) {
            AppendLog(L"[WARN] " + startupWarning_);
        }
    }

    void BuildAutoOverlayControls() {
        auto addA = [&](HWND h) { autoControls_.push_back(h); return h; };

        addA(MakeCtrl(L"STATIC", L"自动无人值守任务已就绪", SS_LEFT, 0, 32, 92, 500, 24, 0, palette_.hTitleFont));
        hAutoSummary_ = addA(MakeCtrl(
            L"EDIT", L"",
            WS_VSCROLL | ES_MULTILINE | ES_READONLY,
            WS_EX_CLIENTEDGE,
            32, 126, 880, 168,
            IDC_AUTO_SUMMARY, palette_.hBodyFont));

        hAutoCountdown_ = addA(MakeCtrl(L"STATIC", L"准备倒计时...", SS_LEFT, 0, 32, 310, 880, 26, IDC_AUTO_COUNTDOWN, palette_.hBoldFont));
        hAutoBtnCancel_ = addA(MakeCtrl(L"BUTTON", L"取消倒计时并进入手动界面", WS_TABSTOP | BS_PUSHBUTTON, 0, 32, 352, 230, 38, IDC_AUTO_BTN_CANCEL, palette_.hBoldFont));
        hAutoBtnRunNow_ = addA(MakeCtrl(L"BUTTON", L"立即执行当前任务", WS_TABSTOP | BS_DEFPUSHBUTTON, 0, 278, 352, 180, 38, IDC_AUTO_BTN_RUN_NOW, palette_.hBoldFont));
        hAutoBtnManual_ = addA(MakeCtrl(L"BUTTON", L"进入 4 合 1 手动工具箱", WS_TABSTOP | BS_PUSHBUTTON, 0, 474, 352, 210, 38, IDC_AUTO_BTN_MANUAL));
        hAutoBtnCmd_    = addA(MakeCtrl(L"BUTTON", L"打开 CMD 命令行", WS_TABSTOP | BS_PUSHBUTTON, 0, 700, 352, 150, 38, IDC_AUTO_BTN_CMD));
    }

    void BuildTab1Controls() {
        auto add1 = [&](HWND h) { tabPages_[0].push_back(h); return h; };

        add1(MakeCtrl(L"STATIC", L"系统镜像 (.wim / .esd / .iso / .gho):", SS_LEFT, 0, 32, 114, 260, 20, 0, palette_.hBoldFont));
        hT1ImgCombo_ = add1(MakeCtrl(L"COMBOBOX", L"", WS_TABSTOP | CBS_DROPDOWN | CBS_AUTOHSCROLL | WS_VSCROLL, 0, 32, 138, 680, 220, IDC_T1_IMG_COMBO));
        add1(MakeCtrl(L"BUTTON", L"浏览...", WS_TABSTOP, 0, 722, 136, 90, 28, IDC_T1_BTN_BROWSE));
        add1(MakeCtrl(L"BUTTON", L"重新扫描", WS_TABSTOP, 0, 820, 136, 90, 28, IDC_T1_BTN_SCAN));

        add1(MakeCtrl(L"STATIC", L"镜像版本 / 卷索引:", SS_LEFT, 0, 32, 174, 200, 20, 0, palette_.hBoldFont));
        hT1IndexCombo_ = add1(MakeCtrl(L"COMBOBOX", L"", WS_TABSTOP | CBS_DROPDOWNLIST | WS_VSCROLL, 0, 32, 198, 420, 220, IDC_T1_INDEX_COMBO));

        add1(MakeCtrl(L"STATIC", L"目标安装分区 (自动修复引导):", SS_LEFT, 0, 470, 174, 260, 20, 0, palette_.hBoldFont));
        hT1TargetCombo_ = add1(MakeCtrl(L"COMBOBOX", L"", WS_TABSTOP | CBS_DROPDOWNLIST | WS_VSCROLL, 0, 470, 198, 350, 220, IDC_T1_TARGET_COMBO));
        add1(MakeCtrl(L"BUTTON", L"刷新分区", WS_TABSTOP, 0, 828, 196, 82, 28, IDC_T1_BTN_REFRESH));

        hT1ChkFormat_ = add1(MakeCtrl(L"BUTTON", L"部署前快速格式化目标分区 (NTFS)", WS_TABSTOP | BS_AUTOCHECKBOX, 0, 32, 240, 310, 24, IDC_T1_CHK_FORMAT));
        hT1ChkDrivers_ = add1(MakeCtrl(L"BUTTON", L"离线注入备份驱动:", WS_TABSTOP | BS_AUTOCHECKBOX, 0, 360, 240, 180, 24, IDC_T1_CHK_DRIVERS));
        hT1DrvEdit_ = add1(MakeCtrl(L"EDIT", L"", WS_TABSTOP | ES_AUTOHSCROLL, WS_EX_CLIENTEDGE, 542, 239, 280, 25, IDC_T1_DRV_EDIT));
        add1(MakeCtrl(L"BUTTON", L"选择...", WS_TABSTOP, 0, 830, 238, 80, 27, IDC_T1_BTN_DRV_BROWSE));

        hT1ChkOobe_ = add1(MakeCtrl(L"BUTTON", L"跳过 OOBE 联网/微软账号，直达桌面 (Admin)", WS_TABSTOP | BS_AUTOCHECKBOX, 0, 32, 276, 360, 24, IDC_T1_CHK_OOBE));
        hT1ChkBypass11_ = add1(MakeCtrl(L"BUTTON", L"绕过 Win11 TPM 2.0 / 内存 / 安全启动限制", WS_TABSTOP | BS_AUTOCHECKBOX, 0, 410, 276, 360, 24, IDC_T1_CHK_BYPASS11));

        hT1ChkClassic_ = add1(MakeCtrl(L"BUTTON", L"启用 Win11 经典右键菜单", WS_TABSTOP | BS_AUTOCHECKBOX, 0, 32, 308, 250, 24, IDC_T1_CHK_CLASSIC));
        hT1ChkReboot_  = add1(MakeCtrl(L"BUTTON", L"安装完成后自动重启电脑", WS_TABSTOP | BS_AUTOCHECKBOX, 0, 410, 308, 250, 24, IDC_T1_CHK_REBOOT));

        SendMessageW(hT1ChkOobe_, BM_SETCHECK, BST_CHECKED, 0);
        SendMessageW(hT1ChkBypass11_, BM_SETCHECK, BST_CHECKED, 0);
        SendMessageW(hT1ChkDrivers_, BM_SETCHECK, BST_CHECKED, 0);

        hT1BtnStart_ = add1(MakeCtrl(L"BUTTON", L"开始一键安装 / 还原系统", WS_TABSTOP | BS_DEFPUSHBUTTON, 0, 32, 356, 260, 40, IDC_T1_BTN_START, palette_.hBoldFont));
    }

    void BuildTab2Controls() {
        auto add2 = [&](HWND h) { tabPages_[1].push_back(h); return h; };

        add2(MakeCtrl(L"STATIC", L"选择要备份的系统分区 (源分区):", SS_LEFT, 0, 32, 120, 300, 20, 0, palette_.hBoldFont));
        hT2SrcCombo_ = add2(MakeCtrl(L"COMBOBOX", L"", WS_TABSTOP | CBS_DROPDOWNLIST | WS_VSCROLL, 0, 32, 146, 878, 220, IDC_T2_SRC_COMBO));

        add2(MakeCtrl(L"STATIC", L"备份镜像保存路径 (.wim，不可与源分区相同):", SS_LEFT, 0, 32, 190, 420, 20, 0, palette_.hBoldFont));
        hT2DestEdit_ = add2(MakeCtrl(L"EDIT", L"", WS_TABSTOP | ES_AUTOHSCROLL, WS_EX_CLIENTEDGE, 32, 216, 770, 26, IDC_T2_DEST_EDIT));
        add2(MakeCtrl(L"BUTTON", L"浏览...", WS_TABSTOP, 0, 812, 215, 98, 28, IDC_T2_BTN_BROWSE));

        add2(MakeCtrl(L"STATIC", L"镜像名称:", SS_LEFT, 0, 32, 262, 100, 20, 0, palette_.hBoldFont));
        hT2NameEdit_ = add2(MakeCtrl(L"EDIT", L"JSYOS_System_Backup", WS_TABSTOP | ES_AUTOHSCROLL, WS_EX_CLIENTEDGE, 32, 286, 420, 26, IDC_T2_NAME_EDIT));

        add2(MakeCtrl(L"STATIC", L"压缩算法:", SS_LEFT, 0, 480, 262, 120, 20, 0, palette_.hBoldFont));
        hT2CompCombo_ = add2(MakeCtrl(L"COMBOBOX", L"", WS_TABSTOP | CBS_DROPDOWNLIST, 0, 480, 286, 220, 150, IDC_T2_COMP_COMBO));
        SendMessageW(hT2CompCombo_, CB_ADDSTRING, 0, reinterpret_cast<LPARAM>(L"fast (快速压缩，推荐)"));
        SendMessageW(hT2CompCombo_, CB_ADDSTRING, 0, reinterpret_cast<LPARAM>(L"max (高压缩，体积最小)"));
        SendMessageW(hT2CompCombo_, CB_ADDSTRING, 0, reinterpret_cast<LPARAM>(L"none (不压缩，速度最快)"));
        SendMessageW(hT2CompCombo_, CB_SETCURSEL, 0, 0);

        hT2BtnBackup_ = add2(MakeCtrl(L"BUTTON", L"开始一键备份系统到 WIM", WS_TABSTOP | BS_DEFPUSHBUTTON, 0, 32, 344, 260, 40, IDC_T2_BTN_BACKUP, palette_.hBoldFont));
    }

    void BuildTab3Controls() {
        auto add3 = [&](HWND h) { tabPages_[2].push_back(h); return h; };

        add3(MakeCtrl(L"STATIC", L"目标离线 Windows 分区:", SS_LEFT, 0, 32, 126, 300, 20, 0, palette_.hBoldFont));
        hT3WinCombo_ = add3(MakeCtrl(L"COMBOBOX", L"", WS_TABSTOP | CBS_DROPDOWNLIST | WS_VSCROLL, 0, 32, 152, 878, 220, IDC_T3_WIN_COMBO));

        add3(MakeCtrl(L"STATIC", L"驱动备份 / 还原文件夹路径:", SS_LEFT, 0, 32, 198, 300, 20, 0, palette_.hBoldFont));
        hT3DirEdit_ = add3(MakeCtrl(L"EDIT", L"", WS_TABSTOP | ES_AUTOHSCROLL, WS_EX_CLIENTEDGE, 32, 224, 770, 26, IDC_T3_DIR_EDIT));
        add3(MakeCtrl(L"BUTTON", L"选择目录...", WS_TABSTOP, 0, 812, 223, 98, 28, IDC_T3_BTN_BROWSE));

        add3(MakeCtrl(L"STATIC", L"提示：在 PE 下可从旧系统导出全部第三方驱动 (Export-Driver)，或将驱动批量注入离线系统 (Add-Driver /Recurse)。", SS_LEFT, 0, 32, 272, 878, 24, 0, palette_.hSubFont));

        hT3BtnExport_ = add3(MakeCtrl(L"BUTTON", L"从选中 Windows 备份驱动", WS_TABSTOP, 0, 32, 320, 240, 40, IDC_T3_BTN_EXPORT, palette_.hBoldFont));
        hT3BtnImport_ = add3(MakeCtrl(L"BUTTON", L"恢复 / 注入驱动到选中 Windows", WS_TABSTOP | BS_DEFPUSHBUTTON, 0, 290, 320, 270, 40, IDC_T3_BTN_IMPORT, palette_.hBoldFont));
    }

    void BuildTab4Controls() {
        auto add4 = [&](HWND h) { tabPages_[3].push_back(h); return h; };

        hT4List_ = add4(MakeCtrl(
            WC_LISTVIEWW, L"",
            WS_TABSTOP | LVS_REPORT | LVS_SINGLESEL | LVS_SHOWSELALWAYS,
            WS_EX_CLIENTEDGE,
            28, 114, 888, 180,
            IDC_T4_LIST, palette_.hBodyFont));
        ListView_SetExtendedListViewStyle(hT4List_, LVS_EX_FULLROWSELECT | LVS_EX_GRIDLINES);

        auto addCol = [&](int idx, const wchar_t* title, int w) {
            LVCOLUMNW col{};
            col.mask = LVCF_TEXT | LVCF_WIDTH;
            col.pszText = const_cast<LPWSTR>(title);
            col.cx = S(w);
            ListView_InsertColumn(hT4List_, idx, &col);
        };
        addCol(0, L"磁盘/分区", 95);
        addCol(1, L"盘符", 60);
        addCol(2, L"类型", 65);
        addCol(3, L"文件系统", 75);
        addCol(4, L"容量", 90);
        addCol(5, L"卷标 / 用途", 170);
        addCol(6, L"Partition GUID", 300);

        add4(MakeCtrl(L"BUTTON", L"刷新分区列表", WS_TABSTOP, 0, 28, 304, 112, 30, IDC_T4_BTN_REFRESH));
        hT4LetterCombo_ = add4(MakeCtrl(L"COMBOBOX", L"", WS_TABSTOP | CBS_DROPDOWNLIST | WS_VSCROLL, 0, 148, 305, 62, 200, IDC_T4_LETTER_COMBO));
        for (wchar_t c = L'C'; c <= L'Z'; ++c) {
            if (c == L'X') continue;
            wchar_t drv[3] = { c, L':', L'\0' };
            SendMessageW(hT4LetterCombo_, CB_ADDSTRING, 0, reinterpret_cast<LPARAM>(drv));
        }
        SendMessageW(hT4LetterCombo_, CB_SETCURSEL, 0, 0);

        add4(MakeCtrl(L"BUTTON", L"分配盘符", WS_TABSTOP, 0, 216, 304, 88, 30, IDC_T4_BTN_ASSIGN));
        add4(MakeCtrl(L"BUTTON", L"快格 NTFS", WS_TABSTOP, 0, 312, 304, 92, 30, IDC_T4_BTN_FMT_NTFS));
        add4(MakeCtrl(L"BUTTON", L"快格 FAT32", WS_TABSTOP, 0, 412, 304, 96, 30, IDC_T4_BTN_FMT_FAT32));
        add4(MakeCtrl(L"BUTTON", L"修复/建 ESP", WS_TABSTOP, 0, 516, 304, 102, 30, IDC_T4_BTN_CREATE_ESP));
        add4(MakeCtrl(L"BUTTON", L"整盘转 GPT", WS_TABSTOP, 0, 626, 304, 94, 30, IDC_T4_BTN_TO_GPT));
        add4(MakeCtrl(L"BUTTON", L"整盘转 MBR", WS_TABSTOP, 0, 728, 304, 94, 30, IDC_T4_BTN_TO_MBR));

        add4(MakeCtrl(L"BUTTON", L"一键修复 UEFI 引导", WS_TABSTOP, 0, 28, 344, 148, 34, IDC_T4_BTN_BOOT_UEFI, palette_.hBoldFont));
        add4(MakeCtrl(L"BUTTON", L"修复 BIOS 引导", WS_TABSTOP, 0, 184, 344, 124, 34, IDC_T4_BTN_BOOT_BIOS));
        add4(MakeCtrl(L"BUTTON", L"查看 BCD", WS_TABSTOP, 0, 316, 344, 96, 34, IDC_T4_BTN_BCD_ENUM));
        add4(MakeCtrl(L"BUTTON", L"清理 PE 启动项", WS_TABSTOP, 0, 420, 344, 120, 34, IDC_T4_BTN_DEL_PEBCD));
        add4(MakeCtrl(L"BUTTON", L"CMD", WS_TABSTOP, 0, 548, 344, 68, 34, IDC_T4_BTN_CMD));
        add4(MakeCtrl(L"BUTTON", L"DiskPart", WS_TABSTOP, 0, 624, 344, 86, 34, IDC_T4_BTN_DISKPART));
        add4(MakeCtrl(L"BUTTON", L"重启", WS_TABSTOP, 0, 718, 344, 94, 34, IDC_T4_BTN_REBOOT));
        add4(MakeCtrl(L"BUTTON", L"关机", WS_TABSTOP, 0, 820, 344, 96, 34, IDC_T4_BTN_SHUTDOWN));
    }

    void EnterAutoHandoffMode() {
        inAutoMode_ = true;
        ShowWindow(hTab_, SW_HIDE);
        for (int t = 0; t < 4; ++t) {
            for (HWND h : tabPages_[t]) ShowWindow(h, SW_HIDE);
        }
        for (HWND h : autoControls_) ShowWindow(h, SW_SHOW);

        std::wostringstream ss;
        ss << L"任务清单: " << autoTaskPath_ << L"\r\n"
           << L"任务 ID : " << autoManifest_.taskId << L"\r\n"
           << L"执行模式: " << autoManifest_.mode << L"\r\n"
           << L"目标分区: Disk " << autoManifest_.targetDiskNumber << L" Part " << autoManifest_.targetPartitionNumber
           << L"  GUID=" << autoManifest_.targetPartitionGuid << L"  (Fallback=" << autoManifest_.targetFallbackDrive << L")\r\n";
        if (autoManifest_.mode == L"backup") {
            ss << L"备份目标: " << autoManifest_.backupDestinationPartitionGuid << L" -> " << autoManifest_.backupDestinationRelativePath << L"\r\n"
               << L"压缩方式: " << autoManifest_.backupCompression << L"\r\n";
        } else {
            ss << L"系统镜像: " << autoManifest_.sourceImageRelativePath << L" (Index=" << autoManifest_.imageIndex << L")\r\n"
               << L"自动选项: "
               << (autoManifest_.formatTargetBeforeApply ? L"[快速格式化] " : L"")
               << (autoManifest_.skipOobeStraightToDesktop ? L"[跳过OOBE直达桌面] " : L"")
               << (autoManifest_.bypassWin11Requirements ? L"[绕过Win11检测] " : L"")
               << (autoManifest_.classicContextMenu ? L"[经典右键] " : L"")
               << (autoManifest_.autoRebootAfterComplete ? L"[完成后重启]" : L"[完成后停留]") << L"\r\n";
        }
        SetWindowTextW(hAutoSummary_, ss.str().c_str());
        AppendLog(L"[AUTO] 已加载任务清单: " + autoTaskPath_);

        if (autoCountdownRem_ > 0) {
            UpdateCountdownLabel();
            SetTimer(hwnd_, TIMER_COUNTDOWN_ID, 1000, nullptr);
        } else {
            SetWindowTextW(hAutoCountdown_, L"倒计时为 0，正在立即启动任务...");
            StartAutoTaskExecution();
        }
    }

    void EnterInteractiveMode(int tabIndex) {
        inAutoMode_ = false;
        KillTimer(hwnd_, TIMER_COUNTDOWN_ID);
        for (HWND h : autoControls_) ShowWindow(h, SW_HIDE);
        ShowWindow(hTab_, SW_SHOW);
        TabCtrl_SetCurSel(hTab_, tabIndex);
        ShowActiveTab(tabIndex);
    }

    void ShowActiveTab(int activeIdx) {
        for (int t = 0; t < 4; ++t) {
            int cmd = (t == activeIdx) ? SW_SHOW : SW_HIDE;
            for (HWND h : tabPages_[t]) {
                ShowWindow(h, cmd);
            }
        }
    }

    void UpdateCountdownLabel() {
        std::wstring text = L"将在 " + std::to_wstring(autoCountdownRem_) +
            L" 秒后自动开始无人值守执行，点击下方按钮可随时取消并进入手动工具箱...";
        SetWindowTextW(hAutoCountdown_, text.c_str());
    }

    void RefreshDiskAndImageData() {
        allPartitions_ = EnumerateAllDiskPartitionGuids(true);
        targetVolumes_.clear();
        windowsVolumes_.clear();

        SendMessageW(hT1TargetCombo_, CB_RESETCONTENT, 0, 0);
        SendMessageW(hT2SrcCombo_, CB_RESETCONTENT, 0, 0);
        SendMessageW(hT3WinCombo_, CB_RESETCONTENT, 0, 0);
        ListView_DeleteAllItems(hT4List_);

        int lvIdx = 0;
        for (const auto& p : allPartitions_) {
            LVITEMW lvi{};
            lvi.mask = LVIF_TEXT;
            lvi.iItem = lvIdx;
            std::wstring dp = L"磁盘" + std::to_wstring(p.diskNumber) + L" 分区" + std::to_wstring(p.partitionNumber);
            lvi.pszText = const_cast<LPWSTR>(dp.c_str());
            ListView_InsertItem(hT4List_, &lvi);

            std::wstring drv = p.driveLetter.empty() ? L"-" : p.driveLetter;
            std::wstring fs = p.fileSystem.empty() ? L"-" : p.fileSystem;
            std::wstring sz = FormatBytesHuman(p.sizeBytes);
            std::wstring desc = p.volumeLabel;
            if (p.hasWindowsInstall) desc += L" [Windows]";
            if (NormalizeGuidKey(p.gptTypeGuid) == L"c12a7328f81f11d2ba4b00a0c93ec93b") desc += L" [ESP]";
            if (p.isWinPeRamDisk) desc += L" [WinPE]";
            std::wstring pguid = p.partitionGuid.empty() ? L"(MBR)" : p.partitionGuid;

            ListView_SetItemText(hT4List_, lvIdx, 1, const_cast<LPWSTR>(drv.c_str()));
            ListView_SetItemText(hT4List_, lvIdx, 2, const_cast<LPWSTR>(p.partitionStyle.c_str()));
            ListView_SetItemText(hT4List_, lvIdx, 3, const_cast<LPWSTR>(fs.c_str()));
            ListView_SetItemText(hT4List_, lvIdx, 4, const_cast<LPWSTR>(sz.c_str()));
            ListView_SetItemText(hT4List_, lvIdx, 5, const_cast<LPWSTR>(desc.c_str()));
            ListView_SetItemText(hT4List_, lvIdx, 6, const_cast<LPWSTR>(pguid.c_str()));
            ++lvIdx;

            if (p.isWinPeRamDisk) continue;
            bool isEsp = NormalizeGuidKey(p.gptTypeGuid) == L"c12a7328f81f11d2ba4b00a0c93ec93b";
            bool isMsr = NormalizeGuidKey(p.gptTypeGuid) == L"e3c9e3160b5c4db8817df92df00215ae";
            if (!isEsp && !isMsr && p.sizeBytes >= 2LL * 1024 * 1024 * 1024) {
                targetVolumes_.push_back(p);
                std::wstring line = DescribePartitionForUi(p);
                SendMessageW(hT1TargetCombo_, CB_ADDSTRING, 0, reinterpret_cast<LPARAM>(line.c_str()));
                SendMessageW(hT2SrcCombo_, CB_ADDSTRING, 0, reinterpret_cast<LPARAM>(line.c_str()));
            }
            if (p.hasWindowsInstall) {
                windowsVolumes_.push_back(p);
                std::wstring line = DescribePartitionForUi(p);
                SendMessageW(hT3WinCombo_, CB_ADDSTRING, 0, reinterpret_cast<LPARAM>(line.c_str()));
            }
        }

        if (!targetVolumes_.empty()) {
            int defSel = 0;
            for (size_t i = 0; i < targetVolumes_.size(); ++i) {
                if (targetVolumes_[i].hasWindowsInstall) {
                    defSel = static_cast<int>(i);
                    break;
                }
            }
            SendMessageW(hT1TargetCombo_, CB_SETCURSEL, defSel, 0);
            SendMessageW(hT2SrcCombo_, CB_SETCURSEL, defSel, 0);
        }
        if (!windowsVolumes_.empty()) {
            SendMessageW(hT3WinCombo_, CB_SETCURSEL, 0, 0);
        }

        // Scan images & driverbackup across volumes
        ScanImagesAndDrivers();
    }

    void ScanImagesAndDrivers() {
        detectedImages_.clear();
        detectedDriverDirs_.clear();

        DWORD drives = GetLogicalDrives();
        for (int i = 2; i < 26; ++i) {
            if ((drives & (1u << i)) == 0) continue;
            wchar_t root[4] = { static_cast<wchar_t>(L'A' + i), L':', L'\\', L'\0' };
            if (ToLower(root).starts_with(L"x:")) continue;
            UINT dt = GetDriveTypeW(root);
            if (dt != DRIVE_FIXED && dt != DRIVE_REMOVABLE && dt != DRIVE_CDROM) continue;

            std::wstring base(root);
            const wchar_t* imgDirs[] = {
                L"",
                L"JSYOS\\workspace\\downloads\\",
                L"JSYOS_New\\workspace\\downloads\\",
                L"workspace\\downloads\\",
                L"sources\\",
                L"ISO\\",
                L"Images\\",
                L"Backup\\"
            };
            for (const auto* d : imgDirs) {
                std::wstring searchDir = base + d;
                if (!DirExistsW(searchDir)) continue;
                std::error_code ec;
                for (const auto& entry : std::filesystem::directory_iterator(searchDir, ec)) {
                    if (!entry.is_regular_file()) continue;
                    std::wstring ext = ToLower(entry.path().extension().wstring());
                    if (ext == L".wim" || ext == L".esd" || ext == L".iso" || ext == L".gho") {
                        std::wstring nameLow = ToLower(entry.path().filename().wstring());
                        if (nameLow == L"boot.wim" || nameLow == L"winre.wim" || nameLow == L"jsyos_pe_patched.wim") {
                            continue;
                        }
                        detectedImages_.push_back(entry.path().wstring());
                    }
                }
            }

            const wchar_t* drvCandidates[] = {
                L"JSYOS\\workspace\\driverbackup",
                L"JSYOS_New\\workspace\\driverbackup",
                L"workspace\\driverbackup",
                L"driverbackup"
            };
            for (const auto* dc : drvCandidates) {
                std::wstring cand = base + dc;
                if (DirExistsW(cand)) {
                    detectedDriverDirs_.push_back(cand);
                }
            }

            // Suggest default backup path on first non-Windows fixed drive
            if (GetControlText(hT2DestEdit_).empty() && dt == DRIVE_FIXED && !FileExistsW(base + L"Windows\\System32\\ntoskrnl.exe")) {
                SetWindowTextW(hT2DestEdit_, (base + L"JSYOS_Backup\\windows_backup.wim").c_str());
            }
        }

        SendMessageW(hT1ImgCombo_, CB_RESETCONTENT, 0, 0);
        for (const auto& img : detectedImages_) {
            SendMessageW(hT1ImgCombo_, CB_ADDSTRING, 0, reinterpret_cast<LPARAM>(img.c_str()));
        }
        if (!detectedImages_.empty()) {
            SendMessageW(hT1ImgCombo_, CB_SETCURSEL, 0, 0);
            RefreshImageIndexes(detectedImages_[0]);
        }

        if (!detectedDriverDirs_.empty()) {
            if (GetControlText(hT1DrvEdit_).empty()) {
                SetWindowTextW(hT1DrvEdit_, detectedDriverDirs_[0].c_str());
            }
            if (GetControlText(hT3DirEdit_).empty()) {
                SetWindowTextW(hT3DirEdit_, detectedDriverDirs_[0].c_str());
            }
        }
        if (GetControlText(hT2DestEdit_).empty()) {
            SetWindowTextW(hT2DestEdit_, L"D:\\JSYOS_Backup\\windows_backup.wim");
        }
        if (GetControlText(hT3DirEdit_).empty()) {
            SetWindowTextW(hT3DirEdit_, L"D:\\JSYOS_DriverBackup");
        }
    }

    void RefreshImageIndexes(const std::wstring& imagePath) {
        SendMessageW(hT1IndexCombo_, CB_RESETCONTENT, 0, 0);
        currentImageIndexes_.clear();

        if (imagePath.empty() || !FileExistsW(imagePath)) {
            WimImageEntry e;
            e.index = 1;
            e.name = L"[1] 默认映像";
            currentImageIndexes_.push_back(e);
            SendMessageW(hT1IndexCombo_, CB_ADDSTRING, 0, reinterpret_cast<LPARAM>(e.name.c_str()));
            SendMessageW(hT1IndexCombo_, CB_SETCURSEL, 0, 0);
            return;
        }

        std::wstring ext = GetExtensionLower(imagePath);
        if (ext == L".iso") {
            WimImageEntry e;
            e.index = 1;
            e.name = L"[1] ISO 自动定位 \\sources\\install.wim|esd (Index 1)";
            currentImageIndexes_.push_back(e);
            SendMessageW(hT1IndexCombo_, CB_ADDSTRING, 0, reinterpret_cast<LPARAM>(e.name.c_str()));
            SendMessageW(hT1IndexCombo_, CB_SETCURSEL, 0, 0);
            return;
        }
        if (ext == L".gho") {
            WimImageEntry e;
            e.index = 1;
            e.name = L"[1] Ghost 镜像分区 1";
            currentImageIndexes_.push_back(e);
            SendMessageW(hT1IndexCombo_, CB_ADDSTRING, 0, reinterpret_cast<LPARAM>(e.name.c_str()));
            SendMessageW(hT1IndexCombo_, CB_SETCURSEL, 0, 0);
            return;
        }

        currentImageIndexes_ = InspectWimOrEsdImages(imagePath);
        for (const auto& img : currentImageIndexes_) {
            std::wstring line = img.FormatDisplayLine();
            SendMessageW(hT1IndexCombo_, CB_ADDSTRING, 0, reinterpret_cast<LPARAM>(line.c_str()));
        }
        SendMessageW(hT1IndexCombo_, CB_SETCURSEL, 0, 0);
    }

    void SetBusyState(bool busy) {
        workerRunning_.store(busy);
        EnableWindow(hTab_, !busy);
        if (hAutoBtnRunNow_) EnableWindow(hAutoBtnRunNow_, !busy);
        if (hT1BtnStart_) EnableWindow(hT1BtnStart_, !busy);
        if (hT2BtnBackup_) EnableWindow(hT2BtnBackup_, !busy);
        if (hT3BtnExport_) EnableWindow(hT3BtnExport_, !busy);
        if (hT3BtnImport_) EnableWindow(hT3BtnImport_, !busy);
    }

    void LaunchBackgroundTask(std::function<AsyncTaskResult*()> work) {
        if (workerRunning_.load()) {
            MessageBoxW(hwnd_, L"当前已有任务正在执行，请等待完成。", L"提示", MB_ICONINFORMATION);
            return;
        }
        if (workerThread_.joinable()) {
            workerThread_.join();
        }
        cancelRequested_.store(false);
        SetBusyState(true);
        SendMessageW(hProgress_, PBM_SETPOS, 0, 0);

        workerThread_ = std::thread([this, w = std::move(work)]() {
            AsyncTaskResult* res = w();
            PostTaskDone(res);
        });
    }

    void StartAutoTaskExecution() {
        KillTimer(hwnd_, TIMER_COUNTDOWN_ID);
        if (hAutoBtnCancel_) EnableWindow(hAutoBtnCancel_, FALSE);
        SetWindowTextW(hAutoCountdown_, L"正在执行无人值守任务，请勿断电或强行重启...");

        PeTaskManifest manifest = autoManifest_;
        std::wstring taskPath = autoTaskPath_;
        LaunchBackgroundTask([this, manifest, taskPath]() -> AsyncTaskResult* {
            auto* res = new AsyncTaskResult();
            res->autoReboot = manifest.autoRebootAfterComplete;

            auto parts = EnumerateAllDiskPartitionGuids(false);
            TempMountGuard targetGuard, sourceGuard, espGuard, assetsGuard;
            ResolvedPathsPlan plan;
            std::wstring err;
            if (!ValidateAndResolvePlan(manifest, parts, targetGuard, sourceGuard, espGuard, assetsGuard, plan, opts_.dryRun, err)) {
                res->exitCode = 1;
                res->errorDetail = err;
                return res;
            }

            ExecutionCallbacks cb;
            cb.hideChildWindows = true;
            cb.cancelRequested = &cancelRequested_;
            cb.onLog = [this](const std::wstring& l) { PostLog(l); };
            cb.onProgress = [this](int p, const std::wstring& s) { PostProgress(p, s); };

            if (opts_.dryRun) {
                PostLog(L"[DRY-RUN] GUI 校验成功: Target=" + plan.targetRoot);
                res->exitCode = 0;
                res->summary = L"Dry-Run 校验通过！";
                return res;
            }

            res->exitCode = ExecutePlanWithCallbacks(manifest, plan, cb, res->errorDetail);
            if (res->exitCode == 0) {
                MarkExternalTaskManifestDone(taskPath, cb);
                res->summary = manifest.mode == L"backup"
                    ? (L"系统备份完成: " + plan.backupDestPath)
                    : L"系统安装/还原及引导修复已全部完成！";
            }
            return res;
        });
    }

    void HandleStartInstallTab1() {
        std::wstring imgPath = GetControlText(hT1ImgCombo_);
        if (imgPath.empty() || !FileExistsW(imgPath)) {
            MessageBoxW(hwnd_, L"请先选择有效的系统镜像 (.wim / .esd / .iso / .gho)。", L"提示", MB_ICONWARNING);
            return;
        }
        int tgtIdx = static_cast<int>(SendMessageW(hT1TargetCombo_, CB_GETCURSEL, 0, 0));
        if (tgtIdx < 0 || tgtIdx >= static_cast<int>(targetVolumes_.size())) {
            MessageBoxW(hwnd_, L"请选择有效的目标系统分区。", L"提示", MB_ICONWARNING);
            return;
        }
        const DiskPartitionGuidEntry targetPart = targetVolumes_[tgtIdx];
        if (!IsRunningInWinPe()) {
            wchar_t sysDriveBuf[16]{};
            GetEnvironmentVariableW(L"SystemDrive", sysDriveBuf, ARRAYSIZE(sysDriveBuf));
            if (!targetPart.driveLetter.empty() && ToLower(targetPart.driveLetter) == ToLower(StripTrailingSlash(sysDriveBuf))) {
                MessageBoxW(hwnd_, L"安全拦截：当前在正常桌面环境运行，禁止直接覆盖当前系统盘！请通过「一键进入PE」后再安装。", L"安全拦截", MB_ICONERROR);
                return;
            }
        }

        int imgIdxPos = static_cast<int>(SendMessageW(hT1IndexCombo_, CB_GETCURSEL, 0, 0));
        int imageIndex = (imgIdxPos >= 0 && imgIdxPos < static_cast<int>(currentImageIndexes_.size()))
            ? currentImageIndexes_[imgIdxPos].index : 1;

        bool doFormat = SendMessageW(hT1ChkFormat_, BM_GETCHECK, 0, 0) == BST_CHECKED;
        bool doDrivers = SendMessageW(hT1ChkDrivers_, BM_GETCHECK, 0, 0) == BST_CHECKED;
        std::wstring drvDir = doDrivers ? GetControlText(hT1DrvEdit_) : L"";
        bool doOobe = SendMessageW(hT1ChkOobe_, BM_GETCHECK, 0, 0) == BST_CHECKED;
        bool doBypass11 = SendMessageW(hT1ChkBypass11_, BM_GETCHECK, 0, 0) == BST_CHECKED;
        bool doClassic = SendMessageW(hT1ChkClassic_, BM_GETCHECK, 0, 0) == BST_CHECKED;
        bool doReboot = SendMessageW(hT1ChkReboot_, BM_GETCHECK, 0, 0) == BST_CHECKED;

        std::wstring confirmMsg = L"确认将以下镜像写入目标分区？\n\n镜像: " + imgPath +
            L"\n索引: " + std::to_wstring(imageIndex) +
            L"\n目标: " + DescribePartitionForUi(targetPart) +
            (doFormat ? L"\n\n警告：已勾选快速格式化目标分区，该分区数据将被清空！" : L"");
        if (MessageBoxW(hwnd_, confirmMsg.c_str(), L"确认安装系统", MB_YESNO | MB_ICONQUESTION) != IDYES) {
            return;
        }

        LaunchBackgroundTask([this, imgPath, imageIndex, targetPart, doFormat, drvDir, doOobe, doBypass11, doClassic, doReboot]() -> AsyncTaskResult* {
            auto* res = new AsyncTaskResult();
            res->autoReboot = doReboot;

            PeTaskManifest m;
            m.schemaVersion = 1;
            m.taskId = L"gui-manual-setup";
            m.mode = L"setup";
            m.targetDiskGuid = targetPart.diskGuid;
            m.targetPartitionGuid = targetPart.partitionGuid;
            m.targetDiskNumber = targetPart.diskNumber;
            m.targetPartitionNumber = targetPart.partitionNumber;
            m.targetPartitionOffsetBytes = targetPart.offsetBytes;
            m.targetFallbackDrive = targetPart.driveLetter;
            m.formatTargetBeforeApply = doFormat;
            m.formatFileSystem = L"NTFS";
            m.sourceImageFallbackPath = imgPath;
            m.imageIndex = imageIndex;
            m.skipOobeStraightToDesktop = doOobe;
            m.bypassWin11Requirements = doBypass11;
            m.classicContextMenu = doClassic;
            m.autoRebootAfterComplete = doReboot;

            auto parts = EnumerateAllDiskPartitionGuids(false);
            TempMountGuard tGuard, sGuard, eGuard;
            ResolvedPathsPlan plan;
            std::wstring err;
            if (!ValidateAndResolvePlan(m, parts, tGuard, sGuard, eGuard, plan, false, err)) {
                res->exitCode = 1;
                res->errorDetail = err;
                return res;
            }
            if (!drvDir.empty() && DirExistsW(drvDir)) {
                plan.driversPath = drvDir;
            }

            ExecutionCallbacks cb;
            cb.hideChildWindows = true;
            cb.cancelRequested = &cancelRequested_;
            cb.onLog = [this](const std::wstring& l) { PostLog(l); };
            cb.onProgress = [this](int p, const std::wstring& s) { PostProgress(p, s); };

            res->exitCode = ExecutePlanWithCallbacks(m, plan, cb, res->errorDetail);
            if (res->exitCode == 0) {
                res->summary = L"系统安装与引导修复已全部完成！";
            }
            return res;
        });
    }

    void HandleStartBackupTab2() {
        int srcIdx = static_cast<int>(SendMessageW(hT2SrcCombo_, CB_GETCURSEL, 0, 0));
        if (srcIdx < 0 || srcIdx >= static_cast<int>(targetVolumes_.size())) {
            MessageBoxW(hwnd_, L"请选择有效的源系统分区。", L"提示", MB_ICONWARNING);
            return;
        }
        const DiskPartitionGuidEntry srcPart = targetVolumes_[srcIdx];
        std::wstring destWim = GetControlText(hT2DestEdit_);
        if (destWim.empty() || destWim.size() < 4 || destWim[1] != L':' || HasUnsafeCliChars(destWim)) {
            MessageBoxW(hwnd_, L"请填写合法的完整备份 .wim 文件路径 (不含引号或控制字符，例如 D:\\Backup\\win.wim)。", L"提示", MB_ICONWARNING);
            return;
        }
        if (!srcPart.driveLetter.empty() && ToLower(srcPart.driveLetter.substr(0, 2)) == ToLower(destWim.substr(0, 2))) {
            MessageBoxW(hwnd_, L"安全拦截：备份目标路径不能与源系统分区位于同一盘符！", L"错误", MB_ICONERROR);
            return;
        }
        std::wstring imgName = GetControlText(hT2NameEdit_);
        if (imgName.empty()) imgName = L"JSYOS_System_Backup";
        if (HasUnsafeCliChars(imgName)) {
            MessageBoxW(hwnd_, L"镜像名称包含非法字符（引号或控制字符）。", L"提示", MB_ICONWARNING);
            return;
        }
        int compSel = static_cast<int>(SendMessageW(hT2CompCombo_, CB_GETCURSEL, 0, 0));
        std::wstring comp = (compSel == 1) ? L"max" : ((compSel == 2) ? L"none" : L"fast");

        LaunchBackgroundTask([this, srcPart, destWim, imgName, comp]() -> AsyncTaskResult* {
            auto* res = new AsyncTaskResult();
            ExecutionCallbacks cb;
            cb.hideChildWindows = true;
            cb.cancelRequested = &cancelRequested_;
            cb.onLog = [this](const std::wstring& l) { PostLog(l); };
            cb.onProgress = [this](int p, const std::wstring& s) { PostProgress(p, s); };

            TempMountGuard srcGuard;
            std::wstring srcRoot, err;
            if (!EnsureVolumeMountedRoot(srcPart, srcGuard, srcRoot, err)) {
                res->exitCode = 1;
                res->errorDetail = err;
                return res;
            }

            std::filesystem::path destParent = std::filesystem::path(destWim).parent_path();
            if (!destParent.empty()) {
                std::error_code ec;
                std::filesystem::create_directories(destParent, ec);
            }

            PostProgress(10, L"正在捕获系统映像 (DISM Capture-Image)...");
            std::wstring args = L"/English /Capture-Image /ImageFile:\"" + destWim +
                                L"\" /CaptureDir:\"" + EnsureTrailingSlash(srcRoot) +
                                L"\" /Name:\"" + imgName + L"\" /Compress:" + comp;
            res->exitCode = RunExternalCommandEx(L"dism.exe", args, cb);
            if (res->exitCode == 0) {
                PostProgress(100, L"系统备份完成！");
                res->summary = L"已成功备份到: " + destWim;
            } else {
                res->errorDetail = L"DISM Capture-Image 失败，退出码: " + std::to_wstring(res->exitCode);
            }
            return res;
        });
    }

    void HandleDriverOpTab3(bool isExport) {
        int winIdx = static_cast<int>(SendMessageW(hT3WinCombo_, CB_GETCURSEL, 0, 0));
        if (winIdx < 0 || winIdx >= static_cast<int>(windowsVolumes_.size())) {
            MessageBoxW(hwnd_, L"未选择有效的离线 Windows 系统分区。", L"提示", MB_ICONWARNING);
            return;
        }
        const DiskPartitionGuidEntry winPart = windowsVolumes_[winIdx];
        std::wstring drvDir = GetControlText(hT3DirEdit_);
        if (drvDir.empty()) {
            MessageBoxW(hwnd_, L"请填写驱动目录路径。", L"提示", MB_ICONWARNING);
            return;
        }

        LaunchBackgroundTask([this, isExport, winPart, drvDir]() -> AsyncTaskResult* {
            auto* res = new AsyncTaskResult();
            ExecutionCallbacks cb;
            cb.hideChildWindows = true;
            cb.cancelRequested = &cancelRequested_;
            cb.onLog = [this](const std::wstring& l) { PostLog(l); };
            cb.onProgress = [this](int p, const std::wstring& s) { PostProgress(p, s); };

            TempMountGuard winGuard;
            std::wstring winRoot, err;
            if (!EnsureVolumeMountedRoot(winPart, winGuard, winRoot, err)) {
                res->exitCode = 1;
                res->errorDetail = err;
                return res;
            }
            std::wstring cleanWin = StripTrailingSlash(winRoot);
            if (isExport) {
                std::error_code ec;
                std::filesystem::create_directories(drvDir, ec);
                PostProgress(15, L"正在导出离线系统驱动...");
                std::wstring args = L"/English /Image:\"" + cleanWin + L"\" /Export-Driver /Destination:\"" + drvDir + L"\"";
                res->exitCode = RunExternalCommandEx(L"dism.exe", args, cb);
                if (res->exitCode == 0) {
                    PostProgress(100, L"驱动备份完成！");
                    res->summary = L"已导出驱动至: " + drvDir;
                } else {
                    res->errorDetail = L"导出驱动失败，退出码: " + std::to_wstring(res->exitCode);
                }
            } else {
                if (!DirExistsW(drvDir)) {
                    res->exitCode = 1;
                    res->errorDetail = L"驱动目录不存在: " + drvDir;
                    return res;
                }
                PostProgress(15, L"正在向离线系统注入驱动...");
                std::wstring args = L"/English /Image:\"" + cleanWin + L"\" /Add-Driver /Driver:\"" + drvDir + L"\" /Recurse";
                res->exitCode = RunExternalCommandEx(L"dism.exe", args, cb);
                if (res->exitCode == 0) {
                    PostProgress(100, L"驱动注入完成！");
                    res->summary = L"已将驱动注入至: " + cleanWin;
                } else {
                    res->errorDetail = L"注入驱动失败，退出码: " + std::to_wstring(res->exitCode);
                }
            }
            return res;
        });
    }

    bool GetSelectedListPartition(DiskPartitionGuidEntry& outPart) {
        int sel = ListView_GetNextItem(hT4List_, -1, LVNI_SELECTED);
        if (sel < 0 || sel >= static_cast<int>(allPartitions_.size())) {
            MessageBoxW(hwnd_, L"请先在上方列表中选中一个分区。", L"提示", MB_ICONINFORMATION);
            return false;
        }
        outPart = allPartitions_[sel];
        return true;
    }

    void RunDiskpartScriptTask(const std::wstring& title, const std::wstring& scriptText) {
        LaunchBackgroundTask([this, title, scriptText]() -> AsyncTaskResult* {
            auto* res = new AsyncTaskResult();
            wchar_t tmpDir[MAX_PATH]{};
            GetTempPathW(ARRAYSIZE(tmpDir), tmpDir);
            std::wstring scriptPath = EnsureTrailingSlash(tmpDir) + L"jsyos_dp_" + std::to_wstring(GetTickCount64()) + L".txt";
            std::wstring err;
            if (!WriteUtf8TextFile(scriptPath, WideToUtf8(scriptText), err)) {
                res->exitCode = 1;
                res->errorDetail = err;
                return res;
            }

            ExecutionCallbacks cb;
            cb.hideChildWindows = true;
            cb.onLog = [this](const std::wstring& l) { PostLog(l); };
            PostProgress(30, title);
            res->exitCode = RunExternalCommandEx(L"diskpart.exe", L"/s \"" + scriptPath + L"\"", cb);
            DeleteFileW(scriptPath.c_str());

            if (res->exitCode == 0) {
                PostProgress(100, title + L" 完成");
                res->summary = title + L" 执行成功！";
            } else {
                res->errorDetail = title + L" 失败，退出码: " + std::to_wstring(res->exitCode);
            }
            return res;
        });
    }

    void HandleTab4Command(int id) {
        if (id == IDC_T4_BTN_REFRESH) {
            RefreshDiskAndImageData();
            AppendLog(L"[INFO] 已刷新磁盘/分区表。");
            return;
        }
        if (id == IDC_T4_BTN_CMD) {
            ShellExecuteW(hwnd_, L"open", L"cmd.exe", nullptr, nullptr, SW_SHOW);
            return;
        }
        if (id == IDC_T4_BTN_DISKPART) {
            ShellExecuteW(hwnd_, L"open", L"diskpart.exe", nullptr, nullptr, SW_SHOW);
            return;
        }
        if (id == IDC_T4_BTN_REBOOT) {
            if (MessageBoxW(hwnd_, L"确认立即重启计算机？", L"重启确认", MB_YESNO | MB_ICONQUESTION) == IDYES) {
                TriggerRebootOrShutdown(false);
            }
            return;
        }
        if (id == IDC_T4_BTN_SHUTDOWN) {
            if (MessageBoxW(hwnd_, L"确认立即关闭计算机？", L"关机确认", MB_YESNO | MB_ICONQUESTION) == IDYES) {
                TriggerRebootOrShutdown(true);
            }
            return;
        }
        if (id == IDC_T4_BTN_BCD_ENUM) {
            LaunchBackgroundTask([this]() -> AsyncTaskResult* {
                auto* res = new AsyncTaskResult();
                ExecutionCallbacks cb;
                cb.hideChildWindows = true;
                cb.onLog = [this](const std::wstring& l) { PostLog(l); };
                res->exitCode = RunExternalCommandEx(L"bcdedit.exe", L"/enum all", cb);
                res->summary = L"已列出 BCD 启动配置。";
                return res;
            });
            return;
        }
        if (id == IDC_T4_BTN_DEL_PEBCD) {
            if (!hasAutoTask_ || autoManifest_.peBcdLoaderGuid.empty()) {
                MessageBoxW(hwnd_, L"未在任务清单中检测到临时 JSYOS PE BCD GUID。", L"提示", MB_ICONINFORMATION);
                return;
            }
            if (MessageBoxW(hwnd_, (L"确认删除临时 PE 引导项？\n" + autoManifest_.peBcdLoaderGuid).c_str(), L"确认", MB_YESNO | MB_ICONQUESTION) != IDYES) {
                return;
            }
            std::wstring loader = autoManifest_.peBcdLoaderGuid;
            std::wstring sdi = autoManifest_.peBcdSdiGuid;
            LaunchBackgroundTask([this, loader, sdi]() -> AsyncTaskResult* {
                auto* res = new AsyncTaskResult();
                ExecutionCallbacks cb;
                cb.hideChildWindows = true;
                cb.onLog = [this](const std::wstring& l) { PostLog(l); };
                RunExternalCommandEx(L"bcdedit.exe", L"/displayorder " + loader + L" /remove", cb);
                RunExternalCommandEx(L"bcdedit.exe", L"/bootsequence " + loader + L" /remove", cb);
                res->exitCode = RunExternalCommandEx(L"bcdedit.exe", L"/delete " + loader + L" /f", cb);
                if (!sdi.empty()) RunExternalCommandEx(L"bcdedit.exe", L"/delete " + sdi + L" /f", cb);
                res->summary = L"临时 WinPE BCD 引导项已清理。";
                return res;
            });
            return;
        }

        DiskPartitionGuidEntry p;
        if (!GetSelectedListPartition(p)) return;
        if (p.isWinPeRamDisk) {
            MessageBoxW(hwnd_, L"禁止对 WinPE RAMDisk (X:) 执行分区操作。", L"安全拦截", MB_ICONERROR);
            return;
        }

        if (id == IDC_T4_BTN_ASSIGN) {
            std::wstring letter = GetControlText(hT4LetterCombo_);
            if (letter.size() < 1 || !std::iswalpha(letter[0])) return;
            std::wstring script = L"select disk " + std::to_wstring(p.diskNumber) + L"\r\n"
                                  L"select partition " + std::to_wstring(p.partitionNumber) + L"\r\n"
                                  L"assign letter=" + std::wstring(1, letter[0]) + L"\r\nexit\r\n";
            RunDiskpartScriptTask(L"分配盘符 " + letter, script);
        } else if (id == IDC_T4_BTN_FMT_NTFS || id == IDC_T4_BTN_FMT_FAT32) {
            std::wstring fs = (id == IDC_T4_BTN_FMT_FAT32) ? L"fat32" : L"ntfs";
            std::wstring msg = L"危险操作：确认将以下分区快速格式化为 " + ToUpper(fs) + L"？\n该分区所有数据将不可恢复！\n\n" + DescribePartitionForUi(p);
            if (MessageBoxW(hwnd_, msg.c_str(), L"格式化确认", MB_YESNO | MB_ICONWARNING) != IDYES) return;
            std::wstring script = L"select disk " + std::to_wstring(p.diskNumber) + L"\r\n"
                                  L"select partition " + std::to_wstring(p.partitionNumber) + L"\r\n"
                                  L"format fs=" + fs + L" quick\r\nexit\r\n";
            RunDiskpartScriptTask(L"快速格式化 (" + ToUpper(fs) + L")", script);
        } else if (id == IDC_T4_BTN_CREATE_ESP) {
            std::wstring msg = L"将在磁盘 " + std::to_wstring(p.diskNumber) + L" 上尝试修复/创建 100MB EFI (ESP) + 16MB MSR 引导分区（需磁盘存在未分配空间）。是否继续？";
            if (MessageBoxW(hwnd_, msg.c_str(), L"ESP 修复确认", MB_YESNO | MB_ICONQUESTION) != IDYES) return;
            std::wstring script = L"select disk " + std::to_wstring(p.diskNumber) + L"\r\n"
                                  L"create partition efi size=100\r\n"
                                  L"format quick fs=fat32 label=\"System\"\r\n"
                                  L"create partition msr size=16\r\nexit\r\n";
            RunDiskpartScriptTask(L"创建 EFI/ESP 引导分区", script);
        } else if (id == IDC_T4_BTN_TO_GPT || id == IDC_T4_BTN_TO_MBR) {
            bool toGpt = (id == IDC_T4_BTN_TO_GPT);
            std::wstring targetStyle = toGpt ? L"GPT" : L"MBR";
            std::wstring msg = L"极高危操作：转换磁盘 " + std::to_wstring(p.diskNumber) + L" 分区表为 " + targetStyle +
                               L" 将先执行 CLEAN 清空整块硬盘上的全部分区与数据！\n\n是否确认清空整块磁盘 " + std::to_wstring(p.diskNumber) + L"？";
            if (MessageBoxW(hwnd_, msg.c_str(), L"整盘清空并转换确认", MB_YESNO | MB_ICONSTOP) != IDYES) return;
            std::wstring script = L"select disk " + std::to_wstring(p.diskNumber) + L"\r\n"
                                  L"clean\r\n"
                                  L"convert " + (toGpt ? L"gpt" : L"mbr") + L"\r\nexit\r\n";
            RunDiskpartScriptTask(L"清空磁盘并转换为 " + targetStyle, script);
        } else if (id == IDC_T4_BTN_BOOT_UEFI || id == IDC_T4_BTN_BOOT_BIOS) {
            bool isUefi = (id == IDC_T4_BTN_BOOT_UEFI);
            LaunchBackgroundTask([this, p, isUefi]() -> AsyncTaskResult* {
                auto* res = new AsyncTaskResult();
                ExecutionCallbacks cb;
                cb.hideChildWindows = true;
                cb.onLog = [this](const std::wstring& l) { PostLog(l); };

                TempMountGuard winGuard, espGuard;
                std::wstring winRoot, espRoot, err;
                if (!EnsureVolumeMountedRoot(p, winGuard, winRoot, err)) {
                    res->exitCode = 1;
                    res->errorDetail = err;
                    return res;
                }
                std::wstring winDir = StripTrailingSlash(winRoot) + L"\\Windows";
                if (!DirExistsW(winDir)) {
                    res->exitCode = 1;
                    res->errorDetail = L"所选分区中不存在 Windows 目录: " + winDir;
                    return res;
                }

                std::wstring args;
                if (isUefi) {
                    const DiskPartitionGuidEntry* esp = FindFirstEspOnDisk(allPartitions_, p.diskNumber);
                    if (!esp) {
                        res->exitCode = 1;
                        res->errorDetail = L"未找到可用的 EFI (ESP) 分区。";
                        return res;
                    }
                    if (!EnsureVolumeMountedRoot(*esp, espGuard, espRoot, err)) {
                        res->exitCode = 1;
                        res->errorDetail = err;
                        return res;
                    }
                    args = L"\"" + winDir + L"\" /s " + StripTrailingSlash(espRoot) + L" /f UEFI";
                } else {
                    args = L"\"" + winDir + L"\" /s " + StripTrailingSlash(winRoot) + L" /f BIOS";
                }

                PostProgress(40, L"正在执行 bcdboot 修复引导...");
                res->exitCode = RunExternalCommandEx(L"bcdboot.exe", args, cb);
                if (res->exitCode == 0) {
                    PostProgress(100, L"引导修复成功！");
                    res->summary = L"bcdboot 引导修复成功。";
                } else {
                    res->errorDetail = L"bcdboot 失败，退出码: " + std::to_wstring(res->exitCode);
                }
                return res;
            });
        }
    }

    LRESULT HandleMessage(HWND hwnd, UINT msg, WPARAM wParam, LPARAM lParam) {
        switch (msg) {
        case WM_CREATE:
            BuildUi();
            return 0;

        case WM_PAINT: {
            PAINTSTRUCT ps{};
            HDC hdc = BeginPaint(hwnd, &ps);
            RECT rc{};
            GetClientRect(hwnd, &rc);
            FillRect(hdc, &rc, palette_.hBgBrush);
            RECT hdrRc{ 0, 0, rc.right, S(68) };
            FillRect(hdc, &hdrRc, palette_.hHeaderBrush);
            EndPaint(hwnd, &ps);
            return 0;
        }

        case WM_CTLCOLORSTATIC: {
            HDC hdc = reinterpret_cast<HDC>(wParam);
            HWND ctrl = reinterpret_cast<HWND>(lParam);
            if (ctrl == hHeaderTitle_ || ctrl == hHeaderSub_) {
                SetBkMode(hdc, TRANSPARENT);
                SetTextColor(hdc, palette_.headerText);
                return reinterpret_cast<LRESULT>(palette_.hHeaderBrush);
            }
            SetBkMode(hdc, TRANSPARENT);
            SetTextColor(hdc, palette_.textPrimary);
            return reinterpret_cast<LRESULT>(palette_.hBgBrush);
        }

        case WM_TIMER:
            if (wParam == TIMER_COUNTDOWN_ID && inAutoMode_ && !workerRunning_.load()) {
                if (autoCountdownRem_ > 1) {
                    --autoCountdownRem_;
                    UpdateCountdownLabel();
                } else {
                    autoCountdownRem_ = 0;
                    UpdateCountdownLabel();
                    StartAutoTaskExecution();
                }
            }
            return 0;

        case WM_NOTIFY: {
            auto* nm = reinterpret_cast<NMHDR*>(lParam);
            if (nm && nm->idFrom == IDC_MAIN_TAB && nm->code == TCN_SELCHANGE) {
                int sel = TabCtrl_GetCurSel(hTab_);
                ShowActiveTab(sel);
            }
            return 0;
        }

        case WM_COMMAND: {
            int id = LOWORD(wParam);
            int code = HIWORD(wParam);

            if (id == IDC_T1_IMG_COMBO && (code == CBN_SELCHANGE || code == CBN_EDITCHANGE)) {
                if (code == CBN_SELCHANGE) {
                    int idx = static_cast<int>(SendMessageW(hT1ImgCombo_, CB_GETCURSEL, 0, 0));
                    if (idx >= 0 && idx < static_cast<int>(detectedImages_.size())) {
                        RefreshImageIndexes(detectedImages_[idx]);
                    }
                }
                return 0;
            }

            switch (id) {
            case IDC_AUTO_BTN_CANCEL:
            case IDC_AUTO_BTN_MANUAL:
                KillTimer(hwnd, TIMER_COUNTDOWN_ID);
                AppendLog(L"[USER] 已取消倒计时，切换至 4 合 1 手动工具箱。");
                EnterInteractiveMode(0);
                break;

            case IDC_AUTO_BTN_RUN_NOW:
                StartAutoTaskExecution();
                break;

            case IDC_AUTO_BTN_CMD:
                ShellExecuteW(hwnd, L"open", L"cmd.exe", nullptr, nullptr, SW_SHOW);
                break;

            case IDC_T1_BTN_BROWSE: {
                std::wstring path;
                if (DynamicPickOpenFile(
                        hwnd,
                        L"选择系统镜像 (.wim / .esd / .iso / .gho)",
                        L"系统镜像 (*.wim;*.esd;*.iso;*.gho)\0*.wim;*.esd;*.iso;*.gho\0所有文件 (*.*)\0*.*\0",
                        path)) {
                    SetWindowTextW(hT1ImgCombo_, path.c_str());
                    RefreshImageIndexes(path);
                }
                break;
            }

            case IDC_T1_BTN_SCAN:
            case IDC_T1_BTN_REFRESH:
                RefreshDiskAndImageData();
                AppendLog(L"[INFO] 已刷新分区与本地镜像。");
                break;

            case IDC_T1_BTN_DRV_BROWSE: {
                std::wstring dir;
                if (DynamicPickFolder(hwnd, L"选择驱动文件夹", dir)) {
                    SetWindowTextW(hT1DrvEdit_, dir.c_str());
                }
                break;
            }

            case IDC_T1_BTN_START:
                HandleStartInstallTab1();
                break;

            case IDC_T2_BTN_BROWSE: {
                std::wstring path;
                if (DynamicPickSaveFile(hwnd, L"保存系统备份 WIM 镜像", L"WIM 镜像 (*.wim)\0*.wim\0", L"wim", path)) {
                    SetWindowTextW(hT2DestEdit_, path.c_str());
                }
                break;
            }

            case IDC_T2_BTN_BACKUP:
                HandleStartBackupTab2();
                break;

            case IDC_T3_BTN_BROWSE: {
                std::wstring dir;
                if (DynamicPickFolder(hwnd, L"选择驱动备份/恢复目录", dir)) {
                    SetWindowTextW(hT3DirEdit_, dir.c_str());
                }
                break;
            }

            case IDC_T3_BTN_EXPORT:
                HandleDriverOpTab3(true);
                break;

            case IDC_T3_BTN_IMPORT:
                HandleDriverOpTab3(false);
                break;

            default:
                if (id >= IDC_T4_BTN_REFRESH && id <= IDC_T4_BTN_SHUTDOWN) {
                    HandleTab4Command(id);
                }
                break;
            }
            return 0;
        }

        case WM_PE_LOG_LINE: {
            auto* p = reinterpret_cast<std::wstring*>(lParam);
            if (p) {
                AppendLog(*p);
                delete p;
            }
            return 0;
        }

        case WM_PE_PROGRESS: {
            auto* p = reinterpret_cast<std::wstring*>(lParam);
            int pct = static_cast<int>(wParam);
            if (pct < 0) pct = 0;
            if (pct > 100) pct = 100;
            SendMessageW(hProgress_, PBM_SETPOS, pct, 0);
            if (p) {
                SetWindowTextW(hStatus_, (*p).c_str());
                delete p;
            }
            return 0;
        }

        case WM_PE_TASK_DONE: {
            auto* res = reinterpret_cast<AsyncTaskResult*>(lParam);
            SetBusyState(false);
            if (res) {
                if (res->exitCode == 0) {
                    SendMessageW(hProgress_, PBM_SETPOS, 100, 0);
                    SetWindowTextW(hStatus_, res->summary.c_str());
                    AppendLog(L"[DONE] " + res->summary);
                    if (res->autoReboot) {
                        TriggerRebootOrShutdown(false);
                    } else {
                        MessageBoxW(hwnd, res->summary.c_str(), L"执行成功", MB_ICONINFORMATION);
                        RefreshDiskAndImageData();
                    }
                } else {
                    SetWindowTextW(hStatus_, (L"执行失败: " + res->errorDetail).c_str());
                    AppendLog(L"[FATAL] " + res->errorDetail);
                    AppendLog(L"[SAFE] 发生错误时已自动禁用重启。您可进入手动工具箱或打开 CMD 排查。");
                    if (inAutoMode_) {
                        SetWindowTextW(hAutoCountdown_, L"任务执行失败！请查看下方日志，或点击按钮进入手动工具箱 / CMD。");
                    }
                    MessageBoxW(hwnd, res->errorDetail.c_str(), L"任务执行失败（已停止，不会自动重启）", MB_ICONERROR);
                }
                delete res;
            }
            return 0;
        }

        case WM_CLOSE:
            if (workerRunning_.load()) {
                if (MessageBoxW(hwnd, L"任务仍在后台执行，确认强制中止并退出？", L"确认退出", MB_YESNO | MB_ICONWARNING) != IDYES) {
                    return 0;
                }
                cancelRequested_.store(true);
            }
            DestroyWindow(hwnd);
            return 0;

        case WM_DESTROY:
            KillTimer(hwnd, TIMER_COUNTDOWN_ID);
            PostQuitMessage(0);
            return 0;
        }

        return DefWindowProcW(hwnd, msg, wParam, lParam);
    }
};

inline int RunPeGui(const AgentOptions& opts) {
    PeInstallerApp app(opts);
    return app.Run();
}

} // namespace gui
} // namespace jsyos::pe
