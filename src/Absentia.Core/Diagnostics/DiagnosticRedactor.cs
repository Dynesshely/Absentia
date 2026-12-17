using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Absentia.Core.Diagnostics;

/// <summary>
/// 诊断包里的 settings.json 不能原样带上：<c>camera.url</c> 可能是带账号口令的 RTSP / MJPEG 地址，
/// 一张截图、一封邮件就可能把内网地址和口令送出去。
/// <para>
/// 这里的规则只有一条但覆盖全深度：<b>任何</b>键名以 <c>url</c> 结尾（或恰好是 password / token / secret）
/// 且值为非空字符串，就换成 <see cref="RedactedValue"/>；其余字段原样保留，
/// 这样诊断包里仍然有「摄像头序号、判定时长、锁屏形态」这些真正要看的配置。
/// </para>
/// </summary>
public static class DiagnosticRedactor
{
    /// <summary>被打码的字段值。</summary>
    public const string RedactedValue = "<redacted>";

    /// <summary>
    /// 把 settings.json 的文本脱敏。
    /// </summary>
    /// <param name="json">settings.json 的原文；null / 空白视为文件不存在。</param>
    /// <returns>可直接写进诊断包的 JSON 文本（一定不以原文返回）。</returns>
    public static string RedactSettingsJson(string? json)
    {
        if (string.IsNullOrWhiteSpace(json))
            return Note("settings.json not found");

        JsonNode? root;
        try
        {
            root = JsonNode.Parse(json);
        }
        catch (JsonException)
        {
            // 解析失败时绝不能把原文漏进诊断包（原文里可能正好是那个出问题的 URL）。
            return Note("settings.json could not be parsed; raw content omitted");
        }

        if (root is null)
            return Note("settings.json is empty");

        Redact(root);

        // UnsafeRelaxedJsonEscaping：别把 <redacted> 写成 \u003Credacted\u003E —— 这份文件是给人看的，
        // 它不会被塞进 HTML，不需要 JSON 的默认 HTML 转义。
        var options = new JsonSerializerOptions
        {
            WriteIndented = true,
            Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        };

        return root.ToJsonString(options) + "\n";
    }

    /// <summary>这个键的值要不要打码（key 以 url 结尾，或本身就是口令类字段）。</summary>
    public static bool IsSensitiveKey(string key)
    {
        if (string.IsNullOrEmpty(key))
            return false;

        if (key.EndsWith("url", StringComparison.OrdinalIgnoreCase))
            return true;

        return key.Equals("password", StringComparison.OrdinalIgnoreCase)
            || key.Equals("token", StringComparison.OrdinalIgnoreCase)
            || key.Equals("secret", StringComparison.OrdinalIgnoreCase);
    }

    private static void Redact(JsonNode node)
    {
        switch (node)
        {
            case JsonObject obj:
                // 先取键快照：遍历过程中会替换值，不能直接改字典。
                foreach (var key in obj.Select(pair => pair.Key).ToList())
                {
                    var value = obj[key];
                    if (value is JsonValue scalar)
                    {
                        if (!IsSensitiveKey(key) || scalar.GetValueKind() != JsonValueKind.String)
                            continue;

                        if (!string.IsNullOrEmpty(scalar.GetValue<string>()))
                            obj[key] = RedactedValue;

                        continue;
                    }

                    if (value is not null)
                        Redact(value);
                }

                break;

            case JsonArray array:
                foreach (var item in array)
                {
                    if (item is not null)
                        Redact(item);
                }

                break;
        }
    }

    private static string Note(string note)
        => "{\n  \"_note\": \"" + note + "\"\n}\n";
}
