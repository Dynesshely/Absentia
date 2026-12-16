using System.Windows;
using System.Windows.Input;
using Absentia.App.Chrome;
using Absentia.App.ViewModels;
using Absentia.Core;

namespace Absentia.App;

/// <summary>
/// 锁屏布局编辑器的全屏宿主窗口：内容就是 <see cref="LockScreenEditorView"/>。
/// 这里只有 DataContext 装配、Esc / 工具条按钮的退出与关窗生命周期。
/// <para>
/// 为什么不用 <c>ChromeWindow</c>：那套壳带标题栏，且会把最大化钳到工作区，
/// 而这里要的是「覆盖整个屏幕」——无边框 + <see cref="WindowState.Maximized"/>。
/// </para>
/// </summary>
public partial class LockScreenEditorWindow : Window
{
    /// <summary>「构造 → 首帧渲染」的诊断计时（用户反馈编辑器出现卡顿时看日志）。</summary>
    private readonly System.Diagnostics.Stopwatch _sinceCreated = System.Diagnostics.Stopwatch.StartNew();

    public LockScreenEditorWindow(LockScreenEditorViewModel viewModel)
    {
        InitializeComponent();
        DataContext = viewModel;
        InputFocusDismissBehavior.Attach(this);

        // 窗口真正画出第一帧（此时用户已经看得见界面，视频可能还在后台起播）
        ContentRendered += (_, _) => Log.Info(
            $"编辑器：窗口首帧已渲染（构造 → 首帧渲染 {_sinceCreated.Elapsed.TotalMilliseconds:F0} ms）");

        // 工具条上的「退出编辑器」由视图发事件，关窗留在窗口里做
        Editor.CloseRequested += (_, _) => Close();

        // 全屏没有标题栏，Esc 是兜底的退出方式
        PreviewKeyDown += OnPreviewKeyDown;
    }

    private void OnPreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Escape)
            return;

        e.Handled = true;

        // Esc 的第一处理人是编辑器视图：属性面板开着就只关面板、框选进行中就只取消框选，
        // 都没有才退出编辑器（窗口自己不做「是否在编辑」的判断）。
        if (Editor.TryHandleEscape())
            return;

        Close();
    }
}
