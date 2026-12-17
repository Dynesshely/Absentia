using System.Globalization;

namespace Absentia.Core;

public static class Log
{
    private static readonly object Gate = new();
    private static string? _directory;

    public static void Init(string directory)
    {
        _directory = directory;
        try
        {
            System.IO.Directory.CreateDirectory(directory);
        }
        catch
        {
            // 日志目录建不出来也不能阻塞主流程
        }
    }

    /// <summary>
    /// 按 <see cref="LoggingSettings.KeepDays"/> 清理目录顶层的日期日志（只在启动时调用一次）。
    /// 只处理文件名恰为 <c>yyyy-MM-dd.log</c> 的文件；保留窗口包含今天，KeepDays=7 即保留
    /// 今天和此前 6 天的日期日志。KeepDays 小于 1 按 1 处理（至少保留今天）。
    /// 目录不存在 / 枚举失败 / 单个文件删不掉都静默跳过，绝不抛出。
    /// </summary>
    /// <returns>实际删除的文件数。</returns>
    public static int PruneOldLogs(string directory, int keepDays)
        => PruneOldLogs(directory, keepDays, DateTime.Now);

    /// <summary>同上；now 可注入，方便测试跨日历日的保留边界。</summary>
    public static int PruneOldLogs(string directory, int keepDays, DateTime now)
    {
        var removed = 0;
        try
        {
            if (string.IsNullOrEmpty(directory) || !System.IO.Directory.Exists(directory))
                return 0;

            var days = Math.Clamp(keepDays, 1, 36500);
            var cutoff = now.Date.AddDays(-(days - 1));
            foreach (var file in System.IO.Directory.EnumerateFiles(directory, "*.log", System.IO.SearchOption.TopDirectoryOnly))
            {
                try
                {
                    var name = System.IO.Path.GetFileName(file);
                    if (name.Length != "yyyy-MM-dd.log".Length)
                        continue;
                    if (!DateTime.TryParseExact(name.Substring(0, 10), "yyyy-MM-dd",
                            CultureInfo.InvariantCulture, DateTimeStyles.None, out var day)
                        || day.Date >= cutoff)
                    {
                        continue;
                    }

                    System.IO.File.Delete(file);
                    removed++;
                }
                catch
                {
                    // 单个文件删不掉（被占用 / 无权限）不影响其它文件，也绝不阻塞启动
                }
            }
        }
        catch
        {
            // 枚举失败（无权限 / 目录被并发删除）同样静默
        }
        return removed;
    }

    /// <summary>
    /// 把启动时读到的设置接到清理逻辑上。必须在 <see cref="Init"/> 之后调用。
    /// 实际删除过文件时写一条日志；返回删除的文件数。
    /// </summary>
    public static int ApplyRetention(int keepDays)
    {
        var directory = _directory;
        if (directory is null)
            return 0;

        var removed = PruneOldLogs(directory, keepDays);
        if (removed > 0)
        {
            var days = Math.Clamp(keepDays, 1, 36500);
            Info($"日志保留：KeepDays={days}，已清理 {removed} 个过期日期日志");
        }
        return removed;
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
