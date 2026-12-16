using System.IO;
using System.Windows.Media;
using System.Windows.Threading;
using Absentia.App.Localization;
using Absentia.Core;
using OpenCvSharp;

namespace Absentia.App.Services;

/// <summary>某一帧上的人脸探测结果。<see cref="Ok"/> 为 false 表示还没有可用画面。</summary>
public readonly record struct FaceProbe(bool Ok, int FaceCount);

/// <summary>抓取一张人脸特征的结果。</summary>
public readonly record struct FeatureCapture(bool Ok, float[]? Feature, string Message);

/// <summary>
/// 摄像头预览 + 人脸抓帧服务。从 EnrollWizard 的 code-behind 抽出来，
/// 录入向导与首次运行引导共用同一套抓帧/对齐/取特征逻辑。
/// </summary>
public interface ICameraPreviewService : IDisposable
{
    bool IsRunning { get; }
    string? LastError { get; }

    /// <summary>收到新画面（已在 UI 线程，ImageSource 已 Freeze）。</summary>
    event Action<ImageSource>? FrameReady;

    bool Start();
    FaceProbe ProbeFaces();
    FeatureCapture CaptureFeature();
}

/// <summary>
/// 摄像头预览 + 人脸抓帧。两种工作模式：
/// <list type="number">
/// <item>
/// <b>共享帧（优先）</b>：主程序的 <see cref="CaptureInference"/> 正在抓帧时，预览**不打开摄像头**，
/// 而是附着到那一路帧上。这样录入窗口的画面与常驻检测来自同一个事实来源，
/// 不会再出现「两路 DSHOW 抢同一个设备、Open 成功但画面不动」这种无从诊断的黑屏。
/// </item>
/// <item>
/// <b>自开摄像头</b>：主程序没在跑（例如引导阶段 / 检测被禁用 / 抓帧已停止）时，
/// 仍按原来的方式自己 Open 摄像头，保证功能不退化。
/// </item>
/// </list>
/// 两条路径对上层完全等价：<see cref="FrameReady"/> 一样在 UI 线程触发，
/// <see cref="ProbeFaces"/> / <see cref="CaptureFeature"/> 一样用「最新一帧」做检测。
/// </summary>
public sealed class CameraPreviewService : ICameraPreviewService
{
    private const int PreviewIntervalMs = 80;
    private const int PreviewWidthTarget = 960;

    /// <summary>共享帧多久没来就认为这条通道断了（主程序可能刚退出 / 抓帧被停）。</summary>
    private const int SharedFrameStallMs = 3000;

    private readonly Settings _settings;
    private readonly Dispatcher _dispatcher;
    private readonly CaptureInference? _hostCapture;
    private readonly object _gate = new();
    private readonly object _modelGate = new();

    // ---- 自开摄像头路径 ----
    private VideoCapture? _cap;
    private DispatcherTimer? _timer;

    // ---- 共享帧路径 ----
    private CaptureInference? _shared;
    private bool _attached;
    private DispatcherTimer? _attachWatchdog;
    private long _lastSharedFrameTick;
    private long _lastStallLogTick;

    private string? _yunetPath;
    private string? _sfacePath;
    private FaceDetectorYN? _detector;
    private SFaceRecognizer? _recognizer;
    private Mat? _frame;
    private OpenCvSharp.Size _detectSize = new(640, 360);

    /// <param name="hostCapture">
    /// 显式指定要共享哪一路抓帧；为 null 时用 <see cref="AppHost.Current"/> 的常驻抓帧。
    /// 留这个口子是为了离屏自检（<c>Absentia.exe --probe-preview</c>）能在没有 AppHost 的进程里
    /// 走完同一条「附着 → 收帧 → 投递」路径。
    /// </param>
    public CameraPreviewService(Settings settings, CaptureInference? hostCapture = null)
    {
        _settings = settings;
        _hostCapture = hostCapture;
        // 必须用**应用 UI 线程**的 Dispatcher，不能用 Dispatcher.CurrentDispatcher：
        // 后者取的是「调用方所在线程」的 Dispatcher，如果构造发生在后台线程（Task.Run 里），
        // 拿到的是那个后台线程的 Dispatcher —— 它没有消息循环，DispatcherTimer 永远不会 Tick，
        // 于是摄像头虽然打开了、LastError 也是 null，但 FrameReady 一次都不触发，
        // 表现就是「录入人脸窗口打不开摄像头」（向导里就是这么构造的）。
        _dispatcher = System.Windows.Application.Current?.Dispatcher
                      ?? Dispatcher.CurrentDispatcher;
    }

