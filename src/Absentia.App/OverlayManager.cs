using System.Windows;
using Absentia.App.ViewModels;
using Absentia.Core;
using Absentia.Interop;

namespace Absentia.App;

/// <summary>每块显示器一个全屏遮罩窗口。任务栏本身也是 Topmost，必须显式藏掉，否则会浮在遮罩之上。</summary>
public sealed class OverlayManager
{
    private readonly List<OverlayWindow> _windows = [];

    public bool IsShowing => _windows.Count > 0;

    /// <param name="layout">锁屏布局（settings 的 lockScreen 段），为空时用默认布局。</param>
    public void ShowAll(string escapeHint, string modeLabel = "", LockScreenLayout? layout = null)
    {
        if (_windows.Count > 0)
            return;

        var monitors = DisplayService.Enumerate();
        if (monitors.Count == 0)
        {
            Log.Warn("未枚举到显示器，遮罩退化为主屏全屏");
            monitors = [new MonitorRect(new() { Left = 0, Top = 0, Right = 1920, Bottom = 1080 }, true)];
        }

        // 视频壁纸要用 MediaElement 播 mp4，而分层窗口（AllowsTransparency=True）拿不到视频面，
        // 所以这一类背景必须把窗口切成非分层 —— 必须在 Show() 之前定下来，见 OverlayWindow.UseOpaqueVideoWindow。
        var usesVideoWallpaper = LockScreenBackground.UsesVideoWallpaper(LockScreenBackground.Find(layout));

        foreach (var monitor in monitors)
        {
            var win = new OverlayWindow
            {
                DataContext = OverlayViewModel.CreateAbsent(escapeHint, modeLabel, layout),
            };

            if (usesVideoWallpaper)
                win.UseOpaqueVideoWindow();

            win.Show();
            win.PlaceOn(monitor.Bounds);
            _windows.Add(win);
        }

        SetTaskbarVisible(false);
        Log.Info($"遮罩已显示，共 {_windows.Count} 块屏");
    }

    public void HideAll()
    {
        foreach (var win in _windows)
        {
            try
            {
                win.Close();
            }
            catch
            {
                // 关闭失败不阻塞
            }
        }

        _windows.Clear();
        SetTaskbarVisible(true);
    }

    private static void SetTaskbarVisible(bool visible)
    {
        var names = new[] { "Shell_TrayWnd", "Shell_SecondaryTrayWnd" };
        foreach (var name in names)
        {
            var direct = NativeMethods.FindWindow(name, null);
            if (direct != IntPtr.Zero)
                NativeMethods.ShowWindow(direct, visible ? NativeMethods.SW_SHOW : NativeMethods.SW_HIDE);
        }

        // 副屏任务栏可能有多个，用 EnumWindows 补齐
        NativeMethods.EnumWindows((hwnd, _) =>
        {
            var sb = new System.Text.StringBuilder(256);
            if (NativeMethods.GetClassName(hwnd, sb, sb.Capacity) > 0)
            {
                var cls = sb.ToString();
                if (cls == "Shell_TrayWnd" || cls == "Shell_SecondaryTrayWnd")
                    NativeMethods.ShowWindow(hwnd, visible ? NativeMethods.SW_SHOW : NativeMethods.SW_HIDE);
            }
            return true;
        }, IntPtr.Zero);
    }

    /// <summary>显示器插拔后重建，避免分辨率变化留下半屏遮罩。</summary>
    public void Rebuild(string escapeHint, LockScreenLayout? layout = null)
    {
        if (_windows.Count == 0)
            return;

        HideAll();
        ShowAll(escapeHint, layout: layout);
    }
}
