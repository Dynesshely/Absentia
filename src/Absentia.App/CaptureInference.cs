using System.IO;
using Absentia.App.Localization;
using Absentia.Core;
using OpenCvSharp;

namespace Absentia.App;

public readonly record struct PresenceObservation(bool HasFace, bool IsOwner, double Similarity, int FaceCount);

/// <summary>
/// 抓帧 + 检测 + 识别。单线程循环（默认 2fps），天然只处理最新帧，不存在队列积压。
/// OpenCvSharp 4.13 的 FaceDetectorYN 没有 SetInputSize，所以检测输入尺寸在启动时
/// 由首帧尺寸决定（超过 960px 等比缩小），之后每帧 resize 到该尺寸再做检测与对齐。
/// </summary>
public sealed class CaptureInference : IDisposable
{
    private VideoCapture? _cap;
    private FaceDetectorYN? _detector;
    private SFaceRecognizer? _recognizer;
    private Thread? _thread;
    private volatile bool _running;
    private int _cameraIndex;
    private string? _cameraUrl;
    private int _intervalMs = 500;
    private OpenCvSharp.Size _detectSize = new(640, 360);
    private int _readFailures;
    private long _frameCount;
    private double _frameMsTotal;

    // 睡眠/唤醒：保存 Start 的参数，唤醒后重建 VideoCapture + 抓帧线程（模型对象可复用）。
    private string? _yunetPath;
    private string? _sfacePath;
    private int _generation;
    private volatile bool _powerSuspended;
    private volatile bool _awaitingFirstFrame;

    // ---- 预览共享帧（录入向导 / 首次运行引导复用这一路的画面）----------------
    // 为什么不让预览自己开第二路摄像头：本机实测（2026-12-14）DSHOW 确实允许多个客户端
    // 同时读，但两路各自解码 2560×1440 会让常驻检测和预览互相抢帧、抢 CPU；更关键的是
    // 「主程序正在读、预览再开一路」这条路径的失败模式不可控（Open 成功但拿不到新帧时
    // 只能看到黑屏，现场无从判断）。共享同一路帧既省资源，也把「预览有没有画面」和
    // 「常驻检测有没有画面」变成同一个事实来源。
    private readonly object _previewGate = new();
    private Action<Mat>? _previewHandler;
    private volatile bool _previewDemand;
    private int _previewIntervalMs = PreviewIntervalMs;
    private readonly AutoResetEvent _wake = new(false);

    /// <summary>预览帧的目标间隔（≈15fps）。主循环以 <see cref="Math.Min(int,int)"/> 与检测间隔取小。</summary>
    public const int PreviewIntervalMs = 66;

    public bool IsAvailable { get; private set; }

    /// <summary>抓帧线程是否在跑。预览服务靠它判断「主程序是否已经独占着摄像头」。</summary>
    public bool IsRunning => _running;

    /// <summary>是否因系统睡眠被暂停（抓帧线程已停、摄像头已释放）。</summary>
    public bool IsPowerSuspended => _powerSuspended;

    /// <summary>当前是否有人订阅预览帧。</summary>
    public bool HasPreviewSubscriber
    {
        get { lock (_previewGate) return _previewHandler is not null; }
    }
    public string? LastError { get; private set; }
    public FaceTemplate? Template { get; set; }
    public double Threshold { get; set; } = 0.363;
    public bool IdentityEnabled { get; set; } = true;

    public event Action<PresenceObservation>? ObservationReady;

