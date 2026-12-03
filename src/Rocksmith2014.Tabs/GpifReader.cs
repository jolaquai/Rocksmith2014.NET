using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Xml.Linq;

namespace Rocksmith2014.Tabs;

/// <summary>Reads Guitar Pro 7 / 8 files (.gp: zip containing score.gpif) into a <see cref="Score"/>.</summary>
public static class GpifReader
{
    // LCM(1..16): keeps tuplets exact while accumulating beat positions
    private const long Fine = 720720;

    public static Score ReadFile(string path)
    {
        using var fs = File.OpenRead(path);
        return Read(fs);
    }

    /// <summary>Reads a .gp container.</summary>
    public static Score Read(Stream gp)
    {
        ArgumentNullException.ThrowIfNull(gp);
        using var zip = new ZipArchive(gp, ZipArchiveMode.Read, true);
        var entry = zip.GetEntry("Content/score.gpif") ?? throw new InvalidDataException("Not a .gp file: Content/score.gpif is missing.");
        using var xml = entry.Open();
        return ReadGpif(xml);
    }

    /// <summary>Reads a bare score.gpif document.</summary>
    public static Score ReadGpif(Stream gpif)
    {
        ArgumentNullException.ThrowIfNull(gpif);
        var root = XDocument.Load(gpif).Root;
        if (root?.Name.LocalName != "GPIF") throw new InvalidDataException("Not a GPIF document.");

        var score = new Score();
        var info = root.Element("Score");
        score.Title = Text(info, "Title");
        score.Subtitle = Text(info, "SubTitle");
        score.Artist = Text(info, "Artist");
        score.Album = Text(info, "Album");
        score.Tabber = Text(info, "Tabber");

        var bars = ById(root, "Bars");
        var voices = ById(root, "Voices");
        var beats = ById(root, "Beats");
        var notes = ById(root, "Notes").ToDictionary(static p => p.Key, static p => ReadNote(p.Value));
        var rhythms = ById(root, "Rhythms").ToDictionary(static p => p.Key, static p => RhythmLength(p.Value));

        var tracksById = ById(root, "Tracks");
        var order = Ids(root.Element("MasterTrack")?.Element("Tracks"));
        var staves = new int[order.Length];
        var stringCounts = new int[order.Length];
        var chords = new Dictionary<string, string>[order.Length];
        for (int i = 0; i < order.Length; i++)
        {
            var e = tracksById[order[i]];
            var staff = e.Element("Staves")?.Elements("Staff").ToArray();
            staves[i] = Math.Max(staff?.Length ?? 0, 1);
            if (staves[i] > 1) score.Warnings.Add($"Track '{Text(e, "Name")}': only the first of {staves[i]} staves is read.");
            var props = (staff is { Length: > 0 } ? staff[0] : e).Element("Properties");
            var t = new Track
            {
                Name = Text(e, "Name"),
                IsPercussion = Text(e.Element("InstrumentSet"), "Type") == "drumKit",
                Tuning = Ids(Property(props, "Tuning")?.Element("Pitches")).Select(Int).Reverse().ToArray(),
                Capo = Int(Property(props, "CapoFret")?.Element("Fret")?.Value)
            };
            stringCounts[i] = t.Tuning.Length;
            chords[i] = Property(props, "DiagramCollection")?.Element("Items")?.Elements("Item")
                .ToDictionary(static x => (string)x.Attribute("id"), static x => (string)x.Attribute("name"));
            score.Tracks.Add(t);
        }

        int start = 0;
        foreach (var mb in root.Element("MasterBars")?.Elements("MasterBar") ?? [])
        {
            var h = ReadHeader(mb, score, start);
            score.Measures.Add(h);
            start += h.Length;

            var barIds = Ids(mb.Element("Bars"));
            for (int ti = 0, bi = 0; ti < score.Tracks.Count; bi += staves[ti], ti++)
            {
                var track = score.Tracks[ti];
                var md = new MeasureData();
                track.Measures.Add(md);
                var bar = bars[barIds[bi]];
                if (bar.Element("SimileMark") != null) score.Warnings.Add($"Track '{track.Name}', measure {h.Index + 1}: simile marks are not expanded.");

                int vi = 0;
                foreach (var voiceId in Ids(bar.Element("Voices")))
                {
                    if (voiceId == "-1") continue;
                    if (vi == md.Voices.Length) { Array.Resize(ref md.Voices, vi + 1); md.Voices[vi] = new Voice(); }
                    var voice = md.Voices[vi++];
                    long pos = 0;
                    foreach (var beatId in Ids(voices[voiceId].Element("Beats")))
                    {
                        var e = beats[beatId];
                        if (e.Element("GraceNotes") != null) continue; // takes no time
                        long len = rhythms[(string)e.Element("Rhythm").Attribute("ref")];
                        int s = (int)(pos / Fine);
                        pos += len;
                        var beat = new Beat { Start = s, Duration = (int)(pos / Fine) - s, Text = Text(e, "FreeText") };
                        var chord = e.Element("Chord")?.Value.Trim();
                        if (chord != null) chords[ti]?.TryGetValue(chord, out beat.ChordName);
                        foreach (var noteId in Ids(e.Element("Notes")))
                        {
                            var n = notes[noteId].Clone();
                            // GPIF counts strings from 0 = lowest
                            n.String = (byte)(track.IsPercussion ? 0 : stringCounts[ti] - n.String);
                            beat.Notes.Add(n);
                        }
                        beat.IsRest = beat.Notes.Count == 0;
                        voice.Beats.Add(beat);
                    }
                }
            }
        }

        ReadTempos(root, score);
        return score;
    }

