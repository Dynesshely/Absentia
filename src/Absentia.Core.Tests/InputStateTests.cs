using Absentia.Core;

namespace Absentia.Core.Tests;

/// <summary>
/// 输入法状态记录 / 恢复的纯逻辑测试：HKL ↔ KLID 转换、布局匹配降级、快照序列化往返。
/// 真实的输入法状态依赖桌面会话，无法在单测里稳定复现，那部分靠手动验证（见 docs）。
/// </summary>
public class InputStateTests
{
    // ---- HKL ↔ KLID ----

    [Theory]
    [InlineData(0x08040804L, "08040804")] // 简体中文（IME 布局）
    [InlineData(0x04090409L, "04090409")] // 英文（美国）
    [InlineData(0xE0200804L, "E0200804")] // 微软拼音一类 IME
    [InlineData(0x00000411L, "00000411")] // 日语
    public void Hkl_and_klid_roundtrip(long hkl, string expected)
    {
        var klid = KlidCodec.FromHkl(hkl);

        Assert.Equal(expected, klid);
        Assert.Equal(KlidCodec.KlidLength, klid.Length);
        Assert.True(KlidCodec.TryToHkl(klid, out var back));
        Assert.Equal(hkl, back);
    }

    [Fact]
    public void IntPtr_overload_matches_long_overload()
    {
        var hkl = 0x08040804L;
        Assert.Equal(KlidCodec.FromHkl(hkl), KlidCodec.FromHkl(new IntPtr(hkl)));
    }

    [Theory]
    [InlineData("8040804", 0x08040804L)]   // 少写前导 0
    [InlineData("0x08040804", 0x08040804L)] // 带 0x 前缀
    [InlineData("  e0200804  ", 0xE0200804L)]
    [InlineData("0804", 0x00000804L)]
    public void Klid_parsing_is_lenient(string text, long expected)
    {
        Assert.True(KlidCodec.TryToHkl(text, out var hkl));
        Assert.Equal(expected, hkl);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("xyz12345")]   // 非十六进制字符
    [InlineData("123456789")]  // 超过 8 位
    [InlineData("1234_5678")]  // 分隔符
    public void Klid_parsing_rejects_garbage(string? text)
    {
        Assert.False(KlidCodec.TryToHkl(text, out var hkl));
        Assert.Equal(0, hkl);
    }

    [Fact]
    public void Language_id_is_the_low_word()
    {
        Assert.Equal(0x0804, KlidCodec.LanguageId(0x08040804L));
        Assert.Equal(0x0409, KlidCodec.LanguageId(0x04090409L));
        Assert.Equal(0x0411, KlidCodec.LanguageId(0x00000411L));

        Assert.Equal("00000804", KlidCodec.LanguageKlid(0x08040804L));
    }

    [Fact]
    public void Load_candidates_try_full_value_then_normalized_language()
    {
        // 实测：真机 HKL 0x08040804 的 GetKeyboardLayoutName 归一成 00000804，
        // 所以两种形式都要试，且完整值优先
        Assert.Equal(new[] { "08040804", "00000804" }, KlidCodec.LoadCandidates(0x08040804L));

        // 归一形式本身就没有第二候选（去重）
        Assert.Equal(new[] { "00000409" }, KlidCodec.LoadCandidates(0x00000409L));
    }

    // ---- 布局匹配 / 降级 ----

    [Fact]
    public void Matcher_classifies_exact_language_and_missing()
    {
        var installed = new long[] { 0x04090409L, 0x00000804L, 0x00000411L };

        // 记录值本身还在
        Assert.Equal(LayoutMatch.Exact, KeyboardLayoutMatcher.Classify(0x04090409L, installed));

        // 记录值被卸载，但同语言（0x0804）的归一布局还在
        Assert.Equal(LayoutMatch.ByLanguage, KeyboardLayoutMatcher.Classify(0x08040804L, installed));

        // 语言也不在了
        Assert.Equal(LayoutMatch.Missing, KeyboardLayoutMatcher.Classify(0x04190419L, installed));

        // 没记录到任何 HKL
        Assert.Equal(LayoutMatch.None, KeyboardLayoutMatcher.Classify(0, installed));
    }

    [Fact]
    public void Matcher_resolves_restore_target()
    {
        var installed = new long[] { 0x04090409L, 0x00000804L };

        var exact = KeyboardLayoutMatcher.Resolve(0x04090409L, installed);
        Assert.Equal(0x04090409L, exact.Hkl);
        Assert.Equal(LayoutMatch.Exact, exact.Match);

        // 降级到已安装的同语言布局，而不是硬塞一个不存在的 HKL
        var byLanguage = KeyboardLayoutMatcher.Resolve(0x08040804L, installed);
        Assert.Equal(0x00000804L, byLanguage.Hkl);
        Assert.Equal(LayoutMatch.ByLanguage, byLanguage.Match);

        // 缺失时仍返回记录值，由调用方 LoadKeyboardLayout 重新加载
        var missing = KeyboardLayoutMatcher.Resolve(0x04190419L, installed);
        Assert.Equal(0x04190419L, missing.Hkl);
        Assert.Equal(LayoutMatch.Missing, missing.Match);

        Assert.Equal(0, KeyboardLayoutMatcher.Resolve(0, installed).Hkl);
    }

    [Fact]
    public void Matcher_uses_first_installed_layout_of_the_same_language()
    {
        var installed = new long[] { 0x00000804L, 0xE0200804L };

        var target = KeyboardLayoutMatcher.Resolve(0x08040804L, installed);
        Assert.Equal(0x00000804L, target.Hkl);
    }

