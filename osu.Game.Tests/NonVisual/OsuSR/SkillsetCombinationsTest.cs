// Copyright (c) ppy Pty Ltd <contact@ppy.sh>. Licensed under the MIT Licence.
// See the LICENCE file in the repository root for full licence text.

using System.Collections.Generic;
using System.IO;
using System.Linq;
using NUnit.Framework;
using osu.Framework.Testing;
using osu.Game.OsuSR;

namespace osu.Game.Tests.NonVisual.OsuSR
{
    [TestFixture]
    public class SkillsetCombinationsTest
    {
        private static readonly SkillsetWeights weights = new SkillsetWeights();

        /// <summary>A rated part with the given shares and raw stars per skillset (stars are weighted as the finder does).</summary>
        private static MapSegment part(Skillset[] labels, Dictionary<Skillset, double> shares, Dictionary<Skillset, double> rawStars) => new MapSegment
        {
            Skillset = labels[0],
            StartTime = 0,
            FirstObjectTime = 2000,
            EndTime = 12000,
            ObjectCount = 60,
            StarRating = 6,
            Scores = new Dictionary<Skillset, double> { [labels[0]] = 1 },
            Labels = labels,
            Shares = shares,
            LabelStars = weights.Adjust(rawStars),
        };

        [Test]
        public void TestComboOfTwoSkillsetsAtTheSameLevel()
        {
            var segment = part(new[] { Skillset.Jumps, Skillset.Streams },
                new Dictionary<Skillset, double> { [Skillset.Jumps] = 0.45, [Skillset.Streams] = 0.5 },
                new Dictionary<Skillset, double> { [Skillset.Jumps] = 6.5, [Skillset.Streams] = 6.8 });

            Assert.That(SkillsetCombinations.IsComboMatch(segment, new[] { Skillset.Jumps, Skillset.Streams }), Is.True);

            // A skillset that the part doesn't have can't be part of its combo.
            Assert.That(SkillsetCombinations.IsComboMatch(segment, new[] { Skillset.Jumps, Skillset.Streams, Skillset.Tech }), Is.False);

            // A combo needs every picked skillset in every part, but a part may not have skillsets that are not picked either.
            Assert.That(SkillsetCombinations.IsComboMatch(segment, new[] { Skillset.Jumps }), Is.False);
        }

        [Test]
        public void TestComboNeedsARealShareOfEachSkillset()
        {
            var segment = part(new[] { Skillset.Jumps, Skillset.Streams },
                new Dictionary<Skillset, double> { [Skillset.Jumps] = 0.75, [Skillset.Streams] = 0.26 },
                new Dictionary<Skillset, double> { [Skillset.Jumps] = 6.5, [Skillset.Streams] = 6.8 });

            Assert.That(SkillsetCombinations.IsComboMatch(segment, new[] { Skillset.Jumps, Skillset.Streams }), Is.False);
        }

        [Test]
        public void TestIncoherentDifficultiesAreNoCombo()
        {
            // Alt at 5★ in a part of streams at 8★: a streams part with some alt, not an alt + streams combo.
            var segment = part(new[] { Skillset.Streams, Skillset.Alt },
                new Dictionary<Skillset, double> { [Skillset.Streams] = 0.55, [Skillset.Alt] = 0.4 },
                new Dictionary<Skillset, double> { [Skillset.Streams] = 8, [Skillset.Alt] = 5 });

            Assert.That(SkillsetCombinations.IsComboMatch(segment, new[] { Skillset.Streams, Skillset.Alt }), Is.False);
        }

