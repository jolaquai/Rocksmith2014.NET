using Rocksmith2014.Tabs;
using Rocksmith2014.Tabs.Cli;

const string Usage = """
    rstabs tracks <tab.gp|tab.gp5>
    rstabs build <song.json> [--out <dir>] [--dlc <dir>]
    """;

if (args.Length < 2)
{
    Console.WriteLine(Usage);
    return 1;
}

try
{
    switch (args[0])
    {
        case "tracks":
            var score = args[1].EndsWith(".gp5", StringComparison.OrdinalIgnoreCase) ? Gp5Reader.ReadFile(args[1]) : GpifReader.ReadFile(args[1]);
            for (int i = 0; i < score.Tracks.Count; i++)
            {
                var t = score.Tracks[i];
                int notes = t.Measures.Sum(static m => m.Voices.Sum(static v => v.Beats.Sum(static b => b.Notes.Count)));
                Console.WriteLine($"{i}: {t.Name} ({(t.IsPercussion ? "percussion" : $"{t.Tuning.Length} strings")}, {notes} notes)");
            }
            return 0;

        case "build":
            var settings = Settings.Load();
            string outDir = null;
            for (int i = 2; i + 1 < args.Length; i += 2)
            {
                if (args[i] == "--out") outDir = args[i + 1];
                // not saved: applies to this run only
                else if (args[i] == "--dlc") settings.DlcDirectory = args[i + 1];
                else throw new ArgumentException($"Unknown option '{args[i]}'.");
            }
            var song = SongFile.Load(args[1]);
            return await PackageMaker.BuildAsync(song, settings, Path.GetFullPath(outDir ?? song.Resolve("build")));

        default:
            Console.WriteLine(Usage);
            return 1;
    }
}
catch (Exception e) when (e is ArgumentException or IOException or InvalidDataException or InvalidOperationException)
{
    Console.Error.WriteLine(e.Message);
    return 1;
}
