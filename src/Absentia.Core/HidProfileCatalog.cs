using System.IO;
using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;
using System.Text.Json;

using Absentia.Core.Localization;

namespace Absentia.Core;

/// <summary>
/// HIDMaestro 目录里的一条 profile 元数据（只保留设置页需要的最小字段）。
/// </summary>
public sealed record HidProfileInfo(string Id, string Name, string Vendor, string Type)
{
    /// <summary>下拉框显示名：名称 · 厂商（id）。</summary>
    public string DisplayName => string.IsNullOrEmpty(Name) ? Id : CoreLoc.Format("hid.displayNameFormat", "{0} · {1}（{2}）", Name, Vendor, Id);
}

/// <summary>
/// 直接读取 <c>HIDMaestro.Core.dll</c> 内嵌的 <c>profiles/&lt;vendor&gt;/&lt;name&gt;.json</c> 原始资源，
/// 不做 HIDMaestro 的 profile 解析（不加载 344 个 profile，也不加载 HIDMaestro 程序集本身）。
///
/// <para>
/// 用途一：设置页列出可选的虚拟 HID 鼠标（52 个 mouse 类 profile），只读元数据，几十毫秒量级。
/// 用途二：把用户选中的那一个按<b>原始字节</b>导出到 <c>%ProgramData%\Absentia\hid-profiles</c>，
/// 供 HidPoke 用 <c>HMContext.LoadProfilesFromDirectory</c> 只加载这一个，避开
/// <c>LoadDefaultProfiles</c> 解析全部 344 个 profile 的启动开销。
/// </para>
///
/// <para>
/// 这里是 PEReader 读 manifest 资源，而不是 <c>Assembly.LoadFrom</c>：后者会把 4.8 MB 的
/// 程序集真正加载进 WPF 进程（并跑它的模块初始化），而我们只需要那几百 KB 的 JSON 字节。
/// 因此导出的是厂商原文件，字节级一致，<c>LoadProfilesFromDirectory</c> 能原样加载。
/// </para>
/// </summary>
public static class HidProfileCatalog
{
    /// <summary>默认的虚拟鼠标 profile id（设置页默认选中）。</summary>
    public const string DefaultMouseProfileId = "logitech-g502-hero";

    public const string LibraryFileName = "HIDMaestro.Core.dll";

    /// <summary>profile 的 <c>type</c> 字段值：鼠标。</summary>
    public const string MouseType = "mouse";

    /// <summary>可用环境变量指定 HIDMaestro.Core.dll 位置（排查/测试用）。</summary>
    public const string LibraryPathEnv = "ABSENTIA_HID_LIBRARY";

    private const string ResourcePrefix = "HIDMaestro.Profiles.";

