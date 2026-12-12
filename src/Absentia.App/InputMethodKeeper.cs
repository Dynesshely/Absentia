using System.Diagnostics;
using System.Text;
using Absentia.Core;
using Absentia.Interop;

namespace Absentia.App;

/// <summary>
/// 锁屏前记录键盘布局 / 输入法开关状态，解锁后恢复。
///
/// 背景：Windows 在锁屏 / 解锁时会重建输入法状态，解锁后往往只剩纯英文布局
/// （HKL 变成系统默认的 en-US，中文输入法被关掉）。这里在系统锁屏发生之前
/// 把「前台线程 HKL + 本进程线程 HKL + IME 开关」记下来，解锁后做一次恢复。
///
/// 恢复只做一次（解锁瞬间），不周期性强刷，避免用户解锁后手动切换又被扳回去。
/// </summary>
public sealed class InputMethodKeeper
{
    /// <summary>解锁后等前台窗口从锁屏界面回来的初始延迟（300~800ms 区间，取 400ms）。</summary>
    public static readonly TimeSpan DefaultInitialDelay = TimeSpan.FromMilliseconds(400);

    /// <summary>前台窗口仍是 LogonUI / LockApp 时的轮询次数。</summary>
    public const int DefaultForegroundAttempts = 5;

    /// <summary>轮询间隔；5 × 250ms + 400ms ≈ 1.65s 上限。</summary>
    public static readonly TimeSpan DefaultRetryInterval = TimeSpan.FromMilliseconds(250);

    private readonly InputStateStore _store;
    private readonly object _gate = new();
    private InputStateSnapshot? _last;
    private bool _restoring;

    public InputMethodKeeper(string dataDirectory)
    {
        _store = new InputStateStore(dataDirectory);
    }

    /// <summary>最近一次采集到的快照（含本次进程刚写的内存副本）；只读诊断用。</summary>
    public InputStateSnapshot? Last => _last;

    /// <summary>快照文件路径，日志与手动排查用。</summary>
    public string SnapshotPath => _store.Path;

    /// <summary>
    /// 采集当前键盘布局 / 输入法状态并落盘。
    ///
    /// 必须在「系统锁屏真正发生之前」调用：一旦 LogonUI / LockApp 起来，
    /// <c>GetForegroundWindow</c> 就指向锁屏界面，再采就没意义了。
    /// </summary>
    /// <param name="reason">日志里标注的采集原因。</param>
    /// <param name="reuseIfNewerThan">
    /// 允许沿用最近一次快照的时间窗。用于 <c>SessionLock</c>：事件到达时前台可能已经切到
    /// 锁屏界面，此时不该拿它覆盖刚刚在 <c>LockWorkStation()</c> 之前采到的真实状态。
    /// </param>
    public InputStateSnapshot? Snapshot(string reason, TimeSpan? reuseIfNewerThan = null)
    {
        var foreground = NativeMethods.GetForegroundWindow();
        var foregroundName = ProcessNameOf(foreground, out var foregroundPid);

        if (reuseIfNewerThan is { } maxAge
            && _last is not null
            && DateTime.UtcNow - _last.CapturedAtUtc <= maxAge
            && (foreground == IntPtr.Zero || IsLockUiProcess(foregroundName)))
        {
            Log.Info($"输入法状态沿用 {_last.CapturedAtUtc.ToLocalTime():HH:mm:ss} 的快照（前台已是 {DescribeForeground(foregroundName)}）");
            return _last;
        }

        var threadHkl = NativeMethods.GetKeyboardLayout(0);
        var foregroundHkl = IntPtr.Zero;

        if (foreground != IntPtr.Zero)
        {
            var threadId = NativeMethods.GetWindowThreadProcessId(foreground, out _);
            if (threadId != 0)
                foregroundHkl = NativeMethods.GetKeyboardLayout(threadId);
        }

        var snapshot = new InputStateSnapshot
        {
            Reason = reason,
            ThreadHkl = (long)threadHkl,
            ForegroundHkl = (long)foregroundHkl,
            ForegroundKlid = foregroundHkl == IntPtr.Zero ? "" : KlidCodec.FromHkl(foregroundHkl),
            ForegroundProcessId = (int)foregroundPid,
            ForegroundProcessName = foregroundName,
            CapturedAtUtc = DateTime.UtcNow,
        };

        var name = new StringBuilder(NativeMethods.KL_NAMELENGTH);
        if (NativeMethods.GetKeyboardLayoutName(name))
            snapshot.ThreadKlid = name.ToString().ToUpperInvariant();

        foreach (var hkl in NativeMethods.GetInstalledKeyboardLayouts())
            snapshot.InstalledKlids.Add(KlidCodec.FromHkl(hkl));

        // IME 开关状态只能从窗口的输入上下文读；现代 App（TSF / 无 IMM 上下文）会拿不到。
        if (foreground != IntPtr.Zero)
        {
            var context = NativeMethods.ImmGetContext(foreground);
            if (context != IntPtr.Zero)
            {
                snapshot.ImeContextAvailable = true;
                snapshot.ImeOpen = NativeMethods.ImmGetOpenStatus(context);
                NativeMethods.ImmReleaseContext(foreground, context);
            }
        }

        _last = snapshot;

        try
        {
            _store.Save(snapshot);
        }
        catch (Exception ex)
        {
            Log.Warn("输入法状态落盘失败（仅影响跨进程重启的恢复）：" + ex.Message);
        }

        Log.Info(
            $"已记录输入法状态（{reason}）：前台 {DescribeForeground(foregroundName)} " +
            $"HKL=0x{(uint)snapshot.ForegroundHkl:X8}（{DescribeKlid(snapshot.ForegroundKlid)}）" +
            $"，本线程 HKL=0x{(uint)snapshot.ThreadHkl:X8}（{DescribeKlid(snapshot.ThreadKlid)}）" +
            $"，IME={(snapshot.ImeContextAvailable ? (snapshot.ImeOpen ? "中文" : "英文") : "无上下文")} " +
            $"，已安装布局 {snapshot.InstalledKlids.Count} 个 → {SnapshotPath}");

        return snapshot;
    }

