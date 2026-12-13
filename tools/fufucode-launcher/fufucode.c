/* FuFuCode native launcher.
 *
 * 无参 / --selftest -> 启动 app\FuFuCode.App.exe（GUI，无 console）
 * 其他参数           -> AttachConsole 后转发 cli\FuFuCode.Cli.exe（保持 Ctrl+C 语义；ui 由 cli 调起 ext/headless-ui）
 *
 * 编译为 windows 子系统：双击/开始菜单不产生黑框；作为快捷方式目标时 Windows
 * 把它当普通应用（有图标、版本信息、进"应用"列表）。
 */
#define _CRT_SECURE_NO_WARNINGS
#define WIN32_LEAN_AND_MEAN
#include <windows.h>
#include <stdio.h>
#include <string.h>
#include <wchar.h>

/* 返回 exe 所在目录（即安装根目录，因为本 exe 放根目录）。 */
static int get_install_dir(wchar_t* out, size_t outChars) {
    DWORD len = GetModuleFileNameW(NULL, out, (DWORD)outChars);
    if (len == 0 || len >= outChars) return 0;
    wchar_t* p = wcsrchr(out, L'\\');
    if (!p) return 0;
    *p = L'\0';
    return 1;
}

/*
 * 数据根隔离：安装根目录下的 data-root.txt（若存在）指名本安装的独立数据根。
 * 实验性测试包用它把会话/设置写到 %LOCALAPPDATA%\FuFuCodeTest，与正式安装并存；
 * 正式包不带该文件，这里不设置任何环境变量，行为与历史一致。
 * 显式设置了 FUFUCODE_DATA_ROOT 的用户优先，不被覆盖。
 */
static void apply_package_data_root(const wchar_t* installDir) {
    wchar_t marker[MAX_PATH];
    if (swprintf(marker, MAX_PATH, L"%ls\\data-root.txt", installDir) <= 0) return;
    FILE* file = _wfopen(marker, L"rb");
    if (!file) return;

    char value[MAX_PATH * 3];
    size_t read = fread(value, 1, sizeof(value) - 1, file);
    fclose(file);
    value[read] = '\0';

    /* 去掉 UTF-8 BOM、首尾空白与换行。 */
    char* start = value;
    if ((unsigned char)start[0] == 0xEF && (unsigned char)start[1] == 0xBB && (unsigned char)start[2] == 0xBF) start += 3;
    while (*start == ' ' || *start == '\t' || *start == '\r' || *start == '\n') start++;
    char* end = start + strlen(start);
    while (end > start && (end[-1] == ' ' || end[-1] == '\t' || end[-1] == '\r' || end[-1] == '\n')) end--;
    *end = '\0';
    if (*start == '\0') return;

    wchar_t wideStart[MAX_PATH];
    int wideLen = MultiByteToWideChar(CP_UTF8, 0, start, -1, wideStart, MAX_PATH);
    if (wideLen <= 0) return;

    wchar_t current[MAX_PATH];
    DWORD currentLen = GetEnvironmentVariableW(L"FUFUCODE_DATA_ROOT", current, MAX_PATH);
    if (currentLen > 0) return;

    /* 允许相对名字：相对于 %LOCALAPPDATA%。 */
    wchar_t expanded[MAX_PATH];
    if (wideStart[1] != L':' && wideStart[0] != L'\\') {
        wchar_t localAppData[MAX_PATH];
        DWORD n = GetEnvironmentVariableW(L"LOCALAPPDATA", localAppData, MAX_PATH);
        if (n == 0 || n >= MAX_PATH) return;
        if (swprintf(expanded, MAX_PATH, L"%ls\\%ls", localAppData, wideStart) <= 0) return;
    } else {
        if (swprintf(expanded, MAX_PATH, L"%ls", wideStart) <= 0) return;
    }
    SetEnvironmentVariableW(L"FUFUCODE_DATA_ROOT", expanded);
}

