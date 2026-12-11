using System.IO;
using System.IO.Pipes;
using Absentia.Core;

namespace Absentia.App;

/// <summary>
/// 把在场状态上报给 SupervisorSvc（SYSTEM）。锁屏时 Credential Provider 会读这个状态决定是否提交凭据，
/// 所以这条管道是「人脸识别 → 自动解锁」的关键一环。服务没装/没运行时静默忽略。
/// </summary>
internal static class SupervisorClient
{
    private const string PipeName = "AbsentiaState";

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

        try
        {
            using var pipe = new NamedPipeClientStream(".", PipeName, PipeDirection.InOut, PipeOptions.None);
            pipe.Connect(300);
            using var writer = new StreamWriter(pipe) { AutoFlush = true };
            writer.WriteLine($"ABS|{wire}|{similarity:F3}");
        }
        catch
        {
            // 管道不存在（没装 supervisor）或超时：不影响主流程
        }
    }
}
