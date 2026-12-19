using Absentia.Core;

namespace Absentia.Core.Tests;

public class LockScreenProfileManagerTests
{
    [Fact]
    public void Legacy_settings_load_creates_one_profile_from_lock_screen()
    {
        using var temp = new TempFolder("absentia-profiles");
        var store = new SettingsStore(temp.Path);
        var legacy = new Settings();
        legacy.LockScreen = new LockScreenLayout
        {
            CanvasWidth = 5120,
            CanvasHeight = 2160,
            Components = { new LockScreenComponent { Kind = ComponentKind.Clock, X = 123 } },
        };
        store.Save(legacy);

        var loaded = store.Load();

        Assert.False(store.LastLoadFailed);
        var profile = Assert.Single(loaded.LockScreenProfiles);
        Assert.Equal(profile.Id, loaded.ActiveLockScreenProfileId);
        Assert.Equal(5120, profile.Layout.CanvasWidth);
        Assert.Equal(123, Assert.Single(profile.Layout.Components).X);
        Assert.Same(profile.Layout, loaded.LockScreen);
        Assert.False(string.IsNullOrWhiteSpace(profile.Name));
    }

    [Fact]
    public void Profiles_roundtrip_keeps_all_configs_and_active_selection()
    {
        using var temp = new TempFolder("absentia-profiles");
        var store = new SettingsStore(temp.Path);
        var settings = new Settings();
        LockScreenProfileManager.Ensure(settings);
        var first = settings.LockScreenProfiles[0];
        var copy = LockScreenProfileManager.CreateCopy(settings, "夜间")!;
        copy.Layout.Components.Add(new LockScreenComponent { Kind = ComponentKind.Text, Text = "night" });
        Assert.True(LockScreenProfileManager.Activate(settings, copy.Id));
        store.Save(settings);

        var loaded = store.Load();

        Assert.Equal(2, loaded.LockScreenProfiles.Count);
        Assert.Equal(copy.Id, loaded.ActiveLockScreenProfileId);
        Assert.Equal("夜间", loaded.LockScreenProfiles.Single(p => p.Id == copy.Id).Name);
        Assert.Equal("night", loaded.LockScreenProfiles.Single(p => p.Id == copy.Id).Layout.Components[^1].Text);
        Assert.Same(loaded.LockScreen, loaded.LockScreenProfiles.Single(p => p.Id == copy.Id).Layout);
        Assert.Equal(first.Id, loaded.LockScreenProfiles[0].Id);
    }

    [Fact]
    public void Activate_switches_lock_screen_and_layout_reference()
    {
        var settings = new Settings();
        var first = LockScreenProfileManager.Ensure(settings);
        var second = LockScreenProfileManager.CreateCopy(settings, "第二套")!;
        Assert.Same(first.Layout, settings.LockScreen);

        Assert.True(LockScreenProfileManager.Activate(settings, second.Id));
        Assert.Equal(second.Id, settings.ActiveLockScreenProfileId);
        Assert.Same(second.Layout, settings.LockScreen);
        Assert.True(LockScreenProfileManager.Activate(settings, first.Id));
        Assert.Same(first.Layout, settings.LockScreen);
        Assert.False(LockScreenProfileManager.Activate(settings, "missing-id"));
        Assert.Equal(first.Id, settings.ActiveLockScreenProfileId);
    }

    [Fact]
    public void CreateCopy_deep_clones_components_and_does_not_activate()
    {
        var settings = new Settings();
        var first = LockScreenProfileManager.Ensure(settings);
        var originalClock = first.Layout.Components.Single(c => c.Kind == ComponentKind.Clock);
        var copy = LockScreenProfileManager.CreateCopy(settings, "副本")!;
        var copiedClock = copy.Layout.Components.Single(c => c.Kind == ComponentKind.Clock);

        Assert.NotEqual(first.Id, copy.Id);
        Assert.NotSame(originalClock, copiedClock);
        Assert.Equal(originalClock.X, copiedClock.X);
        Assert.Equal(first.Id, settings.ActiveLockScreenProfileId);

        copiedClock.X += 50;
        Assert.NotEqual(originalClock.X, copiedClock.X);
        Assert.Equal(originalClock.X, first.Layout.Components.Single(c => c.Kind == ComponentKind.Clock).X);
    }

