// WeFrameShared.h —— 「Winlogon overlay 显示 Wallpaper Engine 动态壁纸」的跨进程帧通道协议
//
// 数据流（SupervisorSvc.exe 与 Overlay.exe 共用本头文件，C# 侧协议见
// src/Absentia.Core/WinlogonWeFrameProtocol.cs）：
//
//   首选（直写，2026-12-13 起）：
//   Absentia.exe            session 1，普通用户身份，用 Windows.Graphics.Capture 抓 Progman
//        │  OpenFileMapping(FILE_MAP_WRITE) + memcpy + seqlock —— 像素不再经过任何 IPC
//        ▼
//   Global\AbsentiaWeFrame  —— 4KB 头 + 像素区（由 SupervisorSvc 建，DACL 给交互用户写权限）
//        ▲                                  │
//        │  \\.\pipe\AbsentiaWeFrame       │  Overlay 只读映射
//        │  只传 CTL START/STOP/STATUS      ▼
//   SupervisorSvc.exe       session 0，SYSTEM（SCM 拉起，建 Global 对象 + 管直写接管与状态）
//
//   兜底（旧路径，直写打不开时自动退回）：
//   Absentia --48 字节包头 + BGRA32 像素--> SupervisorSvc --转存--> 同一块共享内存
//
//   为什么还要保留管道：Global\ 命名对象只有服务建得出来，而「服务建、用户写」这条路
//   一旦被 ACL / 完整性级别拦住，用户侧就只能退回管道；管道也是自检（verify-weframe.ps1
//   -SelfTest）与旧版本互操作的通道。2026-12-13 实测：本机命名管道吞吐约 2.9–3.8 GB/s，
//   11.06MB/帧只要 3–4ms（15fps 的预算是 66ms），所以管道从来不是瓶颈 —— 瓶颈在
//   「锁屏期间 WGC 几乎不出帧」与「泵的丢唤醒」，这两条修法与传输方式无关。
//
// 为什么必须由服务中转：
//   * Global\ 命名对象只有持有 SeCreateGlobalPrivilege 的进程才建得出来，普通用户没有；
//   * Local\ 命名对象带会话前缀，session 0 的进程看不见 session 1 建的对象；
//   * 命名管道本身是机器级命名空间，跨会话可以直接连，所以「用户进程 → SYSTEM 服务」这一段
//     走管道是有意为之（服务也正是唯一能建 Global 对象的那一方）。
//
// 帧格式统一 BGRA32（= GDI 的 32bpp BI_RGB，字节序 B,G,R,A），overlay 侧不需要做任何颜色转换。
#pragma once

#include <windows.h>
#include <cstdint>
#include <cstddef>
#include <cstdio>
#include <cstring>
#include <string>
#include <vector>

