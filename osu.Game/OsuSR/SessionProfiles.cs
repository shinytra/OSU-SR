// Copyright (c) ppy Pty Ltd <contact@ppy.sh>. Licensed under the MIT Licence.
// See the LICENCE file in the repository root for full licence text.

using System;
using System.Collections.Generic;
using System.Linq;
using osu.Framework.Platform;

namespace osu.Game.OsuSR
{
    /// <summary>
    /// Named setups of a training session (skillsets, star range, mods, durations...), kept next to the last setup in <c>osu-sr/profile-NAME.json</c>,
    /// so a routine ("jumps 5-6★ 20 min", "tech + low AR") starts in one click.
    /// </summary>
    public static class SessionProfiles
    {
        private const string directory = "osu-sr";
        private const string prefix = "profile-";
        private const string extension = ".json";

        /// <summary>The name without what a file name can't hold, or empty when nothing is left.</summary>
        public static string Clean(string? name)
        {
            char[] invalid = System.IO.Path.GetInvalidFileNameChars();
            return new string((name ?? string.Empty).Where(c => !invalid.Contains(c)).ToArray()).Trim();
        }

        public static string FileFor(string name) => prefix + Clean(name) + extension;

        /// <summary>The names of the saved profiles, alphabetically.</summary>
        public static IReadOnlyList<string> List(Storage storage)
        {
            try
            {
                return storage.GetStorageForDirectory(directory)
                              .GetFiles(string.Empty, prefix + "*" + extension)
                              .Select(f => System.IO.Path.GetFileName(f))
                              .Select(f => f.Substring(prefix.Length, f.Length - prefix.Length - extension.Length))
                              .OrderBy(n => n, StringComparer.OrdinalIgnoreCase)
                              .ToList();
            }
            catch (Exception)
            {
                return Array.Empty<string>();
            }
        }

        /// <summary>Saves <paramref name="settings"/> under <paramref name="name"/> (replacing a profile of that name). False when the name is empty.</summary>
        public static bool Save(Storage storage, string name, SessionSettings settings)
        {
            if (Clean(name).Length == 0)
                return false;

            string previous = settings.FileName;
            settings.FileName = FileFor(name);
            settings.Save(storage);
            settings.FileName = previous;
            return true;
        }

        /// <summary>The profile, or null when there is none of that name.</summary>
        public static SessionSettings? Load(Storage storage, string name)
        {
            if (Clean(name).Length == 0 || !List(storage).Contains(Clean(name), StringComparer.OrdinalIgnoreCase))
                return null;

            return SessionSettings.Load(storage, FileFor(name));
        }

        public static void Delete(Storage storage, string name)
        {
            if (Clean(name).Length == 0)
                return;

            try
            {
                storage.GetStorageForDirectory(directory).Delete(FileFor(name));
            }
            catch (Exception)
            {
            }
        }
    }
}
