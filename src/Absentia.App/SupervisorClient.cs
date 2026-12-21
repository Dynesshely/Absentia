using System.IO;
using System.IO.Pipes;
using Absentia.Core;

namespace Absentia.App;

/// <summary>
/// 把在场状态上报给 SupervisorSvc（SYSTEM）。锁屏时 Credential Provider 会读这个状态决定是否提交凭据，
/// 所以这条管道是「人脸识别 → 自动解锁」的关键一环。服务没装/没运行时静默忽略。
///
/// 节流：OnObservation 在 SafeLocked 且识别到主人时每一帧都会调用本方法。旧实现每次都新建
/// 一条命名管道并 Connect(300)，在锁屏瞬间既是延迟来源也是管道服务端的连接压力。现在按
/// 「同一 wire 状态 1s 内只发一次」合并；状态变化（尤其 absent → present）仍立即发出。
/// </summary>
internal static class SupervisorClient
{
    private const string PipeName = "AbsentiaState";
    private const int SameStateMinIntervalMs = 1000;
    private const int FailedRetryIntervalMs = 500;

    private static readonly object Sync = new();
    private static string _lastSentWire = "";
    private static long _lastSentAt;
    private static string _lastAttemptWire = "";
    private static long _lastAttemptAt;
    private static bool _lastAttemptFailed;

    public static void Report(PresenceState state, double similarity = 0)
    {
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

        var sent = Send(wire, similarity);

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

    private static bool Send(string wire, double similarity)
    {
        try
        {
            using var pipe = new NamedPipeClientStream(".", PipeName, PipeDirection.InOut, PipeOptions.None);
            pipe.Connect(300);
            using var writer = new StreamWriter(pipe) { AutoFlush = true };
            writer.WriteLine($"ABS|{wire}|{similarity:F3}");
            return true;
        }
        catch
        {
            // 管道不存在（没装 supervisor）或超时：不影响主流程
            return false;
        }
    }
}
