using System.Buffers.Binary;
using Absentia.Core;

namespace Absentia.Core.Tests;

/// <summary>
/// Winlogon 帧通道的线协议（<see cref="WinlogonWeFrame"/> / <see cref="WinlogonWeFramePacket"/>）。
/// </summary>
/// <remarks>
/// C++ 侧（cp/cp-test/WeFrameShared.h）用同一组字段偏移，并靠 <c>static_assert</c> 钉住 48 字节包头
/// 与 128 字节共享内存头。这里的断言就是「C# 写出来的字节、C++ 那头能原样读懂」的那份契约：
/// 改布局必须先改这组断言，再同步两边版本号。
/// </remarks>
public class WinlogonWeFrameProtocolTests
{
    [Fact]
    public void Limits_match_the_capture_downsample_ceiling()
    {
        Assert.Equal(2560, WinlogonWeFrame.MaxWidth);
        Assert.Equal(1440, WinlogonWeFrame.MaxHeight);
        Assert.Equal(4, WinlogonWeFrame.BytesPerPixel);
        Assert.Equal(2560L * 1440L * 4L, WinlogonWeFrame.MaxPayloadBytes);
        Assert.Equal(15.0, WinlogonWeFrame.TargetFramesPerSecond);
        Assert.Equal(3000, WinlogonWeFrame.StaleAfterMilliseconds);
    }

    [Fact]
    public void Names_default_to_the_global_mapping_and_pipe()
    {
        Assert.Equal("AbsentiaWeFrame", WinlogonWeFrame.DefaultPipeName);
        Assert.Equal(@"Global\AbsentiaWeFrame", WinlogonWeFrame.DefaultMappingName);
        Assert.Equal("AbsentiaState", WinlogonWeFrame.DefaultStatePipeName);

        // 环境变量为空 / 全空白 / null 都必须退回默认值（测试实例靠显式覆盖区分）
        Assert.Equal("x", WinlogonWeFrame.ResolveName(null, "x"));
        Assert.Equal("x", WinlogonWeFrame.ResolveName("", "x"));
        Assert.Equal("x", WinlogonWeFrame.ResolveName("   ", "x"));
        Assert.Equal("y", WinlogonWeFrame.ResolveName(" y ", "x"));
    }

    [Fact]
    public void Packet_header_is_exactly_48_bytes_with_the_documented_offsets()
    {
        var packet = new WinlogonWeFramePacket(
            width: 2560,
            height: 1080,
            stride: 2560 * 4,
            payloadBytes: 2560 * 4 * 1080,
            frameSeq: 0x1122334455667788,
            timestampMs: 0x99AABBCCDDEEFF00);

        var buffer = new byte[WinlogonWeFrame.PacketHeaderSize];
        packet.WriteTo(buffer);

        Assert.Equal(48, buffer.Length);

        // 0..3 魔数 'A','W','F','1'（小端）
        Assert.Equal(new byte[] { 0x41, 0x57, 0x46, 0x31 }, buffer[0..4]);
        // 4..5 协议版本 1，6..7 flags 保留 0
        Assert.Equal(WinlogonWeFrame.PacketVersion, BinaryPrimitives.ReadUInt16LittleEndian(buffer.AsSpan(4, 2)));
        Assert.Equal(1, BinaryPrimitives.ReadUInt16LittleEndian(buffer.AsSpan(4, 2)));
        Assert.Equal(0, BinaryPrimitives.ReadUInt16LittleEndian(buffer.AsSpan(6, 2)));
        // 8..11 宽 / 12..15 高 / 16..19 stride / 20..23 像素字节数（全部小端）
        Assert.Equal(2560u, BinaryPrimitives.ReadUInt32LittleEndian(buffer.AsSpan(8, 4)));
        Assert.Equal(1080u, BinaryPrimitives.ReadUInt32LittleEndian(buffer.AsSpan(12, 4)));
        Assert.Equal(10240u, BinaryPrimitives.ReadUInt32LittleEndian(buffer.AsSpan(16, 4)));
        Assert.Equal(10240u * 1080u, BinaryPrimitives.ReadUInt32LittleEndian(buffer.AsSpan(20, 4)));
        // 24..31 帧序号 / 32..39 时间戳 / 40..47 保留
        Assert.Equal(0x1122334455667788ul, BinaryPrimitives.ReadUInt64LittleEndian(buffer.AsSpan(24, 8)));
        Assert.Equal(0x99AABBCCDDEEFF00ul, BinaryPrimitives.ReadUInt64LittleEndian(buffer.AsSpan(32, 8)));
        Assert.Equal(0ul, BinaryPrimitives.ReadUInt64LittleEndian(buffer.AsSpan(40, 8)));
    }

