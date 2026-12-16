using System.Text.Json;
using System.Text.Json.Serialization;

using Absentia.Core.Localization;

namespace Absentia.Core;

/// <summary>
/// 背景组件的纯数据规则：取哪一个组件、能不能画、颜色 / 不透明度 / 模糊怎么夹取、图片能不能用。
/// 放在 Core 是为了让这些判断可以被单测覆盖；WPF 渲染层与 C++ overlay 只做「怎么画」。
/// </summary>
/// <remarks>
/// 设计约束：背景永远在最底层，不参与 <see cref="LockScreenLayout.Components"/> 的 z-order。
/// 因此渲染层必须把它从组件列表里挑出来单独画，而不是当成普通组件按顺序画。
/// </remarks>
public static class LockScreenBackground
{
    /// <summary>与遮罩底色 <c>OverlayBg</c>（#0B0D10）一致，避免默认值看起来像「换了个颜色」。</summary>
    public const string DefaultColor = "#0B0D10";

    /// <summary>模糊半径上限（设计稿像素）。再大既不实用，也会让 WPF 的 BlurEffect 明显掉帧。</summary>
    public const double MaxBlur = 64;

    /// <summary>WPF 与 C++ 都认的图片扩展名（不含点，小写）。</summary>
    public static readonly IReadOnlyList<string> SupportedImageExtensions =
        new[] { "png", "jpg", "jpeg", "bmp", "gif", "webp" };

    /// <summary>
    /// 「Wallpaper Engine 视频壁纸」认的视频扩展名（不含点，小写）。
    /// 装不装得了解码器是运行时的事（WPF 的 MediaElement 走系统 WMF）；这里只挡住
    /// 明显不是视频的路径（用户手改成 .txt 之类），真正的解码失败由 MediaElement 的
    /// MediaFailed 兜底退回纯色。
    /// </summary>
    public static readonly IReadOnlyList<string> SupportedVideoExtensions =
        new[] { "mp4", "m4v", "mov", "wmv", "avi", "webm" };

    /// <summary>
    /// 取布局里的背景组件：第一个可见的 <see cref="ComponentKind.Background"/>。
    /// 同时存在多个时只认第一个（渲染层只有一层背景，多出来的在编辑器里仍然可以选中 / 删除）。
    /// </summary>
    public static LockScreenComponent? Find(LockScreenLayout? layout)
    {
        if (layout?.Components is null)
            return null;

        foreach (var component in layout.Components)
        {
            if (component is not null && component.Kind == ComponentKind.Background && component.Visible)
                return component;
        }

        return null;
    }

    /// <summary>这个组件当前会不会真的画出东西（mode 不是 none，且组件可见）。</summary>
    public static bool IsRenderable(LockScreenComponent? component) =>
        component is { Kind: ComponentKind.Background, Visible: true }
        && component.BackgroundMode != BackgroundMode.None;

    /// <summary>
    /// 图片模式下实际可用的文件路径：扩展名受支持且文件存在；否则返回 null，调用方退回纯色。
    /// </summary>
    public static string? ResolveImagePath(LockScreenComponent? component)
    {
        if (component is null)
            return null;

        var path = component.BackgroundImagePath?.Trim();
        if (string.IsNullOrEmpty(path))
            return null;

        if (!HasSupportedImageExtension(path))
            return null;

        try
        {
            return File.Exists(path) ? path : null;
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            // 非法路径（含 * ? 等）不该让渲染层崩掉
            return null;
        }
    }

    /// <summary>扩展名是否受支持（大小写不敏感，不检查文件是否存在）。</summary>
    public static bool HasSupportedImageExtension(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
            return false;

        var extension = Path.GetExtension(path.Trim()).TrimStart('.').ToLowerInvariant();
        return extension.Length > 0 && SupportedImageExtensions.Contains(extension);
    }

    /// <summary>视频扩展名是否受支持（大小写不敏感，不检查文件是否存在）。</summary>
    public static bool HasSupportedVideoExtension(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
            return false;

        var extension = Path.GetExtension(path.Trim()).TrimStart('.').ToLowerInvariant();
        return extension.Length > 0 && SupportedVideoExtensions.Contains(extension);
    }

