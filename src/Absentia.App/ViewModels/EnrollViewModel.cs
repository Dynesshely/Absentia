using System.Windows.Media;
using Absentia.App.Localization;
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

    private readonly TemplateStore _store;
    private readonly Action _onSaved;
    private readonly ICameraPreviewService _camera;
    private readonly List<float[]> _samples = [];

    private ImageSource? _previewImage;
    private string _hintText = Loc.Get("enroll.hint.default");
    private string _progressText = Loc.Format("enroll.progressFormat", 0, TargetSamples);
    private double _progressPercent;
    private bool _disposed;

    private bool _cancelConfirmPending;
    private string _cancelButtonText = Loc.Get("common.cancel");
    private bool _clearConfirmPending;
    private string _clearButtonText = Loc.Get("enroll.clearSaved");
    private string _templateStatusText = Loc.Get("enroll.noTemplate");
    private bool _hasSavedTemplate;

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
        CancelCommand = new RelayCommand(Cancel);
        ClearSavedCommand = new RelayCommand(ClearSaved);

        RefreshTemplateStatus();
    }

    public event EventHandler? CloseRequested;

    public RelayCommand CaptureCommand { get; }
    public RelayCommand SaveCommand { get; }

    /// <summary>取消录入：不写任何数据，已有模板不受影响（采集中的特征直接丢弃）。</summary>
    public RelayCommand CancelCommand { get; }

    /// <summary>清除已保存的人脸特征（TemplateStore.Clear()），清空后需要重新录入。</summary>
    public RelayCommand ClearSavedCommand { get; }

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

    /// <summary>取消按钮文案：有未保存样本时第一次点击会变成确认文案。</summary>
    public string CancelButtonText
    {
        get => _cancelButtonText;
        private set => SetProperty(ref _cancelButtonText, value);
    }

    public string ClearButtonText
    {
        get => _clearButtonText;
        private set => SetProperty(ref _clearButtonText, value);
    }

    /// <summary>已保存的人脸模板状态：已保存 N 张样本 / 未录入人脸。</summary>
    public string TemplateStatusText
    {
        get => _templateStatusText;
        private set => SetProperty(ref _templateStatusText, value);
    }

    /// <summary>窗口 Loaded 时调用：打开摄像头并启动预览。</summary>
    public void Start()
    {
        RefreshTemplateStatus();

        if (!_camera.Start())
        {
            HintText = Loc.Get("enroll.cameraUnavailable");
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
            HintText = Loc.Get("enroll.enoughSamples");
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

        // 有新样本进来就撤销「取消」的待确认状态
        if (_cancelConfirmPending)
        {
            _cancelConfirmPending = false;
            CancelButtonText = Loc.Get("common.cancel");
        }

        ProgressText = Loc.Format("enroll.progressFormat", _samples.Count, TargetSamples);
        ProgressPercent = Math.Min(100, _samples.Count * 100.0 / TargetSamples);

        HintText = _samples.Count switch
        {
            < 4 => Loc.Get("enroll.continue.front"),
            < 7 => Loc.Get("enroll.continue.sides"),
            < 10 => Loc.Get("enroll.continue.tilt"),
            _ => Loc.Get("enroll.continue.save"),
        };

        CaptureCommand.RaiseCanExecuteChanged();
    }

    private void Save()
    {
        if (_samples.Count < MinimumSamples)
        {
            HintText = Loc.Get("enroll.needMore");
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
        RefreshTemplateStatus();
        _onSaved();
        CloseRequested?.Invoke(this, EventArgs.Empty);
    }

    private void Cancel()
    {
        if (_samples.Count > 0 && !_cancelConfirmPending)
        {
            // 简单二次确认：不弹系统对话框，按钮自己变成确认文案
            _cancelConfirmPending = true;
            CancelButtonText = Loc.Format("enroll.cancelConfirmFormat", _samples.Count);
            HintText = Loc.Format("enroll.cancelConfirmHintFormat", _samples.Count);
            return;
        }

        Log.Info("人脸录入已取消，未写入任何数据");
        CloseRequested?.Invoke(this, EventArgs.Empty);
    }

    private void ClearSaved()
    {
        if (!_hasSavedTemplate)
        {
            HintText = Loc.Get("enroll.noSaved");
            return;
        }

        if (!_clearConfirmPending)
        {
            _clearConfirmPending = true;
            ClearButtonText = Loc.Get("enroll.clearConfirmButton");
            HintText = Loc.Get("enroll.clearConfirmHint");
            return;
        }

        try
        {
            _store.Clear();
            Log.Info("已清除已保存的人脸模板");
            RefreshTemplateStatus();
            HintText = Loc.Get("enroll.cleared");
            // 让宿主重新加载模板（此时为 null，身份判定随之失效）
            _onSaved();
        }
        catch (Exception ex)
        {
            Log.Error("清除人脸模板失败：" + ex.Message);
            HintText = Loc.Get("enroll.clearFailedPrefix") + ex.Message;
        }
        finally
        {
            _clearConfirmPending = false;
            ClearButtonText = Loc.Get("enroll.clearSaved");
        }
    }

    private void RefreshTemplateStatus()
    {
        try
        {
            var existing = _store.Load();
            _hasSavedTemplate = existing is not null;
            TemplateStatusText = existing is { SampleCount: > 0 } template
                ? Loc.Format("enroll.templateStatusFormat", template.SampleCount)
                : Loc.Get("enroll.noTemplate");
        }
        catch (Exception ex)
        {
            Log.Warn("读取人脸模板状态失败：" + ex.Message);
            _hasSavedTemplate = false;
            TemplateStatusText = Loc.Get("enroll.noTemplate");
        }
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
