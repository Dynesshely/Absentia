using System.Globalization;
using Absentia.Core;

namespace Absentia.Core.Tests;

public class LogRetentionTests
{
    private static string LogPath(string directory, DateTime day)
        => Path.Combine(directory, day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) + ".log");

    [Fact]
    public void Prunes_only_dated_logs_older_than_the_keep_window()
    {
        using var temp = new TempFolder("absentia-log-retention");
        var now = new DateTime(2026, 12, 17, 23, 30, 0);

        // KeepDays=7 含今天：12-11..12-17 都保留，12-10 及更早删除。
        var kept = Enumerable.Range(0, 7).Select(i => now.Date.AddDays(-i)).ToArray();
        var expired = new[] { now.Date.AddDays(-7), now.Date.AddDays(-8), new DateTime(2020, 1, 1) };
        foreach (var day in kept.Concat(expired))
            File.WriteAllText(LogPath(temp.Path, day), day.ToString("yyyy-MM-dd"));

        var removed = Log.PruneOldLogs(temp.Path, 7, now);

        Assert.Equal(expired.Length, removed);
        foreach (var day in kept)
            Assert.True(File.Exists(LogPath(temp.Path, day)), $"应保留 {day:yyyy-MM-dd}.log");
        foreach (var day in expired)
            Assert.False(File.Exists(LogPath(temp.Path, day)), $"应删除 {day:yyyy-MM-dd}.log");
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-5)]
    public void Keep_days_below_one_is_clamped_to_one_day(int keepDays)
    {
        using var temp = new TempFolder("absentia-log-retention");
        var now = new DateTime(2026, 12, 17, 9, 0, 0);
        var today = LogPath(temp.Path, now.Date);
        var yesterday = LogPath(temp.Path, now.Date.AddDays(-1));
        File.WriteAllText(today, "today");
        File.WriteAllText(yesterday, "yesterday");

        var removed = Log.PruneOldLogs(temp.Path, keepDays, now);

        Assert.Equal(1, removed);
        Assert.True(File.Exists(today), "至少保留今天的日志");
        Assert.False(File.Exists(yesterday));
    }

    [Fact]
    public void Non_date_files_rotated_logs_and_subdirectories_are_never_touched()
    {
        using var temp = new TempFolder("absentia-log-retention");
        var now = new DateTime(2026, 12, 17, 9, 0, 0);
        var old = now.Date.AddDays(-30).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

        var untouched = new[]
        {
            temp.File(old + ".log.1"),
            temp.File(old + ".txt"),
            temp.File("other.log"),
            temp.File(old + "-extra.log"),
            temp.File("2026-13-40.log"),
            temp.File("2026-02-30.log"),
        };
        foreach (var file in untouched)
            File.WriteAllText(file, "untouched");

        var sub = temp.SubDirectory("nested");
        var nested = Path.Combine(sub, old + ".log");
        File.WriteAllText(nested, "nested");

        var removed = Log.PruneOldLogs(temp.Path, 7, now);

        Assert.Equal(0, removed);
        Assert.All(untouched, file => Assert.True(File.Exists(file), $"不应删除 {Path.GetFileName(file)}"));
        Assert.True(File.Exists(nested), "只清理目录顶层的日期日志");
    }

    [Fact]
    public void One_undeletable_file_does_not_stop_the_rest_or_throw()
    {
        using var temp = new TempFolder("absentia-log-retention");
        var now = new DateTime(2026, 12, 17, 9, 0, 0);
        var locked = LogPath(temp.Path, now.Date.AddDays(-20));
        var other = LogPath(temp.Path, now.Date.AddDays(-21));
        File.WriteAllText(locked, "locked");
        File.WriteAllText(other, "other");
        File.SetAttributes(locked, FileAttributes.ReadOnly);
        try
        {
            var removed = Log.PruneOldLogs(temp.Path, 7, now);

            Assert.Equal(1, removed);
            Assert.True(File.Exists(locked), "删不掉的旧日志原样保留");
            Assert.False(File.Exists(other), "其余过期日志仍应清理");
        }
        finally
        {
            File.SetAttributes(locked, FileAttributes.Normal);
        }
    }

    [Fact]
    public void Missing_directory_or_huge_keep_days_never_throws()
    {
        using var temp = new TempFolder("absentia-log-retention");
        var now = new DateTime(2026, 12, 17, 9, 0, 0);
        var missing = Path.Combine(temp.Path, "does-not-exist");

        Assert.Equal(0, Log.PruneOldLogs(missing, 7, now));

        var old = LogPath(temp.Path, now.Date.AddDays(-1));
        File.WriteAllText(old, "old");
        Assert.Equal(0, Log.PruneOldLogs(temp.Path, int.MaxValue, now));
        Assert.True(File.Exists(old), "极大的保留天数等价于不清理，且不能溢出抛异常");
    }
}
