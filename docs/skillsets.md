# Détection des skillsets

Détection **à base de règles** (pas d'apprentissage automatique). Elle se fait en trois temps.

## 1. Étiqueter chaque note (`PatternClassifier`)

Chaque note reçoit un ou plusieurs motifs (`NotePattern`) calculés à partir du **rythme en temps (beats)**, de la **distance en rayons de cercle** et des **angles** :

`Jump`, `Burst`, `Stream`, `SpacedStream`, `Deathstream`, `Alt`, `FingerControl`, `Tech`, `SpecialSlider` (kickslider, buzz), `LowAr`, `Overlap`.

Alt est défini en millisecondes (≈105 à 150 ms entre notes), pas en BPM, car c'est la vitesse de doigts qui compte.

## 2. Noter les passages (`SkillsetSegmentFinder`)

Pour chaque skillset, on fait glisser des fenêtres de plusieurs longueurs sur la map. Le score d'une fenêtre est :

> difficulté des notes qui correspondent (par seconde, calculée avec l'évaluateur de lazer qui convient au skillset) × pureté

- La **pureté** est la part des notes de la fenêtre qui correspondent au skillset. Chaque skillset a un minimum (par exemple bursts 0,60, jumps 0,65, streams 0,70, alt 0,55) : une fenêtre moins pure est ignorée, donc un passage mixte très dur ne gagne pas tous les skillsets.
- Les bords sont **calés sur les barres** (mesures) pour que le passage commence et finisse avec les phrases de la musique.
- Un écart minimum sépare deux passages d'une même map.
- Les streams ont aussi des passages **longs** (option « long ») et chaque skillset a des passages **mixtes** utilisés par le mode combo.
- Tech, Low AR et Reading sont des skillsets de **propriété** : le passage est évalué dans son ensemble et joué pour lui-même.

Les étoiles d'un passage sont ensuite multipliées par le coefficient de son skillset (`SkillsetWeights`) pour comparer des skillsets entre eux (le tech à 6★ se joue comme des jumps à ≈6,7★).

## 3. Choisir ce qui est joué (`SkillsetCombinations`, `TrainingSession`)

- **Un skillset** : passages de ce skillset dans la fourchette d'étoiles.
- **Alterner** : les passages alternent entre les skillsets cochés. Un passage est joué pour son label dominant (étoiles ajustées les plus hautes) s'il est coché et, s'il a été trouvé pour un autre skillset, s'il atteint la part minimale de celui-ci. Les bords sont rognés sur les notes du skillset et, sur toute la partie jouée (build-up et post-drop compris), le skillset garde au moins 55 % des notes. Les jumps ne sont jamais tolérés dans Alt (> 20 %). Les streams espacés comptent comme des streams.
- **Combo** : chaque skillset coché pèse au moins 30 % du passage, avec des étoiles ajustées cohérentes (un 5★ alt + un 8★ stream n'est qu'un passage stream).
- Jusqu'à 3 passages par skillset et par map (5 pour les skillsets rares).
- `PlayHistory` évite le même passage pendant toute la session, et les dernières maps du skillset (min(20, max(2, taille du pool / 4))).

## Corriger la détection

Dans l'index des maps (bouton dans le réglage de session), on peut changer le skillset ou les bornes d'un passage, l'exclure ou en ajouter un. Ces corrections sont dans `osu-sr/segment-overrides.json`.
