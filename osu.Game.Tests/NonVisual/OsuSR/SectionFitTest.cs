// Copyright (c) ppy Pty Ltd <contact@ppy.sh>. Licensed under the MIT Licence.
// See the LICENCE file in the repository root for full licence text.

using System;
using System.Collections.Generic;
using System.Linq;
using NUnit.Framework;
using osu.Game.OsuSR;

namespace osu.Game.Tests.NonVisual.OsuSR
{
    [TestFixture]
    public class SectionFitTest
    {
        private const Skillset jumps = Skillset.Jumps;
        private const Skillset streams = Skillset.Streams;
        private const Skillset spaced = Skillset.SpacedStreams;
        private const Skillset bursts = Skillset.Bursts;
        private const Skillset alt = Skillset.Alt;
        private const Skillset finger_control = Skillset.FingerControl;
        private const Skillset tech = Skillset.Tech;
        private const Skillset low_ar = Skillset.LowAr;

        /// <summary>A section of 12 s at 6★ found for a skillset, with the share of the notes and the weighted stars of each. The labels are the note skillsets with a quarter of the notes.</summary>
        private static MapSegment section(Skillset foundFor, params (Skillset Skillset, double Share, double Stars)[] skillsets) => new MapSegment
        {
            Skillset = foundFor,
            StartTime = 0,
            FirstObjectTime = 2000,
            EndTime = 14000,
            ObjectCount = 60,
            StarRating = 6,
            Scores = new Dictionary<Skillset, double> { [foundFor] = 1 },
            Purity = skillsets.FirstOrDefault(s => s.Skillset == foundFor).Share,
            Labels = skillsets.Where(s => s.Share >= SkillsetCombinations.SIGNIFICANT_SHARE && SkillsetCombinations.LABEL_SKILLSETS.Contains(s.Skillset)).Select(s => s.Skillset).ToArray(),
            Shares = skillsets.ToDictionary(s => s.Skillset, s => s.Share),
            LabelStars = skillsets.ToDictionary(s => s.Skillset, s => s.Stars),
        };

        private static MapSegment jumpsSection => section(jumps, (jumps, 0.8, 6), (finger_control, 0.3, 5.5));

        private static TestCaseData fits(string name, MapSegment section, Skillset[] ticked, SectionFitReason reason, Skillset playedFor)
            => new TestCaseData(section, ticked, reason, playedFor, playedFor, null).SetArgDisplayNames(name);

        private static TestCaseData refused(string name, MapSegment section, Skillset[] ticked, SectionFitReason reason, Skillset? subject = null, double? limit = null)
            => new TestCaseData(section, ticked, reason, null, subject, limit).SetArgDisplayNames(name);

        public static IEnumerable<TestCaseData> AlternateCases => new[]
        {
            fits("dominant, found for it", jumpsSection, new[] { jumps }, SectionFitReason.Dominant, jumps),
            fits("dominant, among others", jumpsSection, new[] { streams, finger_control, jumps }, SectionFitReason.Dominant, jumps),
            fits("dominant, found for another", jumpsSection with { Skillset = finger_control }, new[] { jumps }, SectionFitReason.Dominant, jumps),
            fits("found for it, under the minimum share", section(jumps, (jumps, 0.4, 6)), new[] { jumps }, SectionFitReason.Dominant, jumps),
            fits("exactly the minimum share", section(bursts, (jumps, 0.65, 6), (bursts, 0.35, 5)), new[] { jumps }, SectionFitReason.Dominant, jumps),
            fits("spaced streams are streams", section(spaced, (spaced, 0.6, 6.4), (streams, 0.8, 6.2)), new[] { streams }, SectionFitReason.Dominant, streams),
            fits("spaced streams dominated by streams", section(spaced, (spaced, 0.6, 6), (streams, 0.8, 6.6)), new[] { spaced }, SectionFitReason.Dominant, spaced),
            fits("property skillset", section(low_ar, (jumps, 0.8, 6.5), (low_ar, 0.9, 5)), new[] { low_ar, jumps }, SectionFitReason.Property, low_ar),
            fits("property section for its notes", section(low_ar, (jumps, 0.8, 6.5), (low_ar, 0.9, 5)), new[] { jumps }, SectionFitReason.Dominant, jumps),
            fits("alt with few jumps", section(alt, (alt, 0.7, 6), (jumps, 0.2, 6)), new[] { alt }, SectionFitReason.Dominant, alt),

            refused("nothing ticked", jumpsSection, Array.Empty<Skillset>(), SectionFitReason.NothingTicked),
            refused("mixed section", jumpsSection with { Mixed = true }, new[] { jumps }, SectionFitReason.ComboOnly),
            refused("another one dominates", jumpsSection, new[] { finger_control, streams }, SectionFitReason.OtherDominant, jumps),
            refused("tech is only played when found for it", section(jumps, (jumps, 0.8, 6), (tech, 0.5, 7)), new[] { tech }, SectionFitReason.OtherDominant, jumps),
            refused("no note skillset", section(low_ar, (low_ar, 0.9, 6)), new[] { jumps }, SectionFitReason.NoDominant),
            refused("alt with jumps", section(alt, (alt, 0.6, 6), (jumps, 0.21, 5)), new[] { alt }, SectionFitReason.TooManyJumps, alt, 0.20),
            refused("plain streams for spaced streams", section(streams, (streams, 0.9, 6), (spaced, 0.1, 5)), new[] { spaced }, SectionFitReason.MissingLabel, spaced),
            refused("dominant with a small share", section(streams, (jumps, 0.35, 6.6), (streams, 0.6, 6)), new[] { jumps }, SectionFitReason.ShareTooLow, jumps, 0.65),
        };