        [Test]
        public void TestCoherenceUsesTheSkillsetCoefficients()
        {
            var combo = new[] { Skillset.Tech, Skillset.Jumps };

            // Tech at 6★ plays like jumps at 6.7★.
            Assert.That(SkillsetCombinations.IsCoherent(weights.Adjust(new Dictionary<Skillset, double> { [Skillset.Tech] = 6, [Skillset.Jumps] = 6.7 }), combo), Is.True);

            // 5.5★ of tech next to 6.7★ of jumps is too far apart in raw stars (0.82), but not once tech's coefficient is applied (6.2★).
            var raw = new Dictionary<Skillset, double> { [Skillset.Tech] = 5.5, [Skillset.Jumps] = 6.7 };
            Assert.That(SkillsetCombinations.IsCoherent(raw, combo), Is.False);
            Assert.That(SkillsetCombinations.IsCoherent(weights.Adjust(raw), combo), Is.True);

            // The coefficients don't make anything coherent: tech at 4.5★ is far below jumps at 6.7★.
            Assert.That(SkillsetCombinations.IsCoherent(weights.Adjust(new Dictionary<Skillset, double> { [Skillset.Tech] = 4.5, [Skillset.Jumps] = 6.7 }), combo), Is.False);

            Assert.That(weights.Adjust(Skillset.Tech, 6), Is.EqualTo(6.72).Within(0.01));
        }

        [Test]
        public void TestHarderSkillsetThatIsNotPickedMakesItNoCombo()
        {
            // Alt + finger control at 5★ each, in a part whose jumps are 8★: it is a jumps part (and jumps are not picked).
            var segment = part(new[] { Skillset.Alt, Skillset.FingerControl },
                new Dictionary<Skillset, double> { [Skillset.Alt] = 0.5, [Skillset.FingerControl] = 0.4, [Skillset.Jumps] = 0.3 },
                new Dictionary<Skillset, double> { [Skillset.Alt] = 5, [Skillset.FingerControl] = 5, [Skillset.Jumps] = 8 });

            Assert.That(SkillsetCombinations.IsComboMatch(segment, new[] { Skillset.Alt, Skillset.FingerControl }), Is.False);

            // Without the jumps, the same part is an alt + finger control combo.
            var withoutJumps = part(new[] { Skillset.Alt, Skillset.FingerControl },
                new Dictionary<Skillset, double> { [Skillset.Alt] = 0.5, [Skillset.FingerControl] = 0.4 },
                new Dictionary<Skillset, double> { [Skillset.Alt] = 5, [Skillset.FingerControl] = 5.2 });

            Assert.That(SkillsetCombinations.IsComboMatch(withoutJumps, new[] { Skillset.Alt, Skillset.FingerControl }), Is.True);
        }

        [Test]
        public void TestReadingCanBePartOfACombo()
        {
            // Reading is never a label (it doesn't keep parts out), but it has its share and its stars for combos.
            var segment = part(new[] { Skillset.Tech },
                new Dictionary<Skillset, double> { [Skillset.Tech] = 0.4, [Skillset.Reading] = 0.5 },
                new Dictionary<Skillset, double> { [Skillset.Tech] = 6, [Skillset.Reading] = 6.5 });

            Assert.That(SkillsetCombinations.IsComboMatch(segment, new[] { Skillset.Tech, Skillset.Reading }), Is.True);
        }

        [Test]
        public void TestStreamsIncludeSpacedStreams()
        {
            Assert.That(SkillsetCombinations.Allowed(new[] { Skillset.Streams }), Is.EquivalentTo(new[] { Skillset.Streams, Skillset.SpacedStreams }));
            Assert.That(SkillsetCombinations.Allowed(new[] { Skillset.SpacedStreams }), Is.EquivalentTo(new[] { Skillset.Streams, Skillset.SpacedStreams }));
            Assert.That(SkillsetCombinations.Allowed(new[] { Skillset.Jumps }), Is.EquivalentTo(new[] { Skillset.Jumps }));

            // A jumps + spaced streams part is a jumps + streams combo.
            var segment = part(new[] { Skillset.Jumps, Skillset.Streams, Skillset.SpacedStreams },
                new Dictionary<Skillset, double> { [Skillset.Jumps] = 0.4, [Skillset.Streams] = 0.55, [Skillset.SpacedStreams] = 0.5 },
                new Dictionary<Skillset, double> { [Skillset.Jumps] = 6.5, [Skillset.Streams] = 6.4, [Skillset.SpacedStreams] = 6.6 });

            Assert.That(SkillsetCombinations.IsComboMatch(segment, new[] { Skillset.Jumps, Skillset.Streams }), Is.True);
            Assert.That(SkillsetCombinations.IsComboMatch(segment, new[] { Skillset.Jumps, Skillset.SpacedStreams }), Is.True);
        }

