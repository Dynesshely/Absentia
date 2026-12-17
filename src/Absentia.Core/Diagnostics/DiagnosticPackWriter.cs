using System.Globalization;
using System.IO.Compression;
using System.Text;

namespace Absentia.Core.Diagnostics;

/// <summary>要打进诊断包的一个日志文件：zip 里的条目名 + 磁盘上的来源路径。</summary>
public sealed record DiagnosticPackLog(string EntryName, string SourcePath);

/// <summary>写包结果：真正写进去的条目、以及被跳过的（不存在 / 命中黑名单 / 重名）。</summary>
public sealed record DiagnosticPackResult(IReadOnlyList<string> Entries, IReadOnlyList<string> Skipped);

/// <summary>
/// 诊断包（zip）的落地逻辑：<c>diagnostic.txt</c> + <c>settings-redacted.json</c> + 几个日志文件的尾部。
/// <para>
/// 白名单是结构性的，不靠调用方自觉：<see cref="IsForbiddenSource"/> 会挡掉
/// <c>templates.bin</c>（DPAPI 加密的人脸特征）、<c>pwd.bin</c>（TPM 密文）、原始 <c>settings.json</c>
/// 以及任何 <c>.bin/.bmp/.png/.onnx/...</c>，命中就<b>跳过并记录</b>，绝不进包。
/// 这样即使界面层以后多传了一个文件，生物特征也不会被顺手打包出去。
/// </para>
/// </summary>
public static class DiagnosticPackWriter
{
    /// <summary>单个日志留在包里的最大字节数（取尾部）。默认 512KB，一份包通常 1MB 上下。</summary>
    public const long DefaultLogTailBytes = 512 * 1024;

    private static readonly string[] ForbiddenFileNames =
    [
        "templates.bin",
        "pwd.bin",
        "settings.json",
        "safe-state.json",
        "ui-state.json",
        "layer.bmp",
        "frame.bmp",
    ];

    private static readonly string[] ForbiddenExtensions =
    [
        ".bin",
        ".bmp",
        ".png",
        ".jpg",
        ".jpeg",
        ".onnx",
        ".mp4",
        ".mpkg",
    ];

    /// <summary>默认文件名：<c>Absentia-diagnostics-20261217-223011.zip</c>（本地时间）。</summary>
    public static string SuggestFileName(DateTimeOffset generatedAt)
        => "Absentia-diagnostics-" + generatedAt.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture) + ".zip";

    /// <summary>这个来源文件禁止进包（是生物特征 / 密文 / 原始配置 / 位图）。</summary>
    public static bool IsForbiddenSource(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
            return true;

        string name;
        try
        {
            name = Path.GetFileName(path);
        }
        catch
        {
            return true;
        }

        if (string.IsNullOrEmpty(name))
            return true;

        foreach (var forbidden in ForbiddenFileNames)
        {
            if (name.Equals(forbidden, StringComparison.OrdinalIgnoreCase))
                return true;
        }

        var extension = Path.GetExtension(name);
        foreach (var forbidden in ForbiddenExtensions)
        {
            if (extension.Equals(forbidden, StringComparison.OrdinalIgnoreCase))
                return true;
        }

        return false;
    }

    /// <summary>
    /// 写诊断包。<paramref name="zipPath"/> 已存在时会被覆盖。
    /// </summary>
    public static DiagnosticPackResult Write(
        string zipPath,
        string reportText,
        string redactedSettingsJson,
        IReadOnlyList<DiagnosticPackLog> logs,
        long maxTailBytes = DefaultLogTailBytes)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(zipPath);
        ArgumentNullException.ThrowIfNull(reportText);
        ArgumentNullException.ThrowIfNull(redactedSettingsJson);
        ArgumentNullException.ThrowIfNull(logs);

        var directory = Path.GetDirectoryName(zipPath);
        if (!string.IsNullOrEmpty(directory))
            Directory.CreateDirectory(directory);

        var written = new List<string>();
        var skipped = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            DiagnosticReport.ReportFileName,
            DiagnosticReport.SettingsFileName,
        };

        using (var stream = new FileStream(zipPath, FileMode.Create, FileAccess.Write, FileShare.None))
        using (var archive = new ZipArchive(stream, ZipArchiveMode.Create))
        {
            AddText(archive, DiagnosticReport.ReportFileName, reportText, written);
            AddText(archive, DiagnosticReport.SettingsFileName, redactedSettingsJson, written);

            foreach (var log in logs)
            {
                if (log is null)
                    continue;

                if (IsForbiddenSource(log.SourcePath))
                {
                    skipped.Add("forbidden: " + log.SourcePath);
                    continue;
                }

                if (!File.Exists(log.SourcePath))
                {
                    skipped.Add("missing: " + log.SourcePath);
                    continue;
                }

                var entryName = NormalizeEntryName(log.EntryName);
                if (entryName is null)
                {
                    skipped.Add("bad-entry: " + log.EntryName);
                    continue;
                }

                if (!seen.Add(entryName))
                {
                    skipped.Add("duplicate: " + entryName);
                    continue;
                }

                string tail;
                try
                {
                    tail = ReadTail(log.SourcePath, maxTailBytes);
                }
                catch (IOException)
                {
                    skipped.Add("unreadable: " + log.SourcePath);
                    continue;
                }
                catch (UnauthorizedAccessException)
                {
                    skipped.Add("denied: " + log.SourcePath);
                    continue;
                }

                if (tail.Length == 0)
                {
                    skipped.Add("empty: " + entryName);
                    continue;
                }

                AddText(archive, entryName, tail, written);
            }
        }

        return new DiagnosticPackResult(written, skipped);
    }

    /// <summary>
    /// 读文件尾部的文本（最多 <paramref name="maxBytes"/> 字节）。
    /// 从中间开始读时第一行必然是半截，直接丢掉；共享读写打开，正在被写的日志也能读。
    /// </summary>
    public static string ReadTail(string path, long maxBytes)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);

        using var stream = new FileStream(
            path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);

        var length = stream.Length;
        if (length <= 0)
            return string.Empty;

        var take = maxBytes <= 0 || length <= maxBytes ? length : maxBytes;
        var size = (int)Math.Min(take, int.MaxValue);
        stream.Seek(length - size, SeekOrigin.Begin);

        var buffer = new byte[size];
        var read = 0;
        while (read < size)
        {
            var count = stream.Read(buffer, read, size - read);
            if (count <= 0)
                break;

            read += count;
        }

        var text = Encoding.UTF8.GetString(buffer, 0, read);
        if (size >= length)
            return text;

        var firstBreak = text.IndexOf('\n');
        return firstBreak >= 0 ? text[(firstBreak + 1)..] : string.Empty;
    }

    private static void AddText(ZipArchive archive, string entryName, string text, List<string> written)
    {
        var entry = archive.CreateEntry(entryName, CompressionLevel.Optimal);
        using var entryStream = entry.Open();
        using var writer = new StreamWriter(entryStream, new UTF8Encoding(false));
        writer.Write(text);
        written.Add(entryName);
    }

    private static string? NormalizeEntryName(string? entryName)
    {
        if (string.IsNullOrWhiteSpace(entryName))
            return null;

        var normalized = entryName.Replace('\\', '/').Trim().TrimStart('/');
        if (normalized.Length is 0 or > 200)
            return null;

        if (normalized.Contains("..", StringComparison.Ordinal))
            return null;

        return normalized;
    }
}
