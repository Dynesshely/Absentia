// SupervisorSvc.exe —— SYSTEM 常驻：
//   1) 命名管道汇总在场状态（ABS / QUERY）
//   2) 监听 WTS 会话锁屏事件，锁屏时把 Overlay 拉进 Winlogon 桌面，解锁时清理
//   3) Wallpaper Engine 帧中转：收 Absentia 的帧管道 → 写 Global\AbsentiaWeFrame，
//      供 Winlogon 桌面上的 Overlay 读（普通用户建不出 Global 对象，只有服务能建）
#include <windows.h>
#include <wtsapi32.h>
#include <tlhelp32.h>
#include <sddl.h>
#include <cstdio>
#include <string>
#include <vector>
#include "WeFrameShared.h"

#pragma comment(lib, "wtsapi32.lib")
#pragma comment(lib, "advapi32.lib")

// 状态管道名（默认 AbsentiaState；测试实例可用 ABSENTIA_STATE_PIPE 覆盖，见 WeFrameShared.h）
static std::wstring g_statePipe;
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
    // 默认 ProgramData（服务身份下可写）；手动调试运行 / 自检脚本可以用环境变量把日志挪走
    static const std::wstring logPath = []()
    {
        wchar_t buf[1024] = {};
        const DWORD n = GetEnvironmentVariableW(L"ABSENTIA_SUPERVISOR_LOG", buf, 1024);
        if (n > 0 && n < 1024)
            return std::wstring(buf, n);
        return std::wstring(L"C:\\ProgramData\\Absentia\\supervisor.log");
    }();

    FILE* f = nullptr;
    if (_wfopen_s(&f, logPath.c_str(), L"a") != 0 || !f) return;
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


// ============================================================================
//  Wallpaper Engine 帧中转
//
//  Absentia（session 1，普通用户）—\\.\pipe\AbsentiaWeFrame→ 本服务（SYSTEM）
//  —Global\AbsentiaWeFrame→ Overlay（SYSTEM，WinSta0\Winlogon 安全桌面）
//
//  服务只做两件事：
//    1) 在 Global\ 命名空间建共享内存（普通用户没有 SeCreateGlobalPrivilege，建不出来，
//       而 Local\ 对象又带会话前缀、跨会话看不见，所以必须由 SYSTEM 这一侧建）；
//    2) 起帧管道服务端，把客户端送来的「包头 + BGRA 像素」按 seqlock 发布进共享内存。
//
//  半帧保护：写入过程中 seq 是奇数、frameReady=0；客户端中途断开就 WriterAbort 撤销，
//  读者永远只看得到完整帧。尺寸 / 长度不自洽的包直接拒绝（不会按错尺寸越界读）。
// ============================================================================

static HANDLE g_weMapping = nullptr;
static weframe::SharedHeader* g_weHeader = nullptr;
static CRITICAL_SECTION g_weCs;      // 同一时刻只允许一个连接写共享内存
static bool g_weCsReady = false;
static DWORD g_weSentFrames = 0;     // 本服务累计成功发布的帧数
static ULONGLONG g_weLastSentTick = 0;
static DWORD g_weLastError = 0;

static DWORD CurrentSessionId()
{
    DWORD sessionId = 0;
    ProcessIdToSessionId(GetCurrentProcessId(), &sessionId);
    return sessionId;
}

