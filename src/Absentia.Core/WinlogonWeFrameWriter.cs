using System.Runtime.InteropServices;

namespace Absentia.Core;

/// <summary>
/// 直写 <c>Global\AbsentiaWeFrame</c> 的写者（Absentia 侧，普通用户身份）。
/// </summary>
/// <remarks>
/// <para>
/// 2026-12-13 起的主路径：像素从本进程直接 memcpy 进共享内存，**不再经过命名管道**。
/// 改造前的链路是「Absentia → 管道（11MB）→ SupervisorSvc → 再拷进共享内存」，同一份像素搬两遍，
/// 而且服务端那条连接还有 30 秒空闲超时（长时间没有新帧就把客户端踢掉，日志里表现为
/// “发送失败，重新连接 —— Pipe is broken.”）。
/// </para>
/// <para>
/// 能不能直写取决于服务建共享内存时给的 DACL / 完整性标签：必须是 <c>GRGW</c> 给交互用户，
/// 并且对象的完整性标签降到 Medium（否则普通用户对 SYSTEM 建的对象是 “write up”，会被
/// 强制完整性控制拒掉，<see cref="TryOpen"/> 返回 err=5）。打不开就退回管道，见
/// <c>WinlogonWeFramePump</c>。
/// </para>
/// <para>
/// 发布语义与服务端完全一致（seqlock）：<c>frameReady=0</c> → <c>seq++</c>（奇数）→ 写头与像素
/// → <c>frameCounter++</c> → <c>frameReady=1</c> → <c>seq++</c>（偶数）。
/// 心跳（<see cref="Touch"/>）只推进 <c>frameCounter</c> / <c>writtenTickMs</c>，不动 <c>contentSeq</c>
/// 与像素区 —— Overlay 靠 <c>contentSeq</c> 判断“画面真的换了没有”，心跳不必再拷 11MB。
/// </para>
/// </remarks>
public sealed unsafe class WinlogonWeFrameWriter : IDisposable
{
    // ---- 共享内存头的字段偏移（与 cp/cp-test/WeFrameShared.h 的 static_assert 一一对应）----
    private const int OffsetMagic = 0;
    private const int OffsetVersion = 4;
    private const int OffsetSeq = 8;
    private const int OffsetFrameCounter = 16;
    private const int OffsetWidth = 24;
    private const int OffsetHeight = 28;
    private const int OffsetStride = 32;
    private const int OffsetPayloadBytes = 36;
    private const int OffsetSourceFrameSeq = 40;
    private const int OffsetSourceTimestampMs = 48;
    private const int OffsetWrittenTickMs = 56;
    private const int OffsetWriterPid = 64;
    private const int OffsetWriterSession = 68;
    private const int OffsetFrameReady = 80;
    private const int OffsetFlags = 84;
    private const int OffsetPayloadCapacity = 88;
    private const int OffsetContentSeq = 104;

    private const uint SharedMagic = 0x31535741;   // 'A','W','S','1'
    private const uint FileMapWrite = 0x0002;

    private IntPtr _mapping;
    private IntPtr _view;
    private int _width;
    private int _height;

    private WinlogonWeFrameWriter(IntPtr mapping, IntPtr view, string name)
    {
        _mapping = mapping;
        _view = view;
        Name = name;
    }

    /// <summary>实际映射的对象名（诊断用）。</summary>
    public string Name { get; }

    public bool IsOpen => _view != IntPtr.Zero;

    /// <summary>本进程用直写发布出去的帧数（含心跳）。</summary>
    public long PublishedFrames { get; private set; }

    /// <summary>其中真正换了画面的次数（心跳不算）。</summary>
    public long PublishedContents { get; private set; }

    /// <summary>当前帧尺寸；还没发布过时为 0。</summary>
    public int Width => _width;

    /// <inheritdoc cref="Width"/>
    public int Height => _height;

    /// <summary>打开（不创建）共享内存并映射为可写；失败时 <paramref name="error"/> 给 Win32 错误。</summary>
    public static WinlogonWeFrameWriter? TryOpen(string? mappingName, out string? error)
    {
        error = null;
        var name = string.IsNullOrWhiteSpace(mappingName)
            ? WinlogonWeFrame.ResolveMappingName()
            : mappingName.Trim();

        var mapping = OpenFileMappingW(FileMapWrite, false, name);
        if (mapping == IntPtr.Zero)
        {
            error = $"OpenFileMapping({name}, FILE_MAP_WRITE) 失败，err={Marshal.GetLastWin32Error()}";
            return null;
        }

        var view = MapViewOfFile(mapping, FileMapWrite, 0, 0, (UIntPtr)WinlogonWeFrame.SharedSize);
        if (view == IntPtr.Zero)
        {
            error = $"MapViewOfFile({name}) 失败，err={Marshal.GetLastWin32Error()}";
            CloseHandle(mapping);
            return null;
        }

        var magic = *(uint*)((byte*)view + OffsetMagic);
        var version = *(uint*)((byte*)view + OffsetVersion);
        if (magic != SharedMagic || version != WinlogonWeFrame.PacketVersion)
        {
            error = $"共享内存头不认识（magic=0x{magic:X8}, version={version}）";
            UnmapViewOfFile(view);
            CloseHandle(mapping);
            return null;
        }

        return new WinlogonWeFrameWriter(mapping, view, name);
    }

