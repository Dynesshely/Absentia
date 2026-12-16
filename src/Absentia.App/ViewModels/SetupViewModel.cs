using System.Windows.Media;
using System.Windows.Threading;
using Absentia.App.Mvvm;
using Absentia.App.Services;
using Absentia.Core;

namespace Absentia.App.ViewModels;

public enum SetupStep
{
    Welcome = 0,
    Password = 1,
    Camera = 2,
    Done = 3,
}

/// <summary>左侧步骤清单的一条只读展示项（不承载跳转逻辑）。</summary>
public sealed class SetupStepInfo : ObservableObject
{
    private bool _isCurrent;
    private bool _isDone;

    public SetupStepInfo(int number, string title, string description)
    {
        Number = number;
        Title = title;
        Description = description;
    }

    public int Number { get; }
    public string NumberText => Number.ToString("00");
    public string Title { get; }
    public string Description { get; }

    public bool IsCurrent
    {
        get => _isCurrent;
        set => SetProperty(ref _isCurrent, value);
    }

    public bool IsDone
    {
        get => _isDone;
        set => SetProperty(ref _isDone, value);
    }
}

/// <summary>
/// 首次运行引导的状态机（纯 UI 侧，不动 AppHost 的检测/锁屏状态机）：
///   欢迎 → 账户密码（TPM 封装 / 可跳过） → 摄像头检查 → 完成并启动。
/// 每位用户的默认选择：能封装就封装，封装不了（非管理员 / 缺 TpmSeal）明确提示并允许跳过。
/// </summary>
public sealed class SetupViewModel : ObservableObject, IDisposable
{
    private const int TotalSteps = 4;

    private readonly Settings _settings;
    private readonly TemplateStore _templateStore;
    private readonly IFirstRunService _firstRun;
    private readonly ITpmSealService _tpm;
    private readonly Func<ICameraPreviewService> _cameraFactory;
    private readonly SetupStepInfo[] _steps;

    private SetupStep _step = SetupStep.Welcome;
    private TpmSealAvailability _tpmAvailability;

    private string _password = string.Empty;
    private bool _skipPassword;
    private bool _isSealing;
    private bool _passwordSealed;
    private string _tpmStatusText = string.Empty;
    private bool _tpmAvailable;

    private ICameraPreviewService? _camera;
    private DispatcherTimer? _probeTimer;
    private ImageSource? _previewImage;
    private string _cameraStatusText = "尚未检查摄像头。";
    private bool _faceDetected;
    private bool _cameraAvailable;
    private bool _cameraCheckPassed;

    private string _passwordSummary = string.Empty;
    private string _cameraSummary = string.Empty;
    private string _faceSummary = string.Empty;
    private bool _hasFaceTemplate;

    private bool _disposed;

    public SetupViewModel(
        Settings settings,
        TemplateStore templateStore,
        IFirstRunService firstRun,
        ITpmSealService? tpm = null,
        Func<ICameraPreviewService>? cameraFactory = null)
    {
        _settings = settings;
        _templateStore = templateStore;
        _firstRun = firstRun;
        _tpm = tpm ?? new TpmSealService();
        _cameraFactory = cameraFactory ?? (() => new CameraPreviewService(_settings));

        NextCommand = new RelayCommand(GoNext, () => CanGoNext);
        BackCommand = new RelayCommand(GoBack, () => CanGoBack);
        CancelCommand = new RelayCommand(() => CloseRequested?.Invoke(this, EventArgs.Empty));
        SealPasswordCommand = new RelayCommand(SealPasswordAsync, () => CanSealPassword);

        _steps =
        [
            new(1, "欢迎", "它做什么、不做什么"),
            new(2, "账户密码", "可选 · TPM 封装"),
            new(3, "摄像头检查", "确认能开到画面"),
            new(4, "完成", "检查结果并启动"),
        ];

        var availability = _tpm.CheckAvailability();
        _tpmAvailable = availability != TpmSealAvailability.ToolMissing;
        _tpmAvailability = availability;
        TpmStatusText = _tpm.DescribeAvailability();

        if (!_tpmAvailable)
        {
            // 工具缺失：明确告知并直接进入「跳过」，不假装能封装
            SkipPassword = true;
        }

        UpdateStepStates();
    }

    /// <summary>用户关闭窗口（X / 取消）：宿主据此决定是否仍启动保护。</summary>
    public event EventHandler? CloseRequested;

