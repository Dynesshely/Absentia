using Absentia.Core;

namespace Absentia.Core.Tests;

/// <summary>
/// <see cref="WeVideoCache"/>：缓存目录位置、目录命名、新鲜度键（mpkg 路径 + 大小 + 修改时间）、
/// 以及「视频文件大小必须与元数据一致才算命中」这条防半截缓存的规则。
/// </summary>
public class WeVideoCacheTests
{
    private static string DefaultProgramData =>
        Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData);

    [Fact]
    public void Default_root_is_program_data_absentia_we_video_cache()
    {
        Assert.Equal(
            Path.Combine(DefaultProgramData, "Absentia", "we-video-cache"),
            WeVideoCache.DefaultRoot);

        Assert.StartsWith(DefaultProgramData, WeVideoCache.DefaultRoot);
        Assert.EndsWith(Path.Combine("Absentia", "we-video-cache"), WeVideoCache.DefaultRoot);
    }

    [Fact]
    public void Cache_directory_uses_the_mpkg_file_name_without_extension()
    {
        var root = Path.Combine(Path.GetTempPath(), "absentia-cache-root");

        Assert.Equal("3258032485", WeVideoCache.FolderNameFor(@"C:\Users\someone\Documents\3258032485.mpkg"));
        Assert.Equal(
            Path.Combine(root, "3258032485"),
            WeVideoCache.DirectoryFor(@"C:\Users\someone\Documents\3258032485.mpkg", root));
        Assert.Equal(
            Path.Combine(root, "3258032485", "wallpaper.mp4"),
            WeVideoCache.VideoPathFor(@"C:\Users\someone\Documents\3258032485.mpkg", root));
        Assert.Equal(
            Path.Combine(root, "3258032485", "mpkg.json"),
            WeVideoCache.MetadataPathFor(@"C:\Users\someone\Documents\3258032485.mpkg", root));
    }

    [Fact]
    public void Folder_name_sanitizes_illegal_characters_and_falls_back_when_empty()
    {
        Assert.Equal("a_b", WeVideoCache.FolderNameFor(@"C:\we\a|b.mpkg"));
        Assert.Equal("wallpaper", WeVideoCache.FolderNameFor(@"C:\we\wallpaper"));
        Assert.Equal("mpkg", WeVideoCache.FolderNameFor(@"C:\we\"));
    }

    [Fact]
    public void Resolve_root_uses_the_default_when_null_or_blank()
    {
        Assert.Equal(WeVideoCache.DefaultRoot, WeVideoCache.ResolveRoot(null));
        Assert.Equal(WeVideoCache.DefaultRoot, WeVideoCache.ResolveRoot("   "));
        Assert.Equal(
            Path.GetFullPath(Path.Combine(Path.GetTempPath(), "absentia-root")),
            WeVideoCache.ResolveRoot(Path.Combine(Path.GetTempPath(), "absentia-root")));
    }

    [Fact]
    public void Key_captures_size_and_last_write_ticks()
    {
        using var temp = new TempFolder("absentia-cache-key");
        var mpkg = temp.File("3258032485.mpkg");
        File.WriteAllBytes(mpkg, new byte[123]);

        var created = WeVideoCache.TryCreateKey(mpkg, out var key, out var error);

        Assert.True(created, error);
        Assert.NotNull(key);
        Assert.Equal(Path.GetFullPath(mpkg), key!.MpkgPath);
        Assert.Equal(123, key.Size);
        Assert.Equal(new FileInfo(mpkg).LastWriteTimeUtc.Ticks, key.LastWriteUtcTicks);
    }

    [Fact]
    public void Key_requires_an_existing_file()
    {
        using var temp = new TempFolder("absentia-cache-key-missing");

        Assert.False(WeVideoCache.TryCreateKey(temp.File("none.mpkg"), out var key, out var error));
        Assert.Null(key);
        Assert.Contains("找不到", error);

        Assert.False(WeVideoCache.TryCreateKey("   ", out _, out var blankError));
        Assert.False(string.IsNullOrEmpty(blankError));
    }

    [Fact]
    public void Key_matching_is_case_insensitive_on_path_but_strict_on_size_and_time()
    {
        var a = new MpkgCacheKey(@"C:\Users\Someone\Documents\3258032485.mpkg", 100, 42);
        var sameDifferentCase = new MpkgCacheKey(@"c:\users\someone\documents\3258032485.MPKG", 100, 42);

        Assert.True(a.Matches(sameDifferentCase));
        Assert.False(a.Matches(new MpkgCacheKey(a.MpkgPath, 101, a.LastWriteUtcTicks)));
        Assert.False(a.Matches(new MpkgCacheKey(a.MpkgPath, a.Size, 43)));
        Assert.False(a.Matches(new MpkgCacheKey(@"C:\other.mpkg", a.Size, a.LastWriteUtcTicks)));
        Assert.False(a.Matches(null));
    }

    [Fact]
    public void Fresh_is_false_until_both_the_video_and_the_metadata_agree()
    {
        using var temp = new TempFolder("absentia-cache-fresh");
        var root = temp.SubDirectory("cache");
        var mpkg = temp.File("3258032485.mpkg");
        File.WriteAllBytes(mpkg, new byte[123]);
        Assert.True(WeVideoCache.TryCreateKey(mpkg, out var key, out _));

        // 1) 什么都没解过
        Assert.False(WeVideoCache.IsFresh(key, root));

        // 2) 只有视频文件、没有元数据：也不能算命中（不知道是哪份 mpkg 解出来的）
        var videoPath = WeVideoCache.VideoPathFor(mpkg, root);
        Directory.CreateDirectory(Path.GetDirectoryName(videoPath)!);
        File.WriteAllBytes(videoPath, new byte[64]);
        Assert.False(WeVideoCache.IsFresh(key, root));

        // 3) 元数据 + 视频大小对得上：命中
        Assert.True(WeVideoCache.WriteMetadata(key!, 64, "星空", "preview.jpg", root));
        Assert.True(WeVideoCache.IsFresh(key, root));

        // 4) 视频被追加了字节（解到一半 / 被改动）：不再命中
        using (var stream = new FileStream(videoPath, FileMode.Append, FileAccess.Write))
            stream.WriteByte(0);

        Assert.False(WeVideoCache.IsFresh(key, root));
    }

    [Fact]
    public void Cache_goes_stale_when_the_mpkg_changes()
    {
        using var temp = new TempFolder("absentia-cache-stale");
        var root = temp.SubDirectory("cache");
        var mpkg = temp.File("3258032485.mpkg");
        File.WriteAllBytes(mpkg, new byte[123]);

        Assert.True(WeVideoCache.TryCreateKey(mpkg, out var firstKey, out _));
        var videoPath = WeVideoCache.VideoPathFor(mpkg, root);
        Directory.CreateDirectory(Path.GetDirectoryName(videoPath)!);
        File.WriteAllBytes(videoPath, new byte[64]);
        WeVideoCache.WriteMetadata(firstKey!, 64, "旧标题", null, root);
        Assert.True(WeVideoCache.IsFresh(firstKey, root));

        // 换文件（大小变了）+ 改修改时间：同一个缓存目录，但必须重新解包
        File.WriteAllBytes(mpkg, new byte[456]);
        File.SetLastWriteTimeUtc(mpkg, DateTime.UtcNow.AddMinutes(-5));

        Assert.True(WeVideoCache.TryCreateKey(mpkg, out var secondKey, out _));
        Assert.False(firstKey!.Matches(secondKey));
        Assert.False(WeVideoCache.IsFresh(secondKey, root));
    }

    [Fact]
    public void Metadata_roundtrips_title_and_preview_name()
    {
        using var temp = new TempFolder("absentia-cache-metadata");
        var root = temp.SubDirectory("cache");
        var mpkg = temp.File("3258032485.mpkg");
        File.WriteAllBytes(mpkg, new byte[10]);
        Assert.True(WeVideoCache.TryCreateKey(mpkg, out var key, out _));

        Assert.True(WeVideoCache.WriteMetadata(key!, 987_654, "星系边缘", "preview.jpg", root));

        var metadata = WeVideoCache.ReadMetadata(mpkg, root);
        Assert.NotNull(metadata);
        Assert.Equal("星系边缘", metadata!.Title);
        Assert.Equal("preview.jpg", metadata.PreviewFileName);
        Assert.Equal(987_654, metadata.VideoSize);
        Assert.True(metadata.Key.Matches(key));
    }

    [Fact]
    public void Broken_metadata_is_treated_as_stale()
    {
        using var temp = new TempFolder("absentia-cache-broken");
        var root = temp.SubDirectory("cache");
        var mpkg = temp.File("3258032485.mpkg");
        File.WriteAllBytes(mpkg, new byte[10]);
        Assert.True(WeVideoCache.TryCreateKey(mpkg, out var key, out _));

        var metadataPath = WeVideoCache.MetadataPathFor(mpkg, root);
        Directory.CreateDirectory(Path.GetDirectoryName(metadataPath)!);
        File.WriteAllText(metadataPath, "{ not json");

        Assert.Null(WeVideoCache.ReadMetadata(mpkg, root));
        Assert.False(WeVideoCache.IsFresh(key, root));

        // 版本对不上也当过期（结构变化后旧缓存不可信）
        File.WriteAllText(metadataPath, """{ "version": 99, "mpkgPath": "C:\\x.mpkg", "mpkgSize": 10, "videoSize": 10 }""");
        Assert.Null(WeVideoCache.ReadMetadata(mpkg, root));
    }

    [Fact]
    public void Invalidate_removes_the_freshness_marker()
    {
        using var temp = new TempFolder("absentia-cache-invalidate");
        var root = temp.SubDirectory("cache");
        var mpkg = temp.File("3258032485.mpkg");
        File.WriteAllBytes(mpkg, new byte[10]);
        Assert.True(WeVideoCache.TryCreateKey(mpkg, out var key, out _));

        var videoPath = WeVideoCache.VideoPathFor(mpkg, root);
        Directory.CreateDirectory(Path.GetDirectoryName(videoPath)!);
        File.WriteAllBytes(videoPath, new byte[10]);
        WeVideoCache.WriteMetadata(key!, 10, "标题", null, root);
        Assert.True(WeVideoCache.IsFresh(key, root));

        WeVideoCache.Invalidate(mpkg, root);

        Assert.False(WeVideoCache.IsFresh(key, root));
        Assert.True(File.Exists(videoPath));   // 只作废标记，视频文件不删
    }
}
