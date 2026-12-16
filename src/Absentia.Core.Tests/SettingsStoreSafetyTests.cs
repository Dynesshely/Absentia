using Absentia.Core;

namespace Absentia.Core.Tests;

public class SettingsStoreSafetyTests
{
    [Fact]
    public void Missing_file_returns_normal_defaults()
    {
        using var temp = new TempFolder("absentia-settings");
        var store = new SettingsStore(temp.Path);

        var settings = store.Load();

        Assert.False(store.LastLoadFailed);
        Assert.False(settings.SafeMode);
        Assert.Null(store.LastBackupPath);
    }

    [Fact]
    public void Corrupt_json_enters_safe_mode_backs_up_and_keeps_original()
    {
        using var temp = new TempFolder("absentia-settings");
        var store = new SettingsStore(temp.Path);
        const string corrupt = "{ this is not json";
        File.WriteAllText(store.Path, corrupt);

        var settings = store.Load();

        Assert.True(store.LastLoadFailed);
        Assert.True(settings.SafeMode);
        Assert.NotNull(store.LastBackupPath);
        Assert.Contains("settings.corrupt-", Path.GetFileName(store.LastBackupPath!));
        Assert.Equal(corrupt, File.ReadAllText(store.LastBackupPath!));
        // 原文件保留：下次启动仍会进安全态，直到用户自己修好 / 删除
        Assert.Equal(corrupt, File.ReadAllText(store.Path));
    }

    [Fact]
    public void Repeated_load_of_same_corrupt_file_reuses_backup()
    {
        using var temp = new TempFolder("absentia-settings");
        var store = new SettingsStore(temp.Path);
        File.WriteAllText(store.Path, "not json");

        store.Load();
        var firstBackup = store.LastBackupPath;
        store.Load();

        Assert.True(store.LastLoadFailed);
        Assert.Equal(firstBackup, store.LastBackupPath);
        Assert.Single(Directory.GetFiles(temp.Path, "settings.corrupt-*.json"));
    }

    [Fact]
    public void Json_null_is_treated_as_corrupt_not_default()
    {
        using var temp = new TempFolder("absentia-settings");
        var store = new SettingsStore(temp.Path);
        File.WriteAllText(store.Path, "null");

        var settings = store.Load();

        Assert.True(store.LastLoadFailed);
        Assert.True(settings.SafeMode);
    }

    [Fact]
    public void Valid_json_loads_as_before_and_is_not_safe_mode()
    {
        using var temp = new TempFolder("absentia-settings");
        var store = new SettingsStore(temp.Path);
        File.WriteAllText(store.Path, "{\"safeMode\":false,\"detection\":{\"leaveTimeoutSec\":7}}");

        var settings = store.Load();

        Assert.False(store.LastLoadFailed);
        Assert.False(settings.SafeMode);
        Assert.Equal(7, settings.Detection.LeaveTimeoutSec);
    }

    [Fact]
    public void Explicit_null_sections_are_normalized()
    {
        using var temp = new TempFolder("absentia-settings");
        var store = new SettingsStore(temp.Path);
        File.WriteAllText(store.Path, "{\"lock\":null,\"camera\":null,\"detection\":null,\"lockScreen\":null}");

        var settings = store.Load();

        Assert.False(store.LastLoadFailed);
        Assert.NotNull(settings.Lock);
        Assert.NotNull(settings.Lock.EscapeSequence);
        Assert.NotEmpty(settings.Lock.EscapeSequence);
        Assert.NotNull(settings.Camera);
        Assert.NotNull(settings.Detection);
        Assert.NotNull(settings.LockScreen);
        Assert.NotNull(settings.LockScreen.Components);
    }

    [Fact]
    public void Save_round_trips_and_leaves_no_temp_file()
    {
        using var temp = new TempFolder("absentia-settings");
        var store = new SettingsStore(temp.Path);
        var settings = new Settings();
        settings.Detection.LeaveTimeoutSec = 42;
        settings.SafeMode = true;

        store.Save(settings);
        var loaded = store.Load();

        Assert.False(store.LastLoadFailed);
        Assert.True(loaded.SafeMode);
        Assert.Equal(42, loaded.Detection.LeaveTimeoutSec);
        Assert.False(File.Exists(store.Path + ".tmp"));
    }
}

public class SafeStateStoreTests
{
    private static readonly DateTime Now = new(2026, 12, 16, 10, 0, 0, DateTimeKind.Utc);

    [Fact]
    public void Enter_activates_safe_state_until_expiry()
    {
        using var temp = new TempFolder("absentia-safety");
        var store = new SafeStateStore(temp.Path, TimeSpan.FromMinutes(30), TimeSpan.FromMinutes(10));

        Assert.False(store.IsActive(Now));

        store.Enter("watchdog", Now);

        Assert.True(store.IsActive(Now.AddMinutes(1)));
        Assert.False(store.IsActive(Now.AddMinutes(31)));
        var state = store.Load();
        Assert.Equal(1, state.ConsecutiveFailures);
        Assert.Equal("watchdog", state.Reason);
        Assert.Equal(Now, state.LastFailureUtc);
    }

    [Fact]
    public void Consecutive_failures_accumulate_then_reset_outside_window()
    {
        using var temp = new TempFolder("absentia-safety");
        var store = new SafeStateStore(temp.Path, TimeSpan.FromMinutes(30), TimeSpan.FromMinutes(10));

        store.Enter("a", Now);
        store.Enter("b", Now.AddMinutes(1));
        Assert.Equal(2, store.Load().ConsecutiveFailures);

        store.Enter("c", Now.AddMinutes(30));
        Assert.Equal(1, store.Load().ConsecutiveFailures);
        Assert.Equal("c", store.Load().Reason);
    }

    [Fact]
    public void Clear_removes_active_safe_state()
    {
        using var temp = new TempFolder("absentia-safety");
        var store = new SafeStateStore(temp.Path);
        store.Enter("x", Now);

        store.Clear();

        Assert.False(store.IsActive(Now));
        Assert.False(File.Exists(store.Path));
    }

    [Fact]
    public void Corrupt_safe_state_file_is_treated_as_no_safe_state()
    {
        using var temp = new TempFolder("absentia-safety");
        var store = new SafeStateStore(temp.Path);
        File.WriteAllText(store.Path, "garbage");

        Assert.False(store.IsActive(Now));
        Assert.Equal(0, store.Load().ConsecutiveFailures);
    }
}
