using System.Globalization;
using System.IO;
using System.Windows.Threading;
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
/// 属性面板「画面位置」九宫格里的一枚按钮：一组对齐组合 + 选中态。
/// 九宫格由 XAML 的 3 列 UniformGrid 铺开，所以这里只提供标签、命令参数与是否选中。
/// </summary>
public sealed class VideoAlignmentOptionViewModel : ObservableObject
{
    private bool _isSelected;

    public VideoAlignmentOptionViewModel(VideoAlignmentPreset preset, RelayCommand<string> command)
    {
        Preset = preset ?? throw new ArgumentNullException(nameof(preset));
        Command = command ?? throw new ArgumentNullException(nameof(command));
    }

    /// <summary>Core 里的那一条（横向 / 纵向规范值 + 中文标签）。</summary>
    public VideoAlignmentPreset Preset { get; }

    /// <summary>点它要执行的命令（由 <see cref="ComponentItemViewModel"/> 提供）。</summary>
    public RelayCommand<string> Command { get; }

    public string X => Preset.X;

    public string Y => Preset.Y;

    public string Label => Preset.Label;

    /// <summary>悬停说明（含英文规范值，方便对照 settings.json）。</summary>
    public string ToolTip => $"{Preset.Label}（{Preset.X} / {Preset.Y}）";

    /// <summary>命令参数，形如 <c>Left,Top</c>（Core 里两个规范值）。</summary>
    public string Parameter => Preset.X + "," + Preset.Y;

