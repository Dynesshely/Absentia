using System.Globalization;
using System.IO;
using System.Windows.Threading;
using Absentia.App.Localization;
using Absentia.App.Mvvm;
using Absentia.Core;

namespace Absentia.App.ViewModels;

/// <summary>「添加组件」下拉里的一项。</summary>
public sealed record ComponentKindOption(ComponentKind Kind, string Label);

/// <summary>属性面板「字体」下拉里的一项。<see cref="Value"/> 直接写进 FontFamily。</summary>
public sealed record FontOption(string Value, string Label);

/// <summary>属性面板「对齐」下拉里的一项。<see cref="Value"/> 是模型里的 Left / Center / Right。</summary>
public sealed record AlignOption(string Value, string Label);

/// <summary>属性面板里的一枚预设色块（取值与 Controls.xaml 的 Fg / Muted / Accent token 一致）。</summary>
public sealed record ColorPreset(string Value, string Label);

/// <summary>属性面板「背景来源」下拉里的一项。<see cref="Mode"/> 直接写进 BackgroundMode。</summary>
public sealed record BackgroundModeOption(BackgroundMode Mode, string Label);

/// <summary>
/// 属性面板「填充方式」下拉里的一项。<see cref="Value"/> 是 Core 里的规范写法
/// （UniformToFill / Uniform / Fill / None，即 WPF Stretch 的枚举名）。
/// </summary>
public sealed record VideoStretchOption(string Value, string Label);

/// <summary>
/// 画布上的一个组件：包装 Core 的 <see cref="LockScreenComponent"/>，负责三件事：
/// <list type="number">
/// <item>把编辑结果直接写回模型对象（模型仍是渲染层唯一的数据源）；</item>
/// <item>提供设计坐标 → 预览像素的换算（决定画布上的位置、尺寸、字号）；</item>
/// <item>给出属性面板要用的下拉候选与预览文案（时钟 / 日期按 Format 现算）。</item>
/// </list>
/// 坐标仍保存在 <see cref="LockScreenLayout.CanvasWidth"/> 的设计稿坐标系里，
/// 缩放只影响 Screen* 这组派生属性，保存时写回的始终是设计坐标。
/// </summary>
public sealed class ComponentItemViewModel : ObservableObject
{
    private static readonly string[] AlignValues = ["Left", "Center", "Right", "Justify"];

    private static AlignOption[] AlignChoiceList =>
    [
        new("Left", Loc.Get("align.left")),
        new("Center", Loc.Get("align.center")),
        new("Right", Loc.Get("align.right")),
        new("Justify", Loc.Get("align.justify")),
    ];

    /// <summary>对齐候选项：所有组件共用一套，属性面板与多选共有属性都从这里取。</summary>
    public static IReadOnlyList<AlignOption> AlignChoices => AlignChoiceList;

    /// <summary>Clock / Date 的常用格式；属性面板的下拉只是快捷方式，输入框仍可自由填写。</summary>
    private static string[] FormatPresetValues =>
    [
        "HH:mm",
        "HH:mm:ss",
        Loc.Get("format.date.long"),
        Loc.Get("format.date.short"),
        "dddd",
    ];

    private static FontOption[] CommonFonts =>
    [
        new(LockScreenComponentFactory.UiFont, Loc.Get("editor.font.default")),
        new("Microsoft YaHei UI", Loc.Get("editor.font.yaheiUi")),
        new("Microsoft YaHei", Loc.Get("editor.font.yahei")),
        new("Segoe UI", "Segoe UI"),
        new("SimSun", Loc.Get("editor.font.simsun")),
        new("SimHei", Loc.Get("editor.font.simhei")),
        new("KaiTi", Loc.Get("editor.font.kaiti")),
        new("FangSong", Loc.Get("editor.font.fangsong")),
        new("DengXian", Loc.Get("editor.font.dengxian")),
        new("Microsoft JhengHei", Loc.Get("editor.font.jhenghei")),
    ];

    private static IReadOnlyList<string>? _systemFontFamilyNames;

    private static IReadOnlyList<string> SystemFontFamilyNames()
    {
        if (_systemFontFamilyNames is not null)
            return _systemFontFamilyNames;

        try
        {
            _systemFontFamilyNames = System.Windows.Media.Fonts.SystemFontFamilies
                .Select(family => family.Source)
                .Where(name => !string.IsNullOrWhiteSpace(name))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .OrderBy(name => name, StringComparer.CurrentCultureIgnoreCase)
                .ToArray();
        }
        catch
        {
            // 字体枚举失败时保留常用字体列表即可，不能让编辑器打不开。
            _systemFontFamilyNames = Array.Empty<string>();
        }

        return _systemFontFamilyNames;
    }

    private static List<FontOption> BuildFontOptions(string? currentFamily)
    {
        var options = new List<FontOption>(CommonFonts);
        var seen = new HashSet<string>(options.Select(o => o.Value), StringComparer.OrdinalIgnoreCase);
        foreach (var family in SystemFontFamilyNames())
        {
            if (seen.Add(family))
                options.Add(new FontOption(family, family));
        }

        if (!string.IsNullOrEmpty(currentFamily) && seen.Add(currentFamily))
            options.Insert(0, new FontOption(currentFamily, Loc.Format("editor.font.currentSuffixFormat", currentFamily)));

        return options;
    }

    private static ColorPreset[] CommonColors =>
    [
        new(LockScreenComponentFactory.ForegroundColor, Loc.Get("editor.color.fg")),
        new(LockScreenComponentFactory.MutedColor, Loc.Get("editor.color.muted")),
        new(LockScreenComponentFactory.AccentColor, Loc.Get("editor.color.accent")),
    ];

    /// <summary>背景常用的几个底色（遮罩底色 + 深靛 + 近黑），点一下就能换。</summary>
    private static ColorPreset[] BackgroundColorPresetList =>
    [
        new(LockScreenBackground.DefaultColor, Loc.Get("editor.bgcolor.default")),
        new("#10151C", Loc.Get("editor.bgcolor.slate")),
        new("#1A0F24", Loc.Get("editor.bgcolor.indigo")),
        new("#000000", Loc.Get("editor.bgcolor.black")),
    ];

    private static BackgroundModeOption[] BackgroundModeChoiceList =>
    [
        new(BackgroundMode.None, Loc.Get("editor.bgmode.none")),
        new(BackgroundMode.Color, Loc.Get("editor.bgmode.color")),
        new(BackgroundMode.Image, Loc.Get("editor.bgmode.image")),
        new(BackgroundMode.WallpaperEngine, Loc.Get("editor.bgmode.wallpaperEngine")),
        new(BackgroundMode.WallpaperEngineVideo, Loc.Get("editor.bgmode.wallpaperEngineVideo")),
        new(BackgroundMode.Transparent, Loc.Get("editor.bgmode.transparent")),
    ];

