using Absentia.Core.Localization;

namespace Absentia.Core;

/// <summary>
/// 视频像素尺寸 / 宽高比的化简与文案（纯计算，无 IO）。
/// <para>
/// 为什么单列一个类：选择器卡片要标注 <c>1920×1080 · 16:9</c>，编辑器画布要按真实比例摆预览，
/// 两处都得把「1920×1080」化简成「16:9」。化简用的是最大公约数，所以 3840×2160 也是 16:9，
/// 1080×1920 是 9:16，512×512 是 1:1。
/// </para>
/// </summary>
public static class VideoAspectRatio
{
    /// <summary>读不到宽高（webm / 文件损坏 / 预览图缺失等）时的统一文案。</summary>
    public static string UnknownText => CoreLoc.Get("video.aspect.unknown", "尺寸未知");

    /// <summary>宽高都是正数才算「知道尺寸」。</summary>
    public static bool IsKnown(int width, int height) => width > 0 && height > 0;

    /// <summary>按最大公约数化简，返回最简整数比（1920×1080 → 16:9）。未知尺寸返回 (0, 0)。</summary>
    public static (int Width, int Height) Simplify(int width, int height)
    {
        if (!IsKnown(width, height))
            return (0, 0);

        var divisor = GreatestCommonDivisor(width, height);
        return (width / divisor, height / divisor);
    }

    /// <summary>最简比例文案（<c>16:9</c>）；未知尺寸返回空串。</summary>
    public static string ToRatioText(int width, int height)
    {
        if (!IsKnown(width, height))
            return string.Empty;

        var (numerator, denominator) = Simplify(width, height);
        return numerator.ToString(System.Globalization.CultureInfo.InvariantCulture)
            + ":" + denominator.ToString(System.Globalization.CultureInfo.InvariantCulture);
    }

    /// <summary>像素尺寸文案（<c>1920×1080</c>）；未知尺寸返回空串。</summary>
    public static string ToSizeText(int width, int height) =>
        IsKnown(width, height)
            ? width.ToString(System.Globalization.CultureInfo.InvariantCulture)
                + "×" + height.ToString(System.Globalization.CultureInfo.InvariantCulture)
            : string.Empty;

    /// <summary>选择器卡片用的完整标注：<c>1920×1080 · 16:9</c>；未知尺寸是 <see cref="UnknownText"/>。</summary>
    public static string ToLabel(int width, int height) =>
        IsKnown(width, height)
            ? ToSizeText(width, height) + " · " + ToRatioText(width, height)
            : UnknownText;

    /// <summary>最大公约数（欧几里得算法）。0 与负数按绝对值处理，两个都是 0 时返回 1 避免除零。</summary>
    public static int GreatestCommonDivisor(int a, int b)
    {
        long left = Math.Abs((long)a);
        long right = Math.Abs((long)b);

        while (right != 0)
        {
            (left, right) = (right, left % right);
        }

        return left == 0 ? 1 : (int)left;
    }
}
