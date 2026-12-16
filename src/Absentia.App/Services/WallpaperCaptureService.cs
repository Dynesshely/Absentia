using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Absentia.App.Localization;
using Absentia.Core;
using Windows.Graphics.Capture;
using Windows.Graphics.DirectX;
using Windows.Graphics.DirectX.Direct3D11;
using Windows.Graphics.Imaging;
using Windows.Storage.Streams;
using WinRTBuffer = Windows.Storage.Streams.Buffer;

namespace Absentia.App.Services;

/// <summary>
/// 抓「桌面壁纸那一层」的实时画面，供锁屏背景的 <see cref="BackgroundMode.WallpaperEngine"/> 使用。
/// </summary>
/// <remarks>
/// <para>
/// 为什么必须用 Windows.Graphics.Capture：Wallpaper Engine 把画面交给 DWM 合成的 DirectX 表面，
/// 传统 BitBlt / PrintWindow 面对这种表面只能截到黑屏（本机实测同样如此）。WGC 拿的是 DWM 合成结果，
/// 能拿到真实画面，也不需要打包身份（非打包 Win32 进程可直接用，Windows 10 1803+）。
/// </para>
/// <para>
/// 目标窗口：Wallpaper Engine 的桌面渲染层有两种形态——
/// ①经典形态：一个 <c>WorkerW</c> 里装着 <c>SHELLDLL_DefView</c>，它的下一个同级 <c>WorkerW</c> 才是渲染层；
/// ②新形态（本机 Windows 11 26100 + 当前 WE 版本即如此）：WE 把 <c>WPEDesktopDX11Window</c> 作为
/// <c>Progman</c> 的子窗口渲染，没有独立的 WorkerW。WGC 只能抓顶层窗口
/// （对那张子窗口调用 CreateForWindow 会返回 E_INVALIDARG），所以这种情况抓 <c>Progman</c>，
/// 子窗口的内容同样被一起合成进结果。
/// </para>
/// <para>
/// 帧循环刻意做了两件降本处理：①全尺寸帧（本机 5120×2160，单帧 44MB）只落地一次，
/// 立刻降采样到最长边 ≤ <see cref="MaxTargetWidth"/> 再交给 WPF；
/// ②UI 线程还没画完上一帧时直接丢帧，绝不排队堆积。
/// </para>
/// <para>
/// 所有公开方法必须在 UI 线程调用（<see cref="Acquire"/> / <see cref="Release"/>），
/// 帧回调与状态变更事件也在 UI 线程触发。
/// </para>
/// </remarks>
public sealed class WallpaperCaptureService
{
    /// <summary>降采样后画面的最大宽度（本机 5120 → 2560）。</summary>
    private const int MaxTargetWidth = 2560;

    /// <summary>降采样后画面的最大高度。</summary>
    private const int MaxTargetHeight = 1440;

    /// <summary>目标帧率。动态壁纸在 15fps 下已经足够顺滑，再高只是白烧 CPU / 显存带宽。</summary>
    private const double TargetFps = 15;

    /// <summary>捕获窗口被关掉（例如 explorer 重启）后多久重试一次。</summary>
    private static readonly TimeSpan RetryInterval = TimeSpan.FromSeconds(3);

    private static readonly Guid GraphicsCaptureItemIid = new("79C3F95B-31F7-4EC2-A464-632EF5D30760");
    private static readonly Guid GraphicsCaptureItemInteropIid = new("3628E81B-3CAC-4C60-B7F4-23CE0E0C3356");
    private static readonly Guid DxgiDeviceIid = new("54ec77fa-1377-44e6-8c32-88fd5f44c84c");

    /// <summary>进程级单例：多块屏共用一路捕获（同一张壁纸，没必要抓 N 次）。</summary>
    public static WallpaperCaptureService Shared { get; } = new();

    private static IDirect3DDevice? _device;
    private static IGraphicsCaptureItemInterop? _itemInterop;
    private static string? _deviceError;

    private readonly Dispatcher _dispatcher;
    private readonly DispatcherTimer _retryTimer;
    private readonly object _stateGate = new();

    private int _referenceCount;
    private bool _running;
    private string _status = Loc.Get("wallpaperCapture.status.idle");

    private GraphicsCaptureItem? _item;
    private Direct3D11CaptureFramePool? _pool;
    private GraphicsCaptureSession? _session;

