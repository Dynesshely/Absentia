using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Absentia.Core;

/// <summary>
/// 视频壁纸「画面位置」的连续坐标（<see cref="LockScreenComponent.BackgroundVideoOffsetX"/> /
/// <see cref="LockScreenComponent.BackgroundVideoOffsetY"/>，取值 0.0~1.0）。
/// <para>
/// 语义：offset 表示「**可见窗口在溢出画面中的相对位置**」。以 UniformToFill 垂直方向为例：
/// 视频等比放大后高 2880、容器高 2160，溢出 720；offsetY = 0 时露出画面顶部（裁掉底部 720），
/// offsetY = 1 时露出底部，0.5 居中。横向同理（0 = 画面左边缘贴容器左边，1 = 右边缘贴右边）。
/// </para>
/// <para>
/// 为什么还要留三档对齐：旧版本只存 <c>backgroundVideoAlignX</c> / <c>backgroundVideoAlignY</c>
/// （九宫格的 Left/Center/Right、Top/Center/Bottom）。这两个字段必须继续能读、能写，
/// 所以 <see cref="FromAlignX"/> / <see cref="ToAlignX"/> 提供无损（三档之间）的双向换算：
/// Left = 0、Center = 0.5、Right = 1（纵向 Top = 0、Bottom = 1）。老配置没有 offset 字段时，
/// 读取方按 align 换算成 offset（见 <see cref="LockScreenComponent.BackgroundVideoOffsetX"/>），
/// 新配置保存时两个字段都写，旧读者只会看到最接近的那一档。
/// </para>
/// <para>
/// 换算精度：三档只覆盖 0 / 0.5 / 1 三个点。用户把白框拖到 0.35 时，兼容字段会写成
/// Center（<see cref="ToAlignX"/> 的阈值是 0.25 / 0.75），旧读者看到的是居中而不是 35% ——
/// 这是旧格式本身的信息量上限，新读者读 offset 不受影响。
/// </para>
/// </summary>
public static class VideoOffset
{
    /// <summary>默认值：居中（与改动前三档对齐的默认 Center 完全一致）。</summary>
    public const double Default = 0.5;

    /// <summary>
    /// offset 落到兼容字段（Left / Right、Top / Bottom）的阈值：
    /// <c>&lt; 0.25</c> 写 Left / Top，<c>&gt; 0.75</c> 写 Right / Bottom，其余写 Center。
    /// 取 1/4 与 3/4 是为了让「三档 ↔ 连续值」的最大误差最小（最坏 0.25）。
    /// </summary>
    public const double AlignThreshold = 0.25;

    /// <summary>把任意值收敛到 0~1；NaN / 无穷退回 <see cref="Default"/>（写坏一个值不该让画面跳走）。</summary>
    public static double Clamp(double value)
    {
        if (double.IsNaN(value) || double.IsInfinity(value))
            return Default;

        return Math.Clamp(value, 0.0, 1.0);
    }

    /// <summary>兼容字段横向 → offset：Left = 0 / Center = 0.5 / Right = 1（宽松解析，未知值按 Center）。</summary>
    public static double FromAlignX(string? align) => VideoAlignment.NormalizeX(align) switch
    {
        "Left" => 0.0,
        "Right" => 1.0,
        _ => Default,
    };

    /// <summary>兼容字段纵向 → offset：Top = 0 / Center = 0.5 / Bottom = 1。</summary>
    public static double FromAlignY(string? align) => VideoAlignment.NormalizeY(align) switch
    {
        "Top" => 0.0,
        "Bottom" => 1.0,
        _ => Default,
    };

    /// <summary>offset → 兼容字段横向（Left / Center / Right，阈值见 <see cref="AlignThreshold"/>）。</summary>
    public static string ToAlignX(double offset)
    {
        var value = Clamp(offset);

        if (value < AlignThreshold)
            return "Left";

        return value > 1.0 - AlignThreshold ? "Right" : "Center";
    }

    /// <summary>offset → 兼容字段纵向（Top / Center / Bottom）。</summary>
    public static string ToAlignY(double offset)
    {
        var value = Clamp(offset);

        if (value < AlignThreshold)
            return "Top";

        return value > 1.0 - AlignThreshold ? "Bottom" : "Center";
    }

    /// <summary>
    /// 百分比文案（属性面板白框旁边显示的那一句）：<c>0.35 → "35%"</c>。
    /// 四舍五入到整数，NaN / 无穷按 <see cref="Default"/>（50%）。
    /// </summary>
    public static string ToPercentText(double offset)
    {
        var percent = (int)Math.Round(Clamp(offset) * 100.0, MidpointRounding.AwayFromZero);
        return percent.ToString(CultureInfo.InvariantCulture) + "%";
    }
}

/// <summary>
/// 视频壁纸画面位置 offset 的 JSON 读写：写成 0~1 的数字，读的时候数字 / 字符串都认，
/// 越界夹到 0~1，NaN / 未知值退回 <see cref="VideoOffset.Default"/>（0.5）。
/// </summary>
/// <remarks>
/// 与 <c>VideoAlignXJsonConverter</c> 一样挂在属性上而不是注册进全局 options：
/// 全局的 <c>JsonConverter&lt;double&gt;</c> 会把 settings.json 里所有数字都接管掉。
/// 不抛异常是硬要求：<see cref="SettingsStore.Load"/> 的兜底是「整份配置回到默认」，
/// 手写坏一个 offset 不能把用户的全部设置清掉。
/// </remarks>
public sealed class VideoOffsetJsonConverter : JsonConverter<double>
{
    /// <summary>JSON 里的 null 也交给这个转换器，直接读成默认值（否则整份解析失败）。</summary>
    public override bool HandleNull => true;

    public override double Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        switch (reader.TokenType)
        {
            case JsonTokenType.Number:
                return reader.TryGetDouble(out var number) ? VideoOffset.Clamp(number) : VideoOffset.Default;

            case JsonTokenType.String:
                return double.TryParse(reader.GetString(), NumberStyles.Float, CultureInfo.InvariantCulture, out var parsed)
                    ? VideoOffset.Clamp(parsed)
                    : VideoOffset.Default;

            case JsonTokenType.Null:
                return VideoOffset.Default;

            default:
                // true / 对象 / 数组等：跳过，退回默认
                reader.Skip();
                return VideoOffset.Default;
        }
    }

    public override void Write(Utf8JsonWriter writer, double value, JsonSerializerOptions options) =>
        writer.WriteNumberValue(Math.Round(VideoOffset.Clamp(value), 6));
}
