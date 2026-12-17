namespace Absentia.Core.Diagnostics;

/// <summary>一条自检结果的状态。界面按它换徽标颜色，纯文本报告按它写 [OK]/[WARN]/[FAIL]/[INFO]。</summary>
public enum DiagnosticStatus
{
    /// <summary>正常。</summary>
    Ok,

    /// <summary>值得注意，但不影响使用（例如服务没装、摄像头当前被占用）。</summary>
    Warn,

    /// <summary>这一项坏了，功能会缺（例如 TpmSeal.exe 缺失、凭据提供程序没注册）。</summary>
    Fail,

    /// <summary>只是说明，不当成风险（例如未提权时封装前会弹 UAC）。</summary>
    Info,
}

/// <summary>
/// 一条自检结果：标题与说明由界面层按当前语言生成（Core 不取词），
/// Core 只负责把这些结果和目录、诊断包清单拼成一份稳定的纯文本报告。
/// </summary>
public sealed record DiagnosticEntry(string Title, DiagnosticStatus Status, string Detail);

/// <summary>报告抬头里那几行「这是什么版本、跑在什么系统上」。</summary>
public sealed record DiagnosticReportHeader(
    string AppName,
    string AppVersion,
    string OperatingSystem,
    string Runtime,
    string CultureName);

/// <summary>
/// 诊断包的纯文本报告（<c>diagnostic.txt</c>，也是「复制诊断信息」进剪贴板的那段）。
/// 刻意写成「同一种内容、两种交付」：用户复制粘贴的和包里落盘的必须一模一样，排查时不会对不上。
/// </summary>
public static class DiagnosticReport
{
    /// <summary>诊断包里诊断文本的文件名。</summary>
    public const string ReportFileName = "diagnostic.txt";

    /// <summary>脱敏后的 settings.json 的文件名。</summary>
    public const string SettingsFileName = "settings-redacted.json";

    /// <summary>
    /// 隐私说明：写死在报告里（双语），不随界面语言变。
    /// 用户把诊断包发给别人时，这句话就是「包里没有生物特征」的凭据；作者收到时也能直接确认。
    /// </summary>
    public const string PrivacyNote =
        "隐私 / Privacy：本诊断包不包含 templates.bin（人脸特征模板）、pwd.bin（TPM 密文）、"
        + "settings.json 原文（已脱敏为 settings-redacted.json）与任何照片 / 位图。"
        + " This bundle excludes templates.bin (face templates), pwd.bin (TPM sealed blob), "
        + "the raw settings.json and any captured image.";

    private const string NewLine = "\r\n";

    /// <summary>状态 → 报告里的方括号标记。</summary>
    public static string StatusToken(DiagnosticStatus status) => status switch
    {
        DiagnosticStatus.Ok => "OK",
        DiagnosticStatus.Warn => "WARN",
        DiagnosticStatus.Fail => "FAIL",
        _ => "INFO",
    };

    /// <summary>
    /// 拼出报告正文。
    /// <paramref name="bundleEntries"/> 为空时是「只给剪贴板」的文本；导出诊断包时传入实际写进 zip 的条目名，
    /// 报告里就会列出这次到底带了什么（以及隐私说明）。
    /// </summary>
    public static string Build(
        DiagnosticReportHeader header,
        DateTimeOffset generatedAt,
        IReadOnlyList<DiagnosticEntry> entries,
        IReadOnlyList<KeyValuePair<string, string>> folders,
        IReadOnlyList<string>? bundleEntries = null)
    {
        ArgumentNullException.ThrowIfNull(header);
        ArgumentNullException.ThrowIfNull(entries);
        ArgumentNullException.ThrowIfNull(folders);

        var text = new System.Text.StringBuilder();
        text.Append(header.AppName).Append(" 诊断报告 / Diagnostics report").Append(NewLine);
        text.Append("生成时间 / Generated: ").Append(FormatTime(generatedAt)).Append(NewLine);
        text.Append("应用 / App: ").Append(header.AppName).Append(' ').Append(header.AppVersion).Append(NewLine);
        text.Append("系统 / OS: ").Append(header.OperatingSystem).Append(NewLine);
        text.Append("运行时 / Runtime: ").Append(header.Runtime).Append(NewLine);
        text.Append("界面语言 / UI culture: ").Append(header.CultureName).Append(NewLine);

        text.Append(NewLine).Append("== 自检 / Checks ==").Append(NewLine);
        foreach (var entry in entries)
        {
            text.Append('[').Append(StatusToken(entry.Status)).Append("] ")
                .Append(entry.Title).Append(": ").Append(entry.Detail)
                .Append(NewLine);
        }

        if (folders.Count > 0)
        {
            text.Append(NewLine).Append("== 目录 / Folders ==").Append(NewLine);
            foreach (var folder in folders)
                text.Append(folder.Key).Append(": ").Append(folder.Value).Append(NewLine);
        }

        if (bundleEntries is { Count: > 0 })
        {
            text.Append(NewLine).Append("== 诊断包内容 / Bundle contents ==").Append(NewLine);
            foreach (var entry in bundleEntries)
                text.Append("- ").Append(entry).Append(NewLine);
        }

        text.Append(NewLine).Append(PrivacyNote).Append(NewLine);
        return text.ToString();
    }

    private static string FormatTime(DateTimeOffset value)
        => value.ToString("yyyy-MM-dd HH:mm:ss zzz", System.Globalization.CultureInfo.InvariantCulture);
}
