using System.IO;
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

    public bool IsAvailable { get; private set; }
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

        // OpenCV 默认按核数开并行，一台 32 核机器会被它吃满好几个核。
        // 这个软件只需要 2fps 的推理，限到 4 线程足够，且不要和用户抢 CPU。
        var threads = Math.Clamp(Environment.ProcessorCount / 8, 2, 4);
        Cv2.SetNumThreads(threads);
        Log.Info($"OpenCV 线程数限制为 {threads}（机器 {Environment.ProcessorCount} 核）");

        if (!File.Exists(yunetPath) || !File.Exists(sfacePath))
        {
            LastError = "模型文件缺失：" + (File.Exists(yunetPath) ? sfacePath : yunetPath);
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
                LastError = "摄像头没有画面输出";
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
            LastError = "模型/检测器初始化失败：" + ex.Message;
            Log.Error(LastError);
            _cap?.Dispose();
            _cap = null;
            IsAvailable = false;
            return false;
        }

        _running = true;
        _thread = new Thread(Loop)
        {
            IsBackground = true,
            Name = "Absentia.Capture",
            Priority = ThreadPriority.BelowNormal,
        };
        _thread.Start();
        return true;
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
                    LastError = "摄像头打开失败（可能被其它程序占用）";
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
            LastError = "摄像头打开异常：" + ex.Message;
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
                LastError = "摄像头流打开失败：" + _cameraUrl;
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
            LastError = "摄像头流打开异常：" + ex.Message;
            Log.Warn(LastError);
            return false;
        }
    }

    private void Loop()
    {
        using var frame = new Mat();
        using var resized = new Mat();
        using var faces = new Mat();

        while (_running)
        {
            var started = DateTime.UtcNow;

            if (_cap is null || !_cap.IsOpened())
            {
                if (!OpenCamera())
                {
                    IsAvailable = false;
                    ObservationReady?.Invoke(new PresenceObservation(false, false, 0, 0));
                    Thread.Sleep(2000);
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

                    ObservationReady?.Invoke(new PresenceObservation(false, false, 0, 0));

                    if (_readFailures >= 10)
                    {
                        Log.Warn("连续读帧失败 10 次，尝试重连摄像头");
                        _readFailures = 0;
                        _cap.Dispose();
                        _cap = null;
                        if (!OpenCamera())
                        {
                            IsAvailable = false;
                            Thread.Sleep(3000);
                        }
                    }

                    Thread.Sleep(_intervalMs);
                    continue;
                }

                _readFailures = 0;

                Cv2.Resize(frame, resized, _detectSize);
                _detector!.Detect(resized, faces);

                var rows = faces.Cols == 15 ? faces.Rows : 0;
                if (rows <= 0)
                {
                    ObservationReady?.Invoke(new PresenceObservation(false, false, 0, 0));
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

                ObservationReady?.Invoke(new PresenceObservation(true, isOwner, similarity, rows));
            }
            catch (Exception ex)
            {
                Log.Error("抓帧循环异常：" + ex.Message);
                Thread.Sleep(1000);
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

    private void SleepRemainder(DateTime started)
    {
        var elapsed = (int)(DateTime.UtcNow - started).TotalMilliseconds;
        var wait = _intervalMs - elapsed;
        if (wait > 0)
            Thread.Sleep(wait);
    }

    public void Stop()
    {
        _running = false;
        _thread?.Join(TimeSpan.FromSeconds(2));
    }

    public void Dispose()
    {
        Stop();
        _cap?.Dispose();
        _cap = null;
        _detector?.Dispose();
        _detector = null;
        _recognizer?.Dispose();
        _recognizer = null;
    }
}