        [Test]
        public void TestDominantSkillsetIsPlayedAndWeakerOnesAreTolerated()
        {
            // Jumps with finger control in the same part (a common pair: rhythm changes between jumps), jumps clearly the hardest.
            var segment = part(new[] { Skillset.Jumps, Skillset.FingerControl },
                new Dictionary<Skillset, double> { [Skillset.Jumps] = 0.65, [Skillset.FingerControl] = 0.45 },
                new Dictionary<Skillset, double> { [Skillset.Jumps] = 6.4, [Skillset.FingerControl] = 5.6 });

            Assert.That(SkillsetCombinations.Dominant(segment), Is.EqualTo(Skillset.Jumps));
            Assert.That(SkillsetCombinations.PlayableAs(segment, new[] { Skillset.Jumps }), Is.EqualTo(Skillset.Jumps));
            Assert.That(SkillsetCombinations.PlayableAs(segment, new[] { Skillset.FingerControl }), Is.Null);

            // The same window found for finger control is a jumps part too: it is played for jumps, as a jumps part.
            var foundForFingerControl = segment with { Skillset = Skillset.FingerControl, Purity = 0.45 };
            Assert.That(SkillsetCombinations.PlayableAs(foundForFingerControl, new[] { Skillset.Jumps }), Is.EqualTo(Skillset.Jumps));
            Assert.That(SkillsetCombinations.PlayableAs(foundForFingerControl, new[] { Skillset.FingerControl }), Is.Null);

            var played = SkillsetCombinations.PlayedAs(foundForFingerControl, Skillset.Jumps);
            Assert.That(played.Skillset, Is.EqualTo(Skillset.Jumps));
            Assert.That(played.Purity, Is.EqualTo(0.65));
            Assert.That(played.Score, Is.EqualTo(1));

            // Finger control dominating (weighted): a finger control part, not a jumps one.
            var fingerControl = part(new[] { Skillset.Jumps, Skillset.FingerControl },
                new Dictionary<Skillset, double> { [Skillset.Jumps] = 0.5, [Skillset.FingerControl] = 0.55 },
                new Dictionary<Skillset, double> { [Skillset.Jumps] = 6.0, [Skillset.FingerControl] = 6.2 });

            Assert.That(SkillsetCombinations.PlayableAs(fingerControl, new[] { Skillset.Jumps }), Is.Null);
            Assert.That(SkillsetCombinations.PlayableAs(fingerControl, new[] { Skillset.FingerControl }), Is.EqualTo(Skillset.FingerControl));
            Assert.That(SkillsetCombinations.PlayableAs(fingerControl, new[] { Skillset.Jumps, Skillset.FingerControl }), Is.EqualTo(Skillset.FingerControl));

            // Mixed parts are only for combos.
            Assert.That(SkillsetCombinations.PlayableAs(segment with { Mixed = true }, new[] { Skillset.Jumps }), Is.Null);
        }

        [Test]
        public void TestDominantSkillsetNeedsARealShare()
        {
            // Found for streams, jumps the hardest skillset, but a third of the notes: mostly something else.
            var segment = part(new[] { Skillset.Streams, Skillset.Jumps },
                new Dictionary<Skillset, double> { [Skillset.Jumps] = 0.35, [Skillset.Streams] = 0.6 },
                new Dictionary<Skillset, double> { [Skillset.Jumps] = 6.6, [Skillset.Streams] = 6.0 });

            Assert.That(SkillsetCombinations.Dominant(segment), Is.EqualTo(Skillset.Jumps));
            Assert.That(SkillsetCombinations.PlayableAs(segment, new[] { Skillset.Jumps }), Is.Null);
            Assert.That(SkillsetCombinations.PlayableAs(segment, new[] { Skillset.Streams }), Is.Null);

            // Skillsets that are a few special notes among others by nature need less (the same as the finder's purity for them).
            var fingerControl = part(new[] { Skillset.Jumps, Skillset.FingerControl },
                new Dictionary<Skillset, double> { [Skillset.FingerControl] = 0.37, [Skillset.Jumps] = 0.5 },
                new Dictionary<Skillset, double> { [Skillset.FingerControl] = 6.4, [Skillset.Jumps] = 6.0 });

            Assert.That(SkillsetCombinations.MinimumShare(Skillset.FingerControl), Is.LessThan(SkillsetCombinations.MinimumShare(Skillset.Jumps)));
            Assert.That(SkillsetCombinations.PlayableAs(fingerControl, new[] { Skillset.FingerControl }), Is.EqualTo(Skillset.FingerControl));
        }

