using System.Diagnostics;
using Microsoft.FSharp.Collections;
using Microsoft.FSharp.Control;
using Microsoft.FSharp.Core;
using Rocksmith2014.Audio;
using Rocksmith2014.Common;
using Rocksmith2014.Common.Manifest;
using Rocksmith2014.DLCProject;

namespace Rocksmith2014.Tabs.Cli;

internal static class PackageMaker
{
    private sealed record Built(string Name, ArrangementRole Role, string XmlPath, short[] Tuning, int PitchShift, Tone Tone, ArrangementSpec Spec);

    public static async Task<int> BuildAsync(SongFile song, Settings settings, string outDir)
    {
        Directory.CreateDirectory(outDir);
        var tab = song.Resolve(song.Tab);
        var score = tab.EndsWith(".gp5", StringComparison.OrdinalIgnoreCase) ? Gp5Reader.ReadFile(tab) : GpifReader.ReadFile(tab);
        foreach (var w in score.Warnings) Console.WriteLine("! " + w);

        // specs are validated before anything slow or interactive happens
        var specs = ToSpecs(score, song);

        List<ToneSource> sources = null;
        List<ToneSource> Library()
        {
            if (sources != null) return sources;
            if (string.IsNullOrEmpty(settings.DlcDirectory))
            {
                Console.Write("Your Rocksmith DLC folder, to look for tones by the same artist (blank to skip): ");
                var dir = Console.ReadLine()?.Trim().Trim('"');
                if (!string.IsNullOrEmpty(dir) && Directory.Exists(dir))
                {
                    settings.DlcDirectory = dir;
                    settings.Save();
                }
            }
            return sources = Directory.Exists(settings.DlcDirectory) ? ToneFinder.Scan(settings.DlcDirectory) : [];
        }

        var tones = new Tone[specs.Count];
        for (int i = 0; i < specs.Count; i++)
        {
            tones[i] = await ToneFinder.ChooseAsync(song, specs[i].Spec.Role, specs[i].Name, Library);
            if (tones[i] == null)
            {
                Console.WriteLine("No tone chosen; nothing was built. Packages are never built with default tones.");
                return 2;
            }
        }

        var key = DLCKey.create(settings.Author ?? Environment.UserName, song.Artist, song.Title);
        var audio = Path.Combine(outDir, "audio.wav");
        var preview = Path.Combine(outDir, "audio_preview.wav");
        PadAudio(settings.Ffmpeg ?? "ffmpeg", song.Resolve(song.Audio), audio, song.Padding);
        double seconds = Rocksmith2014.Audio.Utils.getLength(audio).TotalSeconds;
        Preview.create(audio, preview, TimeSpan.FromSeconds(Math.Clamp(song.PreviewStart + song.Padding, 0, Math.Max(seconds - 28, 0))));
        var cli = settings.WwiseConsole == null ? null : FSharpOption<string>.Some(settings.WwiseConsole);
        foreach (var wav in new[] { audio, preview })
            await FSharpAsync.StartAsTask(Wwise.convertToWem(cli, wav), null, null);

        var bars = Playback.Unroll(score);
        var map = TimeMap.FromWrittenTempo(score, bars, song.Padding + song.FirstBar);
        var info = new SongInfo { Title = song.Title, Artist = song.Artist, Album = song.Album, Year = song.Year, AudioSeconds = seconds };

        var built = new List<Built>(specs.Count);
        for (int i = 0; i < specs.Count; i++)
        {
            var (name, spec) = specs[i];
            var part = RocksmithExporter.Export(score, bars, map, spec, info);
            var f = part.Fingering;
            var tone = Rekey(tones[i], $"{key}_{name}".ToLowerInvariant());
            part.Arrangement.Tones.BaseToneName = tone.Key;
            var xml = Path.Combine(outDir, name + ".xml");
            part.Arrangement.Save(xml);
            File.WriteAllLines(Path.Combine(outDir, name + ".report.txt"), part.Warnings.Concat(f.Issues));
            Console.WriteLine($"{name}: {part.Composition.Role}, offsets [{string.Join(' ', f.Offsets)}], {f.Total} notes, {f.Moved} moved, {f.Octaved} octave-shifted, {f.Dropped} dropped, {part.Composition.FilledBars.Count} bars filled");
            built.Add(new Built(name, part.Composition.Role, xml, part.Arrangement.MetaData.Tuning.Strings.ToArray(), f.PitchShift, tone, spec));
        }

        var art = song.Resolve(song.AlbumArt);
        var project = Project(song, settings, key, song.Title, art, audio, preview, built);
        await PackageAsync(project, Path.Combine(outDir, FileName(song, "")));

        if (song.PitchShiftPackage)
        {
            if (built.All(static b => b.PitchShift == 0)) Console.WriteLine("No arrangement needs a pitch shift; no second package.");
            else
            {
                var shifted = built.Select(b => Shift(b, score, bars, map, info, outDir)).ToList();
                var second = Project(song, settings, "Pitch" + key, song.Title + " (Pitch)", art, audio, preview, shifted);
                await PackageAsync(second, Path.Combine(outDir, FileName(song, "Pitch_")));
            }
        }
        return 0;
    }

