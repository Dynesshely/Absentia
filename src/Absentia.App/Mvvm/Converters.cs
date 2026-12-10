using System.Globalization;
using System.Windows;
using System.Windows.Data;

namespace Absentia.App.Mvvm;

/// <summary>字符串非空 → Visible（用于提示条 / 状态行）。</summary>
public sealed class NonEmptyStringToVisibilityConverter : IValueConverter
{
    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
        => string.IsNullOrWhiteSpace(value as string) ? Visibility.Collapsed : Visibility.Visible;

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture)
        => throw new NotSupportedException();
}