        [Test]
        public void TestTiesGoToTheSkillsetThePartWasFoundFor()
        {
            var segment = part(new[] { Skillset.Bursts, Skillset.Jumps },
                new Dictionary<Skillset, double> { [Skillset.Bursts] = 0.5, [Skillset.Jumps] = 0.5 },
                new Dictionary<Skillset, double> { [Skillset.Bursts] = 6, [Skillset.Jumps] = 6 * weights[Skillset.Bursts] });

            Assert.That(SkillsetCombinations.Dominant(segment), Is.EqualTo(Skillset.Bursts));
            Assert.That(SkillsetCombinations.Dominant(segment with { Skillset = Skillset.Jumps }), Is.EqualTo(Skillset.Jumps));
        }

        [Test]
        public void TestSpacedStreamsAreStreamsInBothDirections()
        {
            // A spaced streams part (labelled streams too), the spaced notes the hardest.
            var spaced = part(new[] { Skillset.SpacedStreams, Skillset.Streams },
                new Dictionary<Skillset, double> { [Skillset.SpacedStreams] = 0.6, [Skillset.Streams] = 0.8 },
                new Dictionary<Skillset, double> { [Skillset.SpacedStreams] = 6.4, [Skillset.Streams] = 6.2 });

            Assert.That(SkillsetCombinations.Dominant(spaced), Is.EqualTo(Skillset.SpacedStreams));

            // Streams take spaced streams parts...
            Assert.That(SkillsetCombinations.PlayableAs(spaced, new[] { Skillset.Streams }), Is.EqualTo(Skillset.Streams));
            // ... and spaced streams are not blocked by the streams they always are too, even when the streams rate higher.
            Assert.That(SkillsetCombinations.PlayableAs(spaced, new[] { Skillset.SpacedStreams }), Is.EqualTo(Skillset.SpacedStreams));

            var streamsHarder = spaced with { LabelStars = weights.Adjust(new Dictionary<Skillset, double> { [Skillset.SpacedStreams] = 6.0, [Skillset.Streams] = 6.6 }) };
            Assert.That(SkillsetCombinations.Dominant(streamsHarder), Is.EqualTo(Skillset.Streams));
            Assert.That(SkillsetCombinations.PlayableAs(streamsHarder, new[] { Skillset.SpacedStreams }), Is.EqualTo(Skillset.SpacedStreams));
            Assert.That(SkillsetCombinations.PlayableAs(streamsHarder, new[] { Skillset.Streams }), Is.EqualTo(Skillset.Streams));

            // Spaced streams need the spaced streams label: a plain streams part is no spaced streams part.
            var plain = part(new[] { Skillset.Streams },
                new Dictionary<Skillset, double> { [Skillset.Streams] = 0.9, [Skillset.SpacedStreams] = 0.1 },
                new Dictionary<Skillset, double> { [Skillset.Streams] = 6.2 });

            Assert.That(SkillsetCombinations.PlayableAs(plain, new[] { Skillset.Streams }), Is.EqualTo(Skillset.Streams));
            Assert.That(SkillsetCombinations.PlayableAs(plain, new[] { Skillset.SpacedStreams }), Is.Null);

            // Spaced streams dominated by jumps: neither.
            var jumps = part(new[] { Skillset.Jumps, Skillset.SpacedStreams, Skillset.Streams },
                new Dictionary<Skillset, double> { [Skillset.Jumps] = 0.5, [Skillset.SpacedStreams] = 0.45, [Skillset.Streams] = 0.45 },
                new Dictionary<Skillset, double> { [Skillset.Jumps] = 7, [Skillset.SpacedStreams] = 6.2, [Skillset.Streams] = 6.1 });

            Assert.That(SkillsetCombinations.PlayableAs(jumps, new[] { Skillset.SpacedStreams }), Is.Null);
            Assert.That(SkillsetCombinations.PlayableAs(jumps, new[] { Skillset.Streams }), Is.Null);
            Assert.That(SkillsetCombinations.PlayableAs(jumps, new[] { Skillset.Jumps }), Is.EqualTo(Skillset.Jumps));
        }

