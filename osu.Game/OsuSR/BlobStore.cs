// Copyright (c) ppy Pty Ltd <contact@ppy.sh>. Licensed under the MIT Licence.
// See the LICENCE file in the repository root for full licence text.

using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using osu.Framework.Logging;
using osu.Framework.Platform;

namespace osu.Game.OsuSR
{
    /// <summary>
    /// Many small binary entries in one file, for what is too big to be kept in memory or written again as a whole (see <see cref="AnalysisCache"/>).
    /// Entries are only ever added at the end; the last one of a key is the one that counts. Only where they are is kept in memory.
    /// </summary>
    /// <remarks>
    /// It is a cache: whatever goes wrong (no disk space, a file cut short by a crash, another game writing to it) is an entry that isn't there, never an error.
    /// </remarks>
    public class BlobStore
    {
        private const uint file_magic = 0x4252534F; // "OSRB"
        private const uint entry_magic = 0x5452534F; // "OSRT"
        private const int file_header = 8;
        private const int maximum_key_length = 4096;

        // Two screens of the game may each have a store on the same file, and the file can't be open for reading while it is for writing.
        private static readonly object file_lock = new object();

        private readonly Storage storage;
        private readonly string file;
        private readonly int version;
        private readonly long maximumSize;

        private readonly object indexLock = new object();
        private Dictionary<string, (long Position, int Length, uint Checksum)>? index;
        private bool broken;

        /// <param name="storage">Where the file is.</param>
        /// <param name="file">Its name.</param>
        /// <param name="version">A file of another version is started again from nothing.</param>
        /// <param name="maximumSize">Nothing is added to a file of this many bytes or more.</param>
        public BlobStore(Storage storage, string file, int version, long maximumSize)
        {
            this.storage = storage;
            this.file = file;
            this.version = version;
            this.maximumSize = maximumSize;
        }

        public int Count
        {
            get
            {
                lock (indexLock)
                    return load().Count;
            }
        }

        public byte[]? Get(string key)
        {
            (long Position, int Length, uint Checksum) entry;

            lock (indexLock)
            {
                if (!load().TryGetValue(key, out entry))
                    return null;
            }

            try
            {
                byte[] data = new byte[entry.Length];

                lock (file_lock)
                {
                    using var stream = storage.GetStream(file, FileAccess.Read, FileMode.Open);
                    stream.Seek(entry.Position, SeekOrigin.Begin);
                    stream.ReadExactly(data);
                }

                return checksum(data) == entry.Checksum ? data : null;
            }
            catch (Exception ex)
            {
                Logger.Log($"OSU SR: could not read from {file} ({ex.Message})");
                return null;
            }
        }

        public void Set(string key, byte[] data)
        {
            byte[] name = Encoding.UTF8.GetBytes(key);

            if (name.Length > maximum_key_length)
                return;

            lock (indexLock)
            {
                load();

                if (broken)
                    return;
            }

            try
            {
                using var buffer = new MemoryStream();
                uint sum = checksum(data);

                using (var writer = new BinaryWriter(buffer, Encoding.UTF8, true))
                {
                    writer.Write(entry_magic);
                    writer.Write(name.Length);
                    writer.Write(data.Length);
                    writer.Write(sum);
                    writer.Write(name);
                    writer.Write(data);
                }

                long position;

                lock (file_lock)
                {
                    using var stream = storage.GetStream(file, FileAccess.ReadWrite, FileMode.OpenOrCreate);

                    if (stream.Length >= maximumSize)
                        return;

                    if (stream.Length < file_header)
                    {
                        stream.SetLength(0);
                        writeHeader(stream);
                    }

                    position = stream.Seek(0, SeekOrigin.End) + buffer.Length - data.Length;
                    // (In one write: a crash leaves at most the last entry incomplete.)
                    stream.Write(buffer.GetBuffer(), 0, (int)buffer.Length);
                }

                lock (indexLock)
                    load()[key] = (position, data.Length, sum);
            }
            catch (Exception ex)
            {
                Logger.Log($"OSU SR: could not write to {file} ({ex.Message})");
            }
        }

        private void writeHeader(Stream stream)
        {
            using var writer = new BinaryWriter(stream, Encoding.UTF8, true);
            writer.Write(file_magic);
            writer.Write(version);
        }

        /// <summary>Where the entries are, read from the file the first time (it takes a moment, which is why the constructor doesn't).</summary>
        private Dictionary<string, (long Position, int Length, uint Checksum)> load()
        {
            if (index != null)
                return index;

            index = new Dictionary<string, (long, int, uint)>();

            try
            {
                lock (file_lock)
                {
                    if (!storage.Exists(file))
                        return index;

                    using var stream = storage.GetStream(file, FileAccess.ReadWrite, FileMode.Open);
                    using var reader = new BinaryReader(stream, Encoding.UTF8, true);

                    if (stream.Length < file_header || reader.ReadUInt32() != file_magic || reader.ReadInt32() != version)
                    {
                        stream.SetLength(0);
                        writeHeader(stream);
                        return index;
                    }

                    long end = file_header;

                    while (stream.Length - end >= 16)
                    {
                        stream.Seek(end, SeekOrigin.Begin);

                        uint magic = reader.ReadUInt32();
                        int nameLength = reader.ReadInt32();
                        int length = reader.ReadInt32();
                        uint sum = reader.ReadUInt32();

                        if (magic != entry_magic || nameLength < 0 || nameLength > maximum_key_length || length < 0 || end + 16 + nameLength + length > stream.Length)
                            break;

                        index[Encoding.UTF8.GetString(reader.ReadBytes(nameLength))] = (end + 16 + nameLength, length, sum);
                        end += 16 + nameLength + length;
                    }

                    // What a crash left half written would hide everything added after it.
                    if (end < stream.Length)
                        stream.SetLength(end);
                }
            }
            catch (Exception ex)
            {
                broken = true;
                Logger.Log($"OSU SR: could not open {file} ({ex.Message}), going on without it");
            }

            return index;
        }

        /// <summary>FNV-1a.</summary>
        private static uint checksum(byte[] data)
        {
            uint hash = 2166136261;

            foreach (byte b in data)
                hash = unchecked((hash ^ b) * 16777619);

            return hash;
        }
    }
}
