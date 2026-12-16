#nullable disable

using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Media3D;

namespace Absentia.App.Chrome
{
    /// <summary>
    /// 点击空白处统一失焦：在 Window 的 PreviewMouseDown（隧道事件，先于子控件）里判断，
    /// 如果 OriginalSource 向上找不到输入/可拖拽控件，就 Keyboard.ClearFocus()。
    /// <para>
    /// 只清键盘焦点（输入框的 IsKeyboardFocusWithin 聚焦边框会熄灭），不碰逻辑焦点与选择；
    /// 点击 TextBoxBase / PasswordBox / ComboBox / Slider / ScrollBar 及其内部任何视觉元素时
    /// 一律跳过，所以选字、点下拉项、拖滑块 / 滚动条都不会被打断。
    /// </para>
    /// <para>所有 ChromeWindow 派生窗口在基类构造函数里 Attach；非 ChromeWindow 的
    /// LockScreenEditorWindow 在它自己的构造函数里 Attach。</para>
    /// </summary>
    public static class InputFocusDismissBehavior
    {
        /// <summary>给窗口挂上「点空白失焦」行为（重复调用安全）。</summary>
        public static void Attach(Window window)
        {
            if (window is null)
                return;

            window.PreviewMouseDown -= OnPreviewMouseDown;
            window.PreviewMouseDown += OnPreviewMouseDown;
        }

        private static void OnPreviewMouseDown(object sender, MouseButtonEventArgs e)
        {
            // 没有键盘焦点时无事可做，别干扰正常的鼠标点击 / 拖动。
            if (Keyboard.FocusedElement is null)
                return;

            if (e.OriginalSource is not DependencyObject source)
                return;

            if (IsInsideInputControl(source))
                return;

            // 输入控件之外的空白：清掉键盘焦点。事件不标记 Handled，按钮点击 / 列表选择照常进行。
            Keyboard.ClearFocus();
        }

        private static bool IsInsideInputControl(DependencyObject source)
        {
            for (var node = source; node is not null; node = GetParent(node))
            {
                if (node is TextBoxBase or PasswordBox or ComboBox or ComboBoxItem or Slider or ScrollBar)
                    return true;

                if (node is Window)
                    break;
            }

            return false;
        }

        private static DependencyObject GetParent(DependencyObject node)
        {
            if (node is Visual || node is Visual3D)
            {
                var visualParent = VisualTreeHelper.GetParent(node);
                if (visualParent is not null)
                    return visualParent;
            }

            return LogicalTreeHelper.GetParent(node);
        }
    }
}
