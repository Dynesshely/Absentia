using Absentia.Core;

namespace Absentia.Core.Tests;

/// <summary>
/// 编辑器画布上「视频画面」矩形（<see cref="VideoPreviewLayout"/>）。
/// <para>
/// 验收标准（用户原话）：一个 3840×2160 的视频，在 3413×1440 的画布上，
/// UniformToFill 必须看起来是「宽屏画面铺满超宽画布」，**不是一个正方形**。
/// </para>
/// </summary>
public class VideoPreviewLayoutTests
{
    private const double CanvasWidth = 3413;
    private const double CanvasHeight = 1440;

    [Fact]
    public void UniformToFill_covers_the_canvas_and_crops_the_overhang()
    {
        // 画布 2.37:1 比视频 16:9（1.78:1）更宽 → 等比放大到铺满宽度，高度溢出被裁
        var bounds = VideoPreviewLayout.Compute(CanvasWidth, CanvasHeight, 3840, 2160, "UniformToFill");

        Assert.Equal(CanvasWidth, bounds.Width, 6);
        Assert.Equal(2160.0 * CanvasWidth / 3840.0, bounds.Height, 6);
        Assert.True(bounds.Height > CanvasHeight, "UniformToFill 至少一个方向要溢出（溢出部分由画布裁掉）");

        // 关键回归：绝不能变成正方形
        Assert.True(bounds.Width > bounds.Height * 1.7, $"视频矩形被压成 {bounds.Width}×{bounds.Height}，不像宽屏");
    }

    [Fact]
    public void Uniform_shows_the_whole_video_and_leaves_bars()
    {
        var bounds = VideoPreviewLayout.Compute(CanvasWidth, CanvasHeight, 3840, 2160, "Uniform");

        Assert.Equal(CanvasHeight, bounds.Height, 6);
        Assert.Equal(3840.0 * CanvasHeight / 2160.0, bounds.Width, 6);   // 2560
        Assert.True(bounds.Width < CanvasWidth, "Uniform 应该在更宽的方向上留边");
    }

    [Fact]
    public void Fill_stretches_to_the_whole_canvas()
    {
        var bounds = VideoPreviewLayout.Compute(CanvasWidth, CanvasHeight, 3840, 2160, "Fill");

        Assert.Equal(CanvasWidth, bounds.Width, 6);
        Assert.Equal(CanvasHeight, bounds.Height, 6);
    }

    [Fact]
    public void None_uses_the_native_pixel_size_scaled_with_the_canvas()
    {
        // 设计坐标下的「原始尺寸」= 视频原始像素；画布缩放 0.5 时预览里也只有一半
        var bounds = VideoPreviewLayout.Compute(CanvasWidth, CanvasHeight, 3840, 2160, "None", contentScale: 0.5);

        Assert.Equal(1920, bounds.Width, 6);
        Assert.Equal(1080, bounds.Height, 6);
    }

    [Theory]
    [InlineData("UniformToFill")]
    [InlineData("Uniform")]
    public void The_widescreen_ratio_is_preserved(string stretch)
    {
        var bounds = VideoPreviewLayout.Compute(CanvasWidth, CanvasHeight, 3840, 2160, stretch);

        Assert.Equal(3840.0 / 2160.0, bounds.Width / bounds.Height, 6);
    }

    [Fact]
    public void A_portrait_video_overflows_vertically_by_uniform_to_fill()
    {
        // 竖屏视频（1080×1920）铺在 2.37:1 的画布上：等比放大到铺满宽度，上下裁掉一大截
        var bounds = VideoPreviewLayout.Compute(CanvasWidth, CanvasHeight, 1080, 1920, "UniformToFill");

        Assert.Equal(CanvasWidth, bounds.Width, 6);
        Assert.Equal(1920.0 * CanvasWidth / 1080.0, bounds.Height, 6);   // ≈ 6067
        Assert.True(bounds.Height > CanvasHeight, "竖屏视频铺超宽画布时上下溢出（由画布裁掉）");
        Assert.Equal(1080.0 / 1920.0, bounds.Width / bounds.Height, 6);
    }

    [Fact]
    public void An_unknown_size_falls_back_to_the_canvas_ratio()
    {
        // 读不到视频宽高（webm / 文件坏了）：按画布比例铺满，也就是改动前的行为
        var bounds = VideoPreviewLayout.Compute(CanvasWidth, CanvasHeight, 0, 0, "UniformToFill");

        Assert.Equal(CanvasWidth, bounds.Width, 6);
        Assert.Equal(CanvasHeight, bounds.Height, 6);

        // 即使填充方式是 Uniform / None，尺寸未知时也退回画布比例（没有比例可用）
        Assert.Equal(CanvasWidth, VideoPreviewLayout.Compute(CanvasWidth, CanvasHeight, 0, 0, "Uniform").Width, 6);
        Assert.Equal(CanvasHeight, VideoPreviewLayout.Compute(CanvasWidth, CanvasHeight, 0, 0, "None").Height, 6);
    }

    [Fact]
    public void Stretch_aliases_numbers_and_garbage_are_normalized_first()
    {
        // 与 LockScreenBackground.NormalizeVideoStretch 同一套宽松规则：大小写 / 数字都认
        Assert.Equal(
            VideoPreviewLayout.Compute(CanvasWidth, CanvasHeight, 3840, 2160, "UniformToFill"),
            VideoPreviewLayout.Compute(CanvasWidth, CanvasHeight, 3840, 2160, "uniformtofill"));
        Assert.Equal(
            VideoPreviewLayout.Compute(CanvasWidth, CanvasHeight, 3840, 2160, "Uniform"),
            VideoPreviewLayout.Compute(CanvasWidth, CanvasHeight, 3840, 2160, "2"));

        // 认不出的值退回默认 UniformToFill
        Assert.Equal(
            VideoPreviewLayout.Compute(CanvasWidth, CanvasHeight, 3840, 2160, LockScreenBackground.DefaultVideoStretch),
            VideoPreviewLayout.Compute(CanvasWidth, CanvasHeight, 3840, 2160, "not-a-stretch"));
    }

    [Theory]
    [InlineData(0, 0)]
    [InlineData(-10, 100)]
    [InlineData(double.NaN, 100)]
    [InlineData(100, double.PositiveInfinity)]
    public void A_broken_canvas_yields_an_empty_rectangle(double canvasWidth, double canvasHeight)
    {
        var bounds = VideoPreviewLayout.Compute(canvasWidth, canvasHeight, 1920, 1080, "UniformToFill");

        Assert.Equal(0.0, bounds.Width);
        Assert.Equal(0.0, bounds.Height);
    }

    [Fact]
    public void A_broken_content_scale_does_not_break_the_none_branch()
    {
        var bounds = VideoPreviewLayout.Compute(CanvasWidth, CanvasHeight, 1920, 1080, "None", contentScale: double.NaN);

        Assert.Equal(1920, bounds.Width, 6);
        Assert.Equal(1080, bounds.Height, 6);
    }
}