    /// <summary>
    /// 按最近一次快照恢复键盘布局与输入法开关。只恢复一次，调用方每解锁调用一次即可。
    ///
    /// 多路兜底：
    /// 1. <c>ActivateKeyboardLayout(hkl, KLF_SETFORPROCESS)</c> —— 恢复本进程线程的布局；
    /// 2. 对当前前台窗口 <c>PostMessage(WM_INPUTLANGCHANGEREQUEST, 0, hkl)</c> —— 跨进程切换输入语言的标准做法；
    /// 3. 记录时 IME 为打开状态的话，<c>ImmSetOpenStatus(context, true)</c> 把输入法切回中文；
    /// 4. 记录时的 HKL 已不在 <c>GetKeyboardLayoutList</c> 里时，先用 <c>LoadKeyboardLayout</c> 重新加载。
    ///
    /// 应在 UI 线程调用（<c>ActivateKeyboardLayout</c> 作用于调用线程）。
    /// </summary>
    /// <returns>是否至少完成了一次布局恢复。</returns>
    public async Task<bool> RestoreAsync(
        TimeSpan? initialDelay = null,
        int foregroundAttempts = DefaultForegroundAttempts,
        TimeSpan? retryInterval = null,
        CancellationToken cancellationToken = default)
    {
        // 进程若在锁屏期间重启过，内存里没有快照，就退回磁盘上的那份
        var fromMemory = _last is not null;
        var snapshot = _last ?? _store.Load();
        if (snapshot is null)
        {
            Log.Info("没有可恢复的输入法快照，跳过");
            return false;
        }

        if (!snapshot.HasAnyLayout)
        {
            Log.Info("输入法快照里没有有效 HKL，跳过");
            return false;
        }

        lock (_gate)
        {
            if (_restoring)
            {
                Log.Info("输入法恢复已在进行中，跳过重复调用");
                return false;
            }

            _restoring = true;
        }

        Log.Info($"输入法恢复：使用{(fromMemory ? "本次进程内存" : "磁盘")}中的快照（{snapshot.Reason}，{snapshot.CapturedAtUtc.ToLocalTime():MM-dd HH:mm:ss}）");

        try
        {
            return await RestoreCoreAsync(
                snapshot,
                initialDelay ?? DefaultInitialDelay,
                Math.Max(1, foregroundAttempts),
                retryInterval ?? DefaultRetryInterval,
                cancellationToken);
        }
        finally
        {
            lock (_gate)
            {
                _restoring = false;
            }
        }
    }

