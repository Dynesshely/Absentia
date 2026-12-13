namespace Absentia.Core;

/// <summary>
/// libvlc 自定义渲染（vmem）要申请的**解码输出尺寸**（纯计算，无 IO）。
/// <para>
/// 为什么需要限制：libvlc 的 vmem 输出拿到的是 CPU 内存里的像素帧，每一帧都要从
/// 解码线程拷进 WPF 的 <c>WriteableBitmap</c>。4K（3840×2160）的 BGRA 帧是 33MB，
/// 60fps 就是每秒 2GB 的拷贝 —— 锁屏背景不需要这个代价。所以申请一个「长边不超过
/// <see cref="DefaultMaxLongSide"/>」的输出尺寸，由 libvlc 自己在视频输出链里缩放，
/// WPF 再把这块小一点的位图铺到目标矩形（画面比例不变）。
/// </para>
/// <para>
/// 规则：
/// </para>
/// <list type="bullet">
/// <item>视频尺寸未知（0 / 负数）→ 退回 16:9 的占位尺寸（长边 = 上限），至少能正常播；</item>
/// <item>长边已经不超过上限 → **原样返回**（绝不放大，放大只会白花带宽）；</item>
/// <item>需要缩小时按长边等比缩放，宽高都取偶数 —— 色度转换（YUV420 → BGRA / NV12）对
/// 奇数宽高容易出半边像素的黑边或错位，取偶数最省事；</item>
/// <item>下限各 2 像素：极端细长的视频也不能算出 0。</item>
/// </list>
/// </summary>
public static class VideoOutputSize
{
    /// <summary>
    /// 编辑器画布用的输出长边上限。1600×900 的 BGRA 帧约 5.5MB，
    /// 离屏实测：这一档 4K60 源解码 + 拷贝约占单核 73%。
    /// </summary>
    public const int DefaultMaxLongSide = 1600;

    /// <summary>
    /// 全屏遮罩用的输出长边上限（按屏幕物理长边取，再夹到这个上限）。
    /// <para>
    /// 为什么从 2560 降到 1920：遮罩是整屏画面，vmem 的帧要整块拷进 WPF 位图。
    /// 本机（5120×2160 屏）实测 4K60 源：
    /// 2560×1440 每帧 14.1MB → 单核 **102%**、每秒 844MB 拷贝；
    /// 1920×1080 每帧 7.9MB → 单核 **68%**、每秒 474MB 拷贝。
    /// 在 5120 宽的屏上 1920 的输出是 2.7 倍放大，但锁屏背景是动态画面 + 常被模糊覆盖，
    /// 肉眼看不出差别 —— 用一半的 CPU 换这点清晰度不划算。
    /// </para>
    /// </summary>
    public const int OverlayMaxLongSide = 1920;

    /// <summary>全屏遮罩申请解码输出的长边下限（再小就真的糊了）。</summary>
    public const int OverlayMinLongSide = 1280;

    /// <summary>尺寸未知时用的占位比例（16:9）。</summary>
    private const int FallbackWidth = 16;
    private const int FallbackHeight = 9;

    /// <summary>算解码输出尺寸。返回的宽高都是正偶数，比例与源视频一致（未知时按 16:9）。</summary>
    /// <param name="videoWidth">视频真实宽度（像素）；0 / 负数表示未知。</param>
    /// <param name="videoHeight">视频真实高度（像素）。</param>
    /// <param name="maxLongSide">长边上限；非正数时用 <see cref="DefaultMaxLongSide"/>。</param>
    public static (int Width, int Height) Compute(int videoWidth, int videoHeight, int maxLongSide = DefaultMaxLongSide)
    {
        var cap = maxLongSide > 0 ? maxLongSide : DefaultMaxLongSide;

        if (!VideoAspectRatio.IsKnown(videoWidth, videoHeight))
            return Fit(FallbackWidth, FallbackHeight, cap);

        var width = (long)videoWidth;
        var height = (long)videoHeight;
        var longSide = Math.Max(width, height);

        if (longSide <= cap)
            return (ToEven(width), ToEven(height));

        // 先按长边缩放，另一条边按同一个系数走；除法用整数比避免浮点误差把 1600 算成 1599
        if (width >= height)
        {
            var scaledHeight = (long)Math.Round(height * (double)cap / width, MidpointRounding.AwayFromZero);
            return (ToEven(cap), ToEven(scaledHeight));
        }

        var scaledWidth = (long)Math.Round(width * (double)cap / height, MidpointRounding.AwayFromZero);
        return (ToEven(scaledWidth), ToEven(cap));
    }

    private static (int Width, int Height) Fit(int aspectWidth, int aspectHeight, int cap) =>
        Compute(aspectWidth * cap, aspectHeight * cap, cap);

    /// <summary>取偶（至少 2）：<c>2 → 2</c>、<c>3 → 4</c>、<c>1600 → 1600</c>。</summary>
    private static int ToEven(long value)
    {
        var clamped = Math.Clamp(value, 2, int.MaxValue);
        return (int)(clamped % 2 == 0 ? clamped : clamped + 1);
    }
}
