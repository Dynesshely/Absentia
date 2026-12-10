using System.IO;
using System.Windows;
using System.Windows.Threading;
using Absentia.App.Chrome;
using Absentia.Core;
using OpenCvSharp;

namespace Absentia.App;

public partial class EnrollWizard : ChromeWindow
{
    private const int TargetSamples = 10;

    private readonly Settings _settings;
    private readonly TemplateStore _store;
    private readonly Action _onSaved;
    private readonly List<float[]> _samples = [];
    private readonly object _gate = new();

    private VideoCapture? _cap;
    private FaceDetectorYN? _detector;
    private SFaceRecognizer? _recognizer;
    private DispatcherTimer? _timer;
    private Mat? _frame;
    private OpenCvSharp.Size _detectSize = new(640, 360);
    private bool _closed;

    public EnrollWizard(Settings settings, TemplateStore store, Action onSaved)
    {
        _settings = settings;
        _store = store;
        _onSaved = onSaved;

        InitializeComponent();
        Closed += (_, _) => Cleanup();

        if (!StartCamera())
        {
            HintText.Text = "摄像头或模型不可用，无法录入。";
            CaptureButton.IsEnabled = false;
        }
    }

    private bool StartCamera()
    {
        var baseDir = AppContext.BaseDirectory;
        var yunet = Path.Combine(baseDir, "models", "face_detection_yunet_2023mar.onnx");
        var sface = Path.Combine(baseDir, "models", "face_recognition_sface_2021dec.onnx");

        try
        {
            _cap = new VideoCapture();
            if (!string.IsNullOrWhiteSpace(_settings.Camera.Url))
            {
                if (!_cap.Open(_settings.Camera.Url, VideoCaptureAPIs.FFMPEG) || !_cap.IsOpened())
                    return false;
                _cap.Set(VideoCaptureProperties.BufferSize, 1);
            }
            else
            {
                if (!_cap.Open(_settings.Camera.Index, VideoCaptureAPIs.MSMF) || !_cap.IsOpened())
                    return false;

                _cap.Set(VideoCaptureProperties.FrameWidth, 1280);
                _cap.Set(VideoCaptureProperties.FrameHeight, 720);
            }

            using var probe = new Mat();
            if (!_cap.Read(probe) || probe.Empty())
                return false;

            var scale = probe.Width > 960 ? 960.0 / probe.Width : 1.0;
            _detectSize = new OpenCvSharp.Size(
                Math.Max(64, (int)(probe.Width * scale)),
                Math.Max(64, (int)(probe.Height * scale)));

            _detector = FaceDetectorYN.Create(yunet, string.Empty, _detectSize, 0.6f, 0.3f, 5000);
            _recognizer = new SFaceRecognizer(sface);
        }
        catch (Exception ex)
        {
            Log.Error("录入向导初始化失败：" + ex.Message);
            return false;
        }

        _timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(80) };
        _timer.Tick += (_, _) => Pump();
        _timer.Start();
        return true;
    }

    private void Pump()
    {
        if (_closed || _cap is null || !_cap.IsOpened())
            return;

        using var next = new Mat();
        if (!_cap.Read(next) || next.Empty())
            return;

        lock (_gate)
        {
            _frame?.Dispose();
            _frame = next.Clone();
            Preview.Source = ImageHelper.ToBitmapSource(_frame);
        }
    }

    private void OnCapture(object sender, RoutedEventArgs e)
    {
        if (_samples.Count >= TargetSamples)
        {
            HintText.Text = "已采集足够样本，点「完成并保存」。";
            return;
        }

        Mat? snapshot;
        lock (_gate)
        {
            snapshot = _frame?.Clone();
        }

        if (snapshot is null)
        {
            HintText.Text = "还没有画面，稍等一秒。";
            return;
        }

        try
        {
            using (snapshot)
            using (var resized = new Mat())
            using (var faces = new Mat())
            {
                Cv2.Resize(snapshot, resized, _detectSize);
                _detector!.Detect(resized, faces);

                var rows = faces.Cols == 15 ? faces.Rows : 0;
                if (rows == 0)
                {
                    HintText.Text = "没有检测到人脸，正对摄像头再试。";
                    return;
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

                using var faceRow = faces.Row(bestIdx);
                using var aligned = _recognizer!.AlignCrop(resized, faceRow);
                var feat = _recognizer.Feature(aligned);
                _samples.Add(feat);
                ProgressText.Text = $"已采集 {_samples.Count} / {TargetSamples}";

                HintText.Text = _samples.Count switch
                {
                    < 4 => "继续：正对摄像头。",
                    < 7 => "继续：把头缓慢转向左侧 / 右侧。",
                    < 10 => "继续：稍微抬头、再低头。",
                    _ => "样本够了，点「完成并保存」。",
                };
            }
        }
        catch (Exception ex)
        {
            Log.Error("采集失败：" + ex.Message);
            HintText.Text = "采集失败：" + ex.Message;
        }
    }

    private void OnSave(object sender, RoutedEventArgs e)
    {
        if (_samples.Count < 5)
        {
            HintText.Text = "至少需要 5 张样本，建议 10 张。";
            return;
        }

        var template = new FaceTemplate
        {
            Feature = FaceMatcher.Average(_samples),
            SampleCount = _samples.Count,
            CreatedUtc = DateTime.UtcNow,
        };

        _store.Save(template);
        Log.Info($"人脸模板已保存（{template.SampleCount} 张）");
        _onSaved();
        Close();
    }

    private void Cleanup()
    {
        _closed = true;
        _timer?.Stop();
        _timer = null;

        lock (_gate)
        {
            _frame?.Dispose();
            _frame = null;
        }

        _cap?.Dispose();
        _cap = null;
        _detector?.Dispose();
        _detector = null;
        _recognizer?.Dispose();
        _recognizer = null;
    }
}