namespace weframe
{
// ---------------------------------------------------------------- 名字 ----
// 三个名字都可以用环境变量覆盖：不装服务时用 Local\ 命名空间在同一台机器的两个进程里
// 联调（tools/verify-weframe.ps1 -SelfTest），生产路径不设这些变量。
inline constexpr wchar_t kPipeEnv[] = L"ABSENTIA_WEFRAME_PIPE";
inline constexpr wchar_t kMappingEnv[] = L"ABSENTIA_WEFRAME_MAPPING";
inline constexpr wchar_t kStatePipeEnv[] = L"ABSENTIA_STATE_PIPE";

inline constexpr wchar_t kDefaultPipe[] = L"AbsentiaWeFrame";
inline constexpr wchar_t kDefaultMapping[] = L"Global\\AbsentiaWeFrame";
inline constexpr wchar_t kDefaultStatePipe[] = L"AbsentiaState";

inline std::wstring EnvOr(const wchar_t* name, const wchar_t* fallback)
{
    wchar_t buf[1024] = {};
    const DWORD n = GetEnvironmentVariableW(name, buf, 1024);
    if (n == 0 || n >= 1024)
        return std::wstring(fallback);
    return std::wstring(buf, n);
}

/// 管道基名（不带 \\.\pipe\ 前缀）。
inline std::wstring PipeBaseName() { return EnvOr(kPipeEnv, kDefaultPipe); }

/// 完整管道路径。
inline std::wstring PipePath() { return L"\\\\.\\pipe\\" + PipeBaseName(); }

/// 共享内存对象名（默认 Global\AbsentiaWeFrame）。
inline std::wstring MappingName() { return EnvOr(kMappingEnv, kDefaultMapping); }

/// 在场状态管道（默认 AbsentiaState）。测试实例用覆盖名避免和真服务抢同一个管道。
inline std::wstring StatePipePath() { return L"\\\\.\\pipe\\" + EnvOr(kStatePipeEnv, kDefaultStatePipe); }

// -------------------------------------------------------------- 常量 ----
inline constexpr uint32_t kPacketMagic = 0x31465741u;   // 'A','W','F','1'
inline constexpr uint32_t kSharedMagic = 0x31535741u;   // 'A','W','S','1'
inline constexpr uint16_t kVersion = 1;

/// 控制命令的行首标记（帧管道上，文本行 = 控制信号，二进制包 = 旧的像素帧）。
inline constexpr char kControlPrefix[] = "CTL ";

// 与 Absentia 侧捕获的降采样上限一致（WallpaperCaptureService.MaxTargetWidth/Height）。
inline constexpr uint32_t kMaxWidth = 2560;
inline constexpr uint32_t kMaxHeight = 1440;
inline constexpr uint32_t kBytesPerPixel = 4;
inline constexpr uint64_t kMaxPayloadBytes = (uint64_t)kMaxWidth * kMaxHeight * kBytesPerPixel;

inline constexpr uint32_t kPacketHeaderSize = 48;
inline constexpr uint32_t kSharedHeaderSize = 128;
inline constexpr uint32_t kPayloadOffset = 4096;        // 头单独占一页，后面加字段不用动像素区
inline constexpr uint64_t kSharedSize = kPayloadOffset + kMaxPayloadBytes;

/// 超过这个时间没有新帧就退回纯色（GetTickCount64 全机同源，跨进程可比）。
inline constexpr uint64_t kStaleAfterMs = 3000;

/// 共享内存头 flags 的位：有直接写者（Absentia 自己往像素区写）接管。
/// 由服务在收到 CTL START 时置位、CTL STOP 时清掉；置位期间服务不再从管道写像素。
inline constexpr uint32_t kFlagDirectWriter = 0x00000001u;

// ---------------------------------------------------------- 帧包头 ----
// 线协议（小端）：Absentia → SupervisorSvc。字段偏移是协议的一部分，
// C# 侧 WinlogonWeFramePacket 用完全相同的偏移，两边都有静态断言 / 单测盯着。
#pragma pack(push, 8)
struct PacketHeader
{
    uint32_t magic;              //   0  kPacketMagic
    uint16_t version;            //   4  kVersion
    uint16_t flags;              //   6  保留，必须为 0
    uint32_t width;              //   8  像素宽
    uint32_t height;             //  12  像素高
    uint32_t stride;             //  16  每行字节数（= width * 4）
    uint32_t payloadBytes;       //  20  = stride * height
    uint64_t frameSeq;           //  24  Absentia 侧单调计数（诊断用）
    uint64_t timestampMs;        //  32  Absentia 侧 UTC unix 毫秒（诊断用）
    uint64_t reserved;           //  40  必须为 0
};
#pragma pack(pop)
static_assert(sizeof(PacketHeader) == kPacketHeaderSize, "帧包头必须正好 48 字节");
static_assert(offsetof(PacketHeader, magic) == 0, "包头偏移必须与 C# 一致");
static_assert(offsetof(PacketHeader, width) == 8, "包头偏移必须与 C# 一致");
static_assert(offsetof(PacketHeader, stride) == 16, "包头偏移必须与 C# 一致");
static_assert(offsetof(PacketHeader, payloadBytes) == 20, "包头偏移必须与 C# 一致");
static_assert(offsetof(PacketHeader, frameSeq) == 24, "包头偏移必须与 C# 一致");
static_assert(offsetof(PacketHeader, timestampMs) == 32, "包头偏移必须与 C# 一致");

// ---------------------------------------------------- 共享内存头 ----
// 发布用 seqlock：写者把 seq 置奇数 → 写字段 / 像素 → frameReady=1 → seq 置偶数。
// 读者只在 seq 为偶数、frameReady==1、且首尾两次读到的 seq 相同时才认这一帧。
#pragma pack(push, 8)
struct SharedHeader
{
    uint32_t magic;               //   0  kSharedMagic（布局 / 版本不对就整体不用）
    uint32_t version;             //   4  kVersion
    volatile uint64_t seq;        //   8  seqlock 序号（奇数 = 正在写）
    volatile uint64_t frameCounter; // 16 已发布次数（含“心跳重发”，读者用它判断有没有新发布）
    uint32_t width;               //  24
    uint32_t height;              //  28
    uint32_t stride;              //  32
    uint32_t payloadBytes;        //  36
    uint64_t sourceFrameSeq;      //  40  来自包头（Absentia 侧计数）
    uint64_t sourceTimestampMs;   //  48  来自包头（Absentia 侧时钟）
    uint64_t writtenTickMs;       //  56  发布时刻（GetTickCount64，全机同源）
    uint32_t writerPid;           //  64  写者 pid（Absentia；直写时由它自己填）
    uint32_t writerSession;       //  68  写者所在会话
    uint32_t ownerPid;            //  72  服务进程 pid
    uint32_t ownerSession;        //  76  服务进程会话（正常情况下是 0）
    volatile uint32_t frameReady; //  80  1 = 有一帧完整可用
    uint32_t flags;               //  84  kFlagDirectWriter = Absentia 正在直写
    uint64_t payloadCapacity;     //  88  像素区容量（= kMaxPayloadBytes）
    uint32_t lastErrorCode;       //  96  服务侧最近一次失败的错误码（0 = 正常）
    uint32_t reserved0;           // 100
    uint64_t contentSeq;          // 104 像素内容序号：**只有像素真的换了才 +1**
    uint8_t reserved[16];         // 112..127
};
#pragma pack(pop)
static_assert(sizeof(SharedHeader) == kSharedHeaderSize, "共享内存头必须正好 128 字节");
static_assert(offsetof(SharedHeader, seq) == 8, "共享内存头偏移固定");
static_assert(offsetof(SharedHeader, frameCounter) == 16, "共享内存头偏移固定");
static_assert(offsetof(SharedHeader, width) == 24, "共享内存头偏移固定");
static_assert(offsetof(SharedHeader, writtenTickMs) == 56, "共享内存头偏移固定");
static_assert(offsetof(SharedHeader, writerPid) == 64, "共享内存头偏移固定");
static_assert(offsetof(SharedHeader, frameReady) == 80, "共享内存头偏移固定");
static_assert(offsetof(SharedHeader, flags) == 84, "共享内存头偏移固定");
static_assert(offsetof(SharedHeader, contentSeq) == 104, "共享内存头偏移固定");

// --------------------------------------------------------- 工具 ----
inline uint64_t SeqRead(const SharedHeader* header)
{
    // 注意：读端用的是 FILE_MAP_READ 只读映射，这里绝对不能调 Interlocked*。
    // 即使比较不相等，x64 的 lock cmpxchg 也会对目标地址发起一次锁定写周期，
    // 只读页上直接触发访问违例（本机实测：探针一读就 0xC0000005）。
    // 对齐的 8 字节普通读在 x64 上本身就是原子的，读端再配 MemoryBarrier() 即可。
    const uint64_t value = header->seq;
    return value;
}

/// 写者：进入写入区（seq 变奇数，frameReady 清零）。
inline void WriterBegin(SharedHeader* header)
{
    InterlockedExchange((volatile LONG*)&header->frameReady, 0);
    InterlockedIncrement64((volatile LONG64*)&header->seq);
    MemoryBarrier();
}

/// 写者：一次完整的帧已经写进像素区，发布出去（frameReady=1，seq 回偶数）。
inline void WriterCommit(SharedHeader* header, uint32_t width, uint32_t height, uint32_t stride,
    uint32_t payloadBytes, uint64_t sourceFrameSeq, uint64_t sourceTimestampMs,
    uint32_t writerPid, uint32_t writerSession)
{
    header->width = width;
    header->height = height;
    header->stride = stride;
    header->payloadBytes = payloadBytes;
    header->sourceFrameSeq = sourceFrameSeq;
    header->sourceTimestampMs = sourceTimestampMs;
    header->writerPid = writerPid;
    header->writerSession = writerSession;
    header->writtenTickMs = GetTickCount64();

    InterlockedIncrement64((volatile LONG64*)&header->frameCounter);
    InterlockedIncrement64((volatile LONG64*)&header->contentSeq);   // 像素换了
    InterlockedExchange((volatile LONG*)&header->frameReady, 1);
    InterlockedIncrement64((volatile LONG64*)&header->seq);   // 偶数 = 稳定可读
}

/// 写者：心跳重发 —— 像素区内容不变，只把 frameCounter / writtenTickMs 往前推。
///
/// 为什么需要它：锁屏期间 Windows.Graphics.Capture 常常几秒才出一帧（2026-12-13 实测
/// 0.1~0.6fps，见 docs/LOCKSCREEN-BACKGROUND.md）。没有心跳，Overlay 会在 kStaleAfterMs
/// 之后判定"没有新帧"退回纯色 —— 用户看到的就是"闪一下然后黑屏"。
/// 有了心跳，Overlay 一直显示最后一张真实画面（静态但有画面），解锁/新帧到达后立刻恢复动态。
///
/// 读者靠 contentSeq 区分"真的换画面"与"心跳"：心跳不必再拷 11MB 像素。
inline void WriterTouch(SharedHeader* header)
{
    InterlockedIncrement64((volatile LONG64*)&header->seq);   // 奇数 = 正在改头
    MemoryBarrier();
    header->writtenTickMs = GetTickCount64();
    InterlockedIncrement64((volatile LONG64*)&header->frameCounter);
    InterlockedExchange((volatile LONG*)&header->frameReady, 1);
    InterlockedIncrement64((volatile LONG64*)&header->seq);   // 偶数 = 稳定可读
}

/// 写者：这一帧没写完（客户端断了 / 超时），撤销发布标记并让 seq 回到偶数。
inline void WriterAbort(SharedHeader* header, uint32_t error)
{
    InterlockedExchange((volatile LONG*)&header->frameReady, 0);
    header->lastErrorCode = error;
    InterlockedIncrement64((volatile LONG64*)&header->seq);
}

/// 读者看到的一帧的元数据。
struct FrameInfo
{
    uint32_t width = 0;
    uint32_t height = 0;
    uint32_t stride = 0;
    uint32_t payloadBytes = 0;
    uint64_t frameCounter = 0;
    uint64_t sourceFrameSeq = 0;
    uint64_t sourceTimestampMs = 0;
    uint64_t writtenTickMs = 0;
    uint32_t writerPid = 0;
    uint32_t writerSession = 0;
    uint32_t ownerPid = 0;
    uint32_t ownerSession = 0;
    uint32_t frameReady = 0;
    uint32_t lastErrorCode = 0;
    uint32_t flags = 0;
    uint64_t payloadCapacity = 0;
    uint64_t contentSeq = 0;
    uint64_t seq = 0;

