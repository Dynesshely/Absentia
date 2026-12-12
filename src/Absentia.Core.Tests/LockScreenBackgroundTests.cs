using System.Text.Json;
using System.Text.Json.Serialization;
using Absentia.Core;

namespace Absentia.Core.Tests;

/// <summary>
/// 背景组件（<see cref="ComponentKind.Background"/>）的纯数据规则。
/// 重点覆盖「旧配置没有这些字段时行为不变」与「写错 backgroundMode 不能把整份配置打回默认值」。
/// </summary>
public class LockScreenBackgroundTests
{
    /// <summary>与 <see cref="SettingsStore"/> 完全一致的序列化选项（含背景模式的专用转换器）。</summary>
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

    private static LockScreenComponent Background(params LockScreenComponent[] extra)
    {
        var layout = new LockScreenLayout { Components = { new LockScreenComponent { Kind = ComponentKind.Background } } };
        layout.Components.AddRange(extra);
        return layout.Components[0];
    }

    [Fact]
    public void New_background_component_defaults_to_not_rendering()
    {
        var component = new LockScreenComponent { Kind = ComponentKind.Background };

        Assert.Equal(BackgroundMode.None, component.BackgroundMode);
        Assert.Equal(LockScreenBackground.DefaultColor, component.BackgroundColor);
        Assert.Equal(1.0, component.BackgroundOpacity);
        Assert.Equal(0.0, component.BackgroundBlur);
        Assert.Null(component.BackgroundImagePath);
        Assert.False(LockScreenBackground.IsRenderable(component));
    }