    private static MeasureHeader ReadHeader(XElement mb, Score score, int start)
    {
        var h = new MeasureHeader { Index = score.Measures.Count, Start = start };
        var time = (mb.Element("Time")?.Value ?? "4/4").AsSpan().Trim();
        int slash = time.IndexOf('/');
        h.Numerator = int.Parse(time[..slash], CultureInfo.InvariantCulture);
        h.Denominator = int.Parse(time[(slash + 1)..], CultureInfo.InvariantCulture);
        var repeat = mb.Element("Repeat");
        if (repeat != null)
        {
            h.RepeatOpen = (string)repeat.Attribute("start") == "true";
            if ((string)repeat.Attribute("end") == "true") h.RepeatClose = Math.Max(Int((string)repeat.Attribute("count")) - 1, 1);
        }
        foreach (var pass in Ids(mb.Element("AlternateEndings")))
            h.RepeatAlternative |= 1 << (Int(pass) - 1);
        var section = mb.Element("Section");
        if (section != null) h.Marker = Text(section, "Text") is { Length: > 0 } t ? t : Text(section, "Letter");
        if (mb.Element("Directions") != null) score.Warnings.Add($"Measure {h.Index + 1}: segno/coda directions are ignored.");
        return h;
    }

    private static void ReadTempos(XElement root, Score score)
    {
        var res = new SortedList<int, double>();
        foreach (var a in root.Element("MasterTrack")?.Element("Automations")?.Elements("Automation") ?? [])
        {
            if (Text(a, "Type") != "Tempo") continue;
            var value = Ids(a.Element("Value"));
            // beat unit: eighth, quarter, dotted quarter, half, dotted half
            double unit = value.Length > 1 ? value[1] switch { "1" => 0.5, "3" => 1.5, "4" => 2, "5" => 3, _ => 1 } : 1;
            var h = score.Measures[Int(a.Element("Bar")?.Value)];
            int tick = h.Start + (int)Math.Round(Double(a.Element("Position")?.Value) * h.Length);
            res[tick] = Double(value[0]) * unit;
            if (Text(a, "Linear") == "true") score.Warnings.Add($"Measure {h.Index + 1}: gradual tempo change is treated as instant.");
        }
        if (!res.ContainsKey(0)) res[0] = res.Count > 0 ? res.Values[0] : 120;
        foreach (var (tick, bpm) in res) score.Tempos.Add(new TempoEvent(tick, bpm));
    }

