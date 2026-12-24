// Copyright (c) ppy Pty Ltd <contact@ppy.sh>. Licensed under the MIT Licence.
// See the LICENCE file in the repository root for full licence text.

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using NUnit.Framework;
using osu.Framework.Testing;
using osu.Game.OsuSR;

namespace osu.Game.Tests.NonVisual.OsuSR
{
    [TestFixture]
    public class SessionSettingsTest
    {
        [Test]
        public void TestSavedSkillsetsAreRestoredAsTheyWere()
        {
            using var storage = new TemporaryNativeStorage("osu-sr-settings");

            new SessionSettings { Skillsets = new System.Collections.Generic.List<string>(), MinimumStars = 5, MaximumStars = 7 }.Save(storage);
            var settings = SessionSettings.Load(storage);

            // Jumps is only the default of a first start: it must not come back once other skillsets were saved.
            Assert.That(settings.Skillsets, Is.Empty);

            var other = new SessionSettings();
            other.Skillsets.Clear();
            other.Skillsets.Add("Streams");
            other.Save(storage);

            Assert.That(SessionSettings.Load(storage).Skillsets, Is.EqualTo(new[] { "Streams" }));
            Assert.That(SessionSettings.Load(storage).ParsedSkillsets.ToArray(), Is.EqualTo(new[] { Skillset.Streams }));
        }

        [Test]
        public void TestUnknownModsAreLeftOut()
        {
            var settings = new SessionSettings
            {
                Mods = new System.Collections.Generic.List<osu.Game.Online.API.APIMod>
                {
                    new osu.Game.Online.API.APIMod { Acronym = "HD" },
                    new osu.Game.Online.API.APIMod { Acronym = "ZZZ" },
                },
            };

            var mods = settings.ModsFor(new osu.Game.Rulesets.Osu.OsuRuleset());
            Assert.That(mods.Select(m => m.Acronym), Is.EqualTo(new[] { "HD" }));
        }

        [Test]
        public void TestNullListsInTheFileKeepTheirDefaults()
        {
            using var storage = new TemporaryNativeStorage("osu-sr-settings-null");
            using (var writer = new System.IO.StreamWriter(storage.GetStorageForDirectory("osu-sr").CreateFileSafely(SessionSettings.DEFAULT_FILE)))
                writer.Write("{\"Skillsets\": null, \"Mods\": null, \"MinimumStars\": 5}");

            var settings = SessionSettings.Load(storage);
            Assert.That(settings.Skillsets, Is.EqualTo(new SessionSettings().Skillsets));
            Assert.That(settings.Mods, Is.Empty);
            Assert.That(settings.MinimumStars, Is.EqualTo(5));
        }

        [Test]
        public void TestMinimumSharesOfOldFilesAreTheDefaults()
        {
            using var storage = new TemporaryNativeStorage("osu-sr-settings-old");

            // A file saved before the minimum share setting existed.
            using (var output = storage.GetStorageForDirectory("osu-sr").CreateFileSafely(SessionSettings.DEFAULT_FILE))
            using (var writer = new StreamWriter(output))
                writer.Write("{ \"Skillsets\": [\"Bursts\"], \"MinimumStars\": 5, \"MaximumStars\": 6 }");

            var settings = SessionSettings.Load(storage);

            Assert.That(settings.Skillsets, Is.EqualTo(new[] { "Bursts" }));
            Assert.That(settings.MinimumSkillsetShare, Is.Zero);
            Assert.That(settings.SkillsetMinimumShares, Is.Empty);

            // Nothing changes: every skillset keeps its own minimum share.
            foreach (var skillset in Enum.GetValues<Skillset>())
                Assert.That(settings.MinimumShares()[skillset], Is.EqualTo(SkillsetCombinations.MinimumShare(skillset)), skillset.ToString());

            Assert.That(SkillsetCombinations.RaisedShares(settings.MinimumShares()), Is.Empty);
        }

        [Test]
        public void TestMinimumSharesAreSaved()
        {
            using var storage = new TemporaryNativeStorage("osu-sr-settings-shares");

            new SessionSettings
            {
                MinimumSkillsetShare = 0.7,
                SkillsetMinimumShares = new Dictionary<string, double> { [nameof(Skillset.Bursts)] = 0.8, ["NotASkillset"] = 0.9 },
            }.Save(storage);

            var settings = SessionSettings.Load(storage);
            var shares = settings.MinimumShares();

            Assert.That(settings.MinimumSkillsetShare, Is.EqualTo(0.7));
            Assert.That(shares[Skillset.Bursts], Is.EqualTo(0.8));
            Assert.That(shares[Skillset.Jumps], Is.EqualTo(0.7));
            Assert.That(shares[Skillset.Streams], Is.EqualTo(0.7));

            // Tech, low AR and reading keep their own.
            Assert.That(shares[Skillset.Tech], Is.EqualTo(SkillsetCombinations.MinimumShare(Skillset.Tech)));
        }
    }
}
