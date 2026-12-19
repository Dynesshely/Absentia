using System.Text.Json.Serialization;

using Absentia.Core.Localization;

namespace Absentia.Core;

/// <summary>
/// 背景组件画什么。写成枚举而不是字符串是为了让 settings.json 里写错时能被明确报出来；
/// 反序列化由 <see cref="BackgroundModeJsonConverter"/> 处理，未知值退回 <see cref="None"/>
/// （旧配置 / 手写配置都不会让整份 settings.json 解析失败）。
/// </summary>
public enum BackgroundMode
{
    /// <summary>不画背景（默认值，旧配置即如此）。</summary>
    None = 0,

    /// <summary>纯色，取 <see cref="LockScreenComponent.BackgroundColor"/>。</summary>
    Color = 1,

    /// <summary>静态图片，取 <see cref="LockScreenComponent.BackgroundImagePath"/>。</summary>
    Image = 2,

    /// <summary>Wallpaper Engine 动态壁纸：WPF 用 Windows.Graphics.Capture 抓渲染窗口（见 WallpaperCaptureService）。</summary>
    WallpaperEngine = 3,

    /// <summary>
    /// 透明：一个像素都不画，整层透出下层画面。锁屏 overlay 会因此切换到 per-pixel alpha
    /// 的分层窗口（WS_EX_LAYERED + UpdateLayeredWindow），让 LogonUI 上 Wallpaper Engine
    /// 自己画的动态壁纸原样透上来，我们只保留时钟 / 状态 / 提示卡片这些信息组件。
    /// </summary>
    Transparent = 4,