    private static List<(string Name, ArrangementSpec Spec)> ToSpecs(Score score, SongFile song)
    {
        int[] Resolve(string[] names) => (names ?? []).Select(n =>
        {
            if (int.TryParse(n, out int index)) return index;
            index = score.Tracks.FindIndex(t => t.Name.Equals(n, StringComparison.OrdinalIgnoreCase));
            return index >= 0 ? index : throw new InvalidDataException($"There is no track named '{n}'.");
        }).ToArray();

        var parts = new Dictionary<ArrangementRole, int>();
        return song.Arrangements.Select(a =>
        {
            parts.TryGetValue(a.Role, out int part);
            parts[a.Role] = ++part;
            var spec = new ArrangementSpec { Role = a.Role, Tracks = Resolve(a.Tracks), FillTracks = Resolve(a.Fill), KeepSplit = a.KeepSplit, Window = a.Window, MaxSlack = song.MaxSlack, Part = part };
            var name = a.Role.ToString().ToLowerInvariant() + (part > 1 ? part.ToString() : "");
            return (name, spec);
        }).ToList();
    }

    private static void PadAudio(string ffmpeg, string source, string target, double padding)
    {
        var start = new ProcessStartInfo(ffmpeg) { UseShellExecute = false };
        int ms = (int)Math.Round(padding * 1000);
        foreach (var a in new[] { "-y", "-v", "error", "-i", source, "-vn", "-af", $"adelay={ms}:all=1", "-ar", "48000", "-ac", "2", "-c:a", "pcm_s16le", target })
            start.ArgumentList.Add(a);
        using var p = Process.Start(start);
        p.WaitForExit();
        if (p.ExitCode != 0) throw new InvalidOperationException($"ffmpeg failed with exit code {p.ExitCode}.");
    }

    private static Tone Rekey(Tone t, string key) =>
        new(t.GearList, t.ToneDescriptors, t.NameSeparator, t.Volume, t.MacVolume, key, key, t.SortOrder);