    bool Ready() const { return frameReady == 1 && payloadBytes > 0; }

    /// 有 Absentia 直接写者接管（服务不再从管道搬像素）。
    bool DirectWriter() const { return (flags & kFlagDirectWriter) != 0; }

    /// 相对读者自己的 GetTickCount64 的帧龄（毫秒）；从来没写过帧时返回 UINT64_MAX。
    uint64_t AgeMs(uint64_t nowTick) const
    {
        if (writtenTickMs == 0 || nowTick < writtenTickMs)
            return writtenTickMs == 0 ? (uint64_t)-1 : 0;
        return nowTick - writtenTickMs;
    }

    bool Fresh(uint64_t nowTick, uint64_t maxAgeMs = kStaleAfterMs) const
    {
        return Ready() && AgeMs(nowTick) <= maxAgeMs;
    }
};

/// 读者：一致性快照。返回 false 表示写者正在写 / 布局不认识 / 读到了撕裂的序号。
inline bool TryReadInfo(const SharedHeader* header, FrameInfo& out)
{
    if (!header)
        return false;
    if (header->magic != kSharedMagic || header->version != kVersion)
        return false;

    const uint64_t first = SeqRead(header);
    if ((first & 1ull) != 0)
        return false;

    FrameInfo info;
    info.seq = first;
    info.frameReady = header->frameReady;
    info.frameCounter = header->frameCounter;
    info.width = header->width;
    info.height = header->height;
    info.stride = header->stride;
    info.payloadBytes = header->payloadBytes;
    info.sourceFrameSeq = header->sourceFrameSeq;
    info.sourceTimestampMs = header->sourceTimestampMs;
    info.writtenTickMs = header->writtenTickMs;
    info.writerPid = header->writerPid;
    info.writerSession = header->writerSession;
    info.ownerPid = header->ownerPid;
    info.ownerSession = header->ownerSession;
    info.lastErrorCode = header->lastErrorCode;
    info.flags = header->flags;
    info.payloadCapacity = header->payloadCapacity;
    info.contentSeq = header->contentSeq;
    MemoryBarrier();

    if (SeqRead(header) != first)
        return false;

    // 尺寸自洽性：宁可当没有帧，也不要按错尺寸读越界
    if (info.frameReady != 0 && info.payloadBytes != 0)
    {
        if (info.width == 0 || info.height == 0)
            return false;
        if (info.width > kMaxWidth || info.height > kMaxHeight)
            return false;
        if ((uint64_t)info.stride < (uint64_t)info.width * kBytesPerPixel)
            return false;
        if ((uint64_t)info.stride * info.height != info.payloadBytes)
            return false;
        if (info.payloadBytes > kMaxPayloadBytes)
            return false;
    }

    out = info;
    return true;
}

/// 读者：把像素拷到 dst（容量 dstBytes）。拷贝期间写者发布了新帧就作废（避免半帧）。
inline bool TryReadPixels(const SharedHeader* header, const FrameInfo& info, void* dst, size_t dstBytes)
{
    if (!header || !dst || !info.Ready())
        return false;
    if (info.payloadBytes == 0 || info.payloadBytes > dstBytes)
        return false;
    if (info.payloadBytes > kMaxPayloadBytes)
        return false;

    memcpy(dst, (const uint8_t*)header + kPayloadOffset, (size_t)info.payloadBytes);
    MemoryBarrier();

    const uint64_t after = SeqRead(header);
    return after == info.seq;
}

/// 读者句柄：打开 Global\AbsentiaWeFrame 并映射（只读）。
struct Reader
{
    HANDLE mapping = nullptr;
    SharedHeader* header = nullptr;

