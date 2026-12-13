using System.Diagnostics;
using Absentia.Core;

namespace Absentia.App.Services;

/// <summary>
/// 把 Wallpaper Engine 的实时画面送到 Winlogon 安全桌面上的 Overlay.exe。
/// </summary>
/// <remarks>
/// <para>
/// <b>两条传输路径，直写优先：</b>
/// </para>
/// <list type="number">
///   <item>
///     <b>直写（首选）</b>：<see cref="WinlogonWeFrameWriter"/> 打开 <c>Global\AbsentiaWeFrame</c>
///     用 <c>FILE_MAP_WRITE</c> 映射，像素一次 memcpy 进像素区 + seqlock 发布，全程无 IPC。
///     管道只用 <c>CTL START/STOP</c> 通知服务「谁在写」。
///   </item>
///   <item>
///     <b>管道兜底</b>：直写打不开（服务没装 / DACL 没给写权限 / 完整性级别拦住）时退回
///     「Absentia → 管道 → SupervisorSvc → 共享内存」，也就是改造前的链路。
///   </item>
/// </list>
/// <para>
/// <b>为什么要重新设计发布节拍（2026-12-13）：</b>改造前的发送线程用 AutoResetEvent 唤醒，
/// 但「限流等待」和「取帧」两个分支都在等同一个事件 —— 限流等待把事件吃掉之后，取帧那一步
/// 就再也不被唤醒，而 UI 线程因为 <c>_hasReadyFrame</c> 还是 true 会继续丢帧、也不再置事件，
/// 于是整条通道永久卡死。<c>supervisor.log</c> 15:58:35 那一次「已发 1 帧 / 丢 5 帧」就是它。
/// 现在改成固定节拍轮询（15ms 一次，事件只用来降低延迟），并且：
/// </para>
/// <list type="bullet">
///   <item>有新画面就发；</item>
///   <item>没有新画面就<b>心跳重发</b>（直写只推进 frameCounter/writtenTickMs，不拷像素）——
///         锁屏期间 WGC 常常 1~10 秒才出一帧（实测 0.1~0.6fps），没有心跳 Overlay 必然
///         在 3 秒后退回纯色，用户看到的就是「闪一下变黑」；</item>
///   <item>发送失败立刻重连 / 退回另一条传输路径，绝不把整条通道挂死。</item>
/// </list>
/// <para>
/// 线程模型：<see cref="Start"/> / <see cref="Stop"/> 在 UI 线程调用；帧回调来自 UI 线程，
/// 只做「拷进空闲缓冲」；发布（memcpy / 管道写）在后台线程。
/// </para>
/// </remarks>
internal sealed class WinlogonWeFramePump : IDisposable
{
    private enum Transport
    {
        /// <summary>还没定 / 两种都不可用。</summary>
        None = 0,

        /// <summary>直写共享内存（首选）。</summary>
        Direct = 1,

        /// <summary>旧的管道像素兜底。</summary>
        Pipe = 2,
    }

    /// <summary>发布线程的轮询粒度。15fps 的预算是 66ms，15ms 足够稳。</summary>
    private const int TickMilliseconds = 15;

    /// <summary>管道兜底的心跳间隔（一次心跳要重传 11MB，比直写贵得多，所以放宽到 1 秒）。</summary>
    private const int PipeHeartbeatMilliseconds = 1000;

    /// <summary>取帧时超过这个年龄就丢掉（多半是刚重连上，缓冲里是几百毫秒前的画面）。</summary>
    private const long MaxFrameAgeMilliseconds = 1000;

    /// <summary>进度汇总日志的间隔。</summary>
    private const int StatsIntervalMilliseconds = 10_000;

    /// <summary>直写打不开时，隔多久再试一次（服务可能刚重启）。</summary>
    private const int DirectRetryMilliseconds = 30_000;

    /// <summary>管道连不上时，隔多久再试一次（别每 15ms 去撞一次 ConnectNamedPipe）。</summary>
    private const int PipeRetryMilliseconds = 1_000;

