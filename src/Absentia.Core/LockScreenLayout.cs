namespace Absentia.Core;

/// <summary>
/// 锁屏组件类型。渲染层只按 Kind 决定「内容从哪来」，坐标 / 字号 / 颜色全部由组件属性给出，
/// 所以加一种新元素不必改 XAML 结构，也便于后续做拖动编辑器。
/// 用枚举而不是字符串：settings.json 里写错会被 JsonStringEnumConverter 明确报出来。
/// </summary>
public enum ComponentKind
{
    /// <summary>品牌字（当前文案 ABSENTIA）。</summary>
    Brand,

    /// <summary>系统时间，格式取 <see cref="LockScreenComponent.Format"/>。</summary>
    Clock,

    /// <summary>日期，格式取 <see cref="LockScreenComponent.Format"/>。</summary>
    Date,

    /// <summary>状态标题（「主人不在」/「检测到主人」）。</summary>
    Status,

    /// <summary>状态标题下的说明行。</summary>
    Subtitle,

    /// <summary>提示卡片：HelpTitle + EscapeHint + Footnote 三行，一块圆角卡片。</summary>
    Hint,

    /// <summary>底部锁屏形态小字（Topmost 遮罩 / Winlogon overlay）。</summary>
    ModeLabel,

    /// <summary>静态文本，内容取 <see cref="LockScreenComponent.Text"/>。</summary>
    Text,
}

/// <summary>
/// 锁屏上的一个元素。坐标系是设计稿坐标系（见 <see cref="LockScreenLayout.CanvasWidth"/>），
/// 渲染时整体等比缩放到窗口，所以这里不关心实际屏幕分辨率。
/// </summary>
public sealed class LockScreenComponent
{
    /// <summary>稳定标识，编辑器用它定位元素（不要依赖它在集合里的下标）。</summary>
    public string Id { get; set; } = Guid.NewGuid().ToString("N");

    public ComponentKind Kind { get; set; }

    public double X { get; set; }

    public double Y { get; set; }

    /// <summary>文本盒宽度，同时决定 Align 的作用范围。</summary>
    public double Width { get; set; }

    public double Height { get; set; }

    public double FontSize { get; set; } = 32;

    public string FontFamily { get; set; } = "Segoe UI";

    /// <summary>#RRGGBB 或 #AARRGGBB。</summary>
    public string Color { get; set; } = "#E7E9EC";

    /// <summary>Clock / Date 用 .NET 格式字符串；为空时渲染层有兜底格式。</summary>
    public string? Format { get; set; }

    /// <summary>Text 的静态内容（其余 Kind 忽略）。</summary>
    public string? Text { get; set; }

    /// <summary>Left / Center / Right。用字符串是为了让 Core 不依赖 WPF 的 TextAlignment。</summary>
    public string Align { get; set; } = "Left";

    public bool Visible { get; set; } = true;
}

/// <summary>
/// 整块锁屏的组件布局。默认值精确复刻当前遮罩（靠左布局），
/// 见 <see cref="Default"/> 里的坐标来源说明。
/// </summary>
public sealed class LockScreenLayout
{
    /// <summary>设计稿宽度：按本机主屏物理分辨率取，渲染时整体缩放。</summary>
    public double CanvasWidth { get; set; } = 3413;

    public double CanvasHeight { get; set; } = 1440;

    public List<LockScreenComponent> Components { get; set; } = new();

    /// <summary>
    /// 当前遮罩的等值布局。坐标来源：
    /// <list type="bullet">
    /// <item><c>cp/cp-test/Overlay.cpp</c> 里 TextOut 的绝对坐标（品牌 64,56；时间 64px 120；日期 66,196；状态 250；副标题 292）</item>
    /// <item><c>src/Absentia.App/OverlayWindow.xaml</c> 里的字号与颜色 token（UiFont / Fg / Muted / FontSizeBody）</item>
    /// </list>
    /// 提示卡片按原 StackPanel 的间距推算：副标题行底 292+28，+32 间距 → 344；
    /// 卡片宽取原来的内容宽度（约 384），底部模式小字等价于原 Margin 底 40 → 1380。
    /// </summary>
    public static LockScreenLayout Default()
    {
        const double left = 64;
        const string uiFont = "Microsoft YaHei UI, Segoe UI";
        const string fg = "#E7E9EC";
        const string muted = "#8B949E";

        return new LockScreenLayout
        {
            CanvasWidth = 3413,
            CanvasHeight = 1440,
            Components =
            {
                new LockScreenComponent
                {
                    Kind = ComponentKind.Brand, X = left, Y = 528, Width = 320, Height = 26,
                    FontSize = 11.5, FontFamily = uiFont, Color = muted,
                },
                new LockScreenComponent
                {
                    Kind = ComponentKind.Clock, X = left, Y = 592, Width = 400, Height = 92,
                    FontSize = 64, FontFamily = uiFont, Color = fg, Format = "HH:mm",
                },
                new LockScreenComponent
                {
                    Kind = ComponentKind.Date, X = 66, Y = 668, Width = 560, Height = 28,
                    FontSize = 13, FontFamily = uiFont, Color = muted, Format = "yyyy年M月d日 dddd",
                },
                new LockScreenComponent
                {
                    Kind = ComponentKind.Status, X = left, Y = 722, Width = 720, Height = 56,
                    FontSize = 34, FontFamily = uiFont, Color = fg,
                },
                new LockScreenComponent
                {
                    Kind = ComponentKind.Subtitle, X = 65, Y = 764, Width = 720, Height = 28,
                    FontSize = 13, FontFamily = uiFont, Color = muted,
                },
                new LockScreenComponent
                {
                    Kind = ComponentKind.Hint, X = left, Y = 816, Width = 384, Height = 96,
                    FontSize = 11.5, FontFamily = uiFont, Color = muted,
                },
                new LockScreenComponent
                {
                    Kind = ComponentKind.ModeLabel, X = left, Y = 1380, Width = 480, Height = 26,
                    FontSize = 11.5, FontFamily = uiFont, Color = muted,
                },
            },
        };
    }
}
