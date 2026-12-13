using System.Buffers.Binary;

namespace Absentia.Core;

/// <summary>
/// 「Winlogon overlay 显示 Wallpaper Engine 动态壁纸」帧通道的线协议（C# 生产者一侧）。
/// </summary>
/// <remarks>
/// <para>
/// 为什么要这条通道：Absentia（session 1，普通用户）用 Windows.Graphics.Capture 抓到的画面
/// 只能在它自己的会话里用；Winlogon 安全桌面上的 Overlay.exe 是另一个进程（SYSTEM）。
/// 共享内存 / 窗口句柄都带会话边界，而 <c>Global\</c> 命名对象只有持有
/// <c>SeCreateGlobalPrivilege</c> 的进程才建得出来（普通用户没有），所以必须由
/// SupervisorSvc（SYSTEM 服务）建共享内存、Absentia 只往它的命名管道里写帧：
/// </para>
/// <code>
/// Absentia ---- \\.\pipe\AbsentiaWeFrame ----> SupervisorSvc（SYSTEM，建 Global 对象）
///                                                    |
///                                              Global\AbsentiaWeFrame（4KB 头 + BGRA32 像素）
///                                                    |
///                                                    v
///                                              Overlay.exe（WinSta0\Winlogon 安全桌面，GDI 绘制）
/// </code>
/// <para>
/// C++ 侧协议在 <c>cp/cp-test/WeFrameShared.h</c>：包头的 48 字节布局、共享内存头的 128 字节
/// 布局、seqlock 发布方式必须与这里逐字节一致（两边都有静态断言 / 单测盯着）。
/// </para>
/// </remarks>
public static class WinlogonWeFrame
{
    /// <summary>帧管道基名（不带 <c>\\.\pipe\</c> 前缀）。</summary>
    public const string DefaultPipeName = "AbsentiaWeFrame";

    /// <summary>共享内存对象名。Global\ 前缀 = 机器级命名空间，跨会话可见。</summary>
    public const string DefaultMappingName = @"Global\AbsentiaWeFrame";

    /// <summary>在场状态管道默认名（与 <see cref="SupervisorClient"/> 一致）。</summary>
    public const string DefaultStatePipeName = "AbsentiaState";

    /// <summary>调试 / 联调用：覆盖帧管道名（不设就用 <see cref="DefaultPipeName"/>）。</summary>
    public const string PipeEnvironmentVariable = "ABSENTIA_WEFRAME_PIPE";

    /// <summary>调试 / 联调用：覆盖共享内存名（不设就用 <see cref="DefaultMappingName"/>）。</summary>
    public const string MappingEnvironmentVariable = "ABSENTIA_WEFRAME_MAPPING";

    /// <summary>调试 / 联调用：覆盖状态管道名。</summary>
    public const string StatePipeEnvironmentVariable = "ABSENTIA_STATE_PIPE";

    /// <summary>帧包头魔数 'A','W','F','1'（小端写成 41 57 46 31）。</summary>
    public const uint PacketMagic = 0x31465741;

    /// <summary>协议版本。布局一变必须 +1，否则服务端会拒收。</summary>
    public const ushort PacketVersion = 1;

    /// <summary>帧包头固定 48 字节。</summary>
    public const int PacketHeaderSize = 48;

    /// <summary>与捕获降采样上限一致（<c>WallpaperCaptureService</c> 的 MaxTargetWidth/Height）。</summary>
    public const int MaxWidth = 2560;

    /// <inheritdoc cref="MaxWidth"/>
    public const int MaxHeight = 1440;

    /// <summary>BGRA32：与 GDI 的 32bpp DIB 字节序一致，overlay 侧不需要转换。</summary>
    public const int BytesPerPixel = 4;

    /// <summary>单帧像素区上限（2560×1440×4 ≈ 14.7MB）。</summary>
    public const long MaxPayloadBytes = (long)MaxWidth * MaxHeight * BytesPerPixel;

