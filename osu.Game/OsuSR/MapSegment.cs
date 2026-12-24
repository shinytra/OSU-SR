// Copyright (c) ppy Pty Ltd <contact@ppy.sh>. Licensed under the MIT Licence.
// See the LICENCE file in the repository root for full licence text.

using System;
using System.Collections.Generic;
using System.Text.Json.Serialization;

namespace osu.Game.OsuSR
{
    /// <summary>
    /// A playable part of a beatmap, picked because it is hard for one <see cref="Skillset"/>.
    /// </summary>
    public record MapSegment
    {
        /// <summary>The beatmap this segment belongs to, when known.</summary>
        public Guid? BeatmapID { get; init; }

        /// <summary>The skillset this segment was picked for.</summary>
        public required Skillset Skillset { get; init; }

        /// <summary>Time (ms) at which playback should start, including a short lead-in before the first object.</summary>
        public required double StartTime { get; init; }

        /// <summary>Time (ms) of the first hit object in the segment.</summary>
        public required double FirstObjectTime { get; init; }

        /// <summary>Time (ms) at which the last hit object in the segment ends.</summary>
        public required double EndTime { get; init; }

        /// <summary>Number of hit objects in the segment.</summary>
        public required int ObjectCount { get; init; }

        /// <summary>
        /// Star rating of the segment, when it was calculated, on the scale of whole maps: the one of a map made of the segment's notes, going on like that.
        /// The hardest part of a map is rated about like the map, and never more than slightly above it.
        /// </summary>
        public double? StarRating { get; init; }

        /// <summary>
        /// Score of the segment for each skillset: the difficulty of the notes that match the skillset's patterns, per second, times the share of matching notes.
        /// Values of the same skillset are comparable across maps; values of different skillsets are on different scales.
        /// </summary>
        public required IReadOnlyDictionary<Skillset, double> Scores { get; init; }

        /// <summary>
        /// Share (0 to 1) of the segment's notes that match its <see cref="Skillset"/>'s patterns.
        /// </summary>
        public double Purity { get; init; } = 1;

        /// <summary>
        /// Share (0 to 1) of the segment's notes that match each skillset's patterns (every skillset, as found; empty for a section made or changed by the player).
        /// The combo mode needs each of its skillsets to have a real share (see <see cref="SkillsetCombinations.IsComboMatch"/>).
        /// </summary>
        public IReadOnlyDictionary<Skillset, double> Shares { get; init; } = new Dictionary<Skillset, double>();

        /// <summary>
        /// A long streams segment (20 to 30 s of streams of 33+ notes): what the "long" option of <see cref="Skillset.Streams"/> plays, and only that option.
        /// </summary>
        public bool Long { get; init; }

        /// <summary>
        /// A segment found for the combo mode: its skillset is a real share of it but not enough for a section of that skillset alone,
        /// and at least one other skillset has a real share too. Only the combo mode plays these.
        /// </summary>
        public bool Mixed { get; init; }

        /// <summary>
        /// All the skillsets that make up a real part of the segment (at least a quarter of its notes, and hard enough next to the hardest one),
        /// the one it was picked for included when it is one of them. A spaced streams part is always a streams part too.
        /// A session only plays a segment if all of them are picked. See <see cref="SkillsetCombinations"/>.
        /// </summary>
        public IReadOnlyList<Skillset> Labels { get; init; } = Array.Empty<Skillset>();

        /// <summary>
        /// Weighted star rating (see <see cref="SkillsetWeights"/>) of each skillset with a real share of the segment, from the notes that make it up alone, when it was calculated.
        /// Besides the labels, it has the reading skillsets (low AR, reading) when they have a combo's share, for the combo mode.
        /// A label is only kept if it is hard enough next to the hardest one: 60 % jumps at 8★ and 40 % streams at 6★ is a jumps part.
        /// </summary>
        public IReadOnlyDictionary<Skillset, double>? LabelStars { get; init; }

        /// <summary>
        /// The skillset this segment was found for, when it is played for another one (a finger control part dominated by jumps, played as jumps:
        /// see <see cref="SkillsetCombinations.PlayedAs"/>). Null when it is played for the skillset it was found for.
        /// "Wrongly classified" reports go to the skillset it was found for: that is the detection that was wrong.
        /// </summary>
        public Skillset? FoundFor { get; init; }

        /// <summary>The skillset this segment was found for (see <see cref="FoundFor"/>).</summary>
        [JsonIgnore]
        public Skillset FoundSkillset => FoundFor ?? Skillset;

        /// <summary>The score of this segment for its own <see cref="Skillset"/>.</summary>
        public double Score => Scores[Skillset];

        public double Duration => EndTime - StartTime;

        /// <summary>
        /// Whether another segment of the same map is the same physical section: the same first and last objects, whatever skillsets the two were found for
        /// (a section of spaced streams is often found as a section of streams too).
        /// </summary>
        public bool IsSameSection(MapSegment other) => Math.Abs(FirstObjectTime - other.FirstObjectTime) < 1 && Math.Abs(EndTime - other.EndTime) < 1;

        public override string ToString() => $"{Skillset}{(Long ? " (long)" : string.Empty)}{(Mixed ? " (mixed)" : string.Empty)} {StartTime:N0}-{EndTime:N0}ms ({ObjectCount} objects, score {Score:N2}, purity {Purity:P0}{(StarRating is double stars ? $", {stars:N2}★" : string.Empty)})";
    }
}