    /// <param name="cameraUrl">
    /// 非空时改从该网络流地址取帧（MJPEG over HTTP / RTSP），此时 <paramref name="cameraIndex"/> 被忽略。
    /// </param>
    public bool Start(int cameraIndex, string yunetPath, string sfacePath, int intervalMs, string? cameraUrl = null)
    {
        _cameraIndex = cameraIndex;
        _cameraUrl = string.IsNullOrWhiteSpace(cameraUrl) ? null : cameraUrl.Trim();
        _intervalMs = Math.Clamp(intervalMs, 200, 5000);
        _yunetPath = yunetPath;
        _sfacePath = sfacePath;
        _powerSuspended = false;
        _awaitingFirstFrame = false;

        // OpenCV 默认按核数开并行，一台 32 核机器会被它吃满好几个核。
        // 这个软件只需要 2fps 的推理，限到 4 线程足够，且不要和用户抢 CPU。
        var threads = Math.Clamp(Environment.ProcessorCount / 8, 2, 4);
        Cv2.SetNumThreads(threads);
        Log.Info($"OpenCV 线程数限制为 {threads}（机器 {Environment.ProcessorCount} 核）");

        if (!File.Exists(yunetPath) || !File.Exists(sfacePath))
        {
            LastError = Loc.Get("camera.error.modelsMissingPrefix") + (File.Exists(yunetPath) ? sfacePath : yunetPath);
            Log.Error(LastError);
            IsAvailable = false;
            return false;
        }

        if (!OpenCamera())
        {
            IsAvailable = false;
            return false;
        }

        try
        {
            using var probe = new Mat();
            if (_cap is null || !_cap.Read(probe) || probe.Empty())
            {
                LastError = Loc.Get("camera.error.noFrames");
                Log.Error(LastError);
                IsAvailable = false;
                return false;
            }

            var scale = probe.Width > 640 ? 640.0 / probe.Width : 1.0;
            _detectSize = new OpenCvSharp.Size(
                Math.Max(64, (int)(probe.Width * scale)),
                Math.Max(64, (int)(probe.Height * scale)));
            Log.Info($"检测输入尺寸 {_detectSize.Width}x{_detectSize.Height}（原始 {probe.Width}x{probe.Height}）");

            _detector = FaceDetectorYN.Create(yunetPath, string.Empty, _detectSize, 0.6f, 0.3f, 5000);
            _recognizer = new SFaceRecognizer(sfacePath);
            Log.Info("模型加载完成");
        }
        catch (Exception ex)
        {
            LastError = Loc.Get("camera.error.modelInitFailedPrefix") + ex.Message;
            Log.Error(LastError);
            _cap?.Dispose();
            _cap = null;
            IsAvailable = false;
            return false;
        }

        _running = true;
        var generation = ++_generation;
        _thread = new Thread(() => Loop(generation))
        {
            IsBackground = true,
            Name = "Absentia.Capture",
            Priority = ThreadPriority.BelowNormal,
        };
        _thread.Start();
        return true;
    }

    /// <summary>
    /// 附着预览：把本路抓到的帧按 <paramref name="targetFps"/> 的节奏投递给 <paramref name="handler"/>。
    /// <para>
    /// 投递发生在**抓帧线程**上（不是 UI 线程），handle 里要做的事越少越好；约定是
    /// 「这一帧的所有权交给 handler」，handler 不保留就必须自己 Dispose。
    /// 之所以用「交出所有权」而不是每次拷两次：2560×1440 的一帧是 11MB，
    /// 预览 15fps 时每帧多拷一次就是 165MB/s 的纯浪费。
    /// </para>
    /// </summary>
    public void AttachPreview(Action<Mat> handler, int targetFps = 15)
    {
        ArgumentNullException.ThrowIfNull(handler);

        var fps = Math.Clamp(targetFps, 1, 30);
        lock (_previewGate)
        {
            _previewHandler = handler;
            _previewIntervalMs = Math.Max(20, 1000 / fps);
        }

        _previewDemand = true;
        _wake.Set();   // 让主循环立刻按新节奏醒来，不用等完 500ms 的检测间隔
        Log.Info($"预览已附着：共享常驻抓帧（目标 {fps}fps / {_previewIntervalMs}ms，检测间隔 {_intervalMs}ms）");
    }

    /// <summary>解除预览：恢复常驻检测的原节奏（不关摄像头，常驻检测继续跑）。</summary>
    public void DetachPreview()
    {
        bool wasActive;
        lock (_previewGate)
        {
            wasActive = _previewHandler is not null;
            _previewHandler = null;
        }

        _previewDemand = false;
        _wake.Set();
        if (wasActive)
            Log.Info("预览已解除：常驻抓帧回到 " + _intervalMs + "ms 间隔");
    }

