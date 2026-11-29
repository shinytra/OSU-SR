// Copyright (c) ppy Pty Ltd <contact@ppy.sh>. Licensed under the MIT Licence.
// See the LICENCE file in the repository root for full licence text.

using System.Net;
using NUnit.Framework;
using osu.Game.OsuSR.Versus;

namespace osu.Game.Tests.NonVisual.OsuSR
{
    [TestFixture]
    public class VersusRoomCodeTest
    {
        [Test]
        public void TestRoundTrip()
        {
            string code = VersusRoomCode.Encode(IPAddress.Parse("203.0.113.42"), 7270, 51234);

            Assert.That(code, Does.StartWith("SR-").And.Length.EqualTo(16));
            Assert.That(VersusRoomCode.TryDecode(code, 1, out string host, out int port, out int udp, out string? secret), Is.True);
            Assert.That(host, Is.EqualTo("203.0.113.42"));
            Assert.That(port, Is.EqualTo(7270));
            Assert.That(udp, Is.EqualTo(51234));

            // Lower case and missing dash are fine when pasting.
            Assert.That(VersusRoomCode.TryDecode(code.ToLowerInvariant().Replace("-", string.Empty), 1, out host, out port, out udp, out secret), Is.True);
            Assert.That((host, port), Is.EqualTo(("203.0.113.42", 7270)));
        }

        [Test]
        public void TestHostCodeWithRoomSecret()
        {
            string code = VersusRoomCode.Encode(IPAddress.Parse("203.0.113.42"), 7270, 51234, new byte[] { 1, 2, 3, 4, 5 });

            Assert.That(code, Does.StartWith("SR-").And.Length.EqualTo(24));
            Assert.That(VersusRoomCode.TryDecode(code, 1, out string host, out int tcp, out int udp, out string? secret), Is.True);
            Assert.That((host, tcp, udp), Is.EqualTo(("203.0.113.42", 7270, 51234)));

            // The room is named by the last characters of the code, which is how the host finds it too.
            Assert.That(secret, Is.EqualTo(code[^8..]));
        }

        [Test]
        public void TestPlainAddress()
        {
            Assert.That(VersusRoomCode.TryDecode("192.168.1.20:9000", 7270, out string host, out int port, out int udp, out string? secret), Is.True);
            Assert.That((host, port), Is.EqualTo(("192.168.1.20", 9000)));

            Assert.That(VersusRoomCode.TryDecode("my.host", 7270, out host, out port, out udp, out secret), Is.True);
            Assert.That((host, port), Is.EqualTo(("my.host", 7270)));

            Assert.That(VersusRoomCode.TryDecode("  ", 7270, out _, out _, out _, out _), Is.False);
        }
    }
}
