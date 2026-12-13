using Absentia.Core;

namespace Absentia.Core.Tests;

/// <summary>
/// 抓真实帧这条链路里**不依赖 WPF、也不依赖本机装没装 ffmpeg** 的部分：
/// ffmpeg 命令行构造 / PATH 查找、缓存目录与新鲜度键、以及 <see cref="VideoFrameExtractor"/>
/// 的分级兜底（ffmpeg → MediaPlayer 回调 → 失败）。
/// <para>
/// 真正的 <c>MediaPlayer</c> 抓帧在 App 层（<c>MediaPlayerFrameGrabber</c>），需要 STA 线程与真实解码器，
/// 单测不做；这里用回调模拟它的成功 / 失败，把「编排逻辑」测掉。
/// </para>
/// </summary>
public class VideoFrameExtractorTests
{
    // ---------------- ffmpeg 命令行 ----------------

    [Fact]
    public void BuildArguments_uses_half_second_offset_single_frame_and_high_quality_jpeg()
    {
        var arguments = FfmpegFrameGrabber.BuildArguments(
            @"C:\videos\wallpaper.mp4", @"C:\cache\3258032485\frame.jpg");

        Assert.Equal(
            new[]
            {
                "-hide_banner", "-nostdin", "-loglevel", "error",
                "-ss", "0.5",
                "-i", @"C:\videos\wallpaper.mp4",
                "-frames:v", "1",
                "-q:v", "2",
                "-y", @"C:\cache\3258032485\frame.jpg",
            },
            arguments);
    }

    [Fact]
    public void BuildArguments_keeps_paths_with_spaces_as_single_arguments()
    {
        // ArgumentList 模式下一个元素就是一个参数，路径里有空格不需要（也不能）自己加引号，
        // 否则 ffmpeg 会把引号当成文件名的一部分。这里确认路径原样传递。
        var arguments = FfmpegFrameGrabber.BuildArguments(
            @"C:\Users\some one\we cache\wall paper.mp4", @"C:\Temp\a b\frame.jpg");

        Assert.Contains(@"C:\Users\some one\we cache\wall paper.mp4", arguments);
        Assert.Contains(@"C:\Temp\a b\frame.jpg", arguments);
        Assert.DoesNotContain(arguments, value => value.StartsWith('"'));
    }

    [Fact]
    public void BuildArguments_formats_the_offset_culture_invariantly()
    {
        var arguments = FfmpegFrameGrabber.BuildArguments("a.mp4", "b.jpg", startSeconds: 1.25);

        Assert.Equal("1.25", arguments[arguments.ToList().IndexOf("-ss") + 1]);
    }

    [Fact]
    public void QuoteArgument_wraps_only_when_needed()
    {
        Assert.Equal(@"C:\a\b.mp4", FfmpegFrameGrabber.QuoteArgument(@"C:\a\b.mp4"));
        Assert.Equal("\"C:\\a b\\c.mp4\"", FfmpegFrameGrabber.QuoteArgument(@"C:\a b\c.mp4"));
        Assert.Equal("\"a\"\"b\"", FfmpegFrameGrabber.QuoteArgument("a\"b"));
        Assert.Equal("\"\"", FfmpegFrameGrabber.QuoteArgument(string.Empty));
    }

    [Fact]
    public void BuildCommandLine_quotes_the_video_and_output_paths()
    {
        var line = FfmpegFrameGrabber.BuildCommandLine(
            @"C:\tools\ffmpeg.exe", @"C:\we cache\wall paper.mp4", @"C:\out dir\frame.jpg");

        Assert.StartsWith(@"C:\tools\ffmpeg.exe -hide_banner -nostdin", line);
        Assert.Contains("\"C:\\we cache\\wall paper.mp4\"", line);
        Assert.Contains("\"C:\\out dir\\frame.jpg\"", line);
        Assert.Contains("-frames:v 1", line);
    }

    // ---------------- PATH 查找 ----------------

    [Fact]
    public void FindExecutable_returns_null_when_no_directory_contains_ffmpeg()
    {
        using var temp = new TempFolder("absentia-ffmpeg-missing");

        Assert.Null(FfmpegFrameGrabber.FindExecutable(temp.Path));
        Assert.Null(FfmpegFrameGrabber.FindExecutable(string.Empty));
    }

