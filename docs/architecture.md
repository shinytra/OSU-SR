# Architecture

OSU SR est un snapshot de ppy/osu (tag `2026.1117.0-lazer`, sans historique upstream). Règles du dépôt :

- Le code OSU SR vit dans `osu.Game/OsuSR/` et, pour ce qui dépend du ruleset, dans `osu.Game.Rulesets.Osu/OsuSR/`.
- Les fonctionnalités upstream sont **masquées, pas supprimées** (interrupteurs dans `osu.Game/OsuSR/OsuSRFeatures.cs`), et chaque changement dans un fichier upstream est marqué d'un commentaire `// OSU SR:`. Pour mettre à jour, on compare deux tags upstream et on applique le patch, on ne fusionne pas.

## Carte du code

| Rôle | Fichiers |
|---|---|
| Détection (ruleset osu!) | `osu.Game.Rulesets.Osu/OsuSR/PatternClassifier.cs` (étiquette chaque note), `SkillsetSegmentFinder.cs` (score et choisit les passages), `OsuModSegment.cs` (mod système qui ne garde que le passage), `ConvertedWorkingBeatmap.cs` |
| Skillsets et réglages | `Skillset.cs`, `SkillsetCombinations.cs` (modes alterner/combo, parts minimales, nombre de passages par map), `SkillsetWeights.cs` (coefficients d'étoiles), `SegmentDuration.cs`, `SessionSettings.cs` |
| Données | `MapSegment.cs`, `SegmentCache.cs`, `SegmentOverrides.cs`, `PlayHistory.cs`, `SegmentFeedbackStore.cs`, `SkillsetTags.cs`, `SkillsetMigration.cs`, `SessionSummary.cs` |
| Écrans | `Screens/TrainingSession.cs` (réglage et déroulé d'une session), `SegmentPlayer.cs` (un passage), `SeriesPlayer.cs` (série), `MapIndexScreen.cs` (index de la bibliothèque) |
| Série | `SeriesFeed.cs`, `SeriesTimeline.cs`, `SeriesWorkingBeatmap.cs`, `SeriesMusicSync.cs`, `BpmMatcher.cs` |
| Versus | `Versus/` et le relais Cloudflare `relay/` |

## Flux d'une session

1. **Indexation** : chaque beatmap locale (ranked/approved/loved) est analysée une fois ; ses passages pour tous les skillsets sont stockés dans le cache. Le cache dépend de la liste de mods qui changent la map. Il est versionné : modifier les règles de classification impose une nouvelle indexation.
2. **Filtrage en direct** : à chaque session, les passages sont filtrés selon les skillsets cochés, la fourchette d'étoiles, la durée et l'historique de jeu (`PlayHistory` évite de rejouer le même passage).
3. **Jeu** : un passage est joué comme une map normale avec le mod `OsuModSegment`, ou en mode série comme une suite de passages (voir [series.md](series.md)).

## Fichiers de données (dossier `osu-sr/` du stockage du jeu)

| Fichier | Contenu |
|---|---|
| `segment-cache.json` | passages détectés (reconstruit si la version ou les mods changent) |
| `segment-overrides.json` | corrections manuelles faites dans l'index ; jamais écrites dans le cache, elles survivent à une réindexation |
| `skillset-coefficients.json` | coefficients d'étoiles par skillset, modifiables (créé avec les valeurs par défaut) |
| `session-settings.json` | derniers réglages de la session |

Les numéros de l'enum `Skillset` sont écrits dans ces fichiers : ils ne changent jamais, et ceux des skillsets retirés ne sont pas réutilisés (`SkillsetMigration` lit les anciens fichiers).

## Compiler et tester

```bash
dotnet build osu.Desktop
dotnet test osu.Game.Tests --filter "FullyQualifiedName~<NomDeLaScène>"
```

Lancer uniquement les tests liés aux fichiers touchés : la suite upstream est très longue, et certains tests appellent les services web d'osu! (ils échouent sans réseau). L'intégration continue est dans `.github/workflows/ci.yml`, la release Windows dans `release.yml`.
