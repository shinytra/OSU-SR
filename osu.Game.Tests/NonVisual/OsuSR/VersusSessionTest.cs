// Copyright (c) ppy Pty Ltd <contact@ppy.sh>. Licensed under the MIT Licence.
// See the LICENCE file in the repository root for full licence text.

using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Sockets;
using System.Threading;
using NUnit.Framework;
using osu.Game.OsuSR;
using osu.Game.OsuSR.Versus;

namespace osu.Game.Tests.NonVisual.OsuSR
{
    [TestFixture]
    public class VersusSessionTest
    {
        private static int freePort()
        {
            var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            int port = ((IPEndPoint)listener.LocalEndpoint).Port;
            listener.Stop();
            return port;
        }

        private static void waitFor(Func<bool> condition)
        {
            var end = DateTime.UtcNow.AddSeconds(10);

            while (!condition())
            {
                if (DateTime.UtcNow > end)
                    Assert.Fail("Timed out");

                Thread.Sleep(20);
            }
        }

        private static (VersusSession Host, VersusSession Guest) connect(string[] hostLibrary, string[] guestLibrary)
        {
            var host = new VersusSession("Hôte");
            var guest = new VersusSession("Invité");
            host.SetLocalLibrary(hostLibrary);
            guest.SetLocalLibrary(guestLibrary);

            int port = freePort();
            host.Host(port);
            guest.Join("127.0.0.1", port, 0);

            waitFor(() => host.OpponentLibrary != null && guest.OpponentLibrary != null);
            return (host, guest);
        }

        /// <summary>Someone else than the other player may reach an open port: nothing they send may drop the session.</summary>
        [Test]
        public void TestGarbageFromTheNetworkIsIgnored()
        {
            var host = new VersusSession("Hôte");
            host.SetLocalLibrary(new[] { "a" });
            int port = freePort();
            host.Host(port);

            using var client = new TcpClient();
            client.Connect(IPAddress.Loopback, port);
            using var writer = new System.IO.StreamWriter(client.GetStream());
            writer.AutoFlush = true;
            writer.NewLine = "\n";

            string[] lines =
            {
                "not json at all",
                "{}",
                "[]",
                "null",
                "{\"Type\":\"round\"}",
                "{\"Type\":\"final\"}",
                "{\"Type\":\"score\",\"Score\":null}",
                "{\"Type\":\"verdict\",\"Verdict\":{}}",
                "{\"Type\":\"config\",\"Config\":{}}",
                "{\"Type\":\"draft-ban\",\"Names\":[]}",
                "{\"Type\":\"draft-ban\",\"Names\":[\"x\"]}",
                "{\"Type\":\"library\",\"Hashes\":null}",
                "{\"Type\":\"pong\",\"Stamp\":-9223372036854775808}",
                "{\"Type\":\"go\"}",
                "{\"Type\":\"ready\"}",
                "{\"Type\":\"died\"}",
                "{\"Type\":\"file-chunk\"}",
                "{\"Type\":\"no-such-type\",\"Version\":99}",
                "{\"Type\":123}",
            };

            foreach (string line in lines)
                writer.WriteLine(line);

            // The session is still there and still talks to a well-behaved player.
            writer.WriteLine("{\"Type\":\"hello\",\"Version\":" + VersusSession.PROTOCOL_VERSION + ",\"Name\":\"Pirate\"}");
            waitFor(() => host.OpponentName == "Pirate");
            Assert.That(host.IsConnected, Is.True);
        }

        [Test]
        public void TestIncompatibleVersionDisconnects()
        {
            var host = new VersusSession("Hôte");
            int port = freePort();
            host.Host(port);

            using var client = new TcpClient();
            client.Connect(IPAddress.Loopback, port);
            using var writer = new System.IO.StreamWriter(client.GetStream());
            writer.AutoFlush = true;
            writer.NewLine = "\n";
            writer.WriteLine("{\"Type\":\"hello\",\"Version\":" + (VersusSession.PROTOCOL_VERSION + 1) + ",\"Name\":\"Vieux\"}");

            waitFor(() => host.Status.Contains("incompatible"));
            Assert.That(host.IsConnected, Is.False);
        }

        [Test]
        public void TestLibrariesAreCompared()
        {
            var (host, guest) = connect(new[] { "a", "b", "c" }, new[] { "b", "c", "d" });

            using (host)
            using (guest)
            {
                Assert.That(host.OpponentName, Is.EqualTo("Invité"));
                Assert.That(guest.OpponentName, Is.EqualTo("Hôte"));
                Assert.That(host.CommonCount, Is.EqualTo(2));
                Assert.That(guest.CommonCount, Is.EqualTo(2));
            }
        }

        [Test]
        public void TestGuestReceivesTheSeriesInOrder()
        {
            var (host, guest) = connect(new[] { "a" }, new[] { "a" });

            using (host)
            using (guest)
            {
                VersusConfig? received = null;
                guest.ConfigReceived += c => received = c;

                host.StartSeries(new VersusConfig { SeriesLength = 3 });
                waitFor(() => received != null);
                Assert.That(received!.SeriesLength, Is.EqualTo(3));

                for (int i = 0; i < 3; i++)
                    host.SendPart(new VersusPart { Index = i, Hash = $"hash{i}", Segment = segment() });

                host.SendEndOfSeries();

                var token = new CancellationTokenSource(5000).Token;

                for (int i = 0; i < 3; i++)
                    Assert.That(guest.WaitForPart(token)?.Hash, Is.EqualTo($"hash{i}"));

                Assert.That(guest.WaitForPart(token), Is.Null);
            }
        }

        [Test]
        public void TestBothStartTogetherAndScoresAreShared()
        {
            var (host, guest) = connect(new[] { "a" }, new[] { "a" });

            using (host)
            using (guest)
            {
                host.StartSeries(new VersusConfig());
                int started = 0;

                host.SignalReady(() => Interlocked.Increment(ref started));
                Thread.Sleep(200);
                Assert.That(started, Is.Zero, "the host waits for the guest");

                guest.SignalReady(() => Interlocked.Increment(ref started));
                waitFor(() => Volatile.Read(ref started) == 2);

                guest.SendScore(new VersusScore { Score = 1234, Combo = 5 });
                waitFor(() => host.OpponentScore?.Score == 1234);

                guest.SendFinal(new VersusScore { Score = 5000 });
                waitFor(() => host.OpponentFinal?.Score == 5000);
            }
        }

        private static MapSegment segment() => new MapSegment
        {
            Skillset = Skillset.Jumps,
            StartTime = 1000,
            FirstObjectTime = 2000,
            EndTime = 9000,
            ObjectCount = 40,
            StarRating = 5.5,
            Scores = new Dictionary<Skillset, double> { [Skillset.Jumps] = 3.5 },
            Labels = new[] { Skillset.Jumps },
        };
    }
}