static void CreateWeFrameChannel()
{
    if (!g_weCsReady)
    {
        InitializeCriticalSection(&g_weCs);
        g_weCsReady = true;
    }

    const std::wstring name = weframe::MappingName();
    const SIZE_T size = (SIZE_T)weframe::kSharedSize;

    PSECURITY_DESCRIPTOR sd = nullptr;
    SECURITY_ATTRIBUTES sa = { sizeof(sa), nullptr, FALSE };
    // 读权限给 SYSTEM（Overlay 就是 SYSTEM）、管理员、交互用户（自检探针读帧用）。
    // 写权限不授予任何用户进程：共享内存只有本服务写，避免用户会话往安全桌面塞任意画面。
    if (ConvertStringSecurityDescriptorToSecurityDescriptorW(
        L"D:(A;;GR;;;SY)(A;;GR;;;BA)(A;;GR;;;IU)", SDDL_REVISION_1, &sd, nullptr))
    {
        sa.lpSecurityDescriptor = sd;
    }

    g_weMapping = CreateFileMappingW(INVALID_HANDLE_VALUE, &sa, PAGE_READWRITE,
        (DWORD)((unsigned long long)size >> 32), (DWORD)((unsigned long long)size & 0xFFFFFFFFull),
        name.c_str());
    const DWORD err = GetLastError();
    if (sd) LocalFree(sd);

    if (!g_weMapping)
    {
        g_weLastError = err;
        Log("weframe: 创建共享内存 %ls 失败 err=%lu（Overlay 会一直退回纯色）", name.c_str(), err);
        return;
    }

    void* view = MapViewOfFile(g_weMapping, FILE_MAP_ALL_ACCESS, 0, 0, size);
    if (!view)
    {
        g_weLastError = GetLastError();
        Log("weframe: MapViewOfFile 失败 err=%lu", g_weLastError);
        CloseHandle(g_weMapping);
        g_weMapping = nullptr;
        return;
    }

    g_weHeader = (weframe::SharedHeader*)view;
    memset(g_weHeader, 0, weframe::kSharedHeaderSize);
    g_weHeader->magic = weframe::kSharedMagic;
    g_weHeader->version = weframe::kVersion;
    g_weHeader->payloadCapacity = weframe::kMaxPayloadBytes;
    g_weHeader->ownerPid = GetCurrentProcessId();
    g_weHeader->ownerSession = CurrentSessionId();
    g_weLastError = 0;

    Log("weframe: 共享内存就绪 name=%ls size=%llu ownerPid=%lu ownerSession=%lu alreadyExists=%d payloadCap=%llu",
        name.c_str(), (unsigned long long)size, (unsigned long)g_weHeader->ownerPid,
        (unsigned long)g_weHeader->ownerSession, (err == ERROR_ALREADY_EXISTS) ? 1 : 0,
        (unsigned long long)weframe::kMaxPayloadBytes);
}

// 状态管道里的 WEFRAME 查询：返回服务视角的帧状态（便于脚本 / 现场自检）。
static std::string WeFrameStatusLine()
{
    char buf[512] = {};

    if (!g_weHeader)
    {
        sprintf_s(buf, "unavailable|ownerSession=%lu|err=%lu",
            (unsigned long)CurrentSessionId(), (unsigned long)g_weLastError);
        return std::string(buf);
    }

    EnterCriticalSection(&g_weCs);
    weframe::FrameInfo info;
    const bool ok = weframe::TryReadInfo(g_weHeader, info);
    const unsigned long long now = GetTickCount64();
    const unsigned long long age = info.writtenTickMs == 0
        ? 999999ull
        : (now > info.writtenTickMs ? now - info.writtenTickMs : 0ull);
    LeaveCriticalSection(&g_weCs);

    if (!ok)
    {
        sprintf_s(buf, "busy|owner=%lu/%lu|sentFrames=%lu|cap=%llu",
            (unsigned long)GetCurrentProcessId(), (unsigned long)CurrentSessionId(),
            (unsigned long)g_weSentFrames, (unsigned long long)weframe::kMaxPayloadBytes);
        return std::string(buf);
    }

    sprintf_s(buf, "ok|%ux%u|frames=%llu|age=%llu|sentFrames=%lu|writer=%lu/%lu|owner=%lu/%lu|cap=%llu|ready=%lu|err=%lu",
        (unsigned)info.width, (unsigned)info.height,
        (unsigned long long)info.frameCounter, age,
        (unsigned long)g_weSentFrames,
        (unsigned long)info.writerPid, (unsigned long)info.writerSession,
        (unsigned long)info.ownerPid, (unsigned long)info.ownerSession,
        (unsigned long long)info.payloadCapacity,
        (unsigned long)info.frameReady, (unsigned long)info.lastErrorCode);
    return std::string(buf);
}

// overlapped 的「读满 bytes」：帧包是定长头的字节流，必须读满才处理。
static bool WeReadExact(HANDLE pipe, HANDLE evt, void* dst, DWORD bytes, DWORD timeoutMs)
{
    BYTE* cursor = (BYTE*)dst;
    DWORD left = bytes;
    while (left > 0)
    {
        OVERLAPPED ov = {};
        ov.hEvent = evt;
        ResetEvent(evt);

        DWORD got = 0;
        if (!ReadFile(pipe, cursor, left, &got, &ov))
        {
            if (GetLastError() != ERROR_IO_PENDING)
                return false;
            if (WaitForSingleObject(evt, timeoutMs) != WAIT_OBJECT_0)
            {
                CancelIoEx(pipe, &ov);
                return false;
            }
            if (!GetOverlappedResult(pipe, &ov, &got, FALSE))
                return false;
        }

        if (got == 0)
            return false;   // 客户端关闭了管道

        cursor += got;
        left -= got;
    }
    return true;
}