    bool IsOpen() const { return header != nullptr; }

    bool Open(std::wstring& error)
    {
        Close();

        const std::wstring name = MappingName();
        mapping = OpenFileMappingW(FILE_MAP_READ, FALSE, name.c_str());
        if (!mapping)
        {
            const DWORD err = GetLastError();
            error = L"OpenFileMapping(" + name + L") 失败，err=" + std::to_wstring(err);
            return false;
        }

        header = (SharedHeader*)MapViewOfFile(mapping, FILE_MAP_READ, 0, 0, (SIZE_T)kSharedSize);
        if (!header)
        {
            const DWORD err = GetLastError();
            error = L"MapViewOfFile 失败，err=" + std::to_wstring(err);
            Close();
            return false;
        }

        if (header->magic != kSharedMagic || header->version != kVersion)
        {
            error = L"共享内存头不认识（magic=0x" + ToHex(header->magic) + L", version=" +
                std::to_wstring(header->version) + L"）";
            Close();
            return false;
        }

        error.clear();
        return true;
    }

    void Close()
    {
        if (header)
        {
            UnmapViewOfFile(header);
            header = nullptr;
        }
        if (mapping)
        {
            CloseHandle(mapping);
            mapping = nullptr;
        }
    }

    ~Reader() { Close(); }

    static std::wstring ToHex(uint32_t value)
    {
        wchar_t buf[16] = {};
        swprintf_s(buf, L"%08X", (unsigned)value);
        return std::wstring(buf);
    }
};

} // namespace weframe
