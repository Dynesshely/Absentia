using System.Text;
using Absentia.Core;

namespace Absentia.Core.Tests;

/// <summary>
/// <see cref="WallpaperEngineMpkgImporter"/>：解包到缓存 → 读标题 → 返回「预渲染（mpkg）」条目；
/// 包不对 / 缺 wallpaper.mp4 / 重复导入命中缓存这些分支都要有明确结果（不抛异常）。
/// </summary>
public class MpkgVideoImporterTests
{
    private const int VideoWidth = 3840;
    private const int VideoHeight = 2160;

    /// <summary>与实测样本结构一致的包：preview.jpg / project.json / scene.json / wallpaper.mp4。</summary>
    private static byte[] Package(string? title = "星空", bool withVideo = true, byte[]? videoBytes = null)
    {
        var projectJson = title is null ? "{}" : "{ \"title\": \"" + title + "\" }";
        var entries = new List<TestMpkg.Entry>
        {
            new("preview.jpg", Encoding.ASCII.GetBytes("jpeg-preview-bytes")),
            new("project.json", TestMpkg.Utf8(projectJson)),
            new("scene.json", TestMpkg.Utf8("""{ "camera": {} }""")),
        };

        if (withVideo)
            entries.Add(new TestMpkg.Entry("wallpaper.mp4", videoBytes ?? TestMp4.MinimalMp4(VideoWidth, VideoHeight)));

        return TestMpkg.Build(entries.ToArray());
    }

    /// <summary>同步收集进度的 <see cref="IProgress{T}"/>（<see cref="Progress{T}"/> 是异步回调，断言会抢跑）。</summary>
    private sealed class RecordingProgress : IProgress<double>
    {
        public List<double> Values { get; } = [];

        public void Report(double value) => Values.Add(value);
    }

    // ---------------- 正常导入 ----------------

    [Fact]
    public void Imports_wallpaper_mp4_into_the_cache_and_marks_it_prerendered()
    {
        using var temp = new TempFolder("absentia-import");
        var cacheRoot = temp.SubDirectory("cache");
        var mpkgPath = temp.File("3258032485.mpkg");
        File.WriteAllBytes(mpkgPath, Package());
        var progress = new RecordingProgress();

        var result = WallpaperEngineMpkgImporter.Import(mpkgPath, cacheRoot, progress);

        Assert.True(result.Success, result.Error);
        Assert.False(result.FromCache);

        var video = result.Video!;
        Assert.Equal(WallpaperEngineVideoSource.PrerenderedMpkg, video.Source);
        Assert.Equal("预渲染（mpkg）", video.SourceLabel);
        Assert.Equal("星空", video.Title);
        Assert.Equal("3258032485", video.WorkshopId);
        Assert.Equal(Path.GetFullPath(mpkgPath), video.MpkgPath);

        Assert.Equal(
            Path.Combine(cacheRoot, "3258032485", "wallpaper.mp4"),
            video.VideoPath);
        Assert.Equal(TestMp4.MinimalMp4(VideoWidth, VideoHeight), File.ReadAllBytes(video.VideoPath));

        Assert.Equal(VideoWidth, video.Width);
        Assert.Equal(VideoHeight, video.Height);

        // preview.jpg 顺带解到同一目录：编辑器画布按「视频同目录找 preview.*」就能用
        Assert.NotNull(video.PreviewPath);
        Assert.EndsWith("preview.jpg", video.PreviewPath!);
        Assert.True(File.Exists(video.PreviewPath));

        Assert.NotEmpty(progress.Values);
        Assert.Equal(1.0, progress.Values[^1], 3);
    }

    [Fact]
    public void Second_import_of_the_same_mpkg_hits_the_cache()
    {
        using var temp = new TempFolder("absentia-import-cache");
        var cacheRoot = temp.SubDirectory("cache");
        var mpkgPath = temp.File("3258032485.mpkg");
        File.WriteAllBytes(mpkgPath, Package());

        var first = WallpaperEngineMpkgImporter.Import(mpkgPath, cacheRoot);
        Assert.True(first.Success, first.Error);
        Assert.False(first.FromCache);

        var written = File.GetLastWriteTimeUtc(first.Video!.VideoPath);

        var second = WallpaperEngineMpkgImporter.Import(mpkgPath, cacheRoot);

        Assert.True(second.Success, second.Error);
        Assert.True(second.FromCache);
        Assert.Equal(first.Video.VideoPath, second.Video!.VideoPath);
        Assert.Equal("星空", second.Video.Title);

        // 真正跳过了解包：缓存文件没被重写
        Assert.Equal(written, File.GetLastWriteTimeUtc(second.Video.VideoPath));
    }

