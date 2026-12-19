namespace Absentia.Core;

public sealed class CameraSettings
{
    public int Index { get; set; }

    /// <summary>
    /// 网络摄像头流地址（http/https 的 MJPEG、rtsp 等，交给 OpenCV 的 FFMPEG 后端）。
    /// 非空时忽略 <see cref="Index"/>，改从该 URL 取帧；留空则仍按本地设备索引打开。
    /// settings.json 里对应键名为 <c>camera.url</c>。
    /// </summary>
    public string? Url { get; set; }

    public int CaptureIntervalMs { get; set; } = 500;

    /// <summary>
    /// 录入 / 引导窗口预览时的目标帧率（1~30）。主程序的常驻抓帧在有人订阅预览时
    /// 会从 <see cref="CaptureIntervalMs"/>（默认 2fps）临时提到这个节奏，预览窗口关闭后自动回落。
    /// </summary>
    /// <remarks>
    /// 为什么不直接复用 2fps：2fps 的预览肉眼就是「幻灯片」。本机实测（2026-12-14，
    /// Absentia.exe --probe-preview）共享帧路径的实际投递帧率：目标 15fps → 15.1fps、
    /// 10fps → 10.0fps、2fps → 2.1fps，首帧 85~190ms；进程 CPU 时间（含 OpenCV 4 线程，
    /// 所以是墙钟的 1.4~1.5 倍）分别约 145% / 121% / 77% 单核。预览只在录入窗口打开期间生效。
    /// settings.json 里是 <c>camera.previewFps</c>。
    /// </remarks>
    public int PreviewFps { get; set; } = 15;
}

public sealed class DetectionSettings
{
    public int LeaveTimeoutSec { get; set; } = 20;
    public double ReturnGraceSec { get; set; } = 1.5;
    public int InputGraceMaxSec { get; set; } = 120;
}

public sealed class IdentitySettings
{
    public bool Enabled { get; set; } = true;
    public double Threshold { get; set; } = 0.363;
}

public enum InputMode
{
    Hook,
    BlockInput,
}

/// <summary>
/// 缺席时用哪种锁屏形态。
/// </summary>
public enum LockScreenMode
{
    /// <summary>只用 Topmost 全屏遮罩（普通桌面窗口，键鼠钩子拦截）。</summary>
    Topmost = 0,

    /// <summary>直接把系统锁屏拉起来，由 Winlogon 桌面上的 overlay 接管界面。</summary>
    WinlogonOverlay = 1,

    /// <summary>先显示 Topmost 遮罩，若干秒后升级为系统锁屏交给 Winlogon overlay。</summary>
    TopmostThenOverlay = 2,
}

public sealed class LockSettings
{
    public bool TurnOffDisplay { get; set; }
    public int OnFaceFailTimes { get; set; }
    public InputMode InputMode { get; set; } = InputMode.Hook;

    /// <summary>VK 名称序列，默认 RightShift, RightShift, Esc, Esc, Esc（决策记录 Q9）。</summary>
    public string[] EscapeSequence { get; set; } = ["RightShift", "RightShift", "Esc", "Esc", "Esc"];

    public int UpgradeToSystemLockAfterMin { get; set; } = 10;

    /// <summary>锁屏形态，见 <see cref="LockScreenMode"/>。默认「Topmost 数秒后升级」。</summary>
    public LockScreenMode Mode { get; set; } = LockScreenMode.TopmostThenOverlay;

    /// <summary>TopmostThenOverlay 模式下，等待多少秒切换到系统锁屏。</summary>
    public int OverlaySwitchSec { get; set; } = 8;

    /// <summary>
    /// 锁屏点击用的虚拟 HID 鼠标 profile id（HIDMaestro 目录里的键，如 <c>logitech-g502-hero</c>）。
    /// 保存设置时会把该 profile 的原始 JSON 导出到
    /// <see cref="HidProfileCatalog.ProfilesDirectory"/>，HidPoke 点击时只从那个目录加载，
    /// 不再解析全部 344 个内嵌 profile。
    /// </summary>
    public string HidMouseProfile { get; set; } = HidProfileCatalog.DefaultMouseProfileId;

    /// <summary>
    /// 模拟点击（HidPoke）成功之后、显示 overlay 之前等多少毫秒。
    /// </summary>
    /// <remarks>
    /// LogonUI 收到点击后要 200~500ms 才从「锁屏第一屏」切到凭据界面；overlay 抢在切换途中
    /// 盖上去，观感就是"闪一下"。默认 450ms，C++ 侧读的是 settings.json 的
    /// <c>lock.pokeDelayMs</c>（cp/cp-test/Overlay.cpp 的 ParseLayout），两边默认值必须一致。
    /// 这里声明成正式字段的另一个作用：不然每次保存设置都会把用户手改的这一项覆盖掉。
    /// </remarks>
    public int PokeDelayMs { get; set; } = 450;
}

public sealed class PauseSettings
{
    public int DefaultMinutes { get; set; } = 30;
}

public sealed class StartupSettings
{
    public bool RunAtLogin { get; set; } = true;
}

public sealed class LoggingSettings
{
    public string Level { get; set; } = "info";
    public int KeepDays { get; set; } = 7;
}

public sealed class Settings
{
    public CameraSettings Camera { get; set; } = new();
    public DetectionSettings Detection { get; set; } = new();
    public IdentitySettings Identity { get; set; } = new();
    public LockSettings Lock { get; set; } = new();

    /// <summary>
    /// 锁屏组件布局（coordiante 见 <see cref="LockScreenLayout"/>）。
    /// settings.json 里是 <c>lockScreen</c> 段；旧配置没有该段时保持这里的默认值。
    /// </summary>
    public LockScreenLayout LockScreen { get; set; } = LockScreenLayout.Default();
    /// <summary>
    /// 多套具名锁屏配置。旧配置没有这一段时，<see cref="LockScreenProfileManager.Ensure"/>
    /// 会把 <see cref="LockScreen"/> 迁移成第一套「默认锁屏」。
    /// </summary>
    public List<LockScreenProfile> LockScreenProfiles { get; set; } = new();

    /// <summary>当前使用（激活）的配置 Id；见 <see cref="LockScreenProfileManager"/>。</summary>
    public string ActiveLockScreenProfileId { get; set; } = string.Empty;

    public PauseSettings Pause { get; set; } = new();
    public StartupSettings Startup { get; set; } = new();

    /// <summary>
    /// 界面语言覆盖：空字符串 = 跟随 Windows 当前 UI 语言；否则为 Loc 支持的语言代码
    /// （zh-CN / zh-TW / en-US / ja-JP / ko-KR / fr-FR / de-DE / es-ES）。
    /// </summary>
    public string UiLanguage { get; set; } = string.Empty;

    public bool SafeMode { get; set; }
    public LoggingSettings Logging { get; set; } = new();
}