    private readonly object _gate = new();
    private readonly AutoResetEvent _wake = new(false);
    private readonly WinlogonWeFrameClient _pipeClient = new();
    private readonly WinlogonWeFrameControl _control = new();

    private WinlogonWeFrameWriter? _writer;
    private volatile Transport _transport = Transport.None;
    private Thread? _thread;
    private volatile bool _running;
    private bool _disposed;

    private long _startedTick;

    // 双缓冲：UI 线程写 _fillBuffer，发布线程交换后从 _sendBuffer 发。
    private byte[] _fillBuffer = Array.Empty<byte>();
    private byte[] _sendBuffer = Array.Empty<byte>();
    private bool _hasReadyFrame;
    private int _readyWidth;
    private int _readyHeight;
    private long _readyTimestamp;

    // 心跳用的「最近一次发布出去的画面」
    private byte[]? _lastPublishedBuffer;
    private int _lastPublishedWidth;
    private int _lastPublishedHeight;
    private long _lastPublishTick;
    private long _lastStatsTick;

    // 计数（全部用 Interlocked，UI 线程与发布线程都会碰）
    private long _frameCallbacks;
    private long _droppedFrames;
    private long _directFrames;
    private long _pipeFrames;
    private long _heartbeats;
    private long _transportSwitches;
    private long _lastDirectFailTick;
    private long _nextPipeAttemptTick;
    private bool _directFailureLogged;
    private volatile bool _directStarted;   // 已经给服务发过 CTL START（Stop 时要发 STOP）
    private ulong _sequence;

    public WinlogonWeFramePump()
    {
    }

    /// <summary>已经发布出去的帧数（直写 + 管道兜底，含心跳）。</summary>
    public long SentFrames => Interlocked.Read(ref _directFrames) + Interlocked.Read(ref _pipeFrames);

    /// <summary>其中走直写共享内存的帧数。</summary>
    public long DirectFrames => Interlocked.Read(ref _directFrames);

    /// <summary>其中走管道兜底的帧数。</summary>
    public long PipeFrames => Interlocked.Read(ref _pipeFrames);

    /// <summary>心跳重发次数。</summary>
    public long Heartbeats => Interlocked.Read(ref _heartbeats);

    /// <summary>因为发布线程还没取走上一帧而丢掉的帧数（诊断用）。</summary>
    public long DroppedFrames => Interlocked.Read(ref _droppedFrames);

    /// <summary>捕获回调次数：用来区分「WGC 没出帧」和「出了帧但没发出去」。</summary>
    public long FrameCallbacks => Interlocked.Read(ref _frameCallbacks);

    public bool IsRunning => _running;

    /// <summary>当前用的传输路径（诊断用）。</summary>
    public string TransportName => _transport switch
    {
        Transport.Direct => "直写共享内存",
        Transport.Pipe => "管道兜底",
        _ => "未知",
    };

    /// <summary>开始推送（UI 线程）。重复调用幂等。</summary>
    public void Start()
    {
        if (_disposed)
            throw new ObjectDisposedException(nameof(WinlogonWeFramePump));

        lock (_gate)
        {
            if (_running)
                return;

            _running = true;
            _startedTick = Environment.TickCount64;
            _frameCallbacks = 0;
            _droppedFrames = 0;
            _directFrames = 0;
            _pipeFrames = 0;
            _heartbeats = 0;
            _transportSwitches = 0;
            _lastDirectFailTick = 0;
            _nextPipeAttemptTick = 0;
            _directFailureLogged = false;
            _directStarted = false;
            _hasReadyFrame = false;
            _lastPublishTick = 0;
            _lastStatsTick = 0;
            _lastPublishedBuffer = null;
            _lastPublishedWidth = 0;
            _lastPublishedHeight = 0;
            _transport = Transport.None;
        }

        // 每次 Start 都要新建线程：Thread 实例跑完就废了，而锁屏 / 解锁会来回切换很多次
        _wake.Reset();
        _thread = new Thread(ThreadMain)
        {
            IsBackground = true,
            Name = "AbsentiaWeFramePump",
            Priority = ThreadPriority.BelowNormal,
        };
        _thread.Start();

        // 捕获服务的引用计数：锁屏期间 WPF 遮罩已经收起来了，这里负责让捕获继续跑
        var capture = WallpaperCaptureService.Shared;
        capture.FrameDelivered += OnFrameDelivered;
        capture.Acquire();

        Log.Info($"Winlogon 帧通道：开始推送（优先直写 {WinlogonWeFrame.ResolveMappingName()}，"
            + $"兜底管道 {_pipeClient.PipeName}；目标 {WinlogonWeFrame.TargetFramesPerSecond:0}fps，"
            + $"心跳 {WinlogonWeFrame.HeartbeatMilliseconds}ms）");
    }

