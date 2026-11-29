// Copyright (c) ppy Pty Ltd <contact@ppy.sh>. Licensed under the MIT Licence.
// See the LICENCE file in the repository root for full licence text.

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading;
using osu.Framework.Extensions;
using osu.Framework.Logging;

namespace osu.Game.OsuSR.Versus
{
    /// <summary>
    /// WIP: sends the beatmaps the opponent doesn't have, while the series is played (only the .osu file and the audio: no background, video or storyboard).
    /// The host sends at a limited speed on a low priority thread, so the game doesn't lag. The guest keeps what it receives in its own folder,
    /// apart from its beatmap library, and checks it against the hash of the map.
    /// </summary>
    public sealed class VersusMapTransfer : IDisposable
    {
        public const string OSU_FILE = "map.osu";
        public const string AUDIO_FILE = "audio.bin";

        /// <summary>How fast files are sent (bytes per second). Low enough not to disturb the game and the score updates.</summary>
        public const int SEND_RATE = 1_000_000;

        private const int chunk_size = 32 * 1024;
        private const long max_file_size = 200L * 1024 * 1024;
        private static readonly Regex hash_format = new Regex("^[0-9a-f]{32}$", RegexOptions.Compiled);

        private readonly VersusSession session;
        private readonly string directory;
        private readonly CancellationTokenSource cancellation = new CancellationTokenSource();

        // Host.
        private readonly BlockingCollection<(string Hash, Func<Stream?> Osu, Func<Stream?> Audio)> queue = new BlockingCollection<(string, Func<Stream?>, Func<Stream?>)>();
        private readonly ConcurrentDictionary<string, bool> acknowledged = new ConcurrentDictionary<string, bool>();
        private readonly ConcurrentDictionary<string, bool> queued = new ConcurrentDictionary<string, bool>();
        private int unacknowledged;
        private Thread? sendThread;

        // Guest.
        private readonly ConcurrentDictionary<string, bool> received = new ConcurrentDictionary<string, bool>();
        private ReceivingFile? receiving;

        /// <param name="session">The versus game.</param>
        /// <param name="directory">Where received maps are kept (one folder per map).</param>
        public VersusMapTransfer(VersusSession session, string directory)
        {
            this.session = session;
            this.directory = directory;

            Directory.CreateDirectory(directory);
            deleteOldMaps();

            session.FileMessageReceived += onMessage;
        }

        /// <summary>Host: whether a map is still being sent (or waits to be).</summary>
        public bool InFlight => Volatile.Read(ref unacknowledged) > 0;

        /// <summary>Host: whether the guest has the map (they said so after receiving it).</summary>
        public bool IsAcknowledged(string hash) => acknowledged.ContainsKey(hash);

        /// <summary>Host: whether the map was already queued for sending.</summary>
        public bool WasQueued(string hash) => queued.ContainsKey(hash);

        /// <summary>Host: sends a map in the background. The streams are opened on the sending thread.</summary>
        public void Send(string hash, Func<Stream?> openOsu, Func<Stream?> openAudio)
        {
            if (!queued.TryAdd(hash, true))
                return;

            Interlocked.Increment(ref unacknowledged);

            if (sendThread == null)
            {
                sendThread = new Thread(sendLoop)
                {
                    Name = "OSU SR versus map transfer",
                    IsBackground = true,
                    Priority = ThreadPriority.BelowNormal,
                };

                sendThread.Start();
            }

            queue.Add((hash, openOsu, openAudio));
        }

        private void sendLoop()
        {
            var token = cancellation.Token;

            try
            {
                foreach (var (hash, openOsu, openAudio) in queue.GetConsumingEnumerable(token))
                {
                    try
                    {
                        using var osu = openOsu();
                        using var audio = openAudio();

                        if (osu == null || audio == null)
                            throw new FileNotFoundException("map files not found");

                        session.Send(new VersusMessage { Type = VersusMessage.FILE_START, Hash = hash, OsuSize = osu.Length, AudioSize = audio.Length });
                        sendStream(hash, "osu", osu, token);
                        sendStream(hash, "audio", audio, token);
                        session.Send(new VersusMessage { Type = VersusMessage.FILE_DONE, Hash = hash });
                    }
                    catch (OperationCanceledException)
                    {
                        return;
                    }
                    catch (Exception ex)
                    {
                        // The series goes on with the maps both players have: this one is never acknowledged, so it is never used.
                        Logger.Log($"OSU SR: could not send map {hash} ({ex.Message})");
                        Interlocked.Decrement(ref unacknowledged);
                    }
                }
            }
            catch (OperationCanceledException)
            {
            }
        }

        private void sendStream(string hash, string name, Stream stream, CancellationToken token)
        {
            var buffer = new byte[chunk_size];
            int read;

            while ((read = stream.Read(buffer, 0, buffer.Length)) > 0)
            {
                token.ThrowIfCancellationRequested();
                session.Send(new VersusMessage { Type = VersusMessage.FILE_CHUNK, Hash = hash, File = name, Data = Convert.ToBase64String(buffer, 0, read) });

                // Keeps the average speed at SEND_RATE.
                Thread.Sleep((int)(1000.0 * read / SEND_RATE));
            }
        }

        private void onMessage(VersusMessage message)
        {
            switch (message.Type)
            {
                case VersusMessage.FILE_ACK:
                    if (message.Hash != null && acknowledged.TryAdd(message.Hash, true))
                        Interlocked.Decrement(ref unacknowledged);

                    break;

                case VersusMessage.FILE_START:
                    startReceiving(message);
                    break;

                case VersusMessage.FILE_CHUNK:
                    receiveChunk(message);
                    break;

                case VersusMessage.FILE_DONE:
                    finishReceiving(message);
                    break;
            }
        }

