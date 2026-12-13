using System.IO;
using System.Windows.Media;
using System.Windows.Threading;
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

public sealed class CameraPreviewService : ICameraPreviewService
{
    private const int PreviewIntervalMs = 80;
    private const int PreviewWidthTarget = 960;

    private readonly Settings _settings;
    private readonly Dispatcher _dispatcher;
    private readonly object _gate = new();

    private VideoCapture? _cap;
    private FaceDetectorYN? _detector;
    private SFaceRecognizer? _recognizer;
    private DispatcherTimer? _timer;
    private Mat? _frame;
    private OpenCvSharp.Size _detectSize = new(640, 360);

    public CameraPreviewService(Settings settings)
    {
        _settings = settings;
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

    public bool Start()
    {
        if (IsRunning)
            return true;

        var baseDir = AppContext.BaseDirectory;
        var yunet = Path.Combine(baseDir, "models", "face_detection_yunet_2023mar.onnx");
        var sface = Path.Combine(baseDir, "models", "face_recognition_sface_2021dec.onnx");

        // OpenCV 默认按核数开并行；和 CaptureInference 一致，限到 2~4 线程。
        Cv2.SetNumThreads(Math.Clamp(Environment.ProcessorCount / 8, 2, 4));

        try
        {
            _cap = new VideoCapture();
            if (!string.IsNullOrWhiteSpace(_settings.Camera.Url))
            {
                if (!_cap.Open(_settings.Camera.Url, VideoCaptureAPIs.FFMPEG) || !_cap.IsOpened())
                {
                    LastError = "摄像头流打开失败：" + _settings.Camera.Url;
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
                        LastError = "摄像头打开失败（可能被其它程序占用）";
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
                LastError = "摄像头没有画面输出";
                CleanupCapture();
                return false;
            }

            var scale = probe.Width > PreviewWidthTarget ? PreviewWidthTarget / (double)probe.Width : 1.0;
            _detectSize = new OpenCvSharp.Size(
                Math.Max(64, (int)(probe.Width * scale)),
                Math.Max(64, (int)(probe.Height * scale)));

            _detector = FaceDetectorYN.Create(yunet, string.Empty, _detectSize, 0.6f, 0.3f, 5000);
            _recognizer = new SFaceRecognizer(sface);
        }
        catch (Exception ex)
        {
            LastError = "摄像头/模型初始化失败：" + ex.Message;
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
        IsRunning = true;
        LastError = null;
        return true;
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
            LastError = "预览转码失败：" + ex.Message;
            return;
        }

        lock (_gate)
        {
            _frame?.Dispose();
            _frame = next.Clone();
        }

        FrameReady?.Invoke(source);
    }

    public FaceProbe ProbeFaces()
    {
        var snapshot = SnapshotFrame();
        if (snapshot is null || _detector is null)
            return new FaceProbe(false, 0);

        try
        {
            using (snapshot)
            using (var resized = new Mat())
            using (var faces = new Mat())
            {
                Cv2.Resize(snapshot, resized, _detectSize);
                _detector.Detect(resized, faces);
                return new FaceProbe(true, faces.Cols == 15 ? faces.Rows : 0);
            }
        }
        catch (Exception ex)
        {
            LastError = "人脸检测失败：" + ex.Message;
            return new FaceProbe(false, 0);
        }
    }

    public FeatureCapture CaptureFeature()
    {
        var snapshot = SnapshotFrame();
        if (snapshot is null)
            return new FeatureCapture(false, null, "还没有画面，稍等一秒。");

        if (_detector is null || _recognizer is null)
            return new FeatureCapture(false, null, "摄像头未就绪。");

        try
        {
            using (snapshot)
            using (var resized = new Mat())
            using (var faces = new Mat())
            {
                Cv2.Resize(snapshot, resized, _detectSize);
                _detector.Detect(resized, faces);

                var rows = faces.Cols == 15 ? faces.Rows : 0;
                if (rows == 0)
                    return new FeatureCapture(false, null, "没有检测到人脸，正对摄像头再试。");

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
        catch (Exception ex)
        {
            Log.Error("采集失败：" + ex.Message);
            return new FeatureCapture(false, null, "采集失败：" + ex.Message);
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
        _detector?.Dispose();
        _detector = null;
        _recognizer?.Dispose();
        _recognizer = null;
        lock (_gate)
        {
            _frame?.Dispose();
            _frame = null;
        }
    }

    public void Dispose()
    {
        IsRunning = false;
        CleanupCapture();
    }
}