    [Fact]
    public void Delete_rejects_last_profile_and_switches_when_active_is_removed()
    {
        var settings = new Settings();
        var first = LockScreenProfileManager.Ensure(settings);
        Assert.False(LockScreenProfileManager.Delete(settings, first.Id));

        var second = LockScreenProfileManager.CreateCopy(settings, "第二套")!;
        Assert.True(LockScreenProfileManager.Activate(settings, second.Id));
        Assert.True(LockScreenProfileManager.Delete(settings, second.Id));
        Assert.Single(settings.LockScreenProfiles);
        Assert.Equal(first.Id, settings.ActiveLockScreenProfileId);
        Assert.Same(first.Layout, settings.LockScreen);
        Assert.False(LockScreenProfileManager.Delete(settings, "missing-id"));
    }

    [Fact]
    public void Ensure_sanitizes_duplicate_ids_and_blank_names()
    {
        var settings = new Settings();
        settings.LockScreenProfiles =
        [
            new LockScreenProfile { Id = "same", Name = "" },
            new LockScreenProfile { Id = "same", Name = "A" },
            new LockScreenProfile { Id = "", Name = "A" },
        ];
        settings.ActiveLockScreenProfileId = "does-not-exist";

        var active = LockScreenProfileManager.Ensure(settings);

        Assert.Equal(3, settings.LockScreenProfiles.Count);
        Assert.Equal(3, settings.LockScreenProfiles.Select(p => p.Id).Distinct().Count());
        Assert.All(settings.LockScreenProfiles, p => Assert.False(string.IsNullOrWhiteSpace(p.Name)));
        Assert.Equal(settings.LockScreenProfiles[0].Id, settings.ActiveLockScreenProfileId);
        Assert.Same(active.Layout, settings.LockScreen);
    }

    [Fact]
    public void CreateCopy_honors_max_profile_limit()
    {
        var settings = new Settings();
        LockScreenProfileManager.Ensure(settings);
        while (settings.LockScreenProfiles.Count < LockScreenProfileManager.MaxProfiles)
            Assert.NotNull(LockScreenProfileManager.CreateCopy(settings, $"配置 {settings.LockScreenProfiles.Count + 1}"));

        Assert.Null(LockScreenProfileManager.CreateCopy(settings, "too many"));
        Assert.Equal(LockScreenProfileManager.MaxProfiles, settings.LockScreenProfiles.Count);
    }

    [Fact]
    public void MakeUniqueName_appends_suffix_and_respects_max_length()
    {
        var settings = new Settings();
        LockScreenProfileManager.Ensure(settings);
        settings.LockScreenProfiles[0].Name = "夜景";

        Assert.Equal("夜景 (2)", LockScreenProfileManager.MakeUniqueName(settings, " 夜景 "));
        Assert.Equal("夜景 (2)", LockScreenProfileManager.MakeUniqueName(settings, "夜景"));
        var longName = new string('x', LockScreenProfileManager.MaxNameLength + 20);
        Assert.True(LockScreenProfileManager.MakeUniqueName(settings, longName).Length <= LockScreenProfileManager.MaxNameLength);
        Assert.Equal("夜景", LockScreenProfileManager.MakeUniqueName(settings, "夜景", settings.LockScreenProfiles[0].Id));
    }

    [Fact]
    public void Text_style_fields_roundtrip_with_profiles()
    {
        using var temp = new TempFolder("absentia-profiles");
        var store = new SettingsStore(temp.Path);
        var settings = new Settings();
        LockScreenProfileManager.Ensure(settings);
        var text = LockScreenComponentFactory.CreateDefault(ComponentKind.Text);
        settings.LockScreen.Components.Add(text);
        text.Text = "line one\nline two";
        text.Bold = true;
        text.Italic = true;
        text.Underline = true;
        text.Align = "Justify";
        store.Save(settings);

        var loaded = store.Load();
        var reread = loaded.LockScreen.Components.First(c => c.Kind == ComponentKind.Text);

        Assert.Equal("line one\nline two", reread.Text);
        Assert.True(reread.Bold);
        Assert.True(reread.Italic);
        Assert.True(reread.Underline);
        Assert.Equal("Justify", reread.Align);
    }

    [Fact]
    public void Ensure_is_idempotent_and_keeps_ids()
    {
        var settings = new Settings();
        var first = LockScreenProfileManager.Ensure(settings);
        var copy = LockScreenProfileManager.CreateCopy(settings, "B")!;
        var snapshot = settings.LockScreenProfiles.Select(p => p.Id).ToArray();

        LockScreenProfileManager.Ensure(settings);

        Assert.Equal(snapshot, settings.LockScreenProfiles.Select(p => p.Id));
        Assert.Equal(first.Id, settings.ActiveLockScreenProfileId);
        Assert.Contains(copy, settings.LockScreenProfiles);
    }
}
