# OSU SR

OSU SR is a fork of osu!lazer (https://github.com/ppy/osu) for **continuous play and skillset training**.
Instead of playing whole maps, the player plays a chain of map *segments* (mostly the hardest parts) that
match a chosen skillset (aim, speed, stamina, tech…), with natural transitions between segments.

Scope for now: **osu!standard only**, using the player's **locally installed beatmaps**.

## Plan

1. Minimal lazer base: only "pick a map, play it, see results". (done in the first PR)
2. Skillset segment detection: `osu.Game.Rulesets.Osu/OsuSR/PatternClassifier.cs` labels every note (jump, burst, alt, stream, spaced stream, kickslider/buzz, tech, low AR…) from rhythm in beats, distance in radii and angles; one note a bit off (late, a bit closer, one sharp turn) keeps its neighbours' label; `SkillsetSegmentFinder.cs` (partial: `.Search.cs`, `.Selection.cs`, `.Rating.cs`, `.Series.cs`; helpers `PhraseGrid`, `StepRates`, `SkillsetSums`, `ProfilingDifficultyCalculator`, `ObjectRecorder` in their own files) tries every stretch of 8 to 30 s from bar line to bar line (`PhraseGrid`), keeps those that are mostly the skillset in notes AND in difficulty (`SkillsetSums.Share`, floors in `SkillsetCombinations.MinimumShare`) and without a break, and picks by sustained difficulty (from the lazer evaluator that fits the skillset, evenness included) × share × length^0.4, so a part lasts as long as its pattern. 10 skillsets in `osu.Game/OsuSR/Skillset.cs` (Jumps, Streams with Spaced streams as a sub-label and a "long" option, Bursts, Alt, Finger control, Tech, Sliders, Reading, Low AR); star ratings are rescaled per skillset by `SkillsetWeights` (`osu-sr/skillset-coefficients.json`). A section's stars are on the scale of whole maps (`SectionDifficultyCalculator`: warm strains, notes before it as history, its notes going on for up to 90 s, at most 5% above the map); the hardest section of a map rates about like the map. The stars per skillset (`LabelStars`) keep the ratios of the notes rated alone, on that scale.
3. Play a segment: `osu.Game/OsuSR/Screens/SegmentPlayer.cs` + `OsuModSegment` (system mod that drops objects outside the segment).
4. Continuous session: `osu.Game/OsuSR/Screens/TrainingSession.cs` (partial: `.Setup.cs` UI, `.Session.cs` loop, `.Pool.cs` map selection, `.Indexing.cs`, `.Series.cs`, `.Versus.cs`; one "training" button in the main menu, skillset checkboxes: several = segments alternate between them, or "combo": every ticked skillset must weigh >= 30% of the segment and have coherent adjusted stars, star range min/max, 3 s countdown with music fade-in). In the alternate mode a section, whatever skillset it was found for, is played for its dominant label (highest adjusted label stars, ties to the skillset it was found for) when that one is ticked and, if it was found for another skillset, has at least that skillset's own minimum share of the notes (`SkillsetCombinations.MinimumShare`, the finder's purity floors: bursts .60, jumps .65, streams .70, alt .55…); weaker labels are tolerated (but never jumps in alt: `ALT_MAX_JUMP_SHARE`), section edges are trimmed onto the skillset's notes, and over the played range (series pre/post-drop included) the skillset keeps >= 55% (`PLAYED_MIN_SHARE`), spaced streams count as streams (and need their own label when ticked alone). Tech, low AR and reading are property skillsets: their sections are rated as a whole and played for themselves. A map is cut into at most 5 different sections, all skillsets together (`SkillsetCombinations.MAX_SECTIONS_PER_MAP`, chosen before rating by `SkillsetSegmentFinder.SelectSegments` in `.Selection.cs`: one per skillset from the rarest to jumps, a section shared by several skillsets counting once, then the best ones left, alt and spaced streams first and combo-only ones last; always chosen over all skillsets, then filtered; the player's corrections don't count), and within that up to 3 per skillset, 5 for the scarce ones (`SegmentsPerMap`); `PlayHistory` avoids the same section for the whole session and the last min(20, max(2, pool/4)) maps of the skillset's own pool (alternate mode), in single parts and series alike. Series mode (`SeriesPlayer`, `SeriesTimeline`, `SeriesWorkingBeatmap`): N segments, each with its pre-drop and a little post-drop, put end to end as ONE gameplay (no loading between them); each map's music is started, tempo-ramped to the next BPM and crossfaded on the beat by `SeriesPlayer`. Parts come from `SeriesFeed` (low priority thread, 2 parts ahead) and are appended live to the running gameplay, so a series can be endless. Only ranked/approved/loved maps are used, and each part keeps its own AR/CS/OD. Map index screen (`osu.Game/OsuSR/Screens/MapIndexScreen.cs`, button in the training setup): lists the library with its sections and lets the player change a section's skillset/bounds, exclude it or add one. Corrections live in `osu-sr/segment-overrides.json` (`SegmentOverrides`), apart from the cache, so they survive a reindex; sessions apply them with `SegmentCache.WithOverrides` (never write them back into the cache). Versus fallback relay: `relay/` (Cloudflare Worker + Durable Object, deploy with `npx wrangler deploy`), client side in `VersusRelay.cs` (URL in the versus settings, maps are not sent through it). Training extras: F4 replays and F7 skips a single part (`SegmentPlayer.Requested`) or, in a series, what is left of the current part (`SeriesPlayer.SkipCurrentPart`: seeks to the next part's music start, the skipped objects are never made, the part leaves the results; not in versus; F4 replay is single parts only); named setups (`SessionProfiles`, `osu-sr/profile-NAME.json`); the end-of-session summary compares each skillset with its last session (`SessionHistory`, `osu-sr/session-history.json`). Ideas next: tune pattern thresholds on real maps, tonality matching.

### Layers of the index (what to bump after a change)

- `AnalysisCache.PROFILE_VERSION` (`osu-sr/map-profiles.bin`, `SkillsetProfile`): notes' times, patterns, lazer evaluators' values, tempos, map stars. Bump when `PatternClassifier`, what `ProfilingDifficultyCalculator` records,
  or lazer's difficulty code (upstream update) changes: the whole library is analysed again.
- `AnalysisCache.RATING_VERSION` (`osu-sr/section-ratings.bin`): raw stars of sections and of their skillsets' notes. Bump when `SectionDifficultyCalculator`, `SUSTAINED_LENGTH`, `rating_history`, `PatternsFor`
  or which notes are rated for a skillset changes: maps are read and their sections rated again, not analysed.
- `SegmentCache.VERSION` (`osu-sr/segment-cache.json`): the sections chosen. Bump for everything (also with the two above): floors, lengths, scoring, labels… Alone, it only reads the maps that get sections with new bounds.

Whether a section is good enough (finder floors, alternate/combo, stars, long streams, length) is decided in one place, `osu.Game/OsuSR/SectionFit.cs`, with a reason and a French description (`Describe()`, shown in the map index);
the numbers are in `SkillsetCombinations`.

## Conventions

- Upstream base: snapshot of ppy/osu tag `2026.1117.0-lazer` (no upstream history; see the import commit).
  To update, diff two upstream tags and apply the patch, rather than merging.
- **Hide, don't delete** upstream features, so upstream updates stay easy to apply.
  Switches live in `osu.Game/OsuSR/OsuSRFeatures.cs`; mark each OSU SR change in upstream files with an `// OSU SR:` comment.
- New OSU SR code goes under `osu.Game/OsuSR/` (or `osu.Game.Rulesets.Osu/OsuSR/` for ruleset-specific code).
- Branding: the code is MIT, but the "osu!" name, logo and art assets are not licensed for reuse.
  Anything published must use OSU SR's own name and visuals.

## Build & test

- Requires the .NET 10 SDK (`global.json`).
- Run the game: `dotnet run --project osu.Desktop`
- Build: `dotnet build osu.Desktop`
- Tests: `dotnet test osu.Game.Tests --filter "FullyQualifiedName~<TestScene>"` (run targeted scenes; the full suite is long).
  Tests that hit osu! web services fail in sandboxes without network access.

- Measuring bench for the segment finder (compare detection quality before/after a change on real maps; writes `corpus-report.json` and `corpus-report.md`, deterministic so two runs can be `diff`ed; without `OSUSR_CORPUS` it uses the two embedded test maps; `OSUSR_CORPUS` is searched recursively for `.osz`/`.osu`, osu!standard only):
  `OSUSR_CORPUS=<dir (maps, .osz, or lazer files folder)> OSUSR_SAMPLE=<n, optional> OSUSR_REPORT=<dir> dotnet test osu.Game.Rulesets.Osu.Tests --filter "FullyQualifiedName~SkillsetCorpusReportTest" --nologo -v q 2>&1 | grep -E "error|Failed|Passed!|Failed!"`
  Add `OSUSR_CACHE=<dir>` to keep the maps' analysis between runs (faster when only the choice of sections changed); the report must be the same with and without it.
  Add `OSUSR_TUNE=alt.floor=0.5,alt.jump=0.3,alt.share=count,cap=8` to try other thresholds without a build (`FinderTuning.Parse`; any skillset: `.floor`, `.share=min|count`, `.minofbest`, `.reserve`, `.minlength` in s; plus `alt.jump`, `cap`; a typo fails the test):
  they are printed at the top of the report, and one `OSUSR_CACHE` does for a whole sweep. Only the finder is tuned, not `PatternClassifier`, nor the session (`SectionFit.Alternate` keeps `ALT_MAX_JUMP_SHARE`: see "Playable alone").
  The report's "Funnel" says, per skillset, how many maps and stretches pass each rule in turn, which single rule keeps maps out, and for alt how many maps each floor × jump limit would give (`SkillsetSegmentFinder.Funnel`, null in the game).

- Speed bench for a first indexation (time and allocations per phase, then N workers; always `-c Release`, the best of several rounds is kept):
  `OSUSR_CORPUS=<dir of .osu> OSUSR_WORKERS=1,4 dotnet test osu.Game.Rulesets.Osu.Tests -c Release --filter "FullyQualifiedName~SkillsetIndexingSpeedTest" --logger "console;verbosity=detailed" --nologo -v q 2>&1 | grep -E "\||workers"`
  To check that an optimisation changes nothing, compare the bench's reports and the `osu-sr/*.bin` files of a cold `OSUSR_CACHE` (raw doubles) before and after.
  Shortcuts taken on lazer's difficulty code (`EvaluatedOnce`: each evaluator once per note; `StarRatingCalculator`: stars only) are checked against it by `StarRatingCalculatorTest`: run it after an upstream update.

## Token economy

- **Targeted tests only**: run the test scenes related to the files you touched
  (`dotnet test osu.Game.Tests --filter "FullyQualifiedName~<TestScene>"`, or the matching `osu.Game.Rulesets.Osu.Tests` scene).
  Never run a whole test project or the full suite unless lucas asks; the upstream suite has thousands of tests.
  After a failure, re-run only the failing tests.
- **Filter build/test output**: never let raw dotnet output into the context. Use e.g.
  `dotnet build osu.Desktop --nologo -v q -clp:ErrorsOnly 2>&1 | tail -30` and
  `dotnet test ... --nologo -v q 2>&1 | grep -E "error|Failed|Passed!|Failed!" | head -40`.
  Same for logs: `grep`/`tail` for the relevant lines instead of reading whole files.