    /// <summary>
    /// Wallpaper Engine 的「视频类型」壁纸：直接由 WPF 的 MediaElement 播放 mp4
    /// （路径取 <see cref="LockScreenComponent.BackgroundWeVideoPath"/>）。
    /// <para>
    /// 跟 <see cref="WallpaperEngine"/>（抓 WE 渲染窗口的实时画面）的区别：不依赖
    /// Windows.Graphics.Capture，因此锁屏 / 安全桌面阶段不会因为「抓不到桌面」而停摆；
    /// 但只对 <c>project.json</c> 里 <c>type = "video"</c> 的壁纸有效，Scene 类型复现不了
    /// （见 <see cref="WallpaperEngineVideoScanner"/>）。
    /// </para>
    /// </summary>
    WallpaperEngineVideo = 5,
}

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

    /// <summary>
    /// 锁屏背景（整块画布）。它不参与组件列表的 z-order：渲染层始终把它铺在所有组件之下，
    /// 位置 / 尺寸对背景没有意义（铺满画布），坐标字段只用来在编辑器画布上放一个可点中的标记。
    /// 具体画什么由 <see cref="LockScreenComponent.BackgroundMode"/> 决定。
    /// </summary>
    Background,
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

    /// <summary>Left / Center / Right / Justify（两端对齐）。用字符串是为了让 Core 不依赖 WPF 的 TextAlignment。</summary>
    public string Align { get; set; } = "Left";

    /// <summary>文字是否加粗（对所有文字类组件生效；旧配置缺失=false）。</summary>
    public bool Bold { get; set; }

    /// <summary>文字是否倾斜（旧配置缺失=false）。</summary>
    public bool Italic { get; set; }

    /// <summary>文字是否带下划线（旧配置缺失=false）。</summary>
    public bool Underline { get; set; }

    public bool Visible { get; set; } = true;

    // ---- Background 专用字段 -------------------------------------------------
    // 只有 Kind == Background 时使用，其余 Kind 忽略。
    // 默认值就是「不画背景」：旧 settings.json 没有这些字段，反序列化后保持默认，
    // 所以旧配置的行为与加背景功能之前完全一致（见 LockScreenBackground）。

    /// <summary>背景来源：none / color / image / wallpaperEngine（见 <see cref="BackgroundMode"/>）。</summary>
    public BackgroundMode BackgroundMode { get; set; } = BackgroundMode.None;

    /// <summary>image 模式的图片路径（png / jpg / bmp）。为空或文件不存在时渲染层退回纯色。</summary>
    public string? BackgroundImagePath { get; set; }

    /// <summary>
    /// wallpaperEngineVideo 模式的视频文件绝对路径（一般是 <c>...\431960\&lt;id&gt;\*.mp4</c>）。
    /// 由编辑器的「选择壁纸…」对话框写入（扫描结果见 <see cref="WallpaperEngineVideoScanner"/>）；
    /// 为空或文件不存在时渲染层退回纯色。
    /// </summary>
    public string? BackgroundWeVideoPath { get; set; }

    private string _backgroundVideoStretch = LockScreenBackground.DefaultVideoStretch;

    /// <summary>
    /// wallpaperEngineVideo 模式的填充方式，取 WPF <c>System.Windows.Media.Stretch</c> 的枚举名：
    /// <c>UniformToFill</c>（默认，等比铺满并裁切）/ <c>Uniform</c>（完整显示留黑边）/
    /// <c>Fill</c>（拉伸铺满，不保持比例）/ <c>None</c>（原始尺寸居中）。
    /// <para>
    /// 存字符串而不是 WPF 枚举有两个原因：Core 不依赖 WPF；C++ overlay 与手写 settings.json
    /// 都能直接读写。反序列化走 <see cref="VideoStretchJsonConverter"/> 的宽松解析，
    /// 别名 / 大小写 / 数字 0~3 都认，认不出的值退回 <see cref="LockScreenBackground.DefaultVideoStretch"/>。
    /// 属性 setter 也做同样的收敛，程序里写错的值不会流进渲染层。
    /// </para>
    /// </summary>
    [JsonConverter(typeof(VideoStretchJsonConverter))]
    public string BackgroundVideoStretch
    {
        get => _backgroundVideoStretch;
        set => _backgroundVideoStretch = LockScreenBackground.NormalizeVideoStretch(value);
    }

    private string _backgroundVideoAlignX = VideoAlignment.DefaultX;
    private string _backgroundVideoAlignY = VideoAlignment.DefaultY;

    /// <summary>
    /// wallpaperEngineVideo 模式的「画面位置」横向**兼容字段**：<c>Left</c> / <c>Center</c>（默认）/ <c>Right</c>。
    /// <para>
    /// 加连续 offset（<see cref="BackgroundVideoOffsetX"/>）之前，这是唯一的位置字段，由九宫格写入。
    /// 现在渲染层只认 offset，这个字段保留的目的只有一个：**别让老配置失效**——
    /// 老 settings.json 里只有 align、没有 offset，读取时按 Left=0 / Center=0.5 / Right=1 换算成 offset；
    /// 保存时两个都写，旧读者看到的是最接近的那一档（见 <see cref="VideoOffset"/>）。
    /// </para>
    /// <para>
    /// 反向同步：写 <see cref="BackgroundVideoOffsetX"/> 时会把最接近的一档写回这里（<see cref="VideoOffset.ToAlignX"/>）；
    /// 而写这里（老代码 / 手改配置）只在 offset 从未被显式设置过时才影响 offset —— 一旦用户拖过白框，
    /// offset 就是唯一事实来源，align 只是一个跟随的影子，不会把用户拖好的位置改回去。
    /// </para>
    /// <para>
    /// 存字符串而不是 WPF 枚举：Core 不依赖 WPF；C++ overlay 与手写 settings.json 也能直接读写。
    /// 反序列化走 <see cref="VideoAlignXJsonConverter"/> 的宽松解析（别名 / 大小写 / 数字 0~2 都认），
    /// 认不出的值退回 <see cref="VideoAlignment.DefaultX"/>；属性 setter 也做同样的收敛。
    /// </para>
    /// </summary>
    [JsonConverter(typeof(VideoAlignXJsonConverter))]
    public string BackgroundVideoAlignX
    {
        get => _backgroundVideoAlignX;
        set => _backgroundVideoAlignX = VideoAlignment.NormalizeX(value);
    }

    /// <summary>
    /// wallpaperEngineVideo 模式的「画面位置」纵向**兼容字段**：<c>Top</c> / <c>Center</c>（默认）/ <c>Bottom</c>。
    /// 规则与 <see cref="BackgroundVideoAlignX"/> 相同（Top = 0 / Center = 0.5 / Bottom = 1），
    /// 走 <see cref="VideoAlignYJsonConverter"/> 的宽松解析。
    /// </summary>
    [JsonConverter(typeof(VideoAlignYJsonConverter))]
    public string BackgroundVideoAlignY
    {
        get => _backgroundVideoAlignY;
        set => _backgroundVideoAlignY = VideoAlignment.NormalizeY(value);
    }

    private double? _backgroundVideoOffsetX;
    private double? _backgroundVideoOffsetY;

    /// <summary>
    /// wallpaperEngineVideo 模式的「画面位置」横向，连续值 0.0~1.0（默认 0.5 = 居中）。
    /// <para>
    /// 语义：<see cref="VideoOffset"/> 描述「可见窗口在溢出画面中的相对位置」——
    /// 0 = 画面左边缘贴容器左边（露出画面左侧），1 = 右边缘贴右边，0.5 居中。
    /// 只对 <c>UniformToFill</c> 有意义：其它填充方式不会溢出，渲染层按居中处理
    /// （见 <see cref="VideoPlacement"/>）。
    /// </para>
    /// <para>
    /// 兼容：老配置里只有 <see cref="BackgroundVideoAlignX"/> 时，这里按
    /// Left = 0 / Center = 0.5 / Right = 1 换算（读数时才算，字段保持「未显式设置」）。
    /// 写这里时会把最接近的一档同步回 <see cref="BackgroundVideoAlignX"/>，保存出来的
    /// settings.json 同时带 offset 与 align，新旧读者都读得懂。
    /// </para>
    /// </summary>
    [JsonConverter(typeof(VideoOffsetJsonConverter))]
    public double BackgroundVideoOffsetX
    {
        get => _backgroundVideoOffsetX ?? VideoOffset.FromAlignX(_backgroundVideoAlignX);
        set
        {
            var next = VideoOffset.Clamp(value);
            _backgroundVideoOffsetX = next;
            _backgroundVideoAlignX = VideoOffset.ToAlignX(next);
        }
    }

    /// <summary>
    /// wallpaperEngineVideo 模式的「画面位置」纵向，连续值 0.0~1.0（默认 0.5 = 居中）。
    /// 0 = 露出画面顶部（裁掉底部），1 = 露出底部，0.5 居中；兼容规则同
    /// <see cref="BackgroundVideoOffsetX"/>（Top = 0 / Center = 0.5 / Bottom = 1）。
    /// </summary>
    [JsonConverter(typeof(VideoOffsetJsonConverter))]
    public double BackgroundVideoOffsetY
    {
        get => _backgroundVideoOffsetY ?? VideoOffset.FromAlignY(_backgroundVideoAlignY);
        set
        {
            var next = VideoOffset.Clamp(value);
            _backgroundVideoOffsetY = next;
            _backgroundVideoAlignY = VideoOffset.ToAlignY(next);
        }
    }

    /// <summary>color 模式（以及 image 加载失败时的兜底）的纯色，#RRGGBB 或 #AARRGGBB。</summary>
    public string? BackgroundColor { get; set; } = LockScreenBackground.DefaultColor;

    /// <summary>背景整体不透明度，0~1。</summary>
    public double BackgroundOpacity { get; set; } = 1.0;

    /// <summary>背景模糊半径（设计稿像素，0 = 不模糊）。目前只有 WPF 渲染层实现了模糊。</summary>
    public double BackgroundBlur { get; set; }
}

