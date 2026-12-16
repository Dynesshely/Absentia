using System.Text.Json;

namespace Absentia.Core;

/// <summary>熔断安全态的持久化模型（%LOCALAPPDATA%\Absentia\safety-state.json）。</summary>
public sealed class SafetyState
{
    public int ConsecutiveFailures { get; set; }
    public DateTime? LastFailureUtc { get; set; }
    public DateTime? SafeUntilUtc { get; set; }
    public string? Reason { get; set; }
}

/// <summary>
/// 安全态（熔断）的读写。异常循环 / UI 线程看门狗 / 配置损坏时写入，
/// 启动时若仍在有效期内就只记录状态，不启用遮罩、输入拦截和系统锁屏。
/// 纯用户级文件，不碰仓库、不覆盖 settings.json。
/// </summary>
public sealed class SafeStateStore
{
    private static readonly JsonSerializerOptions Json = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
    };

    private readonly TimeSpan _duration;
    private readonly TimeSpan _failureWindow;

    public SafeStateStore(string directory, TimeSpan? duration = null, TimeSpan? failureWindow = null)
    {
        Directory = directory;
        Path = System.IO.Path.Combine(directory, "safety-state.json");
        _duration = duration ?? TimeSpan.FromMinutes(30);
        _failureWindow = failureWindow ?? TimeSpan.FromMinutes(10);
    }

    public string Directory { get; }
    public string Path { get; }

    public SafetyState Load()
    {
        try
        {
            if (!File.Exists(Path))
                return new SafetyState();
            return JsonSerializer.Deserialize<SafetyState>(File.ReadAllText(Path), Json) ?? new SafetyState();
        }
        catch
        {
            // 安全态文件本身损坏时不能反过来把应用拖死；当作没有安全态处理。
            return new SafetyState();
        }
    }

    public bool IsActive(DateTime now) => Load().SafeUntilUtc is { } until && until > now;

    /// <summary>记录一次故障并延长安全态。</summary>
    public void Enter(string reason, DateTime now)
    {
        var state = Load();
        if (state.LastFailureUtc is { } last && now - last > _failureWindow)
            state.ConsecutiveFailures = 0;
        state.ConsecutiveFailures++;
        state.LastFailureUtc = now;
        state.SafeUntilUtc = now + _duration;
        state.Reason = reason;

        try
        {
            System.IO.Directory.CreateDirectory(Directory);
            File.WriteAllText(Path, JsonSerializer.Serialize(state, Json));
        }
        catch (Exception ex)
        {
            Log.Error("写入安全态失败：" + ex.Message);
        }
    }

    /// <summary>用户明确重新启用保护时清零（托盘 / 设置里手动恢复用）。</summary>
    public void Clear()
    {
        try
        {
            if (File.Exists(Path))
                File.Delete(Path);
        }
        catch (Exception ex)
        {
            Log.Warn("清除安全态失败：" + ex.Message);
        }
    }
}
