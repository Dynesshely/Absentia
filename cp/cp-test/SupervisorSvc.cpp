// SupervisorSvc.exe —— SYSTEM 常驻：
//   1) 命名管道汇总在场状态（ABS / QUERY）与 overlay 的渲染确认（SHOWN）
//   2) 监听 WTS 会话锁屏事件，锁屏时把 Overlay 拉进 Winlogon 桌面，解锁时清理
//   3) Wallpaper Engine 帧通道：建 Global\AbsentiaWeFrame（普通用户建不出 Global 对象，
//      只有服务能建），由 Absentia 直写像素（首选）；管道只传 CTL 控制信号与状态查询，
//      旧的「管道搬像素」保留为兜底（见 WeFrameShared.h 顶部的两段数据流）
#include <windows.h>
#include <wtsapi32.h>
#include <tlhelp32.h>
#include <sddl.h>
#include <cstdio>
#include <string>
#include <vector>
#include "WeFrameShared.h"
#include "InputGateShared.h"
#include "LogRotate.h"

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

    // 「overlay 已经把 present 那一帧真的画到屏幕上」的时刻；0 = 本轮 present 还没有确认。
    // CP 解锁前会等它（QUERY 第 4 段），所以这里必须严格按「一轮 present 一个确认」来维护：
    //   * 状态从别的值变成 present  -> 清零（上一轮的确认不能替新一轮背书）；
    //   * overlay 发来 SHOWN|present -> 记时刻；
    //   * 解锁（StopOverlay）-> 清零。
    ULONGLONG overlayShown = 0;
};

static Shared g;
static HWND g_hwnd = nullptr;
static DWORD g_overlayPid = 0;
// 管道线程读心跳用（不拿 g_overlayCs，避免挡住 CP 的 QUERY 120ms 预算）
static volatile LONG g_overlayPidHint = 0;
// Overlay 主循环每 200ms 发一次 QUERY，这条时间戳就是它的存活心跳
static volatile LONG64 g_lastOverlayQueryTick = 0;

// ---- InputGate 共享页（服务独占写 lease；Overlay 写点击遥测） ----------------
static HANDLE g_gateMapping = nullptr;
static absentia::gate::Page* g_gatePage = nullptr;
static uint64_t g_gateNextToken = 0;
static uint64_t g_gateEpisode = 0;
static bool g_gateAllowedByEpisode = false;   // 当前锁屏 episode 内允许开闸
static bool g_gateBlockedByPresent = false;   // owner 在场：禁点
static bool g_gateBlockedByUnlock = false;    // CP 解锁 barrier：禁点
static bool g_serviceMode = false;            // true = 由 SCM 拉起；false = 手动调试运行
static volatile bool g_stopRequested = false;
// App 每 1s 发一次 ABS；连续 5s 没有任何上报就认为主程序已退出。
// 这里必须显著小于 CP 的 90s present 新鲜期，否则 App 死后还能拿旧 present 自动解锁。
static constexpr ULONGLONG kAppHeartbeatTimeoutMs = 5000;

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

    // 服务 / 独立运行启动后第一次写日志前只检查一次：超过 8 MiB 就把当前文件挪到
    // supervisor.log.1（覆盖旧 .1）。被占用 / 权限不足时 MoveFileExW 失败，静默继续追加。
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

// ============================================================================
//  单 overlay 保护（竞态修复）
//
//  修复前（2026-12-13 13:43:48 / 13:49:01 两次锁屏的 supervisor.log 都能看到）：
//    * 拉起 overlay 有两条互不相干的路径：WatchThread 轮询 LogonUI（1.5s 一次）与
//      WndProc 里的 WTS_SESSION_LOCK。同一次锁屏两条都会触发，各拉一个 Overlay.exe；
//    * 原来的去重只看 g_overlayPid —— 那是 Supervisor.exe（launcher）的 pid，
//      而 launcher 把 overlay 交给 winlogon token 后立刻退出（<100ms），
//      于是这个守卫事实上永远失效（日志里 "overlay launcher started" 连发就是它）；
//    * 两个 Overlay.exe 各装一个 WH_KEYBOARD_LL，前一个钩子 return 1 吞键，
//      escape 序列要按好几轮才能把两个都关掉（overlay.log 两次 matched 相差 4 秒）。
//
//  修复：① 一把临界区把两条路径的拉起 / 清理串成一条线；
//        ② 去重改成"本目录的 Overlay.exe 进程是否还活着"（按 image path 校验）；
//        ③ Overlay.exe 自己还有一层 Local\AbsentiaOverlay.<session> 命名互斥量兜底。
// ============================================================================
static CRITICAL_SECTION g_overlayCs;
static bool g_overlayCsReady = false;

static bool ImagePathOf(DWORD pid, std::wstring& path)
{
    path.clear();
    wchar_t img[MAX_PATH] = {};
    DWORD size = MAX_PATH;
    HANDLE h = OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION, FALSE, pid);
    if (!h)
        return false;
    const bool ok = QueryFullProcessImageNameW(h, 0, img, &size) != FALSE;
    CloseHandle(h);
    if (ok)
        path.assign(img, size);
    return ok;
}

// 本目录的 Overlay.exe 是否已有活着的实例。命中就通过 foundPid / foundSession 报回去。
static bool OverlayAlreadyRunning(DWORD* foundPid, DWORD* foundSession)
{
    const std::wstring self = OverlayExe();
    const DWORD consoleSession = WTSGetActiveConsoleSessionId();

    HANDLE snap = CreateToolhelp32Snapshot(TH32CS_SNAPPROCESS, 0);
    if (snap == INVALID_HANDLE_VALUE)
        return false;

    bool found = false;
    PROCESSENTRY32W pe = {};
    pe.dwSize = sizeof(pe);
    if (Process32FirstW(snap, &pe))
    {
        do
        {
            if (_wcsicmp(pe.szExeFile, L"Overlay.exe") != 0)
                continue;

            std::wstring path;
            if (!ImagePathOf(pe.th32ProcessID, path))
            {
                Log("start overlay: 查不到 pid=%lu 的 image path，忽略它（Overlay 自己的互斥量会兜住）",
                    (unsigned long)pe.th32ProcessID);
                continue;
            }

            if (_wcsicmp(path.c_str(), self.c_str()) != 0)
            {
                Log("start overlay: 跳过非本目录的 Overlay.exe pid=%lu image=%ls",
                    (unsigned long)pe.th32ProcessID, path.c_str());
                continue;
            }

            // 只认控制台会话里的 Overlay.exe：别的会话（RDP / 切换用户残留）的 overlay
            // 不能算作「已经有本会话的 overlay 在跑」，也不该替它发心跳。
            DWORD overlaySession = 0;
            if (!ProcessIdToSessionId(pe.th32ProcessID, &overlaySession) || overlaySession != consoleSession)
            {
                static ULONGLONG lastSkipLogTick = 0;
                const ULONGLONG now = GetTickCount64();
                if (lastSkipLogTick == 0 || now - lastSkipLogTick >= 60000)
                {
                    lastSkipLogTick = now;
                    Log("start overlay: 跳过非控制台会话的 Overlay.exe pid=%lu session=%lu（console=%lu）",
                        (unsigned long)pe.th32ProcessID, (unsigned long)overlaySession,
                        (unsigned long)consoleSession);
                }
                continue;
            }

            if (foundPid) *foundPid = pe.th32ProcessID;
            if (foundSession)
            {
                *foundSession = overlaySession;
            }
            found = true;
            break;
        } while (Process32NextW(snap, &pe));
    }
    CloseHandle(snap);
    return found;
}

// 清掉「overlay 已渲染 present」的确认。新一轮锁屏 / 新一轮 present / 解锁时都要清，
// 否则上一轮留下的确认会让 CP 直接放行 —— 那正是「UI 还没更新就解锁」的成因之一。
static void ResetOverlayShown(const char* why)
{
    EnterCriticalSection(&g.cs);
    const bool had = g.overlayShown != 0;
    g.overlayShown = 0;
    LeaveCriticalSection(&g.cs);

    if (had)
        Log("overlay shown 确认已清零（%s）", why);
}

// ============================================================================
//  InputGate：锁屏期间「合成点击许可」的唯一权威
//
//  旧模型只有 presence 状态：Overlay 每 200ms 轮询、HidPoke 完全不知道状态，
//  CP 又在 present 后最长 2.5s 就提交凭据。于是「锁屏瞬间抬头」会出现：
//  CP 已经/即将解锁，Overlay 的点击子进程还在跑，最后一下落到用户桌面。
//
//  新模型把「状态」和「注入权」拆开：
//    * Supervisor 在锁屏 episode 内生成 lease（非 0 token）；
//    * present / CP 解锁 barrier / episode 结束，都先把 lease 置 0；
//    * Overlay 点击前读 lease，点击期间写 inFlightLease，结束写 lastClickEndTick；
//    * HidPoke 用 --lease 校验，lease 不匹配连设备都不创建；
//    * CP 的 UNLOCK_PREPARE 等 inFlight 归零 + quiet window 后才允许提交。
// ============================================================================