    /// <summary>
    /// wallpaperEngineVideo 模式下实际可用的视频路径：扩展名受支持且文件存在；否则返回 null，
    /// 调用方（WPF 遮罩 / 编辑器画布）退回纯色并写日志。
    /// </summary>
    public static string? ResolveVideoPath(LockScreenComponent? component)
    {
        if (component is null)
            return null;

        var path = component.BackgroundWeVideoPath?.Trim();
        if (string.IsNullOrEmpty(path))
            return null;

        if (!HasSupportedVideoExtension(path))
            return null;

        try
        {
            return File.Exists(path) ? path : null;
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return null;
        }
    }

    /// <summary>
    /// 视频壁纸的 WE 预览图（preview.gif / preview.jpg）。**只作为抓不到真实帧时的退路**：
    /// 它是正方形缩略图（本机实测 800×800），看着像视频画面但比例是错的，
    /// 正常路径应该用 <c>VideoFrameExtractor</c> 抓出来的 <c>frame.jpg</c>。
    /// 视频路径不可用或同级没有预览图时返回 null。
    /// </summary>
    public static string? ResolveVideoPreviewPath(LockScreenComponent? component)
    {
        var videoPath = ResolveVideoPath(component);
        return videoPath is null ? null : FindPreviewFile(videoPath);
    }

    /// <summary>
    /// 在视频所在目录里按 <see cref="WallpaperEngineVideoScanner.PreviewFileNames"/> 找 WE 的预览图。
    /// 只做路径探测，不要求视频存在（抓帧失败的退路要用它）。
    /// </summary>
    public static string? FindPreviewFile(string? videoPath)
    {
        if (string.IsNullOrWhiteSpace(videoPath))
            return null;

        string? directory;
        try
        {
            directory = Path.GetDirectoryName(videoPath.Trim());
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return null;
        }

        if (string.IsNullOrEmpty(directory))
            return null;

        foreach (var name in WallpaperEngineVideoScanner.PreviewFileNames)
        {
            try
            {
                var candidate = Path.Combine(directory, name);
                if (File.Exists(candidate))
                    return candidate;
            }
            catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
            {
                return null;
            }
        }

        return null;
    }

    /// <summary>
    /// 这个背景是不是「Wallpaper Engine 视频壁纸」且会真的画东西。
    /// 遮罩窗口据此决定要不要切成非分层窗口（MediaElement 的视频面在 AllowsTransparency
    /// 窗口里不会被合成，见 docs/LOCKSCREEN-BACKGROUND.md）。
    /// </summary>
    public static bool UsesVideoWallpaper(LockScreenComponent? component) =>
        component is { Kind: ComponentKind.Background, Visible: true }
        && component.BackgroundMode == BackgroundMode.WallpaperEngineVideo;

    // ---- 视频壁纸的填充方式 -------------------------------------------------
    // 用字符串而不是 WPF 的 System.Windows.Media.Stretch：Core 不依赖 WPF，
    // C++ overlay 与手写 settings.json 也能直接读。规范写法就是 WPF 枚举名，
    // 数值顺序与之相同（None=0 / Fill=1 / Uniform=2 / UniformToFill=3）。

    /// <summary>
    /// 视频壁纸的默认填充方式。必须与改动前 MediaElement 写死的 <c>Stretch=UniformToFill</c> 一致，
    /// 旧配置没有这个字段时行为不变。
    /// </summary>
    public const string DefaultVideoStretch = "UniformToFill";

    /// <summary>四种填充方式的规范写法，下标等于 WPF <c>Stretch</c> 的枚举值。</summary>
    public static readonly IReadOnlyList<string> VideoStretches = new[] { "None", "Fill", "Uniform", "UniformToFill" };

    /// <summary>
    /// 宽松解析视频壁纸的填充方式：大小写 / 下划线 / 连字符 / 数字（0=None, 1=Fill, 2=Uniform,
    /// 3=UniformToFill）都认；空值与识别不出的值退回 <see cref="DefaultVideoStretch"/>，
    /// 绝不抛异常 —— 手写坏一个值不该让整份 settings.json 回到默认。
    /// </summary>
    public static string NormalizeVideoStretch(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
            return DefaultVideoStretch;

        var trimmed = value.Trim();

        // 数字（枚举值）也认：与 WPF Stretch 保持一致，越界（含负号）按默认。
        // 必须在剥掉分隔符之前判断，否则 "-1" 会被当成 "1"（Fill）。
        if (int.TryParse(trimmed, out var number))
            return number >= 0 && number < VideoStretches.Count ? VideoStretches[number] : DefaultVideoStretch;

        var normalized = trimmed
            .Replace("_", string.Empty)
            .Replace("-", string.Empty)
            .Replace(" ", string.Empty)
            .ToLowerInvariant();

        return normalized switch
        {
            "uniformtofill" => "UniformToFill",
            "uniform" => "Uniform",
            "fill" => "Fill",
            "none" => "None",
            _ => DefaultVideoStretch,
        };
    }