        [Test]
        public void TestReadingSkillsetsAreNotDominatedByTheNotesTheyAreRead()
        {
            // Low AR notes are the jumps of the part: low AR is played whatever its jumps' stars.
            var lowAr = part(new[] { Skillset.Jumps },
                new Dictionary<Skillset, double> { [Skillset.Jumps] = 0.8, [Skillset.LowAr] = 0.9 },
                new Dictionary<Skillset, double> { [Skillset.Jumps] = 6.5, [Skillset.LowAr] = 5 });
            lowAr = lowAr with { Skillset = Skillset.LowAr };

            Assert.That(SkillsetCombinations.PlayableAs(lowAr, new[] { Skillset.LowAr }), Is.EqualTo(Skillset.LowAr));

            // Played for jumps when jumps are picked too, but low AR first when both are picked.
            Assert.That(SkillsetCombinations.PlayableAs(lowAr, new[] { Skillset.Jumps }), Is.EqualTo(Skillset.Jumps));
            Assert.That(SkillsetCombinations.PlayableAs(lowAr, new[] { Skillset.Jumps, Skillset.LowAr }), Is.EqualTo(Skillset.LowAr));

            // A part found for jumps is never played for a reading skillset (those have their own parts).
            Assert.That(SkillsetCombinations.PlayableAs(lowAr with { Skillset = Skillset.Jumps }, new[] { Skillset.LowAr }), Is.Null);
        }

        [Test]
        public void TestPlayerSectionsAreJudgedByTheirLabel()
        {
            // A section the player added has no shares or stars per skillset: its skillset is all there is to it.
            var manual = SegmentOverrides.CreateManual(Skillset.Tech, 1000, 9000, 6, 40);

            Assert.That(SkillsetCombinations.IsComboMatch(manual, new[] { Skillset.Tech, Skillset.Jumps }), Is.False);
            Assert.That(SkillsetCombinations.IsComboMatch(manual, new[] { Skillset.Tech }), Is.True);
        }

        [Test]
        public void TestSectionStarsAreTheRealStarRating()
        {
            var segment = part(new[] { Skillset.Jumps, Skillset.FingerControl },
                new Dictionary<Skillset, double> { [Skillset.Jumps] = 0.5, [Skillset.FingerControl] = 0.5 },
                new Dictionary<Skillset, double> { [Skillset.Jumps] = 6, [Skillset.FingerControl] = 6 });

            // No coefficient: the star range sees the section's own difficulty, whatever its skillsets.
            Assert.That(SkillsetWeights.SectionStars(segment), Is.EqualTo(segment.StarRating));
            Assert.That(SkillsetWeights.SectionStars(segment with { StarRating = null }), Is.Null);
        }

        [Test]
        public void TestAdjustedStarsUseTheHardestLabel()
        {
            var segment = part(new[] { Skillset.Jumps, Skillset.FingerControl },
                new Dictionary<Skillset, double> { [Skillset.Jumps] = 0.5, [Skillset.FingerControl] = 0.5 },
                new Dictionary<Skillset, double> { [Skillset.Jumps] = 6, [Skillset.FingerControl] = 6 });

            // Finger control's weighted stars are the highest: the part is rated on finger control's scale.
            Assert.That(weights.AdjustedStars(segment), Is.EqualTo(6 * weights[Skillset.FingerControl]).Within(1e-9));
            Assert.That(weights.AdjustedStars(segment with { StarRating = null }), Is.Null);
            Assert.That(weights.AdjustedStars(segment with { Labels = new List<Skillset>(), Skillset = Skillset.Streams }), Is.EqualTo(6 * weights[Skillset.Streams]).Within(1e-9));
        }

