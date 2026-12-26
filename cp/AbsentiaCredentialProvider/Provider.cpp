// Absentia Credential Provider
// 在 Winlogon 桌面注册一个 Credential Provider：
//   1. 后台轮询 \\.\pipe\AbsentiaState，状态变为 present 时通知 LogonUI 刷新凭据
//   2. GetSerialization 里**先等 overlay 把「检测到主人」真的画到屏幕上**（有超时兜底），
//      再读出 TPM 封装的账户密码，构造 KERB_INTERACTIVE_LOGON 自动提交
//   3. 任何一步失败都回退，密码磁贴始终可用
#include <windows.h>
#include <credentialprovider.h>
#include <ncrypt.h>
#include <ntsecapi.h>
#include <wtsapi32.h>
#include <psapi.h>
#define SECURITY_WIN32
#include <sspi.h>
#include <wincred.h>
#include <sddl.h>
#include <wincodec.h>
#include <new>
#include <cstdio>
#include <cstdlib>
#include <cstdarg>
#include <cstring>
#include <string>
#include <vector>
#include <thread>
#include <atomic>
#include <memory>

// 磁贴图标：PNG 以 C 数组编进 DLL（TileImageData.h 由 assets/render-icons.py 生成），
// 运行时用 WIC 解码，不依赖 Shell API、不读外部文件。
// !! 这里的磁贴图标是 v5「白色笑脸 + 四角扫描线」，不是品牌主 Logo（Glimpse / 一瞥）!!
// 2026-12-17 Logo 定稿时曾误把 TileImageData.h 一并换成 v6 品牌方砖，现已恢复；
// 以后换 Logo 不要改这里，品牌 Logo 只用于 app.ico / 托盘 / 安装器。
#include "TileImageData.h"
#include "../cp-test/LogRotate.h"

#pragma comment(lib, "ole32.lib")
#pragma comment(lib, "windowscodecs.lib")
#pragma comment(lib, "shlwapi.lib")
#pragma comment(lib, "ncrypt.lib")
#pragma comment(lib, "advapi32.lib")
#pragma comment(lib, "wtsapi32.lib")
#pragma comment(lib, "psapi.lib")
#pragma comment(lib, "credui.lib")

// {8E4B2A1F-3C5D-4E6A-9B7F-1D2C3A4B5E6F}
static const CLSID CLSID_AbsentiaProvider =
{ 0x8e4b2a1f, 0x3c5d, 0x4e6a, { 0x9b, 0x7f, 0x1d, 0x2c, 0x3a, 0x4b, 0x5e, 0x6f } };

static const wchar_t* PIPE_NAME = L"\\\\.\\pipe\\AbsentiaState";
static const wchar_t* TPM_KEY_NAME = L"AbsentiaPwd";
static const wchar_t* PWD_FILE = L"C:\\ProgramData\\Absentia\\pwd.bin";

// FI_TILE_IMAGE 追加在末尾：LogonUI 按字段类型把 CPFT_TILE_IMAGE 画在磁贴图标位，
// 与它在描述符里的下标无关，所以不动已有字段的序号更安全。
enum FIELD_ID { FI_USERNAME = 0, FI_STATUS, FI_SUBMIT, FI_TILE_IMAGE, FI_COUNT };

static const CREDENTIAL_PROVIDER_FIELD_DESCRIPTOR g_fieldDescriptors[FI_COUNT] =
{
    // 字段类型决定 LogonUI 的排版：
    //   LARGE_TEXT 是磁贴主标题，与右侧 CPFT_SUBMIT_BUTTON 同为垂直居中 ->
    //     两者才会落在同一条水平线上；
    //   EDIT_TEXT 会渲染成可输入的编辑框（位置固定在标题上方），
    //     和按钮必然错位 —— 而且我们本来就不允许编辑（SetStringValue 是 E_NOTIMPL），
    //     留着输入框只会让用户点进去发现打不了字。所以改成两个只读文本。
    { FI_USERNAME,   CPFT_LARGE_TEXT,    L"UserName"   },
    { FI_STATUS,     CPFT_SMALL_TEXT,    L"Status"     },
    { FI_SUBMIT,     CPFT_SUBMIT_BUTTON, L"Submit"     },
    { FI_TILE_IMAGE, CPFT_TILE_IMAGE,    L"Tile image" },
};

