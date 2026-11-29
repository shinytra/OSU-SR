// Copyright (c) ppy Pty Ltd <contact@ppy.sh>. Licensed under the MIT Licence.
// See the LICENCE file in the repository root for full licence text.

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Threading;

namespace osu.Game.OsuSR.Versus
{
    /// <summary>
    /// A reliable, ordered byte stream between two PCs over UDP, so that two players behind home routers can connect without opening any port:
    /// both send packets to each other's public address at the same time (hole punching), which makes both routers let the other's packets in.
    /// </summary>
    /// <remarks>
    /// Data is cut into packets, numbered, acknowledged, and sent again when no acknowledgement comes. A small window keeps the sender from flooding the link.
    /// It does not work when a router gives a different public port to each destination (symmetric NAT, usual behind carrier-grade NAT).
    /// </remarks>
    public sealed class ReliableUdpStream : Stream
    {
        private const byte magic_a = 0x4F;
        private const byte magic_b = 0x53;
        private const byte type_punch = 0;
        private const byte type_data = 1;
        private const byte type_ack = 2;
        private const byte type_fin = 3;
        private const int header_size = 11;

        /// <summary>The most bytes in one packet's payload (below the usual internet MTU, with room for the headers).</summary>
        private const int max_payload = 1100;

        /// <summary>How many packets may be on their way at once.</summary>
        private const int window = 128;

        private const int retransmit_after_ms = 300;
        private const int punch_interval_ms = 250;
        private const int keepalive_ms = 1000;
        private const int dead_after_ms = 15000;

        private readonly UdpClient udp;
        private readonly IPEndPoint peer;
        private readonly double lossRate;
        private readonly Random random = new Random();
        private readonly object sync = new object();
        private readonly Stopwatch clock = Stopwatch.StartNew();

        // Sending.
        private uint nextSeq;
        private uint sendBase;
        private readonly SortedDictionary<uint, (byte[] Packet, long SentAt)> inFlight = new SortedDictionary<uint, (byte[], long)>();

        // Receiving.
        private uint expected;
        private readonly Dictionary<uint, byte[]> outOfOrder = new Dictionary<uint, byte[]>();
        private readonly Queue<byte[]> readable = new Queue<byte[]>();
        private int readOffset;

        private bool peerSeen;
        private bool closed;
        private long lastReceived;
        private long lastSent;

        /// <param name="udp">A socket that is bound already. It is used only by this stream, and closed with it.</param>
        /// <param name="peer">The other player's public address, as seen from outside.</param>
        /// <param name="lossRate">For tests: the share of outgoing packets that are dropped on purpose.</param>
        public ReliableUdpStream(UdpClient udp, IPEndPoint peer, double lossRate = 0)
        {
            this.udp = udp;
            this.peer = peer;
            this.lossRate = lossRate;
            lastReceived = clock.ElapsedMilliseconds;

            new Thread(receiveLoop) { Name = "OSU SR versus UDP receive", IsBackground = true }.Start();
            new Thread(timerLoop) { Name = "OSU SR versus UDP timer", IsBackground = true }.Start();
        }

        /// <summary>Whether something was received from the other player (so the way between the two is open).</summary>
        public bool IsConnected
        {
            get
            {
                lock (sync)
                    return peerSeen && !closed;
            }
        }

        /// <summary>Waits until the other player's packets get through, for at most <paramref name="timeout"/> (or until cancelled). False if they didn't.</summary>
        public bool WaitConnected(TimeSpan timeout, CancellationToken token)
        {
            long end = clock.ElapsedMilliseconds + (long)timeout.TotalMilliseconds;

            lock (sync)
            {
                while (!peerSeen && !closed)
                {
                    if (token.IsCancellationRequested || clock.ElapsedMilliseconds > end)
                        return false;

                    Monitor.Wait(sync, 100);
                }

                return peerSeen && !closed;
            }
        }

        #region Network

        private void sendPacket(byte type, uint seq, byte[]? payload = null)
        {
            byte[] packet = new byte[header_size + (payload?.Length ?? 0)];
            writeHeader(packet, type, seq, expectedForAck());
            payload?.CopyTo(packet, header_size);
            transmit(packet);
        }

        private uint expectedForAck()
        {
            lock (sync)
                return expected;
        }

        private static void writeHeader(byte[] packet, byte type, uint seq, uint ack)
        {
            packet[0] = magic_a;
            packet[1] = magic_b;
            packet[2] = type;
            BitConverter.TryWriteBytes(packet.AsSpan(3, 4), seq);
            BitConverter.TryWriteBytes(packet.AsSpan(7, 4), ack);
        }

        private void transmit(byte[] packet)
        {
            if (lossRate > 0)
            {
                lock (random)
                {
                    if (random.NextDouble() < lossRate)
                        return;
                }
            }

            try
            {
                udp.Send(packet, packet.Length, peer);
                Volatile.Write(ref lastSent, clock.ElapsedMilliseconds);
            }
            catch (Exception ex) when (ex is SocketException or ObjectDisposedException)
            {
            }
        }

