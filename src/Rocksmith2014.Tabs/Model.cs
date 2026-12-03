using System;
using System.Collections.Generic;

namespace Rocksmith2014.Tabs;

/// <summary>Guitar-Pro-compatible tick resolution (ticks per quarter note).</summary>
public static class Ppq
{
    public const int Quarter = 960;
    public const int Whole = Quarter * 4;
}

[Flags]
public enum SlideKind : byte
{
    None = 0,
    Shift = 1,
    Legato = 2,
    OutDown = 4,
    OutUp = 8,
    InBelow = 16,
    InAbove = 32
}

public enum HarmonicKind : byte
{
    None = 0,
    Natural = 1,
    Artificial = 2,
    Tapped = 3,
    Pinch = 4,
    Semi = 5
}

public readonly record struct BendPoint(int Position, int Value);

public sealed class Note
{
    /// <summary>1 = highest-pitched string.</summary>
    public byte String;
    public byte Fret;
    public bool Tied;
    public bool Dead;
    public bool Ghost;
    public bool Accent;
    public bool HammerOn;
    public bool LetRing;
    public bool PalmMute;
    public bool Staccato;
    public bool Tapped;
    public bool Vibrato;
    public SlideKind Slides;
    public HarmonicKind Harmonic;
    public BendPoint[] Bend;

    public Note Clone() => (Note)MemberwiseClone();
}

public sealed class Beat
{
    /// <summary>Ticks from the start of the measure.</summary>
    public int Start;
    public int Duration;
    public bool IsRest;
    public string ChordName;
    public string Text;
    public List<Note> Notes = new(2);
}

public sealed class Voice
{
    public List<Beat> Beats = new();
}

public sealed class MeasureData
{
    public Voice[] Voices = { new(), new() };
}

public sealed class Track
{
    public string Name;
    public bool IsPercussion;
    /// <summary>MIDI pitch of each string, index 0 = string 1 (highest).</summary>
    public int[] Tuning;
    public int Capo;
    public List<MeasureData> Measures = new();
}

public sealed class MeasureHeader
{
    public int Index;
    /// <summary>Linear (non-unrolled) start tick.</summary>
    public int Start;
    public int Numerator = 4;
    public int Denominator = 4;
    public bool RepeatOpen;
    /// <summary>Number of additional passes when this measure closes a repeat; 0 = none.</summary>
    public int RepeatClose;
    /// <summary>Bitmask of passes (bit 0 = first pass) this alternative ending plays on; 0 = not an ending.</summary>
    public int RepeatAlternative;
    public string Marker;

    public int Length
    {
        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)]
        get => Numerator * (Ppq.Whole / Denominator);
    }
}

public readonly record struct TempoEvent(int Tick, double Bpm);

public sealed class Score
{
    public string Title, Subtitle, Artist, Album, Tabber;
    public List<MeasureHeader> Measures = new();
    public List<Track> Tracks = new();
    /// <summary>Tempo events on the linear tick axis, sorted, first is always at tick 0.</summary>
    public List<TempoEvent> Tempos = new();
    public List<string> Warnings = new();
}
