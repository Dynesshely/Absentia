// SupervisorSvc.exe —— SYSTEM 常驻：
//   1) 命名管道汇总在场状态（ABS / QUERY）
//   2) 监听 WTS 会话锁屏事件，锁屏时把 Overlay 拉进 Winlogon 桌面，解锁时清理
#include <windows.h>
#include <wtsapi32.h>
#include <tlhelp32.h>
#include <sddl.h>
#include <cstdio>
#include <string>
#include <vector>

#pragma comment(lib, "wtsapi32.lib")
#pragma comment(lib, "advapi32.lib")

static const wchar_t* PIPE_NAME = L"\\\\.\\pipe\\AbsentiaState";
static std::wstring GetExeDir()
{
    wchar_t path[MAX_PATH] = {};
    if (!GetModuleFileNameW(nullptr, path, MAX_PATH)) return L".";
    std::wstring s(path);
    const auto pos = s.find_last_of(L'\\');
    return pos == std::wstring::npos ? std::wstring(L".") : s.substr(0, pos);
}

static std::wstring SupervisorExe() { return GetExeDir() + L"\\Supervisor.exe"; }
static std::wstring OverlayExe() { return GetExeDir() + L"\\Overlay.exe"; }

struct Shared
{
    CRITICAL_SECTION cs;
    std::string state = "unknown";
    double sim = 0.0;
    ULONGLONG updated = 0;
};

static Shared g;
static HWND g_hwnd = nullptr;
static DWORD g_overlayPid = 0;

static void Log(const char* fmt, ...)
{
    FILE* f = nullptr;
    if (fopen_s(&f, "C:\\ProgramData\\Absentia\\supervisor.log", "a") != 0 || !f) return;
    SYSTEMTIME st; GetLocalTime(&st);
    fprintf(f, "%04d-%02d-%02d %02d:%02d:%02d ", st.wYear, st.wMonth, st.wDay, st.wHour, st.wMinute, st.wSecond);
    va_list a; va_start(a, fmt); vfprintf(f, fmt, a); va_end(a);
    fputc('\n', f); fclose(f);
}

static void StartOverlay()
{
    if (g_overlayPid != 0)
    {
        HANDLE h = OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION, FALSE, g_overlayPid);
        if (h) { CloseHandle(h); Log("overlay already running pid=%lu", g_overlayPid); return; }
        g_overlayPid = 0;
    }

    std::wstring cmd = std::wstring(L"\"") + SupervisorExe() + L"\" \"" + OverlayExe() + L"\"";
    STARTUPINFOW si = {};
    si.cb = sizeof(si);
    PROCESS_INFORMATION pi = {};
    if (CreateProcessW(nullptr, &cmd[0], nullptr, nullptr, FALSE, 0, nullptr, nullptr, &si, &pi))
    {
        g_overlayPid = pi.dwProcessId;
        Log("overlay launcher started pid=%lu", pi.dwProcessId);
        CloseHandle(pi.hProcess);
        CloseHandle(pi.hThread);
    }
    else
    {
        Log("StartOverlay failed %lu", GetLastError());
    }
}

static void StopOverlay()
{
    // 杀掉 supervisor 与它拉起的 overlay 进程树
    if (g_overlayPid != 0)
    {
        HANDLE h = OpenProcess(PROCESS_TERMINATE, FALSE, g_overlayPid);
        if (h) { TerminateProcess(h, 0); CloseHandle(h); Log("terminated launcher pid=%lu", g_overlayPid); }
        g_overlayPid = 0;
    }

    // overlay 进程按名字精确匹配本目录
    HANDLE snap = CreateToolhelp32Snapshot(TH32CS_SNAPPROCESS, 0);
    if (snap != INVALID_HANDLE_VALUE)
    {
        PROCESSENTRY32W pe = {};
        pe.dwSize = sizeof(pe);
        if (Process32FirstW(snap, &pe))
        {
            do
            {
                if (_wcsicmp(pe.szExeFile, L"Overlay.exe") == 0)
                {
                    HANDLE h = OpenProcess(PROCESS_TERMINATE, FALSE, pe.th32ProcessID);
                    if (h) { TerminateProcess(h, 0); CloseHandle(h); Log("terminated overlay pid=%lu", pe.th32ProcessID); }
                }
            } while (Process32NextW(snap, &pe));
        }
        CloseHandle(snap);
    }
}

static std::vector<std::string> Split(const std::string& s, char sep)
{
    std::vector<std::string> out;
    size_t start = 0;
    while (true)
    {
        size_t pos = s.find(sep, start);
        if (pos == std::string::npos) { out.push_back(s.substr(start)); break; }
        out.push_back(s.substr(start, pos - start));
        start = pos + 1;
    }
    return out;
}