// 把当前这一帧写进共享内存（调用方必须已持有 g_weCs）。
// 像素直接从管道读进映射区，不做二级缓冲；中途失败就撤销发布标记。
static bool WeFrameWriteLocked(HANDLE pipe, HANDLE evt, const weframe::PacketHeader& packet,
    uint32_t clientPid, uint32_t clientSession)
{
    weframe::WriterBegin(g_weHeader);

    BYTE* dst = (BYTE*)g_weHeader + weframe::kPayloadOffset;
    DWORD left = packet.payloadBytes;
    BYTE* cursor = dst;
    while (left > 0)
    {
        const DWORD chunk = left > (1u << 20) ? (1u << 20) : left;
        if (!WeReadExact(pipe, evt, cursor, chunk, 5000))
        {
            const DWORD err = GetLastError();
            g_weLastError = err;
            weframe::WriterAbort(g_weHeader, err);
            Log("weframe: 读像素失败 err=%lu（已撤销这一帧）", (unsigned long)err);
            return false;
        }
        cursor += chunk;
        left -= chunk;
    }

    weframe::WriterCommit(g_weHeader, packet.width, packet.height, packet.stride,
        packet.payloadBytes, packet.frameSeq, packet.timestampMs, clientPid, clientSession);

    g_weSentFrames++;
    g_weLastSentTick = GetTickCount64();
    return true;
}

static DWORD WINAPI WeFramePipeClientThread(LPVOID param)
{
    HANDLE pipe = (HANDLE)param;
    ULONG clientPid = 0;
    ULONG clientSession = 0;
    GetNamedPipeClientProcessId(pipe, &clientPid);
    GetNamedPipeClientSessionId(pipe, &clientSession);

    Log("weframe: 帧客户端已连接 pid=%lu session=%lu", (unsigned long)clientPid, (unsigned long)clientSession);

    HANDLE evt = CreateEventW(nullptr, TRUE, FALSE, nullptr);
    DWORD sentBefore = g_weSentFrames;
    bool rejectedLogged = false;

    while (evt && g_weHeader)
    {
        weframe::PacketHeader packet = {};
        // 包头 30 秒等不到就当客户端空闲/死了（Absentia 会自己重连）
        if (!WeReadExact(pipe, evt, &packet, (DWORD)sizeof(packet), 30000))
            break;

        const unsigned long long payload = (unsigned long long)packet.stride * packet.height;
        const bool bad =
            packet.magic != weframe::kPacketMagic || packet.version != weframe::kVersion ||
            packet.width == 0 || packet.height == 0 ||
            packet.width > weframe::kMaxWidth || packet.height > weframe::kMaxHeight ||
            packet.stride < packet.width * 4u ||
            payload != packet.payloadBytes ||
            payload > weframe::kMaxPayloadBytes;

        if (bad)
        {
            g_weLastError = ERROR_INVALID_DATA;
            if (!rejectedLogged)
            {
                rejectedLogged = true;
                Log("weframe: 拒收非法帧包 magic=0x%08X ver=%u %ux%u stride=%u bytes=%u (客户端会重连)",
                    (unsigned)packet.magic, (unsigned)packet.version, (unsigned)packet.width,
                    (unsigned)packet.height, (unsigned)packet.stride, (unsigned)packet.payloadBytes);
            }
            break;
        }

        EnterCriticalSection(&g_weCs);
        const bool ok = WeFrameWriteLocked(pipe, evt, packet, (uint32_t)clientPid, (uint32_t)clientSession);
        LeaveCriticalSection(&g_weCs);

        if (!ok)
            break;
    }

    if (evt) CloseHandle(evt);

    if (g_weHeader && g_weSentFrames == sentBefore)
        Log("weframe: 帧客户端断开，未发布任何帧 pid=%lu", (unsigned long)clientPid);
    else
        Log("weframe: 帧客户端断开 pid=%lu，本次连接发布 %lu 帧，累计 %lu 帧",
            (unsigned long)clientPid, (unsigned long)(g_weSentFrames - sentBefore),
            (unsigned long)g_weSentFrames);

    DisconnectNamedPipe(pipe);
    CloseHandle(pipe);
    return 0;
}