/// <summary>
/// 整块锁屏的组件布局。默认值精确复刻当前遮罩（靠左布局），
/// 见 <see cref="Default"/> 里的坐标来源说明。
/// </summary>
public sealed class LockScreenLayout
{
    /// <summary>默认设计稿宽度（旧版硬编码的 3413×1440 基准；无法读取显示器时兜底，也作为按比例换算的基准）。</summary>
    public const double BaseCanvasWidth = 3413;

    /// <summary>默认设计稿高度（见 <see cref="BaseCanvasWidth"/>）。</summary>
    public const double BaseCanvasHeight = 1440;

    /// <summary>
    /// 设计稿宽度。启动 / 打开设置时通过 <see cref="FitCanvasTo"/> 对齐当前主屏的物理像素分辨率
    /// （例如 5120×2160）；渲染时由 Viewbox 整体缩放到实际窗口，1 设计像素 = 1 物理像素。
    /// </summary>
    public double CanvasWidth { get; set; } = BaseCanvasWidth;

    /// <summary>设计稿高度（同 <see cref="CanvasWidth"/>，主屏物理像素）。</summary>
    public double CanvasHeight { get; set; } = BaseCanvasHeight;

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
            CanvasWidth = BaseCanvasWidth,
            CanvasHeight = BaseCanvasHeight,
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
                    FontSize = 13, FontFamily = uiFont, Color = muted, Format = CoreLoc.Get("format.date.long", "yyyy年M月d日 dddd"),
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

    /// <summary>
    /// 把画布切换成新的设计尺寸（通常为主屏物理分辨率）：所有组件的 X/Y、宽高、字号与背景模糊按比例缩放，
    /// 保持它在真实屏幕上的观感与旧画布一致（等价于旧的 Viewbox 拉伸）。尺寸没变返回 false；
    /// 非法尺寸 / 非有限值不做任何事并返回 false。
    /// </summary>
    public bool FitCanvasTo(double width, double height)
    {
        if (!double.IsFinite(width) || !double.IsFinite(height) || width < 1 || height < 1)
            return false;

        if (Math.Abs(width - CanvasWidth) < 0.001 && Math.Abs(height - CanvasHeight) < 0.001)
            return false;

        if (CanvasWidth <= 0 || CanvasHeight <= 0)
        {
            CanvasWidth = width;
            CanvasHeight = height;
            return true;
        }

        var sx = width / CanvasWidth;
        var sy = height / CanvasHeight;

        foreach (var c in Components)
        {
            c.X = Scale(c.X, sx);
            c.Y = Scale(c.Y, sy);
            c.Width = Scale(c.Width, sx);
            c.Height = Scale(c.Height, sy);
            c.FontSize = Scale(c.FontSize, sy);
            if (c.Kind == ComponentKind.Background)
                c.BackgroundBlur = Scale(c.BackgroundBlur, sx);
        }

        CanvasWidth = width;
        CanvasHeight = height;
        return true;

        static double Scale(double value, double factor)
            => Math.Round(value * factor, 2, MidpointRounding.AwayFromZero);
    }

    /// <summary>以 <see cref="Default()"/> 的 3413×1440 为基准，直接得到按目标尺寸缩放后的默认布局。</summary>
    public static LockScreenLayout Default(double canvasWidth, double canvasHeight)
    {
        var layout = Default();
        layout.FitCanvasTo(canvasWidth, canvasHeight);
        return layout;
    }
}
