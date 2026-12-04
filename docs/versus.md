# Versus

Duel entre deux joueurs, **de PC à PC, sans serveur de jeu** (aucun service web d'osu! n'est utilisé).

- L'hôte ouvre un salon et écoute sur un port ; l'invité le rejoint avec le code du salon. Les deux jouent la même série (l'hôte choisit les passages et les communique), démarrent ensemble et voient le score de l'autre en direct.
- Connexion directe : redirection de port / UPnP / NAT hole punching, ou réseau virtuel (Tailscale, ZeroTier).
- **Relais de secours** : si la connexion directe échoue, les deux jeux se connectent à un relais avec le code du salon, qui recopie ce que l'un envoie à l'autre (`relay/`, Cloudflare Worker + Durable Object, gratuit ; il ne lit pas les données). URL réglable dans les paramètres versus (`VersusRelay.DEFAULT_URL` par défaut).
- Les maps ne passent **pas** par le relais : les deux joueurs doivent déjà les avoir (l'envoi direct des maps manquantes existe en connexion directe).

Déployer son propre relais : voir [relay/README.md](../relay/README.md) (`npx wrangler deploy`).

Code : `osu.Game/OsuSR/Versus/`.
