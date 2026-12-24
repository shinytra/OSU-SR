# OSU SR

**Entraînement continu par skillset, basé sur osu!lazer.**

OSU SR est un fork de [osu!lazer](https://github.com/ppy/osu) (osu!standard uniquement) qui ne sert pas à jouer des maps entières :
il analyse vos beatmaps installées localement, trouve les **passages les plus durs** pour un skillset donné (jumps, streams, tech…)
et les enchaîne dans une seule session de jeu continue, avec des transitions naturelles entre les passages.

> Statut : prototype en développement actif. Windows 64 bits est la cible testée.

[English summary below](#english-summary)

## Fonctionnalités

- **Détection de passages par skillset** : chaque note est étiquetée (jump, burst, alt, stream, stream espacé, kickslider/buzz, tech, low AR…) à partir du rythme, des distances et des angles. Un passage est retenu s'il est assez « pur » et difficile pour son skillset. Détection à base de règles, sans machine learning.
- **Session continue** : un seul bouton « training » dans le menu principal. Vous cochez un ou plusieurs skillsets, une fourchette d'étoiles (min/max), et c'est parti, avec un décompte de 3 s et la musique en fondu.
- **Plusieurs skillsets** : mode *alterner* (les passages alternent entre les skillsets cochés) ou mode *combo* (chaque skillset coché doit peser au moins 30 % du passage, avec des étoiles comparables).
- **Mode série** : N passages mis bout à bout comme **un seul gameplay**, sans écran de chargement. La musique de chaque map est calée sur le temps, le tempo glisse vers le BPM suivant et un fondu enchaîné relie les morceaux. AR/CS/OD/HP suivent chaque map. Une série peut être infinie.
- **Index des maps** : liste de la bibliothèque avec ses passages ; on peut changer le skillset ou les bornes d'un passage, l'exclure ou en ajouter un. Ces corrections sont conservées à part du cache.
- **Rejouer / passer** (passage par passage) : **F4** rejoue le passage en cours, **F7** passe au suivant. Pas disponible en mode série (sauter dans un gameplay continu compterait les notes sautées comme des miss).
- **Profils de réglage** : section « Profils » de l'écran training, pour sauver le réglage actuel sous un nom et le recharger en un clic.
- **Progression** : chaque session terminée est enregistrée (`osu-sr/session-history.json`) et le résumé compare la précision par skillset à la dernière fois.
- **Difficulté adaptative** (case à cocher, désactivée par défaut) : les étoiles visées montent ou baissent selon ta précision, en série comme passage par passage.
- **Versus** : duel de pc à pc (hôte/invité, sans serveur), avec un relais Cloudflare en secours quand la connexion directe échoue.
- **Étoiles comparables** : les étoiles de chaque skillset sont rééquilibrées par des coefficients modifiables (`osu-sr/skillset-coefficients.json`).
- Seules les maps **ranked / approved / loved** de votre bibliothèque locale sont utilisées.

## Skillsets

| Skillset | Ce qui est entraîné |
|---|---|
| Jumps | Sauts de 2+ rayons en 1/2 à 1/1 : snap aim, grands sauts jouables en single-tap |
| Streams | Streams de 9+ notes, espacés compris ; option « long » pour les deathstreams |
| Spaced streams | Streams à grand espacement (comptent aussi comme streams) |
| Bursts | Chaînes très courtes (2 à 8 notes) à vitesse de stream |
| Alt | Notes continues plus lentes qu'un stream mais trop rapides pour du single-tap (≈105–150 ms entre notes), flow aim à cette vitesse inclus |
| Finger control | Rythmes changeants ou complexes, snaps inhabituels |
| Tech | Rythme et structure : spacing contre le rythme, sliders complexes, changements de vitesse, fins de slider hors grille |
| Sliders | Kicksliders, buzz sliders, changements de vitesse extrêmes |
| Low AR | AR bas pour le tempo : beaucoup d'objets à l'écran en même temps |
| Reading (overlaps) | Chevauchements et empilements : savoir distinguer les cercles |

## Installer et lancer

### Windows : zip prêt à l'emploi

1. Téléchargez `OSU-SR-win-x64.zip` depuis la page [Releases](../../releases).
2. Décompressez tout le zip dans un dossier (pas besoin d'installer .NET).
3. Lancez `osu!.exe`. Windows SmartScreen peut avertir (application non signée) : « Informations complémentaires » puis « Exécuter quand même ».
4. Menu principal : bouton **training**, cochez vos skillsets, puis **Commencer**.

Au premier lancement, l'analyse de la bibliothèque prend du temps (environ 17 min pour ~12 000 maps sur un PC à 12 cœurs). Le résultat est mis en cache (`osu-sr/segment-cache.json`).

### Depuis les sources

Prérequis : [SDK .NET 10](https://dotnet.microsoft.com/download) (voir `global.json`).

```bash
dotnet run --project osu.Desktop            # lancer le jeu
dotnet build osu.Desktop                    # compiler
.\build-zip.ps1                             # zip Windows (PowerShell) -> OSU-SR-win-x64.zip
```

Le zip des Releases est reconstruit par le workflow GitHub « Release (Windows zip) » (sur un tag `v*` ou en lancement manuel).

## Différences avec osu!

- Menu minimal : on joue des maps locales, c'est tout. Le multijoueur en ligne, les playlists, le défi quotidien, les éditeurs, la connexion et la navigation de beatmaps en ligne sont **masqués** (pas supprimés, pour faciliter les mises à jour upstream ; interrupteur `OsuSRFeatures.MinimalMenu`).
- On ne joue pas des maps mais des **passages** : un mod système (`OsuModSegment`) retire les objets hors du passage.
- osu!standard uniquement. Pas d'accès aux services web d'osu!.

## Documentation

- [Architecture](docs/architecture.md) : où est quoi dans le code, fichiers de données
- [Détection des skillsets](docs/skillsets.md) : étiquetage des notes, score des passages, sélection en session
- [Mode série](docs/series.md) : gameplay continu, musique, flux de passages
- [Versus](docs/versus.md) : duel pc à pc et relais
- [CLAUDE.md](CLAUDE.md) : plan et conventions de développement ; [README.lazer.md](README.lazer.md) : README d'origine d'osu!lazer

## Crédits et licence

OSU SR est un fork de [ppy/osu](https://github.com/ppy/osu) (snapshot du tag `2026.1117.0-lazer`) et repose sur [osu!framework](https://github.com/ppy/osu-framework). Tout le mérite du jeu de base revient à ppy Pty Ltd et aux contributeurs d'osu!.

Le code est sous licence **MIT** (voir [LICENCE](LICENCE)). Le nom « osu! », son logo et ses ressources graphiques ne sont **pas** couverts par cette licence : OSU SR n'est pas affilié à ppy.

## English summary

OSU SR is a fork of osu!lazer (osu!standard only) for **continuous skillset training**. It scans your locally installed ranked/loved beatmaps, finds the hardest sections for a chosen skillset (jumps, streams, bursts, alt, finger control, tech, sliders, low AR, reading), and chains them into one continuous play session. In *series mode* the sections are put end to end as a single gameplay, with the music tempo-ramped and crossfaded between songs. Detection is rule-based (no ML). Download the Windows zip from [Releases](../../releases) or run `dotnet run --project osu.Desktop` with the .NET 10 SDK. MIT licensed; the osu! name and assets are not covered. Docs are in [docs/](docs/) (in French).
