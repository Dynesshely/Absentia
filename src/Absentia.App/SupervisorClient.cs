using System.IO;
using System.IO.Pipes;
using Absentia.Core;

namespace Absentia.App;

/// <summary>
/// 把在场状态上报给 SupervisorSvc（SYSTEM）。锁屏时 Credential Provider 会读这个状态决定是否提交凭据，
/// 所以这条管道是「人脸识别 → 自动解锁」的关键一环。服务没装/没运行时静默忽略。
///
/// 节流：OnObservation 在 SafeLocked 且识别到主人时每一帧都会调用本方法。按「同一 wire 状态
/// 1s 内只发一次」合并；状态变化（尤其 absent → present）仍立即发出。
/// 正常运行时 AppHost 用 1s 定时器持续刷新心跳；Supervisor 5s 收不到 ABS 就认为主程序已退出。
///</summary>
internal static class SupervisorClient
{
    private const string PipeName = "AbsentiaState";
    private const int SameStateMinIntervalMs = 1000;
    private const int FailedRetryIntervalMs = 500;

    private static readonly object Sync = new();
    private static readonly object SendSync = new();
    private static string _lastSentWire = "";
    private static long _lastSentAt;
    private static string _lastAttemptWire = "";
    private static long _lastAttemptAt;
    private static bool _lastAttemptFailed;
    private static volatile bool _exitSent;

    public static void Report(PresenceState state, double similarity = 0)
    {
        if (_exitSent)
            return;

        var wire = state switch
        {
            PresenceState.Present => "present",
            // 系统已锁屏：对 supervisor 来说等价于「人不在」，绝不能报 unknown，
            // 否则 overlay 会显示「未连接」、CP 也永远等不到 present。
            PresenceState.Absent => "absent",
            PresenceState.SafeLocked => "absent",
            _ => "unknown",
        };

        var now = Environment.TickCount64;
        lock (Sync)
        {
            // 同一状态：1s 内合并；上次失败则 500ms 后重试，不把失败当成已发送。
            if (wire == _lastSentWire && _lastSentAt != 0 && now - _lastSentAt < SameStateMinIntervalMs)
                return;
            if (wire == _lastAttemptWire && _lastAttemptFailed && now - _lastAttemptAt < FailedRetryIntervalMs)
                return;

            _lastAttemptWire = wire;
            _lastAttemptAt = now;
        }

        bool sent;
        lock (SendSync)
        {
            // ReportExit 与正在进行的 Report 串行：要么 ABS 先发完再 BYE，要么 BYE 后不再发 ABS。
            // 否则退出瞬间的一帧 ABS 会把 supervisor 的 appAlive 又续 5s。
            if (_exitSent)
                return;
            sent = SendLine($"ABS|{wire}|{similarity:F3}");
        }

        lock (Sync)
        {
            if (sent)
            {
                _lastSentWire = wire;
                _lastSentAt = now;
                _lastAttemptFailed = false;
            }
            else
            {
                _lastAttemptFailed = true;
            }
        }
    }

    /// <summary>
    /// 主程序正常退出前调用：停止后续 ABS，并发送 BYE 让 Supervisor 立即结束锁屏 episode、
    /// 关闭 InputGate、撤掉 CP 凭据。发送失败也没关系：心跳 5s 后同样会过期。
    /// </summary>
    public static void ReportExit()
    {
        lock (SendSync)
        {
            if (_exitSent)
                return;
            _exitSent = true;
            SendLine("BYE");
        }
    }

    private static bool SendLine(string line)
    {
        try
        {
            using var pipe = new NamedPipeClientStream(".", PipeName, PipeDirection.InOut, PipeOptions.None);
            pipe.Connect(300);
            using var writer = new StreamWriter(pipe) { AutoFlush = true };
            writer.WriteLine(line);
            return true;
        }
        catch
        {
            // 管道不存在（没装 supervisor）或超时：不影响主流程
            return false;
        }
    }
}
