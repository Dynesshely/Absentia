using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Windows.Interop;
using Absentia.Core;
using Absentia.Interop;

namespace Absentia.App.Services;

/// <summary>
/// 电源通知监听：一个 message-only 的 HwndSource 收 WM_POWERBROADCAST，
/// 并通过 RegisterSuspendResumeNotification / RegisterPowerSettingNotification 做定向注册。
///
/// 为什么必须主动注册：Modern Standby（S0ix）下 DAM 只给 opt-in 的进程发 suspend / resume，
/// 而且 HWND_BROADCAST 的广播消息到不了 message-only 窗口 —— 这两个 API 才是定向投递，
/// 所以 message-only 的 HwndSource 也能收到。
/// </summary>
public sealed class PowerNotificationMonitor : IDisposable
{
    // GUID_CONSOLE_DISPLAY_STATE：0=off / 1=on / 2=dimmed
    public static readonly Guid ConsoleDisplayState = new("6FE69556-704A-47A0-8F24-C28D936FDA47");

    // GUID_ACDC_POWER_SOURCE：0=AC / 1=DC / 2=hot（如 UPS）
    public static readonly Guid AcDcPowerSource = new("5D3E9A59-E9D5-4B00-A6BD-FF34FF516548");

    // GUID_LIDSWITCH_STATE_CHANGE：0=合上 / 1=打开。只记录，不能拿它推断睡眠（合盖可以设成「不操作」）
    public static readonly Guid LidSwitchStateChange = new("BA3E0F4D-B817-4094-A2D1-D56379E6A0F3");

    private readonly int _sessionId = Process.GetCurrentProcess().SessionId;
    private HwndSource? _source;
    private IntPtr _suspendResumeNotify;
    private IntPtr _displayNotify;
    private IntPtr _powerSourceNotify;
    private IntPtr _lidNotify;
    private bool _disposed;

    /// <summary>系统即将睡眠（PBT_APMSUSPEND）。处理器里必须尽快返回：系统只给约 2 秒。</summary>
    public event EventHandler? Suspending;

    /// <summary>系统恢复（AUTOMATIC / SUSPEND / CRITICAL 三种 resume 都从这里出）。</summary>
    public event EventHandler? Resumed;

    /// <summary>显示器开 / 关（dimmed 按开处理）。</summary>
    public event EventHandler<bool>? DisplayChanged;

    /// <summary>电源来源变化：true = 电池（DC），false = 交流（AC / hot）。</summary>
    public event EventHandler<bool>? PowerSourceChanged;

    /// <summary>笔记本盖子：true = 合上。</summary>
    public event EventHandler<bool>? LidChanged;

    public bool DisplayOn { get; private set; } = true;
    public bool OnBattery { get; private set; }
    public bool LidClosed { get; private set; }
    public bool IsDisposed => _disposed;

    public PowerNotificationMonitor()
    {
        var parameters = new HwndSourceParameters("Absentia.PowerNotificationMonitor")
        {
            WindowStyle = 0,
            ExtendedWindowStyle = 0,
            ParentWindow = NativeMethods.HWND_MESSAGE, // (HWND)-3：message-only，不可见也不参与 z-order
            PositionX = 0,
            PositionY = 0,
            Width = 0,
            Height = 0,
        };

        _source = new HwndSource(parameters);
        _source.AddHook(WndProc);

        _suspendResumeNotify = NativeMethods.RegisterSuspendResumeNotification(
            _source.Handle, NativeMethods.DEVICE_NOTIFY_WINDOW_HANDLE);
        if (_suspendResumeNotify == IntPtr.Zero)
            Log.Warn($"[电源] RegisterSuspendResumeNotification 失败（Win32 {Marshal.GetLastWin32Error()}），Modern Standby 下将收不到 suspend/resume");
        else
            Log.Info($"[电源] RegisterSuspendResumeNotification 已注册（会话 {_sessionId}）");

        _displayNotify = RegisterPowerSetting(ConsoleDisplayState, nameof(ConsoleDisplayState));
        _powerSourceNotify = RegisterPowerSetting(AcDcPowerSource, nameof(AcDcPowerSource));
        _lidNotify = RegisterPowerSetting(LidSwitchStateChange, nameof(LidSwitchStateChange));
    }

    private IntPtr RegisterPowerSetting(Guid guid, string name)
    {
        var handle = NativeMethods.RegisterPowerSettingNotification(
            _source!.Handle, ref guid, NativeMethods.DEVICE_NOTIFY_WINDOW_HANDLE);
        if (handle == IntPtr.Zero)
            Log.Warn($"[电源] RegisterPowerSettingNotification({name}) 失败：Win32 {Marshal.GetLastWin32Error()}");
        else
            Log.Info($"[电源] 已订阅 {name}");
        return handle;
    }