    /// <summary>
    /// 把这一帧交给预览订阅方。克隆之后所有权转移，调用方（主循环）继续用自己那块 Mat。
    /// 没有订阅者时几乎零成本（只有一次 bool 读）。
    /// </summary>
    private void PublishPreviewFrame(Mat frame)
    {
        Action<Mat>? handler;
        lock (_previewGate)
            handler = _previewHandler;

        if (handler is null)
            return;

        Mat copy;
        try
        {
            copy = frame.Clone();
        }
        catch (Exception ex)
        {
            Log.Error("预览帧克隆失败：" + ex.Message);
            return;
        }

        try
        {
            handler(copy);
        }
        catch (Exception ex)
        {
            copy.Dispose();
            Log.Error("预览帧投递失败：" + ex.Message);
        }
    }

    private bool OpenCamera()
    {
        // 配了 URL 就走网络流，否则仍用本地设备索引（行为与改动前完全一致）。
        if (_cameraUrl is not null)
            return OpenUrlCamera();

        try
        {
            // 后端选择很重要：DirectShow 走 Windows Frame Server，支持多个进程同时读取；
            // Media Foundation 是独占的，会让 Zoom / OBS / 浏览器读不到摄像头。
            // 所以优先 DSHOW，打不开再回退 MSMF（少数只有 MF 驱动的设备）。
            _cap = new VideoCapture();
            if (_cap.Open(_cameraIndex, VideoCaptureAPIs.DSHOW) && _cap.IsOpened())
            {
                Log.Info("摄像头已打开（DirectShow，可与其它程序共享）");
            }
            else
            {
                _cap.Dispose();
                _cap = new VideoCapture();
                if (!_cap.Open(_cameraIndex, VideoCaptureAPIs.MSMF) || !_cap.IsOpened())
                {
                    _cap.Dispose();
                    _cap = null;
                    LastError = Loc.Get("camera.error.openFailedBusy");
                    Log.Warn(LastError);
                    return false;
                }
                Log.Info("摄像头已打开（Media Foundation 回退，此模式下会独占设备）");
            }

            _cap.Set(VideoCaptureProperties.FrameWidth, 1280);
            _cap.Set(VideoCaptureProperties.FrameHeight, 720);
            IsAvailable = true;
            LastError = null;
            return true;
        }
        catch (Exception ex)
        {
            LastError = Loc.Get("camera.error.openExceptionPrefix") + ex.Message;
            Log.Warn(LastError);
            return false;
        }
    }

    /// <summary>
    /// 用 OpenCV 的 FFMPEG 后端打开网络流。OpenCvSharp4.runtime.win 自带
    /// opencv_videoio_ffmpeg*.dll，所以 http:// 的 MJPEG 和 rtsp:// 都能直接吃。
    /// 屏幕尺寸由服务端决定，这里不设 FrameWidth/FrameHeight。
    /// </summary>
    private bool OpenUrlCamera()
    {
        try
        {
            var cap = new VideoCapture();
            if (!cap.Open(_cameraUrl!, VideoCaptureAPIs.FFMPEG) || !cap.IsOpened())
            {
                cap.Dispose();
                LastError = Loc.Get("camera.error.streamOpenFailedPrefix") + _cameraUrl;
                Log.Warn(LastError);
                return false;
            }

            // 网络流要最新的帧，缓冲区压到最小，避免越读越延迟。
            cap.Set(VideoCaptureProperties.BufferSize, 1);
            _cap = cap;
            IsAvailable = true;
            LastError = null;
            Log.Info("摄像头流已打开：" + _cameraUrl);
            return true;
        }
        catch (Exception ex)
        {
            LastError = Loc.Get("camera.error.streamOpenExceptionPrefix") + ex.Message;
            Log.Warn(LastError);
            return false;
        }
    }

