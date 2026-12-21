// InputGateProtocol.cs —— 与 cp/cp-test/InputGateShared.h 对应的只读视图。
//
// HidPoke 在创建 HID 设备之前和真正按下左键之前各读一次本页：
// lease 为 0、或者与 Overlay 传入的 --lease 不一致，就当作授权已撤销，不注入输入。
// 这里刻意手写偏移（而不是共享结构体）：C# 侧只依赖 BCL 的 MemoryMappedFile，
// 不需要把 C++ 头文件搬来搬去；偏移由 InputGateShared.h 的 static_assert 盯着。
using System.IO.MemoryMappedFiles;

namespace HidPoke;

internal readonly record struct InputGateSnapshot(
    bool Available,
    ulong Lease,
    ulong InFlightLease,
    ulong LastClickEndTick,
    uint Phase,
    uint Reason,
    ulong UpdatedTick);

internal static class InputGate
{
    private const uint Magic = 0x31494741u;   // 'A','G','I','1'
    private const ushort Version = 1;
    private const int SnapshotBytes = 88;

    // InputGateShared.h: magic@0, version@4, lease@8, inFlightLease@16,
    // lastClickEndTick@24, clickCount@32, episode@40, updatedTick@48,
    // phase@56, reason@60
    private const int LeaseOffset = 8;
    private const int InFlightOffset = 16;
    private const int LastEndOffset = 24;
    private const int PhaseOffset = 56;
    private const int ReasonOffset = 60;
    private const int UpdatedTickOffset = 48;
    private const ulong LeaseStaleMs = 3000;

    public static string MappingName
    {
        get
        {
            var overridden = Environment.GetEnvironmentVariable("ABSENTIA_INPUT_GATE_MAPPING");
            return string.IsNullOrWhiteSpace(overridden) ? @"Global\AbsentiaInputGate" : overridden;
        }
    }

    /// <summary>读一帧闸门快照。映射不存在 / 版本不认识时 Available=false。</summary>
    public static InputGateSnapshot Read()
    {
        try
        {
            using var mapping = MemoryMappedFile.OpenExisting(MappingName, MemoryMappedFileRights.Read);
            using var view = mapping.CreateViewAccessor(0, SnapshotBytes, MemoryMappedFileAccess.Read);

            if (view.ReadUInt32(0) != Magic || view.ReadUInt16(4) != Version)
                return default;

            return new InputGateSnapshot(
                Available: true,
                Lease: view.ReadUInt64(LeaseOffset),
                InFlightLease: view.ReadUInt64(InFlightOffset),
                LastClickEndTick: view.ReadUInt64(LastEndOffset),
                Phase: view.ReadUInt32(PhaseOffset),
                Reason: view.ReadUInt32(ReasonOffset),
                UpdatedTick: view.ReadUInt64(UpdatedTickOffset));
        }
        catch
        {
            // 服务未启动 / 无权访问 / 映射名不存在：都按“没有闸门”处理，由调用方决定是否放行。
            return default;
        }
    }

    public static bool Allows(in InputGateSnapshot gate, ulong? lease)
    {
        if (!gate.Available)
            return lease is null;   // 没有服务时保留手工 `HidPoke.exe click` 的旧行为

        var now = (ulong)Environment.TickCount64;
        if (gate.UpdatedTick == 0 || now < gate.UpdatedTick || now - gate.UpdatedTick > LeaseStaleMs)
            return false;   // 服务心跳过期：旧 lease 不得继续用

        return lease is { } requested
            && requested != 0
            && gate.Lease == requested;
    }
}
