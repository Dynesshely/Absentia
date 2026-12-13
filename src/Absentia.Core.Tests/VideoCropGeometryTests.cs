using Absentia.Core;

namespace Absentia.Core.Tests;

/// <summary>
/// 属性面板缩略图上那枚白框的几何（<see cref="VideoCropGeometry"/>）。
/// <para>
/// 用户原话：「直接给缩略图，然后用白方框表示当前实际可见部分，用户自己就能调整到底看到哪一部分了」。
/// 白框 = 当前可见区域，尺寸固定（画面比例不变），只移动位置；可移动范围由「溢出量」决定。
/// </para>
/// <para>
/// 容器取 5120×2160（与设计画布 3413×1440 同为 2.37:1，放大到 5120 屏）：
/// 16:9 视频铺上去是 5120×2880，可见高占比 = 2160/2880 = 75%，白框就是「宽占满、高 75%」的宽扁矩形。
/// </para>
/// </summary>
public class VideoCropGeometryTests
{
    private const double CanvasWidth = 5120;
    private const double CanvasHeight = 2160;

    /// <summary>16:9 的缩略图（288×162），与属性面板实际尺寸一致。</summary>
    private const double ThumbnailWidth = 288;
    private const double ThumbnailHeight = 162;

    private static VideoCropGeometry.CropFrame Frame(double offsetX, double offsetY) =>
        VideoCropGeometry.Compute(ThumbnailWidth, ThumbnailHeight, 3840, 2160, CanvasWidth, CanvasHeight, offsetX, offsetY);

    [Fact]
    public void A_16_by_9_video_in_a_2_37_by_1_canvas_gives_a_flat_window_75_percent_tall()
    {
        var frame = Frame(0.5, 0.5);

        // 横向没有溢出 → 白框宽度铺满缩略图；纵向 2160/2880 = 75%
        Assert.Equal(ThumbnailWidth, frame.Width, 6);
        Assert.Equal(ThumbnailHeight * 0.75, frame.Height, 6);
        Assert.Equal(0, frame.TravelX, 6);
        Assert.Equal(ThumbnailHeight * 0.25, frame.TravelY, 6);
    }

    [Fact]
    public void The_window_starts_at_the_top_when_the_offset_is_zero()
    {
        var frame = Frame(0.5, 0.0);

        Assert.Equal(0, frame.Y, 6);
    }

    [Fact]
    public void The_window_ends_at_the_bottom_when_the_offset_is_one()
    {
        var frame = Frame(0.5, 1.0);

        Assert.Equal(ThumbnailHeight, frame.Y + frame.Height, 6);
    }

    [Theory]
    [InlineData(0.0)]
    [InlineData(0.25)]
    [InlineData(0.5)]
    [InlineData(0.75)]
    [InlineData(1.0)]
    public void The_window_moves_linearly_with_the_offset(double offsetY)
    {
        var frame = Frame(0.5, offsetY);

        Assert.Equal(offsetY * frame.TravelY, frame.Y, 6);
    }

    [Fact]
    public void The_window_never_leaves_the_thumbnail()
    {
        foreach (var offsetX in new[] { 0.0, 0.5, 1.0 })
        {
            foreach (var offsetY in new[] { 0.0, 0.5, 1.0 })
            {
                var frame = Frame(offsetX, offsetY);

                Assert.True(frame.X >= -0.0001, $"白框左边越界：{frame.X}");
                Assert.True(frame.Y >= -0.0001, $"白框上边越界：{frame.Y}");
                Assert.True(frame.X + frame.Width <= ThumbnailWidth + 0.0001, "白框右边越界");
                Assert.True(frame.Y + frame.Height <= ThumbnailHeight + 0.0001, "白框下边越界");
            }
        }
    }

    [Fact]
    public void The_window_keeps_the_canvas_aspect_ratio()
    {
        // 白框代表「可见窗口」，它的比例永远是画布比例（2.37:1），与视频比例无关
        foreach (var (videoWidth, videoHeight) in new[] { (3840, 2160), (1080, 1920), (1080, 1080) })
        {
            var frame = VideoCropGeometry.Compute(
                ThumbnailWidth, ThumbnailHeight, videoWidth, videoHeight, CanvasWidth, CanvasHeight, 0.5, 0.5);

            Assert.Equal(CanvasWidth / CanvasHeight, frame.Width / frame.Height, 6);
        }
    }