    // ---- 快照模型 ----

    [Fact]
    public void Preferred_hkl_falls_back_from_foreground_to_thread()
    {
        var snapshot = new InputStateSnapshot { ThreadHkl = 0x04090409L, ThreadKlid = "04090409" };
        Assert.True(snapshot.HasAnyLayout);
        Assert.Equal(0x04090409L, snapshot.PreferredHkl);

        snapshot.ForegroundHkl = 0x08040804L;
        Assert.Equal(0x08040804L, snapshot.PreferredHkl);

        Assert.False(new InputStateSnapshot().HasAnyLayout);
    }

    // ---- 持久化 ----

    [Fact]
    public void Store_roundtrip_preserves_every_field()
    {
        var dir = Path.Combine(Path.GetTempPath(), "absentia-inputstate-" + Guid.NewGuid().ToString("N"));

        try
        {
            var store = new InputStateStore(dir);
            Assert.Equal(Path.Combine(dir, InputStateStore.FileName), store.Path);

            var original = new InputStateSnapshot
            {
                Reason = "系统锁屏事件",
                ForegroundHkl = 0x08040804L,
                ForegroundKlid = "08040804",
                ThreadHkl = 0x04090409L,
                ThreadKlid = "04090409",
                ImeOpen = true,
                ImeContextAvailable = true,
                InstalledKlids = { "08040804", "04090409", "00000411" },
                ForegroundProcessId = 4321,
                ForegroundProcessName = "notepad",
                CapturedAtUtc = new DateTime(2026, 12, 12, 4, 47, 34, DateTimeKind.Utc),
            };

            // 目录不存在时 Save 要自己建
            store.Save(original);
            Assert.True(File.Exists(store.Path));

            var restored = store.Load();
            Assert.NotNull(restored);

            Assert.Equal(original.Reason, restored!.Reason);
            Assert.Equal(original.ForegroundHkl, restored.ForegroundHkl);
            Assert.Equal(original.ForegroundKlid, restored.ForegroundKlid);
            Assert.Equal(original.ThreadHkl, restored.ThreadHkl);
            Assert.Equal(original.ThreadKlid, restored.ThreadKlid);
            Assert.Equal(original.ImeOpen, restored.ImeOpen);
            Assert.Equal(original.ImeContextAvailable, restored.ImeContextAvailable);
            Assert.True(original.InstalledKlids.SequenceEqual(restored.InstalledKlids));
            Assert.Equal(original.ForegroundProcessId, restored.ForegroundProcessId);
            Assert.Equal(original.ForegroundProcessName, restored.ForegroundProcessName);
            Assert.Equal(original.CapturedAtUtc, restored.CapturedAtUtc);

            // 落盘用 camelCase，和 settings.json 的风格一致
            var text = File.ReadAllText(store.Path);
            Assert.Contains("\"foregroundKlid\": \"08040804\"", text);
            Assert.Contains("\"imeOpen\": true", text);
        }
        finally
        {
            if (Directory.Exists(dir))
                Directory.Delete(dir, true);
        }
    }

    [Fact]
    public void Store_returns_null_when_file_is_missing_blank_or_corrupt()
    {
        var dir = Path.Combine(Path.GetTempPath(), "absentia-inputstate-" + Guid.NewGuid().ToString("N"));

        try
        {
            var store = new InputStateStore(dir);

            // 文件不存在
            Assert.Null(store.Load());

            // 空文件
            Directory.CreateDirectory(dir);
            File.WriteAllText(store.Path, "   ");
            Assert.Null(store.Load());

            // 坏 JSON：不能抛，恢复流程要能安静跳过
            File.WriteAllText(store.Path, "{ this is not json");
            Assert.Null(store.Load());

            // JSON 有效但缺列表字段（老版本 / 手改文件）
            File.WriteAllText(store.Path, "{\"foregroundHkl\": 134481924}");
            var partial = store.Load();
            Assert.NotNull(partial);
            Assert.Equal(0x08040804L, partial!.ForegroundHkl);
            Assert.NotNull(partial.InstalledKlids);
            Assert.Empty(partial.InstalledKlids);
        }
        finally
        {
            if (Directory.Exists(dir))
                Directory.Delete(dir, true);
        }
    }

    [Fact]
    public void Snapshot_survives_a_second_store_instance()
    {
        // 模拟「锁屏期间 Absentia 重启」：进程内快照没了，靠磁盘那份恢复
        var dir = Path.Combine(Path.GetTempPath(), "absentia-inputstate-" + Guid.NewGuid().ToString("N"));

        try
        {
            var first = new InputStateStore(dir);
            first.Save(new InputStateSnapshot { ForegroundHkl = 0xE0200804L, ForegroundKlid = "E0200804", ImeOpen = true });

            var second = new InputStateStore(dir);
            var loaded = second.Load();

            Assert.NotNull(loaded);
            Assert.Equal(0xE0200804L, loaded!.PreferredHkl);
            Assert.True(loaded.ImeOpen);
            Assert.Equal("E0200804", KlidCodec.LoadCandidates(loaded.PreferredHkl)[0]);
            Assert.Equal("00000804", KlidCodec.LoadCandidates(loaded.PreferredHkl)[1]);
        }
        finally
        {
            if (Directory.Exists(dir))
                Directory.Delete(dir, true);
        }
    }
}