    private WriteableBitmap? _bitmap;
    private byte[]? _fullFrame;
    private WinRTBuffer? _fullBuffer;
    private byte[]? _frameA;
    private byte[]? _frameB;
    private int _nextBuffer;
    private int _uiPending;

    private int _sourceWidth;
    private int _sourceHeight;
    private int _targetWidth;
    private int _targetHeight;
    private long _lastAcceptedTicks;
    private long _droppedFrames;
    private long _deliveredFrames;
    private readonly WallpaperFrameEventArgs _frameArgs = new();

    private WallpaperCaptureService()
    {
        _dispatcher = Dispatcher.CurrentDispatcher;
        _retryTimer = new DispatcherTimer { Interval = RetryInterval };
        _retryTimer.Tick += (_, _) =>
        {
            if (_referenceCount <= 0 || _running)
            {
                _retryTimer.Stop();
                return;
            }

            Log.Info("壁纸捕获：重试启动");
            StartCapture();
        };
    }

    /// <summary>最新一帧（已降采样）。<see cref="IsRunning"/> 为 false 或首帧未到时为 null。</summary>
    public ImageSource? Frame { get; private set; }

    /// <summary>人话状态：抓到了什么窗口 / 为什么没抓到。日志与编辑器提示共用。</summary>
    public string Status
    {
        get => _status;
        private set
        {
            if (string.Equals(_status, value, StringComparison.Ordinal))
                return;

            _status = value;
            StatusChanged?.Invoke(this, EventArgs.Empty);
        }
    }

    public bool IsRunning => _running;

    /// <summary>还有多少个使用方（遮罩 + 编辑器）在等画面。</summary>
    public int ReferenceCount => _referenceCount;

    /// <summary>已经交给 WPF 的帧数（诊断用：为 0 而 Status 显示已连接，说明卡在取帧上）。</summary>
    public long DeliveredFrames => _deliveredFrames;

    /// <summary>因为 UI 还没画完上一帧而被丢掉的帧数（诊断用）。</summary>
    public long DroppedFrames => _droppedFrames;

    /// <summary>新帧已写入 <see cref="Frame"/>（UI 线程）。</summary>
    public event EventHandler? FrameChanged;

    /// <summary>
    /// 新一帧的原始 BGRA32 像素（UI 线程）。给「推给 Winlogon overlay」那条通道用
    /// （见 <c>WinlogonWeFramePump</c>）：载荷对象与像素缓冲都会被复用，回调里必须立刻拷走。
    /// </summary>
    public event EventHandler<WallpaperFrameEventArgs>? FrameDelivered;

    /// <summary><see cref="Status"/> 变化（UI 线程）。</summary>
    public event EventHandler? StatusChanged;

    /// <summary>
    /// 申请使用捕获：引用计数 +1，0 → 1 时真正启动。可重复调用（幂等，超出 0 次也算）。
    /// </summary>
    public void Acquire()
    {
        _referenceCount++;
        if (_referenceCount == 1)
            StartCapture();
    }

    /// <summary>释放使用：引用计数 -1，归零时停止并释放 GPU 资源。</summary>
    public void Release()
    {
        if (_referenceCount == 0)
            return;

        _referenceCount--;
        if (_referenceCount == 0)
            StopCapture();
    }

    // ---------------- 捕获生命周期 ----------------