static void GateResetPokeTelemetryLocked()
{
    if (!g_gatePage) return;
    InterlockedExchange64((volatile LONG64*)&g_gatePage->inFlightLease, 0);
    InterlockedExchange64((volatile LONG64*)&g_gatePage->lastClickEndTick, 0);
    MemoryBarrier();
}

static void GateWriteMetaLocked(absentia::gate::Phase phase, absentia::gate::Reason reason)
{
    if (!g_gatePage) return;
    g_gatePage->episode = g_gateEpisode;
    g_gatePage->phase = (uint32_t)phase;
    g_gatePage->reason = (uint32_t)reason;
    g_gatePage->ownerPid = GetCurrentProcessId();
    InterlockedExchange64((volatile LONG64*)&g_gatePage->updatedTick, (LONG64)GetTickCount64());
    MemoryBarrier();
}

static void GateCloseLocked(absentia::gate::Phase phase, absentia::gate::Reason reason)
{
    if (!g_gatePage) return;
    const uint64_t had = g_gatePage->lease;
    InterlockedExchange64((volatile LONG64*)&g_gatePage->lease, 0);
    g_gatePage->lastCloseTick = GetTickCount64();
    GateWriteMetaLocked(phase, reason);
    if (had != 0)
        Log("input-gate: close phase=%u reason=%u episode=%llu（旧 lease=0x%016llX）",
            (unsigned)phase, (unsigned)reason, (unsigned long long)g_gateEpisode, (unsigned long long)had);
}

static void GateOpenLocked(absentia::gate::Phase phase, absentia::gate::Reason reason)
{
    if (!g_gatePage) return;
    if (!g_gateAllowedByEpisode || g_gateBlockedByPresent || g_gateBlockedByUnlock)
    {
        GateCloseLocked(phase, reason);
        return;
    }

    const uint64_t token = ++g_gateNextToken == 0 ? ++g_gateNextToken : g_gateNextToken;
    g_gatePage->lastOpenTick = GetTickCount64();
    GateWriteMetaLocked(phase, reason);
    InterlockedExchange64((volatile LONG64*)&g_gatePage->lease, (LONG64)token);
    MemoryBarrier();
    Log("input-gate: open phase=%u reason=%u episode=%llu lease=0x%016llX",
        (unsigned)phase, (unsigned)reason, (unsigned long long)g_gateEpisode, (unsigned long long)token);
}

static void GateEnsureOpenLocked(absentia::gate::Phase phase, absentia::gate::Reason reason)
{
    if (!g_gatePage) return;
    if (g_gateBlockedByPresent || g_gateBlockedByUnlock || !g_gateAllowedByEpisode)
    {
        GateCloseLocked(phase, reason);
        return;
    }
    if (g_gatePage->lease == 0)
        GateOpenLocked(phase, reason);
    else
        GateWriteMetaLocked(phase, reason);
}

// 调用方持有 g.cs。返回 true = 当前没有在途点击，且距离最后一次点击结束
// 已经超过 quiet window（从未点过也算静默）。
static bool GatePokeQuietLocked(ULONGLONG now, ULONGLONG& quietMs)
{
    quietMs = 0;
    if (!g_gatePage)
        return true;

    const uint64_t inFlight = g_gatePage->inFlightLease;
    const uint64_t ended = g_gatePage->lastClickEndTick;
    MemoryBarrier();
    if (inFlight != 0)
        return false;
    if (ended != 0 && now >= ended)
        quietMs = now - ended;
    return quietMs >= absentia::gate::kQuietAfterClickMs;
}

// 只判断「没有在途点击」，不要求 quiet window。SHOWN 只需要前者；
// CP 的 barrier 才需要后者（让最后一条 HID 报告落到仍然是安全桌面的输入队列里）。
static bool GatePokeIdleLocked()
{
    if (!g_gatePage)
        return true;
    return g_gatePage->inFlightLease == 0;
}

// 调用方持有 g.cs。App 存活只由「最近一次 ABS 是否足够新」决定。
static bool AppAliveLocked(ULONGLONG now)
{
    return g.updated != 0 && now >= g.updated && (now - g.updated) <= kAppHeartbeatTimeoutMs;
}

// 不持锁调用；lock order 为 g_overlayCs -> g.cs 时也安全。
static bool AppAliveNow()
{
    EnterCriticalSection(&g.cs);
    const bool alive = AppAliveLocked(GetTickCount64());
    LeaveCriticalSection(&g.cs);
    return alive;
}

// 调用方持有 g.cs；g.state 刚更新后调用。
static void GateApplyStateLocked(const char* state, const char* prev)
{
    (void)prev;
    const bool present = state != nullptr && strcmp(state, "present") == 0;
    g_gateBlockedByPresent = present;
    if (present)
        GateCloseLocked(absentia::gate::Phase::Present, absentia::gate::Reason::PresencePresent);
    else if (g_gateAllowedByEpisode && !g_gateBlockedByUnlock)
        GateEnsureOpenLocked(absentia::gate::Phase::Armed, absentia::gate::Reason::PresenceAbsent);
    else
        GateCloseLocked(absentia::gate::Phase::Securing, absentia::gate::Reason::PresenceAbsent);
}

static void GateBeginEpisodeLocked()
{
    ++g_gateEpisode;
    g_gateAllowedByEpisode = true;
    g_gateBlockedByUnlock = false;
    g_gateBlockedByPresent = (strcmp(g.state.c_str(), "present") == 0);
    if (g_gateBlockedByPresent)
        GateCloseLocked(absentia::gate::Phase::Present, absentia::gate::Reason::EpisodeBegin);
    else
        GateOpenLocked(absentia::gate::Phase::Securing, absentia::gate::Reason::EpisodeBegin);
}

static void GateEndEpisodeLocked(const char* why)
{
    const uint64_t oldEpisode = g_gateEpisode;
    g_gateAllowedByEpisode = false;
    g_gateBlockedByUnlock = false;
    g_gateBlockedByPresent = false;
    GateCloseLocked(absentia::gate::Phase::Unlocked, absentia::gate::Reason::EpisodeEnd);
    GateResetPokeTelemetryLocked();
    if (g_gatePage) g_gatePage->episode = g_gateEpisode;
    Log("input-gate: episode end episode=%llu reason=%s",
        (unsigned long long)oldEpisode, why ? why : "?");
}

static void CreateInputGate()
{
    const std::wstring name = absentia::gate::MappingName();
    const SIZE_T size = absentia::gate::kPageSize;

    // 生产模式（SCM 拉起，SYSTEM）：只给 SYSTEM/管理员读写。交互用户会话里的进程
    // 不需要看到 lease，不授予 IU 读权限，避免用户态进程拿当前 token 去驱动 HidPoke。
    // 独立调试模式（run-dev / 自检，非 SYSTEM）额外给 IU 只读，否则探针自己也读不到页。
    const wchar_t* kSddl = g_serviceMode
        ? L"D:(A;;GA;;;SY)(A;;GA;;;BA)"
        : L"D:(A;;GA;;;SY)(A;;GA;;;BA)(A;;GR;;;IU)";
    PSECURITY_DESCRIPTOR sd = nullptr;
    SECURITY_ATTRIBUTES sa = { sizeof(sa), nullptr, FALSE };
    if (ConvertStringSecurityDescriptorToSecurityDescriptorW(kSddl, SDDL_REVISION_1, &sd, nullptr))
        sa.lpSecurityDescriptor = sd;

    g_gateMapping = CreateFileMappingW(INVALID_HANDLE_VALUE, &sa, PAGE_READWRITE, 0,
        (DWORD)size, name.c_str());
    const DWORD createErr = GetLastError();
    if (sd) LocalFree(sd);

    if (!g_gateMapping)
    {
        Log("input-gate: 创建共享页 %ls 失败 err=%lu（Overlay 将拒绝点击）",
            name.c_str(), (unsigned long)createErr);
        return;
    }

    void* view = MapViewOfFile(g_gateMapping, FILE_MAP_ALL_ACCESS, 0, 0, size);
    if (!view)
    {
        Log("input-gate: MapViewOfFile 失败 err=%lu", (unsigned long)GetLastError());
        CloseHandle(g_gateMapping);
        g_gateMapping = nullptr;
        return;
    }

    g_gatePage = (absentia::gate::Page*)view;
    memset(g_gatePage, 0, size);
    // token 从时间 + pid 派生，避免服务重启后从 1 重新计数，和上一进程遗留的
    // HidPoke 子进程撞同一个 lease（64 位 ABA）。
    g_gateNextToken = (GetTickCount64() << 16) ^ (uint64_t)GetCurrentProcessId();
    g_gatePage->magic = absentia::gate::kMagic;
    g_gatePage->version = absentia::gate::kVersion;
    g_gatePage->pageSize = (uint16_t)size;
    g_gatePage->ownerPid = GetCurrentProcessId();
    g_gatePage->phase = (uint32_t)absentia::gate::Phase::Unlocked;
    g_gatePage->reason = (uint32_t)absentia::gate::Reason::None;
    InterlockedExchange64((volatile LONG64*)&g_gatePage->updatedTick, (LONG64)GetTickCount64());
    InterlockedExchange64((volatile LONG64*)&g_gatePage->lease, 0);

    Log("input-gate: 共享页就绪 name=%ls size=%llu alreadyExists=%d pid=%lu",
        name.c_str(), (unsigned long long)size, (createErr == ERROR_ALREADY_EXISTS) ? 1 : 0,
        (unsigned long)GetCurrentProcessId());
}

