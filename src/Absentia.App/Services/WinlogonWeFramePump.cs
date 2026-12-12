using Absentia.Core;

namespace Absentia.App.Services;

/// <summary>
/// 把 Wallpaper Engine 实时画面推给 SupervisorSvc（SYSTEM），由它转存进
/// <c>Global\AbsentiaWeFrame</c>，供 Winlogon 安全桌面上的 Overlay.exe 读取。
/// </summary>
/// <remarks>
/// <para>
/// 分工：WGC 只能抓自己会话里的窗口，WPF 遮罩的实时画面到不了 Winlogon 桌面；而
/// <c>Global\</c> 命名对象只有 SYSTEM 建得出来。于是 Absentia 只负责「抓帧 → 命名管道」，
/// 服务负责「管道 → 共享内存」，Overlay 负责「共享内存 → GDI 绘制」。
/// </para>
/// <para>
/// 线程模型：<see cref="Start"/> / <see cref="Stop"/> 必须在 UI 线程调用（捕获服务本身是 UI 线程的），
/// 帧回调也在 UI 线程；UI 线程只把像素拷进一块空闲缓冲，真正的管道写交给后台发送线程。
/// 发送线程跟不上就丢帧，绝不排队 —— 锁屏上丢一帧没人看得出来，堆积反而会拖慢时钟。
/// </para>
/// <para>
/// 生命周期：只在「系统锁屏 + 布局背景是 wallpaperEngine」期间运行（见 <see cref="AppHost"/>）。
/// 停止后 Overlay 那边 3 秒收不到新帧就会退回纯色，所以这里不需要发"结束"信号。
/// </para>
/// </remarks>
internal sealed class WinlogonWeFramePump : IDisposable
{
    private readonly object _gate = new();
    private readonly AutoResetEvent _wake = new(false);
    private readonly WinlogonWeFrameClient _client;
    private Thread? _thread;

    private volatile bool _running;
    private long _startedTick;
    private bool _disposed;

    // 双缓冲：UI 线程写 _fillBuffer，发送线程用 _sendBuffer，交换在 _gate 里做。
    private byte[] _fillBuffer = Array.Empty<byte>();
    private byte[] _sendBuffer = Array.Empty<byte>();
    private bool _hasReadyFrame;
    private int _readyWidth;
    private int _readyHeight;
    private long _readyTimestamp;

    private long _sentFrames;
    private long _droppedFrames;
    private long _lastSentTick;
    private bool _connectFailureLogged;

    public WinlogonWeFramePump()
    {
        _client = new WinlogonWeFrameClient();
    }

    /// <summary>已经成功送进管道的帧数（诊断用）。</summary>
    public long SentFrames => Interlocked.Read(ref _sentFrames);

    /// <summary>因为发送线程还没取走上一帧而丢掉的帧数（诊断用）。</summary>
    public long DroppedFrames => Interlocked.Read(ref _droppedFrames);

    public bool IsRunning => _running;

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
            _sentFrames = 0;
            _droppedFrames = 0;
            _connectFailureLogged = false;
            _hasReadyFrame = false;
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

        Log.Info($"Winlogon 帧通道：开始推送（管道 {_client.PipeName}，目标 {WinlogonWeFrame.TargetFramesPerSecond:0}fps）");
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

        // 发送线程可能正卡在管道写里（服务端不读）：先关管道让它立刻失败，再等线程退出
        _client.Dispose();
        _wake.Set();

        var thread = _thread;
        _thread = null;
        if (thread is not null && thread.IsAlive && !thread.Join(1500))
            Log.Warn("Winlogon 帧通道：发送线程 1.5s 内未退出（它是后台线程，不会拖住进程退出）");

        Log.Info($"Winlogon 帧通道：停止推送（已发 {SentFrames} 帧，丢 {DroppedFrames} 帧）");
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
        _client.Dispose();
        _wake.Dispose();
    }

    // ---------------- 帧源（UI 线程）----------------

    private void OnFrameDelivered(object? sender, WallpaperFrameEventArgs e)
    {
        if (!_running)
            return;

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

            // 发送线程还没把上一帧取走：直接丢这一帧（15fps 下丢一帧不可见，排队才是问题）
            if (_hasReadyFrame)
            {
                Interlocked.Increment(ref _droppedFrames);
                return;
            }

            if (_fillBuffer.Length < bytes)
                _fillBuffer = new byte[bytes];

            Buffer.BlockCopy(e.Pixels, 0, _fillBuffer, 0, bytes);
            _readyWidth = width;
            _readyHeight = height;
            _readyTimestamp = e.TimestampMs;
            _hasReadyFrame = true;
        }

        _wake.Set();
    }

    // ---------------- 发送线程 ----------------

    private void ThreadMain()
    {
        while (true)
        {
            lock (_gate)
            {
                if (!_running)
                    return;
            }

            if (!_client.IsConnected)
            {
                if (!_client.TryConnect(300))
                {
                    if (!_connectFailureLogged)
                    {
                        _connectFailureLogged = true;
                        Log.Info($"Winlogon 帧通道：连不上 {_client.PipeName}（SupervisorSvc 未装 / 未起？），会一直重试");
                    }

                    _wake.WaitOne(2000);
                    continue;
                }

                _connectFailureLogged = false;
                Log.Info($"Winlogon 帧通道：已连上 {_client.PipeName}");
            }

            // 限流要先判断再取帧：先取帧再因为"太快"丢掉，等于白白浪费一次已经拷好的画面。
            // 前 60 秒 15fps，之后 5fps（人不在屏前，不必一直烧内存带宽）。
            var interval = FrameIntervalMilliseconds();
            var lastSentTick = Interlocked.Read(ref _lastSentTick);
            if (lastSentTick != 0 && interval > 0)
            {
                var wait = (int)(interval - (Environment.TickCount64 - lastSentTick));
                if (wait > 0)
                {
                    _wake.WaitOne(Math.Min(wait, 50));
                    continue;
                }
            }

            // 没有新帧就继续等；50ms 的等待也让 Stop 能及时退出
            if (!_wake.WaitOne(50))
                continue;

            int width;
            int height;
            long timestamp;
            lock (_gate)
            {
                if (!_running)
                    return;
                if (!_hasReadyFrame)
                    continue;

                (_sendBuffer, _fillBuffer) = (_fillBuffer, _sendBuffer);
                width = _readyWidth;
                height = _readyHeight;
                timestamp = _readyTimestamp;
                _hasReadyFrame = false;
            }

            // 帧已经太旧（多半是刚重连上，队列里存着几百毫秒前的画面）：丢掉，等下一帧
            if (Environment.TickCount64 - timestamp > 1000)
            {
                Interlocked.Increment(ref _droppedFrames);
                continue;
            }

            if (!_client.Send(_sendBuffer, width, height, out var error))
            {
                Log.Warn("Winlogon 帧通道：发送失败，重新连接 —— " + error);
                Interlocked.Exchange(ref _lastSentTick, 0);
                continue;
            }

            Interlocked.Exchange(ref _lastSentTick, Environment.TickCount64);
            Interlocked.Increment(ref _sentFrames);
        }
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