    /// <summary>超过这个时间没有新帧，Overlay 退回纯色（两边用同一份常量语义）。</summary>
    public const int StaleAfterMilliseconds = 3000;

    /// <summary>共享内存对象名里的头魔数 'A','W','S','1'（与 C++ kSharedMagic 一致）。</summary>
    public const uint SharedMagic = 0x31535741;

    /// <summary>共享内存头固定 128 字节（头单独占一页，像素从 4096 开始）。</summary>
    public const int SharedHeaderSize = 128;

    /// <summary>像素区在映射里的偏移（头单独占一页，往后加字段不用动像素区）。</summary>
    public const int PayloadOffset = 4096;

    /// <summary>整块共享内存的大小 = 4096 + 像素区上限。</summary>
    public const long SharedSize = PayloadOffset + MaxPayloadBytes;

    /// <summary>
    /// 共享内存头 flags 的位：Absentia 正在直写像素区（服务不再从管道搬像素）。
    /// 与 <c>weframe::kFlagDirectWriter</c> 一致。
    /// </summary>
    public const uint DirectWriterFlag = 0x00000001;

    /// <summary>
    /// 心跳间隔：没有新画面时也按这个节奏推进 frameCounter，免得 Overlay 3 秒后退回纯色。
    /// 锁屏期间 WGC 常常 1~10 秒才出一帧（实测 0.1~0.6fps），没有心跳就必然黑屏。
    /// </summary>
    public const int HeartbeatMilliseconds = 500;

    /// <summary>目标帧率：与捕获循环一致，overlay 的 15ms tick 跟得上。</summary>
    public const double TargetFramesPerSecond = 15;

    /// <summary>锁屏一段时间后人不在，降到的帧率（省 CPU / 内存带宽，画面仍然在动）。</summary>
    public const double QuietFramesPerSecond = 5;

    /// <summary>锁屏后多久降到 <see cref="QuietFramesPerSecond"/>。</summary>
    public const int QuietAfterSeconds = 60;

    /// <summary>帧管道名（客户端连 <c>\\.\pipe\&lt;name&gt;</c>）。</summary>
    public static string ResolvePipeName() => ResolveName(ReadEnvironment(PipeEnvironmentVariable), DefaultPipeName);

    /// <summary>共享内存对象名。</summary>
    public static string ResolveMappingName() => ResolveName(ReadEnvironment(MappingEnvironmentVariable), DefaultMappingName);

    /// <summary>在场状态管道基名。</summary>
    public static string ResolveStatePipeName() => ResolveName(ReadEnvironment(StatePipeEnvironmentVariable), DefaultStatePipeName);

    /// <summary>环境变量为空 / 全空白时退回默认值（纯函数，单测覆盖）。</summary>
    public static string ResolveName(string? fromEnvironment, string fallback) =>
        string.IsNullOrWhiteSpace(fromEnvironment) ? fallback : fromEnvironment.Trim();

    /// <summary>给一个尺寸，返回不合格的原因；合格返回 null。</summary>
    public static string? ValidateFrame(int width, int height, int stride)
    {
        if (width <= 0 || height <= 0)
            return $"尺寸非法（{width}×{height}）";
        if (width > MaxWidth || height > MaxHeight)
            return $"尺寸超过上限（{width}×{height} > {MaxWidth}×{MaxHeight}）";
        if (stride != width * BytesPerPixel)
            return $"stride 必须等于 width×4（{stride} != {width * BytesPerPixel}）";

        var payload = (long)stride * height;
        if (payload > MaxPayloadBytes)
            return $"像素区过大（{payload} > {MaxPayloadBytes}）";

        return null;
    }

    private static string? ReadEnvironment(string name)
    {
        try
        {
            return Environment.GetEnvironmentVariable(name);
        }
        catch
        {
            return null;
        }
    }
}

