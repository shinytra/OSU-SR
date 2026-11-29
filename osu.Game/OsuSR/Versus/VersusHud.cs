// Copyright (c) ppy Pty Ltd <contact@ppy.sh>. Licensed under the MIT Licence.
// See the LICENCE file in the repository root for full licence text.

using System;
using osu.Framework.Allocation;
using osu.Framework.Graphics;
using osu.Framework.Graphics.Containers;
using osu.Framework.Graphics.Shapes;
using osu.Game.Graphics;
using osu.Game.Graphics.Sprites;
using osuTK;
using osuTK.Graphics;

namespace osu.Game.OsuSR.Versus
{
    /// <summary>Shows the opponent's score, combo and accuracy live, and the gap to the player's own score.</summary>
    public partial class VersusHud : CompositeDrawable
    {
        private readonly VersusSession session;
        private readonly Func<VersusScore> localScore;
        private OsuSpriteText opponentText = null!;
        private OsuSpriteText gapText = null!;
        private OsuSpriteText modeText = null!;
        private OsuColour colours = null!;

        public VersusHud(VersusSession session, Func<VersusScore> localScore)
        {
            this.session = session;
            this.localScore = localScore;

            Anchor = Anchor.TopRight;
            Origin = Anchor.TopRight;
            AutoSizeAxes = Axes.Both;
            Margin = new MarginPadding { Top = 110, Right = 10 };
        }

        [BackgroundDependencyLoader]
        private void load(OsuColour colours)
        {
            this.colours = colours;

            InternalChildren = new Drawable[]
            {
                new Box
                {
                    RelativeSizeAxes = Axes.Both,
                    Colour = Color4.Black,
                    Alpha = 0.4f,
                },
                new FillFlowContainer
                {
                    AutoSizeAxes = Axes.Both,
                    Direction = FillDirection.Vertical,
                    Padding = new MarginPadding(8),
                    Spacing = new Vector2(0, 2),
                    Children = new Drawable[]
                    {
                        opponentText = new OsuSpriteText { Font = OsuFont.Default.With(size: 18, weight: FontWeight.SemiBold) },
                        gapText = new OsuSpriteText { Font = OsuFont.Default.With(size: 16) },
                        modeText = new OsuSpriteText { Font = OsuFont.Default.With(size: 16), Colour = Color4.Yellow },
                    }
                }
            };
        }

        protected override void Update()
        {
            base.Update();

            string name = session.OpponentName ?? "Adversaire";
            var referee = session.Referee;

            modeText.Text = session.Verdict is { } verdict
                ? $"{verdict.Describe(session.Role == VersusRole.Host)} : {verdict.Reason}"
                : referee?.Summary ?? string.Empty;
            var opponent = session.OpponentFinal ?? session.OpponentScore;

            if (!session.IsConnected && session.OpponentFinal == null)
            {
                opponentText.Text = "Connexion perdue";
                gapText.Text = string.Empty;
                return;
            }

            if (opponent == null)
            {
                opponentText.Text = $"{name} : en attente…";
                gapText.Text = string.Empty;
                return;
            }

            opponentText.Text = $"{name} : {opponent.Score:N0} · {opponent.Combo}x · {opponent.Accuracy:P2}"
                              + (referee?.Mode == VersusMode.Survival ? $" · PV {opponent.Health:P0}" : string.Empty)
                              + (session.OpponentFinal != null ? " (terminé)" : string.Empty);

            long gap = localScore().Score - opponent.Score;
            gapText.Text = gap == 0 ? "Égalité" : gap > 0 ? $"Tu mènes de {gap:N0}" : $"Tu es derrière de {-gap:N0}";
            gapText.Colour = gap >= 0 ? colours.Green : colours.Red;
        }
    }
}