    /// <summary>引导完成（已写 .configured 标记）：宿主据此启动 Absentia。</summary>
    public event EventHandler? Completed;

    public RelayCommand NextCommand { get; }
    public RelayCommand BackCommand { get; }
    public RelayCommand CancelCommand { get; }
    public RelayCommand SealPasswordCommand { get; }

    // ---------------- 步骤 ----------------

    public SetupStep Step => _step;

    public int StepNumber => (int)_step + 1;

    public string StepHeader => _step switch
    {
        SetupStep.Welcome => "欢迎",
        SetupStep.Password => "账户密码",
        SetupStep.Camera => "摄像头检查",
        _ => "完成",
    };

    public string StepIndicator => $"第 {StepNumber} 步 / 共 {TotalSteps} 步 · {StepHeader}";

    public double StepProgress => StepNumber * 100.0 / TotalSteps;

    /// <summary>左侧步骤清单（只读展示；不提供跳步，避免绕过密码封装 / 摄像头检查）。</summary>
    public IReadOnlyList<SetupStepInfo> Steps => _steps;

    public bool AtWelcome => _step == SetupStep.Welcome;
    public bool AtPassword => _step == SetupStep.Password;
    public bool AtCamera => _step == SetupStep.Camera;
    public bool AtDone => _step == SetupStep.Done;

    public string PrimaryActionText => _step switch
    {
        SetupStep.Welcome => "开始",
        SetupStep.Done => "启动 Absentia",
        _ => "下一步",
    };

    public bool CanGoBack => _step is SetupStep.Password or SetupStep.Camera;

    public bool CanGoNext => _step switch
    {
        SetupStep.Password => SkipPassword || PasswordSealed,
        _ => true,
    };

    public string BackButtonHint => CanGoBack ? string.Empty : "已是第一步";

    // ---------------- 只读展示文案（给新引导界面的徽标 / 键值卡片） ----------------

    public bool TpmAvailable => _tpmAvailable;

    public string TpmBadgeText => _tpmAvailability switch
    {
        TpmSealAvailability.Available => "可用",
        TpmSealAvailability.NeedsElevation => "需授权",
        _ => "不可用",
    };

    public string SealStateText => PasswordSealed
        ? "已封装到本机 · 换机器需重新封装"
        : "尚未封装";

    public string PasswordBadgeText => PasswordSealed ? "已封装" : "已跳过";

    public bool CameraCheckPassed => _cameraCheckPassed;

    public string CameraBadgeText => _cameraCheckPassed ? "通过" : "未就绪";

    public bool HasFaceTemplate => _hasFaceTemplate;

    public string FaceBadgeText => _hasFaceTemplate ? "已有" : "待补";

    public string LockModeSummary => _settings.Lock.Mode switch
    {
        LockScreenMode.Topmost => "仅 Topmost 遮罩",
        LockScreenMode.WinlogonOverlay => "系统锁屏 + Winlogon overlay",
        _ => $"先遮罩，{_settings.Lock.OverlaySwitchSec} 秒后转系统锁屏",
    };

    // ---------------- 密码页 ----------------

    public string Password
    {
        get => _password;
        set
        {
            if (!SetProperty(ref _password, value))
                return;

            if (PasswordSealed && !string.IsNullOrEmpty(value))
            {
                // 改过密码就必须重新封装；但程序清空输入框（封装成功后自动清空）不算修改
                _passwordSealed = false;
                OnPropertyChanged(nameof(PasswordSealed));
                OnPropertyChanged(nameof(SealStateText));
                OnPropertyChanged(nameof(PasswordBadgeText));
                TpmStatusText = _tpm.DescribeAvailability();
            }

            OnPropertyChanged(nameof(CanGoNext));
            NextCommand.RaiseCanExecuteChanged();
            SealPasswordCommand.RaiseCanExecuteChanged();
        }
    }

    public bool SkipPassword
    {
        get => _skipPassword;
        set
        {
            if (!SetProperty(ref _skipPassword, value))
                return;

            OnPropertyChanged(nameof(PasswordInputEnabled));
            OnPropertyChanged(nameof(CanGoNext));
            NextCommand.RaiseCanExecuteChanged();
            SealPasswordCommand.RaiseCanExecuteChanged();

            if (value)
            {
                Password = string.Empty;
                PasswordSealed = false;
            }
        }
    }

    public bool PasswordInputEnabled => !SkipPassword;

