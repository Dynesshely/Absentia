using System.Diagnostics;
using System.Globalization;
using System.Text;

using Absentia.Core.Localization;

namespace Absentia.Core;

/// <summary>
/// 用外部 <c>ffmpeg</c> 从视频里抓一帧（首选路径）。
/// <para>
/// 为什么首选 ffmpeg：一条命令就能拿到**任意时间点**的真实画面，不需要开解码器、
/// 不用 UI 线程、对 webm / mkv 等 WPF <c>MediaPlayer</c> 不认的容器也照样能抓。
/// 但**不能假设用户机器都有**，所以 <see cref="VideoFrameExtractor"/> 还有
/// WPF <c>MediaPlayer</c> 兜底（见 App 层的 <c>MediaPlayerFrameGrabber</c>）。
/// </para>
/// <para>
/// 命令：<c>ffmpeg -ss 0.5 -i &lt;video&gt; -frames:v 1 -q:v 2 -y &lt;out.jpg&gt;</c>
/// （前面再加 <c>-hide_banner -nostdin -loglevel error</c>：少写日志、不抢控制台输入，
/// 顺便把 stderr 压到几行以内，管道不会被写满）。<c>-ss 0.5</c> 跳过可能的黑帧 / 片头，
/// <c>-q:v 2</c> 是质量最高的一档 JPEG。
/// </para>
/// <para>
/// 进程必须**完全不可见**：<c>UseShellExecute=false</c> + <c>CreateNoWindow=true</c> +
/// 重定向 stdout/stderr。否则每抓一次帧就闪一个黑框，比不抓还糟。
/// </para>
/// </summary>
public static class FfmpegFrameGrabber
{
    /// <summary>PATH 里要找的可执行文件名（Windows 下必须带扩展名才能直接 CreateProcess）。</summary>
    public const string ExecutableName = "ffmpeg.exe";

    /// <summary>从视频开头跳过多少秒再抓帧（避开片头黑帧）。</summary>
    public const double StartSeconds = 0.5;

    /// <summary>JPEG 质量（ffmpeg 的 <c>-q:v</c>，2 = 最高质量档）。</summary>
    public const string JpegQuality = "2";

    /// <summary>
    /// 构造 ffmpeg 参数（不含可执行文件路径）。顺序固定，测试按序列断言。
    /// </summary>
    public static IReadOnlyList<string> BuildArguments(string videoPath, string outputPath, double startSeconds = StartSeconds)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(videoPath);
        ArgumentException.ThrowIfNullOrWhiteSpace(outputPath);

        var offset = startSeconds.ToString("0.###", CultureInfo.InvariantCulture);

