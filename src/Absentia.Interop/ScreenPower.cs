namespace Absentia.Interop;

public static class ScreenPower
{
    private static readonly IntPtr HWND_BROADCAST = new(0xFFFF);

    public static void TurnOff()
        => NativeMethods.SendMessage(HWND_BROADCAST, NativeMethods.WM_SYSCOMMAND,
            new IntPtr(NativeMethods.SC_MONITORPOWER), new IntPtr(NativeMethods.MONITOR_OFF));

    public static void TurnOn()
        => NativeMethods.SendMessage(HWND_BROADCAST, NativeMethods.WM_SYSCOMMAND,
            new IntPtr(NativeMethods.SC_MONITORPOWER), new IntPtr(NativeMethods.MONITOR_ON));
}
