using System.Diagnostics;
using System.Globalization;
using System.Reflection;
using System.Text.Json;
using Absentia.Core.Localization;

namespace Absentia.App.Localization;

/// <summary>
/// 应用内的字符串目录：启动时按「用户覆盖 → Windows 当前 UI 语言」选定一种支持的语言，
/// 之后所有界面文案都走 <see cref="Get"/> / <see cref="Format"/>。
/// 语言只在启动时确定一次；切换语言后需要重启应用。
/// </summary>
public static class Loc
{
    public const string ChineseSimplified = "zh-CN";
    public const string ChineseTraditional = "zh-TW";
    public const string English = "en-US";
    public const string Japanese = "ja-JP";
    public const string Korean = "ko-KR";
    public const string French = "fr-FR";
    public const string German = "de-DE";
    public const string Spanish = "es-ES";

    /// <summary>九个语言资源文件（zh-Hans 是 zh-CN 的别名，不会单独选中，但资源随包发布）。</summary>
    public static readonly IReadOnlyList<string> SupportedCultures =
    [
        ChineseSimplified, "zh-Hans", ChineseTraditional, English, Japanese, Korean, French, German, Spanish,
    ];

    private static readonly object Gate = new();
    private static readonly Dictionary<string, Dictionary<string, string>> Catalogs = new(StringComparer.OrdinalIgnoreCase);
    private static Dictionary<string, string> _current = new(StringComparer.Ordinal);
    private static Dictionary<string, string> _neutral = new(StringComparer.Ordinal);
    private static string _cultureName = English;
    private static bool _initialized;

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
    };

    /// <summary>当前生效的资源语言代码（zh-CN / zh-TW / en-US / …）。</summary>
    public static string CultureName
    {
        get
        {
            EnsureInitialized();
            return _cultureName;
        }
    }

    /// <summary>把任意 culture 名按产品约定归一成受支持的资源代码。</summary>
    public static string MapCultureName(string? name)
    {
        if (string.IsNullOrWhiteSpace(name))
            return English;

        var normalized = name.Trim().Replace('_', '-');
        var language = normalized.Split('-')[0].ToLowerInvariant();

        switch (language)
        {
            case "zh":
                if (normalized.Contains("Hant", StringComparison.OrdinalIgnoreCase)
                    || normalized.Contains("-TW", StringComparison.OrdinalIgnoreCase)
                    || normalized.Contains("-HK", StringComparison.OrdinalIgnoreCase)
                    || normalized.Contains("-MO", StringComparison.OrdinalIgnoreCase))
                    return ChineseTraditional;
                return ChineseSimplified;
            case "en":
                return English;
            case "ja":
                return Japanese;
            case "ko":
                return Korean;
            case "fr":
                return French;
            case "de":
                return German;
            case "es":
                return Spanish;
            default:
                return English;
        }
    }

    /// <summary>设置页可选的显式语言代码（不含 zh-Hans 别名，简体与 zh-CN 共用一项）。</summary>
    public static readonly IReadOnlyList<string> SelectableCultures =
    [
        ChineseSimplified, ChineseTraditional, English, Japanese, Korean, French, German, Spanish,
    ];

    /// <summary>把 settings.json 里的 uiLanguage 归一成可持久化的值：空 / 未知 = 跟随系统。</summary>
    public static string NormalizeUiLanguage(string? code)
    {
        if (string.IsNullOrWhiteSpace(code))
            return string.Empty;

        var trimmed = code.Trim();
        if (trimmed.Equals("zh-Hans", StringComparison.OrdinalIgnoreCase))
            return ChineseSimplified;

        foreach (var supported in SelectableCultures)
        {
            if (trimmed.Equals(supported, StringComparison.OrdinalIgnoreCase))
                return supported;
        }

        return string.Empty;
    }

    /// <summary>
    /// 计算实际使用的语言：<paramref name="uiLanguage"/> 为空 = 跟随系统 UI 语言；
    /// 非空但不在支持列表里时也回退到系统 UI 语言。
    /// </summary>
    public static string ResolveCultureName(string? uiLanguage, string? systemUiCultureName)
    {
        if (!string.IsNullOrWhiteSpace(uiLanguage))
        {
            var requested = uiLanguage.Trim();
            if (requested.Equals("zh-Hans", StringComparison.OrdinalIgnoreCase))
                return ChineseSimplified;

            foreach (var supported in SupportedCultures)
            {
                if (requested.Equals(supported, StringComparison.OrdinalIgnoreCase))
                    return MapCultureName(supported);
            }
        }

        return MapCultureName(systemUiCultureName);
    }

    /// <summary>按 Windows 当前 UI 语言（或显式覆盖）初始化目录。应在任何窗口创建之前调用。</summary>
    public static void Initialize(string? uiLanguage = null)
        => Initialize(uiLanguage, CultureInfo.CurrentUICulture.Name);

    /// <summary>可测试的重载：显式传入系统 UI culture 名。</summary>
    public static void Initialize(string? uiLanguage, string? systemUiCultureName)
    {
        var culture = ResolveCultureName(uiLanguage, systemUiCultureName);
        lock (Gate)
        {
            _neutral = LoadCatalog(ChineseSimplified);
            _current = culture.Equals(ChineseSimplified, StringComparison.OrdinalIgnoreCase)
                ? _neutral
                : LoadCatalog(culture);
            _cultureName = culture;
            _initialized = true;

            CoreLoc.Use(Get);

            try
            {
                var info = CultureInfo.GetCultureInfo(culture);
                CultureInfo.CurrentUICulture = info;
                CultureInfo.DefaultThreadCurrentUICulture = info;
            }
            catch (CultureNotFoundException)
            {
                // 资源仍然可用；culture 信息缺失时不影响取词。
            }
        }
    }

    /// <summary>取一条文案。当前语言缺失时回退到 zh-CN，再缺失返回 key 本身。</summary>
    public static string Get(string key)
    {
        EnsureInitialized();
        if (string.IsNullOrEmpty(key))
            return string.Empty;

        var current = _current;
        if (current.TryGetValue(key, out var value) && value.Length > 0)
            return value;

        if (!ReferenceEquals(current, _neutral)
            && _neutral.TryGetValue(key, out value) && value.Length > 0)
            return value;

        Debug.WriteLine($"[i18n] missing key: {key} ({_cultureName})");
        return key;
    }

    /// <summary>取一条带 {0} 占位符的文案并做 string.Format。格式串写错时退回原模板，不让界面崩。</summary>
    public static string Format(string key, params object?[] args)
    {
        var template = Get(key);
        if (args.Length == 0)
            return template;

        try
        {
            return string.Format(CultureInfo.CurrentCulture, template, args);
        }
        catch (FormatException ex)
        {
            Debug.WriteLine($"[i18n] bad format for {key}: {ex.Message}");
            return template;
        }
    }

    private static void EnsureInitialized()
    {
        if (_initialized)
            return;

        lock (Gate)
        {
            if (_initialized)
                return;
            Initialize(null);
        }
    }

    private static Dictionary<string, string> LoadCatalog(string culture)
    {
        try
        {
            var assembly = typeof(Loc).Assembly;
            var suffix = ".Localization.Strings." + culture + ".json";
            var resource = assembly.GetManifestResourceNames()
                .FirstOrDefault(n => n.EndsWith(suffix, StringComparison.OrdinalIgnoreCase));
            if (resource is null)
            {
                Debug.WriteLine($"[i18n] resource not found: {culture}");
                return new Dictionary<string, string>(StringComparer.Ordinal);
            }

            using var stream = assembly.GetManifestResourceStream(resource);
            if (stream is null)
                return new Dictionary<string, string>(StringComparer.Ordinal);

            var map = JsonSerializer.Deserialize<Dictionary<string, string>>(stream, JsonOptions);
            return map is null
                ? new Dictionary<string, string>(StringComparer.Ordinal)
                : new Dictionary<string, string>(map, StringComparer.Ordinal);
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"[i18n] failed to load {culture}: {ex.Message}");
            return new Dictionary<string, string>(StringComparer.Ordinal);
        }
    }
}
