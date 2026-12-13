using System.Text.Json;
using System.Text.Json.Serialization;
using Absentia.Core;

namespace Absentia.Core.Tests;

/// <summary>
/// 视频壁纸「画面位置」（<see cref="LockScreenComponent.BackgroundVideoAlignX"/> /
/// <see cref="LockScreenComponent.BackgroundVideoAlignY"/>）。
/// 重点是：默认居中；JSON 宽松解析（别名 / 大小写 / 数字）与未知值回退；写坏一个值不能毁整份配置；
/// 以及「只有 UniformToFill 才会真的裁切」这条语义。
/// </summary>
public class VideoAlignmentTests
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

    // ---------------- 默认值 ----------------

    [Fact]
    public void New_component_is_centered_on_both_axes()
    {
        var component = new LockScreenComponent { Kind = ComponentKind.Background };

        Assert.Equal("Center", component.BackgroundVideoAlignX);
        Assert.Equal("Center", component.BackgroundVideoAlignY);
        Assert.Equal(VideoAlignment.DefaultX, component.BackgroundVideoAlignX);
        Assert.Equal(VideoAlignment.DefaultY, component.BackgroundVideoAlignY);
    }

    [Fact]
    public void Old_settings_without_the_alignment_fields_stay_centered()
    {
        // 加「画面位置」之前的 settings.json：组件里没有这两个字段
        var component = Deserialize("""
        {
          "kind": "background",
          "backgroundMode": "wallpaperEngineVideo",
          "backgroundWeVideoPath": "C:\\we\\1\\clip.mp4",
          "backgroundVideoStretch": "UniformToFill"
        }
        """);

        Assert.Equal("Center", component.BackgroundVideoAlignX);
        Assert.Equal("Center", component.BackgroundVideoAlignY);
    }

    // ---------------- 规范值 / 别名（横向） ----------------

    [Theory]
    [InlineData("Left", "Left")]
    [InlineData("left", "Left")]
    [InlineData("LEFT", "Left")]
    [InlineData("  left  ", "Left")]
    [InlineData("start", "Left")]
    [InlineData("begin", "Left")]
    [InlineData("l", "Left")]
    [InlineData("左", "Left")]
    [InlineData("Center", "Center")]
    [InlineData("center", "Center")]
    [InlineData("centre", "Center")]
    [InlineData("middle", "Center")]
    [InlineData("mid", "Center")]
    [InlineData("居中", "Center")]
    [InlineData("Right", "Right")]
    [InlineData("right", "Right")]
    [InlineData("end", "Right")]
    [InlineData("r", "Right")]
    [InlineData("右", "Right")]
    public void Horizontal_parses_canonical_names_and_aliases(string text, string expected)
    {
        Assert.Equal(expected, VideoAlignment.NormalizeX(text));
        Assert.Equal(expected, Deserialize("{\"backgroundVideoAlignX\": \"" + text + "\"}").BackgroundVideoAlignX);
    }

    // ---------------- 规范值 / 别名（纵向） ----------------

    [Theory]
    [InlineData("Top", "Top")]
    [InlineData("top", "Top")]
    [InlineData("TOP", "Top")]
    [InlineData("upper", "Top")]
    [InlineData("up", "Top")]
    [InlineData("begin", "Top")]
    [InlineData("t", "Top")]
    [InlineData("上", "Top")]
    [InlineData("Center", "Center")]
    [InlineData("middle", "Center")]
    [InlineData("centre", "Center")]
    [InlineData("居中", "Center")]
    [InlineData("Bottom", "Bottom")]
    [InlineData("bottom", "Bottom")]
    [InlineData("lower", "Bottom")]
    [InlineData("down", "Bottom")]
    [InlineData("end", "Bottom")]
    [InlineData("下", "Bottom")]
    public void Vertical_parses_canonical_names_and_aliases(string text, string expected)
    {
        Assert.Equal(expected, VideoAlignment.NormalizeY(text));
        Assert.Equal(expected, Deserialize("{\"backgroundVideoAlignY\": \"" + text + "\"}").BackgroundVideoAlignY);
    }

    [Fact]
    public void Underscores_dashes_and_spaces_are_ignored()
    {
        Assert.Equal("Left", VideoAlignment.NormalizeX("l-e-f-t"));
        Assert.Equal("Center", VideoAlignment.NormalizeX("horiz_ontal_center"));
        Assert.Equal("Right", VideoAlignment.NormalizeX("x_right"));
        Assert.Equal("Top", VideoAlignment.NormalizeY("t-o-p"));
    }

    // ---------------- 数字（与 WPF 枚举值一致） ----------------

    [Theory]
    [InlineData(0, "Left", "Top")]
    [InlineData(1, "Center", "Center")]
    [InlineData(2, "Right", "Bottom")]
    public void Numbers_follow_the_wpf_alignment_enum_values(int number, string expectedX, string expectedY)
    {
        Assert.Equal(expectedX, VideoAlignment.NormalizeX(number.ToString()));
        Assert.Equal(expectedY, VideoAlignment.NormalizeY(number.ToString()));

        Assert.Equal(expectedX, Deserialize("{\"backgroundVideoAlignX\": " + number + "}").BackgroundVideoAlignX);
        Assert.Equal(expectedY, Deserialize("{\"backgroundVideoAlignY\": " + number + "}").BackgroundVideoAlignY);
    }

    [Theory]
    [InlineData(3)]
    [InlineData(-1)]
    public void Out_of_range_numbers_fall_back_to_center(int number)
    {
        Assert.Equal("Center", VideoAlignment.NormalizeX(number.ToString()));
        Assert.Equal("Center", VideoAlignment.NormalizeY(number.ToString()));
        Assert.Equal("Center", Deserialize("{\"backgroundVideoAlignX\": " + number + "}").BackgroundVideoAlignX);
        Assert.Equal("Center", Deserialize("{\"backgroundVideoAlignY\": " + number + "}").BackgroundVideoAlignY);
    }

    // ---------------- 未知值回退 ----------------

    [Theory]
    [InlineData("\"sideways\"")]
    [InlineData("\"\"")]
    [InlineData("\"   \"")]
    [InlineData("null")]
    [InlineData("true")]
    [InlineData("{}")]
    [InlineData("[]")]
    [InlineData("42")]
    [InlineData("1.5")]
    public void Unknown_values_fall_back_to_center(string rawValue)
    {
        Assert.Equal("Center", Deserialize("{\"backgroundVideoAlignX\": " + rawValue + "}").BackgroundVideoAlignX);
        Assert.Equal("Center", Deserialize("{\"backgroundVideoAlignY\": " + rawValue + "}").BackgroundVideoAlignY);
    }

    [Fact]
    public void NormalizeX_never_throws_on_null()
    {
        Assert.Equal("Center", VideoAlignment.NormalizeX(null));
        Assert.Equal("Center", VideoAlignment.NormalizeY(null));
    }

    // ---------------- 只有 UniformToFill 才裁切 ----------------

    [Theory]
    [InlineData("UniformToFill", true)]
    [InlineData("uniform to fill", true)]
    [InlineData("3", true)]
    [InlineData("Uniform", false)]
    [InlineData("uniform", false)]
    [InlineData("Fill", false)]
    [InlineData("None", false)]
    [InlineData("nonsense", true)]   // 认不出 → 退回默认 UniformToFill，仍然会裁
    public void Only_uniform_to_fill_actually_crops(string stretch, bool expected)
    {
        Assert.Equal(expected, VideoAlignment.IsCropOnly(stretch));
    }

    [Fact]
    public void Effective_alignment_is_centered_when_the_video_is_not_cropped()
    {
        // UniformToFill：用户选的位置生效
        Assert.Equal("Left", VideoAlignment.EffectiveX("Left", "UniformToFill"));
        Assert.Equal("Bottom", VideoAlignment.EffectiveY("bottom", "UniformToFill"));

        // 其它填充方式：一律居中（等于加这个功能之前的样子），不能让 Uniform / None 被挪到边上
        foreach (var stretch in new[] { "Uniform", "Fill", "None" })
        {
            Assert.Equal("Center", VideoAlignment.EffectiveX("Left", stretch));
            Assert.Equal("Center", VideoAlignment.EffectiveY("Top", stretch));
        }
    }

    // ---------------- 九宫格 ----------------

    [Fact]
    public void Presets_are_the_nine_combinations_in_grid_order()
    {
        var presets = VideoAlignment.Presets;

        Assert.Equal(9, presets.Count);
        Assert.Equal(new[] { "左上", "上", "右上", "左", "居中", "右", "左下", "下", "右下" },
            presets.Select(preset => preset.Label));

        Assert.Equal(("Left", "Top"), (presets[0].X, presets[0].Y));
        Assert.Equal(("Center", "Center"), (presets[4].X, presets[4].Y));
        Assert.Equal(("Right", "Bottom"), (presets[8].X, presets[8].Y));
        Assert.Equal(9, presets.Select(preset => (preset.X, preset.Y)).Distinct().Count());
    }

    [Fact]
    public void Label_for_maps_a_combination_back_to_chinese()
    {
        Assert.Equal("左上", VideoAlignment.LabelFor("Left", "Top"));
        Assert.Equal("居中", VideoAlignment.LabelFor("middle", "center"));
        Assert.Equal("右下", VideoAlignment.LabelFor("RIGHT", "BOTTOM"));
        Assert.Equal("居中", VideoAlignment.LabelFor("nonsense", "nonsense"));
    }

    // ---------------- JSON 往返 / 不毁整份配置 ----------------

    [Fact]
    public void Settings_store_roundtrips_the_alignment_with_camel_case_keys()
    {
        using var temp = new TempFolder("absentia-align-roundtrip");
        var store = new SettingsStore(temp.Path);
        var settings = new Settings();
        settings.LockScreen.Components.Add(new LockScreenComponent
        {
            Kind = ComponentKind.Background,
            BackgroundMode = BackgroundMode.WallpaperEngineVideo,
            BackgroundVideoStretch = "UniformToFill",
            BackgroundVideoAlignX = "Left",
            BackgroundVideoAlignY = "Bottom",
        });

        store.Save(settings);

        var text = File.ReadAllText(store.Path);
        Assert.Contains("\"backgroundVideoAlignX\": \"Left\"", text);
        Assert.Contains("\"backgroundVideoAlignY\": \"Bottom\"", text);

        var restored = Assert.Single(store.Load().LockScreen.Components, c => c.Kind == ComponentKind.Background);
        Assert.Equal("Left", restored.BackgroundVideoAlignX);
        Assert.Equal("Bottom", restored.BackgroundVideoAlignY);
    }

    [Fact]
    public void A_bad_alignment_value_does_not_reset_the_rest_of_the_config()
    {
        using var temp = new TempFolder("absentia-align-bad");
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
                "backgroundVideoStretch": "UniformToFill",
                "backgroundVideoAlignX": "not-a-direction",
                "backgroundVideoAlignY": { "nested": true }
              }
            ]
          }
        }
        """);

        var settings = store.Load();

        Assert.Equal(30, settings.Detection.LeaveTimeoutSec);
        Assert.Equal(777, settings.Lock.PokeDelayMs);

        var background = Assert.Single(settings.LockScreen.Components, c => c.Kind == ComponentKind.Background);
        Assert.Equal("Center", background.BackgroundVideoAlignX);
        Assert.Equal("Center", background.BackgroundVideoAlignY);

        // 再存一次：写回去的是规范值，坏值不会留在文件里
        store.Save(settings);
        var text = File.ReadAllText(store.Path);
        Assert.Contains("\"backgroundVideoAlignX\": \"Center\"", text);
        Assert.Contains("\"backgroundVideoAlignY\": \"Center\"", text);
    }

    // ---------------- 模型赋值 / 复制 ----------------

    [Fact]
    public void Assigning_a_loose_value_normalizes_it()
    {
        var component = new LockScreenComponent();

        component.BackgroundVideoAlignX = "left";
        component.BackgroundVideoAlignY = "BOTTOM";
        Assert.Equal("Left", component.BackgroundVideoAlignX);
        Assert.Equal("Bottom", component.BackgroundVideoAlignY);

        component.BackgroundVideoAlignX = "bogus";
        component.BackgroundVideoAlignY = "bogus";
        Assert.Equal("Center", component.BackgroundVideoAlignX);
        Assert.Equal("Center", component.BackgroundVideoAlignY);

        component.BackgroundVideoAlignX = null!;
        component.BackgroundVideoAlignY = null!;
        Assert.Equal("Center", component.BackgroundVideoAlignX);
        Assert.Equal("Center", component.BackgroundVideoAlignY);
    }

    [Fact]
    public void Clone_copies_the_alignment()
    {
        var original = LockScreenComponentFactory.CreateDefault(ComponentKind.Background);
        original.BackgroundVideoAlignX = "Right";
        original.BackgroundVideoAlignY = "Top";

        var clone = LockScreenComponentFactory.Clone(original);

        Assert.Equal("Right", clone.BackgroundVideoAlignX);
        Assert.Equal("Top", clone.BackgroundVideoAlignY);
    }
}