        [TestCaseSource(nameof(AlternateCases))]
        public void TestAlternate(MapSegment section, Skillset[] ticked, SectionFitReason reason, Skillset? playedFor, Skillset? subject, double? limit)
        {
            foreach (var fit in new[] { SectionFit.Alternate(section, ticked), SectionFit.Of(section, new SectionRequest(ticked, SkillsetMixMode.Alternate, false)) })
            {
                check(fit, reason, subject, limit);
                Assert.That(fit.PlayedFor, Is.EqualTo(playedFor));
                Assert.That(fit.Played?.Skillset, Is.EqualTo(playedFor));

                if (playedFor is Skillset skillset)
                    Assert.That(fit.Played!.Purity, Is.EqualTo(section.Shares[skillset]));
            }

            Assert.That(SkillsetCombinations.PlayableAs(section, ticked), Is.EqualTo(playedFor));
        }

        private static MapSegment comboSection => section(jumps, (jumps, 0.45, 6), (streams, 0.5, 6.4));

        public static IEnumerable<TestCaseData> ComboCases => new[]
        {
            new TestCaseData(comboSection, new[] { jumps, streams }, SectionFitReason.Combo, null, null).SetArgDisplayNames("both at the same level"),
            new TestCaseData(comboSection with { Mixed = true }, new[] { jumps, streams }, SectionFitReason.Combo, null, null).SetArgDisplayNames("mixed section"),
            new TestCaseData(comboSection, new[] { jumps, streams, tech }, SectionFitReason.ShareTooLow, tech, 0.3).SetArgDisplayNames("one is missing"),
            new TestCaseData(section(jumps, (jumps, 0.7, 6), (streams, 0.29, 6)), new[] { jumps, streams }, SectionFitReason.ShareTooLow, streams, 0.3).SetArgDisplayNames("one has too few notes"),
            new TestCaseData(comboSection, new[] { jumps, tech }, SectionFitReason.OtherLabel, streams, null).SetArgDisplayNames("another skillset"),
            new TestCaseData(section(streams, (alt, 0.4, 5), (streams, 0.5, 8)), new[] { alt, streams }, SectionFitReason.TooEasyNextToHardest, alt, null).SetArgDisplayNames("not the same level"),
        };

        [TestCaseSource(nameof(ComboCases))]
        public void TestCombo(MapSegment section, Skillset[] ticked, SectionFitReason reason, Skillset? subject, double? limit)
        {
            foreach (var fit in new[] { SectionFit.Combo(section, ticked), SectionFit.Of(section, new SectionRequest(ticked, SkillsetMixMode.Combo, false)) })
            {
                check(fit, reason, subject, limit);
                Assert.That(fit.PlayedFor, Is.Null);
                Assert.That(fit.Played, reason == SectionFitReason.Combo ? Is.SameAs(section) : Is.Null);
            }

            Assert.That(SkillsetCombinations.IsComboMatch(section, ticked), Is.EqualTo(reason == SectionFitReason.Combo));
        }