    public bool IsSealing
    {
        get => _isSealing;
        private set
        {
            if (!SetProperty(ref _isSealing, value))
                return;

            SealPasswordCommand.RaiseCanExecuteChanged();
            OnPropertyChanged(nameof(CanSealPassword));
        }
    }

    public bool PasswordSealed
    {
        get => _passwordSealed;
        private set
        {
            if (!SetProperty(ref _passwordSealed, value))
                return;

            OnPropertyChanged(nameof(CanGoNext));
            NextCommand.RaiseCanExecuteChanged();
            OnPropertyChanged(nameof(SealStateText));
            OnPropertyChanged(nameof(PasswordBadgeText));
        }
    }

    public bool CanSealPassword => !SkipPassword && !IsSealing && !string.IsNullOrEmpty(Password);

    public string TpmStatusText
    {
        get => _tpmStatusText;
        private set => SetProperty(ref _tpmStatusText, value);
    }

    // ---------------- 摄像头页 ----------------

    public ImageSource? PreviewImage
    {
        get => _previewImage;
        private set => SetProperty(ref _previewImage, value);
    }

    public string CameraStatusText
    {
        get => _cameraStatusText;
        private set => SetProperty(ref _cameraStatusText, value);
    }

    public bool FaceDetected
    {
        get => _faceDetected;
        private set
        {
            if (!SetProperty(ref _faceDetected, value))
                return;

            OnPropertyChanged(nameof(FaceStatusText));
        }
    }

    public bool CameraAvailable
    {
        get => _cameraAvailable;
        private set => SetProperty(ref _cameraAvailable, value);
    }

    public string FaceStatusText => !CameraAvailable ? "摄像头未就绪" : FaceDetected ? "检测到人脸" : "画面中没有人脸";

    // ---------------- 完成页 ----------------

    public string PasswordSummary
    {
        get => _passwordSummary;
        private set => SetProperty(ref _passwordSummary, value);
    }

    public string CameraSummary
    {
        get => _cameraSummary;
        private set => SetProperty(ref _cameraSummary, value);
    }

    public string FaceSummary
    {
        get => _faceSummary;
        private set => SetProperty(ref _faceSummary, value);
    }

    // ---------------- 命令实现 ----------------

    private void GoNext()
    {
        switch (_step)
        {
            case SetupStep.Welcome:
                SetStep(SetupStep.Password);
                break;

            case SetupStep.Password:
                SetStep(SetupStep.Camera);
                break;

            case SetupStep.Camera:
                SetCameraCheckPassed(CameraAvailable);
                StopCamera();
                BuildSummary();
                SetStep(SetupStep.Done);
                break;

            case SetupStep.Done:
                Finish();
                break;
        }
    }

    private void GoBack()
    {
        switch (_step)
        {
            case SetupStep.Password:
                SetStep(SetupStep.Welcome);
                break;

            case SetupStep.Camera:
                StopCamera();
                SetStep(SetupStep.Password);
                break;
        }
    }

    private async void SealPasswordAsync()
    {
        if (IsSealing)
            return;

        // 先验证密码，避免把错密码封进 TPM（那会让自动解锁永远失败且难排查）
        if (!Services.CredentialValidator.Validate(Password, out var validationError))
        {
            TpmStatusText = "密码校验失败：" + validationError;
            return;
        }

        IsSealing = true;
        TpmStatusText = "正在唤起管理员授权…（请在 UAC 弹窗里选择「是」）";

        try
        {
            var result = await _tpm.SealAsync(Password);
            if (result.IsSuccess)
            {
                // 顺序很重要：先清空输入（此时 PasswordSealed 仍为 false，不会触发“重新封装”逻辑），
                // 再置密封标记，否则会被 Password setter 立刻重置回 false，导致「下一步」永远不亮。
                Password = string.Empty;
                PasswordSealed = true;
                TpmStatusText = result.Message;
            }
            else
            {
                PasswordSealed = false;
                TpmStatusText = result.Message;
            }
        }
        catch (Exception ex)
        {
            Log.Error("TPM 封装失败：" + ex);
            TpmStatusText = "TPM 封装失败：" + ex.Message;
            PasswordSealed = false;
        }
        finally
        {
            IsSealing = false;
            SealPasswordCommand.RaiseCanExecuteChanged();
        }
    }

    private void Finish()
    {
        try
        {
            _firstRun.MarkConfigured();
            Log.Info("首次运行引导完成，已写入 " + _firstRun.MarkerPath);
        }
        catch (Exception ex)
        {
            Log.Error("写入 .configured 失败：" + ex.Message);
        }

        Completed?.Invoke(this, EventArgs.Empty);
        CloseRequested?.Invoke(this, EventArgs.Empty);
    }

