using System;
using System.Collections.Generic;
using System.Linq;

namespace Rocksmith2014.Tabs;

public sealed class FingeringResult
{
    /// <summary>Lowest instrument string of the chosen window.</summary>
    public int Window;
    /// <summary>Open pitches of the Rocksmith strings, lowest first.</summary>
    public int[] Open;
    /// <summary>Semitone offsets from standard tuning, as written to the arrangement.</summary>
    public short[] Offsets;
    /// <summary>Upward shift that makes it playable on a standard-range instrument with a pitch pedal; 0 = not needed.</summary>
    public int PitchShift;
    public int Total, Moved, Octaved, Dropped, Awkward;
    public List<string> Issues = new();
}

/// <summary>Maps an arbitrary instrument onto the 6 (bass: 4) strings of Rocksmith.</summary>
public static class Fingering
{
    private const int MaxFret = 24;
    private const int MaxSpan = 5;
    private const int MaxCandidates = 24;

    private static ReadOnlySpan<int> GuitarStandard => [40, 45, 50, 55, 59, 64];
    private static ReadOnlySpan<int> BassStandard => [28, 33, 38, 43];

    private readonly record struct Cand(int[] Strings, int[] Frets, float Cost, float Position, float Center);

    /// <summary>Assigns <see cref="PlayNote.String"/> and <see cref="PlayNote.Fret"/> for every note of the part.</summary>
    public static FingeringResult Apply(ComposedPart part, TimeMap map, int window = -1, int maxSlack = 8)
    {
        ArgumentNullException.ThrowIfNull(part);
        ArgumentOutOfRangeException.ThrowIfNegative(maxSlack);
        ArgumentNullException.ThrowIfNull(map);
        var std = part.Role == ArrangementRole.Bass ? BassStandard : GuitarStandard;
        int width = std.Length;
        var inst = part.Instrument;
        int windows = Math.Max(inst.Length - width, 0) + 1;
        if (window >= windows) throw new ArgumentOutOfRangeException(nameof(window));

        var res = new FingeringResult();
        if (window < 0)
        {
            long best = long.MaxValue;
            for (int lo = 0; lo < windows; lo++)
            {
                long c = WindowCost(part, OpenStrings(inst, lo, std));
                if (c < best) { best = c; window = lo; }
            }
        }
        res.Window = window;
        var open = res.Open = OpenStrings(inst, window, std);
        res.Offsets = new short[width];
        for (int i = 0; i < width; i++) res.Offsets[i] = (short)(open[i] - std[i]);

        var events = part.Events;
        var forced = new List<double>();
        var times = new double[events.Count];
        for (int i = 0; i < events.Count; i++)
        {
            times[i] = map.ToSeconds(events[i].Start);
            res.Total += events[i].Notes.Count;
            bool all = true;
            foreach (var n in events[i].Notes)
            {
                int s = Array.IndexOf(open, n.SourceOpen);
                if (s >= 0) continue;
                all = false;
                int p = n.Pitch;
                while (p < open[0]) p += 12;
                while (p > open[^1] + MaxFret) p -= 12;
                if (p != n.Pitch)
                {
                    res.Octaved++;
                    res.Issues.Add($"measure {events[i].Measure + 1}: pitch {n.Pitch} is outside the strings, moved by {(p - n.Pitch) / 12:+0;-0} octave(s)");
                    n.Pitch = p;
                }
            }
            if (!all) forced.Add(times[i]);
        }

        // events near a forced move may be re-fingered too, so the hand can follow
        var cands = new Cand[events.Count][];
        for (int i = 0, f = 0; i < events.Count; i++)
        {
            while (f < forced.Count && forced[f] < times[i] - 1.5) f++;
            bool flexible = f < forced.Count && forced[f] <= times[i] + 1.5;
            cands[i] = Candidates(events[i], open, flexible, res);
        }

        Solve(events, times, cands, open, res);
        res.PitchShift = ShiftFor(events, res.Offsets, maxSlack);
        return res;
    }

    private static int[] OpenStrings(int[] inst, int lo, ReadOnlySpan<int> std)
    {
        var open = new int[std.Length];
        for (int i = 0; i < std.Length; i++)
        {
            // an instrument with fewer strings than Rocksmith is padded in standard intervals
            open[i] = lo + i < inst.Length ? inst[lo + i] : inst[^1] + std[i] - std[inst.Length - 1 - lo];
        }
        return open;
    }

