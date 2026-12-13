using System.Text.Json;
using System.Text.Json.Serialization;
using Absentia.Core;

namespace Absentia.Core.Tests;

/// <summary>
/// 视频壁纸「画面位置」从三档对齐（alignX / alignY）改成连续 offset（0~1）之后的模型规则。
/// <para>
/// 重点：offset 的语义与边界钳制、offset ↔ align 的兼容换算（老配置只有 align 时必须能正确映射）、
/// settings.json 读写时坏值不能毁整份配置，以及「offset 一旦显式设置就是权威」。
/// </para>
/// </summary>
public class VideoOffsetTests
{
    /// <summary>与 <see cref="SettingsStore"/> 完全一致的序列化选项（属性上的转换器由特性挂载）。</summary>
    private static readonly JsonSerializerOptions Json = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        Converters =
        {
            new BackgroundModeJsonConverter(),
            new JsonStringEnumConverter(JsonNamingPolicy.CamelCase),
        },
    };

    private static LockScreenComponent Deserialize(string json)
    {
        var component = JsonSerializer.Deserialize<LockScreenComponent>(json, Json);
        Assert.NotNull(component);
        return component!;
    }

    // ---------------- 默认值 / 钳制 ----------------

    [Fact]
    public void A_new_component_is_centered()
    {
        var component = new LockScreenComponent { Kind = ComponentKind.Background };

        Assert.Equal(0.5, component.BackgroundVideoOffsetX, 9);
        Assert.Equal(0.5, component.BackgroundVideoOffsetY, 9);
        Assert.Equal(VideoOffset.Default, component.BackgroundVideoOffsetX);
    }

    [Theory]
    [InlineData(-0.5, 0.0)]
    [InlineData(-1.0, 0.0)]
    [InlineData(0.0, 0.0)]
    [InlineData(0.35, 0.35)]
    [InlineData(0.5, 0.5)]
    [InlineData(1.0, 1.0)]
    [InlineData(1.5, 1.0)]
    [InlineData(double.NaN, 0.5)]
    [InlineData(double.PositiveInfinity, 0.5)]
    [InlineData(double.NegativeInfinity, 0.5)]
    public void Offset_is_clamped_to_zero_one(double input, double expected)
    {
        Assert.Equal(expected, VideoOffset.Clamp(input), 9);
    }

    [Fact]
    public void Assigning_an_out_of_range_offset_is_clamped_on_the_model()
    {
        var component = new LockScreenComponent();

        component.BackgroundVideoOffsetX = 5;
        component.BackgroundVideoOffsetY = -3;

        Assert.Equal(1.0, component.BackgroundVideoOffsetX, 9);
        Assert.Equal(0.0, component.BackgroundVideoOffsetY, 9);
    }

    [Theory]
    [InlineData(0.0, 0.0)]
    [InlineData(0.35, 0.35)]
    [InlineData(1.0, 1.0)]
    public void An_in_range_offset_is_kept_exactly(double input, double expected)
    {
        var component = new LockScreenComponent();

        component.BackgroundVideoOffsetX = input;
        component.BackgroundVideoOffsetY = input;

        Assert.Equal(expected, component.BackgroundVideoOffsetX, 9);
        Assert.Equal(expected, component.BackgroundVideoOffsetY, 9);
    }

    // ---------------- offset ↔ align 兼容换算 ----------------

    [Theory]
    [InlineData("Left", 0.0)]
    [InlineData("Center", 0.5)]
    [InlineData("Right", 1.0)]
    [InlineData("left", 0.0)]
    [InlineData("start", 0.0)]
    [InlineData("bogus", 0.5)]
    [InlineData(null, 0.5)]
    public void Legacy_horizontal_align_maps_to_an_offset(string? align, double expected)
    {
        Assert.Equal(expected, VideoOffset.FromAlignX(align), 9);
    }

    [Theory]
    [InlineData("Top", 0.0)]
    [InlineData("Center", 0.5)]
    [InlineData("Bottom", 1.0)]
    [InlineData("bottom", 1.0)]
    [InlineData("upper", 0.0)]
    [InlineData("bogus", 0.5)]
    [InlineData(null, 0.5)]
    public void Legacy_vertical_align_maps_to_an_offset(string? align, double expected)
    {
        Assert.Equal(expected, VideoOffset.FromAlignY(align), 9);
    }

    [Theory]
    [InlineData(0.0, "Left")]
    [InlineData(0.1, "Left")]
    [InlineData(0.249, "Left")]
    [InlineData(0.25, "Center")]
    [InlineData(0.35, "Center")]
    [InlineData(0.5, "Center")]
    [InlineData(0.75, "Center")]
    [InlineData(0.751, "Right")]
    [InlineData(1.0, "Right")]
    public void Offset_maps_back_to_the_closest_legacy_align(double offset, string expected)
    {
        Assert.Equal(expected, VideoOffset.ToAlignX(offset));
    }

    [Theory]
    [InlineData(0.0, "Top")]
    [InlineData(0.249, "Top")]
    [InlineData(0.25, "Center")]
    [InlineData(0.5, "Center")]
    [InlineData(0.75, "Center")]
    [InlineData(0.751, "Bottom")]
    [InlineData(1.0, "Bottom")]
    public void Offset_maps_back_to_the_closest_legacy_vertical_align(double offset, string expected)
    {
        Assert.Equal(expected, VideoOffset.ToAlignY(offset));
    }

    [Theory]
    [InlineData("Left", "Top")]
    [InlineData("Center", "Center")]
    [InlineData("Right", "Bottom")]
    public void Align_to_offset_and_back_is_lossless_for_the_three_presets(string x, string y)
    {
        Assert.Equal(x, VideoOffset.ToAlignX(VideoOffset.FromAlignX(x)));
        Assert.Equal(y, VideoOffset.ToAlignY(VideoOffset.FromAlignY(y)));
    }

    [Theory]
    [InlineData(0.0, "0%")]
    [InlineData(0.35, "35%")]
    [InlineData(0.5, "50%")]
    [InlineData(0.999, "100%")]
    [InlineData(1.0, "100%")]
    [InlineData(double.NaN, "50%")]
    public void Percent_text_is_rounded(double offset, string expected)
    {
        Assert.Equal(expected, VideoOffset.ToPercentText(offset));
    }

    // ---------------- 老配置：只有 align，没有 offset ----------------

    [Fact]
    public void Old_settings_with_only_the_alignment_fields_still_work()
    {
        // 加 offset 之前的 settings.json：只有 alignX / alignY
        var component = Deserialize("""
        {
          "kind": "background",
          "backgroundMode": "wallpaperEngineVideo",
          "backgroundVideoStretch": "UniformToFill",
          "backgroundVideoAlignX": "Left",
          "backgroundVideoAlignY": "Bottom"
        }
        """);

        Assert.Equal(0.0, component.BackgroundVideoOffsetX, 9);
        Assert.Equal(1.0, component.BackgroundVideoOffsetY, 9);
    }

    [Fact]
    public void Old_settings_without_any_position_field_are_centered()
    {
        var component = Deserialize("""
        {
          "kind": "background",
          "backgroundMode": "wallpaperEngineVideo"
        }
        """);

        Assert.Equal(0.5, component.BackgroundVideoOffsetX, 9);
        Assert.Equal(0.5, component.BackgroundVideoOffsetY, 9);
    }

    // ---------------- 新配置：两个字段都在 ----------------

    [Theory]
    [InlineData("""{"backgroundVideoOffsetY": 0.2, "backgroundVideoAlignY": "Bottom"}""")]
    [InlineData("""{"backgroundVideoAlignY": "Bottom", "backgroundVideoOffsetY": 0.2}""")]
    public void An_explicit_offset_wins_regardless_of_the_json_property_order(string json)
    {
        // 手写配置里两个字段可能互相矛盾：offset 是权威，align 只是兼容影子
        Assert.Equal(0.2, Deserialize(json).BackgroundVideoOffsetY, 9);
    }

    [Fact]
    public void Writing_an_offset_mirrors_the_closest_legacy_align()
    {
        var component = new LockScreenComponent();

        component.BackgroundVideoOffsetX = 0.1;
        component.BackgroundVideoOffsetY = 0.9;
        Assert.Equal("Left", component.BackgroundVideoAlignX);
        Assert.Equal("Bottom", component.BackgroundVideoAlignY);

        component.BackgroundVideoOffsetX = 0.3;
        Assert.Equal("Center", component.BackgroundVideoAlignX);
    }

    [Fact]
    public void Writing_the_legacy_align_moves_the_offset_when_it_was_never_set()
    {
        var component = new LockScreenComponent();

        component.BackgroundVideoAlignX = "Right";
        component.BackgroundVideoAlignY = "Top";

        Assert.Equal(1.0, component.BackgroundVideoOffsetX, 9);
        Assert.Equal(0.0, component.BackgroundVideoOffsetY, 9);
    }

    [Fact]
    public void Once_the_offset_is_explicit_the_legacy_align_cannot_move_it_back()
    {
        // 用户已经拖过白框：之后再有人（老代码 / 手改配置）写 align，不能把位置改回去
        var component = new LockScreenComponent { BackgroundVideoOffsetY = 0.3 };

        component.BackgroundVideoAlignY = "Bottom";

        Assert.Equal(0.3, component.BackgroundVideoOffsetY, 9);
    }

    // ---------------- JSON 往返 / 坏值兜底 ----------------

    [Fact]
    public void Settings_store_writes_both_the_offset_and_the_legacy_align()
    {
        using var temp = new TempFolder("absentia-offset-roundtrip");
        var store = new SettingsStore(temp.Path);
        var settings = new Settings();
        settings.LockScreen.Components.Add(new LockScreenComponent
        {
            Kind = ComponentKind.Background,
            BackgroundMode = BackgroundMode.WallpaperEngineVideo,
            BackgroundVideoStretch = "UniformToFill",
            BackgroundVideoOffsetX = 0.35,
            BackgroundVideoOffsetY = 0.8,
        });

        store.Save(settings);

        var text = File.ReadAllText(store.Path);

        // 新读者读 offset，旧读者读 align（0.35 → Center，0.8 → Bottom）
        Assert.Contains("\"backgroundVideoOffsetX\": 0.35", text);
        Assert.Contains("\"backgroundVideoOffsetY\": 0.8", text);
        Assert.Contains("\"backgroundVideoAlignX\": \"Center\"", text);
        Assert.Contains("\"backgroundVideoAlignY\": \"Bottom\"", text);

        var restored = Assert.Single(store.Load().LockScreen.Components, c => c.Kind == ComponentKind.Background);
        Assert.Equal(0.35, restored.BackgroundVideoOffsetX, 6);
        Assert.Equal(0.8, restored.BackgroundVideoOffsetY, 6);
    }

    [Fact]
    public void An_old_align_only_config_is_upgraded_to_offsets_when_saved_again()
    {
        using var temp = new TempFolder("absentia-offset-upgrade");
        var store = new SettingsStore(temp.Path);

        File.WriteAllText(store.Path, """
        {
          "lockScreen": {
            "components": [
              {
                "kind": "background",
                "backgroundMode": "wallpaperEngineVideo",
                "backgroundVideoAlignX": "Left",
                "backgroundVideoAlignY": "Top"
              }
            ]
          }
        }
        """);

        var settings = store.Load();
        var background = Assert.Single(settings.LockScreen.Components, c => c.Kind == ComponentKind.Background);
        Assert.Equal(0.0, background.BackgroundVideoOffsetX, 9);
        Assert.Equal(0.0, background.BackgroundVideoOffsetY, 9);

        // 再存一次：offset 字段落盘，align 仍然是老读者能认的写法
        store.Save(settings);
        var text = File.ReadAllText(store.Path);
        Assert.Contains("\"backgroundVideoOffsetX\": 0", text);
        Assert.Contains("\"backgroundVideoAlignX\": \"Left\"", text);
    }

    [Theory]
    [InlineData("\"sideways\"", 0.5)]
    [InlineData("\"\"", 0.5)]
    [InlineData("null", 0.5)]
    [InlineData("true", 0.5)]
    [InlineData("{}", 0.5)]
    [InlineData("[]", 0.5)]
    [InlineData("\"0.25\"", 0.25)]
    [InlineData("2.5", 1.0)]
    [InlineData("-1", 0.0)]
    public void Bad_offset_values_fall_back_without_throwing(string rawValue, double expected)
    {
        Assert.Equal(expected, Deserialize("{\"backgroundVideoOffsetX\": " + rawValue + "}").BackgroundVideoOffsetX, 9);
    }

    [Fact]
    public void A_bad_offset_does_not_reset_the_rest_of_the_config()
    {
        using var temp = new TempFolder("absentia-offset-bad");
        var store = new SettingsStore(temp.Path);

        File.WriteAllText(store.Path, """
        {
          "detection": { "leaveTimeoutSec": 30 },
          "lock": { "pokeDelayMs": 777 },
          "lockScreen": {
            "components": [
              {
                "kind": "background",
                "backgroundMode": "wallpaperEngineVideo",
                "backgroundVideoOffsetX": "not-a-number",
                "backgroundVideoOffsetY": { "nested": true }
              }
            ]
          }
        }
        """);

        var settings = store.Load();

        Assert.Equal(30, settings.Detection.LeaveTimeoutSec);
        Assert.Equal(777, settings.Lock.PokeDelayMs);

        var background = Assert.Single(settings.LockScreen.Components, c => c.Kind == ComponentKind.Background);
        Assert.Equal(0.5, background.BackgroundVideoOffsetX, 9);
        Assert.Equal(0.5, background.BackgroundVideoOffsetY, 9);
    }

    [Fact]
    public void Clone_copies_the_offsets()
    {
        var original = LockScreenComponentFactory.CreateDefault(ComponentKind.Background);
        original.BackgroundVideoOffsetX = 0.2;
        original.BackgroundVideoOffsetY = 0.75;

        var clone = LockScreenComponentFactory.Clone(original);

        Assert.Equal(0.2, clone.BackgroundVideoOffsetX, 6);
        Assert.Equal(0.75, clone.BackgroundVideoOffsetY, 6);
        // 0.2 < 0.25 → Left；0.75 不满足 "> 0.75" → Center（阈值是开区间）
        Assert.Equal("Left", clone.BackgroundVideoAlignX);
        Assert.Equal("Center", clone.BackgroundVideoAlignY);
    }
}