        [Test]
        public void TestPropertyPartsAreRatedOnTheirOwnScale()
        {
            // A tech part is rated as a whole (its notes are jumps and finger control too): on tech's scale, and played for tech whatever its jumps' stars.
            var tech = part(new[] { Skillset.Jumps, Skillset.FingerControl },
                new Dictionary<Skillset, double> { [Skillset.Jumps] = 0.7, [Skillset.FingerControl] = 0.5, [Skillset.Tech] = 0.3 },
                new Dictionary<Skillset, double> { [Skillset.Jumps] = 6.2, [Skillset.FingerControl] = 6, [Skillset.Tech] = 4.5 });
            tech = tech with { Skillset = Skillset.Tech };

            Assert.That(weights.AdjustedStars(tech), Is.EqualTo(6 * weights[Skillset.Tech]).Within(1e-9));
            Assert.That(SkillsetCombinations.PlayableAs(tech, new[] { Skillset.Tech }), Is.EqualTo(Skillset.Tech));

            // Tech never dominates a part found for something else: its notes are that something else's too.
            var jumps = tech with { Skillset = Skillset.Jumps, Labels = new[] { Skillset.Jumps, Skillset.Tech }, LabelStars = weights.Adjust(new Dictionary<Skillset, double> { [Skillset.Jumps] = 6, [Skillset.Tech] = 6 }) };
            Assert.That(SkillsetCombinations.Dominant(jumps), Is.EqualTo(Skillset.Jumps));
            Assert.That(SkillsetCombinations.PlayableAs(jumps, new[] { Skillset.Jumps }), Is.EqualTo(Skillset.Jumps));
            Assert.That(SkillsetCombinations.PlayableAs(jumps, new[] { Skillset.Tech }), Is.Null);
            Assert.That(weights.AdjustedStars(jumps), Is.EqualTo(6 * weights[Skillset.Jumps]).Within(1e-9));
        }

        [Test]
        public void TestAltWithJumpsIsNotPlayedAsAlt()
        {
            // Found for jumps, alt is the hardest and has most notes, but a third of the part is jumps: a jumps part, not an alt one.
            var withJumps = part(new[] { Skillset.Jumps, Skillset.Alt },
                new Dictionary<Skillset, double> { [Skillset.Jumps] = 0.35, [Skillset.Alt] = 0.55 },
                new Dictionary<Skillset, double> { [Skillset.Jumps] = 5, [Skillset.Alt] = 6.5 });

            Assert.That(SkillsetCombinations.Dominant(withJumps), Is.EqualTo(Skillset.Alt));
            Assert.That(SkillsetCombinations.PlayableAs(withJumps, new[] { Skillset.Alt }), Is.Null);
            Assert.That(SkillsetCombinations.PlayableAs(withJumps with { Skillset = Skillset.Alt }, new[] { Skillset.Alt }), Is.Null);

            // A few jumps around the alt runs are tolerated.
            var fewJumps = part(new[] { Skillset.Alt },
                new Dictionary<Skillset, double> { [Skillset.Jumps] = 0.15, [Skillset.Alt] = 0.7 },
                new Dictionary<Skillset, double> { [Skillset.Jumps] = 5, [Skillset.Alt] = 6.5 });

            Assert.That(SkillsetCombinations.PlayableAs(fewJumps, new[] { Skillset.Alt }), Is.EqualTo(Skillset.Alt));
        }