    /// <summary>停止推送（UI 线程）。重复调用幂等。</summary>
    public void Stop()
    {
        lock (_gate)
        {
            if (!_running)
                return;

            _running = false;
            _hasReadyFrame = false;
        }

        var capture = WallpaperCaptureService.Shared;
        capture.FrameDelivered -= OnFrameDelivered;
        capture.Release();

        // 管道写可能正卡在内核里（服务端不读）：先关管道让它立刻失败，再等线程退出。
        // 直写路径没有阻塞调用，关不关都不影响退出。
        _pipeClient.Dispose();
        _wake.Set();

        var thread = _thread;
        _thread = null;
        if (thread is not null && thread.IsAlive && !thread.Join(1500))
            Log.Warn("Winlogon 帧通道：发布线程 1.5s 内未退出（它是后台线程，不会拖住进程退出）");

        // 通知服务「我不写了」：只影响服务的直写标记，Overlay 那边 3 秒后自然退回纯色。
        if (_directStarted)
        {
            _directStarted = false;
            if (_control.TryStop(out var reply, out var error))
                Log.Info($"Winlogon 帧通道：已通知服务停止直写（{reply}）");
            else
                Log.Warn("Winlogon 帧通道：通知服务停止直写失败 —— " + error);
        }

        Log.Info($"Winlogon 帧通道：停止推送（直写 {DirectFrames} 帧 / 心跳 {Heartbeats} 次 / "
            + $"管道兜底 {PipeFrames} 帧 / 丢 {DroppedFrames} 帧，捕获回调 {FrameCallbacks} 次，"
            + $"传输切换 {Interlocked.Read(ref _transportSwitches)} 次）");
    }

    public void Dispose()
    {
        if (_disposed)
            return;

        try
        {
            Stop();
        }
        catch
        {
            // 退出路径上不再抛
        }

        _disposed = true;
        _pipeClient.Dispose();
        _wake.Dispose();
    }

    // ---------------- 帧源（UI 线程）----------------

    private void OnFrameDelivered(object? sender, WallpaperFrameEventArgs e)
    {
        if (!_running)
            return;

        Interlocked.Increment(ref _frameCallbacks);

        var width = e.Width;
        var height = e.Height;
        if (width <= 0 || height <= 0)
            return;

        var stride = width * WinlogonWeFrame.BytesPerPixel;
        if (WinlogonWeFrame.ValidateFrame(width, height, stride) is not null)
            return;

        var bytes = stride * height;
        if (e.Pixels.Length < bytes)
            return;

        lock (_gate)
        {
            if (!_running)
                return;

            // 发布线程还没取走上一帧：直接丢这一帧（15fps 下丢一帧不可见，排队才是问题）
            if (_hasReadyFrame)
            {
                Interlocked.Increment(ref _droppedFrames);
                return;
            }

            if (_fillBuffer.Length < bytes)
                _fillBuffer = new byte[bytes];

            // 捕获服务的像素缓冲会被复用，必须在这里拷走（11MB memcpy 约 1ms）
            Buffer.BlockCopy(e.Pixels, 0, _fillBuffer, 0, bytes);
            _readyWidth = width;
            _readyHeight = height;
            _readyTimestamp = e.TimestampMs;
            _hasReadyFrame = true;
        }

        // 只用来降低延迟：发布线程即使一次都没被唤醒，也会在 15ms 的轮询里看到 _hasReadyFrame。
        _wake.Set();
    }

