using System.IO.Compression;
using System.Text.Json.Nodes;
using Absentia.Core.Diagnostics;

namespace Absentia.Core.Tests;

/// <summary>
/// 诊断包的脱敏与打包规则。这几条是「用户把包发给别人」这条链路的安全底线：
/// 摄像头地址要打码、人脸模板绝不能进包、日志只留尾部。
/// </summary>
public class DiagnosticPackTests
{
    private const string SampleSettings = """
        {
          "camera": {
            "index": 1,
            "url": "rtsp://admin:hunter2@10.0.0.5/cam",
            "captureIntervalMs": 500
          },
          "detection": { "leaveTimeoutSec": 20 },
          "lock": { "mode": "topmost" }
        }
        """;

    [Fact]
    public void Camera_url_is_redacted_and_other_fields_survive()
    {
        var redacted = DiagnosticRedactor.RedactSettingsJson(SampleSettings);

        Assert.DoesNotContain("rtsp://", redacted);
        Assert.DoesNotContain("hunter2", redacted);

        var root = JsonNode.Parse(redacted)!.AsObject();
        Assert.Equal(DiagnosticRedactor.RedactedValue, root["camera"]!["url"]!.GetValue<string>());
        // 非敏感字段原样保留：诊断包要能说明「装的是哪台摄像头、判定多久」
        Assert.Equal(1, root["camera"]!["index"]!.GetValue<int>());
        Assert.Equal(500, root["camera"]!["captureIntervalMs"]!.GetValue<int>());
        Assert.Equal(20, root["detection"]!["leaveTimeoutSec"]!.GetValue<int>());
        Assert.Equal("topmost", root["lock"]!["mode"]!.GetValue<string>());
    }

    [Fact]
    public void Url_keys_are_redacted_at_any_depth_and_empty_values_are_kept()
    {
        const string json = """
            {
              "lockScreen": {
                "components": [
                  { "kind": "image", "sourceUrl": "https://example.com/wall.bmp" },
                  { "kind": "image", "sourceUrl": "" }
                ]
              },
              "credentials": { "password": "p@ss", "token": "abc", "note": "keep me" }
            }
            """;

        var root = JsonNode.Parse(DiagnosticRedactor.RedactSettingsJson(json))!.AsObject();
        var components = root["lockScreen"]!["components"]!.AsArray();

        Assert.Equal(DiagnosticRedactor.RedactedValue, components[0]!["sourceUrl"]!.GetValue<string>());
        Assert.Equal(string.Empty, components[1]!["sourceUrl"]!.GetValue<string>());
        Assert.Equal(DiagnosticRedactor.RedactedValue, root["credentials"]!["password"]!.GetValue<string>());
        Assert.Equal(DiagnosticRedactor.RedactedValue, root["credentials"]!["token"]!.GetValue<string>());
        Assert.Equal("keep me", root["credentials"]!["note"]!.GetValue<string>());
    }

    [Fact]
    public void Unparsable_or_missing_settings_json_becomes_a_note_without_raw_text()
    {
        const string corrupt = "{ \"camera\": { \"url\": \"rtsp://leak@10.1.2.3/x\" ";

        var redacted = DiagnosticRedactor.RedactSettingsJson(corrupt);

        Assert.DoesNotContain("rtsp://", redacted);
        Assert.DoesNotContain("leak", redacted);
        Assert.Contains("could not be parsed", redacted);
        // 仍然是一段合法 JSON，包里不会出现半截文本
        Assert.NotNull(JsonNode.Parse(redacted));

        // 文件压根不存在时也只留一句说明，不会写出一份「看起来正常」的假配置
        var missing = DiagnosticRedactor.RedactSettingsJson(null);
        Assert.Contains("not found", missing);
        Assert.NotNull(JsonNode.Parse(missing));
    }

