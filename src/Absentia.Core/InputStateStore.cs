using System.Text.Json;

namespace Absentia.Core;

/// <summary>
/// 键盘布局 / 输入法状态的运行时持久化。
///
/// 刻意不放进 settings.json：这是「锁屏那一刻机器是什么状态」的运行时快照，
/// 不是用户配置；也不应该被设置页的保存动作覆盖。文件落在
/// <c>%LOCALAPPDATA%\Absentia\input-state.json</c>。
/// </summary>
public sealed class InputStateStore
{
    public const string FileName = "input-state.json";

    private static readonly JsonSerializerOptions Json = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
    };

    public InputStateStore(string directory)
    {
        Directory = directory;
        Path = System.IO.Path.Combine(directory, FileName);
    }

    public string Directory { get; }
    public string Path { get; }

    /// <summary>
    /// 读回上次的快照。文件缺失或内容损坏一律返回 <c>null</c>（快照只是「尽力恢复」的输入，
    /// 读不到绝不能让解锁流程抛异常）。
    /// </summary>
    public InputStateSnapshot? Load()
    {
        try
        {
            if (!File.Exists(Path))
                return null;

            var text = File.ReadAllText(Path);
            if (string.IsNullOrWhiteSpace(text))
                return null;

            var snapshot = JsonSerializer.Deserialize<InputStateSnapshot>(text, Json);
            if (snapshot is null)
                return null;

            snapshot.InstalledKlids ??= new List<string>();
            return snapshot;
        }
        catch
        {
            return null;
        }
    }

    /// <summary>写入快照；IO 失败向调用方抛出，由调用方决定是否只记日志。</summary>
    public void Save(InputStateSnapshot snapshot)
    {
        ArgumentNullException.ThrowIfNull(snapshot);

        System.IO.Directory.CreateDirectory(Directory);
        File.WriteAllText(Path, JsonSerializer.Serialize(snapshot, Json));
    }
}
