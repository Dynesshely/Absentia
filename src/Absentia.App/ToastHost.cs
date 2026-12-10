using System.Windows;
using System.Windows.Threading;
using Absentia.App.ViewModels;

namespace Absentia.App;

/// <summary>右下角自绘通知（不用系统托盘气泡，见决策记录 Q4）。</summary>
public sealed class ToastHost
{
    private readonly List<ToastWindow> _visible = [];

    public void Show(string title, string body, int seconds = 6)
    {
        var dispatcher = Application.Current?.Dispatcher;
        if (dispatcher is null)
            return;

        if (!dispatcher.CheckAccess())
        {
            dispatcher.BeginInvoke(() => Show(title, body, seconds));
            return;
        }

        var toast = new ToastWindow(new ToastViewModel(title, body));
        toast.Show();
        toast.FadeIn();
        PlaceBottomRight(toast);
        _visible.Add(toast);

        var timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(seconds) };
        timer.Tick += (_, _) =>
        {
            timer.Stop();
            _visible.Remove(toast);
            toast.FadeOutAndClose();
        };
        timer.Start();
    }

    private static void PlaceBottomRight(Window window)
    {
        var area = SystemParameters.WorkArea;
        window.Left = area.Right - window.ActualWidth - 16;
        window.Top = area.Bottom - window.ActualHeight - 16;
    }
}
