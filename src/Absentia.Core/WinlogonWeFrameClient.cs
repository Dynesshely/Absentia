using System.IO.Pipes;

namespace Absentia.Core;

/// <summary>
/// 帧管道客户端：连 <c>\\.\pipe\AbsentiaWeFrame</c>，一帧写一个「48 字节包头 + BGRA32 像素」。
/// </summary>
/// <remarks>
/// 协议的另一端是 SupervisorSvc（SYSTEM）。它把帧转存进 <c>Global\AbsentiaWeFrame</c>，
/// 让 Winlogon 安全桌面上的 Overlay.exe 能读到。帧率 / 尺寸由调用方决定，这里只做
/// 「格式自检 + 串行写」，不缓存、不重试（重连由调用方按需做）。
/// </remarks>
public sealed class WinlogonWeFrameClient : IDisposable
{
    private readonly string _pipeName;
    private readonly byte[] _headerBuffer = new byte[WinlogonWeFrame.PacketHeaderSize];
    private NamedPipeClientStream? _pipe;
    private ulong _sequence;

    public WinlogonWeFrameClient(string? pipeName = null)
    {
        _pipeName = string.IsNullOrWhiteSpace(pipeName)
            ? WinlogonWeFrame.ResolvePipeName()
            : pipeName.Trim();
    }

    /// <summary>实际连的管道基名（诊断用）。</summary>
    public string PipeName => _pipeName;

    /// <summary>是否已连上服务端的帧管道。</summary>
    public bool IsConnected => _pipe?.IsConnected == true;

    /// <summary>连服务端；服务没装 / 没起时返回 false（调用方隔一会儿再试即可）。</summary>
    public bool TryConnect(int timeoutMilliseconds = 300)
    {
        if (IsConnected)
            return true;

        Dispose();

        try
        {
            var pipe = new NamedPipeClientStream(".", _pipeName, PipeDirection.Out, PipeOptions.None);
            pipe.Connect(Math.Max(0, timeoutMilliseconds));
            _pipe = pipe;
            return true;
        }
        catch (Exception ex) when (ex is IOException or TimeoutException or UnauthorizedAccessException or ArgumentException)
        {
            return false;
        }
    }

    /// <summary>
    /// 发一帧。返回 false 表示这一帧没发出去（管道断开 / 尺寸非法 / 写失败），
    /// <paramref name="error"/> 带上人话原因；调用方应重连。
    /// </summary>
    public bool Send(ReadOnlySpan<byte> bgra, int width, int height, out string? error)
    {
        error = null;

        var pipe = _pipe;
        if (pipe is null || !pipe.IsConnected)
        {
            error = "帧管道未连接";
            return false;
        }

        var stride = width * WinlogonWeFrame.BytesPerPixel;
        var invalid = WinlogonWeFrame.ValidateFrame(width, height, stride);
        if (invalid is not null)
        {
            error = invalid;
            return false;
        }

        var payloadBytes = stride * height;
        if (bgra.Length < payloadBytes)
        {
            error = $"像素数据不足（{bgra.Length} < {payloadBytes}）";
            return false;
        }

        var packet = new WinlogonWeFramePacket(
            (uint)width,
            (uint)height,
            (uint)stride,
            (uint)payloadBytes,
            ++_sequence,
            (ulong)DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());

        try
        {
            packet.WriteTo(_headerBuffer);
            pipe.Write(_headerBuffer);
            pipe.Write(bgra[..payloadBytes]);
            pipe.Flush();
            return true;
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException or NotSupportedException)
        {
            error = ex.Message;
            Dispose();
            return false;
        }
    }

    public void Dispose()
    {
        var pipe = _pipe;
        _pipe = null;
        if (pipe is null)
            return;

        try
        {
            pipe.Dispose();
        }
        catch
        {
            // 关管道失败不影响调用方
        }
    }
}
