using System.Text.Json;

namespace Absentia.Core;

public sealed class SettingsStore
{
    private static readonly JsonSerializerOptions Json = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        Converters = { new System.Text.Json.Serialization.JsonStringEnumConverter(JsonNamingPolicy.CamelCase) },
    };

    public SettingsStore(string directory)
    {
        Directory = directory;
        Path = System.IO.Path.Combine(directory, "settings.json");
    }

    public string Directory { get; }
    public string Path { get; }

    public Settings Load()
    {
        try
        {
            if (!File.Exists(Path))
                return new Settings();

            var text = File.ReadAllText(Path);
            return JsonSerializer.Deserialize<Settings>(text, Json) ?? new Settings();
        }
        catch
        {
            return new Settings();
        }
    }

    public void Save(Settings settings)
    {
        System.IO.Directory.CreateDirectory(Directory);
        File.WriteAllText(Path, JsonSerializer.Serialize(settings, Json));
    }
}
