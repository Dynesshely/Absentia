using System.Windows;
using Absentia.Core;
using Absentia.Interop;

namespace Absentia.App.Services;

/// <summary>
/// 锁屏设计稿的画布尺寸：取主屏的**物理像素**分辨率（DisplayService 按 per-monitor v2 枚举）。
/// 旧版的 3413×1440 只是 5120×2160 在 150% DPI 下的 WPF 设备无关像素，并不是屏幕尺寸。
/// </summary>
public static class LockScreenCanvas
{
    /// <summary>读取主屏的物理像素宽高；没有可用的主屏记录时返回 false（调用方走兜底）。</summary>
    public static bool TryGetPrimaryScreenSize(out double width, out double height)
    {
        width = 0;
        height = 0;

        try
        {
            foreach (var monitor in DisplayService.Enumerate())
            {
                if (!monitor.IsPrimary)
                    continue;

                var w = monitor.Bounds.Right - monitor.Bounds.Left;
                var h = monitor.Bounds.Bottom - monitor.Bounds.Top;
                if (w > 0 && h > 0)
                {
                    width = w;
                    height = h;
                    return true;
                }
            }
        }
        catch (Exception ex)
        {
            Log.Warn("读取主屏物理分辨率失败：" + ex.Message);
        }

        return false;
    }

    /// <summary>
    /// 把布局的画布对齐到当前主屏的物理分辨率。返回 true 表示尺寸确实变了、组件已按比例缩放。
    /// 尺寸相同不做任何事（不写日志）。
    /// </summary>
    public static bool SyncToPrimaryScreen(LockScreenLayout layout)
    {
        if (!TryGetPrimaryScreenSize(out var width, out var height))
            return false;

        var oldWidth = layout.CanvasWidth;
        var oldHeight = layout.CanvasHeight;
        if (!layout.FitCanvasTo(width, height))
            return false;

        Log.Info($"锁屏设计稿画布已跟随主屏：{oldWidth:0}×{oldHeight:0} → {width:0}×{height:0}（组件坐标按比例缩放）");
        return true;
    }

    /// <summary>读不到显示器时退回 WPF 的设备无关像素（至少别让画布是空的）。</summary>
    public static (double Width, double Height) PrimarySizeOrWpfFallback()
    {
        return TryGetPrimaryScreenSize(out var width, out var height)
            ? (width, height)
            : (SystemParameters.PrimaryScreenWidth, SystemParameters.PrimaryScreenHeight);
    }
}
