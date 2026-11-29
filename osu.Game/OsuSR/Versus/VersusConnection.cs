// Copyright (c) ppy Pty Ltd <contact@ppy.sh>. Licensed under the MIT Licence.
// See the LICENCE file in the repository root for full licence text.

using System;
using System.IO;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using Newtonsoft.Json;
using osu.Framework.Logging;

namespace osu.Game.OsuSR.Versus
{
    /// <summary>
    /// A TCP connection to the other player: <see cref="VersusMessage"/>s, one line of JSON each.
    /// Messages are read on their own thread, so <see cref="Received"/> is raised there.
    /// </summary>
    public sealed class VersusConnection : IDisposable
    {
        /// <summary>The longest line accepted (bytes): the library list is the biggest message, a file chunk is much smaller.</summary>
        private const int max_line_length = 16 * 1024 * 1024;

        private readonly Stream stream;
        private readonly StreamReader reader;
        private readonly StreamWriter writer;
        private readonly object writeLock = new object();
        private int closed;

        public event Action<VersusMessage>? Received;

        /// <summary>Raised once, on the reading thread, when the connection ends for whatever reason.</summary>
        public event Action? Closed;

        /// <param name="stream">The way to the other player: a TCP connection's stream, or a <see cref="ReliableUdpStream"/>. Closed with the connection.</param>
        public VersusConnection(Stream stream)
        {
            this.stream = stream;

            reader = new StreamReader(stream, new UTF8Encoding(false));
            writer = new StreamWriter(stream, new UTF8Encoding(false)) { AutoFlush = true, NewLine = "\n" };
        }

        public bool IsOpen => Volatile.Read(ref closed) == 0;

        public void Start()
        {
            new Thread(readLoop) { Name = "OSU SR versus reader", IsBackground = true }.Start();
        }

        public void Send(VersusMessage message)
        {
            if (!IsOpen)
                return;

            try
            {
                string line = JsonConvert.SerializeObject(message, Formatting.None, new JsonSerializerSettings { NullValueHandling = NullValueHandling.Ignore });

                lock (writeLock)
                    writer.WriteLine(line);
            }
            catch (Exception ex)
            {
                Logger.Log($"OSU SR: versus connection lost while sending ({ex.Message})");
                Dispose();
            }
        }

        private void readLoop()
        {
            try
            {
                while (IsOpen)
                {
                    string? line = readLine();

                    if (line == null)
                        break;

                    VersusMessage? message;

                    try
                    {
                        message = JsonConvert.DeserializeObject<VersusMessage>(line);
                    }
                    catch (JsonException)
                    {
                        // Not one of ours: ignore it rather than dropping the game.
                        continue;
                    }

                    if (message != null)
                        Received?.Invoke(message);
                }
            }
            catch (Exception ex) when (ex is IOException or SocketException or ObjectDisposedException or InvalidOperationException)
            {
            }
            catch (Exception ex)
            {
                Logger.Error(ex, "OSU SR: versus connection failed");
            }
            finally
            {
                Dispose();
            }
        }

        /// <summary>Reads one line, refusing absurdly long ones (someone else than the other player may have connected to an open port).</summary>
        private string? readLine()
        {
            var builder = new StringBuilder();

            while (true)
            {
                int c = reader.Read();

                if (c < 0)
                    return builder.Length == 0 ? null : builder.ToString();

                if (c == '\n')
                    return builder.ToString();

                if (builder.Length >= max_line_length)
                    throw new IOException("Versus message too long");

                builder.Append((char)c);
            }
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref closed, 1) != 0)
                return;

            try
            {
                stream.Dispose();
            }
            catch
            {
            }

            Closed?.Invoke();
        }
    }
}
