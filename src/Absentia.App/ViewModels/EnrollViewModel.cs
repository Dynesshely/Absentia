using System.Windows.Media;
using Absentia.App.Mvvm;
using Absentia.App.Services;
using Absentia.Core;

namespace Absentia.App.ViewModels;

/// <summary>
/// 人脸录入向导的 ViewModel：预览帧、采集进度、提示文案、采集/保存命令。
/// 抓帧与特征提取在 <see cref="ICameraPreviewService"/> 里，这里只处理录入流程状态。
/// </summary>
public sealed class EnrollViewModel : ObservableObject, IDisposable
{
    public const int TargetSamples = 10;
    public const int MinimumSamples = 5;

    private const string DefaultHint = "提示：第 1~4 张正面，第 5~7 张左右侧脸，第 8~10 张抬头/低头。";

    private readonly TemplateStore _store;
    private readonly Action _onSaved;
    private readonly ICameraPreviewService _camera;
    private readonly List<float[]> _samples = [];

    private ImageSource? _previewImage;
    private string _hintText = DefaultHint;
    private string _progressText = $"已采集 0 / {TargetSamples}";
    private double _progressPercent;
    private bool _disposed;

    public EnrollViewModel(Settings settings, TemplateStore store, Action onSaved)
        : this(settings, store, onSaved, new CameraPreviewService(settings))
    {
    }

    public EnrollViewModel(Settings settings, TemplateStore store, Action onSaved, ICameraPreviewService camera)
    {
        _store = store;
        _onSaved = onSaved;
        _camera = camera;
        _camera.FrameReady += OnFrameReady;

        CaptureCommand = new RelayCommand(Capture, () => _camera.IsRunning && _samples.Count < TargetSamples);
        SaveCommand = new RelayCommand(Save);
    }

    public event EventHandler? CloseRequested;

    public RelayCommand CaptureCommand { get; }
    public RelayCommand SaveCommand { get; }

    public ImageSource? PreviewImage
    {
        get => _previewImage;
        private set => SetProperty(ref _previewImage, value);
    }

    public string HintText
    {
        get => _hintText;
        private set => SetProperty(ref _hintText, value);
    }

    public string ProgressText
    {
        get => _progressText;
        private set => SetProperty(ref _progressText, value);
    }

    /// <summary>0~100，给进度条用。</summary>
    public double ProgressPercent
    {
        get => _progressPercent;
        private set => SetProperty(ref _progressPercent, value);
    }

    /// <summary>窗口 Loaded 时调用：打开摄像头并启动预览。</summary>
    public void Start()
    {
        if (!_camera.Start())
        {
            HintText = "摄像头或模型不可用，无法录入。";
            CaptureCommand.RaiseCanExecuteChanged();
            return;
        }

        CaptureCommand.RaiseCanExecuteChanged();
    }

    private void OnFrameReady(ImageSource frame) => PreviewImage = frame;

    private void Capture()
    {
        if (_samples.Count >= TargetSamples)
        {
            HintText = "已采集足够样本，点「完成并保存」。";
            return;
        }

        var result = _camera.CaptureFeature();
        if (!result.Ok)
        {
            HintText = result.Message;
            return;
        }

        if (result.Feature is { Length: > 0 })
            _samples.Add(result.Feature);

        ProgressText = $"已采集 {_samples.Count} / {TargetSamples}";
        ProgressPercent = Math.Min(100, _samples.Count * 100.0 / TargetSamples);

        HintText = _samples.Count switch
        {
            < 4 => "继续：正对摄像头。",
            < 7 => "继续：把头缓慢转向左侧 / 右侧。",
            < 10 => "继续：稍微抬头、再低头。",
            _ => "样本够了，点「完成并保存」。",
        };

        CaptureCommand.RaiseCanExecuteChanged();
    }

    private void Save()
    {
        if (_samples.Count < MinimumSamples)
        {
            HintText = "至少需要 5 张样本，建议 10 张。";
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
        CloseRequested?.Invoke(this, EventArgs.Empty);
    }

    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;

        _camera.FrameReady -= OnFrameReady;
        _camera.Dispose();
    }
}