    [Fact]
    public void Pack_never_contains_biometrics_or_raw_settings()
    {
        using var temp = new TempFolder("absentia-pack");
        var templates = temp.File("templates.bin");
        var pwd = temp.File("pwd.bin");
        var settings = temp.File("settings.json");
        var log = temp.File("2026-12-17.log");
        File.WriteAllBytes(templates, [1, 2, 3, 4]);
        File.WriteAllBytes(pwd, [5, 6, 7, 8]);
        File.WriteAllText(settings, "{ \"camera\": { \"url\": \"rtsp://secret\" } }");
        File.WriteAllText(log, "line-1\r\nline-2\r\n");

        var zipPath = temp.File("pack.zip");
        var result = DiagnosticPackWriter.Write(
            zipPath,
            "report text",
            DiagnosticRedactor.RedactSettingsJson(File.ReadAllText(settings)),
            [
                new DiagnosticPackLog("logs/2026-12-17.log", log),
                new DiagnosticPackLog("logs/templates.bin", templates),
                new DiagnosticPackLog("logs/pwd.bin", pwd),
                new DiagnosticPackLog("logs/settings.json", settings),
            ]);

        using var archive = ZipFile.OpenRead(zipPath);
        var names = archive.Entries.Select(e => e.FullName).ToList();

        Assert.Contains("diagnostic.txt", names);
        Assert.Contains("settings-redacted.json", names);
        Assert.Contains("logs/2026-12-17.log", names);
        Assert.DoesNotContain(names, n => n.Contains("templates.bin", StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(names, n => n.EndsWith(".bin", StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(names, n => n.EndsWith("settings.json", StringComparison.OrdinalIgnoreCase));
        Assert.Equal(3, result.Entries.Count);
        Assert.Equal(3, result.Skipped.Count);

        using var reader = new StreamReader(archive.GetEntry("settings-redacted.json")!.Open());
        var redacted = reader.ReadToEnd();
        Assert.DoesNotContain("rtsp://secret", redacted);
        Assert.Contains(DiagnosticRedactor.RedactedValue, redacted);
    }

    [Fact]
    public void Pack_keeps_only_the_log_tail()
    {
        using var temp = new TempFolder("absentia-pack-tail");
        var log = temp.File("2026-12-17.log");
        var lines = Enumerable.Range(0, 250).Select(i => $"line-{i:0000} padding").ToList();
        File.WriteAllText(log, string.Join("\r\n", lines));

        var zipPath = temp.File("pack.zip");
        DiagnosticPackWriter.Write(
            zipPath,
            "report",
            "{}",
            [new DiagnosticPackLog("logs/2026-12-17.log", log)],
            maxTailBytes: 1000);

        using var archive = ZipFile.OpenRead(zipPath);
        using var reader = new StreamReader(archive.GetEntry("logs/2026-12-17.log")!.Open());
        var tail = reader.ReadToEnd();

        Assert.Contains("line-0249", tail);
        Assert.DoesNotContain("line-0000", tail);
        // 尾部 1000 字节必然从某一行中间开始：那一行要去掉，不能留半截
        Assert.False(tail.StartsWith("ine-", StringComparison.Ordinal));
        Assert.True(tail.Length < File.ReadAllText(log).Length);
    }

    [Fact]
    public void Pack_reports_missing_log_files_instead_of_failing()
    {
        using var temp = new TempFolder("absentia-pack-missing");
        var zipPath = temp.File("pack.zip");

        var result = DiagnosticPackWriter.Write(
            zipPath,
            "report",
            "{}",
            [new DiagnosticPackLog("logs/ghost.log", temp.File("ghost.log"))]);

        Assert.Equal(2, result.Entries.Count);
        Assert.Single(result.Skipped);
        using var archive = ZipFile.OpenRead(zipPath);
        Assert.Equal(2, archive.Entries.Count);
    }

    [Fact]
    public void Suggested_file_name_is_timestamped()
    {
        var now = new DateTimeOffset(2026, 12, 17, 22, 30, 11, TimeSpan.FromHours(8));

        Assert.Equal("Absentia-diagnostics-20261217-223011.zip", DiagnosticPackWriter.SuggestFileName(now));
    }

    [Fact]
    public void Report_lists_checks_folders_bundle_and_privacy_note()
    {
        var header = new DiagnosticReportHeader(
            "Absentia", "v0.7.2", "Microsoft Windows 10.0.26100", ".NET 10.0.0", "zh-CN");

        var report = DiagnosticReport.Build(
            header,
            new DateTimeOffset(2026, 12, 17, 22, 30, 11, TimeSpan.FromHours(8)),
            [
                new DiagnosticEntry("版本", DiagnosticStatus.Ok, "v0.7.2"),
                new DiagnosticEntry("后台服务", DiagnosticStatus.Warn, "已停止"),
            ],
            [new KeyValuePair<string, string>("运行日志", @"C:\logs")],
            [DiagnosticReport.ReportFileName, DiagnosticReport.SettingsFileName, "logs/2026-12-17.log"]);

        Assert.Contains("Absentia 诊断报告", report);
        Assert.Contains("[OK] 版本: v0.7.2", report);
        Assert.Contains("[WARN] 后台服务: 已停止", report);
        Assert.Contains(@"运行日志: C:\logs", report);
        Assert.Contains("- settings-redacted.json", report);
        // 报告里必须写明没带生物特征：用户把包发给别人时这句话就是凭据
        Assert.Contains("templates.bin", report);
        Assert.Contains("pwd.bin", report);
    }
}