    private static long WindowCost(ComposedPart part, int[] open)
    {
        long cost = 0;
        foreach (var e in part.Events)
            foreach (var n in e.Notes)
            {
                if (Array.IndexOf(open, n.SourceOpen) >= 0) continue;
                cost += n.Pitch < open[0] || n.Pitch > open[^1] + MaxFret ? 100 : 1;
            }
        return cost;
    }

    private static Cand[] Candidates(PlayEvent e, int[] open, bool flexible, FingeringResult res)
    {
        Span<int> strings = stackalloc int[6];
        Span<int> frets = stackalloc int[6];
        while (true)
        {
            var notes = e.Notes;
            if (!flexible) return [Written(notes, open)];

            var list = new List<Cand>();
            if (notes.Count <= open.Length)
            {
                Search(notes, open, 0, 0, strings[..notes.Count], frets[..notes.Count], list, MaxSpan);
                if (list.Count == 0) Search(notes, open, 0, 0, strings[..notes.Count], frets[..notes.Count], list, MaxFret);
            }
            if (list.Count > 0)
            {
                list.Sort(static (a, b) => a.Cost.CompareTo(b.Cost));
                if (list.Count > MaxCandidates) list.RemoveRange(MaxCandidates, list.Count - MaxCandidates);
                return list.ToArray();
            }

            // unplayable as a whole: try the highest note an octave down, else drop a doubled pitch class or the highest note
            var top = notes.MaxBy(static n => n.Pitch);
            if (notes.Count <= open.Length && top.Pitch - 12 >= open[0] && !notes.Any(n => n.Pitch == top.Pitch - 12))
            {
                top.Pitch -= 12;
                res.Octaved++;
                res.Issues.Add($"measure {e.Measure + 1}: chord does not fit, moved pitch {top.Pitch + 12} down an octave");
                continue;
            }
            var drop = notes.GroupBy(static n => n.Pitch % 12).Where(static g => g.Count() > 1).Select(static g => g.MaxBy(static n => n.Pitch)).FirstOrDefault()
                ?? top;
            notes.Remove(drop);
            res.Dropped++;
            res.Issues.Add($"measure {e.Measure + 1}: chord does not fit, dropped pitch {drop.Pitch}");
        }
    }

    private static void Search(List<PlayNote> notes, int[] open, int index, int used, scoped Span<int> strings, scoped Span<int> frets, List<Cand> list, int maxSpan)
    {
        if (index == notes.Count)
        {
            int min = int.MaxValue, max = 0;
            float cost = 0, center = 0;
            for (int i = 0; i < index; i++)
            {
                int f = frets[i];
                if (f > 0) { min = Math.Min(min, f); max = Math.Max(max, f); }
                center += strings[i];
                var n = notes[i];
                if (open[strings[i]] != n.SourceOpen || f != n.SourceFret) cost += 1;
                if (f > 17) cost += 0.2f * (f - 17);
            }
            int span = max == 0 ? 0 : max - min;
            if (span > maxSpan) return;
            cost += span * 0.3f + Math.Max(span - 3, 0) * 1.5f;
            list.Add(new Cand(strings.ToArray(), frets.ToArray(), cost, max == 0 ? -1 : min, center / index));
            return;
        }
        var note = notes[index];
        for (int s = 0; s < open.Length; s++)
        {
            if ((used & (1 << s)) != 0) continue;
            // a muted note has no pitch to preserve
            int fret = note.Source.Dead ? note.SourceFret : note.Pitch - open[s];
            if ((uint)fret > MaxFret) continue;
            strings[index] = s;
            frets[index] = fret;
            Search(notes, open, index + 1, used | (1 << s), strings, frets, list, maxSpan);
        }
    }

    private static Cand Written(List<PlayNote> notes, int[] open)
    {
        var s = new int[notes.Count];
        var f = new int[notes.Count];
        int min = int.MaxValue;
        float center = 0;
        for (int i = 0; i < notes.Count; i++)
        {
            s[i] = Array.IndexOf(open, notes[i].SourceOpen);
            f[i] = notes[i].SourceFret;
            if (f[i] > 0) min = Math.Min(min, f[i]);
            center += s[i];
        }
        return new Cand(s, f, 0, min == int.MaxValue ? -1 : min, center / Math.Max(notes.Count, 1));
    }