    /// <summary>这一格是不是当前选中的组合（九宫格高亮用它）。</summary>
    public bool IsSelected
    {
        get => _isSelected;
        internal set => SetProperty(ref _isSelected, value);
    }
}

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
    private static readonly CultureInfo Zh = CultureInfo.GetCultureInfo("zh-CN");

    private static readonly string[] AlignValues = ["Left", "Center", "Right"];

    private static readonly AlignOption[] AlignChoiceList =
    [
        new("Left", "左对齐"),
        new("Center", "居中"),
        new("Right", "右对齐"),
    ];

    /// <summary>对齐候选项：所有组件共用一套，属性面板与多选共有属性都从这里取。</summary>
    public static IReadOnlyList<AlignOption> AlignChoices => AlignChoiceList;

    /// <summary>Clock / Date 的常用格式；属性面板的下拉只是快捷方式，输入框仍可自由填写。</summary>
    private static readonly string[] FormatPresetValues =
    [
        "HH:mm",
        "HH:mm:ss",
        "yyyy年M月d日 dddd",
        "M月d日",
        "dddd",
    ];

    private static readonly FontOption[] CommonFonts =
    [
        new(LockScreenComponentFactory.UiFont, "默认（微软雅黑 UI + Segoe UI）"),
        new("Microsoft YaHei UI", "微软雅黑 UI"),
        new("Microsoft YaHei", "微软雅黑"),
        new("Segoe UI", "Segoe UI"),
        new("SimSun", "宋体"),
        new("SimHei", "黑体"),
        new("KaiTi", "楷体"),
        new("FangSong", "仿宋"),
        new("DengXian", "等线"),
        new("Microsoft JhengHei", "微软正黑"),
    ];

    private static readonly ColorPreset[] CommonColors =
    [
        new(LockScreenComponentFactory.ForegroundColor, "Fg 主文字 #E7E9EC"),
        new(LockScreenComponentFactory.MutedColor, "Muted 次文字 #8B949E"),
        new(LockScreenComponentFactory.AccentColor, "Accent 强调 #5AA0FF"),
    ];

    /// <summary>背景常用的几个底色（遮罩底色 + 深靛 + 近黑），点一下就能换。</summary>
    private static readonly ColorPreset[] BackgroundColorPresetList =
    [
        new(LockScreenBackground.DefaultColor, "遮罩底色 #0B0D10"),
        new("#10151C", "深灰蓝 #10151C"),
        new("#1A0F24", "深紫 #1A0F24"),
        new("#000000", "纯黑 #000000"),
    ];

    private static readonly BackgroundModeOption[] BackgroundModeChoiceList =
    [
        new(BackgroundMode.None, "不画背景（遮罩底色）"),
        new(BackgroundMode.Color, "纯色"),
        new(BackgroundMode.Image, "静态图片"),
        new(BackgroundMode.WallpaperEngine, "Wallpaper Engine 动态壁纸（自抓帧）"),
        new(BackgroundMode.WallpaperEngineVideo, "Wallpaper Engine 视频壁纸（直接播放）"),
        new(BackgroundMode.Transparent, "透明（用系统的锁屏壁纸）"),
    ];

    /// <summary>
    /// Wallpaper Engine 视频壁纸的填充方式。顺序与 WPF <c>Stretch</c> 的枚举值一致，
    /// 第一项就是默认值（与加这个选项之前写死的 UniformToFill 相同）。
    /// </summary>
    private static readonly VideoStretchOption[] VideoStretchChoiceList =
    [
        new("UniformToFill", "铺满并裁切（默认）"),
        new("Uniform", "完整显示，留黑边"),
        new("Fill", "拉伸铺满（不保持比例）"),
        new("None", "原始尺寸居中"),
    ];

    private static readonly IReadOnlyDictionary<ComponentKind, string> KindLabels =
        new Dictionary<ComponentKind, string>
        {
            [ComponentKind.Brand] = "品牌字",
            [ComponentKind.Clock] = "时钟",
            [ComponentKind.Date] = "日期",
            [ComponentKind.Status] = "状态标题",
            [ComponentKind.Subtitle] = "状态说明",
            [ComponentKind.Hint] = "提示卡片",
            [ComponentKind.ModeLabel] = "锁屏形态小字",
            [ComponentKind.Text] = "静态文本",
            [ComponentKind.Background] = "背景",
        };

    private readonly LockScreenComponent _component;
    private readonly List<FontOption> _fontOptions;
    private readonly List<VideoAlignmentOptionViewModel> _videoAlignmentOptions;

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

        _fontOptions = [.. CommonFonts];
        if (!_fontOptions.Any(o => string.Equals(o.Value, _component.FontFamily, StringComparison.Ordinal)))
            _fontOptions.Insert(0, new FontOption(_component.FontFamily, _component.FontFamily + "（当前）"));

        _xText = FormatNumber(_component.X);
        _yText = FormatNumber(_component.Y);
        _widthText = FormatNumber(_component.Width);
        _heightText = FormatNumber(_component.Height);
        _fontSizeText = FormatNumber(_component.FontSize);
        _backgroundOpacityText = FormatNumber(_component.BackgroundOpacity);
        _backgroundBlurText = FormatNumber(_component.BackgroundBlur);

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
        SetVideoAlignmentCommand = new RelayCommand<string>(ApplyVideoAlignment);
        _videoAlignmentOptions = VideoAlignment.Presets
            .Select(preset => new VideoAlignmentOptionViewModel(preset, SetVideoAlignmentCommand))
            .ToList();
        SyncVideoAlignmentSelection();
    }

    /// <summary>模型字段被改动（拖拽 / 属性面板 / 命令）时触发，编辑器用它标记「有未保存修改」。</summary>
    public event EventHandler? ModelChanged;

    public LockScreenComponent Model => _component;

    public RelayCommand<string> SetColorCommand { get; }

    /// <summary>背景配色板（与 <see cref="SetColorCommand"/> 分开：背景色写的是 BackgroundColor）。</summary>
    public RelayCommand<string> SetBackgroundColorCommand { get; }

    /// <summary>「浏览…」：选一张本地图片填进 BackgroundImagePath。</summary>
    public RelayCommand BrowseBackgroundImageCommand { get; }

    /// <summary>「选择壁纸…」：打开 Wallpaper Engine 视频壁纸选择器，把视频路径填进 BackgroundWeVideoPath。</summary>
    public RelayCommand PickWallpaperEngineVideoCommand { get; }

    /// <summary>九宫格命令：参数形如 <c>Left,Top</c>，同时写横向与纵向两个字段。</summary>
    public RelayCommand<string> SetVideoAlignmentCommand { get; }

    // ---------------- 只读 / 分类 ----------------

    public ComponentKind Kind => _component.Kind;

    public string KindLabel => KindLabels.TryGetValue(Kind, out var label) ? label : Kind.ToString();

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
    /// 免得用户把 WE 的正方形 preview 缩略图当成视频比例。
    /// </summary>
    public string BackgroundVideoSizeText
    {
        get
        {
            if (string.IsNullOrEmpty(BackgroundWeVideoPath))
                return string.Empty;

            return Mp4VideoSize.TryRead(BackgroundWeVideoPath, out var width, out var height)
                ? "视频尺寸：" + VideoAspectRatio.ToLabel(width, height)
                : "视频尺寸：尺寸未知（webm / mkv 或文件头不可读，画布按画布比例预览）";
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

    // ---- 画面位置（九宫格）--------------------------------------------------
    // 只在 UniformToFill 下有意义：画面被等比放大到铺满画布，多出来的那条边会被裁掉，
    // 用户在这里选保留哪一块。其它填充方式的九宫格置灰（见 IsVideoAlignmentEnabled）。

    /// <summary>九宫格的九枚按钮（顺序与 Core 的 <see cref="VideoAlignment.Presets"/> 一致）。</summary>
    public IReadOnlyList<VideoAlignmentOptionViewModel> VideoAlignmentOptions => _videoAlignmentOptions;

    /// <summary>
    /// 横向「画面位置」：Left / Center / Right。读写都按 Core 的规则收敛（别名 / 大小写 / 数字都认），
    /// 认不出退回 Center，所以九宫格永远能高亮到一个格子。
    /// </summary>
    public string BackgroundVideoAlignX
    {
        get => _component.BackgroundVideoAlignX;
        set
        {
            var next = VideoAlignment.NormalizeX(value);
            if (string.Equals(_component.BackgroundVideoAlignX, next, StringComparison.Ordinal))
                return;

            _component.BackgroundVideoAlignX = next;
            OnPropertyChanged();
            OnPropertyChanged(nameof(VideoAlignmentLabel));
            SyncVideoAlignmentSelection();
            MarkChanged();
        }
    }

    /// <summary>纵向「画面位置」：Top / Center / Bottom。规则与 <see cref="BackgroundVideoAlignX"/> 相同。</summary>
    public string BackgroundVideoAlignY
    {
        get => _component.BackgroundVideoAlignY;
        set
        {
            var next = VideoAlignment.NormalizeY(value);
            if (string.Equals(_component.BackgroundVideoAlignY, next, StringComparison.Ordinal))
                return;

            _component.BackgroundVideoAlignY = next;
            OnPropertyChanged();
            OnPropertyChanged(nameof(VideoAlignmentLabel));
            SyncVideoAlignmentSelection();
            MarkChanged();
        }
    }

    /// <summary>
    /// 九宫格是否可点：只有「铺满并裁切」（UniformToFill）会真的裁掉画面的一部分。
    /// Uniform 完整显示、Fill 拉伸、None 原始尺寸，这三种下位置字段不参与渲染（见
    /// <see cref="VideoAlignment.EffectiveX"/>），所以置灰并给出提示。
    /// </summary>
    public bool IsVideoAlignmentEnabled => VideoAlignment.IsCropOnly(_component.BackgroundVideoStretch);

    /// <summary>当前选中组合的中文标签（「左上」/「居中」/…），属性面板做一句摘要。</summary>
    public string VideoAlignmentLabel =>
        VideoAlignment.LabelFor(_component.BackgroundVideoAlignX, _component.BackgroundVideoAlignY);

    /// <summary>九宫格下面的提示：可用时说明语义，置灰时说明为什么。</summary>
    public string VideoAlignmentHint => IsVideoAlignmentEnabled
        ? "只有「铺满并裁切」会裁掉画面的一部分：九宫格选保留哪一块，其余被裁；视频比例与画布一致时选哪个都一样。"
        : $"画面位置只在「铺满并裁切」下起作用。当前是「{VideoStretchLabel}」，画面不会被裁掉，所以九宫格已置灰。";

    private string VideoStretchLabel => LockScreenBackground.NormalizeVideoStretch(_component.BackgroundVideoStretch) switch
    {
        "Uniform" => "完整显示，留黑边",
        "Fill" => "拉伸铺满（不保持比例）",
        "None" => "原始尺寸居中",
        _ => "铺满并裁切",
    };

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
        BackgroundMode.Color => "背景 · 纯色 " + BackgroundColor,
        BackgroundMode.Image => "背景 · 图片" + (string.IsNullOrEmpty(BackgroundImagePath) ? "（未选）" : " · " + Path.GetFileName(BackgroundImagePath)),
        BackgroundMode.WallpaperEngine => "背景 · Wallpaper Engine",
        BackgroundMode.WallpaperEngineVideo => "背景 · WE 视频壁纸"
            + (string.IsNullOrEmpty(BackgroundWeVideoPath) ? "（未选）" : " · " + BackgroundWeVideoFileName),
        BackgroundMode.Transparent => "背景 · 透明",
        _ => "背景 · 未启用",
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
        OnPropertyChanged(nameof(BackgroundVideoAlignX));
        OnPropertyChanged(nameof(BackgroundVideoAlignY));
        OnPropertyChanged(nameof(VideoAlignmentLabel));
        OnPropertyChanged(nameof(IsVideoAlignmentEnabled));
        OnPropertyChanged(nameof(VideoAlignmentHint));
        SyncVideoAlignmentSelection();
        MarkChanged();
    }

    private void BrowseBackgroundImage()
    {
        var dialog = new Microsoft.Win32.OpenFileDialog
        {
            Title = "选择锁屏背景图片",
            Filter = "图片文件|*.png;*.jpg;*.jpeg;*.bmp;*.gif;*.webp|所有文件|*.*",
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

    /// <summary>九宫格点击：参数形如 "Left,Top"，两个值都按 Core 的规则收敛后写回模型。</summary>
    private void ApplyVideoAlignment(string? parameter)
    {
        if (string.IsNullOrWhiteSpace(parameter))
            return;

        var parts = parameter.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (parts.Length != 2)
            return;

        BackgroundVideoAlignX = parts[0];
        BackgroundVideoAlignY = parts[1];
    }

    /// <summary>把九宫格高亮同步到模型里的两个字段（属性面板一改、填充方式一变都刷新）。</summary>
    private void SyncVideoAlignmentSelection()
    {
        var x = VideoAlignment.NormalizeX(_component.BackgroundVideoAlignX);
        var y = VideoAlignment.NormalizeY(_component.BackgroundVideoAlignY);

        foreach (var option in _videoAlignmentOptions)
        {
            option.IsSelected = string.Equals(option.X, x, StringComparison.Ordinal)
                && string.Equals(option.Y, y, StringComparison.Ordinal);
        }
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
        ComponentKind.Date => FormatNow(_component.Format is { Length: > 0 } date ? date : "yyyy年M月d日 dddd", Zh),
        ComponentKind.Status => "主人不在",
        ComponentKind.Subtitle => "检测到人脸后自动恢复",
        ComponentKind.ModeLabel => "Topmost 遮罩",
        ComponentKind.Text => string.IsNullOrEmpty(_component.Text) ? "（空文本）" : _component.Text,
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
