// Copyright (c) ppy Pty Ltd <contact@ppy.sh>. Licensed under the MIT Licence.
// See the LICENCE file in the repository root for full licence text.

using System;
using System.IO;
using System.Net.WebSockets;
using System.Threading;
using System.Threading.Tasks;
using osu.Framework.Extensions;

namespace osu.Game.OsuSR.Versus
{
    /// <summary>
    /// Last resort when the two PCs can't reach each other directly: both connect (WebSocket) to a small relay server (see <c>relay/</c>, a free Cloudflare Worker)
    /// in a room named after the room code's secret, and the relay copies what one sends to the other.
    /// </summary>
    public static class VersusRelay
    {
        /// <summary>Relay used when the player didn't set one. Empty: no relay.</summary>
        public const string DEFAULT_URL = "wss://osu-sr-relay.osu-sr-relay.workers.dev";

        /// <summary>The name of the room on the relay for a room secret from the room code.</summary>
        public static string RoomFor(string roomSecret) => roomSecret.ToLowerInvariant();

        public static Uri? BuildUri(string baseUrl, string roomSecret, bool host)
        {
            baseUrl = baseUrl.Trim();

            if (baseUrl.Length == 0)
                return null;

            if (!baseUrl.Contains("://", StringComparison.Ordinal))
                baseUrl = "wss://" + baseUrl;

            if (!Uri.TryCreate(baseUrl.TrimEnd('/'), UriKind.Absolute, out var uri))
                return null;

            string scheme = uri.Scheme switch
            {
                "https" or "wss" => "wss",
                "http" or "ws" => "ws",
                _ => string.Empty,
            };

            if (scheme.Length == 0)
                return null;

            return new Uri($"{scheme}://{uri.Authority}/room/{RoomFor(roomSecret)}?role={(host ? "host" : "guest")}");
        }

        /// <summary>Connects to the relay's room and waits for the other player to be there too. Null if it didn't work in time.</summary>
        public static async Task<Stream?> ConnectAsync(string baseUrl, string roomSecret, bool host, TimeSpan timeout, CancellationToken token)
        {
            var uri = BuildUri(baseUrl, roomSecret, host);

            if (uri == null)
                return null;

            var socket = new ClientWebSocket();
            socket.Options.KeepAliveInterval = TimeSpan.FromSeconds(20);

            try
            {
                using var limit = CancellationTokenSource.CreateLinkedTokenSource(token);
                limit.CancelAfter(timeout);

                await socket.ConnectAsync(uri, limit.Token).ConfigureAwait(false);

                // The relay says "paired" (text) once both players are in the room.
                byte[] buffer = new byte[256];

                while (true)
                {
                    var result = await socket.ReceiveAsync(new ArraySegment<byte>(buffer), limit.Token).ConfigureAwait(false);

                    if (result.MessageType == WebSocketMessageType.Close)
                        throw new IOException("relay closed");

                    if (result.MessageType == WebSocketMessageType.Text)
                        return new RelayStream(socket);
                }
            }
            catch (Exception)
            {
                socket.Dispose();
                return null;
            }
        }
    }

    /// <summary>A byte stream over the relay's WebSocket.</summary>
    internal sealed class RelayStream : Stream
    {
        private readonly ClientWebSocket socket;
        private readonly object writeLock = new object();
        private readonly CancellationTokenSource cancellation = new CancellationTokenSource();

        public RelayStream(ClientWebSocket socket)
        {
            this.socket = socket;
        }

        public override int Read(byte[] buffer, int offset, int count)
        {
            try
            {
                while (true)
                {
                    var result = socket.ReceiveAsync(new ArraySegment<byte>(buffer, offset, count), cancellation.Token).GetResultSafely();

                    if (result.MessageType == WebSocketMessageType.Close)
                        return 0;

                    if (result.MessageType == WebSocketMessageType.Binary && result.Count > 0)
                        return result.Count;
                }
            }
            catch (Exception)
            {
                return 0;
            }
        }

        public override void Write(byte[] buffer, int offset, int count)
        {
            lock (writeLock)
            {
                try
                {
                    socket.SendAsync(new ArraySegment<byte>(buffer, offset, count), WebSocketMessageType.Binary, true, cancellation.Token).WaitSafely();
                }
                catch (Exception ex)
                {
                    throw new IOException("relay write failed", ex);
                }
            }
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                cancellation.Cancel();
                socket.Dispose();
            }

            base.Dispose(disposing);
        }

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => throw new NotSupportedException();

        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }

        public override void Flush()
        {
        }

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
    }
}
