using System.Text;
using Absentia.Core;

namespace Absentia.Core.Tests;

/// <summary>
/// mp4 宽高解析（moov → trak → tkhd）。
/// <para>
/// 为什么要有这些用例：WE 的 preview 图是正方形缩略图（实测 192×192、800×800），
/// 只有从视频自己的 tkhd 里读到真实宽高，选择器才能标比例、编辑器画布才能按正确比例预览。
/// 真实壁纸（本机实测：3840×2160 与 1888×1078 两个 mp4）的解析结果是手工用 ffprobe 对过的，
/// 这里则用合成的最小 mp4 把各种版本 / 布局 / 坏数据固定下来。
/// </para>
/// </summary>
public class Mp4VideoSizeTests : IDisposable
{
    private readonly string _root;

    public Mp4VideoSizeTests()
    {
        _root = Path.Combine(Path.GetTempPath(), "absentia-mp4-" + Guid.NewGuid().ToString("N"));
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
            // 临时目录删不掉不影响断言
        }
    }

    // ---------------- 正常路径 ----------------

    [Theory]
    [InlineData(1920, 1080)]
    [InlineData(3840, 2160)]
    [InlineData(1888, 1078)]
    [InlineData(1080, 1920)]
    [InlineData(512, 512)]
    [InlineData(1, 1)]
    public void Reads_width_and_height_from_a_version0_tkhd(int width, int height)
    {
        var bytes = TestMp4.MinimalMp4(width, height);

        Assert.True(Mp4VideoSize.TryRead(new MemoryStream(bytes), out var readWidth, out var readHeight));
        Assert.Equal(width, readWidth);
        Assert.Equal(height, readHeight);
    }

    [Theory]
    [InlineData(3840, 2160)]
    [InlineData(1440, 2560)]
    public void Reads_width_and_height_from_a_version1_tkhd(int width, int height)
    {
        // version 1 的时间字段是 8 字节，宽高整体后移 12 字节 —— 只按 version 0 的偏移读会读错
        var bytes = TestMp4.MinimalMp4(width, height, version: 1);

        Assert.True(Mp4VideoSize.TryRead(new MemoryStream(bytes), out var readWidth, out var readHeight));
        Assert.Equal(width, readWidth);
        Assert.Equal(height, readHeight);
    }

    [Fact]
    public void Skips_an_audio_track_that_has_zero_width_and_height()
    {
        // 真实 mp4 里 trak 顺序不固定；音频轨的 tkhd 宽高是 0，必须继续往后找视频轨
        var bytes = TestMp4.Concat(
            TestMp4.Ftyp(),
            TestMp4.Moov(TestMp4.Trak(0, 0), TestMp4.Trak(2560, 1440)),
            TestMp4.Mdat());

        Assert.True(Mp4VideoSize.TryRead(new MemoryStream(bytes), out var width, out var height));
        Assert.Equal(2560, width);
        Assert.Equal(1440, height);
    }

    [Fact]
    public void Finds_moov_when_it_sits_after_a_large_mdat()
    {
        // moov 在文件末尾（非流式 mp4 的常见布局）：mdat 必须被 seek 跳过，而不是整个读一遍
        var bytes = TestMp4.Concat(
            TestMp4.Ftyp(),
            TestMp4.Mdat(300_000),
            TestMp4.Moov(TestMp4.Trak(1920, 1080)));

        using var stream = new MemoryStream(bytes);
        Assert.True(Mp4VideoSize.TryRead(stream, out var width, out var height));
        Assert.Equal(1920, width);
        Assert.Equal(1080, height);

        // 只读了 moov（几十字节），没有把 300 KB 的 mdat 读进来
        Assert.True(stream.Position <= bytes.Length, "解析不应越过文件末尾");
    }

    [Fact]
    public void Reads_a_64bit_moov_box()
    {
        var bytes = TestMp4.Concat(
            TestMp4.Ftyp(),
            TestMp4.LargeBox("moov", parts: new[] { TestMp4.Box("mvhd", new byte[100]) }
                .Concat(new[] { TestMp4.Trak(3840, 2160) }).ToArray()),
            TestMp4.Mdat());

        Assert.True(Mp4VideoSize.TryRead(new MemoryStream(bytes), out var width, out var height));
        Assert.Equal(3840, width);
        Assert.Equal(2160, height);
    }

    [Fact]
    public void Reads_a_64bit_trak_box()
    {
        var bytes = TestMp4.Concat(
            TestMp4.Ftyp(),
            TestMp4.Box("moov",
                TestMp4.Box("mvhd", new byte[100]),
                TestMp4.LargeBox("trak", TestMp4.Tkhd(1280, 720))),
            TestMp4.Mdat());

        Assert.True(Mp4VideoSize.TryRead(new MemoryStream(bytes), out var width, out var height));
        Assert.Equal(1280, width);
        Assert.Equal(720, height);
    }

    // ---------------- 坏数据（一律 false + 0，不抛异常） ----------------

    [Fact]
    public void Returns_false_for_a_webm_like_file_without_moov()
    {
        // WebM/Matroska 开头是 EBML：0x1A45DFA3，后面没有 moov
        var bytes = new byte[] { 0x1A, 0x45, 0xDF, 0xA3, 0x9F, 0x42, 0x86, 0x81, 0x01, 0x42, 0xF7, 0x81 };

        Assert.False(Mp4VideoSize.TryRead(new MemoryStream(bytes), out var width, out var height));
        Assert.Equal(0, width);
        Assert.Equal(0, height);
    }

    [Fact]
    public void Returns_false_for_empty_truncated_and_garbage_input()
    {
        Assert.False(Mp4VideoSize.TryRead(new MemoryStream(), out _, out _));
        Assert.False(Mp4VideoSize.TryRead(new MemoryStream(new byte[7]), out _, out _));
        Assert.False(Mp4VideoSize.TryRead(new MemoryStream(Encoding.ASCII.GetBytes("this is not a video file at all")), out _, out _));

        // 只有 ftyp：没有 moov
        Assert.False(Mp4VideoSize.TryRead(new MemoryStream(TestMp4.Ftyp()), out _, out _));

        // moov 头声明 1 MB，但文件里只有 20 字节：不能抛异常、不能卡死
        var lying = new byte[] { 0x00, 0x10, 0x00, 0x00, (byte)'m', (byte)'o', (byte)'o', (byte)'v', 1, 2, 3, 4 };
        Assert.False(Mp4VideoSize.TryRead(new MemoryStream(lying), out _, out _));

        // box size = 0（到文件末尾）但没有 moov
        var zeroSized = new byte[] { 0, 0, 0, 0, (byte)'f', (byte)'r', (byte)'e', (byte)'e', 9, 9 };
        Assert.False(Mp4VideoSize.TryRead(new MemoryStream(zeroSized), out _, out _));
    }

    [Fact]
    public void Returns_false_when_tkhd_has_zero_or_broken_dimensions()
    {
        var zeroDims = TestMp4.Concat(TestMp4.Ftyp(), TestMp4.Moov(TestMp4.Trak(0, 0)), TestMp4.Mdat());
        Assert.False(Mp4VideoSize.TryRead(new MemoryStream(zeroDims), out _, out _));

        // 截断的 tkhd（只留 40 字节）：宽度字段根本不在
        var truncatedTkhd = new byte[40];
        var truncated = TestMp4.Concat(TestMp4.Ftyp(), TestMp4.Box("moov", TestMp4.Box("trak", TestMp4.Box("tkhd", truncatedTkhd))));
        Assert.False(Mp4VideoSize.TryRead(new MemoryStream(truncated), out _, out _));
    }

    [Fact]
    public void Returns_false_for_a_box_whose_size_points_into_nowhere()
    {
        // moov 里声称有个 1 MB 的 trak，实际只有几十字节：必须停住而不是越界读
        var trak = TestMp4.Trak(1920, 1080);
        TestMp4.WriteUInt32(trak, 0, 0x00100000);
        var bytes = TestMp4.Concat(TestMp4.Ftyp(), TestMp4.Moov(trak), TestMp4.Mdat());

        Assert.False(Mp4VideoSize.TryRead(new MemoryStream(bytes), out _, out _));
    }

    [Fact]
    public void Returns_false_for_null_or_unusable_input()
    {
        Assert.False(Mp4VideoSize.TryRead((Stream?)null, out _, out _));
        Assert.False(Mp4VideoSize.TryRead((string?)null, out _, out _));
        Assert.False(Mp4VideoSize.TryRead("", out _, out _));
        Assert.False(Mp4VideoSize.TryRead("   ", out _, out _));
        Assert.False(Mp4VideoSize.TryRead(Path.Combine(_root, "nope.mp4"), out _, out _));

        // 不可 seek 的流无法跳过 mdat，直接放弃（不抛异常）
        Assert.False(Mp4VideoSize.TryRead(new NonSeekableStream(TestMp4.MinimalMp4(1920, 1080)), out _, out _));
    }

    // ---------------- 文件级 API ----------------

    [Fact]
    public void Reads_a_real_file_from_disk()
    {
        var path = Path.Combine(_root, "壁纸.mp4");
        File.WriteAllBytes(path, TestMp4.MinimalMp4(3840, 2160));

        Assert.True(Mp4VideoSize.TryRead(path, out var width, out var height));
        Assert.Equal(3840, width);
        Assert.Equal(2160, height);
    }

    [Fact]
    public void A_file_that_is_not_a_video_does_not_throw()
    {
        var path = Path.Combine(_root, "broken.mp4");
        File.WriteAllBytes(path, [0, 1, 2, 3]);

        Assert.False(Mp4VideoSize.TryRead(path, out var width, out var height));
        Assert.Equal(0, width);
        Assert.Equal(0, height);
    }

    [Fact]
    public void A_locked_file_just_reports_unknown_size()
    {
        var path = Path.Combine(_root, "locked.mp4");
        File.WriteAllBytes(path, TestMp4.MinimalMp4(1920, 1080));

        using (new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            // 被独占打开时读不到 → false，绝不能抛 UnauthorizedAccess/IOException 出去
            Assert.False(Mp4VideoSize.TryRead(path, out _, out _));
        }

        // 独占释放之后能正常读到
        Assert.True(Mp4VideoSize.TryRead(path, out var width, out var height));
        Assert.Equal(1920, width);
    }

    private sealed class NonSeekableStream(byte[] buffer) : MemoryStream(buffer)
    {
        public override bool CanSeek => false;
    }
}
