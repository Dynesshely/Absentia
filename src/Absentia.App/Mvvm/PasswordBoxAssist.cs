using System.Windows;
using System.Windows.Controls;

namespace Absentia.App.Mvvm;

/// <summary>
/// 让 <see cref="PasswordBox"/> 可以被绑定。
/// <see cref="PasswordBox.Password"/> 不是依赖属性（出于安全考虑），所以用附加属性做双向同步：
/// PasswordChanged 时回写 ViewModel，ViewModel 改动时再写回控件。
/// </summary>
public static class PasswordBoxAssist
{
    public static readonly DependencyProperty BoundPasswordProperty =
        DependencyProperty.RegisterAttached(
            "BoundPassword",
            typeof(string),
            typeof(PasswordBoxAssist),
            new FrameworkPropertyMetadata(
                string.Empty,
                FrameworkPropertyMetadataOptions.BindsTwoWayByDefault,
                OnBoundPasswordChanged));

    private static readonly DependencyProperty IsUpdatingProperty =
        DependencyProperty.RegisterAttached(
            "IsUpdating", typeof(bool), typeof(PasswordBoxAssist), new PropertyMetadata(false));

    private static readonly DependencyProperty IsHookedProperty =
        DependencyProperty.RegisterAttached(
            "IsHooked", typeof(bool), typeof(PasswordBoxAssist), new PropertyMetadata(false));

    public static string GetBoundPassword(DependencyObject obj) => (string)obj.GetValue(BoundPasswordProperty);

    public static void SetBoundPassword(DependencyObject obj, string value) => obj.SetValue(BoundPasswordProperty, value);

    private static bool GetIsUpdating(DependencyObject obj) => (bool)obj.GetValue(IsUpdatingProperty);

    private static void SetIsUpdating(DependencyObject obj, bool value) => obj.SetValue(IsUpdatingProperty, value);

    private static bool GetIsHooked(DependencyObject obj) => (bool)obj.GetValue(IsHookedProperty);

    private static void SetIsHooked(DependencyObject obj, bool value) => obj.SetValue(IsHookedProperty, value);

    private static void OnBoundPasswordChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is not PasswordBox box)
            return;

        if (!GetIsHooked(box))
        {
            box.PasswordChanged += (_, _) => OnPasswordChanged(box);
            SetIsHooked(box, true);
        }

        if (GetIsUpdating(box))
            return;

        var next = e.NewValue as string ?? string.Empty;
        if (box.Password == next)
            return;

        SetIsUpdating(box, true);
        box.Password = next;
        SetIsUpdating(box, false);
    }

    private static void OnPasswordChanged(PasswordBox box)
    {
        if (GetIsUpdating(box))
            return;

        SetIsUpdating(box, true);
        SetBoundPassword(box, box.Password);
        SetIsUpdating(box, false);
    }
}