    // ---------------- 发布线程 ----------------

    private void ThreadMain()
    {
        try
        {
            while (true)
            {
                lock (_gate)
                {
                    if (!_running)
                        return;
                }

                var now = Environment.TickCount64;
                var interval = FrameIntervalMilliseconds();
                var publishDue = _lastPublishTick == 0 || now - _lastPublishTick >= interval;

                byte[]? buffer = null;
                var width = 0;
                var height = 0;
                var timestamp = 0L;

                if (publishDue)
                {
                    lock (_gate)
                    {
                        if (!_running)
                            return;

                        if (_hasReadyFrame)
                        {
                            (_sendBuffer, _fillBuffer) = (_fillBuffer, _sendBuffer);
                            width = _readyWidth;
                            height = _readyHeight;
                            timestamp = _readyTimestamp;
                            _hasReadyFrame = false;
                            buffer = _sendBuffer;
                        }
                    }
                }

                EnsureTransport();

                if (_transport == Transport.None)
                {
                    // 两条路都不可用：场景就是"服务没装 / 未起"。抓到的帧只能丢掉。
                    if (buffer is not null)
                        Interlocked.Increment(ref _droppedFrames);
                    LogStarvationIfNeeded();
                    _wake.WaitOne(250);
                    continue;
                }

                if (buffer is not null)
                {
                    // 帧已经太旧（多半是刚重连上，队列里存着几百毫秒前的画面）：丢掉，等下一帧
                    if (now - timestamp > MaxFrameAgeMilliseconds)
                    {
                        Interlocked.Increment(ref _droppedFrames);
                    }
                    else
                    {
                        Publish(buffer, width, height);
                    }
                }
                else
                {
                    HeartbeatIfDue(interval);
                }

                LogStatsIfDue();
                _wake.WaitOne(TickMilliseconds);
            }
        }
        finally
        {
            // 线程退出时收掉本线程独占的资源（Stop 里只关管道，不碰 writer）
            var writer = _writer;
            _writer = null;
            _transport = Transport.None;
            writer?.Dispose();
        }
    }

    /// <summary>直写优先、管道兜底。已在用某条路径就直接返回。</summary>
    private void EnsureTransport()
    {
        if (_transport == Transport.Direct)
        {
            if (_writer is { IsOpen: true })
                return;

            Log.Warn("Winlogon 帧通道：直写句柄失效，退回管道兜底");
            _writer?.Dispose();
            _writer = null;
            _transport = Transport.None;
        }
        else if (_transport == Transport.Pipe && _pipeClient.IsConnected)
        {
            return;
        }

        // ---- 1) 直写 ----
        if (!_directFailureLogged ||
            Environment.TickCount64 - Interlocked.Read(ref _lastDirectFailTick) >= DirectRetryMilliseconds)
        {
            var writer = WinlogonWeFrameWriter.TryOpen(null, out var openError);
            if (writer is not null)
            {
                _writer = writer;
                _transport = Transport.Direct;
                Interlocked.Increment(ref _transportSwitches);
                _directFailureLogged = false;
                Log.Info($"Winlogon 帧通道：直写共享内存已就绪（{writer.Name}，像素不再经过管道）");
                return;
            }

            Interlocked.Exchange(ref _lastDirectFailTick, Environment.TickCount64);
            if (!_directFailureLogged)
            {
                _directFailureLogged = true;
                Log.Warn($"Winlogon 帧通道：直写共享内存打不开（{openError}），改用管道兜底。"
                    + "若是 err=5，说明服务建映射时没给交互用户写权限（新版 SupervisorSvc 的 "
                    + "DACL 已含 GRGW + Medium 完整性标签，需重装服务）");
            }
        }

        // ---- 2) 管道兜底 ----
        if (_pipeClient.IsConnected)
        {
            _transport = Transport.Pipe;
            return;
        }

        if (Environment.TickCount64 >= Interlocked.Read(ref _nextPipeAttemptTick))
        {
            if (_pipeClient.TryConnect(300))
            {
                _transport = Transport.Pipe;
                Interlocked.Increment(ref _transportSwitches);
                Log.Info($"Winlogon 帧通道：已连上 {_pipeClient.PipeName}（管道像素兜底）");
                return;
            }

            Interlocked.Exchange(ref _nextPipeAttemptTick, Environment.TickCount64 + PipeRetryMilliseconds);
        }

        _transport = Transport.None;
    }

