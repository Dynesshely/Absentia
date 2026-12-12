namespace Absentia.Core;

/// <summary>
/// 一次「锁屏前键盘布局 / 输入法状态」快照。
/// 全部字段都是普通值类型 / 字符串，可直接 JSON 往返；本类型不引用任何 Win32，
/// 采集与恢复的互操作在 <c>Absentia.App.InputMethodKeeper</c> 里。
/// </summary>
public sealed class InputStateSnapshot
{
    /// <summary>采集来源（"系统锁屏" / "主动锁屏前"），只用于日志排查。</summary>
    public string Reason { get; set; } = "";

    /// <summary>前台窗口所属线程的 HKL 原始值（IntPtr 转 long）。0 表示没取到。</summary>
    public long ForegroundHkl { get; set; }

    /// <summary>前台 HKL 的 KLID 字符串（8 位大写十六进制），由 HKL 原始值导出。</summary>
    public string ForegroundKlid { get; set; } = "";

    /// <summary>本进程调用线程的 HKL 原始值（<c>GetKeyboardLayout(0)</c>）。</summary>
    public long ThreadHkl { get; set; }

    /// <summary>本进程调用线程的布局名，来自 <c>GetKeyboardLayoutName</c>（权威 KLID）。</summary>
    public string ThreadKlid { get; set; } = "";

    /// <summary>记录时前台窗口是否处于「输入法打开（中文）状态」。</summary>
    public bool ImeOpen { get; set; }

    /// <summary>记录时是否真的拿到了前台窗口的 IME 上下文（<c>ImmGetContext</c> 非 0）。</summary>
    public bool ImeContextAvailable { get; set; }

    /// <summary>记录时系统已安装布局的 KLID 列表，用于判断锁屏期间布局是否被卸载。</summary>
    public List<string> InstalledKlids { get; set; } = new();

    public int ForegroundProcessId { get; set; }
    public string ForegroundProcessName { get; set; } = "";

    public DateTime CapturedAtUtc { get; set; }

    /// <summary>是否记录到了前台（或至少线程）布局，没有就没什么可恢复的。</summary>
    public bool HasAnyLayout => ForegroundHkl != 0 || ThreadHkl != 0;

    /// <summary>恢复时的首选 HKL：前台优先，其次线程。</summary>
    public long PreferredHkl => ForegroundHkl != 0 ? ForegroundHkl : ThreadHkl;
}

/// <summary>
/// HKL ↔ KLID 的纯转换逻辑。
/// KLID 是 8 位十六进制字符串（HKL 的 32 位值），但 Windows 有时把 KLID 的
/// 高位设备号归一成 0000（例：HKL <c>0x08040804</c> 的 <c>GetKeyboardLayoutName</c> 是 <c>00000804</c>），
/// 因此 <see cref="LoadCandidates"/> 同时给出两种形式供 <c>LoadKeyboardLayout</c> 依次尝试。
/// </summary>
public static class KlidCodec
{
    /// <summary>KLID 固定长度（8 位十六进制）。</summary>
    public const int KlidLength = 8;

    /// <summary>HKL 原始值 → 8 位大写十六进制 KLID。</summary>
    public static string FromHkl(long hkl) => ((uint)hkl).ToString("X8");

    /// <summary>HKL 原始值 → 8 位大写十六进制 KLID（IntPtr 重载，避免调用点到处强转）。</summary>
    public static string FromHkl(IntPtr hkl) => FromHkl((long)hkl);

    /// <summary>
    /// KLID 字符串 → HKL 原始值。容忍首尾空白、可选 <c>0x</c> 前缀、少于 8 位（左侧补 0）。
    /// </summary>
    public static bool TryToHkl(string? klid, out long hkl)
    {
        hkl = 0;
        if (string.IsNullOrWhiteSpace(klid))
            return false;

        var text = klid.Trim();
        if (text.StartsWith("0x", StringComparison.OrdinalIgnoreCase))
            text = text[2..];

        if (text.Length is 0 or > KlidLength)
            return false;

        foreach (var ch in text)
        {
            if (!Uri.IsHexDigit(ch))
                return false;
        }

        if (!uint.TryParse(text, System.Globalization.NumberStyles.HexNumber, null, out var value))
            return false;

        hkl = value;
        return true;
    }

