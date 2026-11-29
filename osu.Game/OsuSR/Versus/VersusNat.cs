// Copyright (c) ppy Pty Ltd <contact@ppy.sh>. Licensed under the MIT Licence.
// See the LICENCE file in the repository root for full licence text.

using System;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;
using Mono.Nat;
using osu.Framework.Logging;

namespace osu.Game.OsuSR.Versus
{
    /// <summary>
    /// Makes a hosted game reachable without the host touching their router: asks the router to open the port (UPnP) and finds the public address (STUN),
    /// which together make the room code (see <see cref="VersusRoomCode"/>) the guest pastes instead of typing an address and a port.
    /// </summary>
    /// <remarks>
    /// This does not work behind a router without UPnP, or behind carrier-grade NAT (some home internet and mobile 4G/5G): there the guest cannot reach the host
    /// directly, and a relay server (TURN) would be needed.
    /// </remarks>
    public sealed class VersusNat : IDisposable
    {
        private static readonly (string Host, int Port)[] stun_servers =
        {
            ("stun.l.google.com", 19302),
            ("stun.cloudflare.com", 3478),
        };

        private readonly int port;
        private INatDevice? device;
        private Mapping? mapping;

        public VersusNat(int port)
        {
            this.port = port;
        }

        /// <summary>
        /// Opens the port on the router, if it allows it, and finds the public address.
        /// </summary>
        /// <returns>The public address and whether the port could be opened. The address is null if it could not be found.</returns>
        public async Task<(IPAddress? Address, bool PortOpened)> OpenAsync(CancellationToken token)
        {
            var addressTask = Task.Run(() => findPublicAddress(token), token);
            bool opened = await openPort(token).ConfigureAwait(false);
            return (await addressTask.ConfigureAwait(false), opened);
        }

        private async Task<bool> openPort(CancellationToken token)
        {
            var found = new TaskCompletionSource<INatDevice>(TaskCreationOptions.RunContinuationsAsynchronously);

            void onFound(object? sender, DeviceEventArgs e) => found.TrySetResult(e.Device);

            try
            {
                NatUtility.DeviceFound += onFound;
                NatUtility.StartDiscovery();

                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
                timeout.CancelAfter(6000);

                var first = await Task.WhenAny(found.Task, Task.Delay(Timeout.Infinite, timeout.Token)).ConfigureAwait(false);

                if (first != found.Task)
                    return false;

                device = await found.Task.ConfigureAwait(false);
                mapping = await device.CreatePortMapAsync(new Mapping(Protocol.Tcp, port, port, 0, "OSU SR versus")).ConfigureAwait(false);
                return true;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                Logger.Log($"OSU SR: could not open the port with UPnP ({ex.Message})");
                return false;
            }
            catch (OperationCanceledException)
            {
                return false;
            }
            finally
            {
                NatUtility.DeviceFound -= onFound;
                NatUtility.StopDiscovery();
            }
        }

        /// <summary>Asks a public STUN server what address this PC is seen from on the internet (one UDP packet, nothing else is sent).</summary>
        private static IPAddress? findPublicAddress(CancellationToken token)
        {
            foreach (var (host, serverPort) in stun_servers)
            {
                token.ThrowIfCancellationRequested();

                try
                {
                    using var udp = new UdpClient(AddressFamily.InterNetwork);
                    udp.Client.ReceiveTimeout = 2500;

                    byte[] request = new byte[20];
                    request[0] = 0x00;
                    request[1] = 0x01; // binding request
                    request[4] = 0x21;
                    request[5] = 0x12;
                    request[6] = 0xA4;
                    request[7] = 0x42; // magic cookie
                    Random.Shared.NextBytes(request.AsSpan(8, 12));

                    udp.Send(request, request.Length, host, serverPort);

                    var remote = new IPEndPoint(IPAddress.Any, 0);
                    byte[] response = udp.Receive(ref remote);
                    var address = parseMappedAddress(response);

                    if (address != null)
                        return address;
                }
                catch (Exception ex) when (ex is SocketException or ObjectDisposedException)
                {
                }
            }

            return null;
        }

        private static IPAddress? parseMappedAddress(byte[] response)
        {
            if (response.Length < 20 || response[0] != 0x01 || response[1] != 0x01)
                return null;

            int position = 20;

            while (position + 4 <= response.Length)
            {
                int type = response[position] << 8 | response[position + 1];
                int length = response[position + 2] << 8 | response[position + 3];
                int value = position + 4;

                if (value + length > response.Length)
                    return null;

                // XOR-MAPPED-ADDRESS (IPv4), or the older MAPPED-ADDRESS.
                if (length >= 8 && response[value + 1] == 0x01)
                {
                    if (type == 0x0020)
                    {
                        byte[] cookie = { 0x21, 0x12, 0xA4, 0x42 };
                        return new IPAddress(Enumerable.Range(0, 4).Select(i => (byte)(response[value + 4 + i] ^ cookie[i])).ToArray());
                    }

                    if (type == 0x0001)
                        return new IPAddress(response.AsSpan(value + 4, 4));
                }

                position = value + length + (4 - length % 4) % 4;
            }

            return null;
        }

        public void Dispose()
        {
            try
            {
                if (device != null && mapping != null)
                    device.DeletePortMapAsync(mapping).Wait(2000);
            }
            catch
            {
            }
        }
    }

    /// <summary>
    /// The room code: a short text that holds the host's public IPv4 address and port, to copy and paste to the other player.
    /// It looks like <c>SR-7K2M9QX4PB</c>.
    /// </summary>
    public static class VersusRoomCode
    {
        private const string prefix = "SR-";
        private const string alphabet = "0123456789ABCDEFGHJKMNPQRSTVWXYZ";

        public static string Encode(IPAddress address, int port)
        {
            byte[] bytes = address.GetAddressBytes().Concat(new[] { (byte)(port >> 8), (byte)port }).ToArray();
            ulong value = bytes.Aggregate(0UL, (v, b) => v << 8 | b);
            var chars = new char[10];

            for (int i = 9; i >= 0; i--)
            {
                chars[i] = alphabet[(int)(value & 31)];
                value >>= 5;
            }

            return prefix + new string(chars);
        }

        /// <summary>Reads a room code. Also accepts a plain <c>address</c> or <c>address:port</c> (see <paramref name="defaultPort"/>).</summary>
        public static bool TryDecode(string text, int defaultPort, out string host, out int port)
        {
            host = string.Empty;
            port = defaultPort;
            text = text.Trim();

            string compact = text.Replace("-", string.Empty, StringComparison.Ordinal).Replace(" ", string.Empty, StringComparison.Ordinal).ToUpperInvariant();

            if (compact.StartsWith("SR", StringComparison.Ordinal) && compact.Length == 12 && compact[2..].All(c => alphabet.Contains(c)))
            {
                ulong value = compact[2..].Aggregate(0UL, (v, c) => v << 5 | (uint)alphabet.IndexOf(c));
                byte[] bytes = Enumerable.Range(0, 6).Select(i => (byte)(value >> (8 * (5 - i)))).ToArray();
                host = new IPAddress(bytes[..4]).ToString();
                port = bytes[4] << 8 | bytes[5];
                return port > 0;
            }

            if (text.Length == 0)
                return false;

            host = text;
            int colon = text.LastIndexOf(':');

            if (colon > 0 && !text.EndsWith(']') && int.TryParse(text[(colon + 1)..], out int parsed) && parsed is > 0 and < 65536)
            {
                host = text[..colon];
                port = parsed;
            }

            return true;
        }
    }
}