static void LogLine(const char* fmt, ...)
{
    // LogonUI 进程里第一次写 cp.log 前只检查一次大小：超过 8 MiB 把旧文件挪到 cp.log.1
    // （覆盖旧 .1）；被占用 / 权限不足时静默继续追加，日志格式不变。
    static const std::wstring logPath = L"C:\\ProgramData\\Absentia\\cp.log";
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

// ---------------------------------------------------------------- supervisor
static bool HasSealedPassword()
{
    const DWORD attr = GetFileAttributesW(L"C:\\ProgramData\\Absentia\\pwd.bin");
    return attr != INVALID_FILE_ATTRIBUTES && !(attr & FILE_ATTRIBUTE_DIRECTORY);
}

// QUERY 的应答（SupervisorSvc 的 Protocol 扩展）：<state>|<sim>|<age>|<shownAge>|<appAlive>
//   age      = service 上一次收到 ABS 上报距今多少毫秒（App 心跳 1s）；过期就不再算 present。
//   appAlive = 主程序心跳是否新鲜（5s 超时）；0 = 隐藏 Absentia 凭据（主程序退出/未启动）。
//   shownAge = 「overlay 已经把 present 那一帧真的画到屏幕上」这件事距今多少毫秒；
//              -1 = 本轮 present 还没有确认（overlay 没在跑 / 还没画完）。
//   老版 SupervisorSvc 不带第 4 段，那时 hasShownField=false —— 调用方要退化成旧行为。
//
// 2026-12 加固（03-exception #6/#7）：
//   * 所有管道访问都是 overlapped + 同一个硬 deadline（连接 / 写 / 读合计 ≤120ms），
//     服务活着但不回话时 LogonUI 的 UI 线程也不会被永久挂住；
//   * 结果写进进程内快照。UI 线程（GetCredentialCount / SetSelected）只读快照（0 IO），
//     watcher 线程每 500ms 刷新一次；GetSerialization 在提交前做一次有界刷新。
struct SupervisorSnapshot
{
    bool valid = false;             // 是否拿到过一份有效应答
    char state[16] = "offline";     // present / absent / unknown / ...
    long long ageMs = -1;           // 应答里的 age；-1 = 没有 / 非法
    bool hasAgeField = false;
    long long shownAgeMs = -1;      // 应答里的 shownAge；-1 = 本轮还没确认
    bool hasShownField = false;
    bool appAlive = false;          // 应答第 5 段：主程序心跳是否新鲜
    bool hasAppAliveField = false;  // 老版 Supervisor 没有
    ULONGLONG fetchedAt = 0;        // 取得应答那一刻的 GetTickCount64
};

static const DWORD kSupervisorIoBudgetMs = 120;            // 一次 QUERY 的总预算
static const ULONGLONG kSupervisorPresentFreshMs = 90000;  // 兼容旧 Supervisor；新版 appAlive=0 会提前短路
static const ULONGLONG kOverlayShownFreshMs = 30000;       // 渲染确认最多认 30s 内的

static SRWLOCK g_snapshotLock = SRWLOCK_INIT;
static SupervisorSnapshot g_snapshot;   // 只在下面的 Publish/Load 里动；POD 拷贝不抛异常

static void PublishSupervisorSnapshot(const SupervisorSnapshot& s)
{
    AcquireSRWLockExclusive(&g_snapshotLock);
    g_snapshot = s;
    ReleaseSRWLockExclusive(&g_snapshotLock);
}

static SupervisorSnapshot LoadSupervisorSnapshot()
{
    SupervisorSnapshot s;
    AcquireSRWLockShared(&g_snapshotLock);
    s = g_snapshot;
    ReleaseSRWLockShared(&g_snapshotLock);
    return s;
}

// 严格解析十进制整数：_atoi64("junk") 会返回 0，等于把垃圾数据当「刚刚新鲜」。
static bool ParseIntegerStrict(const std::string& s, long long& out)
{
    if (s.empty() || s.size() > 20) return false;
    size_t i = 0;
    bool neg = false;
    if (s[0] == '-') { neg = true; i = 1; if (s.size() == 1) return false; }
    unsigned long long acc = 0;
    for (; i < s.size(); ++i)
    {
        if (s[i] < '0' || s[i] > '9') return false;
        const unsigned d = (unsigned)(s[i] - '0');
        if (acc > (0x7FFFFFFFFFFFFFFFull - d) / 10) return false;
        acc = acc * 10 + d;
    }
    if (neg && acc == 0) return false;
    out = neg ? -(long long)acc : (long long)acc;
    return true;
}

// overlapped 单次读写：成功返回 true；任何等待都受同一个 deadline 约束。
// 失败 / 超时必须 CancelIoEx，并等取消落地（有界的小尾巴），免得挂起的 IRP 在
// 调用方栈帧消失后还往 buf 上写。
static bool PipeIoWithBudget(HANDLE pipe, HANDLE ev, bool write, void* buf, DWORD n,
    DWORD* done, ULONGLONG deadline)
{
    if (done) *done = 0;
    OVERLAPPED ov = {};
    ov.hEvent = ev;
    ResetEvent(ev);

    DWORD localDone = 0;
    DWORD* pDone = done ? done : &localDone;
    const BOOL ok = write ? WriteFile(pipe, buf, n, pDone, &ov)
                          : ReadFile(pipe, buf, n, pDone, &ov);
    if (ok) return true;
    if (GetLastError() != ERROR_IO_PENDING) return false;

    const ULONGLONG now = GetTickCount64();
    if (now >= deadline)
    {
        CancelIoEx(pipe, &ov);
        WaitForSingleObject(ev, 50);
        return false;
    }
    if (WaitForSingleObject(ev, (DWORD)(deadline - now)) != WAIT_OBJECT_0)
    {
        CancelIoEx(pipe, &ov);
        WaitForSingleObject(ev, 50);
        return false;
    }

    DWORD transferred = 0;
    const BOOL finished = GetOverlappedResult(pipe, &ov, &transferred, FALSE);
    *pDone = transferred;
    return finished != FALSE;
}

enum class SupervisorTalk
{
    Unavailable,   // 服务没起 / 无权限（没有 overlay，可安全走旧逻辑）
    Failed,        // 服务在，但连接 / 写 / 读超时（不能假设安全）
    Ok,
};

// 有界的一次请求：连接用 WaitNamedPipeW 限在同一个 deadline 里；写、读各自用剩余预算。
// 去掉了 FlushFileBuffers（客户端消息模式不需要，而且它会阻塞）。
static SupervisorTalk TalkSupervisor(const char* request, DWORD budgetMs, std::string& reply)
{
    reply.clear();
    const ULONGLONG deadline = GetTickCount64() + (budgetMs ? budgetMs : 1);

    HANDLE pipe = INVALID_HANDLE_VALUE;
    for (;;)
    {
        pipe = CreateFileW(PIPE_NAME, GENERIC_READ | GENERIC_WRITE, 0, nullptr,
            OPEN_EXISTING, FILE_FLAG_OVERLAPPED, nullptr);
        if (pipe != INVALID_HANDLE_VALUE)
            break;
        if (GetLastError() != ERROR_PIPE_BUSY)
            return SupervisorTalk::Unavailable;
        const ULONGLONG now = GetTickCount64();
        if (now >= deadline)
            return SupervisorTalk::Failed;
        WaitNamedPipeW(PIPE_NAME, (DWORD)(deadline - now));
        if (GetTickCount64() >= deadline)
            return SupervisorTalk::Failed;
    }

    HANDLE ev = CreateEventW(nullptr, TRUE, FALSE, nullptr);
    if (!ev)
    {
        CloseHandle(pipe);
        return SupervisorTalk::Failed;
    }

    char buf[256] = {};
    DWORD written = 0, got = 0;
    const DWORD reqLen = (DWORD)strlen(request);
    const bool wrote = PipeIoWithBudget(pipe, ev, true, (void*)request, reqLen, &written, deadline);
    bool readOk = false;
    if (wrote)
        readOk = PipeIoWithBudget(pipe, ev, false, buf, (DWORD)(sizeof(buf) - 1), &got, deadline);

    CancelIoEx(pipe, nullptr);   // 保险：取消该句柄上可能仍挂起的 IO
    CloseHandle(ev);
    CloseHandle(pipe);

    if (!readOk || got == 0)
        return SupervisorTalk::Failed;
    buf[got < sizeof(buf) ? got : sizeof(buf) - 1] = 0;

    reply.assign(buf);
    while (!reply.empty() && (reply.back() == '\r' || reply.back() == '\n'))
        reply.pop_back();
    return reply.empty() ? SupervisorTalk::Failed : SupervisorTalk::Ok;
}

// 有界 QUERY：任何失败都返回 valid=false（等同 offline），绝不抛、不进入第二个预算周期。
static SupervisorSnapshot QuerySupervisorBounded(DWORD budgetMs = kSupervisorIoBudgetMs)
{
    SupervisorSnapshot out;
    std::string reply;
    if (TalkSupervisor("QUERY\n", budgetMs, reply) != SupervisorTalk::Ok)
        return out;

    std::vector<std::string> parts;
    size_t start = 0;
    for (;;)
    {
        const size_t pos = reply.find('|', start);
        if (pos == std::string::npos)
        {
            parts.push_back(reply.substr(start));
            break;
        }
        parts.push_back(reply.substr(start, pos - start));
        start = pos + 1;
    }
    if (parts.empty() || parts[0].empty()) return out;

    strncpy_s(out.state, sizeof(out.state), parts[0].c_str(), _TRUNCATE);
    out.valid = true;
    out.fetchedAt = GetTickCount64();

    if (parts.size() >= 3)
    {
        long long v = 0;
        if (ParseIntegerStrict(parts[2], v) && v >= 0)
        {
            out.ageMs = v;
            out.hasAgeField = true;
        }
    }
    if (parts.size() >= 4)
    {
        long long v = 0;
        if (ParseIntegerStrict(parts[3], v))
        {
            out.shownAgeMs = v < 0 ? -1 : v;
            out.hasShownField = true;
        }
    }
    if (parts.size() >= 5 && (parts[4] == "1" || parts[4] == "0"))
    {
        out.appAlive = parts[4] == "1";
        out.hasAppAliveField = true;
    }
    return out;
}

// 查一次并写入共享快照（watcher 线程 / GetSerialization 用）。
static SupervisorSnapshot RefreshSupervisorSnapshot()
{
    const SupervisorSnapshot s = QuerySupervisorBounded(kSupervisorIoBudgetMs);
    PublishSupervisorSnapshot(s);
    return s;
}

// ---------------------------------------------------------- 解锁前输入静默 barrier
//
// overlay 的「present 已画完」只代表画面就绪，不代表点击已经停。旧模型里 CP 拿到
// SHOWN 就提交凭据，而 overlay 可能还有一次启动 PokeLogonUI / re-poke 在途；
// 桌面一切换，这一击就落到用户桌面。现在提交前先向 Supervisor 要一个 READY：
//   * 服务把 InputGate lease 置 0，拒绝新点击；
//   * 服务等 Overlay 的 inFlightLease 归零 + quiet window；
//   * 等不到就硬停 Overlay（job 会带走 HidPoke）再回 READY。
// 只有 READY 才继续构造凭据。服务没起（没有 overlay）时按旧行为放行。
static const DWORD kUnlockBarrierBudgetMs = 3000;

static bool WaitForInputQuiescence()
{
    std::string reply;
    switch (TalkSupervisor("UNLOCK_PREPARE\n", kUnlockBarrierBudgetMs, reply))
    {
    case SupervisorTalk::Unavailable:
        LogLine("input barrier: supervisor 不可用（没有 overlay），按旧逻辑继续");
        return true;
    case SupervisorTalk::Failed:
        LogLine("input barrier: 请求超时/失败，不能确认点击已停，放弃本次自动提交");
        return false;
    case SupervisorTalk::Ok:
        break;
    }

    if (reply.rfind("READY", 0) == 0)
    {
        LogLine("input barrier: %s", reply.c_str());
        return true;
    }

    // 老版 SupervisorSvc 不认识 UNLOCK_PREPARE：退回旧行为（它也没有新的 InputGate，
    // Overlay 会走自己的旧路径；这里不能因为版本不匹配把用户锁在门外）。
    if (reply == "ERR|bad-request" || reply.rfind("ERR", 0) == 0)
    {
        LogLine("input barrier: supervisor 不支持 barrier（%s），按旧逻辑继续", reply.c_str());
        return true;
    }

    LogLine("input barrier: 服务拒绝提交（%s）", reply.c_str());
    return false;
}

static void AbortInputQuiescence()
{
    std::string reply;
    const SupervisorTalk r = TalkSupervisor("UNLOCK_ABORT\n", 300, reply);
    if (r == SupervisorTalk::Ok)
        LogLine("input barrier: abort reply=%s", reply.c_str());
}

// age 是「应答那一刻」的值；快照可能被缓存了一会儿，要把这段已过时间加上。
static long long EffectiveAgeMs(long long reportedAgeMs, ULONGLONG fetchedAt, ULONGLONG now)
{
    if (reportedAgeMs < 0) return -1;
    const ULONGLONG elapsed = now > fetchedAt ? now - fetchedAt : 0;
    if ((unsigned long long)reportedAgeMs > 0x7FFFFFFFFFFFFFFFull - elapsed)
        return 0x7FFFFFFFFFFFFFFFll;
    return reportedAgeMs + (long long)elapsed;
}

// 「present 且 age 足够新」是自动解锁的唯一依据。没有 age 字段（极老服务 / 垃圾应答）
// 一律不算 fresh —— 宁可退回密码登录，也不能把永远不会过期的 present 当有效。
static bool IsFreshPresent(const SupervisorSnapshot& s, ULONGLONG now)
{
    if (!s.valid || !s.hasAgeField || strcmp(s.state, "present") != 0) return false;
    if (s.hasAppAliveField && !s.appAlive) return false;
    const long long age = EffectiveAgeMs(s.ageMs, s.fetchedAt, now);
    return age >= 0 && (unsigned long long)age <= kSupervisorPresentFreshMs;
}

// overlay 的渲染确认也要新鲜：很久以前的一条「已画过」不能当作这一轮的确认。
static bool IsFreshShown(const SupervisorSnapshot& s, ULONGLONG now)
{
    if (!IsFreshPresent(s, now) || !s.hasShownField || s.shownAgeMs < 0) return false;
    const long long age = EffectiveAgeMs(s.shownAgeMs, s.fetchedAt, now);
    return age >= 0 && (unsigned long long)age <= kOverlayShownFreshMs;
}

// UI 线程用：只读内存快照，0 IO。快照由 watcher 线程 / GetSerialization 的
// 有界刷新维护；没刷新过 / 已过期都是 false。
static bool SnapshotPresentFresh()
{
    const ULONGLONG now = GetTickCount64();
    const SupervisorSnapshot s = LoadSupervisorSnapshot();
    return IsFreshPresent(s, now);
}

// watcher 通知用：把「present 但已过期」归成单独一个名字，这样新鲜 present 到来时
// 能再发一次 CredentialsChanged（LogonUI 会重新问 GetCredentialCount）。
static std::string EffectiveSupervisorState(const SupervisorSnapshot& s, ULONGLONG now)
{
    if (!s.valid) return "offline";
    // 主程序已经退出：和「人不在（absent）」严格区分，以便 LogonUI 把我们的凭据磁贴撤掉。
    if (s.hasAppAliveField && !s.appAlive) return "app-offline";
    if (strcmp(s.state, "present") != 0) return s.state;
    return IsFreshPresent(s, now) ? "present" : "stale";
}

// ------------------------------------------------------- 解锁前的「渲染确认」等待
//
// 用户反馈：overlay 还没把「检测到主人」显示出来，锁屏就已经解锁了。
// 原因是 CP 只要读到 present 就立刻提交凭据，而「LSA 登录 + 切换桌面」比 overlay
// 画出那一帧快得多。
//
// 现在的规则：present 之外还要等 overlay 自己报告「present 已经画到屏幕上了」
// （QUERY 第 4 段 >= 0 且足够新）。但**绝不能变成硬依赖**：overlay 可能根本没在跑
// （轻量遮罩 / 启动失败 / 崩了），那时永远等不到确认；用户已经通过人脸了，
// 锁着不动是比早解锁更大的故障。所以等不到就最多等 kOverlayShownWaitMs 后照常解锁。
//
// 2026-12 加固：循环里只读 watcher 维护的内存快照（不再每次发管道 IO）；
// 超时兜底只认「仍然 fresh 的 present」（appAlive=1 且 age≤90s），过期的 present 一律不算。
static const DWORD kOverlayShownWaitMs = 2500;   // 等渲染确认的上限（兜底解冻时间）
static const DWORD kOverlayShownPollMs = 50;     // 轮询间隔
static const DWORD kPresenceGraceMs = 800;       // 状态短暂抖动（App 心跳/观测抖动）的宽限

// 返回 true = 可以提交凭据；false = 人已经不在（fresh present 断了），不要提交。
static bool WaitForOverlayShown(SupervisorSnapshot s)
{
    const ULONGLONG start = GetTickCount64();
    ULONGLONG lastPresent = start;

    for (;;)
    {
        const ULONGLONG now = GetTickCount64();
        const bool present = IsFreshPresent(s, now);
        if (present)
            lastPresent = now;

        if (present && !s.hasShownField)
        {
            // 老版 supervisor 不会报渲染确认，等下去只是白等 2.5 秒、把锁屏 UI 冻住
            LogLine("supervisor 不带 overlay 渲染确认字段（老版本？），按旧逻辑直接提交");
            return true;
        }

        if (present && IsFreshShown(s, now))
        {
            const ULONGLONG elapsed = now > s.fetchedAt ? now - s.fetchedAt : 0;
            LogLine("overlay 已确认渲染 present（%lldms 前），共等 %llums，提交凭据",
                (long long)(s.shownAgeMs + (long long)elapsed),
                (unsigned long long)(now - start));
            return true;
        }

        if (!present && now - lastPresent >= kPresenceGraceMs)
        {
            LogLine("等待 overlay 确认期间状态离开 fresh present 已 %llums（state=%s），放弃提交",
                (unsigned long long)(now - lastPresent), s.state);
            return false;
        }

        if (now - start >= kOverlayShownWaitMs)
        {
            // 超时兜底：人还在场（fresh present）但没人来报渲染完成 —— 不能因此把人锁在外面。
            // 但「state 是 present」本身不够：age 过期的 present 绝不能当有效（App 崩了的安全项）。
            LogLine("等 overlay 渲染确认 %llums 仍未到（overlay 没在跑？），超时兜底：freshPresent=%d",
                (unsigned long long)(now - start), (int)present);
            return present;
        }

        Sleep(kOverlayShownPollMs);
        s = LoadSupervisorSnapshot();   // 只读内存快照；watcher 每 500ms 刷新，循环内不再做 IO
    }
}

// --------------------------------------------------------------------- TPM
static bool ReadBytes(const wchar_t* path, std::vector<BYTE>& out)
{
    FILE* f = nullptr;
    if (_wfopen_s(&f, path, L"rb") != 0 || !f) return false;
    fseek(f, 0, SEEK_END);
    long n = ftell(f);
    fseek(f, 0, SEEK_SET);
    out.resize(n > 0 ? (size_t)n : 0);
    if (n > 0) fread(out.data(), 1, (size_t)n, f);
    fclose(f);
    return true;
}

static bool DecryptPassword(std::wstring& password)
{
    NCRYPT_PROV_HANDLE prov = 0;
    if (NCryptOpenStorageProvider(&prov, MS_PLATFORM_CRYPTO_PROVIDER, 0) != ERROR_SUCCESS)
    {
        LogLine("TPM provider open failed");
        return false;
    }

    NCRYPT_KEY_HANDLE key = 0;
    SECURITY_STATUS st = NCryptOpenKey(prov, &key, TPM_KEY_NAME, 0, NCRYPT_MACHINE_KEY_FLAG);
    if (st != ERROR_SUCCESS)
    {
        LogLine("TPM key open failed 0x%08X", st);
        NCryptFreeObject(prov);
        return false;
    }

    std::vector<BYTE> cipher;
    bool ok = false;
    if (ReadBytes(PWD_FILE, cipher) && !cipher.empty())
    {
        DWORD outLen = 0;
        st = NCryptDecrypt(key, cipher.data(), (DWORD)cipher.size(), nullptr, nullptr, 0, &outLen, NCRYPT_PAD_PKCS1_FLAG);
        if (st == ERROR_SUCCESS && outLen > 0)
        {
            std::vector<BYTE> plain(outLen + 2, 0);
            st = NCryptDecrypt(key, cipher.data(), (DWORD)cipher.size(), nullptr, plain.data(), outLen, &outLen, NCRYPT_PAD_PKCS1_FLAG);
            if (st == ERROR_SUCCESS)
            {
                password.assign(reinterpret_cast<const wchar_t*>(plain.data()), outLen / sizeof(wchar_t));
                ok = true;
                LogLine("TPM decrypt ok, %u bytes", (unsigned)outLen);
            }
        }
    }

    if (!ok) LogLine("TPM decrypt failed 0x%08X", st);
    NCryptFreeObject(key);
    NCryptFreeObject(prov);
    return ok;
}

// -------------------------------------------------------------- IAT hook
// 诊断用，默认不安装：这个 IAT hook 会拦截 LogonUI 进程里**所有** provider 的
// LsaLogonUser，一旦 hook 自身出问题，会把密码登录一起带坏（03-exception #8）。
// 只有显式设置环境变量 ABSENTIA_CP_LSA_HOOK=1 时才安装（排障用，发布默认关闭）。
// hook 内不做任何文件 IO（原实现在这里 LogLine，会拖慢 / 卡住所有登录）；
// 只累加内存计数器，失败时原样转交原函数（fail-open）。
typedef NTSTATUS(WINAPI* LsaLogonUserFn)(HANDLE, PLSA_STRING, SECURITY_LOGON_TYPE, ULONG,
    PVOID, ULONG, PTOKEN_GROUPS, PTOKEN_SOURCE, PVOID*, PULONG, PLUID, PHANDLE,
    PQUOTA_LIMITS, PNTSTATUS);

static LsaLogonUserFn g_realLsaLogonUser = nullptr;
static bool g_hookInstalled = false;
static volatile LONG g_hookCallCount = 0;
static volatile LONG g_hookLastLogonType = -1;
static volatile LONG g_hookLastAuthPackage = 0;

// STATUS_UNSUCCESSFUL（不引入 ntstatus.h：它和 winnt.h 的宏会打架）
static const NTSTATUS kStatusUnsuccessful = (NTSTATUS)0xC0000001u;

static NTSTATUS WINAPI HookedLsaLogonUser(HANDLE LsaHandle, PLSA_STRING OriginName,
    SECURITY_LOGON_TYPE LogonType, ULONG AuthenticationPackage, PVOID AuthInfo,
    ULONG AuthInfoLength, PTOKEN_GROUPS LocalGroups, PTOKEN_SOURCE SourceContext,
    PVOID* ProfileBuffer, PULONG ProfileBufferLength, PLUID LogonId, PHANDLE Token,
    PQUOTA_LIMITS Quotas, PNTSTATUS SubStatus)
{
    // 只写内存计数器：这里绝不能做 IO / 分配 / 加锁（所有登录都会经过这条路径）。
    InterlockedIncrement(&g_hookCallCount);
    InterlockedExchange(&g_hookLastLogonType, (LONG)LogonType);
    InterlockedExchange(&g_hookLastAuthPackage, (LONG)AuthenticationPackage);

    const LsaLogonUserFn real = g_realLsaLogonUser;
    if (!real)
        return kStatusUnsuccessful;   // 拿不到原函数时明确失败，绝不空指针调用
    if (real == &HookedLsaLogonUser)
        return kStatusUnsuccessful;   // 防止被重复挂钩后自己调自己
    return real(LsaHandle, OriginName, LogonType, AuthenticationPackage,
        AuthInfo, AuthInfoLength, LocalGroups, SourceContext, ProfileBuffer,
        ProfileBufferLength, LogonId, Token, Quotas, SubStatus);
}

static bool TryHookModuleIat(HMODULE module)
{
    if (!module) return false;
    auto* base = (BYTE*)module;
    auto* dos = (IMAGE_DOS_HEADER*)base;
    if (dos->e_magic != IMAGE_DOS_SIGNATURE) return false;
    auto* nt = (IMAGE_NT_HEADERS*)(base + dos->e_lfanew);
    if (nt->Signature != IMAGE_NT_SIGNATURE) return false;

    auto& importDir = nt->OptionalHeader.DataDirectory[IMAGE_DIRECTORY_ENTRY_IMPORT];
    if (importDir.VirtualAddress == 0) return false;

    bool hooked = false;
    auto* desc = (IMAGE_IMPORT_DESCRIPTOR*)(base + importDir.VirtualAddress);
    for (; desc->Name; desc++)
    {
        auto* thunk = (IMAGE_THUNK_DATA*)(base + (desc->OriginalFirstThunk ? desc->OriginalFirstThunk : desc->FirstThunk));
        auto* iat = (IMAGE_THUNK_DATA*)(base + desc->FirstThunk);
        for (int i = 0; thunk[i].u1.AddressOfData; i++)
        {
            if (thunk[i].u1.Ordinal & IMAGE_ORDINAL_FLAG) continue;
            auto* name = (IMAGE_IMPORT_BY_NAME*)(base + thunk[i].u1.AddressOfData);
            if (strcmp((const char*)name->Name, "LsaLogonUser") != 0) continue;

            // 已经是我们自己：别把 g_realLsaLogonUser 覆盖成 HookedLsaLogonUser（会递归）
            if (iat[i].u1.Function == (ULONG_PTR)&HookedLsaLogonUser)
            {
                hooked = true;
                break;
            }

            const LsaLogonUserFn real = (LsaLogonUserFn)iat[i].u1.Function;
            if (!real) continue;

            DWORD old = 0;
            if (!VirtualProtect(&iat[i].u1.Function, sizeof(void*), PAGE_READWRITE, &old)) continue;
            g_realLsaLogonUser = real;
            iat[i].u1.Function = (ULONG_PTR)&HookedLsaLogonUser;
            VirtualProtect(&iat[i].u1.Function, sizeof(void*), old, &old);
            hooked = true;
            break;
        }
        if (hooked) break;
    }
    return hooked;
}

// 只有诊断开关打开时才被 SetUsageScenario 调用；默认根本不进这条路径。
static bool LsaHookDiagnosticEnabled()
{
    wchar_t buf[8] = {};
    const DWORD n = GetEnvironmentVariableW(L"ABSENTIA_CP_LSA_HOOK", buf, 8);
    return n == 1 && buf[0] == L'1';
}

static void InstallLsaHook()
{
    if (g_hookInstalled) return;

    HMODULE mods[512];
    DWORD needed = 0;
    if (!EnumProcessModules(GetCurrentProcess(), mods, sizeof(mods), &needed))
    {
        LogLine("EnumProcessModules failed %lu", GetLastError());
        return;
    }

    const DWORD count = needed / sizeof(HMODULE);
    int hooked = 0;
    for (DWORD i = 0; i < count; i++)
    {
        if (TryHookModuleIat(mods[i]))
        {
            hooked++;
            LogLine("IAT hook installed in module index=%lu handle=%p", i, (void*)mods[i]);
        }
    }
    g_hookInstalled = hooked > 0;
    LogLine("IAT hook: hooked %d of %lu modules", hooked, count);
}

// -------------------------------------------------------------- serialization
static std::wstring g_currentUserSid;

static PCWSTR CurrentUserSid()
{
    return g_currentUserSid.c_str();
}

static ULONG g_authPackage = 0;

static LUID GetLogonIdForSid(PCWSTR sidString)
{
    LUID zero = {};
    if (!sidString || !*sidString)
        return zero;

    PSID targetSid = nullptr;
    if (!ConvertStringSidToSidW(sidString, &targetSid))
        return zero;

    DWORD sessionId = 0;
    ProcessIdToSessionId(GetCurrentProcessId(), &sessionId);
    LogLine("looking for logon session: sid=%ls session=%lu", sidString, sessionId);

    PLUID sessions = nullptr;
    ULONG count = 0;
    if (LsaEnumerateLogonSessions(&count, &sessions) != 0)
    {
        LocalFree(targetSid);
        return zero;
    }

    LUID result = zero;
    for (ULONG i = 0; i < count; i++)
    {
        PSECURITY_LOGON_SESSION_DATA data = nullptr;
        if (LsaGetLogonSessionData(&sessions[i], &data) == 0 && data)
        {
            const bool sidMatch = data->Sid && EqualSid(data->Sid, targetSid);
            if (sidMatch
                && data->LogonType == Interactive
                && data->Session == sessionId)
            {
                result = data->LogonId;
                LsaFreeReturnBuffer(data);
                break;
            }
            LsaFreeReturnBuffer(data);
        }
    }

    LsaFreeReturnBuffer(sessions);
    LocalFree(targetSid);
    return result;
}

static LUID GetSessionLogonId()
{
    return GetLogonIdForSid(CurrentUserSid());
}

static bool EnsureAuthPackage()
{
    if (g_authPackage != 0) return true;

    LSA_HANDLE lsa = nullptr;
    if (LsaConnectUntrusted(&lsa) != 0) return false;

    // 本地账户的正统包是 MICROSOFT_AUTHENTICATION_PACKAGE_V1_0（实测 ID=11），MSV1_0 查不到
    const char* candidates[] = { "MICROSOFT_AUTHENTICATION_PACKAGE_V1_0", "Negotiate" };
    bool ok = false;
    for (const char* cand : candidates)
    {
        LSA_STRING name = {};
        name.Buffer = const_cast<char*>(cand);
        name.Length = (USHORT)strlen(cand);
        name.MaximumLength = (USHORT)(name.Length + 1);

        if (LsaLookupAuthenticationPackage(lsa, &name, &g_authPackage) == 0)
        {
            LogLine("auth package %s -> id=%u", cand, g_authPackage);
            ok = true;
            break;
        }
    }

    LsaClose(lsa);
    if (!ok) LogLine("auth package lookup failed");
    return ok;
}

static HRESULT BuildSerialization(const std::wstring& domain, const std::wstring& user,
    const std::wstring& password, bool unlock, CREDENTIAL_PROVIDER_CREDENTIAL_SERIALIZATION* pcpcs)
{
    if (!EnsureAuthPackage())
    {
        LogLine("auth package lookup failed");
        return E_FAIL;
    }

    const DWORD domainBytes = (DWORD)((domain.size() + 1) * sizeof(WCHAR));
    const DWORD userBytes = (DWORD)((user.size() + 1) * sizeof(WCHAR));
    const DWORD passBytes = (DWORD)((password.size() + 1) * sizeof(WCHAR));
    const DWORD headerSize = unlock ? (DWORD)sizeof(KERB_INTERACTIVE_UNLOCK_LOGON) : (DWORD)sizeof(KERB_INTERACTIVE_LOGON);
    const DWORD total = headerSize + domainBytes + userBytes + passBytes;

    BYTE* buffer = (BYTE*)CoTaskMemAlloc(total);
    if (!buffer) return E_OUTOFMEMORY;
    ZeroMemory(buffer, total);

    KERB_INTERACTIVE_LOGON* logon = nullptr;
    if (unlock)
    {
        auto* unlockLogon = (KERB_INTERACTIVE_UNLOCK_LOGON*)buffer;
        unlockLogon->Logon.MessageType = KerbWorkstationUnlockLogon;
        unlockLogon->LogonId = GetSessionLogonId();
        logon = &unlockLogon->Logon;
        LogLine("unlock logon id = %u:%d", (unsigned)unlockLogon->LogonId.HighPart, unlockLogon->LogonId.LowPart);
    }
    else
    {
        logon = (KERB_INTERACTIVE_LOGON*)buffer;
        logon->MessageType = KerbInteractiveLogon;
    }

    BYTE* p = buffer + headerSize;
    if (domainBytes > sizeof(WCHAR))
    {
        memcpy(p, domain.c_str(), domainBytes);
        logon->LogonDomainName.Length = (USHORT)(domain.size() * sizeof(WCHAR));
        logon->LogonDomainName.MaximumLength = (USHORT)domainBytes;
        logon->LogonDomainName.Buffer = (PWSTR)p;
        p += domainBytes;
    }
    else
    {
        logon->LogonDomainName.Length = 0;
        logon->LogonDomainName.MaximumLength = 0;
    }

    memcpy(p, user.c_str(), userBytes);
    logon->UserName.Length = (USHORT)(user.size() * sizeof(WCHAR));
    logon->UserName.MaximumLength = (USHORT)userBytes;
    logon->UserName.Buffer = (PWSTR)p;
    p += userBytes;

    memcpy(p, password.c_str(), passBytes);
    logon->Password.Length = (USHORT)(password.size() * sizeof(WCHAR));
    logon->Password.MaximumLength = (USHORT)passBytes;
    logon->Password.Buffer = (PWSTR)p;

    pcpcs->cbSerialization = total;
    pcpcs->rgbSerialization = buffer;
    pcpcs->ulAuthenticationPackage = g_authPackage;
    pcpcs->clsidCredentialProvider = CLSID_AbsentiaProvider;

    return S_OK;
}

// SEC_WINNT_AUTH_IDENTITY_EX2：Windows 8+ 的 CredUI 格式，PackedCredentials 由 SspiMarshalAuthIdentity 生成
static HRESULT BuildEx2Serialization(const std::wstring& domain, const std::wstring& user,
    const std::wstring& password, CREDENTIAL_PROVIDER_CREDENTIAL_SERIALIZATION* pcpcs)
{
    if (!EnsureAuthPackage())
        return E_FAIL;

    SEC_WINNT_AUTH_IDENTITY_W identity = {};
    identity.User = (USHORT*)user.c_str();
    identity.UserLength = (ULONG)user.size();
    identity.Domain = (USHORT*)domain.c_str();
    identity.DomainLength = (ULONG)domain.size();
    identity.Password = (USHORT*)password.c_str();
    identity.PasswordLength = (ULONG)password.size();
    identity.Flags = SEC_WINNT_AUTH_IDENTITY_UNICODE;

    ULONG packedLen = 0;
    char* packed = nullptr;
    SECURITY_STATUS st = SspiMarshalAuthIdentity(&identity, &packedLen, &packed);
    if (st != SEC_E_OK || !packed || packedLen == 0)
    {
        LogLine("SspiMarshalAuthIdentity failed 0x%08X len=%u", (unsigned)st, packedLen);
        return E_FAIL;
    }

    const DWORD userBytes = (DWORD)(user.size() * sizeof(WCHAR));
    const DWORD domainBytes = (DWORD)(domain.size() * sizeof(WCHAR));
    const DWORD headerBytes = (DWORD)sizeof(SEC_WINNT_AUTH_IDENTITY_EX2);
    const DWORD total = headerBytes + userBytes + domainBytes + packedLen;

    BYTE* buffer = (BYTE*)CoTaskMemAlloc(total);
    if (!buffer)
    {
        SspiLocalFree(packed);
        return E_OUTOFMEMORY;
    }
    ZeroMemory(buffer, total);

    auto* ex2 = (SEC_WINNT_AUTH_IDENTITY_EX2*)buffer;
    ex2->Version = SEC_WINNT_AUTH_IDENTITY_VERSION_2;
    ex2->cbHeaderLength = (USHORT)headerBytes;
    ex2->cbStructureLength = (USHORT)total;

    BYTE* cur = buffer + headerBytes;
    if (userBytes > 0)
    {
        memcpy(cur, user.c_str(), userBytes);
        ex2->UserOffset = (ULONG)(cur - buffer);
        ex2->UserLength = (USHORT)userBytes;
        cur += userBytes;
    }
    if (domainBytes > 0)
    {
        memcpy(cur, domain.c_str(), domainBytes);
        ex2->DomainOffset = (ULONG)(cur - buffer);
        ex2->DomainLength = (USHORT)domainBytes;
        cur += domainBytes;
    }
    memcpy(cur, packed, packedLen);
    ex2->PackedCredentialsOffset = (ULONG)(cur - buffer);
    ex2->PackedCredentialsLength = (USHORT)packedLen;
    cur += packedLen;

    ex2->Flags = 0;
    ex2->PackageListOffset = (ULONG)(cur - buffer);
    ex2->PackageListLength = 0;

    SspiLocalFree(packed);

    pcpcs->cbSerialization = total;
    pcpcs->rgbSerialization = buffer;
    pcpcs->ulAuthenticationPackage = g_authPackage;
    pcpcs->clsidCredentialProvider = CLSID_AbsentiaProvider;

    LogLine("EX2 serialization built: total=%u user=%u domain=%u packed=%u",
        total, userBytes, domainBytes, packedLen);
    return S_OK;
}

// 用 CredPackAuthenticationBufferW 生成序列化：微软 API 输出的布局是
// KERB_INTERACTIVE_UNLOCK_LOGON（64 字节头，LogonId=0，字符串用相对偏移），
// 手搓 56 字节头 + 绝对指针会得到 0xC000000D。
static HRESULT BuildCredPackSerialization(const std::wstring& domain, const std::wstring& user,
    const std::wstring& password, CREDENTIAL_PROVIDER_CREDENTIAL_SERIALIZATION* pcpcs)
{
    if (!EnsureAuthPackage())
        return E_FAIL;

    const std::wstring qualified = (domain.empty() || domain == L".")
        ? user
        : (domain + L"\\" + user);

    DWORD cb = 0;
    CredPackAuthenticationBufferW(0, const_cast<LPWSTR>(qualified.c_str()),
        const_cast<LPWSTR>(password.c_str()), nullptr, &cb);
    if (GetLastError() != ERROR_INSUFFICIENT_BUFFER || cb == 0)
    {
        LogLine("CredPack size query failed %lu", GetLastError());
        return E_FAIL;
    }

    BYTE* buffer = (BYTE*)CoTaskMemAlloc(cb);
    if (!buffer) return E_OUTOFMEMORY;

    if (!CredPackAuthenticationBufferW(0, const_cast<LPWSTR>(qualified.c_str()),
        const_cast<LPWSTR>(password.c_str()), buffer, &cb))
    {
        const DWORD err = GetLastError();
        CoTaskMemFree(buffer);
        LogLine("CredPack failed %lu", err);
        return E_FAIL;
    }

    pcpcs->cbSerialization = cb;
    pcpcs->rgbSerialization = buffer;
    pcpcs->ulAuthenticationPackage = g_authPackage;
    pcpcs->clsidCredentialProvider = CLSID_AbsentiaProvider;

    LogLine("CredPack serialization %u bytes, user=%ls, pkg=%u", cb, qualified.c_str(), g_authPackage);
    return S_OK;
}

// 直接把打包后的 SEC_WINNT_AUTH_IDENTITY 作为序列化
static HRESULT BuildPackedSerialization(const std::wstring& domain, const std::wstring& user,
    const std::wstring& password, CREDENTIAL_PROVIDER_CREDENTIAL_SERIALIZATION* pcpcs)
{
    if (!EnsureAuthPackage())
        return E_FAIL;

    SEC_WINNT_AUTH_IDENTITY_W identity = {};
    identity.User = (USHORT*)user.c_str();
    identity.UserLength = (ULONG)user.size();
    identity.Domain = (USHORT*)domain.c_str();
    identity.DomainLength = (ULONG)domain.size();
    identity.Password = (USHORT*)password.c_str();
    identity.PasswordLength = (ULONG)password.size();
    identity.Flags = SEC_WINNT_AUTH_IDENTITY_UNICODE;

    ULONG packedLen = 0;
    char* packed = nullptr;
    SECURITY_STATUS st = SspiMarshalAuthIdentity(&identity, &packedLen, &packed);
    if (st != SEC_E_OK || !packed || packedLen == 0)
    {
        LogLine("SspiMarshalAuthIdentity failed 0x%08X", (unsigned)st);
        return E_FAIL;
    }

    BYTE* buffer = (BYTE*)CoTaskMemAlloc(packedLen);
    if (!buffer) { SspiLocalFree(packed); return E_OUTOFMEMORY; }
    memcpy(buffer, packed, packedLen);
    SspiLocalFree(packed);

    pcpcs->cbSerialization = packedLen;
    pcpcs->rgbSerialization = buffer;
    pcpcs->ulAuthenticationPackage = g_authPackage;
    pcpcs->clsidCredentialProvider = CLSID_AbsentiaProvider;

    LogLine("PACKED serialization built: %u bytes", packedLen);
    return S_OK;
}

static HRESULT DuplicateString(PCWSTR src, PWSTR* dst)
{
    if (!dst) return E_INVALIDARG;
    *dst = nullptr;
    if (!src) return S_FALSE;
    const size_t len = wcslen(src) + 1;
    *dst = (PWSTR)CoTaskMemAlloc(len * sizeof(WCHAR));
    if (!*dst) return E_OUTOFMEMORY;
    wcscpy_s(*dst, len, src);
    return S_OK;
}

static bool SplitAccount(PCWSTR sidString, std::wstring& domain, std::wstring& user)
{
    if (!sidString) return false;

    PSID sid = nullptr;
    if (!ConvertStringSidToSidW(sidString, &sid)) return false;

    wchar_t name[256] = {}; DWORD nameLen = 256;
    wchar_t dom[256] = {}; DWORD domLen = 256;
    SID_NAME_USE use;
    const bool ok = LookupAccountSidW(nullptr, sid, name, &nameLen, dom, &domLen, &use) != FALSE;
    LocalFree(sid);

    if (!ok) return false;
    domain = dom;
    user = name;
    return !user.empty();
}

// ---------------------------------------------------------------- tile image
// 锁屏磁贴图标（CPFT_TILE_IMAGE）的现状与结论（2026-12 复查）：
// !! 磁贴图标固定是 v5「白色笑脸 + 四角扫描线」，不是品牌 Logo —— 不要因为换 Logo 改它。
//    2026-12-17 曾被 Logo 定稿的子智能体误换成 v6（Glimpse 墨底方砖），现由 TileImageData.h 恢复为 v5。
//
// 1) 尺寸是宿主定的，CP 不能指定。Credential Provider Technical Reference 写明
//    V2 磁贴图标是 48x48 @100% DPI，即 48 DIP -> 实际像素 = 48 * dpi / 96。
//    （Babkin 的复刻文档也强调「the size of such image is defined by the host」）
//    之前按 48/96/144 三档粗筛：本机是 150% DPI（144 dpi），宿主想要 72 而我们
//    给 96 —— 必然触发宿主缩放；GDI 的 SRCCOPY 缩放路径不认 alpha，透明区于是
//    变成黑方块。这是「修了一轮还是黑底」的直接原因之一。
//
// 2) 老接口 ICredentialProviderCredential::GetBitmapValue 只收 HBITMAP，LogonUI
//    用它绘制时 alpha 不参与合成（社区与真机都是黑底），所以那条路只能兜底：
//    把 alpha==0 的像素 RGB 填成 kTileTransparentFillBgr（图形本体的预乘平均色），
//    让方块和图形颜色一致，至少不像一块突兀的黑底。
//
// 3) Win10 起还有一个未公开的 ICredentialProviderCredential3
//    （IID 64a5010e-4363-41f8-9738-19045c20dabc），多出来的
//    GetBitmapBufferValue(dwFieldID, size, buffer) 可以直接交一段
//    「BITMAPINFOHEADER + 32bpp 像素」（CoTaskMemAlloc 分配，宿主释放）。
//    这条路径是 Windows Hello / 生物识别磁贴动画用的，alpha 会被正常合成；
//    本机 System32 里 BioCredProv / ngccredprov / facecredentialprovider /
//    fidocredprov / credprovhost 都带这个 IID（OS build 26200），确认存在。
//    宿主不支持时会自己回退到 GetBitmapValue。
//
// 所以：首选 V3 缓冲区路径（预乘 alpha、按 DPI 精确选档），老 HBITMAP 路径保留为
// 兜底。若真机上缓冲区路径表现异常，往 C:\ProgramData\Absentia\ 放一个空的
// tile-legacy.flag 即可强制回退到老路径，不用重装 DLL。

static UINT SystemDpi()
{
    // GetDpiForSystem 走 GetProcAddress，避免旧系统因导入表缺失而加载失败。
    // 注意：它返回的是「当前进程 DPI 感知上下文」下的系统 DPI —— CP 跑在
    // LogonUI 里，LogonUI 是 DPI 感知的，所以拿到的是真实系统 DPI（本机 144）。
    typedef UINT (WINAPI* GetDpiForSystemFn)();
    static GetDpiForSystemFn getDpi = reinterpret_cast<GetDpiForSystemFn>(
        GetProcAddress(GetModuleHandleW(L"user32.dll"), "GetDpiForSystem"));

    UINT dpi = 0;
    if (getDpi)
        dpi = getDpi();
    else
    {
        HDC dc = GetDC(nullptr);
        if (dc)
        {
            dpi = (UINT)GetDeviceCaps(dc, LOGPIXELSX);
            ReleaseDC(nullptr, dc);
        }
    }
    if (dpi == 0) dpi = 96;
    return dpi;
}

// 48 DIP 的磁贴图标在某个 DPI 下的像素边长（四舍五入）。
static UINT TileTargetPixelSize()
{
    const UINT px = (48 * SystemDpi() + 48) / 96;
    return px < 16 ? 16 : (px > 256 ? 256 : px);
}

// 精确匹配优先；没有精确档就取「比目标大的最小一档」；都比目标小就取最大档。
static const TilePngAsset& PickTileAsset(UINT targetPx)
{
    const TilePngAsset* smallestFit = nullptr;
    const TilePngAsset* largest = &kTilePngAssets[0];
    for (unsigned i = 0; i < kTilePngAssetCount; ++i)
    {
        const TilePngAsset& a = kTilePngAssets[i];
        if (a.size == targetPx) return a;
        if (a.size > targetPx && (!smallestFit || a.size < smallestFit->size)) smallestFit = &a;
        if (a.size > largest->size) largest = &a;
    }
    return smallestFit ? *smallestFit : *largest;
}

// 老 HBITMAP 路径兜底时，alpha==0 的像素填什么颜色由 TileImageData.h 给出
// （kTileTransparentFillBgr = 图形本体的预乘平均色，由 assets/render-icons.py 算好）。
// 之前固定填 #1A1E24：纯线稿还行，换成圆角卡片后会在卡片外侧留下一圈更亮的方框。

struct TilePixels
{
    UINT width = 0;
    UINT height = 0;
    std::vector<BYTE> bgra;     // 自上而下，非预乘
};

// PNG 字节 -> 32bpp BGRA（非预乘）。
static bool DecodeTilePng(const TilePngAsset& asset, TilePixels& out)
{
    if (!asset.data || asset.length == 0) return false;

    // LogonUI 本身是 STA 且已初始化 COM；这里做防御性初始化，失败不算致命
    const HRESULT hrInit = CoInitializeEx(nullptr, COINIT_APARTMENTTHREADED);
    const bool needUninit = (hrInit == S_OK || hrInit == S_FALSE);

    IWICImagingFactory* factory = nullptr;
    IWICStream* stream = nullptr;
    IWICBitmapDecoder* decoder = nullptr;
    IWICBitmapFrameDecode* frame = nullptr;
    IWICFormatConverter* converter = nullptr;

    HRESULT hr = CoCreateInstance(CLSID_WICImagingFactory, nullptr, CLSCTX_INPROC_SERVER,
        IID_PPV_ARGS(&factory));
    if (SUCCEEDED(hr)) hr = factory->CreateStream(&stream);
    if (SUCCEEDED(hr)) hr = stream->InitializeFromMemory(const_cast<BYTE*>(asset.data), asset.length);
    if (SUCCEEDED(hr))
        hr = factory->CreateDecoderFromStream(stream, nullptr, WICDecodeMetadataCacheOnDemand, &decoder);
    if (SUCCEEDED(hr)) hr = decoder->GetFrame(0, &frame);
    if (SUCCEEDED(hr)) hr = factory->CreateFormatConverter(&converter);
    if (SUCCEEDED(hr))
        hr = converter->Initialize(frame, GUID_WICPixelFormat32bppBGRA, WICBitmapDitherTypeNone,
            nullptr, 0.0, WICBitmapPaletteTypeMedianCut);

    if (SUCCEEDED(hr))
    {
        UINT w = 0, h = 0;
        if (SUCCEEDED(converter->GetSize(&w, &h)) && w > 0 && h > 0 && w <= 256 && h <= 256)
        {
            out.width = w;
            out.height = h;
            out.bgra.resize((size_t)w * h * 4);
            hr = converter->CopyPixels(nullptr, w * 4, w * 4 * h, out.bgra.data());
            if (FAILED(hr))
            {
                out.bgra.clear();
                out.width = out.height = 0;
            }
        }
        else
        {
            hr = E_FAIL;
        }
    }

    if (converter) converter->Release();
    if (frame) frame->Release();
    if (decoder) decoder->Release();
    if (stream) stream->Release();
    if (factory) factory->Release();
    if (needUninit) CoUninitialize();

    if (FAILED(hr)) LogLine("tile png decode hr=0x%08X size=%u", (unsigned)hr, asset.size);
    return SUCCEEDED(hr);
}

static void ExtendEdgesIntoTransparent(TilePixels& pixels);   // 定义在下面（老路径兜底用）

// 非预乘 BGRA -> 预乘 BGRA。
//   opaqueFallback = true  ：alpha==0 的像素填固定底色（老 SRCCOPY 路径的兜底）
//   opaqueFallback = false ：alpha==0 的像素 RGB 清零 —— AlphaBlend 语义下必须这样，
//                            否则 dst = src + dst*(1-a) 会把透明区背景整体提亮
//   premultiply    = false ：只清透明区 RGB，保留非预乘 alpha（对照实验用）
static void PremultiplyTilePixels(TilePixels& pixels, bool opaqueFallback, bool premultiply = true)
{
    BYTE* px = pixels.bgra.data();
    const size_t count = (size_t)pixels.width * pixels.height;
    BYTE minA = 255, maxA = 0;

    for (size_t i = 0; i < count; ++i)
    {
        BYTE* p = px + i * 4;
        const BYTE a = p[3];
        if (a < minA) minA = a;
        if (a > maxA) maxA = a;
        if (a == 0)
        {
            if (!opaqueFallback) p[0] = p[1] = p[2] = 0;
            continue;
        }
        if (!premultiply) continue;
        p[0] = (BYTE)((p[0] * a + 127) / 255);
        p[1] = (BYTE)((p[1] * a + 127) / 255);
        p[2] = (BYTE)((p[2] * a + 127) / 255);
    }

    // 老路径兜底：透明区的颜色由边缘向外扩散填满（见 ExtendEdgesIntoTransparent），
    // 这样 SRCCOPY 丢掉 alpha 之后也不会出现「卡片套在另一个颜色的方框里」的接缝。
    if (opaqueFallback)
        ExtendEdgesIntoTransparent(pixels);

    LogLine("tile pixels %ux%u alpha=[%u,%u] fallback=%d premul=%d fill=#%02X%02X%02X",
        pixels.width, pixels.height, (unsigned)minA, (unsigned)maxA, (int)opaqueFallback,
        (int)premultiply,
        (unsigned)kTileTransparentFillBgr[2], (unsigned)kTileTransparentFillBgr[1],
        (unsigned)kTileTransparentFillBgr[0]);
}

// 老路径（SRCCOPY，alpha 被丢弃）用：透明区统一填 kTileTransparentFillBgr。
//
// v5 图标是「白脸 + 四角扫描线」的纯白线稿，透明区占绝大多数。这里**不能**再用
// 边缘颜色扩散（v4 卡片时代的做法）：白色图形向外扩散会把整个方块刷成白色，
// 丢弃 alpha 后在锁屏上就是一块刺眼的白板。固定填深色（生成期给定，v5 回落到
// #1A1E24）时，看到的是「深灰底 + 白色图案」，在深色/浅色壁纸上都能用。
static void ExtendEdgesIntoTransparent(TilePixels& pixels)
{
    const UINT w = pixels.width, h = pixels.height;
    if (!w || !h) return;
    BYTE* px = pixels.bgra.data();
    for (size_t i = 0, n = (size_t)w * h; i < n; ++i)
    {
        if (px[i * 4 + 3] != 0) continue;
        px[i * 4 + 0] = kTileTransparentFillBgr[0];
        px[i * 4 + 1] = kTileTransparentFillBgr[1];
        px[i * 4 + 2] = kTileTransparentFillBgr[2];
    }
}

// 老接口：32bpp DIB section（top-down），透明区用边缘扩散色填满。
static HBITMAP CreateLegacyTileBitmap()
{
    const UINT target = TileTargetPixelSize();
    const TilePngAsset& asset = PickTileAsset(target);
    TilePixels pixels;
    if (!DecodeTilePng(asset, pixels)) return nullptr;
    PremultiplyTilePixels(pixels, true);

    BITMAPINFO bmi = {};
    bmi.bmiHeader.biSize = sizeof(BITMAPINFOHEADER);
    bmi.bmiHeader.biWidth = (LONG)pixels.width;
    bmi.bmiHeader.biHeight = -(LONG)pixels.height;   // top-down，省一次翻转
    bmi.bmiHeader.biPlanes = 1;
    bmi.bmiHeader.biBitCount = 32;
    bmi.bmiHeader.biCompression = BI_RGB;
    bmi.bmiHeader.biSizeImage = pixels.width * pixels.height * 4;

    void* bits = nullptr;
    HBITMAP hbmp = CreateDIBSection(nullptr, &bmi, DIB_RGB_COLORS, &bits, nullptr, 0);
    if (hbmp && bits)
    {
        memcpy(bits, pixels.bgra.data(), pixels.bgra.size());
    }
    else if (hbmp)
    {
        DeleteObject(hbmp);
        hbmp = nullptr;
    }

    LogLine("tile(hbmp) dpi=%u target=%u asset=%u hbmp=%p",
        SystemDpi(), target, asset.size, (void*)hbmp);
    return hbmp;
}

// 未公开的 ICredentialProviderCredential3 要的缓冲区内容：
//   BITMAPINFOHEADER + 32bpp 像素，行序自下而上（biHeight 为正），预乘 alpha。
// 这里先拼进缓存，真正交给宿主时再 CoTaskMemAlloc 一份副本 —— 缓冲区所有权
// 转移给 LogonUI（它用 CoTaskMemFree 释放），所以不能把缓存指针直接递出去；
// 而 PNG 解码结果缓存下来，避免它每次重绘都重新解一遍 WIC。
// ------------------------------------------------------------------ tile mode
// 磁贴图标路径的实验开关。改 C:\ProgramData\Absentia\tile-mode.txt 即可，
// 不用重装 DLL（LogonUI 每次锁屏都是新进程，下次锁屏读到新值）：
//
//   png          （默认）把内嵌 PNG 的**原始文件字节**交给宿主。
//                credprovhost!hasKnownImageFormat 认 PNG 魔数（89 50 4E 47），
//                已知格式原样透传、**不加** BMP 文件头；之后由 WIC 解码 PNG。
//                这是唯一可能保留 alpha 的路径（BMP 32bpp BI_RGB 的第 4 字节
//                在 BMP 语义里是保留位，解码端按惯例会当不透明处理）。
//   dib          BITMAPINFOHEADER + 32bpp 预乘像素（自下而上）—— 旧方案
//   dib-topdown  同上，但 biHeight 为负（自上而下）
//   dib-straight 同上，但像素是**非预乘** alpha
//   hbmp-only    GetBitmapBufferValue 返回 E_NOTIMPL（只走老 HBITMAP 路径）
//   buffer-only  GetBitmapValue 返回 E_NOTIMPL（buffer 给 DIB，只给 buffer）
//   png-only     GetBitmapValue 返回 E_NOTIMPL（buffer 给 PNG）——**决定性实验**：
//                只给 PNG 缓冲区时磁贴是什么样，就能判断 tile 到底走哪条路
enum class TileMode { Png, PngOnly, Dib, DibTopDown, DibStraight, HbmpOnly, BufferOnly };

static const char* TileModeName(TileMode m)
{
    switch (m)
    {
    case TileMode::Png:         return "png";
    case TileMode::PngOnly:     return "png-only";
    case TileMode::Dib:         return "dib";
    case TileMode::DibTopDown:  return "dib-topdown";
    case TileMode::DibStraight: return "dib-straight";
    case TileMode::HbmpOnly:    return "hbmp-only";
    case TileMode::BufferOnly:  return "buffer-only";
    }
    return "?";
}

static TileMode ReadTileMode()
{
    char buf[64] = {};
    FILE* f = nullptr;
    if (fopen_s(&f, "C:\\ProgramData\\Absentia\\tile-mode.txt", "r") == 0 && f)
    {
        const size_t n = fread(buf, 1, sizeof(buf) - 1, f);
        fclose(f);
        buf[n] = 0;
        char* s = buf;
        while (*s == ' ' || *s == '\t' || *s == '\r' || *s == '\n') ++s;
        for (char* t = s; *t; ++t)
            if (*t == '\r' || *t == '\n' || *t == ' ' || *t == '\t') { *t = 0; break; }

        if (!strcmp(s, "png-only"))    return TileMode::PngOnly;
        if (!strcmp(s, "dib"))         return TileMode::Dib;
        if (!strcmp(s, "dib-topdown")) return TileMode::DibTopDown;
        if (!strcmp(s, "dib-straight"))return TileMode::DibStraight;
        if (!strcmp(s, "hbmp-only"))   return TileMode::HbmpOnly;
        if (!strcmp(s, "buffer-only")) return TileMode::BufferOnly;
    }
    return TileMode::Png;
}

// 调用栈：宿主里到底是谁在调这些回调（模块+偏移），用于定位绘制链路。
// 只打 6 帧，LogonUI 一次锁屏调几次，日志量可控。
static void LogCallerStack(const char* tag)
{
    void* frames[16] = {};
    const USHORT n = CaptureStackBackTrace(1, 16, frames, nullptr);
    for (USHORT i = 0; i < n && i < 6; ++i)
    {
        HMODULE mod = nullptr;
        if (!GetModuleHandleExW(
                GET_MODULE_HANDLE_EX_FLAG_FROM_ADDRESS | GET_MODULE_HANDLE_EX_FLAG_UNCHANGED_REFCOUNT,
                reinterpret_cast<LPCWSTR>(frames[i]), &mod) || !mod)
            continue;
        wchar_t path[MAX_PATH] = {};
        GetModuleFileNameW(mod, path, MAX_PATH);
        const wchar_t* base = wcsrchr(path, L'\\');
        base = base ? base + 1 : path;
        LogLine("%s frame[%u] %ls+0x%llX", tag, (unsigned)i, base,
            (unsigned long long)((const BYTE*)frames[i] - (const BYTE*)mod));
    }
}

// V3 缓冲区：内嵌 PNG 的原始文件字节（不解码、不预乘 —— 由宿主按 PNG 解码）。
static bool BuildTilePngBytes(std::vector<BYTE>& out)
{
    out.clear();
    const UINT target = TileTargetPixelSize();
    const TilePngAsset& asset = PickTileAsset(target);
    if (!asset.data || asset.length < 8) return false;
    out.assign(asset.data, asset.data + asset.length);
    LogLine("tile(png) dpi=%u target=%u asset=%u bytes=%u magic=%02X%02X%02X%02X",
        SystemDpi(), target, asset.size, (unsigned)asset.length,
        asset.data[0], asset.data[1], asset.data[2], asset.data[3]);
    return true;
}

// V3 缓冲区：BITMAPINFOHEADER + 32bpp 像素（默认自下而上、预乘 alpha）。
static bool BuildTileBufferBytes(std::vector<BYTE>& out, TileMode mode)
{
    out.clear();

    const UINT target = TileTargetPixelSize();
    const TilePngAsset& asset = PickTileAsset(target);
    TilePixels pixels;
    if (!DecodeTilePng(asset, pixels)) return false;

    const bool premultiply = (mode != TileMode::DibStraight);
    PremultiplyTilePixels(pixels, false, premultiply);

    const bool topDown = (mode == TileMode::DibTopDown);
    const DWORD stride = pixels.width * 4;
    const DWORD imageBytes = stride * pixels.height;
    const DWORD total = (DWORD)sizeof(BITMAPINFOHEADER) + imageBytes;

    out.resize(total);
    BITMAPINFOHEADER* header = (BITMAPINFOHEADER*)out.data();
    header->biSize = sizeof(BITMAPINFOHEADER);
    header->biWidth = (LONG)pixels.width;
    header->biHeight = topDown ? -(LONG)pixels.height : (LONG)pixels.height;
    header->biPlanes = 1;
    header->biBitCount = 32;
    header->biCompression = BI_RGB;
    header->biSizeImage = imageBytes;

    BYTE* dst = out.data() + sizeof(BITMAPINFOHEADER);
    for (UINT y = 0; y < pixels.height; ++y)
    {
        const UINT srcRow = topDown ? y : (pixels.height - 1 - y);
        memcpy(dst + (size_t)y * stride,
               pixels.bgra.data() + (size_t)srcRow * stride, stride);
    }

    LogLine("tile(buffer) dpi=%u target=%u asset=%u bytes=%u topdown=%d premul=%d",
        SystemDpi(), target, asset.size, (unsigned)total, (int)topDown, (int)premultiply);
    return true;
}

// 真机排障开关：C:\ProgramData\Absentia\tile-legacy.flag 存在时强制走老接口
// （不用重装 DLL；LogonUI 每次锁屏都是新进程，下次锁屏即生效）。
static bool TileLegacyModeRequested()
{
    return GetFileAttributesW(L"C:\\ProgramData\\Absentia\\tile-legacy.flag")
        != INVALID_FILE_ATTRIBUTES;
}

// 未公开接口声明：放在这里而不是文件头，避免和 SDK 将来正式发布的定义冲突。
struct ICredentialProviderCredential3Absentia : public ICredentialProviderCredential2
{
    virtual HRESULT STDMETHODCALLTYPE GetBitmapBufferValue(
        DWORD dwFieldID, DWORD* pImageBufferSize, BYTE** ppImageBuffer) = 0;
};

// {64A5010E-4363-41F8-9738-19045C20DABC}
static const IID IID_ICredentialProviderCredential3Absentia =
{ 0x64a5010e, 0x4363, 0x41f8, { 0x97, 0x38, 0x19, 0x04, 0x5c, 0x20, 0xda, 0xbc } };

// ------------------------------------------------------------------ Credential
// 继承的是「ICredentialProviderCredential2 + 一个未公开虚函数」的本地声明，
// 这样 LogonUI 对 ICredentialProviderCredential3 做 QueryInterface 时拿到的
// 虚表布局与它期望的一致（Credential3 = Credential2 + GetBitmapBufferValue）。
class CCredential : public ICredentialProviderCredential3Absentia
{
public:
    CCredential() : _cRef(1), _pcpce(nullptr), _unlock(false), _hTileBmp(nullptr), _tileBmpTried(false) {}

    ~CCredential()
    {
        // 磁贴图标位图归本对象所有（LogonUI 只借用、不负责释放），随对象销毁
        if (_hTileBmp)
        {
            DeleteObject(_hTileBmp);
            _hTileBmp = nullptr;
        }
    }

    IFACEMETHODIMP QueryInterface(REFIID riid, void** ppv) override
    {
        if (!ppv) return E_INVALIDARG;
        *ppv = nullptr;
        try
        {
            if (riid == IID_IUnknown || riid == IID_ICredentialProviderCredential || riid == IID_ICredentialProviderCredential2)
            {
                *ppv = static_cast<ICredentialProviderCredential2*>(this);
                AddRef();
                return S_OK;
            }
            // 未公开的 V3：查到了就走 GetBitmapBufferValue（alpha 能保留）
            if (riid == IID_ICredentialProviderCredential3Absentia)
            {
                *ppv = static_cast<ICredentialProviderCredential3Absentia*>(this);
                AddRef();
                return S_OK;
            }
            return E_NOINTERFACE;
        }
        catch (...)
        {
            LogLine("CCredential::QueryInterface 异常");
            *ppv = nullptr;
            return E_NOINTERFACE;
        }
    }

    IFACEMETHODIMP_(ULONG) AddRef() override { return InterlockedIncrement(&_cRef); }

    IFACEMETHODIMP_(ULONG) Release() override
    {
        const ULONG c = InterlockedDecrement(&_cRef);
        if (c == 0) delete this;
        return c;
    }

    IFACEMETHODIMP Advise(ICredentialProviderCredentialEvents* pcpce) override
    {
        try
        {
            // 先 AddRef 再 Release 旧的：重复 Advise 时不泄漏、也不留悬空指针
            if (pcpce) pcpce->AddRef();
            if (_pcpce) _pcpce->Release();
            _pcpce = pcpce;
            return S_OK;
        }
        catch (...)
        {
            LogLine("CCredential::Advise 异常");
            return S_OK;
        }
    }

    IFACEMETHODIMP UnAdvise() override
    {
        try
        {
            if (_pcpce) { _pcpce->Release(); _pcpce = nullptr; }
            return S_OK;
        }
        catch (...)
        {
            LogLine("CCredential::UnAdvise 异常");
            _pcpce = nullptr;
            return S_OK;
        }
    }

    IFACEMETHODIMP SetSelected(BOOL* pbAutoLogon) override
    {
        // 先写安全默认值：异常时它也不会留下 TRUE（绝不意外自动提交）。
        if (pbAutoLogon) *pbAutoLogon = FALSE;
        try
        {
            // 关键：只有「主人在场（fresh present，读内存快照 0 IO）」且「确实封装过密码」
            // 时才自动提交。否则磁贴会被我们独占，用户连密码/PIN 都输不了。
            const bool sealedOk = HasSealedPassword();
            const bool canAuto = sealedOk && SnapshotPresentFresh();
            if (pbAutoLogon) *pbAutoLogon = canAuto ? TRUE : FALSE;
            LogLine("SetSelected autoLogon=%d (sealed=%d)", (int)canAuto, (int)sealedOk);
            return S_OK;
        }
        catch (...)
        {
            LogLine("SetSelected 异常 -> 不自动提交");
            if (pbAutoLogon) *pbAutoLogon = FALSE;
            return S_OK;
        }
    }

    IFACEMETHODIMP SetDeselected() override { return S_OK; }

    IFACEMETHODIMP GetFieldState(DWORD dwFieldID, CREDENTIAL_PROVIDER_FIELD_STATE* pcpfs,
        CREDENTIAL_PROVIDER_FIELD_INTERACTIVE_STATE* pcpfis) override
    {
        if (dwFieldID >= FI_COUNT || !pcpfs || !pcpfis) return E_INVALIDARG;
        *pcpfs = CPFS_DISPLAY_IN_SELECTED_TILE;
        *pcpfis = CPFIS_NONE;
        try
        {
            switch (dwFieldID)
            {
            // 主标题：未选中磁贴（tile view）上也要显示，否则只有图标没有名字
            case FI_USERNAME: *pcpfs = CPFS_DISPLAY_IN_BOTH; break;
            // 副标题：只在展开后的详细视图里显示，避免 tile view 一行挤两个字
            case FI_STATUS: *pcpfs = CPFS_DISPLAY_IN_SELECTED_TILE; break;
            case FI_SUBMIT: *pcpfs = CPFS_DISPLAY_IN_BOTH; break;
            // 图标必须在「未选中磁贴」上也可见，否则锁屏上仍是一块空白磁贴，
            // 所以用 CPFS_DISPLAY_IN_BOTH 而不是 IN_SELECTED_TILE。
            case FI_TILE_IMAGE: *pcpfs = CPFS_DISPLAY_IN_BOTH; break;
            default:        *pcpfs = CPFS_DISPLAY_IN_SELECTED_TILE; break;
            }
            return S_OK;
        }
        catch (...)
        {
            LogLine("CCredential::GetFieldState 异常");
            *pcpfs = CPFS_DISPLAY_IN_SELECTED_TILE;
            *pcpfis = CPFIS_NONE;
            return E_FAIL;
        }
    }

    void SetUserSid(PCWSTR sid)
    {
        _userSid = sid ? sid : L"";
    }

    void SetUnlock(bool unlock) { _unlock = unlock; }

    IFACEMETHODIMP GetStringValue(DWORD dwFieldID, PWSTR* ppsz) override
    {
        if (!ppsz) return E_INVALIDARG;
        *ppsz = nullptr;
        try
        {
            switch (dwFieldID)
            {
            case FI_USERNAME: return DuplicateString(L"Absentia 人脸解锁", ppsz);
            case FI_STATUS:   return DuplicateString(L"检测到主人后自动解锁", ppsz);
            default: *ppsz = nullptr; return E_INVALIDARG;
            }
        }
        catch (...)
        {
            LogLine("CCredential::GetStringValue 异常");
            *ppsz = nullptr;
            return E_FAIL;
        }
    }

    // 老接口（有文档）：HBITMAP。LogonUI 用它绘制时 alpha 不参与合成，
    // 透明区会连同 RGB 一起贴出来，所以位图里 alpha==0 的像素特意填了 #1A1E24。
    IFACEMETHODIMP GetBitmapValue(DWORD dwFieldID, HBITMAP* phbmp) override
    {
        if (!phbmp) return E_INVALIDARG;
        *phbmp = nullptr;
        if (dwFieldID != FI_TILE_IMAGE) return E_INVALIDARG;
        try
        {
            const TileMode mode = ReadTileMode();
            LogCallerStack("hbmp-caller");

            // 对照实验：只给 buffer，看老 HBITMAP 路径是不是把 alpha 丢掉的元凶
            if (mode == TileMode::BufferOnly || mode == TileMode::PngOnly)
            {
                LogLine("GetBitmapValue: mode=%s -> E_NOTIMPL", TileModeName(mode));
                return E_NOTIMPL;
            }

            // 懒创建 + 缓存：LogonUI 在一次磁贴生命周期里可能反复调这里，
            // 每次都新建位图既泄漏又闪烁。
            if (!_hTileBmp && !_tileBmpTried)
            {
                _tileBmpTried = true;
                _hTileBmp = CreateLegacyTileBitmap();
            }

            *phbmp = _hTileBmp;
            return _hTileBmp ? S_OK : E_FAIL;
        }
        catch (...)
        {
            LogLine("GetBitmapValue 异常 -> 不提供位图");
            *phbmp = nullptr;
            return E_FAIL;
        }
    }

    // 未公开接口 ICredentialProviderCredential3：直接交 BITMAPINFOHEADER + 预乘
    // alpha 的 32bpp 像素。这条路径 alpha 会被合成，锁屏上才是真透明。
    // 返回失败码时 LogonUI 会自己回退到上面的 GetBitmapValue。
    IFACEMETHODIMP GetBitmapBufferValue(DWORD dwFieldID, DWORD* pImageBufferSize,
        BYTE** ppImageBuffer) override
    {
        if (!pImageBufferSize || !ppImageBuffer) return E_INVALIDARG;
        *pImageBufferSize = 0;
        *ppImageBuffer = nullptr;
        if (dwFieldID != FI_TILE_IMAGE) return E_NOTIMPL;
        try
        {
            const TileMode mode = ReadTileMode();
            LogCallerStack("buffer-caller");

            if (mode == TileMode::HbmpOnly || TileLegacyModeRequested())
            {
                LogLine("GetBitmapBufferValue: mode=%s -> 回退 GetBitmapValue", TileModeName(mode));
                return E_NOTIMPL;
            }

            // 懒构建 + 缓存（模式变化时重建），每次调用只做一次 CoTaskMemAlloc + memcpy
            if (!_tileBufferTried || _tileBufferMode != (int)mode)
            {
                _tileBufferTried = true;
                _tileBufferMode = (int)mode;
                const bool pngMode = (mode == TileMode::Png || mode == TileMode::PngOnly);
                const bool ok = pngMode
                    ? BuildTilePngBytes(_tileBufferBytes)
                    : BuildTileBufferBytes(_tileBufferBytes, mode);
                if (!ok) _tileBufferBytes.clear();
            }
            if (_tileBufferBytes.empty()) return E_FAIL;

            const DWORD total = (DWORD)_tileBufferBytes.size();
            BYTE* buffer = (BYTE*)CoTaskMemAlloc(total);
            if (!buffer) return E_OUTOFMEMORY;
            memcpy(buffer, _tileBufferBytes.data(), total);

            *pImageBufferSize = total;
            *ppImageBuffer = buffer;
            LogLine("GetBitmapBufferValue ok mode=%s bytes=%u", TileModeName(mode), (unsigned)total);
            return S_OK;
        }
        catch (...)
        {
            LogLine("GetBitmapBufferValue 异常 -> E_FAIL");
            *pImageBufferSize = 0;
            *ppImageBuffer = nullptr;
            return E_FAIL;
        }
    }

    IFACEMETHODIMP GetCheckboxValue(DWORD, BOOL* pbChecked, PWSTR* ppszLabel) override
    {
        if (pbChecked) *pbChecked = FALSE;
        if (ppszLabel) *ppszLabel = nullptr;
        try { return E_NOTIMPL; }
        catch (...) { LogLine("CCredential::GetCheckboxValue 异常"); return E_NOTIMPL; }
    }

    IFACEMETHODIMP GetSubmitButtonValue(DWORD dwFieldID, DWORD* pdwAdjacentTo) override
    {
        if (!pdwAdjacentTo) return E_INVALIDARG;
        *pdwAdjacentTo = FI_SUBMIT;
        try
        {
            *pdwAdjacentTo = (dwFieldID == FI_SUBMIT) ? FI_STATUS : FI_SUBMIT;
            return S_OK;
        }
        catch (...)
        {
            LogLine("CCredential::GetSubmitButtonValue 异常");
            return E_FAIL;
        }
    }

    IFACEMETHODIMP GetComboBoxValueCount(DWORD, DWORD* pcItems, DWORD* pdwSelectedItem) override
    {
        if (pcItems) *pcItems = 0;
        if (pdwSelectedItem) *pdwSelectedItem = 0;
        try { return E_NOTIMPL; }
        catch (...) { LogLine("CCredential::GetComboBoxValueCount 异常"); return E_NOTIMPL; }
    }

    IFACEMETHODIMP GetComboBoxValueAt(DWORD, DWORD, PWSTR* ppszItem) override
    {
        if (ppszItem) *ppszItem = nullptr;
        try { return E_NOTIMPL; }
        catch (...) { LogLine("CCredential::GetComboBoxValueAt 异常"); return E_NOTIMPL; }
    }

    IFACEMETHODIMP SetStringValue(DWORD, LPCWSTR) override { return E_NOTIMPL; }
    IFACEMETHODIMP SetCheckboxValue(DWORD, BOOL) override { return E_NOTIMPL; }
    IFACEMETHODIMP SetComboBoxSelectedValue(DWORD, DWORD) override { return E_NOTIMPL; }
    IFACEMETHODIMP CommandLinkClicked(DWORD) override { return E_NOTIMPL; }

    IFACEMETHODIMP GetSerialization(CREDENTIAL_PROVIDER_GET_SERIALIZATION_RESPONSE* pcpgsr,
        CREDENTIAL_PROVIDER_CREDENTIAL_SERIALIZATION* pcpcs,
        PWSTR* ppszOptionalStatusText,
        CREDENTIAL_PROVIDER_STATUS_ICON* pcpsiOptionalStatusIcon) override
    {
        if (!pcpgsr || !pcpcs) return E_INVALIDARG;
        ZeroMemory(pcpcs, sizeof(*pcpcs));
        *pcpgsr = CPGSR_NO_CREDENTIAL_NOT_FINISHED;
        if (pcpsiOptionalStatusIcon) *pcpsiOptionalStatusIcon = CPSI_NONE;
        bool barrierPrepared = false;
        try
        {
            // 提交前做一次有界刷新（≤120ms）拿最新状态；之后 WaitForOverlayShown 只读内存快照。
            const SupervisorSnapshot reply = RefreshSupervisorSnapshot();
            const ULONGLONG now = GetTickCount64();
            LogLine("GetSerialization state=%s age=%lld(has=%d) shownAge=%lld(has=%d) fresh=%d",
                reply.state, reply.ageMs, (int)reply.hasAgeField,
                reply.shownAgeMs, (int)reply.hasShownField,
                (int)IsFreshPresent(reply, now));

            if (reply.hasAppAliveField && !reply.appAlive)
            {
                LogLine("GetSerialization app not alive -> 不提交凭据");
                if (ppszOptionalStatusText) DuplicateString(L"Absentia 主程序未运行，请使用密码登录", ppszOptionalStatusText);
                return S_OK;
            }

            std::wstring domain, user;
            if (!SplitAccount(_userSid.c_str(), domain, user))
            {
                LogLine("account lookup failed for sid=%ls", _userSid.c_str());
                if (ppszOptionalStatusText) DuplicateString(L"无法确定账户，请使用密码登录", ppszOptionalStatusText);
                return S_OK;
            }

            // 过期 present 视作 offline：App 崩了 / 心跳停了之后绝不再自动提交密码。
            if (!IsFreshPresent(reply, GetTickCount64()))
            {
                if (ppszOptionalStatusText) DuplicateString(L"未检测到主人，请正对摄像头或使用密码登录", ppszOptionalStatusText);
                return S_OK;
            }

            // 主人在场还不够：等 overlay 真的把「检测到主人」画到屏幕上（超时兜底）。
            // 这一步是「UI 没更新就解锁」的修复点；失败（人走了）就什么都不提交。
            if (!WaitForOverlayShown(reply))
            {
                if (ppszOptionalStatusText) DuplicateString(L"未检测到主人，请正对摄像头或使用密码登录", ppszOptionalStatusText);
                return S_OK;
            }

            // UI 已经画完还不够：必须先确认 Overlay 的点击管线已经静默。
            // 这是「锁屏瞬间抬头，HidPoke 最后一击落到桌面」的修复点。
            if (!WaitForInputQuiescence())
            {
                // barrier 没拿到 READY 时，服务可能已经把 gate 关上了；主动撤销，
                // 避免一次失败把锁屏留在「永远不许点击」的状态。
                AbortInputQuiescence();
                if (ppszOptionalStatusText) DuplicateString(L"锁屏输入尚未就绪，请稍候或使用密码登录", ppszOptionalStatusText);
                return S_OK;
            }
            barrierPrepared = true;

            std::wstring password;
            if (!DecryptPassword(password))
            {
                AbortInputQuiescence();
                barrierPrepared = false;
                if (ppszOptionalStatusText) DuplicateString(L"无法读取保存的凭据，请使用密码登录", ppszOptionalStatusText);
                return S_OK;
            }

            // 解密期间主程序可能已经退出（barrier 关住的是点击，不是 App 生命）。
            // 提交前再向 Supervisor 复核一次：离线就立刻撤销 barrier，绝不继续自动登录。
            const SupervisorSnapshot confirm = RefreshSupervisorSnapshot();
            if (!IsFreshPresent(confirm, GetTickCount64()))
            {
                SecureZeroMemory(password.data(), password.size() * sizeof(WCHAR));
                AbortInputQuiescence();
                barrierPrepared = false;
                LogLine("GetSerialization app/present confirm failed -> 撤销 barrier，不提交凭据");
                if (ppszOptionalStatusText) DuplicateString(L"Absentia 主程序未运行，请使用密码登录", ppszOptionalStatusText);
                return S_OK;
            }

            // 本地账户用 "." 表示本机；LookupAccountSid 返回的计算机名在 KERB_INTERACTIVE_LOGON 里可能被当作域
            const std::wstring logonDomain = L".";
            const HRESULT hr = BuildCredPackSerialization(domain, user, password, pcpcs);
            SecureZeroMemory(password.data(), password.size() * sizeof(WCHAR));

            if (SUCCEEDED(hr))
            {
                *pcpgsr = CPGSR_RETURN_CREDENTIAL_FINISHED;
                LogLine("serialization built for %ls\\%ls (%u bytes)", domain.c_str(), user.c_str(), pcpcs->cbSerialization);
            }
            else
            {
                // 构造失败：撤销 barrier，锁屏继续可点击（present 仍在场时服务会保持关闸）
                AbortInputQuiescence();
                barrierPrepared = false;
            }
            return S_OK;
        }
        catch (...)
        {
            if (barrierPrepared)
                AbortInputQuiescence();
            // 任何异常都不提交凭据：回调 S_OK + NO_CREDENTIAL_NOT_FINISHED，
            // 让 LogonUI 继续显示密码/PIN 磁贴（也不设 pbAutoLogon）。
            LogLine("GetSerialization 未处理异常 -> 不提交凭据");
            if (pcpcs->rgbSerialization)
            {
                CoTaskMemFree(pcpcs->rgbSerialization);
                ZeroMemory(pcpcs, sizeof(*pcpcs));
            }
            *pcpgsr = CPGSR_NO_CREDENTIAL_NOT_FINISHED;
            if (pcpsiOptionalStatusIcon) *pcpsiOptionalStatusIcon = CPSI_NONE;
            return S_OK;
        }
    }

    IFACEMETHODIMP ReportResult(NTSTATUS ntsStatus, NTSTATUS ntsSubstatus,
        PWSTR*, CREDENTIAL_PROVIDER_STATUS_ICON*) override
    {
        try
        {
            LogLine("ReportResult status=0x%08X substatus=0x%08X", (unsigned)ntsStatus, (unsigned)ntsSubstatus);
            // 自动提交失败（密码过期 / 账户限制 / LogonUI 拒绝）：撤销解锁 barrier，
            // 让锁屏重新允许 Overlay 点击/显示；否则 gate 会一直停在 UnlockBarrier。
            if (ntsStatus != 0)
                AbortInputQuiescence();
        }
        catch (...)
        {
        }
        return S_OK;
    }

    IFACEMETHODIMP GetUserSid(PWSTR* ppszSid) override
    {
        if (!ppszSid) return E_INVALIDARG;
        *ppszSid = nullptr;
        try
        {
            return DuplicateString(_userSid.c_str(), ppszSid);
        }
        catch (...)
        {
            LogLine("CCredential::GetUserSid 异常");
            *ppszSid = nullptr;
            return E_FAIL;
        }
    }

private:
    LONG _cRef;
    ICredentialProviderCredentialEvents* _pcpce;
    std::wstring _userSid;
    bool _unlock;
    HBITMAP _hTileBmp;              // 懒创建的老接口位图，析构时 DeleteObject
    bool _tileBmpTried;             // 解码失败后不再重试，避免每次调用都撞 WIC
    std::vector<BYTE> _tileBufferBytes;  // V3 缓冲区模板（PNG 字节 / BITMAPINFOHEADER + 像素）
    bool _tileBufferTried = false;       // 同上，构建失败不重试
    int _tileBufferMode = -1;            // 构建时的 TileMode（模式变化要重建）
};

// ---------------------------------------------------------------- watcher
// watcher 线程的存活上下文：不捕获 CProvider*。
// UnAdvise 等待线程退出有上限；超时就 detach，此时线程只能碰这个 shared_ptr 里的
// 事件 + 自己 AddRef 的 events 接口，绝不能碰可能已经销毁的 provider。
struct WatchCtx
{
    HANDLE stopEvent = nullptr;
    ICredentialProviderEvents* events = nullptr;
    UINT_PTR context = 0;

    ~WatchCtx()
    {
        if (events) events->Release();
        if (stopEvent) CloseHandle(stopEvent);
    }
};

static const DWORD kWatchPollMs = 500;
static const DWORD kWatchJoinTimeoutMs = 500;

static bool ShouldRefreshCredentials(const std::string& s)
{
    // present：LogonUI 会重新问 GetCredentialCount，自动选中/自动提交；
    // app-offline：主程序没了，要重新枚举让 Absentia 凭据消失，回退到系统密码。
    return s == "present" || s == "app-offline";
}

static void WatchLoop(std::shared_ptr<WatchCtx> ctx)
{
    try
    {
        std::string last = EffectiveSupervisorState(RefreshSupervisorSnapshot(), GetTickCount64());

        // 锁屏瞬间若状态已经是 present / app-offline，直接通知一次，别等状态变化
        if (ShouldRefreshCredentials(last) && ctx->events)
        {
            LogLine("initial state %s, notify CredentialsChanged", last.c_str());
            ctx->events->CredentialsChanged(ctx->context);
        }

        for (;;)
        {
            const DWORD w = WaitForSingleObject(ctx->stopEvent, kWatchPollMs);
            if (w == WAIT_OBJECT_0) break;      // StopWatch 用事件唤醒，不再等满 500ms
            if (w != WAIT_TIMEOUT) break;

            const std::string now = EffectiveSupervisorState(RefreshSupervisorSnapshot(), GetTickCount64());
            if (now != last)
            {
                LogLine("supervisor state %s -> %s", last.c_str(), now.c_str());
                const bool leavingAppOffline = (last == "app-offline" && now != "app-offline");
                last = now;
                if (WaitForSingleObject(ctx->stopEvent, 0) == WAIT_OBJECT_0) break;
                if ((ShouldRefreshCredentials(now) || leavingAppOffline) && ctx->events)
                {
                    LogLine("notify CredentialsChanged");
                    ctx->events->CredentialsChanged(ctx->context);
                }
            }
        }
    }
    catch (...)
    {
        LogLine("watcher 线程异常，已退出");
    }
    LogLine("watcher thread exit");
}

// ------------------------------------------------------------------- Provider
class CProvider : public ICredentialProvider, public ICredentialProviderSetUserArray
{
public:
    CProvider() : _cRef(1), _pcpe(nullptr), _upAdviseContext(0) {}
    ~CProvider() { StopWatch(); }

    IFACEMETHODIMP QueryInterface(REFIID riid, void** ppv) override
    {
        if (!ppv) return E_INVALIDARG;
        *ppv = nullptr;
        try
        {
            if (riid == IID_IUnknown || riid == IID_ICredentialProvider)
            {
                *ppv = static_cast<ICredentialProvider*>(this);
                AddRef();
                return S_OK;
            }
            if (riid == IID_ICredentialProviderSetUserArray)
            {
                *ppv = static_cast<ICredentialProviderSetUserArray*>(this);
                AddRef();
                return S_OK;
            }
            return E_NOINTERFACE;
        }
        catch (...)
        {
            LogLine("CProvider::QueryInterface 异常");
            *ppv = nullptr;
            return E_NOINTERFACE;
        }
    }

    IFACEMETHODIMP_(ULONG) AddRef() override { return InterlockedIncrement(&_cRef); }

    IFACEMETHODIMP_(ULONG) Release() override
    {
        const ULONG c = InterlockedDecrement(&_cRef);
        if (c == 0) delete this;
        return c;
    }

    IFACEMETHODIMP SetUsageScenario(CREDENTIAL_PROVIDER_USAGE_SCENARIO cpus, DWORD) override
    {
        try
        {
            LogLine("SetUsageScenario=%d", (int)cpus);
            _cpus = cpus;
            // LSA IAT hook 默认关闭：只有诊断环境变量 ABSENTIA_CP_LSA_HOOK=1 才安装。
            // 这是为了不让我们自己的诊断代码成为所有登录方式的单点（fail-open）。
            if (LsaHookDiagnosticEnabled()) InstallLsaHook();
            return (cpus == CPUS_LOGON || cpus == CPUS_UNLOCK_WORKSTATION) ? S_OK : E_NOTIMPL;
        }
        catch (...)
        {
            LogLine("SetUsageScenario 异常");
            return E_NOTIMPL;
        }
    }

    IFACEMETHODIMP SetSerialization(const CREDENTIAL_PROVIDER_CREDENTIAL_SERIALIZATION*) override
    {
        try { return E_NOTIMPL; }
        catch (...) { LogLine("CProvider::SetSerialization 异常"); return E_NOTIMPL; }
    }

    IFACEMETHODIMP Advise(ICredentialProviderEvents* pcpe, UINT_PTR upAdviseContext) override
    {
        try
        {
            StopWatch();   // 先停掉可能还在用旧 _pcpe 的 watcher
            if (_pcpe) { _pcpe->Release(); _pcpe = nullptr; }
            if (pcpe) pcpe->AddRef();
            _pcpe = pcpe;
            _upAdviseContext = upAdviseContext;
            StartWatch();
            return S_OK;
        }
        catch (...)
        {
            LogLine("CProvider::Advise 异常");
            return S_OK;
        }
    }

    IFACEMETHODIMP UnAdvise() override
    {
        try
        {
            StopWatch();   // 有上限（事件唤醒 + 500ms 上限），不会卡死 LogonUI 的 UI 线程
            if (_pcpe) { _pcpe->Release(); _pcpe = nullptr; }
            return S_OK;
        }
        catch (...)
        {
            LogLine("CProvider::UnAdvise 异常");
            return S_OK;
        }
    }

    IFACEMETHODIMP GetFieldDescriptorCount(DWORD* pdwCount) override
    {
        if (!pdwCount) return E_INVALIDARG;
        *pdwCount = 0;
        try
        {
            *pdwCount = FI_COUNT;
            return S_OK;
        }
        catch (...)
        {
            LogLine("GetFieldDescriptorCount 异常 -> 0 个字段");
            *pdwCount = 0;
            return E_FAIL;
        }
    }

    IFACEMETHODIMP GetFieldDescriptorAt(DWORD dwIndex, CREDENTIAL_PROVIDER_FIELD_DESCRIPTOR** ppcpfd) override
    {
        if (!ppcpfd || dwIndex >= FI_COUNT) return E_INVALIDARG;
        *ppcpfd = nullptr;
        CREDENTIAL_PROVIDER_FIELD_DESCRIPTOR* p = nullptr;
        try
        {
            p = (CREDENTIAL_PROVIDER_FIELD_DESCRIPTOR*)CoTaskMemAlloc(sizeof(CREDENTIAL_PROVIDER_FIELD_DESCRIPTOR));
            if (!p) return E_OUTOFMEMORY;
            ZeroMemory(p, sizeof(*p));
            *p = g_fieldDescriptors[dwIndex];
            p->pszLabel = nullptr;
            if (g_fieldDescriptors[dwIndex].pszLabel)
            {
                const HRESULT hr = DuplicateString(g_fieldDescriptors[dwIndex].pszLabel, &p->pszLabel);
                if (FAILED(hr))
                {
                    CoTaskMemFree(p);
                    return hr;
                }
            }
            *ppcpfd = p;
            return S_OK;
        }
        catch (...)
        {
            LogLine("GetFieldDescriptorAt 异常");
            if (p)
            {
                if (p->pszLabel) CoTaskMemFree(p->pszLabel);
                CoTaskMemFree(p);
            }
            *ppcpfd = nullptr;
            return E_FAIL;
        }
    }

    IFACEMETHODIMP GetCredentialCount(DWORD* pdwCount, DWORD* pdwDefault, BOOL* pbAutoLogonWithDefault) override
    {
        if (!pdwCount || !pdwDefault || !pbAutoLogonWithDefault) return E_INVALIDARG;
        // 先写安全默认值：异常时 0 条凭据（不显示我们的磁贴，密码/PIN 磁贴仍在）。
        *pdwCount = 0;
        *pdwDefault = 0;
        *pbAutoLogonWithDefault = FALSE;
        try
        {
            LogLine("GetCredentialCount called");
            const SupervisorSnapshot snap = LoadSupervisorSnapshot();

            // 主程序已退出：从登录界面撤掉 Absentia 凭据（0 条），LogonUI 只剩系统密码/PIN。
            // 这是 DLL 形态下能做到的「CP 退出」：不再提供任何凭据、也不再自动提交。
            if (snap.hasAppAliveField && !snap.appAlive)
            {
                LogLine("GetCredentialCount app not alive -> 0 credentials");
                return S_OK;
            }

            *pdwCount = 1;

            // 只在「已封装密码 + 主人在场（fresh present，读内存快照 0 IO）」时把自己
            // 设为默认并自动提交。其他情况（没配密码 / 人不在 / 状态过期）必须把默认
            // 磁贴让给系统密码/PIN，否则锁屏界面会被我们独占到无法用密码登录。
            //
            // 这里**不等 overlay 的渲染确认**：渲染确认的等待放在 GetSerialization
            // （真正提交那一刻），否则「谁当默认磁贴」会卡在等确认上。
            const bool autoLogon = HasSealedPassword() && IsFreshPresent(snap, GetTickCount64());
            *pbAutoLogonWithDefault = autoLogon ? TRUE : FALSE;
            LogLine("GetCredentialCount autoLogonWithDefault=%d", (int)autoLogon);
            return S_OK;
        }
        catch (...)
        {
            LogLine("GetCredentialCount 异常 -> 0 条凭据（不显示 Absentia 磁贴）");
            *pdwCount = 0;
            *pdwDefault = 0;
            *pbAutoLogonWithDefault = FALSE;
            return S_OK;
        }
    }

    IFACEMETHODIMP GetCredentialAt(DWORD dwIndex, ICredentialProviderCredential** ppcpc) override
    {
        if (!ppcpc || dwIndex != 0) return E_INVALIDARG;
        *ppcpc = nullptr;
        CCredential* cred = nullptr;
        try
        {
            cred = new (std::nothrow) CCredential();
            if (!cred) return E_OUTOFMEMORY;
            cred->SetUserSid(_userSid.c_str());
            cred->SetUnlock(_cpus == CPUS_UNLOCK_WORKSTATION);
            *ppcpc = static_cast<ICredentialProviderCredential*>(cred);
            return S_OK;
        }
        catch (...)
        {
            LogLine("GetCredentialAt 异常");
            if (cred) cred->Release();
            *ppcpc = nullptr;
            return E_FAIL;
        }
    }

    // ICredentialProviderSetUserArray
    IFACEMETHODIMP SetUserArray(ICredentialProviderUserArray* users) override
    {
        try
        {
            _userSid.clear();
            if (users)
            {
                DWORD count = 0;
                if (SUCCEEDED(users->GetCount(&count)) && count > 0)
                {
                    ICredentialProviderUser* user = nullptr;
                    if (SUCCEEDED(users->GetAt(0, &user)) && user)
                    {
                        PWSTR sid = nullptr;
                        if (SUCCEEDED(user->GetSid(&sid)) && sid)
                        {
                            _userSid = sid;
                            CoTaskMemFree(sid);
                        }
                        user->Release();
                    }
                }
            }
            g_currentUserSid = _userSid;
            LogLine("SetUserArray sid=%ls", _userSid.c_str());
            return S_OK;
        }
        catch (...)
        {
            LogLine("SetUserArray 异常");
            return S_OK;
        }
    }

private:
    void StartWatch()
    {
        try
        {
            StopWatch();   // 重复 Advise 时先停旧线程：对 joinable 的 std::thread 赋值会 std::terminate

            auto ctx = std::make_shared<WatchCtx>();
            ctx->stopEvent = CreateEventW(nullptr, TRUE, FALSE, nullptr);
            if (!ctx->stopEvent)
            {
                LogLine("StartWatch: CreateEventW 失败，不启动 watcher");
                return;
            }
            ctx->events = _pcpe;
            if (ctx->events) ctx->events->AddRef();
            ctx->context = _upAdviseContext;

            _watchCtx = ctx;   // 先保住引用，再起线程
            _watch = std::thread([ctx]() { WatchLoop(ctx); });
        }
        catch (...)
        {
            LogLine("StartWatch 异常 -> 不启动 watcher");
        }
    }

    void StopWatch()
    {
        try
        {
            std::shared_ptr<WatchCtx> ctx = _watchCtx;
            if (ctx && ctx->stopEvent) SetEvent(ctx->stopEvent);

            if (_watch.joinable())
            {
                // join 必须有上限：UnAdvise 跑在 LogonUI 的 UI 线程上，不能被 watcher 拖死。
                // 事件已置位，watcher 的 WaitForSingleObject(500) 会立刻醒；正常情况下几毫秒退出。
                // 等不到就 detach：线程只持有 WatchCtx 的 shared_ptr（含 events 的 AddRef），
                // 不会再碰 this —— 所以即使 provider 已经析构也安全。
                const HANDLE h = (HANDLE)_watch.native_handle();
                const DWORD w = WaitForSingleObject(h, kWatchJoinTimeoutMs);
                if (w == WAIT_OBJECT_0)
                {
                    _watch.join();
                }
                else
                {
                    LogLine("StopWatch: watcher 线程 %lums 内未退出(wait=%lu)，detach 不再等",
                        (unsigned long)kWatchJoinTimeoutMs, (unsigned long)w);
                    _watch.detach();
                }
            }
            _watchCtx.reset();
        }
        catch (...)
        {
            LogLine("StopWatch 异常（已忽略）");
        }
    }

    LONG _cRef;
    ICredentialProviderEvents* _pcpe;
    UINT_PTR _upAdviseContext;
    std::wstring _userSid;
    CREDENTIAL_PROVIDER_USAGE_SCENARIO _cpus = CPUS_INVALID;
    std::thread _watch;
    std::shared_ptr<WatchCtx> _watchCtx;
};

// --------------------------------------------------------------- class factory
class CClassFactory : public IClassFactory
{
public:
    CClassFactory() : _cRef(1) {}

    IFACEMETHODIMP QueryInterface(REFIID riid, void** ppv) override
    {
        if (!ppv) return E_INVALIDARG;
        *ppv = nullptr;
        try
        {
            if (riid == IID_IUnknown || riid == IID_IClassFactory)
            {
                *ppv = static_cast<IClassFactory*>(this);
                AddRef();
                return S_OK;
            }
            return E_NOINTERFACE;
        }
        catch (...)
        {
            LogLine("CClassFactory::QueryInterface 异常");
            *ppv = nullptr;
            return E_NOINTERFACE;
        }
    }

    IFACEMETHODIMP_(ULONG) AddRef() override { return InterlockedIncrement(&_cRef); }

    IFACEMETHODIMP_(ULONG) Release() override
    {
        const ULONG c = InterlockedDecrement(&_cRef);
        if (c == 0) delete this;
        return c;
    }

    IFACEMETHODIMP CreateInstance(IUnknown* punkOuter, REFIID riid, void** ppv) override
    {
        if (!ppv) return E_INVALIDARG;
        *ppv = nullptr;
        CProvider* provider = nullptr;
        try
        {
            if (punkOuter) return CLASS_E_NOAGGREGATION;
            provider = new (std::nothrow) CProvider();
            if (!provider) return E_OUTOFMEMORY;
            const HRESULT hr = provider->QueryInterface(riid, ppv);
            CProvider* releaseMe = provider;
            provider = nullptr;          // 先清指针再 Release，避免 catch 里二次 Release
            releaseMe->Release();
            return hr;
        }
        catch (...)
        {
            LogLine("CreateInstance 异常");
            if (provider) provider->Release();
            *ppv = nullptr;
            return E_FAIL;
        }
    }

    IFACEMETHODIMP LockServer(BOOL) override
    {
        try { return S_OK; }
        catch (...) { LogLine("CreateInstance::LockServer 异常"); return S_OK; }
    }

private:
    LONG _cRef;
};

STDAPI DllGetClassObject(REFCLSID rclsid, REFIID riid, void** ppv)
{
    if (!ppv) return E_INVALIDARG;
    *ppv = nullptr;
    CClassFactory* factory = nullptr;
    try
    {
        LogLine("DllGetClassObject called");

        if (!IsEqualCLSID(rclsid, CLSID_AbsentiaProvider))
            return CLASS_E_CLASSNOTAVAILABLE;

        factory = new (std::nothrow) CClassFactory();
        if (!factory) return E_OUTOFMEMORY;
        const HRESULT hr = factory->QueryInterface(riid, ppv);
        CClassFactory* releaseMe = factory;
        factory = nullptr;
        releaseMe->Release();
        return hr;
    }
    catch (...)
    {
        LogLine("DllGetClassObject 异常");
        if (factory) factory->Release();
        *ppv = nullptr;
        return E_FAIL;
    }
}

STDAPI DllCanUnloadNow() { return S_OK; }

BOOL APIENTRY DllMain(HMODULE, DWORD, LPVOID) { return TRUE; }
