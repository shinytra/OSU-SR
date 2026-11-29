// Copyright (c) ppy Pty Ltd <contact@ppy.sh>. Licensed under the MIT Licence.
// See the LICENCE file in the repository root for full licence text.

using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using NUnit.Framework;
using osu.Game.OsuSR.Versus;

namespace osu.Game.Tests.NonVisual.OsuSR
{
    [TestFixture]
    public class VersusRelayTest
    {
        [Test]
        public void TestBuildUri()
        {
            Assert.That(VersusRelay.BuildUri("https://x.workers.dev/", "ABCD2345", true)!.ToString(), Is.EqualTo("wss://x.workers.dev/room/abcd2345?role=host"));
            Assert.That(VersusRelay.BuildUri("x.workers.dev", "ABCD2345", false)!.ToString(), Is.EqualTo("wss://x.workers.dev/room/abcd2345?role=guest"));
            Assert.That(VersusRelay.BuildUri("", "ABCD2345", true), Is.Null);
        }

        /// <summary>A stand-in for the Cloudflare relay: says "paired" when both are there, and copies binary messages across.</summary>
        private sealed class FakeRelay : IDisposable
        {
            private readonly HttpListener listener = new HttpListener();
            private readonly Dictionary<string, WebSocket> sockets = new Dictionary<string, WebSocket>();
            private readonly object gate = new object();

            public string Url { get; }

            public FakeRelay()
            {
                var probe = new TcpListener(IPAddress.Loopback, 0);
                probe.Start();
                int port = ((IPEndPoint)probe.LocalEndpoint).Port;
                probe.Stop();

                Url = $"ws://127.0.0.1:{port}";
                listener.Prefixes.Add($"http://127.0.0.1:{port}/");
                listener.Start();
                Task.Run(accept);
            }

            private async Task accept()
            {
                try
                {
                    while (true)
                    {
                        var context = await listener.GetContextAsync().ConfigureAwait(false);
                        _ = Task.Run(() => serve(context));
                    }
                }
                catch (Exception)
                {
                }
            }

            private async Task serve(HttpListenerContext context)
            {
                string role = context.Request.QueryString["role"]!;
                var ws = (await context.AcceptWebSocketAsync(null).ConfigureAwait(false)).WebSocket;

                lock (gate)
                    sockets[role] = ws;

                WebSocket[] both;

                lock (gate)
                    both = sockets.Count == 2 ? new[] { sockets["host"], sockets["guest"] } : Array.Empty<WebSocket>();

                foreach (var s in both)
                    await s.SendAsync(Encoding.UTF8.GetBytes("paired"), WebSocketMessageType.Text, true, CancellationToken.None).ConfigureAwait(false);

                byte[] buffer = new byte[4096];

                while (ws.State == WebSocketState.Open)
                {
                    var result = await ws.ReceiveAsync(buffer, CancellationToken.None).ConfigureAwait(false);

                    if (result.MessageType == WebSocketMessageType.Close)
                        break;

                    WebSocket? peer;

                    lock (gate)
                        sockets.TryGetValue(role == "host" ? "guest" : "host", out peer);

                    if (peer != null)
                        await peer.SendAsync(new ArraySegment<byte>(buffer, 0, result.Count), WebSocketMessageType.Binary, true, CancellationToken.None).ConfigureAwait(false);
                }
            }

            public void Dispose() => listener.Close();
        }

        [Test]
        public void TestTwoPlayersTalkThroughRelay()
        {
            using var relay = new FakeRelay();
            using var token = new CancellationTokenSource(TimeSpan.FromSeconds(20));

            var hostTask = VersusRelay.ConnectAsync(relay.Url, "ABCD2345", true, TimeSpan.FromSeconds(10), token.Token);
            var guestTask = VersusRelay.ConnectAsync(relay.Url, "ABCD2345", false, TimeSpan.FromSeconds(10), token.Token);

            Assert.That(Task.WaitAll(new Task[] { hostTask, guestTask }, TimeSpan.FromSeconds(15)));

            using var host = hostTask.GetAwaiter().GetResult();
            using var guest = guestTask.GetAwaiter().GetResult();

            Assert.That(host, Is.Not.Null);
            Assert.That(guest, Is.Not.Null);

            byte[] hello = Encoding.UTF8.GetBytes("hello\n");
            host!.Write(hello, 0, hello.Length);

            byte[] buffer = new byte[64];
            int read = guest!.Read(buffer, 0, buffer.Length);
            Assert.That(Encoding.UTF8.GetString(buffer, 0, read), Is.EqualTo("hello\n"));
        }

        [Test]
        public void TestNoRelayReturnsNull()
        {
            using var token = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            var task = VersusRelay.ConnectAsync("ws://127.0.0.1:1", "ABCD2345", true, TimeSpan.FromSeconds(3), token.Token);
            Assert.That(task.GetAwaiter().GetResult(), Is.Null);
        }
    }
}
