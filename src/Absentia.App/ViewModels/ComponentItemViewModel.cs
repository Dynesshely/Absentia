using System.Globalization;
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
        };

    private readonly LockScreenComponent _component;
    private readonly List<FontOption> _fontOptions;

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

        SetColorCommand = new RelayCommand<string>(value =>
        {
            if (!string.IsNullOrWhiteSpace(value))
                Color = value;
        });
    }

    /// <summary>模型字段被改动（拖拽 / 属性面板 / 命令）时触发，编辑器用它标记「有未保存修改」。</summary>
    public event EventHandler? ModelChanged;

    public LockScreenComponent Model => _component;

    public RelayCommand<string> SetColorCommand { get; }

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
