namespace Absentia.Core;

/// <summary>一个屏幕工作区（WPF 设备无关单位，原点在虚拟屏幕左上角，左/上可为负）。</summary>
public readonly record struct WorkArea(double Left, double Top, double Width, double Height)
{
    public double Right => Left + Width;
    public double Bottom => Top + Height;

    public bool IsValid =>
        double.IsFinite(Left) && double.IsFinite(Top) &&
        double.IsFinite(Width) && double.IsFinite(Height) &&
        Width > 0 && Height > 0;
}

/// <summary>解析后的窗口位置和尺寸（WPF 的 Left/Top/Width/Height）。</summary>
public readonly record struct WindowGeometry(double Left, double Top, double Width, double Height);

/// <summary>
/// 把上次保存的窗口几何规范化到当前可见的工作区：
/// 宽高夹在 [MinWidth/MinHeight, 工作区]；位置保证窗口完整落在工作区里。
/// 保存的显示器已断开、分辨率变小或坐标是 NaN 时不会把窗口丢到屏幕外。
/// </summary>
public static class WindowPlacement
{
    public static WindowGeometry Resolve(
        double? savedLeft, double? savedTop, double? savedWidth, double? savedHeight,
        double defaultWidth, double defaultHeight,
        double minWidth, double minHeight,
        IReadOnlyList<WorkArea> workAreas)
    {
        var width = CoerceSize(savedWidth, defaultWidth, minWidth);
        var height = CoerceSize(savedHeight, defaultHeight, minHeight);

        var usable = new List<WorkArea>();
        if (workAreas is not null)
            foreach (var area in workAreas)
                if (area.IsValid)
                    usable.Add(area);

        if (usable.Count == 0)
            return new WindowGeometry(savedLeft ?? 0, savedTop ?? 0, width, height);

        var hasPosition = IsFinite(savedLeft) && IsFinite(savedTop);
        var target = hasPosition
            ? PickArea(usable, savedLeft!.Value, savedTop!.Value, width, height)
            : usable[0];

        width = ClampToWorkArea(width, minWidth, target.Width);
        height = ClampToWorkArea(height, minHeight, target.Height);

        if (!hasPosition)
        {
            return new WindowGeometry(
                target.Left + (target.Width - width) / 2,
                target.Top + (target.Height - height) / 2,
                width,
                height);
        }

        return new WindowGeometry(
            ClampStart(savedLeft!.Value, target.Left, target.Right, width),
            ClampStart(savedTop!.Value, target.Top, target.Bottom, height),
            width,
            height);
    }

    private static bool IsFinite(double? value) => value.HasValue && double.IsFinite(value.Value);

    private static double CoerceSize(double? saved, double fallback, double minimum)
    {
        var value = IsFinite(saved) && saved!.Value > 0 ? saved.Value : fallback;
        if (!double.IsFinite(value) || value <= 0)
            value = minimum;
        return Math.Max(value, minimum);
    }

    private static double ClampToWorkArea(double wanted, double minimum, double areaLength)
    {
        // 工作区比最小尺寸还小时以工作区为准（WPF 的 MinWidth 仍然优先，但至少不超出屏幕）。
        var effectiveMin = Math.Min(Math.Max(minimum, 0), areaLength);
        return Math.Clamp(wanted, effectiveMin, areaLength);
    }

    private static double ClampStart(double wanted, double areaStart, double areaEnd, double length)
    {
        var max = areaEnd - length;
        if (max <= areaStart)
            return areaStart;
        return Math.Clamp(wanted, areaStart, max);
    }

    private static WorkArea PickArea(List<WorkArea> areas, double left, double top, double width, double height)
    {
        var stored = new WorkArea(left, top, width, height);
        var best = areas[0];
        var bestOverlap = -1.0;
        foreach (var area in areas)
        {
            var overlap = OverlapArea(stored, area);
            if (overlap > bestOverlap)
            {
                bestOverlap = overlap;
                best = area;
            }
        }

        if (bestOverlap > 0)
            return best;

        // 完全落在已断开的显示器上：选中心离它最近的工作区。
        var cx = left + width / 2;
        var cy = top + height / 2;
        var bestDistance = double.PositiveInfinity;
        foreach (var area in areas)
        {
            var dx = cx - (area.Left + area.Right) / 2;
            var dy = cy - (area.Top + area.Bottom) / 2;
            var distance = dx * dx + dy * dy;
            if (distance < bestDistance)
            {
                bestDistance = distance;
                best = area;
            }
        }

        return best;
    }

    private static double OverlapArea(WorkArea a, WorkArea b)
    {
        var w = Math.Min(a.Right, b.Right) - Math.Max(a.Left, b.Left);
        var h = Math.Min(a.Bottom, b.Bottom) - Math.Max(a.Top, b.Top);
        return w > 0 && h > 0 ? w * h : 0;
    }
}
