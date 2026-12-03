using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;

namespace Rocksmith2014.Tabs;

/// <summary>One bar of the unrolled (as-played) timeline.</summary>
public readonly record struct PlayedBar(int Measure, int ScoreStart, int PlayStart, int Length);

public static class Playback
{
    /// <summary>Unrolls repeats and alternative endings. Segno/coda jumps are not handled (score.Warnings is not touched here).</summary>
    public static PlayedBar[] Unroll(Score score)
    {
        var ms = score.Measures;
        var res = new List<PlayedBar>(ms.Count + 16);
        int i = 0, repeatStart = 0, pass = 1, playTick = 0;
        bool jumped = false;
        int guard = ms.Count * 64 + 1024;
        while (i < ms.Count && guard-- > 0)
        {
            var h = ms[i];
            if (h.RepeatOpen && !jumped) { repeatStart = i; pass = 1; }
            jumped = false;
            if (h.RepeatAlternative != 0 && (h.RepeatAlternative & (1 << (pass - 1))) == 0) { i++; continue; }
            res.Add(new PlayedBar(i, h.Start, playTick, h.Length));
            playTick += h.Length;
            if (h.RepeatClose > 0)
            {
                if (pass <= h.RepeatClose) { pass++; i = repeatStart; jumped = true; continue; }
                // a later close without its own open repeats from here
                if (h.RepeatAlternative == 0) { repeatStart = i + 1; pass = 1; }
            }
            i++;
        }
        return res.ToArray();
    }
}

/// <summary>
/// Monotonic piecewise-linear map from playback ticks (960 PPQ, unrolled timeline) to audio seconds.
/// The written tempo map produces one; the aligner will produce a fitted one.
/// </summary>
public sealed class TimeMap
{
    private readonly int[] _ticks;
    private readonly double[] _secs;
    private readonly double[] _slope; // seconds per tick of the segment starting at knot i

    public ReadOnlySpan<int> Ticks => _ticks;
    public ReadOnlySpan<double> Seconds => _secs;

    public TimeMap(int[] ticks, double[] seconds, double tailSecondsPerTick)
    {
        _ticks = ticks;
        _secs = seconds;
        _slope = new double[ticks.Length];
        for (int i = 0; i < ticks.Length - 1; i++)
            _slope[i] = (seconds[i + 1] - seconds[i]) / (ticks[i + 1] - ticks[i]);
        _slope[^1] = tailSecondsPerTick;
    }

    /// <summary>Builds the map from the tempo events written in the score; one knot per bar start / tempo change.</summary>
    public static TimeMap FromWrittenTempo(Score score, ReadOnlySpan<PlayedBar> bars, double startSeconds = 0)
    {
        var tempos = score.Tempos;
        var ticks = new List<int>(bars.Length + 8);
        var secs = new List<double>(bars.Length + 8);
        var spts = new List<double>(bars.Length + 8);

        void Push(int tick, double spt)
        {
            int last = ticks.Count - 1;
            if (last >= 0)
            {
                if (ticks[last] == tick) { spts[last] = spt; return; }
                secs.Add(secs[last] + (tick - ticks[last]) * spts[last]);
            }
            else secs.Add(startSeconds);
            ticks.Add(tick);
            spts.Add(spt);
        }

        static double Spt(double bpm) => 60.0 / (bpm * Ppq.Quarter);

        int end = 0;
        foreach (var bar in bars)
        {
            int ti = 0;
            while (ti + 1 < tempos.Count && tempos[ti + 1].Tick <= bar.ScoreStart) ti++;
            Push(bar.PlayStart, Spt(tempos[ti].Bpm));
            for (int k = ti + 1; k < tempos.Count && tempos[k].Tick < bar.ScoreStart + bar.Length; k++)
                Push(bar.PlayStart + (tempos[k].Tick - bar.ScoreStart), Spt(tempos[k].Bpm));
            end = bar.PlayStart + bar.Length;
        }
        if (ticks.Count == 0) Push(0, Spt(tempos[0].Bpm));
        double tail = spts[^1];
        Push(end, tail);
        return new TimeMap(ticks.ToArray(), secs.ToArray(), tail);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public double ToSeconds(int tick)
    {
        int i = Array.BinarySearch(_ticks, tick);
        if (i < 0) i = Math.Max(~i - 1, 0);
        return _secs[i] + (tick - _ticks[i]) * _slope[i];
    }

    /// <summary>BPM of the segment starting at knot <paramref name="i"/>.</summary>
    public double BpmAt(int i) => 60.0 / (_slope[i] * Ppq.Quarter);
}
