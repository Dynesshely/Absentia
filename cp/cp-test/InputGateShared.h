// InputGateShared.h —— 锁屏「输入许可（lease）」共享页
//
// 目标：把「在场状态」和「向安全桌面注入点击的权限」拆成两件事。
//   * SupervisorSvc（SYSTEM）是唯一的闸门权威：它决定当前是否允许点击，
//     并生成一个只在本轮锁屏 episode 内有效的 lease。
//   * Overlay.exe 每次点击前必须读到非 0 lease，并把 lease 原样传给 HidPoke；
//     同时把「正在点 / 上次点完的时刻」写回本页，供服务判断输入是否已经静默。
//   * HidPoke.exe serve 只读本页：每个 episode 只创建一次虚拟鼠标；每次 CLICK
//     都核对 lease，为 0 或不匹配时拒绝注入（不再为每次点击重建设备）。
//
// 关键不变量：
//   1) present / 解锁 barrier / episode 结束时，服务先把 lease 原子置 0，
//      再等待 Overlay 的 inFlightLease 归零且 lastClickEndTick 静默；
//   2) Overlay 在写 inFlightLease 之后会重新读一次 lease，若已变化则立刻撤销，
//      因此不会出现「服务已判定静默、Overlay 却刚开始点击」的窗口；
//   3) lease 每次开闸都换成新的非 0 token，旧 HidPoke 会话即使还活着也点不动。
//
// 读写所有权（避免误写）：
//   SupervisorSvc: magic/version/lease/episode/phase/reason/ownerPid/updatedTick/
//                  lastOpenTick/lastCloseTick
//   Overlay:        inFlightLease/lastClickEndTick/clickCount/overlayPid
//   HidPoke:        只读
#pragma once

#include <windows.h>
#include <cstdint>
#include <cstddef>
#include <string>

namespace absentia::gate
{
inline constexpr wchar_t kMappingEnv[] = L"ABSENTIA_INPUT_GATE_MAPPING";
inline constexpr wchar_t kDefaultMapping[] = L"Global\\AbsentiaInputGate";
inline constexpr uint32_t kMagic = 0x31494741u;   // 'A','G','I','1'
inline constexpr uint16_t kVersion = 1;
inline constexpr uint32_t kPageSize = 4096;

inline std::wstring EnvOr(const wchar_t* name, const wchar_t* fallback)
{
    wchar_t buf[1024] = {};
    const DWORD n = GetEnvironmentVariableW(name, buf, 1024);
    if (n == 0 || n >= 1024)
        return std::wstring(fallback);
    return std::wstring(buf, n);
}

inline std::wstring MappingName() { return EnvOr(kMappingEnv, kDefaultMapping); }

// phase 只用于诊断和日志；真正的许可判据是 lease != 0。
enum class Phase : uint32_t
{
    Unlocked = 0,
    Securing = 1,       // 已收到锁屏事件，正在拉起/等待 Overlay
    Armed = 2,          // Overlay 可用，owner 不在场，允许点击
    Present = 3,        // 检测到主人，禁止点击
    UnlockBarrier = 4,  // CP 准备提交凭据，等待在途点击结束
    Unlocking = 5,      // 已提交，等待桌面切换/清理
};

enum class Reason : uint32_t
{
    None = 0,
    EpisodeBegin = 1,
    EpisodeEnd = 2,
    PresenceAbsent = 3,
    PresencePresent = 4,
    OverlayStart = 5,
    OverlayStop = 6,
    UnlockPrepare = 7,
    UnlockAbort = 8,
    OverlayWatchdog = 9,
    AppExit = 10,
};

// 一次点击的静默窗口：lease 置 0 后至少等这么久，确保最后一条 HID 报告
// 已经落到当前（仍然是安全桌面的）输入队列里。
inline constexpr uint32_t kQuietAfterClickMs = 200;
// CP 的 barrier 等待上限；超过就硬停 Overlay（连带 job 里的 HidPoke）。
inline constexpr uint32_t kBarrierWaitMs = 1500;
// 服务心跳超过这个时间没更新，页上的 lease 一律视为失效。
// 服务崩溃 / 被挂起时，Overlay 和 HidPoke 不能再拿旧 token 继续点。
inline constexpr uint32_t kLeaseStaleMs = 3000;

#pragma pack(push, 8)
struct Page
{
    uint32_t magic;                        //   0
    uint16_t version;                      //   4
    uint16_t pageSize;                     //   6
    volatile uint64_t lease;               //   8  非 0 = 当前允许一次点击的租约
    volatile uint64_t inFlightLease;       //  16  Overlay 写入：正在执行的 lease
    volatile uint64_t lastClickEndTick;    //  24  Overlay 写入：上一次点击结束时刻
    volatile uint64_t clickCount;          //  32  Overlay 写入：累计点击次数（诊断）
    uint64_t episode;                      //  40  锁屏 episode 序号
    uint64_t updatedTick;                  //  48  服务最后写本页的时刻
    uint32_t phase;                        //  56  Phase
    uint32_t reason;                       //  60  Reason
    uint32_t ownerPid;                     //  64  服务 pid
    uint32_t overlayPid;                   //  68  Overlay 写入：当前 overlay pid
    uint64_t lastOpenTick;                 //  72
    uint64_t lastCloseTick;                //  80
    uint8_t reserved[kPageSize - 88];      //  88..4095
};
#pragma pack(pop)

static_assert(sizeof(Page) == kPageSize, "InputGate 页必须正好 4KB");
static_assert(offsetof(Page, lease) == 8, "lease 偏移固定");
static_assert(offsetof(Page, inFlightLease) == 16, "inFlightLease 偏移固定");
static_assert(offsetof(Page, lastClickEndTick) == 24, "lastClickEndTick 偏移固定");
static_assert(offsetof(Page, episode) == 40, "episode 偏移固定");
static_assert(offsetof(Page, phase) == 56, "phase 偏移固定");

// 读端只做对齐 64 位普通读；不能对只读映射调用 Interlocked*（会触发写周期）。
inline uint64_t ReadLease(const Page* page)
{
    if (!page || page->magic != kMagic || page->version != kVersion)
        return 0;
    const uint64_t value = page->lease;
    const uint64_t updated = page->updatedTick;
    MemoryBarrier();
    if (value == 0)
        return 0;
    const uint64_t now = GetTickCount64();
    if (updated == 0 || now < updated || now - updated > kLeaseStaleMs)
        return 0;
    return value;
}

inline bool TryReadPage(const Page* page, uint64_t& lease, uint64_t& inFlightLease, uint64_t& lastClickEndTick)
{
    if (!page || page->magic != kMagic || page->version != kVersion)
        return false;
    const uint64_t l = page->lease;
    const uint64_t inflight = page->inFlightLease;
    const uint64_t ended = page->lastClickEndTick;
    MemoryBarrier();
    lease = l;
    inFlightLease = inflight;
    lastClickEndTick = ended;
    return true;
}
} // namespace absentia::gate