    [Fact]
    public void FindExecutable_finds_ffmpeg_in_the_search_path()
    {
        using var temp = new TempFolder("absentia-ffmpeg-found");
        var executable = temp.File("ffmpeg.exe");
        File.WriteAllBytes(executable, []);

        var found = FfmpegFrameGrabber.FindExecutable(temp.Path);

        Assert.NotNull(found);
        Assert.Equal(executable, found, ignoreCase: true);
    }

    [Fact]
    public void FindExecutable_tolerates_quoted_and_blank_path_entries()
    {
        using var temp = new TempFolder("absentia-ffmpeg-quoted");
        File.WriteAllBytes(temp.File("ffmpeg.exe"), []);

        var searchPath = " ; \"" + temp.Path + "\" ;;; ";

        Assert.NotNull(FfmpegFrameGrabber.FindExecutable(searchPath));
    }

    // ---------------- 缓存位置 / 新鲜度 ----------------

    [Fact]
    public void Frame_cache_lives_beside_wallpaper_mp4_under_program_data()
    {
        Assert.Equal(WeVideoCache.DefaultRoot, VideoFrameCache.DefaultRoot);
        Assert.Equal(
            Path.Combine(WeVideoCache.DefaultRoot, "3258032485"),
            VideoFrameCache.DirectoryFor(@"C:\ProgramData\Absentia\we-video-cache\3258032485\wallpaper.mp4"));
        Assert.Equal(
            Path.Combine(WeVideoCache.DefaultRoot, "3258032485", "frame.jpg"),
            VideoFrameCache.FramePathFor(@"C:\ProgramData\Absentia\we-video-cache\3258032485\wallpaper.mp4"));
        Assert.Equal(
            Path.Combine(WeVideoCache.DefaultRoot, "3258032485", "frame.json"),
            VideoFrameCache.MetadataPathFor(@"C:\ProgramData\Absentia\we-video-cache\3258032485\wallpaper.mp4"));
    }

    [Fact]
    public void Frame_cache_folder_is_the_video_parent_directory_name()
    {
        Assert.Equal("3258032485", VideoFrameCache.FolderNameFor(@"C:\we\3258032485\wallpaper.mp4"));
        Assert.Equal("my_wallpaper", VideoFrameCache.FolderNameFor(@"C:\we\my|wallpaper\video.mp4"));
        Assert.Equal("video", VideoFrameCache.FolderNameFor(@"C:\wallpaper.mp4"));
        Assert.Equal("video", VideoFrameCache.FolderNameFor(string.Empty));
    }

    [Fact]
    public void Cache_is_stale_until_frame_and_metadata_agree_with_the_video()
    {
        using var temp = new TempFolder("absentia-frame-cache");
        var video = temp.File("wallpaper.mp4");
        File.WriteAllBytes(video, new byte[64]);
        var root = temp.SubDirectory("cache");

        Assert.True(VideoFrameCache.TryCreateKey(video, out var key, out var error), error);
        Assert.NotNull(key);

        // 没有帧 / 没有元数据：不算命中
        Assert.False(VideoFrameCache.IsFresh(key, root));

        var framePath = VideoFrameCache.FramePathFor(video, root);
        Directory.CreateDirectory(Path.GetDirectoryName(framePath)!);
        File.WriteAllBytes(framePath, new byte[8]);

        // 有帧但没元数据：仍然不算命中
        Assert.False(VideoFrameCache.IsFresh(key, root));

        Assert.True(VideoFrameCache.WriteMetadata(key!, VideoFrameOrigin.Ffmpeg, 3840, 2160, 8, root));
        Assert.True(VideoFrameCache.IsFresh(key, root));

        var metadata = VideoFrameCache.ReadMetadata(video, root);
        Assert.NotNull(metadata);
        Assert.Equal(VideoFrameOrigin.Ffmpeg, metadata!.Origin);
        Assert.Equal(3840, metadata.Width);
        Assert.Equal(2160, metadata.Height);

        // 帧文件被截断（半截写入）：不算命中
        File.WriteAllBytes(framePath, new byte[4]);
        Assert.False(VideoFrameCache.IsFresh(key, root));
    }

