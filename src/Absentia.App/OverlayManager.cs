using System.Windows;
using Absentia.Core;
using Absentia.Interop;

namespace Absentia.App;

/// <summary>每块显示器一个全屏遮罩窗口。</summary>
public sealed class OverlayManager
{
    private readonly List<OverlayWindow> _windows = [];

    public bool IsShowing => _windows.Count > 0;

    public void ShowAll(string escapeHint)
    {
        if (_windows.Count > 0)
            return;

        var monitors = DisplayService.Enumerate();
        if (monitors.Count == 0)
        {
            Log.Warn("未枚举到显示器，遮罩退化为主屏全屏");
            monitors = [new MonitorRect(new() { Left = 0, Top = 0, Right = 1920, Bottom = 1080 }, true)];
        }

        foreach (var monitor in monitors)
        {
            var win = new OverlayWindow();
            win.SetEscapeHint(escapeHint);
            win.Show();
            win.PlaceOn(monitor.Bounds);
            _windows.Add(win);
        }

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
    }

    /// <summary>显示器插拔后重建，避免分辨率变化留下半屏遮罩。</summary>
    public void Rebuild(string escapeHint)
    {
        if (_windows.Count == 0)
            return;

        HideAll();
        ShowAll(escapeHint);
    }
}