    public bool IsRunning { get; private set; }
    public string? LastError { get; private set; }

    public event Action<ImageSource>? FrameReady;

    /// <summary>当前是不是「共享主程序帧」模式（日志 / 排查用）。</summary>
    public bool IsAttachedToHost => _attached;

    public bool Start()
    {
        if (IsRunning)
            return true;

        _yunetPath = Path.Combine(AppContext.BaseDirectory, "models", "face_detection_yunet_2023mar.onnx");
        _sfacePath = Path.Combine(AppContext.BaseDirectory, "models", "face_recognition_sface_2021dec.onnx");

        if (!File.Exists(_yunetPath) || !File.Exists(_sfacePath))
        {
            LastError = Loc.Get("camera.error.modelsMissingPrefix") + (File.Exists(_yunetPath) ? _sfacePath : _yunetPath);
            Log.Error("摄像头预览：" + LastError);
            return false;
        }

        // OpenCV 默认按核数开并行；和 CaptureInference 一致，限到 2~4 线程。
        Cv2.SetNumThreads(Math.Clamp(Environment.ProcessorCount / 8, 2, 4));

        // 方案 B：主程序正在抓帧 → 复用同一路帧（不打开摄像头）。
        if (TryAttachToHostCapture())
        {
            IsRunning = true;
            LastError = null;
            return true;
        }

        if (!StartOwnCapture())
            return false;

        IsRunning = true;
        LastError = null;
        return true;
    }

    // ---------------- 共享帧路径 ----------------

    private bool TryAttachToHostCapture()
    {
        CaptureInference? host;
        try
        {
            host = _hostCapture ?? AppHost.Current?.Capture;
        }
        catch (Exception ex)
        {
            Log.Warn("预览：读取主程序抓帧状态失败 - " + ex.Message);
            return false;
        }

        if (host is not { IsRunning: true })
            return false;

        _shared = host;
        _attached = true;
        Interlocked.Exchange(ref _lastSharedFrameTick, Environment.TickCount64);

        try
        {
            host.AttachPreview(OnSharedFrame, _settings.Camera.PreviewFps);
        }
        catch (Exception ex)
        {
            Log.Warn("预览：附着到常驻抓帧失败（退回自己开摄像头）- " + ex.Message);
            _attached = false;
            _shared = null;
            return false;
        }

        // 看门狗：主程序如果在这一秒里退出了 / 抓帧被停了，就干净地切回自开摄像头。
        _attachWatchdog = new DispatcherTimer(DispatcherPriority.Background, _dispatcher)
        {
            Interval = TimeSpan.FromSeconds(1),
        };
        _attachWatchdog.Tick += (_, _) => CheckAttachedHealth();
        _attachWatchdog.Start();

        Log.Info("预览：已附着到常驻抓帧（共享帧，不再打开摄像头），目标 "
            + Math.Clamp(_settings.Camera.PreviewFps, 1, 30) + "fps");
        return true;
    }

    /// <summary>
    /// 共享帧回调：在**抓帧线程**上执行，<paramref name="frame"/> 的所有权已经转进来。
    /// 这里只做「转 BitmapSource + 存最新帧 + 投递到 UI 线程」，绝不阻塞抓帧线程。
    /// </summary>
    private void OnSharedFrame(Mat frame)
    {
        Interlocked.Exchange(ref _lastSharedFrameTick, Environment.TickCount64);

        if (!_attached)
        {
            frame.Dispose();
            return;
        }

        ImageSource source;
        Mat preview;
        try
        {
            lock (_modelGate)
                EnsureModelsUnlocked(frame.Width, frame.Height);

            // 先缩到预览宽度再转 BitmapSource：录入窗口里显示的图只有几百像素宽，
            // 拿 2560×1440 原图转 BGRA 是每帧 14MB 的纯浪费（实测 15fps 时单核多吃掉 40%）。
            // 存下来的这一帧同时也是 ProbeFaces / CaptureFeature 的输入 —— 它们本来就会
            // 先 resize 到 _detectSize，所以精度不受影响。
            preview = frame;
            if (frame.Width > PreviewWidthTarget)
            {
                preview = new Mat();
                Cv2.Resize(frame, preview, _detectSize, 0, 0, InterpolationFlags.Area);
                frame.Dispose();
            }

            source = ImageHelper.ToBitmapSource(preview);
        }
        catch (Exception ex)
        {
            LastError = Loc.Get("camera.error.transcodePrefix") + ex.Message;
            Log.Error("预览：共享帧处理失败 - " + ex.Message);
            frame.Dispose();
            return;
        }

        lock (_gate)
        {
            _frame?.Dispose();
            _frame = preview;   // 所有权转移：由 _frame 负责释放
        }

        _dispatcher.BeginInvoke(DispatcherPriority.Background, new Action(() =>
        {
            if (_attached)
                FrameReady?.Invoke(source);
        }));
    }