static DWORD WINAPI ClientThread(LPVOID param)
{
    HANDLE h = (HANDLE)param;
    char buf[512] = {};
    DWORD got = 0;
    if (ReadFile(h, buf, sizeof(buf) - 1, &got, nullptr) && got > 0)
    {
        std::string line(buf, got);
        while (!line.empty() && (line.back() == '\r' || line.back() == '\n')) line.pop_back();

        auto parts = Split(line, '|');
        std::string reply;

        if (parts[0] == "ABS" && parts.size() >= 2)
        {
            EnterCriticalSection(&g.cs);
            g.state = parts[1];
            g.sim = parts.size() >= 3 ? atof(parts[2].c_str()) : 0.0;
            g.updated = GetTickCount64();
            LeaveCriticalSection(&g.cs);
            reply = "OK";
            Log("state=%s sim=%.3f", g.state.c_str(), g.sim);
        }
        else if (parts[0] == "QUERY")
        {
            EnterCriticalSection(&g.cs);
            ULONGLONG age = g.updated == 0 ? 99999 : (GetTickCount64() - g.updated);
            char tmp[256];
            sprintf_s(tmp, "%s|%.3f|%llu", g.state.c_str(), g.sim, (unsigned long long)age);
            LeaveCriticalSection(&g.cs);
            reply = tmp;
        }
        else
        {
            reply = "ERR|bad-request";
        }

        reply += "\n";
        DWORD written = 0;
        WriteFile(h, reply.c_str(), (DWORD)reply.size(), &written, nullptr);
        FlushFileBuffers(h);
    }

    DisconnectNamedPipe(h);
    CloseHandle(h);
    return 0;
}

static DWORD WINAPI PipeServerThread(LPVOID)
{
    PSECURITY_DESCRIPTOR sd = nullptr;
    SECURITY_ATTRIBUTES sa = { sizeof(sa), nullptr, FALSE };
    if (ConvertStringSecurityDescriptorToSecurityDescriptorW(
        L"D:(A;;FA;;;SY)(A;;FA;;;BA)(A;;FA;;;IU)", SDDL_REVISION_1, &sd, nullptr))
    {
        sa.lpSecurityDescriptor = sd;
    }

    while (true)
    {
        HANDLE pipe = CreateNamedPipeW(PIPE_NAME, PIPE_ACCESS_DUPLEX,
            PIPE_TYPE_MESSAGE | PIPE_READMODE_MESSAGE | PIPE_WAIT,
            PIPE_UNLIMITED_INSTANCES, 512, 512, 5000, &sa);

        if (pipe == INVALID_HANDLE_VALUE) { Sleep(1000); continue; }

        if (ConnectNamedPipe(pipe, nullptr) || GetLastError() == ERROR_PIPE_CONNECTED)
        {
            HANDLE t = CreateThread(nullptr, 0, ClientThread, pipe, 0, nullptr);
            if (t) CloseHandle(t);
            else { DisconnectNamedPipe(pipe); CloseHandle(pipe); }
        }
        else
        {
            CloseHandle(pipe);
        }
    }

    if (sd) LocalFree(sd);
    return 0;
}

static bool IsLogonUiRunning()
{
    HANDLE snap = CreateToolhelp32Snapshot(TH32CS_SNAPPROCESS, 0);
    if (snap == INVALID_HANDLE_VALUE) return false;

    bool found = false;
    PROCESSENTRY32W pe = {};
    pe.dwSize = sizeof(pe);
    if (Process32FirstW(snap, &pe))
    {
        do
        {
            if (_wcsicmp(pe.szExeFile, L"LogonUI.exe") == 0) { found = true; break; }
        } while (Process32NextW(snap, &pe));
    }
    CloseHandle(snap);
    return found;
}

static DWORD WINAPI WatchThread(LPVOID)
{
    bool lastLocked = false;
    while (true)
    {
        const bool locked = IsLogonUiRunning();
        if (locked != lastLocked)
        {
            Log("lock state changed -> %s", locked ? "locked" : "unlocked");
            lastLocked = locked;
            if (locked) StartOverlay();
            else StopOverlay();
        }
        Sleep(1500);
    }
    return 0;
}

static LRESULT CALLBACK WndProc(HWND hwnd, UINT msg, WPARAM wParam, LPARAM lParam)
{
    if (msg == WM_WTSSESSION_CHANGE)
    {
        if (wParam == WTS_SESSION_LOCK)
        {
            Log("WTS_SESSION_LOCK session=%lu", (unsigned long)lParam);
            StartOverlay();
        }
        else if (wParam == WTS_SESSION_UNLOCK)
        {
            Log("WTS_SESSION_UNLOCK session=%lu", (unsigned long)lParam);
            StopOverlay();
        }
        return 0;
    }
    if (msg == WM_DESTROY) { PostQuitMessage(0); return 0; }
    return DefWindowProcW(hwnd, msg, wParam, lParam);
}

