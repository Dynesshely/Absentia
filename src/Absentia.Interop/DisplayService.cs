namespace Absentia.Interop;

public readonly record struct MonitorRect(RECT Bounds, bool IsPrimary);

public static class DisplayService
{
    /// <summary>按物理像素枚举显示器（进程需 per-monitor v2 DPI 感知，见 app.manifest）。</summary>
    public static IReadOnlyList<MonitorRect> Enumerate()
    {
        var list = new List<MonitorRect>();

        NativeMethods.EnumDisplayMonitors(IntPtr.Zero, IntPtr.Zero, (hMonitor, _, _, _) =>
        {
            var info = new MONITORINFO { cbSize = System.Runtime.InteropServices.Marshal.SizeOf<MONITORINFO>() };
            if (NativeMethods.GetMonitorInfo(hMonitor, ref info))
                list.Add(new MonitorRect(info.rcMonitor, (info.dwFlags & NativeMethods.MONITORINFOF_PRIMARY) != 0));
            return true;
        }, IntPtr.Zero);

        return list;
    }
}
