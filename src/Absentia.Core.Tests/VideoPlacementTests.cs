using Absentia.Core;

namespace Absentia.Core.Tests;

/// <summary>
/// 视频画面在容器里的绝对矩形（<see cref="VideoPlacement"/>）—— 遮罩窗口与编辑器画布预览共用这一个公式。
/// <para>
/// 验收标准（用户原话）：「offsetY = 0 时看到画面顶部，offsetY = 1 时看到底部，0.5 居中，且画面比例不变」。
/// </para>
/// <para>
/// 用 5120×2160 的容器（与设计画布 3413×1440 同为 2.37:1，只是放大到 5120 屏，
/// 这样 3840×2160 的视频铺上去刚好是 5120×2880、上下各溢出 360，数字都是整数，断言更清楚）。
/// </para>
/// </summary>
public class VideoPlacementTests
{
    private const double CanvasWidth = 5120;
    private const double CanvasHeight = 2160;

    /// <summary>16:9 视频按 UniformToFill 铺进 2.37:1 容器后的显示尺寸：5120×2880。</summary>
    private const double DisplayHeight = 2880;

    /// <summary>纵向溢出量 = 2880 − 2160 = 720（上下各 360）。</summary>
    private const double OverflowY = DisplayHeight - CanvasHeight;

    private static VideoPlacement.Rect Place(double offsetX, double offsetY, string stretch = "UniformToFill") =>
        VideoPlacement.Compute(CanvasWidth, CanvasHeight, 3840, 2160, stretch, offsetX, offsetY);

    [Fact]
    public void The_picture_is_centered_by_default()
    {
        var rect = Place(0.5, 0.5);

        Assert.Equal(CanvasWidth, rect.Width, 6);
        Assert.Equal(DisplayHeight, rect.Height, 6);
        Assert.Equal(0, rect.X, 6);
        Assert.Equal(-OverflowY / 2, rect.Y, 6);   // 上下各溢出 360
    }

    [Fact]
    public void Offset_zero_shows_the_top_of_the_picture()
    {
        var rect = Place(0.5, 0.0);

        // 画面顶边与容器顶边对齐 → 露出的正是画面顶部（底部 720 被裁掉）
        Assert.Equal(0, rect.Y, 6);
        Assert.Equal(0, -rect.Y, 6);
    }

    [Fact]
    public void Offset_one_shows_the_bottom_of_the_picture()
    {
        var rect = Place(0.5, 1.0);

        // 画面底边与容器底边对齐 → 露出的正是画面底部（顶部 720 被裁掉）
        Assert.Equal(-OverflowY, rect.Y, 6);
        Assert.Equal(rect.Height, -rect.Y + CanvasHeight, 6);   // 可见窗口的底 = 画面底
    }

    [Theory]
    [InlineData(0.0)]
    [InlineData(0.25)]
    [InlineData(0.5)]
    [InlineData(0.75)]
    [InlineData(1.0)]
    public void Vertical_offset_moves_the_picture_linearly(double offsetY)
    {
        var rect = Place(0.5, offsetY);

        Assert.Equal(-offsetY * OverflowY, rect.Y, 6);
    }

    [Fact]
    public void Horizontal_offset_does_nothing_when_the_width_exactly_fits()
    {
        // 这个例子里横向没有溢出（画面宽 = 容器宽），offsetX 不产生位移
        foreach (var offsetX in new[] { 0.0, 0.5, 1.0 })
            Assert.Equal(0, Place(offsetX, 0.5).X, 6);
    }

    [Fact]
    public void A_narrow_container_exposes_a_horizontal_overflow()
    {
        // 换一个比 16:9 更窄的容器（1080×1440）：此时是高度铺满、宽度溢出
        var rect = VideoPlacement.Compute(1080, 1440, 3840, 2160, "UniformToFill", 0.0, 0.5);

        Assert.Equal(1440 * 16.0 / 9.0, rect.Width, 6);   // 2560
        Assert.Equal(1440, rect.Height, 6);
        Assert.Equal(0, rect.X, 6);                        // offsetX = 0 → 露出画面左侧
        Assert.Equal(0, rect.Y, 6);

        var right = VideoPlacement.Compute(1080, 1440, 3840, 2160, "UniformToFill", 1.0, 0.5);
        Assert.Equal(-(2560 - 1080), right.X, 6);          // offsetX = 1 → 露出画面右侧
    }

