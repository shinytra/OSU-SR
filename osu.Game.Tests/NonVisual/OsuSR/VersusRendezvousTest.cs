// Copyright (c) ppy Pty Ltd <contact@ppy.sh>. Licensed under the MIT Licence.
// See the LICENCE file in the repository root for full licence text.

using System;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using NUnit.Framework;
using osu.Game.OsuSR.Versus;

namespace osu.Game.Tests.NonVisual.OsuSR
{
    [TestFixture]
    public class VersusRendezvousTest
    {
        /// <summary>A stand-in for ntfy.sh: remembers what is posted, and sends it to whoever reads the topic as lines of JSON.</summary>
        private sealed class FakeServer : IDisposable
        {
            private readonly HttpListener listener = new HttpListener();
            private readonly System.Collections.Concurrent.ConcurrentQueue<string> messages = new System.Collections.Concurrent.ConcurrentQueue<string>();
            private readonly CancellationTokenSource stop = new CancellationTokenSource();

            public string Url { get; }

            public FakeServer()
            {
                var probe = new TcpListener(IPAddress.Loopback, 0);
                probe.Start();
                int port = ((IPEndPoint)probe.LocalEndpoint).Port;
                probe.Stop();

                Url = $"http://127.0.0.1:{port}";
                listener.Prefixes.Add(Url + "/");
                listener.Start();
                Task.Run(loop);
            }

            private async Task loop()
            {
                while (!stop.IsCancellationRequested)
                {
                    HttpListenerContext context;

                    try
                    {
                        context = await listener.GetContextAsync().ConfigureAwait(false);
                    }
                    catch
                    {
                        return;
                    }

                    _ = Task.Run(() => handle(context));
                }
            }

            private async Task handle(HttpListenerContext context)
            {
                if (context.Request.HttpMethod == "POST")
                {
                    using var reader = new StreamReader(context.Request.InputStream);
                    messages.Enqueue(await reader.ReadToEndAsync().ConfigureAwait(false));
                    context.Response.StatusCode = 200;
                    context.Response.Close();
                    return;
                }

                context.Response.ContentType = "application/x-ndjson";
                var writer = new StreamWriter(context.Response.OutputStream, new UTF8Encoding(false)) { AutoFlush = true };
                await writer.WriteLineAsync("{\"event\":\"open\"}").ConfigureAwait(false);
                await writer.WriteLineAsync("{\"event\":\"message\",\"message\":\"someone else talking\"}").ConfigureAwait(false);

                try
                {
                    while (!stop.IsCancellationRequested)
                    {
                        if (messages.TryDequeue(out string? message))
                            await writer.WriteLineAsync($"{{\"event\":\"message\",\"message\":\"{message}\"}}").ConfigureAwait(false);
                        else
                            await Task.Delay(20).ConfigureAwait(false);
                    }
                }
                catch
                {
                }
            }

            public void Dispose()
            {
                stop.Cancel();
                listener.Close();
            }
        }

        [Test]
        public void TestHostReceivesTheGuestAddress()
        {
            using var server = new FakeServer();
            using var cancellation = new CancellationTokenSource(10000);

            string? address = null;
            int port = 0;

            var listening = Task.Run(() => VersusRendezvous.ListenForGuestAsync("osusr-abc", (a, p) =>
            {
                address = a;
                port = p;
                cancellation.Cancel();
            }, cancellation.Token, server.Url));

            Thread.Sleep(300);
            bool published = VersusRendezvous.PublishGuestAddressAsync("osusr-abc", "203.0.113.7", 40123, CancellationToken.None, server.Url).GetAwaiter().GetResult();

            Assert.That(published, Is.True);
            Assert.That(listening.Wait(TimeSpan.FromSeconds(10)), Is.True);
            Assert.That(address, Is.EqualTo("203.0.113.7"));
            Assert.That(port, Is.EqualTo(40123));
        }

        [Test]
        public void TestUnreachableServerIsNotFatal()
        {
            // Nothing listens there: publishing says no, the manual codes are still there.
            Assert.That(VersusRendezvous.PublishGuestAddressAsync("osusr-abc", "203.0.113.7", 1, CancellationToken.None, "http://127.0.0.1:1").GetAwaiter().GetResult(), Is.False);
        }
    }
}
