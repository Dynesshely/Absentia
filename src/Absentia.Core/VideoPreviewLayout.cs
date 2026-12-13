namespace Absentia.Core;

/// <summary>
/// 编辑器画布上「视频内容」应该占多大的一块矩形（纯计算，无 IO）。
/// <para>
/// 背景：WE 的 preview 图是正方形缩略图，视频本身是宽屏。编辑器要预览的是「真实视频铺在这块
/// 3413×1440 的画布上是什么样子」，所以先把视频的显示矩形按 <see cref="LockScreenBackground.NormalizeVideoStretch"/>
/// 的四种语义算出来，再让 preview 图铺满这块矩形（而不是铺满整块画布）。
/// </para>
/// <para>
/// 四种填充方式对应的矩形（都居中，可以超出画布 —— 超出的部分由画布的 ClipToBounds 裁掉，
/// 与 WPF <c>Stretch</c> 的行为一致）：
/// </para>
/// <list type="bullet">
/// <item><c>UniformToFill</c>（默认）：等比放大到**铺满**画布，多出的边裁掉；</item>
/// <item><c>Uniform</c>：等比缩放到**完整显示**，空出来的方向留黑边；</item>
/// <item><c>Fill</c>：直接拉满画布（不保持比例，真实视频会被拉变形）；</item>
/// <item><c>None</c>：按视频原始像素尺寸居中（大视频会超出画布并被裁）。</item>
/// </list>
/// </summary>
public static class VideoPreviewLayout
{
    /// <summary>矩形尺寸（预览像素）。位置永远是「画布居中」，所以只需要宽高。</summary>
    public readonly record struct Bounds(double Width, double Height);

    /// <summary>
    /// 算视频显示矩形的宽高。
    /// </summary>
    /// <param name="canvasWidth">画布宽（预览像素，已含缩放）。</param>
    /// <param name="canvasHeight">画布高（预览像素，已含缩放）。</param>
    /// <param name="videoWidth">视频真实宽度（像素）；0 表示未知。</param>
    /// <param name="videoHeight">视频真实高度（像素）；0 表示未知。</param>
    /// <param name="stretch">填充方式（见 <see cref="LockScreenBackground.NormalizeVideoStretch"/>）。</param>
    /// <param name="contentScale">
    /// 「设计坐标 → 预览像素」的比例，只在 <c>None</c> 分支用到（原始像素尺寸要跟着画布一起缩放）。
    /// </param>
    public static Bounds Compute(
        double canvasWidth,
        double canvasHeight,
        int videoWidth,
        int videoHeight,
        string? stretch,
        double contentScale = 1.0)
    {
        if (!IsPositiveFinite(canvasWidth) || !IsPositiveFinite(canvasHeight))
            return new Bounds(0, 0);

        // 宽高未知（webm / 文件坏了）：退回「按画布比例铺满」，也就是改动前的行为
        if (!VideoAspectRatio.IsKnown(videoWidth, videoHeight))
            return new Bounds(canvasWidth, canvasHeight);

        var scale = IsPositiveFinite(contentScale) ? contentScale : 1.0;

        switch (LockScreenBackground.NormalizeVideoStretch(stretch))
        {
            case "Fill":
                return new Bounds(canvasWidth, canvasHeight);

            case "None":
                return new Bounds(videoWidth * scale, videoHeight * scale);

            case "Uniform":
            {
                // 取较小的缩放系数：两个方向都放得下
                var factor = Math.Min((double)canvasWidth / videoWidth, (double)canvasHeight / videoHeight);
                return new Bounds(videoWidth * factor, videoHeight * factor);
            }

            default:
            {
                // UniformToFill：取较大的缩放系数，至少一个方向会超出画布（被裁掉）
                var factor = Math.Max((double)canvasWidth / videoWidth, (double)canvasHeight / videoHeight);
                return new Bounds(videoWidth * factor, videoHeight * factor);
            }
        }
    }

    private static bool IsPositiveFinite(double value) =>
        !double.IsNaN(value) && !double.IsInfinity(value) && value > 0;
}
