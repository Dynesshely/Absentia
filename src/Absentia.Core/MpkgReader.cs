using System.Buffers.Binary;
using System.Text;

using Absentia.Core.Localization;

namespace Absentia.Core;

/// <summary>mpkg 里的一个条目：名称 + 在数据区里的偏移 / 大小（偏移相对于数据区起点，不是文件开头）。</summary>
public sealed record MpkgEntry(string Name, long Offset, long Size)
{
    /// <summary>条目在数据区里的结束位置（相对数据区起点）。</summary>
    public long End => Offset + Size;
}

/// <summary>解包类操作的结果：失败时带一句给人看的中文原因，不抛异常。</summary>
public readonly record struct MpkgOperationResult(bool Success, string Error)
{
    public static MpkgOperationResult Ok => new(true, string.Empty);

    public static MpkgOperationResult Fail(string error) => new(false, error);
}

/// <summary>打开 mpkg 的结果：失败时 <see cref="Archive"/> 为 null，<see cref="Error"/> 说明原因。</summary>
public sealed class MpkgReadResult
{
    private MpkgReadResult(bool success, MpkgArchive? archive, string error)
    {
        Success = success;
        Archive = archive;
        Error = error;
    }

    public bool Success { get; }

    public MpkgArchive? Archive { get; }

    /// <summary>失败原因（中文，可直接显示在界面上）；成功时为空字符串。</summary>
    public string Error { get; }

    public static MpkgReadResult Ok(MpkgArchive archive) => new(true, archive, string.Empty);

    public static MpkgReadResult Fail(string error) => new(false, null, error);
}

/// <summary>
/// 解析完成的 mpkg：条目表 + 数据区起点，可以按条目名读小块数据或解包到文件。
/// <para>
/// 格式（WE 移动端「预渲染为视频」导出的包，本机实测样本 57 MB / 4 个条目）：
/// </para>
/// <code>
/// offset 0  : 4 字节（未知，样本里固定 08 00 00 00）
/// offset 4  : "PKGM"
/// offset 8  : 4 字节版本字符串，样本是 "0014"
/// offset 12 : uint32（小端）文件数 N
/// 然后 N 个条目，每个：
///   uint32 名称长度
///   bytes  名称（UTF-8，如 preview.jpg / project.json / scene.json / wallpaper.mp4）
///   uint32 偏移（相对于数据区起点）
///   uint32 大小
/// 数据区起点 = 条目表之后的位置（样本 110）
/// </code>
/// </summary>
public sealed class MpkgArchive
{
    internal MpkgArchive(string path, string version, long dataOffset, IReadOnlyList<MpkgEntry> entries, long fileLength)
    {
        Path = path;
        Version = version;
        DataOffset = dataOffset;
        Entries = entries;
        FileLength = fileLength;
    }

    /// <summary>mpkg 的绝对路径。</summary>
    public string Path { get; }

    /// <summary>版本字符串（目前只认 <c>0014</c>）。</summary>
    public string Version { get; }

    /// <summary>数据区起点在文件里的绝对偏移。</summary>
    public long DataOffset { get; }

    /// <summary>文件总长度。</summary>
    public long FileLength { get; }

    /// <summary>按条目表顺序给出的全部条目。</summary>
    public IReadOnlyList<MpkgEntry> Entries { get; }

    /// <summary>
    /// 列出全部条目（条目名 / 偏移 / 大小）。与 <see cref="Entries"/> 同一份数据，
    /// 单独给出这个方法是为了让「列出包里有什么」这件事有个直白的入口（排查 / 界面提示都用它）。
    /// </summary>
    public IReadOnlyList<MpkgEntry> List() => Entries;

    /// <summary>按名称找条目（大小写不敏感）；没有时返回 null。</summary>
    public MpkgEntry? Find(string? name)
    {
        if (string.IsNullOrWhiteSpace(name))
            return null;

        foreach (var entry in Entries)
        {
            if (string.Equals(entry.Name, name.Trim(), StringComparison.OrdinalIgnoreCase))
                return entry;
        }

        return null;
    }

