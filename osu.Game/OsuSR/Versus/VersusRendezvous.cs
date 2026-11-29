// Copyright (c) ppy Pty Ltd <contact@ppy.sh>. Licensed under the MIT Licence.
// See the LICENCE file in the repository root for full licence text.

using System;
using System.IO;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json.Linq;
using osu.Framework.Logging;

namespace osu.Game.OsuSR.Versus
{
    /// <summary>
    /// Lets the two players' games swap their public addresses by themselves, through the free public service ntfy.sh (a message board: one posts, the other reads),
    /// so that the guest doesn't have to send a second code back to the host.
    /// </summary>
    /// <remarks>
    /// Only the guest's public address and UDP port go through it, in a room whose name nobody can guess (it comes from the room code).
    /// ntfy.sh sees those addresses and the network address of the two PCs, which is why this is only used for the connection, never for the game, the maps or the scores:
    /// those go directly between the two PCs. It allows about 250 messages per day per address, and a message is at most 4 KB: a connection uses one.
    /// If ntfy.sh can't be reached, the manual exchange of codes still works.
    /// </remarks>
    public static class VersusRendezvous
    {
        public const string DEFAULT_SERVER = "https://ntfy.sh";

        private const string guest_prefix = "guest:";

        private static readonly HttpClient client = createClient();

        private static HttpClient createClient()
        {
            var created = new HttpClient { Timeout = Timeout.InfiniteTimeSpan };
            created.DefaultRequestHeaders.UserAgent.ParseAdd("OSU-SR");
            return created;
        }

        /// <summary>The name of the room on the service for a room secret from the room code.</summary>
        public static string TopicFor(string roomSecret) => "osusr-" + roomSecret.ToLowerInvariant();

        /// <summary>The guest says where they can be reached. Returns whether the service took the message.</summary>
        public static async Task<bool> PublishGuestAddressAsync(string topic, string address, int udpPort, CancellationToken token, string server = DEFAULT_SERVER)
        {
            for (int attempt = 0; attempt < 3 && !token.IsCancellationRequested; attempt++)
            {
                try
                {
                    using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
                    timeout.CancelAfter(8000);
                    using var content = new StringContent($"{guest_prefix}{address}:{udpPort}", Encoding.UTF8, "text/plain");
                    using var response = await client.PostAsync($"{server}/{topic}", content, timeout.Token).ConfigureAwait(false);

                    if (response.IsSuccessStatusCode)
                        return true;
                }
                catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException)
                {
                    Logger.Log($"OSU SR: could not reach the rendezvous service ({ex.Message})");
                }

                await Task.Delay(1000, token).ConfigureAwait(false);
            }

            return false;
        }

        /// <summary>
        /// The host listens for the guest's address until cancelled, and calls <paramref name="onGuest"/> with it. Reconnects if the connection drops.
        /// </summary>
        public static async Task ListenForGuestAsync(string topic, Action<string, int> onGuest, CancellationToken token, string server = DEFAULT_SERVER)
        {
            int failures = 0;

            while (!token.IsCancellationRequested)
            {
                try
                {
                    // "since=2m": a message that came just before (re)connecting is not missed.
                    using var request = new HttpRequestMessage(HttpMethod.Get, $"{server}/{topic}/json?since=2m");
                    using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token).ConfigureAwait(false);
                    response.EnsureSuccessStatusCode();

                    using var stream = await response.Content.ReadAsStreamAsync(token).ConfigureAwait(false);
                    using var reader = new StreamReader(stream);
                    failures = 0;

                    while (!token.IsCancellationRequested)
                    {
                        string? line = await reader.ReadLineAsync(token).ConfigureAwait(false);

                        if (line == null)
                            break;

                        if (tryParseGuest(line, out string address, out int port))
                            onGuest(address, port);
                    }
                }
                catch (Exception ex) when (ex is HttpRequestException or IOException or OperationCanceledException)
                {
                    if (token.IsCancellationRequested)
                        return;

                    Logger.Log($"OSU SR: lost the rendezvous service ({ex.Message})");
                }

                // Gives up after a while: the manual exchange of codes is still there.
                if (++failures > 8)
                    return;

                try
                {
                    await Task.Delay(TimeSpan.FromSeconds(Math.Min(30, 2 * failures)), token).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    return;
                }
            }
        }

        private static bool tryParseGuest(string line, out string address, out int port)
        {
            address = string.Empty;
            port = 0;

            try
            {
                var json = JObject.Parse(line);

                if (json["event"]?.ToString() != "message" || json["message"]?.ToString() is not { } message || !message.StartsWith(guest_prefix, StringComparison.Ordinal))
                    return false;

                string value = message[guest_prefix.Length..].Trim();
                int colon = value.LastIndexOf(':');

                if (colon <= 0 || !int.TryParse(value[(colon + 1)..], out port) || port is <= 0 or >= 65536 || !System.Net.IPAddress.TryParse(value[..colon], out _))
                    return false;

                address = value[..colon];
                return true;
            }
            catch (Exception ex) when (ex is Newtonsoft.Json.JsonException or InvalidCastException)
            {
                return false;
            }
        }
    }
}
