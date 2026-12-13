using System.Buffers.Binary;
using System.Text;

namespace Absentia.Core.Tests;

/// <summary>
/// 手搓 mpkg 字节的拼装器（与真实样本同样的结构：4 字节未知 + "PKGM" + 4 字节版本 + 条目数 + 条目表 + 数据区）。
/// <para>
/// 单测不能依赖本机真实的 57 MB 样本（CI 上没有那个文件），所以按实测格式造出最小包；
/// 解包 / 缓存逻辑只关心字节位置，不需要真的视频内容。
/// </para>
/// </summary>
internal static class TestMpkg
{
    /// <summary>样本里的版本字符串。</summary>
    public const string Version = "0014";

    /// <summary>样本里的 4 字节未知前缀（固定 08 00 00 00）。</summary>
    public static readonly byte[] UnknownPrefix = [0x08, 0x00, 0x00, 0x00];

    /// <summary>一个条目：名称 + 数据。</summary>
    public sealed record Entry(string Name, byte[] Data);

    /// <summary>按 <see cref="Version"/> 造一个合法包。</summary>
    public static byte[] Build(params Entry[] entries) => Build(Version, entries);

    /// <summary>造一个合法包（可指定版本字符串，用来测「未知版本」）。</summary>
    public static byte[] Build(string version, params Entry[] entries)
    {
        using var stream = new MemoryStream();

        stream.Write(UnknownPrefix);
        stream.Write(Encoding.ASCII.GetBytes("PKGM"));
        stream.Write(Encoding.ASCII.GetBytes(version.Length == 4 ? version : version.PadRight(4).Substring(0, 4)));
        WriteUInt32(stream, (uint)entries.Length);

        // 条目表长度 = Σ(4 字节名称长度 + 名称 + 8 字节偏移/大小)
        var tableLength = entries.Sum(entry => 4 + Encoding.UTF8.GetByteCount(entry.Name) + 8);
        var dataOffset = 16 + tableLength;

        var running = 0;
        foreach (var entry in entries)
        {
            var nameBytes = Encoding.UTF8.GetBytes(entry.Name);
            WriteUInt32(stream, (uint)nameBytes.Length);
            stream.Write(nameBytes);
            WriteUInt32(stream, (uint)running);
            WriteUInt32(stream, (uint)entry.Data.Length);
            running += entry.Data.Length;
        }

        if (stream.Position != dataOffset)
            throw new InvalidOperationException("测试用的 mpkg 条目表算错了");

        foreach (var entry in entries)
            stream.Write(entry.Data);

        return stream.ToArray();
    }

    /// <summary>用给定的头字段 + 原始尾部字节造一个包（用来测坏 magic / 坏条目数等）。</summary>
    public static byte[] Raw(string magic, string version, uint count, byte[] tail)
    {
        using var stream = new MemoryStream();
        stream.Write(UnknownPrefix);
        stream.Write(Encoding.ASCII.GetBytes(magic.PadRight(4).Substring(0, 4)));
        stream.Write(Encoding.ASCII.GetBytes(version.PadRight(4).Substring(0, 4)));
        WriteUInt32(stream, count);
        stream.Write(tail);
        return stream.ToArray();
    }

    /// <summary>只造一条原始条目（名称长度 + 名称 + 偏移 + 大小），供手工拼坏包用。</summary>
    public static byte[] RawEntry(string name, uint offset, uint size)
    {
        using var stream = new MemoryStream();
        var nameBytes = Encoding.UTF8.GetBytes(name);
        WriteUInt32(stream, (uint)nameBytes.Length);
        stream.Write(nameBytes);
        WriteUInt32(stream, offset);
        WriteUInt32(stream, size);
        return stream.ToArray();
    }

    /// <summary>把一段字节从指定位置改掉（测坏 magic 之类的场景）。</summary>
    public static byte[] Patch(byte[] source, int offset, params byte[] patch)
    {
        var copy = (byte[])source.Clone();
        patch.CopyTo(copy, offset);
        return copy;
    }

    /// <summary>把 <paramref name="count"/> 写进第 12 字节的条目数位置。</summary>
    public static byte[] WithEntryCount(byte[] source, uint count)
    {
        var copy = (byte[])source.Clone();
        BinaryPrimitives.WriteUInt32LittleEndian(copy.AsSpan(12, 4), count);
        return copy;
    }

    /// <summary>从一个 UTF-8 字符串造条目数据。</summary>
    public static byte[] Utf8(string text) => Encoding.UTF8.GetBytes(text);

    private static void WriteUInt32(Stream stream, uint value)
    {
        Span<byte> buffer = stackalloc byte[4];
        BinaryPrimitives.WriteUInt32LittleEndian(buffer, value);
        stream.Write(buffer);
    }
}
