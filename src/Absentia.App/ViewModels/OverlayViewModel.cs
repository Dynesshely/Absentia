using System.Globalization;
using System.Windows.Media;
using System.Windows.Threading;
using Absentia.App.Localization;
using Absentia.App.Mvvm;
using Absentia.App.Services;
using Absentia.Core;

namespace Absentia.App.ViewModels;

/// <summary>
/// 遮罩四态（静默守夜设计稿 ④）。状态点颜色与默认文案都由 <see cref="OverlayViewModel"/> 统一映射：
/// Present 在场（青瓷）/ Suspect 疑似（暖琥珀）/ Absent 缺席（中性灰）/ Locked 已锁定（冷灰蓝）。
/// 现有状态机只在「缺席」时显示遮罩，<see cref="OverlayViewModel.CreateAbsent"/> 之外的三态
/// 只提供与设计稿一致的工厂，供以后接入真实状态（不伪造运行时数据）。
/// </summary>
public enum OverlayState
{
    Present,
    Suspect,
    Absent,
    Locked,
}

/// <summary>
/// 逃生提示行里的一段：按键显示为键帽（Kbd），其余（「按」与「进入系统锁屏」）为说明文字。
/// 文案仍以 <see cref="OverlayViewModel.EscapeHint"/> 为唯一来源，这里只是运行期拆出来的显示模型。
/// </summary>
public sealed class OverlayEscapeToken
{
    public OverlayEscapeToken(string text, bool isKey = false, bool isAccent = false)
    {
        Text = text;
        IsKey = isKey;
        IsAccent = isAccent;
    }

    public string Text { get; }

    /// <summary>true = 键帽；false = 普通说明文字。</summary>
    public bool IsKey { get; }

    /// <summary>说明文字是否用 OverlayAccent 高亮（「进入系统锁屏」高亮，「按」不高亮）。</summary>
    public bool IsAccent { get; }
}

/// <summary>
/// 全屏遮罩的文案状态。现有状态机只在「缺席」时显示遮罩，
/// 这里仍保留「检测到主人」的一套文案，便于后续做短暂提示而不改状态机。
/// </summary>
public sealed class OverlayViewModel : ObservableObject
{
    private string _title = Loc.Get("overlay.absent.title");
    private string _subtitle = Loc.Get("overlay.absent.subtitle");
    private string _escapeHint = string.Empty;
    private string _helpTitle = LockScreenHintTexts.HelpTitle;
    private string _footnote = LockScreenHintTexts.Footnote;
    private string _timeText = string.Empty;
    private string _dateText = string.Empty;
    private string _modeLabel = string.Empty;
    private DateTime _now = DateTime.Now;
    private LockScreenLayout _layout = LockScreenLayout.Default();

    // ---- 背景（Kind=Background 的组件派生出来的渲染状态）----
    private Brush _backgroundBrush = Brushes.Transparent;
    private ImageSource? _backgroundImage;
    private ImageSource? _backgroundFrame;
    private Uri? _backgroundVideoSource;
    private string _backgroundVideoStretch = LockScreenBackground.DefaultVideoStretch;
    private double _backgroundVideoOffsetX = VideoOffset.Default;
    private double _backgroundVideoOffsetY = VideoOffset.Default;
    private Brush? _backgroundPlaceholder;
    private double _backgroundOpacity = 1.0;
    private double _backgroundBlur;
    private bool _showBackgroundColor;
    private bool _showBackgroundImage;
    private bool _showWallpaper;
    private bool _showBackgroundVideo;
    private bool _wallpaperAttached;
    private bool _showWindowScrim = true;
    private bool _showBackgroundScrim = true;

    // ---- 四态与逃生提示（设计稿 ④）----
    private OverlayState _state = OverlayState.Absent;
    private IReadOnlyList<OverlayEscapeToken> _escapeTokens = Array.Empty<OverlayEscapeToken>();

