// Copyright (c) ppy Pty Ltd <contact@ppy.sh>. Licensed under the MIT Licence.
// See the LICENCE file in the repository root for full licence text.

using System;
using System.Net;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;
using NUnit.Framework;
using osu.Game.OsuSR.Versus;

namespace osu.Game.Tests.NonVisual.OsuSR
{
    [TestFixture]
    public class ReliableUdpStreamTest
    {
        private static (ReliableUdpStream A, ReliableUdpStream B) createPair(double lossRate)
        {
            var socketA = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
            var socketB = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
            var endpointA = (IPEndPoint)socketA.Client.LocalEndPoint!;
            var endpointB = (IPEndPoint)socketB.Client.LocalEndPoint!;

            return (new ReliableUdpStream(socketA, endpointB, lossRate), new ReliableUdpStream(socketB, endpointA, lossRate));
        }

        private static byte[] readExactly(ReliableUdpStream stream, int count)
        {
            byte[] data = new byte[count];
            int read = 0;

            while (read < count)
            {
                int n = stream.Read(data, read, count - read);
                Assert.That(n, Is.GreaterThan(0), "stream ended early");
                read += n;
            }

            return data;
        }

        [Test]
        public void TestBothSidesConnect()
        {
            var (a, b) = createPair(0);

            using (a)
            using (b)
            {
                var token = CancellationToken.None;
                Assert.That(a.WaitConnected(TimeSpan.FromSeconds(5), token), Is.True);
                Assert.That(b.WaitConnected(TimeSpan.FromSeconds(5), token), Is.True);
            }
        }

        [Test]
        public void TestDataArrivesInOrderDespitePacketLoss()
        {
            var (a, b) = createPair(0.2);

            using (a)
            using (b)
            {
                byte[] toB = new byte[1_500_000];
                byte[] toA = new byte[200_000];
                new Random(1).NextBytes(toB);
                new Random(2).NextBytes(toA);

                var send = Task.Run(() =>
                {
                    a.Write(toB, 0, toB.Length);
                    b.Write(toA, 0, toA.Length);
                });

                var receivedByB = Task.Run(() => readExactly(b, toB.Length));
                var receivedByA = Task.Run(() => readExactly(a, toA.Length));

                Assert.That(Task.WaitAll(new Task[] { send, receivedByB, receivedByA }, TimeSpan.FromSeconds(60)), Is.True, "timed out");
                Assert.That(receivedByB.GetAwaiter().GetResult(), Is.EqualTo(toB));
                Assert.That(receivedByA.GetAwaiter().GetResult(), Is.EqualTo(toA));
            }
        }

        [Test]
        public void TestClosingEndsTheOtherSide()
        {
            var (a, b) = createPair(0);

            using (b)
            {
                Assert.That(a.WaitConnected(TimeSpan.FromSeconds(5), CancellationToken.None), Is.True);
                a.Dispose();

                var read = Task.Run(() => b.Read(new byte[10], 0, 10));
                Assert.That(read.Wait(TimeSpan.FromSeconds(5)), Is.True);
                Assert.That(read.GetAwaiter().GetResult(), Is.Zero);
            }
        }
    }
}
