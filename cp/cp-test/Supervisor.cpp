// Supervisor.exe —— 以 SYSTEM 运行，把 Overlay.exe 以 winlogon token 拉进 WinSta0\Winlogon
#include <windows.h>
#include <wtsapi32.h>
#include <tlhelp32.h>
#include <cstdio>
#include <string>
#include <vector>
#include "LogRotate.h"

#pragma comment(lib, "wtsapi32.lib")

static void Log(const char* fmt, ...)
{
    // 与 SupervisorSvc 共用 supervisor.log：每次 launcher 启动、第一次写之前也检查一次大小，
    // 超过 8 MiB 就挪到 supervisor.log.1，避免只靠常驻服务重启才轮转。
    static const bool logRotateChecked = []()
    {
        absentia::RotateLogFileOnStartup(L"C:\\ProgramData\\Absentia\\supervisor.log");
        return true;
    }();
    static_cast<void>(logRotateChecked);

    FILE* f = nullptr;
    if (fopen_s(&f, "C:\\ProgramData\\Absentia\\supervisor.log", "a") != 0 || f == nullptr)
        return;
    SYSTEMTIME st; GetLocalTime(&st);
    fprintf(f, "%04d-%02d-%02d %02d:%02d:%02d ", st.wYear, st.wMonth, st.wDay, st.wHour, st.wMinute, st.wSecond);
    va_list a; va_start(a, fmt); vfprintf(f, fmt, a); va_end(a);
    fputc('\n', f); fclose(f);
}

static bool EnablePrivilege(LPCWSTR name)
{
    HANDLE token = nullptr;
    if (!OpenProcessToken(GetCurrentProcess(), TOKEN_ADJUST_PRIVILEGES | TOKEN_QUERY, &token))
        return false;
    TOKEN_PRIVILEGES tp = {};
    tp.PrivilegeCount = 1;
    if (!LookupPrivilegeValueW(nullptr, name, &tp.Privileges[0].Luid))
    {
        CloseHandle(token);
        return false;
    }
    tp.Privileges[0].Attributes = SE_PRIVILEGE_ENABLED;
    const bool ok = AdjustTokenPrivileges(token, FALSE, &tp, 0, nullptr, nullptr) != FALSE;
    CloseHandle(token);
    return ok;
}

static std::vector<DWORD> FindAllWinlogonPids()
{
    std::vector<DWORD> pids;
    const DWORD consoleSession = WTSGetActiveConsoleSessionId();
    HANDLE snap = CreateToolhelp32Snapshot(TH32CS_SNAPPROCESS, 0);
    if (snap == INVALID_HANDLE_VALUE)
        return pids;

    PROCESSENTRY32W pe = {};
    pe.dwSize = sizeof(pe);
    if (Process32FirstW(snap, &pe))
    {
        do
        {
            if (_wcsicmp(pe.szExeFile, L"winlogon.exe") == 0)
            {
                // 多会话（RDP / 切换用户）时每个会话都各有一个 winlogon。Overlay 只给当前
                // 物理控制台会话拉起，别的会话的 winlogon 一律跳过。
                DWORD sid = 0;
                if (!ProcessIdToSessionId(pe.th32ProcessID, &sid))
                {
                    Log("skip winlogon pid=%lu: ProcessIdToSessionId failed err=%lu",
                        (unsigned long)pe.th32ProcessID, GetLastError());
                    continue;
                }
                if (sid != consoleSession)
                {
                    Log("skip winlogon pid=%lu session=%lu (console=%lu)",
                        (unsigned long)pe.th32ProcessID, (unsigned long)sid, (unsigned long)consoleSession);
                    continue;
                }
                pids.push_back(pe.th32ProcessID);
            }
        } while (Process32NextW(snap, &pe));
    }
    CloseHandle(snap);
    return pids;
}

int wmain(int argc, wchar_t** argv)
{
    Log("supervisor start, argc=%d", argc);
    const wchar_t* overlayPath = (argc > 1) ? argv[1] : L"C:\\Absentia\\cp-test\\Overlay.exe";

    EnablePrivilege(SE_DEBUG_NAME);
    EnablePrivilege(SE_ASSIGNPRIMARYTOKEN_NAME);
    EnablePrivilege(SE_INCREASE_QUOTA_NAME);

    const auto pids = FindAllWinlogonPids();
    Log("found %zu winlogon processes", pids.size());
    if (pids.empty())
        return 1;

    int started = 0;
    for (DWORD pid : pids)
    {
        DWORD sessionId = 0;
        ProcessIdToSessionId(pid, &sessionId);
        Log("winlogon pid=%lu session=%lu", (unsigned long)pid, (unsigned long)sessionId);

        HANDLE proc = OpenProcess(PROCESS_QUERY_INFORMATION, FALSE, pid);
        if (!proc) { Log("  OpenProcess failed: %lu", GetLastError()); continue; }

        HANDLE token = nullptr;
        if (!OpenProcessToken(proc, TOKEN_DUPLICATE | TOKEN_ASSIGN_PRIMARY | TOKEN_QUERY, &token))
        {
            Log("  OpenProcessToken failed: %lu", GetLastError());
            CloseHandle(proc);
            continue;
        }

        HANDLE primary = nullptr;
        if (!DuplicateTokenEx(token, TOKEN_ALL_ACCESS, nullptr, SecurityImpersonation, TokenPrimary, &primary))
        {
            Log("  DuplicateTokenEx failed: %lu", GetLastError());
            CloseHandle(token); CloseHandle(proc);
            continue;
        }

        STARTUPINFOW si = {};
        si.cb = sizeof(si);
        si.lpDesktop = const_cast<LPWSTR>(L"winsta0\\Winlogon");
        PROCESS_INFORMATION pi = {};

        // 路径之外的原样透传参数（跨会话自检用：Supervisor.exe Overlay.exe --probe-weframe 10）
        std::wstring command = L"\"" + std::wstring(overlayPath) + L"\"";
        for (int i = 2; i < argc; ++i)
        {
            command += L" \"";
            command += argv[i];
            command += L"\"";
        }
        if (command.size() >= 1024)
        {
            Log("  command line too long, truncated");
            command.resize(1023);
        }

        wchar_t cmd[1024];
        wcscpy_s(cmd, command.c_str());

        const BOOL ok = CreateProcessAsUserW(
            primary, nullptr, cmd, nullptr, nullptr, FALSE,
            0, nullptr, nullptr, &si, &pi);

        Log("  CreateProcessAsUser ok=%d err=%lu child=%lu", (int)ok, ok ? 0 : GetLastError(), ok ? (unsigned long)pi.dwProcessId : 0);
        if (ok) started++;

        if (pi.hProcess) CloseHandle(pi.hProcess);
        if (pi.hThread) CloseHandle(pi.hThread);
        CloseHandle(primary);
        CloseHandle(token);
        CloseHandle(proc);
    }
    return started > 0 ? 0 : 5;
}