DWORD WINAPI InputGateHeartbeatThread(LPVOID)
{
    // lease 的有效性不只看非 0，还要看服务还活着：updatedTick 每 500ms 推进一次。
    // 服务崩溃/被挂起后 3 秒，Overlay 与 HidPoke 读到的心跳过期，自动停止点击。
    while (!g_stopRequested)
    {
        EnterCriticalSection(&g.cs);
        if (g_gatePage)
            InterlockedExchange64((volatile LONG64*)&g_gatePage->updatedTick, (LONG64)GetTickCount64());
        LeaveCriticalSection(&g.cs);
        Sleep(500);
    }
    return 0;
}

// 调用方必须已持有 g_overlayCs
static void StartOverlayLocked()
{
    // App 不在线时绝不拉起 Overlay（也无从判断主人；锁屏交给系统原生界面）。
    if (!AppAliveNow())
    {
        Log("start overlay skipped: app heartbeat not alive");
        return;
    }

    DWORD existingPid = 0;
    DWORD existingSession = 0;
    if (OverlayAlreadyRunning(&existingPid, &existingSession))
    {
        Log("start overlay: 已有 overlay 在跑 pid=%lu session=%lu，跳过拉起（同一会话只留一个实例）",
            (unsigned long)existingPid, (unsigned long)existingSession);
        g_overlayPid = existingPid;   // 记下来，解锁时仍会按路径收掉
        InterlockedExchange(&g_overlayPidHint, (LONG)existingPid);
        EnterCriticalSection(&g.cs);
        GateEnsureOpenLocked(absentia::gate::Phase::Armed, absentia::gate::Reason::OverlayStart);
        LeaveCriticalSection(&g.cs);
        return;
    }

    std::wstring cmd = std::wstring(L"\"") + SupervisorExe() + L"\" \"" + OverlayExe() + L"\"";
    STARTUPINFOW si = {};
    si.cb = sizeof(si);
    PROCESS_INFORMATION pi = {};
    if (CreateProcessW(nullptr, &cmd[0], nullptr, nullptr, FALSE, 0, nullptr, nullptr, &si, &pi))
    {
        g_overlayPid = pi.dwProcessId;
        InterlockedExchange(&g_overlayPidHint, (LONG)g_overlayPid);
        Log("overlay launcher started pid=%lu", pi.dwProcessId);
        EnterCriticalSection(&g.cs);
        GateEnsureOpenLocked(absentia::gate::Phase::Armed, absentia::gate::Reason::OverlayStart);
        LeaveCriticalSection(&g.cs);
        // 新拉起的 overlay 还一帧都没画过：锁屏这一轮的渲染确认从零开始
        ResetOverlayShown("新锁屏，overlay 刚拉起");
        CloseHandle(pi.hProcess);
        CloseHandle(pi.hThread);
    }
    else
    {
        Log("StartOverlay failed %lu", GetLastError());
    }
}

// 调用方必须已持有 g_overlayCs。只收本目录的 Overlay.exe（image path 校验），
// 不误杀开发机上从别的目录跑起来的同名探针。
static void TerminateOverlaysLocked()
{
    const std::wstring self = OverlayExe();

    HANDLE snap = CreateToolhelp32Snapshot(TH32CS_SNAPPROCESS, 0);
    if (snap == INVALID_HANDLE_VALUE)
        return;

    PROCESSENTRY32W pe = {};
    pe.dwSize = sizeof(pe);
    if (Process32FirstW(snap, &pe))
    {
        do
        {
            if (_wcsicmp(pe.szExeFile, L"Overlay.exe") != 0)
                continue;

            std::wstring path;
            const bool havePath = ImagePathOf(pe.th32ProcessID, path);
            if (havePath && _wcsicmp(path.c_str(), self.c_str()) != 0)
            {
                Log("stop overlay: 跳过非本目录的 Overlay.exe pid=%lu image=%ls",
                    (unsigned long)pe.th32ProcessID, path.c_str());
                continue;
            }

            HANDLE h = OpenProcess(PROCESS_TERMINATE, FALSE, pe.th32ProcessID);
            if (h)
            {
                TerminateProcess(h, 0);
                CloseHandle(h);
                Log("terminated overlay pid=%lu", (unsigned long)pe.th32ProcessID);
            }
        } while (Process32NextW(snap, &pe));
    }
    CloseHandle(snap);
}

static void StopOverlayLocked()
{
    // 锁屏这一轮结束：上一轮的渲染确认作废，下次锁屏必须重新等 overlay 画出来
    ResetOverlayShown("解锁，锁屏会话结束");

    // 先收 g_overlayPid 记着的那个进程：正常是 launcher（Supervisor.exe，可能还卡在
    // CreateProcessAsUser 里），也可能是"启动时发现已经在跑"的那个 overlay
    if (g_overlayPid != 0)
    {
        HANDLE h = OpenProcess(PROCESS_TERMINATE, FALSE, g_overlayPid);
        if (h) { TerminateProcess(h, 0); CloseHandle(h); Log("terminated tracked pid=%lu", g_overlayPid); }
        g_overlayPid = 0;
    }
    InterlockedExchange(&g_overlayPidHint, 0);

    TerminateOverlaysLocked();

    // Overlay 已经不在：先关闸门，再把遥测清零（防止上一轮 inFlight 卡住 barrier）。
    // 注意 TerminateProcess 会连带关闭 Overlay 里每个 HidPoke 的 KILL_ON_JOB_CLOSE 作业句柄，
    // 子进程随之被杀；这里不需要也不应该去逐个子进程找。
    EnterCriticalSection(&g.cs);
    GateCloseLocked(absentia::gate::Phase::Securing, absentia::gate::Reason::OverlayStop);
    GateResetPokeTelemetryLocked();
    LeaveCriticalSection(&g.cs);
}

// 两个拉起入口（WatchThread / WTS_SESSION_LOCK）都只走这里，临界区保证不会并发进 StartOverlay
static void StartOverlay()
{
    if (!g_overlayCsReady) { StartOverlayLocked(); return; }
    EnterCriticalSection(&g_overlayCs);
    StartOverlayLocked();
    LeaveCriticalSection(&g_overlayCs);
}

static void StopOverlay()
{
    if (!g_overlayCsReady) { StopOverlayLocked(); return; }
    EnterCriticalSection(&g_overlayCs);
    StopOverlayLocked();
    LeaveCriticalSection(&g_overlayCs);
}

// CP 在提交凭据之前调用：关闭闸门，等 Overlay 的点击静默。
// 返回 "READY|..." 才允许提交；"DENY|..." 表示人已经离开，不能凭旧 present 解锁。
static std::string PrepareInputQuiescence()
{
    const ULONGLONG start = GetTickCount64();
    ULONGLONG quietMs = 0;

    EnterCriticalSection(&g.cs);
    const bool episode = g_gateAllowedByEpisode;
    const bool before = AppAliveLocked(start) && strcmp(g.state.c_str(), "present") == 0;
    if (episode)
    {
        g_gateBlockedByUnlock = true;
        GateCloseLocked(absentia::gate::Phase::UnlockBarrier, absentia::gate::Reason::UnlockPrepare);
    }
    LeaveCriticalSection(&g.cs);

    if (!before)
        return "DENY|not-present";
    if (!episode)
        return "READY|no-episode|0|0";   // 没有 overlay，也就没有可点的东西

    const ULONGLONG deadline = start + absentia::gate::kBarrierWaitMs;
    for (;;)
    {
        const ULONGLONG now = GetTickCount64();
        EnterCriticalSection(&g.cs);
        const bool present = AppAliveLocked(now) &&
            strcmp(g.state.c_str(), "present") == 0;
        const bool quiet = GatePokeQuietLocked(now, quietMs);
        LeaveCriticalSection(&g.cs);

        if (!present)
            return "DENY|left-present";
        if (quiet)
            return "READY|quiet|" + std::to_string((unsigned long long)quietMs) + "|0";
        if (now >= deadline)
            break;
        Sleep(10);
    }

    // 兜底：点击在途太久（HidPoke 卡住 / Overlay 被杀但作业还没收干净）。
    // 这里硬停 Overlay，job 的 KILL_ON_JOB_CLOSE 会一起带走 HidPoke；
    // 先关闸再停，停完再清遥测，绝不把「可能还有一击」留给解锁后的桌面。
    Log("unlock-barrier: 等待 %ums 仍有在途点击，硬停 Overlay 后放行",
        (unsigned)absentia::gate::kBarrierWaitMs);
    StopOverlay();
    Sleep(50);

    EnterCriticalSection(&g.cs);
    GateResetPokeTelemetryLocked();
    const ULONGLONG now = GetTickCount64();
    const bool present = AppAliveLocked(now) &&
        strcmp(g.state.c_str(), "present") == 0;
    LeaveCriticalSection(&g.cs);

    if (!present)
        return "DENY|left-present";
    return "READY|forced|" + std::to_string((unsigned long long)(GetTickCount64() - start)) + "|1";
}