    // 四态色直接对齐 Styles/DesignTokens.xaml：Accent #7FC9BF / Warning #D7A463 / Fg2 #9AA1A9 / Slate #93A4B8。
    // VM 不依赖资源字典（单测里没有 Application），这里冻结成静态画刷，改 token 时一起改这两行。
    private static readonly Brush PresentStateBrush = FrozenBrush(0x7F, 0xC9, 0xBF);
    private static readonly Brush SuspectStateBrush = FrozenBrush(0xD7, 0xA4, 0x63);
    private static readonly Brush AbsentStateBrush = FrozenBrush(0x9A, 0xA1, 0xA9);
    private static readonly Brush LockedStateBrush = FrozenBrush(0x93, 0xA4, 0xB8);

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

    // ---------------- 四态 ----------------

    /// <summary>
    /// 当前遮罩状态。状态点颜色 / 提示卡片显隐 / 背景蒙版深浅都跟着它走；
    /// 标题、副标题与模式标签仍走各自的属性，由 <c>Create*</c> 工厂按状态赋值。
    /// </summary>
    public OverlayState State
    {
        get => _state;
        private set
        {
            if (!SetProperty(ref _state, value))
                return;

            OnPropertyChanged(nameof(StateBrush));
            OnPropertyChanged(nameof(IsLocked));
            OnPropertyChanged(nameof(ShowEscapeHint));
            OnPropertyChanged(nameof(ScrimOpacity));
        }
    }

    /// <summary>状态点色：在场=青瓷 / 疑似=暖琥珀 / 缺席=中性灰 / 已锁定=冷灰蓝。</summary>
    public Brush StateBrush => State switch
    {
        OverlayState.Present => PresentStateBrush,
        OverlayState.Suspect => SuspectStateBrush,
        OverlayState.Locked => LockedStateBrush,
        _ => AbsentStateBrush,
    };

    /// <summary>已锁定态：状态点换成锁形图标，背景蒙版压得更深。</summary>
    public bool IsLocked => State == OverlayState.Locked;

    /// <summary>只为「缺席 / 已锁定」显示逃生提示卡；在场 / 疑似态提示卡片淡出（设计稿 ④）。</summary>
    public bool ShowEscapeHint => State is OverlayState.Absent or OverlayState.Locked;