    private void CheckAttachedHealth()
    {
        if (!_attached || _shared is null)
            return;

        var now = Environment.TickCount64;
        var age = now - Interlocked.Read(ref _lastSharedFrameTick);
        if (age < SharedFrameStallMs)
            return;

        if (_shared.IsRunning)
        {
            // 主程序还在跑但暂时没帧（摄像头在重连）：继续等，别把好好的共享通道拆了。
            if (now - _lastStallLogTick >= 10000)
            {
                _lastStallLogTick = now;
                Log.Warn($"预览：{age}ms 没收到共享帧（常驻抓帧仍在运行，可能摄像头在重连），继续等待");
            }
            return;
        }

        Log.Warn("预览：常驻抓帧已停止（主程序退出 / 检测停用），改为自己打开摄像头");
        DetachShared();
        if (!StartOwnCapture())
        {
            IsRunning = false;
            LastError ??= Loc.Get("camera.unavailable");
            Log.Error("预览：退回自开摄像头也失败 - " + LastError);
        }
    }

    private void DetachShared()
    {
        _attached = false;
        _attachWatchdog?.Stop();
        _attachWatchdog = null;

        var shared = _shared;
        _shared = null;
        try
        {
            shared?.DetachPreview();
        }
        catch (Exception ex)
        {
            Log.Warn("预览：解除共享帧失败 - " + ex.Message);
        }
    }

    // ---------------- 自开摄像头路径 ----------------

    private bool StartOwnCapture()
    {
        try
        {
            _cap = new VideoCapture();
            if (!string.IsNullOrWhiteSpace(_settings.Camera.Url))
            {
                if (!_cap.Open(_settings.Camera.Url, VideoCaptureAPIs.FFMPEG) || !_cap.IsOpened())
                {
                    LastError = Loc.Get("camera.error.streamOpenFailedPrefix") + _settings.Camera.Url;
                    CleanupCapture();
                    return false;
                }

                _cap.Set(VideoCaptureProperties.BufferSize, 1);
            }
            else
            {
                // 与主检测保持一致：DSHOW 优先（可共享），失败回退 MSMF。
                if (!_cap.Open(_settings.Camera.Index, VideoCaptureAPIs.DSHOW) || !_cap.IsOpened())
                {
                    _cap.Dispose();
                    _cap = new VideoCapture();
                    if (!_cap.Open(_settings.Camera.Index, VideoCaptureAPIs.MSMF) || !_cap.IsOpened())
                    {
                        LastError = Loc.Get("camera.error.openFailedBusy");
                        Log.Warn("摄像头预览：DSHOW 与 MSMF 都打不开 index=" + _settings.Camera.Index);
                        CleanupCapture();
                        return false;
                    }
                }

                _cap.Set(VideoCaptureProperties.FrameWidth, 1280);
                _cap.Set(VideoCaptureProperties.FrameHeight, 720);
            }

            using var probe = new Mat();
            if (!_cap.Read(probe) || probe.Empty())
            {
                LastError = Loc.Get("camera.error.noFrames");
                CleanupCapture();
                return false;
            }

            lock (_modelGate)
                EnsureModelsUnlocked(probe.Width, probe.Height);
        }
        catch (Exception ex)
        {
            LastError = Loc.Get("camera.error.initFailedPrefix") + ex.Message;
            Log.Error("摄像头预览初始化失败：" + ex.Message);
            CleanupCapture();
            return false;
        }

        _timer = new DispatcherTimer(DispatcherPriority.Background, _dispatcher)
        {
            Interval = TimeSpan.FromMilliseconds(PreviewIntervalMs),
        };
        _timer.Tick += (_, _) => Pump();
        _timer.Start();
        Log.Info("预览：自己打开摄像头（主程序没在抓帧）");
        return true;
    }