    private IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg != NativeMethods.WM_POWERBROADCAST)
            return IntPtr.Zero;

        var powerEvent = wParam.ToInt64();
        switch (powerEvent)
        {
            case NativeMethods.PBT_APMSUSPEND:
                handled = true;
                Log.Info($"[电源] 会话 {_sessionId} 收到 PBT_APMSUSPEND");
                Raise(Suspending);
                break;

            case NativeMethods.PBT_APMRESUMEAUTOMATIC:
            case NativeMethods.PBT_APMRESUMESUSPEND:
            case NativeMethods.PBT_APMRESUMECRITICAL:
                handled = true;
                Log.Info($"[电源] 会话 {_sessionId} 收到 resume 通知（0x{powerEvent:X4}）");
                Raise(Resumed);
                break;

            case NativeMethods.PBT_POWERSETTINGCHANGE:
                handled = true;
                HandlePowerSettingChange(lParam);
                break;

            default:
                Log.Info($"[电源] 未处理的 WM_POWERBROADCAST wParam=0x{powerEvent:X4}");
                break;
        }

        return IntPtr.Zero;
    }

    private void HandlePowerSettingChange(IntPtr lParam)
    {
        try
        {
            if (lParam == IntPtr.Zero)
                return;

            // POWERBROADCAST_SETTING 只在消息处理期间有效：立刻拷出来再读 Data。
            var setting = Marshal.PtrToStructure<POWERBROADCAST_SETTING>(lParam);
            if (setting.DataLength != 4)
            {
                Log.Warn($"[电源] POWERBROADCAST_SETTING DataLength={setting.DataLength}（期望 4），忽略 {setting.PowerSetting}");
                return;
            }

            // Data 在 GUID(16) + DWORD DataLength(4) 之后 = 偏移 20。
            var value = Marshal.ReadInt32(lParam, 20);
            if (setting.PowerSetting == ConsoleDisplayState)
            {
                var on = value != 0; // 2 = dimmed，按「开」处理
                DisplayOn = on;
                Log.Info($"[电源] 显示器状态：{(value == 0 ? "off" : value == 2 ? "dimmed" : "on")}");
                Raise(DisplayChanged, on);
            }
            else if (setting.PowerSetting == AcDcPowerSource)
            {
                OnBattery = value == 1;
                Log.Info($"[电源] 电源来源：{(value switch { 0 => "AC", 1 => "DC（电池）", 2 => "hot（UPS 等）", _ => value.ToString() })}");
                Raise(PowerSourceChanged, OnBattery);
            }
            else if (setting.PowerSetting == LidSwitchStateChange)
            {
                LidClosed = value == 0;
                Log.Info($"[电源] 笔记本盖子：{(LidClosed ? "合上" : "打开")}（只记录，不据此判断睡眠）");
                Raise(LidChanged, LidClosed);
            }
            else
            {
                Log.Info($"[电源] 未识别的电源设置 GUID {setting.PowerSetting}，value={value}");
            }
        }
        catch (Exception ex)
        {
            // 消息钩子里外抛异常会沿 WPF 消息泵变成 Dispatcher 未处理异常，这里兜住并记日志。
            Log.Error("[电源] 解析 POWERBROADCAST_SETTING 失败：" + ex.Message);
        }
    }

    private void Raise(EventHandler? handler)
    {
        if (handler is null)
            return;
        try
        {
            handler(this, EventArgs.Empty);
        }
        catch (Exception ex)
        {
            Log.Error("[电源] 事件处理器异常：" + ex);
        }
    }

    private void Raise<T>(EventHandler<T>? handler, T value)
    {
        if (handler is null)
            return;
        try
        {
            handler(this, value);
        }
        catch (Exception ex)
        {
            Log.Error("[电源] 事件处理器异常：" + ex);
        }
    }

    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;

        try
        {
            if (_source is not null)
                _source.RemoveHook(WndProc);

            // 先注销定向通知再销毁窗口；漏注销的话窗口被销毁后系统还会继续往这个句柄投递。
            if (_suspendResumeNotify != IntPtr.Zero)
                NativeMethods.UnregisterSuspendResumeNotification(_suspendResumeNotify);
            if (_displayNotify != IntPtr.Zero)
                NativeMethods.UnregisterPowerSettingNotification(_displayNotify);
            if (_powerSourceNotify != IntPtr.Zero)
                NativeMethods.UnregisterPowerSettingNotification(_powerSourceNotify);
            if (_lidNotify != IntPtr.Zero)
                NativeMethods.UnregisterPowerSettingNotification(_lidNotify);
        }
        catch (Exception ex)
        {
            Log.Warn("[电源] 注销电源通知失败：" + ex.Message);
        }
        finally
        {
            _suspendResumeNotify = IntPtr.Zero;
            _displayNotify = IntPtr.Zero;
            _powerSourceNotify = IntPtr.Zero;
            _lidNotify = IntPtr.Zero;
            try { _source?.Dispose(); } catch { }
            _source = null;
            Suspending = null;
            Resumed = null;
            DisplayChanged = null;
            PowerSourceChanged = null;
            LidChanged = null;
            Log.Info("[电源] 电源通知已注销");
        }
    }
}
