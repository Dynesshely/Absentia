namespace Absentia.Core;

/// <summary>
/// 视频画面在容器里的**绝对位置与尺寸**（纯计算，无 IO）。
/// <para>
/// 为什么需要：旧实现把「画面位置」交给 WPF 的 <c>HorizontalAlignment</c> / <c>VerticalAlignment</c>
/// （只有三档，而且渲染层拿不到溢出量），编辑器画布预览也只能靠对齐摆放。
/// 改成连续 offset 之后，两端都必须知道「这块矩形到底摆在哪」：
/// 遮罩的 <c>MediaElement</c> 用它的 X/Y/宽/高做绝对定位（Canvas.Left/Top + 显式宽高），
/// 编辑器画布预览用同一套数值摆 preview 图 —— 于是两边永远是同一个公式，不会各算各的。
/// </para>
/// <para>
/// 尺寸沿用 <see cref="VideoPreviewLayout.Compute"/>（四种 <c>Stretch</c> 语义），这里只补「位置」：
/// </para>
/// <list type="bullet">
/// <item><c>UniformToFill</c>：画面等比放大到铺满容器，至少一个方向溢出。溢出方向上位置由 offset 决定
/// —— <c>X = -offsetX × 溢出量</c>、<c>Y = -offsetY × 溢出量</c>。
/// 代入 offset = 0 得到 0（画面左/上边缘贴容器边缘，露出画面顶部/左侧），
/// offset = 1 得到 −溢出量（露出底部/右侧），offset = 0.5 得到 −溢出量/2（居中，等于改动前的行为）。</item>
/// <item><c>Uniform</c> / <c>Fill</c> / <c>None</c>：不裁切，offset 不参与（与
/// <see cref="VideoAlignment.EffectiveX"/> 收敛成 Center 的旧规则一致），一律在容器里居中。</item>
/// </list>
/// <para>
/// 等价改写：相对「居中位置」的平移量是 <c>ty = (0.5 − offsetY) × 溢出量</c>。
/// offsetY = 0 时 ty 为正（把画面整体往下推），露出的正是画面顶部 —— 与验收标准
/// 「offsetY=0 看到顶部、offsetY=1 看到底部、0.5 居中」一致。
/// </para>
/// </summary>
public static class VideoPlacement
{
    /// <summary>容器坐标系里的一块矩形（预览像素或设备无关像素，取决于调用方）。</summary>
    public readonly record struct Rect(double X, double Y, double Width, double Height);

    /// <summary>
    /// 算视频画面在容器里的矩形（含位置）。
    /// </summary>
    /// <param name="containerWidth">容器宽（遮罩窗口的客户区宽 / 画布的预览像素宽）。</param>
    /// <param name="containerHeight">容器高。</param>
    /// <param name="videoWidth">视频真实宽度（像素）；0 表示未知。</param>
    /// <param name="videoHeight">视频真实高度（像素）；0 表示未知。</param>
    /// <param name="stretch">填充方式（见 <see cref="LockScreenBackground.NormalizeVideoStretch"/>）。</param>
    /// <param name="offsetX">横向可见位置 0~1（只对 UniformToFill 有意义）。</param>
    /// <param name="offsetY">纵向可见位置 0~1（只对 UniformToFill 有意义）。</param>
    /// <param name="contentScale">设计坐标 → 像素的比例，只在 <c>None</c> 分支用到。</param>
    public static Rect Compute(
        double containerWidth,
        double containerHeight,
        int videoWidth,
        int videoHeight,
        string? stretch,
        double offsetX = VideoOffset.Default,
        double offsetY = VideoOffset.Default,
        double contentScale = 1.0)
    {
        var bounds = VideoPreviewLayout.Compute(
            containerWidth,
            containerHeight,
            videoWidth,
            videoHeight,
            stretch,
            contentScale);

        if (bounds.Width <= 0 || bounds.Height <= 0 || !IsPositiveFinite(containerWidth) || !IsPositiveFinite(containerHeight))
            return new Rect(0, 0, Math.Max(0, bounds.Width), Math.Max(0, bounds.Height));

        // 不裁切的填充方式（以及尺寸未知的兜底矩形）一律居中
        if (!VideoAlignment.IsCropOnly(stretch))
            return new Rect((containerWidth - bounds.Width) / 2, (containerHeight - bounds.Height) / 2, bounds.Width, bounds.Height);

        var overflowX = Math.Max(0, bounds.Width - containerWidth);
        var overflowY = Math.Max(0, bounds.Height - containerHeight);

        return new Rect(
            -VideoOffset.Clamp(offsetX) * overflowX,
            -VideoOffset.Clamp(offsetY) * overflowY,
            bounds.Width,
            bounds.Height);
    }

    /// <summary>这个容器里 UniformToFill 的溢出量（像素）；不裁切或尺寸未知时为 (0, 0)。</summary>
    public static (double X, double Y) Overflow(
        double containerWidth,
        double containerHeight,
        int videoWidth,
        int videoHeight,
        string? stretch,
        double contentScale = 1.0)
    {
        if (!VideoAlignment.IsCropOnly(stretch))
            return (0, 0);

        var bounds = VideoPreviewLayout.Compute(containerWidth, containerHeight, videoWidth, videoHeight, stretch, contentScale);
        if (bounds.Width <= 0 || bounds.Height <= 0)
            return (0, 0);

        return (Math.Max(0, bounds.Width - containerWidth), Math.Max(0, bounds.Height - containerHeight));
    }

    private static bool IsPositiveFinite(double value) =>
        !double.IsNaN(value) && !double.IsInfinity(value) && value > 0;
}
