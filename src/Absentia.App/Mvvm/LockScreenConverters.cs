using System.Globalization;
using System.Windows;
using System.Windows.Data;
using System.Windows.Media;
using Absentia.App.Localization;
using Absentia.App.ViewModels;
using Absentia.Core;

namespace Absentia.App.Mvvm;

/// <summary>
/// 组件 → 文本。Clock / Date 用组件自带的 .NET 格式字符串算（时间取自 ViewModel 每秒刷新的 Now），
/// 其余 Kind 从 <see cref="OverlayViewModel"/> 取现成文案。
/// 绑定的第三个值只是让 MultiBinding 每秒重新求值，不参与计算。
/// </summary>
public sealed class LockScreenTextConverter : IMultiValueConverter
{
    public object Convert(object[] values, Type targetType, object parameter, CultureInfo culture)
    {
        if (values.Length == 0 || values[0] is not LockScreenComponent component)
            return string.Empty;

        if (values[1] is not OverlayViewModel vm)
            return component.Kind == ComponentKind.Text ? component.Text ?? string.Empty : string.Empty;

        return component.Kind switch
        {
            ComponentKind.Brand => vm.Brand,
            ComponentKind.Clock => Format(vm.Now, component.Format ?? "HH:mm", CultureInfo.InvariantCulture),
            ComponentKind.Date => Format(vm.Now, component.Format ?? Loc.Get("format.date.long"), CultureInfo.CurrentUICulture),
            ComponentKind.Status => vm.Title,
            ComponentKind.Subtitle => vm.Subtitle,
            ComponentKind.Hint => vm.EscapeHint,
            ComponentKind.ModeLabel => vm.ModeLabel,
            ComponentKind.Text => component.Text ?? string.Empty,
            _ => string.Empty,
        };
    }

    public object[] ConvertBack(object value, Type[] targetTypes, object parameter, CultureInfo culture) =>
        throw new NotSupportedException();

    private static string Format(DateTime now, string format, CultureInfo culture)
    {
        try
        {
            return now.ToString(format, culture);
        }
        catch (FormatException)
        {
            // 编辑器里手写的格式串可能不合法，此时退回该区域默认格式而不是让遮罩崩掉
            return now.ToString(culture);
        }
    }
}

/// <summary>#RRGGBB / #AARRGGBB → 冻结的 SolidColorBrush（带缓存，避免每秒重建画刷）。</summary>
public sealed class HexColorToBrushConverter : IValueConverter
{
    private static readonly Dictionary<string, Brush> Cache = new(StringComparer.OrdinalIgnoreCase);

    public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
    {
        if (value is not string text || string.IsNullOrWhiteSpace(text))
            return Brushes.Transparent;

        lock (Cache)
        {
            if (Cache.TryGetValue(text, out var cached))
                return cached;
        }

        Brush brush;
        try
        {
            brush = new SolidColorBrush((Color)ColorConverter.ConvertFromString(text)!);
            brush.Freeze();
        }
        catch (Exception ex) when (ex is FormatException or InvalidCastException or NullReferenceException)
        {
            brush = Brushes.Transparent;
        }

        lock (Cache)
        {
            Cache[text] = brush;
        }

        return brush;
    }

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) =>
        throw new NotSupportedException();
}

/// <summary>"Microsoft YaHei UI, Segoe UI" → FontFamily。拼错时退回 Segoe UI，不抛异常。</summary>
public sealed class FontFamilyNameConverter : IValueConverter
{
    private static readonly Dictionary<string, FontFamily> Cache = new(StringComparer.OrdinalIgnoreCase);

    public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
    {
        if (value is not string name || string.IsNullOrWhiteSpace(name))
            return new FontFamily("Segoe UI");

        lock (Cache)
        {
            if (Cache.TryGetValue(name, out var cached))
                return cached;
        }

        var family = new FontFamily(name);
        lock (Cache)
        {
            Cache[name] = family;
        }

        return family;
    }

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) =>
        throw new NotSupportedException();
}

/// <summary>Left / Center / Right / Justify → TextAlignment（大小写不敏感，未知值按 Left）。</summary>
public sealed class TextAlignConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture) =>
        value is string align
            ? align.Trim().ToLowerInvariant() switch
            {
                "center" => TextAlignment.Center,
                "right" => TextAlignment.Right,
                "justify" => TextAlignment.Justify,
                _ => TextAlignment.Left,
            }
            : TextAlignment.Left;

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) =>
        throw new NotSupportedException();
}

/// <summary>把一个字符串值（如 Align）与 ConverterParameter 比较成 bool，用于图标 ToggleButton 的选中态。</summary>
public sealed class StringEqualsConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture) =>
        value is string text && parameter is string expected &&
        string.Equals(text, expected, StringComparison.OrdinalIgnoreCase);

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) =>
        Binding.DoNothing;
}

/// <summary>
/// 组件种类的字重：时间与状态是原遮罩里的 Light（FW_LIGHT），其余 Normal。
/// 模型里没有字重字段（这一步不扩字段），所以按 Kind 固定。
/// </summary>
public sealed class ComponentKindFontWeightConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture) =>
        value is ComponentKind kind && kind is ComponentKind.Clock or ComponentKind.Status
            ? FontWeights.Light
            : FontWeights.Normal;

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) =>
        throw new NotSupportedException();
}

/// <summary>
/// 视频壁纸「画面位置」白框外面那圈压暗层：整张缩略图减去白框，用奇偶填充规则挖一个洞。
/// 六个绑定值依次是缩略图宽、高、白框 X、Y、宽、高（都来自
/// <see cref="ComponentItemViewModel"/> 的 Crop* 属性）。
/// <para>
/// 为什么用 Geometry 而不是画四块矩形：白框可以同时在两个方向移动，四块矩形的边界要跟着算，
/// 一处算错就会在缩略图上留下缝；奇偶填充一个形状就够，而且天然支持「白框比缩略图还大」这种边界情况
/// （内矩形超出外矩形时只剩外矩形，不会崩）。
/// </para>
/// </summary>
public sealed class CropMaskGeometryConverter : IMultiValueConverter
{
    public object Convert(object[] values, Type targetType, object parameter, CultureInfo culture)
    {
        if (values.Length < 6)
            return Geometry.Empty;

        var thumbnailWidth = ToNumber(values[0]);
        var thumbnailHeight = ToNumber(values[1]);
        if (thumbnailWidth <= 0 || thumbnailHeight <= 0)
            return Geometry.Empty;

        var group = new GeometryGroup { FillRule = FillRule.EvenOdd };
        group.Children.Add(new RectangleGeometry(new Rect(0, 0, thumbnailWidth, thumbnailHeight)));
        group.Children.Add(new RectangleGeometry(new Rect(
            ToNumber(values[2]),
            ToNumber(values[3]),
            Math.Max(0, ToNumber(values[4])),
            Math.Max(0, ToNumber(values[5])))));
        group.Freeze();
        return group;
    }

    public object[] ConvertBack(object value, Type[] targetTypes, object parameter, CultureInfo culture) =>
        throw new NotSupportedException();

    private static double ToNumber(object? value) =>
        value is double number && !double.IsNaN(number) && !double.IsInfinity(number) ? number : 0d;
}

/// <summary>数值偏移（参数如 "+2.5"）：提示卡片里高亮行比正文大一档，但不额外加字段。</summary>
public sealed class DoubleOffsetConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
    {
        if (value is not double number)
            return 0d;

        if (parameter is string text &&
            double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var offset))
            return number + offset;

        return number;
    }

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) =>
        throw new NotSupportedException();
}
