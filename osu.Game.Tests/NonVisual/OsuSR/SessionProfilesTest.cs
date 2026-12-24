// Copyright (c) ppy Pty Ltd <contact@ppy.sh>. Licensed under the MIT Licence.
// See the LICENCE file in the repository root for full licence text.

using System.Collections.Generic;
using NUnit.Framework;
using osu.Framework.Testing;
using osu.Game.OsuSR;

namespace osu.Game.Tests.NonVisual.OsuSR
{
    [TestFixture]
    public class SessionProfilesTest
    {
        [Test]
        public void TestSaveListLoadDelete()
        {
            using var storage = new TemporaryNativeStorage("osu-sr-profiles");

            Assert.That(SessionProfiles.List(storage), Is.Empty);

            var settings = new SessionSettings { Skillsets = new List<string> { "Streams" }, MinimumStars = 5, MaximumStars = 7, SessionMinutes = 20 };
            Assert.That(SessionProfiles.Save(storage, "streams soir", settings), Is.True);
            Assert.That(SessionProfiles.Save(storage, "Alt", new SessionSettings()), Is.True);

            // Saving a profile doesn't change which file the settings go to.
            Assert.That(settings.FileName, Is.EqualTo(SessionSettings.DEFAULT_FILE));
            Assert.That(SessionProfiles.List(storage), Is.EqualTo(new[] { "Alt", "streams soir" }));

            var loaded = SessionProfiles.Load(storage, "streams soir")!;
            Assert.That(loaded.Skillsets, Is.EqualTo(new[] { "Streams" }));
            Assert.That(loaded.MinimumStars, Is.EqualTo(5));
            Assert.That(loaded.SessionMinutes, Is.EqualTo(20));

            SessionProfiles.Delete(storage, "streams soir");
            Assert.That(SessionProfiles.List(storage), Is.EqualTo(new[] { "Alt" }));
            Assert.That(SessionProfiles.Load(storage, "streams soir"), Is.Null);
        }

        [Test]
        public void TestEmptyOrUnsafeNames()
        {
            using var storage = new TemporaryNativeStorage("osu-sr-profiles-names");

            Assert.That(SessionProfiles.Save(storage, "  ", new SessionSettings()), Is.False);
            Assert.That(SessionProfiles.Save(storage, "a/b", new SessionSettings()), Is.True);
            Assert.That(SessionProfiles.List(storage), Is.EqualTo(new[] { "ab" }));
        }
    }
}
