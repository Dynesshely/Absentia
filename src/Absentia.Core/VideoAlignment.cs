using System.Text.Json;
using System.Text.Json.Serialization;

namespace Absentia.Core;

/// <summary>
/// 属性面板「画面位置」九宫格里的一格：横向 + 纵向的对齐组合，以及中文标签。
/// <see cref="X"/> / <see cref="Y"/> 是 Core 里的规范写法（Left / Center / Right、Top / Center / Bottom）。
/// </summary>
public sealed record VideoAlignmentPreset(string X, string Y, string Label);

/// <summary>
/// 视频壁纸「画面位置」：比例不符的视频被裁掉一部分时，保留画面的哪一块。
/// <para>
/// 为什么需要：<c>UniformToFill</c>（默认，也是旧版本写死的行为）会等比放大到铺满画布，多出来的
/// 那条边必然被裁掉。WPF 的 <c>MediaElement</c> 用 <c>HorizontalAlignment</c> / <c>VerticalAlignment</c>
/// 决定裁左边还是右边（这是 WPF 既有语义：<c>UniformToFill</c> 下内容比容器大，对齐方式决定露出哪一块）。
/// 所以这里只存两个字符串，由渲染层翻译成 WPF 的 <c>HorizontalAlignment</c> / <c>VerticalAlignment</c>。
/// </para>
/// <para>
/// 存字符串而不是 WPF 枚举：Core 不依赖 WPF；C++ overlay 与手写 settings.json 也能直接读写。
/// 反序列化走 <see cref="VideoAlignXJsonConverter"/> / <see cref="VideoAlignYJsonConverter"/> 的宽松解析
/// （别名 / 大小写 / 下划线 / 数字 0~2 都认，认不出的值退回 Center）—— 写坏一个值不能连累整份配置。
/// </para>
/// <para>
/// 只在 <c>UniformToFill</c> 下有意义：<c>Uniform</c> 完整显示不用裁、<c>Fill</c> 是拉伸、<c>None</c>
/// 是原始尺寸，所以 <see cref="EffectiveX"/> / <see cref="EffectiveY"/> 对其它填充方式一律返回 Center
/// （等价于加这个功能之前的行为）。
/// </para>
/// </summary>
public static class VideoAlignment
{
    /// <summary>横向默认值：居中（与改动前 WPF 默认的居中裁切一致）。</summary>
    public const string DefaultX = "Center";

    /// <summary>纵向默认值：居中。</summary>
    public const string DefaultY = "Center";

    /// <summary>横向三种规范写法，下标与 WPF <c>HorizontalAlignment</c> 的枚举值一致（Left=0 / Center=1 / Right=2）。</summary>
    public static readonly IReadOnlyList<string> HorizontalValues = new[] { "Left", "Center", "Right" };

    /// <summary>纵向三种规范写法，下标与 WPF <c>VerticalAlignment</c> 的枚举值一致（Top=0 / Center=1 / Bottom=2）。</summary>
    public static readonly IReadOnlyList<string> VerticalValues = new[] { "Top", "Center", "Bottom" };

    /// <summary>九宫格（按「左上 → 右上 → 左下 → 右下」的阅读顺序，正好是 3 列 UniformGrid 的顺序）。</summary>
    private static readonly VideoAlignmentPreset[] PresetList =
    [
        new("Left", "Top", "左上"),
        new("Center", "Top", "上"),
        new("Right", "Top", "右上"),
        new("Left", "Center", "左"),
        new("Center", "Center", "居中"),
        new("Right", "Center", "右"),
        new("Left", "Bottom", "左下"),
        new("Center", "Bottom", "下"),
        new("Right", "Bottom", "右下"),
    ];

    /// <summary>九宫格的九种组合（属性面板直接绑这个列表）。</summary>
    public static IReadOnlyList<VideoAlignmentPreset> Presets => PresetList;

    /// <summary>
    /// 宽松解析横向对齐：大小写 / 下划线 / 连字符 / 空格 / 数字（0=Left, 1=Center, 2=Right）都认；
    /// 空值与识别不出的值退回 <see cref="DefaultX"/>，绝不抛异常。
    /// </summary>
    public static string NormalizeX(string? value) => Normalize(value, DefaultX, horizontal: true);

    /// <summary>宽松解析纵向对齐：0=Top, 1=Center, 2=Bottom；其余规则同 <see cref="NormalizeX"/>。</summary>
    public static string NormalizeY(string? value) => Normalize(value, DefaultY, horizontal: false);

    /// <summary>
    /// 这个填充方式下「画面位置」是否真的会改变画面：只有 <c>UniformToFill</c> 会裁切。
    /// 属性面板据此决定九宫格是否可点（其它模式置灰并给提示）。
    /// </summary>
    public static bool IsCropOnly(string? stretch) =>
        string.Equals(LockScreenBackground.NormalizeVideoStretch(stretch), "UniformToFill", StringComparison.Ordinal);

    /// <summary>
    /// 实际喂给 WPF <c>HorizontalAlignment</c> 的值：只有 <c>UniformToFill</c> 用用户选的位置，
    /// 其它填充方式一律 Center（否则 Uniform / None 会被挪到左边而不是居中）。
    /// </summary>
    public static string EffectiveX(string? align, string? stretch) =>
        IsCropOnly(stretch) ? NormalizeX(align) : DefaultX;

