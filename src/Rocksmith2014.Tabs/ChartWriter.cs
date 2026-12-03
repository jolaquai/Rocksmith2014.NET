using System;
using System.Globalization;
using System.Text;

namespace Rocksmith2014.Tabs;

public sealed class ChartMeta
{
    public string Name, Artist, Album, Charter = "Rocksmith2014.NET", MusicStream = "song.ogg";
}

/// <summary>
/// Writes a Clone Hero / YARG .chart file containing metadata, SyncTrack, section events and a single open note
/// where the music starts (songs without any note are not listed by the games).
/// </summary>
public static class ChartWriter
{
    private const int Resolution = 192;
    private const int TicksPerChartTick = Ppq.Quarter / Resolution; // 5

    public static string Write(Score score, ReadOnlySpan<PlayedBar> bars, TimeMap map, ChartMeta meta)
    {
        var sb = new StringBuilder(1024);
        var ci = CultureInfo.InvariantCulture;

        // A lead-in bar (4/4, constant tempo) covers audio before the first bar so chart tick 0 == audio 0.
        double lead = map.Seconds[0];
        int shift = 0;
        if (lead > 0.001) shift = Resolution * 4;

        sb.Append("[Song]\n{\n");
        Kv(sb, "Name", meta.Name ?? score.Title);
        Kv(sb, "Artist", meta.Artist ?? score.Artist);
        Kv(sb, "Album", meta.Album ?? score.Album);
        Kv(sb, "Charter", meta.Charter);
        sb.Append("  Resolution = ").Append(Resolution).Append('\n');
        sb.Append("  Offset = 0\n");
        Kv(sb, "MusicStream", meta.MusicStream);
        sb.Append("}\n[SyncTrack]\n{\n");

        // time signatures
        if (shift != 0)
        {
            sb.Append("  0 = TS 4\n");
            sb.Append("  0 = B ").Append(Bpm1000(240.0 / lead).ToString(ci)).Append('\n');
        }
        int num = 0, den = 0;
        foreach (var bar in bars)
        {
            var h = score.Measures[bar.Measure];
            if (h.Numerator == num && h.Denominator == den) continue;
            num = h.Numerator; den = h.Denominator;
            sb.Append("  ").Append(((bar.PlayStart / TicksPerChartTick) + shift).ToString(ci)).Append(" = TS ").Append(num.ToString(ci));
            if (den != 4) sb.Append(' ').Append(BitOperations_Log2(den).ToString(ci));
            sb.Append('\n');
        }

        // tempo: one B event per knot whose rate differs from the previous
        var ticks = map.Ticks;
        long prev = -1;
        for (int i = 0; i < ticks.Length - 1; i++)
        {
            long b = Bpm1000(map.BpmAt(i));
            if (b == prev && i != 0) continue;
            prev = b;
            sb.Append("  ").Append(((ticks[i] / TicksPerChartTick) + shift).ToString(ci)).Append(" = B ").Append(b.ToString(ci)).Append('\n');
        }

        sb.Append("}\n[Events]\n{\n");
        foreach (var bar in bars)
        {
            var m = score.Measures[bar.Measure].Marker;
            if (string.IsNullOrEmpty(m)) continue;
            sb.Append("  ").Append(((bar.PlayStart / TicksPerChartTick) + shift).ToString(ci)).Append(" = E \"section ").Append(m.Replace('"', '\'')).Append("\"\n");
        }
        sb.Append("}\n");
        foreach (var bar in bars)
        {
            if (!HasNotes(score, bar.Measure)) continue;
            sb.Append("[ExpertSingle]\n{\n  ").Append(((bar.PlayStart / TicksPerChartTick) + shift).ToString(ci)).Append(" = N 7 0\n}\n");
            break;
        }
        return sb.ToString();
    }

    private static bool HasNotes(Score score, int measure)
    {
        foreach (var track in score.Tracks)
            foreach (var voice in track.Measures[measure].Voices)
                foreach (var beat in voice.Beats)
                    if (beat.Notes.Count > 0) return true;
        return false;
    }

    private static long Bpm1000(double bpm) => (long)Math.Round(bpm * 1000.0);

    private static int BitOperations_Log2(int v) => System.Numerics.BitOperations.Log2((uint)v);

    private static void Kv(StringBuilder sb, string k, string v) =>
        sb.Append("  ").Append(k).Append(" = \"").Append((v ?? string.Empty).Replace('"', '\'')).Append("\"\n");
}
