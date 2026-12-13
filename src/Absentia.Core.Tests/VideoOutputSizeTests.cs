using Absentia.Core;

namespace Absentia.Core.Tests;

/// <summary>
/// libvlc vmem 的**解码输出尺寸**（<see cref="VideoOutputSize"/>）。
/// <para>
/// 为什么要有上限：vmem 拿到的是 CPU 内存里的像素帧，每帧都要拷进 WPF 位图。
/// 4K 的 BGRA 帧是 33MB，60fps 就是每秒 2GB 的拷贝 —— 一屏锁屏背景不值这个代价，
/// 所以申请一个长边不超过 1600 的输出，由 libvlc 自己在视频输出链里缩放，
/// WPF 再把这块小位图铺到目标矩形（比例不变）。
/// </para>
/// </summary>
public class VideoOutputSizeTests
{
    [Fact]
    public void A_4k_16_by_9_video_is_scaled_down_to_the_cap_and_keeps_16_by_9()
    {
        var (width, height) = VideoOutputSize.Compute(3840, 2160);

        Assert.Equal(1600, width);
        Assert.Equal(900, height);
    }

    [Fact]
    public void A_1080p_video_is_scaled_down_too_because_its_long_side_exceeds_the_cap()
    {
        var (width, height) = VideoOutputSize.Compute(1920, 1080);

        Assert.Equal(1600, width);
        Assert.Equal(900, height);
    }

    [Fact]
    public void A_portrait_video_caps_its_height_and_keeps_the_ratio()
    {
        var (width, height) = VideoOutputSize.Compute(1080, 1920);

        Assert.Equal(900, width);
        Assert.Equal(1600, height);
    }

    [Fact]
    public void A_video_that_already_fits_is_not_upscaled()
    {
        var (width, height) = VideoOutputSize.Compute(640, 480);

        Assert.Equal(640, width);
        Assert.Equal(480, height);
    }

    [Fact]
    public void The_cap_is_configurable()
    {
        var (width, height) = VideoOutputSize.Compute(3840, 2160, 960);

        Assert.Equal(960, width);
        Assert.Equal(540, height);
    }

    [Fact]
    public void Unknown_dimensions_fall_back_to_16_by_9_at_the_cap()
    {
        // 解析不出视频轨（文件损坏 / 少见封装）也要能播：按 16:9 申请，画面最多比例不准，不会崩
        foreach (var (width, height) in new[] { (0, 0), (-1, 1080), (3840, 0) })
        {
            var (outputWidth, outputHeight) = VideoOutputSize.Compute(width, height);

            Assert.Equal(1600, outputWidth);
            Assert.Equal(900, outputHeight);
        }
    }

    [Fact]
    public void Odd_dimensions_are_rounded_up_to_even_numbers()
    {
        // YUV420 → BGRA 的色度转换对奇数宽高会留下半列像素，取偶最省事
        var (width, height) = VideoOutputSize.Compute(801, 601);

        Assert.Equal(0, width % 2);
        Assert.Equal(0, height % 2);
        Assert.True(width >= 801);
        Assert.True(height >= 601);
    }

    [Fact]
    public void The_result_is_never_smaller_than_two_pixels()
    {
        var (width, height) = VideoOutputSize.Compute(1, 1600);

        Assert.True(width >= 2);
        Assert.True(height >= 2);
    }

    [Fact]
    public void A_broken_cap_falls_back_to_the_default()
    {
        var (width, height) = VideoOutputSize.Compute(3840, 2160, 0);

        Assert.Equal(1600, width);
        Assert.Equal(900, height);
    }
}