/* 从完整宽字符命令行里剥掉 argv[0]，只留参数尾巴。 */
static const wchar_t* cmdline_tail(const wchar_t* cmd) {
    if (!cmd) return L"";
    if (*cmd == L'"') {
        const wchar_t* e = wcschr(cmd + 1, L'"');
        if (!e) return L"";
        cmd = e + 1;
    } else {
        while (*cmd && *cmd != L' ' && *cmd != L'\t') cmd++;
    }
    while (*cmd == L' ' || *cmd == L'\t') cmd++;
    return cmd;
}

static int run_target(const wchar_t* targetPath, const wchar_t* args, int wantConsole) {
    wchar_t cmdLine[32768];
    int n = *args
        ? swprintf(cmdLine, sizeof(cmdLine) / sizeof(cmdLine[0]), L"\"%ls\" %ls", targetPath, args)
        : swprintf(cmdLine, sizeof(cmdLine) / sizeof(cmdLine[0]), L"\"%ls\"", targetPath);
    if (n <= 0 || (size_t)n >= (sizeof(cmdLine) / sizeof(cmdLine[0]))) {
        fwprintf(stderr, L"fufucode: command line too long\n");
        return 1;
    }

    if (wantConsole) {
        /* 有父 console 就接（从 cmd/快捷方式/终端启动）；没有就由子进程自开。 */
        AttachConsole(ATTACH_PARENT_PROCESS);
    }

    STARTUPINFOW si;
    PROCESS_INFORMATION pi;
    ZeroMemory(&si, sizeof(si));
    si.cb = sizeof(si);
    /* 子进程继承本进程的 std handles；接了 console 时这就是父 shell 的句柄。 */
    si.dwFlags = STARTF_USESTDHANDLES;
    si.hStdInput  = GetStdHandle(STD_INPUT_HANDLE);
    si.hStdOutput = GetStdHandle(STD_OUTPUT_HANDLE);
    si.hStdError  = GetStdHandle(STD_ERROR_HANDLE);
    ZeroMemory(&pi, sizeof(pi));

    if (!CreateProcessW(targetPath, cmdLine, NULL, NULL, TRUE, 0, NULL, NULL, &si, &pi)) {
        DWORD err = GetLastError();
        if (wantConsole) {
            fwprintf(stderr, L"fufucode: failed to launch '%ls' (error %lu)\n", targetPath, err);
        } else {
            wchar_t msg[1024];
            swprintf(msg, sizeof(msg) / sizeof(msg[0]), L"Failed to launch:\n%ls\n\nError %lu", targetPath, err);
            MessageBoxW(NULL, msg, L"FuFuCode", MB_ICONERROR | MB_OK);
        }
        return (int)err;
    }

    WaitForSingleObject(pi.hProcess, INFINITE);
    DWORD code = 0;
    GetExitCodeProcess(pi.hProcess, &code);
    CloseHandle(pi.hProcess);
    CloseHandle(pi.hThread);
    return (int)code;
}

int WINAPI WinMain(HINSTANCE hInst, HINSTANCE hPrev, LPSTR lpCmdLine, int nShow) {
    (void)hInst; (void)hPrev; (void)lpCmdLine; (void)nShow;

    wchar_t installDir[MAX_PATH];
    if (!get_install_dir(installDir, MAX_PATH)) {
        MessageBoxW(NULL, L"Cannot resolve install directory.", L"FuFuCode", MB_ICONERROR);
        return 1;
    }

    apply_package_data_root(installDir);

    const wchar_t* args = cmdline_tail(GetCommandLineW());

    /* 判 GUI：无参、或第一个参数严格等于 --selftest 都走 App.exe（GUI 子系统无 console）。 */
    int gui = (*args == L'\0') ||
              (wcsncmp(args, L"--selftest", 10) == 0 && (args[10] == L'\0' || args[10] == L' ' || args[10] == L'\t'));

    wchar_t target[MAX_PATH];
    const wchar_t* subdir = gui ? L"app" : L"cli";
    const wchar_t* exe = gui ? L"FuFuCode.App.exe" : L"FuFuCode.Cli.exe";
    if (swprintf(target, MAX_PATH, L"%ls\\%ls\\%ls", installDir, subdir, exe) < 0) {
        return 1;
    }
    return run_target(target, args, /*wantConsole=*/!gui);
}
