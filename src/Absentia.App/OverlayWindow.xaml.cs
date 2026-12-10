using System.Windows;
using System.Windows.Interop;
using Absentia.Interop;

namespace Absentia.App;

/// <summary>全屏遮罩：文案全部来自 <see cref="ViewModels.OverlayViewModel"/>，这里只管原生定位。</summary>
public partial class OverlayWindow : Window
{
    public OverlayWindow()
    {
        InitializeComponent();
    }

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