        private void receiveLoop()
        {
            while (true)
            {
                byte[] packet;
                var from = new IPEndPoint(IPAddress.Any, 0);

                try
                {
                    packet = udp.Receive(ref from);
                }
                catch (SocketException)
                {
                    // Some systems report an ICMP error of an earlier packet as an error here: not the end.
                    lock (sync)
                    {
                        if (closed)
                            return;
                    }

                    continue;
                }
                catch (ObjectDisposedException)
                {
                    return;
                }

                // Only the other player, and only our own packets (the socket also hears the STUN server's answers).
                if (from.Port != peer.Port || !from.Address.GetAddressBytes().AsSpan().SequenceEqual(peer.Address.GetAddressBytes()) || packet.Length < header_size || packet[0] != magic_a || packet[1] != magic_b)
                    continue;

                handle(packet);

                lock (sync)
                {
                    if (closed)
                        return;
                }
            }
        }

        private void handle(byte[] packet)
        {
            byte type = packet[2];
            uint seq = BitConverter.ToUInt32(packet, 3);
            uint ack = BitConverter.ToUInt32(packet, 7);
            bool firstContact = false;
            bool needsAck = false;

            lock (sync)
            {
                if (closed)
                    return;

                lastReceived = clock.ElapsedMilliseconds;

                if (!peerSeen)
                {
                    peerSeen = firstContact = true;
                    Monitor.PulseAll(sync);
                }

                if (type != type_punch)
                    acknowledgeUpTo(ack);

                switch (type)
                {
                    case type_data:
                        needsAck = true;

                        if (seq >= expected && seq - expected < window && !outOfOrder.ContainsKey(seq))
                        {
                            outOfOrder[seq] = packet[header_size..];

                            while (outOfOrder.Remove(expected, out byte[]? data))
                            {
                                readable.Enqueue(data);
                                expected++;
                            }

                            Monitor.PulseAll(sync);
                        }

                        break;

                    case type_fin:
                        closed = true;
                        Monitor.PulseAll(sync);
                        break;
                }
            }

            // The first packet is answered at once: the other side needs to see one of ours to know the way is open.
            if (type == type_punch && firstContact)
                sendPacket(type_punch, 0);

            if (needsAck)
                sendPacket(type_ack, 0);
        }

        private void acknowledgeUpTo(uint ack)
        {
            if (ack <= sendBase || ack > nextSeq)
                return;

            for (uint seq = sendBase; seq < ack; seq++)
                inFlight.Remove(seq);

            sendBase = ack;
            Monitor.PulseAll(sync);
        }

        private void timerLoop()
        {
            while (true)
            {
                Thread.Sleep(50);

                List<byte[]> resend = new List<byte[]>();
                bool punch;
                bool keepalive;

                lock (sync)
                {
                    if (closed)
                        return;

                    long now = clock.ElapsedMilliseconds;

                    if (now - lastReceived > dead_after_ms && peerSeen)
                    {
                        closed = true;
                        Monitor.PulseAll(sync);
                        return;
                    }

                    foreach (uint seq in new List<uint>(inFlight.Keys))
                    {
                        var (packet, sentAt) = inFlight[seq];

                        if (now - sentAt > retransmit_after_ms)
                        {
                            inFlight[seq] = (packet, now);
                            resend.Add(packet);
                        }
                    }

                    punch = !peerSeen && now - Volatile.Read(ref lastSent) >= punch_interval_ms;
                    keepalive = peerSeen && now - Volatile.Read(ref lastSent) >= keepalive_ms;
                }

                foreach (byte[] packet in resend)
                    transmit(packet);

                if (punch || keepalive)
                    sendPacket(type_punch, 0);
            }
        }

        #endregion

        #region Stream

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

        public override int Read(byte[] buffer, int offset, int count)
        {
            lock (sync)
            {
                while (readable.Count == 0)
                {
                    if (closed)
                        return 0;

                    Monitor.Wait(sync, 200);
                }

                byte[] current = readable.Peek();
                int n = Math.Min(count, current.Length - readOffset);
                Buffer.BlockCopy(current, readOffset, buffer, offset, n);
                readOffset += n;

                if (readOffset >= current.Length)
                {
                    readable.Dequeue();
                    readOffset = 0;
                }

                return n;
            }
        }

        public override void Write(byte[] buffer, int offset, int count)
        {
            while (count > 0)
            {
                int n = Math.Min(count, max_payload);
                byte[] payload = new byte[n];
                Buffer.BlockCopy(buffer, offset, payload, 0, n);
                offset += n;
                count -= n;

                byte[] packet;

                lock (sync)
                {
                    // The window is full: wait for acknowledgements, which also slows a fast writer down to what the link takes.
                    while (nextSeq - sendBase >= window)
                    {
                        if (closed)
                            throw new IOException("The connection is closed");

                        Monitor.Wait(sync, 200);
                    }

                    if (closed)
                        throw new IOException("The connection is closed");

                    uint seq = nextSeq++;
                    packet = new byte[header_size + n];
                    writeHeader(packet, type_data, seq, expected);
                    payload.CopyTo(packet, header_size);
                    inFlight[seq] = (packet, clock.ElapsedMilliseconds);
                }

                transmit(packet);
            }
        }

        protected override void Dispose(bool disposing)
        {
            bool wasOpen;

            lock (sync)
            {
                wasOpen = !closed;
                closed = true;
                Monitor.PulseAll(sync);
            }

            if (wasOpen && peerSeen)
            {
                // A few times, since nothing makes sure it arrives.
                for (int i = 0; i < 3; i++)
                    sendPacket(type_fin, 0);
            }

            try
            {
                udp.Close();
            }
            catch
            {
            }

            base.Dispose(disposing);
        }

        #endregion
    }
}
