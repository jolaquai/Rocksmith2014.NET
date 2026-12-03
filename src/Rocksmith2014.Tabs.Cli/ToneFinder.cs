using System.Reflection;
using System.Text;
using System.Text.Json;
using Microsoft.FSharp.Core;
using Rocksmith2014.Common.Manifest;
using Rocksmith2014.PSARC;

namespace Rocksmith2014.Tabs.Cli;

/// <summary>One instrumental arrangement found in a package.</summary>
internal sealed class ToneSource
{
    public string Package { get; set; }
    public string Artist { get; set; }
    public string Title { get; set; }
    public string Album { get; set; }
    public int Year { get; set; }
    public ArrangementRole Role { get; set; }
    public string ToneKey { get; set; }
}

internal sealed class CachedPackage
{
    public long Size { get; set; }
    public long Written { get; set; }
    public List<ToneSource> Sources { get; set; }
}

internal static class ToneFinder
{
    private static string CacheFile => Path.Combine(Settings.Directory, "dlc-cache.json");

    /// <summary>Reads the song metadata of every package below the directory; unchanged files come from a cache.</summary>
    public static List<ToneSource> Scan(string directory)
    {
        var cache = File.Exists(CacheFile)
            ? JsonSerializer.Deserialize<Dictionary<string, CachedPackage>>(File.ReadAllText(CacheFile), Json.Options)
            : [];
        var files = Directory.GetFiles(directory, "*.psarc", new EnumerationOptions { RecurseSubdirectories = true, IgnoreInaccessible = true });
        var packages = new CachedPackage[files.Length];
        int failed = 0;
        Parallel.For(0, files.Length, i =>
        {
            var info = new FileInfo(files[i]);
            if (cache.TryGetValue(files[i], out var c) && c.Size == info.Length && c.Written == info.LastWriteTimeUtc.Ticks)
            {
                packages[i] = c;
                return;
            }
            try
            {
                packages[i] = new CachedPackage { Size = info.Length, Written = info.LastWriteTimeUtc.Ticks, Sources = ReadAsync(files[i]).GetAwaiter().GetResult().Select(static x => x.Source).ToList() };
            }
            catch (Exception)
            {
                // damaged or foreign archives must not stop the scan
                Interlocked.Increment(ref failed);
            }
        });
        if (failed > 0) Console.WriteLine($"{failed} packages could not be read.");

        for (int i = 0; i < files.Length; i++)
            if (packages[i] != null) cache[files[i]] = packages[i];
        Directory.CreateDirectory(Settings.Directory);
        File.WriteAllText(CacheFile, JsonSerializer.Serialize(cache, Json.Options));
        return packages.Where(static p => p != null).SelectMany(static p => p.Sources).ToList();
    }

    public static async Task<List<(ToneSource Source, Tone Tone)>> ReadAsync(string package)
    {
        var res = new List<(ToneSource, Tone)>();
        var psarc = PSARC.PSARC.OpenFile(package);
        using var _ = (IDisposable)psarc;
        foreach (var name in psarc.Manifest)
        {
            if (!name.EndsWith(".json", StringComparison.Ordinal) || !name.StartsWith("manifests/", StringComparison.Ordinal)) continue;
            using var stream = await psarc.GetEntryStream(name);
            var attr = ManifestModule.getSingletonAttributes(await ManifestModule.fromJsonStream(stream));
            ArrangementRole? role = attr.ArrangementName switch
            {
                "Lead" => ArrangementRole.Lead,
                "Rhythm" => ArrangementRole.Rhythm,
                "Combo" => ArrangementRole.Combo,
                "Bass" => ArrangementRole.Bass,
                _ => null
            };
            if (role == null || attr.Tones == null) continue;
            var dto = attr.Tones.FirstOrDefault(t => t?.GearList?.Amp != null && t.Key == attr.Tone_Base);
            if (dto == null) continue;
            var tone = ToneModule.fromDto(dto);
            if (IsDefault(tone)) continue;
            res.Add((new ToneSource
            {
                Package = package,
                Artist = attr.ArtistName,
                Title = attr.SongName,
                Album = attr.AlbumName,
                Year = attr.SongYear.GetValueOrDefault(),
                Role = role.Value,
                ToneKey = tone.Key
            }, tone));
        }
        return res;
    }

