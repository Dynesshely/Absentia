using System.Text;

namespace Absentia.Core;

/// <summary>
/// 从 mp4 的文件头里读出视频的显示宽高（**不解码、不用 Media Foundation**）。
/// <para>
/// 为什么需要它：Wallpaper Engine 的 <c>preview.gif</c> / <c>preview.jpg</c> 是**正方形缩略图**
/// （本机实测 192×192、800×800），拿它当视频画面铺到 3413×1440 的锁屏画布上，比例一定错；
/// 只有知道视频真实宽高，编辑器才能按「真实视频会怎么铺」来预览。
/// </para>
/// <para>
/// 解析路径：顶层 box 里找 <c>moov</c> → 它的子 box 里找 <c>trak</c> → <c>trak</c> 的子 box 里找
/// <c>tkhd</c>，取 <c>tkhd</c> 末尾的 width / height（16.16 定点数、大端）。
/// 只读 moov（一般几十 KB），mdat 用 seek 直接跳过 —— 所以几百 MB 的壁纸文件也只是一次定位。
/// </para>
/// <para>
/// 失败一律返回 <c>false</c>（宽高 0），**绝不抛异常**：文件损坏、被独占占用、webm / mkv
/// （没有 <c>moov</c>，本机 WE 的 video 类型也可能是 webm）都只是「尺寸未知」，
/// 调用方退回默认铺法即可。
/// </para>
/// </summary>
public static class Mp4VideoSize
{
    /// <summary>普通 box 头：size(4) + type(4)。</summary>
    private const int BoxHeaderBytes = 8;

    /// <summary>单个文件最多看多少个顶层 box（防止坏文件里的环状 size 让循环停不下来）。</summary>
    private const int MaxTopLevelBoxes = 4096;

    /// <summary>moov 最多读这么大。正常 moov 只有几十 KB；超过这个数说明 size 字段是坏的。</summary>
    private const long MaxMoovBytes = 64L * 1024 * 1024;

    /// <summary>
    /// 读文件里的视频宽高；解析不出来时 <paramref name="width"/> / <paramref name="height"/> 为 0，
    /// 返回 <c>false</c>。
    /// </summary>
    public static bool TryRead(string? path, out int width, out int height)
    {
        width = 0;
        height = 0;

        if (string.IsNullOrWhiteSpace(path))
            return false;

        string fullPath;
        try
        {
            fullPath = Path.GetFullPath(path.Trim());
        }
        catch (Exception ex) when (IsRecoverable(ex))
        {
            return false;
        }

        try
        {
            // FileShare 放宽：WE / 播放器可能正开着同一个文件
            using var stream = new FileStream(
                fullPath, FileMode.Open, FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete, 4096, FileOptions.None);

            return TryRead(stream, out width, out height);
        }
        catch (Exception ex) when (IsRecoverable(ex))
        {
            return false;
        }
    }

    /// <summary>
    /// 从流的开头解析（可 seek 的流；从当前位置 0 开始读）。给单测用，也能直接喂 FileStream。
    /// </summary>
    public static bool TryRead(Stream? stream, out int width, out int height)
    {
        width = 0;
        height = 0;

        if (stream is null || !stream.CanRead || !stream.CanSeek)
            return false;

        try
        {
            stream.Position = 0;
            var fileLength = stream.Length;
            var header = new byte[16];
            var boxCount = 0;
            long position = 0;

            while (position + BoxHeaderBytes <= fileLength)
            {
                if (++boxCount > MaxTopLevelBoxes)
                    return false;

                if (!TryReadExactly(stream, position, header, BoxHeaderBytes))
                    return false;

                long boxSize = ReadUInt32BigEndian(header, 0);
                var type = ReadFourCc(header, 4);
                var headerSize = BoxHeaderBytes;

                if (boxSize == 1)
                {
                    // 64 位 size：紧跟一个 8 字节的大 size 字段
                    if (!TryReadExactly(stream, position + BoxHeaderBytes, header, 8))
                        return false;

                    var largeSize = ReadUInt64BigEndian(header, 0);
                    if (largeSize < 16 || largeSize > long.MaxValue)
                        return false;

                    boxSize = (long)largeSize;
                    headerSize = 16;
                }
                else if (boxSize == 0)
                {
                    // size = 0：这个 box 一直到文件末尾
                    boxSize = fileLength - position;
                }

                if (boxSize < headerSize)
                    return false;

                if (type == "moov")
                {
                    var bodyLength = boxSize - headerSize;
                    if (bodyLength <= 0 || bodyLength > MaxMoovBytes)
                        return false;

                    var body = new byte[bodyLength];
                    if (!TryReadExactly(stream, position + headerSize, body, body.Length))
                        return false;

                    return TryParseMoov(body, out width, out height);
                }

                var next = position + boxSize;
                if (next <= position)
                    return false;

                position = next;
            }

            return false;
        }
        catch (Exception ex) when (IsRecoverable(ex))
        {
            return false;
        }
    }

    // ---------------- 内部：box 遍历 ----------------