    /// <summary>把 #RRGGBB / #AARRGGBB / RRGGBB 规范成 # 开头；不合法时退回 <see cref="DefaultColor"/>。</summary>
    public static string NormalizeColor(string? value)
    {
        var text = value?.Trim() ?? string.Empty;
        if (text.Length == 0)
            return DefaultColor;

        if (!text.StartsWith('#'))
            text = "#" + text;

        var digits = text.AsSpan(1);
        if (digits.Length is not (3 or 4 or 6 or 8))
            return DefaultColor;

        foreach (var ch in digits)
        {
            if (!Uri.IsHexDigit(ch))
                return DefaultColor;
        }

        return text.ToUpperInvariant();
    }

    /// <summary>不透明度夹到 0~1；NaN / 无穷退回 1。</summary>
    public static double ClampOpacity(double value)
    {
        if (double.IsNaN(value) || double.IsInfinity(value))
            return 1.0;

        return Math.Clamp(value, 0.0, 1.0);
    }

    /// <summary>模糊半径夹到 0~<see cref="MaxBlur"/>；NaN / 负值 / 无穷退回 0。</summary>
    public static double ClampBlur(double value)
    {
        if (double.IsNaN(value) || double.IsInfinity(value) || value <= 0)
            return 0.0;

        return Math.Clamp(value, 0.0, MaxBlur);
    }

    /// <summary>
    /// 描述当前背景会给用户看到什么（状态行 / 日志 / 编辑器提示共用同一句话，
    /// 免得三处各写一遍文案后互相矛盾）。
    /// </summary>
    public static string Describe(LockScreenComponent? component)
    {
        if (component is null || component.Kind != ComponentKind.Background)
            return CoreLoc.Get("background.describe.noComponent", "没有背景组件");

        return component.BackgroundMode switch
        {
            BackgroundMode.None => CoreLoc.Get("background.describe.none", "不画背景"),
            BackgroundMode.Color => CoreLoc.Get("background.describe.colorPrefix", "纯色 ") + NormalizeColor(component.BackgroundColor),
            BackgroundMode.Image => ResolveImagePath(component) is { } path
                ? CoreLoc.Get("background.describe.imagePrefix", "图片 ") + Path.GetFileName(path)
                : CoreLoc.Get("background.describe.imageUnavailable", "图片（路径不可用，退回纯色）"),
            BackgroundMode.WallpaperEngine => CoreLoc.Get("background.describe.wallpaperEngine", "Wallpaper Engine 动态壁纸"),
            BackgroundMode.WallpaperEngineVideo => ResolveVideoPath(component) is { } video
                ? CoreLoc.Get("background.describe.videoPrefix", "Wallpaper Engine 视频壁纸 ") + Path.GetFileName(video)
                : CoreLoc.Get("background.describe.videoUnavailable", "Wallpaper Engine 视频壁纸（路径不可用，退回纯色）"),
            BackgroundMode.Transparent => CoreLoc.Get("background.describe.transparent", "透明（透出系统锁屏壁纸 / Wallpaper Engine）"),
            _ => CoreLoc.Get("background.describe.none", "不画背景"),
        };
    }
}

/// <summary>
/// <see cref="BackgroundMode"/> 的 JSON 读写：写成 <c>none</c> / <c>color</c> / <c>image</c> /
/// <c>wallpaperEngine</c> / <c>wallpaperEngineVideo</c> / <c>transparent</c>
/// （与其余枚举的 camelCase 写法一致），读的时候未知值一律退回 <see cref="BackgroundMode.None"/>。
/// </summary>
/// <remarks>
/// 不用全局的 <c>JsonStringEnumConverter</c>：它遇到未知成员会抛异常，而 <see cref="SettingsStore.Load"/>
/// 的兜底是「整份配置回到默认值」—— 手写错一个背景模式就会把用户的全部设置清掉，代价太大。
/// </remarks>
public sealed class BackgroundModeJsonConverter : JsonConverter<BackgroundMode>
{
    public override BackgroundMode Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        if (reader.TokenType == JsonTokenType.String)
            return Parse(reader.GetString());