    private async Task<bool> RestoreCoreAsync(
        InputStateSnapshot snapshot,
        TimeSpan initialDelay,
        int foregroundAttempts,
        TimeSpan retryInterval,
        CancellationToken cancellationToken)
    {
        var installed = new List<long>();
        foreach (var hkl in NativeMethods.GetInstalledKeyboardLayouts())
            installed.Add((long)hkl);

        var target = ResolveTarget(snapshot, installed);
        if (target.Hkl == 0)
        {
            Log.Warn("输入法恢复：记录值与已安装列表都对不上，放弃");
            return false;
        }

        var targetHkl = (IntPtr)target.Hkl;
        var targetKlid = KlidCodec.FromHkl(target.Hkl);

        // ---- 兜底 1：本进程线程 ----
        // ActivateKeyboardLayout 只影响调用线程，所以这一步主要是保证「刚切回来时前台
        // 若是 Absentia 自己（遮罩/托盘）时布局也是对的」。
        var activated = NativeMethods.ActivateKeyboardLayout(targetHkl, NativeMethods.KLF_SETFORPROCESS);
        if (activated == IntPtr.Zero)
        {
            Log.Warn($"ActivateKeyboardLayout(0x{target.Hkl:X8}) 失败，err={System.Runtime.InteropServices.Marshal.GetLastWin32Error()}");
        }
        else
        {
            Log.Info($"已激活本线程键盘布局 0x{(uint)target.Hkl:X8}（{DescribeKlid(targetKlid)}）");
        }

        // ---- 等前台窗口从锁屏界面回来 ----
        // SessionUnlock 触发时前台往往还是 LogonUI / LockApp，这时投递语言切换没有意义。
        await DelayAsync(initialDelay, cancellationToken);

        var foreground = IntPtr.Zero;
        var foregroundName = "";
        for (var attempt = 1; attempt <= foregroundAttempts; attempt++)
        {
            foreground = NativeMethods.GetForegroundWindow();
            foregroundName = ProcessNameOf(foreground, out _);

            if (foreground != IntPtr.Zero && !IsLockUiProcess(foregroundName))
                break;

            if (attempt < foregroundAttempts)
                await DelayAsync(retryInterval, cancellationToken);
        }

        if (foreground == IntPtr.Zero)
        {
            Log.Warn("输入法恢复：等不到有效的前台窗口，放弃跨进程切换（本线程布局已恢复）");
            return activated != IntPtr.Zero;
        }

        if (IsLockUiProcess(foregroundName))
        {
            // 仍然尝试投递：有些机器上解锁后一会儿前台自己会切到桌面窗口，
            // 投递到锁屏窗口不会造成副作用。
            Log.Warn($"输入法恢复：前台仍是锁屏界面（{foregroundName}），仍尝试投递语言切换");
        }

        // ---- 兜底 2：跨进程，让前台窗口切输入语言 ----
        var posted = NativeMethods.PostMessage(
            foreground,
            NativeMethods.WM_INPUTLANGCHANGEREQUEST,
            IntPtr.Zero,
            targetHkl);

        if (posted)
        {
            Log.Info(
                $"已向前台窗口（{DescribeForeground(foregroundName)}）投递 WM_INPUTLANGCHANGEREQUEST " +
                $"→ 0x{(uint)target.Hkl:X8}（{DescribeKlid(targetKlid)}，匹配方式 {DescribeMatch(target.Match)}）");
        }
        else
        {
            Log.Warn(
                $"投递 WM_INPUTLANGCHANGEREQUEST 失败，err={System.Runtime.InteropServices.Marshal.GetLastWin32Error()}" +
                "（前台窗口可能是更高完整性级别，UIPI 会拦下）");
        }

        // ---- 兜底 3：IME 开关状态 ----
        if (snapshot.ImeOpen && snapshot.ImeContextAvailable)
        {
            // 语言切换本身是异步的，等前台处理完再改 IME 开关，否则可能作用在旧布局上
            await DelayAsync(TimeSpan.FromMilliseconds(150), cancellationToken);
            RestoreImeOpenState(snapshot);
        }
        else if (snapshot.ImeOpen)
        {
            Log.Info("记录时 IME 为打开状态，但当时没拿到输入上下文，跳过开关恢复");
        }

        return activated != IntPtr.Zero || posted;
    }

    private static void RestoreImeOpenState(InputStateSnapshot snapshot)
    {
        var window = NativeMethods.GetForegroundWindow();
        if (window == IntPtr.Zero)
        {
            Log.Warn("IME 恢复：没有前台窗口，跳过 ImmSetOpenStatus");
            return;
        }

        var context = NativeMethods.ImmGetContext(window);
        if (context == IntPtr.Zero)
        {
            // TSF-only 的 App（Windows Terminal、UWP 等）没有 IMM 上下文，这是常态
            Log.Info("IME 恢复：前台窗口没有 IMM 上下文（TSF-only），跳过 ImmSetOpenStatus");
            return;
        }

        try
        {
            if (NativeMethods.ImmGetOpenStatus(context))
            {
                Log.Info("IME 恢复：前台输入法已经是打开状态，无需改开关");
                return;
            }

            if (NativeMethods.ImmSetOpenStatus(context, true))
                Log.Info("IME 恢复：已把前台输入法切回打开（中文）状态");
            else
                Log.Warn($"ImmSetOpenStatus 失败，err={System.Runtime.InteropServices.Marshal.GetLastWin32Error()}");
        }
        finally
        {
            NativeMethods.ImmReleaseContext(window, context);
        }
    }