/// <summary>
/// 一帧的包头（48 字节，小端）。字段偏移是协议的一部分：
/// C++ 侧 <c>weframe::PacketHeader</c> 用同一组偏移，且有 <c>static_assert</c> 与单测盯着。
/// </summary>
public readonly struct WinlogonWeFramePacket
{
    public WinlogonWeFramePacket(uint width, uint height, uint stride, uint payloadBytes, ulong frameSeq, ulong timestampMs)
    {
        Width = width;
        Height = height;
        Stride = stride;
        PayloadBytes = payloadBytes;
        FrameSeq = frameSeq;
        TimestampMs = timestampMs;
    }

    public uint Width { get; }
    public uint Height { get; }
    public uint Stride { get; }
    public uint PayloadBytes { get; }
    public ulong FrameSeq { get; }
    public ulong TimestampMs { get; }

    /// <summary>包头字节数（协议常量）。</summary>
    public static int Size => WinlogonWeFrame.PacketHeaderSize;

    /// <summary>写成 48 字节小端缓冲。</summary>
    public void WriteTo(Span<byte> destination)
    {
        if (destination.Length < Size)
            throw new ArgumentException($"包头需要 {Size} 字节，实际只有 {destination.Length} 字节", nameof(destination));

        BinaryPrimitives.WriteUInt32LittleEndian(destination[..4], WinlogonWeFrame.PacketMagic);
        BinaryPrimitives.WriteUInt16LittleEndian(destination.Slice(4, 2), WinlogonWeFrame.PacketVersion);
        BinaryPrimitives.WriteUInt16LittleEndian(destination.Slice(6, 2), 0);   // flags 保留
        BinaryPrimitives.WriteUInt32LittleEndian(destination.Slice(8, 4), Width);
        BinaryPrimitives.WriteUInt32LittleEndian(destination.Slice(12, 4), Height);
        BinaryPrimitives.WriteUInt32LittleEndian(destination.Slice(16, 4), Stride);
        BinaryPrimitives.WriteUInt32LittleEndian(destination.Slice(20, 4), PayloadBytes);
        BinaryPrimitives.WriteUInt64LittleEndian(destination.Slice(24, 8), FrameSeq);
        BinaryPrimitives.WriteUInt64LittleEndian(destination.Slice(32, 8), TimestampMs);
        BinaryPrimitives.WriteUInt64LittleEndian(destination.Slice(40, 8), 0);   // reserved 保留
    }

    /// <summary>从 48 字节小端缓冲解析（校验魔数 / 版本 / 长度）。</summary>
    public static bool TryRead(ReadOnlySpan<byte> source, out WinlogonWeFramePacket packet, out string? error)
    {
        packet = default;
        error = null;

        if (source.Length < Size)
        {
            error = $"包头不足 {Size} 字节（{source.Length}）";
            return false;
        }

        if (BinaryPrimitives.ReadUInt32LittleEndian(source[..4]) != WinlogonWeFrame.PacketMagic)
        {
            error = "魔数不匹配";
            return false;
        }

        if (BinaryPrimitives.ReadUInt16LittleEndian(source.Slice(4, 2)) != WinlogonWeFrame.PacketVersion)
        {
            error = "协议版本不匹配";
            return false;
        }

        var width = BinaryPrimitives.ReadUInt32LittleEndian(source.Slice(8, 4));
        var height = BinaryPrimitives.ReadUInt32LittleEndian(source.Slice(12, 4));
        var stride = BinaryPrimitives.ReadUInt32LittleEndian(source.Slice(16, 4));
        var payload = BinaryPrimitives.ReadUInt32LittleEndian(source.Slice(20, 4));

        packet = new WinlogonWeFramePacket(
            width, height, stride, payload,
            BinaryPrimitives.ReadUInt64LittleEndian(source.Slice(24, 8)),
            BinaryPrimitives.ReadUInt64LittleEndian(source.Slice(32, 8)));
        return true;
    }
}