    /// <summary>
    /// Wallpaper Engine 视频壁纸的填充方式。顺序与 WPF <c>Stretch</c> 的枚举值一致，
    /// 第一项就是默认值（与加这个选项之前写死的 UniformToFill 相同）。
    /// </summary>
    private static VideoStretchOption[] VideoStretchChoiceList =>
    [
        new("UniformToFill", Loc.Get("editor.stretch.uniformToFill")),
        new("Uniform", Loc.Get("editor.stretch.uniform")),
        new("Fill", Loc.Get("editor.stretch.fill")),
        new("None", Loc.Get("editor.stretch.none")),
    ];

    private readonly LockScreenComponent _component;
    private readonly List<FontOption> _fontOptions;

    /// <summary>视频真实像素宽高（从 mp4 tkhd 读，0 = 未知）；属性面板的白框靠它算可见比例。</summary>
    private int _videoPixelWidth;
    private int _videoPixelHeight;

    /// <summary>拖动被拒时的说明（空 = 没有提示）。见 <see cref="VideoCropNotice"/>。</summary>
    private string _videoCropNotice = string.Empty;

    private double _scale;
    private double _canvasWidth;
    private double _canvasHeight;
    private DateTime _now = DateTime.Now;
    private bool _isSelected;
    private bool _showResizeHandle;

    /// <summary>true 时不要在 X 的 setter 里回写 XText —— 避免把用户正在输入的「12.」改成「12」。</summary>
    private bool _suppressTextSync;

    private string _xText = string.Empty;
    private string _yText = string.Empty;
    private string _widthText = string.Empty;
    private string _heightText = string.Empty;
    private string _fontSizeText = string.Empty;
    private string _backgroundOpacityText = string.Empty;
    private string _backgroundBlurText = string.Empty;

    public ComponentItemViewModel(LockScreenComponent component, double scale = 0.2)
    {
        _component = component ?? throw new ArgumentNullException(nameof(component));
        _scale = scale;

        // 对齐值大小写 / 未知值按渲染层同样的规则收敛，避免下拉框选不中当前值
        _component.Align = NormalizeAlign(_component.Align);

        _fontOptions = BuildFontOptions(_component.FontFamily);

        _xText = FormatNumber(_component.X);
        _yText = FormatNumber(_component.Y);
        _widthText = FormatNumber(_component.Width);
        _heightText = FormatNumber(_component.Height);
        _fontSizeText = FormatNumber(_component.FontSize);
        _backgroundOpacityText = FormatNumber(_component.BackgroundOpacity);
        _backgroundBlurText = FormatNumber(_component.BackgroundBlur);

        SetAlignCommand = new RelayCommand<string>(value =>
        {
            if (!string.IsNullOrWhiteSpace(value))
                Align = value;
        });

        SetColorCommand = new RelayCommand<string>(value =>
        {
            if (!string.IsNullOrWhiteSpace(value))
                Color = value;
        });

        SetBackgroundColorCommand = new RelayCommand<string>(value =>
        {
            if (!string.IsNullOrWhiteSpace(value))
                BackgroundColor = value;
        });

        BrowseBackgroundImageCommand = new RelayCommand(BrowseBackgroundImage);
        PickWallpaperEngineVideoCommand = new RelayCommand(PickWallpaperEngineVideo);
        UseUniformToFillCommand = new RelayCommand(UseUniformToFill);
    }

    /// <summary>模型字段被改动（拖拽 / 属性面板 / 命令）时触发，编辑器用它标记「有未保存修改」。</summary>
    public event EventHandler? ModelChanged;

    public LockScreenComponent Model => _component;

    public RelayCommand<string> SetAlignCommand { get; }

    public RelayCommand<string> SetColorCommand { get; }

    /// <summary>背景配色板（与 <see cref="SetColorCommand"/> 分开：背景色写的是 BackgroundColor）。</summary>
    public RelayCommand<string> SetBackgroundColorCommand { get; }

    /// <summary>「浏览…」：选一张本地图片填进 BackgroundImagePath。</summary>
    public RelayCommand BrowseBackgroundImageCommand { get; }

    /// <summary>「选择壁纸…」：打开 Wallpaper Engine 视频壁纸选择器，把视频路径填进 BackgroundWeVideoPath。</summary>
    public RelayCommand PickWallpaperEngineVideoCommand { get; }

    /// <summary>
    /// 「改用铺满并裁切」：把填充方式切回 UniformToFill。
    /// 属性面板在白框拖不动时给这个一键入口 —— 「画面位置」只在会裁切的模式下有意义，
    /// 让用户自己去下拉框里找那个选项太绕了。
    /// </summary>
    public RelayCommand UseUniformToFillCommand { get; }

    // ---------------- 只读 / 分类 ----------------

    public ComponentKind Kind => _component.Kind;

    public string KindLabel => Kind switch
    {
        ComponentKind.Brand => Loc.Get("component.kind.brand"),
        ComponentKind.Clock => Loc.Get("component.kind.clock"),
        ComponentKind.Date => Loc.Get("component.kind.date"),
        ComponentKind.Status => Loc.Get("component.kind.status"),
        ComponentKind.Subtitle => Loc.Get("component.kind.subtitle"),
        ComponentKind.Hint => Loc.Get("component.kind.hint"),
        ComponentKind.ModeLabel => Loc.Get("component.kind.modelabel"),
        ComponentKind.Text => Loc.Get("editor.prop.text"),
        ComponentKind.Background => Loc.Get("common.background"),
        _ => Kind.ToString(),
    };

    public string Id => _component.Id;

    public bool IsClockOrDate => Kind is ComponentKind.Clock or ComponentKind.Date;

    public bool IsStaticText => Kind == ComponentKind.Text;

    public bool IsHint => Kind == ComponentKind.Hint;

    public IReadOnlyList<string> FormatPresets => FormatPresetValues;

    public IReadOnlyList<FontOption> FontOptions => _fontOptions;

    public IReadOnlyList<AlignOption> AlignOptions => AlignChoiceList;

    public IReadOnlyList<ColorPreset> ColorPresets => CommonColors;

    public bool IsSelected
    {
        get => _isSelected;
        internal set => SetProperty(ref _isSelected, value);
    }

    /// <summary>
    /// 右下角的缩放手柄只在「单选」时出现：多选时拖动是整组平移，
    /// 手柄如果还在，看起来像是能单独改尺寸，实际行为会让人意外。
    /// </summary>
    public bool ShowResizeHandle
    {
        get => _showResizeHandle;
        internal set => SetProperty(ref _showResizeHandle, value);
    }