        #region Guest side

        /// <summary>Guest: the folder of a map that was received completely and checked, if any.</summary>
        public bool TryGetReceived(string hash, out string folder)
        {
            folder = Path.Combine(directory, hash);
            return received.ContainsKey(hash);
        }

        /// <summary>Guest: waits until a map has been received. False if it didn't arrive in time, or the token was cancelled.</summary>
        public bool WaitForReceived(string hash, TimeSpan timeout, CancellationToken token)
        {
            var end = DateTime.UtcNow + timeout;

            while (!received.ContainsKey(hash))
            {
                if (token.IsCancellationRequested || DateTime.UtcNow > end || !session.IsConnected)
                    return false;

                Thread.Sleep(100);
            }

            return true;
        }

        private void startReceiving(VersusMessage message)
        {
            receiving?.Dispose();
            receiving = null;

            // The hash becomes a folder name: only 32 hexadecimal characters are accepted, whatever the other side sends.
            if (message.Hash == null || !hash_format.IsMatch(message.Hash) || message.OsuSize <= 0 || message.AudioSize <= 0
                || message.OsuSize > max_file_size || message.AudioSize > max_file_size)
                return;

            if (received.ContainsKey(message.Hash))
                return;

            try
            {
                string folder = Path.Combine(directory, message.Hash + ".part");

                if (Directory.Exists(folder))
                    Directory.Delete(folder, true);

                Directory.CreateDirectory(folder);
                receiving = new ReceivingFile(message.Hash, folder, message.OsuSize, message.AudioSize);
            }
            catch (Exception ex)
            {
                Logger.Log($"OSU SR: cannot receive map {message.Hash} ({ex.Message})");
            }
        }

        private void receiveChunk(VersusMessage message)
        {
            if (receiving == null || message.Hash != receiving.Hash || message.Data == null)
                return;

            try
            {
                receiving.Write(message.File == "osu", Convert.FromBase64String(message.Data));
            }
            catch (Exception ex)
            {
                Logger.Log($"OSU SR: map {receiving.Hash} could not be received ({ex.Message})");
                receiving.Dispose();
                receiving = null;
            }
        }

        private void finishReceiving(VersusMessage message)
        {
            var file = receiving;
            receiving = null;

            if (file == null || file.Hash != message.Hash)
                return;

            try
            {
                file.Close();

                if (!file.IsComplete)
                    throw new InvalidDataException("incomplete");

                string osuPath = Path.Combine(file.Folder, OSU_FILE);

                // The map has to be the one that was announced.
                string actual;
                using (var stream = File.OpenRead(osuPath))
                    actual = stream.ComputeMD5Hash();

                if (!string.Equals(actual, file.Hash, StringComparison.OrdinalIgnoreCase))
                    throw new InvalidDataException("the hash doesn't match");

                string final = Path.Combine(directory, file.Hash);

                if (Directory.Exists(final))
                    Directory.Delete(final, true);

                Directory.Move(file.Folder, final);
                received[file.Hash] = true;
                session.Send(new VersusMessage { Type = VersusMessage.FILE_ACK, Hash = file.Hash });
            }
            catch (Exception ex)
            {
                Logger.Log($"OSU SR: received map {file.Hash} is not usable ({ex.Message})");

                try
                {
                    Directory.Delete(file.Folder, true);
                }
                catch
                {
                }
            }
        }

        /// <summary>Maps from earlier games are kept a couple of days (to not receive them twice), then removed.</summary>
        private void deleteOldMaps()
        {
            try
            {
                foreach (string folder in Directory.GetDirectories(directory).Where(d => Directory.GetLastWriteTimeUtc(d) < DateTime.UtcNow.AddDays(-2)))
                    Directory.Delete(folder, true);
            }
            catch (Exception ex)
            {
                Logger.Log($"OSU SR: could not clean up received maps ({ex.Message})");
            }
        }

        private sealed class ReceivingFile : IDisposable
        {
            public readonly string Hash;
            public readonly string Folder;
            private readonly long osuSize;
            private readonly long audioSize;
            private readonly FileStream osu;
            private readonly FileStream audio;

            public ReceivingFile(string hash, string folder, long osuSize, long audioSize)
            {
                Hash = hash;
                Folder = folder;
                this.osuSize = osuSize;
                this.audioSize = audioSize;
                osu = File.Create(Path.Combine(folder, OSU_FILE));
                audio = File.Create(Path.Combine(folder, AUDIO_FILE));
            }

            public bool IsComplete => osu.Length == osuSize && audio.Length == audioSize;

            public void Write(bool isOsu, byte[] data)
            {
                var target = isOsu ? osu : audio;
                long limit = isOsu ? osuSize : audioSize;

                if (target.Length + data.Length > limit)
                    throw new InvalidDataException("more data than announced");

                target.Write(data, 0, data.Length);
            }

            public void Close()
            {
                osu.Flush();
                audio.Flush();
                osu.Dispose();
                audio.Dispose();
            }

            public void Dispose()
            {
                Close();

                try
                {
                    Directory.Delete(Folder, true);
                }
                catch
                {
                }
            }
        }

        #endregion

        public void Dispose()
        {
            session.FileMessageReceived -= onMessage;
            cancellation.Cancel();
            queue.CompleteAdding();
            receiving?.Dispose();
        }
    }
}
