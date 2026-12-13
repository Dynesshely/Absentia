using System.Text;
using Absentia.Core;

namespace Absentia.Core.Tests;

/// <summary>
/// <see cref="MpkgReader"/>：按实测格式（4 字节未知 + "PKGM" + "0014" + 条目数 + 条目表 + 数据区）解析。
/// 重点不是「能读好包」，而是「坏包一律返回失败、不抛异常」——用户拖进来一个同名文件不能崩设置窗口。
/// </summary>
public class MpkgReaderTests
{
    /// <summary>与实测样本同名的四个条目 + 一段假视频。</summary>
    private static byte[] SampleArchive()
    {
        var video = new byte[64];
        for (var i = 0; i < video.Length; i++)
            video[i] = (byte)i;

        return TestMpkg.Build(
            new TestMpkg.Entry("preview.jpg", Encoding.ASCII.GetBytes("preview-bytes")),
            new TestMpkg.Entry("project.json", TestMpkg.Utf8("""{ "title": "星空" }""")),
            new TestMpkg.Entry("scene.json", TestMpkg.Utf8("""{ "version": 1 }""")),
            new TestMpkg.Entry("wallpaper.mp4", video));
    }

    private static MpkgReadResult Parse(byte[] bytes) => MpkgReader.Parse(new MemoryStream(bytes), "sample.mpkg");

    private static MpkgArchive OpenSample(byte[] bytes)
    {
        var result = Parse(bytes);
        Assert.True(result.Success, result.Error);
        Assert.NotNull(result.Archive);
        return result.Archive!;
    }

    /// <summary>
    /// 落盘后真的打开一遍：<see cref="MpkgArchive.ReadEntryBytes"/> / <see cref="MpkgArchive.Extract"/>
    /// 是按 <see cref="MpkgArchive.Path"/> 重新读文件的，只喂 <see cref="MemoryStream"/> 拿不到数据。
    /// </summary>
    private static MpkgArchive OpenOnDisk(TempFolder temp, byte[] bytes)
    {
        var path = temp.File("sample.mpkg");
        File.WriteAllBytes(path, bytes);

        var result = MpkgReader.Open(path);
        Assert.True(result.Success, result.Error);
        return result.Archive!;
    }

    /// <summary>
    /// 同步收集进度的 <see cref="IProgress{T}"/>。不用 <see cref="Progress{T}"/>：它会经
    /// SynchronizationContext / 线程池异步回调，断言可能在回调之前就跑了（测试会偶发失败）。
    /// </summary>
    private sealed class RecordingProgress : IProgress<double>
    {
        public List<double> Values { get; } = [];

        public void Report(double value) => Values.Add(value);
    }

    // ---------------- 正常解析 ----------------

    [Fact]
    public void Lists_all_entries_in_table_order_with_offsets_and_sizes()
    {
        var archive = OpenSample(SampleArchive());

        Assert.Equal("0014", archive.Version);
        Assert.Equal(new[] { "preview.jpg", "project.json", "scene.json", "wallpaper.mp4" },
            archive.Entries.Select(entry => entry.Name));

        Assert.Equal(13, archive.Entries[0].Size);
        Assert.Equal(0, archive.Entries[0].Offset);

        // 每个条目紧挨着上一个：偏移 = 前面所有条目大小之和
        long expected = 0;
        foreach (var entry in archive.Entries)
        {
            Assert.Equal(expected, entry.Offset);
            expected += entry.Size;
        }

        Assert.Equal(64, archive.Entries[3].Size);
    }

    [Fact]
    public void Data_area_starts_right_after_the_entry_table()
    {
        // 实测样本：entry table 之后数据区从 110 开始。用同名条目重算一遍，验证偏移语义一致。
        var archive = OpenSample(SampleArchive());

        // 16 字节固定头 + Σ(4 + 名称长度 + 8)
        var expected = 16
            + (4 + Encoding.UTF8.GetByteCount("preview.jpg") + 8)
            + (4 + Encoding.UTF8.GetByteCount("project.json") + 8)
            + (4 + Encoding.UTF8.GetByteCount("scene.json") + 8)
            + (4 + Encoding.UTF8.GetByteCount("wallpaper.mp4") + 8);

        Assert.Equal(110, expected);
        Assert.Equal(expected, archive.DataOffset);
    }