    /// <summary>
    /// 加载检测 / 识别模型。检测输入尺寸只由**首帧**决定（FaceDetectorYN 4.13 没有 SetInputSize），
    /// 之后每帧 resize 到该尺寸 —— 与 CaptureInference 的策略一致。
    /// </summary>
    private void EnsureModelsUnlocked(int frameWidth, int frameHeight)
    {
        if (_detector is not null || _yunetPath is null || _sfacePath is null)
            return;

        var scale = frameWidth > PreviewWidthTarget ? PreviewWidthTarget / (double)frameWidth : 1.0;
        _detectSize = new OpenCvSharp.Size(
            Math.Max(64, (int)(frameWidth * scale)),
            Math.Max(64, (int)(frameHeight * scale)));

        _detector = FaceDetectorYN.Create(_yunetPath, string.Empty, _detectSize, 0.6f, 0.3f, 5000);
        _recognizer = new SFaceRecognizer(_sfacePath);
        Log.Info($"预览：模型已就绪（检测输入 {_detectSize.Width}x{_detectSize.Height}，原始 {frameWidth}x{frameHeight}）");
    }

    private void Pump()
    {
        if (!IsRunning || _cap is null || !_cap.IsOpened())
            return;

        using var next = new Mat();
        if (!_cap.Read(next) || next.Empty())
            return;

        ImageSource source;
        try
        {
            source = ImageHelper.ToBitmapSource(next);
        }
        catch (Exception ex)
        {
            LastError = Loc.Get("camera.error.transcodePrefix") + ex.Message;
            return;
        }

        lock (_gate)
        {
            _frame?.Dispose();
            _frame = next.Clone();
        }

        FrameReady?.Invoke(source);
    }

    // ---------------- 检测 / 取特征 ----------------

    public FaceProbe ProbeFaces()
    {
        var snapshot = SnapshotFrame();
        if (snapshot is null)
            return new FaceProbe(false, 0);

        try
        {
            using (snapshot)
            {
                lock (_modelGate)
                {
                    if (_detector is null)
                        return new FaceProbe(false, 0);

                    using var resized = new Mat();
                    using var faces = new Mat();
                    Cv2.Resize(snapshot, resized, _detectSize);
                    _detector.Detect(resized, faces);
                    return new FaceProbe(true, faces.Cols == 15 ? faces.Rows : 0);
                }
            }
        }
        catch (Exception ex)
        {
            LastError = Loc.Get("camera.error.faceDetectionFailedPrefix") + ex.Message;
            return new FaceProbe(false, 0);
        }
    }

    public FeatureCapture CaptureFeature()
    {
        var snapshot = SnapshotFrame();
        if (snapshot is null)
            return new FeatureCapture(false, null, Loc.Get("enroll.capture.wait"));

        try
        {
            using (snapshot)
            {
                lock (_modelGate)
                {
                    if (_detector is null || _recognizer is null)
                        return new FeatureCapture(false, null, Loc.Get("enroll.capture.notReady"));

                    using var resized = new Mat();
                    using var faces = new Mat();
                    Cv2.Resize(snapshot, resized, _detectSize);
                    _detector.Detect(resized, faces);

                    var rows = faces.Cols == 15 ? faces.Rows : 0;
                    if (rows == 0)
                        return new FeatureCapture(false, null, Loc.Get("enroll.capture.noFace"));

                    // 多张人脸时取面积最大的那张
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

                    using var faceRow = faces.Row(bestIdx);
                    using var aligned = _recognizer.AlignCrop(resized, faceRow);
                    var feature = _recognizer.Feature(aligned);
                    return new FeatureCapture(true, feature, string.Empty);
                }
            }
        }
        catch (Exception ex)
        {
            Log.Error("采集失败：" + ex.Message);
            return new FeatureCapture(false, null, Loc.Get("enroll.capture.failedPrefix") + ex.Message);
        }
    }

    private Mat? SnapshotFrame()
    {
        lock (_gate)
            return _frame?.Clone();
    }

    private void CleanupCapture()
    {
        _timer?.Stop();
        _timer = null;
        _cap?.Dispose();
        _cap = null;

        lock (_modelGate)
        {
            _detector?.Dispose();
            _detector = null;
            _recognizer?.Dispose();
            _recognizer = null;
        }

        lock (_gate)
        {
            _frame?.Dispose();
            _frame = null;
        }
    }

    public void Dispose()
    {
        IsRunning = false;
        DetachShared();
        CleanupCapture();
    }
}