        [Test]
        public void TestPlayedMinimumShareCanOnlyRaiseTheIndexFloor()
        {
            // No setting: each skillset's own.
            foreach (var skillset in System.Enum.GetValues<Skillset>())
                Assert.That(SkillsetCombinations.PlayedMinimumShare(skillset, 0, null), Is.EqualTo(SkillsetCombinations.MinimumShare(skillset)), skillset.ToString());

            // Lower than a skillset's own: its own (the index has nothing under it).
            Assert.That(SkillsetCombinations.PlayedMinimumShare(Skillset.Streams, 0.5, null), Is.EqualTo(SkillsetCombinations.MinimumShare(Skillset.Streams)));
            Assert.That(SkillsetCombinations.PlayedMinimumShare(Skillset.FingerControl, 0.5, null), Is.EqualTo(0.5));

            // The higher of the global and the skillset's own setting, up to the maximum.
            var overrides = new Dictionary<Skillset, double> { [Skillset.Bursts] = 0.8 };
            Assert.That(SkillsetCombinations.PlayedMinimumShare(Skillset.Bursts, 0.7, overrides), Is.EqualTo(0.8));
            Assert.That(SkillsetCombinations.PlayedMinimumShare(Skillset.Jumps, 0.7, overrides), Is.EqualTo(0.7));
            Assert.That(SkillsetCombinations.PlayedMinimumShare(Skillset.Jumps, 1, overrides), Is.EqualTo(SkillsetCombinations.MAXIMUM_SHARE_SETTING));

            // Property skillsets keep their own.
            Assert.That(SkillsetCombinations.PlayedMinimumShare(Skillset.Tech, 0.8, null), Is.EqualTo(SkillsetCombinations.MinimumShare(Skillset.Tech)));
        }

        [Test]
        public void TestPlayedShareFiltersParts()
        {
            var bursts = part(new[] { Skillset.Bursts },
                new Dictionary<Skillset, double> { [Skillset.Bursts] = 0.68, [Skillset.Jumps] = 0.2 },
                new Dictionary<Skillset, double> { [Skillset.Bursts] = 6 });

            var defaults = System.Enum.GetValues<Skillset>().ToDictionary(s => s, s => SkillsetCombinations.PlayedMinimumShare(s, 0, null));
            var strict = System.Enum.GetValues<Skillset>().ToDictionary(s => s, s => SkillsetCombinations.PlayedMinimumShare(s, 0.75, null));

            Assert.That(SkillsetCombinations.HasPlayedShare(bursts, defaults), Is.True);
            Assert.That(SkillsetCombinations.HasPlayedShare(bursts, strict), Is.False);

            // A part played for another skillset is checked on that skillset's share.
            var foundForJumps = bursts with { Skillset = Skillset.Jumps, Purity = 0.2 };
            Assert.That(SkillsetCombinations.HasPlayedShare(SkillsetCombinations.PlayedAs(foundForJumps, Skillset.Bursts), defaults), Is.True);
            Assert.That(SkillsetCombinations.HasPlayedShare(SkillsetCombinations.PlayedAs(foundForJumps, Skillset.Bursts), strict), Is.False);

            // A part the player made has no shares: it is the player's choice.
            Assert.That(SkillsetCombinations.HasPlayedShare(bursts with { Shares = new Dictionary<Skillset, double>() }, strict), Is.True);
        }

        [Test]
        public void TestCoefficientsFileIsBoundedAndIgnoresRemovedSkillsets()
        {
            using var storage = new TemporaryNativeStorage("osu-sr-coefficients");

            using (var output = storage.GetStorageForDirectory("osu-sr").CreateFileSafely("skillset-coefficients.json"))
            using (var writer = new StreamWriter(output))
                writer.Write("{ \"Tech\": 1.5, \"Jumps\": 0.5, \"FlowAim\": 1.1, \"Stamina\": 1.0 }");

            var loaded = SkillsetWeights.Load(storage);

            Assert.That(loaded[Skillset.Tech], Is.EqualTo(SkillsetWeights.MAXIMUM));
            Assert.That(loaded[Skillset.Jumps], Is.EqualTo(SkillsetWeights.MINIMUM));
            Assert.That(loaded[Skillset.Streams], Is.EqualTo(SkillsetWeights.DEFAULTS[Skillset.Streams]));

            // Every skillset has a default within the bounds.
            foreach (var skillset in System.Enum.GetValues<Skillset>())
                Assert.That(SkillsetWeights.DEFAULTS[skillset], Is.InRange(SkillsetWeights.MINIMUM, SkillsetWeights.MAXIMUM), skillset.ToString());
        }
    }
}
