using System.ComponentModel;
using System.Text.Json.Serialization;
using Absentia.Core.Localization;

namespace Absentia.Core;

/// <summary>
/// 一套具名的锁屏布局配置。用户可以保存多套（例如「工作」「晚上」），在设置页、编辑器和托盘菜单里切换。
/// </summary>
public sealed class LockScreenProfile : INotifyPropertyChanged
{
    private string _name = string.Empty;

    /// <summary>稳定标识（GUID）。设置页 ComboBox 和托盘菜单用 Id 指向这一套配置。</summary>
    public string Id { get; set; } = Guid.NewGuid().ToString("N");

    /// <summary>用户可见名称；可重命名。</summary>
    public string Name
    {
        get => _name;
        set
        {
            var next = value ?? string.Empty;
            if (_name == next)
                return;
            _name = next;
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Name)));
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(DisplayName)));
        }
    }

    /// <summary>这套配置的布局内容。当前激活配置的 Layout 同时挂在 Settings.LockScreen 上供旧代码 / C++ 读取。</summary>
    public LockScreenLayout Layout { get; set; } = new();

    /// <summary>给现有 DisplayNameItemTemplate 的绑定用（ComboBox 的 ItemTemplate 读 DisplayName）。</summary>
    [JsonIgnore]
    public string DisplayName => Name;

    public event PropertyChangedEventHandler? PropertyChanged;
}

/// <summary>
/// 多套锁屏配置的规范化与操作（纯逻辑，便于测试）。
/// <para>
/// 兼容性：旧版 settings.json 只有 <c>lockScreen</c>，没有 profiles / active id。
/// <see cref="Ensure"/> 会把旧布局迁移成第一套配置（「默认锁屏」），并让 <c>settings.LockScreen</c>
/// 始终指向当前激活配置的 Layout —— 渲染 / C++ / 现有调用方无需知道多配置的存在。
/// </para>
/// </summary>
public static class LockScreenProfileManager
{
    /// <summary>最多保存多少套配置（避免托盘菜单无限长）。</summary>
    public const int MaxProfiles = 20;

    /// <summary>配置名的最大长度（按 .NET string 的 UTF-16 长度算，UI 同步限制）。</summary>
    public const int MaxNameLength = 40;

    /// <summary>确保 profiles / active id / LockScreen 三者一致，返回当前激活的配置。</summary>
    public static LockScreenProfile Ensure(Settings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);

        var profiles = settings.LockScreenProfiles ??= new List<LockScreenProfile>();
        profiles.RemoveAll(static p => p is null);

        var usedIds = new HashSet<string>(StringComparer.Ordinal);
        var usedNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var unnamed = CoreLoc.Get("settings.layout.profiles.unnamed", "未命名锁屏");
        var defaultName = CoreLoc.Get("settings.layout.profiles.defaultName", "默认锁屏");

        foreach (var profile in profiles)
        {
            if (string.IsNullOrWhiteSpace(profile.Id) || !usedIds.Add(profile.Id))
            {
                profile.Id = Guid.NewGuid().ToString("N");
                usedIds.Add(profile.Id);
            }

            profile.Layout ??= LockScreenLayout.Default();
            profile.Layout.Components ??= new List<LockScreenComponent>();

            var baseName = string.IsNullOrWhiteSpace(profile.Name) ? unnamed : profile.Name.Trim();
            if (baseName.Length > MaxNameLength)
                baseName = baseName[..MaxNameLength].TrimEnd();
            var name = baseName;
            for (var n = 2; !usedNames.Add(name); n++)
                name = TruncateForSuffix(baseName, $" ({n})");
            if (!string.Equals(profile.Name, name, StringComparison.Ordinal))
                profile.Name = name;
        }

        if (profiles.Count == 0)
        {
            var legacy = settings.LockScreen ?? LockScreenLayout.Default();
            legacy.Components ??= new List<LockScreenComponent>();
            var first = new LockScreenProfile { Name = defaultName, Layout = legacy };
            profiles.Add(first);
            settings.ActiveLockScreenProfileId = first.Id;
        }

        var active = profiles.FirstOrDefault(p => p.Id == settings.ActiveLockScreenProfileId);
        if (active is null)
        {
            active = profiles[0];
            settings.ActiveLockScreenProfileId = active.Id;
        }