    private void StartCapture()
    {
        if (_running)
            return;

        _retryTimer.Stop();

        if (!OperatingSystem.IsWindowsVersionAtLeast(10, 0, 17763))
        {
            Status = Loc.Get("wallpaperCapture.unsupported");
            Log.Warn("壁纸捕获：" + Status);
            return;
        }

        try
        {
            if (!GraphicsCaptureSession.IsSupported())
            {
                Status = Loc.Get("wallpaperCapture.reportedUnsupported");
                Log.Warn("壁纸捕获：" + Status);
                return;
            }
        }
        catch (Exception ex)
        {
            Status = Loc.Get("wallpaperCapture.unavailablePrefix") + ex.Message;
            Log.Warn("壁纸捕获：" + Status);
            return;
        }

        try
        {
            var device = EnsureDevice();
            if (device is null)
            {
                Status = _deviceError ?? Loc.Get("wallpaperCapture.deviceCreateFailed");
                Log.Warn("壁纸捕获：" + Status);
                return;
            }

            var interop = EnsureItemInterop();
            if (interop is null)
            {
                Status = Loc.Get("wallpaperCapture.noInteropFactory");
                Log.Warn("壁纸捕获：" + Status);
                return;
            }

            var target = FindDesktopRenderTarget();
            if (target.Handle == IntPtr.Zero)
            {
                Status = Loc.Get("wallpaperCapture.noDesktopWindow");
                Log.Warn("壁纸捕获：" + Status);
                return;
            }

            var iid = GraphicsCaptureItemIid;
            var hr = interop.CreateForWindow(target.Handle, ref iid, out var itemPtr);
            if (hr < 0 || itemPtr == IntPtr.Zero)
            {
                Status = Loc.Format("wallpaperCapture.createForWindowFailedFormat", hr.ToString("X8", CultureInfo.InvariantCulture), target.Description);
                Log.Warn("壁纸捕获：" + Status);
                return;
            }

            GraphicsCaptureItem item;
            try
            {
                item = WinRT.MarshalInspectable<GraphicsCaptureItem>.FromAbi(itemPtr);
            }
            finally
            {
                Marshal.Release(itemPtr);
            }

            if (item.Size.Width <= 0 || item.Size.Height <= 0)
            {
                Status = Loc.Get("wallpaperCapture.zeroSize");
                Log.Warn("壁纸捕获：" + Status);
                return;
            }

            _sourceWidth = item.Size.Width;
            _sourceHeight = item.Size.Height;
            ComputeTargetSize(_sourceWidth, _sourceHeight, out _targetWidth, out _targetHeight);

            // 帧池尺寸必须等于目标窗口尺寸：WGC 不做缩放（池子小于目标时只给左上角一块，本机实测），
            // 所以这里按源尺寸建池，降采样在 CPU 侧自己做。
            var pool = Direct3D11CaptureFramePool.CreateFreeThreaded(
                device, DirectXPixelFormat.B8G8R8A8UIntNormalized, 2, item.Size);

            var session = pool.CreateCaptureSession(item);
            TrySetSessionOptions(session);

            _item = item;
            _pool = pool;
            _session = session;
            _pool.FrameArrived += OnFrameArrived;
            _item.Closed += OnTargetClosed;

            _bitmap = new WriteableBitmap(_targetWidth, _targetHeight, 96, 96, PixelFormats.Bgra32, null);
            _fullFrame = new byte[_sourceWidth * _sourceHeight * 4];
            _fullBuffer = new WinRTBuffer((uint)_fullFrame.Length);
            _frameA = new byte[_targetWidth * _targetHeight * 4];
            _frameB = new byte[_targetWidth * _targetHeight * 4];
            _nextBuffer = 0;
            _uiPending = 0;
            _lastAcceptedTicks = 0;
            Frame = null;

            session.StartCapture();
            _running = true;

            Status = target.IsWallpaperEngine
                ? Loc.Format("wallpaperCapture.connectedWeFormat", target.Description, _sourceWidth, _sourceHeight, _targetWidth, _targetHeight, TargetFps)
                : Loc.Format("wallpaperCapture.connectedDesktopFormat", target.Description);

            Log.Info("壁纸捕获：" + Status);
        }
        catch (Exception ex)
        {
            Status = Loc.Get("wallpaperCapture.startFailedPrefix") + ex.Message;
            Log.Error("壁纸捕获：" + ex);
            StopCapture();
        }
    }

    private void StopCapture()
    {
        _retryTimer.Stop();

        if (_pool is not null)
        {
            try
            {
                _pool.FrameArrived -= OnFrameArrived;
            }
            catch
            {
                // 解绑失败不影响释放
            }
        }

        if (_item is not null)
        {
            try
            {
                _item.Closed -= OnTargetClosed;
            }
            catch
            {
                // 同上
            }
        }

        try
        {
            _session?.Dispose();
        }
        catch
        {
            // DirectX 对象释放失败不能拖垮遮罩
        }

        try
        {
            _pool?.Dispose();
        }
        catch
        {
            // 同上
        }

        _session = null;
        _pool = null;
        _item = null;
        _bitmap = null;
        _fullFrame = null;
        _fullBuffer = null;
        _frameA = null;
        _frameB = null;
        _uiPending = 0;
        _running = false;
        Frame = null;

        if (_referenceCount > 0)
            Status = Loc.Get("wallpaperCapture.stoppedWaiting");
        else
            Status = Loc.Get("wallpaperCapture.status.idle");
    }

