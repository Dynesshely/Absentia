using System.Text.Json;
using System.Text.Json.Serialization;
using Absentia.Core;

namespace Absentia.Core.Tests;

/// <summary>
/// 视频壁纸的填充方式（<see cref="LockScreenComponent.BackgroundVideoStretch"/>）。
/// 重点是三件事：默认值必须等于改动前写死的 <c>Stretch=UniformToFill</c>；
/// settings.json 里写别名 / 数字 / 大小写都能读；写错一个值不能让整份配置回到默认。
/// </summary>
public class VideoStretchTests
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

    private static LockScreenComponent Deserialize(string rawValue)
    {
        var json = "{\"kind\": \"background\", \"backgroundVideoStretch\": " + rawValue + "}";
        var component = JsonSerializer.Deserialize<LockScreenComponent>(json, Json);
        Assert.NotNull(component);
        return component!;
    }

    // ---------------- 默认值 ----------------

    [Fact]
    public void New_component_defaults_to_uniform_to_fill()
    {
        var component = new LockScreenComponent { Kind = ComponentKind.Background };

        Assert.Equal("UniformToFill", component.BackgroundVideoStretch);
        Assert.Equal(LockScreenBackground.DefaultVideoStretch, component.BackgroundVideoStretch);
    }

    [Fact]
    public void Old_settings_without_the_field_keep_uniform_to_fill()
    {
        // 加这个选项之前的 settings.json：组件里没有 backgroundVideoStretch
        var json = """{ "kind": "background", "backgroundMode": "wallpaperEngineVideo" }""";
        var component = JsonSerializer.Deserialize<LockScreenComponent>(json, Json);

        Assert.NotNull(component);
        Assert.Equal("UniformToFill", component!.BackgroundVideoStretch);
    }

    [Fact]
    public void Canonical_names_follow_the_wpf_stretch_enum_order()
    {
        Assert.Equal(new[] { "None", "Fill", "Uniform", "UniformToFill" }, LockScreenBackground.VideoStretches);
    }

    // ---------------- JSON 往返 ----------------

    [Fact]
    public void Settings_store_roundtrips_the_stretch_with_a_camel_case_key()
    {
        var dir = Path.Combine(Path.GetTempPath(), "absentia-stretch-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);

        try
        {
            var store = new SettingsStore(dir);
            var settings = new Settings();
            settings.LockScreen.Components.Add(new LockScreenComponent
            {
                Kind = ComponentKind.Background,
                BackgroundMode = BackgroundMode.WallpaperEngineVideo,
                BackgroundWeVideoPath = @"C:\we\431960\1\clip.mp4",
                BackgroundVideoStretch = "Uniform",
            });

            store.Save(settings);

            var text = File.ReadAllText(store.Path);
            Assert.Contains("\"backgroundVideoStretch\": \"Uniform\"", text);
            Assert.Contains("\"wallpaperEngineVideo\"", text);

            var reloaded = store.Load();
            var restored = Assert.Single(reloaded.LockScreen.Components, c => c.Kind == ComponentKind.Background);
            Assert.Equal("Uniform", restored.BackgroundVideoStretch);
            Assert.Equal(BackgroundMode.WallpaperEngineVideo, restored.BackgroundMode);
        }
        finally
        {
            Directory.Delete(dir, true);
        }
    }

    // ---------------- 宽松解析（别名） ----------------

    [Theory]
    [InlineData("UniformToFill", "UniformToFill")]
    [InlineData("uniformToFill", "UniformToFill")]
    [InlineData("UNIFORM_TO_FILL", "UniformToFill")]
    [InlineData("uniform-to-fill", "UniformToFill")]
    [InlineData("  uniformToFill  ", "UniformToFill")]
    [InlineData("Uniform", "Uniform")]
    [InlineData("uniform", "Uniform")]
    [InlineData("Fill", "Fill")]
    [InlineData("fill", "Fill")]
    [InlineData("None", "None")]
    [InlineData("none", "None")]
    [InlineData("NONE", "None")]
    public void Stretch_parses_aliases_case_insensitively(string text, string expected)
    {
        Assert.Equal(expected, LockScreenBackground.NormalizeVideoStretch(text));
        Assert.Equal(expected, Deserialize("\"" + text.Replace(" ", string.Empty) + "\"").BackgroundVideoStretch);
    }

    // ---------------- 数字（与 WPF 枚举值一致） ----------------

    [Theory]
    [InlineData(0, "None")]
    [InlineData(1, "Fill")]
    [InlineData(2, "Uniform")]
    [InlineData(3, "UniformToFill")]
    public void Stretch_reads_wpf_enum_numbers(int number, string expected)
    {
        Assert.Equal(expected, Deserialize(number.ToString()).BackgroundVideoStretch);
    }

    [Theory]
    [InlineData("0", "None")]
    [InlineData("1", "Fill")]
    [InlineData("2", "Uniform")]
    [InlineData("3", "UniformToFill")]
    public void Stretch_reads_numbers_written_as_strings(string text, string expected)
    {
        Assert.Equal(expected, LockScreenBackground.NormalizeVideoStretch(text));
    }

    // ---------------- 未知值回退 ----------------

    [Theory]
    [InlineData("\"stretchy\"")]
    [InlineData("\"\"")]
    [InlineData("\"   \"")]
    [InlineData("null")]
    [InlineData("true")]
    [InlineData("{}")]
    [InlineData("42")]
    [InlineData("-1")]
    [InlineData("1.5")]
    public void Unknown_values_fall_back_to_uniform_to_fill(string rawValue)
    {
        Assert.Equal("UniformToFill", Deserialize(rawValue).BackgroundVideoStretch);
    }

    [Fact]
    public void A_bad_stretch_value_does_not_reset_the_rest_of_the_config()
    {
        var dir = Path.Combine(Path.GetTempPath(), "absentia-stretch-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);

        try
        {
            var store = new SettingsStore(dir);
            // 手写坏的 backgroundVideoStretch：不能连累 detection / lock 这些无关设置
            File.WriteAllText(store.Path, """
            {
              "detection": { "leaveTimeoutSec": 30 },
              "lock": { "pokeDelayMs": 777 },
              "lockScreen": {
                "components": [
                  {
                    "kind": "background",
                    "backgroundMode": "wallpaperEngineVideo",
                    "backgroundWeVideoPath": "C:\\we\\1\\clip.mp4",
                    "backgroundVideoStretch": "not-a-stretch"
                  }
                ]
              }
            }
            """);

            var settings = store.Load();

            Assert.Equal(30, settings.Detection.LeaveTimeoutSec);
            Assert.Equal(777, settings.Lock.PokeDelayMs);

            var background = Assert.Single(settings.LockScreen.Components, c => c.Kind == ComponentKind.Background);
            Assert.Equal(BackgroundMode.WallpaperEngineVideo, background.BackgroundMode);
            Assert.Equal("UniformToFill", background.BackgroundVideoStretch);

            // 再存一次：写回去的是规范值，坏值不会留在文件里
            store.Save(settings);
            Assert.Contains("\"backgroundVideoStretch\": \"UniformToFill\"", File.ReadAllText(store.Path));
        }
        finally
        {
            Directory.Delete(dir, true);
        }
    }

    // ---------------- 模型赋值 / 复制 ----------------

    [Fact]
    public void Assigning_a_loose_value_normalizes_it()
    {
        var component = new LockScreenComponent();

        component.BackgroundVideoStretch = "uniform";
        Assert.Equal("Uniform", component.BackgroundVideoStretch);

        component.BackgroundVideoStretch = "bogus";
        Assert.Equal("UniformToFill", component.BackgroundVideoStretch);

        component.BackgroundVideoStretch = null!;
        Assert.Equal("UniformToFill", component.BackgroundVideoStretch);
    }

    [Fact]
    public void Clone_copies_the_stretch()
    {
        var original = LockScreenComponentFactory.CreateDefault(ComponentKind.Background);
        original.BackgroundVideoStretch = "Fill";

        var clone = LockScreenComponentFactory.Clone(original);

        Assert.Equal("Fill", clone.BackgroundVideoStretch);
    }
}
