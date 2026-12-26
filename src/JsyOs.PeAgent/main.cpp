#include "executor.hpp"
#include "pe_gui.hpp"
#include <fcntl.h>
#include <io.h>

// Embed Common Controls v6 + PerMonitorV2 DPI manifest cleanly
#pragma comment(linker, "\"/manifestdependency:type='win32' name='Microsoft.Windows.Common-Controls' version='6.0.0.0' processorArchitecture='amd64' publicKeyToken='6595b64144ccf1df' language='*'\"")

using namespace jsyos::pe;

static void PrintUsage() {
    std::wcout
        << L"JSYOS Studio PE Unattended Agent & WinPE GUI Installer (Zero-Dependency Native Win64)\n"
        << L"Usage:\n"
        << L"  JsyOsPeAgent.exe [--gui | --cli] [--task \"<path>\"] [--dry-run] [--countdown <sec>] [--list-guids]\n"
        << L"\nOptions:\n"
        << L"  --gui               Launch Win32 Common Controls v6 GUI (auto-enabled in WinPE / interactive launch)\n"
        << L"  --cli               Force headless console CLI mode\n"
        << L"  --task <path>       Path to jsyos_pe_task.json manifest\n"
        << L"  --dry-run           Validate manifest & resolve Disk/Partition GUIDs without mutating disks\n"
        << L"  --countdown <sec>   Override countdown seconds before execution (0 skips wait)\n"
        << L"  --list-guids        Enumerate physical disks, GPT Disk/Partition GUIDs, and volume paths\n"
        << L"  --help              Show this help text\n";
}

int wmain(int argc, wchar_t* argv[]) {
    _setmode(_fileno(stdout), _O_U8TEXT);
    _setmode(_fileno(stderr), _O_U8TEXT);

    AgentOptions opts;
    for (int i = 1; i < argc; ++i) {
        std::wstring arg = argv[i];
        std::wstring low = ToLower(arg);
        if (low == L"--dry-run") {
            opts.dryRun = true;
        } else if (low == L"--list-guids") {
            opts.listGuids = true;
        } else if (low == L"--gui") {
            opts.forceGui = true;
        } else if (low == L"--cli") {
            opts.forceCli = true;
        } else if (low == L"--help" || low == L"-h" || low == L"/?") {
            opts.showHelp = true;
        } else if (low == L"--task" && i + 1 < argc) {
            opts.taskPath = argv[++i];
        } else if (low == L"--countdown" && i + 1 < argc) {
            opts.countdownOverride = detail::TryParseInt(argv[++i], 5);
        } else {
            std::wcerr << L"Unknown or incomplete argument: " << arg << L"\n";
            PrintUsage();
            return 1;
        }
    }

    if (opts.showHelp) {
        PrintUsage();
        return 0;
    }

    if (opts.listGuids) {
        return ExecuteAgent(opts);
    }

    // Decide GUI vs CLI mode:
    // - Explicit --cli, or --dry-run (unless --gui), or redirected stdout -> CLI
    // - Explicit --gui, or no CLI args when console is present & not redirected (or inside WinPE) -> GUI
    bool useGui = false;
    if (opts.forceCli) {
        useGui = false;
    } else if (opts.forceGui) {
        useGui = true;
    } else if (opts.dryRun || IsStdoutRedirected()) {
        useGui = false;
    } else if (IsRunningInWinPe()) {
        useGui = true;
    } else if (argc == 1) {
        useGui = true;
    }

    if (useGui) {
        HWND hConsole = GetConsoleWindow();
        if (hConsole) {
            ShowWindow(hConsole, SW_HIDE);
        }
        return gui::RunPeGui(opts);
    }

    return ExecuteAgent(opts);
}