        return new[]
        {
            // 少啰嗦 + 不读 stdin（CreateNoWindow 下没有控制台可读，防止它卡在交互探测上）
            "-hide_banner",
            "-nostdin",
            "-loglevel", "error",
            // 关键：先 -ss 再 -i 是快速定位（seek 到关键帧），比解码到 0.5s 快得多
            "-ss", offset,
            "-i", videoPath,
            // 只输出一帧，高质量 JPEG
            "-frames:v", "1",
            "-q:v", JpegQuality,
            "-y", outputPath,
        };
    }

    /// <summary>
    /// 给日志 / 报错用的可读命令行（参数按 Windows 规则加引号）。
    /// 真正启动进程用的是 <see cref="ProcessStartInfo.ArgumentList"/>，不经过这行字符串。
    /// </summary>
    public static string BuildCommandLine(string executablePath, string videoPath, string outputPath, double startSeconds = StartSeconds)
    {
        var builder = new StringBuilder(QuoteArgument(executablePath));
        foreach (var argument in BuildArguments(videoPath, outputPath, startSeconds))
            builder.Append(' ').Append(QuoteArgument(argument));

        return builder.ToString();
    }

    /// <summary>参数里有空白 / 引号时用双引号包起来（内部引号加倍转义），否则原样返回。</summary>
    public static string QuoteArgument(string? value)
    {
        var text = value ?? string.Empty;
        if (text.Length == 0)
            return "\"\"";

        if (text.IndexOfAny([' ', '\t', '\n', '\r', '"']) < 0)
            return text;

        return "\"" + text.Replace("\"", "\"\"") + "\"";
    }

    /// <summary>
    /// 在 PATH 里找 <c>ffmpeg.exe</c>。找不到返回 null（调用方走 MediaPlayer 兜底）。
    /// </summary>
    /// <param name="searchPath">
    /// 要搜索的目录串（<c>;</c> 分隔）；传 null 用环境变量 <c>PATH</c>。
    /// 显式传入是为了让单测能固定「有 / 没有 ffmpeg」两种情况。
    /// </param>
    public static string? FindExecutable(string? searchPath = null)
    {
        var raw = searchPath ?? Environment.GetEnvironmentVariable("PATH");
        if (string.IsNullOrWhiteSpace(raw))
            return null;

        foreach (var entry in raw.Split(';'))
        {
            var directory = entry.Trim().Trim('"');
            if (directory.Length == 0)
                continue;

            try
            {
                // PATH 里可能有相对项：一律规范成绝对路径，避免 Process.Start 按工作目录解析
                var candidate = Path.GetFullPath(Path.Combine(directory, ExecutableName));
                if (File.Exists(candidate))
                    return candidate;
            }
            catch (Exception ex) when (MpkgReader.IsRecoverable(ex))
            {
                // PATH 里混进非法路径（含 * ? 之类）不该让查找整体失败
            }
        }

        return null;
    }

    /// <summary>
    /// 跑一次 ffmpeg 抓帧。成功 = 退出码 0 且输出文件存在、非空。
    /// 超时（默认 10 秒）直接杀进程树，绝不挂死调用方线程。
    /// </summary>
    public static bool TryExtract(
        string executablePath,
        string videoPath,
        string outputPath,
        TimeSpan timeout,
        double startSeconds,
        out string error)
    {
        error = string.Empty;

        if (timeout <= TimeSpan.Zero)
            timeout = TimeSpan.FromSeconds(10);

        try
        {
            var directory = Path.GetDirectoryName(outputPath);
            if (!string.IsNullOrEmpty(directory))
                Directory.CreateDirectory(directory);

            // 上一次失败可能留下半截文件；留着会让「文件存在」的假象骗过后面的校验
            TryDelete(outputPath);
        }
        catch (Exception ex) when (MpkgReader.IsRecoverable(ex))
        {
            error = CoreLoc.Get("ffmpeg.prepareOutputDirFailedPrefix", "准备抓帧输出目录失败：") + ex.Message;
            return false;
        }

        var startInfo = new ProcessStartInfo(executablePath)
        {
            // 这三项保证「不弹任何窗口」：不经过 shell、不要控制台、窗口也隐藏
            UseShellExecute = false,
            CreateNoWindow = true,
            WindowStyle = ProcessWindowStyle.Hidden,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
        };

        try
        {
            startInfo.WorkingDirectory = Path.GetDirectoryName(outputPath) ?? Environment.CurrentDirectory;
        }
        catch (Exception ex) when (MpkgReader.IsRecoverable(ex))
        {
            // 工作目录设不上不影响绝对路径的输入输出
        }

        foreach (var argument in BuildArguments(videoPath, outputPath, startSeconds))
            startInfo.ArgumentList.Add(argument);

        Process? process = null;
        try
        {
            process = Process.Start(startInfo);
            if (process is null)
            {
                error = CoreLoc.Get("ffmpeg.startFailed", "无法启动 ffmpeg 进程");
                return false;
            }

            // 抓帧是给界面预览用的一次性小活，别和用户正在用的程序抢 CPU
            TryLowerPriority(process);

            // stdin 立刻关掉：-nostdin 之外再兜一层，避免某些构建等输入
            try
            {
                process.StandardInput.Close();
            }
            catch (Exception ex) when (ex is IOException or InvalidOperationException or ObjectDisposedException)
            {
                // 忽略：进程可能已经退出
            }

            // 必须并发读走两条管道，否则 ffmpeg 写满 4KB 管道缓冲就会阻塞、等不到退出
            var stdoutTask = process.StandardOutput.ReadToEndAsync();
            var stderrTask = process.StandardError.ReadToEndAsync();

            var timeoutMs = timeout.TotalMilliseconds >= int.MaxValue
                ? int.MaxValue
                : (int)Math.Max(1, timeout.TotalMilliseconds);

            if (!process.WaitForExit(timeoutMs))
            {
                error = CoreLoc.Format("ffmpeg.timeoutFormat", "ffmpeg 抓帧超时（{0:0.#} 秒），已终止", timeout.TotalSeconds);
                KillProcess(process);
                return false;
            }

            var stderr = SafeResult(stderrTask);
            SafeResult(stdoutTask);   // 不关心 stdout，但要把读操作收干净

            if (process.ExitCode != 0)
            {
                error = CoreLoc.Get("ffmpeg.exitCodePrefix", "ffmpeg 退出码 ") + process.ExitCode
                    + (string.IsNullOrWhiteSpace(stderr) ? string.Empty : CoreLoc.Get("ffmpeg.stderrSeparator", "：") + Tail(stderr, 400));
                return false;
            }

            var file = new FileInfo(outputPath);
            if (!file.Exists || file.Length <= 0)
            {
                error = CoreLoc.Get("ffmpeg.noOutputFile", "ffmpeg 报告成功但没有产出帧文件")
                    + (string.IsNullOrWhiteSpace(stderr) ? string.Empty : CoreLoc.Get("ffmpeg.stderrSeparator", "：") + Tail(stderr, 400));
                return false;
            }

            return true;
        }
        catch (Exception ex) when (ex is IOException or System.ComponentModel.Win32Exception
                                       or InvalidOperationException or UnauthorizedAccessException
                                       or PlatformNotSupportedException)
        {
            error = CoreLoc.Get("ffmpeg.runFailedPrefix", "运行 ffmpeg 失败：") + ex.Message;
            if (process is not null)
                KillProcess(process);
            return false;
        }
        finally
        {
            process?.Dispose();
        }
    }

    private static void TryLowerPriority(Process process)
    {
        try
        {
            process.PriorityClass = ProcessPriorityClass.BelowNormal;
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception
                                       or InvalidOperationException or NotSupportedException)
        {
            // 权限不够就保持默认优先级，抓一帧不至于把机器拖垮
        }
    }

    private static void KillProcess(Process process)
    {
        try
        {
            if (!process.HasExited)
                process.Kill(entireProcessTree: true);
        }
        catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception
                                       or NotSupportedException or AggregateException)
        {
            // 已经退出 / 没权限：这里不能抛，否则超时路径会把异常甩给调用方
        }

        try
        {
            process.WaitForExit(2000);
        }
        catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception)
        {
        }
    }

    private static string SafeResult(Task<string> task)
    {
        try
        {
            return task.GetAwaiter().GetResult();
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException or AggregateException
                                       or InvalidOperationException)
        {
            return string.Empty;
        }
    }

    private static string Tail(string text, int maxLength)
    {
        var trimmed = text.Trim();
        return trimmed.Length <= maxLength ? trimmed : trimmed[^maxLength..];
    }

    private static void TryDelete(string path)
    {
        try
        {
            if (File.Exists(path))
                File.Delete(path);
        }
        catch (Exception ex) when (MpkgReader.IsRecoverable(ex))
        {
            // 删不掉就让 -y 覆盖；实在不行后面会因为文件为空/太旧而失败
        }
    }
}