    /// <summary>
    /// 把一个小条目整体读进内存（典型用途：mpkg 里的 <c>project.json</c>）。
    /// 条目不存在、超过 <paramref name="maxBytes"/>、文件读失败都返回 null，不抛异常。
    /// </summary>
    public byte[]? ReadEntryBytes(string? name, long maxBytes = 4L * 1024 * 1024)
    {
        var entry = Find(name);
        if (entry is null || entry.Size <= 0 || entry.Size > maxBytes || entry.Size > int.MaxValue)
            return null;

        try
        {
            using var stream = new FileStream(Path, FileMode.Open, FileAccess.Read, FileShare.Read);
            if (DataOffset + entry.Offset + entry.Size > stream.Length)
                return null;

            var buffer = new byte[entry.Size];
            stream.Position = DataOffset + entry.Offset;
            return stream.ReadAtLeast(buffer, buffer.Length, throwOnEndOfStream: false) == buffer.Length
                ? buffer
                : null;
        }
        catch (Exception ex) when (MpkgReader.IsRecoverable(ex))
        {
            Log.Warn($"mpkg 条目读取失败：{Path} -> {name} - {ex.Message}");
            return null;
        }
    }

    /// <summary>
    /// 解包一个条目到 <paramref name="destPath"/>。先写 <c>destPath + ".part"</c> 再原子替换，
    /// 中途失败不会留下一个「看起来解完了」的半截文件（缓存的新鲜度判断依赖文件大小）。
    /// </summary>
    /// <param name="name">条目名（大小写不敏感）。</param>
    /// <param name="destPath">目标文件绝对路径（目录不存在会自动创建）。</param>
    /// <param name="progress">解包进度 0~1（可选）。由调用方决定是否切回 UI 线程。</param>
    public MpkgOperationResult Extract(string? name, string? destPath, IProgress<double>? progress = null)
    {
        var entry = Find(name);
        if (entry is null)
            return MpkgOperationResult.Fail(CoreLoc.Format("mpkgReader.entryMissingFormat", "mpkg 里没有 {0}", name));

        if (string.IsNullOrWhiteSpace(destPath))
            return MpkgOperationResult.Fail(CoreLoc.Get("mpkgReader.noDestPath", "没有指定解包目标路径"));

        string fullPath;
        try
        {
            fullPath = System.IO.Path.GetFullPath(destPath.Trim());
        }
        catch (Exception ex) when (MpkgReader.IsRecoverable(ex))
        {
            return MpkgOperationResult.Fail(CoreLoc.Get("mpkgReader.invalidDestPathPrefix", "解包目标路径不合法：") + ex.Message + ex.Message);
        }

        var directory = System.IO.Path.GetDirectoryName(fullPath);
        var tempPath = fullPath + ".part";

        try
        {
            // 先按文件当前长度确认数据完整：不完整就一个字节都不写，免得留下半截 .part
            if (new FileInfo(Path).Length < DataOffset + entry.Offset + entry.Size)
                return MpkgOperationResult.Fail(CoreLoc.Format("mpkgReader.truncatedEntryFormat", "mpkg 被截断：条目 {0} 超出了文件末尾", entry.Name));

            if (!string.IsNullOrEmpty(directory))
                Directory.CreateDirectory(directory);

            using (var source = new FileStream(Path, FileMode.Open, FileAccess.Read, FileShare.Read))
            using (var target = new FileStream(tempPath, FileMode.Create, FileAccess.Write, FileShare.None))
            {
                source.Position = DataOffset + entry.Offset;

                var buffer = new byte[Math.Min(MpkgReader.CopyBufferSize, Math.Max(1, (int)Math.Min(int.MaxValue, entry.Size)))];
                var remaining = entry.Size;
                while (remaining > 0)
                {
                    var want = (int)Math.Min(buffer.Length, remaining);
                    var read = source.Read(buffer, 0, want);
                    if (read <= 0)
                        throw new IOException(CoreLoc.Format("mpkgReader.truncatedEntryDataFormat", "mpkg 被截断：条目 {0} 的数据提前结束", entry.Name));

                    target.Write(buffer, 0, read);
                    remaining -= read;
                    progress?.Report(1.0 - (double)remaining / entry.Size);
                }
            }

            File.Move(tempPath, fullPath, overwrite: true);
            progress?.Report(1.0);
            return MpkgOperationResult.Ok;
        }
        catch (Exception ex) when (MpkgReader.IsRecoverable(ex))
        {
            TryDelete(tempPath);
            return MpkgOperationResult.Fail(CoreLoc.Format("mpkgReader.extractEntryFailedFormat", "解包 {0} 失败：{1}", entry.Name, ex.Message));
        }
    }

    private static void TryDelete(string path)
    {
        try
        {
            if (File.Exists(path))
                File.Delete(path);
        }
        catch (Exception ex) when (MpkgReader.IsRecoverable(ex))
        {
            // 临时文件删不掉不影响结果，最多留一个 .part
        }
    }
}

