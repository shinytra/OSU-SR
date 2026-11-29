// Copyright (c) ppy Pty Ltd <contact@ppy.sh>. Licensed under the MIT Licence.
// See the LICENCE file in the repository root for full licence text.

using System.Collections.Generic;
using osu.Game.Online.API;

namespace osu.Game.OsuSR.Versus
{
    /// <summary>
    /// One message of the versus protocol. They are sent as one line of JSON each over a TCP connection between the two players.
    /// Only the fields that go with <see cref="Type"/> are filled in.
    /// </summary>
    public class VersusMessage
    {
        public const string HELLO = "hello";
        public const string LIBRARY = "library";
        public const string PING = "ping";
        public const string PONG = "pong";
        public const string CONFIG = "config";
        public const string PART = "part";
        public const string END_OF_SERIES = "end";
        public const string READY = "ready";
        public const string GO = "go";
        public const string SCORE = "score";
        public const string FINAL = "final";
        public const string FILE_START = "file-start";
        public const string FILE_CHUNK = "file-chunk";
        public const string FILE_DONE = "file-done";
        public const string FILE_ACK = "file-ack";
        public const string ROUND = "round";
        public const string DIED = "died";
        public const string VERDICT = "verdict";
        public const string DRAFT_START = "draft-start";
        public const string DRAFT_BAN = "draft-ban";
        public const string BYE = "bye";

        public string Type { get; set; } = string.Empty;

        public int Version { get; set; }
        public string? Name { get; set; }

        /// <summary>For <see cref="LIBRARY"/>: the MD5 of every osu! beatmap in the sender's library.</summary>
        public List<string>? Hashes { get; set; }

        /// <summary>For <see cref="PING"/> and <see cref="PONG"/>: the sender's own timestamp, sent back as is.</summary>
        public long Stamp { get; set; }

        public VersusConfig? Config { get; set; }
        public VersusPart? Part { get; set; }
        public VersusScore? Score { get; set; }

        /// <summary>For <see cref="ROUND"/>: how the sender did on a part.</summary>
        public PartResult? Result { get; set; }

        public VersusVerdict? Verdict { get; set; }

        /// <summary>For <see cref="DRAFT_START"/>: the skillsets to pick from. For <see cref="DRAFT_BAN"/>: the one banned (one name).</summary>
        public List<string>? Names { get; set; }

        /// <summary>For the file messages: the MD5 of the beatmap the file belongs to.</summary>
        public string? Hash { get; set; }

        /// <summary>For <see cref="FILE_START"/>: the size (bytes) of the .osu file, then of the audio file.</summary>
        public long OsuSize { get; set; }

        public long AudioSize { get; set; }

        /// <summary>For <see cref="FILE_CHUNK"/>: which file ("osu" or "audio"), and a piece of it in base64.</summary>
        public string? File { get; set; }

        public string? Data { get; set; }
    }

    /// <summary>What the host decided for the series, which both players play.</summary>
    public class VersusConfig
    {
        public List<APIMod> Mods { get; set; } = new List<APIMod>();
        public bool Infinite { get; set; }
        public int SeriesLength { get; set; }

        public VersusMode Mode { get; set; }

        /// <summary>Rounds: how many rounds win the game (2 is a best of 3).</summary>
        public int RoundsToWin { get; set; } = 2;

        public VersusRoundMetric RoundMetric { get; set; }

        /// <summary>Multiplies the guest's score and accuracy when results are compared (1 = no handicap).</summary>
        public double GuestHandicap { get; set; } = 1;
    }

    /// <summary>One part of the series, in the order they are played.</summary>
    public class VersusPart
    {
        public int Index { get; set; }

        /// <summary>MD5 of the beatmap's .osu file: how the other player finds the same map in their library.</summary>
        public string Hash { get; set; } = string.Empty;

        /// <summary>The part, already extended with its pre-drop and post-drop (so the two players play exactly the same objects).</summary>
        public MapSegment Segment { get; set; } = null!;
    }

    /// <summary>The state of a player's run, sent several times per second.</summary>
    public class VersusScore
    {
        public long Score { get; set; }
        public int Combo { get; set; }
        public int MaxCombo { get; set; }
        public double Accuracy { get; set; }
        public int Part { get; set; }

        /// <summary>The player's health, 0 to 1.</summary>
        public double Health { get; set; } = 1;

        /// <summary>For the final score: whether the series was played to its end, or the player left before.</summary>
        public bool Completed { get; set; }
    }
}