    /// <summary>导出目录：<c>%ProgramData%\Absentia\hid-profiles</c>（与 Absentia 其它机器级数据同处）。</summary>
    public static string ProfilesDirectory => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData),
        "Absentia",
        "hid-profiles");

    /// <summary>
    /// 找 <c>HIDMaestro.Core.dll</c>。顺序：显式给入的路径 → 环境变量 → 应用目录 →
    /// 安装后的 <c>%ProgramFiles%\Absentia\cp</c> / <c>%ProgramData%\Absentia\cp</c> →
    /// 从应用目录逐级向上找仓库里的 <c>cp/third_party/hidmaestro</c>（开发期直接跑用）。
    /// </summary>
    public static string? FindLibrary(params string[] extraPaths)
    {
        var candidates = new List<string>();

        foreach (var p in extraPaths)
        {
            if (!string.IsNullOrWhiteSpace(p))
                candidates.Add(p);
        }

        var fromEnv = Environment.GetEnvironmentVariable(LibraryPathEnv);
        if (!string.IsNullOrWhiteSpace(fromEnv))
            candidates.Add(fromEnv);

        var baseDir = AppContext.BaseDirectory;
        var programFiles = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
        var commonData = Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData);

        candidates.Add(Path.Combine(baseDir, LibraryFileName));
        candidates.Add(Path.Combine(programFiles, "Absentia", "cp", LibraryFileName));
        candidates.Add(Path.Combine(commonData, "Absentia", "cp", LibraryFileName));
        candidates.Add(Path.Combine(commonData, "Absentia", LibraryFileName));

        // 开发期：artifacts\publish、artifacts\cp-test、src\...\bin\Release 都能向上摸到仓库根
        try
        {
            var dir = new DirectoryInfo(baseDir);
            for (var i = 0; i < 8 && dir is not null; i++, dir = dir.Parent)
            {
                candidates.Add(Path.Combine(dir.FullName, "cp", "third_party", "hidmaestro", LibraryFileName));
                candidates.Add(Path.Combine(dir.FullName, "third_party", "hidmaestro", LibraryFileName));
                candidates.Add(Path.Combine(dir.FullName, "cp-test", LibraryFileName));
                candidates.Add(Path.Combine(dir.FullName, LibraryFileName));
            }
        }
        catch
        {
            // 目录遍历失败按找不到处理
        }

        foreach (var candidate in candidates)
        {
            try
            {
                if (File.Exists(candidate))
                    return Path.GetFullPath(candidate);
            }
            catch
            {
                // 非法路径忽略
            }
        }

        return null;
    }

    /// <summary>
    /// 列出内嵌 profile。 <paramref name="type"/> 非空时按 <c>type</c> 字段过滤（如 <c>mouse</c>）。
    /// 读不到库文件或资源时抛异常，由调用方决定怎么提示。
    /// </summary>
    public static IReadOnlyList<HidProfileInfo> List(string libraryPath, string? type = null)
    {
        var result = new List<HidProfileInfo>();
        foreach (var (_, bytes) in ReadProfileResources(libraryPath))
        {
            var info = ParseInfo(bytes);
            if (info is null)
                continue;

            if (type is not null && !string.Equals(info.Type, type, StringComparison.OrdinalIgnoreCase))
                continue;

            result.Add(info);
        }

        result.Sort(static (a, b) =>
        {
            var byName = string.Compare(a.Name, b.Name, StringComparison.OrdinalIgnoreCase);
            return byName != 0 ? byName : string.CompareOrdinal(a.Id, b.Id);
        });

        return result;
    }

    /// <summary>只列鼠标类 profile（虚拟 HID 鼠标的可选项）。</summary>
    public static IReadOnlyList<HidProfileInfo> ListMice(string libraryPath) => List(libraryPath, MouseType);

    /// <summary>
    /// 把 <paramref name="profileId"/> 对应的原始 JSON 写到导出目录。
    /// 目录里其它 <c>*.json</c> 会被清掉，保证 HidPoke 只加载用户选中的那一个。
    /// </summary>
    /// <param name="libraryPath">HIDMaestro.Core.dll 路径。</param>
    /// <param name="profileId">profile id（如 <c>logitech-g502-hero</c>）。</param>
    /// <param name="destinationDirectory">目标目录，null 用 <see cref="ProfilesDirectory"/>。</param>
    /// <param name="writtenPath">写入的完整路径。</param>
    /// <param name="error">失败原因。</param>
    public static bool TryExport(
        string libraryPath,
        string profileId,
        string? destinationDirectory,
        out string writtenPath,
        out string error)
    {
        writtenPath = string.Empty;
        error = string.Empty;

        if (string.IsNullOrWhiteSpace(profileId))
        {
            error = CoreLoc.Get("hid.error.emptyProfileId", "profile id 为空");
            return false;
        }

        byte[]? payload = null;
        foreach (var (_, bytes) in ReadProfileResources(libraryPath))
        {
            var info = ParseInfo(bytes);
            if (info is not null && string.Equals(info.Id, profileId, StringComparison.Ordinal))
            {
                payload = bytes;
                break;
            }
        }

        if (payload is null)
        {
            error = CoreLoc.Format("hid.error.notFoundFormat", "HIDMaestro 目录里没有 id 为 {0} 的 profile", profileId);
            return false;
        }

        var dir = string.IsNullOrWhiteSpace(destinationDirectory) ? ProfilesDirectory : destinationDirectory;
        try
        {
            Directory.CreateDirectory(dir);

            // 清掉上一次选择留下的 JSON，避免 HidPoke 加载到多个 profile
            foreach (var stale in Directory.EnumerateFiles(dir, "*.json"))
            {
                if (!string.Equals(Path.GetFileNameWithoutExtension(stale), profileId, StringComparison.Ordinal))
                {
                    try
                    {
                        File.Delete(stale);
                    }
                    catch
                    {
                        // 删不掉不影响新 profile 写入
                    }
                }
            }

            var target = Path.Combine(dir, profileId + ".json");
            var temp = target + ".tmp";
            File.WriteAllBytes(temp, payload);
            File.Move(temp, target, overwrite: true);
            writtenPath = target;
            return true;
        }
        catch (Exception ex)
        {
            error = ex.Message;
            return false;
        }
    }

    /// <summary>导出目录里现在有哪些 profile 文件（HidPoke 会全部加载）。</summary>
    public static IReadOnlyList<string> ListExported(string? directory = null)
    {
        var dir = string.IsNullOrWhiteSpace(directory) ? ProfilesDirectory : directory;
        try
        {
            if (!Directory.Exists(dir))
                return [];

            var files = Directory.GetFiles(dir, "*.json");
            Array.Sort(files, StringComparer.OrdinalIgnoreCase);
            return files;
        }
        catch
        {
            return [];
        }
    }

    private static HidProfileInfo? ParseInfo(ReadOnlySpan<byte> json)
    {
        try
        {
            using var doc = JsonDocument.Parse(json.ToArray());
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
                return null;

            var id = ReadString(root, "id");
            if (string.IsNullOrWhiteSpace(id))
                return null;

            return new HidProfileInfo(
                id,
                ReadString(root, "name") ?? id,
                ReadString(root, "vendor") ?? string.Empty,
                ReadString(root, "type") ?? string.Empty);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static string? ReadString(JsonElement obj, string name)
        => obj.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;

    /// <summary>
    /// 逐个读出内嵌的 <c>HIDMaestro.Profiles.*</c> 资源（MIT 许可的厂商原文件）。
    /// 资源块在 PE 里是「4 字节长度 + 内容」，长度由 <see cref="ManifestResource.Offset"/> 指向。
    /// </summary>
    private static IEnumerable<(string Name, byte[] Bytes)> ReadProfileResources(string libraryPath)
    {
        if (string.IsNullOrWhiteSpace(libraryPath) || !File.Exists(libraryPath))
            throw new FileNotFoundException($"找不到 {LibraryFileName}", libraryPath);

        using var stream = File.OpenRead(libraryPath);
        using var pe = new PEReader(stream);
        var metadata = pe.GetMetadataReader();

        var corHeader = pe.PEHeaders.CorHeader
            ?? throw new BadImageFormatException($"{libraryPath} 不是 .NET 程序集");
        var resourcesRva = corHeader.ResourcesDirectory.RelativeVirtualAddress;
        if (resourcesRva == 0)
            yield break;

        foreach (var handle in metadata.ManifestResources)
        {
            var resource = metadata.GetManifestResource(handle);
            if (!resource.Implementation.IsNil)
                continue;

            var name = metadata.GetString(resource.Name);
            if (!name.StartsWith(ResourcePrefix, StringComparison.Ordinal))
                continue;

            var block = pe.GetSectionData(resourcesRva + (int)resource.Offset);
            var reader = block.GetReader();
            if (reader.RemainingBytes < 4)
                continue;

            var length = reader.ReadInt32();
            if (length <= 0 || length > reader.RemainingBytes)
                continue;

            yield return (name, reader.ReadBytes(length));
        }
    }
}
