// Copyright (c) ppy Pty Ltd <contact@ppy.sh>. Licensed under the MIT Licence.
// See the LICENCE file in the repository root for full licence text.

using System;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Numerics;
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
        private readonly UdpClient udp;
        private INatDevice? device;
        private Mapping? mapping;

        /// <param name="port">The TCP port to open on the router.</param>
        /// <param name="udp">The UDP socket that will be used for hole punching: its public address is what the other player needs (a router gives a socket one public port).</param>
        public VersusNat(int port, UdpClient udp)
        {
            this.port = port;
            this.udp = udp;
        }

        /// <summary>
        /// Opens the port on the router, if it allows it, and finds the public address.
        /// </summary>
        /// <returns>The public address of the UDP socket and whether the TCP port could be opened. The address is null if it could not be found.</returns>
        public async Task<(IPEndPoint? UdpEndpoint, bool PortOpened)> OpenAsync(CancellationToken token)
        {
            var addressTask = Task.Run(() => findPublicEndpoint(udp, token), token);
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
                timeout.CancelAfter(10000);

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

        /// <summary>Asks a public STUN server what address and port the given socket is seen from on the internet (one UDP packet, nothing else is sent).</summary>
        public static IPEndPoint? FindPublicEndpoint(UdpClient udp, CancellationToken token) => findPublicEndpoint(udp, token);

        private static IPEndPoint? findPublicEndpoint(UdpClient udp, CancellationToken token)
        {
            foreach (var (host, serverPort) in stun_servers)
            {
                token.ThrowIfCancellationRequested();

                try
                {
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
                    var endpoint = parseMappedAddress(response);

                    if (endpoint != null)
                        return endpoint;
                }
                catch (Exception ex) when (ex is SocketException or ObjectDisposedException)
                {
                }
                finally
                {
                    try
                    {
                        udp.Client.ReceiveTimeout = 0;
                    }
                    catch (ObjectDisposedException)
                    {
                    }
                }
            }

            return null;
        }

        private static IPEndPoint? parseMappedAddress(byte[] response)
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
                        int xoredPort = (response[value + 2] << 8 | response[value + 3]) ^ 0x2112;
                        return new IPEndPoint(new IPAddress(Enumerable.Range(0, 4).Select(i => (byte)(response[value + 4 + i] ^ cookie[i])).ToArray()), xoredPort);
                    }

                    if (type == 0x0001)
                        return new IPEndPoint(new IPAddress(response.AsSpan(value + 4, 4)), response[value + 2] << 8 | response[value + 3]);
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
    /// The room code: a short text that holds a public IPv4 address and ports, to copy and paste to the other player.
    /// It looks like <c>SR-7K2M9QX4PB3ZA</c>. The host's code holds the TCP port (opened with UPnP), the UDP port (for hole punching) and a secret that names
    /// the room where the games swap addresses (see <see cref="VersusRendezvous"/>). The code of a guest, which can be sent back to the host by hand, only holds the UDP port.
    /// </summary>
    public static class VersusRoomCode
    {
        private const string prefix = "SR";
        private const string alphabet = "0123456789ABCDEFGHJKMNPQRSTVWXYZ";

        /// <summary>Bytes of the secret in a host's code.</summary>
        public const int ROOM_SECRET_BYTES = 5;

        private const int plain_bytes = 8;
        private const int plain_length = 13;
        private const int with_room_bytes = plain_bytes + ROOM_SECRET_BYTES;
        private const int with_room_length = 21;

        public static string Encode(IPAddress address, int tcpPort, int udpPort, byte[]? roomSecret = null)
        {
            byte[] bytes = address.GetAddressBytes()
                               .Concat(new[] { (byte)(tcpPort >> 8), (byte)tcpPort, (byte)(udpPort >> 8), (byte)udpPort })
                               .Concat(roomSecret ?? Array.Empty<byte>())
                               .ToArray();

            var value = new BigInteger(bytes, isUnsigned: true, isBigEndian: true);
            int length = bytes.Length == plain_bytes ? plain_length : with_room_length;
            char[] chars = new char[length];

            for (int i = length - 1; i >= 0; i--)
            {
                chars[i] = alphabet[(int)(value & 31)];
                value >>= 5;
            }

            return prefix + "-" + new string(chars);
        }

        /// <summary>
        /// Reads a room code. Also accepts a plain <c>address</c> or <c>address:port</c> (TCP only, see <paramref name="defaultPort"/>).
        /// A port that is not in the code is 0, and <paramref name="roomSecret"/> is null when the code has none.
        /// </summary>
        public static bool TryDecode(string text, int defaultPort, out string host, out int tcpPort, out int udpPort, out string? roomSecret)
        {
            host = string.Empty;
            tcpPort = defaultPort;
            udpPort = 0;
            roomSecret = null;
            text = text.Trim();

            string compact = text.Replace("-", string.Empty, StringComparison.Ordinal).Replace(" ", string.Empty, StringComparison.Ordinal).ToUpperInvariant();

            if (compact.StartsWith(prefix, StringComparison.Ordinal) && (compact.Length == prefix.Length + plain_length || compact.Length == prefix.Length + with_room_length)
                && compact[prefix.Length..].All(c => alphabet.Contains(c)))
            {
                string body = compact[prefix.Length..];
                int byteCount = body.Length == plain_length ? plain_bytes : with_room_bytes;
                var value = body.Aggregate(BigInteger.Zero, (v, c) => (v << 5) | (uint)alphabet.IndexOf(c));

                if (value.GetBitLength() > byteCount * 8)
                    return false;

                byte[] bytes = new byte[byteCount];
                byte[] raw = value.ToByteArray(isUnsigned: true, isBigEndian: true);
                raw.CopyTo(bytes, byteCount - raw.Length);

                host = new IPAddress(bytes[..4]).ToString();
                tcpPort = bytes[4] << 8 | bytes[5];
                udpPort = bytes[6] << 8 | bytes[7];

                // The secret is kept as the text it is written with in the room's name.
                if (byteCount > plain_bytes)
                    roomSecret = body[^8..];

                return tcpPort > 0 || udpPort > 0;
            }

            if (text.Length == 0)
                return false;

            host = text;
            int colon = text.LastIndexOf(':');

            if (colon > 0 && !text.EndsWith(']') && int.TryParse(text[(colon + 1)..], out int parsed) && parsed is > 0 and < 65536)
            {
                host = text[..colon];
                tcpPort = parsed;
            }

            return true;
        }
    }
}
