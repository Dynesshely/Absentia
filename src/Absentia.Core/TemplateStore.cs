using System.Security.Cryptography;
using System.Text.Json;

namespace Absentia.Core;

/// <summary>人脸模板持久化：DPAPI（CurrentUser）加密，只存特征向量，不存照片。</summary>
public sealed class TemplateStore
{
    private static readonly JsonSerializerOptions Json = new() { WriteIndented = false };

    public TemplateStore(string directory)
    {
        Directory = directory;
        Path = System.IO.Path.Combine(directory, "templates.bin");
    }

    public string Directory { get; }
    public string Path { get; }

    public FaceTemplate? Load()
    {
        try
        {
            if (!File.Exists(Path))
                return null;

            var protectedBytes = File.ReadAllBytes(Path);
            var plain = ProtectedData.Unprotect(protectedBytes, null, DataProtectionScope.CurrentUser);
            return JsonSerializer.Deserialize<FaceTemplate>(plain, Json);
        }
        catch
        {
            return null;
        }
    }

    public void Save(FaceTemplate template)
    {
        System.IO.Directory.CreateDirectory(Directory);
        var plain = JsonSerializer.SerializeToUtf8Bytes(template, Json);
        var protectedBytes = ProtectedData.Protect(plain, null, DataProtectionScope.CurrentUser);
        File.WriteAllBytes(Path, protectedBytes);
    }

    public void Clear()
    {
        if (File.Exists(Path))
            File.Delete(Path);
    }
}
