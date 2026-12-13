namespace Absentia.Core;

/// <summary>
/// 编辑器属性面板「画面位置」缩略图上那枚白框的几何（纯计算，无 IO）。
/// <para>
/// 模型：缩略图里画的是**完整视频画面**（从视频里抓的真实帧，按视频真实宽高比 contain 进一块矩形；
/// 抓不到帧时退回 WE 的正方形 preview 图，但那只是退路），白框 = 锁屏上真正可见的那一块。
/// 因为 UniformToFill 下画面比例不变、只是被裁掉一部分，所以白框**尺寸固定、只移动位置**。
/// </para>
/// <para>
/// 推导（画布 3413×1440，视频 3840×2160）：
/// UniformToFill 的缩放系数 <c>f = max(画布宽/视频宽, 画布高/视频高)</c>，
/// 画面显示尺寸是 <c>视频宽×f × 视频高×f</c>（这里是 3413×1920，纵向溢出 480）。
/// 可见窗口在视频原始像素里的宽高是 <c>画布宽/f × 画布高/f</c>，换成「占整幅画面的比例」：
/// </para>
/// <list type="bullet">
/// <item><c>可见宽占比 = 画布宽 / (f × 视频宽)</c> = 3413 / 3413 = 1.0（横向没有溢出）</item>
/// <item><c>可见高占比 = 画布高 / (f × 视频高)</c> = 1440 / 1920 = 0.75</item>
/// </list>
/// <para>
/// 所以 16:9 视频放进 2.37:1 的画布后，白框是「宽度占满、高度占 75%」的宽扁矩形，
/// 与需求里的 2160 / 2880 = 75% 一致。白框可移动的距离就是 <c>内容尺寸 × (1 − 可见占比)</c>
/// （<see cref="CropFrame.TravelX"/> / <see cref="CropFrame.TravelY"/>），拖动时用它把像素位移换成 offset 增量。
/// </para>
/// </summary>
public static class VideoCropGeometry
{
    /// <summary>
    /// 白框（以及它的可移动范围）。坐标是缩略图的局部像素，原点在缩略图左上角。
    /// </summary>
    /// <param name="X">白框左边。</param>
    /// <param name="Y">白框上边。</param>
    /// <param name="Width">白框宽（固定，不随 offset 变）。</param>
    /// <param name="Height">白框高（固定）。</param>
    /// <param name="TravelX">横向可移动距离（0 表示横向没有可调余量）。</param>
    /// <param name="TravelY">纵向可移动距离。</param>
    public readonly record struct CropFrame(double X, double Y, double Width, double Height, double TravelX, double TravelY);

    /// <summary>
    /// 算白框。视频尺寸未知（webm / mkv / 文件头不可读）时退回「白框铺满整张缩略图」，调用方据此置灰拖动。
    /// </summary>
    /// <param name="thumbnailWidth">缩略图宽（像素）。</param>
    /// <param name="thumbnailHeight">缩略图高（像素）。</param>
    /// <param name="videoWidth">视频真实宽度（像素）；0 = 未知。</param>
    /// <param name="videoHeight">视频真实高度（像素）；0 = 未知。</param>
    /// <param name="canvasWidth">画布宽（设计坐标或像素，只用到比例）。</param>
    /// <param name="canvasHeight">画布高。</param>
    /// <param name="offsetX">横向可见位置 0~1。</param>
    /// <param name="offsetY">纵向可见位置 0~1。</param>
    public static CropFrame Compute(
        double thumbnailWidth,
        double thumbnailHeight,
        int videoWidth,
        int videoHeight,
        double canvasWidth,
        double canvasHeight,
        double offsetX,
        double offsetY)
    {
        if (!IsPositiveFinite(thumbnailWidth) || !IsPositiveFinite(thumbnailHeight))
            return new CropFrame(0, 0, 0, 0, 0, 0);

        var full = new CropFrame(0, 0, thumbnailWidth, thumbnailHeight, 0, 0);

        if (!VideoAspectRatio.IsKnown(videoWidth, videoHeight)
            || !IsPositiveFinite(canvasWidth)
            || !IsPositiveFinite(canvasHeight))
            return full;

        // 完整画面按 contain 摆进缩略图（缩略图比例通常等于视频比例，这一步只是一个安全网）
        var contentScale = Math.Min(thumbnailWidth / videoWidth, thumbnailHeight / videoHeight);
        var contentWidth = videoWidth * contentScale;
        var contentHeight = videoHeight * contentScale;
        var contentX = (thumbnailWidth - contentWidth) / 2;
        var contentY = (thumbnailHeight - contentHeight) / 2;

        // UniformToFill 的缩放系数：与 VideoPreviewLayout 的默认分支完全一致
        var fillScale = Math.Max(canvasWidth / videoWidth, canvasHeight / videoHeight);
        if (!IsPositiveFinite(fillScale))
            return full;

        // 可见窗口占整幅画面的比例（≤1；等于 1 的那条边没有溢出）
        var visibleFractionX = Math.Clamp(canvasWidth / (fillScale * videoWidth), 0.0, 1.0);
        var visibleFractionY = Math.Clamp(canvasHeight / (fillScale * videoHeight), 0.0, 1.0);

        var frameWidth = contentWidth * visibleFractionX;
        var frameHeight = contentHeight * visibleFractionY;
        var travelX = Math.Max(0, contentWidth - frameWidth);
        var travelY = Math.Max(0, contentHeight - frameHeight);

        return new CropFrame(
            contentX + VideoOffset.Clamp(offsetX) * travelX,
            contentY + VideoOffset.Clamp(offsetY) * travelY,
            frameWidth,
            frameHeight,
            travelX,
            travelY);
    }

    private static bool IsPositiveFinite(double value) =>
        !double.IsNaN(value) && !double.IsInfinity(value) && value > 0;
}