    // ---------------- 模型字段（设计坐标） ----------------

    public double X
    {
        get => _component.X;
        set
        {
            var next = ClampX(Math.Round(value, 2));
            if (Math.Abs(_component.X - next) < 0.0001)
                return;

            _component.X = next;
            OnPropertyChanged();
            OnPropertyChanged(nameof(ScreenX));
            if (!_suppressTextSync)
                XText = FormatNumber(next);
            MarkChanged();
        }
    }

    public double Y
    {
        get => _component.Y;
        set
        {
            var next = ClampY(Math.Round(value, 2));
            if (Math.Abs(_component.Y - next) < 0.0001)
                return;

            _component.Y = next;
            OnPropertyChanged();
            OnPropertyChanged(nameof(ScreenY));
            if (!_suppressTextSync)
                YText = FormatNumber(next);
            MarkChanged();
        }
    }

    public double Width
    {
        get => _component.Width;
        set
        {
            var next = ClampWidth(Math.Round(value, 2));
            if (Math.Abs(_component.Width - next) < 0.0001)
                return;

            _component.Width = next;
            OnPropertyChanged();
            OnPropertyChanged(nameof(ScreenWidth));
            if (!_suppressTextSync)
                WidthText = FormatNumber(next);

            // 宽高变了之后，原来贴边的坐标可能越界，重新夹一次
            var clampedX = ClampX(_component.X);
            if (Math.Abs(clampedX - _component.X) > 0.0001)
                X = clampedX;

            MarkChanged();
        }
    }

    public double Height
    {
        get => _component.Height;
        set
        {
            var next = ClampHeight(Math.Round(value, 2));
            if (Math.Abs(_component.Height - next) < 0.0001)
                return;

            _component.Height = next;
            OnPropertyChanged();
            OnPropertyChanged(nameof(ScreenHeight));
            if (!_suppressTextSync)
                HeightText = FormatNumber(next);

            var clampedY = ClampY(_component.Y);
            if (Math.Abs(clampedY - _component.Y) > 0.0001)
                Y = clampedY;

            MarkChanged();
        }
    }

    public double FontSize
    {
        get => _component.FontSize;
        set
        {
            var next = Math.Clamp(Math.Round(value, 2), 4, 400);
            if (Math.Abs(_component.FontSize - next) < 0.0001)
                return;

            _component.FontSize = next;
            OnPropertyChanged();
            OnPropertyChanged(nameof(ScreenFontSize));
            if (!_suppressTextSync)
                FontSizeText = FormatNumber(next);
            MarkChanged();
        }
    }