static void AbortInputQuiescence()
{
    EnterCriticalSection(&g.cs);
    g_gateBlockedByUnlock = false;
    if (AppAliveLocked(GetTickCount64()) && g_gateAllowedByEpisode &&
        strcmp(g.state.c_str(), "present") != 0)
        GateEnsureOpenLocked(absentia::gate::Phase::Armed, absentia::gate::Reason::UnlockAbort);
    else
        GateCloseLocked(absentia::gate::Phase::Present, absentia::gate::Reason::UnlockAbort);
    LeaveCriticalSection(&g.cs);
}

// ============================================================================
//  锁屏 episode / overlay 存活看门狗（心跳 = Overlay 主循环每 200ms 的一次 QUERY）
//
//  旧逻辑只在 locked 的边沿 StartOverlay 一次：锁屏期间 overlay 崩溃/卡死不会重启
//  （它还把单实例互斥量占着）。现在 WatchThread 在锁屏期间持续体检：
//    * 进程不存在，或还活着但 QUERY 心跳 >5s 没更新（起播宽限 9s）→ 认为不健康；
//    * 每次锁屏 episode 最多重启 3 次，退避 1s / 3s / 10s；
//    * 预算用尽 → 放弃重启并收起残留 overlay，保持系统原生登录界面；下次锁屏清零。
//  心跳时间戳由 ClientThread 的 QUERY 分支更新；只认 Overlay 进程（pid 提示或镜像路径）。
// ============================================================================
static constexpr ULONGLONG kOverlayHeartbeatStaleMs = 8000;
static constexpr ULONGLONG kOverlayStartGraceMs = 15000;
static constexpr int kOverlayMaxRestarts = 3;
static const ULONGLONG kOverlayRestartBackoffMs[kOverlayMaxRestarts] = { 1000, 3000, 10000 };
// 防闪烁：心跳短暂缺失可能只是系统忙 / 首次起播视频解码慢 / QUERY 线程没抢到 CPU。
// 单次采样就杀 overlay 重启会看到「overlay 消失→再出现」的闪；必须连续两次采样都缺才排队重启。
static constexpr int kOverlayStaleSamplesToRestart = 2;

// 以下 episode 状态都只在 g_overlayCs 临界区内读写（g_lastOverlayQueryTick 除外）
static bool g_lockEpisodeActive = false;
static int g_overlayRestartCount = 0;
static ULONGLONG g_overlayRestartDue = 0;
static ULONGLONG g_overlayGraceUntil = 0;
static int g_overlayStaleSamples = 0;
static bool g_overlayGaveUp = false;
static HANDLE g_watchWakeEvent = nullptr;   // WTS_CONSOLE_CONNECT 后叫醒 WatchThread 立即重判
static bool g_awaitConsoleUnlock = false;   // LOGOFF/TERMINATE/DISCONNECT 后的判锁抑制：先等观察到 unlocked
                                            // （或显式 WTS_SESSION_LOCK / CONSOLE_CONNECT）再重新开始

static void WakeWatchThread()
{
    if (g_watchWakeEvent)
        SetEvent(g_watchWakeEvent);
}

// 调用方必须已持有 g_overlayCs
static void BeginOverlayLockEpisodeLocked(const char* why)
{
    if (g_lockEpisodeActive)
        return;
    g_lockEpisodeActive = true;
    g_overlayRestartCount = 0;
    g_overlayRestartDue = 0;
    g_overlayGaveUp = false;
    g_overlayStaleSamples = 0;
    g_overlayGraceUntil = GetTickCount64() + kOverlayStartGraceMs;
    InterlockedExchange64(&g_lastOverlayQueryTick, 0);
    Log("lock state changed -> locked (%s)", why);
    EnterCriticalSection(&g.cs);
    GateBeginEpisodeLocked();
    LeaveCriticalSection(&g.cs);
    StartOverlayLocked();
}

// 调用方必须已持有 g_overlayCs。无论之前有没有 episode 都收一遍（清理散落的 overlay）。
static void EndOverlayLockEpisodeLocked(const char* why)
{
    if (g_lockEpisodeActive)
        Log("lock state changed -> unlocked (%s)", why);
    g_lockEpisodeActive = false;
    g_overlayRestartCount = 0;
    g_overlayRestartDue = 0;
    g_overlayGaveUp = false;
    g_overlayStaleSamples = 0;
    g_overlayGraceUntil = 0;
    StopOverlayLocked();
    EnterCriticalSection(&g.cs);
    GateEndEpisodeLocked(why);
    LeaveCriticalSection(&g.cs);
}