    [Theory]
    [InlineData(0.0)]
    [InlineData(0.5)]
    [InlineData(1.0)]
    public void The_aspect_ratio_never_changes(double offsetY)
    {
        var rect = Place(0.5, offsetY);

        Assert.Equal(3840.0 / 2160.0, rect.Width / rect.Height, 6);
    }

    [Theory]
    [InlineData("Uniform")]
    [InlineData("Fill")]
    [InlineData("None")]
    public void Stretches_that_do_not_crop_ignore_the_offset(string stretch)
    {
        var left = VideoPlacement.Compute(CanvasWidth, CanvasHeight, 3840, 2160, stretch, 0.0, 0.0, 1.0);
        var center = VideoPlacement.Compute(CanvasWidth, CanvasHeight, 3840, 2160, stretch, 0.5, 0.5, 1.0);

        Assert.Equal(center, left);
    }

    [Fact]
    public void Uniform_is_centered_with_bars_on_both_sides()
    {
        var rect = VideoPlacement.Compute(CanvasWidth, CanvasHeight, 3840, 2160, "Uniform");

        Assert.Equal(3840, rect.Width, 6);
        Assert.Equal(CanvasHeight, rect.Height, 6);
        Assert.Equal((CanvasWidth - 3840) / 2, rect.X, 6);
        Assert.Equal(0, rect.Y, 6);
    }

    [Fact]
    public void Fill_covers_the_whole_container()
    {
        var rect = VideoPlacement.Compute(CanvasWidth, CanvasHeight, 3840, 2160, "Fill");

        Assert.Equal(new VideoPlacement.Rect(0, 0, CanvasWidth, CanvasHeight), rect);
    }

    [Fact]
    public void None_uses_the_native_pixels_scaled_with_the_canvas()
    {
        var rect = VideoPlacement.Compute(CanvasWidth, CanvasHeight, 3840, 2160, "None", 0.5, 0.5, 0.5);

        Assert.Equal(1920, rect.Width, 6);
        Assert.Equal(1080, rect.Height, 6);
        Assert.Equal((CanvasWidth - 1920) / 2, rect.X, 6);
        Assert.Equal((CanvasHeight - 1080) / 2, rect.Y, 6);
    }

    [Fact]
    public void An_unknown_video_size_falls_back_to_the_whole_container()
    {
        // 视频还没打开（遮罩窗口的 MediaOpened 之前）：铺满窗口、居中 —— 等于改动前的行为
        var rect = VideoPlacement.Compute(CanvasWidth, CanvasHeight, 0, 0, "UniformToFill", 0.0, 0.0);

        Assert.Equal(new VideoPlacement.Rect(0, 0, CanvasWidth, CanvasHeight), rect);
    }

    [Fact]
    public void A_broken_container_yields_an_empty_rect()
    {
        Assert.Equal(0, VideoPlacement.Compute(0, CanvasHeight, 3840, 2160, "UniformToFill", 0.5, 0.5).Width);
        Assert.Equal(0, VideoPlacement.Compute(CanvasWidth, double.NaN, 3840, 2160, "UniformToFill", 0.5, 0.5).Width);
    }

    [Fact]
    public void Offset_is_clamped_before_it_is_used()
    {
        // 手改 settings.json 写了个 5：最多只能露到底部，不能把画面挪出屏幕
        var rect = VideoPlacement.Compute(CanvasWidth, CanvasHeight, 3840, 2160, "UniformToFill", 5, 5);

        Assert.Equal(0, rect.X, 6);
        Assert.Equal(-OverflowY, rect.Y, 6);
    }

    [Fact]
    public void Overflow_reports_the_cropped_amount_only_for_uniform_to_fill()
    {
        var (x, y) = VideoPlacement.Overflow(CanvasWidth, CanvasHeight, 3840, 2160, "UniformToFill");
        Assert.Equal(0, x, 6);
        Assert.Equal(OverflowY, y, 6);

        var (uniformX, uniformY) = VideoPlacement.Overflow(CanvasWidth, CanvasHeight, 3840, 2160, "Uniform");
        Assert.Equal(0, uniformX, 6);
        Assert.Equal(0, uniformY, 6);
    }
}
