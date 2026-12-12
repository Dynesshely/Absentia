namespace Absentia.App.ViewModels;

/// <summary>
/// 提示卡片（<see cref="Absentia.Core.ComponentKind.Hint"/>）的三行文案。
/// <para>
/// 遮罩（<see cref="OverlayViewModel"/>）与编辑器画布预览（<see cref="ComponentItemViewModel"/>）共用这一份，
/// 避免两边各写一份、改了一边忘了另一边。真实运行时第二行的按键序列来自设置
/// （<c>AppHost.FormatEscapeHint()</c> 拼出来的「按 … 进入系统锁屏」），
/// 编辑器拿不到设置，因此这里给一份同样句式的示例。
/// </para>
/// <para>
/// 文案规则：**不使用括号补充说明**。之前的「（或 Ctrl+Alt+Del 后用系统密码解锁）」把整句塞进括号里，
/// 视觉上像一个脚注里的脚注、又挤又难读；现在直接作为独立的一行陈述句。
/// </para>
/// </summary>
public static class LockScreenHintTexts
{
    /// <summary>第一行：卡片的标题（问句，引导用户往下读）。</summary>
    public const string HelpTitle = "无法恢复？";

    /// <summary>第二行（高亮）：逃生按键序列的说明句式，与 <c>AppHost.FormatEscapeHint()</c> 一致。</summary>
    public const string CommandSample = "按 右Shift 右Shift Esc Esc Esc 进入系统锁屏";

    /// <summary>第三行：兜底手段，独立成句，不再用括号包裹。</summary>
    public const string Footnote = "或 Ctrl+Alt+Del 后用系统密码解锁";
}