    /// <summary>在 moov 的字节里找第一个「有宽高」的 trak。</summary>
    private static bool TryParseMoov(ReadOnlySpan<byte> moov, out int width, out int height)
    {
        width = 0;
        height = 0;

        var position = 0;
        while (position + BoxHeaderBytes <= moov.Length)
        {
            if (!TryReadBoxHeader(moov, position, out var type, out var size, out var headerSize))
                return false;

            if (type == "trak"
                && TryParseTrak(moov.Slice(position + headerSize, size - headerSize), out var trackWidth, out var trackHeight))
            {
                width = trackWidth;
                height = trackHeight;
                return true;
            }

            position += size;
        }

        return false;
    }

    /// <summary>在 trak 的字节里找 tkhd（mp4 的 trak 只有一个 tkhd）。</summary>
    private static bool TryParseTrak(ReadOnlySpan<byte> trak, out int width, out int height)
    {
        width = 0;
        height = 0;

        var position = 0;
        while (position + BoxHeaderBytes <= trak.Length)
        {
            if (!TryReadBoxHeader(trak, position, out var type, out var size, out var headerSize))
                return false;

            if (type == "tkhd")
                return TryParseTkhd(trak.Slice(position + headerSize, size - headerSize), out width, out height);

            position += size;
        }

        return false;
    }

    /// <summary>
    /// 读一个 box 头。<paramref name="data"/> 是父 box 的字节，<paramref name="position"/> 是当前 box 起点，
    /// <paramref name="size"/> 是**整个 box 的字节数**（含头），<paramref name="headerSize"/> 是头的长度。
    /// </summary>
    private static bool TryReadBoxHeader(
        ReadOnlySpan<byte> data, int position, out string type, out int size, out int headerSize)
    {
        type = string.Empty;
        size = 0;
        headerSize = 0;

        if (position < 0 || position + BoxHeaderBytes > data.Length)
            return false;

        long boxSize = ReadUInt32BigEndian(data, position);
        type = ReadFourCc(data, position + 4);
        var header = BoxHeaderBytes;

        if (boxSize == 1)
        {
            if (position + 16 > data.Length)
                return false;

            var largeSize = ReadUInt64BigEndian(data, position + 8);
            if (largeSize < 16 || largeSize > int.MaxValue)
                return false;

            boxSize = (long)largeSize;
            header = 16;
        }
        else if (boxSize == 0)
        {
            boxSize = data.Length - position;
        }

        if (boxSize < header || boxSize > data.Length - position)
            return false;

        size = (int)boxSize;
        headerSize = header;
        return true;
    }

    /// <summary>
    /// tkhd：version(1) + flags(3) + [创建/修改时间、track_ID、保留、时长] + 保留(8) +
    /// layer(2) + alternate_group(2) + volume(2) + 保留(2) + matrix(36) + width(4) + height(4)。
    /// version 0 的时间字段是 4 字节、version 1 是 8 字节 —— 两者宽度差 12 字节，必须分开算。
    /// </summary>
    private static bool TryParseTkhd(ReadOnlySpan<byte> body, out int width, out int height)
    {
        width = 0;
        height = 0;

        if (body.Length < 4)
            return false;

        var version = body[0];

        // version/flags 之后到 matrix 之后的固定尾巴：
        //   version 0: 20（creation 4 / modification 4 / track_ID 4 / 保留 4 / duration 4）
        //   version 1: 32（creation 8 / modification 8 / track_ID 4 / 保留 4 / duration 8）
        var timeFieldsBytes = version == 1 ? 32 : 20;

        // version/flags(4) + 时间字段 + 保留(8)+layer(2)+alternate_group(2)+volume(2)+保留(2)+matrix(36)
        var sizeOffset = 4 + timeFieldsBytes + 52;
        if (body.Length < sizeOffset + 8)
            return false;

        var rawWidth = ReadUInt32BigEndian(body, sizeOffset) / 65536.0;
        var rawHeight = ReadUInt32BigEndian(body, sizeOffset + 4) / 65536.0;

        if (rawWidth is <= 0 or > 65536 || rawHeight is <= 0 or > 65536)
            return false;

        var roundedWidth = (int)Math.Round(rawWidth);
        var roundedHeight = (int)Math.Round(rawHeight);
        if (roundedWidth <= 0 || roundedHeight <= 0)
            return false;

        width = roundedWidth;
        height = roundedHeight;
        return true;
    }

    // ---------------- 内部：字节读取 ----------------

    private static bool TryReadExactly(Stream stream, long position, byte[] buffer, int count)
    {
        stream.Position = position;

        var read = 0;
        while (read < count)
        {
            var chunk = stream.Read(buffer, read, count - read);
            if (chunk <= 0)
                return false;

            read += chunk;
        }

        return true;
    }

    private static string ReadFourCc(ReadOnlySpan<byte> data, int offset) =>
        // box 类型都是 ASCII 四字符码；非 ASCII 的坏数据只会让比较失败，不影响健壮性
        Encoding.ASCII.GetString(data.Slice(offset, 4));

    private static uint ReadUInt32BigEndian(ReadOnlySpan<byte> data, int offset) =>
        ((uint)data[offset] << 24)
        | ((uint)data[offset + 1] << 16)
        | ((uint)data[offset + 2] << 8)
        | data[offset + 3];

    private static ulong ReadUInt64BigEndian(ReadOnlySpan<byte> data, int offset) =>
        ((ulong)ReadUInt32BigEndian(data, offset) << 32) | ReadUInt32BigEndian(data, offset + 4);

    private static bool IsRecoverable(Exception ex) =>
        ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException
            or PathTooLongException or System.Security.SecurityException or ObjectDisposedException;
}
