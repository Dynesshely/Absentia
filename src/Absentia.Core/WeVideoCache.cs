using System.Text;
using System.Text.Json;

using Absentia.Core.Localization;

namespace Absentia.Core;

/// <summary>
/// 解包缓存的「新鲜度」键：mpkg 绝对路径 + 文件大小 + 最后写入时间（UTC Ticks）。
/// <para>
/// 为什么是这三项：用户手动导出 mpkg 后可能覆盖同名文件（重新预渲染），只按文件名判断会播到旧视频；
/// 加上大小与修改时间就能识别「这个 mpkg 换了」。三项全匹配才算命中缓存，否则重新解包。
/// </para>
/// </summary>
public sealed record MpkgCacheKey(string MpkgPath, long Size, long LastWriteUtcTicks)
{
    /// <summary>两个键是否指向同一份 mpkg（路径按 Windows 习惯大小写不敏感）。</summary>
    public bool Matches(MpkgCacheKey? other) =>
        other is not null
        && string.Equals(MpkgPath, other.MpkgPath, StringComparison.OrdinalIgnoreCase)
        && Size == other.Size
        && LastWriteUtcTicks == other.LastWriteUtcTicks;
}

/// <summary>缓存目录里 <c>mpkg.json</c> 记录的内容：哪份 mpkg 解出来的、视频多大、标题是什么。</summary>
public sealed record MpkgCacheMetadata(
    MpkgCacheKey Key,
    long VideoSize,
    string Title,
    string? PreviewFileName);

/// <summary>
/// 从 mpkg 解出来的 <c>wallpaper.mp4</c> 的落地缓存：<c>%ProgramData%\Absentia\we-video-cache\&lt;mpkg 文件名去扩展名&gt;\</c>。
/// <para>
/// 为什么缓存到 ProgramData 而不是临时目录：mp4 动辄几十 MB，每次打开设置窗口都重新解包既慢又费盘；
/// 而且设置里存的是缓存文件的绝对路径，文件被清掉锁屏就播不了。放机器级目录也符合 Absentia
/// 其它机器级数据（<c>hid-profiles</c> / <c>pwd.bin</c>）的位置约定。
/// </para>
/// <para>
/// 目录名按需求取「mpkg 文件名去扩展名」（如 <c>3258032485</c>）。同名 mpkg 换了内容时靠
/// <see cref="MpkgCacheKey"/> 判新鲜度并重新解包覆盖，不会拿旧视频冒充新包。
/// </para>
/// </summary>
public static class WeVideoCache
{
    /// <summary>缓存目录上一层的 Absentia 机器级目录名。</summary>
    public const string ProductFolderName = "Absentia";

    /// <summary>缓存根目录名。</summary>
    public const string FolderName = "we-video-cache";

    /// <summary>mpkg 里要解包的视频条目名。</summary>
    public const string VideoFileName = "wallpaper.mp4";

    /// <summary>记录缓存来源与新鲜度的元数据文件名（放在每个 mpkg 的子目录里）。</summary>
    public const string MetadataFileName = "mpkg.json";

    /// <summary>元数据格式版本：结构变化时递增，旧格式一律当过期处理（重新解包）。</summary>
    public const int MetadataVersion = 1;

