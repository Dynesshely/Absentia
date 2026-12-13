using System.Diagnostics;
using System.IO;
using System.Windows.Threading;
using Absentia.App.Services;
using Absentia.Core;

namespace Absentia.App;

/// <summary>
/// 离屏自检：<c>Absentia.exe --probe-preview &lt;秒&gt; [fps] [out.txt]</c>
/// <para>
/// 不开任何窗口，把「常驻抓帧 → 附着 → 共享帧 → BitmapSource → UI 线程投递」这条链
/// 真跑一遍，并记下实际帧率与 CPU。存在的理由：录入窗口的画面问题历史上只能靠肉眼确认，
/// 而现场又不能随便弹窗口（会抢焦点、会盖住用户正在做的事）。有了这条探针，
/// 「共享帧到底有没有到、够不够流畅」变成一行日志 + 一个数字。
/// </para>
/// </summary>
internal static class PreviewProbe
{
    public static bool WantsProbe(string[] args) =>
        args.Length > 0 && args[0] == "--probe-preview";

    public static int Run(string[] args)
    {
        var seconds = args.Length > 1 && double.TryParse(args[1], out var s) ? Math.Clamp(s, 1.0, 120.0) : 8.0;
        var fps = args.Length > 2 && int.TryParse(args[2], out var f) ? Math.Clamp(f, 1, 30) : 15;
        var outPath = args.Length > 3 ? args[3] : Path.Combine(Path.GetTempPath(), "absentia-preview-probe.txt");

        var dataDir = FirstRunService.DataDirectory;
        Log.Init(Path.Combine(dataDir, "logs"));

        var lines = new List<string>();
        void Report(string line)
        {
            lines.Add(line);
            Log.Info("preview-probe: " + line);
        }

        Report($"开始 秒={seconds} 目标fps={fps} pid={Environment.ProcessId}");

        var settings = new SettingsStore(dataDir).Load();
        settings.Camera.PreviewFps = fps;

        var baseDir = AppContext.BaseDirectory;
        var yunet = Path.Combine(baseDir, "models", "face_detection_yunet_2023mar.onnx");
        var sface = Path.Combine(baseDir, "models", "face_recognition_sface_2021dec.onnx");

        using var capture = new CaptureInference
        {
            Threshold = settings.Identity.Threshold,
            IdentityEnabled = settings.Identity.Enabled,
            Template = new TemplateStore(dataDir).Load(),
        };

        if (!capture.Start(settings.Camera.Index, yunet, sface, settings.Camera.CaptureIntervalMs, settings.Camera.Url))
        {
            Report("常驻抓帧启动失败：" + (capture.LastError ?? "未知原因"));
            File.WriteAllLines(outPath, lines);
            return 1;
        }

        // 等常驻抓帧真的拿到画面（OpenCamera + 首帧），否则附着上去也没帧可发。
        var openDeadline = DateTime.UtcNow.AddSeconds(8);
        while (!capture.IsAvailable && DateTime.UtcNow < openDeadline)
            Thread.Sleep(50);
        Report($"常驻抓帧已启动 IsAvailable={capture.IsAvailable} IsRunning={capture.IsRunning}");

        var service = new CameraPreviewService(settings, capture);
        var frames = 0;
        long firstFrameMs = -1;
        var runWatch = Stopwatch.StartNew();
        service.FrameReady += _ =>
        {
            if (Interlocked.Increment(ref frames) == 1)
                Interlocked.Exchange(ref firstFrameMs, runWatch.ElapsedMilliseconds);
        };

        var dispatcher = Dispatcher.CurrentDispatcher;
        var cpuBefore = Process.GetCurrentProcess().TotalProcessorTime;
        var started = service.Start();
        Report($"预览 Start()={started} 附着模式={service.IsAttachedToHost} LastError={service.LastError ?? "(无)"}");

        // UI 线程必须真的泵起来，否则 BeginInvoke 永远不会执行（这正是历史黑屏的一半原因）。
        var frame = new DispatcherFrame();
        var timer = new DispatcherTimer(TimeSpan.FromSeconds(seconds), DispatcherPriority.Normal,
            (_, _) => frame.Continue = false, dispatcher);
        timer.Start();
        Dispatcher.PushFrame(frame);
        timer.Stop();

        runWatch.Stop();
        var cpuAfter = Process.GetCurrentProcess().TotalProcessorTime;
        var elapsedMs = runWatch.Elapsed.TotalMilliseconds;
        var cpuMs = (cpuAfter - cpuBefore).TotalMilliseconds;
        var got = Interlocked.CompareExchange(ref frames, 0, 0);

        Report($"结果 帧数={got} 实测={got * 1000.0 / Math.Max(1, elapsedMs):F1} fps"
            + $" 首帧={(firstFrameMs >= 0 ? firstFrameMs + " ms" : "没到")}"
            + $" CPU={cpuMs:F0}ms/{elapsedMs:F0}ms={cpuMs * 100.0 / Math.Max(1, elapsedMs):F0}% 单核"
            + $" 附着={service.IsAttachedToHost}");

        service.Dispose();
        capture.Stop();
        File.WriteAllLines(outPath, lines);
        return got > 0 ? 0 : 2;
    }
}