    /// <summary>HKL 低 16 位是 LANGID（如 0x0804 简体中文）。</summary>
    public static int LanguageId(long hkl) => (int)((uint)hkl & 0xFFFF);

    /// <summary>LANGID 对应的归一 KLID（设备号补 0000），如 0x08040804 → <c>00000804</c>。</summary>
    public static string LanguageKlid(long hkl) => "0000" + LanguageId(hkl).ToString("X4");

    /// <summary>尝试 <c>LoadKeyboardLayout</c> 时依次使用的 KLID：先完整值，再语言归一值（去重）。</summary>
    public static IReadOnlyList<string> LoadCandidates(long hkl)
    {
        var full = FromHkl(hkl);
        var language = LanguageKlid(hkl);
        return string.Equals(full, language, StringComparison.OrdinalIgnoreCase)
            ? new[] { full }
            : new[] { full, language };
    }
}

/// <summary>记录布局与当前已安装列表的匹配结果。</summary>
public enum LayoutMatch
{
    /// <summary>没有记录到任何布局。</summary>
    None,

    /// <summary>记录的 HKL 本身仍在已安装列表里。</summary>
    Exact,

    /// <summary>记录的 HKL 已不在列表，但同 LANGID 的布局还在（可降级恢复语言）。</summary>
    ByLanguage,

    /// <summary>记录的语言也不在列表里，需要 <c>LoadKeyboardLayout</c> 重新加载。</summary>
    Missing,
}

/// <summary>恢复目标：要用哪个 HKL，以及是怎么匹配上的。</summary>
public readonly record struct LayoutRestoreTarget(long Hkl, LayoutMatch Match);

/// <summary>
/// 判断记录的 HKL 在解锁后是否还可用（布局可能在锁屏期间被卸载）。
/// 纯逻辑，方便对拍 / 单元测试。
/// </summary>
public static class KeyboardLayoutMatcher
{
    /// <summary>记录值在已安装列表里的匹配情况。</summary>
    public static LayoutMatch Classify(long recordedHkl, IReadOnlyList<long> installedHkls)
    {
        if (recordedHkl == 0)
            return LayoutMatch.None;

        foreach (var hkl in installedHkls)
        {
            if ((uint)hkl == (uint)recordedHkl)
                return LayoutMatch.Exact;
        }

        var language = KlidCodec.LanguageId(recordedHkl);
        foreach (var hkl in installedHkls)
        {
            if (KlidCodec.LanguageId(hkl) == language)
                return LayoutMatch.ByLanguage;
        }

        return LayoutMatch.Missing;
    }

    /// <summary>
    /// 解析恢复目标：Exact 用记录值本身；ByLanguage 用列表里同语言的第一个布局；
    /// Missing 仍返回记录值（调用方需要 <c>LoadKeyboardLayout</c>）；
    /// None 返回 0。
    /// </summary>
    public static LayoutRestoreTarget Resolve(long recordedHkl, IReadOnlyList<long> installedHkls)
    {
        switch (Classify(recordedHkl, installedHkls))
        {
            case LayoutMatch.Exact:
                return new LayoutRestoreTarget(recordedHkl, LayoutMatch.Exact);

            case LayoutMatch.ByLanguage:
                {
                    var language = KlidCodec.LanguageId(recordedHkl);
                    foreach (var hkl in installedHkls)
                    {
                        if (KlidCodec.LanguageId(hkl) == language)
                            return new LayoutRestoreTarget(hkl, LayoutMatch.ByLanguage);
                    }

                    return new LayoutRestoreTarget(recordedHkl, LayoutMatch.Missing);
                }

            case LayoutMatch.Missing:
                return new LayoutRestoreTarget(recordedHkl, LayoutMatch.Missing);

            default:
                return new LayoutRestoreTarget(0, LayoutMatch.None);
        }
    }
}