        // 数字（老版本或手写）也认：0/1/2/3/4/5
        if (reader.TokenType == JsonTokenType.Number && reader.TryGetInt32(out var number))
            return number switch
            {
                1 => BackgroundMode.Color,
                2 => BackgroundMode.Image,
                3 => BackgroundMode.WallpaperEngine,
                4 => BackgroundMode.Transparent,
                5 => BackgroundMode.WallpaperEngineVideo,
                _ => BackgroundMode.None,
            };

        if (reader.TokenType is JsonTokenType.Null)
            return BackgroundMode.None;

        reader.Skip();
        return BackgroundMode.None;
    }

    public override void Write(Utf8JsonWriter writer, BackgroundMode value, JsonSerializerOptions options) =>
        writer.WriteStringValue(ToJsonValue(value));

    /// <summary>大小写 / 空格不敏感，认不出的值退回 None。</summary>
    public static BackgroundMode Parse(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
            return BackgroundMode.None;

        var normalized = text.Trim().Replace("_", string.Empty).Replace("-", string.Empty).ToLowerInvariant();
        return normalized switch
        {
            "color" or "colour" or "solid" => BackgroundMode.Color,
            "image" or "picture" or "file" => BackgroundMode.Image,
            "wallpaperengine" or "wallpaper" or "we" => BackgroundMode.WallpaperEngine,
            // 上面的别名都是精确匹配，不会把 wallpaperEngineVideo 吃掉；video / wevideo 是手写时的短写
            "wallpaperenginevideo" or "wevideo" or "video" => BackgroundMode.WallpaperEngineVideo,
            "transparent" or "transparency" or "alpha" => BackgroundMode.Transparent,
            _ => BackgroundMode.None,
        };
    }

    /// <summary>枚举 → settings.json 里的写法（C++ overlay 按同一组字符串解析）。</summary>
    public static string ToJsonValue(BackgroundMode mode) => mode switch
    {
        BackgroundMode.Color => "color",
        BackgroundMode.Image => "image",
        BackgroundMode.WallpaperEngine => "wallpaperEngine",
        BackgroundMode.WallpaperEngineVideo => "wallpaperEngineVideo",
        BackgroundMode.Transparent => "transparent",
        _ => "none",
    };
}

/// <summary>
/// 视频壁纸填充方式（<see cref="LockScreenComponent.BackgroundVideoStretch"/>）的 JSON 读写：
/// 写成 WPF <c>Stretch</c> 的枚举名（默认 <c>UniformToFill</c>），读的时候宽松解析 ——
/// 别名 / 大小写 / 下划线 / 数字（0~3）都认，未知值退回默认而不是让整份配置解析失败。
/// </summary>
/// <remarks>
/// 挂在属性上（<c>[JsonConverter]</c>）而不是注册进全局 options：全局的
/// <c>JsonConverter&lt;string&gt;</c> 会把 settings.json 里所有字符串都接管掉，代价太大。
/// </remarks>
public sealed class VideoStretchJsonConverter : JsonConverter<string>
{
    /// <summary>JSON 里的 null 也交给这个转换器，直接读成默认值（否则属性会被置空）。</summary>
    public override bool HandleNull => true;

    public override string Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        if (reader.TokenType == JsonTokenType.String)
            return LockScreenBackground.NormalizeVideoStretch(reader.GetString());

        if (reader.TokenType == JsonTokenType.Number && reader.TryGetInt32(out var number))
            return number >= 0 && number < LockScreenBackground.VideoStretches.Count
                ? LockScreenBackground.VideoStretches[number]
                : LockScreenBackground.DefaultVideoStretch;

        if (reader.TokenType is JsonTokenType.Null)
            return LockScreenBackground.DefaultVideoStretch;

        // true / 对象 / 数组等：跳过，退回默认
        reader.Skip();
        return LockScreenBackground.DefaultVideoStretch;
    }

    public override void Write(Utf8JsonWriter writer, string value, JsonSerializerOptions options) =>
        writer.WriteStringValue(LockScreenBackground.NormalizeVideoStretch(value));
}