    [Fact]
    public void Packet_header_round_trips()
    {
        var original = new WinlogonWeFramePacket(1920, 1080, 1920 * 4, 1920 * 4 * 1080, 42, 1_700_000_000_000);
        var buffer = new byte[WinlogonWeFrame.PacketHeaderSize];
        original.WriteTo(buffer);

        Assert.True(WinlogonWeFramePacket.TryRead(buffer, out var parsed, out var error), error);
        Assert.Equal(original.Width, parsed.Width);
        Assert.Equal(original.Height, parsed.Height);
        Assert.Equal(original.Stride, parsed.Stride);
        Assert.Equal(original.PayloadBytes, parsed.PayloadBytes);
        Assert.Equal(original.FrameSeq, parsed.FrameSeq);
        Assert.Equal(original.TimestampMs, parsed.TimestampMs);
    }

    [Fact]
    public void Packet_header_rejects_short_buffers_and_foreign_magics()
    {
        var buffer = new byte[WinlogonWeFrame.PacketHeaderSize];
        new WinlogonWeFramePacket(640, 480, 640 * 4, 640 * 4 * 480, 1, 2).WriteTo(buffer);

        Assert.False(WinlogonWeFramePacket.TryRead(buffer.AsSpan(0, 47), out _, out var shortError));
        Assert.False(string.IsNullOrEmpty(shortError));

        var corrupted = (byte[])buffer.Clone();
        corrupted[0] = 0x42;
        Assert.False(WinlogonWeFramePacket.TryRead(corrupted, out _, out var magicError));
        Assert.Equal("魔数不匹配", magicError);

        var wrongVersion = (byte[])buffer.Clone();
        BinaryPrimitives.WriteUInt16LittleEndian(wrongVersion.AsSpan(4, 2), 99);
        Assert.False(WinlogonWeFramePacket.TryRead(wrongVersion, out _, out var versionError));
        Assert.Equal("协议版本不匹配", versionError);
    }

    [Fact]
    public void WriteTo_needs_exactly_the_header_size()
    {
        var packet = new WinlogonWeFramePacket(16, 16, 64, 1024, 1, 1);
        Assert.Throws<ArgumentException>(() => packet.WriteTo(new byte[WinlogonWeFrame.PacketHeaderSize - 1]));
    }

    [Theory]
    [InlineData(2560, 1440)]
    [InlineData(1, 1)]
    [InlineData(1920, 1080)]
    public void ValidateFrame_accepts_frames_within_the_ceiling(int width, int height)
    {
        Assert.Null(WinlogonWeFrame.ValidateFrame(width, height, width * 4));
    }

    [Theory]
    [InlineData(2561, 1080)]
    [InlineData(2560, 1441)]
    [InlineData(0, 1080)]
    [InlineData(2560, 0)]
    [InlineData(-1, 10)]
    public void ValidateFrame_rejects_oversized_or_empty_frames(int width, int height)
    {
        Assert.NotNull(WinlogonWeFrame.ValidateFrame(width, height, Math.Max(0, width) * 4));
    }

    [Fact]
    public void ValidateFrame_rejects_a_stride_that_is_not_width_times_four()
    {
        Assert.NotNull(WinlogonWeFrame.ValidateFrame(1920, 1080, 1920 * 4 + 4));
        Assert.Null(WinlogonWeFrame.ValidateFrame(1920, 1080, 1920 * 4));
    }
}