    /// <summary>
    /// 发布一整帧：像素拷进像素区 + seqlock 提交。
    /// </summary>
    public bool Publish(ReadOnlySpan<byte> bgra, int width, int height, ulong sourceSeq, out string? error)
    {
        error = null;
        if (!IsOpen)
        {
            error = "共享内存未打开";
            return false;
        }

        var stride = width * WinlogonWeFrame.BytesPerPixel;
        var invalid = WinlogonWeFrame.ValidateFrame(width, height, stride);
        if (invalid is not null)
        {
            error = invalid;
            return false;
        }

        var payloadBytes = stride * height;
        if (bgra.Length < payloadBytes)
        {
            error = $"像素数据不足（{bgra.Length} < {payloadBytes}）";
            return false;
        }

        var capacity = *(ulong*)((byte*)_view + OffsetPayloadCapacity);
        if (capacity != 0 && capacity < (ulong)payloadBytes)
        {
            error = $"共享内存像素区太小（capacity={capacity} < {payloadBytes}）";
            return false;
        }

        var header = (byte*)_view;

        // WriterBegin：撤销发布标记 → seq 变奇数 → 写字段与像素
        Interlocked.Exchange(ref *(int*)(header + OffsetFrameReady), 0);
        Interlocked.Increment(ref *(long*)(header + OffsetSeq));
        Thread.MemoryBarrier();

        // 一次 memcpy（本机实测 11MB 约 1ms）：直写相对管道的最大收益就在这里 ——
        // 管道路径要「客户端写内核管道 + 服务端从管道读进映射」，同一份像素搬两遍。
        fixed (byte* src = bgra)
        {
            Buffer.MemoryCopy(src, header + WinlogonWeFrame.PayloadOffset,
                WinlogonWeFrame.SharedSize - WinlogonWeFrame.PayloadOffset, payloadBytes);
        }

        *(uint*)(header + OffsetWidth) = (uint)width;
        *(uint*)(header + OffsetHeight) = (uint)height;
        *(uint*)(header + OffsetStride) = (uint)stride;
        *(uint*)(header + OffsetPayloadBytes) = (uint)payloadBytes;
        *(ulong*)(header + OffsetSourceFrameSeq) = sourceSeq;
        *(ulong*)(header + OffsetSourceTimestampMs) = (ulong)DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        *(ulong*)(header + OffsetWrittenTickMs) = (ulong)Environment.TickCount64;
        *(uint*)(header + OffsetWriterPid) = (uint)Environment.ProcessId;
        *(uint*)(header + OffsetWriterSession) = CurrentSessionId();

        // WriterCommit
        Interlocked.Increment(ref *(long*)(header + OffsetFrameCounter));
        Interlocked.Increment(ref *(long*)(header + OffsetContentSeq));
        Interlocked.Exchange(ref *(int*)(header + OffsetFrameReady), 1);
        Interlocked.Increment(ref *(long*)(header + OffsetSeq));   // 偶数 = 稳定可读

        _width = width;
        _height = height;
        PublishedFrames++;
        PublishedContents++;
        return true;
    }

    /// <summary>
    /// 心跳重发：像素与 contentSeq 都不动，只把 frameCounter / writtenTickMs 往前推，
    /// 让 Overlay 不因为「3 秒没有新帧」退回纯色。代价只有几十纳秒。
    /// </summary>
    public bool Touch()
    {
        if (!IsOpen || _width <= 0)
            return false;

        var header = (byte*)_view;

        Interlocked.Increment(ref *(long*)(header + OffsetSeq));   // 奇数
        Thread.MemoryBarrier();
        *(ulong*)(header + OffsetWrittenTickMs) = (ulong)Environment.TickCount64;
        Interlocked.Increment(ref *(long*)(header + OffsetFrameCounter));
        Interlocked.Exchange(ref *(int*)(header + OffsetFrameReady), 1);
        Interlocked.Increment(ref *(long*)(header + OffsetSeq));   // 偶数

        PublishedFrames++;
        return true;
    }

    public void Dispose()
    {
        if (_view != IntPtr.Zero)
        {
            UnmapViewOfFile(_view);
            _view = IntPtr.Zero;
        }

        if (_mapping != IntPtr.Zero)
        {
            CloseHandle(_mapping);
            _mapping = IntPtr.Zero;
        }
    }

    private static uint CurrentSessionId()
    {
        try
        {
            return ProcessIdToSessionId((uint)Environment.ProcessId, out var session) ? session : 0;
        }
        catch
        {
            return 0;
        }
    }

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern IntPtr OpenFileMappingW(uint desiredAccess, bool inheritHandle, string name);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr MapViewOfFile(IntPtr mapping, uint desiredAccess, uint offsetHigh, uint offsetLow, UIntPtr bytes);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool UnmapViewOfFile(IntPtr view);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool CloseHandle(IntPtr handle);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool ProcessIdToSessionId(uint processId, out uint sessionId);
}
