using Absentia.Core;

namespace Absentia.Core.Tests;

public class UiStateStoreTests
{
    private static readonly WorkArea Primary = new(0, 0, 1920, 1040);
    private static readonly WorkArea SecondaryLeft = new(-1920, 0, 1920, 1040);

    private static WindowGeometry Resolve(
        double? left, double? top, double? width, double? height,
        params WorkArea[] areas)
        => WindowPlacement.Resolve(left, top, width, height, 1120, 760, 960, 640, areas);

    [Fact]
    public void Missing_file_returns_empty_state()
    {
        using var temp = new TempFolder("absentia-uistate");
        var store = new UiStateStore(temp.Path);

        var state = store.Load();

        Assert.Equal(Path.Combine(temp.Path, "ui-state.json"), store.Path);
        Assert.Null(state.Left);
        Assert.Null(state.Top);
        Assert.Null(state.Width);
        Assert.Null(state.Height);
        Assert.Null(state.Section);
    }

    [Fact]
    public void Save_roundtrips_geometry_and_section_without_touching_settings()
    {
        using var temp = new TempFolder("absentia-uistate");
        var store = new UiStateStore(temp.Path);

        store.Save(new UiState { Left = -1280, Top = 44, Width = 1180, Height = 720, Section = "About" });
        var state = store.Load();

        Assert.Equal(-1280, state.Left);
        Assert.Equal(44, state.Top);
        Assert.Equal(1180, state.Width);
        Assert.Equal(720, state.Height);
        Assert.Equal("About", state.Section);
        Assert.False(File.Exists(Path.Combine(temp.Path, "settings.json")));
        Assert.False(File.Exists(store.Path + ".tmp"));
        Assert.Contains("\"section\": \"About\"", File.ReadAllText(store.Path));
    }

    [Fact]
    public void Save_replaces_existing_state()
    {
        using var temp = new TempFolder("absentia-uistate");
        var store = new UiStateStore(temp.Path);
        store.Save(new UiState { Left = 1, Top = 2, Width = 1000, Height = 700, Section = "Lock" });
        store.Save(new UiState { Left = 10, Top = 20, Width = 1100, Height = 750, Section = "General" });

        var state = store.Load();

        Assert.Equal(10, state.Left);
        Assert.Equal("General", state.Section);
    }

    [Fact]
    public void Corrupt_json_falls_back_to_empty_state_and_keeps_file()
    {
        using var temp = new TempFolder("absentia-uistate");
        var store = new UiStateStore(temp.Path);
        File.WriteAllText(store.Path, "{ not json");

        var state = store.Load();

        Assert.Null(state.Left);
        Assert.Equal("{ not json", File.ReadAllText(store.Path));
    }

    [Fact]
    public void Below_minimum_size_is_raised_and_off_screen_position_is_pulled_back()
    {
        var g = Resolve(5000, 3000, 500, 300, Primary);

        Assert.Equal(960, g.Width);
        Assert.Equal(640, g.Height);
        Assert.Equal(Primary.Right - 960, g.Left);
        Assert.Equal(Primary.Bottom - 640, g.Top);
    }

    [Fact]
    public void Oversized_window_is_clamped_to_work_area()
    {
        var g = Resolve(-100, -100, 4000, 3000, Primary);

        Assert.Equal(0, g.Left);
        Assert.Equal(0, g.Top);
        Assert.Equal(Primary.Width, g.Width);
        Assert.Equal(Primary.Height, g.Height);
    }

    [Fact]
    public void Missing_position_centers_in_primary_work_area()
    {
        var g = Resolve(null, null, null, null, Primary);

        Assert.Equal(1120, g.Width);
        Assert.Equal(760, g.Height);
        Assert.Equal((1920 - 1120) / 2.0, g.Left);
        Assert.Equal((1040 - 760) / 2.0, g.Top);
    }

    [Fact]
    public void NaN_saved_values_fall_back_to_defaults_and_center()
    {
        var g = Resolve(double.NaN, double.NaN, double.NaN, double.NaN, Primary);

        Assert.Equal(1120, g.Width);
        Assert.Equal(760, g.Height);
        Assert.Equal(400, g.Left);
        Assert.Equal(140, g.Top);
    }

    [Fact]
    public void Saved_position_prefers_the_work_area_with_the_largest_overlap()
    {
        // 大部分落在左侧副屏：不能因为 0,0 是主屏而把窗口拉回主屏。
        var g = Resolve(-1800, 100, 1120, 760, Primary, SecondaryLeft);

        Assert.Equal(-1800, g.Left);
        Assert.Equal(100, g.Top);
        Assert.Equal(1120, g.Width);
        Assert.Equal(760, g.Height);
    }

    [Fact]
    public void Removed_monitor_position_is_pulled_into_the_nearest_remaining_work_area()
    {
        // 原先在 +3000 的第三块屏，现在只剩主屏：选最近的主屏并把窗口夹回其右缘内。
        var g = Resolve(3000, 100, 1120, 760, Primary);

        Assert.Equal(Primary.Right - 1120, g.Left);
        Assert.Equal(100, g.Top);
        Assert.Equal(1120, g.Width);
        Assert.Equal(760, g.Height);
    }

    [Fact]
    public void Smaller_resolution_pulls_window_back_inside()
    {
        // 旧屏 2560x1440，新屏 1920x1040：位置和尺寸都应夹回新工作区。
        var g = Resolve(1800, 900, 1400, 900, Primary);

        // 1400x900 仍在新工作区内，不必缩到默认尺寸；把左上角夹回来即可。
        Assert.Equal(Primary.Right - 1400, g.Left);
        Assert.Equal(Primary.Bottom - 900, g.Top);
        Assert.Equal(1400, g.Width);
        Assert.Equal(900, g.Height);
    }

    [Fact]
    public void Work_area_smaller_than_minimum_size_wins()
    {
        var tiny = new WorkArea(0, 0, 800, 500);
        var g = Resolve(100, 100, 1120, 760, tiny);

        Assert.Equal(800, g.Width);
        Assert.Equal(500, g.Height);
        Assert.Equal(0, g.Left);
        Assert.Equal(0, g.Top);
    }

    [Fact]
    public void No_usable_work_area_keeps_the_saved_values()
    {
        var g = Resolve(120, 80, 1000, 700);

        Assert.Equal(120, g.Left);
        Assert.Equal(80, g.Top);
        Assert.Equal(1000, g.Width);
        Assert.Equal(700, g.Height);
    }
}
