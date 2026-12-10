// SupervisorSvc.exe —— SYSTEM 常驻，汇总在场状态，向 CP / overlay / Absentia 提供命名管道
// 协议（单行文本，一次连接一个请求）：
//   ABS|<state>|<similarity>   -> OK
//   QUERY                      -> state|similarity|age_ms
#include <windows.h>
#include <sddl.h>
#include <cstdio>
#include <string>
#include <vector>

static const wchar_t* PIPE_NAME = L"\\\\.\\pipe\\AbsentiaState";

struct Shared
{
    CRITICAL_SECTION cs;
    std::string state = "unknown";
    double sim = 0.0;
    ULONGLONG updated = 0;
};

static Shared g;
static volatile LONG g_stop = 0;

static void Log(const char* fmt, ...)
{
    FILE* f = nullptr;
    if (fopen_s(&f, "C:\\ProgramData\\Absentia\\supervisor.log", "a") != 0 || !f) return;
    SYSTEMTIME st; GetLocalTime(&st);
    fprintf(f, "%04d-%02d-%02d %02d:%02d:%02d ", st.wYear, st.wMonth, st.wDay, st.wHour, st.wMinute, st.wSecond);
    va_list a; va_start(a, fmt); vfprintf(f, fmt, a); va_end(a);
    fputc('\n', f); fclose(f);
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

int WINAPI wWinMain(HINSTANCE, HINSTANCE, LPWSTR, int)
{
    InitializeCriticalSection(&g.cs);

    PSECURITY_DESCRIPTOR sd = nullptr;
    SECURITY_ATTRIBUTES sa = { sizeof(sa), nullptr, FALSE };
    if (ConvertStringSecurityDescriptorToSecurityDescriptorW(
        L"D:(A;;FA;;;SY)(A;;FA;;;BA)(A;;FA;;;IU)", SDDL_REVISION_1, &sd, nullptr))
    {
        sa.lpSecurityDescriptor = sd;
    }

    Log("supervisor service start");

    while (!g_stop)
    {
        HANDLE pipe = CreateNamedPipeW(
            PIPE_NAME,
            PIPE_ACCESS_DUPLEX,
            PIPE_TYPE_MESSAGE | PIPE_READMODE_MESSAGE | PIPE_WAIT,
            PIPE_UNLIMITED_INSTANCES,
            512, 512, 5000, &sa);

        if (pipe == INVALID_HANDLE_VALUE)
        {
            Log("CreateNamedPipe failed %lu", GetLastError());
            Sleep(1000);
            continue;
        }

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
    DeleteCriticalSection(&g.cs);
    Log("supervisor service stop");
    return 0;
}