static DWORD WINAPI WeFramePipeThread(LPVOID)
{
    PSECURITY_DESCRIPTOR sd = nullptr;
    SECURITY_ATTRIBUTES sa = { sizeof(sa), nullptr, FALSE };
    // 客户端是用户会话里的 Absentia：SYSTEM / 管理员 / 交互用户都能连（与状态管道同一套 SDDL）
    if (ConvertStringSecurityDescriptorToSecurityDescriptorW(
        L"D:(A;;FA;;;SY)(A;;FA;;;BA)(A;;FA;;;IU)", SDDL_REVISION_1, &sd, nullptr))
    {
        sa.lpSecurityDescriptor = sd;
    }

    const std::wstring pipeName = weframe::PipePath();
    Log("weframe: 帧管道服务端启动 name=%ls mapping=%ls",
        pipeName.c_str(), weframe::MappingName().c_str());

    while (true)
    {
        HANDLE pipe = CreateNamedPipeW(pipeName.c_str(),
            PIPE_ACCESS_INBOUND | FILE_FLAG_OVERLAPPED,
            PIPE_TYPE_BYTE | PIPE_READMODE_BYTE | PIPE_WAIT,
            PIPE_UNLIMITED_INSTANCES,
            1u << 20,   // 出缓冲（不用）
            1u << 20,   // 入缓冲：一次最多吞 1MB，像素按块读
            5000, &sa);

        if (pipe == INVALID_HANDLE_VALUE)
        {
            Log("weframe: CreateNamedPipe 失败 err=%lu", (unsigned long)GetLastError());
            Sleep(1000);
            continue;
        }

        // overlapped 管道：ConnectNamedPipe 返回 TRUE / ERROR_PIPE_CONNECTED / 挂起后完成都算连上
        OVERLAPPED ov = {};
        ov.hEvent = CreateEventW(nullptr, TRUE, FALSE, nullptr);
        BOOL connected = ConnectNamedPipe(pipe, &ov);
        if (!connected)
        {
            const DWORD err = GetLastError();
            if (err == ERROR_PIPE_CONNECTED)
            {
                connected = TRUE;
            }
            else if (err == ERROR_IO_PENDING)
            {
                if (WaitForSingleObject(ov.hEvent, INFINITE) == WAIT_OBJECT_0)
                {
                    DWORD dummy = 0;
                    connected = GetOverlappedResult(pipe, &ov, &dummy, FALSE) ? TRUE : FALSE;
                }
            }
        }
        if (ov.hEvent) CloseHandle(ov.hEvent);

        if (!connected)
        {
            CloseHandle(pipe);
            continue;
        }

        HANDLE t = CreateThread(nullptr, 0, WeFramePipeClientThread, pipe, 0, nullptr);
        if (t) CloseHandle(t);
        else { DisconnectNamedPipe(pipe); CloseHandle(pipe); }
    }

    if (sd) LocalFree(sd);
    return 0;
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
        else if (parts[0] == "WEFRAME")
        {
            // 免装/免提权的自检入口：服务（session 0，SYSTEM）自己报告它那块 Global 共享内存
            // 里现在有什么。返回 ok|宽x高|frames|age|writer=pid/session|owner=pid/session|cap|err
            reply = WeFrameStatusLine();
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
        HANDLE pipe = CreateNamedPipeW(g_statePipe.c_str(), PIPE_ACCESS_DUPLEX,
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

static bool g_serviceMode = false;   // true = 由 SCM 拉起；false = 手动调试运行

static DWORD WINAPI RunServiceBody(LPVOID)
{
    InitializeCriticalSection(&g.cs);
    g_statePipe = weframe::StatePipePath();
    Log("supervisor service body start (pid=%lu session=%lu statePipe=%ls standalone=%d)",
        (unsigned long)GetCurrentProcessId(), (unsigned long)CurrentSessionId(),
        g_statePipe.c_str(), g_serviceMode ? 0 : 1);

    // WE 帧中转：先把 Global 共享内存建出来，再开帧管道（顺序反了会让第一帧找不到映射）
    CreateWeFrameChannel();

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

    HANDLE framePipeThread = CreateThread(nullptr, 0, WeFramePipeThread, nullptr, 0, nullptr);
    if (framePipeThread) CloseHandle(framePipeThread);

    // 手动调试运行（不是 SCM 拉起）时不跑锁屏监视：它会按进程名杀 Overlay.exe，
    // 开发机上正拿着同一个 exe 跑探针时会被误杀。
    if (g_serviceMode)
    {
        HANDLE watchThread = CreateThread(nullptr, 0, WatchThread, nullptr, 0, nullptr);
        if (watchThread) CloseHandle(watchThread);
    }
    else
    {
        Log("standalone: 跳过锁屏监视线程（只做管道 / 共享内存）");
    }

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
    g_serviceMode = true;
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
