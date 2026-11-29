// Copyright (c) ppy Pty Ltd <contact@ppy.sh>. Licensed under the MIT Licence.
// See the LICENCE file in the repository root for full licence text.

using System;
using System.Threading;
using System.Threading.Tasks;
using osu.Framework.Allocation;
using osu.Framework.Bindables;
using osu.Framework.Graphics;
using osu.Framework.Graphics.Containers;
using osu.Framework.Logging;
using osu.Framework.Platform;
using osu.Game.Database;
using osu.Game.Graphics;
using osu.Game.Graphics.Sprites;
using osu.Game.Graphics.UserInterfaceV2;
using osu.Game.Overlays.Settings;
using osuTK;

namespace osu.Game.OsuSR.Screens
{
    /// <summary>
    /// Settings for finding which local maps are ranked/loved: the user's own osu! OAuth application (Client ID / Client Secret, kept locally)
    /// and a button that checks every local map with the public osu! API v2 (see <see cref="OnlineStatusChecker"/>).
    /// </summary>
    public partial class OnlineStatusSection : FillFlowContainer
    {
        [Resolved]
        private Storage storage { get; set; } = null!;

        [Resolved]
        private RealmAccess realm { get; set; } = null!;

        private readonly Bindable<string> clientId = new Bindable<string>(string.Empty);
        private readonly Bindable<string> clientSecret = new Bindable<string>(string.Empty);

        private RoundedButton checkButton = null!;
        private OsuSpriteText statusText = null!;
        private CancellationTokenSource? cancellation;

        public OnlineStatusSection()
        {
            RelativeSizeAxes = Axes.X;
            AutoSizeAxes = Axes.Y;
            Direction = FillDirection.Vertical;
            Spacing = new Vector2(0, 10);
        }

        [BackgroundDependencyLoader]
        private void load()
        {
            var credentials = OnlineCredentials.Load(storage);
            clientId.Value = credentials.ClientId;
            clientSecret.Value = credentials.ClientSecret;

            InternalChildren = new Drawable[]
            {
                new OsuSpriteText
                {
                    Text = "Statut ranked des maps (API osu! v2, ton application OAuth)",
                    Font = OsuFont.Default.With(size: 16, weight: FontWeight.Bold),
                },
                new SettingsTextBox
                {
                    LabelText = "Client ID",
                    Current = clientId,
                },
                new SettingsTextBox
                {
                    LabelText = "Client Secret",
                    Current = clientSecret,
                },
                checkButton = new RoundedButton
                {
                    RelativeSizeAxes = Axes.X,
                    Text = "Vérifier le statut de mes maps",
                    Action = check,
                },
                statusText = new OsuSpriteText
                {
                    Font = OsuFont.Default.With(size: 14),
                    Text = "Crée une application sur osu.ppy.sh → Paramètres → OAuth, puis copie son Client ID et son Client Secret ici. Ils restent sur ton PC.",
                },
            };

            clientId.BindValueChanged(_ => save());
            clientSecret.BindValueChanged(_ => save());
        }

        private void save() => new OnlineCredentials { ClientId = clientId.Value.Trim(), ClientSecret = clientSecret.Value.Trim() }.Save(storage);

        private void check()
        {
            var credentials = new OnlineCredentials { ClientId = clientId.Value.Trim(), ClientSecret = clientSecret.Value.Trim() };

            if (!credentials.IsSet)
            {
                statusText.Text = "Renseigne d'abord le Client ID et le Client Secret.";
                return;
            }

            cancellation?.Cancel();
            cancellation = new CancellationTokenSource();
            var token = cancellation.Token;

            checkButton.Enabled.Value = false;
            var progress = new Progress<string>(message => Schedule(() => statusText.Text = message));
            var checker = new OnlineStatusChecker(storage, realm);

            Task.Run(async () =>
            {
                try
                {
                    var result = await checker.RunAsync(credentials, progress, token).ConfigureAwait(false);

                    Schedule(() => statusText.Text = $"{result.Ranked} maps ranked/approved/loved, {result.NotRanked} non ranked, {result.Unknown} inconnues du serveur, "
                                                     + $"{result.WithoutId} sans identifiant en ligne (non vérifiables). {result.Asked} vérifiées en ligne, les autres viennent du cache.");
                }
                catch (OperationCanceledException)
                {
                }
                catch (Exception ex)
                {
                    Logger.Log($"OSU SR: online status check failed: {ex}");
                    Schedule(() => statusText.Text = $"Échec de la vérification : {ex.Message}");
                }
                finally
                {
                    Schedule(() => checkButton.Enabled.Value = true);
                }
            }, token);
        }

        protected override void Dispose(bool isDisposing)
        {
            cancellation?.Cancel();
            base.Dispose(isDisposing);
        }
    }
}