    private void OnTargetClosed(GraphicsCaptureItem sender, object args)
    {
        Log.Warn("壁纸捕获：目标窗口已关闭（explorer 重启？），3 秒后重试");
        StopCapture();
        if (_referenceCount > 0)
            _retryTimer.Start();
    }

    private static void TrySetSessionOptions(GraphicsCaptureSession session)
    {
        try
        {
            session.IsCursorCaptureEnabled = false;
        }
        catch
        {
            // 旧系统没有这个属性
        }

        try
        {
            // Win11 22000+：去掉捕获区域那圈黄色边框（锁屏上绝不能出现）
            session.IsBorderRequired = false;
        }
        catch
        {
            // Win10 / 更早的 Win11 没有这个属性
        }
    }

    // ---------------- 帧循环 ----------------

    private void OnFrameArrived(Direct3D11CaptureFramePool sender, object args)
    {
        Direct3D11CaptureFrame? frame = null;
        try
        {
            frame = sender.TryGetNextFrame();
            if (frame is null)
                return;

            var now = Environment.TickCount64;
            var interval = (long)(1000.0 / TargetFps);
            if (now - Interlocked.Read(ref _lastAcceptedTicks) < interval)
                return;   // 限流：池里的帧直接丢掉

            if (Interlocked.Exchange(ref _uiPending, 1) == 1)
            {
                _droppedFrames++;
                return;   // UI 还没画完上一帧
            }

            Interlocked.Exchange(ref _lastAcceptedTicks, now);

            var full = _fullFrame;
            var buffer = _fullBuffer;
            if (full is null || buffer is null)
            {
                Interlocked.Exchange(ref _uiPending, 0);
                return;
            }

            int width;
            int height;
            using (var software = SoftwareBitmap.CreateCopyFromSurfaceAsync(frame.Surface).AsTask().GetAwaiter().GetResult())
            {
                width = software.PixelWidth;
                height = software.PixelHeight;
                var needed = width * height * 4;
                if (needed != full.Length)
                {
                    // 目标窗口改了尺寸（换分辨率 / 换显示器）：重新来过
                    Interlocked.Exchange(ref _uiPending, 0);
                    _dispatcher.BeginInvoke(DispatcherPriority.Background, new Action(Restart));
                    return;
                }

                software.CopyToBuffer(buffer);
                buffer.Length = (uint)needed;
                using var reader = DataReader.FromBuffer(buffer);
                reader.ReadBytes(full);
            }

            var target = Volatile.Read(ref _nextBuffer) == 0 ? _frameA : _frameB;
            if (target is null)
            {
                Interlocked.Exchange(ref _uiPending, 0);
                return;
            }

            Downsample(full, width, height, target, _targetWidth, _targetHeight);

            _dispatcher.BeginInvoke(DispatcherPriority.Render, new Action(() => ApplyFrame(target)));
        }
        catch (Exception ex)
        {
            Interlocked.Exchange(ref _uiPending, 0);
            Log.Warn("壁纸捕获：取帧失败 " + ex.Message);
        }
        finally
        {
            frame?.Dispose();
        }
    }

    private void ApplyFrame(byte[] pixels)
    {
        try
        {
            var bitmap = _bitmap;
            if (_running && bitmap is not null)
            {
                bitmap.WritePixels(new System.Windows.Int32Rect(0, 0, _targetWidth, _targetHeight), pixels, _targetWidth * 4, 0);
                Frame = bitmap;
                _deliveredFrames++;
                FrameChanged?.Invoke(this, EventArgs.Empty);

                // 帧通道的消费者（WinlogonWeFramePump）要立刻拷走像素；
                // 它抛异常不能把捕获循环带崩，所以单独 try。
                if (FrameDelivered is { } handlers)
                {
                    _frameArgs.Update(pixels, _targetWidth, _targetHeight, Environment.TickCount64);
                    try
                    {
                        handlers(this, _frameArgs);
                    }
                    catch (Exception ex)
                    {
                        Log.Warn("壁纸捕获：帧通道回调失败 " + ex.Message);
                    }
                }
            }
        }
        catch (Exception ex)
        {
            Log.Warn("壁纸捕获：写入位图失败 " + ex.Message);
        }
        finally
        {
            Volatile.Write(ref _nextBuffer, _nextBuffer == 0 ? 1 : 0);
            Interlocked.Exchange(ref _uiPending, 0);
        }
    }

