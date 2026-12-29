// HidPoke —— 用 HIDMaestro 虚拟鼠标做"点一下"的最小工具
//
// 用途：在 Windows 安全桌面（Winlogon）上注入一次真实硬件级别的鼠标点击，
// 绕过"合成输入（SendInput）在用户真实交互前被系统丢弃"的门控。
//
// 用法：
//   HidPoke.exe install            仅安装/确认驱动（首次需要，需管理员）
//   HidPoke.exe click [x] [y]      把光标移到 (x,y)（缺省屏幕中心）并左键单击
//   HidPoke.exe verify             普通桌面自检：移动 + 受保护的点击（不会点到你的窗口）
//   HidPoke.exe profile            打印当前会用的 profile id、来源与导出目录
//   HidPoke.exe bench [mode] [n]   只测 profile 加载耗时（default / dir / both），不注入输入
//
// profile 来源见 ProfileLoader：默认只从 %ProgramData%\Absentia\hid-profiles 加载 Absentia
// 导出的那一个 profile；目录为空或找不到该 id 时回退到 DLL 内嵌的 344 个 profile。
// 可用 --profile=<id> 或环境变量 ABSENTIA_HID_PROFILE 临时指定 profile。
//
// 退出码：0 成功 / 1 失败 / 2 权限不足或用法错误 / 3 跳过（有保护条件未满足）
using System.Diagnostics;
using System.Globalization;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Runtime.Versioning;
using System.Text;
using HIDMaestro;

// HIDMaestro.Core 的 API 标注为 Windows 10.0.26100.0+，在程序集级声明后 CA1416 不再刷屏
[assembly: SupportedOSPlatform("windows10.0.26100.0")]

namespace HidPoke;

internal static class Program
{
    private const int VK_LBUTTON = 0x01;
    private const int SM_CXSCREEN = 0;
    private const int SM_CYSCREEN = 1;

    [StructLayout(LayoutKind.Sequential)]
    private struct POINT
    {
        public int X;
        public int Y;
    }

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool GetCursorPos(out POINT p);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool SetCursorPos(int x, int y);

    [DllImport("user32.dll")]
    private static extern short GetAsyncKeyState(int vk);