    private void Publish(byte[] buffer, int width, int height)
    {
        var bytes = width * WinlogonWeFrame.BytesPerPixel * height;
        var span = buffer.AsSpan(0, bytes);

        if (_transport == Transport.Direct && _writer is not null)
        {
            // 先告诉服务「我在直写」（服务据此暂停管道像素路径、状态行里也才看得到 direct=1），
            // 再发第一帧。反过来的话第一帧那一刻服务还不知道，日志里会出现一次 direct=0。
            if (!_directStarted)
                NotifyDirectStart(width, height);

            var started = Stopwatch.GetTimestamp();
            var sequence = ++_sequence;
            if (_writer.Publish(span, width, height, sequence, out var error))
            {
                var elapsed = Stopwatch.GetElapsedTime(started).TotalMilliseconds;
                _lastPublishedBuffer = buffer;
                _lastPublishedWidth = width;
                _lastPublishedHeight = height;
                Interlocked.Exchange(ref _lastPublishTick, Environment.TickCount64);

                var published = Interlocked.Increment(ref _directFrames);
                if (published == 1)
                {
                    Log.Info($"Winlogon 帧通道：首帧已直写 {width}×{height}（{bytes} 字节，"
                        + $"memcpy+发布时间 {elapsed:F2} ms）");
                }
                else if (published % 300 == 0)
                {
                    Log.Info($"Winlogon 帧通道：直写已发布 {published} 帧（{elapsed:F2} ms/帧，"
                        + $"最新 {width}×{height}）");
                }

                return;
            }

            Log.Warn("Winlogon 帧通道：直写发布失败，退回管道兜底 —— " + error);
            _writer.Dispose();
            _writer = null;
            _transport = Transport.None;
            Interlocked.Exchange(ref _lastDirectFailTick, Environment.TickCount64);
            _directFailureLogged = true;
            return;
        }

        if (_transport == Transport.Pipe)
        {
            var sequence = ++_sequence;
            if (_pipeClient.Send(span, width, height, out var error))
            {
                _lastPublishedBuffer = buffer;
                _lastPublishedWidth = width;
                _lastPublishedHeight = height;
                Interlocked.Exchange(ref _lastPublishTick, Environment.TickCount64);

                var sent = Interlocked.Increment(ref _pipeFrames);
                if (sent == 1)
                    Log.Info($"Winlogon 帧通道：首帧已送出 {width}×{height}（{bytes} 字节，管道兜底）");
                return;
            }

            Log.Warn("Winlogon 帧通道：管道发送失败，重新连接 —— " + error);
            _pipeClient.Dispose();
            _transport = Transport.None;
            Interlocked.Exchange(ref _lastPublishTick, 0);
        }
    }