    private void Loop(int generation)
    {
        using var frame = new Mat();
        using var resized = new Mat();
        using var faces = new Mat();

        while (StillRunning(generation))
        {
            var started = DateTime.UtcNow;

            if (_cap is null || !_cap.IsOpened())
            {
                if (!OpenCamera())
                {
                    IsAvailable = false;
                    // 唤醒后第一帧成功之前不产生「无人脸」判定：否则醒来第一次上报就会判 Absent 直接锁屏。
                    if (!_awaitingFirstFrame)
                        EmitObservation(new PresenceObservation(false, false, 0, 0), generation);
                    _wake.WaitOne(2000);
                    continue;
                }
            }

            var inferWatch = System.Diagnostics.Stopwatch.StartNew();
            try
            {
                if (!_cap!.Read(frame) || frame.Empty())
                {
                    _readFailures++;
                    if (_readFailures == 1)
                        Log.Warn("摄像头读帧失败，先按「画面中无人脸」上报");

                    if (!_awaitingFirstFrame)
                        EmitObservation(new PresenceObservation(false, false, 0, 0), generation);

                    // 睡眠挂起已经让这一代线程过期：绝不能在挂起期间重开摄像头。
                    if (!StillRunning(generation))
                        break;

                    if (_readFailures >= 10)
                    {
                        Log.Warn("连续读帧失败 10 次，尝试重连摄像头");
                        _readFailures = 0;
                        _cap.Dispose();
                        _cap = null;
                        if (!OpenCamera())
                        {
                            IsAvailable = false;
                            _wake.WaitOne(3000);
                        }
                    }

                    _wake.WaitOne(EffectiveIntervalMs);
                    continue;
                }

                _readFailures = 0;

                if (_awaitingFirstFrame)
                {
                    _awaitingFirstFrame = false;
                    Log.Info("系统唤醒后已读到第一帧，恢复检测（此前不产生无人脸判定）");
                }

                // 读到新帧就先给预览：放在检测之前，画面跟手；检测失败也不影响预览。
                PublishPreviewFrame(frame);

                Cv2.Resize(frame, resized, _detectSize);
                _detector!.Detect(resized, faces);

                var rows = faces.Cols == 15 ? faces.Rows : 0;
                if (rows <= 0)
                {
                    EmitObservation(new PresenceObservation(false, false, 0, 0), generation);
                    SleepRemainder(started);
                    continue;
                }

                var bestIdx = 0;
                double bestArea = -1;
                for (var i = 0; i < rows; i++)
                {
                    var area = (double)faces.At<float>(i, 2) * faces.At<float>(i, 3);
                    if (area > bestArea)
                    {
                        bestArea = area;
                        bestIdx = i;
                    }
                }

                var isOwner = false;
                double similarity = 0;

                if (IdentityEnabled && Template is { Feature.Length: > 0 } template)
                {
                    try
                    {
                        using var faceRow = faces.SubMat(bestIdx, bestIdx + 1, 0, faces.Cols);
                        using var aligned = _recognizer!.AlignCrop(resized, faceRow);
                        var feat = _recognizer.Feature(aligned);
                        similarity = FaceMatcher.Cosine(template.Feature, feat);
                        isOwner = similarity >= Threshold;
                    }
                    catch (Exception ex)
                    {
                        Log.Error("识别异常：" + ex.Message);
                    }
                }
                else
                {
                    isOwner = true; // 身份判定关闭：有人脸即在场
                }

                EmitObservation(new PresenceObservation(true, isOwner, similarity, rows), generation);
            }
            catch (Exception ex)
            {
                Log.Error("抓帧循环异常：" + ex.Message);
                _wake.WaitOne(1000);
            }

            inferWatch.Stop();
            _frameMsTotal += inferWatch.Elapsed.TotalMilliseconds;
            _frameCount++;
            if (_frameCount % 60 == 0)
            {
                Log.Info($"检测耗时：最近 60 帧平均 {_frameMsTotal / _frameCount:F0} ms（目标 < {_intervalMs} ms）");
                _frameMsTotal = 0;
                _frameCount = 0;
            }

            SleepRemainder(started);
        }
    }