    private void Restart()
    {
        if (_referenceCount <= 0)
            return;

        Log.Info("壁纸捕获：画面尺寸变化，重建捕获会话");
        StopCapture();
        StartCapture();
    }

    /// <summary>
    /// 降采样：比例正好是 2 时做 2×2 盒式平均（画质明显好于抽样），否则按最近邻抽样。
    /// 只读一遍源、只写一遍目标，不做中间缓冲。
    /// </summary>
    private static void Downsample(byte[] source, int sourceWidth, int sourceHeight, byte[] target, int targetWidth, int targetHeight)
    {
        if (sourceWidth == targetWidth && sourceHeight == targetHeight)
        {
            System.Buffer.BlockCopy(source, 0, target, 0, target.Length);
            return;
        }

        if (sourceWidth == targetWidth * 2 && sourceHeight == targetHeight * 2)
        {
            var sourceStride = sourceWidth * 4;
            var targetStride = targetWidth * 4;
            for (var y = 0; y < targetHeight; y++)
            {
                var row0 = y * 2 * sourceStride;
                var row1 = row0 + sourceStride;
                var dst = y * targetStride;
                for (var x = 0; x < targetWidth; x++)
                {
                    var s0 = row0 + x * 8;
                    var s1 = row1 + x * 8;
                    var d = dst + x * 4;
                    // 四个像素平均；BGRA 顺序与 Bgra32 一致，alpha 只取平均即可（壁纸不透明）
                    target[d] = (byte)((source[s0] + source[s0 + 4] + source[s1] + source[s1 + 4] + 2) >> 2);
                    target[d + 1] = (byte)((source[s0 + 1] + source[s0 + 5] + source[s1 + 1] + source[s1 + 5] + 2) >> 2);
                    target[d + 2] = (byte)((source[s0 + 2] + source[s0 + 6] + source[s1 + 2] + source[s1 + 6] + 2) >> 2);
                    target[d + 3] = 255;
                }
            }

            return;
        }

        var xStep = (double)sourceWidth / targetWidth;
        var yStep = (double)sourceHeight / targetHeight;
        var srcStride = sourceWidth * 4;
        var dstStride = targetWidth * 4;
        for (var y = 0; y < targetHeight; y++)
        {
            var sourceRow = (int)(y * yStep) * srcStride;
            var destRow = y * dstStride;
            for (var x = 0; x < targetWidth; x++)
            {
                var s = sourceRow + (int)(x * xStep) * 4;
                var d = destRow + x * 4;
                target[d] = source[s];
                target[d + 1] = source[s + 1];
                target[d + 2] = source[s + 2];
                target[d + 3] = 255;
            }
        }
    }

    private static void ComputeTargetSize(int sourceWidth, int sourceHeight, out int width, out int height)
    {
        var scale = Math.Min(1.0, Math.Min((double)MaxTargetWidth / sourceWidth, (double)MaxTargetHeight / sourceHeight));
        // 尽量凑成 2 的整数倍，命中 2×2 盒式降采样分支
        var halved = Math.Min(1.0, Math.Min((double)(MaxTargetWidth * 2) / sourceWidth, (double)(MaxTargetHeight * 2) / sourceHeight));
        if (halved is >= 0.5 and < 1.0)
            scale = 0.5;

        width = Math.Max(1, (int)Math.Round(sourceWidth * scale));
        height = Math.Max(1, (int)Math.Round(sourceHeight * scale));
    }

    // ---------------- 目标窗口定位 ----------------

    private readonly record struct CaptureTarget(IntPtr Handle, string Description, bool IsWallpaperEngine);