    [DllImport("user32.dll")]
    private static extern IntPtr WindowFromPoint(POINT p);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, EntryPoint = "GetClassNameW")]
    private static extern int GetClassName(IntPtr hWnd, [Out] char[] buffer, int count);

    [DllImport("user32.dll")]
    private static extern int GetSystemMetrics(int index);

    [DllImport("user32.dll")]
    private static extern IntPtr GetAncestor(IntPtr hWnd, uint flags);

    [DllImport("kernel32.dll")]
    private static extern uint WTSGetActiveConsoleSessionId();

    [DllImport("wtsapi32.dll", SetLastError = true)]
    private static extern bool WTSQuerySessionInformationW(IntPtr server, uint sessionId, int infoClass,
        out IntPtr buffer, out int bytesReturned);

    [DllImport("wtsapi32.dll")]
    private static extern void WTSFreeMemory(IntPtr buffer);

    private const int WTSInfoExClass = 25;

    // 查询控制台会话是否处于锁屏状态。
    // WTSINFOEX 的布局：Level(offset 0) / SessionId(4) / SessionState(8) / SessionFlags(12)
    // SessionFlags & 0x1 == WTS_SESSIONSTATE_LOCK
    private static bool? ConsoleSessionLocked()
    {
        var session = WTSGetActiveConsoleSessionId();
        if (session == 0xFFFFFFFF) return null;
        IntPtr buf;
        int len;
        if (!WTSQuerySessionInformationW(IntPtr.Zero, session, WTSInfoExClass, out buf, out len))
            return null;
        try
        {
            if (len < 16) return null;
            var level = Marshal.ReadInt32(buf, 0);
            var flags = Marshal.ReadInt32(buf, 12);
            Say($"[wts] session={session} level={level} flags=0x{flags:X}");
            return (flags & 0x1) != 0;
        }
        finally
        {
            WTSFreeMemory(buf);
        }
    }

    private static int _exit = 0;
    private static string? _logFile;

    /// <summary>控制台 + （可选）日志文件双写；ProfileLoader 也用它，保证 [time] 行进日志。</summary>
    internal static void Say(string s)
    {
        Console.WriteLine(s);
        Console.Out.Flush();
        if (_logFile is null) return;
        try
        {
            File.AppendAllText(_logFile, DateTime.Now.ToString("HH:mm:ss.fff ") + s + Environment.NewLine);
        }
        catch
        {
            // 日志失败不影响注入
        }
    }

    private static bool IsAdmin()
    {
        using var identity = WindowsIdentity.GetCurrent();
        return new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator);
    }

    private static POINT Cursor()
    {
        GetCursorPos(out var p);
        return p;
    }

    private static int Main(string[] args)
    {
        var cmd = args.Length > 0 ? args[0].ToLowerInvariant() : "help";

        if (cmd is "help" or "-h" or "--help")
        {
            Say("HidPoke: HIDMaestro 虚拟鼠标点击器");
            Say("  install            安装/确认 UMDF2 虚拟设备驱动（需管理员）");
            Say("  click [x] [y]      光标移到 (x,y) 后左键单击，缺省屏幕中心");
            Say("  serve --pipe=<name> 常驻点击服务：创建一次虚拟鼠标，通过命名管道接受 CLICK / EXIT");
            Say("  verify             普通桌面自检（移动 + 受保护的点击）");
            Say("  waitlock [秒]      等待进入锁屏，然后在安全桌面上点一下（需锁屏一次来验证）");
            Say("  loadcheck          解析并加载 profile，打印结果（不创建设备、不注入输入）");
            Say("  profile            打印 profile id 来源与导出目录（不注入输入）");
            Say("  bench [mode] [n]   只测 profile 加载耗时，mode = default | dir | both（默认 both）");
            Say("  --profile=<id>     临时指定 profile id（也可用 ABSENTIA_HID_PROFILE 环境变量）");
            Say("  --lease=<hex>      Overlay 传入的输入闸门租约；与共享页不一致时拒绝点击");
            return 0;
        }

        var admin = IsAdmin();
        Say($"[env] pid={Environment.ProcessId} admin={admin} os={Environment.OSVersion.VersionString}");

        if (!admin)
        {
            Say("[err] 未以管理员身份运行：HIDMaestro 需要 Administrators 启用才能获取机器级所有权");
        }

        try
        {
            switch (cmd)
            {
                case "install":
                    return DoInstall();
                case "click":
                case "poke":
                    return DoClick(args);
                case "serve":
                    return DoServe(args);
                case "verify":
                    return DoVerify();
                case "waitlock":
                    return DoWaitLock(args);
                case "loadcheck":
                    return DoLoadCheck(args);
                case "profile":
                    return DoProfile(args);
                case "bench":
                    return DoBench(args);
                default:
                    Say($"[err] 未知命令: {cmd}");
                    return 1;
            }
        }
        catch (UnauthorizedAccessException e)
        {
            Say("[err] UnauthorizedAccessException: " + e.Message);
            Say("[hint] 该工具必须以管理员（或 SYSTEM）身份运行");
            return 2;
        }
        catch (Exception e)
        {
            Say("[err] " + e.GetType().Name + ": " + e.Message);
            return 1;
        }
    }

    // 取出去掉 --flag 及其取值后的位置参数（args[0] 是命令）
    private static List<string> PositionalArgs(string[] args)
    {
        var list = new List<string>();
        for (var i = 0; i < args.Length; i++)
        {
            var arg = args[i];
            if (arg is "--profile" or "--lease")
            {
                i++; // 跳过取值
                continue;
            }

            if (arg.StartsWith("--", StringComparison.Ordinal))
                continue;

            list.Add(arg);
        }

        return list;
    }

    private static int DoInstall()
    {
        var (profileId, origin) = ProfileLoader.ResolveProfileId(Array.Empty<string>());
        Say($"[cfg] profileId={profileId} (来源: {origin})");

        using var ctx = new HMContext();
        var load = ProfileLoader.Load(ctx, profileId);
        Say($"[sdk] profile 就绪 id={load.Profile.Id} name={load.Profile.Name} source={load.Source} {load.ElapsedMs:F1}ms");

        ctx.InstallDriver();
        Say("[sdk] InstallDriver 完成（异常即失败，走到这里表示没抛）");

        using (var mouse = ctx.CreateController(load.Profile, "hidpoke-install"))
        {
            Say("[dev] 虚拟鼠标设备已创建");
        }
        Say("[dev] 设备已释放");
        return 0;
    }

    private static int DoClick(string[] args)
    {
        var positional = PositionalArgs(args);

        if (!TryGetLease(args, out var lease, out var leaseError))
        {
            Say("[gate] 参数错误: " + leaseError);
            return 2;
        }

        var gate = InputGate.Read();
        if (!InputGate.Allows(gate, lease))
        {
            Say($"[gate] 拒绝点击：available={gate.Available} lease=0x{gate.Lease:X16} " +
                $"requested={(lease is { } l ? $"0x{l:X16}" : "<none>")} phase={gate.Phase} " +
                $"updated={gate.UpdatedTick} now={(ulong)Environment.TickCount64}");
            return 3;
        }
        if (!gate.Available)
            Say("[gate] 共享页不存在，按手工模式放行（仅用于开发/自检）");
        else
            Say($"[gate] allowed lease=0x{gate.Lease:X16} phase={gate.Phase}");

        var sw = GetSystemMetrics(SM_CXSCREEN);
        var sh = GetSystemMetrics(SM_CYSCREEN);
        var tx = sw / 2;
        var ty = sh / 2;
        if (positional.Count >= 2 && int.TryParse(positional[1], out var px)) tx = px;
        if (positional.Count >= 3 && int.TryParse(positional[2], out var py)) ty = py;
        Say($"[cfg] target=({tx},{ty}) screen={sw}x{sh}");

        var (profileId, origin) = ProfileLoader.ResolveProfileId(args);
        Say($"[cfg] profileId={profileId} (来源: {origin})");

        using var ctx = new HMContext();
        var load = ProfileLoader.Load(ctx, profileId);
        Say($"[sdk] profile 就绪 id={load.Profile.Id} name={load.Profile.Name} source={load.Source} {load.ElapsedMs:F1}ms");

        var createStart = Stopwatch.GetTimestamp();
        using var mouse = ctx.CreateController(load.Profile, "hidpoke");
        Say($"[time] CreateController = {Stopwatch.GetElapsedTime(createStart).TotalMilliseconds:F1}ms");
        Say("[dev] 虚拟鼠标就绪");

        var before = Cursor();
        Say($"[cur] before=({before.X},{before.Y})");

        // 注意：不要用「读光标 -> 相对移动」的反馈闭环。
        // 在安全桌面上 GetCursorPos 读到的是本进程所在桌面的光标（通常恒为 0,0），
        // 闭环会一直判定"还没到中心"，把光标一路推到右下角。
        // 这里改用绝对定位；定位失败也不影响点击（锁屏第一屏点任意位置都能进凭据界面）。
        var placed = SetCursorPos(tx, ty);
        Say($"[cur] SetCursorPos({tx},{ty}) -> {placed}");

        if (!ClickGated(mouse, lease))
        {
            Say("[gate] 按下左键前复核失败：授权已撤销，未注入点击");
            return 3;
        }
        Say("[act] 左键 down+up 已提交");
        return _exit;
    }

    // 常驻点击服务：锁屏 episode 内只 CreateController 一次，之后的 repoke 复用同一个虚拟鼠标。
    // 之前的实现每次点击都启动新进程 -> CreateController / Dispose 一次，频繁写 PnP 设备属性；
    // 在 Windows 内核 0x139 事故后改为常驻。Overlay 负责创建/持有进程与 Job；这里只负责协议。
    private static int DoServe(string[] args)
    {
        string? pipeName = null;
        foreach (var arg in args)
        {
            if (arg.StartsWith("--pipe=", StringComparison.Ordinal))
                pipeName = arg["--pipe=".Length..];
        }
        if (string.IsNullOrWhiteSpace(pipeName))
        {
            Say("[err] serve 需要 --pipe=<name>");
            return 2;
        }

        var (profileId, origin) = ProfileLoader.ResolveProfileId(args);
        Say($"[serve] pipe={pipeName} profileId={profileId} (来源: {origin})");

        using var pipe = new NamedPipeServerStream(pipeName, PipeDirection.InOut, 1,
            PipeTransmissionMode.Byte, PipeOptions.CurrentUserOnly);
        Say("[serve] waiting for overlay");
        pipe.WaitForConnection();
        Say("[serve] overlay connected");

        using var reader = new StreamReader(pipe, new UTF8Encoding(false), detectEncodingFromByteOrderMarks: false,
            bufferSize: 4096, leaveOpen: true);
        using var writer = new StreamWriter(pipe, new UTF8Encoding(false), bufferSize: 4096, leaveOpen: true)
        {
            AutoFlush = true,
        };

        try
        {
            using var ctx = new HMContext();
            // 2.4.5 的 DLL 内嵌新版驱动；首次创建时替换旧驱动。驱动已是新版时这里保持/复用。
            ctx.InstallDriver();
            Say("[serve] InstallDriver done");
            var load = ProfileLoader.Load(ctx, profileId);
            Say($"[serve] profile ready id={load.Profile.Id} source={load.Source} {load.ElapsedMs:F1}ms");

            // 一次 episode 只创建一次设备；后续所有 CLICK 都复用这个 mouse。
            using var mouse = ctx.CreateController(load.Profile, "hidpoke");
            Say("[serve] controller ready");
            writer.WriteLine("READY");

            while (true)
            {
                var line = reader.ReadLine();
                if (line is null)
                    break;
                line = line.Trim();
                if (line == "EXIT")
                {
                    try { writer.WriteLine("BYE"); } catch { }
                    break;
                }

                if (!line.StartsWith("CLICK", StringComparison.Ordinal))
                {
                    writer.WriteLine("ERR bad-command");
                    continue;
                }

                var cmd = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
                var leaseArgs = cmd.Length >= 2
                    ? new[] { "serve", "--lease=" + cmd[1] }
                    : new[] { "serve" };
                if (!TryGetLease(leaseArgs, out var lease, out var leaseError))
                {
                    writer.WriteLine("ERR bad-lease");
                    Say("[gate] serve 拒绝点击：" + leaseError);
                    continue;
                }

                // 与一次性 click 完全相同的双重校验：进入前一次、ClickGated 按下前一次。
                var gate = InputGate.Read();
                if (!InputGate.Allows(gate, lease))
                {
                    writer.WriteLine("DENY");
                    Say($"[gate] serve 拒绝点击：available={gate.Available} lease=0x{gate.Lease:X16} " +
                        $"requested={(lease is { } l ? $"0x{l:X16}" : "<none>")} phase={gate.Phase} " +
                        $"updated={gate.UpdatedTick} now={(ulong)Environment.TickCount64}");
                    continue;
                }

                // 光标位置：和一次性 click 一样用屏幕中心；锁屏第一屏任意位置都能进凭据界面。
                SetCursorPos(GetSystemMetrics(SM_CXSCREEN) / 2, GetSystemMetrics(SM_CYSCREEN) / 2);
                if (!ClickGated(mouse, lease))
                {
                    writer.WriteLine("DENY");
                    continue;
                }

                writer.WriteLine("OK");
                Say($"[serve] click ok lease={(lease is { } ok ? $"0x{ok:X16}" : "<none>")}");
            }
        }
        catch (Exception e)
        {
            Say("[err] serve: " + e.GetType().Name + ": " + e.Message);
            try { writer.WriteLine("ERR " + e.GetType().Name); } catch { }
            return 1;
        }

        Say("[serve] exit");
        return 0;
    }

    // 解析 --lease=<hex>。没有参数返回 null（手工模式）；参数存在但非法返回 false。
    private static bool TryGetLease(string[] args, out ulong? lease, out string? error)
    {
        lease = null;
        error = null;

        foreach (var arg in args)
        {
            if (arg == "--lease")
            {
                error = "--lease 必须写成 --lease=<十六进制>";
                return false;
            }
            if (!arg.StartsWith("--lease=", StringComparison.Ordinal))
                continue;

            var raw = arg["--lease=".Length..].Trim();
            if (raw.StartsWith("0x", StringComparison.OrdinalIgnoreCase))
                raw = raw[2..];

            if (raw.Length == 0 || !ulong.TryParse(raw, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var parsed) || parsed == 0)
            {
                error = "lease 必须是非 0 的十六进制 64 位数";
                return false;
            }
            lease = parsed;
            return true;
        }

        return true;
    }

    private static int DoVerify()
    {
        var (profileId, origin) = ProfileLoader.ResolveProfileId(Array.Empty<string>());
        Say($"[cfg] profileId={profileId} (来源: {origin})");

        using var ctx = new HMContext();
        var load = ProfileLoader.Load(ctx, profileId);
        using var mouse = ctx.CreateController(load.Profile, "hidpoke-verify");
        Say("[dev] 虚拟鼠标就绪");

        // 1) 位移验证：连发三次 +30,+30 观察光标轨迹，再原路退回
        Thread.Sleep(200); // 等设备被 Windows 挂载完
        var p0 = Cursor();
        Say($"[move] origin=({p0.X},{p0.Y})");
        var moved = false;
        for (var i = 1; i <= 3; i++)
        {
            Submit(mouse, 30, 30);
            Thread.Sleep(150);
            var c = Cursor();
            Say($"[move] step{i} +30,+30 -> ({c.X},{c.Y})");
            if (c.X != p0.X || c.Y != p0.Y) moved = true;
        }
        for (var i = 1; i <= 3; i++)
        {
            Submit(mouse, -30, -30);
            Thread.Sleep(150);
            var c = Cursor();
            Say($"[move] back{i} -30,-30 -> ({c.X},{c.Y})");
        }
        Say(moved
            ? "[move] OK: 虚拟鼠标的位移报告到达了系统（系统光标位置发生了变化）"
            : "[move] FAIL: 光标没有移动，报告可能没到达系统");

        // 2) 按键验证：只点"桌面背景"上的点，避免落到用户窗口里
        var safe = FindDesktopBackgroundPoint();
        if (safe is null)
        {
            Say("[click] SKIP: 屏幕上找不到纯桌面背景点（都被窗口盖住），跳过按键实验");
            return moved ? 0 : 1;
        }
        var target = safe.Value;
        Say($"[click] 安全点=({target.X},{target.Y})，该处窗口类名已确认是桌面");

        var saved = Cursor();
        MoveTo(mouse, target.X, target.Y);
        bool pressedSeen;
        Submit(mouse, 0, 0, HMMouseButtons.Left);
        Thread.Sleep(40);
        pressedSeen = (GetAsyncKeyState(VK_LBUTTON) & 0x8000) != 0;
        Submit(mouse, 0, 0);
        Thread.Sleep(40);
        var releasedSeen = (GetAsyncKeyState(VK_LBUTTON) & 0x8000) == 0;
        Say($"[click] 系统按键状态: down_seen={pressedSeen} up_seen={releasedSeen}");

        SetCursorPos(saved.X, saved.Y);
        Say($"[click] 光标已还原=({saved.X},{saved.Y})");

        if (moved && pressedSeen) { Say("[verify] PASS"); return 0; }
        Say("[verify] FAIL");
        return 1;
    }

    // 等控制台会话进入锁屏，然后在安全桌面上点一下。
    // 安全桌面是不可见的，GetCursorPos 读到的是本进程所在桌面的光标，
    // 所以这里不做"移到中心"的闭环，直接在当前光标处点击——锁屏界面是整屏的，点哪都算。
    private static int DoWaitLock(string[] args)
    {
        var limit = 120;
        if (args.Length >= 2 && int.TryParse(args[1], out var secs)) limit = secs;

        // 锁屏后控制台看不见，把过程写进文件方便事后判断到底发生了什么
        var logDir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "Absentia");
        try
        {
            Directory.CreateDirectory(logDir);
            _logFile = Path.Combine(logDir, "hidpoke-lock.log");
        }
        catch
        {
            _logFile = Path.Combine(Path.GetTempPath(), "hidpoke-lock.log");
        }

        Say($"[wait] 最多等待 {limit} 秒进入锁屏… log={_logFile}");

        var deadline = DateTime.UtcNow.AddSeconds(limit);
        var locked = false;
        while (DateTime.UtcNow < deadline)
        {
            var state = ConsoleSessionLocked();
            if (state is null)
            {
                Say("[wait] WTS 查询失败，放弃");
                return 1;
            }
            if (state.Value) { locked = true; break; }
            Thread.Sleep(250);
        }

        if (!locked)
        {
            Say("[wait] 超时：这段时间内没有检测到锁屏，未注入任何输入");
            return 3;
        }

        Say("[wait] 检测到锁屏，开始注入");
        Thread.Sleep(500);

        var (profileId, origin) = ProfileLoader.ResolveProfileId(Array.Empty<string>());
        Say($"[cfg] profileId={profileId} (来源: {origin})");

        using var ctx = new HMContext();
        var load = ProfileLoader.Load(ctx, profileId);
        using var mouse = ctx.CreateController(load.Profile, "hidpoke-lock");
        Thread.Sleep(300);
        Say("[dev] 虚拟鼠标就绪（安全桌面）");

        Submit(mouse, 0, 0, HMMouseButtons.Left);
        Thread.Sleep(60);
        Submit(mouse, 0, 0);
        Thread.Sleep(120);
        Say("[act] 安全桌面上左键 down+up 已提交");
        return 0;
    }

    // 走一遍真实的加载路径并打印结果，但不创建设备、不注入输入（验证导出目录可用性）
    private static int DoLoadCheck(string[] args)
    {
        var (profileId, origin) = ProfileLoader.ResolveProfileId(args);
        Say($"[cfg] profileId={profileId} (来源: {origin})");

        using var ctx = new HMContext();
        var load = ProfileLoader.Load(ctx, profileId);
        var p = load.Profile;
        Say($"[load] source={load.Source} elapsed={load.ElapsedMs:F1}ms catalog={ctx.AllProfiles.Count}");
        Say($"[load] id={p.Id} name={p.Name} type={p.Type} buttons={p.ButtonCount} " +
            $"vid=0x{p.VendorId:X4} pid=0x{p.ProductId:X4} descriptor={p.DescriptorHex?.Length ?? 0}chars deployable={p.IsDeployable}");
        Say("[load] OK");
        return 0;
    }

    // 只打印 profile 解析结果，不创建任何设备（排查用）
    private static int DoProfile(string[] args)
    {
        var (profileId, origin) = ProfileLoader.ResolveProfileId(args);
        Say($"[cfg] profileId={profileId} (来源: {origin})");
        Say($"[cfg] 导出目录={ProfileLoader.ProfilesDirectory}");

        var files = ProfileLoader.ExportedFiles();
        if (files.Count == 0)
        {
            Say("[cfg] 目录里没有 profile 文件 -> HidPoke 会回退 LoadDefaultProfiles");
        }
        else
        {
            foreach (var file in files)
            {
                var id = ProfileLoader.TryReadJsonId(file);
                Say($"[cfg]   {file} (id={id ?? "?"})");
            }
        }

        var library = Path.Combine(AppContext.BaseDirectory, "HIDMaestro.Core.dll");
        Say($"[cfg] HIDMaestro.Core.dll={library} exists={File.Exists(library)}");
        return 0;
    }

    // 只测 LoadDefaultProfiles 与 LoadProfilesFromDirectory 的耗时，不创建设备、不注入输入。
    // 注意：HMContext 的 profile 目录缓存在进程内共享，同一进程第二次加载几乎为 0ms；
    // 要看真实启动开销，请每次跑一个全新进程（runs=1）。
    private static int DoBench(string[] args)
    {
        var mode = args.Length > 1 ? args[1].ToLowerInvariant() : "both";
        var runs = 3;
        if (args.Length > 2 && int.TryParse(args[2], out var parsed) && parsed > 0)
            runs = Math.Min(parsed, 20);

        if (mode is not ("default" or "dir" or "both"))
        {
            Say($"[err] bench 的 mode 只能是 default / dir / both，收到 {mode}");
            return 2;
        }

        var (profileId, origin) = ProfileLoader.ResolveProfileId(args);
        var dir = ProfileLoader.ProfilesDirectory;
        var files = ProfileLoader.ExportedFiles();
        Say($"[bench] profileId={profileId} (来源: {origin}) mode={mode} runs={runs}");
        Say($"[bench] 导出目录={dir} 文件数={files.Count} {string.Join(", ", files.Select(Path.GetFileName))}");

        if (mode is "default" or "both")
        {
            for (var i = 0; i < runs; i++)
            {
                using var ctx = new HMContext();
                var start = Stopwatch.GetTimestamp();
                var count = ctx.LoadDefaultProfiles();
                var ms = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
                Say($"[time] LoadDefaultProfiles = {ms:F1}ms (profiles={count}, iter={i + 1}/{runs})");
            }
        }

        if (mode is "dir" or "both")
        {
            if (files.Count == 0)
            {
                Say("[bench] 导出目录为空，跳过 dir：先运行 HidProfileExport.exe export <id>");
            }
            else
            {
                for (var i = 0; i < runs; i++)
                {
                    using var ctx = new HMContext();
                    var start = Stopwatch.GetTimestamp();
                    var count = ctx.LoadProfilesFromDirectory(dir);
                    var ms = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
                    Say($"[time] LoadProfilesFromDirectory = {ms:F1}ms (profiles={count}, iter={i + 1}/{runs})");
                }
            }
        }

        return 0;
    }

    private static void Submit(HMController mouse, int dx, int dy, HMMouseButtons buttons = default)
    {
        mouse.SubmitMouse(new HMMouseState { X = dx, Y = dy, Buttons = buttons });
    }

    private static void Click(HMController mouse)
    {
        Submit(mouse, 0, 0, HMMouseButtons.Left);
        Thread.Sleep(40);
        Submit(mouse, 0, 0);
        Thread.Sleep(40);
    }

    // 有闸门时：按下左键前再读一次共享页。lease 已被服务撤销（present / 解锁 barrier /
    // episode 结束）就整次点击都不注入；如果窗口在 down/up 之间关闭，仍然发 up，
    // 避免把左键留在按下状态。
    private static bool ClickGated(HMController mouse, ulong? lease)
    {
        var gate = InputGate.Read();
        if (!InputGate.Allows(gate, lease))
        {
            Say($"[gate] pre-down 复核失败：available={gate.Available} lease=0x{gate.Lease:X16} " +
                $"updated={gate.UpdatedTick} now={(ulong)Environment.TickCount64}");
            return false;
        }

        Submit(mouse, 0, 0, HMMouseButtons.Left);
        Thread.Sleep(40);
        Submit(mouse, 0, 0);
        Thread.Sleep(40);
        return true;
    }

    // 用反馈闭环把光标推到目标点：每次只发一小步，读回 GetCursorPos 再决定下一步
    private static bool MoveTo(HMController mouse, int tx, int ty)
    {
        for (var i = 0; i < 400; i++)
        {
            var cur = Cursor();
            var dx = tx - cur.X;
            var dy = ty - cur.Y;
            if (Math.Abs(dx) <= 1 && Math.Abs(dy) <= 1)
            {
                return true;
            }
            var stepX = Math.Clamp(dx, -40, 40);
            var stepY = Math.Clamp(dy, -40, 40);
            Submit(mouse, stepX, stepY);
            Thread.Sleep(2);
        }
        return false;
    }

    private static POINT? FindDesktopBackgroundPoint()
    {
        var w = GetSystemMetrics(SM_CXSCREEN);
        var h = GetSystemMetrics(SM_CYSCREEN);
        var candidates = new[]
        {
            new POINT { X = w - 6, Y = 6 },
            new POINT { X = w - 6, Y = h / 2 },
            new POINT { X = 6, Y = 6 },
            new POINT { X = w / 2, Y = 6 },
            new POINT { X = w - 6, Y = h - 90 },
            new POINT { X = 6, Y = h / 2 },
        };

        foreach (var p in candidates)
        {
            var hwnd = WindowFromPoint(p);
            if (hwnd == IntPtr.Zero) continue;
            var cls = ClassName(hwnd);
            if (cls is "Progman" or "WorkerW" or "SHELLDLL_DefView")
            {
                return p;
            }
            // 桌面图标列表（Win11 上 WindowFromPoint 命中的就是这个），
            // 它属于 Progman/WorkerW，点一下只是取消选中桌面图标
            if (cls is "SysListView32" && ClassName(GetAncestor(hwnd, 2)) == "Progman")
            {
                return p;
            }
        }
        return null;
    }

    private static string ClassName(IntPtr hwnd)
    {
        var buf = new char[256];
        var n = GetClassName(hwnd, buf, buf.Length);
        return n > 0 ? new string(buf, 0, n) : string.Empty;
    }
}
