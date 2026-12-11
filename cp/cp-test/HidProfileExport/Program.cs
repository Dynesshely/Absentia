// HidProfileExport —— 从 HIDMaestro.Core.dll 内嵌资源里列出 / 导出虚拟 HID profile 的小工具
//
// HIDMaestro 的 344 个 profile 是嵌在 HIDMaestro.Core.dll 里的 profiles/<vendor>/<name>.json
// （厂商原文件，MIT）。HidPoke 每次点击都要解析它们，是启动延迟的大头；本工具把用户选中的
// 那一个按原始字节写到 %ProgramData%\Absentia\hid-profiles，HidPoke 就只从那里加载。
//
// 用法：
//   HidProfileExport.exe list [--type mouse] [--json] [-d <dll>]
//   HidProfileExport.exe export <profileId> [--dir <目录>] [-d <dll>]
//   HidProfileExport.exe list-exported [--dir <目录>]
//
// 退出码：0 成功 / 1 失败 / 2 用法错误
using System.Globalization;
using System.Text;
using System.Text.Json;
using Absentia.Core;

namespace HidProfileExport;

internal static class Program
{
    private static int Main(string[] args)
    {
        Console.OutputEncoding = Encoding.UTF8;

        if (args.Length == 0 || args[0] is "-h" or "--help" or "help")
        {
            Usage();
            return args.Length == 0 ? 2 : 0;
        }

        var command = args[0].ToLowerInvariant();
        var options = ParseOptions(args.Skip(1).ToArray(), out var positional);
        if (options is null)
            return 2;

        var library = HidProfileCatalog.FindLibrary(options.GetValueOrDefault("dll", string.Empty));
        if (library is null && command != "list-exported")
        {
            Console.Error.WriteLine($"[err] 找不到 {HidProfileCatalog.LibraryFileName}；用 --dll 指定路径");
            return 1;
        }

        try
        {
            switch (command)
            {
                case "list":
                    return DoList(library!, options);
                case "export":
                    return DoExport(library!, positional, options);
                case "list-exported":
                    return DoListExported(options);
                default:
                    Console.Error.WriteLine($"[err] 未知命令: {command}");
                    Usage();
                    return 2;
            }
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"[err] {ex.GetType().Name}: {ex.Message}");
            return 1;
        }
    }

    private static void Usage()
    {
        Console.WriteLine("HidProfileExport —— 列出 / 导出 HIDMaestro 内嵌的虚拟 HID profile");
        Console.WriteLine();
        Console.WriteLine("  list [--type mouse] [--json] [--time] [-d <HIDMaestro.Core.dll>]");
        Console.WriteLine("      列出 profile；--type 按类型过滤（mouse / keyboard / gamepad / wheel ...）");
        Console.WriteLine("  export <profileId> [--dir <目录>] [-d <dll>]");
        Console.WriteLine("      把该 profile 的原始 JSON 写到目录（缺省 %ProgramData%\\Absentia\\hid-profiles）");
        Console.WriteLine("  list-exported [--dir <目录>]");
        Console.WriteLine("      列出导出目录里现在有哪些 JSON（HidPoke 会全部加载）");
        Console.WriteLine();
        Console.WriteLine($"  -d/--dll 缺省按 {HidProfileCatalog.LibraryPathEnv} 环境变量、应用目录、安装目录、仓库顺序查找");
    }

    private static Dictionary<string, string>? ParseOptions(string[] args, out List<string> positional)
    {
        positional = [];
        var options = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        for (var i = 0; i < args.Length; i++)
        {
            var arg = args[i];
            switch (arg)
            {
                case "-d":
                case "--dll":
                    if (++i >= args.Length) return Fail("--dll 缺少参数");
                    options["dll"] = args[i];
                    break;
                case "--dir":
                    if (++i >= args.Length) return Fail("--dir 缺少参数");
                    options["dir"] = args[i];
                    break;
                case "--type":
                    if (++i >= args.Length) return Fail("--type 缺少参数");
                    options["type"] = args[i];
                    break;
                case "--json":
                    options["json"] = "1";
                    break;
                case "--time":
                    options["time"] = "1";
                    break;
                default:
                    if (arg.StartsWith('-'))
                        return Fail($"未知选项 {arg}");
                    positional.Add(arg);
                    break;
            }
        }
        return options;

        static Dictionary<string, string>? Fail(string message)
        {
            Console.Error.WriteLine("[err] " + message);
            return null;
        }
    }

    private static int DoList(string library, Dictionary<string, string> options)
    {
        var type = options.TryGetValue("type", out var t) ? t : null;
        var start = System.Diagnostics.Stopwatch.GetTimestamp();
        var profiles = HidProfileCatalog.List(library, type);
        if (options.ContainsKey("time"))
        {
            var ms = System.Diagnostics.Stopwatch.GetElapsedTime(start).TotalMilliseconds;
            Console.WriteLine($"[time] 读取并解析 profile 元数据 = {ms:F1}ms（设置页打开时的一次性开销）");
        }

        Console.WriteLine($"[sdk] {library}");
        Console.WriteLine($"[sdk] profile 共 {profiles.Count} 个{(type is null ? string.Empty : $"，type={type}")}");

        if (options.ContainsKey("json"))
        {
            Console.WriteLine(JsonSerializer.Serialize(profiles, new JsonSerializerOptions { WriteIndented = true }));
            return 0;
        }

        foreach (var p in profiles)
            Console.WriteLine($"  {p.Id,-32} {p.Name}  [{p.Type}] ({p.Vendor})");

        return 0;
    }

    private static int DoExport(string library, List<string> positional, Dictionary<string, string> options)
    {
        if (positional.Count == 0)
        {
            Console.Error.WriteLine("[err] 缺少 profileId");
            return 2;
        }

        var profileId = positional[0];
        var dir = options.GetValueOrDefault("dir");

        if (!HidProfileCatalog.TryExport(library, profileId, dir, out var written, out var error))
        {
            Console.Error.WriteLine("[err] " + error);
            return 1;
        }

        var bytes = new FileInfo(written).Length;
        Console.WriteLine($"[ok] 已导出 {profileId} -> {written} ({bytes} 字节)");
        Console.WriteLine($"[ok] 目录内现有 {HidProfileCatalog.ListExported(Path.GetDirectoryName(written)).Count} 个 profile JSON");
        return 0;
    }

    private static int DoListExported(Dictionary<string, string> options)
    {
        var dir = options.GetValueOrDefault("dir") ?? HidProfileCatalog.ProfilesDirectory;
        var files = HidProfileCatalog.ListExported(dir);
        Console.WriteLine($"[sdk] 导出目录 {dir}");
        if (files.Count == 0)
        {
            Console.WriteLine("[sdk] 空（HidPoke 会回退到 LoadDefaultProfiles）");
            return 0;
        }

        foreach (var f in files)
        {
            var info = new FileInfo(f);
            Console.WriteLine($"  {f} ({info.Length.ToString(CultureInfo.InvariantCulture)} 字节)");
        }

        return 0;
    }
}
