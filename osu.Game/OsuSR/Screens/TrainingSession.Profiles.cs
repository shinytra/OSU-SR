// Copyright (c) ppy Pty Ltd <contact@ppy.sh>. Licensed under the MIT Licence.
// See the LICENCE file in the repository root for full licence text.

using System;
using System.Linq;
using osu.Framework.Graphics;
using osu.Framework.Graphics.Containers;
using osu.Game.Scoring;
using osu.Game.Graphics.UserInterface;
using osu.Game.Graphics.UserInterfaceV2;

namespace osu.Game.OsuSR.Screens
{
    public partial class TrainingSession
    {
        private OsuTextBox profileNameBox = null!;
        private FillFlowContainer profilesFlow = null!;

        private void saveProfile()
        {
            string name = SessionProfiles.Clean(profileNameBox.Text);

            if (name.Length == 0)
                return;

            saveSettings();
            SessionProfiles.Save(storage, name, settings);
            profileNameBox.Text = string.Empty;
            refreshProfiles();
        }

        private void refreshProfiles()
        {
            profilesFlow.Clear();

            foreach (string name in SessionProfiles.List(storage))
            {
                string profile = name;

                profilesFlow.Add(new GridContainer
                {
                    RelativeSizeAxes = Axes.X,
                    AutoSizeAxes = Axes.Y,
                    ColumnDimensions = new[] { new Dimension(), new Dimension(GridSizeMode.Absolute, 40) },
                    RowDimensions = new[] { new Dimension(GridSizeMode.AutoSize) },
                    Content = new[]
                    {
                        new Drawable[]
                        {
                            new RoundedButton
                            {
                                RelativeSizeAxes = Axes.X,
                                Text = profile,
                                Action = () => loadProfile(profile),
                            },
                            new RoundedButton
                            {
                                RelativeSizeAxes = Axes.X,
                                Text = "×",
                                Action = () =>
                                {
                                    SessionProfiles.Delete(storage, profile);
                                    refreshProfiles();
                                },
                            },
                        }
                    }
                });
            }
        }

        /// <summary>Puts a saved profile in the setup (what the versus section holds is left as it is). Not while a session runs.</summary>
        private void loadProfile(string name)
        {
            if (running || SessionProfiles.Load(storage, name) is not { } profile)
                return;

            foreach (var (skillset, enabled) in SkillsetEnabled)
                enabled.Value = profile.ParsedSkillsets.Contains(skillset);

            MinimumStars.Value = profile.MinimumStars;
            MaximumStars.Value = Math.Max(profile.MinimumStars, profile.MaximumStars);
            MaximumDuration.Value = Math.Max(5, profile.MaximumDuration);
            MinimumDuration.Value = Math.Min(profile.MinimumDuration, MaximumDuration.Value);
            SessionMinutes.Value = profile.SessionMinutes;
            PreferTaggedMaps.Value = profile.PreferTaggedMaps;
            MatchBpm.Value = profile.MatchBpm;
            SeriesMode.Value = profile.SeriesMode;
            InfiniteMode.Value = profile.InfiniteMode;
            IncludeUnknownStatus.Value = profile.IncludeUnknownStatus;
            AdaptiveDifficulty.Value = profile.AdaptiveDifficulty;
            WarmUpParts.Value = profile.WarmUp;
            TargetWeakSpots.Value = profile.TargetWeakSpots;
            RetryBelowAccuracy.Value = profile.RetryBelowAccuracy;
            SeriesLength.Value = profile.SeriesLength;
            MixMode.Value = profile.MixMode;
            LongStreams.Value = profile.LongStreams;

            var ruleset = osuRuleset.CreateInstance();
            SelectedMods.Value = profile.Mods.Select(m => m.ToMod(ruleset)).ToArray();
        }
    }
}
