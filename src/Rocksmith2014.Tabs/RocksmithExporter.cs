using System;
using System.Collections.Generic;
using System.Linq;
using RS = Rocksmith2014.XML;

namespace Rocksmith2014.Tabs;

public sealed class SongInfo
{
    public string Title, Artist, Album;
    public int Year;
    /// <summary>Length of the (padded) audio; 0 uses the end of the score.</summary>
    public double AudioSeconds;
}

public sealed class RocksmithPart
{
    public RS.InstrumentalArrangement Arrangement;
    public ComposedPart Composition;
    public FingeringResult Fingering;
    public List<string> Warnings = new();
}

/// <summary>Builds a single-level Rocksmith 2014 arrangement (run the DD generator on it afterwards).</summary>
public static class RocksmithExporter
{
    private const int BarsPerPhrase = 8;
    private const int NoGuitarBars = 2;

    private static readonly string[] SectionNames =
    [
        "pre-verse:preverse", "preverse:preverse", "pre-chorus:prechorus", "prechorus:prechorus", "post-solo:interlude",
        "interlude:interlude", "intro:intro", "verse:verse", "chorus:chorus", "solo:solo", "outro:outro", "bridge:bridge", "breakdown:breakdown"
    ];

    public static RocksmithPart Export(Score score, ReadOnlySpan<PlayedBar> bars, TimeMap map, ArrangementSpec spec, SongInfo info)
    {
        ArgumentNullException.ThrowIfNull(info);
        if (bars.IsEmpty) throw new ArgumentException("There are no bars to export.", nameof(bars));
        var part = Composer.Compose(score, bars, map, spec);
        if (part.Events.Count == 0) throw new InvalidOperationException("The selected tracks contain no notes.");
        var fingering = Fingering.Apply(part, map, spec.Window, spec.MaxSlack);
        int shift = spec.PitchShifted ? fingering.PitchShift : 0;
        if (shift != 0)
        {
            var open = Fingering.ShiftedInstrument(fingering, part.Role, shift);
            part = Composer.Compose(score, bars, map, spec);
            part.Instrument = open;
            fingering = Fingering.Apply(part, map);
            for (int i = 0; i < fingering.Offsets.Length; i++) fingering.Offsets[i] = (short)(fingering.Offsets[i] + shift);
            fingering.PitchShift = shift;
        }
        var res = new RocksmithPart { Composition = part, Fingering = fingering };
        res.Warnings.AddRange(part.Warnings);

        var arr = res.Arrangement = new RS.InstrumentalArrangement();
        double endSeconds = map.ToSeconds(bars[^1].PlayStart + bars[^1].Length);
        FillMetaData(arr.MetaData, score, bars, part, fingering, spec, info, map.ToSeconds(0), endSeconds);

        var barTimes = AddBeats(arr, score, bars, map, res.Warnings);
        var level = new RS.Level(0);
        arr.Levels.Add(level);
        var timed = AddNotes(arr, level, part, map, res.Warnings);
        AddStructure(arr, score, bars, barTimes, timed);
        AddAnchors(arr, level);
        SetProperties(arr.MetaData.ArrangementProperties, level, part.Role, fingering);
        return res;
    }

    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)]
    private static int Ms(double seconds) => (int)Math.Round(seconds * 1000);

    private static void FillMetaData(RS.MetaData m, Score score, ReadOnlySpan<PlayedBar> bars, ComposedPart part, FingeringResult f, ArrangementSpec spec, SongInfo info, double startSeconds, double endSeconds)
    {
        m.Arrangement = part.Role.ToString();
        m.Part = (short)spec.Part;
        m.Title = info.Title ?? score.Title;
        m.ArtistName = info.Artist ?? score.Artist;
        m.AlbumName = info.Album ?? score.Album;
        m.TitleSort = m.Title;
        m.ArtistNameSort = m.ArtistName;
        m.AlbumNameSort = m.AlbumName;
        m.AlbumYear = info.Year;
        m.SongLength = Ms(info.AudioSeconds > 0 ? info.AudioSeconds : endSeconds);
        int quarters = (bars[^1].PlayStart + bars[^1].Length) / Ppq.Quarter;
        m.AverageTempo = (float)Math.Round(quarters * 60.0 / (endSeconds - startSeconds), 3);
        var t = m.Tuning.Strings;
        for (int i = 0; i < f.Offsets.Length; i++) t[i] = f.Offsets[i];
    }

    private static int[] AddBeats(RS.InstrumentalArrangement arr, Score score, ReadOnlySpan<PlayedBar> bars, TimeMap map, List<string> warnings)
    {
        var beats = arr.Ebeats;
        var first = score.Measures[bars[0].Measure];
        int beatTicks = Ppq.Whole / first.Denominator;
        double start = map.ToSeconds(0), spb = map.ToSeconds(beatTicks) - start;

        // count-in beats in front of the first bar
        int count = Math.Min((int)((start + 1e-6) / spb), first.Numerator * 8);
        if (count < first.Numerator) warnings.Add($"Only {count} count-in beats fit before the first bar; pad the audio (10 s is customary).");
        for (int i = count; i > 0; i--) beats.Add(new RS.Ebeat(Ms(start - i * spb), (short)((count - i) % first.Numerator == 0 ? 0 : -1)));

        var barTimes = new int[bars.Length + 1];
        for (int i = 0; i < bars.Length; i++)
        {
            var h = score.Measures[bars[i].Measure];
            int step = Ppq.Whole / h.Denominator;
            for (int k = 0; k < h.Numerator; k++)
                beats.Add(new RS.Ebeat(Ms(map.ToSeconds(bars[i].PlayStart + k * step)), (short)(k == 0 ? i + 1 : -1)));
            barTimes[i] = Ms(map.ToSeconds(bars[i].PlayStart));
        }
        barTimes[^1] = Ms(map.ToSeconds(bars[^1].PlayStart + bars[^1].Length));
        beats.Add(new RS.Ebeat(barTimes[^1], (short)(bars.Length + 1)));
        return barTimes;
    }

    /// <summary>Returns the (start, end) times of everything that was placed.</summary>
    private static List<(int Start, int End)> AddNotes(RS.InstrumentalArrangement arr, RS.Level level, ComposedPart part, TimeMap map, List<string> warnings)
    {
        var events = part.Events;
        var built = new RS.Note[events.Count][];
        var timed = new List<(int, int)>(events.Count);
        // previous note per output string
        var previous = new (RS.Note Note, PlayNote Play)[6];
        int lostTechniques = 0;

        for (int i = 0; i < events.Count; i++)
        {
            var e = events[i];
            int time = Ms(map.ToSeconds(e.Start));
            var notes = built[i] = new RS.Note[e.Notes.Count];
            int end = time;
            for (int k = 0; k < notes.Length; k++)
            {
                var p = e.Notes[k];
                var src = p.Source;
                int noteEnd = Ms(map.ToSeconds(p.End));
                var n = notes[k] = new RS.Note { Time = time, String = (sbyte)p.String, Fret = (sbyte)p.Fret };
                n.IsPalmMute = src.PalmMute;
                n.IsAccent = src.Accent;
                n.IsFretHandMute = src.Dead;
                if (src.Harmonic != HarmonicKind.None)
                {
                    bool moved = p.Fret != p.SourceFret;
                    if (src.Harmonic is HarmonicKind.Pinch or HarmonicKind.Semi) n.IsPinchHarmonic = true;
                    else if (!moved) n.IsHarmonic = true;
                    else lostTechniques++;
                }
                if (src.Vibrato) n.Vibrato = 80;
                if (src.Tapped) n.Tap = 1;
                if (src.Bend != null) AddBend(n, src.Bend, time, noteEnd);

                // sustain long notes and anything whose technique needs it
                bool needs = src.Vibrato || n.IsBend || src.Slides != SlideKind.None;
                if (!src.Staccato && !src.Dead && (needs || p.End - p.Start >= Ppq.Quarter)) n.Sustain = Math.Max(noteEnd - time - (needs ? 0 : 60), 0);

                if ((src.Slides & SlideKind.OutDown) != 0) n.SlideUnpitchTo = (sbyte)Math.Max(p.Fret - 5, 1);
                else if ((src.Slides & SlideKind.OutUp) != 0) n.SlideUnpitchTo = (sbyte)Math.Min(p.Fret + 5, 24);
                if (n.IsUnpitchedSlide && (p.Fret == 0 || n.SlideUnpitchTo == p.Fret)) n.SlideUnpitchTo = -1;
                // keeps the next anchor clear of the end of the slide
                if (n.IsUnpitchedSlide) n.Sustain = Math.Max(n.Sustain - 5, 5);

                ref var prev = ref previous[p.String];
                if (prev.Note != null) Connect(prev.Note, prev.Play, n, p, ref lostTechniques);
                prev = (n, p);
                end = Math.Max(end, noteEnd);
            }
            timed.Add((time, end));
        }
        if (lostTechniques > 0) warnings.Add($"{lostTechniques} hammer-ons, pull-offs, slides or harmonics could not be kept.");

        var templates = new Dictionary<(long, long), short>();
        RS.HandShape shape = null;
        int shapeEvent = -2;
        for (int i = 0; i < events.Count; i++)
        {
            var notes = built[i];
            if (notes.Length == 1) { level.Notes.Add(notes[0]); continue; }
            Array.Sort(notes, static (a, b) => a.String.CompareTo(b.String));
            short id = Template(arr, templates, notes);
            var chord = new RS.Chord { Time = notes[0].Time, ChordId = id, ChordNotes = notes.ToList() };
            chord.IsPalmMute = notes.All(static n => n.IsPalmMute);
            chord.IsFretHandMute = notes.All(static n => n.IsFretHandMute);
            chord.IsAccent = notes.Any(static n => n.IsAccent);
            chord.IsLinkNext = notes.Any(static n => n.IsLinkNext);
            level.Chords.Add(chord);

            int length = timed[i].Item2 - timed[i].Item1;
            int next = i + 1 < events.Count ? timed[i + 1].Item1 : int.MaxValue;
            int shapeEnd = Math.Min(chord.Time + Math.Max(length * 9 / 10, 20), next - 5);
            if (shape != null && shapeEvent == i - 1 && shape.ChordId == id && chord.Time - shape.EndTime < 500) shape.EndTime = shapeEnd;
            else level.HandShapes.Add(shape = new RS.HandShape(id, chord.Time, shapeEnd));
            shapeEvent = i;
        }
        return timed;
    }

    private static void Connect(RS.Note a, PlayNote pa, RS.Note b, PlayNote pb, ref int lost)
    {
        bool adjacent = pb.Start - pa.End <= Ppq.Quarter / 8;
        if (pa.Source.HammerOn)
        {
            if (!adjacent || b.Fret == a.Fret) lost++;
            else if (b.Fret > a.Fret) b.IsHammerOn = true;
            else b.IsPullOff = true;
        }
        if ((pa.Source.Slides & (SlideKind.Shift | SlideKind.Legato)) != 0)
        {
            if (!adjacent || b.Fret == a.Fret || a.Fret == 0 || b.Fret == 0) { lost++; return; }
            a.SlideTo = b.Fret;
            a.Sustain = Math.Max(b.Time - a.Time - ((pa.Source.Slides & SlideKind.Legato) != 0 ? 0 : 5), 5);
            a.IsLinkNext = (pa.Source.Slides & SlideKind.Legato) != 0;
        }
    }

    private static void AddBend(RS.Note n, BendPoint[] bend, int start, int end)
    {
        var values = new List<RS.BendValue>(bend.Length);
        float max = 0;
        foreach (var p in bend)
        {
            // 50 = one semitone, positions run 0..60
            float step = p.Value / 50f;
            int time = start + (end - start) * Math.Clamp(p.Position, 0, 60) / 60;
            if (values.Count > 0 && values[^1].Time == time) values.RemoveAt(values.Count - 1);
            values.Add(new RS.BendValue(time, step));
            max = Math.Max(max, step);
        }
        if (max <= 0) return;
        n.BendValues = values;
        n.MaxBend = max;
    }

    private static short Template(RS.InstrumentalArrangement arr, Dictionary<(long, long), short> map, RS.Note[] notes)
    {
        Span<sbyte> frets = [-1, -1, -1, -1, -1, -1];
        Span<sbyte> fingers = [-1, -1, -1, -1, -1, -1];
        foreach (var n in notes) frets[n.String] = n.Fret;

        int min = int.MaxValue;
        foreach (var f in frets)
            if (f > 0) min = Math.Min(min, f);
        int finger = 1, previous = min;
        // fingers go up with the fret, then with the string; the lowest fret is barred by the index
        for (int f = min; f <= 24; f++)
            for (int s = 0; s < 6; s++)
            {
                if (frets[s] != f) continue;
                if (f != min) finger = Math.Min(Math.Max(finger + 1, 1 + f - previous), 4);
                fingers[s] = (sbyte)(f == min ? 1 : finger);
            }

        long a = 0, b = 0;
        for (int s = 0; s < 6; s++)
        {
            a = (a << 8) | (byte)frets[s];
            b = (b << 8) | (byte)fingers[s];
        }
        if (map.TryGetValue((a, b), out var id)) return id;
        id = (short)arr.ChordTemplates.Count;
        arr.ChordTemplates.Add(new RS.ChordTemplate(string.Empty, string.Empty, fingers.ToArray(), frets.ToArray()));
        map.Add((a, b), id);
        foreach (var n in notes) n.LeftHand = fingers[n.String];
        return id;
    }

    private static void AddStructure(RS.InstrumentalArrangement arr, Score score, ReadOnlySpan<PlayedBar> bars, int[] barTimes, List<(int Start, int End)> timed)
    {
        var hasNotes = new bool[bars.Length];
        foreach (var (start, _) in timed)
        {
            int i = Array.BinarySearch(barTimes, start);
            hasNotes[Math.Clamp(i < 0 ? ~i - 1 : i, 0, bars.Length - 1)] = true;
        }

        var quiet = new bool[bars.Length];
        for (int i = 0; i < bars.Length;)
        {
            if (hasNotes[i]) { i++; continue; }
            int j = i;
            while (j < bars.Length && !hasNotes[j]) j++;
            if (j - i >= NoGuitarBars || i == 0 || j == bars.Length) quiet.AsSpan(i, j - i).Fill(true);
            i = j;
        }

        var counts = new Dictionary<string, short>();
        void Section(string name, int time)
        {
            counts.TryGetValue(name, out var n);
            counts[name] = ++n;
            arr.Sections.Add(new RS.Section(name, time, n));
        }
        void Phrase(string name, int time)
        {
            int id = arr.Phrases.FindIndex(p => p.Name == name);
            if (id < 0) { id = arr.Phrases.Count; arr.Phrases.Add(new RS.Phrase(name, 0, 0)); }
            arr.PhraseIterations.Add(new RS.PhraseIteration(time, id));
        }

        Phrase("COUNT", arr.Ebeats[0].Time);
        string current = "riff";
        int length = 0, phrases = 0;
        for (int i = 0; i < bars.Length; i++)
        {
            var marker = score.Measures[bars[i].Measure].Marker;
            bool marked = !string.IsNullOrEmpty(marker);
            if (marked) current = SectionName(marker);
            bool edge = i == 0 || quiet[i] != quiet[i - 1];
            if (edge || (marked && !quiet[i]))
            {
                Section(quiet[i] ? "noguitar" : current, barTimes[i]);
                Phrase(quiet[i] ? "noguitar" : $"p{phrases++}", barTimes[i]);
                length = 0;
            }
            else if (length == BarsPerPhrase && !quiet[i])
            {
                Phrase($"p{phrases++}", barTimes[i]);
                length = 0;
            }
            length++;
        }

        // END starts at the first beat after the last sound
        int contentEnd = timed.Max(static t => t.End);
        int end = arr.Ebeats.FirstOrDefault(b => b.Time >= contentEnd)?.Time ?? arr.Ebeats[^1].Time;
        arr.Sections.RemoveAll(s => s.Time >= end);
        arr.PhraseIterations.RemoveAll(p => p.Time >= end);
        Section("noguitar", end);
        Phrase("END", end);
    }

    private static string SectionName(string marker)
    {
        foreach (var entry in SectionNames)
        {
            int colon = entry.IndexOf(':');
            if (marker.AsSpan().Contains(entry.AsSpan(0, colon), StringComparison.OrdinalIgnoreCase)) return entry[(colon + 1)..];
        }
        return "riff";
    }

    private static void AddAnchors(RS.InstrumentalArrangement arr, RS.Level level)
    {
        var items = level.Notes.Select(static n => (n.Time, Low: n.Fret == 0 || n.IsTap ? 0 : (int)n.Fret, High: n.IsTap ? 0 : Math.Max(n.Fret, Math.Max(n.SlideTo, (sbyte)0))))
            .Concat(level.Chords.Select(static c => (c.Time,
                Low: c.ChordNotes.Where(static n => n.Fret > 0).Select(static n => (int)n.Fret).DefaultIfEmpty(0).Min(),
                High: c.ChordNotes.Max(static n => (int)n.Fret))))
            .OrderBy(static x => x.Time)
            .ToArray();

        // the hand must not move into a pull-off, so the position before it has to cover its target
        var singles = level.Notes.ToDictionary(static n => n.Time);
        for (int i = items.Length - 1; i > 0; i--)
        {
            if (!singles.TryGetValue(items[i].Time, out var note) || !note.IsPullOff || note.Fret == 0) continue;
            var before = items[i - 1];
            int low = before.Low == 0 ? items[i].Low : Math.Min(before.Low, items[i].Low), high = Math.Max(before.High, items[i].High);
            if (high - low > 5) note.IsPullOff = false;
            else items[i - 1] = (before.Time, low, high);
        }

        var starts = arr.PhraseIterations.Skip(1).SkipLast(1).Select(static p => p.Time).ToArray();
        int fret = 1, width = 4, next = 0;
        var first = items.FirstOrDefault(static x => x.Low > 0);
        if (first.Low > 0) fret = Math.Min(first.Low, 21);

        void Put(int time)
        {
            if (level.Anchors.Count > 0 && level.Anchors[^1].Time == time) level.Anchors.RemoveAt(level.Anchors.Count - 1);
            level.Anchors.Add(new RS.Anchor((sbyte)fret, time, (sbyte)width));
        }

        bool placed = false;
        foreach (var (time, low, high) in items)
        {
            bool move = low > 0 && (low < fret || high > fret + width - 1);
            if (move)
            {
                width = Math.Max(4, high - low + 1);
                fret = Math.Clamp(low, 1, Math.Max(25 - width, 1));
            }
            while (next < starts.Length && starts[next] <= time) { Put(starts[next]); next++; placed = true; }
            if (move || !placed) { Put(time); placed = true; }
        }
        while (next < starts.Length) Put(starts[next++]);
        SplitHandShapes(level, starts);
    }

    private static void SplitHandShapes(RS.Level level, int[] phraseStarts)
    {
        foreach (int time in phraseStarts)
        {
            int i = level.HandShapes.FindIndex(h => h.StartTime < time && h.EndTime > time);
            if (i < 0) continue;
            var shape = level.HandShapes[i];
            var after = level.Chords.Find(c => c.Time >= time && c.Time < shape.EndTime);
            if (after != null) level.HandShapes.Insert(i + 1, new RS.HandShape(shape.ChordId, after.Time, shape.EndTime));
            shape.EndTime = Math.Max(time - 5, shape.StartTime + 1);
        }
    }

    private static void SetProperties(RS.ArrangementProperties p, RS.Level level, ArrangementRole role, FingeringResult f)
    {
        var all = level.Notes.Concat(level.Chords.SelectMany(static c => c.ChordNotes)).ToArray();
        p.Represent = true;
        p.PathLead = role is ArrangementRole.Lead or ArrangementRole.Combo;
        p.PathRhythm = role == ArrangementRole.Rhythm;
        p.PathBass = role == ArrangementRole.Bass;
        p.StandardTuning = f.Offsets.All(static o => o == 0);
        p.PalmMutes = all.Any(static n => n.IsPalmMute);
        p.FretHandMutes = all.Any(static n => n.IsFretHandMute);
        p.Harmonics = all.Any(static n => n.IsHarmonic);
        p.PinchHarmonics = all.Any(static n => n.IsPinchHarmonic);
        p.Hopo = all.Any(static n => n.IsHopo);
        p.Slides = all.Any(static n => n.IsSlide);
        p.UnpitchedSlides = all.Any(static n => n.IsUnpitchedSlide);
        p.Bends = all.Any(static n => n.IsBend);
        p.Tapping = all.Any(static n => n.IsTap);
        p.Vibrato = all.Any(static n => n.IsVibrato);
        p.Sustain = all.Any(static n => n.Sustain > 0);
        p.DoubleStops = level.Chords.Any(static c => c.ChordNotes.Count == 2);
    }
}
