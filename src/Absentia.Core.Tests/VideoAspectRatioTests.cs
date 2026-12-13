using Absentia.Core;

namespace Absentia.Core.Tests;

/// <summary>
/// 宽高比的化简与文案（选择器卡片上的「1920×1080 · 16:9」）。
/// </summary>
public class VideoAspectRatioTests
{
    [Theory]
    [InlineData(1920, 1080, 16, 9)]
    [InlineData(3840, 2160, 16, 9)]
    [InlineData(1080, 1920, 9, 16)]
    [InlineData(512, 512, 1, 1)]
    [InlineData(2560, 1080, 64, 27)]     // 21:9 的超宽屏，最简形式是 64:27
    [InlineData(1366, 768, 683, 384)]    // 不是标准比例时如实化简，不硬凑成 16:9
    [InlineData(1888, 1078, 944, 539)]   // 本机实测的一款壁纸（1888×1078）
    [InlineData(1280, 720, 16, 9)]
    [InlineData(7, 3, 7, 3)]             // 互质时保持不变
    public void Simplify_returns_the_lowest_terms_ratio(int width, int height, int expectedWidth, int expectedHeight)
    {
        var (numerator, denominator) = VideoAspectRatio.Simplify(width, height);

        Assert.Equal(expectedWidth, numerator);
        Assert.Equal(expectedHeight, denominator);
    }

    [Theory]
    [InlineData(1920, 1080, "16:9")]
    [InlineData(3840, 2160, "16:9")]
    [InlineData(1080, 1920, "9:16")]
    [InlineData(512, 512, "1:1")]
    [InlineData(2560, 1080, "64:27")]
    public void ToRatioText_is_a_colon_ratio(int width, int height, string expected)
    {
        Assert.Equal(expected, VideoAspectRatio.ToRatioText(width, height));
    }

    [Theory]
    [InlineData(1920, 1080, "1920×1080")]
    [InlineData(1888, 1078, "1888×1078")]
    public void ToSizeText_uses_the_multiplication_sign(int width, int height, string expected)
    {
        Assert.Equal(expected, VideoAspectRatio.ToSizeText(width, height));
    }

    [Theory]
    [InlineData(1920, 1080, "1920×1080 · 16:9")]
    [InlineData(3840, 2160, "3840×2160 · 16:9")]
    [InlineData(1080, 1920, "1080×1920 · 9:16")]
    [InlineData(512, 512, "512×512 · 1:1")]
    public void ToLabel_is_what_the_picker_shows(int width, int height, string expected)
    {
        Assert.Equal(expected, VideoAspectRatio.ToLabel(width, height));
    }

    [Theory]
    [InlineData(0, 0)]
    [InlineData(1920, 0)]
    [InlineData(0, 1080)]
    [InlineData(-1920, 1080)]
    [InlineData(1920, -1080)]
    public void Unknown_dimensions_degrade_to_the_unknown_label(int width, int height)
    {
        Assert.False(VideoAspectRatio.IsKnown(width, height));
        Assert.Equal(VideoAspectRatio.UnknownText, VideoAspectRatio.ToLabel(width, height));
        Assert.Equal(string.Empty, VideoAspectRatio.ToSizeText(width, height));
        Assert.Equal(string.Empty, VideoAspectRatio.ToRatioText(width, height));
        Assert.Equal((0, 0), VideoAspectRatio.Simplify(width, height));
    }

    /// <summary>未知尺寸的文案是需求里写死的那四个字。</summary>
    [Fact]
    public void Unknown_text_is_the_agreed_wording() =>
        Assert.Equal("尺寸未知", VideoAspectRatio.UnknownText);

    [Theory]
    [InlineData(12, 8, 4)]
    [InlineData(1920, 1080, 120)]
    [InlineData(7, 13, 1)]
    [InlineData(0, 5, 5)]
    [InlineData(-4, -6, 2)]
    [InlineData(0, 0, 1)]   // 两个都是 0 时返回 1，调用方不会除零
    public void GreatestCommonDivisor_behaves(int a, int b, int expected) =>
        Assert.Equal(expected, VideoAspectRatio.GreatestCommonDivisor(a, b));
}