    private static Built Shift(Built b, Score score, PlayedBar[] bars, TimeMap map, SongInfo info, string outDir)
    {
        if (b.PitchShift == 0) return b;
        b.Spec.PitchShifted = true;
        var part = RocksmithExporter.Export(score, bars, map, b.Spec, info);
        var f = part.Fingering;
        var arr = part.Arrangement;
        Console.WriteLine($"{b.Name} (pitch +{b.PitchShift}): offsets [{string.Join(' ', f.Offsets)}], {f.Moved} moved, {f.Octaved} octave-shifted, {f.Dropped} dropped");
        File.WriteAllLines(Path.Combine(outDir, b.Name + ".pitch.report.txt"), part.Warnings.Concat(f.Issues));

        var g = b.Tone.GearList;
        var knobs = new Dictionary<string, float> { ["Pedal_MultiPitch_Mix"] = 100, ["Pedal_MultiPitch_Pitch1"] = -b.PitchShift, ["Pedal_MultiPitch_Tone"] = 50 };
        var pedal = new Pedal("Pedals", MapModule.OfSeq(knobs.Select(static k => Tuple.Create(k.Key, k.Value))), "Pedal_MultiPitch", null, null, null);
        var pre = g.PrePedals.ToArray();
        pre[Array.IndexOf(pre, null)] = FSharpOption<Pedal>.Some(pedal);
        var tone = Rekey(new Tone(new Gear(g.Amp, g.Cabinet, g.Racks, pre, g.PostPedals), b.Tone.ToneDescriptors, b.Tone.NameSeparator, b.Tone.Volume, b.Tone.MacVolume, "", "", b.Tone.SortOrder), b.Tone.Key + "_pitch");

        arr.Tones.BaseToneName = tone.Key;
        var xml = Path.Combine(outDir, b.Name + ".pitch.xml");
        arr.Save(xml);
        return b with { XmlPath = xml, Tuning = arr.MetaData.Tuning.Strings.ToArray(), Tone = tone, PitchShift = 0 };
    }

    private static DLCProject.DLCProject Project(SongFile song, Settings settings, string key, string title, string art, string audio, string preview, List<Built> built)
    {
        var mains = new HashSet<ArrangementName>();
        var arrangements = built.Select(b =>
        {
            var (name, route) = b.Role switch
            {
                ArrangementRole.Lead => (ArrangementName.Lead, RouteMask.Lead),
                ArrangementRole.Rhythm => (ArrangementName.Rhythm, RouteMask.Rhythm),
                ArrangementRole.Combo => (ArrangementName.Combo, RouteMask.Lead),
                _ => (ArrangementName.Bass, RouteMask.Bass)
            };
            var id = Guid.NewGuid();
            var priority = mains.Add(name) ? ArrangementPriority.Main : ArrangementPriority.Alternative;
            return Arrangement.NewInstrumental(new Instrumental(
                ArrangementId.NewArrangementId(id), b.XmlPath, name, route, priority, settings.ScrollSpeed, false, b.Tuning, 440.0,
                b.Tone.Key, FSharpList<string>.Empty, null, null, RandomGenerator.next(), id));
        }).ToList();

        static SortableString Sortable(string s) => new(s ?? "", s ?? "");
        return new DLCProject.DLCProject(
            "1", FSharpOption<string>.Some(settings.Author ?? Environment.UserName), key,
            Sortable(song.Artist), null, null, Sortable(title), Sortable(song.Album), song.Year, art,
            new AudioFile(audio, Volume.calculate(audio)), null,
            new AudioFile(preview, Volume.calculate(preview)), null,
            null, SetModule.Empty<string>(),
            Microsoft.FSharp.Collections.ListModule.OfSeq(arrangements), Microsoft.FSharp.Collections.ListModule.OfSeq(built.Select(static b => b.Tone)));
    }

    private static string FileName(SongFile song, string prefix) =>
        StringValidator.fileName($"{prefix}{song.Artist}_{song.Title}_v1").Replace(' ', '-');

    private static async Task PackageAsync(DLCProject.DLCProject project, string target)
    {
        var config = new PackageBuilder.BuildConfig(
            Microsoft.FSharp.Collections.ListModule.OfSeq([Platform.PC]), "Rocksmith2014.Tabs", project.Author.Value, Rocksmith2014.DLCProject.AppId.CherubRock,
            true, false, new DD.Types.GeneratorConfig(null, DD.Types.LevelCountGeneration.MLModel), true, false,
            FSharpAsync.AwaitTask(Task.CompletedTask), null, null);
        var result = await FSharpAsync.StartAsTask(
            PackageBuilder.buildPackages(PackageBuilder.TargetPathType.NewWithoutPlatformOrExtension(target), config, project), null, null);
        foreach (var path in result.Item1) Console.WriteLine("Built " + path);
    }
}