    private static readonly string DefaultRootPath = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData),
        ProductFolderName,
        FolderName);

    /// <summary>默认缓存根：<c>%ProgramData%\Absentia\we-video-cache</c>。</summary>
    public static string DefaultRoot => DefaultRootPath;

    /// <summary>测试 / 排查时可以显式指定缓存根；传空就用 <see cref="DefaultRoot"/>。</summary>
    public static string ResolveRoot(string? root) =>
        string.IsNullOrWhiteSpace(root) ? DefaultRoot : Path.GetFullPath(root.Trim());

    /// <summary>某个 mpkg 的缓存子目录名：「mpkg 文件名去扩展名」，非法文件名字符换成下划线。</summary>
    public static string FolderNameFor(string mpkgPath)
    {
        string name;
        try
        {
            name = Path.GetFileNameWithoutExtension(Path.GetFullPath(mpkgPath));
        }
        catch (Exception ex) when (MpkgReader.IsRecoverable(ex))
        {
            name = Path.GetFileNameWithoutExtension(mpkgPath) ?? string.Empty;
        }

        if (string.IsNullOrWhiteSpace(name))
            return "mpkg";

        var invalid = Path.GetInvalidFileNameChars();
        var builder = new StringBuilder(name.Length);
        foreach (var ch in name)
            builder.Append(invalid.Contains(ch) ? '_' : ch);

        var text = builder.ToString().Trim().TrimEnd('.');
        if (text.Length == 0)
            return "mpkg";

        return text.Length > 120 ? text[..120] : text;
    }

    /// <summary>某个 mpkg 的缓存子目录绝对路径。</summary>
    public static string DirectoryFor(string mpkgPath, string? root = null) =>
        Path.Combine(ResolveRoot(root), FolderNameFor(mpkgPath));

    /// <summary>解包出来的视频应该落在哪（<c>...\&lt;name&gt;\wallpaper.mp4</c>）。</summary>
    public static string VideoPathFor(string mpkgPath, string? root = null) =>
        Path.Combine(DirectoryFor(mpkgPath, root), VideoFileName);

    /// <summary>某个 mpkg 的元数据文件路径（<c>...\&lt;name&gt;\mpkg.json</c>）。</summary>
    public static string MetadataPathFor(string mpkgPath, string? root = null) =>
        Path.Combine(DirectoryFor(mpkgPath, root), MetadataFileName);

    /// <summary>
    /// 按 mpkg 的当前文件信息生成新鲜度键。文件不存在 / 路径非法时返回 false 并给出中文原因。
    /// </summary>
    public static bool TryCreateKey(string? mpkgPath, out MpkgCacheKey? key, out string error)
    {
        key = null;
        error = string.Empty;

        if (string.IsNullOrWhiteSpace(mpkgPath))
        {
            error = CoreLoc.Get("mpkgReader.noPath", "没有指定 mpkg 路径");
            return false;
        }

        string fullPath;
        try
        {
            fullPath = Path.GetFullPath(mpkgPath.Trim());
        }
        catch (Exception ex) when (MpkgReader.IsRecoverable(ex))
        {
            error = CoreLoc.Get("mpkgReader.invalidPathPrefix", "mpkg 路径不合法：") + ex.Message + ex.Message;
            return false;
        }

        try
        {
            var info = new FileInfo(fullPath);
            if (!info.Exists)
            {
                error = CoreLoc.Get("mpkgReader.fileNotFoundPrefix", "找不到这个 mpkg 文件：") + fullPath + fullPath;
                return false;
            }

            key = new MpkgCacheKey(fullPath, info.Length, info.LastWriteTimeUtc.Ticks);
            return true;
        }
        catch (Exception ex) when (MpkgReader.IsRecoverable(ex))
        {
            error = CoreLoc.Get("weCache.fileInfoFailedPrefix", "读取 mpkg 文件信息失败：") + ex.Message + ex.Message;
            return false;
        }
    }

    /// <summary>
    /// 缓存是否可直接用：元数据存在且与 <paramref name="key"/> 完全匹配，视频文件存在且大小等于记录值。
    /// 任何一项对不上（没解过 / mpkg 变了 / 解到一半 / 视频被删）都返回 false，调用方重新解包。
    /// </summary>
    public static bool IsFresh(MpkgCacheKey? key, string? root = null)
    {
        if (key is null || string.IsNullOrWhiteSpace(key.MpkgPath))
            return false;

        var metadata = ReadMetadata(key.MpkgPath, root);
        if (metadata is null || !metadata.Key.Matches(key) || metadata.VideoSize <= 0)
            return false;

        try
        {
            var video = new FileInfo(VideoPathFor(key.MpkgPath, root));
            return video.Exists && video.Length == metadata.VideoSize;
        }
        catch (Exception ex) when (MpkgReader.IsRecoverable(ex))
        {
            return false;
        }
    }

    /// <summary>读某个 mpkg 的元数据；没有 / 坏了 / 版本不对都返回 null（当作过期）。</summary>
    public static MpkgCacheMetadata? ReadMetadata(string mpkgPath, string? root = null)
    {
        if (string.IsNullOrWhiteSpace(mpkgPath))
            return null;

        try
        {
            return ReadMetadataFile(MetadataPathFor(mpkgPath, root));
        }
        catch (Exception ex) when (MpkgReader.IsRecoverable(ex))
        {
            return null;
        }
    }

    /// <summary>直接读一个元数据文件（缓存扫描按目录枚举时用）。坏文件返回 null，不抛异常。</summary>
    public static MpkgCacheMetadata? ReadMetadataFile(string? metadataPath)
    {
        if (string.IsNullOrWhiteSpace(metadataPath))
            return null;

        try
        {
            if (!File.Exists(metadataPath))
                return null;

            using var document = JsonDocument.Parse(File.ReadAllText(metadataPath), new JsonDocumentOptions
            {
                AllowTrailingCommas = true,
                CommentHandling = JsonCommentHandling.Skip,
            });

            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
                return null;

            if (ReadInt64(root, "version") != MetadataVersion)
                return null;

            var mpkgPath = ReadString(root, "mpkgPath");
            var mpkgSize = ReadInt64(root, "mpkgSize") ?? 0;
            var ticks = ReadInt64(root, "mpkgLastWriteUtcTicks") ?? 0;
            var videoSize = ReadInt64(root, "videoSize") ?? 0;
            if (string.IsNullOrWhiteSpace(mpkgPath) || mpkgSize <= 0 || videoSize <= 0)
                return null;

            return new MpkgCacheMetadata(
                new MpkgCacheKey(mpkgPath.Trim(), mpkgSize, ticks),
                videoSize,
                ReadString(root, "title") ?? string.Empty,
                ReadString(root, "preview"));
        }
        catch (Exception ex) when (MpkgReader.IsRecoverable(ex) || ex is JsonException)
        {
            return null;
        }
    }

    /// <summary>
    /// 解包成功后写元数据（标记「这份缓存对应哪份 mpkg」）。写失败只记日志、返回 false ——
    /// 缓存文件本身已经可用，只是下次会重新解包一次。
    /// </summary>
    public static bool WriteMetadata(
        MpkgCacheKey key,
        long videoSize,
        string title,
        string? previewFileName,
        string? root = null)
    {
        ArgumentNullException.ThrowIfNull(key);

        try
        {
            var path = MetadataPathFor(key.MpkgPath, root);
            var directory = Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(directory))
                Directory.CreateDirectory(directory);

            var payload = new MetadataPayload(
                MetadataVersion,
                key.MpkgPath,
                key.Size,
                key.LastWriteUtcTicks,
                videoSize,
                title ?? string.Empty,
                string.IsNullOrWhiteSpace(previewFileName) ? null : previewFileName.Trim(),
                DateTime.UtcNow.ToString("o"));

            File.WriteAllText(
                path,
                JsonSerializer.Serialize(payload, new JsonSerializerOptions
                {
                    WriteIndented = true,
                    PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
                }),
                new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));

            return true;
        }
        catch (Exception ex) when (MpkgReader.IsRecoverable(ex))
        {
            Log.Warn($"写入 mpkg 缓存元数据失败：{key.MpkgPath} - {ex.Message}");
            return false;
        }
    }

    /// <summary>
    /// 作废一个 mpkg 的缓存标记（重新解包前先删元数据：万一解到一半断电 / 崩溃，
    /// 下次不会因为「元数据还在 + 视频大小恰好对上」而误判为新鲜）。
    /// </summary>
    public static void Invalidate(string mpkgPath, string? root = null)
    {
        try
        {
            var path = MetadataPathFor(mpkgPath, root);
            if (File.Exists(path))
                File.Delete(path);
        }
        catch (Exception ex) when (MpkgReader.IsRecoverable(ex))
        {
            Log.Warn($"清除 mpkg 缓存元数据失败：{mpkgPath} - {ex.Message}");
        }
    }

    private static string? ReadString(JsonElement root, string name)
    {
        foreach (var property in root.EnumerateObject())
        {
            if (!string.Equals(property.Name, name, StringComparison.OrdinalIgnoreCase))
                continue;

            return property.Value.ValueKind == JsonValueKind.String ? property.Value.GetString() : null;
        }

        return null;
    }

    private static long? ReadInt64(JsonElement root, string name)
    {
        foreach (var property in root.EnumerateObject())
        {
            if (!string.Equals(property.Name, name, StringComparison.OrdinalIgnoreCase))
                continue;

            if (property.Value.ValueKind == JsonValueKind.Number && property.Value.TryGetInt64(out var number))
                return number;

            return null;
        }

        return null;
    }

    private sealed record MetadataPayload(
        int Version,
        string MpkgPath,
        long MpkgSize,
        long MpkgLastWriteUtcTicks,
        long VideoSize,
        string Title,
        string? Preview,
        string UpdatedUtc);
}
