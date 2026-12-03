using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Text;

namespace Rocksmith2014.Tabs;

/// <summary>Reads Guitar Pro 5.00 / 5.10 files (also what TuxGuitar exports as .gp5) into a <see cref="Score"/>.</summary>
public static class Gp5Reader
{
    public static Score Read(ReadOnlySpan<byte> data)
    {
        var r = new Cur(data);
        return ReadSong(ref r);
    }

    public static Score ReadFile(string path) => Read(System.IO.File.ReadAllBytes(path));

    private const int FretsPerTrack = 2 * 8;
    // 9 * 7 * 11 * 13: keeps every GP tuplet exact while accumulating beat positions
    private const long Fine = 9009;

    private ref struct Cur
    {
        private readonly ReadOnlySpan<byte> _d;
        public int Pos;
        public readonly int Length => _d.Length;
        public Cur(ReadOnlySpan<byte> d) { _d = d; Pos = 0; }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void Skip(int n)
        {
            Pos += n;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public byte U8() => _d[Pos++];
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public sbyte I8() => (sbyte)_d[Pos++];
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public bool Bool() => _d[Pos++] != 0;
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public short I16() { var v = BinaryPrimitives.ReadInt16LittleEndian(_d.Slice(Pos)); Pos += 2; return v; }
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public int I32() { var v = BinaryPrimitives.ReadInt32LittleEndian(_d.Slice(Pos)); Pos += 4; return v; }

        /// <summary>1-byte length, then a fixed field of <paramref name="field"/> bytes.</summary>
        public string ByteSizeString(int field)
        {
            int size = U8();
            var s = Encoding.Latin1.GetString(_d.Slice(Pos, Math.Min(size, field)));
            Pos += field;
            return s;
        }

        public string IntSizeString()
        {
            int n = I32();
            var s = Encoding.Latin1.GetString(_d.Slice(Pos, n));
            Pos += n;
            return s;
        }

        public string IntByteSizeString()
        {
            int n = I32();
            return ByteSizeString(n - 1);
        }
    }

    private static Score ReadSong(ref Cur r)
    {
        string version = r.ByteSizeString(30);
        int minor;
        if (version.EndsWith("v5.00", StringComparison.Ordinal)) minor = 0;
        else if (version.EndsWith("v5.10", StringComparison.Ordinal)) minor = 10;
        else throw new NotSupportedException($"Unsupported Guitar Pro version: '{version}'. Only 5.00 and 5.10 are supported by the GP5 reader.");
        bool v50 = minor == 0;

        var score = new Score();
        score.Title = r.IntByteSizeString();
        score.Subtitle = r.IntByteSizeString();
        score.Artist = r.IntByteSizeString();
        score.Album = r.IntByteSizeString();
        r.IntByteSizeString(); // words
        r.IntByteSizeString(); // music
        r.IntByteSizeString(); // copyright
        score.Tabber = r.IntByteSizeString();
        r.IntByteSizeString(); // instructions
        for (int n = r.I32(); n > 0; n--) r.IntByteSizeString();

        // lyrics
        r.I32();
        for (int i = 0; i < 5; i++) { r.I32(); r.IntSizeString(); }

        // RSE master effect
        if (!v50) { r.I32(); r.I32(); r.Skip(11); }

        // page setup
        r.Skip(6 * 4 + 4 + 2);
        for (int i = 0; i < 10; i++) r.IntByteSizeString();

        r.IntByteSizeString(); // tempo name
        int tempo = r.I32();
        if (!v50) r.Skip(1); // hide tempo
        r.I8(); // key
        r.I32(); // octave
        r.Skip(64 * 12); // midi channels
        r.Skip(19 * 2); // directions
        r.I32(); // master reverb
        int measureCount = r.I32();
        int trackCount = r.I32();

        score.Tempos.Add(new TempoEvent(0, tempo));
        ReadMeasureHeaders(ref r, score, measureCount);
        for (int i = 0; i < trackCount; i++) score.Tracks.Add(ReadTrack(ref r, i == 0, v50));
        r.Skip(v50 ? 2 : 1);
        ReadMeasures(ref r, score, v50);
        // the last line break byte is optional
        if (r.Pos < r.Length - 1 || r.Pos > r.Length + 1)
            score.Warnings.Add($"Parser ended at byte {r.Pos} of {r.Length}; the file is likely misread.");

        // tempo events arrive measure-major, track-minor: order by tick, equal ticks -> last one wins
        var ev = score.Tempos;
        var sorted = new List<TempoEvent>(ev.Count);
        foreach (var e in ev.OrderBy(static e => e.Tick))
        {
            if (sorted.Count > 0 && sorted[^1].Tick == e.Tick) sorted[^1] = e;
            else sorted.Add(e);
        }
        score.Tempos = sorted;
        return score;
    }

    private static void ReadMeasureHeaders(ref Cur r, Score score, int count)
    {
        int start = 0;
        MeasureHeader prev = null;
        for (int i = 0; i < count; i++)
        {
            if (prev != null) r.Skip(1);
            int flags = r.U8();
            var h = new MeasureHeader { Index = i, Start = start };
            h.Numerator = (flags & 1) != 0 ? r.I8() : prev.Numerator;
            h.Denominator = (flags & 2) != 0 ? r.I8() : prev.Denominator;
            h.RepeatOpen = (flags & 4) != 0;
            if ((flags & 8) != 0) h.RepeatClose = Math.Max(r.I8() - 1, 0);
            if ((flags & 32) != 0) { h.Marker = r.IntByteSizeString(); r.Skip(4); }
            if ((flags & 64) != 0) r.Skip(2);
            if ((flags & 16) != 0) h.RepeatAlternative = r.U8();
            if ((flags & 3) != 0) r.Skip(4);
            if ((flags & 16) == 0) r.Skip(1);
            r.Skip(1); // triplet feel
            score.Measures.Add(h);
            start += h.Length;
            prev = h;
        }
    }

    private static Track ReadTrack(ref Cur r, bool first, bool v50)
    {
        if (first || v50) r.Skip(1);
        var t = new Track();
        int flags = r.U8();
        t.IsPercussion = (flags & 1) != 0;
        t.Name = r.ByteSizeString(40);
        int strings = r.I32();
        t.Tuning = new int[strings];
        for (int i = 0; i < 7; i++)
        {
            int v = r.I32();
            if (i < strings) t.Tuning[i] = v;
        }
        r.I32(); // port
        if (r.I32() == 10) t.IsPercussion = true; // 1-based channel
        r.I32(); // effect channel
        r.I32(); // fret count
        t.Capo = r.I32();
        r.Skip(4); // color
        r.Skip(2 + 1 + 1 + 1 + 4 + 4 + 4 + 12);
        // RSE instrument
        r.Skip(12);
        if (v50) r.Skip(3); else r.Skip(4);
        if (!v50)
        {
            r.Skip(4); // equalizer
            r.IntByteSizeString(); r.IntByteSizeString();
        }
        return t;
    }

    private static void ReadMeasures(ref Cur r, Score score, bool v50)
    {
        // last fret per [track, voice, string] for tied notes
        int fretCount = score.Tracks.Count * FretsPerTrack;
        Span<byte> lastFrets = fretCount <= 2048 ? stackalloc byte[fretCount] : new byte[fretCount];
        lastFrets.Clear();
        for (int mi = 0; mi < score.Measures.Count; mi++)
        {
            var header = score.Measures[mi];
            for (int ti = 0; ti < score.Tracks.Count; ti++)
            {
                var track = score.Tracks[ti];
                var lastFret = lastFrets.Slice(ti * FretsPerTrack, FretsPerTrack);
                var md = new MeasureData();
                track.Measures.Add(md);
                for (int vi = 0; vi < 2; vi++)
                {
                    var voice = md.Voices[vi];
                    int beats = r.I32();
                    long pos = 0;
                    for (int b = 0; b < beats; b++)
                        pos += ReadBeat(ref r, score, track, voice, vi, header, pos, v50, lastFret);
                }
                r.Skip(1); // line break
            }
        }
    }

    /// <summary>Reads one beat and returns its length in 1/<see cref="Fine"/> ticks.</summary>
    private static long ReadBeat(ref Cur r, Score score, Track track, Voice voice, int vi, MeasureHeader header, long pos, bool v50, scoped Span<byte> lastFret)
    {
        int flags = r.U8();
        int status = 1;
        if ((flags & 64) != 0) status = r.U8();
        long dur = (Ppq.Whole >> (r.I8() + 2)) * Fine;
        if ((flags & 1) != 0) dur = dur * 3 / 2;
        if ((flags & 32) != 0)
        {
            int enters = r.I32();
            int times = enters switch { 3 => 2, 5 or 6 or 7 => 4, 9 or 10 or 11 or 12 or 13 => 8, _ => 0 };
            if (times != 0) dur = dur * times / enters;
        }

        int start = (int)(pos / Fine);
        var beat = new Beat { Start = start, Duration = (int)((pos + dur) / Fine) - start, IsRest = status == 2 };
        if ((flags & 2) != 0) beat.ChordName = ReadChord(ref r);
        if ((flags & 4) != 0) beat.Text = r.IntByteSizeString();
        if ((flags & 8) != 0) ReadBeatEffects(ref r);
        if ((flags & 16) != 0) ReadMixTableChange(ref r, score, header.Start + start, v50);

        int stringFlags = r.U8();
        for (int s = 1; s <= track.Tuning.Length; s++)
            if ((stringFlags & (1 << (7 - s))) != 0)
                beat.Notes.Add(ReadNote(ref r, (byte)s, vi, lastFret));

        int flags2 = r.I16();
        if ((flags2 & 2048) != 0) r.Skip(1);

        if (status != 0) voice.Beats.Add(beat); // status 0 = empty beat, takes no time
        return status == 0 ? 0 : dur;
    }

    private static string ReadChord(ref Cur r)
    {
        if (!r.Bool())
        {
            // old format
            string name = r.IntByteSizeString();
            if (r.I32() != 0) r.Skip(6 * 4);
            return name;
        }
        r.Skip(1 + 3 + 1 + 1 + 1 + 4 + 4 + 1); // sharp, blank, root, type, ext, bass, tonality, add
        string n = r.ByteSizeString(22);
        r.Skip(1 + 1 + 1 + 4 + 7 * 4); // fifth, ninth, eleventh, first fret, frets
        r.Skip(1 + 5 + 5 + 5 + 7 + 1 + 7 + 1); // barres, omissions, blank, fingerings, show
        return n;
    }

    private static void ReadBeatEffects(ref Cur r)
    {
        int f1 = r.U8();
        int f2 = r.U8();
        if ((f1 & 32) != 0) r.Skip(1);
        if ((f2 & 4) != 0) ReadBend(ref r);
        if ((f1 & 64) != 0) r.Skip(2);
        if ((f2 & 2) != 0) r.Skip(1);
    }

    private static BendPoint[] ReadBend(ref Cur r)
    {
        r.Skip(1 + 4);
        int n = r.I32();
        if (n == 0) return null;
        var pts = new BendPoint[n];
        for (int i = 0; i < n; i++)
        {
            int pos = r.I32();
            int val = r.I32();
            r.Skip(1);
            pts[i] = new BendPoint(pos, val);
        }
        return pts;
    }

    private static void ReadMixTableChange(ref Cur r, Score score, int tick, bool v50)
    {
        r.Skip(1); // instrument
        r.Skip(12); // rse instrument: instrument, unknown, soundbank
        r.Skip(v50 ? 3 : 4); // effect number
        if (v50) r.Skip(1);
        sbyte volume = r.I8(), balance = r.I8(), chorus = r.I8(), reverb = r.I8(), phaser = r.I8(), tremolo = r.I8();
        r.IntByteSizeString();
        int tempo = r.I32();
        // instrument >= 0 has no duration byte
        if (volume >= 0) r.Skip(1);
        if (balance >= 0) r.Skip(1);
        if (chorus >= 0) r.Skip(1);
        if (reverb >= 0) r.Skip(1);
        if (phaser >= 0) r.Skip(1);
        if (tremolo >= 0) r.Skip(1);
        if (tempo >= 0)
        {
            r.Skip(1);
            if (!v50) r.Skip(1);
            score.Tempos.Add(new TempoEvent(tick, tempo));
        }
        r.Skip(1); // flags
        r.Skip(1); // wah
        if (!v50) { r.IntByteSizeString(); r.IntByteSizeString(); }
    }

    private static Note ReadNote(ref Cur r, byte str, int vi, scoped Span<byte> lastFret)
    {
        int flags = r.U8();
        var n = new Note { String = str, Ghost = (flags & 4) != 0, Accent = (flags & 64) != 0 };
        int type = 1;
        if ((flags & 32) != 0) type = r.U8();
        if ((flags & 16) != 0) r.Skip(1);
        if ((flags & 32) != 0)
        {
            int fret = r.I8();
            if (type == 2) { n.Tied = true; fret = lastFret[vi * 8 + str]; }
            n.Fret = (byte)((uint)fret < 100u ? fret : 0);
            n.Dead = type == 3;
        }
        if ((flags & 128) != 0) r.Skip(2);
        if ((flags & 1) != 0) r.Skip(8);
        r.Skip(1); // flags2
        if ((flags & 8) != 0) ReadNoteEffects(ref r, n);
        lastFret[vi * 8 + str] = n.Fret;
        return n;
    }

    private static void ReadNoteEffects(ref Cur r, Note n)
    {
        int f1 = r.U8();
        int f2 = r.U8();
        n.HammerOn = (f1 & 2) != 0;
        n.LetRing = (f1 & 8) != 0;
        n.Staccato = (f2 & 1) != 0;
        n.PalmMute = (f2 & 2) != 0;
        n.Vibrato = (f2 & 64) != 0;
        if ((f1 & 1) != 0) n.Bend = ReadBend(ref r);
        if ((f1 & 16) != 0) r.Skip(5); // grace
        if ((f2 & 4) != 0) r.Skip(1); // tremolo picking
        if ((f2 & 8) != 0) n.Slides = (SlideKind)r.U8();
        if ((f2 & 16) != 0)
        {
            int h = r.I8();
            n.Harmonic = (HarmonicKind)h;
            if (h == 2) r.Skip(3);
            else if (h == 3) r.Skip(1);
        }
        if ((f2 & 32) != 0) r.Skip(2); // trill
    }
}