        [Test]
        public void TestMinimumSharesOnlyRaiseWhatIsAsked()
        {
            var bursts_section = section(bursts, (bursts, 0.68, 6), (jumps, 0.2, 5));

            SectionFit of(double? minimum, MapSegment? part = null)
                => SectionFit.Of(part ?? bursts_section, new SectionRequest(new[] { bursts }, SkillsetMixMode.Alternate, false,
                    MinimumShares: minimum is double m ? new Dictionary<Skillset, double> { [bursts] = m } : null));

            // No setting, or one under the skillset's own (0.6): nothing changes.
            Assert.That(of(null).Reason, Is.EqualTo(SectionFitReason.Dominant));
            Assert.That(of(0.6).Reason, Is.EqualTo(SectionFitReason.Dominant));
            Assert.That(of(0.68).Reason, Is.EqualTo(SectionFitReason.Dominant));

            // Raised over what a section found for the skillset has: not played, even though the index keeps it.
            var strict = of(0.75);
            Assert.That(strict.Reason, Is.EqualTo(SectionFitReason.ShareTooLow));
            Assert.That(strict.Limit, Is.EqualTo(0.75));
            Assert.That(strict.Share, Is.EqualTo(0.68));

            // The same for a section found for another skillset.
            var foundForJumps = bursts_section with { Skillset = jumps, Purity = 0.2 };
            Assert.That(of(null, foundForJumps).Reason, Is.EqualTo(SectionFitReason.Dominant));
            Assert.That(of(0.75, foundForJumps).Reason, Is.EqualTo(SectionFitReason.ShareTooLow));

            // A section made by the player has no shares: its label decides, so it is kept.
            var made = bursts_section with { Shares = new Dictionary<Skillset, double>(), LabelStars = null };
            Assert.That(of(0.9, made).Reason, Is.EqualTo(SectionFitReason.Dominant));

            // The setting doesn't touch combos.
            var combo = SectionFit.Of(comboSection, new SectionRequest(new[] { jumps, streams }, SkillsetMixMode.Combo, false,
                MinimumShares: new Dictionary<Skillset, double> { [jumps] = 0.9, [streams] = 0.9 }));
            Assert.That(combo.Reason, Is.EqualTo(SectionFitReason.Combo));
        }

        private static void check(SectionFit fit, SectionFitReason reason, Skillset? subject, double? limit)
        {
            TestContext.Out.WriteLine(fit.Describe());

            Assert.That(fit.Reason, Is.EqualTo(reason));
            Assert.That(fit.Fits, Is.EqualTo(fit.Played != null));
            Assert.That(fit.Subject, Is.EqualTo(subject));
            Assert.That(fit.Limit, Is.EqualTo(limit));
        }

        [Test]
        public void TestOneSkillsetIsNoCombo()
        {
            // With one skillset ticked, the combo mode plays what the other mode does.
            Assert.That(SectionFit.Of(jumpsSection, new SectionRequest(new[] { jumps }, SkillsetMixMode.Combo, false)).Reason, Is.EqualTo(SectionFitReason.Dominant));
        }

        private static MapSegment streamsSection(bool isLong) => section(streams, (streams, 0.9, 6)) with { Long = isLong };

        public static IEnumerable<TestCaseData> RequestCases => new[]
        {
            new TestCaseData(jumpsSection with { StarRating = null }, new SectionRequest(new[] { jumps }, SkillsetMixMode.Alternate, false), SectionFitReason.NotRated),
            new TestCaseData(jumpsSection, new SectionRequest(new[] { jumps }, SkillsetMixMode.Alternate, false, 6, 6), SectionFitReason.Dominant),
            new TestCaseData(jumpsSection, new SectionRequest(new[] { jumps }, SkillsetMixMode.Alternate, false, 6.1, 7), SectionFitReason.TooEasy),
            new TestCaseData(jumpsSection, new SectionRequest(new[] { jumps }, SkillsetMixMode.Alternate, false, 5, 5.9), SectionFitReason.TooHard),
            new TestCaseData(comboSection, new SectionRequest(new[] { jumps, streams }, SkillsetMixMode.Combo, false, 5, 5.9), SectionFitReason.TooHard),
            new TestCaseData(jumpsSection, new SectionRequest(new[] { jumps }, SkillsetMixMode.Alternate, false, Duration: new SegmentDuration(0, 12)), SectionFitReason.Dominant),
            new TestCaseData(jumpsSection, new SectionRequest(new[] { jumps }, SkillsetMixMode.Alternate, false, Duration: new SegmentDuration(0, 10)), SectionFitReason.TooLong),
            new TestCaseData(streamsSection(true), new SectionRequest(new[] { streams }, SkillsetMixMode.Alternate, true), SectionFitReason.Dominant),
            new TestCaseData(streamsSection(true), new SectionRequest(new[] { streams }, SkillsetMixMode.Alternate, false), SectionFitReason.LongStreams),
            new TestCaseData(streamsSection(false), new SectionRequest(new[] { streams }, SkillsetMixMode.Alternate, true), SectionFitReason.NotLongStreams),
            // The option is for streams only.
            new TestCaseData(jumpsSection, new SectionRequest(new[] { jumps, streams }, SkillsetMixMode.Alternate, true), SectionFitReason.Dominant),
        };

