---
name: release
description: >
  Construit l'image Docker media_hub_api:X.Y.Z et son fichier .tar, à charger à
  la main sur le NAS. Ne publie rien et ne touche pas au NAS. Use only when the
  user runs /release vX.Y.Z.
disable-model-invocation: true
---

# release

Contrairement à media_hub, l'image de ce dépôt **n'est publiée nulle part** : ni étiquette git, ni ghcr.io. Elle se construit ici et l'utilisateur la charge sur le NAS (README, « Porter l'image sur le NAS »). Taper `/release v0.59.2` vaut accord pour **cette** image, pas pour les suivantes.

## Étapes

1. **Lire le numéro** : `vX.Y.Z` ou `X.Y.Z`. Sans argument, ou s'il n'a pas cette forme, arrête-toi et demande-le. Il doit être égal à `HubInfo.Version` (`src/HubInfo.cs`) ; sinon, montre les deux et arrête-toi.
2. **Existe-t-elle déjà ?** `docker image ls media_hub_api` et le fichier `../media_hub_api-X.Y.Z.tar`. Si l'une ou l'autre existe, arrête-toi et dis-le : on n'écrase pas une version qui sert peut-être à revenir en arrière. L'utilisateur choisit alors une autre étiquette (par exemple `X.Y.Z-2`), qui remplace `X.Y.Z` dans la suite.
3. **Sources propres ?** Si le dossier est un dépôt git, `git status --short` doit être vide ; sinon, dis ce qui traîne et demande s'il faut continuer. Rappelle si `/check` ou les bancs n'ont pas tourné sur ce code.
4. **Construire**, depuis la racine du dépôt :
   `docker buildx build -f deploy/Dockerfile --build-context media_workshop=../media_workshop -t media_hub_api:local --load .`
5. **Étiqueter et enregistrer**, à côté du dépôt et pas dedans :
   ```bash
   docker tag media_hub_api:local media_hub_api:X.Y.Z
   docker save media_hub_api:X.Y.Z -o ../media_hub_api-X.Y.Z.tar
   sha256sum ../media_hub_api-X.Y.Z.tar
   ```
6. **Rendre compte** : l'étiquette, le chemin absolu du `.tar`, sa taille et sa somme SHA-256, le commit s'il y en a un. Puis **ce qu'il reste à faire sur le NAS**, par l'utilisateur : copier le fichier, comparer la somme, `sudo docker load -i media_hub_api-X.Y.Z.tar`, mettre `image: media_hub_api:X.Y.Z` dans le YAML de l'application et enregistrer. Rappelle de ne pas utiliser « Pull images » et de garder le `.tar`.

## Garde-fous

- Pas de `docker push`, pas de `git tag`, pas de connexion au NAS.
- Ne supprime aucune image ni aucun `.tar` : les anciennes versions servent à revenir en arrière.
- Le numéro vient de l'utilisateur : tu n'en choisis pas un « plus logique ».