    /// <summary>
    /// 有预览订阅时按预览节奏跑（预览 15fps → 66ms），否则按配置的检测间隔（默认 500ms）。
    /// 用事件等而不是 Thread.Sleep：附着/解除的瞬间能被立刻唤醒，用户点开录入窗口时
    /// 不用先等完一个完整的 500ms。
    /// </summary>
    private int EffectiveIntervalMs => _previewDemand ? Math.Min(_intervalMs, _previewIntervalMs) : _intervalMs;

    private void SleepRemainder(DateTime started)
    {
        var elapsed = (int)(DateTime.UtcNow - started).TotalMilliseconds;
        var wait = EffectiveIntervalMs - elapsed;
        if (wait > 0)
            _wake.WaitOne(wait);
    }

    private bool StillRunning(int generation) => _running && _generation == generation;

    private void EmitObservation(PresenceObservation observation, int generation)
    {
        // 挂起 / Stop 之后旧线程残留的那一帧不要上报：它可能正好是「无人脸」。
        if (!StillRunning(generation))
            return;
        ObservationReady?.Invoke(observation);
    }

    /// <summary>
    /// 系统即将睡眠时调用：置停止标志 → 唤醒并 Join（≤1s）→ 释放摄像头。
    /// PBT_APMSUSPEND 只给约 2 秒；Join 超时也要继续释放句柄 —— 睡眠期间 Frame Server 会回收
    /// capture session，醒来后旧句柄基本不可用，所以恢复时无条件重建。
    /// </summary>
    public void SuspendForPower()
    {
        if (_powerSuspended)
            return;

        _powerSuspended = true;
        _running = false;
        _generation++;   // 让超时未退出的旧线程在下一轮循环顶部自行退出，不再碰摄像头
        _wake.Set();

        var thread = _thread;
        if (thread is not null && thread != Thread.CurrentThread
            && !thread.Join(TimeSpan.FromMilliseconds(800)))
        {
            Log.Warn("暂停抓帧：抓帧线程 800ms 内未退出（可能卡在 Read），仍然释放摄像头，恢复时重建");
        }

        _thread = null;

        try
        {
            _cap?.Dispose();
        }
        catch (Exception ex)
        {
            Log.Warn("暂停抓帧：释放摄像头失败：" + ex.Message);
        }

        _cap = null;
        _readFailures = 0;
        IsAvailable = false;
        Log.Info("抓帧已因系统睡眠暂停并释放摄像头");
    }

    /// <summary>
    /// 系统唤醒后调用：重建 VideoCapture + 抓帧线程，保留原有的失败重试。
    /// 模型 / 检测器仍在内存里，可以复用；第一帧成功之前绝不产生「无人脸」判定。
    /// </summary>
    public bool ResumeAfterPower()
    {
        if (!_powerSuspended)
            return _running;

        _powerSuspended = false;

        if (_detector is null || _recognizer is null || string.IsNullOrEmpty(_yunetPath) || string.IsNullOrEmpty(_sfacePath))
        {
            // 之前 Start 就没成功过（模型缺失 / 摄像头失败）：保持原状，不碰硬件。
            Log.Warn("唤醒后不重建抓帧：抓帧器此前未成功启动（模型或摄像头不可用）");
            return false;
        }

        _readFailures = 0;
        _awaitingFirstFrame = true;   // 读到第一帧之前不产生「无人脸」判定
        _running = true;
        var generation = ++_generation;
        _thread = new Thread(() => Loop(generation))
        {
            IsBackground = true,
            Name = "Absentia.Capture",
            Priority = ThreadPriority.BelowNormal,
        };
        _thread.Start();
        Log.Info("系统唤醒：抓帧线程已重建，等待第一帧（首帧成功前不上报）");
        return true;
    }

    public void Stop()
    {
        _running = false;
        _wake.Set();
        _thread?.Join(TimeSpan.FromSeconds(2));
    }

    public void Dispose()
    {
        DetachPreview();
        Stop();
        _cap?.Dispose();
        _cap = null;
        _detector?.Dispose();
        _detector = null;
        _recognizer?.Dispose();
        _recognizer = null;
        _generation++;
        _powerSuspended = false;
    }
}
