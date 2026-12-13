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
    [InlineData("""{"backgroundMode":"transparent"}""", BackgroundMode.Transparent)]
    [InlineData("""{"backgroundMode":"Transparent"}""", BackgroundMode.Transparent)]
    [InlineData("""{"backgroundMode":"ALPHA"}""", BackgroundMode.Transparent)]
    [InlineData("""{"backgroundMode":4}""", BackgroundMode.Transparent)]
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
    public void Transparent_mode_roundtrips_as_the_literal_transparent()
    {
        var dir = Path.Combine(Path.GetTempPath(), "absentia-bg-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);

        try
        {
            var store = new SettingsStore(dir);
            var settings = new Settings();
            settings.LockScreen.Components.Add(new LockScreenComponent
            {
                Kind = ComponentKind.Background,
                BackgroundMode = BackgroundMode.Transparent,
            });

            store.Save(settings);
            Assert.Contains("\"transparent\"", File.ReadAllText(store.Path));

            var reloaded = store.Load();
            var background = Assert.Single(reloaded.LockScreen.Components, c => c.Kind == ComponentKind.Background);
            Assert.Equal(BackgroundMode.Transparent, background.BackgroundMode);

            // 数字写法 4 也认（手写 / 老配置），且不会和已有的 0..3 撞号
            Assert.Equal(BackgroundMode.Transparent, BackgroundModeJsonConverter.Parse("transparent"));
            Assert.Equal("transparent", BackgroundModeJsonConverter.ToJsonValue(BackgroundMode.Transparent));
            Assert.Equal(BackgroundMode.WallpaperEngine, BackgroundModeJsonConverter.Parse("wallpaperEngine"));
            Assert.Equal("wallpaperEngine", BackgroundModeJsonConverter.ToJsonValue(BackgroundMode.WallpaperEngine));
        }
        finally
        {
            Directory.Delete(dir, true);
        }
    }

    [Fact]
    public void Transparent_counts_as_an_active_background_but_draws_nothing()
    {
        var component = Background();
        component.BackgroundMode = BackgroundMode.Transparent;

        // 「生效」= 窗口要切成透明形态；它自己不画像素，所以 C++ 侧的 background 分支写 4=transparent
        Assert.True(LockScreenBackground.IsRenderable(component));
        Assert.Contains("透明", LockScreenBackground.Describe(component));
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

        component.BackgroundMode = BackgroundMode.Transparent;
        Assert.Contains("透明", LockScreenBackground.Describe(component));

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
        original.BackgroundWeVideoPath = @"C:\we\1\a.mp4";
        original.BackgroundColor = "#010203";
        original.BackgroundOpacity = 0.75;
        original.BackgroundBlur = 6;

        var clone = LockScreenComponentFactory.Clone(original);

        Assert.Equal(original.BackgroundMode, clone.BackgroundMode);
        Assert.Equal(original.BackgroundImagePath, clone.BackgroundImagePath);
        Assert.Equal(original.BackgroundWeVideoPath, clone.BackgroundWeVideoPath);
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

    // ---------------- Wallpaper Engine 视频壁纸 ----------------

    [Fact]
    public void Video_wallpaper_mode_roundtrips_with_its_own_path_field()
    {
        var dir = Path.Combine(Path.GetTempPath(), "absentia-bg-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);

        try
        {
            var store = new SettingsStore(dir);
            var settings = new Settings();
            settings.LockScreen.Components.Add(new LockScreenComponent
            {
                Kind = ComponentKind.Background,
                BackgroundMode = BackgroundMode.WallpaperEngineVideo,
                BackgroundWeVideoPath = @"C:\we\431960\3790716675\clip.mp4",
            });

            store.Save(settings);
            var text = File.ReadAllText(store.Path);
            Assert.Contains("\"wallpaperEngineVideo\"", text);
            Assert.Contains("\"backgroundWeVideoPath\"", text);

            var reloaded = store.Load();
            var restored = Assert.Single(reloaded.LockScreen.Components, c => c.Kind == ComponentKind.Background);
            Assert.Equal(BackgroundMode.WallpaperEngineVideo, restored.BackgroundMode);
            Assert.Equal(@"C:\we\431960\3790716675\clip.mp4", restored.BackgroundWeVideoPath);
        }
        finally
        {
            Directory.Delete(dir, true);
        }
    }

    [Theory]
    [InlineData("wallpaperEngineVideo", BackgroundMode.WallpaperEngineVideo)]
    [InlineData("WallpaperEngineVideo", BackgroundMode.WallpaperEngineVideo)]
    [InlineData("wallpaper_engine_video", BackgroundMode.WallpaperEngineVideo)]
    [InlineData("wevideo", BackgroundMode.WallpaperEngineVideo)]
    [InlineData("video", BackgroundMode.WallpaperEngineVideo)]
    [InlineData("wallpaperEngine", BackgroundMode.WallpaperEngine)]
    public void Video_wallpaper_mode_parses_its_aliases(string text, BackgroundMode expected)
    {
        Assert.Equal(expected, BackgroundModeJsonConverter.Parse(text));
    }

    [Fact]
    public void Video_wallpaper_mode_uses_a_distinct_numeric_value()
    {
        Assert.Equal(5, (int)BackgroundMode.WallpaperEngineVideo);
        Assert.Equal("wallpaperEngineVideo", BackgroundModeJsonConverter.ToJsonValue(BackgroundMode.WallpaperEngineVideo));

        var json = """{ "backgroundMode": 5 }""";
        var component = JsonSerializer.Deserialize<LockScreenComponent>(json, Json);
        Assert.Equal(BackgroundMode.WallpaperEngineVideo, component!.BackgroundMode);
    }

    [Fact]
    public void Video_path_must_have_a_supported_extension_and_exist()
    {
        var dir = Path.Combine(Path.GetTempPath(), "absentia-bg-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);

        try
        {
            var mp4 = Path.Combine(dir, "clip.mp4");
            var txt = Path.Combine(dir, "clip.txt");
            File.WriteAllBytes(mp4, [0, 0, 0, 0]);
            File.WriteAllText(txt, "not a video");

            var component = Background();
            component.BackgroundMode = BackgroundMode.WallpaperEngineVideo;

            component.BackgroundWeVideoPath = mp4;
            Assert.Equal(mp4, LockScreenBackground.ResolveVideoPath(component));
            Assert.True(LockScreenBackground.UsesVideoWallpaper(component));

            component.BackgroundWeVideoPath = txt;
            Assert.Null(LockScreenBackground.ResolveVideoPath(component));

            component.BackgroundWeVideoPath = Path.Combine(dir, "missing.mp4");
            Assert.Null(LockScreenBackground.ResolveVideoPath(component));

            component.BackgroundWeVideoPath = "  ";
            Assert.Null(LockScreenBackground.ResolveVideoPath(component));

            component.BackgroundWeVideoPath = @"C:\bad*name\a.mp4";
            Assert.Null(LockScreenBackground.ResolveVideoPath(component));

            Assert.Null(LockScreenBackground.ResolveVideoPath(null));
        }
        finally
        {
            Directory.Delete(dir, true);
        }
    }

    [Theory]
    [InlineData("mp4", true)]
    [InlineData("MP4", true)]
    [InlineData("webm", true)]
    [InlineData("mkv", false)]
    [InlineData("png", false)]
    [InlineData("", false)]
    [InlineData(null, false)]
    public void Supported_video_extensions_are_case_insensitive(string? extension, bool expected)
    {
        Assert.Equal(expected, LockScreenBackground.HasSupportedVideoExtension(extension is null ? null : "x." + extension));
    }

    [Fact]
    public void Video_preview_image_is_found_next_to_the_video()
    {
        var dir = Path.Combine(Path.GetTempPath(), "absentia-bg-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);

        try
        {
            var mp4 = Path.Combine(dir, "clip.mp4");
            File.WriteAllBytes(mp4, [0]);

            var component = Background();
            component.BackgroundMode = BackgroundMode.WallpaperEngineVideo;
            component.BackgroundWeVideoPath = mp4;

            // 没有预览图时返回 null（编辑器画布退回纯色）
            Assert.Null(LockScreenBackground.ResolveVideoPreviewPath(component));

            var jpg = Path.Combine(dir, "preview.jpg");
            File.WriteAllBytes(jpg, [0]);
            Assert.Equal(jpg, LockScreenBackground.ResolveVideoPreviewPath(component));

            // gif 优先（WE 的动态预览）
            var gif = Path.Combine(dir, "preview.gif");
            File.WriteAllBytes(gif, [0]);
            Assert.Equal(gif, LockScreenBackground.ResolveVideoPreviewPath(component));
        }
        finally
        {
            Directory.Delete(dir, true);
        }
    }

    [Fact]
    public void UsesVideoWallpaper_requires_visibility_and_the_video_mode()
    {
        var component = Background();

        component.BackgroundMode = BackgroundMode.WallpaperEngineVideo;
        Assert.True(LockScreenBackground.UsesVideoWallpaper(component));

        component.Visible = false;
        Assert.False(LockScreenBackground.UsesVideoWallpaper(component));

        component.Visible = true;
        component.BackgroundMode = BackgroundMode.WallpaperEngine;
        Assert.False(LockScreenBackground.UsesVideoWallpaper(component));

        component.Kind = ComponentKind.Text;
        component.BackgroundMode = BackgroundMode.WallpaperEngineVideo;
        Assert.False(LockScreenBackground.UsesVideoWallpaper(component));

        Assert.False(LockScreenBackground.UsesVideoWallpaper(null));
    }

    [Fact]
    public void Describe_explains_the_video_wallpaper_mode()
    {
        var component = Background();
        component.BackgroundMode = BackgroundMode.WallpaperEngineVideo;
        component.BackgroundWeVideoPath = @"C:\missing\clip.mp4";

        Assert.Contains("退回纯色", LockScreenBackground.Describe(component));
    }
}
