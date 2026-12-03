using System.Text.Json;
using System.Text.Json.Serialization;

namespace Rocksmith2014.Tabs.Cli;

internal static class Json
{
    public static readonly JsonSerializerOptions Options = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter() }
    };
}

internal sealed class Settings
{
    public string DlcDirectory { get; set; }
    public string Author { get; set; }
    public string Ffmpeg { get; set; }
    public string WwiseConsole { get; set; }
    public double ScrollSpeed { get; set; } = 1.3;

    public static string Directory => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "Rocksmith2014.Tabs");
    private static string File => Path.Combine(Directory, "settings.json");

    public static Settings Load() =>
        System.IO.File.Exists(File) ? JsonSerializer.Deserialize<Settings>(System.IO.File.ReadAllText(File), Json.Options) : new Settings();

    public void Save()
    {
        System.IO.Directory.CreateDirectory(Directory);
        System.IO.File.WriteAllText(File, JsonSerializer.Serialize(this, Json.Options));
    }
}

internal sealed class ArrangementEntry
{
    public ArrangementRole Role { get; set; }
    /// <summary>Track names or 0-based indices, highest priority first.</summary>
    public string[] Tracks { get; set; }
    public string[] Fill { get; set; }
    public bool KeepSplit { get; set; }
    public int Window { get; set; } = -1;
}

/// <summary>Per-song definition. Paths are relative to the file.</summary>
internal sealed class SongFile
{
    public string Tab { get; set; }
    public string Audio { get; set; }
    public string AlbumArt { get; set; }
    public string Title { get; set; }
    public string Artist { get; set; }
    public string Album { get; set; }
    public int Year { get; set; }
    /// <summary>Time of the first bar in the unpadded audio.</summary>
    public double FirstBar { get; set; }
    public double Padding { get; set; } = 10;
    public double PreviewStart { get; set; } = 30;
    public bool PitchShiftPackage { get; set; }
    public int MaxSlack { get; set; } = 8;
    public List<ArrangementEntry> Arrangements { get; set; }

    [JsonIgnore] public string Path { get; private set; }

    public static SongFile Load(string path)
    {
        var s = JsonSerializer.Deserialize<SongFile>(File.ReadAllText(path), Json.Options)
            ?? throw new InvalidDataException("Empty song file.");
        s.Path = System.IO.Path.GetFullPath(path);
        if (s.Arrangements is not { Count: > 0 }) throw new InvalidDataException("The song file lists no arrangements.");
        if (string.IsNullOrWhiteSpace(s.Artist) || string.IsNullOrWhiteSpace(s.Title)) throw new InvalidDataException("The song file needs a title and an artist.");
        foreach (var (name, value) in new[] { ("tab", s.Tab), ("audio", s.Audio), ("albumArt", s.AlbumArt) })
        {
            if (string.IsNullOrEmpty(value) || !File.Exists(s.Resolve(value))) throw new FileNotFoundException($"The song file's '{name}' is missing or does not exist: {value}");
        }
        return s;
    }

    public string Resolve(string relative) => System.IO.Path.GetFullPath(relative, System.IO.Path.GetDirectoryName(Path));
}
