using System.IO.Pipes;
using System.Text;

namespace Absentia.Core;

/// <summary>
/// 帧管道上的<b>控制</b>客户端：<c>CTL START / STOP / STATUS</c> 各开一条短连接，写完应答就关。
/// </summary>
/// <remarks>
/// <para>
/// 2026-12-13 起，帧管道不再承担像素运输（像素由 <see cref="WinlogonWeFrameWriter"/> 直写共享内存），
/// 只留三条控制信号：
/// </para>
/// <list type="bullet">
///   <item><c>CTL START &lt;w&gt;x&lt;h&gt;</c> —— 「我接管直写了」，服务置 <c>kFlagDirectWriter</c> 并暂停管道像素路径；</item>
///   <item><c>CTL STOP</c> —— 「我不写了」，服务清标记（Overlay 3 秒后自然退回纯色）；</item>
///   <item><c>CTL STATUS</c> —— 状态查询，返回与状态管道 <c>WEFRAME</c> 同一份输出。</item>
/// </list>
/// <para>
/// 为什么每次开新连接：直写期间没有任何长连接，服务端那条「包头 30 秒不来就断开」的空闲超时
/// 就不会再把生产者踢掉（改造前 supervisor.log 里出现过 <c>Pipe is broken</c> 就是这个）。
/// 控制连接每次只写几十字节、服务端开一个线程处理完就关，开销可以忽略。
/// </para>
/// </remarks>
public sealed class WinlogonWeFrameControl
{
    private const int MaxReplyBytes = 1024;

    public WinlogonWeFrameControl(string? pipeName = null)
    {
        PipeName = string.IsNullOrWhiteSpace(pipeName)
            ? WinlogonWeFrame.ResolvePipeName()
            : pipeName.Trim();
    }

    /// <summary>控制信号走的管道基名。</summary>
    public string PipeName { get; }

    /// <summary>告诉服务「我开始直写了」。</summary>
    public bool TryStartDirect(int width, int height, out string? reply, out string? error)
        => TrySend($"START {width}x{height}", out reply, out error);

    /// <summary>告诉服务「我不写了」。</summary>
    public bool TryStop(out string? reply, out string? error)
        => TrySend("STOP", out reply, out error);

    /// <summary>状态查询。</summary>
    public bool TryStatus(out string? reply, out string? error)
        => TrySend("STATUS", out reply, out error);

    /// <summary>
    /// 发一条控制命令并读回一行应答。失败只返回 false + 人话原因，绝不抛异常
    /// （帧通道是尽力而为的旁路，任何失败都不能影响锁屏主流程）。
    /// </summary>
    public bool TrySend(string command, out string? reply, out string? error,
        int connectTimeoutMilliseconds = 800, int replyTimeoutMilliseconds = 800)
    {
        reply = null;
        error = null;

        NamedPipeClientStream? pipe = null;
        try
        {
            pipe = new NamedPipeClientStream(".", PipeName, PipeDirection.InOut, PipeOptions.Asynchronous);
            pipe.Connect(Math.Max(50, connectTimeoutMilliseconds));

            var payload = Encoding.UTF8.GetBytes("CTL " + command + "\n");
            pipe.Write(payload, 0, payload.Length);
            pipe.Flush();

            var buffer = new byte[MaxReplyBytes];
            var readTask = pipe.ReadAsync(buffer.AsMemory(), CancellationToken.None).AsTask();
            if (!readTask.Wait(Math.Max(50, replyTimeoutMilliseconds)))
            {
                Observe(readTask);
                error = $"控制命令 {command} 等应答超时（{replyTimeoutMilliseconds}ms）";
                return false;
            }

            var count = readTask.Result;
            if (count <= 0)
            {
                error = $"控制命令 {command} 没有应答（管道已关）";
                return false;
            }

            reply = Encoding.UTF8.GetString(buffer, 0, count).Trim();
            if (reply.StartsWith("ERR", StringComparison.Ordinal))
            {
                error = $"服务拒绝控制命令 {command}：{reply}";
                return false;
            }

            return true;
        }
        catch (Exception ex) when (ex is IOException or TimeoutException or UnauthorizedAccessException
            or InvalidOperationException or ArgumentException)
        {
            error = $"控制命令 {command} 失败：{ex.Message}";
            return false;
        }
        finally
        {
            if (pipe is not null)
            {
                try
                {
                    pipe.Dispose();
                }
                catch
                {
                    // 关连接失败不影响调用方
                }
            }
        }
    }

    /// <summary>超时的读取任务要有人接住它的异常，否则会成为未观察异常。</summary>
    private static void Observe(Task task)
    {
        task.ContinueWith(
            t => _ = t.Exception,
            CancellationToken.None,
            TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default);
    }
}
