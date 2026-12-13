namespace Absentia.Core.Tests;

/// <summary>
/// 临时目录的 IDisposable 包装（每个用例一个，结束后尽力删除）。
/// 与既有用例里手写 <c>Directory.Delete</c> 的做法等价，只是少写几行 try/finally。
/// </summary>
internal sealed class TempFolder : IDisposable
{
    public TempFolder(string prefix)
    {
        Path = System.IO.Path.Combine(System.IO.Path.GetTempPath(), prefix + "-" + Guid.NewGuid().ToString("N"));
        System.IO.Directory.CreateDirectory(Path);
    }

    public string Path { get; }

    /// <summary>目录下的一个文件路径（不创建文件）。</summary>
    public string File(string name) => System.IO.Path.Combine(Path, name);

    /// <summary>目录下的一个子目录（会创建）。</summary>
    public string SubDirectory(string name)
    {
        var path = File(name);
        System.IO.Directory.CreateDirectory(path);
        return path;
    }

    public void Dispose()
    {
        try
        {
            System.IO.Directory.Delete(Path, true);
        }
        catch
        {
            // 删不掉不影响用例结论（临时目录由系统清理）
        }
    }
}