static SERVICE_STATUS_HANDLE g_statusHandle = nullptr;
static SERVICE_STATUS g_status = {};
static volatile bool g_stopRequested = false;

static DWORD WINAPI RunServiceBody(LPVOID)
{
    InitializeCriticalSection(&g.cs);
    Log("supervisor service body start");

    HINSTANCE hInst = GetModuleHandleW(nullptr);
    WNDCLASSEXW wc = { sizeof(wc) };
    wc.lpfnWndProc = WndProc;
    wc.hInstance = hInst;
    wc.lpszClassName = L"AbsentiaSupervisorSvc";
    RegisterClassExW(&wc);
    g_hwnd = CreateWindowExW(0, L"AbsentiaSupervisorSvc", L"", 0, 0, 0, 0, 0,
        HWND_MESSAGE, nullptr, hInst, nullptr);

    if (!WTSRegisterSessionNotification(g_hwnd, NOTIFY_FOR_ALL_SESSIONS))
        Log("WTSRegisterSessionNotification failed %lu", GetLastError());
    else
        Log("session notifications registered");

    HANDLE pipeThread = CreateThread(nullptr, 0, PipeServerThread, nullptr, 0, nullptr);
    if (pipeThread) CloseHandle(pipeThread);

    HANDLE watchThread = CreateThread(nullptr, 0, WatchThread, nullptr, 0, nullptr);
    if (watchThread) CloseHandle(watchThread);

    MSG msg = {};
    while (!g_stopRequested)
    {
        const BOOL got = GetMessageW(&msg, nullptr, 0, 0);
        if (got <= 0) break;
        TranslateMessage(&msg);
        DispatchMessageW(&msg);
    }

    WTSUnRegisterSessionNotification(g_hwnd);
    Log("supervisor service body stop");
    return 0;
}

static void WINAPI ServiceCtrlHandler(DWORD ctrl)
{
    switch (ctrl)
    {
    case SERVICE_CONTROL_STOP:
    case SERVICE_CONTROL_SHUTDOWN:
        Log("service stop requested (ctrl=%lu)", (unsigned long)ctrl);
        g_status.dwCurrentState = SERVICE_STOP_PENDING;
        SetServiceStatus(g_statusHandle, &g_status);
        g_stopRequested = true;
        if (g_hwnd) PostMessageW(g_hwnd, WM_CLOSE, 0, 0);
        break;
    case SERVICE_CONTROL_INTERROGATE:
        SetServiceStatus(g_statusHandle, &g_status);
        break;
    default:
        SetServiceStatus(g_statusHandle, &g_status);
        break;
    }
}

static void WINAPI ServiceMain(DWORD, LPWSTR*)
{
    g_statusHandle = RegisterServiceCtrlHandlerW(L"AbsentiaSupervisor", ServiceCtrlHandler);
    if (!g_statusHandle)
    {
        Log("RegisterServiceCtrlHandler failed %lu", GetLastError());
        return;
    }

    g_status.dwServiceType = SERVICE_WIN32_OWN_PROCESS;
    g_status.dwCurrentState = SERVICE_START_PENDING;
    g_status.dwControlsAccepted = SERVICE_ACCEPT_STOP | SERVICE_ACCEPT_SHUTDOWN;
    g_status.dwWin32ExitCode = NO_ERROR;
    SetServiceStatus(g_statusHandle, &g_status);

    HANDLE body = CreateThread(nullptr, 0, RunServiceBody, nullptr, 0, nullptr);
    if (body) CloseHandle(body);

    g_status.dwCurrentState = SERVICE_RUNNING;
    SetServiceStatus(g_statusHandle, &g_status);

    // 等待主体线程结束（stop 时 g_stopRequested 置位）
    while (!g_stopRequested)
        Sleep(200);

    g_status.dwCurrentState = SERVICE_STOPPED;
    SetServiceStatus(g_statusHandle, &g_status);
    Log("service stopped");
}

int WINAPI wWinMain(HINSTANCE, HINSTANCE, LPWSTR, int)
{
    // 优先按 Windows 服务启动（sc create / SCM）
    SERVICE_TABLE_ENTRYW table[] =
    {
        { const_cast<LPWSTR>(L"AbsentiaSupervisor"), (LPSERVICE_MAIN_FUNCTIONW)ServiceMain },
        { nullptr, nullptr }
    };

    if (!StartServiceCtrlDispatcherW(table))
    {
        // 不是由 SCM 启动（手动运行 / 调试）：直接跑主体
        Log("not started by SCM (err=%lu), running standalone", GetLastError());
        HANDLE body = CreateThread(nullptr, 0, RunServiceBody, nullptr, 0, nullptr);
        if (body) CloseHandle(body);
        while (!g_stopRequested) Sleep(300);
    }
    return 0;
}