    /// <summary>
    /// 找「桌面壁纸那一层」的窗口。顺序：
    /// ①经典 WE 形态：含 SHELLDLL_DefView 的 WorkerW 的下一个同级 WorkerW；
    /// ②新 WE 形态：Progman（WE 的 WPEDesktopDX11Window 是它的子窗口，WGC 抓不了子窗口但能合成出来）；
    /// ③兜底：仍抓 Progman（此时就是普通 Windows 壁纸）。
    /// </summary>
    private static CaptureTarget FindDesktopRenderTarget()
    {
        var progman = IntPtr.Zero;
        var defViewOwner = IntPtr.Zero;

        EnumWindows((hwnd, _) =>
        {
            var className = GetClassNameOf(hwnd);
            if (className == "Progman")
                progman = hwnd;
            else if (className == "WorkerW" && FindWindowEx(hwnd, IntPtr.Zero, "SHELLDLL_DefView", null) != IntPtr.Zero)
                defViewOwner = hwnd;

            return true;
        }, IntPtr.Zero);

        if (defViewOwner != IntPtr.Zero)
        {
            var renderWorker = FindWindowEx(IntPtr.Zero, defViewOwner, "WorkerW", null);
            if (renderWorker != IntPtr.Zero && renderWorker != progman)
                return new CaptureTarget(renderWorker, Loc.Get("wallpaperCapture.target.workerW"), true);
        }

        var root = progman != IntPtr.Zero ? progman : defViewOwner;
        if (root != IntPtr.Zero)
        {
            var hasWpe = false;
            EnumChildWindows(root, (hwnd, _) =>
            {
                var className = GetClassNameOf(hwnd);
                if (className.Contains("WPE", StringComparison.OrdinalIgnoreCase) &&
                    className.Contains("Desktop", StringComparison.OrdinalIgnoreCase))
                {
                    hasWpe = true;
                    return false;
                }

                return true;
            }, IntPtr.Zero);

            return new CaptureTarget(root, hasWpe ? Loc.Get("wallpaperCapture.target.progmanWpe") : "Progman", hasWpe);
        }

        return default;
    }

    private static string GetClassNameOf(IntPtr hwnd)
    {
        var buffer = new StringBuilder(256);
        var length = GetClassName(hwnd, buffer, buffer.Capacity);
        return length > 0 ? buffer.ToString(0, length) : string.Empty;
    }

    // ---------------- Direct3D / WinRT 互操作 ----------------

    private static IDirect3DDevice? EnsureDevice()
    {
        if (_device is not null)
            return _device;

        if (_deviceError is not null)
            return null;

        try
        {
            // D3D11_CREATE_DEVICE_BGRA_SUPPORT：WGC 的帧格式是 B8G8R8A8，设备必须支持 BGRA
            var hr = D3D11CreateDevice(IntPtr.Zero, 1 /* D3D_DRIVER_TYPE_HARDWARE */, IntPtr.Zero,
                0x20 /* BGRA_SUPPORT */, IntPtr.Zero, 0, 7 /* D3D11_SDK_VERSION */,
                out var d3dDevice, out _, out _);
            if (hr < 0)
            {
                _deviceError = Loc.Format("wallpaperCapture.d3d11CreateDeviceFailedFormat", hr.ToString("X8", CultureInfo.InvariantCulture));
                return null;
            }

            try
            {
                var iid = DxgiDeviceIid;
                hr = Marshal.QueryInterface(d3dDevice, in iid, out var dxgiDevice);
                if (hr < 0)
                {
                    _deviceError = Loc.Format("wallpaperCapture.dxgiQueryFailedFormat", hr.ToString("X8", CultureInfo.InvariantCulture));
                    return null;
                }

                try
                {
                    hr = CreateDirect3D11DeviceFromDXGIDevice(dxgiDevice, out var inspectable);
                    if (hr < 0)
                    {
                        _deviceError = Loc.Format("wallpaperCapture.createDeviceFromDxgiFailedFormat", hr.ToString("X8", CultureInfo.InvariantCulture));
                        return null;
                    }

                    try
                    {
                        _device = WinRT.MarshalInterface<IDirect3DDevice>.FromAbi(inspectable);
                    }
                    finally
                    {
                        Marshal.Release(inspectable);
                    }
                }
                finally
                {
                    Marshal.Release(dxgiDevice);
                }
            }
            finally
            {
                Marshal.Release(d3dDevice);
            }

            return _device;
        }
        catch (Exception ex)
        {
            _deviceError = Loc.Get("wallpaperCapture.deviceCreateExceptionPrefix") + ex.Message;
            return null;
        }
    }

