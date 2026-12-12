// WeFrameFeed.exe —— 帧通道测试喂帧器（开发 / 验证用，不随安装包发布）
//
// 它扮演 Absentia 的角色：按 WinlogonWeFrame 协议往 \\.\pipe\AbsentiaWeFrame 里写合成画面，
// 用来在没有 Wallpaper Engine / 没有安全桌面的情况下验证
//   「管道客户端 → SupervisorSvc → Global\AbsentiaWeFrame → Overlay 探针」
// 这条链路的尺寸、序号、像素内容是否真的对得上（每帧打印 FNV-1a，可与探针日志比对）。
//
// 用法：WeFrameFeed.exe [seconds] [width] [height] [fps]
//   seconds 默认 8，宽高默认 2560x1080，fps 默认 10。
// 环境变量 ABSENTIA_WEFRAME_PIPE / ABSENTIA_WEFRAME_MAPPING 与 Absentia 侧一致。
using System.Diagnostics;
using System.Runtime.InteropServices;
using Absentia.Core;

namespace WeFrameFeed;

internal static class Program
{
    [DllImport("kernel32.dll")]
    private static extern bool ProcessIdToSessionId(uint processId, out uint sessionId);

    private static int Main(string[] args)
    {
        var seconds = args.Length > 0 && double.TryParse(args[0], out var s) ? s : 8.0;
        var width = args.Length > 1 && int.TryParse(args[1], out var w) ? w : 2560;
        var height = args.Length > 2 && int.TryParse(args[2], out var h) ? h : 1080;
        var fps = args.Length > 3 && double.TryParse(args[3], out var f) ? f : 10.0;
        if (fps <= 0 || fps > 60)
            fps = 10;

        var invalid = WinlogonWeFrame.ValidateFrame(width, height, width * 4);
        if (invalid is not null)
        {
            Console.Error.WriteLine("尺寸不合法：" + invalid);
            return 2;
        }

        ProcessIdToSessionId((uint)Environment.ProcessId, out var sessionId);

        Console.WriteLine($"weframe-feed: pid={Environment.ProcessId} session={sessionId} " +
            $"pipe={WinlogonWeFrame.ResolvePipeName()} mapping={WinlogonWeFrame.ResolveMappingName()} " +
            $"{width}x{height} @ {fps:0.#}fps for {seconds:0.#}s");

        var stride = width * 4;
        var frame = new byte[stride * height];
        using var client = new WinlogonWeFrameClient();

        var connectDeadline = Environment.TickCount64 + 5000;
        while (!client.TryConnect(300))
        {
            if (Environment.TickCount64 > connectDeadline)
            {
                Console.Error.WriteLine("连不上帧管道（SupervisorSvc 没装 / 没起？）");
                return 3;
            }

            Thread.Sleep(200);
        }

        Console.WriteLine("weframe-feed: 已连接");

        var deadline = Environment.TickCount64 + (long)(seconds * 1000);
        var interval = (long)(1000.0 / fps);
        var sent = 0;
        long nextAt = Environment.TickCount64;

        while (Environment.TickCount64 < deadline)
        {
            sent++;
            FillFrame(frame, width, height, sent);

            if (!client.Send(frame, width, height, out var error))
            {
                Console.Error.WriteLine($"weframe-feed: 发送第 {sent} 帧失败：{error}");
                return 4;
            }

            var fnv = Fnv1a32(frame);
            Console.WriteLine($"weframe-feed: seq={sent} fnv={fnv:X8} bytes={frame.Length} " +
                $"px(0,0)={frame[0]:X2}{frame[1]:X2}{frame[2]:X2}{frame[3]:X2}");

            nextAt += interval;
            var wait = nextAt - Environment.TickCount64;
            if (wait > 0)
                Thread.Sleep((int)Math.Min(wait, 200));
            else
                nextAt = Environment.TickCount64;
        }

        Console.WriteLine($"weframe-feed: done sent={sent} frames");
        return sent > 0 ? 0 : 5;
    }

    /// <summary>
    /// 合成一帧可辨认的画面：横向蓝色渐变 + 纵向绿色渐变 + 一条随帧号移动的橙色竖条 + 8px 绿边。
    /// 左上角像素编码 (B=seq, G=0x11, R=0x22, A=0xFF)，探针日志里一眼能看出是不是新帧。
    /// </summary>
    private static void FillFrame(byte[] frame, int width, int height, int sequence)
    {
        var stride = width * 4;
        var barWidth = Math.Max(4, width / 40);
        var barX = (int)((long)sequence * 37 % Math.Max(1, width - barWidth));
        var blue = (byte)(sequence & 0xFF);

        for (int y = 0; y < height; y++)
        {
            var row = y * stride;
            var g = (byte)(y * 255 / Math.Max(1, height - 1));
            var border = y < 8 || y >= height - 8;

            for (int x = 0; x < width; x++)
            {
                var offset = row + x * 4;

                if (border || x < 8 || x >= width - 8)
                {
                    frame[offset] = 0x20;
                    frame[offset + 1] = 0xFF;
                    frame[offset + 2] = 0x20;
                    frame[offset + 3] = 0xFF;
                    continue;
                }

                if (x >= barX && x < barX + barWidth)
                {
                    frame[offset] = 0x00;
                    frame[offset + 1] = 0x80;
                    frame[offset + 2] = 0xFF;
                    frame[offset + 3] = 0xFF;
                    continue;
                }

                frame[offset] = (byte)(x * 255 / Math.Max(1, width - 1));
                frame[offset + 1] = g;
                frame[offset + 2] = 0x30;
                frame[offset + 3] = 0xFF;
            }
        }

        frame[0] = blue;
        frame[1] = 0x11;
        frame[2] = 0x22;
        frame[3] = 0xFF;
    }

    private static uint Fnv1a32(ReadOnlySpan<byte> data)
    {
        var hash = 2166136261u;
        foreach (var b in data)
        {
            hash ^= b;
            hash *= 16777619u;
        }

        return hash;
    }
}