    [Fact]
    public void A_fully_overflowing_video_can_be_panned_vertically()
    {
        // 竖屏视频（1080×1920）铺 2.37:1 画布：宽度撑满、上下巨量溢出 → 白框很矮，纵向可大幅拖动
        var frame = VideoCropGeometry.Compute(ThumbnailWidth, 240, 1080, 1920, CanvasWidth, CanvasHeight, 0.5, 0.0);

        Assert.Equal(0, frame.TravelX, 6);
        Assert.True(frame.TravelY > 100, $"纵向可移动范围太小：{frame.TravelY}");
        Assert.Equal(0, frame.Y, 6);
        Assert.Equal(240, frame.Y + frame.Height + frame.TravelY, 6);
    }

    [Fact]
    public void An_unknown_video_size_covers_the_whole_thumbnail_and_cannot_move()
    {
        var frame = VideoCropGeometry.Compute(ThumbnailWidth, ThumbnailHeight, 0, 0, CanvasWidth, CanvasHeight, 0.0, 0.0);

        Assert.Equal(new VideoCropGeometry.CropFrame(0, 0, ThumbnailWidth, ThumbnailHeight, 0, 0), frame);
    }

    [Fact]
    public void A_thumbnail_with_a_wrong_aspect_ratio_still_centers_the_picture()
    {
        // 缩略图容器比 16:9 更扁（288×100）时，完整画面按 contain 摆放：
        // 内容两侧留边，白框不会铺满整张缩略图
        var frame = VideoCropGeometry.Compute(288, 100, 3840, 2160, CanvasWidth, CanvasHeight, 0.5, 0.5);

        Assert.True(frame.Width < 288, "16:9 的内容放进更扁的缩略图时两侧应该有留边");
        Assert.Equal((288 - frame.Width) / 2, frame.X, 6);   // 横向没有溢出 → 白框居中
        Assert.Equal(CanvasWidth / CanvasHeight, frame.Width / frame.Height, 6);
    }

    [Fact]
    public void A_broken_canvas_or_thumbnail_does_not_throw()
    {
        Assert.Equal(default, VideoCropGeometry.Compute(0, 0, 3840, 2160, CanvasWidth, CanvasHeight, 0.5, 0.5));

        var brokenCanvas = VideoCropGeometry.Compute(ThumbnailWidth, ThumbnailHeight, 3840, 2160, 0, 0, 0.5, 0.5);
        Assert.Equal(new VideoCropGeometry.CropFrame(0, 0, ThumbnailWidth, ThumbnailHeight, 0, 0), brokenCanvas);
    }

    [Fact]
    public void An_out_of_range_offset_is_clamped_to_the_thumbnail_edges()
    {
        var top = VideoCropGeometry.Compute(ThumbnailWidth, ThumbnailHeight, 3840, 2160, CanvasWidth, CanvasHeight, 0.5, -5);
        var bottom = VideoCropGeometry.Compute(ThumbnailWidth, ThumbnailHeight, 3840, 2160, CanvasWidth, CanvasHeight, 0.5, 5);

        Assert.Equal(0, top.Y, 6);
        Assert.Equal(ThumbnailHeight - top.Height, bottom.Y, 6);
    }

    [Fact]
    public void A_video_that_matches_the_canvas_ratio_has_no_room_to_move()
    {
        // 视频比例 = 画布比例时没有任何溢出：白框铺满缩略图，两个方向都不能拖
        var frame = VideoCropGeometry.Compute(
            ThumbnailWidth, ThumbnailHeight, (int)CanvasWidth, (int)CanvasHeight, CanvasWidth, CanvasHeight, 0.0, 0.0);

        Assert.Equal(0, frame.TravelX, 6);
        Assert.Equal(0, frame.TravelY, 6);

        // 没有可拖余量时白框 = 完整画面：16:9 的缩略图装 2.37:1 的视频，上下各留一条边
        var contentHeight = ThumbnailWidth * CanvasHeight / CanvasWidth;
        Assert.Equal(ThumbnailWidth, frame.Width, 6);
        Assert.Equal(contentHeight, frame.Height, 6);
        Assert.Equal((ThumbnailHeight - contentHeight) / 2, frame.Y, 6);
    }
}