    [Fact]
    public void Cache_key_changes_when_the_video_changes()
    {
        using var temp = new TempFolder("absentia-frame-key");
        var video = temp.File("wallpaper.mp4");
        var root = temp.SubDirectory("cache");

        File.WriteAllBytes(video, new byte[64]);
        Assert.True(VideoFrameCache.TryCreateKey(video, out var first, out _));

        var framePath = VideoFrameCache.FramePathFor(video, root);
        Directory.CreateDirectory(Path.GetDirectoryName(framePath)!);
        File.WriteAllBytes(framePath, new byte[8]);
        Assert.True(VideoFrameCache.WriteMetadata(first!, VideoFrameOrigin.MediaPlayer, 1280, 720, 8, root));
        Assert.True(VideoFrameCache.IsFresh(first, root));

        // 换了视频内容（大小变了）：旧帧不能被当成新视频的画面
        File.WriteAllBytes(video, new byte[128]);
        Assert.True(VideoFrameCache.TryCreateKey(video, out var second, out _));
        Assert.False(VideoFrameCache.IsFresh(second, root));
    }

    [Fact]
    public void TryCreateKey_reports_a_chinese_reason_for_a_missing_video()
    {
        using var temp = new TempFolder("absentia-frame-missing");
        var missing = temp.File("nope.mp4");

        Assert.False(VideoFrameCache.TryCreateKey(missing, out var key, out var error));
        Assert.Null(key);
        Assert.Contains("找不到", error);
    }

    // ---------------- 抓帧编排 ----------------

    [Fact]
    public void EnsureFrame_uses_the_media_player_fallback_when_ffmpeg_is_absent()
    {
        using var temp = new TempFolder("absentia-frame-fallback");
        var video = temp.File("wallpaper.mp4");
        File.WriteAllBytes(video, new byte[64]);
        var root = temp.SubDirectory("cache");
        var emptyPath = temp.SubDirectory("no-ffmpeg-here");
        var calls = 0;

        var options = new VideoFrameExtractorOptions
        {
            CacheRoot = root,
            FfmpegSearchPath = emptyPath,
            MediaPlayerFallback = _ =>
            {
                calls++;
                return new DecodedVideoFrame([0xFF, 0xD8, 0xFF, 0xE0, 1, 2, 3], 1280, 720);
            },
        };

        var result = VideoFrameExtractor.EnsureFrame(video, options);

        Assert.True(result.Success, result.Message);
        Assert.Equal(VideoFrameOrigin.MediaPlayer, result.Origin);
        Assert.NotNull(result.FramePath);
        Assert.True(File.Exists(result.FramePath));
        Assert.Equal(1280, result.Width);
        Assert.Equal(720, result.Height);
        Assert.Equal(1, calls);

        // 第二次：磁盘缓存命中，不再调兜底
        var second = VideoFrameExtractor.EnsureFrame(video, options);
        Assert.True(second.Success, second.Message);
        Assert.Equal(VideoFrameOrigin.Cache, second.Origin);
        Assert.Equal(1, calls);
    }

    [Fact]
    public void EnsureFrame_prefers_ffmpeg_and_records_its_origin()
    {
        using var temp = new TempFolder("absentia-frame-ffmpeg");
        var video = temp.File("wallpaper.mp4");
        File.WriteAllBytes(video, new byte[64]);
        var root = temp.SubDirectory("cache");
        var fakeFfmpeg = temp.File("ffmpeg.exe");
        File.WriteAllBytes(fakeFfmpeg, []);

        var options = new VideoFrameExtractorOptions
        {
            CacheRoot = root,
            FfmpegPath = fakeFfmpeg,
            FfmpegExtractor = (_, outputPath) =>
            {
                File.WriteAllBytes(outputPath, [1, 2, 3, 4]);
                return true;
            },
            MediaPlayerFallback = _ => throw new InvalidOperationException("不该走到兜底"),
        };

        var result = VideoFrameExtractor.EnsureFrame(video, options);

        Assert.True(result.Success, result.Message);
        Assert.Equal(VideoFrameOrigin.Ffmpeg, result.Origin);
        Assert.True(File.Exists(VideoFrameCache.FramePathFor(video, root)));
        Assert.Equal(VideoFrameOrigin.Ffmpeg, VideoFrameCache.ReadMetadata(video, root)!.Origin);
    }

