using System.Globalization;
using System.Windows.Threading;
using Absentia.App.Mvvm;

namespace Absentia.App.ViewModels;

/// <summary>
/// 全屏遮罩的文案状态。现有状态机只在「缺席」时显示遮罩，
/// 这里仍保留「检测到主人」的一套文案，便于后续做短暂提示而不改状态机。
/// </summary>
public sealed class OverlayViewModel : ObservableObject
{
    private string _title = "主人不在";
    private string _subtitle = "检测到人脸后自动恢复";
    private string _escapeHint = string.Empty;
    private string _helpTitle = "无法恢复？";
    private string _footnote = "（或 Ctrl+Alt+Del 后用系统密码解锁）";
    private string _timeText = string.Empty;
    private string _dateText = string.Empty;
    private string _modeLabel = string.Empty;
    private readonly DispatcherTimer _clock;

    public OverlayViewModel()
    {
        _clock = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        _clock.Tick += (_, _) => UpdateClock();
        UpdateClock();
        _clock.Start();
    }

    /// <summary>锁屏界面上的系统时间。</summary>
    public string TimeText
    {
        get => _timeText;
        private set => SetProperty(ref _timeText, value);
    }

    /// <summary>日期行，例如「2026年12月11日 星期四」。</summary>
    public string DateText
    {
        get => _dateText;
        private set => SetProperty(ref _dateText, value);
    }

    /// <summary>当前锁屏形态的小字说明（Topmost 遮罩 / Winlogon overlay / 切换中）。</summary>
    public string ModeLabel
    {
        get => _modeLabel;
        set => SetProperty(ref _modeLabel, value);
    }

    public void StopClock() => _clock.Stop();

    private void UpdateClock()
    {
        var now = DateTime.Now;
        TimeText = now.ToString("HH:mm", CultureInfo.InvariantCulture);
        var zh = CultureInfo.GetCultureInfo("zh-CN");
        DateText = now.ToString("yyyy年M月d日 dddd", zh);
    }

    public string Title
    {
        get => _title;
        private set => SetProperty(ref _title, value);
    }

    public string Subtitle
    {
        get => _subtitle;
        private set => SetProperty(ref _subtitle, value);
    }

    /// <summary>例如「按 右Shift 右Shift Esc Esc Esc 进入系统锁屏」。</summary>
    public string EscapeHint
    {
        get => _escapeHint;
        set => SetProperty(ref _escapeHint, value);
    }

    public string HelpTitle
    {
        get => _helpTitle;
        private set => SetProperty(ref _helpTitle, value);
    }

    public string Footnote
    {
        get => _footnote;
        private set => SetProperty(ref _footnote, value);
    }

    /// <summary>缺席遮罩（当前状态机的唯一用法，文案与重构前一致）。</summary>
    public static OverlayViewModel CreateAbsent(string escapeHint, string modeLabel = "") => new()
    {
        Title = "主人不在",
        Subtitle = "检测到人脸后自动恢复",
        EscapeHint = escapeHint,
        ModeLabel = modeLabel,
    };

    /// <summary>「检测到主人」的备用文案。</summary>
    public static OverlayViewModel CreatePresent(string escapeHint) => new()
    {
        Title = "检测到主人",
        Subtitle = "即将恢复正常桌面",
        EscapeHint = escapeHint,
    };
}
