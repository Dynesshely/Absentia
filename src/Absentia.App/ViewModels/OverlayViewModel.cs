using System.Globalization;
using System.Windows.Threading;
using Absentia.App.Mvvm;
using Absentia.Core;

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
    private string _helpTitle = LockScreenHintTexts.HelpTitle;
    private string _footnote = LockScreenHintTexts.Footnote;
    private string _timeText = string.Empty;
    private string _dateText = string.Empty;
    private string _modeLabel = string.Empty;
    private DateTime _now = DateTime.Now;
    private LockScreenLayout _layout = LockScreenLayout.Default();

    /// <summary>时钟的节拍。Clock / Date 组件都从这里取时间，渲染层不再各自起计时器。</summary>
    private readonly DispatcherTimer _clock;

    public OverlayViewModel()
    {
        _clock = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        _clock.Tick += (_, _) => UpdateClock();
        UpdateClock();
        _clock.Start();
    }

    /// <summary>品牌字，渲染品牌组件时用。</summary>
    public string Brand { get; set; } = "ABSENTIA";

    /// <summary>
    /// 当前时间，每秒刷新一次。Clock / Date 组件用它 + 组件自带的 .NET 格式字符串算出文案，
    /// 所以换格式（例如加上秒）不需要改 ViewModel。
    /// </summary>
    public DateTime Now
    {
        get => _now;
        private set => SetProperty(ref _now, value);
    }

    /// <summary>
    /// 组件布局（settings 里的 <c>lockScreen</c>）。默认用 <see cref="LockScreenLayout.Default"/>，
    /// 由 <see cref="OverlayManager"/> 在建窗口前按当前设置覆盖。
    /// </summary>
    public LockScreenLayout Layout
    {
        get => _layout;
        set => SetProperty(ref _layout, value ?? LockScreenLayout.Default());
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
        Now = DateTime.Now;
        TimeText = Now.ToString("HH:mm", CultureInfo.InvariantCulture);
        var zh = CultureInfo.GetCultureInfo("zh-CN");
        DateText = Now.ToString("yyyy年M月d日 dddd", zh);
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

    /// <summary>
    /// 提示卡片的第二行（高亮）：例如「按 右Shift 右Shift Esc Esc Esc 进入系统锁屏」。
    /// 句式由 <c>AppHost.FormatEscapeHint()</c> 按设置拼出来，默认文案见 <see cref="LockScreenHintTexts"/>。
    /// </summary>
    public string EscapeHint
    {
        get => _escapeHint;
        set => SetProperty(ref _escapeHint, value);
    }

    /// <summary>提示卡片第一行（标题）。默认文案见 <see cref="LockScreenHintTexts.HelpTitle"/>。</summary>
    public string HelpTitle
    {
        get => _helpTitle;
        private set => SetProperty(ref _helpTitle, value);
    }

    /// <summary>
    /// 提示卡片第三行（兜底手段）。默认文案见 <see cref="LockScreenHintTexts.Footnote"/>：
    /// 独立成句、不带括号补充说明。
    /// </summary>
    public string Footnote
    {
        get => _footnote;
        private set => SetProperty(ref _footnote, value);
    }

    /// <summary>缺席遮罩（当前状态机的唯一用法，文案与重构前一致）。</summary>
    /// <param name="layout">锁屏布局；为空时用默认布局兜底。</param>
    public static OverlayViewModel CreateAbsent(string escapeHint, string modeLabel = "", LockScreenLayout? layout = null) => new()
    {
        Title = "主人不在",
        Subtitle = "检测到人脸后自动恢复",
        EscapeHint = escapeHint,
        ModeLabel = modeLabel,
        Layout = layout ?? LockScreenLayout.Default(),
    };

    /// <summary>「检测到主人」的备用文案。</summary>
    public static OverlayViewModel CreatePresent(string escapeHint) => new()
    {
        Title = "检测到主人",
        Subtitle = "即将恢复正常桌面",
        EscapeHint = escapeHint,
    };
}