    [Fact]
    public void EnsureFrame_falls_back_when_ffmpeg_fails()
    {
        using var temp = new TempFolder("absentia-frame-ffmpeg-fails");
        var video = temp.File("wallpaper.mp4");
        File.WriteAllBytes(video, new byte[64]);
        var root = temp.SubDirectory("cache");
        var fakeFfmpeg = temp.File("ffmpeg.exe");
        File.WriteAllBytes(fakeFfmpeg, []);
        var fallbackCalls = 0;

        var options = new VideoFrameExtractorOptions
        {
            CacheRoot = root,
            FfmpegPath = fakeFfmpeg,
            FfmpegExtractor = (_, _) => false,
            MediaPlayerFallback = _ =>
            {
                fallbackCalls++;
                return new DecodedVideoFrame([9, 9, 9], 640, 360);
            },
        };

        var result = VideoFrameExtractor.EnsureFrame(video, options);

        Assert.True(result.Success, result.Message);
        Assert.Equal(VideoFrameOrigin.MediaPlayer, result.Origin);
        Assert.Equal(1, fallbackCalls);
    }

    [Fact]
    public void EnsureFrame_reports_failure_when_both_paths_are_unavailable()
    {
        using var temp = new TempFolder("absentia-frame-fail");
        var video = temp.File("wallpaper.mp4");
        File.WriteAllBytes(video, new byte[64]);
        var root = temp.SubDirectory("cache");
        var emptyPath = temp.SubDirectory("no-ffmpeg-here");

        var result = VideoFrameExtractor.EnsureFrame(video, new VideoFrameExtractorOptions
        {
            CacheRoot = root,
            FfmpegSearchPath = emptyPath,
            MediaPlayerFallback = null,
        });

        Assert.False(result.Success);
        Assert.Equal(VideoFrameOrigin.Failed, result.Origin);
        Assert.Null(result.FramePath);
        Assert.Contains("无法提取视频帧", result.Message);
    }

    [Fact]
    public void EnsureFrame_rejects_a_missing_video()
    {
        using var temp = new TempFolder("absentia-frame-no-video");

        var result = VideoFrameExtractor.EnsureFrame(temp.File("nope.mp4"), new VideoFrameExtractorOptions
        {
            CacheRoot = temp.SubDirectory("cache"),
            FfmpegSearchPath = temp.Path,
            MediaPlayerFallback = _ => new DecodedVideoFrame([1], 1, 1),
        });

        Assert.False(result.Success);
        Assert.Contains("找不到", result.Message);
    }

    [Fact]
    public void TryExtract_reports_an_error_instead_of_throwing_for_a_missing_executable()
    {
        using var temp = new TempFolder("absentia-ffmpeg-run");
        var output = temp.File("frame.jpg");

        var ok = FfmpegFrameGrabber.TryExtract(
            temp.File("ffmpeg.exe"), temp.File("video.mp4"), output, TimeSpan.FromSeconds(2), 0.5, out var error);

        Assert.False(ok);
        Assert.False(string.IsNullOrWhiteSpace(error));
        Assert.False(File.Exists(output));
    }

    // ---------------- 退路：WE 预览图 ----------------

    [Fact]
    public void FindPreviewFile_looks_next_to_the_video()
    {
        using var temp = new TempFolder("absentia-preview-file");
        var video = temp.File("wallpaper.mp4");

        Assert.Null(LockScreenBackground.FindPreviewFile(video));

        File.WriteAllText(temp.File("preview.jpg"), "x");
        Assert.Equal(temp.File("preview.jpg"), LockScreenBackground.FindPreviewFile(video), ignoreCase: true);

        // gif 优先于 jpg（与扫描器的候选顺序一致）
        File.WriteAllText(temp.File("preview.gif"), "x");
        Assert.EndsWith("preview.gif", LockScreenBackground.FindPreviewFile(video), StringComparison.OrdinalIgnoreCase);
    }
}