    private static void Solve(List<PlayEvent> events, double[] times, Cand[][] cands, int[] open, FingeringResult res)
    {
        int n = events.Count;
        if (n == 0) return;
        var back = new int[n][];
        Span<float> prevCost = stackalloc float[MaxCandidates], cost = stackalloc float[MaxCandidates];
        // hand position per state; open-only states inherit it
        Span<float> prevPos = stackalloc float[MaxCandidates], pos = stackalloc float[MaxCandidates];
        for (int i = 0; i < n; i++)
        {
            var cur = cands[i];
            back[i] = new int[cur.Length];
            float weight = i == 0 ? 0 : 0.3f * (1 + 0.25f / (float)Math.Max(times[i] - times[i - 1], 0.1));
            for (int c = 0; c < cur.Length; c++)
            {
                float best = i == 0 ? 0 : float.MaxValue;
                float inherited = -1;
                for (int p = 0; i > 0 && p < cands[i - 1].Length; p++)
                {
                    float v = prevCost[p] + Math.Abs(cur[c].Center - cands[i - 1][p].Center) * 0.15f;
                    if (cur[c].Position >= 0 && prevPos[p] >= 0) v += Math.Abs(cur[c].Position - prevPos[p]) * weight;
                    if (v < best) { best = v; back[i][c] = p; inherited = prevPos[p]; }
                }
                cost[c] = best + cur[c].Cost;
                pos[c] = cur[c].Position >= 0 ? cur[c].Position : inherited;
            }
            cost.CopyTo(prevCost);
            pos.CopyTo(prevPos);
        }

        int at = 0;
        for (int c = 1; c < cands[n - 1].Length; c++)
            if (prevCost[c] < prevCost[at]) at = c;
        for (int i = n - 1; i >= 0; at = back[i][at], i--)
        {
            var chosen = cands[i][at];
            var notes = events[i].Notes;
            for (int k = 0; k < notes.Count; k++)
            {
                notes[k].String = chosen.Strings[k];
                notes[k].Fret = chosen.Frets[k];
            }
        }

        float hand = -1;
        double handTime = 0;
        for (int i = 0; i < n; i++)
        {
            var notes = events[i].Notes;
            int min = int.MaxValue, max = 0;
            bool changed = false;
            foreach (var note in notes)
            {
                if (open[note.String] != note.SourceOpen || note.Fret != note.SourceFret) { res.Moved++; changed = true; }
                if (note.Fret > 0) { min = Math.Min(min, note.Fret); max = Math.Max(max, note.Fret); }
            }
            if (max == 0) continue;
            bool stretch = max - min > MaxSpan;
            bool jump = changed && hand >= 0 && Math.Abs(min - hand) > 7 && times[i] - handTime < 0.2;
            if (changed && (stretch || jump))
            {
                res.Awkward++;
                res.Issues.Add($"measure {events[i].Measure + 1}: {(stretch ? $"stretch over {max - min} frets" : $"jump from fret {hand} to {min}")}");
            }
            hand = min;
            handTime = times[i];
        }
    }

    private static int ShiftFor(List<PlayEvent> events, short[] offsets, int maxSlack)
    {
        Span<bool> used = stackalloc bool[offsets.Length];
        foreach (var e in events)
            foreach (var n in e.Notes)
                used[n.String] = true;
        int highest = int.MinValue, lowest = int.MaxValue;
        for (int i = 0; i < offsets.Length; i++)
        {
            if (!used[i]) continue;
            highest = Math.Max(highest, offsets[i]);
            lowest = Math.Min(lowest, offsets[i]);
        }
        if (lowest == int.MaxValue || lowest >= -maxSlack) return 0;
        // up to standard where that costs nothing, further only to respect the slack limit
        return Math.Max(-highest, -maxSlack - lowest);
    }

    /// <summary>The instrument to re-finger for when the chart is shifted up by <paramref name="shift"/>.</summary>
    internal static int[] ShiftedInstrument(FingeringResult f, ArrangementRole role, int shift)
    {
        var std = role == ArrangementRole.Bass ? BassStandard : GuitarStandard;
        var open = new int[f.Open.Length];
        // strings that would end up above standard are tuned to standard instead
        for (int i = 0; i < open.Length; i++) open[i] = std[i] + Math.Min(f.Offsets[i] + shift, 0) - shift;
        return open;
    }
}