    /// <summary>
    /// 没有新画面时的心跳：直写只推进头里的计数器（不拷像素），管道兜底则重传上一帧。
    /// 这一步是「锁屏期间至少有静态画面」的唯一保证。
    /// </summary>
    private void HeartbeatIfDue(long interval)
    {
        var heartbeat = _transport == Transport.Direct
            ? WinlogonWeFrame.HeartbeatMilliseconds
            : PipeHeartbeatMilliseconds;

        var due = Math.Max(interval, heartbeat);
        var last = Interlocked.Read(ref _lastPublishTick);
        if (last == 0 || Environment.TickCount64 - last < due)
            return;

        if (_transport == Transport.Direct && _writer is not null)
        {
            if (!_writer.Touch())
                return;

            Interlocked.Exchange(ref _lastPublishTick, Environment.TickCount64);
            var count = Interlocked.Increment(ref _heartbeats);
            if (count == 1)
                Log.Info("Winlogon 帧通道：捕获暂时没有新帧，开始心跳重发（Overlay 保持最后一张画面，不会退回纯色）");
            return;
        }

        if (_transport == Transport.Pipe && _lastPublishedBuffer is not null)
        {
            var span = _lastPublishedBuffer.AsSpan(0,
                _lastPublishedWidth * WinlogonWeFrame.BytesPerPixel * _lastPublishedHeight);
            if (_pipeClient.Send(span, _lastPublishedWidth, _lastPublishedHeight, out _))
            {
                Interlocked.Exchange(ref _lastPublishTick, Environment.TickCount64);
                Interlocked.Increment(ref _heartbeats);
            }
        }
    }

    private void NotifyDirectStart(int width, int height)
    {
        _directStarted = true;
        if (_control.TryStartDirect(width, height, out var reply, out var error))
            Log.Info($"Winlogon 帧通道：服务已确认直写接管（{reply}）");
        else
            Log.Warn("Winlogon 帧通道：通知服务直写接管失败（不影响直写，服务端只会多一次无用的空等）—— " + error);
    }

    /// <summary>
    /// 10 秒一条进度：把「捕获有没有出帧 / 发没发出去 / 走哪条路」摊开写一次。
    /// 锁屏时 WGC 出帧率会塌到 1fps 以下（实测数据），这条日志是唯一能把
    /// 「WGC 不出帧」和「推帧通道卡住」分开的证据。
    /// </summary>
    private void LogStatsIfDue()
    {
        var now = Environment.TickCount64;
        var last = Interlocked.Read(ref _lastStatsTick);
        var elapsedSeconds = (now - Interlocked.Read(ref _startedTick)) / 1000;
        var cadence = elapsedSeconds < 60 ? StatsIntervalMilliseconds : 60_000;
        if (last != 0 && now - last < cadence)
            return;

        Interlocked.Exchange(ref _lastStatsTick, now);

        var capture = WallpaperCaptureService.Shared;
        var elapsed = (now - Interlocked.Read(ref _startedTick)) / 1000;
        Log.Info($"Winlogon 帧通道：{elapsed}s —— 传输={TransportName}，直写 {DirectFrames} 帧 / "
            + $"心跳 {Heartbeats} 次 / 管道 {PipeFrames} 帧（丢 {DroppedFrames} 帧），"
            + $"捕获回调 {FrameCallbacks} 次（捕获已交付 {capture.DeliveredFrames} 帧 / "
            + $"捕获内丢 {capture.DroppedFrames} 帧，状态：{capture.Status}）");
    }

    private void LogStarvationIfNeeded()
    {
        if (SentFrames > 0)
            return;

        var now = Environment.TickCount64;
        var last = Interlocked.Read(ref _lastStatsTick);
        if (last != 0 && now - last < StatsIntervalMilliseconds)
            return;

        Interlocked.Exchange(ref _lastStatsTick, now);

        var capture = WallpaperCaptureService.Shared;
        var elapsed = (now - Interlocked.Read(ref _startedTick)) / 1000;
        Log.Warn($"Winlogon 帧通道：{elapsed}s 还没有发出任何帧 —— 直写与管道都不可用"
            + $"（服务 SupervisorSvc 没装 / 没起？），捕获回调 {FrameCallbacks} 次，"
            + $"捕获已交付 {capture.DeliveredFrames} 帧（{capture.Status}）");
    }

    private long FrameIntervalMilliseconds()
    {
        var elapsedSeconds = (Environment.TickCount64 - Interlocked.Read(ref _startedTick)) / 1000.0;
        var fps = elapsedSeconds >= WinlogonWeFrame.QuietAfterSeconds
            ? WinlogonWeFrame.QuietFramesPerSecond
            : WinlogonWeFrame.TargetFramesPerSecond;
        return fps > 0 ? (long)(1000.0 / fps) : 0;
    }
}