    private static IGraphicsCaptureItemInterop? EnsureItemInterop()
    {
        if (_itemInterop is not null)
            return _itemInterop;

        const string className = "Windows.Graphics.Capture.GraphicsCaptureItem";
        var hr = WindowsCreateString(className, (uint)className.Length, out var hstring);
        if (hr < 0)
            return null;

        try
        {
            var iid = GraphicsCaptureItemInteropIid;
            hr = RoGetActivationFactory(hstring, ref iid, out var factory);
            if (hr < 0 || factory == IntPtr.Zero)
                return null;

            try
            {
                _itemInterop = (IGraphicsCaptureItemInterop)Marshal.GetObjectForIUnknown(factory);
            }
            finally
            {
                Marshal.Release(factory);
            }

            return _itemInterop;
        }
        catch (Exception ex)
        {
            Log.Warn("壁纸捕获：取 GraphicsCaptureItem 工厂失败 " + ex.Message);
            return null;
        }
        finally
        {
            WindowsDeleteString(hstring);
        }
    }

    // ---------------- P/Invoke ----------------

    private delegate bool EnumWindowsProc(IntPtr hwnd, IntPtr lparam);

    [DllImport("user32.dll")]
    private static extern bool EnumWindows(EnumWindowsProc callback, IntPtr lparam);

    [DllImport("user32.dll")]
    private static extern bool EnumChildWindows(IntPtr parent, EnumWindowsProc callback, IntPtr lparam);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr FindWindowEx(IntPtr parent, IntPtr childAfter, string? className, string? title);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetClassName(IntPtr hwnd, StringBuilder name, int count);

    [DllImport("d3d11.dll")]
    private static extern int D3D11CreateDevice(IntPtr adapter, int driverType, IntPtr software, uint flags,
        IntPtr featureLevels, uint featureLevelCount, uint sdkVersion, out IntPtr device, out uint featureLevel, out IntPtr context);

    [DllImport("d3d11.dll")]
    private static extern int CreateDirect3D11DeviceFromDXGIDevice(IntPtr dxgiDevice, out IntPtr graphicsDevice);

    [DllImport("combase.dll")]
    private static extern int RoGetActivationFactory(IntPtr activatableClassId, ref Guid iid, out IntPtr factory);

    [DllImport("combase.dll", CharSet = CharSet.Unicode)]
    private static extern int WindowsCreateString(string sourceString, uint length, out IntPtr hstring);

    [DllImport("combase.dll")]
    private static extern int WindowsDeleteString(IntPtr hstring);

    /// <summary>
    /// <c>IGraphicsCaptureItemInterop</c>（WinRT <c>Windows.Graphics.Capture</c> 的未投影接口）。
    /// 只有它能从 <c>HWND</c> 造 <c>GraphicsCaptureItem</c>；CsWinRT 没有对应封装，所以手写。
    /// </summary>
    [ComImport]
    [Guid("3628E81B-3CAC-4C60-B7F4-23CE0E0C3356")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IGraphicsCaptureItemInterop
    {
        [PreserveSig]
        int CreateForWindow(IntPtr window, ref Guid iid, out IntPtr result);

        [PreserveSig]
        int CreateForMonitor(IntPtr monitor, ref Guid iid, out IntPtr result);
    }
}

/// <summary>
/// <see cref="WallpaperCaptureService.FrameDelivered"/> 的载荷：一帧降采样后的 BGRA32 像素。
/// </summary>
/// <remarks>
/// 这个对象与 <see cref="Pixels"/> 缓冲都会被复用（15fps 下每帧 new 一个 11MB 数组是灾难），
/// 所以订阅方必须在回调返回前把需要的内容拷走，不能保存引用。
/// </remarks>
public sealed class WallpaperFrameEventArgs : EventArgs
{
    /// <summary>BGRA32 像素，长度 = <see cref="Width"/> × <see cref="Height"/> × 4。</summary>
    public byte[] Pixels { get; private set; } = Array.Empty<byte>();

    /// <summary>画面宽（降采样后）。</summary>
    public int Width { get; private set; }

    /// <summary>画面高（降采样后）。</summary>
    public int Height { get; private set; }

    /// <summary>抓到这一帧的时刻（<see cref="Environment.TickCount64"/>，全进程同源）。</summary>
    public long TimestampMs { get; private set; }

    internal void Update(byte[] pixels, int width, int height, long timestampMs)
    {
        Pixels = pixels;
        Width = width;
        Height = height;
        TimestampMs = timestampMs;
    }
}

