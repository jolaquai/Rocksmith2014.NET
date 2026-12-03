using System;
using System.IO;
using System.Linq;
using FluentAssertions;
using FluentAssertions.Execution;
using Rocksmith2014.Tabs;
using Xunit;

namespace Rocksmith2014.Tabs.Tests;

public class RealFileTests
{
    private static readonly string Root = Path.Combine(AppContext.BaseDirectory, "Real");

    public static TheoryData<string> Files()
    {
        string[] files = Directory.Exists(Root)
            ? [.. Directory.GetFiles(Root, "*", SearchOption.AllDirectories).Where(static f => Path.GetExtension(f) is ".gp" or ".gp5")]
            : [];
        // an empty theory counts as a failure, even with SkipTestWithoutData
        return new(files.Length == 0 ? [""] : files.Select(f => Path.GetRelativePath(Root, f)));
    }

    [Theory]
    [MemberData(nameof(Files))]
    public void ParsesWithSaneOutput(string file)
    {
        Assert.SkipWhen(file.Length == 0, "No .gp or .gp5 files in Real/.");
        var path = Path.Combine(Root, file);
        var s = file.EndsWith(".gp5", StringComparison.Ordinal) ? Gp5Reader.ReadFile(path) : GpifReader.ReadFile(path);
        using var scope = new AssertionScope();
        s.Warnings.Should().BeEmpty();
        s.Measures.Should().NotBeEmpty();
        s.Tracks.Should().NotBeEmpty();
        s.Tempos.Should().OnlyContain(t => t.Bpm >= 20 && t.Bpm <= 400);

        foreach (var t in s.Tracks)
        {
            t.Measures.Should().HaveCount(s.Measures.Count);
            for (int m = 0; m < t.Measures.Count; m++)
            {
                foreach (var v in t.Measures[m].Voices)
                {
                    if (v.Beats.Count == 0) continue;
                    v.Beats.Sum(b => b.Duration).Should().Be(s.Measures[m].Length, "track '{0}', measure {1}", t.Name, m + 1);
                }
            }
        }

        var bars = Playback.Unroll(s);
        bars.Length.Should().BeInRange(1, s.Measures.Count * 16);
        var map = TimeMap.FromWrittenTempo(s, bars);
        map.Seconds.ToArray().Should().BeInAscendingOrder();
        ChartWriter.Write(s, bars, map, new ChartMeta()).Should().Contain("[SyncTrack]");
    }
}
