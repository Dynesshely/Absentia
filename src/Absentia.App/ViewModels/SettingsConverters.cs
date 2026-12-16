using System.Globalization;
using System.Windows.Data;

namespace Absentia.App.ViewModels;

/// <summary>
/// 「绑定值 == ConverterParameter」→ true。设置窗口用它把一组 RadioButton / 单选卡片的
/// <c>IsChecked</c> 直接绑到同一个属性上（导航分组、锁屏形态、日志等级），
/// 不用为每个选项各写一个布尔属性，也不会出现两个选项同时为 true。
/// <para>
/// ConvertBack 只在「被勾选」时把参数值写回源属性；<b>取消勾选返回 <see cref="Binding.DoNothing"/></b>，
/// 否则同组里 A 被勾选、B 被自动取消时，会把属性先写成 A 再写成 B。
/// </para>
/// </summary>
public sealed class ValueEqualsConverter : IValueConverter
{
    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
        => Equals(value, parameter);

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture)
        => value is true && parameter is not null ? parameter : Binding.DoNothing;
}
