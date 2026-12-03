using System;
using System.Collections.Generic;
using System.Linq;

namespace Rocksmith2014.Tabs;

public enum ArrangementRole : byte
{
    Lead,
    Rhythm,
    Combo,
    Bass
}

/// <summary>What goes into one Rocksmith arrangement.</summary>
public sealed class ArrangementSpec
{
    public ArrangementRole Role;
    /// <summary>Source tracks composed bar by bar; the first one that has notes in a bar wins.</summary>
    public int[] Tracks;
    /// <summary>Partner tracks used to fill long silences, which turns a lead/rhythm part into a combo.</summary>
    public int[] FillTracks = [];
    /// <summary>Keeps the lead/rhythm split even where the part is silent for long.</summary>
    public bool KeepSplit;
    public double MaxSilenceSeconds = 15;
    /// <summary>Lowest source string (0 = lowest) of the string window; -1 picks it automatically.</summary>
    public int Window = -1;
    /// <summary>Charts the part for a standard-range instrument whose tone is shifted down by a pitch pedal.</summary>
    public bool PitchShifted;
    /// <summary>Semitones below standard a string may stay tuned before a pitch shift is called for.</summary>
    public int MaxSlack = 8;
    /// <summary>1-based part number among arrangements of the same role.</summary>
    public int Part = 1;
}

/// <summary>A note on the played timeline. Strings count from 0 = lowest.</summary>
public sealed class PlayNote
{
    public int Start, End;
    public Note Source;
    public int Pitch;
    /// <summary>Open pitch of the string it was written on.</summary>
    public int SourceOpen;
    public int SourceFret;
    public int String = -1;
    public int Fret;
}

public sealed class PlayEvent
{
    public int Start;
    public int Measure;
    public List<PlayNote> Notes = new(2);
}

public sealed class ComposedPart
{
    public ArrangementRole Role;
    public List<PlayEvent> Events;
    /// <summary>Open pitches of the instrument the tab was written for, lowest first.</summary>
    public int[] Instrument;
    /// <summary>Played bars taken from the fill tracks.</summary>
    public List<int> FilledBars = new();
    public List<string> Warnings = new();
}

public static class Composer
{
    public static ComposedPart Compose(Score score, ReadOnlySpan<PlayedBar> bars, TimeMap map, ArrangementSpec spec)
    {
        ArgumentNullException.ThrowIfNull(score);
        ArgumentNullException.ThrowIfNull(map);
        ArgumentNullException.ThrowIfNull(spec);
        if (spec.Tracks is not { Length: > 0 }) throw new ArgumentException("The arrangement needs at least one track.", nameof(spec));
        foreach (var t in spec.Tracks.Concat(spec.FillTracks ?? []))
        {
            if ((uint)t >= (uint)score.Tracks.Count) throw new ArgumentException($"Track index {t} is out of range.", nameof(spec));
            if (score.Tracks[t].IsPercussion) throw new ArgumentException($"Track '{score.Tracks[t].Name}' is a percussion track.", nameof(spec));
        }

        var part = new ComposedPart { Role = spec.Role };
        var chosen = new int[bars.Length];
        for (int i = 0; i < bars.Length; i++) chosen[i] = FirstWithNotes(score, spec.Tracks, bars[i].Measure);

        if (!spec.KeepSplit && spec.FillTracks is { Length: > 0 } && spec.Role != ArrangementRole.Bass)
        {
            for (int i = 0; i < bars.Length;)
            {
                if (chosen[i] >= 0) { i++; continue; }
                int j = i;
                while (j < bars.Length && chosen[j] < 0) j++;
                double silence = map.ToSeconds(bars[j - 1].PlayStart + bars[j - 1].Length) - map.ToSeconds(bars[i].PlayStart);
                if (silence >= spec.MaxSilenceSeconds)
                {
                    for (int k = i; k < j; k++)
                    {
                        chosen[k] = FirstWithNotes(score, spec.FillTracks, bars[k].Measure);
                        if (chosen[k] >= 0) part.FilledBars.Add(k);
                    }
                }
                i = j;
            }
            if (part.FilledBars.Count > 0 && spec.Role is ArrangementRole.Lead or ArrangementRole.Rhythm) part.Role = ArrangementRole.Combo;
        }

        // the widest tuning among the sources is the instrument
        foreach (var t in spec.Tracks.Concat(spec.FillTracks ?? []))
        {
            var tr = score.Tracks[t];
            if (part.Instrument != null && tr.Tuning.Length <= part.Instrument.Length) continue;
            part.Instrument = tr.Tuning.Reverse().Select(p => p + tr.Capo).ToArray();
        }

        part.Events = Flatten(score, bars, chosen, part.Warnings);
        return part;
    }

    private static int FirstWithNotes(Score score, int[] tracks, int measure)
    {
        foreach (var t in tracks)
            foreach (var v in score.Tracks[t].Measures[measure].Voices)
                foreach (var b in v.Beats)
                    if (b.Notes.Count > 0) return t;
        return -1;
    }

    private static List<PlayEvent> Flatten(Score score, ReadOnlySpan<PlayedBar> bars, int[] chosen, List<string> warnings)
    {
        var events = new SortedDictionary<int, PlayEvent>();
        // sounding note per source string, for ties
        var last = new Dictionary<(int Track, int String), PlayNote>();
        int clashes = 0;
        for (int i = 0; i < bars.Length; i++)
        {
            int ti = chosen[i];
            if (ti < 0) continue;
            var track = score.Tracks[ti];
            var bar = bars[i];
            var voices = track.Measures[bar.Measure].Voices;
            foreach (var (voice, beat) in voices.SelectMany(static (v, n) => v.Beats.Select(b => (n, b))).OrderBy(static x => x.b.Start))
            {
                int start = bar.PlayStart + beat.Start, end = start + beat.Duration;
                foreach (var n in beat.Notes)
                {
                    var key = (ti, (int)n.String);
                    if (n.Tied && last.TryGetValue(key, out var prev) && prev.End >= start - 1)
                    {
                        prev.End = end;
                        continue;
                    }
                    int open = track.Tuning[n.String - 1] + track.Capo;
                    var p = new PlayNote { Start = start, End = end, Source = n, SourceOpen = open, SourceFret = n.Fret, Pitch = open + n.Fret };
                    if (!events.TryGetValue(start, out var e)) events.Add(start, e = new PlayEvent { Start = start, Measure = bar.Measure });
                    if (e.Notes.Any(x => x.SourceOpen == open)) { clashes++; continue; }
                    e.Notes.Add(p);
                    last[key] = p;
                }
            }
        }
        if (clashes > 0) warnings.Add($"{clashes} notes from a second voice clash with a note on the same string and were dropped.");

        var list = events.Values.ToList();
        // a string can only sound one note at a time
        var sounding = new Dictionary<int, PlayNote>();
        foreach (var e in list)
            foreach (var n in e.Notes)
            {
                if (sounding.TryGetValue(n.SourceOpen, out var prev) && prev.End > n.Start) prev.End = n.Start;
                sounding[n.SourceOpen] = n;
            }
        return list;
    }
}