    [Fact]
    public void Old_settings_without_background_fields_keep_the_previous_behaviour()
    {
        var dir = Path.Combine(Path.GetTempPath(), "absentia-bg-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);

        try
        {
            var store = new SettingsStore(dir);
            // 加背景之前的 settings.json：组件里没有 backgroundMode / backgroundColor 等字段
            var legacy = """
            {
              "detection": { "leaveTimeoutSec": 30 },
              "lockScreen": {
                "canvasWidth": 3413,
                "canvasHeight": 1440,
                "components": [
                  { "id": "abc", "kind": "clock", "x": 64, "y": 592, "width": 400, "height": 92,
                    "fontSize": 64, "color": "#E7E9EC", "format": "HH:mm", "align": "Left", "visible": true }
                ]
              }
            }
            """;
            File.WriteAllText(store.Path, legacy);

            var settings = store.Load();

            Assert.Equal(30, settings.Detection.LeaveTimeoutSec);
            var clock = Assert.Single(settings.LockScreen.Components);
            Assert.Equal(ComponentKind.Clock, clock.Kind);
            Assert.Equal(BackgroundMode.None, clock.BackgroundMode);
            Assert.Null(clock.BackgroundImagePath);
            Assert.Equal(LockScreenBackground.DefaultColor, clock.BackgroundColor);
            Assert.Equal(1.0, clock.BackgroundOpacity);
            Assert.Equal(0.0, clock.BackgroundBlur);
            Assert.Null(LockScreenBackground.Find(settings.LockScreen));
        }
        finally
        {
            Directory.Delete(dir, true);
        }
    }

    [Fact]
    public void Background_fields_roundtrip_through_settings_json()
    {
        var dir = Path.Combine(Path.GetTempPath(), "absentia-bg-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);

        try
        {
            var store = new SettingsStore(dir);
            var settings = new Settings();
            var background = new LockScreenComponent
            {
                Kind = ComponentKind.Background,
                BackgroundMode = BackgroundMode.WallpaperEngine,
                BackgroundImagePath = @"C:\pics\wall.png",
                BackgroundColor = "#12202F",
                BackgroundOpacity = 0.42,
                BackgroundBlur = 12.5,
            };
            settings.LockScreen.Components.Add(background);

            store.Save(settings);
            var text = File.ReadAllText(store.Path);
            Assert.Contains("\"wallpaperEngine\"", text);

            var reloaded = store.Load();
            var restored = Assert.Single(reloaded.LockScreen.Components, c => c.Kind == ComponentKind.Background);
            Assert.Equal(ComponentKind.Background, restored.Kind);
            Assert.Equal(BackgroundMode.WallpaperEngine, restored.BackgroundMode);
            Assert.Equal(@"C:\pics\wall.png", restored.BackgroundImagePath);
            Assert.Equal("#12202F", restored.BackgroundColor);
            Assert.Equal(0.42, restored.BackgroundOpacity);
            Assert.Equal(12.5, restored.BackgroundBlur);
        }
        finally
        {
            Directory.Delete(dir, true);
        }
    }

    [Theory]
    [InlineData("""{"backgroundMode":"image"}""", BackgroundMode.Image)]
    [InlineData("""{"backgroundMode":"wallpaperEngine"}""", BackgroundMode.WallpaperEngine)]
    [InlineData("""{"backgroundMode":"wallpaper_engine"}""", BackgroundMode.WallpaperEngine)]
    [InlineData("""{"backgroundMode":"COLOR"}""", BackgroundMode.Color)]
    [InlineData("""{"backgroundMode":"  none  "}""", BackgroundMode.None)]
    [InlineData("""{"backgroundMode":"壁纸"}""", BackgroundMode.None)]
    [InlineData("""{"backgroundMode":null}""", BackgroundMode.None)]
    [InlineData("""{"backgroundMode":2}""", BackgroundMode.Image)]
    [InlineData("{}", BackgroundMode.None)]
    public void Unknown_or_malformed_background_mode_falls_back_to_none(string json, BackgroundMode expected)
    {
        var component = JsonSerializer.Deserialize<LockScreenComponent>(json, Json);

        Assert.NotNull(component);
        Assert.Equal(expected, component!.BackgroundMode);
    }

    [Fact]
    public void A_typo_in_background_mode_does_not_reset_the_whole_settings_file()
    {
        var dir = Path.Combine(Path.GetTempPath(), "absentia-bg-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);

        try
        {
            var store = new SettingsStore(dir);
            File.WriteAllText(store.Path, """
            {
              "detection": { "leaveTimeoutSec": 45, "returnGraceSec": 2.5 },
              "lockScreen": {
                "components": [
                  { "kind": "background", "backgroundMode": "wallpapperEngine" }
                ]
              }
            }
            """);

            var settings = store.Load();

            // 关键：手写错一个枚举值不能让 leaveTimeoutSec 回到 20
            Assert.Equal(45, settings.Detection.LeaveTimeoutSec);
            Assert.Equal(2.5, settings.Detection.ReturnGraceSec);
            var background = Assert.Single(settings.LockScreen.Components);
            Assert.Equal(ComponentKind.Background, background.Kind);
            Assert.Equal(BackgroundMode.None, background.BackgroundMode);
        }
        finally
        {
            Directory.Delete(dir, true);
        }
    }

    [Fact]
    public void Find_returns_the_first_visible_background_only()
    {
        var hidden = new LockScreenComponent { Kind = ComponentKind.Background, Visible = false };
        var first = new LockScreenComponent { Kind = ComponentKind.Background };
        var second = new LockScreenComponent { Kind = ComponentKind.Background };

        var layout = new LockScreenLayout
        {
            Components =
            {
                new LockScreenComponent { Kind = ComponentKind.Clock },
                hidden,
                first,
                second,
            },
        };

        Assert.Same(first, LockScreenBackground.Find(layout));
        Assert.Null(LockScreenBackground.Find(new LockScreenLayout()));
        Assert.Null(LockScreenBackground.Find(null));
    }

    [Fact]
    public void IsRenderable_follows_mode_and_visibility()
    {
        var component = Background();

        component.BackgroundMode = BackgroundMode.Color;
        Assert.True(LockScreenBackground.IsRenderable(component));

        component.Visible = false;
        Assert.False(LockScreenBackground.IsRenderable(component));

        component.Visible = true;
        component.Kind = ComponentKind.Text;
        Assert.False(LockScreenBackground.IsRenderable(component));

        Assert.False(LockScreenBackground.IsRenderable(null));
    }

    [Fact]
    public void Image_path_must_have_a_supported_extension_and_exist()
    {
        var dir = Path.Combine(Path.GetTempPath(), "absentia-bg-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);

        try
        {
            var png = Path.Combine(dir, "wall.png");
            var txt = Path.Combine(dir, "wall.txt");
            File.WriteAllBytes(png, [1, 2, 3]);
            File.WriteAllText(txt, "not an image");

            var component = Background();

            component.BackgroundMode = BackgroundMode.Image;
            component.BackgroundImagePath = png;
            Assert.Equal(png, LockScreenBackground.ResolveImagePath(component));

            component.BackgroundImagePath = txt;
            Assert.Null(LockScreenBackground.ResolveImagePath(component));

            component.BackgroundImagePath = Path.Combine(dir, "missing.jpg");
            Assert.Null(LockScreenBackground.ResolveImagePath(component));

            component.BackgroundImagePath = "  ";
            Assert.Null(LockScreenBackground.ResolveImagePath(component));

            component.BackgroundImagePath = @"C:\bad*name\a.png";
            Assert.Null(LockScreenBackground.ResolveImagePath(component));
        }
        finally
        {
            Directory.Delete(dir, true);
        }
    }

    [Theory]
    [InlineData("png", true)]
    [InlineData("JPG", true)]
    [InlineData("jpeg", true)]
    [InlineData("bmp", true)]
    [InlineData("gif", true)]
    [InlineData("webp", true)]
    [InlineData("svg", false)]
    [InlineData("txt", false)]
    [InlineData("", false)]
    [InlineData(null, false)]
    public void Supported_image_extensions_are_case_insensitive(string? path, bool expected)
    {
        Assert.Equal(expected, LockScreenBackground.HasSupportedImageExtension(path is null ? null : "x." + path));
    }

    [Theory]
    [InlineData("#0B0D10", "#0B0D10")]
    [InlineData("#0b0d10", "#0B0D10")]
    [InlineData("0B0D10", "#0B0D10")]
    [InlineData("#11223344", "#11223344")]
    [InlineData("#abc", "#ABC")]
    [InlineData("", LockScreenBackground.DefaultColor)]
    [InlineData(null, LockScreenBackground.DefaultColor)]
    [InlineData("#12345", LockScreenBackground.DefaultColor)]
    [InlineData("#GGGGGG", LockScreenBackground.DefaultColor)]
    [InlineData("红色", LockScreenBackground.DefaultColor)]
    public void Normalize_color_falls_back_to_the_default(string? input, string expected)
    {
        Assert.Equal(expected, LockScreenBackground.NormalizeColor(input));
    }

    [Theory]
    [InlineData(0.0, 0.0)]
    [InlineData(0.5, 0.5)]
    [InlineData(1.0, 1.0)]
    [InlineData(-1.0, 0.0)]
    [InlineData(2.0, 1.0)]
    [InlineData(double.NaN, 1.0)]
    public void Opacity_is_clamped(double input, double expected)
    {
        Assert.Equal(expected, LockScreenBackground.ClampOpacity(input));
    }

    [Theory]
    [InlineData(0.0, 0.0)]
    [InlineData(8.0, 8.0)]
    [InlineData(-4.0, 0.0)]
    [InlineData(1000.0, LockScreenBackground.MaxBlur)]
    [InlineData(double.NaN, 0.0)]
    public void Blur_is_clamped(double input, double expected)
    {
        Assert.Equal(expected, LockScreenBackground.ClampBlur(input));
    }

    [Fact]
    public void Describe_explains_every_mode()
    {
        var component = Background();

        component.BackgroundMode = BackgroundMode.None;
        Assert.Equal("不画背景", LockScreenBackground.Describe(component));

        component.BackgroundMode = BackgroundMode.Color;
        component.BackgroundColor = "#123456";
        Assert.Contains("#123456", LockScreenBackground.Describe(component));

        component.BackgroundMode = BackgroundMode.Image;
        component.BackgroundImagePath = @"C:\missing\wall.png";
        Assert.Contains("退回纯色", LockScreenBackground.Describe(component));

        component.BackgroundMode = BackgroundMode.WallpaperEngine;
        Assert.Contains("Wallpaper Engine", LockScreenBackground.Describe(component));

        Assert.Equal("没有背景组件", LockScreenBackground.Describe(null));
    }

    [Fact]
    public void Factory_create_default_gives_a_selectable_marker_with_rendering_enabled()
    {
        var component = LockScreenComponentFactory.CreateDefault(ComponentKind.Background);

        Assert.Equal(ComponentKind.Background, component.Kind);
        Assert.Equal(BackgroundMode.Color, component.BackgroundMode);
        Assert.Equal(LockScreenBackground.DefaultColor, component.BackgroundColor);
        Assert.Equal(1.0, component.BackgroundOpacity);
        Assert.Equal(0.0, component.BackgroundBlur);
        Assert.True(component.Width > 0 && component.Height > 0);
    }

    [Fact]
    public void Clone_copies_background_fields()
    {
        var original = LockScreenComponentFactory.CreateDefault(ComponentKind.Background);
        original.BackgroundMode = BackgroundMode.Image;
        original.BackgroundImagePath = @"C:\pics\a.png";
        original.BackgroundColor = "#010203";
        original.BackgroundOpacity = 0.75;
        original.BackgroundBlur = 6;

        var clone = LockScreenComponentFactory.Clone(original);

        Assert.Equal(original.BackgroundMode, clone.BackgroundMode);
        Assert.Equal(original.BackgroundImagePath, clone.BackgroundImagePath);
        Assert.Equal(original.BackgroundColor, clone.BackgroundColor);
        Assert.Equal(original.BackgroundOpacity, clone.BackgroundOpacity);
        Assert.Equal(original.BackgroundBlur, clone.BackgroundBlur);
    }

    [Fact]
    public void Default_layout_does_not_ship_a_background_component()
    {
        // 默认布局保持「没有背景」：加背景必须由用户显式添加，旧用户升级后界面不变
        Assert.DoesNotContain(LockScreenLayout.Default().Components, c => c.Kind == ComponentKind.Background);
    }
}