    [Fact]
    public void List_exposes_every_entry_with_name_offset_and_size()
    {
        var archive = OpenSample(SampleArchive());

        var listed = archive.List();

        Assert.Equal(4, listed.Count);
        Assert.Equal(archive.Entries, listed);
        Assert.All(listed, entry =>
        {
            Assert.False(string.IsNullOrWhiteSpace(entry.Name));
            Assert.True(entry.Size > 0);
            Assert.Equal(entry.Offset + entry.Size, entry.End);
        });
    }

    [Fact]
    public void Finds_entries_case_insensitively()
    {
        var archive = OpenSample(SampleArchive());

        Assert.NotNull(archive.Find("WALLPAPER.MP4"));
        Assert.NotNull(archive.Find("Project.json"));
        Assert.Null(archive.Find("missing.bin"));
        Assert.Null(archive.Find(""));
        Assert.Null(archive.Find(null));
    }

    [Fact]
    public void Reads_a_small_entry_into_memory()
    {
        using var temp = new TempFolder("absentia-mpkg-entry-bytes");
        var archive = OpenOnDisk(temp, SampleArchive());

        var bytes = archive.ReadEntryBytes("project.json");
        Assert.NotNull(bytes);
        Assert.Equal("""{ "title": "星空" }""", Encoding.UTF8.GetString(bytes!));
    }

    [Fact]
    public void ReadEntryBytes_returns_null_when_over_the_limit_or_missing()
    {
        using var temp = new TempFolder("absentia-mpkg-entry-limit");
        var archive = OpenOnDisk(temp, SampleArchive());

        Assert.Null(archive.ReadEntryBytes("wallpaper.mp4", maxBytes: 8));
        Assert.Null(archive.ReadEntryBytes("nope.json"));
    }

    [Fact]
    public void Extracts_an_entry_to_disk_byte_exactly()
    {
        using var temp = new TempFolder("absentia-mpkg-extract");
        var archive = OpenOnDisk(temp, SampleArchive());
        var destination = temp.File("wallpaper.mp4");

        var result = archive.Extract("wallpaper.mp4", destination);

        Assert.True(result.Success, result.Error);
        Assert.True(File.Exists(destination));
        Assert.False(File.Exists(destination + ".part"));

        var expected = new byte[64];
        for (var i = 0; i < expected.Length; i++)
            expected[i] = (byte)i;
        Assert.Equal(expected, File.ReadAllBytes(destination));
    }

    [Fact]
    public void Extract_reports_progress_up_to_one()
    {
        using var temp = new TempFolder("absentia-mpkg-progress");
        var archive = OpenOnDisk(temp, SampleArchive());
        var progress = new RecordingProgress();

        var result = archive.Extract("wallpaper.mp4", temp.File("wallpaper.mp4"), progress);

        Assert.True(result.Success, result.Error);
        Assert.NotEmpty(progress.Values);
        Assert.Equal(1.0, progress.Values[^1], 3);
    }

    [Fact]
    public void Extract_fails_for_an_entry_that_is_not_there()
    {
        using var temp = new TempFolder("absentia-mpkg-missing-entry");
        var archive = OpenOnDisk(temp, SampleArchive());

        var result = archive.Extract("wallpaper.mp4", temp.File("x.mp4"));
        Assert.True(result.Success, result.Error);

        var missing = archive.Extract("nope.mp4", temp.File("y.mp4"));
        Assert.False(missing.Success);
        Assert.Contains("nope.mp4", missing.Error);
    }

    [Fact]
    public void Open_reads_a_real_file()
    {
        using var temp = new TempFolder("absentia-mpkg-open");
        var path = temp.File("3258032485.mpkg");
        File.WriteAllBytes(path, SampleArchive());

        var result = MpkgReader.Open(path);

        Assert.True(result.Success, result.Error);
        Assert.Equal(4, result.Archive!.Entries.Count);
        Assert.Equal(Path.GetFullPath(path), result.Archive.Path);
    }

    // ---------------- 坏文件：一律失败，不抛异常 ----------------

    [Fact]
    public void Missing_file_returns_failure()
    {
        using var temp = new TempFolder("absentia-mpkg-missing");
        var result = MpkgReader.Open(temp.File("nope.mpkg"));

        Assert.False(result.Success);
        Assert.Null(result.Archive);
        Assert.Contains("找不到", result.Error);
    }

    [Fact]
    public void Empty_or_trivial_file_returns_failure()
    {
        Assert.False(Parse([]).Success);

        var tiny = new byte[8];
        var result = Parse(tiny);
        Assert.False(result.Success);
        Assert.Contains("太小", result.Error);
    }

