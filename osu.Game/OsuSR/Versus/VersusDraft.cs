// Copyright (c) ppy Pty Ltd <contact@ppy.sh>. Licensed under the MIT Licence.
// See the LICENCE file in the repository root for full licence text.

using System;
using System.Collections.Generic;
using System.Linq;

namespace osu.Game.OsuSR.Versus
{
    /// <summary>
    /// The skillset draft: before a game, the players take turns banning skillsets (the host first), and the game is played with what is left.
    /// </summary>
    public class VersusDraft
    {
        private readonly List<string> pool;
        private readonly List<string> bans = new List<string>();

        /// <param name="pool">The skillsets the host picked.</param>
        public VersusDraft(IEnumerable<string> pool)
        {
            this.pool = pool.Distinct().ToList();

            // Two bans each at most, and something always left to play.
            BansEach = Math.Clamp((this.pool.Count - 1) / 2, 0, 2);
        }

        public int BansEach { get; }

        public IReadOnlyList<string> Bans => bans;

        public IReadOnlyList<string> Remaining => pool.Where(s => !bans.Contains(s)).ToList();

        public bool IsFinished => bans.Count >= BansEach * 2;

        /// <summary>Whether the host bans next.</summary>
        public bool HostsTurn => bans.Count % 2 == 0;

        /// <summary>Bans a skillset, if it is that player's turn and the skillset is still there.</summary>
        public bool TryBan(string skillset, bool byHost)
        {
            if (IsFinished || byHost != HostsTurn || !Remaining.Contains(skillset))
                return false;

            bans.Add(skillset);
            return true;
        }
    }
}
