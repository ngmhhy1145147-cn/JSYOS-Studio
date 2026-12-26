#include "executor.hpp"
#include <fcntl.h>
#include <io.h>

using namespace jsyos::pe;

static void PrintUsage() {
    std::wcout
        << L"JSYOS Studio PE Unattended Agent (Zero-Dependency Native Win64)\n"
        << L"Usage:\n"
        << L"  JsyOsPeAgent.exe [--task \"<path>\"] [--dry-run] [--countdown <sec>] [--list-guids]\n"
        << L"\nOptions:\n"
        << L"  --task <path>       Path to jsyos_pe_task.json manifest\n"
        << L"  --dry-run           Validate manifest & resolve Disk/Partition GUIDs without mutating disks\n"
        << L"  --countdown <sec>   Override countdown seconds before execution (0 skips wait)\n"
        << L"  --list-guids        Enumerate physical disks, GPT Disk/Partition GUIDs, and volume paths\n"
        << L"  --help              Show this help text\n";
}

int wmain(int argc, wchar_t* argv[]) {
    // Ensure Unicode output works cleanly in Windows console / redirected pipes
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

    return ExecuteAgent(opts);
}
