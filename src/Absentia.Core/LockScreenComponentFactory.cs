using Absentia.Core.Localization;

namespace Absentia.Core;

/// <summary>
/// 组件的「新建默认值」与「复制」。编辑器的「添加组件」「重置为默认布局」以及打开设置时的
/// 布局快照都走这里，保证新加元素的外观与 <see cref="LockScreenLayout.Default"/> 里的同类元素一致。
/// 放在 Core 而不是 ViewModel 里，是因为这些是纯数据规则，可以由单测覆盖；
/// ViewModel 只负责选中态、坐标换算和命令。
/// </summary>
/// <remarks>
/// 字体与颜色沿用默认布局 / <c>Styles/Controls.xaml</c> 的 token：
/// <c>UiFont = "Microsoft YaHei UI, Segoe UI"</c>、<c>Fg = #E7E9EC</c>、<c>Muted = #8B949E</c>、
/// <c>Accent = #5AA0FF</c>。
/// </remarks>
public static class LockScreenComponentFactory
{
    /// <summary>与 <c>Controls.xaml</c> 的 UiFont token 一致。</summary>
    public const string UiFont = "Microsoft YaHei UI, Segoe UI";

    /// <summary>与 <c>Controls.xaml</c> 的 Fg token 一致。</summary>
    public const string ForegroundColor = "#E7E9EC";

    /// <summary>与 <c>Controls.xaml</c> 的 Muted token 一致。</summary>
    public const string MutedColor = "#8B949E";

    /// <summary>与 <c>Controls.xaml</c> 的 Accent token 一致。</summary>
    public const string AccentColor = "#5AA0FF";

    /// <summary>新建一个某种 Kind 的组件，尺寸 / 字号取该类元素在默认布局里的值。</summary>
    public static LockScreenComponent CreateDefault(ComponentKind kind) => kind switch
    {
        ComponentKind.Brand => new LockScreenComponent
        {
            Kind = kind, Width = 320, Height = 26, FontSize = 11.5, Color = MutedColor,
        },
        ComponentKind.Clock => new LockScreenComponent
        {
            Kind = kind, Width = 400, Height = 92, FontSize = 64, Color = ForegroundColor, Format = "HH:mm",
        },
        ComponentKind.Date => new LockScreenComponent
        {
            Kind = kind, Width = 560, Height = 28, FontSize = 13, Color = MutedColor, Format = CoreLoc.Get("format.date.long", "yyyy年M月d日 dddd"),
        },
        ComponentKind.Status => new LockScreenComponent
        {
            Kind = kind, Width = 720, Height = 56, FontSize = 34, Color = ForegroundColor,
        },
        ComponentKind.Subtitle => new LockScreenComponent
        {
            Kind = kind, Width = 720, Height = 28, FontSize = 13, Color = MutedColor,
        },
        ComponentKind.Hint => new LockScreenComponent
        {
            Kind = kind, Width = 384, Height = 96, FontSize = 11.5, Color = MutedColor,
        },
        ComponentKind.ModeLabel => new LockScreenComponent
        {
            Kind = kind, Width = 480, Height = 26, FontSize = 11.5, Color = MutedColor,
        },
        ComponentKind.Text => new LockScreenComponent
        {
            Kind = kind, Width = 400, Height = 48, FontSize = 24, Color = ForegroundColor, Text = CoreLoc.Get("editor.text.sample", "示例文本"),
        },
        // 背景铺满画布，坐标与宽高只用来在编辑器画布上放一个可点中的标记
        ComponentKind.Background => new LockScreenComponent
        {
            Kind = kind, X = 24, Y = 24, Width = 220, Height = 30, FontSize = 11.5, Color = MutedColor,
            BackgroundMode = BackgroundMode.Color,
            BackgroundColor = LockScreenBackground.DefaultColor,
            BackgroundOpacity = 1.0,
        },
        _ => new LockScreenComponent { Kind = kind, Width = 320, Height = 40, FontSize = 16 },
    };

    /// <summary>
    /// 逐字段复制（含 Id，保证「另存快照」后仍能按 Id 对应回原组件）。
    /// 编辑器打开时复制一份，取消设置窗口不会改到 <see cref="Settings.LockScreen"/> 里的实例。
    /// </summary>
    public static LockScreenComponent Clone(LockScreenComponent source)
    {
        ArgumentNullException.ThrowIfNull(source);

        return new LockScreenComponent
        {
            Id = source.Id,
            Kind = source.Kind,
            X = source.X,
            Y = source.Y,
            Width = source.Width,
            Height = source.Height,
            FontSize = source.FontSize,
            FontFamily = source.FontFamily,
            Color = source.Color,
            Format = source.Format,
            Text = source.Text,
            Align = source.Align,
            Bold = source.Bold,
            Italic = source.Italic,
            Underline = source.Underline,
            Visible = source.Visible,
            BackgroundMode = source.BackgroundMode,
            BackgroundImagePath = source.BackgroundImagePath,
            BackgroundWeVideoPath = source.BackgroundWeVideoPath,
            BackgroundVideoStretch = source.BackgroundVideoStretch,
            BackgroundVideoAlignX = source.BackgroundVideoAlignX,
            BackgroundVideoAlignY = source.BackgroundVideoAlignY,
            // offset 必须在 align 之后写：赋值会把最接近的一档同步回 align，
            // 于是在 Clone 里 align 与 offset 也是一致的（老配置的 align-only 值被保留成同一档）。
            BackgroundVideoOffsetX = source.BackgroundVideoOffsetX,
            BackgroundVideoOffsetY = source.BackgroundVideoOffsetY,
            BackgroundColor = source.BackgroundColor,
            BackgroundOpacity = source.BackgroundOpacity,
            BackgroundBlur = source.BackgroundBlur,
        };
    }
}