/// <summary>
/// Wallpaper Engine <c>.mpkg</c> 的只读解析器。
/// <para>
/// 用途：WE 移动端可以把 <c>type: Scene</c> 的场景壁纸**预渲染成视频**导出成 mpkg，包里
/// <c>wallpaper.mp4</c> 就是能直接播的动态画面。WE 不支持自动导出，只能用户手动导出后由
/// <c>WallpaperEngineVideoPickerWindow</c> 的「从 .mpkg 导入…」导入。
/// </para>
/// <para>
/// 健壮性（也是单测重点）：坏文件 / 截断 / 未知版本 / 非法 UTF-8 条目名一律返回
/// <see cref="MpkgReadResult.Fail"/>，**不抛异常** —— 用户随手拖进来一个同名文件也不该让设置窗口崩掉。
/// </para>
/// </summary>
public static class MpkgReader
{
    /// <summary>magic 在文件头里的偏移。</summary>
    public const int MagicOffset = 4;

    /// <summary>版本字符串在文件头里的偏移。</summary>
    public const int VersionOffset = 8;

    /// <summary>条目数在文件头里的偏移。</summary>
    public const int EntryCountOffset = 12;

    /// <summary>固定头长度：4 字节未知 + PKGM + 4 字节版本 + 4 字节条目数。</summary>
    public const int HeaderSize = 16;

    /// <summary>magic。</summary>
    public const string Magic = "PKGM";

    /// <summary>目前认识的版本（本机实测样本）。其它版本一律视为不支持。</summary>
    public const string SupportedVersion = "0014";

    /// <summary>条目数上限（防御损坏文件里一个荒唐的条目数把内存吃光）。</summary>
    public const int MaxEntryCount = 4096;

    /// <summary>单个条目名的字节上限。</summary>
    public const int MaxNameBytes = 1024;

    /// <summary>解包时的拷贝缓冲（1 MiB）。</summary>
    public const int CopyBufferSize = 1 << 20;