    private static ReadOnlySpan<ArrangementRole> Preference(ArrangementRole role) => role switch
    {
        ArrangementRole.Lead => [ArrangementRole.Lead, ArrangementRole.Combo, ArrangementRole.Rhythm],
        ArrangementRole.Rhythm => [ArrangementRole.Rhythm, ArrangementRole.Combo, ArrangementRole.Lead],
        ArrangementRole.Combo => [ArrangementRole.Combo, ArrangementRole.Lead, ArrangementRole.Rhythm],
        _ => [ArrangementRole.Bass]
    };

    /// <summary>Candidates by the same artist: same album first, then the closest year, then the matching role.</summary>
    public static List<ToneSource> Match(List<ToneSource> sources, SongFile song, ArrangementRole role)
    {
        string artist = Normalize(song.Artist), album = Normalize(song.Album);
        var order = Preference(role).ToArray();
        return sources
            .Where(s => Normalize(s.Artist) == artist && order.Contains(s.Role))
            .OrderBy(s => album.Length > 0 && Normalize(s.Album) == album ? 0 : 1)
            .ThenBy(s => song.Year > 0 && s.Year > 0 ? Math.Abs(s.Year - song.Year) : int.MaxValue)
            .ThenBy(s => Array.IndexOf(order, s.Role))
            .ToList();
    }

    private static string Normalize(string s)
    {
        if (string.IsNullOrEmpty(s)) return string.Empty;
        var sb = new StringBuilder(s.Length);
        foreach (char c in s.Normalize(NormalizationForm.FormD))
            if (char.IsLetterOrDigit(c)) sb.Append(char.ToLowerInvariant(c));
        return sb.ToString();
    }

    private static readonly Lazy<string[]> Defaults = new(static () =>
        Assembly.GetExecutingAssembly().GetManifestResourceNames()
            .Where(static n => n.StartsWith("default_", StringComparison.Ordinal))
            .Select(static n =>
            {
                using var s = Assembly.GetExecutingAssembly().GetManifestResourceStream(n);
                var task = ToneModule.fromJsonStream(s);
                return GearSignature(task.GetAwaiter().GetResult());
            })
            .ToArray());

    public static bool IsDefault(Tone tone) => Defaults.Value.Contains(GearSignature(tone));

    private static string GearSignature(Tone tone)
    {
        var g = tone.GearList;
        var sb = new StringBuilder(512);
        foreach (var p in new[] { g.Amp, g.Cabinet }.Concat(Options(g.PrePedals)).Concat(Options(g.PostPedals)).Concat(Options(g.Racks)))
        {
            sb.Append(p.Key);
            foreach (var knob in p.KnobValues) sb.Append(';').Append(knob.Key).Append('=').Append(knob.Value.ToString("0.##", System.Globalization.CultureInfo.InvariantCulture));
            sb.Append('|');
        }
        return sb.ToString();
    }

    private static IEnumerable<Pedal> Options(FSharpOption<Pedal>[] slots) => slots.Where(static s => s != null).Select(static s => s.Value);

    public static string Describe(Tone tone)
    {
        var g = tone.GearList;
        var pedals = Options(g.PrePedals).Concat(Options(g.PostPedals)).Concat(Options(g.Racks)).Select(static p => p.Key);
        var warning = HasPitchPedal(tone) ? " (ALREADY PITCH SHIFTS: check it suits this tuning)" : "";
        return $"'{tone.Name}': {g.Amp.Key}, {g.Cabinet?.Key}, {string.Join(", ", pedals)}{warning}";
    }

    private static bool HasPitchPedal(Tone tone) =>
        Options(tone.GearList.PrePedals).Concat(Options(tone.GearList.PostPedals)).Concat(Options(tone.GearList.Racks))
            .Any(static p => p.Key.Contains("Pitch", StringComparison.OrdinalIgnoreCase) || p.Key.Contains("Octave", StringComparison.OrdinalIgnoreCase));

