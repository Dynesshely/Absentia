// Supervisor.exe —— 以 SYSTEM 运行，把 Overlay.exe 以 winlogon token 拉进 WinSta0\Winlogon
#include <windows.h>
#include <tlhelp32.h>
#include <cstdio>

static void Log(const char* fmt, ...)
{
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

static DWORD FindWinlogonPid()
{
    HANDLE snap = CreateToolhelp32Snapshot(TH32CS_SNAPPROCESS, 0);
    if (snap == INVALID_HANDLE_VALUE)
        return 0;

    PROCESSENTRY32W pe = {};
    pe.dwSize = sizeof(pe);
    DWORD pid = 0;
    if (Process32FirstW(snap, &pe))
    {
        do
        {
            if (_wcsicmp(pe.szExeFile, L"winlogon.exe") == 0)
            {
                pid = pe.th32ProcessID;
                break;
            }
        } while (Process32NextW(snap, &pe));
    }
    CloseHandle(snap);
    return pid;
}

int wmain(int argc, wchar_t** argv)
{
    Log("supervisor start, argc=%d", argc);
    const wchar_t* overlayPath = (argc > 1) ? argv[1] : L"C:\\Absentia\\cp-test\\Overlay.exe";

    EnablePrivilege(SE_DEBUG_NAME);
    EnablePrivilege(SE_ASSIGNPRIMARYTOKEN_NAME);
    EnablePrivilege(SE_INCREASE_QUOTA_NAME);

    const DWORD pid = FindWinlogonPid();
    Log("winlogon pid=%lu", (unsigned long)pid);
    if (pid == 0)
        return 1;

    HANDLE proc = OpenProcess(PROCESS_QUERY_INFORMATION, FALSE, pid);
    if (!proc)
    {
        Log("OpenProcess failed: %lu", GetLastError());
        return 2;
    }

    HANDLE token = nullptr;
    if (!OpenProcessToken(proc, TOKEN_DUPLICATE | TOKEN_ASSIGN_PRIMARY | TOKEN_QUERY, &token))
    {
        Log("OpenProcessToken failed: %lu", GetLastError());
        CloseHandle(proc);
        return 3;
    }

    HANDLE primary = nullptr;
    if (!DuplicateTokenEx(token, TOKEN_ALL_ACCESS, nullptr, SecurityImpersonation, TokenPrimary, &primary))
    {
        Log("DuplicateTokenEx failed: %lu", GetLastError());
        CloseHandle(token); CloseHandle(proc);
        return 4;
    }

    STARTUPINFOW si = {};
    si.cb = sizeof(si);
    si.lpDesktop = const_cast<LPWSTR>(L"winsta0\\Winlogon");
    PROCESS_INFORMATION pi = {};

    wchar_t cmd[1024];
    swprintf_s(cmd, L"\"%ls\"", overlayPath);

    const BOOL ok = CreateProcessAsUserW(
        primary, nullptr, cmd, nullptr, nullptr, FALSE,
        0, nullptr, nullptr, &si, &pi);

    Log("CreateProcessAsUser ok=%d err=%lu", (int)ok, ok ? 0 : GetLastError());
    if (ok)
        Log("child pid=%lu", (unsigned long)pi.dwProcessId);

    if (pi.hProcess) CloseHandle(pi.hProcess);
    if (pi.hThread) CloseHandle(pi.hThread);
    CloseHandle(primary);
    CloseHandle(token);
    CloseHandle(proc);
    return ok ? 0 : 5;
}
