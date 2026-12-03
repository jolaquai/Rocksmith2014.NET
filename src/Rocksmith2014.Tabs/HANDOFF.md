# Rocksmith2014.Tabs: handoff

Goal: guitar tab (Guitar Pro) + full-mix audio -> Rocksmith 2014 CDLC, with automatic tab/audio sync.
Same in-memory pipeline also emits a Clone Hero/YARG `.chart` containing tempo map + sections only (no notes).

Context from the owner: this repo is a fork of the F#-only upstream and is meant as an all-inclusive toolbox, so new code is C#. Input is almost always a full mix. Wanted importers: GP5 through GP8 (TuxGuitar if cheap). CH/YARG output is `.chart`, tempo map + sections only (charting notes is out of scope). A manual-correction UI is wanted eventually; the first pass is UI-less (confidence report + overrides file), but keep the aligner output UI-friendly (per-bar confidence and knots).

## State (pass 1 done)

Project `src/Rocksmith2014.Tabs` (C#, net11.0, Nullable disabled, preview LangVersion, unsafe allowed), tests in `tests/Rocksmith2014.Tabs.Tests`.

| File | What |
|---|---|
| `Model.cs` | IR: `Score`, `MeasureHeader`, `Track`, `MeasureData`/`Voice`/`Beat`/`Note`, `TempoEvent`. 960 PPQ (`Ppq`). Score has `Warnings`. |
| `Gp5Reader.cs` | GP 5.00/5.10 binary reader (`ref struct` cursor, byte-exact skipping of everything not mapped). Ported from pyguitarpro's reader logic. |
| `TimeMap.cs` | `Playback.Unroll` (repeats + alternative endings -> `PlayedBar[]`) and `TimeMap` (monotonic piecewise-linear playback-tick -> seconds; `FromWrittenTempo`). |
| `ChartWriter.cs` | `.chart` writer: `[Song]`, `[SyncTrack]` (TS + B per knot, B = milli-BPM), `[Events]` (`section <marker>`). Adds a 4/4 lead-in bar if the first knot is > 1 ms into the audio. Resolution 192. |

Key design decision: **score ticks are separate from the TimeMap.** Exporters are functions of `(Score, PlayedBar[], TimeMap)`. The aligner's only job is to produce a better `TimeMap`.

Tests (5) pass: parse structure (5.00 and 5.10), repeat unrolling, written time map, chart sync output.

### Known gaps
- Only GP 5.00/5.10. GP3/GP4 are straightforward additions (reader is a port of a layered format) but not done.
- Tests only use fixtures written by pyguitarpro (`tests/Rocksmith2014.Tabs.Tests/make_fixtures.py`). **No real-world GP5 has been parsed yet.** First thing to do on Windows: run the reader against real files from GP5/TuxGuitar and fix whatever breaks.
- No segno/coda/D.C./D.S. handling in `Playback.Unroll`. Gradual tempo changes (mix-table durations) are treated as instant.
- Tempo events in repeated sections use the measure's own written start tempo.
- `.chart` BPM is integer milli-BPM, so long constant-tempo stretches accumulate sub-ms error. If a fitted map needs more precision, emit extra B events.
- Lead-in bar vs `Offset =` in `.chart`: keeping the lead-in bar. `Offset` is seconds, positive = chart starts later in the audio (format docs; YARG maps it to `delay_seconds`), but a nonzero `song.ini` `delay` overrides it. A very short lead (a few ms) yields an absurd lead-in BPM.
- YARG.Core's scanner rejects a `.chart` without any playable note (`ScanResult.NoNotes`), so the tempo/sections-only chart does not show up in the library as is. Not tried in the apps.
- Alternative endings spanning several bars or several closing endings are unverified in `Playback.Unroll`.
- `Rocksmith2014.Tabs` targets net11.0; `Rocksmith2014.All` and the other projects target net10.0, so All cannot reference it as is. Decide: retarget Tabs to net10.0, or bump the others.

## Windows setup

1. .NET 11 SDK (preview/RC; I tested with 11.0.100-rc.3).
2. `git clone` the repo, `git checkout main`.
3. Build: `dotnet build src/Rocksmith2014.Tabs`.
4. Tests: `dotnet run --project tests/Rocksmith2014.Tabs.Tests`. The test project is `OutputType=Exe` because xunit v3 uses Microsoft.Testing.Platform. Plain `dotnet test` fails on SDK 10+ unless you opt in (a `global.json` with `"test": { "runner": "Microsoft.Testing.Platform" }`). Note that other test projects in the repo use the old Library setup and may hit the same error.
5. Fixture regeneration (optional): `pip install pyguitarpro`, then `python make_fixtures.py` in the test project dir (writes `fx50.gp5`, `fx51.gp5` to the cwd).
6. Needed later for the full CDLC pipeline (not exercised yet, I did not build the F# projects in my container):
   - Wwise (WEM conversion) via `Rocksmith2014.Audio`
   - the DLCProject builder
   - Avalonia 12 only for the DLCBuilder sample UI

## Roadmap

### Pass 2: more importers
- GPIF (`.gp` = zip with `score.gpif`; gp7/8) and gpx (gp6: BCFZ/BCFS container wrapping `score.gpif`). Share one GPIF -> `Score` mapper.
- Optional: GP3/GP4 in `Gp5Reader` (layered variants), TuxGuitar `.tg` only if cheap. TuxGuitar exports GP3/4/5, so GP5 covers it.
- Add real fixtures from GP5, GP7/8 and TuxGuitar.

### Pass 3: Rocksmith XML exporter
- `(Score, Track, TimeMap) -> InstrumentalArrangement` using `Rocksmith2014.XML` (ebeats from TimeMap, notes with techniques, chords + chord templates, sections, phrases, anchors, handshapes).
- DD: use the existing `Rocksmith2014.DD` generator; the user said generated DD is acceptable.
- Packaging with `Rocksmith2014.DLCProject` / `Conversion` / `Audio`.

### Pass 4: auto-sync (the main feature)
Target material: heavy distortion, low tunings, full mixes. **Onset/rhythm is the primary feature; pitch is secondary.**

1. Audio onsets (primary): spectral flux on the **full mix** (no stem separation). Log-compressed, half-wave-rectified, multi-band (low band matters for palm mutes in low tunings), adaptive-threshold peak picking. Fine hop (about 256 samples at 44.1 kHz).
2. Score onsets: unrolled score beats that contain non-tied notes, weighted (e.g. by note count/low strings). Their time comes from the hypothesis `TimeMap`.
3. Alignment: banded monotonic DTW between score onsets and audio onset envelope/peaks, band centered on the written-tempo prediction. Do it coarse (bar level) first, then refine to beat/onset level. Handles count-ins and repeated sections via the unrolled bar list.
4. Pitch (secondary, confidence-weighted): **low-range CQT starting around 27 Hz** (multi-resolution: long windows/downsampled low octaves; coarse hop is fine), compared to chroma/pitch-class energy built **directly from score notes** plus each track's tuning (no synthesis). Do **global tuning-offset estimation** first (histogram of deviations from 12-TET; also check whole/half-semitone detunes against the score tuning). Weight each frame by tonal clarity. Purpose: break ties between repeated riffs that share rhythm. Use it as an additive cost term with a small weight, never as the main path driver.
5. Optional Demucs (ONNX Runtime from C#): **only** to produce the guitar/"other" stem feeding the pitch features. Onsets always come from the full mix.
6. Output: fitted `TimeMap` knots at bar starts (and beats where confident), plus **per-bar confidence** combining: fraction of score onsets matched within tolerance, local DTW cost margin vs the alternatives, implausible tempo deviation, and pitch agreement. Flag low-confidence bars in a report. First UI-less pass: report plus an overrides file (bar -> seconds) that is applied on top of the fit.
7. Both `ChartWriter` and the Rocksmith exporter consume the same `TimeMap`.

Expected accuracy: bar-level should be reliable; beat-level good but needs the confidence flags. The weak spots are very dense or chugging passages, tuning drift, and tempo-free intros.

## Process notes
- Preferences from the owner: perf first (spans, `stackalloc` < 2 KB, SIMD via `Vector128/256<T>` guarded by `IsHardwareAccelerated`, no raw intrinsics), low-alloc second, nullable disabled, public API validation but hot paths unvalidated.
- Work in passes; ask for "keep going" between them.