    [Fact]
    public void Cache_is_reused_after_restart_and_shows_up_when_scanning()
    {
        using var temp = new TempFolder("absentia-import-scan");
        var cacheRoot = temp.SubDirectory("cache");
        var mpkgPath = temp.File("3258032485.mpkg");
        File.WriteAllBytes(mpkgPath, Package());

        Assert.True(WallpaperEngineMpkgImporter.Import(mpkgPath, cacheRoot).Success);

        var scanned = WallpaperEngineMpkgImporter.ScanCache(cacheRoot);

        var item = Assert.Single(scanned);
        Assert.Equal("星空", item.Title);
        Assert.Equal(WallpaperEngineVideoSource.PrerenderedMpkg, item.Source);
        Assert.Equal("预渲染（mpkg）", item.SourceLabel);
        Assert.True(File.Exists(item.VideoPath));
        Assert.NotNull(item.PreviewPath);
        Assert.Equal(VideoWidth, item.Width);
        Assert.Equal(VideoHeight, item.Height);
    }

    [Fact]
    public void Scanning_an_empty_or_missing_cache_returns_nothing()
    {
        using var temp = new TempFolder("absentia-import-scan-empty");

        Assert.Empty(WallpaperEngineMpkgImporter.ScanCache(temp.File("nope")));
        Assert.Empty(WallpaperEngineMpkgImporter.ScanCache(temp.SubDirectory("empty")));
    }

    // ---------------- 语言要求与失败分支 ----------------

    [Fact]
    public void Missing_wallpaper_mp4_reports_the_required_message()
    {
        using var temp = new TempFolder("absentia-import-no-video");
        var cacheRoot = temp.SubDirectory("cache");
        var mpkgPath = temp.File("scenewallpaper.mpkg");
        File.WriteAllBytes(mpkgPath, Package(withVideo: false));

        var result = WallpaperEngineMpkgImporter.Import(mpkgPath, cacheRoot);

        Assert.False(result.Success);
        Assert.Contains("这个 mpkg 里没有 wallpaper.mp4", result.Error);
        Assert.False(Directory.Exists(Path.Combine(cacheRoot, "scenewallpaper")));
    }

    [Fact]
    public void Empty_package_reports_missing_wallpaper_mp4()
    {
        using var temp = new TempFolder("absentia-import-empty-pkg");
        var cacheRoot = temp.SubDirectory("cache");
        var mpkgPath = temp.File("empty.mpkg");
        File.WriteAllBytes(mpkgPath, TestMpkg.Build());

        var result = WallpaperEngineMpkgImporter.Import(mpkgPath, cacheRoot);

        Assert.False(result.Success);
        Assert.Contains("这个 mpkg 里没有 wallpaper.mp4", result.Error);
        Assert.Contains("空包", result.Error);
    }

    [Fact]
    public void Broken_mpkg_returns_a_failure_instead_of_throwing()
    {
        using var temp = new TempFolder("absentia-import-broken");
        var cacheRoot = temp.SubDirectory("cache");
        var mpkgPath = temp.File("broken.mpkg");
        File.WriteAllBytes(mpkgPath, Encoding.ASCII.GetBytes("this is definitely not a wallpaper package"));

        var result = WallpaperEngineMpkgImporter.Import(mpkgPath, cacheRoot);

        Assert.False(result.Success);
        Assert.False(string.IsNullOrWhiteSpace(result.Error));
        Assert.Null(result.Video);
    }

    [Fact]
    public void Missing_file_returns_a_failure()
    {
        using var temp = new TempFolder("absentia-import-missing");
        var result = WallpaperEngineMpkgImporter.Import(temp.File("nope.mpkg"), temp.SubDirectory("cache"));

        Assert.False(result.Success);
        Assert.Contains("找不到", result.Error);
    }

    [Fact]
    public void Title_falls_back_to_the_mpkg_file_name()
    {
        using var temp = new TempFolder("absentia-import-title");
        var cacheRoot = temp.SubDirectory("cache");
        var mpkgPath = temp.File("3258032485.mpkg");
        File.WriteAllBytes(mpkgPath, Package(title: null));

        var result = WallpaperEngineMpkgImporter.Import(mpkgPath, cacheRoot);

        Assert.True(result.Success, result.Error);
        Assert.Equal("3258032485", result.Video!.Title);
    }

    [Fact]
    public void A_broken_project_json_does_not_prevent_the_import()
    {
        using var temp = new TempFolder("absentia-import-bad-json");
        var cacheRoot = temp.SubDirectory("cache");
        var mpkgPath = temp.File("3258032485.mpkg");
        File.WriteAllBytes(mpkgPath, TestMpkg.Build(
            new TestMpkg.Entry("project.json", TestMpkg.Utf8("{ not json at all")),
            new TestMpkg.Entry("wallpaper.mp4", TestMp4.MinimalMp4(VideoWidth, VideoHeight))));

        var result = WallpaperEngineMpkgImporter.Import(mpkgPath, cacheRoot);

        Assert.True(result.Success, result.Error);
        Assert.Equal("3258032485", result.Video!.Title);
        Assert.Null(result.Video.PreviewPath);   // 包里本来就没有预览图
    }

    // ---------------- 缓存失效 ----------------

