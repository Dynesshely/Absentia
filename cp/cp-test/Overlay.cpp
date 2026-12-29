// Overlay.exe —— 在 WinSta0\Winlogon 桌面上全屏显示，并实时查询 supervisor 状态
//
// 绘制不再硬编码坐标：布局来自 settings.json 的 lockScreen 段，与 WPF 遮罩共用同一份
// 模型（src/Absentia.Core/LockScreenLayout.cs 定义模型，src/Absentia.App/OverlayWindow.xaml 按模型渲染）。
// 读不到配置时退回 DefaultLayout()——与 LockScreenLayout.Default() 等价，绝不会白屏。
//
// 只换了「读配置」与「绘制」两块；窗口创建、键盘钩子、PokeLogonUI、z-order 压制、
// 定时刷新、状态管道、截图全部保持原样。
//
// 背景组件新增 transparent 模式（2026-12-13）：不画背景，窗口改成 per-pixel alpha 的
// 分层窗口（WS_EX_LAYERED + UpdateLayeredWindow），让下面的 LogonUI 原样透上来 ——
// 包括 Wallpaper Engine 自己画的动态锁屏壁纸。实现见「透明模式：per-pixel alpha 分层窗口」一节。
// MSVC 14.44（v143）的 ammintrin.h 把 __rmpadjust 声明成 4 个参数（实际是 5 个），
// 于是任何 include <string> 的 TU 在解析这个**系统头**时都会收到 C4392。实测 HEAD 版本
// 用同一套工具链也会报（与被改动的代码无关），而这个模块从不调用 __rmpadjust，
// 所以在这里局部抑制，保持"编译 0 warning"。用 14.52 及以上工具链时这条自然不会触发。
#pragma warning(disable : 4392)

#define NOMINMAX
#include <windows.h>
// GDI+ 只用来画 Hint 卡片的抗锯齿圆角（Gdiplus::GraphicsPath + SmoothingModeAntiAlias）。
// 它是 Windows 自带组件，静态链 gdiplus.lib 即可，没有额外的运行时依赖。
// 必须排在 windows.h 之后。
#include <gdiplus.h>
#include <cstdio>
#include <cstring>
#include <cstdarg>
#include <cmath>
#include <clocale>
#include <cwctype>
#include <cstdlib>
#include <string>
#include <vector>
#include "../third_party/nlohmann/json.hpp"
#include "WeFrameShared.h"
#include "InputGateShared.h"
#include "LogRotate.h"

// 在场状态管道：默认 \\.\pipe\AbsentiaState，测试实例可用 ABSENTIA_STATE_PIPE 覆盖
// （与 WeFrameShared.h 的 weframe::StatePipePath() 同一套规则，方便自检时避开真服务）。
static const std::wstring g_statePipePath = weframe::StatePipePath();

static void Log(const char* fmt, ...);
static void MaybeReportDeferredShown();

// ---- GDI+ 生命周期 ---------------------------------------------------------
// GDI 的 RoundRect 是整数像素填充，圆角处没有任何覆盖率混合，四个角只能是台阶；
// GDI+ 的路径渲染自带覆盖率抗锯齿，正好用来做「WPF Border CornerRadius」那种圆角。
static ULONG_PTR g_gdiplusToken = 0;
static bool g_gdiplusReady = false;

static bool InitGdiplus()
{
    Gdiplus::GdiplusStartupInput input;
    input.GdiplusVersion = 1;
    input.DebugEventCallback = nullptr;
    input.SuppressBackgroundThread = FALSE;
    input.SuppressExternalCodecs = TRUE;   // 只画矢量形状，不需要图像编解码器
    g_gdiplusReady =
        Gdiplus::GdiplusStartup(&g_gdiplusToken, &input, nullptr) == Gdiplus::Ok;
    return g_gdiplusReady;
}

// 接管进程生命周期：wWinMain 里有多条 return，靠析构保证 GdiplusShutdown 一定被调用
struct GdiplusLifetime
{
    bool ready = false;

    GdiplusLifetime() { ready = InitGdiplus(); }

    ~GdiplusLifetime()
    {
        if (ready && g_gdiplusToken)
            Gdiplus::GdiplusShutdown(g_gdiplusToken);
        g_gdiplusReady = false;
    }
};

static HWND g_hwnd = nullptr;
static int g_escapeIdx = 0;
static bool g_held[256] = {};
// 默认 escape 序列：右Shift 右Shift Esc Esc Esc
static const int g_escapeSeq[] = { VK_RSHIFT, VK_RSHIFT, VK_ESCAPE, VK_ESCAPE, VK_ESCAPE };
static const int g_escapeLen = 5;

// 钩子回调里绝不能做任何可能阻塞的事：WH_KEYBOARD_LL 的回调一旦超过
// LowLevelHooksTimeout（默认 300ms；Win7 起超时就把钩子从链上静默摘掉，不通知进程），
// 进程会保留"钩子已装"的错觉却再也不收到按键 —— 现象就是"按多少次都没反应/要多按几轮"。
// 所以匹配成功后只做两件不阻塞的事：置标志 + PostMessage；写日志、恢复 LogonUI、
// 关窗口全部挪到主循环的消息泵里（见下面的 WM_APP_ESCAPE_MATCHED 分支）。
static const UINT WM_APP_ESCAPE_MATCHED = WM_APP + 1;
static volatile LONG g_escapeMatched = 0;

// ---- 「overlay 已经能接住点击」的到达信号 ----------------------------------
// 点击会落到最前面那个窗口：LogonUI 在前面就落到它身上（它借此切到凭据界面），
// overlay 在前面就落到 overlay 身上。所以 overlay 自己收到 WM_LBUTTONDOWN 就是
// 「它已经在最前」的直接证据。真实点击与我们自己合成的点击一样算 —— 进入 overlay
// 的点击循环正是靠 overlay 自己"吃到"一次点击来收敛的。
// WndProc 里只置这个标志，不做任何耗时操作（钩子 / 重绘约定）。
static volatile LONG g_overlayReceivedClick = 0;

static bool OverlayReceivedClick()
{
    return InterlockedCompareExchange(&g_overlayReceivedClick, 0, 0) != 0;
}

// ---- 单实例保护 ------------------------------------------------------------
// 一个会话只允许一个 overlay。历史上服务的 WatchThread 与 WTS_SESSION_LOCK 两条拉起
// 路径没有互斥（supervisor.log 同一秒两条 "overlay launcher started"），两个进程各装
// 一个 WH_KEYBOARD_LL 互相吞键，escape 序列要按好几轮才能把两个都关掉。
// 命名互斥量是最后一道兜底：Local\ 命名空间带会话前缀，同会话的两个实例必然撞上。
static HANDLE g_instanceMutex = nullptr;

static void RestoreLogonUI();
static void RestoreLogonUIForCrash();
static void ForceForeground(HWND hwnd);

// ---- z-order 观测：最近一次相关 Win32 调用的返回值 -------------------------------
// GetLastError 只有紧跟调用时才有效，所以每次调用后立刻把 (ok, err) 存下来。
// 这些只用于 zorder-lost / still-lost / zorder-recovered 快照，不改变任何行为。
struct Win32CallResult
{
    bool called = false;
    BOOL ok = FALSE;
    DWORD err = 0;
    ULONGLONG at = 0;
};

static Win32CallResult MakeCallResult(BOOL ok)
{
    Win32CallResult r;
    r.called = true;
    r.ok = ok;
    r.err = GetLastError();   // 调用前已 SetLastError(0)
    r.at = GetTickCount64();
    return r;
}

// 统一入口：调用前清 last-error，调用后立刻取错误码。
template <typename Fn>
static Win32CallResult CallWin32(Fn&& fn)
{
    SetLastError(0);
    return MakeCallResult(fn());
}

static Win32CallResult g_lastOverlaySetPos;     // 对 overlay 本身 SetWindowPos 的最后结果
static Win32CallResult g_lastBlockerSetPos;     // 把遮挡窗口压到 overlay 下面的最后结果
static Win32CallResult g_lastAttachThreadInput;
static Win32CallResult g_lastSetForeground;
static Win32CallResult g_lastBringWindowToTop;
static Win32CallResult g_lastSetFocus;
static Win32CallResult g_lastDetachThreadInput;
static ULONGLONG g_lastPokeSentAt = 0;          // 上次把合成点击交出去的时刻（0 = 还没点过）
static ULONGLONG g_overlayStartTick = 0;        // wWinMain 入口赋值，快照里的 t= 用

// ---- HidPoke（HIDMaestro 虚拟鼠标）-------------------------------------------------
// 安全桌面上，用户真实交互之前的 SendInput 会被系统丢弃（UIPI + 安全桌面门控）。
// HIDMaestro 的虚拟鼠标是真正的 HID 设备，注入走的是硬件输入栈，不受这条门控约束。
// HidPoke.exe 是同目录下的独立小工具：手动 `click` 是一次性点击；Overlay 用
// `serve --pipe=<name>` 常驻会话，每个 episode 只 CreateController 一次。
static bool FindHidPoke(std::wstring& outPath)
{
    wchar_t self[MAX_PATH] = {};
    if (!GetModuleFileNameW(nullptr, self, MAX_PATH))
        return false;

    std::wstring dir(self);
    const size_t slash = dir.find_last_of(L'\\');
    if (slash == std::wstring::npos)
        return false;
    dir.resize(slash + 1);

    const std::wstring candidates[] = {
        dir + L"HidPoke.exe",
        dir + L"..\\HidPoke\\HidPoke.exe",
    };

    for (const auto& c : candidates)
    {
        const DWORD attr = GetFileAttributesW(c.c_str());
        if (attr != INVALID_FILE_ATTRIBUTES && !(attr & FILE_ATTRIBUTE_DIRECTORY))
        {
            outPath = c;
            return true;
        }
    }
    return false;
}

// ---- InputGate：锁屏输入许可 ------------------------------------------------
//
// 由 SupervisorSvc 独占写 lease；Overlay 只在 lease 非 0 时允许点击，并把自己
// “正在点 / 上次点完”的遥测写回同一页。HidPoke 通过 --lease 再复核一次。
// 页面打不开时默认拒绝点击（安全优先）；开发自检可显式设
// ABSENTIA_ALLOW_UNMANAGED_POKE=1 恢复旧的“无闸门”点击。
static HANDLE g_gateMapping = nullptr;
static absentia::gate::Page* g_gatePage = nullptr;
static bool g_gateOpenFailedLogged = false;
static volatile LONG g_pokeBusy = 0;

static bool EnvFlag(const wchar_t* name)
{
    wchar_t buf[16] = {};
    const DWORD n = GetEnvironmentVariableW(name, buf, 16);
    return n == 1 && buf[0] == L'1';
}

static bool OpenInputGate()
{
    if (g_gatePage)
        return true;

    const std::wstring name = absentia::gate::MappingName();
    g_gateMapping = OpenFileMappingW(FILE_MAP_ALL_ACCESS, FALSE, name.c_str());
    if (!g_gateMapping)
    {
        if (!g_gateOpenFailedLogged)
        {
            g_gateOpenFailedLogged = true;
            Log("input-gate: OpenFileMappingW(%ls) 失败 err=%lu；默认拒绝点击"
                "（调试可设 ABSENTIA_ALLOW_UNMANAGED_POKE=1）",
                name.c_str(), (unsigned long)GetLastError());
        }
        return false;
    }

    void* view = MapViewOfFile(g_gateMapping, FILE_MAP_ALL_ACCESS, 0, 0, absentia::gate::kPageSize);
    if (!view)
    {
        Log("input-gate: MapViewOfFile 失败 err=%lu", (unsigned long)GetLastError());
        CloseHandle(g_gateMapping);
        g_gateMapping = nullptr;
        return false;
    }

    g_gatePage = (absentia::gate::Page*)view;
    if (g_gatePage->magic != absentia::gate::kMagic || g_gatePage->version != absentia::gate::kVersion)
    {
        Log("input-gate: 页头不匹配 magic=0x%08X version=%u，拒绝使用",
            (unsigned)g_gatePage->magic, (unsigned)g_gatePage->version);
        UnmapViewOfFile(g_gatePage);
        g_gatePage = nullptr;
        CloseHandle(g_gateMapping);
        g_gateMapping = nullptr;
        return false;
    }

    InterlockedExchange((volatile LONG*)&g_gatePage->overlayPid, (LONG)GetCurrentProcessId());
    Log("input-gate: 映射就绪 name=%ls lease=0x%016llX phase=%u",
        name.c_str(), (unsigned long long)g_gatePage->lease, (unsigned)g_gatePage->phase);
    return true;
}

static bool PokeAllowed()
{
    if (OpenInputGate())
        return absentia::gate::ReadLease(g_gatePage) != 0;
    return EnvFlag(L"ABSENTIA_ALLOW_UNMANAGED_POKE");
}

// 先写“在途”，再复核 lease。服务的解锁 barrier 先置 lease=0，再读 inFlight：
//   * Overlay 在 lease 置 0 前写了 inFlight → 服务会等它归零；
//   * Overlay 在 lease 置 0 后才写 inFlight → 复核看到 0，撤销且不点。
static bool MarkPokeBegin(uint64_t lease)
{
    if (!g_gatePage || lease == 0)
        return false;

    InterlockedExchange64((volatile LONG64*)&g_gatePage->inFlightLease, (LONG64)lease);
    MemoryBarrier();

    if (absentia::gate::ReadLease(g_gatePage) != lease)
    {
        InterlockedExchange64((volatile LONG64*)&g_gatePage->inFlightLease, 0);
        return false;
    }
    return true;
}

static void MarkPokeEnd()
{
    if (!g_gatePage)
        return;

    InterlockedExchange64((volatile LONG64*)&g_gatePage->lastClickEndTick, (LONG64)GetTickCount64());
    MemoryBarrier();
    InterlockedExchange64((volatile LONG64*)&g_gatePage->inFlightLease, 0);
    InterlockedIncrement64((volatile LONG64*)&g_gatePage->clickCount);
}

static HANDLE CreatePokeJob()
{
    HANDLE job = CreateJobObjectW(nullptr, nullptr);
    if (!job)
        return nullptr;

    JOBOBJECT_EXTENDED_LIMIT_INFORMATION info = {};
    info.BasicLimitInformation.LimitFlags = JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE;
    if (!SetInformationJobObject(job, JobObjectExtendedLimitInformation, &info, sizeof(info)))
    {
        Log("HidPoke: 设置 KILL_ON_JOB_CLOSE 失败 err=%lu（仍会在超时/撤销时 TerminateProcess）",
            (unsigned long)GetLastError());
    }
    return job;
}

// PipeWrite / PipeRead 定义在后面（状态管道用）；常驻 HidPoke 会话也复用它们。
static bool PipeWrite(HANDLE pipe, HANDLE evt, const void* data, DWORD bytes, DWORD timeoutMs);
static bool PipeRead(HANDLE pipe, HANDLE evt, void* data, DWORD bytes, DWORD* got, DWORD timeoutMs);

// 常驻 HidPoke：一个锁屏 episode 只 CreateController 一次，repoke 复用同一个虚拟鼠标。
// 以前每次点击都起一个新进程，2 小时里做了 174 次 CreateController/Dispose，并曾在
// 强杀后的下一次 CreateController 触发内核 0x139。常驻会话大幅减少 PnP 设备属性写入。
static HANDLE g_hidPokeJob = nullptr;
static HANDLE g_hidPokeProc = nullptr;
static HANDLE g_hidPokePipe = INVALID_HANDLE_VALUE;
static HANDLE g_hidPokeEvt = nullptr;
static std::string g_hidPokeReadBuf;
static unsigned long long g_hidPokeSessionSeq = 0;

// 结束时先发 EXIT，让 HidPoke 正常 Dispose 虚拟设备；只有超时才 TerminateJobObject。
static void ShutdownHidPokeSession(bool graceful)
{
    if (g_hidPokePipe != INVALID_HANDLE_VALUE)
    {
        if (graceful && g_hidPokeEvt)
        {
            const char* exitCmd = "EXIT\n";
            PipeWrite(g_hidPokePipe, g_hidPokeEvt, exitCmd, (DWORD)strlen(exitCmd), 200);
        }
        CancelIoEx(g_hidPokePipe, nullptr);
        CloseHandle(g_hidPokePipe);
        g_hidPokePipe = INVALID_HANDLE_VALUE;
    }

    if (g_hidPokeProc)
    {
        if (graceful)
        {
            const DWORD w = WaitForSingleObject(g_hidPokeProc, 800);
            if (w == WAIT_TIMEOUT)
            {
                Log("HidPoke: serve 退出超时，终止子进程");
                if (g_hidPokeJob) TerminateJobObject(g_hidPokeJob, 0);
                TerminateProcess(g_hidPokeProc, 0);
                WaitForSingleObject(g_hidPokeProc, 200);
            }
        }
        else
        {
            if (g_hidPokeJob) TerminateJobObject(g_hidPokeJob, 0);
            TerminateProcess(g_hidPokeProc, 0);
            WaitForSingleObject(g_hidPokeProc, 200);
        }
        CloseHandle(g_hidPokeProc);
        g_hidPokeProc = nullptr;
    }
    if (g_hidPokeJob) { CloseHandle(g_hidPokeJob); g_hidPokeJob = nullptr; }
    if (g_hidPokeEvt) { CloseHandle(g_hidPokeEvt); g_hidPokeEvt = nullptr; }
    g_hidPokeReadBuf.clear();
}

// 从常驻 HidPoke 的命名管道读一行；超时/对端退出返回 false。只在有字节可读时发起
// overlapped ReadFile，主循环不会卡在无数据的同步读上。
static bool WaitHidPokeLine(std::string& line, ULONGLONG deadline)
{
    for (;;)
    {
        const size_t nl = g_hidPokeReadBuf.find('\n');
        if (nl != std::string::npos)
        {
            line = g_hidPokeReadBuf.substr(0, nl);
            g_hidPokeReadBuf.erase(0, nl + 1);
            while (!line.empty() && (line.back() == '\r' || line.back() == ' ' || line.back() == '\t'))
                line.pop_back();
            return true;
        }

        const ULONGLONG now = GetTickCount64();
        if (now >= deadline) return false;

        DWORD avail = 0;
        if (!PeekNamedPipe(g_hidPokePipe, nullptr, 0, nullptr, &avail, nullptr))
            return false;
        if (avail == 0)
        {
            if (g_hidPokeProc && WaitForSingleObject(g_hidPokeProc, 0) == WAIT_OBJECT_0)
                return false;
            Sleep(10);
            continue;
        }

        char buf[512];
        const DWORD want = avail < sizeof(buf) ? avail : (DWORD)sizeof(buf);
        DWORD got = 0;
        const ULONGLONG remain = deadline - now;
        const DWORD readBudget = remain > 200 ? 200 : (DWORD)remain;
        if (!PipeRead(g_hidPokePipe, g_hidPokeEvt, buf, want, &got, readBudget) || got == 0)
            return false;
        g_hidPokeReadBuf.append(buf, got);
    }
}

// 确保常驻 HidPoke 已连接且已创建好虚拟鼠标（READY）。deadline 含首次 CreateController 时间。
static bool EnsureHidPokeSession(ULONGLONG deadline)
{
    if (g_hidPokeProc && g_hidPokePipe != INVALID_HANDLE_VALUE)
    {
        if (WaitForSingleObject(g_hidPokeProc, 0) == WAIT_TIMEOUT)
            return true;
        Log("HidPoke: serve 已退出，重新创建");
        ShutdownHidPokeSession(false);
    }
    else if (g_hidPokeProc || g_hidPokePipe != INVALID_HANDLE_VALUE)
    {
        ShutdownHidPokeSession(false);
    }

    if (GetTickCount64() >= deadline) return false;

    std::wstring exe;
    if (!FindHidPoke(exe))
    {
        Log("HidPoke: not found, fallback to SendInput");
        return false;
    }

    wchar_t pipeName[96] = {};
    swprintf_s(pipeName, L"AbsentiaHidPoke.%lu.%llu",
        (unsigned long)GetCurrentProcessId(), ++g_hidPokeSessionSeq);
    const std::wstring pipePath = L"\\\\.\\pipe\\" + std::wstring(pipeName);
    std::wstring cmd = L"\"" + exe + L"\" serve --pipe=" + pipeName;

    STARTUPINFOW si = { sizeof(si) };
    si.dwFlags = STARTF_USESHOWWINDOW;
    si.wShowWindow = SW_HIDE;
    PROCESS_INFORMATION pi = {};
    HANDLE job = CreatePokeJob();
    if (!CreateProcessW(nullptr, cmd.data(), nullptr, nullptr, FALSE,
            CREATE_NO_WINDOW | CREATE_SUSPENDED, nullptr, nullptr, &si, &pi))
    {
        Log("HidPoke: serve CreateProcess failed %lu", GetLastError());
        if (job) CloseHandle(job);
        return false;
    }
    if (job && !AssignProcessToJobObject(job, pi.hProcess))
    {
        Log("HidPoke: serve AssignProcessToJobObject 失败 err=%lu", (unsigned long)GetLastError());
    }
    if (ResumeThread(pi.hThread) == (DWORD)-1)
    {
        Log("HidPoke: serve ResumeThread failed %lu", GetLastError());
        if (job) TerminateJobObject(job, 1);
        TerminateProcess(pi.hProcess, 1);
        CloseHandle(pi.hThread);
        CloseHandle(pi.hProcess);
        if (job) CloseHandle(job);
        return false;
    }
    CloseHandle(pi.hThread);

    g_hidPokeProc = pi.hProcess;
    g_hidPokeJob = job;
    g_hidPokeEvt = CreateEventW(nullptr, TRUE, FALSE, nullptr);
    if (!g_hidPokeEvt)
    {
        Log("HidPoke: serve CreateEvent failed %lu", GetLastError());
        ShutdownHidPokeSession(false);
        return false;
    }
    g_hidPokeReadBuf.clear();

    HANDLE pipe = INVALID_HANDLE_VALUE;
    while (GetTickCount64() < deadline)
    {
        pipe = CreateFileW(pipePath.c_str(), GENERIC_READ | GENERIC_WRITE, 0, nullptr,
            OPEN_EXISTING, FILE_FLAG_OVERLAPPED, nullptr);
        if (pipe != INVALID_HANDLE_VALUE)
            break;

        const DWORD err = GetLastError();
        if (WaitForSingleObject(g_hidPokeProc, 0) == WAIT_OBJECT_0)
        {
            DWORD code = (DWORD)-1;
            GetExitCodeProcess(g_hidPokeProc, &code);
            Log("HidPoke: serve 启动即退出 code=%lu", (unsigned long)code);
            ShutdownHidPokeSession(false);
            return false;
        }
        if (err == ERROR_PIPE_BUSY)
        {
            const ULONGLONG now = GetTickCount64();
            if (now >= deadline) break;
            WaitNamedPipeW(pipePath.c_str(), (DWORD)((deadline - now) < 200 ? deadline - now : 200));
        }
        else
        {
            Sleep(10);
        }
    }
    if (pipe == INVALID_HANDLE_VALUE)
    {
        Log("HidPoke: serve pipe 连接超时");
        ShutdownHidPokeSession(false);
        return false;
    }
    g_hidPokePipe = pipe;

    std::string ready;
    if (!WaitHidPokeLine(ready, deadline) || ready != "READY")
    {
        Log("HidPoke: serve READY 等待失败 (%s)", ready.c_str());
        ShutdownHidPokeSession(false);
        return false;
    }
    Log("HidPoke: serve ready pid=%lu pipe=%ls",
        (unsigned long)GetProcessId(g_hidPokeProc), pipeName);
    return true;
}

static bool SendHidPokeCommand(uint64_t lease, int timeoutMs)
{
    const ULONGLONG start = GetTickCount64();
    const ULONGLONG deadline = start + (ULONGLONG)(timeoutMs > 0 ? timeoutMs : 0);

    if (!EnsureHidPokeSession(deadline))
    {
        Log("HidPoke: serve unavailable");
        return false;
    }

    char cmd[96] = {};
    if (lease != 0)
        sprintf_s(cmd, "CLICK 0x%016llX\n", (unsigned long long)lease);
    else
        strcpy_s(cmd, "CLICK\n");

    const ULONGLONG now = GetTickCount64();
    if (now >= deadline)
    {
        Log("HidPoke: serve 无剩余时间发送点击");
        return false;
    }
    const ULONGLONG remain = deadline - now;
    const DWORD writeBudget = remain < 500 ? (DWORD)remain : 500;
    if (!PipeWrite(g_hidPokePipe, g_hidPokeEvt, cmd, (DWORD)strlen(cmd), writeBudget))
    {
        Log("HidPoke: serve write failed err=%lu", GetLastError());
        ShutdownHidPokeSession(false);
        return false;
    }

    std::string line;
    if (!WaitHidPokeLine(line, deadline))
    {
        Log("HidPoke: serve reply timeout/exit lease=0x%016llX elapsed=%llums",
            (unsigned long long)lease, (unsigned long long)(GetTickCount64() - start));
        ShutdownHidPokeSession(false);
        return false;
    }
    if (line == "OK")
    {
        Log("HidPoke: serve click ok lease=0x%016llX elapsed=%llums",
            (unsigned long long)lease, (unsigned long long)(GetTickCount64() - start));
        return true;
    }
    Log("HidPoke: serve reply=%s lease=0x%016llX elapsed=%llums", line.c_str(),
        (unsigned long long)lease, (unsigned long long)(GetTickCount64() - start));
    return false;
}

static bool PokeWithHidPoke(uint64_t lease, int timeoutMs)
{
    std::wstring exe;
    if (!FindHidPoke(exe))
    {
        Log("HidPoke: not found, fallback to SendInput");
        return false;
    }
    return SendHidPokeCommand(lease, timeoutMs);
}
// 送出一次点击：优先走 HidPoke（虚拟 HID 鼠标，内核输入栈级别），不可用时回退 SendInput。
// 首次点击与「进入 overlay 的点击循环」共用这一条路径，两者只差 HidPoke 的超时。
// 返回值 = 至少有一条路径把点击交出去了（不一定保证它真的落在目标窗口上）。
static bool SendPokeClickOnce(int hidPokeTimeoutMs)
{
    if (!PokeAllowed())
    {
        Log("poke: input-gate 已关闭，跳过点击");
        return false;
    }

    if (InterlockedExchange(&g_pokeBusy, 1) != 0)
    {
        Log("poke: 上一击尚未结束，跳过");
        return false;
    }

    uint64_t lease = (g_gatePage != nullptr) ? absentia::gate::ReadLease(g_gatePage) : 0;
    if (g_gatePage != nullptr && !MarkPokeBegin(lease))
    {
        InterlockedExchange(&g_pokeBusy, 0);
        Log("poke: 写入 inFlight 后复核失败，授权已撤销，跳过");
        return false;
    }

    bool sent = false;
    if (PokeWithHidPoke(lease, hidPokeTimeoutMs))
    {
        Log("poke: virtual HID click sent via HidPoke");
        g_lastPokeSentAt = GetTickCount64();
        sent = true;
    }
    else if (PokeAllowed())
    {
        // 驱动不可用时才回退；但回退同样必须在闸门仍开时进行。
        Log("poke: HidPoke unavailable, fallback to SendInput");
        SetCursorPos(GetSystemMetrics(SM_CXSCREEN) / 2, GetSystemMetrics(SM_CYSCREEN) / 2);
        INPUT down = {};
        down.type = INPUT_MOUSE;
        down.mi.dwFlags = MOUSEEVENTF_LEFTDOWN;
        SendInput(1, &down, sizeof(INPUT));
        Sleep(60);
        INPUT up = {};
        up.type = INPUT_MOUSE;
        up.mi.dwFlags = MOUSEEVENTF_LEFTUP;
        SendInput(1, &up, sizeof(INPUT));
        g_lastPokeSentAt = GetTickCount64();
        sent = true;
    }
    else
    {
        Log("poke: HidPoke 失败且授权已撤销，不回退 SendInput");
    }

    MarkPokeEnd();
    InterlockedExchange(&g_pokeBusy, 0);
    MaybeReportDeferredShown();
    return sent;
}

// 当前 supervisor 报的在场状态；定义提前到点击路径之前，PokeLogonUI 也要用它判断
// 「主人已经到场 → 不再补点」。
static char g_state[64] = "unknown";

// 用户明确授权：用一次点击让 LogonUI 从「锁屏第一屏」切到凭据界面。
// 实测点一下之后 overlay 就能稳定显示，所以这里把它自动化。
//
// 返回值 = 这一次真的把点击送出去了（调用方据此决定要不要等 LogonUI 切换完）。
static bool PokeLogonUI()
{
    // 刚锁屏那一瞬间 LogonUI 可能还没建出窗口，直接回退 SendInput 会因为
    // 安全桌面的输入门控而无效，还会让我们提前显示、造成"闪一下 overlay"。
    // 所以先等 LogonUI 出现（最多 6 秒）。
    HWND logonUi = nullptr;
    for (int i = 0; i < 60; ++i)
    {
        // 闸门可能因为「用户已经抬头、CP 准备解锁」而在这 6 秒里关闭。
        // 一旦关闭就立刻放弃，绝不把等待结束后的那一下补点到桌面上。
        if (!PokeAllowed() || strcmp(g_state, "present") == 0)
        {
            Log("PokeLogonUI: 闸门已关闭/主人已到场，放弃点击（i=%d state=%s）", i, g_state);
            return false;
        }
        logonUi = FindWindowW(L"LogonUI Logon Window", nullptr);
        if (logonUi) break;
        Sleep(100);
    }

    if (!logonUi)
    {
        Log("PokeLogonUI: LogonUI never appeared");
        return false;
    }

    Log("PokeLogonUI: LogonUI ready hwnd=%p, sending click", logonUi);
    return SendPokeClickOnce(15000);
}

// 独立桌面：overlay 跑在这里，LogonUI 在 Winlogon 桌面上完全不可见，
// 也就不存在「它抢焦点」的问题。
static HDESK g_winlogonDesk = nullptr;
static HDESK g_lockDesk = nullptr;

static bool EnterLockDesktop()
{
    g_winlogonDesk = GetThreadDesktop(GetCurrentThreadId());

    g_lockDesk = CreateDesktopW(L"AbsentiaLock", nullptr, nullptr, 0, GENERIC_ALL, nullptr);
    if (!g_lockDesk)
    {
        Log("CreateDesktop failed %lu", GetLastError());
        return false;
    }

    if (!SetThreadDesktop(g_lockDesk))
    {
        Log("SetThreadDesktop failed %lu", GetLastError());
        return false;
    }

    if (!SwitchDesktop(g_lockDesk))
    {
        Log("SwitchDesktop failed %lu", GetLastError());
        return false;
    }

    Log("entered lock desktop");
    return true;
}

static void LeaveLockDesktop()
{
    if (g_winlogonDesk)
    {
        SwitchDesktop(g_winlogonDesk);
        SetThreadDesktop(g_winlogonDesk);
        Log("left lock desktop");
    }
}

// 单纯 SetForegroundWindow 会被系统拒绝（前台锁定）。
// AttachThreadInput 把我们的输入队列挂到前台线程上，之后抢前台才会生效。
// 每个调用的返回值与 GetLastError 都存进 g_last...：zorder 快照靠它们回答
// 「到底是 z-order 输了、前台被拒了，还是切了桌面」。
static void ForceForeground(HWND hwnd)
{
    if (!hwnd) return;
    if (GetForegroundWindow() == hwnd) return;

    const HWND fg = GetForegroundWindow();
    const DWORD fgThread = fg ? GetWindowThreadProcessId(fg, nullptr) : 0;
    const DWORD myThread = GetCurrentThreadId();

    if (fgThread != 0 && fgThread != myThread)
    {
        g_lastAttachThreadInput = CallWin32([&]() { return AttachThreadInput(myThread, fgThread, TRUE); });
        g_lastSetForeground = CallWin32([&]() { return SetForegroundWindow(hwnd); });
        g_lastBringWindowToTop = CallWin32([&]() { return BringWindowToTop(hwnd); });
        g_lastSetFocus = CallWin32([&]() { return SetFocus(hwnd) != nullptr; });
        g_lastDetachThreadInput = CallWin32([&]() { return AttachThreadInput(myThread, fgThread, FALSE); });
    }
    else
    {
        g_lastAttachThreadInput = Win32CallResult{};
        g_lastDetachThreadInput = Win32CallResult{};
        g_lastSetForeground = CallWin32([&]() { return SetForegroundWindow(hwnd); });
        g_lastBringWindowToTop = CallWin32([&]() { return BringWindowToTop(hwnd); });
        g_lastSetFocus = CallWin32([&]() { return SetFocus(hwnd) != nullptr; });
    }
    Log("force foreground: fg=%d", (int)(GetForegroundWindow() == hwnd));
}

static LRESULT CALLBACK LowLevelKeyboardProc(int nCode, WPARAM wParam, LPARAM lParam)
{
    if (nCode == HC_ACTION)
    {
        auto* k = (KBDLLHOOKSTRUCT*)lParam;
        const bool down = (wParam == WM_KEYDOWN || wParam == WM_SYSKEYDOWN);
        const UINT vk = k->vkCode & 0xFF;

        if (down)
        {
            if (!g_held[vk])
            {
                g_held[vk] = true;
                if ((int)vk == g_escapeSeq[g_escapeIdx])
                {
                    g_escapeIdx++;
                    if (g_escapeIdx >= g_escapeLen)
                    {
                        // 这里只记账 + 投递：不写文件、不碰窗口/桌面，回调必须在微秒级返回
                        g_escapeIdx = 0;
                        if (InterlockedExchange(&g_escapeMatched, 1) == 0 && g_hwnd)
                            PostMessageW(g_hwnd, WM_APP_ESCAPE_MATCHED, 0, 0);
                    }
                }
                else
                {
                    g_escapeIdx = ((int)vk == g_escapeSeq[0]) ? 1 : 0;
                }
            }
        }
        else
        {
            g_held[vk] = false;
        }
        return 1; // 吞掉所有按键，避免操作到底下的 LogonUI
    }
    return CallNextHookEx(nullptr, nCode, wParam, lParam);
}

// 抢「本会话唯一 overlay」的命名互斥量。返回 false 表示已经有一个在跑，调用方应立即退出。
// 建不出互斥量（权限 / 名称非法）时放行：宁可多一个 overlay，也不要完全不显示锁屏。
static bool AcquireSingleInstance()
{
    DWORD sessionId = 0;
    ProcessIdToSessionId(GetCurrentProcessId(), &sessionId);

    const std::wstring name = L"Local\\AbsentiaOverlay." + std::to_wstring((unsigned long)sessionId);
    g_instanceMutex = CreateMutexW(nullptr, FALSE, name.c_str());
    if (!g_instanceMutex)
    {
        Log("single-instance: CreateMutex(%ls) 失败 err=%lu，继续启动（不做去重）",
            name.c_str(), (unsigned long)GetLastError());
        return true;
    }

    if (GetLastError() == ERROR_ALREADY_EXISTS)
    {
        Log("single-instance: session=%lu 已有 overlay 在跑（%ls），本实例 pid=%lu 直接退出",
            (unsigned long)sessionId, name.c_str(), (unsigned long)GetCurrentProcessId());
        CloseHandle(g_instanceMutex);
        g_instanceMutex = nullptr;
        return false;
    }

    Log("single-instance: 拿到 session=%lu 的 overlay 互斥量 %ls", (unsigned long)sessionId, name.c_str());
    return true;
}

static double g_sim = 0.0;
static volatile LONG g_running = 1;

// 宽字符串 → UTF-8。日志统一按 UTF-8 落盘。
// 为什么需要它：CRT 默认 locale 是 "C"，vfprintf 的 %ls 遇到非 ASCII 宽字符会**直接截断整行**
// （实测：路径 "...\测试 图片\背景 测试.png" 只写出 "...\absentia\"），
// 结果就是"图片加载失败"的日志恰好缺了最关键的那段路径 —— 诊断时等于没日志。
// 新写的日志一律用 %s + Utf8Of()；老调用点的 %ls 由 Log() 里那次 setlocale 兜住。
static std::string Utf8Of(const std::wstring& text)
{
    if (text.empty())
        return std::string();
    const int need = WideCharToMultiByte(CP_UTF8, 0, text.c_str(), (int)text.size(),
        nullptr, 0, nullptr, nullptr);
    if (need <= 0)
        return std::string();
    std::string out((size_t)need, '\0');
    WideCharToMultiByte(CP_UTF8, 0, text.c_str(), (int)text.size(),
        out.data(), need, nullptr, nullptr);
    return out;
}

// 崩溃兜底：把异常码 / 地址 / 调用栈（模块+偏移）写进 overlay.log，然后直接结束。
// 为什么必须有：overlay 跑在 Winlogon 安全桌面上，进程被 WER 接走就会在锁屏上弹一个
// "程序已停止工作"的对话框 —— 那比没有锁屏更糟。日志里有地址就能定位是哪个模块。
static void LogCrashStack(const char* tag, EXCEPTION_POINTERS* info);

static LONG WINAPI OverlayUnhandledException(EXCEPTION_POINTERS* info)
{
    // 先 best-effort 把被压下去的 LogonUI 放回最前，再写栈。崩溃上下文：只用栈缓冲的
    // Win32 调用，不分配、不取锁、不加载 DLL、不写日志（见 RestoreLogonUIForCrash）。
    RestoreLogonUIForCrash();
    const EXCEPTION_RECORD* rec = info != nullptr ? info->ExceptionRecord : nullptr;
    LogCrashStack("unhandled", info);
    return EXCEPTION_EXECUTE_HANDLER;
}

// 崩溃日志：先记首轮（vectored，跑在 SEH 之前）异常，再兜未处理异常。
// 为什么两个都要：有的异常会被上层 SEH 吞掉，SetUnhandledExceptionFilter 就永远等不到；
// 而 vectored 回调能拿到真正的出错地址和调用栈（模块+偏移），是现场定位的唯一线索。
// 只记第一条，避免被可恢复异常刷屏。
static volatile LONG g_crashLogged = 0;

static void LogCrashStack(const char* tag, EXCEPTION_POINTERS* info)
{
    const EXCEPTION_RECORD* rec = info != nullptr ? info->ExceptionRecord : nullptr;
    Log("crash[%s]: code=0x%08lX addr=%p tid=%lu",
        tag,
        rec != nullptr ? (unsigned long)rec->ExceptionCode : 0ul,
        rec != nullptr ? rec->ExceptionAddress : nullptr,
        (unsigned long)GetCurrentThreadId());

    void* frames[32] = {};
    const USHORT count = RtlCaptureStackBackTrace(1, 32, frames, nullptr);
    for (USHORT i = 0; i < count; ++i)
    {
        HMODULE mod = nullptr;
        wchar_t path[MAX_PATH] = {};
        const DWORD_PTR addr = (DWORD_PTR)frames[i];
        if (GetModuleHandleExW(GET_MODULE_HANDLE_EX_FLAG_FROM_ADDRESS |
                GET_MODULE_HANDLE_EX_FLAG_UNCHANGED_REFCOUNT,
                (LPCWSTR)frames[i], &mod) && mod != nullptr)
        {
            GetModuleFileNameW(mod, path, MAX_PATH);
        }
        Log("crash[%s]:   #%02u %p %s+0x%llX", tag, (unsigned)i, frames[i],
            Utf8Of(std::wstring(path)).c_str(),
            (unsigned long long)(addr - (DWORD_PTR)mod));
    }
}

static LONG CALLBACK OverlayVectoredHandler(EXCEPTION_POINTERS* info)
{
    if (info != nullptr && info->ExceptionRecord != nullptr &&
        info->ExceptionRecord->ExceptionCode == EXCEPTION_ACCESS_VIOLATION &&
        InterlockedCompareExchange(&g_crashLogged, 1, 0) == 0)
    {
        LogCrashStack("first-chance", info);
    }
    return EXCEPTION_CONTINUE_SEARCH;
}

static void Log(const char* fmt, ...)
{
    // UCRT 的 ".UTF8" locale 让 %ls 按 UTF-8 转窄字符；取不到就维持默认（老调用点退化为截断）。
    static const bool logLocaleUtf8 = setlocale(LC_CTYPE, ".UTF8") != nullptr;
    static_cast<void>(logLocaleUtf8);

    // 默认写到 ProgramData（SYSTEM 跑的时候自然可写）；普通用户跑探针时那个文件可能只允许
    // SYSTEM 追加，所以给一个环境变量覆盖口子（tools/verify-weframe.ps1 用它把日志收到临时目录）。
    static const std::wstring logPath = []()
    {
        wchar_t buf[1024] = {};
        const DWORD n = GetEnvironmentVariableW(L"ABSENTIA_OVERLAY_LOG", buf, 1024);
        if (n > 0 && n < 1024)
            return std::wstring(buf, n);
        return std::wstring(L"C:\\ProgramData\\Absentia\\overlay.log");
    }();

    // 启动后第一次写日志前只检查一次：超过 8 MiB 把旧文件挪到 overlay.log.1（覆盖旧 .1）。
    // 平时每行日志没有额外 stat；挪不动（被占用 / 权限）就静默继续追加，格式不变。
    static const bool logRotateChecked = []()
    {
        absentia::RotateLogFileOnStartup(logPath.c_str());
        return true;
    }();
    static_cast<void>(logRotateChecked);

    FILE* f = nullptr;
    if (_wfopen_s(&f, logPath.c_str(), L"a") != 0 || !f) return;
    SYSTEMTIME st; GetLocalTime(&st);
    fprintf(f, "%04d-%02d-%02d %02d:%02d:%02d ", st.wYear, st.wMonth, st.wDay, st.wHour, st.wMinute, st.wSecond);
    va_list a; va_start(a, fmt); vfprintf(f, fmt, a); va_end(a);
    fputc('\n', f); fclose(f);
}

// 命名管道是主循环里唯一会阻塞的调用：服务端在、但暂时不回话时，同步 ReadFile 会一直等下去。
// 一旦卡在这里，整个进程中唯一的信息泵停摆——键盘钩子的低级回调要经本线程的消息队列派发，
// WM_PAINT 也不会被处理，秒刷新自然跟着停。所以这里改成 overlapped + 短超时（上限 50ms）。
//
// 两个超时点：
//   * 连接：管道实例全忙时 CreateFileW 返回 ERROR_PIPE_BUSY，用 WaitNamedPipeW 限住这段等待；
//   * 读写：WaitForSingleObject(hEvent, 50)，超时立刻 CancelIoEx 放弃，本轮按 offline 处理。
// 读/写都完成后逾时也未完成时，会先 CancelIoEx 再关句柄，避免关句柄时顺手把挂起的 IO 卡住。
static const DWORD PIPE_IO_TIMEOUT_MS = 50;
static const DWORD PIPE_CONNECT_TIMEOUT_MS = 30;

static HANDLE OpenStatePipe()
{
    const ULONGLONG deadline = GetTickCount64() + PIPE_CONNECT_TIMEOUT_MS;
    for (;;)
    {
        HANDLE pipe = CreateFileW(g_statePipePath.c_str(), GENERIC_READ | GENERIC_WRITE, 0, nullptr,
            OPEN_EXISTING, FILE_FLAG_OVERLAPPED, nullptr);
        if (pipe != INVALID_HANDLE_VALUE)
            return pipe;

        if (GetLastError() != ERROR_PIPE_BUSY)
            return INVALID_HANDLE_VALUE;   // 服务端根本没起（或没权限），不必等

        const ULONGLONG now = GetTickCount64();
        if (now >= deadline)
            return INVALID_HANDLE_VALUE;
        if (!WaitNamedPipeW(g_statePipePath.c_str(), (DWORD)(deadline - now)))
            return INVALID_HANDLE_VALUE;
    }
}

// overlapped 版本的「同步」WriteFile：最多等 timeoutMs，超时 / 失败都返回 false
static bool PipeWrite(HANDLE pipe, HANDLE evt, const void* data, DWORD bytes, DWORD timeoutMs)
{
    OVERLAPPED ov = {};
    ov.hEvent = evt;
    ResetEvent(evt);

    DWORD done = 0;
    if (WriteFile(pipe, data, bytes, &done, &ov))
        return true;
    if (GetLastError() != ERROR_IO_PENDING)
        return false;
    if (WaitForSingleObject(evt, timeoutMs) != WAIT_OBJECT_0)
        return false;
    return GetOverlappedResult(pipe, &ov, &done, FALSE) != FALSE;
}

static bool PipeRead(HANDLE pipe, HANDLE evt, void* data, DWORD bytes, DWORD* got, DWORD timeoutMs)
{
    OVERLAPPED ov = {};
    ov.hEvent = evt;
    ResetEvent(evt);

    DWORD done = 0;
    if (ReadFile(pipe, data, bytes, &done, &ov))
    {
        *got = done;
        return true;
    }
    if (GetLastError() != ERROR_IO_PENDING)
        return false;
    if (WaitForSingleObject(evt, timeoutMs) != WAIT_OBJECT_0)
        return false;
    if (!GetOverlappedResult(pipe, &ov, &done, FALSE))
        return false;
    *got = done;
    return true;
}

static std::string QuerySupervisor()
{
    std::string reply = "offline";

    HANDLE pipe = OpenStatePipe();
    if (pipe == INVALID_HANDLE_VALUE)
        return reply;

    HANDLE evt = CreateEventW(nullptr, TRUE, FALSE, nullptr);
    if (!evt)
    {
        CloseHandle(pipe);
        return reply;
    }

    const char* req = "QUERY\n";
    char buf[256] = {};
    DWORD got = 0;

    // 先写后读；写失败也要继续读（服务端可能已经在我们写之前就写好了回复）
    if (!PipeWrite(pipe, evt, req, (DWORD)strlen(req), PIPE_IO_TIMEOUT_MS))
        CancelIoEx(pipe, nullptr);
    if (PipeRead(pipe, evt, buf, sizeof(buf) - 1, &got, PIPE_IO_TIMEOUT_MS) && got > 0)
        reply.assign(buf, got);

    // 统一收尾：取消所有仍未完成的 IO，再关句柄
    CancelIoEx(pipe, nullptr);
    CloseHandle(evt);
    CloseHandle(pipe);

    while (!reply.empty() && (reply.back() == '\r' || reply.back() == '\n'))
        reply.pop_back();
    return reply;
}

// ============================================================================
//  「present 那一帧已经真的画到屏幕上」的确认（2026-12-14）
//
//  问题（用户反馈）：CP 只要 QUERY 读到 present 就立刻提交凭据，而「LSA 登录 +
//  切桌面」比 overlay 把「检测到主人」画出来快得多 —— 用户看到的是屏幕还没变就解锁了。
//
//  修法：overlay 在**绘制完成、并且像素已经交给合成器之后**往状态管道发一条
//  `SHOWN|present`；supervisor 记下时刻，在 QUERY 的第 4 段里带出来，CP 解锁前等它。
//  overlay 没在跑（轻量遮罩 / 启动失败）时 CP 靠超时兜底，绝不会因此不解锁。
//
//  两个关键的「之后」：
//    1) 发确认必须在 EndPaint 之后（DC 还挂着时像素没落到窗口表面）；
//    2) 发确认之前先把 GDI 批处理 flush 掉、并等一次 DWM 合成（见 FlushFrameToScreen）。
// ============================================================================
static bool g_presentShownSent = false;      // 本轮 present 已经发过确认（只在 UI 线程动）
static ULONGLONG g_presentShownSentAt = 0;   // 上一条确认的时刻（防止被反复重发）
static bool g_shownFailLogged = false;       // 管道连不上只记一条，别把 overlay.log 刷满
static long long g_shownAgeMs = -1;          // supervisor 报的「本轮 present 距确认多少毫秒」，-1 = 未确认
static bool g_shownAgeKnown = false;         // supervisor 是不是带了这个字段（老版本没有）
static volatile LONG g_presentShownDeferred = 0;  // 点击在途时先把 SHOWN 延后

struct DwmFlushJob
{
    HANDLE evt;
};

static DWORD WINAPI DwmFlushThreadProc(LPVOID param)
{
    auto* job = static_cast<DwmFlushJob*>(param);
    typedef HRESULT(WINAPI * DwmFlushFn)();
    static DwmFlushFn flush = []() -> DwmFlushFn
    {
        HMODULE lib = LoadLibraryW(L"dwmapi.dll");
        return lib != nullptr
            ? reinterpret_cast<DwmFlushFn>(GetProcAddress(lib, "DwmFlush"))
            : nullptr;
    }();
    if (flush != nullptr)
        flush();
    SetEvent(job->evt);
    return 0;
}

// 把这一帧真正推到屏幕：GdiFlush 让 GDI 批处理落到窗口表面，DwmFlush 再等一次合成完成。
// DwmFlush 会阻塞到合成器排帧，万一 DWM 卡住不能把 overlay 一起拖死 —— 它跑在
// Winlogon 桌面上，是整个锁屏唯一的 UI。所以放进短命辅助线程、最多等 200ms；
// 超时就当没等到（像素已经在窗口表面上，下一拍照常合成）。
static void FlushFrameToScreen()
{
    GdiFlush();

    // 事件与 job 都是静态的：超时后辅助线程可能还在 DwmFlush 里，
    // 不能让它们指向已经消失的栈上对象。
    static HANDLE evt = CreateEventW(nullptr, TRUE, FALSE, nullptr);
    static DwmFlushJob job = {};
    static bool busy = false;
    if (evt == nullptr || busy)
        return;

    job.evt = evt;
    busy = true;
    ResetEvent(evt);

    HANDLE thread = CreateThread(nullptr, 0, DwmFlushThreadProc, &job, 0, nullptr);
    if (thread == nullptr)
    {
        busy = false;
        return;
    }

    if (WaitForSingleObject(evt, 200) == WAIT_OBJECT_0)
        busy = false;
    else
        Log("DwmFlush 200ms 没返回，不等合成器了（像素已在窗口表面，下一拍照常上屏；"
            "busy 保持置位，之后不再尝试，避免被同一个坑反复拖）");

    CloseHandle(thread);
}

// 绘制完成之后调用（WM_PAINT 里 EndPaint 之后）。同一轮 present 只发一次。
static void ReportPresentShown()
{
    if (g_presentShownSent)
        return;
    if (strcmp(g_state, "present") != 0)
        return;

    // 硬契约：SHOWN|present 一旦发出，就不允许还有一次点击在途。
    // 当前调用都在 UI 线程、点击是同步的，正常不会撞上；这一层是给将来任何
    // 异步点击路径兜底：真撞上就等这一击结束，下一帧再发。
    if (InterlockedCompareExchange(&g_pokeBusy, 0, 0) != 0)
    {
        InterlockedExchange(&g_presentShownDeferred, 1);
        Log("SHOWN 延后：仍有一次点击在途，等它结束再确认");
        return;
    }

    const ULONGLONG now = GetTickCount64();
    // supervisor 还没来得及记上时 RefreshState 会重新武装，这里限个频，
    // 免得被重发打成「每帧一次管道往返」。
    if (g_presentShownSentAt != 0 && now - g_presentShownSentAt < 500)
        return;

    g_presentShownSent = true;
    g_presentShownSentAt = now;

    FlushFrameToScreen();

    HANDLE pipe = OpenStatePipe();
    if (pipe == INVALID_HANDLE_VALUE)
    {
        // supervisor 没起时状态是 offline，RefreshState 会重新武装 -> 这里每 500ms 就会
        // 撞一次；失败日志只留一条，免得锁屏期间把 overlay.log 写满。
        if (!g_shownFailLogged)
        {
            g_shownFailLogged = true;
            Log("SHOWN|present 没发出去：状态管道连不上（CP 会用超时兜底，不会卡住解锁）");
        }
        return;
    }

    HANDLE evt = CreateEventW(nullptr, TRUE, FALSE, nullptr);
    const char* req = "SHOWN|present\n";
    const bool sent = evt != nullptr && PipeWrite(pipe, evt, req, (DWORD)strlen(req), PIPE_IO_TIMEOUT_MS);
    if (evt != nullptr)
    {
        // 应答读掉就行：不读的话服务端那一侧可能在 WriteFile 上憋着
        char buf[64] = {};
        DWORD got = 0;
        PipeRead(pipe, evt, buf, sizeof(buf) - 1, &got, PIPE_IO_TIMEOUT_MS);
        CloseHandle(evt);
    }
    CancelIoEx(pipe, nullptr);
    CloseHandle(pipe);

    if (sent)
        g_shownFailLogged = false;
    Log("state=present 已渲染完成，SHOWN|present sent=%d（CP 收到后才解锁）", (int)sent);
}

static void MaybeReportDeferredShown()
{
    if (InterlockedCompareExchange(&g_presentShownDeferred, 0, 0) == 0)
        return;
    if (strcmp(g_state, "present") != 0)
        return;
    if (InterlockedCompareExchange(&g_pokeBusy, 0, 0) != 0)
        return;
    if (g_hwnd == nullptr || !IsWindow(g_hwnd))
        return;

    InterlockedExchange(&g_presentShownDeferred, 0);
    InvalidateRect(g_hwnd, nullptr, FALSE);
    UpdateWindow(g_hwnd);
}

static void RefreshState()
{
    const std::string r = QuerySupervisor();
    const size_t p = r.find('|');
    if (p != std::string::npos)
    {
        const std::string st = r.substr(0, p);
        strncpy_s(g_state, sizeof(g_state), st.c_str(), _TRUNCATE);
        const size_t p2 = r.find('|', p + 1);
        if (p2 != std::string::npos)
            g_sim = atof(r.substr(p + 1, p2 - p - 1).c_str());

        // 第 4 段（新协议）：本轮 present 里，距 overlay 上一次确认渲染过了多少毫秒。
        // 老版 supervisor 不带这一段，g_shownAgeKnown 保持 false —— 那种情况下 overlay
        // 每轮 present 只发一次确认，不会因为「看不到确认」反复重发。
        const size_t p3 = p2 == std::string::npos ? std::string::npos : r.find('|', p2 + 1);
        if (p3 != std::string::npos)
        {
            g_shownAgeMs = _atoi64(r.substr(p3 + 1).c_str());
            g_shownAgeKnown = true;
        }
    }
    else
    {
        strncpy_s(g_state, sizeof(g_state), r.c_str(), _TRUNCATE);
    }

    // 确认按「一轮 present」算：状态离开 present、或 supervisor 明确说这一轮还没确认
    // （它收到 absent -> present 的转折时会清零），就重新武装，让下一帧画完再发一条。
    if (strcmp(g_state, "present") != 0 || (g_shownAgeKnown && g_shownAgeMs < 0))
        g_presentShownSent = false;
}

// ============================================================================
//  锁屏布局：读 settings.json 的 lockScreen 段
//
//  与 WPF 遮罩共用同一份模型（Absentia.Core.LockScreenLayout）：
//  组件坐标是设计稿坐标系里的像素（默认画布 3413×1440），渲染时整体等比缩放到
//  实际屏幕并居中，所以同一份 settings.json 在 1080p / 4K 上都摆得一样。
//
//  配置文件查找顺序（overlay 可能以 SYSTEM 身份跑在 Winlogon 桌面，
//  这时 %LOCALAPPDATA% 指向 systemprofile，拿不到用户真正在用的那一份）：
//    1. %ABSENTIA_SETTINGS%（部署 / 调试时直指某个文件）
//    2. 本进程 %LOCALAPPDATA%\Absentia\settings.json
//    3. 已登录用户的 %LOCALAPPDATA%\Absentia\settings.json（HKEY_USERS\*\Volatile Environment）
//    4. C:\Users\<活跃用户>\AppData\Local\Absentia\settings.json（登录 hive 没加载时的兜底）
//    5. %ProgramData%\Absentia\settings.json（末位兜底）
//  全部读不到就用 DefaultLayout()，与 LockScreenLayout.Default() 等价。
// ============================================================================

// 主题 token（src/Absentia.App/Styles/Controls.xaml）：OverlayBg / Card / Line / Accent
static const COLORREF OVERLAY_BG = RGB(0x0B, 0x0D, 0x10);
static const COLORREF CARD_BG = RGB(0x1A, 0x1E, 0x24);
static const unsigned CARD_LINE_ARGB = 0x2AFFFFFFu;   // Line #2AFFFFFF
static const unsigned ACCENT_ARGB = 0xFF5AA0FFu;      // Accent #5AA0FF
static const unsigned MUTED_ARGB = 0xFF8B949E;        // Muted #8B949E
static const unsigned FG_ARGB = 0xFFE7E9EC;           // Fg #E7E9EC

// 提示卡片排版 token（Controls.xaml 的 HintCard*，单位是设计稿像素）
static const double HINT_PAD_X = 22.0;          // HintCardPadding 22,16 的水平半
static const double HINT_PAD_Y = 16.0;          // HintCardPadding 22,16 的垂直半
static const double HINT_RADIUS = 12.0;         // HintCardRadius 12
static const double HINT_TITLE_GAP = 8.0;       // HintCardTitleGap 0,0,0,8
static const double HINT_FOOTNOTE_GAP = 7.0;    // HintCardFootnoteGap 0,7,0,0
static const double HINT_KEY_FONT_DELTA = 2.5;  // 第二行 FontOffset +2.5
static const double HINT_FOOT_FONT_DELTA = -0.5;// 第三行 FontOffset -0.5

// 组件种类，取值与 C# 的 ComponentKind 一一对应（JsonStringEnumConverter 小驼峰）
enum ComponentKindW
{
    CK_Brand = 0,
    CK_Clock,
    CK_Date,
    CK_Status,
    CK_Subtitle,
    CK_Hint,
    CK_ModeLabel,
    CK_Text,
    CK_Background,   // 背景：不参与 z-order，永远先画、铺满整窗（见 PaintBackground）
};

struct LayoutComponent
{
    int kind = CK_Text;
    double x = 0.0;
    double y = 0.0;
    double width = 0.0;
    double height = 0.0;
    double fontSize = 32.0;
    std::wstring fontFamily = L"Segoe UI";
    bool hasColor = false;
    COLORREF color = RGB(0xE7, 0xE9, 0xEC);
    std::wstring format;   // Clock / Date 的 .NET 格式串
    std::wstring text;     // Text 的静态内容
    int align = 0;         // 0=Left 1=Center 2=Right 3=Justify
    bool visible = true;
    // 文本样式（与 C# LockScreenComponent.Bold/Italic/Underline 对应，JSON 小驼峰；
    // 旧配置没有这些键时全部 false，渲染保持原有行为）
    bool bold = false;
    bool italic = false;
    bool underline = false;

    // ---- 背景专用（只有 kind == CK_Background 使用；其余 kind 忽略）----
    int backgroundMode = 0;                 // 0=none 1=color 2=image 3=wallpaperEngine
    bool hasBackgroundColor = false;
    COLORREF backgroundColor = RGB(0x0B, 0x0D, 0x10);
    std::wstring backgroundImagePath;
    double backgroundOpacity = 1.0;
    double backgroundBlur = 0.0;            // 只有 WPF 实现了模糊；C++ 侧保留字段不使用

    // ---- 视频壁纸专用（backgroundMode == wallpaperEngineVideo）----
    // 字段与命名逐字对齐 C# 的 LockScreenComponent.Background*（JSON 都是小驼峰），
    // 语义见 src/Absentia.Core/VideoPlacement.cs 与 LockScreenBackground.NormalizeVideoStretch。
    std::wstring backgroundWeVideoPath;     // settings.json 的 backgroundWeVideoPath（空 = 退回纯色）
    int backgroundVideoStretch = 3;         // 0=None 1=Fill 2=Uniform 3=UniformToFill（= WPF Stretch 枚举序）
    double backgroundVideoOffsetX = 0.5;    // 0~1，只在 UniformToFill 下有意义（默认 0.5 = 居中）
    double backgroundVideoOffsetY = 0.5;
};

struct LockLayout
{
    double canvasWidth = 3413.0;
    double canvasHeight = 1440.0;
    std::vector<LayoutComponent> components;
    std::wstring escapeHint = L"按 右Shift 右Shift Esc Esc Esc 进入系统锁屏";

    /// 模拟点击（HidPoke）成功之后、显示 overlay 之前等多久。
    /// LogonUI 收到点击后切到凭据界面要 200~500ms，抢在它切换途中显示就是"闪一下"。
    /// settings.json 里是 <c>lock.pokeDelayMs</c>（默认 450，夹在 0~3000）。
    int pokeDelayMs = 450;

    std::wstring path;   // 实际用的配置文件；空 = 内置默认布局
    FILETIME stamp = {}; // 用于热重载比对
};

// ---- 文件 / 环境小工具 ---------------------------------------------------

static bool FileExistsW(const wchar_t* path)
{
    const DWORD attr = GetFileAttributesW(path);
    return attr != INVALID_FILE_ATTRIBUTES && !(attr & FILE_ATTRIBUTE_DIRECTORY);
}

static std::wstring EnvValue(const wchar_t* name)
{
    wchar_t buf[1024] = {};
    const DWORD n = GetEnvironmentVariableW(name, buf, 1024);
    if (n == 0 || n >= 1024)
        return std::wstring();
    return std::wstring(buf, n);
}

static FILETIME FileStamp(const std::wstring& path)
{
    WIN32_FILE_ATTRIBUTE_DATA data = {};
    FILETIME stamp = {};
    if (GetFileAttributesExW(path.c_str(), GetFileExInfoStandard, &data))
        stamp = data.ftLastWriteTime;
    return stamp;
}

// 当前生效的 settings.json 所在目录：图片模式里的**相对路径**以它为基准解析。
// overlay 被服务拉起时 CWD 是 C:\Windows\System32，把相对路径当 CWD 解析必然 ENOENT，
// 旧版本因此静默退回纯色（用户看到的就是"改成图片也还是纯黑"）。
static std::wstring g_settingsDir;

static bool ReadFileBytes(const std::wstring& path, std::string& out)
{
    HANDLE h = CreateFileW(path.c_str(), GENERIC_READ,
        FILE_SHARE_READ | FILE_SHARE_WRITE | FILE_SHARE_DELETE,
        nullptr, OPEN_EXISTING, FILE_ATTRIBUTE_NORMAL, nullptr);
    if (h == INVALID_HANDLE_VALUE)
        return false;

    LARGE_INTEGER size = {};
    if (!GetFileSizeEx(h, &size) || size.QuadPart <= 0 || size.QuadPart > (16LL << 20))
    {
        CloseHandle(h);
        return false;
    }

    out.resize((size_t)size.QuadPart);
    DWORD got = 0;
    const BOOL ok = ReadFile(h, out.data(), (DWORD)out.size(), &got, nullptr);
    CloseHandle(h);
    if (!ok)
        return false;
    out.resize(got);

    // 去掉 UTF-8 BOM
    if (out.size() >= 3 && (unsigned char)out[0] == 0xEF &&
        (unsigned char)out[1] == 0xBB && (unsigned char)out[2] == 0xBF)
        out.erase(0, 3);
    return true;
}

static std::wstring Utf8ToWide(const std::string& text)
{
    if (text.empty())
        return std::wstring();
    const int n = MultiByteToWideChar(CP_UTF8, 0, text.data(), (int)text.size(), nullptr, 0);
    if (n <= 0)
        return std::wstring();
    std::wstring out((size_t)n, L'\0');
    MultiByteToWideChar(CP_UTF8, 0, text.data(), (int)text.size(), &out[0], n);
    return out;
}

// ---- 颜色 ---------------------------------------------------------------
// settings.json 里是 #RRGGBB 或 #AARRGGBB（WPF 的 ARGB 顺序）。GDI 的 COLORREF 是 0x00BBGGRR，
// 所以这里只把通道取出来交给 RGB() 拼，绝不直接强转数值（强转必反色）。
// 带 alpha 的颜色（如卡片描边 #2AFFFFFF）按不透明背景做一次 alpha 混合近似。

static int ColorByte(double v)
{
    if (v <= 0.0) return 0;
    if (v >= 255.0) return 255;
    return (int)(v + 0.5);
}

static COLORREF BlendOnBg(unsigned argb, COLORREF bg)
{
    const unsigned a = (argb >> 24) & 0xFFu;
    const int r = (int)((argb >> 16) & 0xFFu);
    const int g = (int)((argb >> 8) & 0xFFu);
    const int b = (int)(argb & 0xFFu);
    if (a >= 0xFFu)
        return RGB(r, g, b);
    const double t = (double)a / 255.0;
    return RGB(ColorByte(t * r + (1.0 - t) * GetRValue(bg)),
        ColorByte(t * g + (1.0 - t) * GetGValue(bg)),
        ColorByte(t * b + (1.0 - t) * GetBValue(bg)));
}

// 背景来源取值（与 C# 的 BackgroundMode 对齐）
static const int BGK_None = 0;
static const int BGK_Color = 1;
static const int BGK_Image = 2;
static const int BGK_WallpaperEngine = 3;
// 透明：一个像素都不画，窗口整体改成 per-pixel alpha 分层，让下层（LogonUI + Wallpaper
// Engine 动态锁屏壁纸）原样透上来。见「透明模式：per-pixel alpha 分层窗口」。
static const int BGK_Transparent = 4;
// 视频壁纸：overlay 自己用 libvlc 解码 settings.json 里的 backgroundWeVideoPath（vmem 回调
// 拿解码帧），按 VideoPlacement 语义铺到窗口。与 wallpaperEngine 的区别是「帧从哪来」：
// 那条路是别人送帧（共享内存），这条是我们自己解码本地文件。见「视频壁纸：libvlc + vmem」。
static const int BGK_WallpaperEngineVideo = 5;

static bool ParseHexColor(const std::string& text, COLORREF& out)
{
    std::string hex;
    for (char ch : text)
    {
        if (ch == '#' || ch == ' ' || ch == '\t')
            continue;
        hex.push_back(ch);
    }
    if (hex.size() != 6 && hex.size() != 8)
        return false;

    unsigned value = 0;
    for (char ch : hex)
    {
        int digit = 0;
        if (ch >= '0' && ch <= '9') digit = ch - '0';
        else if (ch >= 'a' && ch <= 'f') digit = ch - 'a' + 10;
        else if (ch >= 'A' && ch <= 'F') digit = ch - 'A' + 10;
        else return false;
        value = (value << 4) | (unsigned)digit;
    }
    if (hex.size() == 6)
        value |= 0xFF000000u;   // 没写 alpha = 不透明

    out = BlendOnBg(value, OVERLAY_BG);
    return true;
}

// ---- .NET 格式串 → 文本 -------------------------------------------------
// settings.json 里 Clock / Date 的 format 是 .NET 的 DateTime 格式串（"HH:mm"、"yyyy年M月d日 dddd"），
// 不是 strftime。这里按 .NET 语义逐 token 替换；不认识的字符（中文、标点）原样输出。

static void AppendNumber(std::wstring& out, int value, int width)
{
    wchar_t buf[16] = {};
    swprintf_s(buf, L"%0*d", width, value);
    out += buf;
}

static void AppendLocaleField(std::wstring& out, const SYSTEMTIME& st, const wchar_t* pattern)
{
    wchar_t buf[128] = {};
    const int n = GetDateFormatEx(L"zh-CN", 0, &st, pattern, buf, 128, nullptr);
    if (n > 1)
        out.append(buf, (size_t)n - 1);   // 返回值含结尾 NUL
}

static std::wstring FormatDateTime(const std::wstring& format, const SYSTEMTIME& st)
{
    std::wstring out;
    const wchar_t* f = format.c_str();
    const size_t n = format.size();
    const bool pm = st.wHour >= 12;
    int hour12 = st.wHour % 12;
    if (hour12 == 0)
        hour12 = 12;

    for (size_t i = 0; i < n;)
    {
        const wchar_t c = f[i];

        // .NET 的转义：'文本' / "文本" / \x
        if (c == L'\'' || c == L'"')
        {
            const wchar_t quote = c;
            ++i;
            while (i < n && f[i] != quote)
                out.push_back(f[i++]);
            if (i < n)
                ++i;
            continue;
        }
        if (c == L'\\' && i + 1 < n)
        {
            out.push_back(f[i + 1]);
            i += 2;
            continue;
        }

        // 长 token 优先匹配
        if (i + 4 <= n && wcsncmp(f + i, L"yyyy", 4) == 0) { AppendNumber(out, st.wYear, 4); i += 4; continue; }
        if (i + 4 <= n && wcsncmp(f + i, L"MMMM", 4) == 0) { AppendLocaleField(out, st, L"MMMM"); i += 4; continue; }
        if (i + 4 <= n && wcsncmp(f + i, L"dddd", 4) == 0) { AppendLocaleField(out, st, L"dddd"); i += 4; continue; }
        if (i + 3 <= n && wcsncmp(f + i, L"yyy", 3) == 0) { AppendNumber(out, st.wYear, 3); i += 3; continue; }
        if (i + 3 <= n && wcsncmp(f + i, L"MMM", 3) == 0) { AppendLocaleField(out, st, L"MMM"); i += 3; continue; }
        if (i + 3 <= n && wcsncmp(f + i, L"ddd", 3) == 0) { AppendLocaleField(out, st, L"ddd"); i += 3; continue; }
        if (i + 3 <= n && wcsncmp(f + i, L"fff", 3) == 0) { AppendNumber(out, (int)st.wMilliseconds, 3); i += 3; continue; }
        if (i + 2 <= n && wcsncmp(f + i, L"yy", 2) == 0) { AppendNumber(out, st.wYear % 100, 2); i += 2; continue; }
        if (i + 2 <= n && wcsncmp(f + i, L"MM", 2) == 0) { AppendNumber(out, st.wMonth, 2); i += 2; continue; }
        if (i + 2 <= n && wcsncmp(f + i, L"dd", 2) == 0) { AppendNumber(out, st.wDay, 2); i += 2; continue; }
        if (i + 2 <= n && wcsncmp(f + i, L"HH", 2) == 0) { AppendNumber(out, st.wHour, 2); i += 2; continue; }
        if (i + 2 <= n && wcsncmp(f + i, L"hh", 2) == 0) { AppendNumber(out, hour12, 2); i += 2; continue; }
        if (i + 2 <= n && wcsncmp(f + i, L"mm", 2) == 0) { AppendNumber(out, st.wMinute, 2); i += 2; continue; }
        if (i + 2 <= n && wcsncmp(f + i, L"ss", 2) == 0) { AppendNumber(out, st.wSecond, 2); i += 2; continue; }
        if (i + 2 <= n && wcsncmp(f + i, L"ff", 2) == 0) { AppendNumber(out, (int)st.wMilliseconds / 10, 2); i += 2; continue; }
        if (i + 2 <= n && wcsncmp(f + i, L"tt", 2) == 0) { out += pm ? L"下午" : L"上午"; i += 2; continue; }

        switch (c)
        {
        case L'y': AppendNumber(out, st.wYear, 1); ++i; continue;
        case L'M': AppendNumber(out, st.wMonth, 1); ++i; continue;
        case L'd': AppendNumber(out, st.wDay, 1); ++i; continue;
        case L'H': AppendNumber(out, st.wHour, 1); ++i; continue;
        case L'h': AppendNumber(out, hour12, 1); ++i; continue;
        case L'm': AppendNumber(out, st.wMinute, 1); ++i; continue;
        case L's': AppendNumber(out, st.wSecond, 1); ++i; continue;
        case L'f': AppendNumber(out, (int)st.wMilliseconds / 100, 1); ++i; continue;
        default: out.push_back(c); ++i; continue;
        }
    }
    return out;
}

// 格式串里是否用到了亚秒（f / ff / fff / ffff / fffff / fffffff）：
// 引号 '...' / "..." 里的字面量与反斜杠转义不算。只有真的用到了才需要提高刷新频率。
static bool FormatHasFractionalSeconds(const std::wstring& format)
{
    const size_t n = format.size();
    for (size_t i = 0; i < n;)
    {
        const wchar_t c = format[i];
        if (c == L'\'' || c == L'"')
        {
            const wchar_t quote = c;
            ++i;
            while (i < n && format[i] != quote)
                ++i;
            if (i < n)
                ++i;
            continue;
        }
        if (c == L'\\' && i + 1 < n)
        {
            i += 2;
            continue;
        }
        if (c == L'f')
            return true;
        ++i;
    }
    return false;
}

// ---- 字体 ---------------------------------------------------------------
// WPF 的 FontFamily 是「Microsoft YaHei UI, Segoe UI」这种回退列表，GDI 的 CreateFontW 只吃一个名字，
// 取第一个非空项；找不到时 GDI 自己会做字体替换，不会画不出字。

static std::wstring FirstFamilyName(const std::wstring& family)
{
    std::wstring name;
    for (wchar_t ch : family)
    {
        if (ch == L',')
            break;
        name.push_back(ch);
    }
    const size_t begin = name.find_first_not_of(L" \t");
    const size_t end = name.find_last_not_of(L" \t");
    if (begin == std::wstring::npos)
        return L"Segoe UI";
    return name.substr(begin, end - begin + 1);
}

// 透明层不能用 ClearType：子像素彩边会被烘进预乘颜色，换一张壁纸就成了彩色描边。
// 分层绘制期间把它切成 TRUE，字体缓存键里带上这一位（两种字体互不覆盖）。
static bool g_grayscaleText = false;

struct FontEntry
{
    std::wstring face;
    int height;
    int weight;
    bool italic;
    bool underline;
    bool grayscale;
    HFONT font;
};

static std::vector<FontEntry> g_fonts;

static void ClearFontCache()
{
    for (auto& e : g_fonts)
    {
        if (e.font)
            DeleteObject(e.font);
    }
    g_fonts.clear();
}

// height 传负数＝字符高度（em size），与 WPF 的 FontSize 语义一致。
// italic / underline 进入缓存键；旧的普通调用传 false, false 时与原来的字体完全相同。
static HFONT GetFont(const std::wstring& family, int height, int weight, bool italic, bool underline)
{
    const std::wstring face = FirstFamilyName(family);
    for (const auto& e : g_fonts)
    {
        if (e.height == height && e.weight == weight && e.italic == italic &&
            e.underline == underline && e.grayscale == g_grayscaleText &&
            _wcsicmp(e.face.c_str(), face.c_str()) == 0)
            return e.font;
    }

    if (height > -1) height = -1;
    if (height < -4000) height = -4000;

    const DWORD quality = g_grayscaleText ? ANTIALIASED_QUALITY : CLEARTYPE_QUALITY;
    HFONT font = CreateFontW(height, 0, 0, 0, weight, italic ? TRUE : FALSE,
        underline ? TRUE : FALSE, FALSE, DEFAULT_CHARSET,
        OUT_TT_PRECIS, CLIP_DEFAULT_PRECIS, quality,
        DEFAULT_PITCH | FF_DONTCARE, face.c_str());
    if (!font)
        font = (HFONT)GetStockObject(DEFAULT_GUI_FONT);

    FontEntry entry = { face, height, weight, italic, underline, g_grayscaleText, font };
    g_fonts.push_back(entry);
    return font;
}

static int FontLineHeight(HDC dc, HFONT font)
{
    HGDIOBJ old = SelectObject(dc, font);
    TEXTMETRICW tm = {};
    GetTextMetricsW(dc, &tm);
    SelectObject(dc, old);
    return tm.tmHeight > 0 ? tm.tmHeight : 16;
}

// ---- JSON → 布局 ---------------------------------------------------------

static double JNum(const nlohmann::json& j, const char* key, double def)
{
    auto it = j.find(key);
    if (it == j.end() || it->is_null())
        return def;
    if (it->is_number())
        return it->get<double>();
    return def;
}

static std::string JStr(const nlohmann::json& j, const char* key)
{
    auto it = j.find(key);
    if (it == j.end() || !it->is_string())
        return std::string();
    return it->get<std::string>();
}

// 只接受 JSON bool；缺失 / null / 字符串 / 数字等一律按 false（与 C# 的 bool 默认值一致）。
static bool JBool(const nlohmann::json& j, const char* key)
{
    auto it = j.find(key);
    return it != j.end() && it->is_boolean() && it->get<bool>();
}

static int ParseKind(const std::string& text)
{
    std::string kind;
    for (char ch : text)
        kind.push_back((char)tolower((unsigned char)ch));
    if (kind == "brand") return CK_Brand;
    if (kind == "clock") return CK_Clock;
    if (kind == "date") return CK_Date;
    if (kind == "status") return CK_Status;
    if (kind == "subtitle") return CK_Subtitle;
    if (kind == "hint") return CK_Hint;
    if (kind == "modelabel") return CK_ModeLabel;
    if (kind == "background") return CK_Background;
    return CK_Text;
}

// 背景来源，取值与 C# 的 BackgroundModeJsonConverter 一一对应（大小写 / 下划线不敏感，未知值按 none）
static int ParseBackgroundMode(const std::string& text)
{
    std::string mode;
    for (char ch : text)
    {
        if (ch == '_' || ch == '-' || ch == ' ' || ch == '\t')
            continue;
        mode.push_back((char)tolower((unsigned char)ch));
    }
    if (mode == "color" || mode == "colour" || mode == "solid") return BGK_Color;
    if (mode == "image" || mode == "picture" || mode == "file") return BGK_Image;
    // 注意顺序：完全没有歧义，两条都是整串相等比较；video 与 wallpaperEngine 是两种模式。
    if (mode == "wallpaperenginevideo" || mode == "wevideo" || mode == "video") return BGK_WallpaperEngineVideo;
    if (mode == "wallpaperengine" || mode == "wallpaper" || mode == "we") return BGK_WallpaperEngine;
    if (mode == "transparent" || mode == "transparency" || mode == "alpha") return BGK_Transparent;
    return BGK_None;
}

static int ParseAlign(const std::string& text)
{
    std::string align;
    for (char ch : text)
    {
        if (ch != ' ' && ch != '\t')
            align.push_back((char)tolower((unsigned char)ch));
    }
    if (align == "center") return 1;
    if (align == "right") return 2;
    if (align == "justify" || align == "justified") return 3;
    return 0;
}

// 视频壁纸的填充方式，取值与 WPF 的 System.Windows.Media.Stretch 枚举一一对应
// （None=0 / Fill=1 / Uniform=2 / UniformToFill=3）。宽松解析规则照抄
// LockScreenBackground.NormalizeVideoStretch：大小写 / 下划线 / 连字符 / 空格不敏感，
// 数字 0~3 也认，认不出的一律回默认 UniformToFill —— 手写坏一个值不该让整份配置回到默认。
// 严格整串整数解析（= C# 的 int.TryParse）：去首尾空白后必须整串都是整数，
// "3.0" / "3x" 一律不认。手写 settings.json 时这一点很重要 —— 宽松到把 "1.5"
// 读成 1（Fill）会让用户看到完全不同的填充方式。
static bool TryParseIntExact(const std::string& text, int& out)
{
    const size_t first = text.find_first_not_of(" \t\r\n");
    if (first == std::string::npos)
        return false;
    const size_t last = text.find_last_not_of(" \t\r\n");
    const std::string trimmed = text.substr(first, last - first + 1);

    char* end = nullptr;
    const long value = strtol(trimmed.c_str(), &end, 10);
    if (end == nullptr || *end != '\0' || end == trimmed.c_str())
        return false;
    if (value < -2147483647L || value > 2147483647L)
        return false;
    out = (int)value;
    return true;
}

static const int VID_STRETCH_NONE = 0;
static const int VID_STRETCH_FILL = 1;
static const int VID_STRETCH_UNIFORM = 2;
static const int VID_STRETCH_UNIFORM_TO_FILL = 3;

static int ParseVideoStretch(const std::string& text)
{
    std::string key;
    for (char ch : text)
    {
        if (ch == '_' || ch == '-' || ch == ' ' || ch == '\t')
            continue;
        key.push_back((char)tolower((unsigned char)ch));
    }
    if (key.empty())
        return VID_STRETCH_UNIFORM_TO_FILL;

    // 数字（枚举值）也认；"−1" 之类越界值按默认（必须在剥分隔符之前判断）
    {
        int number = 0;
        if (TryParseIntExact(text, number))
            return (number >= 0 && number <= 3) ? number : VID_STRETCH_UNIFORM_TO_FILL;
    }

    if (key == "uniformtofill") return VID_STRETCH_UNIFORM_TO_FILL;
    if (key == "uniform") return VID_STRETCH_UNIFORM;
    if (key == "fill") return VID_STRETCH_FILL;
    if (key == "none") return VID_STRETCH_NONE;
    return VID_STRETCH_UNIFORM_TO_FILL;
}

// 「画面位置」三档兼容字段 → 连续 offset，与 VideoOffset.FromAlignX / FromAlignY 等值：
// Left/Top = 0、Center = 0.5、Right/Bottom = 1（别名 / 大小写 / 数字 0~2 都认，未知值按 Center）。
static int ParseVideoAlignCode(const std::string& text, bool horizontal)
{
    std::string key;
    for (char ch : text)
    {
        if (ch == '_' || ch == '-' || ch == ' ' || ch == '\t')
            continue;
        key.push_back((char)tolower((unsigned char)ch));
    }
    if (key.empty())
        return 1;

    {
        int number = 0;
        if (TryParseIntExact(text, number))
            return (number >= 0 && number <= 2) ? number : 1;
    }

    if (horizontal)
    {
        if (key == "left" || key == "l" || key == "start" || key == "begin" || key == "beginning") return 0;
        if (key == "right" || key == "r" || key == "end") return 2;
        return 1;
    }
    if (key == "top" || key == "t" || key == "upper" || key == "up" || key == "start" || key == "begin") return 0;
    if (key == "bottom" || key == "b" || key == "lower" || key == "down" || key == "end") return 2;
    return 1;
}

// 连续 offset：数字 / 数字字符串都认，NaN / 越界按 C# 的 VideoOffset.Clamp 收敛到 0~1。
// 字段完全缺失时才回落到兼容字段 align（C# 是「offset ?? FromAlign(align)」；
// 显式写了 null 时 C# 的 VideoOffsetJsonConverter 给的是默认 0.5，这里保持一致）。
static double ParseVideoOffset(const nlohmann::json& j, const char* key, const char* alignKey, bool horizontal)
{
    auto it = j.find(key);
    if (it != j.end())
    {
        double value = 0.5;
        bool parsed = false;
        if (it->is_number())
        {
            value = it->get<double>();
            parsed = true;
        }
        else if (it->is_string())
        {
            // 与 VideoOffsetJsonConverter 一致：字符串也按数字解析（"0.35" 认，"abc" 退回默认）。
            // double.TryParse 要求整串都是数字，所以 "0.35x" 也不认。
            const std::string text = it->get<std::string>();
            const size_t first = text.find_first_not_of(" \t\r\n");
            if (first != std::string::npos)
            {
                const size_t last = text.find_last_not_of(" \t\r\n");
                const std::string trimmed = text.substr(first, last - first + 1);
                char* end = nullptr;
                const double v = strtod(trimmed.c_str(), &end);
                if (end != nullptr && *end == '\0' && end != trimmed.c_str())
                {
                    value = v;
                    parsed = true;
                }
            }
        }
        if (!parsed)
            return 0.5;                       // null / true / 对象 / 数组
        if (!(value >= 0.0))                  // NaN
            return 0.5;
        if (value > 1.0)
            value = 1.0;
        return value;
    }

    return (double)ParseVideoAlignCode(JStr(j, alignKey), horizontal) * 0.5;
}

static LockLayout DefaultLayout();
static void LoadLayout();
static void ReleaseBackgroundImage();   // 定义在 PaintFrame 之前（背景绘制那一节）

static bool ParseLayout(const std::string& text, LockLayout& out, std::wstring& err)
{
    nlohmann::json root = nlohmann::json::parse(text, nullptr, false);
    if (root.is_discarded())
    {
        err = L"invalid json";
        return false;
    }
    if (!root.is_object())
    {
        err = L"root is not a json object";
        return false;
    }

    LockLayout layout;
    auto section = root.find("lockScreen");
    if (section == root.end() || section->is_null())
    {
        // 旧配置没有 lockScreen 段（或显式写了 null）：与 C# 的 SettingsStore 一样退默认布局
        out = DefaultLayout();
        return true;
    }
    if (!section->is_object())
    {
        err = L"lockScreen is not an object";
        return false;
    }

    layout.canvasWidth = JNum(*section, "canvasWidth", layout.canvasWidth);
    layout.canvasHeight = JNum(*section, "canvasHeight", layout.canvasHeight);

    // 点击后延迟显示：语义属于"锁屏行为"，所以键放在顶层 lock 段（与 C# LockSettings 一致），
    // 而不是 lockScreen 段。缺省 / 非法值一律回 450，旧配置无需迁移。
    {
        auto lockSection = root.find("lock");
        if (lockSection != root.end() && lockSection->is_object())
        {
            layout.pokeDelayMs = (int)JNum(*lockSection, "pokeDelayMs", 450.0);
            if (layout.pokeDelayMs < 0) layout.pokeDelayMs = 0;
            if (layout.pokeDelayMs > 3000) layout.pokeDelayMs = 3000;
        }
    }
    if (!(layout.canvasWidth > 1.0))
        layout.canvasWidth = 3413.0;
    if (!(layout.canvasHeight > 1.0))
        layout.canvasHeight = 1440.0;

    auto components = section->find("components");
    if (components != section->end() && components->is_array())
    {
        for (const auto& jc : *components)
        {
            if (!jc.is_object())
                continue;

            LayoutComponent c;
            c.kind = ParseKind(JStr(jc, "kind"));
            c.x = JNum(jc, "x", 0.0);
            c.y = JNum(jc, "y", 0.0);
            c.width = JNum(jc, "width", 0.0);
            c.height = JNum(jc, "height", 0.0);
            c.fontSize = JNum(jc, "fontSize", 32.0);
            if (!(c.fontSize > 0.0))
                c.fontSize = 32.0;

            const std::string family = JStr(jc, "fontFamily");
            if (!family.empty())
                c.fontFamily = Utf8ToWide(family);

            const std::string color = JStr(jc, "color");
            if (!color.empty())
                c.hasColor = ParseHexColor(color, c.color);

            c.format = Utf8ToWide(JStr(jc, "format"));
            c.text = Utf8ToWide(JStr(jc, "text"));
            c.align = ParseAlign(JStr(jc, "align"));
            c.bold = JBool(jc, "bold");
            c.italic = JBool(jc, "italic");
            c.underline = JBool(jc, "underline");

            auto visible = jc.find("visible");
            if (visible != jc.end() && visible->is_boolean())
                c.visible = visible->get<bool>();

            // 背景专用字段（旧配置没有这些键 → 保持默认 none，行为与加背景之前一致）
            const std::string bgMode = JStr(jc, "backgroundMode");
            if (!bgMode.empty())
                c.backgroundMode = ParseBackgroundMode(bgMode);

            // ParseHexColor 对 #AARRGGBB 会先按 OVERLAY_BG 混一次 alpha（与既有的文字颜色语义一致），
            // 背景自己的 opacity 由 backgroundOpacity 负责，两者不冲突。
            const std::string bgColor = JStr(jc, "backgroundColor");
            if (!bgColor.empty())
                c.hasBackgroundColor = ParseHexColor(bgColor, c.backgroundColor);

            c.backgroundImagePath = Utf8ToWide(JStr(jc, "backgroundImagePath"));
            c.backgroundOpacity = JNum(jc, "backgroundOpacity", 1.0);
            if (!(c.backgroundOpacity >= 0.0))
                c.backgroundOpacity = 0.0;   // NaN 保护
            if (c.backgroundOpacity > 1.0)
                c.backgroundOpacity = 1.0;
            c.backgroundBlur = JNum(jc, "backgroundBlur", 0.0);

            // 视频壁纸（C# 侧同一批字段：LockScreenComponent.BackgroundWeVideoPath 等）。
            // 这里**无条件**解析，不按 backgroundMode 过滤：模式先写成 color 再改成 video 时，
            // 路径还在，切回来就能直接播（也方便 --render-frame 只改一个字段做验证）。
            c.backgroundWeVideoPath = Utf8ToWide(JStr(jc, "backgroundWeVideoPath"));
            c.backgroundVideoStretch = ParseVideoStretch(JStr(jc, "backgroundVideoStretch"));
            c.backgroundVideoOffsetX = ParseVideoOffset(jc, "backgroundVideoOffsetX", "backgroundVideoAlignX", true);
            c.backgroundVideoOffsetY = ParseVideoOffset(jc, "backgroundVideoOffsetY", "backgroundVideoAlignY", false);

            layout.components.push_back(c);
        }
    }

    // 提示卡片第二行**不跟** settings 的 lock.escapeSequence 走：键盘钩子里的序列是编译期固定的
    // （g_escapeSeq = 右Shift 右Shift Esc Esc Esc），卡片必须描述钩子真正认的序列，
    // 否则用户照着卡片按却没反应，会被关在 overlay 里出不来。
    layout.escapeHint = L"按 右Shift 右Shift Esc Esc Esc 进入系统锁屏";

    out = layout;
    return true;
}

// 与 Absentia.Core.LockScreenLayout.Default() 完全等值（坐标、字号、颜色、字体逐个对齐）
static LockLayout DefaultLayout()
{
    const double left = 64.0;
    const std::wstring uiFont = L"Microsoft YaHei UI, Segoe UI";
    COLORREF muted = RGB(0x8B, 0x94, 0x9E);
    COLORREF fg = RGB(0xE7, 0xE9, 0xEC);

    LockLayout layout;
    layout.canvasWidth = 3413.0;
    layout.canvasHeight = 1440.0;

    auto add = [&](int kind, double x, double y, double w, double h, double font,
                   COLORREF color, const wchar_t* format, int align)
    {
        LayoutComponent c;
        c.kind = kind;
        c.x = x;
        c.y = y;
        c.width = w;
        c.height = h;
        c.fontSize = font;
        c.fontFamily = uiFont;
        c.hasColor = true;
        c.color = color;
        c.format = format ? format : L"";
        c.align = align;
        c.visible = true;
        layout.components.push_back(c);
    };

    add(CK_Brand, left, 528, 320, 26, 11.5, muted, L"", 0);
    add(CK_Clock, left, 592, 400, 92, 64.0, fg, L"HH:mm", 0);
    add(CK_Date, 66, 668, 560, 28, 13.0, muted, L"yyyy年M月d日 dddd", 0);
    add(CK_Status, left, 722, 720, 56, 34.0, fg, L"", 0);
    add(CK_Subtitle, 65, 764, 720, 28, 13.0, muted, L"", 0);
    add(CK_Hint, left, 816, 384, 96, 11.5, muted, L"", 0);
    add(CK_ModeLabel, left, 1380, 480, 26, 11.5, muted, L"", 0);

    layout.escapeHint = L"按 右Shift 右Shift Esc Esc Esc 进入系统锁屏";
    return layout;
}

// ---- 配置文件定位 --------------------------------------------------------

// 已登录用户的 %LOCALAPPDATA%：HKEY_USERS\<SID>\Volatile Environment 只在用户登录期间存在，
// 正好用来区分「活跃会话」与残留的 systemprofile。
static void CollectActiveUserLocalAppData(std::vector<std::wstring>& out)
{
    HKEY users = nullptr;
    if (RegOpenKeyExW(HKEY_USERS, L"", 0, KEY_READ, &users) != ERROR_SUCCESS)
        return;

    for (DWORD i = 0;; ++i)
    {
        wchar_t sid[256] = {};
        DWORD len = 256;
        const LSTATUS st = RegEnumKeyExW(users, i, sid, &len, nullptr, nullptr, nullptr, nullptr);
        if (st == ERROR_NO_MORE_ITEMS)
            break;
        if (st != ERROR_SUCCESS)
            continue;

        const std::wstring key(sid, len);
        if (key.empty() || _wcsicmp(key.c_str(), L".DEFAULT") == 0)
            continue;
        if (key.size() > 8 && _wcsicmp(key.c_str() + key.size() - 8, L"_Classes") == 0)
            continue;

        wchar_t localAppData[1024] = {};
        DWORD cb = sizeof(localAppData) - sizeof(wchar_t);
        const std::wstring volatileKey = key + L"\\Volatile Environment";
        const LSTATUS got = RegGetValueW(HKEY_USERS, volatileKey.c_str(), L"LOCALAPPDATA",
            RRF_RT_REG_SZ | RRF_RT_REG_EXPAND_SZ, nullptr, localAppData, &cb);
        if (got == ERROR_SUCCESS && cb > sizeof(wchar_t))
        {
            out.emplace_back(localAppData);
            continue;
        }

        // 兜底：ProfileList 里的 ProfileImagePath 拼 <profile>\AppData\Local
        wchar_t profile[1024] = {};
        cb = sizeof(profile) - sizeof(wchar_t);
        const std::wstring profileKey =
            L"SOFTWARE\\Microsoft\\Windows NT\\CurrentVersion\\ProfileList\\" + key;
        if (RegGetValueW(HKEY_LOCAL_MACHINE, profileKey.c_str(), L"ProfileImagePath",
                RRF_RT_REG_SZ | RRF_RT_REG_EXPAND_SZ, nullptr, profile, &cb) == ERROR_SUCCESS &&
            cb > sizeof(wchar_t))
        {
            out.emplace_back(std::wstring(profile) + L"\\AppData\\Local");
        }
    }
    RegCloseKey(users);
}

// C:\Users\*（登录 hive 没加载时最后的用户目录兜底）
static void CollectUserProfileDirs(std::vector<std::wstring>& out)
{
    wchar_t win[MAX_PATH] = {};
    if (!GetWindowsDirectoryW(win, MAX_PATH))
        return;
    const std::wstring usersRoot = std::wstring(win) + L"\\Users";

    WIN32_FIND_DATAW fd = {};
    HANDLE h = FindFirstFileW((usersRoot + L"\\*").c_str(), &fd);
    if (h == INVALID_HANDLE_VALUE)
        return;
    do
    {
        if (!(fd.dwFileAttributes & FILE_ATTRIBUTE_DIRECTORY))
            continue;
        if (fd.cFileName[0] == L'.')
            continue;
        out.push_back(usersRoot + L"\\" + fd.cFileName + L"\\AppData\\Local");
    } while (FindNextFileW(h, &fd));
    FindClose(h);
}

static bool LocateSettings(std::wstring& path)
{
    std::vector<std::wstring> candidates;

    const std::wstring overridePath = EnvValue(L"ABSENTIA_SETTINGS");
    if (!overridePath.empty())
        candidates.push_back(overridePath);

    const std::wstring localAppData = EnvValue(L"LOCALAPPDATA");
    if (!localAppData.empty())
        candidates.push_back(localAppData + L"\\Absentia\\settings.json");

    std::vector<std::wstring> dirs;
    CollectActiveUserLocalAppData(dirs);
    CollectUserProfileDirs(dirs);
    for (const auto& dir : dirs)
    {
        if (!dir.empty())
            candidates.push_back(dir + L"\\Absentia\\settings.json");
    }

    std::wstring programData = EnvValue(L"PROGRAMDATA");
    if (programData.empty())
        programData = L"C:\\ProgramData";
    candidates.push_back(programData + L"\\Absentia\\settings.json");

    for (const auto& candidate : candidates)
    {
        if (FileExistsW(candidate.c_str()))
        {
            path = candidate;
            return true;
        }
    }
    return false;
}

static LockLayout g_layout;
static bool g_layoutReady = false;

static void LoadLayout()
{
    g_layoutReady = true;

    // 配置换了就丢掉旧的背景图缓存（路径 / 修改时间都会变，留着只会占内存）
    ReleaseBackgroundImage();

    std::wstring path;
    if (LocateSettings(path))
    {
        std::string bytes;
        if (ReadFileBytes(path, bytes))
        {
            LockLayout parsed;
            std::wstring err;
            if (ParseLayout(bytes, parsed, err))
            {
                parsed.path = path;
                parsed.stamp = FileStamp(path);
                g_layout = parsed;

                // 相对图片路径的基准目录（见 ResolveBackgroundImagePath）
                const size_t slash = path.find_last_of(L"\\/");
                g_settingsDir = slash == std::wstring::npos ? std::wstring() : path.substr(0, slash);

                Log("layout: %s -> canvas %.0fx%.0f, %d components, pokeDelay=%dms, escapeHint=%s",
                    Utf8Of(path).c_str(), g_layout.canvasWidth, g_layout.canvasHeight,
                    (int)g_layout.components.size(), g_layout.pokeDelayMs,
                    Utf8Of(g_layout.escapeHint).c_str());
                for (size_t i = 0; i < g_layout.components.size(); ++i)
                {
                    const LayoutComponent& c = g_layout.components[i];
                    Log("layout:  [%d] kind=%d x=%.1f y=%.1f w=%.1f h=%.1f font=%.1f face=%ls visible=%d",
                        (int)i, c.kind, c.x, c.y, c.width, c.height, c.fontSize,
                        c.fontFamily.c_str(), (int)c.visible);

                    if (c.kind == CK_Background)
                    {
                        Log("layout:       background mode=%d opacity=%.2f blur=%.2f（blur 仅 WPF） image=%s",
                            c.backgroundMode, c.backgroundOpacity, c.backgroundBlur,
                            Utf8Of(c.backgroundImagePath).c_str());
                        Log("layout:       background video=%s stretch=%d（0=None 1=Fill 2=Uniform 3=UniformToFill）"
                            " offset=%.3f,%.3f",
                            Utf8Of(c.backgroundWeVideoPath).c_str(), c.backgroundVideoStretch,
                            c.backgroundVideoOffsetX, c.backgroundVideoOffsetY);
                    }
                }
                return;
            }
            Log("layout: parse failed (%ls): %ls", path.c_str(), err.c_str());
        }
        else
        {
            Log("layout: cannot read %ls (err=%lu)", path.c_str(), GetLastError());
        }
    }
    else
    {
        Log("layout: no settings.json found, using built-in default layout");
    }

    g_layout = DefaultLayout();
    g_settingsDir.clear();
    ClearFontCache();
}

static const LockLayout& GetLayout()
{
    if (!g_layoutReady)
        LoadLayout();
    return g_layout;
}

// 配置改了就下次重画时生效（编辑器保存 settings.json 后不用重启 overlay）。
// 返回 true 表示布局确实被重载了，调用方需要重绘。
static bool MaybeReloadLayout()
{
    static ULONGLONG lastCheck = 0;
    const ULONGLONG now = GetTickCount64();
    if (lastCheck != 0 && now - lastCheck < 3000)
        return false;
    lastCheck = now;

    if (!g_layoutReady)
    {
        LoadLayout();
        return true;
    }

    std::wstring path;
    const bool found = LocateSettings(path);
    if (!found && g_layout.path.empty())
        return false;   // 本来就用内置默认，且仍然没有配置文件

    if (found && _wcsicmp(path.c_str(), g_layout.path.c_str()) == 0)
    {
        const FILETIME stamp = FileStamp(path);
        if (CompareFileTime(&stamp, &g_layout.stamp) == 0)
            return false;
    }

    ClearFontCache();
    LoadLayout();
    return true;
}

// 进程退出统一走这里，而不是从 wWinMain 返回。
//
// 为什么：退出期（DLL_PROCESS_DETACH / CRT 析构 / libvlc 线程回收）是**我们控制不了**的一段，
// 一旦里面有任何异常，进程会被 WER 接走 —— 在 Winlogon 安全桌面上就是一个"程序已停止工作"
// 的弹窗，比没有锁屏更糟，而且退出码会变成不可预测的 0xC0000005（现场排查时极难定位）。
// TerminateProcess 不跑 DLL 卸载与 CRT 析构，退出码完全由我们给，也不会弹 WER。
// 该做的收尾（RestoreLogonUI / 摘钩子 / 停播）在调用它之前都已经显式做完。
static void ExitOverlayNow(int code)
{
    ShutdownHidPokeSession(true);
    Log("exit: 立即结束进程 code=%d（跳过退出期 DLL 卸载与 CRT 析构）", code);
    TerminateProcess(GetCurrentProcess(), (UINT)code);
    ExitProcess((UINT)code);   // TerminateProcess 正常不返回，留个兜底
}

// ---- 时钟节拍 ------------------------------------------------------------
// 秒刷新不再由 WM_TIMER 触发：WM_TIMER 是低优先级消息，系统会把积压的同类定时器消息合并，
// 主循环里只要有一次阻塞（管道读超时、布局重载），消息泵就停住，恢复后那些被合并掉的
// 定时器消息表现为「停 2~3 秒再连跳 2~3 秒」。现在改成主循环自己按 GetLocalTime 判断。

// 「显示内容真正依赖的时间」的签名：时分秒（亚秒格式再并上毫秒）。
// 只有签名变了才重画，所以秒刷新严格是每来一个新秒一次，不会多画也不会漏。
static unsigned long long TimeSignature(const SYSTEMTIME& st, bool subSecond)
{
    unsigned long long key =
        (unsigned long long)st.wHour * 3600ull +
        (unsigned long long)st.wMinute * 60ull +
        (unsigned long long)st.wSecond;
    if (subSecond)
        key = key * 1000ull + (unsigned long long)st.wMilliseconds;
    return key;
}

// 布局里是否有可见的 Clock / Date 组件用了亚秒格式：有就按 ~60Hz 刷新，没有就按秒节拍。
static bool LayoutUsesSubSecond()
{
    for (const auto& c : GetLayout().components)
    {
        if (!c.visible)
            continue;
        if (c.kind != CK_Clock && c.kind != CK_Date)
            continue;
        if (FormatHasFractionalSeconds(c.format))
            return true;
    }
    return false;
}

// QPC 毫秒（自进程启动以来的绝对值没意义，这里只用差值）。
// GetTickCount64 的分辨率约等于系统定时器粒度（15.6ms），量「秒间隔」会自带量化误差，
// 所以验收日志用 QPC 计时。
static double QpcNowMs()
{
    static LARGE_INTEGER freq = {};
    if (freq.QuadPart == 0)
        QueryPerformanceFrequency(&freq);

    LARGE_INTEGER now = {};
    QueryPerformanceCounter(&now);
    if (freq.QuadPart == 0)
        return 0.0;
    return (double)now.QuadPart * 1000.0 / (double)freq.QuadPart;
}

// ---- 绘制 ---------------------------------------------------------------

static std::wstring ComponentText(const LayoutComponent& c, const SYSTEMTIME& st,
    bool present, bool absent)
{
    switch (c.kind)
    {
    case CK_Brand:
        return L"ABSENTIA";

    case CK_Clock:
        return FormatDateTime(c.format.empty() ? std::wstring(L"HH:mm") : c.format, st);

    case CK_Date:
        return FormatDateTime(c.format.empty() ? std::wstring(L"yyyy年M月d日 dddd") : c.format, st);

    case CK_Status:
        if (present) return L"检测到主人";
        if (absent) return L"主人不在";
        return L"正在等待状态";

    case CK_Subtitle:
    {
        wchar_t buf[256] = {};
        if (present)
            swprintf_s(buf, L"相似度 %.3f · 正在验证", g_sim);
        else if (absent)
            wcscpy_s(buf, L"检测到人脸后自动恢复");
        else
            wcscpy_s(buf, L"supervisor 未连接");
        return std::wstring(buf);
    }

    case CK_ModeLabel:
        return L"Winlogon overlay";

    case CK_Text:
        return c.text;

    default:
        return std::wstring();
    }
}

static bool IsJustifySpace(wchar_t ch)
{
    return ch == L' ' || ch == L'\u3000';
}

// 无空格 Justify 的字距单位：一个 UTF-16 码元算一个字，代理对算一个字
// （BMP 内的中文每字一个码元；不把代理对拆成两半绘制）。
static size_t JustifyUnitLength(const std::wstring& text, size_t i)
{
    if (i + 1 < text.size() && text[i] >= 0xD800 && text[i] <= 0xDBFF &&
        text[i + 1] >= 0xDC00 && text[i + 1] <= 0xDFFF)
        return 2;
    return 1;
}

// 单行文字：按 align 在 [x, x+boxW) 里定位。不用 DrawTextW 是因为 Canvas 里的 TextBlock 不裁剪，
// 文本超宽时 WPF 会溢出显示，DrawTextW 会把它裁掉。
// align == 3（Justify）：每行的多余宽度优先按空格数平均摊开；没有空格时（如纯中文）
// 均匀摊到相邻字之间。每一行（包括最后一行 / 单行组件）都撑满 boxW；
// 文字本身已经超宽时退回左对齐（不压缩）。
static void TextLine(HDC dc, const std::wstring& text, int x, int y, int boxW, int align)
{
    if (text.empty())
        return;

    SIZE size = {};
    if (!GetTextExtentPoint32W(dc, text.c_str(), (int)text.size(), &size))
        return;

    if (align == 3)
    {
        if (boxW > size.cx)
        {
            int spaces = 0;
            for (wchar_t ch : text)
                if (IsJustifySpace(ch))
                    ++spaces;

            const int extra = boxW - size.cx;
            if (spaces > 0 && extra > 0)
            {
                const int perSpace = extra / spaces;
                int remaining = extra % spaces;
                int cx = x;
                size_t i = 0;
                while (i < text.size())
                {
                    size_t j = i;
                    while (j < text.size() && !IsJustifySpace(text[j]))
                        ++j;
                    if (j > i)
                    {
                        SIZE run = {};
                        if (GetTextExtentPoint32W(dc, text.c_str() + i, (int)(j - i), &run))
                        {
                            TextOutW(dc, cx, y, text.c_str() + i, (int)(j - i));
                            cx += run.cx;
                        }
                    }
                    while (j < text.size() && IsJustifySpace(text[j]))
                    {
                        SIZE space = {};
                        if (GetTextExtentPoint32W(dc, text.c_str() + j, 1, &space))
                        {
                            TextOutW(dc, cx, y, text.c_str() + j, 1);
                            cx += space.cx;
                        }
                        // 余数从前往后各 +1 px，保证行尾正好落在 x + boxW。
                        cx += perSpace + (remaining > 0 ? 1 : 0);
                        if (remaining > 0)
                            --remaining;
                        ++j;
                    }
                    i = j;
                }
                return;
            }

            // 没有任何空格（如纯中文）：把 extra 均匀摊到相邻字之间，使行尾墨迹接近 x + boxW。
            // 字按 UTF-16 码元计，代理对算一个字（BMP 中文每字一个码元）。
            size_t units = 0;
            for (size_t i = 0; i < text.size(); i += JustifyUnitLength(text, i))
                ++units;
            if (units > 1)
            {
                const int gaps = (int)(units - 1);
                const int perGap = extra / gaps;
                int remaining = extra % gaps;
                int cx = x;
                for (size_t i = 0; i < text.size();)
                {
                    const size_t len = JustifyUnitLength(text, i);
                    SIZE run = {};
                    if (GetTextExtentPoint32W(dc, text.c_str() + i, (int)len, &run))
                    {
                        TextOutW(dc, cx, y, text.c_str() + i, (int)len);
                        cx += run.cx;
                    }
                    i += len;
                    if (i < text.size())
                    {
                        // 余数从前往后各 +1 px，保证行尾正好落在 x + boxW。
                        cx += perGap + (remaining > 0 ? 1 : 0);
                        if (remaining > 0)
                            --remaining;
                    }
                }
                return;
            }
        }
        // 只有一个字 / 没有可扩张的空格：无法拉开，按左对齐兜底。
        TextOutW(dc, x, y, text.c_str(), (int)text.size());
        return;
    }

    int dx = x;
    if (align == 1)
        dx = x + (boxW - size.cx) / 2;
    else if (align == 2)
        dx = x + boxW - size.cx;

    TextOutW(dc, dx, y, text.c_str(), (int)text.size());
}

// Text 里的换行按 WPF TextBlock 的语义拆成多行：\r\n / \r / \n 都算一次换行。
static std::vector<std::wstring> SplitTextLines(const std::wstring& text)
{
    std::vector<std::wstring> lines;
    std::wstring line;
    for (size_t i = 0; i < text.size(); ++i)
    {
        const wchar_t ch = text[i];
        if (ch == L'\r' || ch == L'\n')
        {
            if (ch == L'\r' && i + 1 < text.size() && text[i + 1] == L'\n')
                ++i;
            lines.push_back(line);
            line.clear();
        }
        else
        {
            line.push_back(ch);
        }
    }
    lines.push_back(line);
    return lines;
}

// 一段圆角矩形的路径：四段 AddArc 拼起来，半径按像素取整，四角几何完全相同。
static void AddRoundRectPath(Gdiplus::GraphicsPath& path,
    float left, float top, float right, float bottom, float radius)
{
    float r = radius;
    const float halfW = (right - left) * 0.5f;
    const float halfH = (bottom - top) * 0.5f;
    if (r > halfW) r = halfW;
    if (r > halfH) r = halfH;
    if (r < 0.0f) r = 0.0f;

    const float d = r * 2.0f;
    path.AddArc(left, top, d, d, 180.0f, 90.0f);            // 左上
    path.AddArc(right - d, top, d, d, 270.0f, 90.0f);       // 右上
    path.AddArc(right - d, bottom - d, d, d, 0.0f, 90.0f);  // 右下
    path.AddArc(left, bottom - d, d, d, 90.0f, 90.0f);      // 左下
    path.CloseFigure();
}

// 卡片本体的圆角：GDI+ 路径 + 抗锯齿。
//
// 为什么不用 GDI 的 RoundRect：
//   * 它是整数像素填充，圆角弧线没有覆盖率混合，4 个角一律是台阶（1080p 下半径才 7px，锯齿非常显眼）；
//   * 它的椭圆参数是「宽高」，半径只能落在整数像素上，填充与描边各算一遍内切椭圆，视觉半径不均匀。
//
// GDI+ 这边与 WPF Border.CornerRadius 是同一套几何：四段 AddArc，SmoothingModeAntiAlias 负责
// 边缘覆盖率混合。实测两条要点（都在 Overlay.exe --render-hint 离屏自检里逐像素核对过）：
//   1. 填充用「不透明色」是精确的；GDI+ 对半透明色的抗锯齿会重复混合（1px 的 0x2A 白线会画成
//      两像素宽、亮度约 2 倍）。所以描边沿用原来的做法——先把 #2AFFFFFF 按背景混合成不透明色；
//   2. GDI+ 的坐标是「像素中心在整数上」，路径取 [x-0.5, x+w-0.5] 才正好覆盖像素列 x..x+w-1
//      （GDI 里 (x, x+w) 的语义），否则整张卡片会偏右/偏下一个像素。
// 1px 描边用「外框路径 - 内缩 1px 的内框路径」的奇偶填充环来做，而不是 Pen：
// Pen 的 1px 中轴落在像素边界上会被 AA 摊成两像素，环填充则严格只占最外一像素。
static bool PaintRoundedCardGdiplus(HDC dc, int x, int y, int w, int h, int radius)
{
    if (!g_gdiplusReady || w <= 1 || h <= 1 || radius <= 0)
        return false;

    Gdiplus::Graphics gfx(dc);
    if (gfx.GetLastStatus() != Gdiplus::Ok)
        return false;

    gfx.SetSmoothingMode(Gdiplus::SmoothingModeAntiAlias);
    gfx.SetCompositingMode(Gdiplus::CompositingModeSourceOver);
    gfx.SetCompositingQuality(Gdiplus::CompositingQualityHighQuality);
    gfx.SetPixelOffsetMode(Gdiplus::PixelOffsetModeNone);

    // 覆盖像素列 x..x+w-1、行 y..y+h-1（与 GDI 的 (x, y, x+w, y+h) 完全一致）
    const float left = (float)x - 0.5f;
    const float top = (float)y - 0.5f;
    const float right = (float)(x + w) - 0.5f;
    const float bottom = (float)(y + h) - 0.5f;

    Gdiplus::GraphicsPath body;
    AddRoundRectPath(body, left, top, right, bottom, (float)radius);
    if (body.GetLastStatus() != Gdiplus::Ok)
        return false;

    const Gdiplus::SolidBrush fill(Gdiplus::Color(255,
        (BYTE)GetRValue(CARD_BG),
        (BYTE)GetGValue(CARD_BG),
        (BYTE)GetBValue(CARD_BG)));
    if (gfx.FillPath(&fill, &body) != Gdiplus::Ok)
        return false;

    // 描边：0x2AFFFFFF 与旧 GDI 代码一样先按背景混合（见上面第 1 点），再作为不透明 1px 环填充。
    // 环的内框半径取 radius-1，保证四周环宽一致（WPF 的 BorderThickness=1 也是这个效果）。
    Gdiplus::GraphicsPath inner;
    AddRoundRectPath(inner, left + 1.0f, top + 1.0f, right - 1.0f, bottom - 1.0f,
        (float)radius - 1.0f);

    Gdiplus::GraphicsPath ring(Gdiplus::FillModeAlternate);
    ring.AddPath(&body, FALSE);
    ring.AddPath(&inner, FALSE);

    const COLORREF line = BlendOnBg(CARD_LINE_ARGB, OVERLAY_BG);
    const Gdiplus::SolidBrush ringBrush(Gdiplus::Color(255,
        (BYTE)GetRValue(line), (BYTE)GetGValue(line), (BYTE)GetBValue(line)));
    gfx.FillPath(&ringBrush, &ring);
    gfx.Flush();   // 必须在交回 GDI（TextOut）之前把 GDI+ 缓冲冲掉
    return true;
}

// 提示卡片：圆角矩形 + 三行文字（标题 / 按键序列 / 脚注），三行都不带括号
static void PaintHintCard(HDC dc, const LayoutComponent& c, int x, int y, int w, int h, double scale)
{
    if (w <= 0 || h <= 0)
        return;

    const int radius = (int)lround(HINT_RADIUS * scale);

    // 单独取证（相机）：先画卡片本体，不要裁剪。
    // 原来 SaveDC + IntersectClipRect(x+1, y+1, ...) 把 RoundRect 也一起裁了，
    // 描边最外一像素被切掉半圈，四角看起来更不齐。
    if (!PaintRoundedCardGdiplus(dc, x, y, w, h, radius))
    {
        // GDI+ 不可用（极端情况）时的退化路径：保持原来的整数像素 RoundRect。
        // 注意先取回旧对象再删，别把新画刷/画笔留在 DC 里当悬垂句柄。
        const HBRUSH fill = CreateSolidBrush(CARD_BG);
        const HPEN pen = CreatePen(PS_SOLID, 1, BlendOnBg(CARD_LINE_ARGB, OVERLAY_BG));
        const HGDIOBJ oldBrush = SelectObject(dc, fill);
        const HGDIOBJ oldPen = SelectObject(dc, pen);
        RoundRect(dc, x, y, x + w, y + h, radius * 2, radius * 2);
        SelectObject(dc, oldBrush);
        SelectObject(dc, oldPen);
        DeleteObject(fill);
        DeleteObject(pen);
    }

    // WPF 的 Border 会把超出卡片的内容裁掉（内层 TextBlock 只拿到卡片内宽），GDI 默认不裁，
    // 所以文字部分 SaveDC + 裁剪到卡片内框，画完 RestoreDC。
    const int saved = SaveDC(dc);
    IntersectClipRect(dc, x + 1, y + 1, x + w - 1, y + h - 1);

    const int padX = (int)lround(HINT_PAD_X * scale);
    const int padY = (int)lround(HINT_PAD_Y * scale);
    const int textWidth = w - padX * 2;
    const COLORREF baseColor = c.hasColor ? c.color : BlendOnBg(MUTED_ARGB, OVERLAY_BG);
    const COLORREF accent = BlendOnBg(ACCENT_ARGB, OVERLAY_BG);

    int tx = x + padX;
    int ty = y + padY;

    // 第一行：标题（SemiBold，组件字号）
    HFONT titleFont = GetFont(c.fontFamily, -(int)lround(c.fontSize * scale), FW_SEMIBOLD, false, false);
    SelectObject(dc, titleFont);
    SetTextColor(dc, baseColor);
    TextLine(dc, L"无法恢复？", tx, ty, textWidth, 0);
    ty += FontLineHeight(dc, titleFont) + (int)lround(HINT_TITLE_GAP * scale);

    // 第二行（高亮）：逃生按键序列，字号比正文大 2.5
    HFONT keyFont = GetFont(c.fontFamily, -(int)lround((c.fontSize + HINT_KEY_FONT_DELTA) * scale), FW_SEMIBOLD, false, false);
    SelectObject(dc, keyFont);
    SetTextColor(dc, accent);
    TextLine(dc, GetLayout().escapeHint, tx, ty, textWidth, 0);
    ty += FontLineHeight(dc, keyFont) + (int)lround(HINT_FOOTNOTE_GAP * scale);

    // 第三行：兜底手段，字号比正文小 0.5
    HFONT footFont = GetFont(c.fontFamily, -(int)lround((c.fontSize + HINT_FOOT_FONT_DELTA) * scale), FW_NORMAL, false, false);
    SelectObject(dc, footFont);
    SetTextColor(dc, baseColor);
    TextLine(dc, L"或 Ctrl+Alt+Del 后用系统密码解锁", tx, ty, textWidth, 0);

    if (saved)
        RestoreDC(dc, saved);
}

// ---- 离屏自检 ------------------------------------------------------------
// Overlay.exe --render-hint <输出.bmp> <缩放>
//
// 锁屏 overlay 只能在 Winlogon 安全桌面上显示，本机做交互式截图验证会打断用户，
// 所以留一条「不开窗口、不切桌面、不碰 LogonUI」的离屏渲染入口：进程启动后直接把
// Hint 卡片按给定缩放画进 32bpp 内存位图并写成 BMP，然后退出。
// 验收（圆角抗锯齿）就靠这条路径取证。

static std::vector<std::wstring> SplitCommandLine(const wchar_t* cmdLine)
{
    std::vector<std::wstring> out;
    std::wstring cur;
    bool inQuote = false;

    for (const wchar_t* p = cmdLine; p && *p; ++p)
    {
        const wchar_t c = *p;
        if (c == L'"')
        {
            inQuote = !inQuote;
            continue;
        }
        if (!inQuote && (c == L' ' || c == L'\t'))
        {
            if (!cur.empty())
            {
                out.push_back(cur);
                cur.clear();
            }
            continue;
        }
        cur.push_back(c);
    }
    if (!cur.empty())
        out.push_back(cur);
    return out;
}

// legacy = 强制走 GDI RoundRect 的退化路径，用来和 GDI+ 版本做同参数对照
static int RenderHintCardToBmp(const std::wstring& path, double scale, bool legacy)
{
    if (!(scale > 0.05) || !(scale < 64.0))
        scale = 1.0;

    // 设计稿里 Hint 组件是 384×96，环绕 16 设计像素留白，方便看圆角与背景的过渡
    const int cardW = (int)lround(384.0 * scale);
    const int cardH = (int)lround(96.0 * scale);
    const int margin = (int)lround(16.0 * scale) + 8;
    const int imgW = cardW + margin * 2;
    const int imgH = cardH + margin * 2;
    if (imgW <= 0 || imgH <= 0)
        return 1;

    BITMAPINFO bi = {};
    bi.bmiHeader.biSize = sizeof(BITMAPINFOHEADER);
    bi.bmiHeader.biWidth = imgW;
    bi.bmiHeader.biHeight = -imgH;   // 负高度 = 自上而下，写 BMP 时可整块输出
    bi.bmiHeader.biPlanes = 1;
    bi.bmiHeader.biBitCount = 32;
    bi.bmiHeader.biCompression = BI_RGB;

    void* bits = nullptr;
    HDC screen = GetDC(nullptr);
    HDC mem = CreateCompatibleDC(screen);
    HBITMAP dib = CreateDIBSection(mem, &bi, DIB_RGB_COLORS, &bits, nullptr, 0);
    if (!mem || !dib || !bits)
    {
        if (dib) DeleteObject(dib);
        if (mem) DeleteDC(mem);
        ReleaseDC(nullptr, screen);
        Log("render-hint: CreateDIBSection failed %lu", GetLastError());
        return 1;
    }

    const HGDIOBJ oldBmp = SelectObject(mem, dib);

    HBRUSH bg = CreateSolidBrush(OVERLAY_BG);
    RECT rc = { 0, 0, imgW, imgH };
    FillRect(mem, &rc, bg);
    DeleteObject(bg);

    // 用内置默认布局（escapeHint 是钩子真正认的序列），不去读用户的 settings.json
    g_layout = DefaultLayout();
    g_layoutReady = true;

    // PaintFrame 会先设 TRANSPARENT；这里单独走一遍，否则文字会带一块不透明底色
    SetBkMode(mem, TRANSPARENT);
    if (legacy)
        g_gdiplusReady = false;   // 让 PaintHintCard 退回 GDI RoundRect 路径（仅自检用）

    LayoutComponent card;
    card.kind = CK_Hint;
    card.fontSize = 11.5;
    card.fontFamily = L"Microsoft YaHei UI, Segoe UI";
    card.visible = true;
    PaintHintCard(mem, card, margin, margin, cardW, cardH, scale);

    SelectObject(mem, oldBmp);
    GdiFlush();

    BITMAPFILEHEADER bfh = {};
    BITMAPINFOHEADER bih = bi.bmiHeader;
    bih.biSizeImage = (DWORD)imgW * (DWORD)imgH * 4;
    bfh.bfType = 0x4D42;
    bfh.bfOffBits = sizeof(bfh) + sizeof(bih);
    bfh.bfSize = bfh.bfOffBits + bih.biSizeImage;

    bool ok = false;
    FILE* f = nullptr;
    if (_wfopen_s(&f, path.c_str(), L"wb") == 0 && f)
    {
        ok = fwrite(&bfh, 1, sizeof(bfh), f) == sizeof(bfh) &&
             fwrite(&bih, 1, sizeof(bih), f) == sizeof(bih) &&
             fwrite(bits, 1, bih.biSizeImage, f) == bih.biSizeImage;
        fclose(f);
    }

    DeleteObject(dib);
    DeleteDC(mem);
    ReleaseDC(nullptr, screen);

    Log("render-hint: %ls scale=%.4f card=%dx%d image=%dx%d ok=%d",
        path.c_str(), scale, cardW, cardH, imgW, imgH, (int)ok);
    return ok ? 0 : 1;
}

// ---- 背景（Kind=Background）------------------------------------------------
// 与 WPF 的 OverlayViewModel.RefreshBackground 同一套规则：
//   color           → 纯色填充（按 backgroundOpacity 与遮罩底色混合）
//   image           → GDI+ 解码图片，按 UniformToFill 等比铺满（超出部分居中裁掉）；
//                     路径不可用 / 解码失败时退回纯色（与 LockScreenBackground.Describe 一致）
//   wallpaperEngine → **C++ 侧不支持**，退回纯色。原因：这条路线要 Windows.Graphics.Capture
//                     （WinRT 投影 + D3D11 帧池 + SoftwareBitmap 回读），把这个只有 GDI 的
//                     overlay 改成混合 DirectX 的渲染器成本过高，而且 overlay 还跑在
//                     Winlogon 安全桌面上。动态壁纸背景只由 WPF 遮罩（Topmost 形态）实现，
//                     见 src/Absentia.App/Services/WallpaperCaptureService.cs。
// 背景永远在组件之前画，不参与组件列表的 z-order，也不占 design 坐标。

static Gdiplus::Image* g_bgImage = nullptr;
static IStream* g_bgImageStream = nullptr;    // GDI+ 解码期间必须保持有效，随 Image 一起缓存
static std::wstring g_bgImagePath;
static FILETIME g_bgImageStamp = {};
static std::wstring g_bgImageKey;             // 路径 + 修改时间：判断预缩放副本是否还有效
static Gdiplus::Bitmap* g_bgScaled = nullptr; // 预缩放到窗口尺寸的副本（每秒重画时省掉双三次插值）
static int g_bgScaledW = 0;
static int g_bgScaledH = 0;
static std::wstring g_bgScaledKey;

// 图片模式的诊断去重：路径为空 / 加载失败 / 预缩放失败都只记一次（重画是每秒一次，
// 不去重会把 overlay.log 刷爆），换路径或换了结果才重新记。
static std::wstring g_bgImageDiagKey;

static void ReleaseBackgroundImage()
{
    delete g_bgScaled;
    g_bgScaled = nullptr;
    g_bgScaledW = 0;
    g_bgScaledH = 0;
    g_bgScaledKey.clear();

    delete g_bgImage;
    g_bgImage = nullptr;

    if (g_bgImageStream)
    {
        g_bgImageStream->Release();
        g_bgImageStream = nullptr;
    }

    g_bgImagePath.clear();
    g_bgImageStamp = {};
    g_bgImageKey.clear();
}

// 图片路径归一化：去首尾空白 → 展开 %ENV% → 相对路径按 settings.json 所在目录解析。
// 与 C# 的 LockScreenBackground.ResolveImagePath 对齐（那边先 Trim 再判存在性），
// 另外补两件 C# 不需要、C++ 侧却必须做的事：相对路径基准目录、环境变量展开。
static std::wstring ResolveBackgroundImagePath(const std::wstring& raw)
{
    const size_t begin = raw.find_first_not_of(L" \t\r\n");
    if (begin == std::wstring::npos)
        return std::wstring();
    const size_t end = raw.find_last_not_of(L" \t\r\n");
    std::wstring path = raw.substr(begin, end - begin + 1);

    if (path.find(L'%') != std::wstring::npos)
    {
        wchar_t expanded[1024] = {};
        const DWORD n = ExpandEnvironmentStringsW(path.c_str(), expanded, 1024);
        if (n > 0 && n <= 1024)
            path.assign(expanded, (size_t)n - 1);
    }

    const bool absolute =
        (path.size() >= 2 && path[1] == L':') ||                       // C:\...
        (path.size() >= 2 && path[0] == L'\\' && path[1] == L'\\'); // \\server\share
    if (!absolute && !g_settingsDir.empty())
        path = g_settingsDir + L"\\" + path;
    return path;
}

// 与 C# 的 LockScreenBackground.SupportedImageExtensions 同一份列表（小写、不含点）
static bool HasSupportedImageExtensionW(const std::wstring& path)
{
    const size_t dot = path.find_last_of(L'.');
    const size_t slash = path.find_last_of(L"\\/");
    if (dot == std::wstring::npos || (slash != std::wstring::npos && dot < slash))
        return false;

    std::wstring ext = path.substr(dot + 1);
    for (auto& ch : ext)
        ch = (wchar_t)towlower(ch);

    static const wchar_t* kSupported[] = { L"png", L"jpg", L"jpeg", L"bmp", L"gif", L"webp" };
    for (const wchar_t* known : kSupported)
    {
        if (ext == known)
            return true;
    }
    return false;
}

// 按 opacity 把纯色混到遮罩底色上（opacity=0 等价于不画）
static COLORREF BlendOverlayColor(COLORREF color, double opacity)
{
    if (opacity <= 0.0)
        return OVERLAY_BG;
    if (opacity >= 1.0)
        return color;

    return RGB(
        ColorByte(opacity * GetRValue(color) + (1.0 - opacity) * GetRValue(OVERLAY_BG)),
        ColorByte(opacity * GetGValue(color) + (1.0 - opacity) * GetGValue(OVERLAY_BG)),
        ColorByte(opacity * GetBValue(color) + (1.0 - opacity) * GetBValue(OVERLAY_BG)));
}

// 整块读进内存再解码：Gdiplus::Image::FromFile 会一直占着文件句柄，
// 用户换壁纸 / 移动文件都会失败；内存流没有这个问题（流要随 Image 一起保活）。
static bool ReadImageBytes(const std::wstring& path, std::string& out)
{
    HANDLE h = CreateFileW(path.c_str(), GENERIC_READ,
        FILE_SHARE_READ | FILE_SHARE_WRITE | FILE_SHARE_DELETE,
        nullptr, OPEN_EXISTING, FILE_ATTRIBUTE_NORMAL, nullptr);
    if (h == INVALID_HANDLE_VALUE)
        return false;

    LARGE_INTEGER size = {};
    if (!GetFileSizeEx(h, &size) || size.QuadPart <= 0 || size.QuadPart > (64LL << 20))
    {
        CloseHandle(h);
        return false;
    }

    out.resize((size_t)size.QuadPart);
    DWORD got = 0;
    const BOOL ok = ReadFile(h, out.data(), (DWORD)out.size(), &got, nullptr);
    CloseHandle(h);
    if (!ok || got == 0)
        return false;

    out.resize(got);
    return true;
}

static Gdiplus::Image* AcquireBackgroundImage(const std::wstring& path)
{
    if (!g_gdiplusReady || path.empty())
        return nullptr;

    const FILETIME stamp = FileStamp(path);
    if (g_bgImage && !g_bgImagePath.empty() &&
        _wcsicmp(g_bgImagePath.c_str(), path.c_str()) == 0 &&
        CompareFileTime(&stamp, &g_bgImageStamp) == 0)
        return g_bgImage;

    ReleaseBackgroundImage();

    if (!HasSupportedImageExtensionW(path))
    {
        // 与 WPF 的 SupportedImageExtensions 对齐：那边遇到 .ico / .avif 会直接当"没有图片"，
        // 这里补一条日志说明原因，然后仍按 GDI+ 的能力尝试解码（解不了会在下面报"解码失败"）。
        Log("background: 图片扩展名不在 WPF 支持列表（png/jpg/jpeg/bmp/gif/webp）里，仍尝试解码：%s",
            Utf8Of(path).c_str());
    }

    std::string bytes;
    if (!ReadImageBytes(path, bytes) || bytes.empty())
    {
        const DWORD err = GetLastError();
        Log("background: 读不到图片 %s（err=%lu：不存在 / 无权限 / 0 字节 / 超过 64MB）",
            Utf8Of(path).c_str(), err);
        return nullptr;
    }

    HGLOBAL memory = GlobalAlloc(GMEM_MOVEABLE, bytes.size());
    if (!memory)
        return nullptr;

    void* target = GlobalLock(memory);
    if (!target)
    {
        GlobalFree(memory);
        return nullptr;
    }
    memcpy(target, bytes.data(), bytes.size());
    GlobalUnlock(memory);

    if (FAILED(CreateStreamOnHGlobal(memory, TRUE, &g_bgImageStream)))
    {
        GlobalFree(memory);
        g_bgImageStream = nullptr;
        return nullptr;
    }

    g_bgImage = Gdiplus::Image::FromStream(g_bgImageStream);
    if (!g_bgImage || g_bgImage->GetLastStatus() != Gdiplus::Ok)
    {
        Log("background: 解码失败 %s（GDI+ status=%d：格式不认识 / 文件截断 / 不支持的颜色空间）",
            Utf8Of(path).c_str(), g_bgImage ? (int)g_bgImage->GetLastStatus() : -1);
        ReleaseBackgroundImage();
        return nullptr;
    }

    g_bgImagePath = path;
    g_bgImageStamp = stamp;
    // 缓存键带上修改时间：同名文件被换成另一张图时，预缩放副本必须跟着失效
    g_bgImageKey = path + L"|" + std::to_wstring(((unsigned long long)stamp.dwHighDateTime << 32) |
        (unsigned long long)stamp.dwLowDateTime);
    Log("background: 加载图片 %s (%ux%u)", Utf8Of(path).c_str(),
        g_bgImage->GetWidth(), g_bgImage->GetHeight());
    return g_bgImage;
}

// UniformToFill 预缩放：一次性把图片插值到窗口尺寸，之后每帧只是一次 1:1 合成。
// （overlay 秒级重画，4K 图每帧双三次插值会明显拖慢时钟。）
static Gdiplus::Bitmap* BuildScaledBackground(Gdiplus::Image* image, int width, int height)
{
    if (!image || !g_gdiplusReady || width <= 0 || height <= 0)
        return nullptr;

    const int srcW = (int)image->GetWidth();
    const int srcH = (int)image->GetHeight();
    if (srcW <= 0 || srcH <= 0)
        return nullptr;

    Gdiplus::Bitmap* scaled = new Gdiplus::Bitmap(width, height, PixelFormat32bppPARGB);
    if (!scaled || scaled->GetLastStatus() != Gdiplus::Ok)
    {
        delete scaled;
        return nullptr;
    }

    Gdiplus::Graphics gfx(scaled);
    if (gfx.GetLastStatus() != Gdiplus::Ok)
    {
        delete scaled;
        return nullptr;
    }

    gfx.SetCompositingMode(Gdiplus::CompositingModeSourceCopy);
    gfx.SetInterpolationMode(Gdiplus::InterpolationModeHighQualityBicubic);
    gfx.SetPixelOffsetMode(Gdiplus::PixelOffsetModeHighQuality);
    gfx.SetSmoothingMode(Gdiplus::SmoothingModeNone);

    const double factor = (std::max)((double)width / srcW, (double)height / srcH);
    const int drawW = (int)lround(srcW * factor);
    const int drawH = (int)lround(srcH * factor);
    const int x = (width - drawW) / 2;
    const int y = (height - drawH) / 2;

    if (gfx.DrawImage(image, Gdiplus::Rect(x, y, drawW, drawH), 0, 0, srcW, srcH, Gdiplus::UnitPixel) != Gdiplus::Ok)
    {
        delete scaled;
        return nullptr;
    }

    gfx.Flush();
    return scaled;
}


// ---- Wallpaper Engine 帧通道（Global\AbsentiaWeFrame）---------------------
// 帧从 Absentia（session 1，普通用户）经命名管道送到 SupervisorSvc（SYSTEM），
// 由服务写进 Global 共享内存；这里只做「读 + 画」，不碰捕获，也不需要 WinRT / D3D。
// 协议见 cp/cp-test/WeFrameShared.h（C++）与 src/Absentia.Core/WinlogonWeFrameProtocol.cs。
//
// 刷新策略：
//   * 主循环每个 tick 只看一眼共享内存头（128 字节），frameCounter 变了才拷像素；
//   * 时钟 / 状态触发的重画直接用上一份本地副本，不会每帧再拷一次；
//   * 超过 kStaleAfterMs 没有新帧（服务没装 / WE 停了 / explorer 重启 / 用户换静态壁纸）
//     就当作「没有帧」，PaintBackground 退回纯色 —— 不白屏，也不会冻住一张旧画面。

static weframe::Reader g_weReader;
static weframe::FrameInfo g_weInfo;
static std::vector<BYTE> g_wePixels;       // 本地副本：绘制期间服务可以继续更新映射
static bool g_weHaveFrame = false;
// 像素内容序号：只有"画面真的换了"才变。心跳重发（锁屏期间 WGC 不出帧时，写者每 500ms
// 推进一次 frameCounter）不会改它，所以心跳不必再拷 11MB —— 只把帧龄刷新一下。
// 旧服务端的头里 contentSeq 恒为 0（那 8 字节原来叫 reserved，memset 过），此时退回用
// frameCounter 当内容键，行为与改造前完全一致。
static uint64_t g_weContentKey = 0;
static bool g_weHaveContentKey = false;
static bool g_weHeartbeatLogged = false;
static ULONGLONG g_weHeartbeatCount = 0;
static bool g_weFresh = false;             // 最近一次判断：这一帧还算"新鲜"（3 秒内）
static ULONGLONG g_weLastFrameTick = 0;    // 最近一次成功拿到新帧的时刻
static ULONGLONG g_weNextOpen = 0;         // 打不开时下次重试的时间
static bool g_weOpenFailLogged = false;
static ULONGLONG g_weOpenFailLoggedAt = 0;
static unsigned long long g_weOpenAttempts = 0;   // 打开尝试次数（日志里看"到底试过没有"）
static bool g_weForcePoll = false;         // 探针模式要无视布局直接轮询
static bool g_weFallbackLogged = false;
static const char* g_weFallbackReason = nullptr;  // 当前退回纯色的原因（同一原因只记一次）
static ULONGLONG g_weRetryPaintAt = 0;     // 已退回纯色：到点强制重画一次，把 WE 画面换回来
static ULONGLONG g_weDrawFailLoggedAt = 0; // DrawWeFrame 失败日志限流
static ULONGLONG g_weCopyFailLoggedAt = 0; // 像素拷贝被写者打断的日志限流
static ULONGLONG g_weSolidSince = 0;       // 从什么时候开始退成纯色（0 = 现在画的是 WE 帧）
static ULONGLONG g_weRetryDelay = 250;     // 退回纯色后强制重画的间隔：250ms 起，逐步退避到 1s
                                           // （一直拿不到帧时别把整屏重画打成 4Hz）
static ULONGLONG g_weReaderOpenTick = 0;   // 映射打开的时刻：用来区分"映射在但一直没有帧"
static bool g_weEmptyLogged = false;       // "映射在但一帧都没有"只记一条

// 当前布局里可见的背景组件是不是 wallpaperEngine
static bool LayoutWantsWeFrame()
{
    const LockLayout& layout = GetLayout();
    for (const auto& c : layout.components)
    {
        if (c.visible && c.kind == CK_Background)
            return c.backgroundMode == BGK_WallpaperEngine;
    }
    return false;
}

// 打开共享内存（懒加载）。
//   allowNow=true  ：绘制路径调用。忽略等待，最多每 200ms 试一次 —— 首屏那次 WM_PAINT
//                    发生在主循环第一次轮询之前，旧版本就在这里判死；现在绘制路径自己也
//                    会打开，首帧就能画上。
//   allowNow=false ：主循环轮询，2s 一次退避，失败不空转。
// 打不开不算"永久失败"：调用方下一次仍会进来，日志按 10 秒限流，不会刷屏。
static bool WeFrameEnsureReader(bool allowNow)
{
    if (g_weReader.IsOpen())
        return true;

    const ULONGLONG now = GetTickCount64();
    if (now < g_weNextOpen)
        return false;

    const ULONGLONG backoff = allowNow ? 200 : 2000;
    g_weNextOpen = now + backoff;
    g_weOpenAttempts++;

    std::wstring error;
    if (g_weReader.Open(error))
    {
        g_weOpenFailLogged = false;
        g_weFallbackLogged = false;
        g_weFallbackReason = nullptr;
        g_weReaderOpenTick = now;
        g_weEmptyLogged = false;

        // 打开就立刻把头的关键字段打出来：现场一眼能看出是"服务没建共享内存"（打不开）
        // 还是"建出来了但服务还没收到帧"（frameReady=0 / frameCounter=0）。
        weframe::FrameInfo info;
        if (weframe::TryReadInfo(g_weReader.header, info))
        {
            Log("weframe: 已打开共享内存 %s（第 %llu 次尝试）owner=pid%lu/session%lu "
                "frameReady=%lu frameCounter=%llu content=%llu size=%ux%u",
                Utf8Of(weframe::MappingName()).c_str(),
                g_weOpenAttempts,
                (unsigned long)info.ownerPid, (unsigned long)info.ownerSession,
                (unsigned long)info.frameReady, (unsigned long long)info.frameCounter,
                (unsigned long long)info.contentSeq,
                (unsigned)info.width, (unsigned)info.height);
        }
        else
        {
            Log("weframe: 已打开共享内存 %s（第 %llu 次尝试；头暂时读不出快照：写者正在写或布局不认）",
                Utf8Of(weframe::MappingName()).c_str(), g_weOpenAttempts);
        }
        return true;
    }

    if (!g_weOpenFailLogged || now - g_weOpenFailLoggedAt > 10000)
    {
        g_weOpenFailLogged = true;
        g_weOpenFailLoggedAt = now;
        Log("weframe: 打不开共享内存（第 %llu 次尝试）：%s —— 背景先退回纯色，"
            "%llu ms 后自动重试（不是永久放弃）",
            g_weOpenAttempts, Utf8Of(error).c_str(), (unsigned long long)backoff);
    }
    return false;
}

static void ReleaseWeFrameSurface();

// 读一次共享内存（必要时懒加载映射、必要时拷像素）。返回 true = 画面来源变了，需要重绘。
// 主循环 tick 与 PaintBackground 都调它：绘制路径也调，才能保证"首次退回纯色"之后每次重画
// 都真的会再试一次 WE，而不是依赖主循环某个条件恰好成立。
static bool WeFramePullOnce(bool allowNow)
{
    bool changed = false;

    if (!WeFrameEnsureReader(allowNow))
    {
        if (g_weFresh)
        {
            g_weFresh = false;
            changed = true;
        }
        return changed;
    }

    const ULONGLONG now = GetTickCount64();

    weframe::FrameInfo info;
    const bool hasInfo = weframe::TryReadInfo(g_weReader.header, info);
    if (hasInfo && info.Ready())
    {
        g_weEmptyLogged = false;

        const bool freshBefore = g_weFresh;
        const uint64_t contentKey = info.contentSeq != 0 ? info.contentSeq : info.frameCounter;
        const bool newPublish = !g_weHaveFrame || info.frameCounter != g_weInfo.frameCounter;
        const bool newContent = !g_weHaveFrame || !g_weHaveContentKey || contentKey != g_weContentKey;

        if (newContent)
        {
            const size_t need = (size_t)info.payloadBytes;
            g_wePixels.resize(need);
            if (weframe::TryReadPixels(g_weReader.header, info, g_wePixels.data(), g_wePixels.size()))
            {
                g_weInfo = info;
                g_weHaveFrame = true;
                g_weHaveContentKey = true;
                g_weContentKey = contentKey;
                g_weLastFrameTick = now;
                changed = true;

                if (info.frameCounter == 1 || info.frameCounter % 300 == 0)
                {
                    Log("weframe: 第 %llu 帧（内容 %llu）%ux%u stride=%u bytes=%u "
                        "writer=pid%lu/session%lu owner=pid%lu/session%lu 直写=%d",
                        (unsigned long long)info.frameCounter, (unsigned long long)info.contentSeq,
                        (unsigned)info.width, (unsigned)info.height,
                        (unsigned)info.stride, (unsigned)info.payloadBytes,
                        (unsigned long)info.writerPid, (unsigned long)info.writerSession,
                        (unsigned long)info.ownerPid, (unsigned long)info.ownerSession,
                        info.DirectWriter() ? 1 : 0);
                }
            }
            else
            {
                // seqlock 撞车：拷 11MB 期间写者又发布了新帧，这份拷贝作废、下一拍重来。
                // 正常链路偶尔发生；如果每 10 秒都在记，说明写者太快 / 拷贝太慢，画面会卡。
                if (now - g_weCopyFailLoggedAt > 10000)
                {
                    g_weCopyFailLoggedAt = now;
                    Log("weframe: 像素拷贝被写者打断（frameCounter=%llu），本拍作废、下一拍重试",
                        (unsigned long long)info.frameCounter);
                }
            }
        }
        else if (newPublish)
        {
            // 心跳：像素没变，只刷新帧龄。之前已经退回纯色的话要把画面恢复回去（changed）。
            g_weInfo = info;
            g_weLastFrameTick = now;
            g_weHeartbeatCount++;
            if (!freshBefore)
                changed = true;

            if (!g_weHeartbeatLogged)
            {
                g_weHeartbeatLogged = true;
                Log("weframe: 收到心跳重发（像素未变，frameCounter=%llu content=%llu）—— "
                    "写者还在，画面保持不动，不会退回纯色",
                    (unsigned long long)info.frameCounter, (unsigned long long)info.contentSeq);
            }
        }
    }

    else if (!g_weEmptyLogged && !g_weHaveFrame && g_weReaderOpenTick != 0 && now - g_weReaderOpenTick > 2000)
    {
        // 映射建出来了、但从来没有任何一帧发布过 —— 卡在"Absentia 没推 / 服务没转存"这一段，
        // 不是 Overlay 读不到共享内存。只记一次，避免每 tick 刷日志。
        // 注意必须带 !g_weHaveFrame：写者每帧都会把 seq 置奇数，撞上那一刻 TryReadInfo 会失败，
        // 不排除掉的话，"正常在出帧"的链路每几秒就会被冤枉一次。
        g_weEmptyLogged = true;
        Log("weframe: 共享内存已映射 %llu ms 但没有任何帧（frameReady=%lu frameCounter=%llu），"
            "问题在服务侧或 Absentia 推帧那一端",
            (unsigned long long)(now - g_weReaderOpenTick),
            (unsigned long)(hasInfo ? info.frameReady : 0),
            (unsigned long long)(hasInfo ? info.frameCounter : 0));
    }

    const bool fresh = g_weHaveFrame && (now - g_weLastFrameTick) <= weframe::kStaleAfterMs;
    if (fresh != g_weFresh)
    {
        g_weFresh = fresh;
        changed = true;
        if (!fresh)
        {
            Log("weframe: %llu ms 没有新帧，背景退回纯色（映射仍打开，新帧一到立刻恢复）",
                (unsigned long long)(now - g_weLastFrameTick));
            // 主循环据此稍后再强制重画一次，别让"退回纯色"停在屏幕上
            g_weRetryPaintAt = now + 250;
        }
    }
    return changed;
}

// 主循环每 tick 调一次（15ms）。返回 true 表示画面来源变了（收到新帧 / 新鲜↔过期切换）需要重绘。
static bool WeFramePollOnce()
{
    bool changed = false;

    if (!g_weForcePoll && !LayoutWantsWeFrame())
    {
        if (g_weReader.IsOpen())
        {
            g_weReader.Close();
            g_wePixels.clear();
            g_wePixels.shrink_to_fit();
            g_weHaveFrame = false;
            g_weFresh = false;
            g_weHaveContentKey = false;
            g_weHeartbeatLogged = false;
            g_weFallbackReason = nullptr;
            g_weRetryPaintAt = 0;
            ReleaseWeFrameSurface();   // 11MB 帧 DIB + 可能的整屏中间层，切走就别占着
            Log("weframe: 背景已不是 wallpaperEngine，关闭帧通道");
            changed = true;
        }
        return changed;
    }

    return WeFramePullOnce(false);
}

// 画帧用的两块离屏表面（缓存起来，避免每帧重新建 DIB）
struct WeFrameSurface
{
    HBITMAP frameBmp = nullptr;   // 帧原始尺寸（32bpp 自上而下，与 BGRA 行序一致）
    HDC frameDc = nullptr;
    void* frameBits = nullptr;
    int frameW = 0;
    int frameH = 0;

    HBITMAP coverBmp = nullptr;   // opacity < 1 时按窗口尺寸合成的中间层
    HDC coverDc = nullptr;
    int coverW = 0;
    int coverH = 0;
};

static WeFrameSurface g_weSurface;

static void ReleaseWeFrameSurface()
{
    if (g_weSurface.frameDc) { DeleteDC(g_weSurface.frameDc); g_weSurface.frameDc = nullptr; }
    if (g_weSurface.frameBmp) { DeleteObject(g_weSurface.frameBmp); g_weSurface.frameBmp = nullptr; }
    g_weSurface.frameBits = nullptr;
    g_weSurface.frameW = 0;
    g_weSurface.frameH = 0;

    if (g_weSurface.coverDc) { DeleteDC(g_weSurface.coverDc); g_weSurface.coverDc = nullptr; }
    if (g_weSurface.coverBmp) { DeleteObject(g_weSurface.coverBmp); g_weSurface.coverBmp = nullptr; }
    g_weSurface.coverW = 0;
    g_weSurface.coverH = 0;
}

static HBITMAP CreateTopDownDib(HDC dc, int width, int height, void** bits)
{
    BITMAPINFO bi = {};
    bi.bmiHeader.biSize = sizeof(BITMAPINFOHEADER);
    bi.bmiHeader.biWidth = width;
    bi.bmiHeader.biHeight = -height;   // 负高度 = 自上而下，和 BGRA 帧的行序一致
    bi.bmiHeader.biPlanes = 1;
    bi.bmiHeader.biBitCount = 32;
    bi.bmiHeader.biCompression = BI_RGB;
    return CreateDIBSection(dc, &bi, DIB_RGB_COLORS, bits, nullptr, 0);
}

static bool PrepareWeFrameSurface(int width, int height)
{
    if (g_weSurface.frameBmp && g_weSurface.frameW == width && g_weSurface.frameH == height)
        return true;

    ReleaseWeFrameSurface();

    HDC screen = GetDC(nullptr);
    g_weSurface.frameDc = CreateCompatibleDC(screen);
    g_weSurface.frameBmp = g_weSurface.frameDc
        ? CreateTopDownDib(g_weSurface.frameDc, width, height, &g_weSurface.frameBits)
        : nullptr;
    ReleaseDC(nullptr, screen);

    if (!g_weSurface.frameDc || !g_weSurface.frameBmp || !g_weSurface.frameBits)
    {
        ReleaseWeFrameSurface();
        Log("weframe: 建帧 DIB 失败 %dx%d err=%lu", width, height, (unsigned long)GetLastError());
        return false;
    }

    SelectObject(g_weSurface.frameDc, g_weSurface.frameBmp);
    g_weSurface.frameW = width;
    g_weSurface.frameH = height;
    return true;
}

static bool PrepareWeCoverSurface(int width, int height)
{
    if (g_weSurface.coverBmp && g_weSurface.coverW == width && g_weSurface.coverH == height)
        return true;

    if (g_weSurface.coverDc) { DeleteDC(g_weSurface.coverDc); g_weSurface.coverDc = nullptr; }
    if (g_weSurface.coverBmp) { DeleteObject(g_weSurface.coverBmp); g_weSurface.coverBmp = nullptr; }
    g_weSurface.coverW = 0;
    g_weSurface.coverH = 0;

    HDC screen = GetDC(nullptr);
    g_weSurface.coverDc = CreateCompatibleDC(screen);
    g_weSurface.coverBmp = g_weSurface.coverDc ? CreateCompatibleBitmap(screen, width, height) : nullptr;
    ReleaseDC(nullptr, screen);

    if (!g_weSurface.coverDc || !g_weSurface.coverBmp)
    {
        if (g_weSurface.coverDc) { DeleteDC(g_weSurface.coverDc); g_weSurface.coverDc = nullptr; }
        if (g_weSurface.coverBmp) { DeleteObject(g_weSurface.coverBmp); g_weSurface.coverBmp = nullptr; }
        Log("weframe: 建不透明中间层失败 %dx%d err=%lu", width, height, (unsigned long)GetLastError());
        return false;
    }

    SelectObject(g_weSurface.coverDc, g_weSurface.coverBmp);
    g_weSurface.coverW = width;
    g_weSurface.coverH = height;
    return true;
}

// 缩放模式：整数倍放大（本机 2560×1080 → 5120×2160 正好 2×）用 COLORONCOLOR。
// 实测 HALFTONE 在 5120×2160 上 ~72ms/帧，超过 15fps 的 66ms 预算；COLORONCOLOR 是
// GDI 的快速路径（约 1/4 时间），2× 最近邻在锁屏背景上看不出明显差别。
// 非整数倍（例如 2560×1080 → 3840×2160）仍用 HALFTONE，画质优先。
static int g_weStretchOverride = 0;   // 0 = 自动；探针用它分别实测两种模式

static int StretchModeFor(double scale)
{
    if (scale >= 1.99 && std::fabs(scale - std::floor(scale + 0.5)) < 0.01)
        return COLORONCOLOR;
    return HALFTONE;
}

// 按 UniformToFill（等比铺满 + 居中裁切）把帧画到 dc 的 rc 区域。
// opacity < 1 时走 AlphaBlend；否则一次 StretchBlt —— 比 GDI+ 每帧重采样便宜得多。
static bool DrawWeFrame(HDC dc, const RECT& rc, double opacity)
{
    if (!g_weFresh || !g_weHaveFrame || g_wePixels.empty())
        return false;
    if (g_weInfo.width == 0 || g_weInfo.height == 0)
        return false;

    const int srcW = (int)g_weInfo.width;
    const int srcH = (int)g_weInfo.height;
    if (!PrepareWeFrameSurface(srcW, srcH))
        return false;

    // 拷进帧 DIB（stride 理论上就是 width*4，但按行拷才不怕服务端将来对齐变化）
    {
        const BYTE* src = g_wePixels.data();
        BYTE* dst = (BYTE*)g_weSurface.frameBits;
        const size_t srcStride = g_weInfo.stride;
        const size_t dstStride = (size_t)srcW * 4;
        for (int y = 0; y < srcH; ++y)
            memcpy(dst + (size_t)y * dstStride, src + (size_t)y * srcStride, dstStride);
    }

    const int winW = rc.right - rc.left;
    const int winH = rc.bottom - rc.top;
    if (winW <= 0 || winH <= 0)
        return false;

    const double scale = (std::max)((double)winW / srcW, (double)winH / srcH);
    const int drawW = (int)lround(srcW * scale);
    const int drawH = (int)lround(srcH * scale);
    const int drawX = (winW - drawW) / 2;   // ≤ 0：超出窗口的部分靠裁剪吃掉
    const int drawY = (winH - drawH) / 2;

    const int saved = SaveDC(dc);
    IntersectClipRect(dc, rc.left, rc.top, rc.right, rc.bottom);

    if (opacity >= 0.999)
    {
        const int mode = g_weStretchOverride != 0 ? g_weStretchOverride : StretchModeFor(scale);
        SetStretchBltMode(dc, mode);
        if (mode == HALFTONE)
            SetBrushOrgEx(dc, 0, 0, nullptr);
        if (!StretchBlt(dc, rc.left + drawX, rc.top + drawY, drawW, drawH,
                g_weSurface.frameDc, 0, 0, srcW, srcH, SRCCOPY))
        {
            const ULONGLONG now = GetTickCount64();
            if (now - g_weDrawFailLoggedAt > 5000)
            {
                g_weDrawFailLoggedAt = now;
                Log("weframe: StretchBlt 失败 err=%lu（src %dx%d -> dst %dx%d @%d,%d mode=%d）",
                    GetLastError(), srcW, srcH, drawW, drawH, rc.left + drawX, rc.top + drawY, mode);
            }
            RestoreDC(dc, saved);
            return false;
        }
    }
    else
    {
        // AlphaBlend 只能 1:1 混合：先缩放到窗口尺寸的中间层，再整块带 alpha 贴回去
        if (!PrepareWeCoverSurface(winW, winH))
        {
            RestoreDC(dc, saved);
            return false;
        }

        SetStretchBltMode(g_weSurface.coverDc, HALFTONE);
        SetBrushOrgEx(g_weSurface.coverDc, 0, 0, nullptr);
        StretchBlt(g_weSurface.coverDc, drawX, drawY, drawW, drawH,
            g_weSurface.frameDc, 0, 0, srcW, srcH, SRCCOPY);

        BLENDFUNCTION blend = {};
        blend.BlendOp = AC_SRC_OVER;
        blend.SourceConstantAlpha = (BYTE)ColorByte(opacity * 255.0);
        blend.AlphaFormat = 0;
        if (!AlphaBlend(dc, rc.left, rc.top, winW, winH,
                g_weSurface.coverDc, 0, 0, winW, winH, blend))
        {
            const ULONGLONG now = GetTickCount64();
            if (now - g_weDrawFailLoggedAt > 5000)
            {
                g_weDrawFailLoggedAt = now;
                Log("weframe: AlphaBlend 失败 err=%lu（%dx%d @%d,%d alpha=%u）",
                    GetLastError(), winW, winH, rc.left, rc.top, (unsigned)blend.SourceConstantAlpha);
            }
            RestoreDC(dc, saved);
            return false;
        }
    }

    RestoreDC(dc, saved);
    return true;
}

// 布局里的背景组件：第一个可见的 kind == background（与 C# 的 LockScreenBackground.Find 同一规则）。
static const LayoutComponent* FindBackgroundComponent(const LockLayout& layout)
{
    for (const auto& c : layout.components)
    {
        if (c.visible && c.kind == CK_Background)
            return &c;
    }
    return nullptr;
}

// ============================================================================
// 视频壁纸：libvlc + vmem（overlay 自己解码本地视频，按 VideoPlacement 铺到窗口）
// ============================================================================
//
// 与上面 wallpaperEngine 帧通道的区别只在「帧从哪来」：那条路是 Absentia 把帧送进共享内存，
// 这条是 overlay 自己用 libvlc 解码 settings.json 的 backgroundWeVideoPath。
//
// 为什么是 vmem 而不是让 libvlc 自己建窗口 / 用 D3D：
//   1. overlay 本来就是一块 GDI 双缓冲画布；vmem 的锁回调直接返回我们 DIB 的像素指针，
//      libvlc 解码后写进去，**一次拷贝都不用**，绘制时直接 StretchBlt 这块 DIB；
//   2. 不需要第二个窗口、不需要 D3D 设备，离屏 --render-frame / --probe-video 也能验证；
//   3. 与 WPF 侧（src/Absentia.App/Services/VideoPlaybackService.cs）同一套思路与同样的日志口径。
//
// 线程模型（重要，改动前先读）：
//   * libvlc 的视频输出线程调 lock / unlock / display。这三个回调里**只做三件事**：
//     认领一块空闲缓冲、标记"这一帧完整了"、递增帧序号。不 PostMessage、不等主线程、
//     不碰 GDI 之外的任何东西 —— 回调被拖住的代价是解码线程停转（画面卡死）。
//   * 主线程（WM_PAINT）只读"最新且完整"的那块缓冲，StretchBlt 到双缓冲 DC；
//     拿不到就跳过这一帧（丢帧好过卡住解码线程）。
//   * 三块缓冲 + 一个临界区保证双方永远不碰同一块内存。状态机：
//     FREE →（lock）→ WRITING →（display）→ READY →（主线程取走）→ READING →（画完）→ FREE
//
// 刷新策略：主循环每 tick 只比较一次帧序号，变了才判 pendingPaint；没有新帧绝不重画
// （锁屏上整屏 StretchBlt 到 5K 屏是十几毫秒的事，不能拿它当 60Hz 的心跳）。

// ---- libvlc 动态载入 -------------------------------------------------------
// 仓库里不带 libvlc 头文件，也不链接 libvlc.lib（避免编译期依赖、版本绑定、
// 以及"用户机器上没装 libvlc 就起不来"）：这里只声明真正用到的那几个原型，
// 运行时 GetProcAddress 取地址。缺库 / 缺符号 = 优雅退回纯色 + 一条日志，绝不崩。

typedef void* VlcInstance;   // libvlc_instance_t*
typedef void* VlcMedia;      // libvlc_media_t*
typedef void* VlcPlayer;     // libvlc_media_player_t*

typedef void* (__cdecl* VlcVideoLockFn)(void* opaque, void** planes);
typedef void (__cdecl* VlcVideoUnlockFn)(void* opaque, void* picture, void* const* planes);
typedef void (__cdecl* VlcVideoDisplayFn)(void* opaque, void* picture);
typedef unsigned (__cdecl* VlcVideoFormatFn)(void** opaque, char* chroma,
    unsigned* width, unsigned* height, unsigned* pitches, unsigned* lines);
typedef void (__cdecl* VlcVideoCleanupFn)(void* opaque);

struct VideoApi
{
    HMODULE module = nullptr;
    bool tried = false;
    bool ok = false;
    VlcInstance instance = nullptr;
    std::wstring loadedFrom;


    VlcInstance (__cdecl* newInstance)(int argc, const char* const* argv) = nullptr;
    void (__cdecl* releaseInstance)(VlcInstance) = nullptr;
    VlcMedia (__cdecl* mediaNewPath)(VlcInstance, const char* path) = nullptr;
    void (__cdecl* mediaRelease)(VlcMedia) = nullptr;
    void (__cdecl* mediaAddOption)(VlcMedia, const char* option) = nullptr;
    VlcPlayer (__cdecl* playerNewFromMedia)(VlcMedia) = nullptr;
    void (__cdecl* playerRelease)(VlcPlayer) = nullptr;
    int (__cdecl* playerPlay)(VlcPlayer) = nullptr;
    void (__cdecl* playerStop)(VlcPlayer) = nullptr;
    int (__cdecl* playerSetPause)(VlcPlayer, int doPause) = nullptr;
    void (__cdecl* videoSetCallbacks)(VlcPlayer, VlcVideoLockFn, VlcVideoUnlockFn,
        VlcVideoDisplayFn, void* opaque) = nullptr;
    void (__cdecl* videoSetFormat)(VlcPlayer, const char* chroma,
        unsigned width, unsigned height, unsigned pitch) = nullptr;
    int (__cdecl* videoSetFormatCallbacks)(VlcPlayer, VlcVideoFormatFn, VlcVideoCleanupFn) = nullptr;
};

static VideoApi g_video;

// Overlay.exe 所在目录。安装布局里 Overlay.exe 在 <安装根>\cp\ 子目录，
// libvlc 在 <安装根>\libvlc\win-x64\（安装器带进来的那份，不需要额外引入新库）。
static std::wstring ExeDirectory()
{
    wchar_t buf[MAX_PATH * 2] = {};
    const DWORD n = GetModuleFileNameW(nullptr, buf, (DWORD)(sizeof(buf) / sizeof(buf[0])));
    if (n == 0 || n >= sizeof(buf) / sizeof(buf[0]))
        return std::wstring();
    const std::wstring path(buf, n);
    const size_t slash = path.find_last_of(L"\\/");
    return slash == std::wstring::npos ? std::wstring() : path.substr(0, slash);
}

// ---- 帧缓冲状态机 ----------------------------------------------------------

static const int VID_BUFFER_COUNT = 3;
enum
{
    VID_FREE = 0,     // 谁都不在用
    VID_WRITING = 1,  // 已交给 libvlc，正在写
    VID_READY = 2,    // 写完了，可以被主线程取走
    VID_READING = 3,  // 主线程正在 StretchBlt，谁都不许动
};

struct VideoBuffer
{
    HBITMAP bmp = nullptr;
    HDC dc = nullptr;
    void* bits = nullptr;
    int state = VID_FREE;
};

static VideoBuffer g_vidBuf[VID_BUFFER_COUNT];
static CRITICAL_SECTION g_vidGate;
static bool g_vidGateReady = false;

// ---------------- 解码输出尺寸：屏幕的整数分之一 ----------------
//
// 现场问题（2026-12-14）：解码输出原来是**固定** 1920×1080，屏幕 5120×2160，
// UniformToFill 之后目标矩形是 5120×2880 → 5120/1920 = 2.667 倍，是**非整数倍**。
// GDI 的 StretchBlt 只有整数倍放大才走 COLORONCOLOR 快速路径；2.667 倍被判成
// "需要过滤"，走 HALFTONE，本机实测 72ms/帧（≈14fps），这就是用户看到的低帧率。
//
// 现在按「目标矩形 / 整数倍」反推解码尺寸（本机 5120×2880 的目标矩形）：
//   factor=2 → 2560×1440，factor=4 → 1280×720，两者都是严格的整数倍，
//   贴图走 COLORONCOLOR（≈10ms/帧，这个数字由 --probe-video 每次实测刷新）。
//
// 两条约束必须保住：
//   1. libvlc 的 vmem 只能通过 libvlc_video_set_format 建立 chroma/pitch；它给出的尺寸
//      与 format 回调返回的尺寸一旦不一致，实测画面会被按两套行距打散成乱码 ——
//      所以尺寸在**起播前**算好，一次播放里不再变（换尺寸就换播放器）。
//   2. 目标矩形由视频真实比例决定，而首帧之前还不知道比例，所以先用上次学到的比例
//      （默认 16:9）；比例真的不同只会失去"整数倍"，不会画错（见 DrawVideoFrame）。
static int g_vidOutW = 0;               // 解码输出尺寸（= vmem 缓冲尺寸），起播前算好
static int g_vidOutH = 0;
static int g_vidAspectW = 16;           // 上次学到的视频比例（默认 16:9），用于下次起播
static int g_vidAspectH = 9;

// 目标长边上限（越大越清楚、越吃 CPU）。默认 2560 = 本机 5120×2880 的 1/2；
// 想更省就设 ABSENTIA_VIDEO_MAX_LONGSIDE=1920（→ 1280×720，4×）。
static const int VID_OUT_MAX_LONGSIDE_DEFAULT = 2560;
static const int VID_OUT_MIN_WIDTH = 960;

static void VidComputeOutputSize(int* outW, int* outH)
{
    // 显式覆盖（排查 / A-B 实测用）：ABSENTIA_VIDEO_BUFFER=1920x1080
    const std::wstring forced = EnvValue(L"ABSENTIA_VIDEO_BUFFER");
    if (!forced.empty())
    {
        int w = 0, h = 0;
        if (swscanf_s(forced.c_str(), L"%dx%d", &w, &h) == 2 && w >= 16 && h >= 16)
        {
            *outW = w & ~1;
            *outH = h & ~1;
            Log("video: 解码输出尺寸被 ABSENTIA_VIDEO_BUFFER 强制为 %dx%d（不走整数倍逻辑）", *outW, *outH);
            return;
        }
    }

    int maxLongSide = VID_OUT_MAX_LONGSIDE_DEFAULT;
    const std::wstring cap = EnvValue(L"ABSENTIA_VIDEO_MAX_LONGSIDE");
    if (!cap.empty())
    {
        const int v = _wtoi(cap.c_str());
        if (v >= 320)
            maxLongSide = v;
    }

    const int screenW = GetSystemMetrics(SM_CXSCREEN);
    const int screenH = GetSystemMetrics(SM_CYSCREEN);
    if (screenW < 320 || screenH < 240)
    {
        *outW = 1920;
        *outH = 1080;
        Log("video: 屏幕尺寸异常（%dx%d），解码输出退回 1920x1080", screenW, screenH);
        return;
    }

    // 目标矩形：UniformToFill（等比铺满 + 居中裁切），与 DrawVideoFrame 的摆放一致
    const double aspectW = g_vidAspectW > 0 ? g_vidAspectW : 16.0;
    const double aspectH = g_vidAspectH > 0 ? g_vidAspectH : 9.0;
    const double fit = (std::max)(screenW / aspectW, screenH / aspectH);
    const int destW = (int)lround(aspectW * fit);
    const int destH = (int)lround(aspectH * fit);

    // 从 1 开始找第一个「整除目标矩形、宽不超过上限、又不太小」的因子
    for (int factor = 1; factor <= 8; ++factor)
    {
        if (destW % factor != 0 || destH % factor != 0)
            continue;
        const int w = destW / factor;
        const int h = destH / factor;
        if (w < VID_OUT_MIN_WIDTH || h < 240)
            break;      // 再往下只会更糊，交给下面的等比兜底
        if (w > maxLongSide)
            continue;   // 太大：继续往下除

        *outW = w;
        *outH = h;
        Log("video: 解码输出 %dx%d = 目标矩形 %dx%d 的 1/%d（屏幕 %dx%d，视频比例 %d:%d，"
            "长边上限 %d）→ StretchBlt 是严格 %d 倍，走 COLORONCOLOR",
            w, h, destW, destH, factor, screenW, screenH,
            g_vidAspectW, g_vidAspectH, maxLongSide, factor);
        return;
    }

    // 屏幕尺寸没法整除（例如 3440×1440）：退回"长边不超过上限"的等比尺寸。
    // 这条路径仍是非整数倍 → 会走 HALFTONE，日志里留一条证据。
    const double shrink = (double)maxLongSide / (double)(std::max)(destW, destH);
    const int w = (int)lround(destW * (shrink < 1.0 ? shrink : 1.0)) & ~1;
    const int h = (int)lround(destH * (shrink < 1.0 ? shrink : 1.0)) & ~1;
    *outW = (std::max)(w, 320);
    *outH = (std::max)(h, 180);
    Log("video: 屏幕 %dx%d 与目标矩形 %dx%d 没有可用的整数因子，解码输出退回 %dx%d"
        "（非整数倍 → StretchBlt 走 HALFTONE；可用 ABSENTIA_VIDEO_MAX_LONGSIDE 调上限）",
        screenW, screenH, destW, destH, *outW, *outH);
}

// 起播前调用一次；已经算过就直接用（一次播放里尺寸不能变）。
static void VidEnsureOutputSize()
{
    if (g_vidOutW > 0 && g_vidOutH > 0)
        return;
    VidComputeOutputSize(&g_vidOutW, &g_vidOutH);
}

static int g_vidBufferW = 0;            // 当前缓冲尺寸（= vmem 输出尺寸）
static int g_vidBufferH = 0;
// 视频真实尺寸：只认 format 回调**第一次**报上来的值。libvlc 会在一次播放里多次调这个回调，
// 后几次报的是它自己算出来的"显示尺寸"（实测 800x400 的视频会变成 800x418，高度多 18px），
// 拿它当比例会让摆放和画面都纵向拉伸。
static int g_vidSourceW = 0;
static int g_vidSourceH = 0;
static int g_vidCurrent = -1;           // 最新一块 READY（主线程要画的就是它）
static int g_vidWriting = -1;           // lock 交出去、还没 display 的那块

static volatile LONG g_vidStopping = 0;      // Stop 期间回调直接放行，不碰缓冲
static volatile LONG g_vidFrameSeq = 0;      // 每 display 一帧 +1：主循环据此判断"有新帧"
static volatile LONG g_vidFrames = 0;        // 累计帧数（日志 / 探针用）
static volatile LONG g_vidPaintedSeq = 0;    // 已经因为哪一帧重绘过

static VlcPlayer g_vidPlayer = nullptr;
static std::wstring g_vidPath;               // 当前在播的视频（已解析成绝对路径）
static ULONGLONG g_vidStartedAt = 0;
static ULONGLONG g_vidLastFrameAt = 0;
static bool g_vidFresh = false;              // 最近 1s 内有新帧（决定 16ms 还是秒节拍重绘）
static ULONGLONG g_vidNextStartAt = 0;       // 起播失败后的退避
static int g_vidStartFailures = 0;
static ULONGLONG g_vidNextWatchdogAt = 0;
static bool g_vidLibLoadLogged = false;
static std::wstring g_vidDiagKey;            // 绘制诊断去重（同一状态只记一条）
static const char* g_vidFallbackReason = nullptr;
static ULONGLONG g_vidSolidSince = 0;
static ULONGLONG g_vidRetryPaintAt = 0;      // 退回纯色后，到点强制再试一次
static ULONGLONG g_vidRetryDelay = 250;
static ULONGLONG g_vidDrawFailLoggedAt = 0;
static ULONGLONG g_vidFailLoggedAt = 0;

// 起播失败会被重试循环反复撞到（2s→12s 退避）：日志按 10 秒限流，
// 否则一个坏文件能把 overlay.log 写成几万行（历史上 weframe 就吃过这个亏）。
static bool VidShouldLogFailure()
{
    const ULONGLONG now = GetTickCount64();
    if (now - g_vidFailLoggedAt < 10000)
        return false;
    g_vidFailLoggedAt = now;
    return true;
}

static bool VidGateEnsure()
{
    if (g_vidGateReady)
        return true;
    InitializeCriticalSection(&g_vidGate);
    g_vidGateReady = true;
    return true;
}

static void VidReleaseBuffersUnlocked()
{
    for (int i = 0; i < VID_BUFFER_COUNT; ++i)
    {
        // 顺序必须是「先删 DC 再删位图」：位图还选在 DC 里时 DeleteObject 会静默失败
        // （wallpaperEngine 那两块表面也是这个顺序）。
        if (g_vidBuf[i].dc)
        {
            DeleteDC(g_vidBuf[i].dc);
            g_vidBuf[i].dc = nullptr;
        }
        if (g_vidBuf[i].bmp)
        {
            DeleteObject(g_vidBuf[i].bmp);
            g_vidBuf[i].bmp = nullptr;
        }
        g_vidBuf[i].bits = nullptr;
        g_vidBuf[i].state = VID_FREE;
    }
    g_vidBufferW = 0;
    g_vidBufferH = 0;
    g_vidCurrent = -1;
    g_vidWriting = -1;
}

// 建 / 重建解码输出缓冲。只在 format 回调（尺寸变了）和起播兜底时调用。
// 主线程可能正在从旧缓冲 StretchBlt：等它放手（≤500ms）再删，绝不删一块正在被读的 DIB。
static bool VidEnsureBuffers(int width, int height)
{
    if (!VidGateEnsure())
        return false;
    if (width < 2) width = 2;
    if (height < 2) height = 2;

    if (g_vidBufferW == width && g_vidBufferH == height && g_vidBuf[0].bmp != nullptr)
        return true;

    for (int tries = 0; tries < 50; ++tries)
    {
        bool busy = false;
        EnterCriticalSection(&g_vidGate);
        for (int i = 0; i < VID_BUFFER_COUNT; ++i)
        {
            if (g_vidBuf[i].state == VID_READING || g_vidBuf[i].state == VID_WRITING)
                busy = true;
        }
        LeaveCriticalSection(&g_vidGate);
        if (!busy)
            break;
        Sleep(10);
    }

    VideoBuffer fresh[VID_BUFFER_COUNT];
    bool ok = true;
    HDC screen = GetDC(nullptr);
    for (int i = 0; i < VID_BUFFER_COUNT && ok; ++i)
    {
        fresh[i].dc = CreateCompatibleDC(screen);
        if (!fresh[i].dc)
        {
            ok = false;
            break;
        }
        fresh[i].bmp = CreateTopDownDib(fresh[i].dc, width, height, &fresh[i].bits);
        if (!fresh[i].bmp || !fresh[i].bits)
        {
            ok = false;
            break;
        }
        SelectObject(fresh[i].dc, fresh[i].bmp);
        fresh[i].state = VID_FREE;
    }
    ReleaseDC(nullptr, screen);

    if (!ok)
    {
        for (int i = 0; i < VID_BUFFER_COUNT; ++i)
        {
            if (fresh[i].dc) DeleteDC(fresh[i].dc);
            if (fresh[i].bmp) DeleteObject(fresh[i].bmp);
        }
        Log("video: 建 %dx%d 解码缓冲失败 err=%lu → 背景退回纯色", width, height,
            (unsigned long)GetLastError());
        return false;
    }

    EnterCriticalSection(&g_vidGate);
    VidReleaseBuffersUnlocked();
    for (int i = 0; i < VID_BUFFER_COUNT; ++i)
        g_vidBuf[i] = fresh[i];
    g_vidBufferW = width;
    g_vidBufferH = height;
    LeaveCriticalSection(&g_vidGate);
    return true;
}

// 停播时**不销毁**解码缓冲：所有缓冲尺寸固定，留着下次起播直接复用（省掉重建 3 块 DIB 的
// 抖动）；更重要的是，libvlc 偶尔会在 player_release 之后再写一次已交出去的指针，
// 销毁 DIB 就等于把悬空指针递给它 —— 进程退出时由系统统一回收，比手工删安全。
static void VidResetBufferStates()
{
    if (!g_vidGateReady)
        return;
    EnterCriticalSection(&g_vidGate);
    for (int i = 0; i < VID_BUFFER_COUNT; ++i)
        g_vidBuf[i].state = VID_FREE;
    g_vidCurrent = -1;
    g_vidWriting = -1;
    LeaveCriticalSection(&g_vidGate);
}

// 只在进程退出时调用（正常路径不需要）。留在这里是为了让 --probe-video 这类
// 反复起停的自检也不留 GDI 句柄。
static void VidReleaseBuffers()
{
    if (!g_vidGateReady)
        return;
    EnterCriticalSection(&g_vidGate);
    VidReleaseBuffersUnlocked();
    LeaveCriticalSection(&g_vidGate);
}

// ---- vmem 回调（libvlc 的视频输出线程）-------------------------------------

static void* __cdecl VidLockCb(void* opaque, void** planes)
{
    (void)opaque;
    const bool stopping = InterlockedCompareExchange(&g_vidStopping, 1, 1) != 0;

    int pick = -1;
    EnterCriticalSection(&g_vidGate);
    if (!stopping)
    {
        for (int i = 0; i < VID_BUFFER_COUNT; ++i)
        {
            if (g_vidBuf[i].bits != nullptr && g_vidBuf[i].state == VID_FREE)
            {
                pick = i;
                break;
            }
        }

        // 三块都在用（主线程正在贴 + 刚显示完 + 刚写完）：抢一块不是当前画面的，
        // 宁可丢一帧，也不阻塞解码线程 —— 阻塞会连带把整条播放流水线卡死。
        if (pick < 0)
        {
            for (int i = 0; i < VID_BUFFER_COUNT; ++i)
            {
                if (g_vidBuf[i].bits != nullptr && g_vidBuf[i].state == VID_READY && i != g_vidCurrent)
                {
                    pick = i;
                    break;
                }
            }
        }
        // 最后兜底：只剩"当前正在读"的那块也交出去（极罕见，画面可能有一帧撕裂，
        // 但比让 libvlc 拿到空指针强）。
        if (pick < 0 && g_vidCurrent >= 0 && g_vidBuf[g_vidCurrent].bits != nullptr)
            pick = g_vidCurrent;

        if (pick >= 0)
        {
            g_vidBuf[pick].state = VID_WRITING;
            g_vidWriting = pick;
        }
    }
    LeaveCriticalSection(&g_vidGate);

    // planes 数组最多 3 项。我们只要 RV32 的一块平面，但**必须把 1/2 也填掉**：
    // libvlc 探测显示模块时（实测依次给 DX11 → DXA9 → I420）会按 I420 的三平面写，
    // 未初始化的 planes[1]/planes[2] 就是野指针，一写就把堆打坏，最后表现成"退出时崩"。
    // 填成同一块内存：真有平面临时被写，也只是写脏我们自己的缓冲，不会越界。
    if (pick < 0)
    {
        // 缓冲还没建出来（或正在停）：交一块**整帧大小**的垃圾桶。
        // 这里绝对不能用小块静态内存：libvlc 拿到指针就会整帧写进去（2560×1440×4 = 14MB），
        // 给 64 字节等于让它踩穿堆 —— 那正是"退出/换视频时随机 0xC0000005"的真正原因。
        // 尺寸按**当前播放实际用到的缓冲**算（g_vidBufferW/H 是唯一事实，g_vidOutW/H 只是
        // 起播前的计划值），只增不减：旧块故意不释放，免得给可能还在用的 libvlc 留悬空指针。
        static void* discard = nullptr;
        static int discardW = 0;
        static int discardH = 0;
        const int needW = g_vidBufferW > 0 ? g_vidBufferW : (g_vidOutW > 0 ? g_vidOutW : 1920);
        const int needH = g_vidBufferH > 0 ? g_vidBufferH : (g_vidOutH > 0 ? g_vidOutH : 1080);
        if (discard == nullptr || needW > discardW || needH > discardH)
        {
            discardW = (std::max)(needW, discardW);
            discardH = (std::max)(needH, discardH);
            discard = VirtualAlloc(nullptr, (SIZE_T)discardW * 4 * discardH,
                MEM_COMMIT | MEM_RESERVE, PAGE_READWRITE);
        }
        planes[0] = discard;
        planes[1] = nullptr;
        planes[2] = nullptr;
        return discard;
    }

    planes[0] = g_vidBuf[pick].bits;
    // 我们只要 RV32 的单平面。1/2 明确置空（不是留野值，也不是指回同一块内存）：
    // libvlc 在 vout 拆除时会沿平面表收尾，指回我们自己的内存等于把 DIB 指针递给它的
    // 释放路径（实测：野值 → 随机崩；指回同一块 → 忙着崩）。
    planes[1] = nullptr;
    planes[2] = nullptr;
    return g_vidBuf[pick].bits;
}

static void __cdecl VidUnlockCb(void* opaque, void* picture, void* const* planes)
{
    // 锁/放是成对的：真正「这一帧完整了」的信号是 display，这里什么都不做，
    // 免得两个回调抢同一块缓冲的状态（WPF 侧也是这么处理的）。
    (void)opaque;
    (void)picture;
    (void)planes;
}

static void __cdecl VidDisplayCb(void* opaque, void* picture)
{
    (void)opaque;

    // 停播之后**一个字节都不要碰**共享状态：停播过程中 libvlc 可能再回调一次（vout 收尾），
    // 这时候再去动缓冲状态机只是给 teardown 添乱。
    if (InterlockedCompareExchange(&g_vidStopping, 1, 1) != 0)
        return;

    int idx = -1;
    EnterCriticalSection(&g_vidGate);
    for (int i = 0; i < VID_BUFFER_COUNT; ++i)
    {
        if (g_vidBuf[i].bits != nullptr && g_vidBuf[i].bits == picture)
        {
            idx = i;
            break;
        }
    }
    if (idx >= 0)
    {
        // 上一块 READY 退役：主线程要的是"最新"，旧的放开给别人写
        if (g_vidCurrent >= 0 && g_vidCurrent != idx && g_vidBuf[g_vidCurrent].state == VID_READY)
            g_vidBuf[g_vidCurrent].state = VID_FREE;

        if (g_vidBuf[idx].state == VID_WRITING || g_vidBuf[idx].state == VID_FREE)
            g_vidBuf[idx].state = VID_READY;
        if (g_vidBuf[idx].state == VID_READY)
            g_vidCurrent = idx;
        if (g_vidWriting == idx)
            g_vidWriting = -1;
    }
    LeaveCriticalSection(&g_vidGate);

    if (idx >= 0)
    {
        g_vidLastFrameAt = GetTickCount64();
        InterlockedIncrement(&g_vidFrames);
        InterlockedIncrement(&g_vidFrameSeq);
    }
}

// vmem 的 format 回调：libvlc 在这里告诉我们「解码器能给出的尺寸」，
// 我们回答「要多大、每行多少字节、几块平面」。
//
// 输出尺寸 = 目标矩形 / 整数倍（见 VidComputeOutputSize，2026-12-14 起不再固定 1920×1080）。
// 锁屏背景不需要 4K 的 CPU 代价；奇数宽高在 YUV→BGRA 转换里容易出半像素黑边。
static unsigned __cdecl VidFormatCb(void** opaque, char* chroma,
    unsigned* width, unsigned* height, unsigned* pitches, unsigned* lines)
{
    (void)opaque;

    const int srcW = (int)(*width);
    const int srcH = (int)(*height);
    // 诊断：chroma 进来 / 出去分别是什么、size 多少（libvlc 对 chroma 的处理不透明，
    // 现场一旦出现"画面只有 1/4 有内容"这类症状，先看这两行）。
    Log("video: format 回调 chroma 入参=[%c%c%c%c] size=%ux%u",
        chroma[0] ? chroma[0] : '?', chroma[1] ? chroma[1] : '?',
        chroma[2] ? chroma[2] : '?', chroma[3] ? chroma[3] : '?',
        (unsigned)srcW, (unsigned)srcH);

    // 只记第一次报上来的真实尺寸（后面几次是 libvlc 自己的"显示尺寸"，会多出 18px 的边）
    if (g_vidSourceW == 0 && srcW > 0 && srcH > 0)
    {
        g_vidSourceW = srcW;
        g_vidSourceH = srcH;

        // 学到真实比例：与本次起播时假设的比例差别超过 2% 就记下来，
        // 下次起播会按它重算解码尺寸（本次不能改 —— set_format 已经生效了）。
        const double oldAspect = (double)g_vidAspectW / (double)g_vidAspectH;
        const double newAspect = (double)srcW / (double)srcH;
        if (std::fabs(newAspect - oldAspect) / oldAspect > 0.02)
        {
            g_vidAspectW = srcW;
            g_vidAspectH = srcH;
            g_vidOutW = 0;   // 下次起播按新比例重算（本次仍用已生效的缓冲尺寸）
            g_vidOutH = 0;
            Log("video: 视频真实比例 %dx%d（与起播假设 %.3f 不同，%.3f），下次起播按新比例重算解码尺寸",
                srcW, srcH, oldAspect, newAspect);
        }
    }

    // 答案必须与 libvlc_video_set_format 给出的完全一致（尺寸 / pitch）。
    // 一旦不一致，vmem 就会按两套行距写，画面被打散成乱码（实测）。
    // 所以这里**只读**起播前算好的 g_vidOutW/H，绝不在这里重新计算。
    VidEnsureOutputSize();
    const int outW = g_vidOutW;
    const int outH = g_vidOutH;

    // chroma 只接受 RV32（32 位 BGRA，小端），与 GDI 的 DIB 行序、WPF 的 Bgra32 都一致。
    // libvlc 给的是 5 字节（4CC + NUL）缓冲；只在这 4 个字节确实不同时才覆盖。
    if (chroma[0] != 'R' || chroma[1] != 'V' || chroma[2] != '3' || chroma[3] != '2')
    {
        // 只写这 4 个字节：libvlc 传进来的是 4CC 缓冲，越界写第 5 个字节没有依据。
        chroma[0] = 'R';
        chroma[1] = 'V';
        chroma[2] = '3';
        chroma[3] = '2';
    }

    *width = (unsigned)outW;
    *height = (unsigned)outH;
    pitches[0] = (unsigned)(outW * 4);
    lines[0] = (unsigned)outH;

    VidEnsureBuffers(outW, outH);
    Log("video: vmem format 回调：解码器给 %ux%u → 固定输出 %dx%d pitch=%d（缓冲 %dx%d，"
        "视频真实尺寸按首次报的 %dx%d 摆位）",
        (unsigned)srcW, (unsigned)srcH, outW, outH, outW * 4, g_vidBufferW, g_vidBufferH,
        g_vidSourceW, g_vidSourceH);
    return 1;   // 1 块平面（RV32）
}

// ---- 载入 / 起播 / 停止 ----------------------------------------------------

static const char* kVideoRequiredSymbols[] = {
    "libvlc_new",
    "libvlc_release",
    "libvlc_media_new_path",
    "libvlc_media_release",
    "libvlc_media_add_option",
    "libvlc_media_player_new_from_media",
    "libvlc_media_player_release",
    "libvlc_media_player_play",
    "libvlc_media_player_stop",
    "libvlc_media_player_set_pause",
    "libvlc_video_set_callbacks",
};

static bool VideoLoadLibrary()
{
    if (g_video.tried)
        return g_video.ok;
    g_video.tried = true;
    VidGateEnsure();

    std::vector<std::wstring> candidates;
    const std::wstring overrideDir = EnvValue(L"ABSENTIA_LIBVLC_DIR");
    if (!overrideDir.empty())
        candidates.push_back(overrideDir + L"\\libvlc.dll");

    const std::wstring exeDir = ExeDirectory();
    if (!exeDir.empty())
    {
        // 安装布局：<安装根>\cp\Overlay.exe → <安装根>\libvlc\win-x64\libvlc.dll
        candidates.push_back(exeDir + L"\\..\\libvlc\\win-x64\\libvlc.dll");
        // overlay 直接在安装根旁边（有些部署形态）
        candidates.push_back(exeDir + L"\\libvlc\\win-x64\\libvlc.dll");
        // 仓库开发形态：<repo>\artifacts\cp-test\Overlay.exe 时用安装目录那份
        candidates.push_back(exeDir + L"\\..\\..\\libvlc\\win-x64\\libvlc.dll");
    }

    std::wstring lastError = L"没有候选路径（拿不到 Overlay.exe 所在目录）";
    for (const auto& dll : candidates)
    {
        if (!FileExistsW(dll.c_str()))
        {
            lastError = L"文件不存在: " + dll;
            continue;
        }

        // 关键：必须用 LOAD_WITH_ALTERED_SEARCH_PATH。libvlc.dll 的依赖 libvlccore.dll
        // 与 plugins\ 都在它自己的目录里，而普通 LoadLibrary 的依赖搜索顺序里**没有**
        // 「被载入 DLL 所在目录」（只有 exe 目录 / 系统目录 / PATH），会直接 126 失败。
        HMODULE mod = LoadLibraryExW(dll.c_str(), nullptr, LOAD_WITH_ALTERED_SEARCH_PATH);
        if (!mod)
        {
            lastError = L"LoadLibraryEx 失败 err=" + std::to_wstring((unsigned long)GetLastError()) +
                L": " + dll;
            continue;
        }

        int missing = 0;
        std::string missingName;
        auto resolve = [mod, &missing, &missingName](FARPROC* slot, const char* name)
        {
            const FARPROC fn = GetProcAddress(mod, name);
            if (!fn)
            {
                missing++;
                if (missingName.empty())
                    missingName = name;
            }
            *slot = fn;
        };

        FARPROC slots[16] = {};
        size_t slotCount = 0;
        for (const char* name : kVideoRequiredSymbols)
            resolve(&slots[slotCount++], name);

        g_video.newInstance = (VlcInstance(__cdecl*)(int, const char* const*))slots[0];
        g_video.releaseInstance = (void(__cdecl*)(VlcInstance))slots[1];
        g_video.mediaNewPath = (VlcMedia(__cdecl*)(VlcInstance, const char*))slots[2];
        g_video.mediaRelease = (void(__cdecl*)(VlcMedia))slots[3];
        g_video.mediaAddOption = (void(__cdecl*)(VlcMedia, const char*))slots[4];
        g_video.playerNewFromMedia = (VlcPlayer(__cdecl*)(VlcMedia))slots[5];
        g_video.playerRelease = (void(__cdecl*)(VlcPlayer))slots[6];
        g_video.playerPlay = (int(__cdecl*)(VlcPlayer))slots[7];
        g_video.playerStop = (void(__cdecl*)(VlcPlayer))slots[8];
        g_video.playerSetPause = (int(__cdecl*)(VlcPlayer, int))slots[9];
        g_video.videoSetCallbacks = (void(__cdecl*)(VlcPlayer, VlcVideoLockFn, VlcVideoUnlockFn,
            VlcVideoDisplayFn, void*))slots[10];

        // 这两个不是必需：有 format 回调才能拿到视频真实尺寸（None/Uniform 的正确性靠它），
        // 没有就退回 set_format 固定 16:9 —— 至少能播，只是非 16:9 的视频比例会不对。
        g_video.videoSetFormat = (void(__cdecl*)(VlcPlayer, const char*, unsigned, unsigned, unsigned))
            GetProcAddress(mod, "libvlc_video_set_format");
        g_video.videoSetFormatCallbacks = (int(__cdecl*)(VlcPlayer, VlcVideoFormatFn, VlcVideoCleanupFn))
            GetProcAddress(mod, "libvlc_video_set_format_callbacks");

        if (missing > 0)
        {
            Log("video: %s 缺少 %d 个必需导出（第一个是 %s）→ 不使用视频壁纸",
                Utf8Of(dll).c_str(), missing, missingName.c_str());
            FreeLibrary(mod);
            continue;
        }
        // vmem 的 chroma / pitch 只能由 set_format 建立，没有它就没法正确取帧；
        // format 回调是可选的（没有就学不到视频真实尺寸，摆放退回"铺满窗口"）。
        if (!g_video.videoSetFormat)
        {
            Log("video: %s 缺少 libvlc_video_set_format → 无法建立 RV32 输出，不使用视频壁纸",
                Utf8Of(dll).c_str());
            FreeLibrary(mod);
            continue;
        }

        g_video.module = mod;
        g_video.loadedFrom = dll;
        g_video.ok = true;
        Log("video: 已载入 libvlc %s（format 回调=%d，set_format=%d）",
            Utf8Of(dll).c_str(), g_video.videoSetFormatCallbacks != nullptr,
            g_video.videoSetFormat != nullptr);
        return true;
    }

    if (!g_vidLibLoadLogged)
    {
        g_vidLibLoadLogged = true;
        Log("video: 找不到可用的 libvlc（最后原因：%s）→ 视频壁纸退回纯色；"
            "安装目录应包含 libvlc\\win-x64\\libvlc.dll + libvlccore.dll + plugins\\",
            Utf8Of(lastError).c_str());
    }
    return false;
}

static bool VideoEnsureInstance()
{
    if (!VideoLoadLibrary())
        return false;
    if (g_video.instance)
        return true;

    // 不传任何参数：plugins 目录由 libvlc 按 libvlc.dll 自己的位置推导，
    // 传 -vvv 之类反而会把 libvlc 的日志刷进我们的 stderr（Winlogon 下是黑洞）。
    g_video.instance = g_video.newInstance(0, nullptr);
    if (!g_video.instance)
    {
        Log("video: libvlc_new 失败（plugins 目录缺失 / libvlccore.dll 版本不匹配）→ 退回纯色");
        return false;
    }
    Log("video: libvlc 实例已创建（pid=%lu session 桌面）", (unsigned long)GetCurrentProcessId());
    return true;
}

// 视频路径归一化：去首尾空白 → 展开 %ENV% → 相对路径按 settings.json 所在目录解析。
// 与图片路径走同一套规则（ResolveBackgroundImagePath），C# 侧用 Path.GetFullPath，
// 在没有 CWD 保证的 SYSTEM 进程里相对路径必须按配置目录解释。
static std::wstring ResolveVideoPath(const std::wstring& raw)
{
    return ResolveBackgroundImagePath(raw);
}

static void VideoStop(const char* why);

// 起播一路视频：每次都新建播放器（停播时已经 release 干净）。
//
// 曾经踩过的坑（务必保住这条约束）：锁回调在"没有可用缓冲"时 **必须** 交出一块整帧大小的
// 内存（8MB），不能给小块静态缓冲 —— libvlc 拿到指针就整帧写进去，给 64 字节会踩穿堆，
// 症状是"换视频 / 退出时随机 0xC0000005"，而且现象漂移（崩在 libvlc 里、崩在 pause、
// 崩在退出），极难定位。见 VidLockCb 的注释。
static bool VideoStart(const std::wstring& path)
{
    if (!VideoEnsureInstance())
        return false;

    if (!FileExistsW(path.c_str()))
    {
        if (g_vidDiagKey != L"missing:" + path)
        {
            g_vidDiagKey = L"missing:" + path;
            Log("video: 视频文件不存在 %s → 退回纯色（文件晚到会自动重试）", Utf8Of(path).c_str());
        }
        return false;
    }

    const std::string utf8 = Utf8Of(path);
    VlcMedia media = g_video.mediaNewPath(g_video.instance, utf8.c_str());
    if (!media)
    {
        if (VidShouldLogFailure())
            Log("video: libvlc_media_new_path 失败 %s", utf8.c_str());
        return false;
    }
    // 锁屏上不能出声；循环交给 libvlc 自己做（比自己监听"播完"再 seek 回去可靠，
    // 而且循环时不重新解析文件头，画面不闪）—— 与 WPF 侧同一个参数。
    g_video.mediaAddOption(media, ":no-audio");
    g_video.mediaAddOption(media, ":input-repeat=65535");

    {
        VlcPlayer player = g_video.playerNewFromMedia(media);
        if (!player)
        {
            g_video.mediaRelease(media);
            if (VidShouldLogFailure())
                Log("video: libvlc_media_player_new_from_media 失败 %s", utf8.c_str());
            return false;
        }

        // 顺序很重要：
        //   1. set_format 建立 vmem 的 chroma(RV32) / 尺寸 / pitch —— 这三个值决定 libvlc 到底
        //      按什么布局往我们的缓冲里写，是唯一事实；
        //   2. format 回调只用来**学习视频真实尺寸**（摆放要用它），回调里回报与 set_format
        //      完全相同的尺寸/pitch（不一致 = 画面被两套行距打散，实测过）。
        VidEnsureOutputSize();   // 每次起播前算；比例变了的话上一轮已经把它清零
        g_video.videoSetCallbacks(player, &VidLockCb, &VidUnlockCb, &VidDisplayCb, nullptr);
        g_video.videoSetFormat(player, "RV32", (unsigned)g_vidOutW, (unsigned)g_vidOutH,
            (unsigned)(g_vidOutW * 4));
        if (g_video.videoSetFormatCallbacks)
            g_video.videoSetFormatCallbacks(player, &VidFormatCb, nullptr);
        VidEnsureBuffers(g_vidOutW, g_vidOutH);
        g_vidPlayer = player;
    }
    g_video.mediaRelease(media);   // 播放器已经持有引用

    // 复位"这一路"的状态（放在 play 之前：format 回调会重新报一次真实尺寸）
    InterlockedExchange(&g_vidStopping, 0);
    InterlockedExchange(&g_vidFrameSeq, 0);
    InterlockedExchange(&g_vidFrames, 0);
    InterlockedExchange(&g_vidPaintedSeq, 0);
    g_vidSourceW = 0;
    g_vidSourceH = 0;
    g_vidLastFrameAt = 0;
    g_vidFresh = false;

    const double begin = QpcNowMs();
    const int rc = g_video.playerPlay(g_vidPlayer);
    const double playMs = QpcNowMs() - begin;
    if (rc != 0)
    {
        if (VidShouldLogFailure())
            Log("video: libvlc_media_player_play 返回 %d（解码器缺失 / 文件损坏 / 不支持的容器）%s",
                rc, utf8.c_str());
        InterlockedExchange(&g_vidStopping, 1);
        // 起播失败：把这个播放器放掉。留着它的话，下一次重试会用新对象覆盖 g_vidPlayer，
        // 旧的播放器和它占的缓冲就永远收不回来了。
        if (g_video.playerStop)
            g_video.playerStop(g_vidPlayer);
        g_video.playerRelease(g_vidPlayer);
        g_vidPlayer = nullptr;
        VidResetBufferStates();
        return false;
    }

    g_vidPath = path;
    g_vidStartedAt = GetTickCount64();
    g_vidNextWatchdogAt = g_vidStartedAt + 1000;
    g_vidDiagKey.clear();
    Log("video: 开始播放 %s（Play() 同步耗时 %.1f ms，输出缓冲 %dx%d，源 %dx%d）",
        utf8.c_str(), playMs, g_vidBufferW, g_vidBufferH, g_vidSourceW, g_vidSourceH);
    return true;
}

static void VideoStop(const char* why)
{
    if (g_vidPlayer == nullptr)
    {
        g_vidPath.clear();
        VidResetBufferStates();
        return;
    }

    // 先置位：vout 线程的 lock/display 看到它就不再认领缓冲
    InterlockedExchange(&g_vidStopping, 1);

    const double begin = QpcNowMs();
    // 先暂停再停：让解码线程在输入被拆掉之前先停下来（少一点"边解码边拆"的窗口）。
    if (g_video.playerSetPause)
        g_video.playerSetPause(g_vidPlayer, 1);
    if (g_video.playerStop)
        g_video.playerStop(g_vidPlayer);
    g_video.playerRelease(g_vidPlayer);   // 同步释放：vout 线程在这里被回收
    g_vidPlayer = nullptr;
    const double stopMs = QpcNowMs() - begin;

    // 只复位状态、不销毁 DIB 也不销毁播放器：尺寸固定，下次起播直接复用
    VidResetBufferStates();

    g_vidPath.clear();
    g_vidLastFrameAt = 0;
    g_vidStartedAt = 0;
    g_vidFresh = false;
    InterlockedExchange(&g_vidFrameSeq, 0);
    InterlockedExchange(&g_vidFrames, 0);
    InterlockedExchange(&g_vidPaintedSeq, 0);
    g_vidSourceW = 0;
    g_vidSourceH = 0;
    Log("video: 已停播（%s，停+释放耗时 %.1f ms）", why, stopMs);
}


// ---- 与布局对齐：什么时候起播 / 停播 / 重启 --------------------------------
//
// 三种触发都要走这里：首次启动、配置热重载（模式 / 路径变了）、文件晚到（%ProgramData%
// 的 we-video-cache 是 Absentia 边扫边写的，overlay 可能先起来）。
// 失败按 2s→4s→…→12s 退避重试，画面停在纯色（绝不黑屏），日志不会刷屏。
static void VideoSyncToLayout()
{
    const LockLayout& layout = GetLayout();
    const LayoutComponent* background = FindBackgroundComponent(layout);
    const bool want = background != nullptr && background->backgroundMode == BGK_WallpaperEngineVideo;

    if (!want)
    {
        if (g_vidPlayer != nullptr || !g_vidPath.empty())
        {
            VideoStop("背景已不是 wallpaperEngineVideo");
            g_vidStartFailures = 0;
            g_vidNextStartAt = 0;
        }
        return;
    }

    const std::wstring desired = ResolveVideoPath(background->backgroundWeVideoPath);
    if (desired.empty())
    {
        if (g_vidDiagKey != L"empty")
        {
            g_vidDiagKey = L"empty";
            Log("video: 模式是 wallpaperEngineVideo 但 backgroundWeVideoPath 为空（settings.json 里是 null / \"\"）"
                " → 退回纯色；请在编辑器里给背景组件选一个视频");
        }
        if (g_vidPlayer != nullptr || !g_vidPath.empty())
            VideoStop("backgroundWeVideoPath 为空");
        return;
    }

    // 已经在放这个文件：什么都不用做（每 tick 都会走到这里，必须便宜）
    if (g_vidPlayer != nullptr && !g_vidPath.empty() && _wcsicmp(g_vidPath.c_str(), desired.c_str()) == 0)
        return;

    if (!g_vidPath.empty() && _wcsicmp(g_vidPath.c_str(), desired.c_str()) != 0)
        VideoStop("backgroundWeVideoPath 变了（配置热重载）");

    const ULONGLONG now = GetTickCount64();
    if (now < g_vidNextStartAt)
        return;

    if (VideoStart(desired))
    {
        g_vidStartFailures = 0;
        g_vidNextStartAt = 0;
        return;
    }

    if (g_vidStartFailures < 6)
        g_vidStartFailures++;
    g_vidNextStartAt = now + (ULONGLONG)(2000 * g_vidStartFailures);
}

// 当前布局里可见的背景组件是不是 wallpaperEngineVideo（离屏自检据此决定要不要等首帧）
static bool LayoutWantsVideoFrame()
{
    const LockLayout& layout = GetLayout();
    const LayoutComponent* background = FindBackgroundComponent(layout);
    return background != nullptr && background->backgroundMode == BGK_WallpaperEngineVideo;
}

// 主循环每 tick 调一次（与 WeFramePollOnce 同一位置）。返回 true = 有新帧，需要重绘。
static bool VideoTick()
{
    VideoSyncToLayout();

    const ULONGLONG now = GetTickCount64();

    // 帧龄：主循环用它决定"16ms 最小间隔"还是"秒节拍"（没有新帧就不该整屏重画）
    g_vidFresh = g_vidPlayer != nullptr && g_vidLastFrameAt != 0 &&
                 now - g_vidLastFrameAt <= 1000;

    // 看门狗：播放器还在，但长时间不出帧（解码器缺失 / 文件读到一半 / 输入卡住）
    // → 重启一次自愈；一直失败就按退避慢速重试，画面停在最后一帧或纯色。
    if (g_vidPlayer != nullptr && now >= g_vidNextWatchdogAt)
    {
        g_vidNextWatchdogAt = now + 1000;
        bool stuck = false;
        ULONGLONG idle = 0;
        if (g_vidLastFrameAt != 0)
        {
            idle = now - g_vidLastFrameAt;
            stuck = idle > 6000;
        }
        else if (g_vidStartedAt != 0)
        {
            idle = now - g_vidStartedAt;
            stuck = idle > 8000;   // 起播到首帧给足 8 秒（4K HEVC 首帧慢）
        }
        if (stuck)
        {
            Log("video: 播放器在跑但 %llu ms 没有新帧 → 重启播放器（第 %d 次重试）",
                (unsigned long long)idle, g_vidStartFailures + 1);
            VideoStop("长时间没有新帧");
            if (g_vidStartFailures < 6)
                g_vidStartFailures++;
            g_vidNextStartAt = now + (ULONGLONG)(2000 * g_vidStartFailures);
        }
    }

    const LONG seq = InterlockedCompareExchange(&g_vidFrameSeq, 0, 0);
    if (seq != InterlockedCompareExchange(&g_vidPaintedSeq, 0, 0))
    {
        InterlockedExchange(&g_vidPaintedSeq, seq);
        return true;
    }
    return false;
}

// 等第一帧真正可读（离屏 --render-frame / --probe-video 用；生产路径不阻塞）。
static bool VideoWaitForFirstFrame(int timeoutMs)
{
    const double begin = QpcNowMs();
    while (QpcNowMs() - begin < (double)timeoutMs)
    {
        VideoSyncToLayout();

        bool ready = false;
        if (g_vidGateReady)
        {
            EnterCriticalSection(&g_vidGate);
            if (g_vidCurrent >= 0 && g_vidBuf[g_vidCurrent].bits != nullptr &&
                g_vidBuf[g_vidCurrent].state == VID_READY)
                ready = true;
            LeaveCriticalSection(&g_vidGate);
        }
        if (ready)
            return true;
        Sleep(10);
    }
    return false;
}

// 进程退出 / 探针收尾：停播 + 释放 libvlc 实例 + 卸 DLL。
// 必须在 DestroyWindow 之前调用：libvlc 的 vout 线程还在跑时卸载它的代码段会直接崩。
static void VideoShutdown()
{
    // 进程退出：只让解码停下来，**不**销毁播放器、不 libvlc_release、不 FreeLibrary。
    // 本机实测这些 teardown 调用会在 libvlc 内部崩（0xC0000005），而进程马上要退出，
    // 句柄/内存/线程都随进程回收 —— 少做一步就是少一个崩溃点。
    VideoStop("进程退出");
    VidReleaseBuffers();   // 进程即将结束：显式还掉 GDI 对象（播放器已经释放，不会再有写者）
    // 故意不 FreeLibrary：libvlc 内部还有若干自己的线程（托盘更新、http、播放列表…），
    // 它们不是 player_release 能 join 掉的；进程马上要退出，卸载它的代码段只会换来
    // "退出瞬间 0xC0000005"。句柄随进程结束一起归还，比手工卸载安全得多。
    g_video.ok = false;
}

// ---- 画面矩形：与 VideoPlacement.Compute 逐行等价 --------------------------
//
// 容器 = 整个窗口客户区（C# 侧是 BackgroundHost 的 ActualWidth/Height，同一个东西）。
// 四种填充方式：None=原始像素 / Fill=拉伸铺满 / Uniform=完整显示居中 / UniformToFill=等比铺满。
// 只有 UniformToFill 会溢出，溢出方向上的位置由 offset（0~1）决定：
//   x = -offsetX * 溢出量（0 = 贴左边/露画面左侧，1 = 贴右边/露右侧，0.5 = 居中）
// 其它三种不裁切，offset 不参与，一律居中 —— 与 src/Absentia.Core/VideoPlacement.cs 一致。
struct VideoPlacementRect
{
    double x;
    double y;
    double width;
    double height;
};

static double VidClampOffset(double value)
{
    if (!(value >= 0.0))   // NaN
        return 0.5;
    if (value > 1.0)
        value = 1.0;
    return value;
}

static VideoPlacementRect ComputeVideoRect(double containerW, double containerH,
    int videoW, int videoH, int stretch, double offsetX, double offsetY)
{
    VideoPlacementRect rect = { 0.0, 0.0, 0.0, 0.0 };
    if (!(containerW > 0.0) || !(containerH > 0.0))
        return rect;

    // 视频尺寸未知（老 libvlc 没有 format 回调 / 解析不出）：退回「铺满窗口居中」，
    // 与 WPF 在 SourceWidth=0 时的兜底完全一致。
    if (videoW <= 0 || videoH <= 0)
    {
        rect.width = containerW;
        rect.height = containerH;
        return rect;
    }

    const double vw = (double)videoW;
    const double vh = (double)videoH;
    switch (stretch)
    {
    case VID_STRETCH_FILL:
        rect.width = containerW;
        rect.height = containerH;
        break;

    case VID_STRETCH_NONE:
        rect.width = vw;
        rect.height = vh;
        break;

    case VID_STRETCH_UNIFORM:
    {
        const double factor = (std::min)(containerW / vw, containerH / vh);
        rect.width = vw * factor;
        rect.height = vh * factor;
        break;
    }

    default:
    {
        const double factor = (std::max)(containerW / vw, containerH / vh);
        rect.width = vw * factor;
        rect.height = vh * factor;
        break;
    }
    }

    if (stretch != VID_STRETCH_UNIFORM_TO_FILL)
    {
        rect.x = (containerW - rect.width) * 0.5;
        rect.y = (containerH - rect.height) * 0.5;
        return rect;
    }

    const double overflowX = (std::max)(0.0, rect.width - containerW);
    const double overflowY = (std::max)(0.0, rect.height - containerH);
    rect.x = -VidClampOffset(offsetX) * overflowX;
    rect.y = -VidClampOffset(offsetY) * overflowY;
    return rect;
}

static bool SaveDibToBmp(const std::wstring& path, const void* bits, int width, int height);

// 把当前帧画到 dc 的 rc 区域。没帧 / 缓冲不可读时返回 false（调用方退回纯色）。
//
// 与 DrawWeFrame 的相同点：都按"目标矩形 + 裁切"贴图，opacity<1 时走 AlphaBlend 中间层。
// 不同点：这里的源缓冲是 libvlc 正在写的同一块内存，必须先按状态机把它摘下来（READING）。
static bool DrawVideoFrame(HDC dc, const RECT& rc, const LayoutComponent& background, double opacity)
{
    static bool onceDumpFrame = true;
    if (!g_vidGateReady)
        return false;

    int idx = -1;
    EnterCriticalSection(&g_vidGate);
    if (g_vidCurrent >= 0 && g_vidBuf[g_vidCurrent].bits != nullptr &&
        g_vidBuf[g_vidCurrent].state == VID_READY)
    {
        idx = g_vidCurrent;
        g_vidBuf[idx].state = VID_READING;   // 画完之前 libvlc 不会碰它
    }
    const int srcW = g_vidBufferW;
    const int srcH = g_vidBufferH;
    LeaveCriticalSection(&g_vidGate);

    if (idx < 0 || srcW <= 0 || srcH <= 0)
        return false;

    // 诊断口子（现场排查"画面颜色/行距不对"时用）：把 libvlc 交过来的这一帧原样存成 BMP，
    // 与最终窗口里的画面分开比，就能判断问题在"解码写入"还是"贴图摆放"。
    //   set ABSENTIA_VIDEO_DUMP=D:	mprame.bmp
    // 只在第一次真正画帧时写一次，不影响正常路径。
    if (onceDumpFrame)
    {
        onceDumpFrame = false;
        const std::wstring dumpPath = EnvValue(L"ABSENTIA_VIDEO_DUMP");
        if (!dumpPath.empty())
        {
            const bool saved = SaveDibToBmp(dumpPath, g_vidBuf[idx].bits, srcW, srcH);
            Log("video: 诊断帧已写出 %s（%dx%d ok=%d）", Utf8Of(dumpPath).c_str(), srcW, srcH, (int)saved);
        }
    }

    const int winW = rc.right - rc.left;
    const int winH = rc.bottom - rc.top;
    bool ok = false;

    if (winW > 0 && winH > 0)
    {
        const VideoPlacementRect place = ComputeVideoRect((double)winW, (double)winH,
            g_vidSourceW, g_vidSourceH, background.backgroundVideoStretch,
            background.backgroundVideoOffsetX, background.backgroundVideoOffsetY);

        if (place.width > 0.5 && place.height > 0.5)
        {
            const int dx = rc.left + (int)lround(place.x);
            const int dy = rc.top + (int)lround(place.y);
            const int dw = (int)lround(place.width);
            const int dh = (int)lround(place.height);

            // 整数倍放大走 COLORONCOLOR：GDI 的快速路径。
            // 实测（本机 5120×2160 屏）HALFTONE 是 72ms/帧、COLORONCOLOR 约 10ms/帧；
            // 解码尺寸现在按"目标矩形 / 整数倍"算（见 VidComputeOutputSize），
            // 所以 2× / 4× 都能落到快速路径上。
            const double scale = (double)dw / (double)srcW;
            const int mode = g_weStretchOverride != 0 ? g_weStretchOverride : StretchModeFor(scale);

            const int saved = SaveDC(dc);
            IntersectClipRect(dc, rc.left, rc.top, rc.right, rc.bottom);

            if (opacity >= 0.999)
            {
                SetStretchBltMode(dc, mode);
                if (mode == HALFTONE)
                    SetBrushOrgEx(dc, 0, 0, nullptr);
                ok = StretchBlt(dc, dx, dy, dw, dh, g_vidBuf[idx].dc, 0, 0, srcW, srcH, SRCCOPY) != FALSE;
                if (!ok)
                {
                    const ULONGLONG now = GetTickCount64();
                    if (now - g_vidDrawFailLoggedAt > 5000)
                    {
                        g_vidDrawFailLoggedAt = now;
                        Log("video: StretchBlt 失败 err=%lu（src %dx%d -> dst %dx%d @%d,%d mode=%d）",
                            (unsigned long)GetLastError(), srcW, srcH, dw, dh, dx, dy, mode);
                    }
                }
            }
            else
            {
                // AlphaBlend 只能 1:1 混合：先缩放到窗口尺寸的中间层，再整块带 alpha 贴回。
                // 中间层与 wallpaperEngine 共用（两种背景模式互斥，不会同时用）。
                if (PrepareWeCoverSurface(winW, winH))
                {
                    RECT cover = { 0, 0, winW, winH };
                    HBRUSH brush = CreateSolidBrush(OVERLAY_BG);
                    FillRect(g_weSurface.coverDc, &cover, brush);   // Uniform/None 留的黑边不该带上一帧残影
                    DeleteObject(brush);

                    SetStretchBltMode(g_weSurface.coverDc, HALFTONE);
                    SetBrushOrgEx(g_weSurface.coverDc, 0, 0, nullptr);
                    StretchBlt(g_weSurface.coverDc, dx - rc.left, dy - rc.top, dw, dh,
                        g_vidBuf[idx].dc, 0, 0, srcW, srcH, SRCCOPY);

                    BLENDFUNCTION blend = {};
                    blend.BlendOp = AC_SRC_OVER;
                    blend.SourceConstantAlpha = (BYTE)ColorByte(opacity * 255.0);
                    blend.AlphaFormat = 0;
                    ok = AlphaBlend(dc, rc.left, rc.top, winW, winH,
                        g_weSurface.coverDc, 0, 0, winW, winH, blend) != FALSE;
                }
            }

            RestoreDC(dc, saved);

            if (ok)
            {
                // 换路径 / 换尺寸 / 换填充方式 / 换位置时记一条：现场一眼能对上"画的是哪一段"
                const std::wstring key = g_vidPath + L"|" + std::to_wstring(srcW) + L"x" +
                    std::to_wstring(srcH) + L"|" + std::to_wstring(background.backgroundVideoStretch) +
                    L"|" + std::to_wstring((int)lround(background.backgroundVideoOffsetX * 1000.0)) +
                    L"|" + std::to_wstring((int)lround(background.backgroundVideoOffsetY * 1000.0)) +
                    L"|" + std::to_wstring(winW) + L"x" + std::to_wstring(winH);
                if (g_vidDiagKey != key)
                {
                    g_vidDiagKey = key;
                    Log("video: 已画视频 %s 源 %dx%d 缓冲 %dx%d stretch=%d offset=%.3f,%.3f"
                        " → dest=(%d,%d %dx%d) 窗口 %dx%d opacity=%.2f",
                        Utf8Of(g_vidPath).c_str(), g_vidSourceW, g_vidSourceH, srcW, srcH,
                        background.backgroundVideoStretch, background.backgroundVideoOffsetX,
                        background.backgroundVideoOffsetY, dx, dy, dw, dh, winW, winH, opacity);
                }
            }
        }
    }

    EnterCriticalSection(&g_vidGate);
    if (g_vidBuf[idx].state == VID_READING)
        g_vidBuf[idx].state = VID_FREE;
    LeaveCriticalSection(&g_vidGate);
    return ok;
}

// 背景是否要「透出下层」：只有显式的 transparent 模式才算。
// none 仍然是「不画背景但窗口不透明」的老语义（= 遮罩底色），不能混为一谈。
static bool LayoutWantsTransparent(const LockLayout& layout)
{
    const LayoutComponent* background = FindBackgroundComponent(layout);
    return background != nullptr && background->backgroundMode == BGK_Transparent;
}

// 本次绘制实际把什么画上了：0=没画 1=纯色 2=图片 3=WE 帧 4=透明（一个像素都没画）
// 5=视频帧（libvlc vmem）。
// --render-frame 自检把它写进日志，测试就能断言"背景到底画了没有、画的是哪一路"。
static int g_bgDrawnMode = 0;

// 背景：在组件之前画，铺满整个窗口
//
// 两条非纯色分支的共同约束（2026-12-13 修）：
//   1. 需要外部资源（共享内存 / 图片文件）时，**在绘制路径里也做懒加载**。首屏那次 WM_PAINT
//      发生在主循环第一次 WeFramePollOnce 之前，那时共享内存往往还没打开；旧版本在这里直接
//      判"没有可用帧"退回纯色。
//   2. 退回纯色不是终态：把原因记进日志，并安排下一次重画继续重试，绝不"判死一次就永不恢复"。
static void PaintBackground(HDC dc, const LockLayout& layout, const RECT& rc)
{
    g_bgDrawnMode = 0;

    const LayoutComponent* background = nullptr;
    for (const auto& c : layout.components)
    {
        if (c.visible && c.kind == CK_Background)
        {
            background = &c;
            break;
        }
    }

    if (!background || background->backgroundMode == BGK_None)
        return;

    if (background->backgroundMode == BGK_Transparent)
    {
        // 透明模式一个像素都不画：整窗由 PaintLayered 用两遍绘制反解 alpha 后
        // 交给 UpdateLayeredWindow。这里保留模式标记供自检断言。
        g_bgDrawnMode = 4;
        return;
    }

    const int width = rc.right - rc.left;
    const int height = rc.bottom - rc.top;
    if (width <= 0 || height <= 0)
        return;

    double opacity = background->backgroundOpacity;
    if (!(opacity > 0.0))
        return;   // NaN / 0：不画
    if (opacity > 1.0)
        opacity = 1.0;

    const COLORREF solid = background->hasBackgroundColor ? background->backgroundColor : OVERLAY_BG;

    if (background->backgroundMode == BGK_Image)
    {
        const std::wstring imagePath = ResolveBackgroundImagePath(background->backgroundImagePath);
        if (imagePath.empty())
        {
            // 最常见的坑：模式切到「图片」但没挑文件（settings.json 里是 null / ""）。
            // 旧版本这里一声不响画纯色，用户看到"整屏纯黑"，日志里一个字都没有。
            if (g_bgImageDiagKey != L"empty")
            {
                g_bgImageDiagKey = L"empty";
                Log("background: image 模式但 backgroundImagePath 为空（settings.json 里是 null / \"\"）"
                    "→ 退回纯色；请在锁屏编辑器里给背景组件选一张图片");
            }
        }
        else
        {
            Gdiplus::Image* image = AcquireBackgroundImage(imagePath);
            if (image)
            {
                // 预缩放副本的缓存键 = 图片缓存键（路径 + 修改时间）+ 目标尺寸：
                // 换了图片文件（哪怕同名）或窗口尺寸变了都会重建，不会一直用旧图。
                const bool scaledValid =
                    g_bgScaled && g_bgScaledW == width && g_bgScaledH == height &&
                    !g_bgScaledKey.empty() && g_bgScaledKey == g_bgImageKey;
                if (!scaledValid)
                {
                    delete g_bgScaled;
                    g_bgScaled = BuildScaledBackground(image, width, height);
                    g_bgScaledW = g_bgScaled ? width : 0;
                    g_bgScaledH = g_bgScaled ? height : 0;
                    g_bgScaledKey = g_bgScaled ? g_bgImageKey : std::wstring();
                    Log("background: 预缩放 %s -> %dx%d ok=%d",
                        Utf8Of(imagePath).c_str(), width, height, (int)(g_bgScaled != nullptr));
                }

                if (g_bgScaled)
                {
                    Gdiplus::Graphics gfx(dc);
                    if (gfx.GetLastStatus() == Gdiplus::Ok)
                    {
                        gfx.SetCompositingMode(Gdiplus::CompositingModeSourceOver);
                        gfx.SetInterpolationMode(Gdiplus::InterpolationModeNearestNeighbor);   // 1:1 合成
                        gfx.SetPixelOffsetMode(Gdiplus::PixelOffsetModeHalf);

                        Gdiplus::ImageAttributes attributes;
                        if (opacity < 0.999)
                        {
                            // Gdiplus::ColorMatrix 是一个 5×5 的 m[5][5] 数组（不是 m00/m11 命名字段）。
                            // 只缩放 α：GDI+ 在这条路径上按非预乘值套矩阵，实测 0.5 → 约 50% 混合，
                            // 与 WPF 的 Opacity 表现一致（2026-12-13 用 --render-frame 实测过）。
                            Gdiplus::ColorMatrix matrix = {};
                            matrix.m[0][0] = 1.0f;
                            matrix.m[1][1] = 1.0f;
                            matrix.m[2][2] = 1.0f;
                            matrix.m[3][3] = (float)opacity;   // α 缩放
                            matrix.m[4][4] = 1.0f;
                            attributes.SetColorMatrix(&matrix);
                        }

                        const Gdiplus::Rect dest(rc.left, rc.top, width, height);
                        if (gfx.DrawImage(g_bgScaled, dest, 0, 0, width, height,
                                Gdiplus::UnitPixel, &attributes) == Gdiplus::Ok)
                        {
                            gfx.Flush();   // 交回 GDI 之前冲掉 GDI+ 缓冲
                            g_bgDrawnMode = 2;

                            // 每次换图 / 换尺寸 / 换透明度记一条：现场就能对照"画的是哪张、画到哪"
                            const std::wstring diagKey = imagePath + L"|" + std::to_wstring(width) + L"x" +
                                std::to_wstring(height) + L"|" + std::to_wstring((int)lround(opacity * 100.0));
                            if (g_bgImageDiagKey != diagKey)
                            {
                                g_bgImageDiagKey = diagKey;
                                Log("background: 已画图片 %s -> dest=(%d,%d %dx%d) 源=%ux%u "
                                    "UniformToFill 居中裁切 opacity=%.2f",
                                    Utf8Of(imagePath).c_str(), rc.left, rc.top, width, height,
                                    image->GetWidth(), image->GetHeight(), opacity);
                            }
                            return;
                        }

                        const std::wstring failKey = L"draw|" + imagePath;
                        if (g_bgImageDiagKey != failKey)
                        {
                            g_bgImageDiagKey = failKey;
                            Log("background: DrawImage 失败 %s（GDI+ status=%d）→ 退回纯色",
                                Utf8Of(imagePath).c_str(), (int)gfx.GetLastStatus());
                        }
                    }
                }
                else
                {
                    const std::wstring failKey = L"scale|" + imagePath;
                    if (g_bgImageDiagKey != failKey)
                    {
                        g_bgImageDiagKey = failKey;
                        Log("background: 预缩放失败 %s（%dx%d）→ 退回纯色",
                            Utf8Of(imagePath).c_str(), width, height);
                    }
                }
            }
            else
            {
                const std::wstring failKey = L"load|" + imagePath;
                if (g_bgImageDiagKey != failKey)
                {
                    g_bgImageDiagKey = failKey;
                    Log("background: image 模式但图片不可用 %s → 退回纯色（原因见上一行）",
                        Utf8Of(imagePath).c_str());
                }
            }
        }

        // 图片不可用：落到下面的纯色（与 WPF 的「退回纯色」一致）
    }

    if (background->backgroundMode == BGK_WallpaperEngine)
    {
        // 帧由 SupervisorSvc（SYSTEM）写进 Global 共享内存，见 WeFrame* 一节。
        // 关键修复点：绘制路径自己也拉一次帧。首屏 WM_PAINT 早于主循环第一次轮询，
        // 那时映射还没打开 —— 这里懒加载打开，打开成功且 frameReady 就当场画上。
        if (!g_weReader.IsOpen() || !g_weFresh)
            WeFramePullOnce(true);

        if (DrawWeFrame(dc, rc, opacity))
        {
            g_bgDrawnMode = 3;
            g_weFallbackReason = nullptr;
            g_weRetryDelay = 250;
            if (g_weSolidSince != 0)
            {
                Log("background: wallpaperEngine 画面恢复（frameCounter=%llu content=%llu %ux%u，"
                    "纯色持续了 %llu ms）",
                    (unsigned long long)g_weInfo.frameCounter, (unsigned long long)g_weInfo.contentSeq,
                    (unsigned)g_weInfo.width, (unsigned)g_weInfo.height,
                    (unsigned long long)(GetTickCount64() - g_weSolidSince));
                g_weSolidSince = 0;
            }
            return;
        }

        // 退回纯色：原因必须能落在日志里，并且同一原因只记一条（重画是每秒一次）
        const char* why = nullptr;
        if (!g_weReader.IsOpen())
            why = "共享内存还没打开（服务没建映射 / 没权限），绘制路径与轮询都会继续重试";
        else if (!g_weHaveFrame)
            why = "映射已打开但还没有任何一帧（frameReady=0 或像素拷贝一直被写者打断）";
        else if (!g_weFresh)
            why = "最后一帧超过 3000ms 没更新（写者不在 / WE 停了）";
        else
            why = "帧数据在，但离屏表面建不出来（见上面 weframe: 建…失败 日志）";

        if (!g_weFallbackLogged || g_weFallbackReason != why)
        {
            g_weFallbackLogged = true;
            g_weFallbackReason = why;
            Log("background: wallpaperEngine 暂不可用 → 先画纯色：%s", why);
        }
        if (g_weSolidSince == 0)
            g_weSolidSince = GetTickCount64();
        // 稍后再强制重画一次：映射刚好在打开 / 首帧刚到这类窗口期通常只有几十毫秒，
        // 到点后绘制路径会重新走这段逻辑，把 WE 画面换回来（不依赖主循环的 changed 标志）。
        // 间隔从 250ms 起逐步退避到 1s：万一 WE 长期不可用，不至于把整屏重画打成 4Hz。
        g_weRetryPaintAt = GetTickCount64() + g_weRetryDelay;
        g_weRetryDelay = (std::min)(g_weRetryDelay * 2, (ULONGLONG)1000);
        // 落到下面的纯色（与 WPF 遮罩的「无首帧时先铺纯色」一致）
    }

    if (background->backgroundMode == BGK_WallpaperEngineVideo)
    {
        // 首屏那次 WM_PAINT 早于主循环第一次 VideoTick：绘制路径也做一次懒启动，
        // 否则第一帧就是纯色（wallpaperEngine 分支当初踩的就是这个坑）。
        // VideoSyncToLayout 在"已经对齐"时只是一次字符串比较，很便宜。
        VideoSyncToLayout();

        if (DrawVideoFrame(dc, rc, *background, opacity))
        {
            g_bgDrawnMode = 5;
            g_vidFallbackReason = nullptr;
            g_vidRetryDelay = 250;
            if (g_vidSolidSince != 0)
            {
                Log("background: 视频壁纸画面恢复（%s，纯色持续了 %llu ms）",
                    Utf8Of(g_vidPath).c_str(),
                    (unsigned long long)(GetTickCount64() - g_vidSolidSince));
                g_vidSolidSince = 0;
            }
            return;
        }

        // 退回纯色：原因必须能落进日志，且同一原因只记一条（重画是每秒一次）
        const char* why = nullptr;
        if (!g_video.ok && g_video.tried)
            why = "libvlc 没载入（见上面 video: 载入失败那条日志）";
        else if (g_vidPlayer == nullptr)
            why = g_vidPath.empty()
                ? "还没有起播（路径为空 / 首次启动还没轮到它）"
                : "播放器已停止，正在按退避重试";
        else if (g_vidLastFrameAt == 0)
            why = "播放器在跑但还没有任何一帧（起播中或解码失败）";
        else
            why = "有帧但缓冲当前不可读（正在重建 / 刚被停掉）";

        if (g_vidFallbackReason != why)
        {
            g_vidFallbackReason = why;
            Log("background: 视频壁纸暂不可用 → 先画纯色：%s", why);
        }
        if (g_vidSolidSince == 0)
            g_vidSolidSince = GetTickCount64();
        // 稍后强制重画一次（与 wallpaperEngine 同一个解药：首次退回纯色不能变成永久黑屏）。
        // 间隔 250ms 起逐步退避到 1s，长期失败也不把整屏重画打成 4Hz。
        g_vidRetryPaintAt = GetTickCount64() + g_vidRetryDelay;
        g_vidRetryDelay = (std::min)(g_vidRetryDelay * 2, (ULONGLONG)1000);
        // 落到下面的纯色
    }

    const HBRUSH brush = CreateSolidBrush(BlendOverlayColor(solid, opacity));
    FillRect(dc, &rc, brush);
    DeleteObject(brush);
    g_bgDrawnMode = 1;
}

static void PaintFrame(HDC dc, const RECT& rc)
{
    const LockLayout& layout = GetLayout();

    // 透明模式例外：底色由调用方准备（PaintLayered 先铺纯黑 / 纯白各一遍），
    // 这里再刷一遍遮罩底色就把两遍的差值抹平了 —— alpha 会整片算成 0。
    if (!LayoutWantsTransparent(layout))
    {
        HBRUSH background = CreateSolidBrush(OVERLAY_BG);
        FillRect(dc, &rc, background);
        DeleteObject(background);
    }

    // 背景组件（Kind=Background）永远先画、铺满整窗：它不参与组件列表的 z-order
    PaintBackground(dc, layout, rc);

    SetBkMode(dc, TRANSPARENT);

    // 设计稿坐标 → 实际屏幕：等比缩放（min）再居中，等价于 WPF Viewbox Uniform
    const double screenW = (double)(rc.right - rc.left);
    const double screenH = (double)(rc.bottom - rc.top);
    const double canvasW = layout.canvasWidth > 1.0 ? layout.canvasWidth : 3413.0;
    const double canvasH = layout.canvasHeight > 1.0 ? layout.canvasHeight : 1440.0;
    double scale = 1.0;
    if (screenW > 0.0 && screenH > 0.0)
        scale = (std::min)(screenW / canvasW, screenH / canvasH);
    if (!(scale > 0.0001))
        scale = 1.0;
    const double offsetX = (screenW - canvasW * scale) * 0.5;
    const double offsetY = (screenH - canvasH * scale) * 0.5;

    const bool present = strcmp(g_state, "present") == 0;
    const bool absent = strcmp(g_state, "absent") == 0;

    SYSTEMTIME st;
    GetLocalTime(&st);

    for (const auto& c : layout.components)
    {
        if (!c.visible)
            continue;

        // 背景已经在最底层画过了，这里跳过（它没有文本内容）
        if (c.kind == CK_Background)
            continue;

        const int px = (int)lround(offsetX + c.x * scale);
        const int py = (int)lround(offsetY + c.y * scale);
        const int pw = (int)lround(c.width * scale);
        const int ph = (int)lround(c.height * scale);
        if (pw < 0)
            continue;

        if (c.kind == CK_Hint)
        {
            PaintHintCard(dc, c, px, py, pw, ph, scale);
            continue;
        }

        const std::wstring text = ComponentText(c, st, present, absent);
        if (text.empty())
            continue;

        // 字重与 WPF 的 ComponentKindFontWeightConverter 一致：Clock / Status 是 Light；
        // 组件级 bold 优先，覆盖 Light/Normal，统一用 FW_BOLD。
        int weight = (c.kind == CK_Clock || c.kind == CK_Status) ? FW_LIGHT : FW_NORMAL;
        if (c.bold)
            weight = FW_BOLD;
        HFONT font = GetFont(c.fontFamily, -(int)lround(c.fontSize * scale), weight, c.italic, c.underline);
        HGDIOBJ oldFont = SelectObject(dc, font);
        SetTextColor(dc, c.hasColor ? c.color : BlendOnBg(FG_ARGB, OVERLAY_BG));

        // 单行仍走原来的绘制路径；含换行时逐行按 align 排，
        // 行高取当前字体 GetTextMetrics 的 tmHeight。Justify 每一行（含末行/单行）都撑满 boxW。
        const std::vector<std::wstring> lines = SplitTextLines(text);
        if (lines.size() == 1)
        {
            TextLine(dc, lines[0], px, py, pw, c.align);
        }
        else
        {
            const int lineHeight = FontLineHeight(dc, font);
            int lineY = py;
            for (size_t i = 0; i < lines.size(); ++i)
            {
                TextLine(dc, lines[i], px, lineY, pw, c.align);
                lineY += lineHeight;
            }
        }
        SelectObject(dc, oldFont);
    }
}

// ============================================================================
//  透明模式：per-pixel alpha 分层窗口
//
//  为什么不用 SetLayeredWindowAttributes(LWA_COLORKEY)：
//    色键只有「全透明 / 全不透明」两种结果。时钟是大字号细笔画，圆角卡片是 GDI+ 抗锯齿，
//    它们的边缘一旦变二值就是硬台阶 —— 在动态壁纸上比原来的不透明遮罩明显更难看。
//
//  为什么不直接 UpdateLayeredWindow + GDI 画进 32bpp DIB：
//    GDI 写字**不写 alpha 通道**，DIB 里的 alpha 永远是 0，分层窗口会整片消失；把文字全改成
//    GDI+ 画又会让排版和 WPF 对不上（HintCard 的逐像素对照会红）。
//
//  所以做两遍绘制反解覆盖率（与内容颜色无关，数学上精确）：
//    第 1 遍铺**黑**底再画一遍 → 像素 = t·C，正好是「预乘 alpha」的颜色；
//    第 2 遍铺**白**底再画一遍 → 像素 = t·C + (1-t)·255；
//    两遍相减：(B - A) = (1-t)·255  ⇒  alpha = 255 - mean(B-A)。
//  得到的 alpha 是连续值，GDI 文字 / GDI+ 圆角 / 抗锯齿边缘都按真实覆盖率还原。
//
//  代价：每次重画画两遍 + 一次逐像素合成（1080p 约 10~20ms，4K 约 50~80ms）。
//  overlay 只在秒边界 / 状态变化时重画（1Hz 量级），可以接受；主循环该有的节流不动。
// ============================================================================

static const COLORREF LAYER_KEY_A = RGB(0, 0, 0);        // 第 1 遍：黑底 = 预乘颜色
static const COLORREF LAYER_KEY_B = RGB(255, 255, 255);  // 第 2 遍：白底 = 预乘颜色 + 剩余覆盖率

struct LayerSurface
{
    HDC dc = nullptr;
    HBITMAP bmp = nullptr;
    HGDIOBJ oldBmp = nullptr;
    void* bits = nullptr;
    int width = 0;
    int height = 0;
};

static LayerSurface g_layerA;      // 黑底那一遍
static LayerSurface g_layerB;      // 白底那一遍
static bool g_layered = false;     // 窗口当前是否以分层（per-pixel alpha）方式呈现
static DWORD g_layerLastError = 0;
static unsigned g_layerPaints = 0;

static void LayerSurfaceRelease(LayerSurface& s)
{
    if (s.dc && s.oldBmp)
        SelectObject(s.dc, s.oldBmp);
    if (s.bmp)
        DeleteObject(s.bmp);
    if (s.dc)
        DeleteDC(s.dc);
    s = LayerSurface();
}

static bool LayerSurfaceEnsure(LayerSurface& s, int width, int height)
{
    if (s.dc && s.width == width && s.height == height)
        return true;

    LayerSurfaceRelease(s);

    HDC screen = GetDC(nullptr);
    s.dc = CreateCompatibleDC(screen);
    if (s.dc)
    {
        BITMAPINFO bi = {};
        bi.bmiHeader.biSize = sizeof(BITMAPINFOHEADER);
        bi.bmiHeader.biWidth = width;
        bi.bmiHeader.biHeight = -height;   // 负高度 = 自上而下，与 UpdateLayeredWindow 的期望一致
        bi.bmiHeader.biPlanes = 1;
        bi.bmiHeader.biBitCount = 32;
        bi.bmiHeader.biCompression = BI_RGB;

        s.bmp = CreateDIBSection(s.dc, &bi, DIB_RGB_COLORS, &s.bits, nullptr, 0);
        if (s.bmp && s.bits)
        {
            s.oldBmp = SelectObject(s.dc, s.bmp);
            s.width = width;
            s.height = height;
        }
        else
        {
            if (s.bmp) DeleteObject(s.bmp);
            s.bmp = nullptr;
            s.bits = nullptr;
            DeleteDC(s.dc);
            s.dc = nullptr;
        }
    }
    ReleaseDC(nullptr, screen);

    return s.dc != nullptr && s.bits != nullptr;
}

struct LayerStats
{
    int transparent = 0;
    int opaque = 0;
    int partial = 0;
};

// 两遍的差值 → alpha，直接写回 A 的 alpha 字节（A 的 RGB 已经是预乘颜色）。
static LayerStats ComposeLayerAlpha(LayerSurface& a, const LayerSurface& b)
{
    LayerStats stats;
    BYTE* pa = (BYTE*)a.bits;
    const BYTE* pb = (const BYTE*)b.bits;
    if (!pa || !pb || a.width <= 0 || a.height <= 0)
        return stats;

    const size_t count = (size_t)a.width * (size_t)a.height;
    for (size_t i = 0; i < count; ++i, pa += 4, pb += 4)
    {
        // 32bpp BI_RGB DIB 的内存布局是 B, G, R, A
        int delta = ((int)pb[0] - (int)pa[0]) + ((int)pb[1] - (int)pa[1]) + ((int)pb[2] - (int)pa[2]);
        delta /= 3;                       // = (1 - 覆盖率) * 255
        if (delta < 0) delta = 0;         // GDI 取整偶尔把差值做到负数，夹掉
        else if (delta > 255) delta = 255;

        const BYTE alpha = (BYTE)(255 - delta);
        pa[3] = alpha;

        if (alpha == 0)
        {
            // 预乘语义：alpha == 0 时 RGB 必须也是 0，否则某些合成器会把颜色漏出来
            pa[0] = 0;
            pa[1] = 0;
            pa[2] = 0;
            ++stats.transparent;
        }
        else if (alpha == 255)
        {
            ++stats.opaque;
        }
        else
        {
            ++stats.partial;
        }
    }
    return stats;
}

// 把整帧按透明语义画两遍、合成、交给 UpdateLayeredWindow。
// 失败时保持上一帧内容（分层窗口不会掉回黑色），只在错误码变化时记一条日志。
static void PaintLayered(HWND hwnd, const RECT& rc)
{
    const int width = rc.right - rc.left;
    const int height = rc.bottom - rc.top;
    if (!hwnd || width <= 0 || height <= 0)
        return;

    if (!LayerSurfaceEnsure(g_layerA, width, height) || !LayerSurfaceEnsure(g_layerB, width, height))
    {
        if (g_layerLastError != (DWORD)-1)
        {
            g_layerLastError = (DWORD)-1;
            Log("layered: 建 %dx%d 分层位图失败 err=%lu —— 透明模式不可用，"
                "窗口会停在上一帧（请改回纯色 / 图片背景）",
                width, height, (unsigned long)GetLastError());
        }
        return;
    }

    const RECT full = { 0, 0, width, height };

    HBRUSH brush = CreateSolidBrush(LAYER_KEY_A);
    FillRect(g_layerA.dc, &full, brush);
    DeleteObject(brush);
    brush = CreateSolidBrush(LAYER_KEY_B);
    FillRect(g_layerB.dc, &full, brush);
    DeleteObject(brush);

    // 分层绘制期间用灰度抗锯齿（见 g_grayscaleText 的说明）
    const double beginMs = QpcNowMs();
    g_grayscaleText = true;
    PaintFrame(g_layerA.dc, full);
    PaintFrame(g_layerB.dc, full);
    g_grayscaleText = false;

    GdiFlush();

    const LayerStats stats = ComposeLayerAlpha(g_layerA, g_layerB);
    const double elapsedMs = QpcNowMs() - beginMs;

    BLENDFUNCTION blend = {};
    blend.BlendOp = AC_SRC_OVER;
    blend.SourceConstantAlpha = 255;
    blend.AlphaFormat = AC_SRC_ALPHA;

    POINT src = { 0, 0 };
    POINT dst = { rc.left, rc.top };
    SIZE size = { width, height };

    if (!UpdateLayeredWindow(hwnd, nullptr, &dst, &size, g_layerA.dc, &src, 0, &blend, ULW_ALPHA))
    {
        const DWORD err = GetLastError();
        if (err != g_layerLastError)
        {
            g_layerLastError = err;
            Log("layered: UpdateLayeredWindow 失败 err=%lu（%dx%d）", (unsigned long)err, width, height);
        }
        return;
    }
    g_layerLastError = 0;

    // 每帧都记会把 overlay.log 刷满：第一次 + 之后每 120 帧（约 2 分钟）记一条。
    ++g_layerPaints;
    if (g_layerPaints == 1 || g_layerPaints % 120 == 0)
    {
        Log("layered: 已提交 %dx%d 预乘帧 #%u（透明 %d / 半透明 %d / 不透明 %d 像素，"
            "背景模式=%d，两遍绘制+合成 %.1fms）",
            width, height, (unsigned)g_layerPaints,
            stats.transparent, stats.partial, stats.opaque, g_bgDrawnMode, elapsedMs);
    }
}

// 背景模式在 settings.json 里被改成 / 改回 transparent 时切换窗口形态。
// 其它模式保持原来的不透明 GDI 双缓冲（行为完全不变）。
static void SyncLayerMode(HWND hwnd)
{
    if (!hwnd)
        return;

    const bool want = LayoutWantsTransparent(GetLayout());
    if (want == g_layered)
        return;

    const LONG_PTR ex = GetWindowLongPtrW(hwnd, GWL_EXSTYLE);
    if (want)
    {
        SetWindowLongPtrW(hwnd, GWL_EXSTYLE, ex | WS_EX_LAYERED);
        g_layered = true;
        g_layerPaints = 0;
        Log("layered: 进入透明模式（WS_EX_LAYERED + UpdateLayeredWindow per-pixel alpha，"
            "不画背景，下层 LogonUI / 壁纸原样透上来）");
        // 分层窗口在第一次 UpdateLayeredWindow 之前是完全不可见的，必须立刻出一帧
        RECT rc;
        GetClientRect(hwnd, &rc);
        PaintLayered(hwnd, rc);
    }
    else
    {
        SetWindowLongPtrW(hwnd, GWL_EXSTYLE, ex & ~WS_EX_LAYERED);
        g_layered = false;
        g_layerPaints = 0;
        Log("layered: 退出透明模式（回到不透明 GDI 双缓冲）");
        InvalidateRect(hwnd, nullptr, TRUE);
        UpdateWindow(hwnd);
    }
}

// 把一块自上而下的 32bpp DIB 写成 BMP（BGRA 顺序原样输出，alpha 那一字节也保留，
// 脚本可以逐像素断言）。--render-frame / --render-layer / 现场截图共用。
static bool SaveDibToBmp(const std::wstring& path, const void* bits, int width, int height)
{
    if (!bits || width <= 0 || height <= 0)
        return false;

    BITMAPFILEHEADER bfh = {};
    BITMAPINFOHEADER bih = {};
    bih.biSize = sizeof(BITMAPINFOHEADER);
    bih.biWidth = width;
    bih.biHeight = -height;
    bih.biPlanes = 1;
    bih.biBitCount = 32;
    bih.biCompression = BI_RGB;
    bih.biSizeImage = (DWORD)width * (DWORD)height * 4;

    bfh.bfType = 0x4D42;
    bfh.bfOffBits = sizeof(bfh) + sizeof(bih);
    bfh.bfSize = bfh.bfOffBits + bih.biSizeImage;

    FILE* f = nullptr;
    if (_wfopen_s(&f, path.c_str(), L"wb") != 0 || !f)
        return false;

    const bool ok = fwrite(&bfh, 1, sizeof(bfh), f) == sizeof(bfh) &&
                    fwrite(&bih, 1, sizeof(bih), f) == sizeof(bih) &&
                    fwrite(bits, 1, bih.biSizeImage, f) == bih.biSizeImage;
    fclose(f);
    return ok;
}

// 离屏整帧自检（不建窗口、不切桌面）：Overlay.exe --render-frame <out.bmp> [宽] [高]
// 用来在没有真实锁屏的情况下检查背景与组件排版；配合环境变量 ABSENTIA_SETTINGS 指定配置：
//   set ABSENTIA_SETTINGS=D:\tmp\bg-settings.json
//   Overlay.exe --render-frame D:\tmp\bg-frame.bmp 1600 675
// 生产路径不会走到这里（命令行为空时行为与以前完全一致）。
static int RenderFrameToBmp(const std::wstring& path, int width, int height)
{
    if (width <= 0) width = 1600;
    if (height <= 0) height = 675;

    BITMAPINFO bi = {};
    bi.bmiHeader.biSize = sizeof(BITMAPINFOHEADER);
    bi.bmiHeader.biWidth = width;
    bi.bmiHeader.biHeight = -height;   // 负高度 = 自上而下，写 BMP 时可整块输出
    bi.bmiHeader.biPlanes = 1;
    bi.bmiHeader.biBitCount = 32;
    bi.bmiHeader.biCompression = BI_RGB;

    void* bits = nullptr;
    HDC screen = GetDC(nullptr);
    HDC mem = CreateCompatibleDC(screen);
    HBITMAP dib = CreateDIBSection(mem, &bi, DIB_RGB_COLORS, &bits, nullptr, 0);
    if (!mem || !dib || !bits)
    {
        if (dib) DeleteObject(dib);
        if (mem) DeleteDC(mem);
        ReleaseDC(nullptr, screen);
        Log("render-frame: CreateDIBSection failed %lu", GetLastError());
        return 1;
    }

    const HGDIOBJ oldBmp = SelectObject(mem, dib);
    RECT rc = { 0, 0, width, height };
    // 离屏自检时也看一眼帧通道，这样 --render-frame 能画出真正收到的 WE 帧。
    // 设 ABSENTIA_RENDER_NO_PREPOLL=1 可以跳过这步 —— 那是为了复现真实首屏顺序
    // （第一次 WM_PAINT 早于主循环第一次 WeFramePollOnce），专门验证 PaintBackground
    // 自己会不会懒加载打开共享内存。
    if (EnvValue(L"ABSENTIA_RENDER_NO_PREPOLL") != L"1")
    {
        WeFramePollOnce();
        // 视频壁纸：这条离屏路径同样要先把播放器拉起来并等到首帧，
        // 否则验的就是"没有帧时会不会退回纯色"，而不是真实画面。
        // 只在背景真的是视频时才等（其它模式不该为此多耗 6 秒）。
        if (LayoutWantsVideoFrame())
        {
            VideoSyncToLayout();
            if (!VideoWaitForFirstFrame(6000))
                Log("render-frame: 6 秒内没等到视频首帧（背景会是纯色；看上面 video: 日志找原因）");
        }
    }

    // 透明模式下 PaintFrame 不再自铺底色：这里先刷黑，BMP 内容才是确定的
    // （等价于「把这一层叠在纯黑上」，组件形状 / 位置照样看得清）。
    if (LayoutWantsTransparent(GetLayout()))
    {
        HBRUSH black = CreateSolidBrush(LAYER_KEY_A);
        FillRect(mem, &rc, black);
        DeleteObject(black);
    }

    PaintFrame(mem, rc);
    SelectObject(mem, oldBmp);
    GdiFlush();

    const bool ok = SaveDibToBmp(path, bits, width, height);

    DeleteObject(dib);
    DeleteDC(mem);
    ReleaseDC(nullptr, screen);

    // 背景分支自己报告一声：0=没画 1=纯色 2=图片 3=WE 帧 4=透明 5=视频帧。
    // 离屏验收就靠这一行断言"背景到底画上了没有"（bmp 像素再复核）。
    static const char* const kBranches[] = { "none", "solid", "image", "weframe", "transparent", "video" };
    const char* branch = (g_bgDrawnMode >= 0 && g_bgDrawnMode <= 5) ? kBranches[g_bgDrawnMode] : "?";
    Log("render-frame: %s %dx%d ok=%d background=%s",
        Utf8Of(path).c_str(), width, height, (int)ok, branch);
    return ok ? 0 : 1;
}



// 视频壁纸离屏探针（不建窗口、不切桌面、不碰 LogonUI）：
//   Overlay.exe --probe-video <秒> [out.bmp] [宽] [高]
// 直接按当前布局起播 backgroundWeVideoPath，统计「首帧耗时 / 累计帧数 / 实际 fps /
// 源尺寸 / 输出缓冲尺寸」，再把当前帧渲染成 BMP。锁屏上肉眼没法看画面时，
// 这一行日志 + 一张 BMP 就是唯一的证据链（与 --probe-weframe 同一个用途）。
// 本进程累计 CPU（内核 + 用户），单位毫秒。用来回答"整数倍之后 CPU 是不是变高了"。
static double ProcessCpuMs()
{
    FILETIME created = {}, exited = {}, kernel = {}, user = {};
    if (!GetProcessTimes(GetCurrentProcess(), &created, &exited, &kernel, &user))
        return 0.0;
    ULARGE_INTEGER k = {}, u = {};
    k.LowPart = kernel.dwLowDateTime;
    k.HighPart = kernel.dwHighDateTime;
    u.LowPart = user.dwLowDateTime;
    u.HighPart = user.dwHighDateTime;
    return (double)(k.QuadPart + u.QuadPart) / 10000.0;   // 100ns → ms
}

static int ProbeVideo(double seconds, const std::wstring& outPath, int bmpWidth, int bmpHeight)
{
    if (!(seconds > 0.0))
        seconds = 5.0;
    if (seconds > 120.0)
        seconds = 120.0;

    const LockLayout& layout = GetLayout();
    const LayoutComponent* background = FindBackgroundComponent(layout);
    Log("video probe: 布局背景 mode=%d path=%s stretch=%d offset=%.3f,%.3f（观察 %.1f 秒）",
        background != nullptr ? background->backgroundMode : -1,
        background != nullptr ? Utf8Of(background->backgroundWeVideoPath).c_str() : "",
        background != nullptr ? background->backgroundVideoStretch : -1,
        background != nullptr ? background->backgroundVideoOffsetX : 0.0,
        background != nullptr ? background->backgroundVideoOffsetY : 0.0,
        seconds);

    const double cpuStartMs = ProcessCpuMs();
    const double begin = QpcNowMs();
    const double deadline = begin + seconds * 1000.0;
    double firstFrameAt = 0.0;
    int peakFrames = 0;   // 累计帧数每路播放都会从 0 重新数，观察期取峰值
    while (QpcNowMs() < deadline)
    {
        // 与真实主循环同一顺序（MaybeReloadLayout 内部限流 3s）：
        // 探针跑着的时候改 settings.json 也能验证"路径变化 → 重启播放器"。
        MaybeReloadLayout();
        VideoSyncToLayout();
        const int frames = (int)InterlockedCompareExchange(&g_vidFrames, 0, 0);
        if (firstFrameAt == 0.0 && frames > 0)
            firstFrameAt = QpcNowMs();
        if (frames > peakFrames)
            peakFrames = frames;
        Sleep(20);
    }

    const double elapsedMs = QpcNowMs() - begin;
    const int frames = peakFrames;
    const double fps = elapsedMs > 1.0 ? (double)frames * 1000.0 / elapsedMs : 0.0;
    Log("video probe: 结束 用时=%.0fms 首帧=%s%s 累计=%d 帧 实测=%.1f fps 源=%dx%d 缓冲=%dx%d "
        "播放器=%s libvlc=%s",
        elapsedMs,
        firstFrameAt > 0.0 ? "已到" : "没到",
        firstFrameAt > 0.0 ? ("（" + std::to_string((long long)lround(firstFrameAt - begin)) + " ms）").c_str() : "",
        frames, fps, g_vidSourceW, g_vidSourceH, g_vidBufferW, g_vidBufferH,
        g_vidPlayer != nullptr ? "在跑" : "已停",
        g_video.loadedFrom.empty() ? "未载入" : Utf8Of(g_video.loadedFrom).c_str());

    // CPU：解码线程 + 主线程贴图都算在本进程里，这个数字才是"开锁屏视频到底多贵"
    {
        const double cpuMs = ProcessCpuMs() - cpuStartMs;
        Log("video probe: CPU 累计 %.0fms / 观察 %.0fms → 单核 %.0f%%（机器 %u 核，含解码与贴图）",
            cpuMs, elapsedMs, elapsedMs > 1.0 ? cpuMs * 100.0 / elapsedMs : 0.0,
            GetActiveProcessorCount(ALL_PROCESSOR_GROUPS));
    }

    // 贴图耗时：只统计解码 fps 会漏掉"解码很快、贴图很慢"这一半，而现场 14fps 正是贴图造成的。
    const int screenW = GetSystemMetrics(SM_CXSCREEN);
    const int screenH = GetSystemMetrics(SM_CYSCREEN);
    const LayoutComponent* bgNow = FindBackgroundComponent(GetLayout());
    if (bgNow != nullptr && screenW > 0 && screenH > 0 && g_vidBufferW > 0)
    {
        HDC screen = GetDC(nullptr);
        HDC mem = CreateCompatibleDC(screen);
        void* dibBits = nullptr;
        HBITMAP dib = mem ? CreateTopDownDib(mem, screenW, screenH, &dibBits) : nullptr;
        if (mem && dib && dibBits)
        {
            const HGDIOBJ oldBmp = SelectObject(mem, dib);
            RECT drawRc = { 0, 0, screenW, screenH };

            // 每次画之前都要等一块新的 READY 帧：DrawVideoFrame 画完会把那块缓冲标回 FREE，
            // 而解码器 58fps 才产出一帧，连着画 10 次的话后面几次会直接返回 false
            // （第一次测 B/C 档就是 0/10、1/10 这种假数据）。
            const int draws = 10;
            int okDraws = 0;
            double drawTotalMs = 0.0;
            DrawVideoFrame(mem, drawRc, *bgNow, 1.0);   // 预热：首次会建中间层、也会记诊断日志
            for (int i = 0; i < draws; ++i)
            {
                bool frameReady = false;
                for (int wait = 0; wait < 200 && !frameReady; ++wait)
                {
                    EnterCriticalSection(&g_vidGate);
                    frameReady = g_vidCurrent >= 0 && g_vidBuf[g_vidCurrent].bits != nullptr &&
                        g_vidBuf[g_vidCurrent].state == VID_READY;
                    LeaveCriticalSection(&g_vidGate);
                    if (!frameReady)
                        Sleep(1);
                }
                if (!frameReady)
                    continue;

                const double t1 = QpcNowMs();
                const bool drew = DrawVideoFrame(mem, drawRc, *bgNow, 1.0);
                GdiFlush();   // 必须强制刷出：GDI 会把 StretchBlt 攒起来，不刷就是在量空操作
                const double took = QpcNowMs() - t1;
                if (drew)
                {
                    okDraws++;
                    drawTotalMs += took;
                }
            }
            const double drawMs = okDraws > 0 ? drawTotalMs / okDraws : 0.0;

            const VideoPlacementRect place = ComputeVideoRect((double)screenW, (double)screenH,
                g_vidSourceW, g_vidSourceH, bgNow->backgroundVideoStretch,
                bgNow->backgroundVideoOffsetX, bgNow->backgroundVideoOffsetY);
            const double scale = g_vidBufferW > 0 ? place.width / (double)g_vidBufferW : 1.0;
            const int mode = g_weStretchOverride != 0 ? g_weStretchOverride : StretchModeFor(scale);
            Log("video probe: 贴图 %dx%d 屏 ← 缓冲 %dx%d → dest %.0fx%.0f，缩放 %.3f×，模式 %s，"
                "平均 %.2f ms/帧（成功 %d/%d）→ 贴图上限 %.1f fps",
                screenW, screenH, g_vidBufferW, g_vidBufferH, place.width, place.height, scale,
                mode == COLORONCOLOR ? "COLORONCOLOR" : "HALFTONE", drawMs, okDraws, draws,
                drawMs > 0.01 ? 1000.0 / drawMs : 0.0);

            SelectObject(mem, oldBmp);
        }
        if (dib) DeleteObject(dib);
        if (mem) DeleteDC(mem);
        ReleaseDC(nullptr, screen);
    }

    int rc = frames > 0 ? 0 : 1;
    if (!outPath.empty())
        rc = RenderFrameToBmp(outPath, bmpWidth, bmpHeight);
    VideoShutdown();
    Log("video probe: 收尾完成（rc=%d），即将返回", rc);
    return rc;
}

// 离屏验证「透明分层」：Overlay.exe --render-layer <out.bmp> [宽] [高]
//
// 不建窗口、不切桌面、不碰 LogonUI。写两个文件：
//   <out>.bmp          预乘颜色 + alpha（BGRA，逐像素可断言）
//   <out>-checker.bmp  把这一层叠到棋盘格上的预览（人眼核对抗锯齿 / 圆角）
// 默认把布局里的背景组件强制改成 transparent（这样与用户当前设置无关，任何机器都能跑）；
// 想验证某份 settings.json 的真实效果就设 ABSENTIA_RENDER_LAYER_KEEP_BG=1。
static int RenderLayerToBmp(const std::wstring& path, int width, int height)
{
    if (width <= 0) width = 1600;
    if (height <= 0) height = 675;

    if (EnvValue(L"ABSENTIA_RENDER_LAYER_KEEP_BG") != L"1")
    {
        LockLayout layout = GetLayout();
        bool patched = false;
        for (auto& c : layout.components)
        {
            if (c.kind == CK_Background)
            {
                c.visible = true;
                c.backgroundMode = BGK_Transparent;
                patched = true;
                break;
            }
        }
        if (!patched)
        {
            LayoutComponent background;
            background.kind = CK_Background;
            background.visible = true;
            background.backgroundMode = BGK_Transparent;
            layout.components.push_back(background);
        }
        g_layout = layout;
        g_layoutReady = true;
    }

    if (!LayerSurfaceEnsure(g_layerA, width, height) || !LayerSurfaceEnsure(g_layerB, width, height))
    {
        Log("render-layer: 建 %dx%d 分层位图失败 err=%lu", width, height, (unsigned long)GetLastError());
        return 1;
    }

    const RECT full = { 0, 0, width, height };
    HBRUSH brush = CreateSolidBrush(LAYER_KEY_A);
    FillRect(g_layerA.dc, &full, brush);
    DeleteObject(brush);
    brush = CreateSolidBrush(LAYER_KEY_B);
    FillRect(g_layerB.dc, &full, brush);
    DeleteObject(brush);

    const double paintBegin = QpcNowMs();
    g_grayscaleText = true;
    PaintFrame(g_layerA.dc, full);
    const double passAMs = QpcNowMs() - paintBegin;
    PaintFrame(g_layerB.dc, full);
    g_grayscaleText = false;
    GdiFlush();
    const double passBMs = QpcNowMs() - paintBegin;

    const double composeBegin = QpcNowMs();
    const LayerStats stats = ComposeLayerAlpha(g_layerA, g_layerB);
    const double composeMs = QpcNowMs() - composeBegin;

    const bool okLayer = SaveDibToBmp(path, g_layerA.bits, width, height);

    // 棋盘格预览：预乘颜色 + (1-a)·格子色，等价于把这一层叠在格子背景上
    std::vector<BYTE> preview((size_t)width * (size_t)height * 4);
    const BYTE* src = (const BYTE*)g_layerA.bits;
    for (int y = 0; y < height; ++y)
    {
        for (int x = 0; x < width; ++x)
        {
            const size_t i = ((size_t)y * width + (size_t)x) * 4;
            const bool dark = (((x / 16) + (y / 16)) % 2) == 0;
            const BYTE bgB = dark ? 0x30 : 0x60;
            const BYTE bgG = dark ? 0x30 : 0x60;
            const BYTE bgR = dark ? 0x30 : 0x60;
            const unsigned a = src[i + 3];
            preview[i + 0] = (BYTE)(src[i + 0] + bgB * (255 - (int)a) / 255);
            preview[i + 1] = (BYTE)(src[i + 1] + bgG * (255 - (int)a) / 255);
            preview[i + 2] = (BYTE)(src[i + 2] + bgR * (255 - (int)a) / 255);
            preview[i + 3] = 0xFF;
        }
    }

    std::wstring checker = path;
    const size_t dot = checker.find_last_of(L'.');
    if (dot != std::wstring::npos)
        checker = checker.substr(0, dot);
    checker += L"-checker.bmp";
    const bool okChecker = SaveDibToBmp(checker, preview.data(), width, height);

    // 定点采样：自检脚本按这几行断言「角落是透明、组件内部是不透明」
    const size_t last = ((size_t)height - 1) * width * 4 + ((size_t)width - 1) * 4;
    const size_t center = ((size_t)height / 2) * width * 4 + ((size_t)width / 2) * 4;
    const BYTE* px = (const BYTE*)g_layerA.bits;
    Log("render-layer: %s %dx%d ok=%d bgmode=%d alpha0=%d half=%d full=%d "
        "px(0,0)=%02X%02X%02X%02X center=%02X%02X%02X%02X last=%02X%02X%02X%02X checker=%d %ls",
        Utf8Of(path).c_str(), width, height, (int)okLayer, g_bgDrawnMode,
        stats.transparent, stats.partial, stats.opaque,
        px[0], px[1], px[2], px[3],
        px[center + 0], px[center + 1], px[center + 2], px[center + 3],
        px[last + 0], px[last + 1], px[last + 2], px[last + 3],
        (int)okChecker, checker.c_str());

    // 耗时单独一行：5120×2160 上这两遍 + 合成到底多贵，是「能不能接受 1Hz 重画」的依据
    Log("render-layer: 耗时 passA=%.1fms passB=%.1fms compose=%.1fms（%dx%d，合成 %.1f Mpx/s）",
        passAMs, passBMs - passAMs, composeMs, width, height,
        composeMs > 0.01 ? ((double)width * height / composeMs / 1000.0) : 0.0);

    return (okLayer && okChecker) ? 0 : 1;
}

// ---- 窗口 / 进程 / 桌面名的只读小工具（探针与 in-overlay 快照共用）----------------
static std::wstring BaseNameOfPath(const std::wstring& path)
{
    const size_t slash = path.find_last_of(L"\\/");
    return slash == std::wstring::npos ? path : path.substr(slash + 1);
}

static std::wstring ProcessImagePath(DWORD pid)
{
    if (!pid) return std::wstring();
    HANDLE proc = OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION, FALSE, pid);
    if (!proc) return std::wstring();
    wchar_t image[MAX_PATH * 2] = {};
    DWORD size = (DWORD)(sizeof(image) / sizeof(image[0]));
    std::wstring result;
    if (QueryFullProcessImageNameW(proc, 0, image, &size))
        result.assign(image, size);
    CloseHandle(proc);
    return result;
}

static std::wstring DesktopObjectName(HDESK desk)
{
    if (!desk) return std::wstring();
    wchar_t name[256] = {};
    DWORD needed = 0;
    if (!GetUserObjectInformationW(desk, UOI_NAME, name, sizeof(name), &needed))
        return std::wstring();
    return std::wstring(name);
}

static std::wstring CurrentThreadDesktopName()
{
    return DesktopObjectName(GetThreadDesktop(GetCurrentThreadId()));
}

// 当前输入桌面名（OpenInputDesktop + UOI_NAME）。失败时 outErr 给 Win32 错误码。
static std::wstring InputDesktopName(DWORD* outErr)
{
    if (outErr) *outErr = 0;
    HDESK desk = OpenInputDesktop(0, FALSE, DESKTOP_READOBJECTS);
    if (!desk)
    {
        if (outErr) *outErr = GetLastError();
        return std::wstring();
    }
    std::wstring name = DesktopObjectName(desk);
    if (name.empty() && outErr)
        *outErr = GetLastError();
    CloseDesktop(desk);
    return name;
}

static std::string WindowClassUtf8(HWND h)
{
    wchar_t cls[256] = {};
    if (!h || GetClassNameW(h, cls, 256) <= 0)
        return std::string();
    return Utf8Of(cls);
}

// 安全桌面的窗口树探针（不建窗口、不切桌面、不注入输入）：
//   Overlay.exe --probe-desktop [输出.txt]
// 用来回答「LogonUI / Wallpaper Engine 到底把画面画在哪一层」这类问题：
//   * 打开 WinSta0\Winlogon 桌面并把它挂到当前线程（只影响本线程，不改用户看到的桌面），
//   * 按 z-order 从上到下枚举顶层窗口，记 类名 / 标题 / 进程 / 矩形 / 关键扩展样式，
//   * 同时写 overlay.log 与可选的文本文件。
// 普通用户会话里打开安全桌面会失败（拒绝访问）——那就把失败原因记下来，以 SYSTEM 跑才有数据。
struct DesktopWindowRow
{
    int z = 0;
    HWND hwnd = nullptr;
    std::wstring cls;
    std::wstring title;
    DWORD pid = 0;
    std::wstring image;
    RECT rect = {};
    LONG_PTR exStyle = 0;
    bool visible = false;
};

static BOOL CALLBACK CollectDesktopWindow(HWND hwnd, LPARAM lParam)
{
    auto* rows = (std::vector<DesktopWindowRow>*)lParam;
    DesktopWindowRow row;
    row.z = (int)rows->size();
    row.hwnd = hwnd;

    wchar_t cls[256] = {};
    GetClassNameW(hwnd, cls, 256);
    row.cls = cls;

    wchar_t title[256] = {};
    GetWindowTextW(hwnd, title, 256);
    row.title = title;

    GetWindowThreadProcessId(hwnd, &row.pid);
    HANDLE proc = OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION, FALSE, row.pid);
    if (proc)
    {
        wchar_t image[MAX_PATH * 2] = {};
        DWORD size = (DWORD)(sizeof(image) / sizeof(image[0]));
        if (QueryFullProcessImageNameW(proc, 0, image, &size))
            row.image = image;
        CloseHandle(proc);
    }

    GetWindowRect(hwnd, &row.rect);
    row.exStyle = GetWindowLongPtrW(hwnd, GWL_EXSTYLE);
    row.visible = IsWindowVisible(hwnd) != FALSE;
    rows->push_back(row);
    return TRUE;
}

static int ProbeDesktop(const std::wstring& outPath)
{
    Log("desktop-probe: start pid=%lu", (unsigned long)GetCurrentProcessId());

    HDESK desk = OpenDesktopW(L"Winlogon", 0, FALSE,
        DESKTOP_READOBJECTS | DESKTOP_ENUMERATE);
    if (!desk)
    {
        const DWORD err = GetLastError();
        Log("desktop-probe: OpenDesktop(Winlogon) 失败 err=%lu（普通用户会话拿不到安全桌面，"
            "需要 SYSTEM / winlogon token，例如经 Supervisor.exe 拉起）", (unsigned long)err);
        return 2;
    }

    if (!SetThreadDesktop(desk))
    {
        const DWORD err = GetLastError();
        Log("desktop-probe: SetThreadDesktop 失败 err=%lu（本线程已经有窗口 / 钩子）", (unsigned long)err);
        CloseDesktop(desk);
        return 3;
    }

    std::vector<DesktopWindowRow> rows;
    EnumWindows(CollectDesktopWindow, (LPARAM)&rows);
    Log("desktop-probe: Winlogon 桌面顶层窗口 %zu 个（按 z-order 从上到下）", rows.size());

    // 总览两行：活跃输入桌面名 + 当前前台窗口（与上面的 Winlogon 桌面窗口表分开看）。
    DWORD inputDeskErr = 0;
    const std::wstring inputDeskName = InputDesktopName(&inputDeskErr);
    const HWND fg = GetForegroundWindow();
    DWORD fgPid = 0;
    if (fg) GetWindowThreadProcessId(fg, &fgPid);
    wchar_t fgClass[256] = {};
    if (fg) GetClassNameW(fg, fgClass, 256);
    const std::wstring fgImage = fgPid ? ProcessImagePath(fgPid) : std::wstring();
    const std::wstring inputValue = (inputDeskErr != 0 || inputDeskName.empty())
        ? (L"<unavailable err=" + std::to_wstring((unsigned long)inputDeskErr) + L">")
        : inputDeskName;

    std::wstring text;
    text += L"probe-input-desktop=" + inputValue + L"\r\n";
    {
        wchar_t fgLine[2048] = {};
        swprintf_s(fgLine, L"probe-foreground=hwnd=%p class=\"%ls\" pid=%lu image=\"%ls\"\r\n",
            fg, fgClass, (unsigned long)fgPid, fgImage.c_str());
        text += fgLine;
    }
    Log("probe-input-desktop=%ls", inputValue.c_str());
    Log("probe-foreground=hwnd=%p class=\"%ls\" pid=%lu image=\"%ls\"",
        fg, fgClass, (unsigned long)fgPid, fgImage.c_str());

    for (const auto& row : rows)
    {
        wchar_t line[1024] = {};
        swprintf_s(line, L"z=%d hwnd=%p visible=%d pid=%lu rect=(%ld,%ld %ldx%ld) "
            L"topmost=%d layered=%d tool=%d class=%ls title=%ls image=%ls\r\n",
            row.z, row.hwnd, (int)row.visible, (unsigned long)row.pid,
            row.rect.left, row.rect.top, row.rect.right - row.rect.left, row.rect.bottom - row.rect.top,
            (int)((row.exStyle & WS_EX_TOPMOST) != 0),
            (int)((row.exStyle & WS_EX_LAYERED) != 0),
            (int)((row.exStyle & WS_EX_TOOLWINDOW) != 0),
            row.cls.c_str(), row.title.c_str(), row.image.c_str());
        text += line;

        Log("desktop-probe: z=%d hwnd=%p vis=%d pid=%lu ex=0x%08X rect=(%ld,%ld %ldx%ld) "
            "class=%ls title=%ls image=%ls",
            row.z, row.hwnd, (int)row.visible, (unsigned long)row.pid, (unsigned)row.exStyle,
            row.rect.left, row.rect.top, row.rect.right - row.rect.left, row.rect.bottom - row.rect.top,
            row.cls.c_str(), row.title.c_str(), row.image.c_str());
    }

    bool ok = true;
    if (!outPath.empty())
    {
        FILE* file = nullptr;
        if (_wfopen_s(&file, outPath.c_str(), L"wb") == 0 && file)
        {
            fwrite(text.c_str(), sizeof(wchar_t), text.size(), file);
            fclose(file);
        }
        else
        {
            ok = false;
            Log("desktop-probe: 写 %ls 失败 err=%lu", outPath.c_str(), (unsigned long)GetLastError());
        }
    }

    CloseDesktop(desk);
    Log("desktop-probe: done windows=%zu out=%ls ok=%d", rows.size(),
        outPath.empty() ? L"(none)" : outPath.c_str(), (int)ok);
    return rows.empty() ? 4 : (ok ? 0 : 1);
}

// 帧通道探针（不建窗口、不切桌面）：
//   Overlay.exe --probe-weframe <秒> [out.bmp] [宽] [高]
// 用来实测「Absentia 写 → 服务转存 → 安全桌面读」这条链路：把读到的尺寸 / 序号 / 帧龄 /
// 写者与属主的 pid+session 写进 overlay.log，可选地把「当前布局 + 收到的帧」渲染成 BMP，
// 并实测整屏缩放绘制的耗时（15fps 的预算是 66ms，这条数据决定 HALFTONE 能不能用）。
static int ProbeWeFrame(double seconds, const std::wstring& outBmp, int bmpWidth, int bmpHeight)
{
    DWORD sessionId = 0;
    ProcessIdToSessionId(GetCurrentProcessId(), &sessionId);
    const std::wstring mapping = weframe::MappingName();
    Log("weframe-probe: start pid=%lu session=%lu mapping=%s",
        (unsigned long)GetCurrentProcessId(), (unsigned long)sessionId, Utf8Of(mapping).c_str());

    g_weForcePoll = true;

    // 最多等 2 秒让服务 / 写入方就绪
    bool opened = false;
    for (int i = 0; i < 40 && !opened; ++i)
    {
        opened = WeFrameEnsureReader(true);   // 探针：忽略退避，50ms 一拍最多试 2 秒
        if (!opened)
            Sleep(50);
    }

    if (!opened)
    {
        Log("weframe-probe: 打不开共享内存 %s（错误见上一条 weframe: 日志）", Utf8Of(mapping).c_str());
        // 仍然把当前布局画出来，方便区分「没帧」与「画错」
        if (!outBmp.empty())
            RenderFrameToBmp(outBmp, bmpWidth, bmpHeight);
        return 3;
    }

    const ULONGLONG deadline = GetTickCount64() + (ULONGLONG)(seconds <= 0.0 ? 5.0 : seconds) * 1000ull;
    uint64_t lastCounter = 0;
    int received = 0;

    int ticks = 0;
    while (GetTickCount64() < deadline)
    {
        const bool pollChanged = WeFramePollOnce();
        ticks++;
        if (pollChanged)
        {
            Log("weframe-probe: 轮询变化 tick=%d haveFrame=%d counter=%llu fresh=%d pixels=%zu",
                ticks, (int)g_weHaveFrame, (unsigned long long)g_weInfo.frameCounter,
                (int)g_weFresh, g_wePixels.size());
        }
        else if (ticks % 100 == 0)
        {
            Log("weframe-probe: 心跳 tick=%d haveFrame=%d fresh=%d", ticks,
                (int)g_weHaveFrame, (int)g_weFresh);
        }

        if (g_weHaveFrame && g_weInfo.frameCounter != lastCounter)
        {
            lastCounter = g_weInfo.frameCounter;
            received++;

            if (received <= 3 || received % 30 == 0)
            {
                // 采样几个像素 + 全帧 FNV-1a：证明拿到的是真实像素，不是全零 / 撕裂缓冲
                const BYTE* px = g_wePixels.data();
                uint32_t fnv = 2166136261u;
                for (size_t i = 0; i < g_wePixels.size(); ++i)
                {
                    fnv ^= px[i];
                    fnv *= 16777619u;
                }
                const size_t mid = (g_wePixels.size() / 2) & ~(size_t)3;
                Log("weframe-probe: 帧#%llu srcSeq=%llu %ux%u stride=%u bytes=%u age=%llu ms "
                    "writer=pid%lu/session%lu owner=pid%lu/session%lu fnv=%08X "
                    "px(0,0)=%02X%02X%02X%02X mid=%02X%02X%02X%02X",
                    (unsigned long long)g_weInfo.frameCounter,
                    (unsigned long long)g_weInfo.sourceFrameSeq,
                    (unsigned)g_weInfo.width, (unsigned)g_weInfo.height,
                    (unsigned)g_weInfo.stride, (unsigned)g_weInfo.payloadBytes,
                    (unsigned long long)g_weInfo.AgeMs(GetTickCount64()),
                    (unsigned long)g_weInfo.writerPid, (unsigned long)g_weInfo.writerSession,
                    (unsigned long)g_weInfo.ownerPid, (unsigned long)g_weInfo.ownerSession,
                    (unsigned)fnv,
                    px[0], px[1], px[2], px[3],
                    px[mid], px[mid + 1], px[mid + 2], px[mid + 3]);
            }
        }

        Sleep(15);
    }

    // 绘制耗时实测：按实际屏幕尺寸整屏缩放（与真实 WM_PAINT 里同一条 DrawWeFrame 路径）
    const int screenW = GetSystemMetrics(SM_CXSCREEN);
    const int screenH = GetSystemMetrics(SM_CYSCREEN);
    if (screenW > 0 && screenH > 0 && g_weFresh)
    {
        HDC screen = GetDC(nullptr);
        HDC mem = CreateCompatibleDC(screen);
        void* bits = nullptr;
        HBITMAP dib = mem ? CreateTopDownDib(mem, screenW, screenH, &bits) : nullptr;
        if (mem && dib && bits)
        {
            const HGDIOBJ old = SelectObject(mem, dib);
            RECT rc = { 0, 0, screenW, screenH };
            const int draws = 10;
            const int modes[3] = { 0, HALFTONE, COLORONCOLOR };
            const char* names[3] = { "auto", "HALFTONE", "COLORONCOLOR" };
            for (int m = 0; m < 3; ++m)
            {
                g_weStretchOverride = modes[m];
                const double begin = QpcNowMs();
                for (int i = 0; i < draws; ++i)
                    DrawWeFrame(mem, rc, 1.0);
                GdiFlush();
                const double elapsedMs = QpcNowMs() - begin;
                Log("weframe-probe: 整屏绘制 %dx%d x%d %s 平均 %.2f ms/帧（15fps 预算 66ms）",
                    screenW, screenH, draws, names[m], elapsedMs / draws);
            }
            g_weStretchOverride = 0;
            SelectObject(mem, old);
        }
        if (dib) DeleteObject(dib);
        if (mem) DeleteDC(mem);
        ReleaseDC(nullptr, screen);
    }
    else if (g_weFresh)
    {
        Log("weframe-probe: 屏幕尺寸取不到（%dx%d），跳过绘制耗时", screenW, screenH);
    }

    if (!outBmp.empty())
        RenderFrameToBmp(outBmp, bmpWidth, bmpHeight);

    Log("weframe-probe: done received=%d haveFrame=%d fresh=%d mapping=%ls out=%ls",
        received, (int)g_weHaveFrame, (int)g_weFresh, mapping.c_str(),
        outBmp.empty() ? L"(none)" : outBmp.c_str());

    return received > 0 ? 0 : 2;
}

static bool SaveWindowBmp(HWND hwnd, const wchar_t* path)
{
    // 分层窗口的窗口 DC 里没有内容（画面由 UpdateLayeredWindow 直接提交给合成器），
    // PrintWindow / BitBlt 截出来只会是黑的。透明模式下改成把合成好的预乘位图写出来。
    if (g_layered && g_layerA.bits && g_layerA.width > 0 && g_layerA.height > 0)
        return SaveDibToBmp(path, g_layerA.bits, g_layerA.width, g_layerA.height);

    RECT rc;
    if (!GetWindowRect(hwnd, &rc)) return false;
    const int w = rc.right - rc.left, h = rc.bottom - rc.top;
    if (w <= 0 || h <= 0) return false;

    HDC screen = GetDC(NULL);
    HDC mem = CreateCompatibleDC(screen);
    HBITMAP bmp = CreateCompatibleBitmap(screen, w, h);
    HGDIOBJ old = SelectObject(mem, bmp);
    PrintWindow(hwnd, mem, PW_RENDERFULLCONTENT);

    BITMAPFILEHEADER bfh = {};
    BITMAPINFOHEADER bih = {};
    bih.biSize = sizeof(bih);
    bih.biWidth = w; bih.biHeight = h; bih.biPlanes = 1; bih.biBitCount = 32; bih.biCompression = BI_RGB;
    const DWORD size = (DWORD)w * h * 4;
    bfh.bfType = 0x4D42;
    bfh.bfOffBits = sizeof(bfh) + sizeof(bih);
    bfh.bfSize = bfh.bfOffBits + size;

    std::vector<BYTE> bits(size);
    GetDIBits(mem, bmp, 0, h, bits.data(), (BITMAPINFO*)&bih, DIB_RGB_COLORS);

    FILE* f = nullptr;
    _wfopen_s(&f, path, L"wb");
    if (f)
    {
        fwrite(&bfh, 1, sizeof(bfh), f);
        fwrite(&bih, 1, sizeof(bih), f);
        fwrite(bits.data(), 1, size, f);
        fclose(f);
    }

    SelectObject(mem, old);
    DeleteObject(bmp); DeleteDC(mem); ReleaseDC(NULL, screen);
    return true;
}

// LogonUI 把壁纸/第一屏/凭据界面全画在同一个窗口（类名 "LogonUI Logon Window"）里，
// 没有可单独隐藏的子层。所以 overlay 显示时直接把 LogonUI 主窗口藏起来，
// 用户按 escape 退出 overlay 时再恢复它（否则就没人能看到登录界面了）。
// 另：LockApp.exe 的锁屏窗口类名不是这个（第三方资料为 Windows.UI.Core.CoreWindow），
// 这里只按「进程名 + 可见 + 全屏 + topmost」做保守兜底，不按类名硬猜，也不乱压别的窗口。
static HWND g_logonUiHwnd = nullptr;

// Z 序里 a 是否在 b 上面（GW_HWNDPREV 是紧挨着上面的那个窗口）。
static bool WindowIsAbove(HWND a, HWND b)
{
    if (!a || !b) return false;
    for (HWND w = GetWindow(b, GW_HWNDPREV); w; w = GetWindow(w, GW_HWNDPREV))
        if (w == a) return true;
    return false;
}

static bool IsLogonUiClassName(const wchar_t* cls)
{
    return cls != nullptr && _wcsicmp(cls, L"LogonUI Logon Window") == 0;
}

// g_logonUiHwnd 是单值、可能被系统销毁/复用：用之前必须复验（IsWindow + 类名）。
static bool IsValidLogonUiHwnd(HWND h)
{
    if (!h || !IsWindow(h)) return false;
    wchar_t cls[256] = {};
    if (GetClassNameW(h, cls, 256) <= 0) return false;
    return IsLogonUiClassName(cls);
}

// 可见 + 全屏 + topmost：按进程名兜底识别 LogonUI.exe / LockApp.exe 时只认这一形态，
// 不把这两个进程的普通窗口 / 后台窗口压到 overlay 下面。
static bool IsVisibleFullscreenTopmost(HWND h)
{
    if (!IsWindowVisible(h)) return false;
    const LONG_PTR ex = GetWindowLongPtrW(h, GWL_EXSTYLE);
    if ((ex & WS_EX_TOPMOST) == 0) return false;
    RECT rc = {};
    if (!GetWindowRect(h, &rc)) return false;
    const int sw = GetSystemMetrics(SM_CXSCREEN);
    const int sh = GetSystemMetrics(SM_CYSCREEN);
    return rc.left <= 0 && rc.top <= 0 && rc.right >= sw && rc.bottom >= sh;
}

static bool IsLogonUiProcessWindow(HWND h)
{
    if (!h || !IsWindowVisible(h)) return false;
    DWORD pid = 0;
    GetWindowThreadProcessId(h, &pid);
    if (!pid) return false;
    const std::wstring image = ProcessImagePath(pid);
    if (image.empty()) return false;
    const std::wstring base = BaseNameOfPath(image);
    if (_wcsicmp(base.c_str(), L"LogonUI.exe") != 0 &&
        _wcsicmp(base.c_str(), L"LockApp.exe") != 0)
        return false;
    return IsVisibleFullscreenTopmost(h);
}

static ULONGLONG g_hideLogonUiFailLogAt = 0;   // 失败日志 5s 一条（避免 500ms 刷屏）

static void HideLogonUI()
{
    // 注意：不能 ShowWindow(SW_HIDE)——系统会立刻把它重新显示出来。
    // 正确做法是把它压到 overlay 之后（z-order 更低），这样既不会触发系统重建，
    // overlay 也稳定在上面。
    const HWND overlay = g_hwnd;
    if (!overlay) return;

    // 每次先复验单值句柄：窗口被销毁 / 句柄被复用就别再拿它做操作或写进快照。
    if (g_logonUiHwnd && !IsValidLogonUiHwnd(g_logonUiHwnd))
    {
        Log("HideLogonUI: g_logonUiHwnd=%p 已失效/被复用，丢弃", g_logonUiHwnd);
        g_logonUiHwnd = nullptr;
    }

    EnumWindows([](HWND h, LPARAM lParam) -> BOOL
    {
        const HWND overlay = (HWND)lParam;
        if (h == overlay || !IsWindowVisible(h))
            return TRUE;

        wchar_t cls[256] = {};
        GetClassNameW(h, cls, 256);
        const bool byClass = IsLogonUiClassName(cls);
        const bool byProcess = !byClass && IsLogonUiProcessWindow(h);
        if (!byClass && !byProcess)
            return TRUE;

        if (byClass)
            g_logonUiHwnd = h;   // 主窗口：给 RestoreLogonUI / 快照用

        // 已在 overlay 下面 → 目标状态已达成，不再每 500ms 一次无意义 SetWindowPos。
        if (!WindowIsAbove(h, overlay))
            return TRUE;

        SetLastError(0);
        const BOOL ok = SetWindowPos(h, overlay, 0, 0, 0, 0,
            SWP_NOMOVE | SWP_NOSIZE | SWP_NOACTIVATE);
        g_lastBlockerSetPos = MakeCallResult(ok);
        const bool stillAbove = WindowIsAbove(h, overlay);

        if (ok)
        {
            Log("HideLogonUI: pushed below overlay hwnd=%p class=\"%ls\" byProcess=%d setpos=1 aboveAfter=%d",
                h, cls, (int)byProcess, (int)stillAbove);
        }
        else
        {
            const DWORD err = g_lastBlockerSetPos.err;
            const ULONGLONG now = GetTickCount64();
            if (now - g_hideLogonUiFailLogAt >= 5000)
            {
                g_hideLogonUiFailLogAt = now;
                Log("HideLogonUI: SetWindowPos FAILED hwnd=%p class=\"%ls\" byProcess=%d err=%lu aboveAfter=%d",
                    h, cls, (int)byProcess, (unsigned long)err, (int)stillAbove);
            }
        }
        return TRUE;
    }, (LPARAM)overlay);
}

static void RestoreLogonUI()
{
    if (!IsValidLogonUiHwnd(g_logonUiHwnd))
    {
        if (g_logonUiHwnd)
            Log("RestoreLogonUI: g_logonUiHwnd=%p 已失效/不再是 LogonUI 窗口，忽略", g_logonUiHwnd);
        return;
    }

    // LogonUI 从来没有被真正隐藏，HideLogonUI 只是把它压到 overlay 之后。
    // 但被压下去的这段时间里 DWM 会停止为它合成内容，等 overlay 关掉后屏幕上
    // 露出来的就是一片纯黑（用户按 escape 回退时会看到锁屏背景变黑）。
    // 所以这里必须做三件事，缺一不可：
    //   1) 把 z-order 抢回最前（ShowWindow(SW_SHOW) 对本来就可见的窗口是空操作）
    //   2) 强制它整窗重绘（包括子窗口与边框）
    //   3) 刷新一次 DWM，让合成结果真的上屏
    SetLastError(0);
    const BOOL placed = SetWindowPos(g_logonUiHwnd, HWND_TOP, 0, 0, 0, 0,
        SWP_NOMOVE | SWP_NOSIZE | SWP_NOACTIVATE | SWP_SHOWWINDOW);
    g_lastBlockerSetPos = MakeCallResult(placed);
    ShowWindow(g_logonUiHwnd, SW_SHOW);
    InvalidateRect(g_logonUiHwnd, nullptr, TRUE);
    RedrawWindow(g_logonUiHwnd, nullptr, nullptr,
        RDW_INVALIDATE | RDW_ERASE | RDW_FRAME | RDW_ALLCHILDREN | RDW_UPDATENOW);
    UpdateWindow(g_logonUiHwnd);
    {
        HMODULE dwm = LoadLibraryW(L"dwmapi.dll");
        if (dwm)
        {
            typedef HRESULT(WINAPI* DwmFlushFn)();
            auto flush = (DwmFlushFn)GetProcAddress(dwm, "DwmFlush");
            if (flush) flush();
            FreeLibrary(dwm);
        }
    }
    Log("restored LogonUI hwnd=%p setpos=%d err=%lu（z-order 提到最前 + 整窗重绘 + DwmFlush）",
        g_logonUiHwnd, (int)placed, (unsigned long)g_lastBlockerSetPos.err);
}

// 崩溃处理专用：不分配内存 / 不加锁 / 不动态加载 DLL / 不写日志。
// 只做最小必需的 Win32 调用：把仍有效的 LogonUI 主窗口放回最前并要求重绘。
static void RestoreLogonUIForCrash()
{
    HWND h = g_logonUiHwnd;
    if (!h || !IsWindow(h)) return;
    wchar_t cls[256] = {};
    if (GetClassNameW(h, cls, 256) <= 0 || !IsLogonUiClassName(cls)) return;
    SetWindowPos(h, HWND_TOP, 0, 0, 0, 0,
        SWP_NOMOVE | SWP_NOSIZE | SWP_NOACTIVATE | SWP_SHOWWINDOW);
    // 不带 RDW_UPDATENOW：只 invalidate，不在这里同步等另一个进程画完（崩溃上下文不能堵）。
    RedrawWindow(h, nullptr, nullptr, RDW_INVALIDATE | RDW_ERASE | RDW_FRAME | RDW_ALLCHILDREN);
}

// 与屏幕（虚拟屏：多显示器都算）相交？
static bool WindowRectIntersectsScreen(HWND h)
{
    RECT rc = {};
    if (!GetWindowRect(h, &rc)) return false;
    RECT screen = {};
    screen.left = GetSystemMetrics(SM_XVIRTUALSCREEN);
    screen.top = GetSystemMetrics(SM_YVIRTUALSCREEN);
    screen.right = screen.left + GetSystemMetrics(SM_CXVIRTUALSCREEN);
    screen.bottom = screen.top + GetSystemMetrics(SM_CYVIRTUALSCREEN);
    RECT hit = {};
    return IntersectRect(&hit, &rc, &screen) != FALSE;
}

// overlay 上面是否还有「可见且与屏幕相交」的顶层窗口 = 被遮挡。
// 从 GetWindow(hwnd, GW_HWNDPREV)（正上方那个）一路往上走，跳过不可见窗口。
// 比 WindowFromPoint 可靠：不会因分层窗口 alpha=0 的点击穿透而误判。
static bool HasVisibleWindowAbove(HWND hwnd)
{
    if (!hwnd) return false;
    for (HWND w = GetWindow(hwnd, GW_HWNDPREV); w; w = GetWindow(w, GW_HWNDPREV))
    {
        if (!IsWindowVisible(w)) continue;
        if (WindowRectIntersectsScreen(w)) return true;
    }
    return false;
}

// 只信 HWND_TOPMOST 不够：它只保证「所有非 topmost 窗口之上」，不保证在 topmost band
// 内部排到最前。这里返回真实 SetWindowPos 返回值并记录。
static BOOL RaiseOverlayTopMost(HWND hwnd)
{
    SetLastError(0);
    // 防闪烁：周期性置顶只改 z-order，不要再带 SWP_SHOWWINDOW（已可见的窗口不需要“再显示”
    // 一次；在分层窗口 / 某些合成器上反复 SWP_SHOWWINDOW 会让画面闪一下）。
    UINT flags = SWP_NOMOVE | SWP_NOSIZE | SWP_NOACTIVATE;
    if (!IsWindowVisible(hwnd)) flags |= SWP_SHOWWINDOW;
    const BOOL ok = SetWindowPos(hwnd, HWND_TOPMOST, 0, 0, 0, 0, flags);
    g_lastOverlaySetPos = MakeCallResult(ok);
    return ok;
}

// 防闪烁快路：可见、带 WS_EX_TOPMOST，且 GW_HWNDPREV 链上没有可见窗口 = 已经在最上层。
// 旧版主循环每 500ms 无条件 SetWindowPos + SWP_SHOWWINDOW，即使本来就在最上层也会逼
// 合成器 / 分层窗口重排；这层检查让「本来就好」的稳态不再发生任何窗口调序调用。
static bool OverlayIsStableTopmost(HWND hwnd)
{
    if (!hwnd || !IsWindowVisible(hwnd)) return false;
    if ((GetWindowLongPtrW(hwnd, GWL_EXSTYLE) & WS_EX_TOPMOST) == 0) return false;
    return !HasVisibleWindowAbove(hwnd);
}

static ULONGLONG g_lastZorderFixLogAt = 0;
static ULONGLONG g_lastZorderFixAt = 0;   // 真正动过 z-order 的最近时刻（防抖：≥1s 才允许下一次）

// 已经验证上面有可见窗口时，真正把 overlay 排到它们前面：
//   1) SetWindowPos(hwnd, HWND_TOP, ...) —— 放到 Z 序最顶（topmost band 内）；
//   2) 如果上面仍有 blocker，就逐个 SetWindowPos(blocker, hwnd, ...) 把它插到 overlay 后面。
// 返回是否仍有可见窗口在上面。
static bool EnsureOverlayAboveVisible(HWND hwnd)
{
    if (!HasVisibleWindowAbove(hwnd)) return false;
    const ULONGLONG now = GetTickCount64();
    const bool doLog = g_lastZorderFixLogAt == 0 || now - g_lastZorderFixLogAt >= 5000;

    SetLastError(0);
    const BOOL topOk = SetWindowPos(hwnd, HWND_TOP, 0, 0, 0, 0,
        SWP_NOMOVE | SWP_NOSIZE | SWP_NOACTIVATE);
    g_lastOverlaySetPos = MakeCallResult(topOk);
    const DWORD topErr = g_lastOverlaySetPos.err;

    int blockers = 0;
    int pushed = 0;
    int failed = 0;
    for (HWND w = GetWindow(hwnd, GW_HWNDPREV); w != nullptr; )
    {
        HWND next = GetWindow(w, GW_HWNDPREV);   // 先存：下面 SetWindowPos 会改链
        if (IsWindowVisible(w) && WindowRectIntersectsScreen(w))
        {
            ++blockers;
            SetLastError(0);
            const BOOL ok = SetWindowPos(w, hwnd, 0, 0, 0, 0,
                SWP_NOMOVE | SWP_NOSIZE | SWP_NOACTIVATE);
            g_lastBlockerSetPos = MakeCallResult(ok);
            if (ok) ++pushed; else ++failed;
        }
        w = next;
    }

    const bool stillAbove = HasVisibleWindowAbove(hwnd);
    if (doLog)
    {
        g_lastZorderFixLogAt = now;
        Log("zorder-fix: top=%d err=%lu blockers=%d pushed=%d failed=%d stillAbove=%d",
            (int)topOk, (unsigned long)topErr, blockers, pushed, failed, (int)stillAbove);
    }
    return stillAbove;
}

// ---- 进入 overlay 的点击循环 ------------------------------------------------
// 以前只 PokeLogonUI() 点一次：LogonUI 没及时切到凭据界面、或者 overlay 没真正抢到
// 最前时，用户还得自己补一下。点击只会落到最前面的窗口，所以"再补一下"可以交给程序：
// 按住固定间隔反复合成点击，直到 overlay 自己收到一次 WM_LBUTTONDOWN —— 那一击落在
// 我们窗口上，就证明它已经在前台、能接住用户输入，循环结束。
//
// 状态机（attempt 从 1 开始，每轮 = 顶到最前 → 点一次 → 等 interval → 派发鼠标消息 → 读标志）：
//
//   START（清零 g_overlayReceivedClick）
//     └─ attempt < max 且 elapsed < timeout ──> RAISE+POKE ──> 标志=1 ? ──是──> CONFIRMED（返回 true）
//                                                  │              └─否──> 下一轮
//                                                  ├─ attempt = max ───────────> GIVE_UP(attempts)
//                                                  ├─ elapsed >= timeout ──────> GIVE_UP(timeout)
//                                                  └─ 透明窗口 && 点击点穿透 ───> GIVE_UP(click-through)
//
// 终止条件必须都在：绝不能无上限地一直点（用户会看到光标一直跳、屏幕一直闪）。
// 返回 false 也不阻塞 overlay 显示 —— 主循环每 500ms 还会把它顶回最前。
//
// 最后那条是透明模式专用的：分层窗口里 alpha=0 的像素本来就"点击穿透"，
// 中心点若是透出来的空白，这一击注定落到 LogonUI 上，循环再点也等不到标志。
// 判据见下面的 LayerClickPointTransparent()。

// 点击点（屏幕中心）在最近一帧分层画面里是不是 alpha=0。
// 分层窗口（UpdateLayeredWindow per-pixel alpha）里 alpha=0 的像素不接受点击，
// 这一击会直接穿到下层 LogonUI 上，循环再点也等不到 WM_LBUTTONDOWN。
static bool LayerClickPointTransparent()
{
    if (!g_layered || !g_layerA.bits || g_layerA.width <= 0 || g_layerA.height <= 0)
        return false;

    const size_t index = ((size_t)(g_layerA.height / 2) * (size_t)g_layerA.width +
                          (size_t)(g_layerA.width / 2));
    return ((const BYTE*)g_layerA.bits)[index * 4 + 3] == 0;
}

// ---- re-poke 恢复状态机（非阻塞） ------------------------------------------------
// 系统约 30s 会把 LogonUI 复位回锁屏第一屏，同时把前台抢走；启动时那一次 poke 就作废了。
// 这里在主循环的 500ms 段里检测「前台丢了 / 被遮挡」，然后分步重跑一次「顶前 → 合成点击 →
// 等 overlay 自己收到 WM_LBUTTONDOWN（g_overlayReceivedClick）」的流程。
//
// 每次调用 RepokeTick 只推进一步（一次 raise + 一次 SendPokeClickOnce），不再像
// PokeUntilOverlayGetsClick 那样在循环里 Sleep/Peek 8 秒：等待点击期间的 200ms 状态管道
// 轮询、present 的 WM_PAINT 全部照常运行。消息由主循环自己的 PeekMessage/Dispatch 派发。
//
// 触发：GetForegroundWindow() != hwnd 连续 ≥2 个 500ms tick，或 HasVisibleWindowAbove(hwnd)
//       出现新的遮挡（遮挡 episode 只触发一次；遮挡消失后重新武装）。
// 排除：g_state == "present"（绝不干扰 CP 解锁）；
//       距上一轮结束不足 5s（连续失败时按次数退避，最多到 60s）；
//       自上次成功以来已连续失败 12 轮（成功一次即清零，所以 30s 一次的正常复位可长期自愈）。
// 每轮：≤10 次尝试 / 8s；透明模式下中心 alpha=0 时按 LayerClickPointTransparent() 提前收手。
enum RepokePhase
{
    REPOKE_IDLE = 0,
    REPOKE_WAITING_CLICK = 1,
};

struct RepokeState
{
    int phase = REPOKE_IDLE;
    int attempt = 0;            // 本轮已经发出的点击次数
    int sentAny = 0;
    int failStreak = 0;         // 连续失败轮数（退避 + 上限）
    int sessionRounds = 0;      // 自上次成功以来的轮数（成功清零）
    int sessionSuccess = 0;
    int exhaustedLogged = 0;
    ULONGLONG roundStart = 0;
    ULONGLONG waitUntil = 0;
    ULONGLONG lastRoundEnd = 0; // 上一轮结束（主循环开始前初始化为启动 poke 结束时刻）
    const char* trigger = "";
};

static RepokeState g_repoke;
static int g_fgMissStreak = 0;
// 「已收到点击但 fg 仍不是我们」之后，30s 内不要再用 fg 丢失触发新一轮 re-poke：
// 有的机器 SetForegroundWindow 受前台锁定策略影响永远不会成功，旧逻辑会每 ~6s 再来一轮，
// 看起来就是叠加点击 / 闪烁。真正被遮挡仍可走 byAbove 触发。
static ULONGLONG g_fgRepokeHoldUntil = 0;
static bool g_aboveRepokeArmed = true;
static bool g_resumeRepokePending = false;
static bool g_zorderLostActive = false;
static ULONGLONG g_zorderLastLostLogAt = 0;

static const int kRepokeMaxAttempts = 10;
static const ULONGLONG kRepokeRoundTimeoutMs = 8000;
static const ULONGLONG kRepokeAttemptWaitMs = 500;
static const int kRepokeHidPokeTimeoutMs = 4000;
static const ULONGLONG kRepokeCooldownMs = 5000;
static const ULONGLONG kRepokeMaxBackoffMs = 60000;
static const int kRepokeSessionRoundCap = 12;

static ULONGLONG RepokeBackoffMs(int failStreak)
{
    if (failStreak <= 0) return kRepokeCooldownMs;
    int shift = failStreak - 1;
    if (shift > 4) shift = 4;   // 5s << 4 = 80s
    const ULONGLONG ms = kRepokeCooldownMs << shift;
    return ms > kRepokeMaxBackoffMs ? kRepokeMaxBackoffMs : ms;
}

static void FinishRepokeRound(bool ok, ULONGLONG now, const char* reason)
{
    const int attempt = g_repoke.attempt;
    const int sentAny = g_repoke.sentAny;
    const ULONGLONG elapsed = now - g_repoke.roundStart;
    g_repoke.phase = REPOKE_IDLE;
    g_repoke.lastRoundEnd = now;

    if (ok)
    {
        g_repoke.failStreak = 0;
        g_repoke.sessionRounds = 0;
        g_repoke.sessionSuccess++;
        g_repoke.exhaustedLogged = 0;
        g_fgMissStreak = 0;
        if (GetForegroundWindow() != g_hwnd)
        {
            g_fgRepokeHoldUntil = now + 30000;
            Log("repoke: 已收到点击但 fg 仍不是 overlay → 30s 内不再以 fg 丢失触发（防连续 re-poke 闪烁）");
        }
        Log("repoke: OK attempt=%d/%d sent=%d elapsed=%llums —— overlay 已收到点击，位于最前",
            attempt, kRepokeMaxAttempts, sentAny, (unsigned long long)elapsed);
    }
    else
    {
        ++g_repoke.failStreak;
        Log("repoke: 放弃 reason=%s attempts=%d/%d sentAny=%d elapsed=%llums failStreak=%d sessionRounds=%d/%d nextCooldown=%llums",
            reason, attempt, kRepokeMaxAttempts, sentAny, (unsigned long long)elapsed,
            g_repoke.failStreak, g_repoke.sessionRounds, kRepokeSessionRoundCap,
            (unsigned long long)RepokeBackoffMs(g_repoke.failStreak));
    }
}

static void RepokeTick(HWND hwnd, ULONGLONG now)
{
    if (!hwnd) return;

    // present 期间一律不 re-poke。等待中的一轮直接作废（不算成功也不算失败）。
    if (strcmp(g_state, "present") == 0)
    {
        g_resumeRepokePending = false;
        if (g_repoke.phase != REPOKE_IDLE)
        {
            Log("repoke: abort reason=present attempt=%d/%d elapsed=%llums",
                g_repoke.attempt, kRepokeMaxAttempts,
                (unsigned long long)(now - g_repoke.roundStart));
            g_repoke.phase = REPOKE_IDLE;
            g_repoke.lastRoundEnd = now;
        }
        return;
    }

    // present / 解锁 barrier / episode 结束后，输入闸门 lease 为 0。
    // 这里在状态机推进之前再确认一次，避免状态轮询的 200ms 窗口内又开一轮点击。
    if (!PokeAllowed())
    {
        if (g_repoke.phase != REPOKE_IDLE)
        {
            Log("repoke: abort reason=input-gate attempt=%d/%d", g_repoke.attempt, kRepokeMaxAttempts);
            g_repoke.phase = REPOKE_IDLE;
            g_repoke.lastRoundEnd = now;
        }
        return;
    }

    if (g_repoke.phase == REPOKE_WAITING_CLICK)
    {
        if (OverlayReceivedClick())
        {
            FinishRepokeRound(true, now, "ok");
            return;
        }
        if (now < g_repoke.waitUntil)
            return;   // 等待窗口还没到（主循环消息泵照常跑）

        const ULONGLONG elapsed = now - g_repoke.roundStart;
        Log("repoke: attempt=%d/%d sent=%d elapsed=%llums 尚未收到点击，继续",
            g_repoke.attempt, kRepokeMaxAttempts, g_repoke.sentAny, (unsigned long long)elapsed);

        // 透明模式提前收手：中心点 alpha=0 → 点击穿透，等不到 WM_LBUTTONDOWN。
        if (LayerClickPointTransparent())
        {
            FinishRepokeRound(false, now, "click-through");
            return;
        }
        if (g_repoke.attempt >= kRepokeMaxAttempts)
        {
            FinishRepokeRound(false, now, "max-attempts");
            return;
        }
        if (elapsed >= kRepokeRoundTimeoutMs)
        {
            FinishRepokeRound(false, now, "timeout");
            return;
        }
        // 还有额度：本 tick 里直接做下一次 raise + click
    }
    else
    {
        // 空闲：判断要不要开始新一轮
        const bool fgOurs = (GetForegroundWindow() == hwnd);
        const bool blocked = HasVisibleWindowAbove(hwnd);

        if (fgOurs)
        {
            g_fgMissStreak = 0;
            g_fgRepokeHoldUntil = 0;
        }
        else if (g_fgMissStreak < 1000000) ++g_fgMissStreak;

        if (!blocked)
            g_aboveRepokeArmed = true;

        const bool byFg = g_fgMissStreak >= 2 && now >= g_fgRepokeHoldUntil;
        const bool byAbove = blocked && g_aboveRepokeArmed;
        const bool byResume = g_resumeRepokePending;
        if (!byFg && !byAbove && !byResume)
            return;

        if (!byResume)
        {
            if (g_repoke.sessionRounds >= kRepokeSessionRoundCap)
            {
                if (!g_repoke.exhaustedLogged)
                {
                    g_repoke.exhaustedLogged = 1;
                    Log("repoke: session round cap reached (%d consecutive failures)，停止 re-poke 直到成功/重启",
                        kRepokeSessionRoundCap);
                }
                return;
            }
            const ULONGLONG cooldown = RepokeBackoffMs(g_repoke.failStreak);
            if (now - g_repoke.lastRoundEnd < cooldown)
                return;
        }

        g_resumeRepokePending = false;
        g_repoke.phase = REPOKE_WAITING_CLICK;
        g_repoke.attempt = 0;
        g_repoke.sentAny = 0;
        g_repoke.roundStart = now;
        g_repoke.waitUntil = now;
        g_repoke.trigger = byResume ? "resume" : (byFg ? (byAbove ? "fg+above" : "fg") : "above");
        ++g_repoke.sessionRounds;
        if (blocked) g_aboveRepokeArmed = false;
        InterlockedExchange(&g_overlayReceivedClick, 0);

        Log("repoke: start trigger=%s fgOurs=%d blocked=%d fgMissStreak=%d failStreak=%d sessionRounds=%d/%d",
            g_repoke.trigger, (int)fgOurs, (int)blocked, g_fgMissStreak,
            g_repoke.failStreak, g_repoke.sessionRounds, kRepokeSessionRoundCap);
    }

    // 推进一步：顶到最前（含遮挡验证）→ 抢前台 → 重绘 → 合成一次点击。
    ++g_repoke.attempt;
    RaiseOverlayTopMost(hwnd);
    if (HasVisibleWindowAbove(hwnd))
        EnsureOverlayAboveVisible(hwnd);
    ForceForeground(hwnd);
    UpdateWindow(hwnd);

    const bool sent = SendPokeClickOnce(kRepokeHidPokeTimeoutMs);
    g_repoke.sentAny = g_repoke.sentAny || (sent ? 1 : 0);
    g_repoke.waitUntil = GetTickCount64() + kRepokeAttemptWaitMs;

    Log("repoke: attempt=%d/%d sent=%d elapsed=%llums",
        g_repoke.attempt, kRepokeMaxAttempts, (int)sent,
        (unsigned long long)(GetTickCount64() - g_repoke.roundStart));
}

// 一次 Win32 调用结果的文字形式（快照里用）。
static std::string CallResultText(const Win32CallResult& r)
{
    if (!r.called) return "not-called";
    char buf[128] = {};
    snprintf(buf, sizeof(buf), "called=1 ok=%d err=%lu age=%llums",
        (int)r.ok, (unsigned long)r.err,
        (unsigned long long)(GetTickCount64() - r.at));
    return std::string(buf);
}

// P0 观测快照：只在状态转变时调用（第一次 fg 丢失 / 每 5s still-lost / 恢复）。
// 全部只读 API，不发送输入；只把结果拼成一行写日志。
static void LogZOrderSnapshot(const char* tag, HWND overlay)
{
    const ULONGLONG now = GetTickCount64();
    const double tSec = g_overlayStartTick ? (double)(now - g_overlayStartTick) / 1000.0 : 0.0;
    const unsigned long long sincePoke = g_lastPokeSentAt
        ? (unsigned long long)(now - g_lastPokeSentAt) : 0ull;

    const HWND fg = GetForegroundWindow();
    DWORD fgPid = 0;
    const DWORD fgTid = fg ? GetWindowThreadProcessId(fg, &fgPid) : 0;
    const std::string fgCls = WindowClassUtf8(fg);
    const std::string fgImg = fgPid
        ? Utf8Of(BaseNameOfPath(ProcessImagePath(fgPid))) : std::string();

    const std::wstring deskName = CurrentThreadDesktopName();
    DWORD inputErr = 0;
    const std::wstring inputName = InputDesktopName(&inputErr);
    const bool sameDesk = !deskName.empty() && !inputName.empty() &&
        _wcsicmp(deskName.c_str(), inputName.c_str()) == 0;

    POINT centerPt = { GetSystemMetrics(SM_CXSCREEN) / 2, GetSystemMetrics(SM_CYSCREEN) / 2 };
    HWND center = WindowFromPoint(centerPt);
    if (center) center = GetAncestor(center, GA_ROOT);
    DWORD centerPid = 0;
    if (center) GetWindowThreadProcessId(center, &centerPid);
    const std::string centerCls = WindowClassUtf8(center);

    std::string aboveText;
    int aboveCount = 0;
    for (HWND w = GetWindow(overlay, GW_HWNDPREV); w; w = GetWindow(w, GW_HWNDPREV))
    {
        if (!IsWindowVisible(w) || !WindowRectIntersectsScreen(w))
            continue;
        ++aboveCount;
        if (aboveCount > 6) continue;
        wchar_t wcls[256] = {};
        GetClassNameW(w, wcls, 256);
        DWORD wpid = 0;
        GetWindowThreadProcessId(w, &wpid);
        RECT rc = {};
        GetWindowRect(w, &rc);
        const LONG_PTR ex = GetWindowLongPtrW(w, GWL_EXSTYLE);
        char part[512] = {};
        snprintf(part, sizeof(part),
            "%s{hwnd=%p class=\"%s\" pid=%lu vis=%d topmost=%d rect=(%ld,%ld %ldx%ld)}",
            aboveText.empty() ? "" : ",", w, Utf8Of(wcls).c_str(), (unsigned long)wpid,
            (int)IsWindowVisible(w), (int)((ex & WS_EX_TOPMOST) != 0),
            rc.left, rc.top, rc.right - rc.left, rc.bottom - rc.top);
        aboveText += part;
    }

    const LONG_PTR overlayEx = GetWindowLongPtrW(overlay, GWL_EXSTYLE);
    const int overlayTopmost = (overlayEx & WS_EX_TOPMOST) != 0;

    const HWND logon = g_logonUiHwnd;
    const bool logonAlive = logon && IsWindow(logon) != FALSE;
    const std::string logonCls = logonAlive ? WindowClassUtf8(logon) : std::string();
    const bool logonVis = logonAlive && IsWindowVisible(logon);
    const bool logonTop = logonAlive &&
        (GetWindowLongPtrW(logon, GWL_EXSTYLE) & WS_EX_TOPMOST) != 0;

    Log("zorder-%s: t=%.1fs sincePoke=%llums fg=%p fgNull=%d fgClass=\"%s\" fgTid=%lu fgPid=%lu fgImg=%s "
        "desk=\"%s\" inputDesk=\"%s\" inputDeskErr=%lu sameDesk=%d "
        "center=%p centerClass=\"%s\" centerPid=%lu aboveCount=%d above=[%s] "
        "overlayTopmost=%d logonUi=%p logonUiAlive=%d logonUiClass=\"%s\" logonUiVisible=%d logonUiTopmost=%d "
        "overlaySetPos={%s} blockerSetPos={%s} attach={%s} setfg={%s} bringtop={%s} setfocus={%s} detach={%s} "
        "fgMissStreak=%d repokePhase=%d repokeAttempt=%d repokeFailStreak=%d repokeSessionRounds=%d",
        tag, tSec, sincePoke, fg, (int)(fg == nullptr), fgCls.c_str(), (unsigned long)fgTid,
        (unsigned long)fgPid, fgImg.c_str(),
        Utf8Of(deskName).c_str(), Utf8Of(inputName).c_str(), (unsigned long)inputErr, (int)sameDesk,
        center, centerCls.c_str(), (unsigned long)centerPid, aboveCount, aboveText.c_str(),
        overlayTopmost, logon, (int)logonAlive, logonCls.c_str(), (int)logonVis, (int)logonTop,
        CallResultText(g_lastOverlaySetPos).c_str(), CallResultText(g_lastBlockerSetPos).c_str(),
        CallResultText(g_lastAttachThreadInput).c_str(), CallResultText(g_lastSetForeground).c_str(),
        CallResultText(g_lastBringWindowToTop).c_str(), CallResultText(g_lastSetFocus).c_str(),
        CallResultText(g_lastDetachThreadInput).c_str(),
        g_fgMissStreak, (int)g_repoke.phase, g_repoke.attempt, g_repoke.failStreak, g_repoke.sessionRounds);
}

// 主循环 500ms 段调一次：先按状态转变写快照，再推进 re-poke 状态机。
static void ZOrderTick(HWND hwnd, ULONGLONG now)
{
    const bool fgOurs = (GetForegroundWindow() == hwnd);
    if (fgOurs)
    {
        if (g_zorderLostActive)
        {
            LogZOrderSnapshot("recovered", hwnd);
            g_zorderLostActive = false;
        }
    }
    else
    {
        if (!g_zorderLostActive)
        {
            LogZOrderSnapshot("lost", hwnd);
            g_zorderLostActive = true;
            g_zorderLastLostLogAt = now;
        }
        else if (now - g_zorderLastLostLogAt >= 5000)
        {
            LogZOrderSnapshot("still-lost", hwnd);
            g_zorderLastLostLogAt = now;
        }
    }

    RepokeTick(hwnd, now);
}

static bool PokeUntilOverlayGetsClick(HWND hwnd)
{
    const int kIntervalMs = 500;          // 两次点击的间隔（400~600ms 内，够 LogonUI 反应）
    const int kMaxAttempts = 10;          // 最多点 10 次
    const ULONGLONG kTimeoutMs = 8000;    // 总超时 8s（含每次 HidPoke 的耗时）
    const int kHidPokeTimeoutMs = 4000;   // 循环里单次 HidPoke 的超时：比首次短，保证总时长可控

    InterlockedExchange(&g_overlayReceivedClick, 0);
    const ULONGLONG start = GetTickCount64();
    int attempts = 0;
    bool sentAny = false;

    Log("poke-loop: start（interval=%dms max=%d timeout=%llums）",
        kIntervalMs, kMaxAttempts, (unsigned long long)kTimeoutMs);

    while (attempts < kMaxAttempts)
    {
        if (!PokeAllowed() || strcmp(g_state, "present") == 0)
        {
            Log("poke-loop: abort——闸门已关闭/主人已到场（attempt=%d state=%s）", attempts, g_state);
            return false;
        }

        const ULONGLONG elapsed = GetTickCount64() - start;
        if (elapsed >= kTimeoutMs)
        {
            Log("poke-loop: timeout 放弃 elapsed=%llums attempts=%d received=%d",
                (unsigned long long)elapsed, attempts, (int)OverlayReceivedClick());
            return false;
        }

        ++attempts;

        // 每轮都重新顶到最前 + 抢前台：我们等待期间 LogonUI 可能又把 z-order / 前台抢回去。
        // 顺序很重要：先让 overlay 在最前，这一击才有可能落在它身上。
        RaiseOverlayTopMost(hwnd);
        if (HasVisibleWindowAbove(hwnd))
            EnsureOverlayAboveVisible(hwnd);
        ForceForeground(hwnd);
        // 空窗口也能接住点击，但用户看到的是"没内容的窗口"；先让它把第一帧画出来。
        UpdateWindow(hwnd);

        const bool sent = SendPokeClickOnce(kHidPokeTimeoutMs);
        sentAny = sentAny || sent;

        // 鼠标消息是投递到线程消息队列的：不派发就永远进不了 WndProc，标志也就不会被置上。
        // 这里只捞鼠标按键消息（WM_LBUTTONDOWN..WM_LBUTTONUP），WM_PAINT / WM_QUIT 等
        // 全部留给主循环，行为与以前一致。
        const ULONGLONG waitUntil = GetTickCount64() + (ULONGLONG)kIntervalMs;
        while (!OverlayReceivedClick())
        {
            MSG msg;
            while (PeekMessageW(&msg, hwnd, WM_LBUTTONDOWN, WM_LBUTTONUP, PM_REMOVE))
                DispatchMessageW(&msg);

            if (OverlayReceivedClick() || GetTickCount64() >= waitUntil)
                break;

            Sleep(15);
        }

        const ULONGLONG spent = GetTickCount64() - start;
        if (OverlayReceivedClick())
        {
            Log("poke-loop: OK attempt=%d/%d sent=%d elapsed=%llums —— overlay 已收到点击，位于最前",
                attempts, kMaxAttempts, (int)sent, (unsigned long long)spent);
            return true;
        }

        // 点击等待期间闸门可能被 CP 的解锁 barrier 关掉：这代表后面不能再补点。
        if (!PokeAllowed())
        {
            Log("poke-loop: abort——等待点击期间闸门已关闭（attempt=%d elapsed=%llums）",
                attempts, (unsigned long long)spent);
            return false;
        }

        // 透明模式提前收手：中心点在最近一帧里是 alpha=0，这一击注定穿透到 LogonUI，
        // 再点多少次都不可能走到 overlay 的 WndProc —— 别让用户看着光标连点好几秒。
        // （画面里中心若正好是时钟/卡片这类不透明组件，就照常继续循环。）
        if (LayerClickPointTransparent())
        {
            Log("poke-loop: 放弃 attempt=%d/%d elapsed=%llums —— 点击点透明（分层窗口点击穿透），"
                "这一击落在下层窗口上，继续点也等不到点击",
                attempts, kMaxAttempts, (unsigned long long)spent);
            return false;
        }

        Log("poke-loop: attempt=%d/%d sent=%d elapsed=%llums 尚未收到点击，继续",
            attempts, kMaxAttempts, (int)sent, (unsigned long long)spent);
    }

    Log("poke-loop: 放弃 attempts=%d/%d sentAny=%d elapsed=%llums —— 未确认 overlay 收到点击",
        attempts, kMaxAttempts, (int)sentAny, (unsigned long long)(GetTickCount64() - start));
    return false;
}

static LRESULT CALLBACK WndProc(HWND h, UINT m, WPARAM w, LPARAM l)
{
    if (m == WM_DESTROY) { PostQuitMessage(0); return 0; }

    // 点击到达 overlay 的唯一证据：这一击落在了我们窗口上（真实点击 / 我们自己的合成点击都算）。
    // 只置标志，绝不在这里做钩子、重绘、文件 IO 之类的耗时操作。
    if (m == WM_LBUTTONDOWN)
    {
        InterlockedExchange(&g_overlayReceivedClick, 1);
        return 0;
    }
    // 只剩 5 秒一次的兜底刷新；秒刷新由主循环按 GetLocalTime 驱动，不再走这里。
    // 注意 InvalidateRect(FALSE) 只是标记脏区，真正的绘制在 WM_PAINT 里走
    // PaintFrame → PaintBackground，所以这条路径**确实会重新尝试**图片 / WE 分支；
    // 背景的"恢复"不依赖它（主循环每 15ms 的 WeFramePullOnce + g_weRetryPaintAt 更快）。
    if (m == WM_TIMER) { InvalidateRect(h, nullptr, FALSE); return 0; }

    // 不擦背景：整窗都是我们自己画的，让系统擦会多一次填充、放大闪烁
    if (m == WM_ERASEBKGND)
        return 1;

    if (m == WM_PAINT)
    {
        PAINTSTRUCT ps;
        HDC dc = BeginPaint(h, &ps);
        RECT rc;
        GetClientRect(h, &rc);

        // 透明模式：整帧走两遍绘制 → 反解 alpha → UpdateLayeredWindow。
        // 这条路径不往窗口 DC 上 BitBlt（分层窗口的窗口表面本来就不参与合成）。
        if (g_layered)
        {
            PaintLayered(h, rc);
        }
        else
        {
            // 双缓冲：先整帧画到内存位图，再一次性 BitBlt 到窗口。
            // 直接往窗口 DC 逐元素画时，用户能看到中间状态（背景已刷、文字还没跟上），就是那层轻微闪烁。
            HDC mem = CreateCompatibleDC(dc);
            HBITMAP bmp = CreateCompatibleBitmap(dc, rc.right, rc.bottom);
            if (mem && bmp)
            {
                const HGDIOBJ old = SelectObject(mem, bmp);
                PaintFrame(mem, rc);
                BitBlt(dc, 0, 0, rc.right, rc.bottom, mem, 0, 0, SRCCOPY);
                SelectObject(mem, old);
                DeleteObject(bmp);
                DeleteDC(mem);
            }
            else
            {
                // 内存 DC 创建失败时退回直绘，至少还能显示
                if (bmp) DeleteObject(bmp);
                if (mem) DeleteDC(mem);
                PaintFrame(dc, rc);
            }
        }

        EndPaint(h, &ps);

        // 这一帧已经画完、DC 也已经释放：如果画的是 present，现在才向 supervisor 确认。
        // 放在 EndPaint 之后是有意的（DC 还挂着时像素还没落到窗口表面）。
        ReportPresentShown();
        return 0;
    }

    return DefWindowProc(h, m, w, l);
}

// 让 GDI 直接画在物理像素上。不声明 DPI 感知时，系统按缩放比把整个窗口位图拖大，
// 文字会发虚；而且 GetSystemMetrics 返回的是虚拟分辨率，设计稿坐标的换算会多绕一层。
// 这里动态加载（老系统没有就保持原行为，不影响启动）。
static void EnableDpiAwareness()
{
    typedef BOOL(WINAPI* SetProcessDpiAwarenessContextFn)(void*);

    HMODULE user32 = GetModuleHandleW(L"user32.dll");
    if (user32)
    {
        auto setContext =
            (SetProcessDpiAwarenessContextFn)GetProcAddress(user32, "SetProcessDpiAwarenessContext");
        if (setContext)
        {
            // DPI_AWARENESS_CONTEXT_PER_MONITOR_AWARE_V2 == (DPI_AWARENESS_CONTEXT)-4
            if (setContext((void*)(INT_PTR)-4))
                return;
        }
        auto setAware = (BOOL(WINAPI*)())GetProcAddress(user32, "SetProcessDPIAware");
        if (setAware && setAware())
            return;
    }
    Log("dpi awareness: not enabled, metrics stay virtualized");
}

int WINAPI wWinMain(HINSTANCE hInst, HINSTANCE, LPWSTR lpCmdLine, int)
{
    g_overlayStartTick = GetTickCount64();
    EnableDpiAwareness();
    SetUnhandledExceptionFilter(&OverlayUnhandledException);
    AddVectoredExceptionHandler(1, &OverlayVectoredHandler);

    GdiplusLifetime gdiplus;   // 进程内第一个 GDI+ 对象之前必须完成 startup
    Log("overlay demo start");

    // 离屏自检（不建窗口、不切桌面）：Overlay.exe --render-hint <out.bmp> [scale]
    // 生产路径永远不会走到这里，命令行为空时行为与以前完全一致。
    {
        const std::vector<std::wstring> args = SplitCommandLine(lpCmdLine);
        if (!args.empty() && args[0] == L"--render-hint")
        {
            const std::wstring out = args.size() > 1
                ? args[1]
                : std::wstring(L"C:\\ProgramData\\Absentia\\hint-card.bmp");
            const double scale = args.size() > 2 ? wcstod(args[2].c_str(), nullptr) : 1.0;
            const bool legacy = args.size() > 3 && args[3] == L"legacy";
            ExitOverlayNow(RenderHintCardToBmp(out, scale, legacy));
        }

        // 离屏整帧（含背景）：Overlay.exe --render-frame <out.bmp> [width] [height]
        if (!args.empty() && args[0] == L"--render-frame")
        {
            const std::wstring out = args.size() > 1
                ? args[1]
                : std::wstring(L"C:\\ProgramData\\Absentia\\frame.bmp");
            const int width = args.size() > 2 ? (int)wcstol(args[2].c_str(), nullptr, 10) : 1600;
            const int height = args.size() > 3 ? (int)wcstol(args[3].c_str(), nullptr, 10) : 675;
            ExitOverlayNow(RenderFrameToBmp(out, width, height));
        }

        // 透明分层离屏验证：Overlay.exe --render-layer <out.bmp> [宽] [高]
        // 写 <out>.bmp（预乘 BGRA）+ <out>-checker.bmp（叠到棋盘格上的预览）。
        if (!args.empty() && args[0] == L"--render-layer")
        {
            const std::wstring out = args.size() > 1
                ? args[1]
                : std::wstring(L"C:\\ProgramData\\Absentia\\layer.bmp");
            const int width = args.size() > 2 ? (int)wcstol(args[2].c_str(), nullptr, 10) : 1600;
            const int height = args.size() > 3 ? (int)wcstol(args[3].c_str(), nullptr, 10) : 675;
            ExitOverlayNow(RenderLayerToBmp(out, width, height));
        }

        // 安全桌面窗口树探针：Overlay.exe --probe-desktop [out.txt]
        if (!args.empty() && args[0] == L"--probe-desktop")
        {
            const std::wstring out = args.size() > 1 ? args[1] : std::wstring();
            ExitOverlayNow(ProbeDesktop(out));
        }

        // 视频壁纸探针：Overlay.exe --probe-video <秒> [out.bmp] [宽] [高]
        if (!args.empty() && args[0] == L"--probe-video")
        {
            const double seconds = args.size() > 1 ? wcstod(args[1].c_str(), nullptr) : 5.0;
            const std::wstring out = args.size() > 2 ? args[2] : std::wstring();
            const int bmpWidth = args.size() > 3 ? (int)wcstol(args[3].c_str(), nullptr, 10) : 1600;
            const int bmpHeight = args.size() > 4 ? (int)wcstol(args[4].c_str(), nullptr, 10) : 675;
            ExitOverlayNow(ProbeVideo(seconds, out, bmpWidth, bmpHeight));
        }

        // 帧通道探针（跨会话验证用）：Overlay.exe --probe-weframe <秒> [out.bmp] [宽] [高]
        // 不建窗口、不切桌面，可以把收到的帧渲染成 BMP，并把尺寸 / 序号 / 帧龄 / 写者会话写进日志。
        if (!args.empty() && args[0] == L"--probe-weframe")
        {
            const double seconds = args.size() > 1 ? wcstod(args[1].c_str(), nullptr) : 5.0;
            const std::wstring out = args.size() > 2 ? args[2] : std::wstring();
            const int bmpWidth = args.size() > 3 ? (int)wcstol(args[3].c_str(), nullptr, 10) : 1600;
            const int bmpHeight = args.size() > 4 ? (int)wcstol(args[4].c_str(), nullptr, 10) : 675;
            ExitOverlayNow(ProbeWeFrame(seconds, out, bmpWidth, bmpHeight));
        }
    }
    // 注意：Winlogon 是安全桌面，SwitchDesktop 会被系统拒绝（183），
    // 所以 overlay 必须留在 Winlogon 桌面上，靠抢前台与 z-order 对抗 LogonUI。
    const bool onLockDesktop = false;
    HDESK desk = GetThreadDesktop(GetCurrentThreadId());
    wchar_t deskName[256] = {};
    DWORD needed = 0;
    if (desk) GetUserObjectInformationW(desk, UOI_NAME, deskName, sizeof(deskName), &needed);
    Log("desktop=%ls", deskName);

    // 同一会话只留一个 overlay：重复实例会各装一个 WH_KEYBOARD_LL、各建一个 topmost 窗口，
    // escape 序列要被前一个钩子吞掉一次，用户就得按好几轮才能全部关掉。
    if (!AcquireSingleInstance())
        return 0;

    // 先接上输入闸门，再走任何 PokeLogonUI / 点击循环。页面打不开时
    // PokeAllowed() 默认返回 false（除非显式允许 unmanaged 自检）。
    OpenInputGate();

    WNDCLASSEXW wc = { sizeof(wc) };
    wc.lpfnWndProc = WndProc;
    wc.hInstance = hInst;
    wc.hCursor = LoadCursor(nullptr, IDC_ARROW);
    wc.lpszClassName = L"AbsentiaOverlayDemo";
    RegisterClassExW(&wc);

    const int w = GetSystemMetrics(SM_CXSCREEN);
    const int h = GetSystemMetrics(SM_CYSCREEN);
    HWND hwnd = CreateWindowExW(WS_EX_TOPMOST | WS_EX_TOOLWINDOW,
        L"AbsentiaOverlayDemo", L"Absentia",
        WS_POPUP, 0, 0, w, h, nullptr, nullptr, hInst, nullptr);
    if (!hwnd) { Log("CreateWindowEx failed %lu", GetLastError()); return 1; }
    g_hwnd = hwnd;
    Log("window created visible=%d %dx%d", (int)IsWindowVisible(hwnd), w, h);

    // 背景是 transparent 的话，窗口一创建就得转成分层形态：分层窗口在第一次
    // UpdateLayeredWindow 之前完全不可见，等 ShowWindow 之后再切会先黑一下。
    SyncLayerMode(hwnd);

    // LogonUI 同样是 Topmost：只靠 WS_EX_TOPMOST 创建顺序压不住它，
    // 必须显式 SetWindowPos + 抢前台，否则要用户点一下屏幕才会浮上来。
    // 点完之后不能立刻显示：LogonUI 收到点击后还要 200~500ms 才切到凭据界面，
    // overlay 抢在它切换途中盖上去，用户看到的就是"闪一下"。
    // 等待时长来自 settings.json 的 lock.pokeDelayMs（默认 450，范围 0~3000）。
    if (PokeLogonUI())
    {
        const int pokeDelayMs = GetLayout().pokeDelayMs;
        if (pokeDelayMs > 0)
        {
            Log("LogonUI 已点击，等 %d ms 让它切到凭据界面再显示 overlay", pokeDelayMs);
            Sleep((DWORD)pokeDelayMs);
        }
    }

    HideLogonUI();
    SetLastError(0);
    const BOOL startupPlaced = SetWindowPos(hwnd, HWND_TOPMOST, 0, 0, w, h,
        SWP_SHOWWINDOW | SWP_NOACTIVATE);
    g_lastOverlaySetPos = MakeCallResult(startupPlaced);
    ShowWindow(hwnd, SW_SHOW);
    ForceForeground(hwnd);

    // 一可见就把真实的在场状态画出来：上面 ShowWindow 那一帧 g_state 还是 "unknown"，
    // 而接力的 poke 循环最长要跑 5 秒（每轮都 UpdateWindow，会把这帧重画出来）。
    // 锁屏时若主人已经在场，这一帧就是 CP 解锁必须等的前置条件 —— 见下面「present 渲染确认」。
    RefreshState();

    // 钩子必须在 overlay 一可见就装上：下面的点击循环最长要跑 5 秒，这段时间不吞键的话，
    // 用户抢先按下的键会落到 LogonUI 的凭据输入框里。
    HHOOK hook = SetWindowsHookExW(WH_KEYBOARD_LL, LowLevelKeyboardProc, GetModuleHandleW(nullptr), 0);
    Log("keyboard hook installed=%d", hook != nullptr);

    // 上面那一次 PokeLogonUI 只保证 LogonUI 开始切换；它可能还没切完，overlay 也可能
    // 没真正抢到最前。这里继续按 500ms 间隔合成点击，直到 overlay 自己收到 WM_LBUTTONDOWN
    // （= 那一击落在我们窗口上，它已经在最前）。最多 10 次 / 8s，超时只记日志、照常显示。
    PokeUntilOverlayGetsClick(hwnd);

    // 启动时的这一轮阻塞 poke 也算「上一次 re-poke」：从此刻起至少 5s 后才允许状态机重来。
    g_repoke.lastRoundEnd = GetTickCount64();

    // 兜底刷新定时器：5 秒一次，只在主循环万一被外部长时间拖住时保证画面还会更新。
    // 秒刷新不再依赖它——WM_TIMER 是低优先级消息，系统会把积压的同类消息合并，
    // 主循环只要阻塞一次（管道读超时、布局重载），消息泵就停，恢复后那几秒的定时器消息
    // 已经被合并掉，于是出现「某一秒停 2~3 秒、下一秒连跳 2~3 秒」。
    // 现在时钟由主循环按 GetLocalTime 自己判断节拍（见下面的 tick 逻辑）。
    // poke 循环可能已经跑了好几秒，这里再取一次：让 UpdateWindow 出的这一帧
    // （overlay 在等主循环接手之前的那一帧）尽量是最新的状态。
    RefreshState();
    SetTimer(hwnd, 1, 5000, nullptr);
    UpdateWindow(hwnd);

    // 常驻：主循环 tick 15ms（亚秒格式 8ms），状态管道每 200ms 一次，1s/6s/11s 各截一张图
    const ULONGLONG start = GetTickCount64();
    int shotIndex = 0;

    // ---- 时钟节拍状态（取代 WM_TIMER）----
    bool subSecond = LayoutUsesSubSecond();
    bool haveTimeKey = false;
    unsigned long long timeKey = 0;
    std::string lastState(g_state);
    double lastSim = g_sim;
    ULONGLONG lastPaint = 0;
    ULONGLONG lastStatePoll = 0;

    // 秒变化间隔日志：默认只记异常拍（|Δ-1000ms| > 50ms），避免把 overlay.log 刷满；
    // 需要完整分布时设 ABSENTIA_CLOCK_LOG=1，每一拍都记。
    const bool logEveryBeat = EnvValue(L"ABSENTIA_CLOCK_LOG") == L"1";
    int lastBeatSecond = -1;
    double lastBeatAtMs = 0.0;

    // 现场调试截图默认关闭：三张 live-N.bmp 在 4K 屏上各约 44MB，正常锁屏不应每次启动都落盘。
    // 需要排查渲染时显式设 ABSENTIA_OVERLAY_SHOTS=1（仍按原来的 1s / 6s / 11s 覆盖写 3 张）。
    const bool captureLiveShots = EnvValue(L"ABSENTIA_OVERLAY_SHOTS") == L"1";
    if (!captureLiveShots)
        Log("live screenshots disabled (set ABSENTIA_OVERLAY_SHOTS=1 to enable)");

    // WE 帧到货时可能正好撞上 16ms 最小重绘间隔：先记下来，下一拍再画，别把这一帧丢掉
    bool pendingPaint = false;

    // 主循环上次迭代的时刻：resume（GetTickCount64 含睡眠）靠它产生 >5s 的 gap。
    ULONGLONG lastLoopAt = GetTickCount64();
    // 500ms 段的节拍（原来 static 在循环体内；resume 时需要把它清零以强制立即重排一次）。
    ULONGLONG lastRaise = 0;

    while (true)
    {
        const ULONGLONG loopAt = GetTickCount64();

        // 0) resume re-arm（02-laptop G3）：主循环两次迭代间隔 > 5s = 进程刚被挂起/系统刚醒
        //    （GetTickCount64 包含睡眠时间）。等价于刚进入时的流程：这一拍强制把 500ms 段跑一遍
        //    （HideLogonUI → SetWindowPos → ForceForeground → z-order 验证 → UpdateWindow），
        //    并让下面的 re-poke 状态机立刻（不等退避）重新开始一轮。首次循环不会触发。
        if (lastLoopAt != 0 && loopAt - lastLoopAt > 5000)
        {
            Log("resume re-arm: gap=%llums（主循环停摆，按刚 resume 处理）",
                (unsigned long long)(loopAt - lastLoopAt));
            // 作废睡眠前正在等待点击的那一轮（睡眠里那个标志没有意义了）。
            if (g_repoke.phase != REPOKE_IDLE)
            {
                Log("resume re-arm: 作废等待中的一轮 attempt=%d", g_repoke.attempt);
                g_repoke.phase = REPOKE_IDLE;
            }
            InterlockedExchange(&g_overlayReceivedClick, 0);
            g_fgMissStreak = 0;
            g_aboveRepokeArmed = true;
            g_resumeRepokePending = true;      // 下一拍 RepokeTick 以 trigger=resume 开一轮
            g_repoke.failStreak = 0;           // 新的一段：清退避/上限（present 保护仍然生效）
            g_repoke.sessionRounds = 0;
            g_repoke.exhaustedLogged = 0;
            g_repoke.lastRoundEnd = 0;
            g_zorderLostActive = false;        // 观测重新开始，不在 resume 后凭旧状态落一条 still-lost
            g_zorderLastLostLogAt = 0;
            lastRaise = 0;                     // 强制这一拍执行 500ms 段（Hide/顶前/UpdateWindow）
            UpdateWindow(hwnd);                // 同刚进入时：先让这一帧真的画出来
        }
        lastLoopAt = loopAt;

        // 1) 状态管道：短超时（≤50ms）+ 200ms 节流。
        //    supervisor 没起时 CreateFileW 立刻失败；起了但不回话时最多等 50ms，
        //    消息泵与时钟不会再被它拖住。
        if (loopAt - lastStatePoll >= 200)
        {
            lastStatePoll = loopAt;
            RefreshState();
        }

        // 2) 配置热重载（内部已限流到 3s 一次）；布局变了可能改变是否需要亚秒刷新
        if (MaybeReloadLayout())
            subSecond = LayoutUsesSubSecond();

        // 2b) WE 帧通道：只看一眼共享内存头，序号变了才拷像素（背景不是 wallpaperEngine 时
        //     内部直接返回，连映射都不打开）
        if (WeFramePollOnce())
            pendingPaint = true;

        // 2b-2) 视频壁纸：与布局对齐（模式 / 路径变了就重启播放器）+ 有新帧才重绘。
        //       没有新帧时这里只做一次帧序号比较，不会重画整屏。
        if (VideoTick())
            pendingPaint = true;

        // 上一次绘制退回了纯色：到点强制重画一次。这是"首次退回纯色 → 永久黑屏"的解药：
        // 即使 PollOnce 这一拍没报 changed（例如映射刚打开、帧还没到），绘制路径也会
        // 重新进入 PaintBackground 的 WE 分支再试一次。
        if (g_weRetryPaintAt != 0 && loopAt >= g_weRetryPaintAt)
        {
            g_weRetryPaintAt = 0;
            pendingPaint = true;
        }
        // 视频壁纸同理：上一次绘制退回了纯色，到点强制重画一次让绘制路径重新进 video 分支
        if (g_vidRetryPaintAt != 0 && loopAt >= g_vidRetryPaintAt)
        {
            g_vidRetryPaintAt = 0;
            pendingPaint = true;
        }

        // 3) 时钟：按「显示内容真正依赖的时间签名」判断要不要重画，不再等定时器消息
        SYSTEMTIME now;
        GetLocalTime(&now);
        const unsigned long long key = TimeSignature(now, subSecond);
        const bool timeChanged = !haveTimeKey || key != timeKey;
        const bool stateChanged = strcmp(g_state, lastState.c_str()) != 0 || g_sim != lastSim;

        // 亚秒格式 / 有动态壁纸帧 / 正在播视频时给一帧最小间隔 16ms（≈60Hz）；
        // 秒格式本来就是 1s 一次。视频的"有新帧"由 VideoTick 的帧序号决定，
        // 这里的 16ms 只是防止同一帧被重复画成高频空转。
        const ULONGLONG minGap = (subSecond || g_weFresh || g_vidFresh) ? 16 : 0;
        if (stateChanged && strcmp(g_state, "present") == 0)
        {
            // present 这一帧不许等下一拍：它是 CP 解锁的前置条件，不能被 16ms 节流、
            // 也不能被消息泵里其它活往后拖。RDW_UPDATENOW 同步走完一次 WM_PAINT
            //（里面 EndPaint 之后会发 SHOWN|present）。
            RedrawWindow(hwnd, nullptr, nullptr,
                RDW_INVALIDATE | RDW_UPDATENOW | RDW_ALLCHILDREN);
            lastPaint = GetTickCount64();
            pendingPaint = false;
        }
        else if ((timeChanged || stateChanged || pendingPaint) && loopAt - lastPaint >= minGap)
        {
            InvalidateRect(hwnd, nullptr, FALSE);
            UpdateWindow(hwnd);   // 立刻画，不等消息循环空闲，否则又变成「延迟一拍」
            lastPaint = GetTickCount64();
            pendingPaint = false;
        }
        if (timeChanged)
        {
            timeKey = key;
            haveTimeKey = true;
        }
        lastState.assign(g_state);
        lastSim = g_sim;

        // 4) 秒变化间隔实测（QPC 计时）：主循环一旦被拖住，这里会直接暴露成 2000/3000ms
        if (now.wSecond != lastBeatSecond)
        {
            const double atMs = QpcNowMs();
            if (lastBeatSecond >= 0)
            {
                const double delta = atMs - lastBeatAtMs;
                const double err = delta - 1000.0;
                if (logEveryBeat || err > 50.0 || err < -50.0)
                    Log("clock beat: second=%02u delta=%.1fms err=%+.1fms",
                        (unsigned)now.wSecond, delta, err);
            }
            lastBeatSecond = (int)now.wSecond;
            lastBeatAtMs = atMs;
        }

        // 5) LogonUI 会在我们不注意时把自己重新显示出来（系统会重建它），
        //    所以每 500ms 检查一次：只要它可见就藏掉，同时把 overlay 顶回最前。
        if (loopAt - lastRaise > 500)
        {
            lastRaise = loopAt;

            // 重新枚举：LogonUI 被系统重建过，重新把它压到下面。
            // 透明模式下这是「压在下面但仍然可见」—— 我们的分层窗口只在组件处不透明，
            // 其余像素是 alpha=0，LogonUI（含 Wallpaper Engine 的动态锁屏壁纸）原样透上来。
            HideLogonUI();

            // 设置在锁屏期间被改动（背景切到 / 切回 transparent）时热切换窗口形态
            SyncLayerMode(hwnd);

            // 防闪烁：已经可见、topmost、且上面没有可见窗口时什么都不做。
            // 旧版每 500ms 无条件 SetWindowPos(HWND_TOPMOST, SWP_SHOWWINDOW)，会逼合成器 /
            // 分层窗口反复重排 z-order —— 在慢机器 / 透明模式下就是肉眼可见的频繁闪烁。
            // 真需要修 z-order 时也限频（≥1s），避免和 LogonUI / 系统 popup 来回拉扯。
            if (!OverlayIsStableTopmost(hwnd)
                && (g_lastZorderFixAt == 0 || loopAt - g_lastZorderFixAt >= 1000))
            {
                g_lastZorderFixAt = loopAt;
                RaiseOverlayTopMost(hwnd);

                // HWND_TOPMOST 只保证在所有非 topmost 窗口之上：band 内部有没有人压着我们，
                // 要用 GW_HWNDPREV 链验证；有就 HWND_TOP + 把 blocker 插到 overlay 后面。
                if (HasVisibleWindowAbove(hwnd))
                    EnsureOverlayAboveVisible(hwnd);
            }

            if (GetForegroundWindow() != hwnd)
                ForceForeground(hwnd);

            // P0 观测（只在 fg 丢 / 每5s still-lost / 恢复 时写一行）+ P1 re-poke 状态机
            // （每次 tick 只推进一步，不在这里同步 Sleep 等点击）。
            ZOrderTick(hwnd, loopAt);
        }

        // 6) 调试截图（默认关闭；仅在 ABSENTIA_OVERLAY_SHOTS=1 时按 1s / 6s / 11s 覆盖写 3 张）
        if (captureLiveShots)
        {
            const int elapsed = (int)(GetTickCount64() - start);
            if (elapsed >= shotIndex * 5000 + 1000 && shotIndex < 3)
            {
                wchar_t path[256];
                swprintf_s(path, L"C:\\ProgramData\\Absentia\\live-%d.bmp", shotIndex + 1);
                SaveWindowBmp(hwnd, path);
                Log("shot %d at %dms state=%hs", shotIndex + 1, elapsed, g_state);
                shotIndex++;
            }
        }

        // 7) 消息泵：低级键盘钩子的回调要走本线程消息队列派发，tick 越小触发越及时
        MSG msg;
        while (PeekMessageW(&msg, nullptr, 0, 0, PM_REMOVE))
        {
            if (msg.message == WM_APP_ESCAPE_MATCHED || msg.message == WM_CLOSE || msg.message == WM_QUIT)
            {
                // escape 序列是在钩子回调里记下的（那边不能阻塞），真正的收尾全在这里做：
                // 写日志 -> 恢复 LogonUI -> 摘钩子（别再吞别人的按键）-> 关窗口退出。
                if (msg.message == WM_APP_ESCAPE_MATCHED)
                    Log("escape sequence matched, closing overlay（实例 pid=%lu）",
                        (unsigned long)GetCurrentProcessId());
                else
                    Log("exit requested");
                RestoreLogonUI();
                if (onLockDesktop) LeaveLockDesktop();
                if (hook) UnhookWindowsHookEx(hook);
                // libvlc 的 vout 线程还在跑时卸载它的代码段会直接崩：必须在退出前收干净。
                VideoShutdown();
                DestroyWindow(hwnd);
                ExitOverlayNow(0);
                return 0;   // 理论到不了（ExitOverlayNow 不返回），留着让编译器满意
            }
            TranslateMessage(&msg);
            DispatchMessageW(&msg);
        }

        // 8) 小睡：15ms ≈ 系统定时器粒度（15.6ms），秒边界最晚约 16ms 后被发现；
        //    亚秒格式用 8ms（实际同样被粒度抬到 ~15.6ms，约 64Hz）。绝不忙等。
        Sleep(subSecond ? 8 : 15);
    }

    ShutdownHidPokeSession(true);
    Log("overlay demo exit");
    DestroyWindow(hwnd);
    return 0;
}