    /// <summary>
    /// 选出实际要恢复的 HKL：
    /// 记录值还在 → 直接用；只剩同语言布局 → 降级到它；都没了 → LoadKeyboardLayout 重新加载。
    /// </summary>
    private static LayoutRestoreTarget ResolveTarget(InputStateSnapshot snapshot, IReadOnlyList<long> installed)
    {
        var preferred = snapshot.PreferredHkl;
        var resolved = KeyboardLayoutMatcher.Resolve(preferred, installed);

        if (resolved.Match == LayoutMatch.Exact)
        {
            Log.Info($"输入法恢复：记录布局 0x{(uint)preferred:X8} 仍在已安装列表");
            return resolved;
        }

        if (resolved.Match == LayoutMatch.ByLanguage)
        {
            Log.Warn(
                $"输入法恢复：记录布局 0x{(uint)preferred:X8} 已不在已安装列表，" +
                $"按语言 ID 0x{KlidCodec.LanguageId(preferred):X4} 降级到 0x{(uint)resolved.Hkl:X8}");
            return resolved;
        }

        // ---- 兜底 4：布局被卸载了，按 KLID 重新加载 ----
        var candidates = BuildLoadCandidates(snapshot);
        foreach (var klid in candidates)
        {
            var loaded = NativeMethods.LoadKeyboardLayout(klid, NativeMethods.KLF_ACTIVATE);
            if (loaded != IntPtr.Zero)
            {
                Log.Info($"输入法恢复：记录的布局已卸载，已用 LoadKeyboardLayout 重新加载 {klid} → 0x{(uint)(long)loaded:X8}");
                return new LayoutRestoreTarget((long)loaded, LayoutMatch.Missing);
            }

            Log.Warn($"LoadKeyboardLayout({klid}) 失败，err={System.Runtime.InteropServices.Marshal.GetLastWin32Error()}");
        }

        Log.Error($"输入法恢复：记录的布局 0x{(uint)preferred:X8} 已卸载且无法重新加载（尝试过 {string.Join(", ", candidates)}）");
        return new LayoutRestoreTarget(preferred, LayoutMatch.Missing);
    }

    /// <summary>LoadKeyboardLayout 的候选 KLID：快照里的权威名字优先，其次由 HKL 导出的两种形式。</summary>
    private static IReadOnlyList<string> BuildLoadCandidates(InputStateSnapshot snapshot)
    {
        var list = new List<string>();

        void Add(string? klid)
        {
            if (KlidCodec.TryToHkl(klid, out var hkl))
            {
                var normalized = KlidCodec.FromHkl(hkl);
                if (!list.Contains(normalized, StringComparer.OrdinalIgnoreCase))
                    list.Add(normalized);
            }
        }

        Add(snapshot.ForegroundKlid);
        Add(snapshot.ThreadKlid);

        // 再把语言归一形式补上：实测 HKL 0x08040804 的 GetKeyboardLayoutName 是 00000804，
        // 两者并不总相同，LoadKeyboardLayout 只认其中一种
        foreach (var candidate in KlidCodec.LoadCandidates(snapshot.PreferredHkl))
            Add(candidate);

        return list;
    }

    private static bool IsLockUiProcess(string processName)
    {
        if (string.IsNullOrEmpty(processName))
            return true;

        // Windows 10/11 的锁屏分别是 LogonUI.exe 与 LockApp.exe
        return processName.Equals("LogonUI", StringComparison.OrdinalIgnoreCase)
            || processName.Equals("LockApp", StringComparison.OrdinalIgnoreCase);
    }

    private static string ProcessNameOf(IntPtr window, out uint processId)
    {
        processId = 0;
        if (window == IntPtr.Zero)
            return "";

        try
        {
            NativeMethods.GetWindowThreadProcessId(window, out processId);
            if (processId == 0)
                return "";

            using var process = Process.GetProcessById((int)processId);
            return process.ProcessName;
        }
        catch
        {
            // 进程已退出 / 权限不足（系统进程）时拿不到名字，按「未知」处理
            return "";
        }
    }

    private static string DescribeForeground(string processName) =>
        string.IsNullOrEmpty(processName) ? "未知窗口" : processName;

    private static string DescribeKlid(string klid) => string.IsNullOrEmpty(klid) ? "未知 KLID" : klid;

    private static string DescribeMatch(LayoutMatch match) => match switch
    {
        LayoutMatch.Exact => "完全一致",
        LayoutMatch.ByLanguage => "同语言降级",
        LayoutMatch.Missing => "重新加载",
        _ => "无",
    };

    private static Task DelayAsync(TimeSpan delay, CancellationToken cancellationToken) =>
        delay <= TimeSpan.Zero ? Task.CompletedTask : Task.Delay(delay, cancellationToken);
}