// 调用方必须已持有 g_overlayCs。每次 WatchThread tick（以及 WTS_SESSION_LOCK）调用。
static void OverlayWatchdogTickLocked(ULONGLONG now)
{
    if (g_overlayGaveUp || !g_lockEpisodeActive)
        return;

    DWORD pid = 0;
    DWORD sid = 0;
    const bool running = OverlayAlreadyRunning(&pid, &sid);
    const ULONGLONG last = (ULONGLONG)InterlockedCompareExchange64((volatile LONG64*)&g_lastOverlayQueryTick, 0, 0);
    const ULONGLONG age = (last != 0 && now >= last) ? now - last : 0;
    const bool heartbeatFresh = last != 0 && now >= last && now - last <= kOverlayHeartbeatStaleMs;

    if (now < g_overlayGraceUntil)
        return;   // 起播/重启宽限：等新 Overlay 把 QUERY 心跳打起来

    if (running && heartbeatFresh)
    {
        g_overlayStaleSamples = 0;
        if (g_overlayRestartDue != 0)
        {
            g_overlayRestartDue = 0;
            Log("watchdog: overlay 心跳恢复 pid=%lu age=%llums，取消排队中的重启",
                (unsigned long)pid, (unsigned long long)age);
        }
        return;
    }

    // 防误杀 / 防闪烁：单次 stale 只累计观察，连续 kOverlayStaleSamplesToRestart 次才进入退避重启。
    // （已经在退避倒计时中的那一次不受影响，到点照常执行上一轮已经决定的重启。）
    if (g_overlayRestartDue == 0 && ++g_overlayStaleSamples < kOverlayStaleSamplesToRestart)
    {
        Log("watchdog: overlay 心跳暂缺 pid=%lu heartbeatAge=%llums（采样 %d/%d）→ 先观察，不重启",
            (unsigned long)pid, (unsigned long long)age,
            g_overlayStaleSamples, kOverlayStaleSamplesToRestart);
        return;
    }

    if (g_overlayRestartDue != 0)
    {
        if (now < g_overlayRestartDue)
            return;   // 退避中
        g_overlayRestartDue = 0;
    }
    else
    {
        if (g_overlayRestartCount >= kOverlayMaxRestarts)
        {
            g_overlayGaveUp = true;
            Log("watchdog: 本轮锁屏已重启 %d 次 overlay 仍不健康（running=%d heartbeatAge=%llums）→ 放弃重启并收起残留 overlay，保持系统原生登录界面",
                kOverlayMaxRestarts, running ? 1 : 0, (unsigned long long)age);
            StopOverlayLocked();
            InterlockedExchange64(&g_lastOverlayQueryTick, 0);
            g_overlayStaleSamples = 0;
            return;
        }
        const ULONGLONG backoff = kOverlayRestartBackoffMs[g_overlayRestartCount];
        g_overlayRestartDue = now + backoff;
        Log("watchdog: overlay %s（pid=%lu heartbeatAge=%llums）→ 退避 %llums 后第 %d/%d 次重启",
            running ? "心跳超时" : "进程不存在", (unsigned long)pid, (unsigned long long)age,
            (unsigned long long)backoff, g_overlayRestartCount + 1, kOverlayMaxRestarts);
        return;
    }

    // 退避到点：终止旧 overlay（清 rendered 确认）→ 等它真退出 → 重新拉起
    const int attempt = ++g_overlayRestartCount;
    Log("watchdog: overlay 无响应，执行第 %d/%d 次重启（running=%d heartbeatAge=%llums）",
        attempt, kOverlayMaxRestarts, running ? 1 : 0, (unsigned long long)age);
    StopOverlayLocked();
    for (int i = 0; i < 10; ++i)
    {
        if (!OverlayAlreadyRunning(nullptr, nullptr))
            break;
        Sleep(50);   // TerminateProcess 异步；不等旧进程退出会被 image path 去重 / 单实例互斥量挡住
    }
    g_overlayGraceUntil = GetTickCount64() + kOverlayStartGraceMs;
    g_overlayStaleSamples = 0;
    InterlockedExchange64(&g_lastOverlayQueryTick, 0);
    StartOverlayLocked();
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
static bool g_weFirstFrameLogged = false;   // 首帧只记一条（这是"链路真的通了"的唯一硬证据）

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

    // ---- 安全描述符 ----
    // DACL 与 SACL 两段都要：
    //
    // ① DACL：SYSTEM（Overlay 是 SYSTEM）、管理员、交互用户都拿 GRGW —— 交互用户必须能写，
    //    否则 Absentia（session 1，普通用户）连不上「直写共享内存」这条路。写权限的唯一后果是
    //    「本机已登录的用户可以决定锁屏壁纸画什么」，画面内容本身不是安全边界（凭据输入在
    //    CP / LogonUI 那一侧，不读这块内存），所以这个授权是可接受的，但它必须有 SACL 配合。
    //
    // ② SACL 里的完整性标签：本进程是 SYSTEM（System 完整性），Windows 的强制完整性控制
    //    默认让子对象继承创建者的标签 —— 那样 Medium 完整性的 Absentia 对这块内存就是
    //    "write up"，即使 DACL 给了 GW 也会被拒（OpenFileMapping 返回 ERROR_ACCESS_DENIED）。
    //    所以显式把对象的标签降到 Medium 并只设 NW（禁止低完整性写）：
    //      中等完整性（Absentia）→ 可写；低完整性 → 拒写；SYSTEM（Overlay）→ 可读。
    //
    // ③ 设置 SACL 需要 SeSecurityPrivilege：SYSTEM 服务有，自检用的普通用户进程没有，
    //    所以准备了三档回退（完整 SD → 仅 DACL → 无 SD），逐档记日志，现场一眼能看出用的是哪档。
    static const wchar_t* kSddlFull = L"D:(A;;GRGW;;;SY)(A;;GRGW;;;BA)(A;;GRGW;;;IU)S:(ML;;NW;;;ME)";
    static const wchar_t* kSddlDaclOnly = L"D:(A;;GRGW;;;SY)(A;;GRGW;;;BA)(A;;GRGW;;;IU)";

    const wchar_t* sddlTiers[] = { kSddlFull, kSddlDaclOnly, nullptr };
    const char* sddlNames[] = { "DACL+SACL(Medium 完整性)", "仅 DACL（无完整性标签，自检用）", "默认 SD" };

    PSECURITY_DESCRIPTOR sd = nullptr;
    SECURITY_ATTRIBUTES sa = { sizeof(sa), nullptr, FALSE };

    for (int tier = 0; tier < 3; ++tier)
    {
        sd = nullptr;
        if (sddlTiers[tier])
        {
            if (!ConvertStringSecurityDescriptorToSecurityDescriptorW(
                    sddlTiers[tier], SDDL_REVISION_1, &sd, nullptr))
            {
                Log("weframe: SDDL 解析失败 tier=%d err=%lu", tier, (unsigned long)GetLastError());
                continue;
            }
            sa.lpSecurityDescriptor = sd;
        }
        else
        {
            sa.lpSecurityDescriptor = nullptr;
        }

        g_weMapping = CreateFileMappingW(INVALID_HANDLE_VALUE, &sa, PAGE_READWRITE,
            (DWORD)((unsigned long long)size >> 32), (DWORD)((unsigned long long)size & 0xFFFFFFFFull),
            name.c_str());
        const DWORD createErr = GetLastError();
        if (sd) { LocalFree(sd); sd = nullptr; }

        if (g_weMapping)
        {
            SetLastError(createErr);
            Log("weframe: 共享内存安全描述符 = %s（tier=%d，sddl=%ls）",
                sddlNames[tier], tier, sddlTiers[tier] ? sddlTiers[tier] : L"<default>");
            break;
        }

        Log("weframe: 建共享内存失败 tier=%d err=%lu，降一档重试", tier, (unsigned long)createErr);
        SetLastError(createErr);
    }

    const DWORD err = GetLastError();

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

// ---- 直写（Absentia 自己写像素区）与管道控制信号 ----
//
// 2026-12-13 的改造：Absentia（用户会话）拿到共享内存的**写**权限后直接 memcpy 像素，
// 服务不再从管道搬 11MB。管道只承担三件事：
//   CTL START <w>x<h>   —— "我接管直写了"（服务置 kFlagDirectWriter，暂停管道像素路径）
//   CTL STOP            —— "我不写了"（清标记，Overlay 3 秒后自然退回纯色）
//   CTL STATUS          —— 状态查询（与状态管道里的 WEFRAME 同一份输出）
// 旧的「48 字节包头 + 像素」二进制包仍然接受（兜底），但直写标记置位期间会被拒收。
//
// 直写者的存活判断：它每 ≤1 秒 WriterTouch/WriterCommit 一次，把 writtenTickMs 往前推。
// 超过 10 秒没动静就认为它死了（进程崩了 / 解锁了但没发 STOP），自动清标记让管道兜底能接手。

static void WeLogDirectState(const char* why)
{
    if (!g_weHeader)
        return;

    const ULONGLONG written = g_weHeader->writtenTickMs;
    const ULONGLONG now = GetTickCount64();
    const ULONGLONG age = (written == 0 || now < written) ? 0 : now - written;

    Log("weframe: 直写标记%s（flags=0x%08X writer=pid%lu/session%lu lastFrameAge=%llums）",
        why, (unsigned)g_weHeader->flags,
        (unsigned long)g_weHeader->writerPid, (unsigned long)g_weHeader->writerSession,
        (unsigned long long)age);
}

/// 直写者还活着吗（标记置位 + 10 秒内写过帧）。
static bool WeDirectActive()
{
    if (!g_weHeader || (g_weHeader->flags & weframe::kFlagDirectWriter) == 0)
        return false;

    const ULONGLONG written = g_weHeader->writtenTickMs;
    const ULONGLONG now = GetTickCount64();
    if (written == 0)
        return false;
    if (now < written)
        return true;
    return now - written <= 10000;
}

/// 直写者超时没动静就清标记（管道兜底重新可用）。只在帧管道 / 状态查询里顺手调。
static void WeExpireDirectFlagIfStale()
{
    if (!g_weHeader || (g_weHeader->flags & weframe::kFlagDirectWriter) == 0)
        return;
    if (WeDirectActive())
        return;

    InterlockedAnd((volatile LONG*)&g_weHeader->flags, (LONG)~weframe::kFlagDirectWriter);
    WeLogDirectState("已过期清除（写者 10s 没动静）");
}

static void WeSetDirectActive(bool active, uint32_t width, uint32_t height,
    uint32_t clientPid, uint32_t clientSession)
{
    if (!g_weHeader)
        return;

    if (active)
    {
        InterlockedOr((volatile LONG*)&g_weHeader->flags, (LONG)weframe::kFlagDirectWriter);
        Log("weframe: 直写接管 client=pid%lu/session%lu 声明尺寸=%ux%u（管道不再搬像素）",
            (unsigned long)clientPid, (unsigned long)clientSession,
            (unsigned)width, (unsigned)height);
        WeLogDirectState("已置位");
    }
    else
    {
        InterlockedAnd((volatile LONG*)&g_weHeader->flags, (LONG)~weframe::kFlagDirectWriter);
        WeLogDirectState("已清除");
    }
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

    WeExpireDirectFlagIfStale();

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

    sprintf_s(buf, "ok|%ux%u|frames=%llu|content=%llu|age=%llu|sentFrames=%lu|"
        "writer=%lu/%lu|owner=%lu/%lu|cap=%llu|ready=%lu|err=%lu|direct=%d|flags=0x%08X",
        (unsigned)info.width, (unsigned)info.height,
        (unsigned long long)info.frameCounter, (unsigned long long)info.contentSeq, age,
        (unsigned long)g_weSentFrames,
        (unsigned long)info.writerPid, (unsigned long)info.writerSession,
        (unsigned long)info.ownerPid, (unsigned long)info.ownerSession,
        (unsigned long long)info.payloadCapacity,
        (unsigned long)info.frameReady, (unsigned long)info.lastErrorCode,
        WeDirectActive() ? 1 : 0, (unsigned)info.flags);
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
    // 直写者在写的时候，服务再往同一块像素区写就会打断 seqlock（两个写者 = 读者可能拿到
    // 半新半旧的帧）。这种情况只出现在"新旧客户端混装"，这里直接拒收，让旧客户端自己重连。
    if (WeDirectActive())
    {
        g_weLastError = ERROR_BUSY;
        Log("weframe: 直写者正在写，拒收管道像素帧 pid=%lu（升级期新旧客户端混装）",
            (unsigned long)clientPid);
        return false;
    }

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

    // 首帧一条：服务侧"收到了并发布进 Global 共享内存"的硬证据。
    // 之后只在断开时汇总，别把 supervisor.log 刷满。
    if (!g_weFirstFrameLogged)
    {
        g_weFirstFrameLogged = true;
        Log("weframe: 首帧已发布 %ux%u stride=%u bytes=%u writer=pid%lu/session%lu srcSeq=%llu",
            (unsigned)packet.width, (unsigned)packet.height, (unsigned)packet.stride,
            (unsigned)packet.payloadBytes, (unsigned long)clientPid, (unsigned long)clientSession,
            (unsigned long long)packet.frameSeq);
    }
    return true;
}

// 控制行：逐字节读到 '\n'（控制行只有几十字节，逐字节读的开销可以忽略）。
static bool WeReadControlLine(HANDLE pipe, HANDLE evt, char* buf, DWORD cap, DWORD timeoutMs)
{
    DWORD n = 0;
    buf[0] = '\0';
    while (n + 1 < cap)
    {
        char ch = 0;
        if (!WeReadExact(pipe, evt, &ch, 1, timeoutMs))
            return false;
        if (ch == '\n')
            break;
        if (ch == '\r')
            continue;
        buf[n++] = ch;
    }
    buf[n] = '\0';
    return true;
}

// 给控制连接回一行。帧管道是 DUPLEX（PIPE_ACCESS_DUPLEX），所以这里能写回去。
// 不调 FlushFileBuffers：对管道它要等客户端把缓冲读空，客户端不来读就会把服务端线程挂住。
static bool WeWriteControlReply(HANDLE pipe, HANDLE evt, const std::string& text)
{
    const std::string line = text + "\n";
    DWORD written = 0;
    OVERLAPPED ov = {};
    ov.hEvent = evt;
    ResetEvent(evt);

    if (!WriteFile(pipe, line.c_str(), (DWORD)line.size(), &written, &ov))
    {
        if (GetLastError() != ERROR_IO_PENDING)
            return false;
        if (WaitForSingleObject(evt, 2000) != WAIT_OBJECT_0)
        {
            CancelIoEx(pipe, &ov);
            return false;
        }
        if (!GetOverlappedResult(pipe, &ov, &written, FALSE))
            return false;
    }
    return true;
}

// 控制命令。返回 false 表示连接该结束了。
static bool WeHandleControlCommand(const char* line, uint32_t clientPid, uint32_t clientSession,
    std::string& reply)
{
    // 进来的是 "CTL " 之后剩下的部分：START <w>x<h> / STOP / STATUS
    // （"CTL " 三个字符已经在帧管道线程里当报文头读走了）
    const char* args = line;
    if (_strnicmp(args, "CTL", 3) == 0)
    {
        args += 3;
        while (*args == ' ')
            ++args;
    }

    char cmd[32] = {};
    unsigned width = 0;
    unsigned height = 0;
    const int matched = sscanf_s(args, "%31s %ux%u", cmd, (unsigned)sizeof(cmd), &width, &height);

    if (matched >= 1 && _stricmp(cmd, "START") == 0)
    {
        WeSetDirectActive(true, width, height, clientPid, clientSession);
        reply = "OK direct-active";
        return true;
    }

    if (matched >= 1 && _stricmp(cmd, "STOP") == 0)
    {
        WeSetDirectActive(false, 0, 0, clientPid, clientSession);
        reply = "OK direct-off";
        return true;
    }

    if (matched >= 1 && _stricmp(cmd, "STATUS") == 0)
    {
        reply = "OK " + WeFrameStatusLine();
        return true;
    }

    Log("weframe: 不认识的控制命令 %s", line);
    reply = "ERR bad-command";
    return true;
}

static DWORD WINAPI WeFramePipeClientThread(LPVOID param)
{
    HANDLE pipe = (HANDLE)param;
    ULONG clientPid = 0;
    ULONG clientSession = 0;
    GetNamedPipeClientProcessId(pipe, &clientPid);
    GetNamedPipeClientSessionId(pipe, &clientSession);

    HANDLE evt = CreateEventW(nullptr, TRUE, FALSE, nullptr);
    DWORD sentBefore = g_weSentFrames;
    bool rejectedLogged = false;
    bool pixelLogged = false;
    bool controlLogged = false;

    while (evt && g_weHeader)
    {
        // 前 4 字节判类型：二进制帧包（'AWF1'）还是控制行（'CTL '）。
        uint32_t lead = 0;
        // 包头 30 秒等不到就当客户端空闲/死了（旧客户端会因为"很久没帧"被这里踢掉，
        // 直写模式不再持有这条连接，所以这个超时只影响旧的管道兜底路径）
        if (!WeReadExact(pipe, evt, &lead, 4, 30000))
            break;

        if (lead == weframe::kPacketMagic)
        {
            weframe::PacketHeader packet = {};
            packet.magic = lead;
            if (!WeReadExact(pipe, evt, (BYTE*)&packet + 4, (DWORD)(sizeof(packet) - 4), 30000))
                break;

            if (!pixelLogged)
            {
                pixelLogged = true;
                Log("weframe: 帧客户端已连接 pid=%lu session=%lu（管道像素兜底路径）",
                    (unsigned long)clientPid, (unsigned long)clientSession);
            }

            const unsigned long long payload = (unsigned long long)packet.stride * packet.height;
            const bool bad =
                packet.version != weframe::kVersion ||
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
        else if (memcmp(&lead, weframe::kControlPrefix, 4) == 0)
        {
            char line[256] = {};
            if (!WeReadControlLine(pipe, evt, line, (DWORD)sizeof(line), 5000))
                break;

            if (!controlLogged)
            {
                controlLogged = true;
                Log("weframe: 控制连接 pid=%lu session=%lu", (unsigned long)clientPid, (unsigned long)clientSession);
            }

            std::string reply;
            WeHandleControlCommand(line, (uint32_t)clientPid, (uint32_t)clientSession, reply);
            if (!WeWriteControlReply(pipe, evt, reply))
                break;
        }
        else
        {
            Log("weframe: 管道收到不认识的报文头 0x%08X（pid=%lu），断开",
                (unsigned)lead, (unsigned long)clientPid);
            break;
        }
    }

    if (evt) CloseHandle(evt);

    // 控制连接很正常地开了又关（START/STOP/STATUS 各一条），不要用"帧客户端断开"去刷日志
    if (pixelLogged)
    {
        if (g_weHeader && g_weSentFrames == sentBefore)
            Log("weframe: 帧客户端断开，未发布任何帧 pid=%lu", (unsigned long)clientPid);
        else
            Log("weframe: 帧客户端断开 pid=%lu，本次连接发布 %lu 帧，累计 %lu 帧",
                (unsigned long)clientPid, (unsigned long)(g_weSentFrames - sentBefore),
                (unsigned long)g_weSentFrames);
    }
    else if (controlLogged)
    {
        Log("weframe: 控制连接断开 pid=%lu（直写标记不变，由 START/STOP 管）",
            (unsigned long)clientPid);
    }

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
        // DUPLEX：客户端还要读回一行控制应答（CTL START/STOP/STATUS 的 OK/ERR）。
        // 旧的像素兜底客户端用 PipeDirection.Out 连 DUPLEX 服务端同样可以，互不影响。
        HANDLE pipe = CreateNamedPipeW(pipeName.c_str(),
            PIPE_ACCESS_DUPLEX | FILE_FLAG_OVERLAPPED,
            PIPE_TYPE_BYTE | PIPE_READMODE_BYTE | PIPE_WAIT,
            PIPE_UNLIMITED_INSTANCES,
            4u << 10,   // 出缓冲：控制应答只有一两百字节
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

// QUERY 的发送方是不是本目录的 Overlay.exe？管道线程不能拿 g_overlayCs（WatchThread 可能在
// 里面等旧进程退出，拿了会把 CP 的 120ms QUERY 预算堵死），所以用原子镜像的 pid 提示
// + 镜像路径两个独立判据。镜像路径判据也覆盖了 g_overlayPid 仍是 launcher pid 的情况。
static bool IsOverlayQueryClient(DWORD clientPid)
{
    if (clientPid == 0)
        return false;
    // 只认控制台会话里的 overlay（RDP / 切换用户会话的 Overlay 即使同名同路径也不能替它续心跳）
    DWORD clientSession = 0;
    if (!ProcessIdToSessionId(clientPid, &clientSession) || clientSession != WTSGetActiveConsoleSessionId())
        return false;
    if ((DWORD)InterlockedCompareExchange(&g_overlayPidHint, 0, 0) == clientPid)
        return true;
    std::wstring path;
    if (!ImagePathOf(clientPid, path))
        return false;
    return _wcsicmp(path.c_str(), OverlayExe().c_str()) == 0;
}

static DWORD WINAPI ClientThread(LPVOID param)
{
    HANDLE h = (HANDLE)param;
    ULONG clientPid = 0;
    GetNamedPipeClientProcessId(h, &clientPid);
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
            const std::string prev = g.state;
            const ULONGLONG now = GetTickCount64();
            const bool wasAlive = AppAliveLocked(now);
            g.state = parts[1];
            g.sim = parts.size() >= 3 ? atof(parts[2].c_str()) : 0.0;
            g.updated = now;
            // 「已渲染」的确认只在 present 期间有意义：
            //   * 从别的状态进入 present：上一轮的确认作废，必须等 overlay 重新画出来；
            //   * 离开 present：确认直接失效（别让晚到的读取方把它当成新一轮的证据）。
            if (g.state != "present" || prev != "present")
                g.overlayShown = 0;
            const std::string cur = g.state;
            const double sim = g.sim;
            // 在场状态一变，输入闸门跟着变：present 立即关闸；离开 present（且不在
            // CP barrier 内）才重新签发 lease。心跳式的重复 absent 不会换 token。
            GateApplyStateLocked(cur.c_str(), prev.c_str());
            LeaveCriticalSection(&g.cs);
            reply = "OK";
            Log("state=%s sim=%.3f", cur.c_str(), sim);
            // App 从离线恢复：把 WatchThread 叫醒，锁着的话下一轮就重新拉 Overlay。
            if (!wasAlive)
                WakeWatchThread();
        }
        else if (parts[0] == "BYE")
        {
            // 主程序正常退出前主动上报：不等 5s 心跳过期，立即让 overlay / CP 退出。
            EnterCriticalSection(&g.cs);
            g.updated = 0;
            g.state = "offline";
            g.sim = 0.0;
            g.overlayShown = 0;
            GateCloseLocked(absentia::gate::Phase::Unlocked, absentia::gate::Reason::AppExit);
            LeaveCriticalSection(&g.cs);
            reply = "OK";
            Log("BYE: app 主动退出，状态置 offline，立即结束锁屏 episode");
            WakeWatchThread();
        }
        else if (parts[0] == "SHOWN" && parts.size() >= 2)
        {
            // Overlay 在 present 那一帧真的画到屏幕之后发来的确认（cp-test/Overlay.cpp
            // 的 ReportPresentShown）。只在「当前状态就是 present」时接受：晚到的确认
            // 不能替新一轮 present 背书。
            // 点击在途时绝不能确认「present 已经画完」：这等于告诉 CP 可以解锁了。
            // 正常 Overlay 是同步点击，SHOWN 时 inFlight 已经是 0；这一层是跨进程兜底。
            bool idle = false;
            for (int i = 0; i < 50; ++i)
            {
                EnterCriticalSection(&g.cs);
                idle = GatePokeIdleLocked();
                LeaveCriticalSection(&g.cs);
                if (idle)
                    break;
                Sleep(10);
            }

            EnterCriticalSection(&g.cs);
            const ULONGLONG now = GetTickCount64();
            const bool accepted = parts[1] == "present" && g.state == "present" &&
                AppAliveLocked(now) && idle;
            if (accepted)
                g.overlayShown = now;
            const std::string cur = g.state;
            LeaveCriticalSection(&g.cs);

            if (accepted)
            {
                reply = "OK";
                Log("overlay SHOWN|%s：已记下渲染时刻（state=%s，CP 解锁前置条件满足）",
                    parts[1].c_str(), cur.c_str());
            }
            else
            {
                reply = "OK|ignored";
                Log("overlay SHOWN|%s 被忽略（state=%s，不是 present）", parts[1].c_str(), cur.c_str());
            }
        }
        else if (parts[0] == "UNLOCK_PREPARE")
        {
            // CP 在真正构造 KERB_INTERNAL_LOGON 之前调用。服务先关闸，再等
            // 在途点击结束 + quiet window；只有 READY 才允许提交凭据。
            const ULONGLONG t0 = GetTickCount64();
            reply = PrepareInputQuiescence();
            Log("unlock-barrier: reply=%s elapsed=%llums",
                reply.c_str(), (unsigned long long)(GetTickCount64() - t0));
        }
        else if (parts[0] == "UNLOCK_ABORT")
        {
            // CP 构造凭据失败 / 登录失败：撤销 barrier，让锁屏继续可点击
            // （present 仍在场时仍保持关闸，由 GateApplyStateLocked 决定）。
            AbortInputQuiescence();
            reply = "OK";
            Log("unlock-barrier: aborted by CP");
        }
        else if (parts[0] == "QUERY")
        {
            // Overlay 主循环每 200ms 的 QUERY 就是它的存活心跳。必须放在后面的临界区之前，
            // 否则看门狗扫描/重启期间（可能 Sleep 几百 ms）会把心跳更新拖住。
            if (IsOverlayQueryClient((DWORD)clientPid))
                InterlockedExchange64(&g_lastOverlayQueryTick, (LONG64)GetTickCount64());

            EnterCriticalSection(&g.cs);
            const ULONGLONG now = GetTickCount64();
            const ULONGLONG age = g.updated == 0 ? 99999 : (now - g.updated);
            const bool appAlive = AppAliveLocked(now);
            // App 心跳过期后，即使 g.state 还停在旧 present，也必须对外报 offline；
            // CP 的 90s present 新鲜期不能在这个窗口里把旧状态当成解锁依据。
            const char* reportedState = appAlive ? g.state.c_str() : "offline";
            // 第 4 段：本轮 present 里 overlay 确认渲染距今多少毫秒；-1 = 还没有确认。
            // 老版 CP 只读第 1 段，多出来的字段对它们没有任何影响。
            long long shownAge = -1;
            if (appAlive && g.overlayShown != 0)
                shownAge = now >= g.overlayShown ? (long long)(now - g.overlayShown) : 0;
            char tmp[320];
            // 第 5 段：appAlive（1/0）。用于 CP 区分「人不在」与「主程序没跑」：
            // 后者甚至不应再把 Absentia 凭据磁贴显示出来。
            sprintf_s(tmp, "%s|%.3f|%llu|%lld|%d", reportedState, appAlive ? g.sim : 0.0,
                (unsigned long long)age, shownAge, appAlive ? 1 : 0);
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

// ============================================================================
//  会话锁屏判定：WTSINFOEXW（WTSSessionInfoEx = 25）的 SessionFlags
//
//  WTSINFOEXW 里的 union 含 LARGE_INTEGER → 8 字节对齐，字段并不紧密排列：
//    Level@0, SessionId@8, SessionState@12, SessionFlags@16, WinStationName@20
//  （C# 侧 cs-compat 实测同样偏移），所以不照抄头文件的字段顺序，按偏移 memcpy 读 DWORD。
//  Win8+ 语义：WTS_SESSIONSTATE_LOCK = 0，WTS_SESSIONSTATE_UNLOCK = 1（Win7 反过来）。
//  只有 WTSActive 且 flags==0 才是「已登录用户的锁屏」：注销后的登录界面是 WTSConnected 等状态，
//  不能因为 LogonUI.exe 还在（或者 flags==0）就当成 locked，否则 overlay 又留在登录界面。
//  查询失败返回 false，调用方回退到旧的 IsLogonUiRunning()（容错）。
// ============================================================================
static bool QueryConsoleSessionLockedWts(bool& locked, LONG* outState = nullptr, LONG* outFlags = nullptr)
{
    locked = false;
    const DWORD sessionId = WTSGetActiveConsoleSessionId();
    if (sessionId == 0xFFFFFFFFu)
        return false;

    LPWSTR buffer = nullptr;
    DWORD bytes = 0;
    if (!WTSQuerySessionInformationW(WTS_CURRENT_SERVER_HANDLE, sessionId, WTSSessionInfoEx, &buffer, &bytes) || !buffer)
        return false;

    bool ok = false;
    if (bytes >= 20)
    {
        DWORD level = 0;
        LONG sessionState = 0;
        LONG flags = 0;
        memcpy(&level, (const BYTE*)buffer + 0, sizeof(level));
        memcpy(&sessionState, (const BYTE*)buffer + 12, sizeof(sessionState));
        memcpy(&flags, (const BYTE*)buffer + 16, sizeof(flags));
        if (level == 1 && outState) *outState = sessionState;
        if (level == 1 && outFlags) *outFlags = flags;
        if (level == 1)
        {
            locked = (sessionState == WTSActive && flags == 0);
            ok = true;
        }
    }
    WTSFreeMemory(buffer);
    return ok;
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

static void LogIgnoredWtsSession(UINT event, DWORD session, DWORD consoleSession)
{
    static ULONGLONG lastLogTick = 0;
    const ULONGLONG now = GetTickCount64();
    if (lastLogTick != 0 && now - lastLogTick < 60000)
        return;
    lastLogTick = now;
    Log("忽略非控制台会话的 WTS 事件 event=%u session=%lu console=%lu",
        event, (unsigned long)session, (unsigned long)consoleSession);
}

// WTS 的 console 会话锁定事件：开始/继续本轮 episode。调用方不得持有 g_overlayCs。
static void LockEpisodeFromWts(const char* why)
{
    if (!g_overlayCsReady) { g_awaitConsoleUnlock = false; BeginOverlayLockEpisodeLocked(why); return; }
    EnterCriticalSection(&g_overlayCs);
    g_awaitConsoleUnlock = false;   // 显式的锁屏事件优先于注销后的抑制
    if (!g_lockEpisodeActive)
    {
        if (AppAliveNow())
            BeginOverlayLockEpisodeLocked(why);
        else
            Log("WTS lock: app heartbeat 不新鲜，跳过拉起 overlay（等 App 上线后 WatchThread 再拉）");
    }
    else
        OverlayWatchdogTickLocked(GetTickCount64());
    LeaveCriticalSection(&g_overlayCs);
}

// WTS 的 console 解锁 / 注销 / 终止 / 断开：结束 episode、收 overlay、清重启预算。
static void EndEpisodeFromWts(const char* why)
{
    if (!g_overlayCsReady) { EndOverlayLockEpisodeLocked(why); return; }
    EnterCriticalSection(&g_overlayCs);
    EndOverlayLockEpisodeLocked(why);
    LeaveCriticalSection(&g_overlayCs);
}

static void SetAwaitConsoleUnlockFromWts(bool await)
{
    if (!g_overlayCsReady) { g_awaitConsoleUnlock = await; return; }
    EnterCriticalSection(&g_overlayCs);
    g_awaitConsoleUnlock = await;
    LeaveCriticalSection(&g_overlayCs);
}

static DWORD WINAPI WatchThread(LPVOID)
{
    while (true)
    {
        const DWORD sid = WTSGetActiveConsoleSessionId();
        LONG sessionState = -1;
        LONG sessionFlags = -1;
        bool locked = false;
        const bool haveWts = QueryConsoleSessionLockedWts(locked, &sessionState, &sessionFlags);
        if (!haveWts)
            locked = IsLogonUiRunning();   // WTS 查询失败才回退到旧的进程名判定（容错）

        EnterCriticalSection(&g_overlayCs);
        if (!locked)
            g_awaitConsoleUnlock = false;   // 看到一次真正的 unlocked，解除注销后的抑制
        if (!AppAliveNow())
        {
            // 主程序退出 / 被终止：不再保留锁屏 overlay 和 InputGate。
            // 第一次发现时把粘着的旧状态钉成 offline；随后结束 episode（会 StopOverlay）。
            bool hadState = false;
            ULONGLONG lastAge = 0;
            EnterCriticalSection(&g.cs);
            if (g.updated != 0 || (g.state != "offline" && g.state != "unknown"))
            {
                hadState = true;
                const ULONGLONG now = GetTickCount64();
                lastAge = g.updated == 0 ? 0 : (now >= g.updated ? now - g.updated : 0);
                g.updated = 0;
                g.state = "offline";
                g.sim = 0.0;
                g.overlayShown = 0;
                GateCloseLocked(absentia::gate::Phase::Unlocked, absentia::gate::Reason::AppExit);
            }
            LeaveCriticalSection(&g.cs);
            if (hadState)
                Log("app heartbeat lost (last ABS %llums ago) -> offline", (unsigned long long)lastAge);
            if (g_lockEpisodeActive)
                EndOverlayLockEpisodeLocked("app heartbeat lost / offline");
        }
        else if (locked && g_awaitConsoleUnlock)
        {
            // LOGOFF/TERMINATE/DISCONNECT 刚发生：此时 WTS 查询若仍报 locked（登录界面也可能
            // SessionFlags=0），不能立刻把 overlay 又拉回登录界面。等 unlocked / 显式 LOCK /
            // CONSOLE_CONNECT 解除抑制后再开始。
        }
        else if (locked)
        {
            if (!g_lockEpisodeActive)
            {
                char why[160];
                sprintf_s(why, sizeof(why), "watch: console=%lu state=%ld flags=%ld%s",
                    (unsigned long)sid, (long)sessionState, (long)sessionFlags,
                    haveWts ? "" : " (LogonUI fallback)");
                BeginOverlayLockEpisodeLocked(why);
            }
            else
            {
                OverlayWatchdogTickLocked(GetTickCount64());
            }
        }
        else if (g_lockEpisodeActive)
        {
            char why[160];
            sprintf_s(why, sizeof(why), "watch: console=%lu state=%ld flags=%ld%s",
                (unsigned long)sid, (long)sessionState, (long)sessionFlags,
                haveWts ? "" : " (LogonUI fallback)");
            EndOverlayLockEpisodeLocked(why);
        }
        LeaveCriticalSection(&g_overlayCs);

        if (g_watchWakeEvent)
            WaitForSingleObject(g_watchWakeEvent, 1500);
        else
            Sleep(1500);
        if (g_watchWakeEvent)
            ResetEvent(g_watchWakeEvent);   // WTS_CONSOLE_CONNECT 会 SetEvent → 立即重判
    }
    return 0;
}

static LRESULT CALLBACK WndProc(HWND hwnd, UINT msg, WPARAM wParam, LPARAM lParam)
{
    if (msg == WM_WTSSESSION_CHANGE)
    {
        const DWORD session = (DWORD)lParam;
        const DWORD consoleSession = WTSGetActiveConsoleSessionId();

        // 只看控制台会话：RDP / 其它会话的 lock/unlock 绝不能去拉控制台会话的 overlay。
        if (session != consoleSession)
        {
            LogIgnoredWtsSession((UINT)wParam, session, consoleSession);
            return 0;
        }

        switch (wParam)
        {
        case WTS_SESSION_LOCK:
            Log("WTS_SESSION_LOCK session=%lu", (unsigned long)session);
            LockEpisodeFromWts("WTS_SESSION_LOCK");
            break;
        case WTS_SESSION_UNLOCK:
            Log("WTS_SESSION_UNLOCK session=%lu", (unsigned long)session);
            EndEpisodeFromWts("WTS_SESSION_UNLOCK");
            SetAwaitConsoleUnlockFromWts(false);
            break;
        case WTS_SESSION_LOGOFF:
            Log("WTS_SESSION_LOGOFF session=%lu", (unsigned long)session);
            EndEpisodeFromWts("WTS_SESSION_LOGOFF");
            SetAwaitConsoleUnlockFromWts(true);
            break;
        case WTS_SESSION_TERMINATE:
            Log("WTS_SESSION_TERMINATE session=%lu", (unsigned long)session);
            EndEpisodeFromWts("WTS_SESSION_TERMINATE");
            SetAwaitConsoleUnlockFromWts(true);
            break;
        case WTS_CONSOLE_DISCONNECT:
            Log("WTS_CONSOLE_DISCONNECT session=%lu", (unsigned long)session);
            EndEpisodeFromWts("WTS_CONSOLE_DISCONNECT");
            SetAwaitConsoleUnlockFromWts(true);
            break;
        case WTS_CONSOLE_CONNECT:
            Log("WTS_CONSOLE_CONNECT session=%lu → 立即重新判定锁屏状态", (unsigned long)session);
            SetAwaitConsoleUnlockFromWts(false);   // 切回控制台：重新判定（锁着就重新拉 overlay）
            if (g_watchWakeEvent) SetEvent(g_watchWakeEvent);
            break;
        default:
            break;
        }
        return 0;
    }
    if (msg == WM_DESTROY) { PostQuitMessage(0); return 0; }
    return DefWindowProcW(hwnd, msg, wParam, lParam);
}

static SERVICE_STATUS_HANDLE g_statusHandle = nullptr;
static SERVICE_STATUS g_status = {};

static DWORD WINAPI RunServiceBody(LPVOID)
{
    InitializeCriticalSection(&g.cs);
    InitializeCriticalSection(&g_overlayCs);
    g_overlayCsReady = true;
    g_statePipe = weframe::StatePipePath();
    Log("supervisor service body start (pid=%lu session=%lu statePipe=%ls standalone=%d)",
        (unsigned long)GetCurrentProcessId(), (unsigned long)CurrentSessionId(),
        g_statePipe.c_str(), g_serviceMode ? 0 : 1);

    // 输入闸门必须先于任何 overlay / CP 请求就绪（Overlay 打不开页面时会拒绝点击）。
    CreateInputGate();
    HANDLE gateHeartbeat = CreateThread(nullptr, 0, InputGateHeartbeatThread, nullptr, 0, nullptr);
    if (gateHeartbeat) CloseHandle(gateHeartbeat);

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

    // WTS_CONSOLE_CONNECT 用它叫醒 WatchThread 立即重新判定（而不是等 1.5s 轮询）。
    g_watchWakeEvent = CreateEventW(nullptr, TRUE, FALSE, nullptr);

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