    public string FontFamily
    {
        get => _component.FontFamily;
        set
        {
            if (string.Equals(_component.FontFamily, value, StringComparison.Ordinal))
                return;

            _component.FontFamily = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(SelectedFont));
            MarkChanged();
        }
    }

    /// <summary>#RRGGBB / #AARRGGBB；输入成不带 # 的 6 位十六进制时自动补上 #。</summary>
    public string Color
    {
        get => _component.Color;
        set
        {
            var next = NormalizeColor(value);
            if (string.Equals(_component.Color, next, StringComparison.OrdinalIgnoreCase))
                return;

            _component.Color = next;
            OnPropertyChanged();
            MarkChanged();
        }
    }

    public string Format
    {
        get => _component.Format ?? string.Empty;
        set
        {
            var next = string.IsNullOrWhiteSpace(value) ? null : value.Trim();
            if (string.Equals(_component.Format, next, StringComparison.Ordinal))
                return;

            _component.Format = next;
            OnPropertyChanged();
            OnPropertyChanged(nameof(PreviewText));
            OnPropertyChanged(nameof(SelectedFormatPreset));
            MarkChanged();
        }
    }

    public string Text
    {
        get => _component.Text ?? string.Empty;
        set
        {
            var next = string.IsNullOrEmpty(value) ? null : value;
            if (string.Equals(_component.Text, next, StringComparison.Ordinal))
                return;

            _component.Text = next;
            OnPropertyChanged();
            OnPropertyChanged(nameof(PreviewText));
            MarkChanged();
        }
    }

    public string Align
    {
        get => _component.Align;
        set
        {
            var next = NormalizeAlign(value);
            if (string.Equals(_component.Align, next, StringComparison.Ordinal))
                return;

            _component.Align = next;
            OnPropertyChanged();
            OnPropertyChanged(nameof(SelectedAlign));
            MarkChanged();
        }
    }

    public bool Bold
    {
        get => _component.Bold;
        set
        {
            if (_component.Bold == value)
                return;
            _component.Bold = value;
            OnPropertyChanged();
            MarkChanged();
        }
    }

    public bool Italic
    {
        get => _component.Italic;
        set
        {
            if (_component.Italic == value)
                return;
            _component.Italic = value;
            OnPropertyChanged();
            MarkChanged();
        }
    }

    public bool Underline
    {
        get => _component.Underline;
        set
        {
            if (_component.Underline == value)
                return;
            _component.Underline = value;
            OnPropertyChanged();
            MarkChanged();
        }
    }

    public bool Visible
    {
        get => _component.Visible;
        set
        {
            if (_component.Visible == value)
                return;

            _component.Visible = value;
            OnPropertyChanged();
            MarkChanged();
        }
    }

    // ---------------- 背景（Kind == Background） ----------------
    // 背景组件不参与 z-order（渲染层永远铺在最底层），这里的字段只影响「最底层画什么」。
    // X / Y / 宽 / 高对背景没有意义，它们只决定画布上那个可点中的标记放在哪。

    public bool IsBackground => Kind == ComponentKind.Background;

    /// <summary>文字外观（字号 / 字体 / 文字颜色）对背景没有意义，属性面板据此隐藏这几组。</summary>
    public bool ShowTextAppearance => Kind != ComponentKind.Background;

    public IReadOnlyList<BackgroundModeOption> BackgroundModeOptions => BackgroundModeChoiceList;

    public IReadOnlyList<ColorPreset> BackgroundColorPresets => BackgroundColorPresetList;

    /// <summary>属性面板里「图片路径」这一组是否显示。</summary>
    public bool ShowBackgroundImageFields => IsBackground && SelectedMode == BackgroundMode.Image;

    /// <summary>属性面板里「Wallpaper Engine 视频壁纸」这一组是否显示（路径 + 「选择壁纸…」按钮）。</summary>
    public bool ShowBackgroundVideoFields => IsBackground && SelectedMode == BackgroundMode.WallpaperEngineVideo;

    /// <summary>属性面板里「纯色」这一组是否显示（image / 视频壁纸模式也显示，作为加载失败时的兜底色）。</summary>
    public bool ShowBackgroundColorFields =>
        IsBackground && SelectedMode is BackgroundMode.Color or BackgroundMode.Image
            or BackgroundMode.WallpaperEngine or BackgroundMode.WallpaperEngineVideo;

    /// <summary>
    /// 属性面板里透明度 / 模糊：只对「自己画东西」的模式有意义。
    /// transparent 一个像素都不画，调不透明度 / 模糊只会让人以为有变化，直接隐藏。
    /// </summary>
    public bool ShowBackgroundTuning =>
        IsBackground && SelectedMode is BackgroundMode.Color or BackgroundMode.Image
            or BackgroundMode.WallpaperEngine or BackgroundMode.WallpaperEngineVideo;

    /// <summary>透明模式：整层不画，透出系统锁屏壁纸（Wallpaper Engine 的锁屏动态壁纸）。</summary>
    public bool IsBackgroundTransparentMode => IsBackground && SelectedMode == BackgroundMode.Transparent;

    /// <summary>属性面板里是否显示「Wallpaper Engine 捕获状态」。</summary>
    public bool IsBackgroundWallpaperMode => IsBackground && SelectedMode == BackgroundMode.WallpaperEngine;

    /// <summary>属性面板里是否显示「Wallpaper Engine 视频壁纸」的说明块。</summary>
    public bool IsBackgroundVideoMode => ShowBackgroundVideoFields;

    internal BackgroundMode SelectedMode => _component.BackgroundMode;

    /// <summary>下拉选中的背景来源；未知值按 None 处理（与 JSON 转换器一致）。</summary>
    public BackgroundModeOption? SelectedBackgroundMode
    {
        get => BackgroundModeChoiceList.FirstOrDefault(o => o.Mode == _component.BackgroundMode) ?? BackgroundModeChoiceList[0];
        set
        {
            if (value is null || _component.BackgroundMode == value.Mode)
                return;

            _component.BackgroundMode = value.Mode;
            OnPropertyChanged();
            OnPropertyChanged(nameof(SelectedMode));
            NotifyBackgroundChanged();
        }
    }

    /// <summary>图片路径；空字符串表示没有图片（此时 image 模式会退回纯色）。</summary>
    public string BackgroundImagePath
    {
        get => _component.BackgroundImagePath ?? string.Empty;
        set
        {
            var next = string.IsNullOrWhiteSpace(value) ? null : value.Trim();
            if (string.Equals(_component.BackgroundImagePath, next, StringComparison.Ordinal))
                return;

            _component.BackgroundImagePath = next;
            OnPropertyChanged();
            NotifyBackgroundChanged();
        }
    }

    /// <summary>
    /// 视频壁纸的绝对路径（wallpaperEngineVideo 模式）。由选择器写入；为空 / 文件不存在时渲染层退回纯色。
    /// </summary>
    public string BackgroundWeVideoPath
    {
        get => _component.BackgroundWeVideoPath ?? string.Empty;
        set
        {
            var next = string.IsNullOrWhiteSpace(value) ? null : value.Trim();
            if (string.Equals(_component.BackgroundWeVideoPath, next, StringComparison.Ordinal))
                return;

            _component.BackgroundWeVideoPath = next;
            OnPropertyChanged();
            OnPropertyChanged(nameof(BackgroundWeVideoFileName));
            OnPropertyChanged(nameof(BackgroundVideoSizeText));
            NotifyBackgroundChanged();
        }
    }

    /// <summary>视频文件名（属性面板里显示「已选哪个」）。</summary>
    public string BackgroundWeVideoFileName =>
        string.IsNullOrEmpty(BackgroundWeVideoPath) ? string.Empty : Path.GetFileName(BackgroundWeVideoPath);

    /// <summary>
    /// 视频真实尺寸与比例（「3840×2160 · 16:9」），从 mp4 头里读；
    /// 读不到（webm / mkv / 文件不可读）时说明「尺寸未知」。属性面板在「填充方式」上方显示它，
    /// 画布与「画面位置」缩略图按这个比例铺真实帧（抓不到帧时才退回 WE 的正方形 preview 缩略图）。
    /// </summary>
    public string BackgroundVideoSizeText
    {
        get
        {
            if (string.IsNullOrEmpty(BackgroundWeVideoPath))
                return string.Empty;

            return Mp4VideoSize.TryRead(BackgroundWeVideoPath, out var width, out var height)
                ? Loc.Get("editor.video.sizePrefix") + VideoAspectRatio.ToLabel(width, height)
                : Loc.Get("editor.video.sizePrefix") + Loc.Get("editor.video.sizeUnknown");
        }
    }

    /// <summary>「填充方式」下拉的候选项（四项，与 WPF Stretch 一一对应）。</summary>
    public IReadOnlyList<VideoStretchOption> VideoStretchOptions => VideoStretchChoiceList;

    /// <summary>
    /// 视频壁纸的填充方式。读写都按 Core 的规则收敛：别名 / 大小写 / 数字都认，
    /// 认不出退回 UniformToFill，所以下拉框永远能选中当前值。
    /// </summary>
    public string BackgroundVideoStretch
    {
        get => LockScreenBackground.NormalizeVideoStretch(_component.BackgroundVideoStretch);
        set
        {
            var next = LockScreenBackground.NormalizeVideoStretch(value);
            if (string.Equals(_component.BackgroundVideoStretch, next, StringComparison.Ordinal))
                return;

            _component.BackgroundVideoStretch = next;
            OnPropertyChanged();
            OnPropertyChanged(nameof(SelectedVideoStretch));
            NotifyBackgroundChanged();
        }
    }

    /// <summary>下拉选中的填充方式；未知值按 UniformToFill 显示（与渲染层一致）。</summary>
    public VideoStretchOption? SelectedVideoStretch
    {
        get => VideoStretchChoiceList.FirstOrDefault(o =>
            string.Equals(o.Value, LockScreenBackground.NormalizeVideoStretch(_component.BackgroundVideoStretch), StringComparison.Ordinal));
        set
        {
            if (value is not null)
                BackgroundVideoStretch = value.Value;
        }
    }

    // ---- 画面位置：缩略图 + 可拖动白框 -------------------------------------
    // 语义（与锁屏遮罩完全一致）：offset 是「可见窗口在溢出画面中的相对位置」，0~1。
    // 纵向：0 = 露出画面顶部（裁掉底部）、1 = 露出底部、0.5 居中；横向同理。
    // 白框 = 当前可见区域，尺寸固定（UniformToFill 不改变比例，只是裁掉一部分），只移动位置。
    // 只有 UniformToFill 有溢出，其它填充方式没有可拖动空间（见 IsVideoCropAvailable）。

    /// <summary>
    /// 缩略图宽度（属性面板里的像素），固定值；高度按视频比例算（见 <see cref="CropThumbnailHeight"/>）。
    /// 必须是**属性**而不是 const：XAML 绑定只能绑属性 / 字段，绑不到 const（常量是静态的，WPF 会静默失败）。
    /// </summary>
    public double CropThumbnailWidth => 288;

    /// <summary>缩略图高度下限 / 上限：竖屏视频的缩略图不能高到把属性面板撑爆，也不能矮到看不清。</summary>
    private const double CropThumbnailMinHeight = 96;
    private const double CropThumbnailMaxHeight = 240;

    /// <summary>
    /// 缩略图高度：按视频真实宽高比算（16:9 → 162），夹在 96~240 之间；
    /// 尺寸未知（webm / mkv）时用 16:9 占位。缩略图里画的是**完整视频画面**，
    /// 白框只是它上面的一枚装饰框，所以缩略图比例不必严格等于视频比例（几何计算用的是 contain）。
    /// </summary>
    public double CropThumbnailHeight
    {
        get
        {
            if (_videoPixelWidth <= 0 || _videoPixelHeight <= 0)
                return Math.Round(CropThumbnailWidth * 9 / 16, 2);

            var height = CropThumbnailWidth * _videoPixelHeight / _videoPixelWidth;
            return Math.Round(Math.Clamp(height, CropThumbnailMinHeight, CropThumbnailMaxHeight), 2);
        }
    }

    /// <summary>
    /// 横向「画面位置」0~1（0 = 画面左边缘贴容器左边，1 = 右边缘贴右边，0.5 居中）。
    /// 读写都过 Core 的 <see cref="VideoOffset.Clamp"/>，白框拖到画布外也不会写出越界值。
    /// </summary>
    public double BackgroundVideoOffsetX
    {
        get => VideoOffset.Clamp(_component.BackgroundVideoOffsetX);
        set
        {
            var next = VideoOffset.Clamp(Math.Round(value, 4));
            if (Math.Abs(_component.BackgroundVideoOffsetX - next) < 0.000001)
                return;

            _component.BackgroundVideoOffsetX = next;
            OnPropertyChanged();
            NotifyVideoCropChanged();
            MarkChanged();
        }
    }

    /// <summary>纵向「画面位置」0~1（0 = 露出画面顶部，1 = 露出底部，0.5 居中）。</summary>
    public double BackgroundVideoOffsetY
    {
        get => VideoOffset.Clamp(_component.BackgroundVideoOffsetY);
        set
        {
            var next = VideoOffset.Clamp(Math.Round(value, 4));
            if (Math.Abs(_component.BackgroundVideoOffsetY - next) < 0.000001)
                return;

            _component.BackgroundVideoOffsetY = next;
            OnPropertyChanged();
            NotifyVideoCropChanged();
            MarkChanged();
        }
    }

    /// <summary>当前填充方式下画面到底会不会溢出：只有「铺满并裁切」会裁，才有可拖动的余量。</summary>
    public bool IsVideoCropAvailable => VideoAlignment.IsCropOnly(_component.BackgroundVideoStretch);

    /// <summary>
    /// 白框能不能真的改变画面：既要填充方式会裁切，又得知道视频真实宽高（否则算不出可见比例）。
    /// 不满足时白框压暗到 0.45（仍然可点，见 <see cref="CanDragVideoCrop"/>）。
    /// </summary>
    public bool IsVideoCropEnabled => IsVideoCropAvailable && _videoPixelWidth > 0 && _videoPixelHeight > 0;

    /// <summary>白框的透明度：置灰时压暗到 0.45，让人一眼看出「这里现在不能拖」。</summary>
    public double VideoCropOpacity => IsVideoCropEnabled ? 1.0 : 0.45;

    /// <summary>
    /// 白框现在能不能真的拖动（= <see cref="IsVideoCropEnabled"/>）。
    /// <para>
    /// 命名上分开是为了说清一件事：**元素本身永远可点**（视图里不再绑 <c>IsEnabled</c>）。
    /// 早先版本把 <c>IsEnabled</c> 绑到 <see cref="IsVideoCropEnabled"/> 上，而 WPF 对
    /// <c>IsEnabled=false</c> 的元素**根本不做输入命中测试** —— 鼠标按下连事件都到不了处理器，
    /// 用户看到的就是「白框完全拖不动，也没有任何解释」（连 ToolTip 都不弹，
    /// 除非显式打开 <c>ToolTipService.ShowOnDisabled</c>）。现在改成：拖动始终可达，
    /// 拖不动时由视图给出 <see cref="VideoCropNotice"/> 说明原因。
    /// </para>
    /// </summary>
    public bool CanDragVideoCrop => IsVideoCropEnabled;

    /// <summary>白框被按下的位置能不能移动（横向 / 纵向任一方向有余量即可）。</summary>
    public bool HasVideoCropTravel => CropTravelX > 0.5 || CropTravelY > 0.5;

    /// <summary>
    /// 要不要在属性面板里显示「改用铺满并裁切」这个一键按钮：
    /// 当前填充方式根本不会裁切（Uniform / Fill / None）时显示 —— 这时候白框注定拖不动，
    /// 与其让用户在下拉框里猜，不如直接把该按的那个按钮摆出来。
    /// </summary>
    public bool ShowSwitchToUniformToFill => !IsVideoCropAvailable;

    /// <summary>
    /// 「你刚才那次拖动为什么没生效」的一句话提示（空 = 没有提示）。
    /// 由视图在拖动被拒时写进来，切换填充方式 / 换视频 / 重新拖动成功后清空。
    /// </summary>
    public string VideoCropNotice => _videoCropNotice;

    public bool HasVideoCropNotice => _videoCropNotice.Length > 0;

    /// <summary>视频真实像素宽高的可读形式（日志 / 提示用；未知时「未知」）。</summary>
    public string VideoPixelSizeText =>
        _videoPixelWidth > 0 && _videoPixelHeight > 0 ? _videoPixelWidth + "×" + _videoPixelHeight : Loc.Get("common.unknown");

    private VideoCropGeometry.CropFrame CropFrame => VideoCropGeometry.Compute(
        CropThumbnailWidth,
        CropThumbnailHeight,
        _videoPixelWidth,
        _videoPixelHeight,
        _canvasWidth,
        _canvasHeight,
        BackgroundVideoOffsetX,
        BackgroundVideoOffsetY);

    /// <summary>白框左边（缩略图局部像素）。</summary>
    public double CropFrameX => Math.Round(CropFrame.X, 2);

    /// <summary>白框上边（缩略图局部像素）。</summary>
    public double CropFrameY => Math.Round(CropFrame.Y, 2);

    /// <summary>白框宽（缩略图局部像素，固定不随 offset 变）。</summary>
    public double CropFrameWidth => Math.Round(CropFrame.Width, 2);

    /// <summary>白框高（缩略图局部像素，固定不随 offset 变）。</summary>
    public double CropFrameHeight => Math.Round(CropFrame.Height, 2);

    /// <summary>白框横向还能走多远（像素）—— 拖动时用它把鼠标位移换算成 offset；0 表示横向没余量。</summary>
    public double CropTravelX => CropFrame.TravelX;

    /// <summary>白框纵向还能走多远（像素）。</summary>
    public double CropTravelY => CropFrame.TravelY;

    /// <summary>横向百分比文案（「水平 50%」）。</summary>
    public string VideoOffsetXText => Loc.Format("editor.video.offsetXFormat", VideoOffset.ToPercentText(BackgroundVideoOffsetX));

    /// <summary>纵向百分比文案（「垂直 35%」）。</summary>
    public string VideoOffsetYText => Loc.Format("editor.video.offsetYFormat", VideoOffset.ToPercentText(BackgroundVideoOffsetY));

    /// <summary>缩略图下面的说明：可用时讲清白框的语义，不可用时说明为什么拖不动。</summary>
    public string VideoCropHint
    {
        get
        {
            if (!IsVideoCropAvailable)
                return Loc.Format("editor.video.cropHint.wrongStretchFormat", VideoStretchLabel);

            if (_videoPixelWidth <= 0 || _videoPixelHeight <= 0)
                return Loc.Get("editor.video.cropHint.sizeUnknown");

            if (CropTravelX < 0.5 && CropTravelY < 0.5)
                return Loc.Get("editor.video.cropHint.noOverflow");

            return Loc.Get("editor.video.cropHint.default");
        }
    }

    private string VideoStretchLabel => LockScreenBackground.NormalizeVideoStretch(_component.BackgroundVideoStretch) switch
    {
        "Uniform" => Loc.Get("editor.stretch.uniform"),
        "Fill" => Loc.Get("editor.stretch.fill"),
        "None" => Loc.Get("editor.stretch.none"),
        _ => Loc.Get("editor.stretch.uniformToFillShort"),
    };

    /// <summary>
    /// 视频真实像素宽高（从 mp4 的 tkhd 读）。由编辑器算出后推过来；0 表示未知。
    /// 白框的尺寸 / 可移动范围完全由它和画布比例决定，所以换了视频必须重新推一次。
    /// </summary>
    internal void SetVideoPixelSize(int width, int height)
    {
        if (_videoPixelWidth == width && _videoPixelHeight == height)
            return;

        _videoPixelWidth = width;
        _videoPixelHeight = height;
        NotifyVideoCropChanged();
    }

    /// <summary>
    /// 视图在「按下去但拖不动」时调用：写一句原因，让用户知道不是坏了。
    /// </summary>
    /// <param name="reason">原因（已经是给人看的完整句子）。</param>
    internal void ReportVideoCropBlocked(string reason)
    {
        var next = reason?.Trim() ?? string.Empty;
        if (string.Equals(_videoCropNotice, next, StringComparison.Ordinal))
            return;

        _videoCropNotice = next;
        OnPropertyChanged(nameof(VideoCropNotice));
        OnPropertyChanged(nameof(HasVideoCropNotice));
    }

    /// <summary>拖动真的改变画面之后就没什么好提示的了。</summary>
    internal void ClearVideoCropNotice() => ReportVideoCropBlocked(string.Empty);

    /// <summary>
    /// 把填充方式切回「铺满并裁切」（白框拖不动时的一键入口）。
    /// 换填充方式本身会走 <see cref="NotifyVideoCropChanged"/>，过时的提示会被清掉。
    /// </summary>
    private void UseUniformToFill() => BackgroundVideoStretch = "UniformToFill";

    /// <summary>白框相关的派生属性（几何 + 文案 + 可否拖动）一起刷新。</summary>
    private void NotifyVideoCropChanged()
    {
        OnPropertyChanged(nameof(CropThumbnailHeight));
        OnPropertyChanged(nameof(IsVideoCropAvailable));
        OnPropertyChanged(nameof(IsVideoCropEnabled));
        OnPropertyChanged(nameof(CanDragVideoCrop));
        OnPropertyChanged(nameof(HasVideoCropTravel));
        OnPropertyChanged(nameof(ShowSwitchToUniformToFill));
        OnPropertyChanged(nameof(VideoPixelSizeText));
        OnPropertyChanged(nameof(VideoCropOpacity));

        // 状态变了（换了填充方式 / 换视频 / 视频尺寸读到了）：旧的「为什么拖不动」已经过时
        ClearVideoCropNotice();
        OnPropertyChanged(nameof(CropFrameX));
        OnPropertyChanged(nameof(CropFrameY));
        OnPropertyChanged(nameof(CropFrameWidth));
        OnPropertyChanged(nameof(CropFrameHeight));
        OnPropertyChanged(nameof(CropTravelX));
        OnPropertyChanged(nameof(CropTravelY));
        OnPropertyChanged(nameof(VideoOffsetXText));
        OnPropertyChanged(nameof(VideoOffsetYText));
        OnPropertyChanged(nameof(VideoCropHint));
    }

    /// <summary>纯色（#RRGGBB / #AARRGGBB）。与文字颜色 <see cref="Color"/> 是两个字段。</summary>
    public string BackgroundColor
    {
        get => LockScreenBackground.NormalizeColor(_component.BackgroundColor);
        set
        {
            var next = NormalizeColor(value);
            if (string.Equals(LockScreenBackground.NormalizeColor(_component.BackgroundColor), next, StringComparison.OrdinalIgnoreCase))
                return;

            _component.BackgroundColor = next;
            OnPropertyChanged();
            NotifyBackgroundChanged();
        }
    }

    /// <summary>不透明度 0~1（数字输入框）。</summary>
    public double BackgroundOpacity
    {
        get => LockScreenBackground.ClampOpacity(_component.BackgroundOpacity);
        set
        {
            var next = LockScreenBackground.ClampOpacity(value);
            if (Math.Abs(_component.BackgroundOpacity - next) < 0.0001)
                return;

            _component.BackgroundOpacity = next;
            OnPropertyChanged();
            if (!_suppressTextSync)
                _backgroundOpacityText = FormatNumber(next);
            OnPropertyChanged(nameof(BackgroundOpacityText));
            MarkChanged();
        }
    }

    public string BackgroundOpacityText
    {
        get => _backgroundOpacityText;
        set
        {
            if (!SetProperty(ref _backgroundOpacityText, value))
                return;

            if (TryParseNumber(value, out var number))
                ApplyTextInput(() => BackgroundOpacity = number);
        }
    }

    /// <summary>模糊半径（设计稿像素，0 = 不模糊；WPF 侧用 BlurEffect 实现）。</summary>
    public double BackgroundBlur
    {
        get => LockScreenBackground.ClampBlur(_component.BackgroundBlur);
        set
        {
            var next = LockScreenBackground.ClampBlur(value);
            if (Math.Abs(_component.BackgroundBlur - next) < 0.0001)
                return;

            _component.BackgroundBlur = next;
            OnPropertyChanged();
            if (!_suppressTextSync)
                _backgroundBlurText = FormatNumber(next);
            OnPropertyChanged(nameof(BackgroundBlurText));
            MarkChanged();
        }
    }

    public string BackgroundBlurText
    {
        get => _backgroundBlurText;
        set
        {
            if (!SetProperty(ref _backgroundBlurText, value))
                return;

            if (TryParseNumber(value, out var number))
                ApplyTextInput(() => BackgroundBlur = number);
        }
    }

    /// <summary>一句话说明背景现在会画出什么（与 Core 的 Describe 同一套文案）。</summary>
    public string BackgroundSummary => LockScreenBackground.Describe(_component);

    /// <summary>当前背景是否真的会画出东西（mode != none 且可见）。</summary>
    public bool BackgroundIsActive => LockScreenBackground.IsRenderable(_component);

    /// <summary>画布上的背景标记文字（背景本身铺在最底层，标记只是为了能点中它）。</summary>
    public string BackgroundChipText => SelectedMode switch
    {
        BackgroundMode.Color => Loc.Get("editor.bgChip.colorPrefix") + BackgroundColor,
        BackgroundMode.Image => Loc.Get("editor.bgChip.image") + (string.IsNullOrEmpty(BackgroundImagePath) ? Loc.Get("editor.bgChip.unselected") : " · " + Path.GetFileName(BackgroundImagePath)),
        BackgroundMode.WallpaperEngine => Loc.Get("editor.bgChip.we"),
        BackgroundMode.WallpaperEngineVideo => Loc.Get("editor.bgChip.weVideo")
            + (string.IsNullOrEmpty(BackgroundWeVideoPath) ? Loc.Get("editor.bgChip.unselected") : " · " + BackgroundWeVideoFileName),
        BackgroundMode.Transparent => Loc.Get("editor.bgChip.transparent"),
        _ => Loc.Get("editor.bgChip.disabled"),
    };

    /// <summary>背景字段变了：刷新属性面板里的显隐、状态说明与画布标记。</summary>
    private void NotifyBackgroundChanged()
    {
        OnPropertyChanged(nameof(SelectedBackgroundMode));
        OnPropertyChanged(nameof(BackgroundSummary));
        OnPropertyChanged(nameof(BackgroundIsActive));
        OnPropertyChanged(nameof(BackgroundChipText));
        OnPropertyChanged(nameof(ShowBackgroundImageFields));
        OnPropertyChanged(nameof(ShowBackgroundColorFields));
        OnPropertyChanged(nameof(ShowBackgroundTuning));
        OnPropertyChanged(nameof(IsBackgroundTransparentMode));
        OnPropertyChanged(nameof(IsBackgroundWallpaperMode));
        OnPropertyChanged(nameof(ShowBackgroundVideoFields));
        OnPropertyChanged(nameof(IsBackgroundVideoMode));
        OnPropertyChanged(nameof(BackgroundVideoStretch));
        OnPropertyChanged(nameof(SelectedVideoStretch));
        // 填充方式一变，白框能不能拖 / 几何 / 提示文案都要跟着变
        NotifyVideoCropChanged();
        MarkChanged();
    }

    private void BrowseBackgroundImage()
    {
        var dialog = new Microsoft.Win32.OpenFileDialog
        {
            Title = Loc.Get("editor.dialog.pickBackgroundTitle"),
            Filter = Loc.Get("editor.dialog.imageFilter"),
            CheckFileExists = true,
        };

        if (dialog.ShowDialog() != true)
            return;

        BackgroundImagePath = dialog.FileName;

        // 选了图片却还停在「不画背景」的话，直接切到图片模式，省一次操作
        if (SelectedMode is BackgroundMode.None)
            SelectedBackgroundMode = BackgroundModeChoiceList.First(o => o.Mode == BackgroundMode.Image);
    }

    /// <summary>
    /// 「选择壁纸…」：扫描 WE 的 workshop 目录（Core 的 WallpaperEngineVideoScanner），
    /// 弹网格对话框选一个视频壁纸；选了就把绝对路径写进模型，并把背景模式切过去。
    /// 取消（返回 null）时一个字段都不动。
    /// </summary>
    private void PickWallpaperEngineVideo()
    {
        var picked = WallpaperEngineVideoPickerWindow.Pick(BackgroundWeVideoPath);
        if (picked is null)
            return;

        BackgroundWeVideoPath = picked.VideoPath;

        if (SelectedMode != BackgroundMode.WallpaperEngineVideo)
            SelectedBackgroundMode = BackgroundModeChoiceList.First(o => o.Mode == BackgroundMode.WallpaperEngineVideo);
    }

    // ---------------- 属性面板的下拉代理 ----------------

    public FontOption? SelectedFont
    {
        get => _fontOptions.FirstOrDefault(o => string.Equals(o.Value, _component.FontFamily, StringComparison.Ordinal));
        set
        {
            if (value is not null)
                FontFamily = value.Value;
        }
    }

    public AlignOption? SelectedAlign
    {
        get => AlignChoiceList.FirstOrDefault(o => string.Equals(o.Value, _component.Align, StringComparison.OrdinalIgnoreCase));
        set
        {
            if (value is not null)
                Align = value.Value;
        }
    }

    /// <summary>当前格式是否是预设之一；自定义格式时下拉显示为空，但不会把 Format 写回 null。</summary>
    public string? SelectedFormatPreset
    {
        get => _component.Format is { Length: > 0 } format && Array.IndexOf(FormatPresetValues, format) >= 0
            ? format
            : null;
        set
        {
            if (value is not null)
                Format = value;
        }
    }

    // ---------------- 文本输入代理（数字输入框） ----------------

    public string XText
    {
        get => _xText;
        set
        {
            if (!SetProperty(ref _xText, value))
                return;

            if (TryParseNumber(value, out var number))
                ApplyTextInput(() => X = number);
        }
    }

    public string YText
    {
        get => _yText;
        set
        {
            if (!SetProperty(ref _yText, value))
                return;

            if (TryParseNumber(value, out var number))
                ApplyTextInput(() => Y = number);
        }
    }

    public string WidthText
    {
        get => _widthText;
        set
        {
            if (!SetProperty(ref _widthText, value))
                return;

            if (TryParseNumber(value, out var number))
                ApplyTextInput(() => Width = number);
        }
    }

    public string HeightText
    {
        get => _heightText;
        set
        {
            if (!SetProperty(ref _heightText, value))
                return;

            if (TryParseNumber(value, out var number))
                ApplyTextInput(() => Height = number);
        }
    }

    public string FontSizeText
    {
        get => _fontSizeText;
        set
        {
            if (!SetProperty(ref _fontSizeText, value))
                return;

            if (TryParseNumber(value, out var number))
                ApplyTextInput(() => FontSize = number);
        }
    }

    // ---------------- 预览（设计坐标 × 缩放） ----------------

    public double ScreenX => _component.X * _scale;

    public double ScreenY => _component.Y * _scale;

    public double ScreenWidth => Math.Max(1, _component.Width * _scale);

    public double ScreenHeight => Math.Max(1, _component.Height * _scale);

    public double ScreenFontSize => Math.Max(1, _component.FontSize * _scale);

    /// <summary>设计坐标 → 预览像素的比例（提示卡片靠 LayoutTransform 用它整体缩放）。</summary>
    public double Scale => _scale;

    // ---------------- 提示卡片（Hint）的预览文案 ----------------
    // 遮罩上的三行来自 OverlayViewModel；编辑器里没有运行时的设置与按键序列，
    // 因此用 LockScreenHintTexts 里的示例文案（句式与真实遮罩一致）。

    /// <summary>提示卡片第一行（标题）。</summary>
    public string HintTitleText => LockScreenHintTexts.HelpTitle;

    /// <summary>提示卡片第二行（高亮，按键序列说明）。</summary>
    public string HintCommandText => LockScreenHintTexts.CommandSample;

    /// <summary>提示卡片第三行（兜底手段）。</summary>
    public string HintFootnoteText => LockScreenHintTexts.Footnote;

    /// <summary>
    /// 画布上的文字。Clock / Date 用组件自带的格式字符串 + 当前时间现算，
    /// 其余类型用遮罩上的示例文案；Text 为空时给一个占位符，避免组件在画布上完全不可见。
    /// 真正保存的永远是模型字段，占位符只影响预览。
    /// </summary>
    public string PreviewText => Kind switch
    {
        ComponentKind.Brand => "ABSENTIA",
        ComponentKind.Clock => FormatNow(_component.Format is { Length: > 0 } clock ? clock : "HH:mm", CultureInfo.InvariantCulture),
        ComponentKind.Date => FormatNow(_component.Format is { Length: > 0 } date ? date : Loc.Get("format.date.long"), CultureInfo.CurrentUICulture),
        ComponentKind.Status => Loc.Get("overlay.absent.title"),
        ComponentKind.Subtitle => Loc.Get("overlay.absent.subtitle"),
        ComponentKind.ModeLabel => Loc.Get("mode.topmost.label"),
        ComponentKind.Text => string.IsNullOrEmpty(_component.Text) ? Loc.Get("editor.text.emptyPlaceholder") : _component.Text,
        _ => string.Empty,
    };

    /// <summary>时钟每秒推进时刷新预览文案（只有 Clock / Date 会因此在画布上变化）。</summary>
    public void RefreshPreview(DateTime now)
    {
        _now = now;
        OnPropertyChanged(nameof(PreviewText));
    }

    /// <summary>预览缩放变化：只刷新派生属性，不动模型。</summary>
    internal void SetScale(double scale)
    {
        if (Math.Abs(_scale - scale) < 0.000001)
            return;

        _scale = scale;
        OnPropertyChanged(nameof(Scale));
        OnPropertyChanged(nameof(ScreenX));
        OnPropertyChanged(nameof(ScreenY));
        OnPropertyChanged(nameof(ScreenWidth));
        OnPropertyChanged(nameof(ScreenHeight));
        OnPropertyChanged(nameof(ScreenFontSize));
    }

    /// <summary>画布尺寸（设计坐标），用于把 X/Y/宽/高限制在画布附近，避免组件被拖丢。</summary>
    internal void SetCanvasSize(double width, double height)
    {
        _canvasWidth = width;
        _canvasHeight = height;
    }

    // ---------------- 内部 ----------------

    private void ApplyTextInput(Action apply)
    {
        _suppressTextSync = true;
        try
        {
            apply();
        }
        finally
        {
            _suppressTextSync = false;
        }
    }

    private void MarkChanged()
    {
        ModelChanged?.Invoke(this, EventArgs.Empty);
    }

    private double ClampX(double value)
    {
        if (_canvasWidth <= 0)
            return value;

        var keep = Math.Min(24, Math.Max(4, _component.Width));
        return Math.Clamp(value, -(_component.Width - keep), _canvasWidth - keep);
    }

    private double ClampY(double value)
    {
        if (_canvasHeight <= 0)
            return value;

        var keep = Math.Min(24, Math.Max(4, _component.Height));
        return Math.Clamp(value, -(_component.Height - keep), _canvasHeight - keep);
    }

    private double ClampWidth(double value)
    {
        if (_canvasWidth <= 0)
            return Math.Max(8, value);

        return Math.Clamp(value, 8, _canvasWidth);
    }

    private double ClampHeight(double value)
    {
        if (_canvasHeight <= 0)
            return Math.Max(8, value);

        return Math.Clamp(value, 8, _canvasHeight);
    }

    private string FormatNow(string format, CultureInfo culture)
    {
        try
        {
            return _now.ToString(format, culture);
        }
        catch (FormatException)
        {
            // 手写的格式串可能不合法；遮罩层的兜底是 ToString()，这里保持一致
            return _now.ToString(culture);
        }
    }

    private static string NormalizeAlign(string? align) => align?.Trim().ToLowerInvariant() switch
    {
        "center" => "Center",
        "right" => "Right",
        "justify" => "Justify",
        _ => "Left",
    };

    private static string NormalizeColor(string? value)
    {
        var text = value?.Trim() ?? string.Empty;
        if (text.Length == 0)
            return text;

        if (!text.StartsWith('#'))
        {
            // 允许只填 RRGGBB / AARRGGBB，省去用户每次敲 #
            var digits = text.All(Uri.IsHexDigit);
            if (digits && text.Length is 3 or 4 or 6 or 8)
                return "#" + text;
        }

        return text;
    }

    private static bool TryParseNumber(string? text, out double value)
    {
        value = 0;
        if (string.IsNullOrWhiteSpace(text))
            return false;

        return double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out value)
            && !double.IsNaN(value)
            && !double.IsInfinity(value);
    }

    private static string FormatNumber(double value) => value.ToString("0.###", CultureInfo.InvariantCulture);
}
