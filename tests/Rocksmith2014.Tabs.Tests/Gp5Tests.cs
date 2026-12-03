using System;
using System.Linq;
using System.IO;
using FluentAssertions;
using Rocksmith2014.Tabs;
using Xunit;

namespace Rocksmith2014.Tabs.Tests;

public class Gp5Tests
{
    private static Score Load(string f) => Gp5Reader.Read(File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, f)));

    [Theory]
    [InlineData("fx50.gp5")]
    [InlineData("fx51.gp5")]
    public void ParsesStructure(string file)
    {
        var s = Load(file);
        s.Title.Should().Be("Fixture");
        s.Artist.Should().Be("Tester");
        s.Measures.Should().HaveCount(5);
        s.Measures[3].Numerator.Should().Be(3);
        s.Measures[0].Marker.Should().Be("Intro");
        s.Measures[4].Marker.Should().Be("Outro");
        s.Measures[0].RepeatOpen.Should().BeTrue();
        s.Measures[2].RepeatClose.Should().Be(1);
        s.Tempos.Should().Equal(new TempoEvent(0, 120), new TempoEvent(5760, 90));
        s.Tracks.Should().ContainSingle();
        s.Tracks[0].Tuning.Should().Equal(64, 59, 55, 50, 45, 40);

        var b = s.Tracks[0].Measures[1].Voices[0].Beats;
        b.Should().HaveCount(4);
        b[1].Notes[0].HammerOn.Should().BeTrue();
        b[1].Notes[0].PalmMute.Should().BeTrue();
        b[1].Notes[0].Fret.Should().Be(2);
        b[1].Start.Should().Be(960);
        s.Tracks[0].Measures[3].Voices[0].Beats.Should().HaveCount(3);
    }

    [Fact]
    public void UnrollsRepeats()
    {
        var s = Load("fx51.gp5");
        var bars = Playback.Unroll(s);
        bars.Select(x => x.Measure).Should().Equal(0, 1, 2, 0, 1, 2, 3, 4);
        bars[3].PlayStart.Should().Be(3 * 3840);
    }

    [Fact]
    public void WrittenTimeMap()
    {
        var s = Load("fx51.gp5");
        var bars = Playback.Unroll(s);
        var map = TimeMap.FromWrittenTempo(s, bars);
        map.ToSeconds(3840).Should().BeApproximately(2.0, 1e-9);
        map.ToSeconds(5760).Should().BeApproximately(3.0, 1e-9);
        map.ToSeconds(2 * 3840).Should().BeApproximately(2.0 + 1.0 + 2 * 60.0 / 90, 1e-9);
        // repeated measure 0 plays at its own (written) tempo again
        map.ToSeconds(3 * 3840).Should().BeApproximately(2.0 + 1.0 + 2 * 60.0 / 90 + 4 * 60.0 / 90, 1e-9);
    }

    [Fact]
    public void ChartSyncTrack()
    {
        var s = Load("fx51.gp5");
        var bars = Playback.Unroll(s);
        var chart = ChartWriter.Write(s, bars, TimeMap.FromWrittenTempo(s, bars), new ChartMeta { MusicStream = "a.ogg" });
        chart.Should().Contain("Resolution = 192");
        chart.Should().Contain("  0 = TS 4\n");
        chart.Should().Contain("  0 = B 120000\n");
        chart.Should().Contain("  1152 = B 90000\n");
        chart.Should().Contain("  4608 = TS 3\n");
        chart.Should().Contain("  5184 = TS 4\n");
        chart.Should().Contain("  0 = E \"section Intro\"");
        chart.Should().Contain("  2304 = E \"section Intro\"");
        chart.Should().Contain("  5184 = E \"section Outro\"");
        chart.Should().EndWith("[ExpertSingle]\n{\n  0 = N 7 0\n}\n");
    }

    [Fact]
    public void MultiTrackTiesTupletsAndEffects()
    {
        var s = Load("fxmulti.gp5");
        s.Warnings.Should().BeEmpty();
        s.Tracks.Select(t => t.IsPercussion).Should().Equal(false, false, true);
        s.Tracks.Select(t => (int)t.Measures[1].Voices[0].Beats[0].Notes[0].Fret).Should().Equal(5, 6, 7);
        s.Tracks.Should().OnlyContain(t => t.Measures[2].Voices[0].Beats.Sum(b => b.Duration) == 3840);
        s.Tempos.Should().HaveCount(2);
        // two closes without an open: the second repeats only what follows the first
        Playback.Unroll(s).Select(b => b.Measure).Should().Equal(0, 1, 0, 1, 2, 2);
    }
}
