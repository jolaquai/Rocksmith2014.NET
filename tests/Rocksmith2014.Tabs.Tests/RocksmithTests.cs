using System.Collections.Generic;
using System.Linq;
using FluentAssertions;
using Rocksmith2014.Tabs;
using Xunit;
using Processing = Rocksmith2014.XML.Processing;

namespace Rocksmith2014.Tabs.Tests;

public class RocksmithTests
{
    private static readonly int[] EightString = [63, 58, 54, 49, 44, 39, 34, 29];

    // one 4/4 bar of quarter notes per entry; (string 1 = highest, fret)
    private static Track MakeTrack(params (int String, int Fret)[][] bars) => new()
    {
        Name = "t",
        Tuning = EightString,
        Measures = bars.Select(static bar =>
        {
            var md = new MeasureData();
            for (int i = 0; i < bar.Length; i++)
                md.Voices[0].Beats.Add(new Beat { Start = i * Ppq.Quarter, Duration = Ppq.Quarter, Notes = [new Note { String = (byte)bar[i].String, Fret = (byte)bar[i].Fret }] });
            return md;
        }).ToList()
    };

    private static Score MakeScore(params Track[] tracks)
    {
        var s = new Score { Title = "T", Artist = "A", Tracks = tracks.ToList(), Tempos = [new TempoEvent(0, 120)] };
        for (int i = 0; i < tracks[0].Measures.Count; i++) s.Measures.Add(new MeasureHeader { Index = i, Start = i * 3840 });
        return s;
    }

    private static RocksmithPart Export(Score s, ArrangementSpec spec)
    {
        var bars = Playback.Unroll(s);
        return RocksmithExporter.Export(s, bars, TimeMap.FromWrittenTempo(s, bars, 10), spec, new SongInfo());
    }

    [Fact]
    public void LowStringsKeepFretsAndRetune()
    {
        var s = MakeScore(MakeTrack([(8, 0), (8, 3), (7, 5), (3, 2)]));
        var res = Export(s, new ArrangementSpec { Role = ArrangementRole.Rhythm, Tracks = [0] });
        res.Fingering.Window.Should().Be(0);
        res.Fingering.Offsets.Select(o => (int)o).Should().Equal(-11, -11, -11, -11, -10, -10);
        res.Fingering.Moved.Should().Be(0);
        res.Fingering.PitchShift.Should().Be(10);
        res.Arrangement.Levels[0].Notes.Select(n => (int)n.Fret).Should().Equal(0, 3, 5, 2);
        res.Arrangement.Levels[0].Notes.Select(n => (int)n.String).Should().Equal(0, 0, 1, 5);
        Processing.ArrangementChecker.checkInstrumental(res.Arrangement).Select(static x => x.ToString()).Should().BeEmpty();

        var shifted = Export(s, new ArrangementSpec { Role = ArrangementRole.Rhythm, Tracks = [0], PitchShifted = true });
        shifted.Arrangement.MetaData.Tuning.Strings.Select(o => (int)o).Should().Equal(-1, -1, -1, -1, 0, 0);
        shifted.Fingering.Moved.Should().Be(0);
    }

    [Fact]
    public void NotesOutsideTheWindowAreRefingeredAtTheSamePitch()
    {
        // mostly low material and one note on the highest string
        var s = MakeScore(MakeTrack([(8, 0), (7, 0), (1, 5), (8, 1)]));
        var res = Export(s, new ArrangementSpec { Role = ArrangementRole.Rhythm, Tracks = [0] });
        res.Fingering.Window.Should().Be(0);
        res.Fingering.Moved.Should().BeGreaterThan(0);
        res.Fingering.Octaved.Should().Be(0);
        var open = res.Fingering.Open;
        res.Arrangement.Levels[0].Notes.Select(n => open[n.String] + n.Fret).Should().Equal(29, 34, 68, 30);
    }

    [Fact]
    public void PitchShiftedVariantKeepsPitchesOnAWideTuning()
    {
        var track = MakeTrack([(8, 0), (8, 3), (3, 5), (3, 7)]);
        track.Tuning = [63, 58, 54, 49, 44, 39, 34, 22];
        var res = Export(MakeScore(track), new ArrangementSpec { Role = ArrangementRole.Rhythm, Tracks = [0], PitchShifted = true });
        var offsets = res.Arrangement.MetaData.Tuning.Strings.Select(o => (int)o).ToArray();
        offsets.Should().OnlyContain(o => o >= -8 && o <= 0);
        int[] standard = [40, 45, 50, 55, 59, 64];
        res.Arrangement.Levels[0].Notes.Select(n => standard[n.String] + offsets[n.String] + n.Fret - res.Fingering.PitchShift)
            .Should().Equal(22, 25, 59, 61);
    }

    [Fact]
    public void LongSilenceTurnsLeadIntoCombo()
    {
        var full = Enumerable.Repeat(new[] { (8, 0), (8, 0), (8, 0), (8, 0) }, 12).ToArray();
        var sparse = full.Select((b, i) => i is 0 ? new[] { (3, 5) } : []).ToArray();
        var s = MakeScore(MakeTrack(sparse), MakeTrack(full));
        var spec = new ArrangementSpec { Role = ArrangementRole.Lead, Tracks = [0], FillTracks = [1] };

        var combo = Export(s, spec);
        combo.Composition.Role.Should().Be(ArrangementRole.Combo);
        combo.Composition.FilledBars.Should().Equal(Enumerable.Range(1, 11));
        combo.Arrangement.MetaData.Arrangement.Should().Be("Combo");

        spec.KeepSplit = true;
        var lead = Export(s, spec);
        lead.Composition.Role.Should().Be(ArrangementRole.Lead);
        lead.Arrangement.Levels[0].Notes.Should().ContainSingle();
    }
}