    [Fact]
    public void Rewriting_the_mpkg_extracts_again_and_updates_the_video()
    {
        using var temp = new TempFolder("absentia-import-rewrite");
        var cacheRoot = temp.SubDirectory("cache");
        var mpkgPath = temp.File("3258032485.mpkg");

        var firstVideo = TestMp4.MinimalMp4(1920, 1080);
        File.WriteAllBytes(mpkgPath, Package(videoBytes: firstVideo));
        var first = WallpaperEngineMpkgImporter.Import(mpkgPath, cacheRoot);
        Assert.True(first.Success, first.Error);
        Assert.Equal(1920, first.Video!.Width);

        // 重新预渲染导出：内容换了（大小 / 修改时间都变），同一个文件名
        var secondVideo = TestMp4.MinimalMp4(VideoWidth, VideoHeight);
        File.WriteAllBytes(mpkgPath, Package(videoBytes: secondVideo));
        File.SetLastWriteTimeUtc(mpkgPath, DateTime.UtcNow.AddMinutes(-1));

        var second = WallpaperEngineMpkgImporter.Import(mpkgPath, cacheRoot);

        Assert.True(second.Success, second.Error);
        Assert.False(second.FromCache);
        Assert.Equal(VideoWidth, second.Video!.Width);
        Assert.Equal(secondVideo, File.ReadAllBytes(second.Video.VideoPath));
    }

    [Fact]
    public void Touching_the_mpkg_marks_the_cache_stale_even_with_the_same_size()
    {
        using var temp = new TempFolder("absentia-import-touch");
        var cacheRoot = temp.SubDirectory("cache");
        var mpkgPath = temp.File("3258032485.mpkg");
        var bytes = Package();
        File.WriteAllBytes(mpkgPath, bytes);

        Assert.True(WallpaperEngineMpkgImporter.Import(mpkgPath, cacheRoot).Success);

        // 大小不变，只改修改时间：缓存 key 里的时间戳对不上 → 重新解包
        File.SetLastWriteTimeUtc(mpkgPath, DateTime.UtcNow.AddHours(-2));

        var again = WallpaperEngineMpkgImporter.Import(mpkgPath, cacheRoot);

        Assert.True(again.Success, again.Error);
        Assert.False(again.FromCache);
    }

    [Fact]
    public void Half_extracted_cache_is_not_trusted()
    {
        using var temp = new TempFolder("absentia-import-half");
        var cacheRoot = temp.SubDirectory("cache");
        var mpkgPath = temp.File("3258032485.mpkg");
        File.WriteAllBytes(mpkgPath, Package());

        Assert.True(WallpaperEngineMpkgImporter.Import(mpkgPath, cacheRoot).Success);

        // 模拟「上次解到一半」：视频被截短
        var videoPath = WeVideoCache.VideoPathFor(mpkgPath, cacheRoot);
        var bytes = File.ReadAllBytes(videoPath);
        File.WriteAllBytes(videoPath, bytes[..(bytes.Length / 2)]);

        var again = WallpaperEngineMpkgImporter.Import(mpkgPath, cacheRoot);

        Assert.True(again.Success, again.Error);
        Assert.False(again.FromCache);
        Assert.Equal(bytes, File.ReadAllBytes(again.Video!.VideoPath));
    }

    [Fact]
    public void Import_writes_into_the_given_cache_root_only()
    {
        using var temp = new TempFolder("absentia-import-root");
        var cacheRoot = temp.SubDirectory("cache");
        var mpkgPath = temp.File("3258032485.mpkg");
        File.WriteAllBytes(mpkgPath, Package());

        var result = WallpaperEngineMpkgImporter.Import(mpkgPath, cacheRoot);

        Assert.True(result.Success, result.Error);
        Assert.StartsWith(Path.GetFullPath(cacheRoot), result.Video!.VideoPath);
        Assert.True(File.Exists(Path.Combine(cacheRoot, "3258032485", WeVideoCache.MetadataFileName)));
    }

    // ---------------- 标题读取（单测直接读包） ----------------

    /// <summary>落盘后打开：标题读取要按路径重新读 project.json，纯内存包读不到。</summary>
    private static MpkgArchive OpenOnDisk(TempFolder temp, byte[] bytes)
    {
        var path = temp.File("sample.mpkg");
        File.WriteAllBytes(path, bytes);

        var result = MpkgReader.Open(path);
        Assert.True(result.Success, result.Error);
        return result.Archive!;
    }

    [Fact]
    public void Reads_the_title_from_project_json()
    {
        using var temp = new TempFolder("absentia-import-title-read");
        var archive = OpenOnDisk(temp, Package("星海"));

        Assert.Equal("星海", WallpaperEngineMpkgImporter.TryReadProjectTitle(archive));
    }

    [Fact]
    public void Title_is_trimmed_and_empty_titles_are_null()
    {
        using var temp = new TempFolder("absentia-import-title-trim");

        var trimmed = OpenOnDisk(temp, TestMpkg.Build(
            new TestMpkg.Entry("project.json", TestMpkg.Utf8("""{ "title": "   留白   " }"""))));
        Assert.Equal("留白", WallpaperEngineMpkgImporter.TryReadProjectTitle(trimmed));

        var blank = OpenOnDisk(temp, TestMpkg.Build(
            new TestMpkg.Entry("project.json", TestMpkg.Utf8("""{ "title": "   " }"""))));
        Assert.Null(WallpaperEngineMpkgImporter.TryReadProjectTitle(blank));
    }
}