        [TestCaseSource(nameof(RequestCases))]
        public void TestRequest(MapSegment section, SectionRequest request, SectionFitReason reason)
        {
            var fit = SectionFit.Of(section, request);
            TestContext.Out.WriteLine(fit.Describe());

            Assert.That(fit.Reason, Is.EqualTo(reason));
            Assert.That(fit.Played != null, Is.EqualTo(fit.Fits));
        }

        [Test]
        public void TestEveryReasonHasWords([Values] SectionFitReason reason)
        {
            var fit = new SectionFit { Reason = reason, Section = jumpsSection, Subject = jumps, Request = new SectionRequest(new[] { jumps, streams }, SkillsetMixMode.Combo, false) };
            Assert.That(fit.Describe(), Is.Not.Empty);
        }

        [Test]
        public void TestDescriptionHasTheNumbers()
        {
            Assert.That(SectionFit.Alternate(jumpsSection, new[] { jumps }).Describe(), Does.Contain("80 %"));
            Assert.That(SectionFit.Alternate(section(alt, (alt, 0.6, 6), (jumps, 0.35, 5)), new[] { alt }).Describe(), Does.Contain("35 %").And.Contain("20 %"));
        }

        [TestCase(jumps, 0.65, 0.65, ExpectedResult = true)]
        [TestCase(jumps, 0.64, 0.64, ExpectedResult = false)]
        [TestCase(alt, 0.6, 0.20, ExpectedResult = true)]
        [TestCase(alt, 0.6, 0.21, ExpectedResult = false)]
        public bool TestRegular(Skillset skillset, double share, double jumpShare) => SectionFit.IsRegular(skillset, share, jumpShare, SkillsetCombinations.MinimumShare(skillset));

        [TestCase(0.3, false, 0.3, ExpectedResult = true)]
        [TestCase(0.29, false, 0.5, ExpectedResult = false)]
        [TestCase(0.5, false, 0.29, ExpectedResult = false)]
        [TestCase(0.7, true, 0.3, ExpectedResult = false)]
        public bool TestMixed(double share, bool isRegular, double partner) => SectionFit.IsMixed(share, isRegular, new[] { 0.1, partner });

        // Purest first: half of the margin or 10 %, a majority, no less than it has, a property skillset down to half of its margin, a combo's share.
        [TestCase(bursts, false, 0.95, 0.6, ExpectedResult = 0.85)]
        [TestCase(bursts, false, 0.64, 0.6, ExpectedResult = 0.62)]
        [TestCase(bursts, false, 0.4, 0.4, ExpectedResult = 0.4)]
        [TestCase(finger_control, false, 0.45, 0.35, ExpectedResult = 0.45)]
        [TestCase(low_ar, false, 0.9, 0.5, ExpectedResult = 0.7)]
        [TestCase(bursts, true, 0.5, 0.5, ExpectedResult = 0.3)]
        public double TestPlayedMinimumShare(Skillset skillset, bool mixed, double current, double floor)
            => Math.Round(SectionFit.PlayedMinimumShare(jumpsSection with { Skillset = skillset, Mixed = mixed }, current, floor, 0.5, 0.1, SkillsetCombinations.PLAYED_MIN_SHARE), 6);

        [Test]
        public void TestHardestLabels()
        {
            var stars = new Dictionary<Skillset, double> { [jumps] = 8, [streams] = 6, [bursts] = 6.8 };
            Assert.That(SectionFit.HardestLabels(new[] { jumps, streams, bursts }, stars), Is.EqualTo(new[] { jumps, bursts }));
            Assert.That(SectionFit.HardestLabels(new[] { streams }, stars), Is.EqualTo(new[] { streams }));
            Assert.That(SectionFit.HardestLabels(Array.Empty<Skillset>(), stars), Is.Empty);
        }
    }
}