    [Fact]
    public void Wrong_magic_returns_failure()
    {
        var bytes = TestMpkg.Patch(SampleArchive(), 4, (byte)'X');
        var result = Parse(bytes);

        Assert.False(result.Success);
        Assert.Contains("PKGM", result.Error);
    }

    [Fact]
    public void Unknown_version_returns_failure()
    {
        var bytes = TestMpkg.Build("0099", new TestMpkg.Entry("wallpaper.mp4", new byte[4]));
        var result = Parse(bytes);

        Assert.False(result.Success);
        Assert.Contains("0099", result.Error);
        Assert.Contains("版本", result.Error);
    }

    [Fact]
    public void Absurd_entry_count_returns_failure()
    {
        var bytes = TestMpkg.WithEntryCount(SampleArchive(), 999_999);
        var result = Parse(bytes);

        Assert.False(result.Success);
        Assert.Contains("条目数", result.Error);
    }

    [Fact]
    public void Truncated_entry_table_returns_failure()
    {
        var bytes = SampleArchive();
        var cut = bytes[..(16 + 6)];   // 头完整，第一条名称长度都读不全

        var result = Parse(cut);
        Assert.False(result.Success);
        Assert.Contains("截断", result.Error);
    }

    [Fact]
    public void Truncated_data_area_returns_failure()
    {
        var bytes = SampleArchive();
        var cut = bytes[..^10];   // 丢掉最后 10 字节数据

        var result = Parse(cut);
        Assert.False(result.Success);
        Assert.Contains("截断", result.Error);
        Assert.Contains("wallpaper.mp4", result.Error);
    }

    [Fact]
    public void Truncated_data_area_does_not_leave_a_part_file()
    {
        using var temp = new TempFolder("absentia-mpkg-truncated");
        var path = temp.File("cut.mpkg");
        var bytes = SampleArchive();
        File.WriteAllBytes(path, bytes[..^10]);

        MpkgArchive archive;
        var opened = MpkgReader.Open(path);
        if (opened.Success)
        {
            // 条目表还能读（只是数据不够）时也应该在解包阶段失败
            archive = opened.Archive!;
        }
        else
        {
            // 解析阶段就报错了也算正确路径
            Assert.Contains("截断", opened.Error);
            return;
        }

        var destination = temp.File("wallpaper.mp4");
        var result = archive.Extract("wallpaper.mp4", destination);

        Assert.False(result.Success);
        Assert.False(File.Exists(destination));
        Assert.False(File.Exists(destination + ".part"));
    }

    [Fact]
    public void Zero_length_name_returns_failure()
    {
        var tail = new byte[8];   // 名称长度 0 + 偏移 0 + 大小 0 的前半
        var bytes = TestMpkg.Raw("PKGM", "0014", 1, tail);
        var result = Parse(bytes);

        Assert.False(result.Success);
        Assert.Contains("名称长度", result.Error);
    }

    [Fact]
    public void Invalid_utf8_name_returns_failure()
    {
        using var stream = new MemoryStream();
        stream.Write(TestMpkg.UnknownPrefix);
        stream.Write(Encoding.ASCII.GetBytes("PKGM"));
        stream.Write(Encoding.ASCII.GetBytes("0014"));
        stream.Write(stackalloc byte[] { 1, 0, 0, 0 });       // 条目数 1
        stream.Write(stackalloc byte[] { 2, 0, 0, 0 });       // 名称长度 2
        stream.Write(stackalloc byte[] { 0xFF, 0xFF });       // 非法 UTF-8
        stream.Write(new byte[8]);                             // 偏移 / 大小

        var result = MpkgReader.Parse(stream, "bad-name.mpkg");

        Assert.False(result.Success);
        Assert.Contains("UTF-8", result.Error);
    }

    [Fact]
    public void Zero_entries_is_a_valid_but_empty_archive()
    {
        var bytes = TestMpkg.Build();
        var result = Parse(bytes);

        Assert.True(result.Success, result.Error);
        Assert.Empty(result.Archive!.Entries);
        Assert.Null(result.Archive.Find("wallpaper.mp4"));
    }

    [Fact]
    public void Parsing_never_throws_for_random_bytes()
    {
        var random = new Random(20261213);

        for (var attempt = 0; attempt < 40; attempt++)
        {
            var bytes = new byte[random.Next(0, 512)];
            random.NextBytes(bytes);

            var result = MpkgReader.Parse(new MemoryStream(bytes), "random.mpkg");
            Assert.False(result.Success);
        }
    }
}