    private void SetStep(SetupStep next)
    {
        if (_step == next)
            return;

        if (next == SetupStep.Camera)
            StartCamera();

        _step = next;
        UpdateStepStates();

        OnPropertyChanged(nameof(Step));
        OnPropertyChanged(nameof(StepNumber));
        OnPropertyChanged(nameof(StepHeader));
        OnPropertyChanged(nameof(StepIndicator));
        OnPropertyChanged(nameof(StepProgress));
        OnPropertyChanged(nameof(AtWelcome));
        OnPropertyChanged(nameof(AtPassword));
        OnPropertyChanged(nameof(AtCamera));
        OnPropertyChanged(nameof(AtDone));
        OnPropertyChanged(nameof(PrimaryActionText));
        OnPropertyChanged(nameof(CanGoBack));
        OnPropertyChanged(nameof(CanGoNext));
        OnPropertyChanged(nameof(BackButtonHint));

        BackCommand.RaiseCanExecuteChanged();
        NextCommand.RaiseCanExecuteChanged();
    }

    // ---------------- 摄像头检查 ----------------

    private void StartCamera()
    {
        SetCameraCheckPassed(false);

        if (_camera is not null)
            return;

        CameraStatusText = "正在打开摄像头…";
        _camera = _cameraFactory();
        _camera.FrameReady += OnFrameReady;

        if (!_camera.Start())
        {
            CameraAvailable = false;
            FaceDetected = false;
            CameraStatusText = "摄像头不可用：" + (_camera.LastError ?? "未知原因")
                               + "。如果是常驻检测正在占用摄像头，引导里就只能看到这个提示；可以先继续，完成后再从托盘菜单确认。";
            return;
        }

        CameraAvailable = true;
        CameraStatusText = "摄像头已打开，正在检测人脸…";

        _probeTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(500) };
        _probeTimer.Tick += (_, _) => ProbeFaces();
        _probeTimer.Start();
    }

    private void ProbeFaces()
    {
        if (_camera is null)
            return;

        var probe = _camera.ProbeFaces();
        if (!probe.Ok)
            return;

        FaceDetected = probe.FaceCount > 0;
        CameraStatusText = FaceDetected
            ? $"检测到人脸（{probe.FaceCount} 张），可以用它作为在场依据。"
            : "画面中没有检测到人脸，请确认人和镜头的位置。";
    }

    private void OnFrameReady(ImageSource frame) => PreviewImage = frame;

    private void SetCameraCheckPassed(bool value)
    {
        if (_cameraCheckPassed == value)
            return;

        _cameraCheckPassed = value;
        OnPropertyChanged(nameof(CameraCheckPassed));
        OnPropertyChanged(nameof(CameraBadgeText));
    }

    private void StopCamera()
    {
        _probeTimer?.Stop();
        _probeTimer = null;

        if (_camera is null)
            return;

        _camera.FrameReady -= OnFrameReady;
        _camera.Dispose();
        _camera = null;
        PreviewImage = null;
        CameraAvailable = false;
        FaceDetected = false;
    }

    // ---------------- 汇总 ----------------

    private void BuildSummary()
    {
        PasswordSummary = PasswordSealed
            ? "已用 TPM 封装：识别到主人后由凭据提供程序自动解锁，密文在 " + _tpm.OutputPath
            : "已跳过：锁屏后需要手动输入本机账户密码才能解锁。";

        CameraSummary = string.IsNullOrWhiteSpace(_settings.Camera.Url)
            ? $"本地摄像头，设备序号 {_settings.Camera.Index}"
            : "网络摄像头流：" + _settings.Camera.Url;

        var template = _templateStore.Load();
        _hasFaceTemplate = template is { SampleCount: > 0 };
        FaceSummary = _hasFaceTemplate
            ? $"已有人脸模板（{template!.SampleCount} 张样本）"
            : "尚未录入人脸，可以从托盘菜单「重新录入人脸」开始。";
        OnPropertyChanged(nameof(HasFaceTemplate));
        OnPropertyChanged(nameof(FaceBadgeText));
    }

    private void UpdateStepStates()
    {
        foreach (var info in _steps)
        {
            info.IsCurrent = info.Number - 1 == (int)_step;
            info.IsDone = info.Number - 1 < (int)_step;
        }
    }

    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;
        StopCamera();
    }
}
