using System.Windows;
using System.Windows.Interop;
using Absentia.Interop;

namespace Absentia.App;

public partial class OverlayWindow : Window
{
    public OverlayWindow()
    {
        InitializeComponent();
    }

    public void SetEscapeHint(string hint) => EscapeHintText.Text = hint;

    /// <summary>按物理像素铺满指定显示器（进程为 per-monitor v2 DPI 感知）。</summary>
    public void PlaceOn(RECT bounds)
    {
        var handle = new WindowInteropHelper(this).Handle;
        if (handle == IntPtr.Zero)
            return;

        NativeMethods.SetWindowPos(handle, NativeMethods.HWND_TOPMOST,
            bounds.Left, bounds.Top, bounds.Width, bounds.Height,
            NativeMethods.SWP_SHOWWINDOW | NativeMethods.SWP_NOACTIVATE);
    }
}