    private static readonly UTF8Encoding StrictUtf8 = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);

    /// <summary>打开一个 mpkg 文件。文件不存在 / 读不了 / 格式不对都返回失败结果。</summary>
    public static MpkgReadResult Open(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
            return MpkgReadResult.Fail(CoreLoc.Get("mpkgReader.noPath", "没有指定 mpkg 路径"));

        string fullPath;
        try
        {
            fullPath = System.IO.Path.GetFullPath(path.Trim());
        }
        catch (Exception ex) when (IsRecoverable(ex))
        {
            return MpkgReadResult.Fail(CoreLoc.Get("mpkgReader.invalidPathPrefix", "mpkg 路径不合法：") + ex.Message + ex.Message);
        }

        try
        {
            if (!File.Exists(fullPath))
                return MpkgReadResult.Fail(CoreLoc.Get("mpkgReader.fileNotFoundPrefix", "找不到这个 mpkg 文件：") + fullPath + fullPath);

            using var stream = new FileStream(fullPath, FileMode.Open, FileAccess.Read, FileShare.Read);
            return Parse(stream, fullPath);
        }
        catch (Exception ex) when (IsRecoverable(ex))
        {
            return MpkgReadResult.Fail(CoreLoc.Get("mpkgReader.readFailedPrefix", "读取 mpkg 失败：") + ex.Message + ex.Message);
        }
    }

    /// <summary>从流里解析（单测直接喂 <see cref="MemoryStream"/>，不必落盘）。</summary>
    public static MpkgReadResult Parse(Stream stream, string path)
    {
        ArgumentNullException.ThrowIfNull(stream);

        try
        {
            if (!stream.CanRead || !stream.CanSeek)
                return MpkgReadResult.Fail(CoreLoc.Get("mpkgReader.seekRequired", "mpkg 必须能按位置读取（流不支持 Seek）"));

            var length = stream.Length;
            if (length < HeaderSize)
                return MpkgReadResult.Fail(CoreLoc.Format("mpkgReader.tooSmallFormat", "mpkg 文件太小（{0} 字节），不是有效的壁纸包", length));

            Span<byte> header = stackalloc byte[HeaderSize];
            stream.Position = 0;
            if (stream.ReadAtLeast(header, HeaderSize, throwOnEndOfStream: false) < HeaderSize)
                return MpkgReadResult.Fail(CoreLoc.Get("mpkgReader.headerIncomplete", "mpkg 头不完整"));

            var magic = Encoding.ASCII.GetString(header.Slice(MagicOffset, 4));
            if (!string.Equals(magic, Magic, StringComparison.Ordinal))
                return MpkgReadResult.Fail(CoreLoc.Get("mpkgReader.badMagic", "不是 Wallpaper Engine 的 mpkg（文件头里没有 PKGM）"));

            var version = Encoding.ASCII.GetString(header.Slice(VersionOffset, 4));
            if (!string.Equals(version, SupportedVersion, StringComparison.Ordinal))
                return MpkgReadResult.Fail(CoreLoc.Format("mpkgReader.unsupportedVersionFormat", "不支持的 mpkg 版本：{0}（目前只认识 {1}）", version, SupportedVersion));

            var declared = BinaryPrimitives.ReadUInt32LittleEndian(header.Slice(EntryCountOffset, 4));
            if (declared > MaxEntryCount)
                return MpkgReadResult.Fail(CoreLoc.Format("mpkgReader.badEntryCountFormat", "mpkg 的条目数异常：{0}", declared));

            var count = (int)declared;
            var entries = new List<MpkgEntry>(count);
            var nameLengthBuffer = new byte[4];
            var offsetBuffer = new byte[8];

            for (var index = 0; index < count; index++)
            {
                if (stream.ReadAtLeast(nameLengthBuffer, 4, throwOnEndOfStream: false) < 4)
                    return MpkgReadResult.Fail(CoreLoc.Get("mpkgReader.truncatedNameLength", "mpkg 的条目表被截断（读名称长度时到了文件末尾）"));

                var nameLength = BinaryPrimitives.ReadUInt32LittleEndian(nameLengthBuffer);
                if (nameLength == 0 || nameLength > MaxNameBytes)
                    return MpkgReadResult.Fail(CoreLoc.Format("mpkgReader.badNameLengthFormat", "mpkg 第 {0} 个条目的名称长度异常：{1}", index + 1, nameLength));

                var nameBytes = new byte[(int)nameLength];
                if (stream.ReadAtLeast(nameBytes, nameBytes.Length, throwOnEndOfStream: false) < nameBytes.Length)
                    return MpkgReadResult.Fail(CoreLoc.Get("mpkgReader.truncatedName", "mpkg 的条目表被截断（读名称时到了文件末尾）"));

                string name;
                try
                {
                    name = StrictUtf8.GetString(nameBytes);
                }
                catch (DecoderFallbackException)
                {
                    return MpkgReadResult.Fail(CoreLoc.Format("mpkgReader.invalidUtf8Format", "mpkg 第 {0} 个条目的名称不是合法的 UTF-8", index + 1));
                }

                if (name.Trim().Length == 0)
                    return MpkgReadResult.Fail(CoreLoc.Format("mpkgReader.emptyNameFormat", "mpkg 第 {0} 个条目的名称为空", index + 1));

                if (stream.ReadAtLeast(offsetBuffer, 8, throwOnEndOfStream: false) < 8)
                    return MpkgReadResult.Fail(CoreLoc.Get("mpkgReader.truncatedEntryTable", "mpkg 的条目表被截断（读偏移 / 大小时到了文件末尾）"));

                var offset = BinaryPrimitives.ReadUInt32LittleEndian(offsetBuffer.AsSpan(0, 4));
                var size = BinaryPrimitives.ReadUInt32LittleEndian(offsetBuffer.AsSpan(4, 4));
                entries.Add(new MpkgEntry(name, offset, size));
            }

            var dataOffset = stream.Position;
            var dataAvailable = length - dataOffset;
            if (dataAvailable < 0)
                return MpkgReadResult.Fail(CoreLoc.Get("mpkgReader.entryTableBeyondEnd", "mpkg 的条目表超出了文件末尾"));

            foreach (var entry in entries)
            {
                if (entry.End > dataAvailable)
                {
                    return MpkgReadResult.Fail(
                        CoreLoc.Format("mpkgReader.truncatedDataFormat", "mpkg 被截断：条目 {0} 需要 {1} 字节，数据区只有 {2} 字节", entry.Name, entry.End, dataAvailable));
                }
            }

            return MpkgReadResult.Ok(new MpkgArchive(path, version, dataOffset, entries, length));
        }
        catch (Exception ex) when (IsRecoverable(ex))
        {
            return MpkgReadResult.Fail(CoreLoc.Get("mpkgReader.parseFailedPrefix", "解析 mpkg 失败：") + ex.Message + ex.Message);
        }
    }

    /// <summary>只读 / 非法数据这类「可恢复」异常：一律翻译成失败结果，不往上抛。</summary>
    internal static bool IsRecoverable(Exception ex) =>
        ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException
            or PathTooLongException or System.Security.SecurityException or DecoderFallbackException;
}