    /// <summary>背景压暗蒙版的整体不透明度：Locked 态再压暗一档。</summary>
    public double ScrimOpacity => State == OverlayState.Locked ? 1.0 : 0.78;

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
        set
        {
            if (!SetProperty(ref _layout, value ?? LockScreenLayout.Default()))
                return;

            RefreshBackground();
        }
    }

    // ---------------- 背景 ----------------

    /// <summary>背景组件（第一个可见的 Kind=Background），没有就是 null。</summary>
    public LockScreenComponent? BackgroundComponent => LockScreenBackground.Find(_layout);

    /// <summary>
    /// 整窗遮罩底色（#0B0D10）要不要铺。transparent 模式下不铺 —— 窗口本身是
    /// AllowsTransparency 的分层窗口，不铺底色就等于把桌面 / 壁纸原样透出来。
    /// </summary>
    public bool ShowWindowScrim
    {
        get => _showWindowScrim;
        private set => SetProperty(ref _showWindowScrim, value);
    }

    /// <summary>
    /// 背景压暗 + 左侧渐变蒙版（BackgroundScrim）是否显示。仅「没有自定义背景」的默认遮罩
    /// （mode=none）保留它；一旦用户显式设置纯色 / 图片 / WE / 视频背景，这个渐变会让纯色出现
    /// 明显的左右色差，也与编辑器画布和 C++ overlay 不一致，所以隐藏。
    /// </summary>
    public bool ShowBackgroundScrim
    {
        get => _showBackgroundScrim;
        private set => SetProperty(ref _showBackgroundScrim, value);
    }

    /// <summary>纯色背景（color 模式，以及 image / wallpaperEngine 的兜底与占位）。</summary>
    public Brush BackgroundBrush
    {
        get => _backgroundBrush;
        private set => SetProperty(ref _backgroundBrush, value);
    }

    /// <summary>静态图片背景（image 模式）。</summary>
    public ImageSource? BackgroundImage
    {
        get => _backgroundImage;
        private set => SetProperty(ref _backgroundImage, value);
    }

    /// <summary>实时画面（wallpaperEngine 模式），由 <see cref="WallpaperCaptureService"/> 推送。</summary>
    public ImageSource? BackgroundFrame
    {
        get => _backgroundFrame;
        private set => SetProperty(ref _backgroundFrame, value);
    }

    /// <summary>
    /// 视频壁纸的视频文件（wallpaperEngineVideo 模式）。交给 OverlayWindow 的 MediaElement 播放；
    /// 路径不可用时为 null，此时界面退回纯色（见 <see cref="ShowBackgroundVideo"/>）。
    /// </summary>
    public Uri? BackgroundVideoSource
    {
        get => _backgroundVideoSource;
        private set => SetProperty(ref _backgroundVideoSource, value);
    }

    /// <summary>
    /// 视频层的填充方式（<c>UniformToFill</c> / <c>Uniform</c> / <c>Fill</c> / <c>None</c>，
    /// 见 <see cref="LockScreenComponent.BackgroundVideoStretch"/>）。遮罩窗口把它交给
    /// <see cref="VideoPlacement"/> 去算画面的绝对尺寸；默认 UniformToFill，与加这个选项之前写死的值一致。
    /// </summary>
    public string BackgroundVideoStretch
    {
        get => _backgroundVideoStretch;
        private set => SetProperty(ref _backgroundVideoStretch, value);
    }

    /// <summary>
    /// 视频层的横向「画面位置」，连续值 0~1（见 <see cref="LockScreenComponent.BackgroundVideoOffsetX"/>）：
    /// 0 = 画面左边缘贴容器左边，1 = 右边缘贴右边，0.5 居中。
    /// 遮罩窗口用 <see cref="VideoPlacement"/> 把它算成画面的绝对矩形；只有 UniformToFill 会溢出、
    /// 才有可调余量，其它填充方式 <see cref="VideoPlacement"/> 一律居中（等于加这个选项之前的样子）。
    /// </summary>
    public double BackgroundVideoOffsetX
    {
        get => _backgroundVideoOffsetX;
        private set => SetProperty(ref _backgroundVideoOffsetX, value);
    }

    /// <inheritdoc cref="BackgroundVideoOffsetX"/>
    public double BackgroundVideoOffsetY
    {
        get => _backgroundVideoOffsetY;
        private set => SetProperty(ref _backgroundVideoOffsetY, value);
    }

    /// <summary>视频层要不要显示；播放失败（<see cref="ReportVideoFailure"/>）后会切回 false。</summary>
    public bool ShowBackgroundVideo
    {
        get => _showBackgroundVideo;
        private set => SetProperty(ref _showBackgroundVideo, value);
    }

    /// <summary>背景整体不透明度（0~1）。</summary>
    public double BackgroundOpacity
    {
        get => _backgroundOpacity;
        private set => SetProperty(ref _backgroundOpacity, value);
    }

    /// <summary>模糊半径（设计稿像素，0 = 不模糊）。窗口层按缩放换算成设备无关像素后套 BlurEffect。</summary>
    public double BackgroundBlur
    {
        get => _backgroundBlur;
        private set => SetProperty(ref _backgroundBlur, value);
    }

    public bool ShowBackgroundColor
    {
        get => _showBackgroundColor;
        private set => SetProperty(ref _showBackgroundColor, value);
    }

    public bool ShowBackgroundImage
    {
        get => _showBackgroundImage;
        private set => SetProperty(ref _showBackgroundImage, value);
    }

    public bool ShowWallpaper
    {
        get => _showWallpaper;
        private set => SetProperty(ref _showWallpaper, value);
    }

    /// <summary>
    /// 按当前 <see cref="Layout"/> 重算背景：纯色 / 图片 / 实时画面三选一。
    /// 图片路径不可用时退回纯色（与 <see cref="LockScreenBackground.Describe"/> 的说法一致）；
    /// wallpaperEngine 在首帧到达前先铺纯色占位，避免一闪而过的黑屏。
    /// </summary>
    public void RefreshBackground()
    {
        var background = BackgroundComponent;
        var mode = background?.BackgroundMode ?? BackgroundMode.None;

        BackgroundOpacity = LockScreenBackground.ClampOpacity(background?.BackgroundOpacity ?? 1.0);
        BackgroundBlur = LockScreenBackground.ClampBlur(background?.BackgroundBlur ?? 0.0);
        BackgroundVideoStretch = LockScreenBackground.NormalizeVideoStretch(background?.BackgroundVideoStretch);

        // 老配置只有 align、没有 offset 时，BackgroundVideoOffsetX/Y 的 getter 已经按
        // Left=0 / Center=0.5 / Right=1 换算好了，这里不需要再判断一次。
        // 不按填充方式把 offset 压成 0.5：切回 UniformToFill 时用户的调整还在（VideoPlacement 自己会忽略）。
        BackgroundVideoOffsetX = VideoOffset.Clamp(background?.BackgroundVideoOffsetX ?? VideoOffset.Default);
        BackgroundVideoOffsetY = VideoOffset.Clamp(background?.BackgroundVideoOffsetY ?? VideoOffset.Default);

        var color = BackgroundVisuals.SolidBrush(background?.BackgroundColor);
        _backgroundPlaceholder = null;

        ShowBackgroundImage = false;
        ShowWallpaper = false;
        ShowBackgroundVideo = false;
        ShowBackgroundColor = false;
        BackgroundImage = null;
        BackgroundVideoSource = null;
        BackgroundBrush = color;

        // transparent：整窗一个像素都不画（窗口本身已经是透明分层窗口）
        ShowWindowScrim = mode != BackgroundMode.Transparent;
        // 自定义背景（纯色等）不再叠默认遮罩的压暗+左侧渐变，避免纯色在预览里出现很大色差。
        ShowBackgroundScrim = mode == BackgroundMode.None;
        if (mode == BackgroundMode.Transparent)
            BackgroundBrush = Brushes.Transparent;

        switch (mode)
        {
            case BackgroundMode.Color:
                ShowBackgroundColor = true;
                break;

            case BackgroundMode.Image:
                var image = BackgroundVisuals.LoadImage(LockScreenBackground.ResolveImagePath(background));
                if (image is null)
                {
                    // 路径不可用：退回纯色（Describe() 也会这么解释）
                    ShowBackgroundColor = true;
                }
                else
                {
                    BackgroundImage = image;
                    ShowBackgroundImage = true;
                }

                break;

            case BackgroundMode.WallpaperEngine:
                _backgroundPlaceholder = color;
                ShowBackgroundColor = true;
                AttachWallpaper();
                UpdateWallpaperFrame();
                break;

            case BackgroundMode.WallpaperEngineVideo:
                var videoPath = LockScreenBackground.ResolveVideoPath(background);
                if (videoPath is null)
                {
                    // 路径为空 / 文件不存在 / 扩展名不像视频：与描述文案一致，退回纯色
                    Log.Warn("背景：Wallpaper Engine 视频壁纸路径不可用，退回纯色（"
                        + (background?.BackgroundWeVideoPath ?? "未设置") + "）");
                    _backgroundPlaceholder = color;
                    ShowBackgroundColor = true;
                    break;
                }

                try
                {
                    BackgroundVideoSource = new Uri(videoPath, UriKind.Absolute);
                    ShowBackgroundVideo = true;
                }
                catch (UriFormatException ex)
                {
                    Log.Warn("背景：视频壁纸路径不是合法的 URI，退回纯色 - " + ex.Message);
                    _backgroundPlaceholder = color;
                    ShowBackgroundColor = true;
                }

                break;

            case BackgroundMode.Transparent:
                // 不画背景：锁屏上由 LogonUI / Wallpaper Engine 自己画的动态壁纸透上来，
                // 我们只保留信息组件（时钟 / 状态 / 提示卡片）。
                break;
        }

        if (mode != BackgroundMode.WallpaperEngine)
            DetachWallpaper();

        OnPropertyChanged(nameof(BackgroundComponent));
    }

    private void AttachWallpaper()
    {
        if (_wallpaperAttached)
            return;

        var service = WallpaperCaptureService.Shared;
        service.FrameChanged += OnWallpaperFrameChanged;
        service.Acquire();
        _wallpaperAttached = true;
    }

    private void DetachWallpaper()
    {
        if (!_wallpaperAttached)
            return;

        var service = WallpaperCaptureService.Shared;
        service.FrameChanged -= OnWallpaperFrameChanged;
        service.Release();
        _wallpaperAttached = false;
        BackgroundFrame = null;
        ShowWallpaper = false;
    }

    private void OnWallpaperFrameChanged(object? sender, EventArgs e) => UpdateWallpaperFrame();

    private void UpdateWallpaperFrame()
    {
        var frame = WallpaperCaptureService.Shared.Frame;
        BackgroundFrame = frame;
        ShowWallpaper = frame is not null;

        // 有真实画面之后就不需要纯色占位了
        if (ShowWallpaper)
            ShowBackgroundColor = false;
        else if (_backgroundPlaceholder is not null)
            ShowBackgroundColor = true;
    }

    /// <summary>
    /// 视频播放失败（解码器缺失 / 文件损坏 / MediaElement 报错）时由遮罩窗口回调：
    /// 关掉视频层、退回纯色、写一条日志 —— 不允许出现「黑屏但没有任何解释」。
    /// </summary>
    public void ReportVideoFailure(string? detail)
    {
        Log.Warn("背景：Wallpaper Engine 视频壁纸播放失败，退回纯色 - " + (detail ?? "未知原因"));
        ShowBackgroundVideo = false;
        BackgroundVideoSource = null;
        BackgroundBrush = BackgroundVisuals.SolidBrush(BackgroundComponent?.BackgroundColor);
        ShowBackgroundColor = true;
    }

    /// <summary>窗口关闭时调用：停表并释放壁纸捕获引用（否则捕获会一直跑下去）。</summary>
    public void Stop()
    {
        _clock.Stop();
        DetachWallpaper();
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
        DateText = Now.ToString(Loc.Get("format.date.long"), CultureInfo.CurrentUICulture);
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
        set
        {
            if (!SetProperty(ref _escapeHint, value ?? string.Empty))
                return;

            RebuildEscapeTokens(_escapeHint);
        }
    }

    /// <summary>
    /// 逃生提示的显示片段：把「按 右Shift 右Shift Esc Esc Esc 进入系统锁屏」拆成
    /// 「按」+ 键帽 + 高亮说明，供 OverlayWindow 用 KbdStyle 画成一排键帽。
    /// <see cref="EscapeHint"/> 原字符串保持不变（编辑器 / 文本组件仍在用）。
    /// </summary>
    public IReadOnlyList<OverlayEscapeToken> EscapeTokens => _escapeTokens;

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
        State = OverlayState.Absent,
        Title = Loc.Get("overlay.absent.title"),
        Subtitle = Loc.Get("overlay.absent.subtitle"),
        EscapeHint = escapeHint,
        ModeLabel = modeLabel,
        Layout = layout ?? LockScreenLayout.Default(),
    };

    /// <summary>「检测到主人」的备用文案（设计稿 Present 态；提示卡片淡出）。</summary>
    public static OverlayViewModel CreatePresent(string escapeHint, string modeLabel = "") => new()
    {
        State = OverlayState.Present,
        Title = Loc.Get("overlay.present.title"),
        Subtitle = Loc.Get("overlay.present.subtitle"),
        EscapeHint = escapeHint,
        ModeLabel = modeLabel,
    };

    /// <summary>Suspect 疑似态（短暂丢脸，尚未遮罩；设计稿文案；提示卡片淡出）。</summary>
    public static OverlayViewModel CreateSuspect(string escapeHint, string modeLabel = "", LockScreenLayout? layout = null) => new()
    {
        State = OverlayState.Suspect,
        Title = Loc.Get("overlay.suspect.title"),
        Subtitle = Loc.Get("overlay.suspect.subtitle"),
        EscapeHint = escapeHint,
        ModeLabel = modeLabel,
        Layout = layout ?? LockScreenLayout.Default(),
    };

    /// <summary>
    /// Locked 已锁定态（设计稿：升级为系统锁屏，冷灰蓝状态点 + 更深的蒙版 + 系统级逃生文案）。
    /// 目前 Winlogon 锁屏由系统绘制，这个工厂只把设计稿的文案与配色固化为可用的 VM 状态。
    /// </summary>
    public static OverlayViewModel CreateLocked(
        string? escapeHint = null,
        string? modeLabel = null,
        LockScreenLayout? layout = null) => new()
    {
        State = OverlayState.Locked,
        Title = Loc.Get("overlay.locked.title"),
        Subtitle = Loc.Get("overlay.locked.subtitle"),
        HelpTitle = Loc.Get("overlay.locked.helpTitle"),
        EscapeHint = escapeHint ?? Loc.Format("overlay.escape.hintFormat", "Ctrl Alt Del", Loc.Get("overlay.escape.toSystemPassword")),
        Footnote = Loc.Get("overlay.locked.footnote"),
        ModeLabel = modeLabel ?? Loc.Get("overlay.locked.modeLabel"),
        Layout = layout ?? LockScreenLayout.Default(),
    };

    /// <summary>
    /// 把 EscapeHint 原文拆成显示片段。只认 <c>AppHost.FormatEscapeHint()</c> 的固定句式
    /// 「按 &lt;按键…&gt; 进入系统锁屏」（以及 Locked 态的「按 Ctrl Alt Del 用系统密码登录」）；
    /// 任何其它文案原样作为一段高亮说明显示，绝不丢字。
    /// </summary>
    private void RebuildEscapeTokens(string hint)
    {
        var text = hint.Trim();
        if (text.Length == 0)
        {
            _escapeTokens = Array.Empty<OverlayEscapeToken>();
            OnPropertyChanged(nameof(EscapeTokens));
            return;
        }

        var tokens = TrySplitEscapeHint(text);
        if (tokens is not null)
        {
            _escapeTokens = tokens;
            OnPropertyChanged(nameof(EscapeTokens));
            return;
        }

        _escapeTokens = [new OverlayEscapeToken(text, isAccent: true)];
        OnPropertyChanged(nameof(EscapeTokens));
    }

    /// <summary>
    /// 按当前语言的 <c>overlay.escape.hintFormat</c> 模板（<c>…{0}…{1}…</c>，{0}=键名，{1}=说明后缀）
    /// 把逃生提示拆成「说明前缀 + 键帽 + 高亮后缀」。语序由译文决定，任何不匹配的文本原样显示。
    /// </summary>
    private static IReadOnlyList<OverlayEscapeToken>? TrySplitEscapeHint(string text)
    {
        var template = Loc.Get("overlay.escape.hintFormat");
        var keyIndex = template.IndexOf("{0}", StringComparison.Ordinal);
        var suffixIndex = template.IndexOf("{1}", StringComparison.Ordinal);
        if (keyIndex < 0 || suffixIndex < keyIndex)
            return null;

        var prefix = template[..keyIndex];
        var separator = template[(keyIndex + 3)..suffixIndex];
        var trailing = template[(suffixIndex + 3)..];

        var suffix = new[]
        {
            Loc.Get("overlay.escape.toSystemLock"),
            Loc.Get("overlay.escape.toSystemPassword"),
        }.FirstOrDefault(s => s.Length > 0 && text.EndsWith(s, StringComparison.Ordinal));
        if (suffix is null)
            return null;

        var rest = text;
        if (prefix.Length > 0)
        {
            if (!rest.StartsWith(prefix, StringComparison.Ordinal))
                return null;
            rest = rest[prefix.Length..];
        }

        if (trailing.Length > 0)
        {
            if (!rest.EndsWith(trailing, StringComparison.Ordinal))
                return null;
            rest = rest[..^trailing.Length];
        }

        if (!rest.EndsWith(suffix, StringComparison.Ordinal))
            return null;
        rest = rest[..^suffix.Length];

        if (separator.Length > 0)
        {
            if (!rest.EndsWith(separator, StringComparison.Ordinal))
                return null;
            rest = rest[..^separator.Length];
        }

        var keys = rest.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        if (keys.Length == 0)
            return null;

        var tokens = new List<OverlayEscapeToken>(keys.Length + 2);
        if (prefix.Trim().Length > 0)
            tokens.Add(new OverlayEscapeToken(prefix.Trim()));
        tokens.AddRange(keys.Select(key => new OverlayEscapeToken(key, isKey: true, isAccent: true)));
        tokens.Add(new OverlayEscapeToken(suffix, isAccent: true));
        return tokens;
    }

    private static Brush FrozenBrush(byte r, byte g, byte b)
    {
        var brush = new SolidColorBrush(Color.FromRgb(r, g, b));
        brush.Freeze();
        return brush;
    }
}
