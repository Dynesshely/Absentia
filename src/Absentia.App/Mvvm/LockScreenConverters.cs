using System.Globalization;
using System.Windows;
using System.Windows.Data;
using System.Windows.Media;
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
    private static readonly CultureInfo Zh = CultureInfo.GetCultureInfo("zh-CN");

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
            ComponentKind.Date => Format(vm.Now, component.Format ?? "yyyy年M月d日 dddd", Zh),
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

/// <summary>Left / Center / Right → TextAlignment（大小写不敏感，未知值按 Left）。</summary>
public sealed class TextAlignConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture) =>
        value is string align
            ? align.Trim().ToLowerInvariant() switch
            {
                "center" => TextAlignment.Center,
                "right" => TextAlignment.Right,
                _ => TextAlignment.Left,
            }
            : TextAlignment.Left;

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) =>
        throw new NotSupportedException();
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
/// 视频壁纸的填充方式字符串（<c>UniformToFill</c> / <c>Uniform</c> / <c>Fill</c> / <c>None</c>）
/// → <see cref="Stretch"/>。Core 不依赖 WPF，所以字符串到枚举的换算是 App 侧的事；
/// 解析复用 Core 的宽松规则（别名 / 大小写 / 数字都认，未知值按 UniformToFill），
/// 遮罩的 MediaElement 与编辑器画布预览图共用这一个转换器。
/// </summary>
public sealed class VideoStretchConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture) =>
        value is string text ? ToStretch(text) : Stretch.UniformToFill;

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) =>
        throw new NotSupportedException();

    /// <summary>字符串 → WPF Stretch；识别不出时退回 UniformToFill（改动前写死的值）。</summary>
    public static Stretch ToStretch(string? text) => LockScreenBackground.NormalizeVideoStretch(text) switch
    {
        "None" => Stretch.None,
        "Fill" => Stretch.Fill,
        "Uniform" => Stretch.Uniform,
        _ => Stretch.UniformToFill,
    };
}

/// <summary>
/// 视频壁纸横向「画面位置」（<see cref="LockScreenComponent.BackgroundVideoAlignX"/>）→ WPF
/// <see cref="HorizontalAlignment"/>。只有 UniformToFill 下才有意义：内容比容器大时对齐方式决定
/// 裁掉哪一边（WPF 既有语义）。
/// </summary>
public sealed class VideoAlignXConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture) =>
        ToHorizontalAlignment(value as string);

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) =>
        throw new NotSupportedException();

    /// <summary>字符串 → HorizontalAlignment；识别不出时退回 Center（改动前写死的居中裁切）。</summary>
    public static HorizontalAlignment ToHorizontalAlignment(string? text) =>
        VideoAlignment.NormalizeX(text) switch
        {
            "Left" => HorizontalAlignment.Left,
            "Right" => HorizontalAlignment.Right,
            _ => HorizontalAlignment.Center,
        };
}

/// <summary>
/// 视频壁纸纵向「画面位置」（<see cref="LockScreenComponent.BackgroundVideoAlignY"/>）→ WPF
/// <see cref="VerticalAlignment"/>，规则与 <see cref="VideoAlignXConverter"/> 对称。
/// </summary>
public sealed class VideoAlignYConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture) =>
        ToVerticalAlignment(value as string);

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) =>
        throw new NotSupportedException();

    /// <summary>字符串 → VerticalAlignment；识别不出时退回 Center。</summary>
    public static VerticalAlignment ToVerticalAlignment(string? text) =>
        VideoAlignment.NormalizeY(text) switch
        {
            "Top" => VerticalAlignment.Top,
            "Bottom" => VerticalAlignment.Bottom,
            _ => VerticalAlignment.Center,
        };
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