    /// <inheritdoc cref="EffectiveX"/>
    public static string EffectiveY(string? align, string? stretch) =>
        IsCropOnly(stretch) ? NormalizeY(align) : DefaultY;

    /// <summary>九宫格里 (x, y) 对应的中文标签；组合非法时返回「居中」。</summary>
    public static string LabelFor(string? x, string? y)
    {
        var normalizedX = NormalizeX(x);
        var normalizedY = NormalizeY(y);
        foreach (var preset in PresetList)
        {
            if (string.Equals(preset.X, normalizedX, StringComparison.Ordinal)
                && string.Equals(preset.Y, normalizedY, StringComparison.Ordinal))
                return preset.Label;
        }

        return "居中";
    }

    private static string Normalize(string? value, string fallback, bool horizontal)
    {
        if (string.IsNullOrWhiteSpace(value))
            return fallback;

        var trimmed = value.Trim();

        // 数字（与 WPF 枚举值一致）也认；越界（含负号）按默认。
        // 必须在剥掉分隔符之前判断，否则 "-1" 会被当成 "1"。
        if (int.TryParse(trimmed, out var number))
        {
            var values = horizontal ? HorizontalValues : VerticalValues;
            return number >= 0 && number < values.Count ? values[number] : fallback;
        }

        var normalized = trimmed
            .Replace("_", string.Empty)
            .Replace("-", string.Empty)
            .Replace(" ", string.Empty)
            .ToLowerInvariant();

        if (horizontal)
        {
            return normalized switch
            {
                "left" or "l" or "start" or "begin" or "beginning" or "xleft" or "horizontalleft" or "左" => "Left",
                "center" or "centre" or "middle" or "mid" or "c" or "centerx" or "horizontalcenter" or "居中" or "中间" => "Center",
                "right" or "r" or "end" or "xright" or "horizontalright" or "右" => "Right",
                _ => fallback,
            };
        }

        return normalized switch
        {
            "top" or "t" or "upper" or "up" or "start" or "begin" or "beginning" or "ytop" or "verticaltop" or "上" => "Top",
            "center" or "centre" or "middle" or "mid" or "c" or "centery" or "verticalcenter" or "居中" or "中间" => "Center",
            "bottom" or "b" or "lower" or "down" or "end" or "ybottom" or "verticalbottom" or "下" => "Bottom",
            _ => fallback,
        };
    }
}

/// <summary>
/// 视频壁纸横向「画面位置」（<see cref="LockScreenComponent.BackgroundVideoAlignX"/>）的 JSON 读写：
/// 写成 Left / Center / Right，读的时候宽松解析（别名 / 大小写 / 数字 0~2），未知值退回 Center。
/// </summary>
/// <remarks>
/// 挂在属性上（<c>[JsonConverter]</c>）而不是注册进全局 options：全局的
/// <c>JsonConverter&lt;string&gt;</c> 会把 settings.json 里所有字符串都接管掉，代价太大。
/// </remarks>
public sealed class VideoAlignXJsonConverter : JsonConverter<string>
{
    /// <summary>JSON 里的 null 也交给这个转换器，直接读成默认值（否则属性会被置空）。</summary>
    public override bool HandleNull => true;

    public override string Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        if (reader.TokenType == JsonTokenType.String)
            return VideoAlignment.NormalizeX(reader.GetString());

        if (reader.TokenType == JsonTokenType.Number && reader.TryGetInt32(out var number))
            return number >= 0 && number < VideoAlignment.HorizontalValues.Count
                ? VideoAlignment.HorizontalValues[number]
                : VideoAlignment.DefaultX;

        if (reader.TokenType is JsonTokenType.Null)
            return VideoAlignment.DefaultX;

        // true / 对象 / 数组等：跳过，退回默认
        reader.Skip();
        return VideoAlignment.DefaultX;
    }

    public override void Write(Utf8JsonWriter writer, string value, JsonSerializerOptions options) =>
        writer.WriteStringValue(VideoAlignment.NormalizeX(value));
}

/// <summary>
/// 视频壁纸纵向「画面位置」（<see cref="LockScreenComponent.BackgroundVideoAlignY"/>）的 JSON 读写：
/// 写成 Top / Center / Bottom，读的时候宽松解析（别名 / 大小写 / 数字 0~2），未知值退回 Center。
/// </summary>
public sealed class VideoAlignYJsonConverter : JsonConverter<string>
{
    public override bool HandleNull => true;

    public override string Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        if (reader.TokenType == JsonTokenType.String)
            return VideoAlignment.NormalizeY(reader.GetString());

        if (reader.TokenType == JsonTokenType.Number && reader.TryGetInt32(out var number))
            return number >= 0 && number < VideoAlignment.VerticalValues.Count
                ? VideoAlignment.VerticalValues[number]
                : VideoAlignment.DefaultY;

        if (reader.TokenType is JsonTokenType.Null)
            return VideoAlignment.DefaultY;

        reader.Skip();
        return VideoAlignment.DefaultY;
    }

    public override void Write(Utf8JsonWriter writer, string value, JsonSerializerOptions options) =>
        writer.WriteStringValue(VideoAlignment.NormalizeY(value));
}
