# Mode série

Une série met N passages **bout à bout dans un seul gameplay** : pas d'écran de chargement ni de résultats entre les passages.

## Structure

- Chaque passage est composé de son build-up (pre-drop), du drop et d'un peu de post-drop.
- `SeriesTimeline` pose les passages sur une seule ligne de temps et `SeriesWorkingBeatmap` présente cet ensemble au jeu comme une seule beatmap.
- AR, CS, OD et HP suivent la map de chaque passage.
- Seules les maps ranked/approved/loved sont utilisées.

## Musique (`SeriesPlayer`, `SeriesMusicSync`, `BpmMatcher`)

La musique de chaque map est lancée au bon moment, son **tempo glisse jusqu'au BPM de la suivante** et les deux morceaux sont enchaînés par un fondu **calé sur le temps**. L'option « Accorder les BPM entre passages » rapproche les BPM des passages choisis.

## Flux de passages (`SeriesFeed`)

Les passages sont trouvés et préparés sur un thread de basse priorité, **2 passages d'avance** : analyse de la map, création des objets, placement sur la ligne de temps, valeurs par défaut, ouverture du fichier audio. Le thread de jeu n'a plus qu'à poser les objets finis sur le terrain, quelques-uns à la fois. Les passages sont **ajoutés en direct** au gameplay en cours, donc une série peut être infinie.

## Résumé

À la fin d'une session, `SessionSummary` affiche un récapitulatif des passages joués.
