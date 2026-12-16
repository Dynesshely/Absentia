using System.Text.Json;

namespace Absentia.Core;

/// <summary>
/// 设置窗口的界面记忆（%LOCALAPPDATA%\Absentia\ui-state.json）：
/// 窗口位置 / 尺寸与最后打开的分组。独立文件，不参与 settings.json 的「保存 / 取消」语义，
/// 旧版没有这个文件时按第一次打开处理（CenterScreen）。
/// </summary>
public sealed class UiState
{
    public double? Left { get; set; }
    public double? Top { get; set; }
    public double? Width { get; set; }
    public double? Height { get; set; }

    /// <summary>最后打开的分组（SettingsSection 的枚举名，如 "About"）。</summary>
    public string? Section { get; set; }
}

/// <summary>ui-state.json 的读写（非空、损坏时回退默认）。</summary>
public sealed class UiStateStore
{
    private static readonly JsonSerializerOptions Json = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
    };

    public UiStateStore(string directory)
    {
        Directory = directory;
        Path = System.IO.Path.Combine(directory, "ui-state.json");
    }

    public string Directory { get; }
    public string Path { get; }

    /// <summary>没有记录 / JSON 损坏时都返回空状态（= 不恢复，走默认居中）。</summary>
    public UiState Load()
    {
        try
        {
            if (!File.Exists(Path))
                return new UiState();

            return JsonSerializer.Deserialize<UiState>(File.ReadAllText(Path), Json) ?? new UiState();
        }
        catch (Exception ex)
        {
            Log.Warn("ui-state.json 解析失败，忽略窗口记忆：" + ex.Message);
            return new UiState();
        }
    }

    /// <summary>窗口关闭时落盘；写失败只记日志，不影响关窗。</summary>
    public void Save(UiState state)
    {
        try
        {
            System.IO.Directory.CreateDirectory(Directory);
            var temp = Path + ".tmp";
            try
            {
                File.WriteAllText(temp, JsonSerializer.Serialize(state, Json));
                File.Move(temp, Path, overwrite: true);
            }
            finally
            {
                try
                {
                    if (File.Exists(temp))
                        File.Delete(temp);
                }
                catch
                {
                    // 临时文件删不掉不影响已完成的保存
                }
            }
        }
        catch (Exception ex)
        {
            Log.Warn("写入 ui-state.json 失败：" + ex.Message);
        }
    }
}
