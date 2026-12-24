// Copyright (c) ppy Pty Ltd <contact@ppy.sh>. Licensed under the MIT Licence.
// See the LICENCE file in the repository root for full licence text.

using System;
using System.IO;
using NUnit.Framework;
using osu.Framework.Testing;
using osu.Game.OsuSR;

namespace osu.Game.Tests.NonVisual.OsuSR
{
    [TestFixture]
    public class BlobStoreTest
    {
        private const string file = "blobs.bin";

        private TemporaryNativeStorage storage = null!;

        [SetUp]
        public void SetUp() => storage = new TemporaryNativeStorage($"osu-sr-blobs-{Guid.NewGuid()}");

        [TearDown]
        public void TearDown() => storage.Dispose();

        private BlobStore open(int version = 1, long maximumSize = 1_000_000) => new BlobStore(storage, file, version, maximumSize);

        [Test]
        public void TestEntriesSurviveARestartAndTheLastOneCounts()
        {
            var store = open();
            Assert.That(store.Get("a"), Is.Null);

            store.Set("a", new byte[] { 1, 2, 3 });
            store.Set("b", Array.Empty<byte>());
            store.Set("a", new byte[] { 4 });

            foreach (var opened in new[] { store, open() })
            {
                Assert.That(opened.Count, Is.EqualTo(2));
                Assert.That(opened.Get("a"), Is.EqualTo(new byte[] { 4 }));
                Assert.That(opened.Get("b"), Is.Empty);
            }
        }

        [Test]
        public void TestAnotherVersionStartsAgain()
        {
            open().Set("a", new byte[] { 1 });
            Assert.That(open(2).Get("a"), Is.Null);
            Assert.That(storage.GetStream(file).Length, Is.EqualTo(8));
        }

        [Test]
        public void TestAnEntryCutShortIsLeftOut()
        {
            var store = open();
            store.Set("a", new byte[] { 1, 2, 3 });
            store.Set("b", new byte[100]);

            using (var stream = storage.GetStream(file, FileAccess.ReadWrite, FileMode.Open))
                stream.SetLength(stream.Length - 50);

            var opened = open();
            Assert.That(opened.Get("a"), Is.EqualTo(new byte[] { 1, 2, 3 }));
            Assert.That(opened.Get("b"), Is.Null);

            // What is added after it isn't lost.
            opened.Set("c", new byte[] { 5 });
            Assert.That(open().Get("c"), Is.EqualTo(new byte[] { 5 }));
        }

        [Test]
        public void TestADamagedEntryIsNotThere()
        {
            open().Set("a", new byte[] { 1, 2, 3 });

            using (var stream = storage.GetStream(file, FileAccess.ReadWrite, FileMode.Open))
            {
                stream.Seek(-1, SeekOrigin.End);
                stream.WriteByte(9);
            }

            Assert.That(open().Get("a"), Is.Null);
        }

        [Test]
        public void TestTheFileIsBounded()
        {
            var store = open(maximumSize: 100);
            store.Set("a", new byte[200]);
            store.Set("b", new byte[1]);

            Assert.That(store.Get("a"), Has.Length.EqualTo(200));
            Assert.That(store.Get("b"), Is.Null);
        }
    }
}
