namespace Absentia.Core;

public static class Log
{
    private static readonly object Gate = new();
    private static string? _directory;

    public static void Init(string directory)
    {
        _directory = directory;
        System.IO.Directory.CreateDirectory(directory);
    }

    public static void Info(string message) => Write("INFO", message);
    public static void Warn(string message) => Write("WARN", message);
    public static void Error(string message) => Write("ERROR", message);

    private static void Write(string level, string message)
    {
        var line = $"{DateTime.Now:yyyy-MM-dd HH:mm:ss.fff} [{level}] {message}";
        System.Diagnostics.Debug.WriteLine(line);

        if (_directory is null)
            return;

        try
        {
            lock (Gate)
            {
                var file = System.IO.Path.Combine(_directory, $"{DateTime.Now:yyyy-MM-dd}.log");
                System.IO.File.AppendAllText(file, line + Environment.NewLine);
            }
        }
        catch
        {
            // 日志失败绝不阻塞主流程
        }
    }
}
