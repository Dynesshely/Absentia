using System.Text.Json;
using System.Text.Json.Serialization;
using Absentia.Core;

namespace Absentia.Core.Tests;

public class LockScreenLayoutTests
{
    /// <summary>与 <see cref="SettingsStore"/> 完全一致的序列化选项（camelCase + 枚举写成字符串）。</summary>
    private static readonly JsonSerializerOptions Json = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase) },
    };

    [Fact]
    public void Default_roundtrip_preserves_every_field()
    {
        var original = LockScreenLayout.Default();

        var text = JsonSerializer.Serialize(original, Json);
        var restored = JsonSerializer.Deserialize<LockScreenLayout>(text, Json);

        Assert.NotNull(restored);
        Assert.Equal(original.CanvasWidth, restored!.CanvasWidth);
        Assert.Equal(original.CanvasHeight, restored.CanvasHeight);
        Assert.Equal(original.Components.Count, restored.Components.Count);

        for (var i = 0; i < original.Components.Count; i++)
        {
            var a = original.Components[i];
            var b = restored.Components[i];

            Assert.Equal(a.Id, b.Id);
            Assert.Equal(a.Kind, b.Kind);
            Assert.Equal(a.X, b.X);
            Assert.Equal(a.Y, b.Y);
            Assert.Equal(a.Width, b.Width);
            Assert.Equal(a.Height, b.Height);
            Assert.Equal(a.FontSize, b.FontSize);
            Assert.Equal(a.FontFamily, b.FontFamily);
            Assert.Equal(a.Color, b.Color);
            Assert.Equal(a.Format, b.Format);
            Assert.Equal(a.Text, b.Text);
            Assert.Equal(a.Align, b.Align);
            Assert.Equal(a.Visible, b.Visible);
        }
    }

    [Fact]
    public void Default_covers_the_current_overlay_parts()
    {
        var layout = LockScreenLayout.Default();

        Assert.Equal(3413d, layout.CanvasWidth);
        Assert.Equal(1440d, layout.CanvasHeight);
        Assert.Equal(
            new[]
            {
                ComponentKind.Brand, ComponentKind.Clock, ComponentKind.Date, ComponentKind.Status,
                ComponentKind.Subtitle, ComponentKind.Hint, ComponentKind.ModeLabel,
            },
            layout.Components.Select(c => c.Kind).ToArray());

        Assert.All(layout.Components, c => Assert.True(c.Visible));
        Assert.All(layout.Components, c => Assert.False(string.IsNullOrWhiteSpace(c.Id)));
        Assert.All(layout.Components, c => Assert.False(string.IsNullOrWhiteSpace(c.FontFamily)));

        // Id 必须唯一，编辑器靠它定位元素
        Assert.Equal(layout.Components.Count, layout.Components.Select(c => c.Id).Distinct().Count());

        // 时间格式可解析（渲染层会直接 ToString(Format)）
        var clock = layout.Components.Single(c => c.Kind == ComponentKind.Clock);
        Assert.Equal("HH:mm", clock.Format);
        Assert.Equal("12:34", new DateTime(2026, 12, 12, 12, 34, 0).ToString(clock.Format!));
    }

    [Fact]
    public void Old_settings_without_layout_fall_back_to_default()
    {
        var dir = Path.Combine(Path.GetTempPath(), "absentia-locklayout-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);

        try
        {
            var store = new SettingsStore(dir);
            var path = Path.Combine(dir, "settings.json");
            var expected = LockScreenLayout.Default().Components.Count;

            // 旧配置：完全没有 lockScreen 这一段
            File.WriteAllText(path, "{\"detection\":{\"leaveTimeoutSec\":30}}");
            var legacy = store.Load();
            Assert.NotNull(legacy.LockScreen);
            Assert.Equal(expected, legacy.LockScreen.Components.Count);
            Assert.Equal(30, legacy.Detection.LeaveTimeoutSec);

            // 显式 null 同样不能给渲染层留下空模型
            File.WriteAllText(path, "{\"lockScreen\":null}");
            var explicitNull = store.Load();
            Assert.NotNull(explicitNull.LockScreen);
            Assert.Equal(expected, explicitNull.LockScreen.Components.Count);

            // 保存后能原样读回（settings.json 的 lockScreen 段）
            store.Save(legacy);
            var reloaded = store.Load();
            Assert.Equal(
                legacy.LockScreen.Components.Select(c => c.Id),
                reloaded.LockScreen.Components.Select(c => c.Id));
        }
        finally
        {
            Directory.Delete(dir, true);
        }
    }
}
