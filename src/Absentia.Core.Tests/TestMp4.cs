using System.Text;

namespace Absentia.Core.Tests;

/// <summary>
/// 手搓最小 mp4 头：<c>ftyp / moov / trak / tkhd / mdat</c> 的字节拼装器。
/// <para>
/// 单测不能依赖本机真实壁纸（CI 上没有 WE、没有那些 mp4），所以按 ISO/IEC 14496-12 的 box 结构
/// 造出「只有头」的文件 —— Mp4VideoSize 只读 moov，不需要任何真实音视频数据。
/// </para>
/// </summary>
internal static class TestMp4
{
    /// <summary>普通 box：size(4, 含头) + type(4) + payload。</summary>
    public static byte[] Box(string type, params byte[][] parts)
    {
        var bodyLength = parts.Sum(part => part.Length);
        var buffer = new byte[8 + bodyLength];
        WriteUInt32(buffer, 0, (uint)buffer.Length);
        Encoding.ASCII.GetBytes(type, 0, 4, buffer, 4);

        var offset = 8;
        foreach (var part in parts)
        {
            part.CopyTo(buffer, offset);
            offset += part.Length;
        }

        return buffer;
    }

    /// <summary>64 位长度的 box：size=1 + type(4) + largesize(8) + payload。</summary>
    public static byte[] LargeBox(string type, params byte[][] parts)
    {
        var bodyLength = parts.Sum(part => part.Length);
        var buffer = new byte[16 + bodyLength];
        WriteUInt32(buffer, 0, 1);
        Encoding.ASCII.GetBytes(type, 0, 4, buffer, 4);
        WriteUInt64(buffer, 8, (ulong)buffer.Length);

        var offset = 16;
        foreach (var part in parts)
        {
            part.CopyTo(buffer, offset);
            offset += part.Length;
        }

        return buffer;
    }

    /// <summary>tkhd：width / height 是最后 8 字节（16.16 定点数，大端）。</summary>
    public static byte[] Tkhd(int width, int height, byte version = 0)
    {
        // version 0 的时间字段 4 字节、version 1 的 8 字节：body 分别 84 / 96 字节
        var body = new byte[version == 1 ? 96 : 84];
        body[0] = version;

        var sizeOffset = version == 1 ? 88 : 76;
        WriteUInt32(body, sizeOffset, (uint)(width * 65536L));
        WriteUInt32(body, sizeOffset + 4, (uint)(height * 65536L));

        return Box("tkhd", body);
    }

    /// <summary>trak：一个假的 mdia + 真 tkhd（解析器只认 tkhd）。</summary>
    public static byte[] Trak(int width, int height, byte version = 0) =>
        Box("trak", Box("mdia", Box("hdlr", new byte[24])), Tkhd(width, height, version));

    /// <summary>moov：假的 mvhd + 若干 trak。</summary>
    public static byte[] Moov(params byte[][] traks) =>
        Box("moov", parts: new[] { Box("mvhd", new byte[100]) }.Concat(traks).ToArray());

    public static byte[] Ftyp() => Box("ftyp", Encoding.ASCII.GetBytes("isom"), new byte[4]);

    public static byte[] Mdat(int payloadBytes = 64) => Box("mdat", new byte[payloadBytes]);

    /// <summary>一个能读出 <paramref name="width"/> × <paramref name="height"/> 的完整（最小）mp4。</summary>
    public static byte[] MinimalMp4(int width, int height, byte version = 0) =>
        Concat(Ftyp(), Moov(Trak(width, height, version)), Mdat());

    public static byte[] Concat(params byte[][] parts)
    {
        var buffer = new byte[parts.Sum(part => part.Length)];
        var offset = 0;
        foreach (var part in parts)
        {
            part.CopyTo(buffer, offset);
            offset += part.Length;
        }

        return buffer;
    }

    public static void WriteUInt32(byte[] buffer, int offset, uint value)
    {
        buffer[offset] = (byte)(value >> 24);
        buffer[offset + 1] = (byte)(value >> 16);
        buffer[offset + 2] = (byte)(value >> 8);
        buffer[offset + 3] = (byte)value;
    }

    public static void WriteUInt64(byte[] buffer, int offset, ulong value)
    {
        WriteUInt32(buffer, offset, (uint)(value >> 32));
        WriteUInt32(buffer, offset + 4, (uint)value);
    }
}
