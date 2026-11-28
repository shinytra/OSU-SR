// Copyright (c) ppy Pty Ltd <contact@ppy.sh>. Licensed under the MIT Licence.
// See the LICENCE file in the repository root for full licence text.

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
    }
}