        settings.LockScreen = active.Layout;
        return active;
    }

    /// <summary>按 id 找配置；不修改任何东西。</summary>
    public static LockScreenProfile? Find(Settings settings, string? id)
        => id is null ? null : settings.LockScreenProfiles?.FirstOrDefault(p => p.Id == id);

    /// <summary>切换当前使用的配置，并让 Settings.LockScreen 同步指向它的 Layout。</summary>
    public static bool Activate(Settings settings, string? id)
    {
        Ensure(settings);
        var target = Find(settings, id);
        if (target is null)
            return false;
        settings.ActiveLockScreenProfileId = target.Id;
        settings.LockScreen = target.Layout;
        return true;
    }

    /// <summary>深拷贝一套配置（按当前激活配置的 Layout）。不改 active；调用方决定是否 Activate。</summary>
    public static LockScreenProfile? CreateCopy(Settings settings, string? requestedName = null)
    {
        var active = Ensure(settings);
        if (settings.LockScreenProfiles.Count >= MaxProfiles)
            return null;

        var name = MakeUniqueName(settings, requestedName ?? active.Name + " 2");
        var copy = new LockScreenProfile
        {
            Id = Guid.NewGuid().ToString("N"),
            Name = name,
            Layout = CloneLayout(active.Layout),
        };
        settings.LockScreenProfiles.Add(copy);
        return copy;
    }

    /// <summary>删除一套配置；若删的是当前激活的，自动切到相邻的一套。最后一套不能删。</summary>
    public static bool Delete(Settings settings, string? id)
    {
        Ensure(settings);
        var profiles = settings.LockScreenProfiles;
        if (profiles.Count <= 1)
            return false;
        var index = profiles.FindIndex(p => p.Id == id);
        if (index < 0)
            return false;

        var wasActive = settings.ActiveLockScreenProfileId == id;
        profiles.RemoveAt(index);
        if (wasActive)
        {
            var next = profiles[Math.Min(index, profiles.Count - 1)];
            settings.ActiveLockScreenProfileId = next.Id;
            settings.LockScreen = next.Layout;
        }

        return true;
    }

    /// <summary>把一套新的布局写回当前激活配置，并同步 Settings.LockScreen。</summary>
    public static void SetActiveLayout(Settings settings, LockScreenLayout layout)
    {
        var active = Ensure(settings);
        active.Layout = layout;
        settings.LockScreen = layout;
    }

    /// <summary>返回不与现有配置重名的名字（会加 (2)/(3)… 后缀并截断到长度上限）。</summary>
    public static string MakeUniqueName(Settings settings, string? requestedName, string? exceptId = null)
    {
        var baseName = string.IsNullOrWhiteSpace(requestedName)
            ? CoreLoc.Get("settings.layout.profiles.unnamed", "未命名锁屏")
            : requestedName.Trim();
        if (baseName.Length > MaxNameLength)
            baseName = baseName[..MaxNameLength].TrimEnd();

        var existing = (settings.LockScreenProfiles ?? new List<LockScreenProfile>())
            .Where(p => p is not null && p.Id != exceptId)
            .Select(p => p.Name)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        var name = baseName;
        for (var n = 2; existing.Contains(name); n++)
            name = TruncateForSuffix(baseName, $" ({n})");
        return name;
    }

    /// <summary>深拷贝布局（组件全部 Clone，避免两套配置共享同一个组件实例）。</summary>
    public static LockScreenLayout CloneLayout(LockScreenLayout source)
    {
        var copy = new LockScreenLayout
        {
            CanvasWidth = source.CanvasWidth,
            CanvasHeight = source.CanvasHeight,
            Components = new List<LockScreenComponent>(),
        };
        if (source.Components is not null)
            foreach (var component in source.Components)
                copy.Components.Add(LockScreenComponentFactory.Clone(component));
        return copy;
    }

    private static string TruncateForSuffix(string baseName, string suffix)
    {
        var room = Math.Max(1, MaxNameLength - suffix.Length);
        return baseName[..Math.Min(baseName.Length, room)].TrimEnd() + suffix;
    }
}
