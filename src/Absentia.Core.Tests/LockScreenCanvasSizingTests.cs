using Absentia.Core;

namespace Absentia.Core.Tests;

public class LockScreenCanvasSizingTests
{
    [Fact]
    public void Default_keeps_the_3413x1440_baseline()
    {
        var layout = LockScreenLayout.Default();

        Assert.Equal(3413d, layout.CanvasWidth);
        Assert.Equal(1440d, layout.CanvasHeight);
        Assert.Equal(LockScreenLayout.BaseCanvasWidth, layout.CanvasWidth);
        Assert.Equal(LockScreenLayout.BaseCanvasHeight, layout.CanvasHeight);
    }

    [Fact]
    public void FitCanvasTo_5120x2160_scales_geometry_font_and_blur_proportionally()
    {
        var layout = LockScreenLayout.Default();
        var clock = Assert.Single(layout.Components, c => c.Kind == ComponentKind.Clock);
        var background = new LockScreenComponent { Kind = ComponentKind.Background, BackgroundBlur = 12 };
        layout.Components.Add(background);

        Assert.True(layout.FitCanvasTo(5120, 2160));

        var sx = 5120d / 3413d;
        const double sy = 1.5;
        Assert.Equal(5120d, layout.CanvasWidth);
        Assert.Equal(2160d, layout.CanvasHeight);
        Assert.Equal(64 * sx, clock.X, 2);
        Assert.Equal(592 * sy, clock.Y, 2);
        Assert.Equal(400 * sx, clock.Width, 2);
        Assert.Equal(92 * sy, clock.Height, 2);
        Assert.Equal(64 * sy, clock.FontSize, 2);
        Assert.Equal(12 * sx, background.BackgroundBlur, 2);
    }

    [Fact]
    public void FitCanvasTo_same_size_is_a_noop_and_returns_false()
    {
        var layout = LockScreenLayout.Default();
        var before = layout.Components.Select(c => (c.X, c.Y, c.Width, c.Height, c.FontSize)).ToArray();

        Assert.False(layout.FitCanvasTo(3413, 1440));
        Assert.False(layout.FitCanvasTo(3413.0001, 1440.0001));

        Assert.Equal(before, layout.Components.Select(c => (c.X, c.Y, c.Width, c.Height, c.FontSize)).ToArray());
    }

    [Theory]
    [InlineData(0, 1080)]
    [InlineData(1920, 0)]
    [InlineData(-1920, 1080)]
    [InlineData(double.NaN, 1080)]
    [InlineData(1920, double.PositiveInfinity)]
    public void FitCanvasTo_rejects_invalid_sizes(double width, double height)
    {
        var layout = LockScreenLayout.Default();
        var before = layout.CanvasWidth;

        Assert.False(layout.FitCanvasTo(width, height));
        Assert.Equal(before, layout.CanvasWidth);
        Assert.Equal(3413d, layout.CanvasWidth);
        Assert.Equal(1440d, layout.CanvasHeight);
    }

    [Fact]
    public void Default_with_canvas_scales_the_default_layout_to_that_canvas()
    {
        var layout = LockScreenLayout.Default(5120, 2160);
        var clock = Assert.Single(layout.Components, c => c.Kind == ComponentKind.Clock);

        Assert.Equal(5120d, layout.CanvasWidth);
        Assert.Equal(2160d, layout.CanvasHeight);
        Assert.Equal(592 * 1.5, clock.Y, 2);
        Assert.Equal(64 * 1.5, clock.FontSize, 2);
    }

    [Fact]
    public void FitCanvasTo_can_scale_down_and_back_without_drift()
    {
        var layout = LockScreenLayout.Default();
        var clock = Assert.Single(layout.Components, c => c.Kind == ComponentKind.Clock);
        var originalX = clock.X;

        Assert.True(layout.FitCanvasTo(2560, 1440));
        Assert.Equal(2560d, layout.CanvasWidth);
        Assert.Equal(originalX * (2560d / 3413d), clock.X, 2);

        Assert.True(layout.FitCanvasTo(3413, 1440));
        Assert.Equal(originalX, clock.X, 1);
        Assert.Equal(64d, clock.FontSize, 1);
    }

    [Fact]
    public void FitCanvasTo_introducing_a_16_by_10_screen_keeps_viewbox_equivalent_aspect()
    {
        // 3413×1440 → 1920×1200：旧实现用 Viewbox Stretch=Fill 非等比拉伸；现在按 sx/sy 分别缩放
        // 组件，观感应与旧拉伸一致，而不是简单地把两端裁掉。
        var layout = LockScreenLayout.Default();
        var clock = Assert.Single(layout.Components, c => c.Kind == ComponentKind.Clock);

        Assert.True(layout.FitCanvasTo(1920, 1200));
        Assert.Equal(64 * (1920d / 3413d), clock.X, 2);
        Assert.Equal(592 * (1200d / 1440d), clock.Y, 2);
        Assert.Equal(64 * (1200d / 1440d), clock.FontSize, 2);
    }
}
