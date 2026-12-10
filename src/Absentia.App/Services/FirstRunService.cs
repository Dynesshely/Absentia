using System.IO;

namespace Absentia.App.Services;

/// <summary>
/// 首次运行判定：%LOCALAPPDATA%\Absentia\.configured 存在即视为已配置。
/// 标记文件是引导"可重入"的唯一开关，引导完成时写入，删除后下次启动会再次弹出。
/// </summary>
public interface IFirstRunService
{
    string MarkerPath { get; }
    bool IsConfigured { get; }
    void MarkConfigured();
}

public sealed class FirstRunService : IFirstRunService
{
    public const string MarkerFileName = ".configured";

    /// <summary>与 AppHost 一致的数据目录：%LOCALAPPDATA%\Absentia。</summary>
    public static string DataDirectory => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Absentia");

    public string MarkerPath => Path.Combine(DataDirectory, MarkerFileName);

    public bool IsConfigured
    {
        get
        {
            try
            {
                return File.Exists(MarkerPath);
            }
            catch
            {
                return false;
            }
        }
    }

    public void MarkConfigured()
    {
        var dir = DataDirectory;
        Directory.CreateDirectory(dir);
        // 内容只用于人肉排查："什么时候、哪一版完成过引导"
        var text = $"configuredUtc={DateTime.UtcNow:O}{Environment.NewLine}version=0.2.0{Environment.NewLine}";
        File.WriteAllText(MarkerPath, text, new System.Text.UTF8Encoding(false));
    }
}
