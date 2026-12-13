using System.Text;
using Absentia.Core;

namespace Absentia.Core.Tests;

/// <summary>
/// Wallpaper Engine 视频壁纸的定位与扫描。
/// <para>
/// 本机实测数据（2026-12-13）：<c>D:\SteamLibrary\steamapps\workshop\content\431960</c> 下
/// 497 个目录 —— 453 个有 project.json（387 scene / 62 video / 4 个空 type）、44 个没有 project.json。
/// 所以「缺 project.json」是常态、必须静默跳过；这些用例就是把各种坏数据固定下来。
/// </para>
/// </summary>
public class WallpaperEngineVideoScannerTests : IDisposable
{
    private readonly string _root;

    public WallpaperEngineVideoScannerTests()
    {
        _root = Path.Combine(Path.GetTempPath(), "absentia-we-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_root);
    }

    public void Dispose()
    {
        try
        {
            Directory.Delete(_root, recursive: true);
        }
        catch (IOException)
        {
            // 临时目录删不掉不影响断言结果
        }
    }

    // ---------------- 扫描 ----------------

    [Fact]
    public void Scan_picks_only_video_projects_and_survives_broken_data()
    {
        // 1) 正常：有标题、有 preview.jpg
        var alpha = CreateProject("1001", """
        { "type": "video", "title": "Alpha", "file": "a.mp4", "preview": "preview.jpg" }
        """, video: "a.mp4", preview: "preview.jpg");

        // 2) 没有 preview 字段，但目录里有 preview.gif → 回退找到
        var beta = CreateProject("1002", """
        { "type": "video", "title": "Beta", "file": "b.mp4" }
        """, video: "b.mp4", preview: "preview.gif");

        // 3) preview 指向不存在的文件 + 也没有回退文件 → 条目保留、没有预览图
        var gamma = CreateProject("1003", """
        { "type": "video", "title": "Gamma", "file": "c.mp4", "preview": "nope.jpg" }
        """, video: "c.mp4");

        // 4) Scene 类型：交给 WE 引擎渲染，外部播不了
        CreateProject("1004", """{ "type": "scene", "title": "Scene", "file": "scene.pkg" }""", video: "scene.pkg");

        // 5) 空 type（本机有 4 个这种）
        CreateProject("1005", """{ "type": "", "title": "Empty", "file": "x.mp4" }""", video: "x.mp4");

        // 6) 没有 project.json（本机 44 个）
        Directory.CreateDirectory(Path.Combine(_root, "1006"));

        // 7) JSON 损坏
        var brokenDir = Path.Combine(_root, "1007");
        Directory.CreateDirectory(brokenDir);
        WriteFile(brokenDir, "project.json", "{ \"type\": \"video\", ");

        // 8) 不是 UTF-8（Latin-1 里的 0xE9），也没有 UTF-16 BOM → 跳过
        var latin = Encoding.Latin1.GetBytes("""{ "type": "video", "title": "café", "file": "v.mp4" }""");
        var latinDir = Path.Combine(_root, "1008");
        Directory.CreateDirectory(latinDir);
        File.WriteAllBytes(Path.Combine(latinDir, "project.json"), latin);
        File.WriteAllBytes(Path.Combine(latinDir, "v.mp4"), [0]);

        // 9) type=video 但视频文件不存在 → 跳过
        CreateProject("1009", """{ "type": "video", "title": "MissingVideo", "file": "gone.mp4" }""");

        // 10) file 里有 Windows 非法字符 → 跳过而不是抛异常
        CreateProject("1010", """{ "type": "video", "title": "BadPath", "file": "bad*name.mp4" }""");

        // 11) 大小写 / 空白：TYPE = " VIDEO " 也要认
        var delta = CreateProject("1011", """{ "Type": " VIDEO ", "Title": "delta", "File": "d.mp4" }""",
            video: "d.mp4", preview: "preview.jpg");

        var videos = WallpaperEngineVideoScanner.Scan(_root);

        // 排掉了：Scene、空 type、无 project.json、坏 JSON、非 UTF-8、缺视频、非法路径
        Assert.Equal(4, videos.Count);

        var paths = videos.Select(v => v.VideoPath).ToList();
        Assert.Contains(alpha, paths);
        Assert.Contains(beta, paths);
        Assert.Contains(gamma, paths);
        Assert.Contains(delta, paths);

        // 排序：有预览图的在前（Alpha / Beta / delta 按标题忽略大小写），没预览图的（Gamma）最后
        Assert.Equal(
            new[] { "Alpha", "Beta", "delta", "Gamma" },
            videos.Select(v => v.Title).ToArray());

        var gammaRead = Assert.Single(videos, v => v.WorkshopId == "1003");
        Assert.Null(gammaRead.PreviewPath);
        Assert.False(gammaRead.HasPreview);

        var betaRead = Assert.Single(videos, v => v.WorkshopId == "1002");
        Assert.Equal(Path.Combine(_root, "1002", "preview.gif"), betaRead.PreviewPath);
        Assert.True(betaRead.HasPreview);
        Assert.Equal("b.mp4", betaRead.FileName);
        Assert.Equal(Path.Combine(_root, "1002"), betaRead.ProjectDirectory);
    }

    [Fact]
    public void Utf16_project_json_with_bom_is_still_readable()
    {
        var dir = Path.Combine(_root, "2001");
        Directory.CreateDirectory(dir);
        File.WriteAllText(
            Path.Combine(dir, "project.json"),
            """{ "type": "video", "title": "宽字符标题", "file": "v.mp4", "preview": "preview.png" }""",
            Encoding.Unicode);
        File.WriteAllBytes(Path.Combine(dir, "v.mp4"), [0]);
        File.WriteAllBytes(Path.Combine(dir, "preview.png"), [0]);

        var video = WallpaperEngineVideoScanner.TryReadProject(dir);

        Assert.NotNull(video);
        Assert.Equal("宽字符标题", video!.Title);
        Assert.Equal(Path.Combine(dir, "preview.png"), video.PreviewPath);
    }

    [Fact]
    public void Title_falls_back_to_the_video_file_name_when_missing()
    {
        var dir = Path.Combine(_root, "3001");
        Directory.CreateDirectory(dir);
        WriteFile(dir, "project.json", """{ "type": "video", "file": "我的壁纸.mp4" }""");
        File.WriteAllBytes(Path.Combine(dir, "我的壁纸.mp4"), [0]);

        var video = WallpaperEngineVideoScanner.TryReadProject(dir);

        Assert.NotNull(video);
        Assert.Equal("我的壁纸", video!.Title);
    }

    [Fact]
    public void Video_size_is_read_from_the_mp4_header_when_scanning()
    {
        var dir = Path.Combine(_root, "3101");
        Directory.CreateDirectory(dir);
        WriteFile(dir, "project.json", """{ "type": "video", "title": "宽屏", "file": "w.mp4", "preview": "preview.jpg" }""");
        File.WriteAllBytes(Path.Combine(dir, "w.mp4"), TestMp4.MinimalMp4(3840, 2160));
        File.WriteAllBytes(Path.Combine(dir, "preview.jpg"), [0]);

        var video = WallpaperEngineVideoScanner.TryReadProject(dir);

        Assert.NotNull(video);
        Assert.Equal(3840, video!.Width);
        Assert.Equal(2160, video.Height);
        Assert.True(video.HasSize);
        // 选择器卡片直接绑这个字符串
        Assert.Equal("3840×2160 · 16:9", video.AspectText);
    }

    [Fact]
    public void Video_size_stays_unknown_for_a_file_without_an_mp4_header()
    {
        // webm / mkv / 坏文件：条目要保留（能播就播），只是尺寸未知 → 界面上标「尺寸未知」
        var dir = Path.Combine(_root, "3102");
        Directory.CreateDirectory(dir);
        WriteFile(dir, "project.json", """{ "type": "video", "title": "webm", "file": "v.webm" }""");
        File.WriteAllBytes(Path.Combine(dir, "v.webm"),
            [0x1A, 0x45, 0xDF, 0xA3, 0x9F, 0x42, 0x86, 0x81, 0x01, 0x42, 0xF7, 0x81]);

        var video = WallpaperEngineVideoScanner.TryReadProject(dir);

        Assert.NotNull(video);
        Assert.Equal(0, video!.Width);
        Assert.Equal(0, video.Height);
        Assert.False(video.HasSize);
        Assert.Equal(VideoAspectRatio.UnknownText, video.AspectText);
    }

    [Fact]
    public void Video_file_in_a_subdirectory_is_resolved_relative_to_the_project()
    {
        var dir = Path.Combine(_root, "3002");
        Directory.CreateDirectory(Path.Combine(dir, "clips"));
        WriteFile(dir, "project.json", """{ "type": "video", "title": "Sub", "file": "clips/a.mp4" }""");
        File.WriteAllBytes(Path.Combine(dir, "clips", "a.mp4"), [0]);

        var video = WallpaperEngineVideoScanner.TryReadProject(dir);

        Assert.NotNull(video);
        Assert.Equal(Path.Combine(dir, "clips", "a.mp4"), video!.VideoPath);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public void Scan_returns_empty_for_blank_or_missing_root(string? root)
    {
        Assert.Empty(WallpaperEngineVideoScanner.Scan(root));
        Assert.Empty(WallpaperEngineVideoScanner.Scan((WallpaperEngineLocation?)null));
    }

    [Fact]
    public void Scan_returns_empty_when_the_directory_does_not_exist()
    {
        Assert.Empty(WallpaperEngineVideoScanner.Scan(Path.Combine(_root, "does-not-exist")));
    }

    [Fact]
    public void TryReadProject_returns_null_for_a_missing_or_blank_directory()
    {
        Assert.Null(WallpaperEngineVideoScanner.TryReadProject(null));
        Assert.Null(WallpaperEngineVideoScanner.TryReadProject(""));
        Assert.Null(WallpaperEngineVideoScanner.TryReadProject(Path.Combine(_root, "nope")));
    }

    [Fact]
    public void Sort_puts_items_with_a_preview_first_then_orders_by_title()
    {
        var videos = new[]
        {
            Video("3", "zeta", preview: null),
            Video("1", "beta", preview: @"C:\pics\p.jpg"),
            Video("2", "alpha", preview: null),
            Video("4", "Gamma", preview: @"C:\pics\p.jpg"),
        };

        var sorted = WallpaperEngineVideoScanner.Sort(videos);

        Assert.Equal(new[] { "beta", "Gamma", "alpha", "zeta" }, sorted.Select(v => v.Title).ToArray());
    }

    // ---------------- 定位 ----------------

    [Fact]
    public void Locator_derives_the_workshop_content_root_from_the_install_directory()
    {
        var expected = Path.GetFullPath(Path.Combine(_root, "steamapps", "workshop", "content", "431960"));
        var install = Path.GetFullPath(Path.Combine(_root, "steamapps", "common", "wallpaper_engine"));

        Assert.Equal(expected, WallpaperEngineLocator.DeriveWorkshopContentRoot(install));
        Assert.Null(WallpaperEngineLocator.DeriveWorkshopContentRoot(null));
        Assert.Null(WallpaperEngineLocator.DeriveWorkshopContentRoot("  "));
    }

    [Fact]
    public void Resolve_reads_the_install_directory_out_of_config_json()
    {
        var steamApps = Path.Combine(_root, "steamapps");
        var install = Path.Combine(steamApps, "common", "wallpaper_engine");
        var workshop = Path.Combine(steamApps, "workshop", "content", "431960");
        Directory.CreateDirectory(install);
        Directory.CreateDirectory(workshop);
        Directory.CreateDirectory(Path.Combine(workshop, "4001"));
        WriteFile(Path.Combine(workshop, "4001"), "project.json",
            """{ "type": "video", "title": "Real One", "file": "v.mp4", "preview": "preview.jpg" }""");
        File.WriteAllBytes(Path.Combine(workshop, "4001", "v.mp4"), [0]);
        File.WriteAllBytes(Path.Combine(workshop, "4001", "preview.jpg"), [0]);

        // WE 自己写的是正斜杠路径
        WriteFile(install, "config.json",
            "{\n\t\"?installdirectory\" : \"" + install.Replace('\\', '/') + "\"\n}");

        var location = WallpaperEngineLocator.Resolve(install);

        Assert.True(location.Found);
        Assert.Equal(Path.GetFullPath(install), location.InstallDirectory);
        Assert.Equal(Path.GetFullPath(workshop), location.WorkshopContentRoot);
        Assert.Equal(Path.Combine(install, "config.json"), location.ConfigPath);
        Assert.Equal(string.Empty, location.Problem);

        var videos = WallpaperEngineVideoScanner.Scan(location);
        var video = Assert.Single(videos);
        Assert.Equal("Real One", video.Title);
        Assert.Equal("4001", video.WorkshopId);
    }

    [Fact]
    public void Resolve_accepts_the_workshop_content_root_directly()
    {
        var steamApps = Path.Combine(_root, "steamapps");
        var install = Path.Combine(steamApps, "common", "wallpaper_engine");
        var workshop = Path.Combine(steamApps, "workshop", "content", "431960");
        Directory.CreateDirectory(install);
        Directory.CreateDirectory(workshop);

        var location = WallpaperEngineLocator.Resolve(workshop);

        Assert.True(location.Found);
        Assert.Equal(Path.GetFullPath(workshop), location.WorkshopContentRoot);
        Assert.Equal(Path.GetFullPath(install), location.InstallDirectory);
        // 没有 config.json 不算失败，只是 ConfigPath 为空
        Assert.Null(location.ConfigPath);
    }

    [Fact]
    public void ReadInstallDirectoryFromConfig_survives_broken_configs()
    {
        var dir = Path.Combine(_root, "cfg");
        Directory.CreateDirectory(dir);

        WriteFile(dir, "broken.json", "{ not json");
        WriteFile(dir, "number.json", """{ "?installdirectory": 42 }""");
        WriteFile(dir, "empty.json", """{ "?installdirectory": "   " }""");
        WriteFile(dir, "forward.json", """{ "?installdirectory": "D:/SteamLibrary/steamapps/common/wallpaper_engine" }""");

        Assert.Null(WallpaperEngineLocator.ReadInstallDirectoryFromConfig(Path.Combine(dir, "broken.json")));
        Assert.Null(WallpaperEngineLocator.ReadInstallDirectoryFromConfig(Path.Combine(dir, "number.json")));
        Assert.Null(WallpaperEngineLocator.ReadInstallDirectoryFromConfig(Path.Combine(dir, "empty.json")));
        Assert.Null(WallpaperEngineLocator.ReadInstallDirectoryFromConfig(Path.Combine(dir, "missing.json")));
        Assert.Null(WallpaperEngineLocator.ReadInstallDirectoryFromConfig(null));
        Assert.Equal(
            @"D:\SteamLibrary\steamapps\common\wallpaper_engine",
            WallpaperEngineLocator.ReadInstallDirectoryFromConfig(Path.Combine(dir, "forward.json")));
    }

    // ---------------- 工装 ----------------

    /// <summary>建一个壁纸项目目录，返回视频文件的绝对路径。</summary>
    private string CreateProject(string workshopId, string projectJson, string? video = null, string? preview = null)
    {
        var dir = Path.Combine(_root, workshopId);
        Directory.CreateDirectory(dir);
        WriteFile(dir, "project.json", projectJson);

        if (video is not null)
            File.WriteAllBytes(Path.Combine(dir, video), [0]);
        if (preview is not null)
            File.WriteAllBytes(Path.Combine(dir, preview), [0]);

        return video is null ? dir : Path.Combine(dir, video);
    }

    private static void WriteFile(string directory, string name, string content) =>
        File.WriteAllText(Path.Combine(directory, name), content);

    private static WallpaperEngineVideo Video(string id, string title, string? preview) => new()
    {
        WorkshopId = id,
        Title = title,
        VideoPath = @"C:\videos\" + id + ".mp4",
        PreviewPath = preview,
        ProjectDirectory = @"C:\we\" + id,
    };
}