    public static bool HasFreePrePedal(Tone tone) => tone.GearList.PrePedals.Any(static p => p == null);

    /// <summary>
    /// Returns the tone for one arrangement, asking the user once and remembering the answer next to the song file.
    /// There is deliberately no default tone fallback; null means none was chosen.
    /// </summary>
    public static async Task<Tone> ChooseAsync(SongFile song, ArrangementRole role, string name, Func<List<ToneSource>> library)
    {
        var saved = Path.Combine(Path.ChangeExtension(song.Path, ".tones"), name + ".json");
        if (File.Exists(saved))
        {
            var tone = await ToneModule.fromJsonFile(saved);
            Validate(tone, song);
            return tone;
        }

        var matches = new List<ToneSource>(8);
        var tones = new List<Tone>(8);
        var seen = new HashSet<string>();
        Console.WriteLine($"\nTone for the {name} arrangement of {song.Artist} - {song.Title}:");
        foreach (var m in Match(library(), song, role))
        {
            if (matches.Count == 8) break;
            var tone = (await ReadAsync(m.Package)).First(x => x.Source.Title == m.Title && x.Source.Role == m.Role && x.Source.ToneKey == m.ToneKey).Tone;
            if (!seen.Add(GearSignature(tone))) continue;
            matches.Add(m);
            tones.Add(tone);
            Console.WriteLine($"  [{tones.Count}] {m.Title} ({m.Album}, {m.Year}), {m.Role} {Describe(tone)}");
        }
        if (matches.Count == 0) Console.WriteLine("  No package by this artist was found.");

        while (true)
        {
            Console.Write(matches.Count > 0 ? "Number to borrow, a path to a .psarc / .tone2014.xml / tone .json, or q: " : "Path to a .psarc / .tone2014.xml / tone .json, or q: ");
            var input = Console.ReadLine()?.Trim().Trim('"');
            if (input is null or "q") return null;
            try
            {
                Tone tone = null;
                if (int.TryParse(input, out int n) && n >= 1 && n <= tones.Count) tone = tones[n - 1];
                else if (input.EndsWith(".psarc", StringComparison.OrdinalIgnoreCase)) tone = await PickFromPackageAsync(input);
                else if (input.EndsWith(".xml", StringComparison.OrdinalIgnoreCase)) tone = ToneModule.fromXmlFile(input);
                else if (input.EndsWith(".json", StringComparison.OrdinalIgnoreCase)) tone = await ToneModule.fromJsonFile(input);
                if (tone == null) continue;
                Validate(tone, song);
                Directory.CreateDirectory(Path.GetDirectoryName(saved));
                await ToneModule.exportJson(saved, tone);
                return tone;
            }
            catch (Exception e) when (e is IOException or InvalidDataException or JsonException)
            {
                Console.WriteLine(e.Message);
            }
        }
    }

    private static async Task<Tone> PickFromPackageAsync(string path)
    {
        var list = await ReadAsync(path);
        if (list.Count == 0) throw new InvalidDataException("The package has no usable (non-default) tones.");
        for (int i = 0; i < list.Count; i++) Console.WriteLine($"  [{i + 1}] {list[i].Source.Title}, {list[i].Source.Role} {Describe(list[i].Tone)}");
        Console.Write("Number: ");
        return int.TryParse(Console.ReadLine(), out int n) && n >= 1 && n <= list.Count ? list[n - 1].Tone : null;
    }

    private static void Validate(Tone tone, SongFile song)
    {
        if (tone.GearList?.Amp == null) throw new InvalidDataException("The tone has no amp.");
        if (IsDefault(tone)) throw new InvalidDataException("That is a default tone.");
        if (song.PitchShiftPackage && !HasFreePrePedal(tone)) throw new InvalidDataException("The pitch shift package needs a free pre-pedal slot and this tone has none.");
    }
}
