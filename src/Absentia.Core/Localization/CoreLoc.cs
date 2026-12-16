using System.Globalization;

namespace Absentia.Core.Localization;

/// <summary>
/// Core 层取界面文案的钩子。Core 不依赖 App，由 App 的 Loc 在初始化时注入解析器；
/// 未注入时（单元测试 / 独立使用 Core）返回调用点给的 zh-CN 兜底文案。
/// </summary>
public static class CoreLoc
{
    private static Func<string, string>? _resolver;

    public static void Use(Func<string, string>? resolver) => _resolver = resolver;

    public static string Get(string key, string fallback)
    {
        var resolver = _resolver;
        if (resolver is null)
            return fallback;

        var value = resolver(key);
        return string.IsNullOrEmpty(value) || value == key ? fallback : value;
    }

    public static string Format(string key, string fallbackFormat, params object?[] args)
    {
        var template = Get(key, fallbackFormat);
        if (args.Length == 0)
            return template;

        try
        {
            return string.Format(CultureInfo.CurrentCulture, template, args);
        }
        catch (FormatException)
        {
            return fallbackFormat;
        }
    }
}