    private static long RhythmLength(XElement e)
    {
        int shift = Text(e, "NoteValue") switch
        {
            "Whole" => 0, "Half" => 1, "Quarter" => 2, "Eighth" => 3, "16th" => 4, "32nd" => 5, "64th" => 6, "128th" => 7,
            var v => throw new InvalidDataException($"Unknown note value '{v}'.")
        };
        long len = (Ppq.Whole * Fine) >> shift;
        int dots = Int((string)e.Element("AugmentationDot")?.Attribute("count"));
        len = len * ((2 << dots) - 1) >> dots;
        foreach (var name in (ReadOnlySpan<string>)["PrimaryTuplet", "SecondaryTuplet"])
        {
            var t = e.Element(name);
            if (t != null) len = len * Int((string)t.Attribute("den")) / Int((string)t.Attribute("num"));
        }
        return len;
    }

    /// <summary>The returned note's <see cref="Note.String"/> is still the GPIF index.</summary>
    private static Note ReadNote(XElement e)
    {
        var props = e.Element("Properties");
        var n = new Note
        {
            LetRing = e.Element("LetRing") != null,
            Vibrato = e.Element("Vibrato") != null,
            Ghost = e.Element("AntiAccent") != null,
            Tied = (string)e.Element("Tie")?.Attribute("destination") == "true"
        };
        int accent = Int(e.Element("Accent")?.Value);
        n.Staccato = (accent & 1) != 0;
        n.Accent = (accent & (4 | 8)) != 0;

        int fret = 0, str = 0, slides = 0;
        bool bend = false;
        string harmonic = null;
        foreach (var p in props?.Elements("Property") ?? [])
        {
            switch ((string)p.Attribute("name"))
            {
                case "Fret": fret = Int(p.Element("Fret")?.Value); break;
                case "String": str = Int(p.Element("String")?.Value); break;
                case "Muted": n.Dead = true; break;
                case "PalmMuted": n.PalmMute = true; break;
                case "HopoOrigin": n.HammerOn = true; break;
                case "Tapped": n.Tapped = true; break;
                case "Slide": slides = Int(p.Element("Flags")?.Value); break;
                case "Bended": bend = true; break;
                case "HarmonicType": harmonic = Text(p, "HType"); break;
            }
        }
        n.Fret = (byte)Math.Clamp(fret, 0, 99);
        n.String = (byte)str;
        n.Slides = (SlideKind)(slides & 0x3F);
        n.Harmonic = harmonic?.ToLowerInvariant() switch
        {
            "natural" => HarmonicKind.Natural,
            "artificial" => HarmonicKind.Artificial,
            "tap" => HarmonicKind.Tapped,
            "pinch" => HarmonicKind.Pinch,
            "semi" or "feedback" => HarmonicKind.Semi,
            _ => HarmonicKind.None
        };
        if (bend) n.Bend = ReadBend(props);
        return n;
    }

    private static BendPoint[] ReadBend(XElement props)
    {
        double Get(string name, double fallback) => Property(props, name)?.Element("Float") is { } f ? Double(f.Value) : fallback;
        // GPIF offsets are 0..100, the IR uses GP5's 0..60; values share the scale (100 = whole tone)
        static BendPoint Point(double offset, double value) => new((int)Math.Round(offset * 0.6), (int)Math.Round(value));

        var res = new List<BendPoint>(4) { Point(Get("BendOriginOffset", 0), Get("BendOriginValue", 0)) };
        if (Property(props, "BendMiddleValue") != null)
        {
            double mid = Get("BendMiddleValue", 0);
            res.Add(Point(Get("BendMiddleOffset1", 50), mid));
            res.Add(Point(Get("BendMiddleOffset2", 50), mid));
        }
        res.Add(Point(Get("BendDestinationOffset", 100), Get("BendDestinationValue", 0)));
        return res.ToArray();
    }

    private static Dictionary<string, XElement> ById(XElement root, string section) =>
        root.Element(section)?.Elements().ToDictionary(static e => (string)e.Attribute("id")) ?? new();

    private static XElement Property(XElement props, string name) =>
        props?.Elements("Property").FirstOrDefault(p => (string)p.Attribute("name") == name);

    private static string[] Ids(XElement list) => list?.Value.Split((char[])null, StringSplitOptions.RemoveEmptyEntries) ?? [];

    private static string Text(XElement parent, string name) => parent?.Element(name)?.Value.Trim() ?? string.Empty;

    private static int Int(string s) => s == null ? 0 : int.Parse(s, CultureInfo.InvariantCulture);

    private static double Double(string s) => s == null ? 0 : double.Parse(s, CultureInfo.InvariantCulture);
}
