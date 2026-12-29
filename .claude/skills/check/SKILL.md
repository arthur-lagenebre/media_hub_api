---
name: check
description: >
  Vérifie le travail en cours : compilation Release sans avertissement, tests,
  style, et les bancs de parité des domaines touchés, pas tous. Use when the
  user runs /check or asks to "tester les modules touchés" ; les neuf bancs se
  lancent à /deliver.
---

# check

Le contrôle d'un lot en cours. Les règles et les commandes de base sont dans `CLAUDE.md` ; ce que compare chaque banc est dans le README (« Vérifier »).

## Étapes

1. **Ce qui a changé** : `git diff --name-only main` plus `git status --short`. Si le dossier n'est pas un dépôt git, pars des fichiers modifiés dans la conversation, ou demande.
2. **Compiler** : `dotnet build src -c Release`. Le projet, pas la solution. Un avertissement est une erreur.
3. **Tester** : `dotnet test`, en entier.
4. **Style** : la commande `dotnet format style … --verify-no-changes` de `CLAUDE.md`, qui ne modifie rien.
5. **Bancs des domaines touchés**, sur la compilation Release de l'étape 2 :
   `python parity/<banc>.py --hub ../media_hub --api "src/bin/Release/net10.0/media-hub-api.exe"`

   | Changement dans `src` | Bancs |
   | --- | --- |
   | `Data/` | `bases`, `parity` |
   | `Scan/`, `Books/`, `Media/` | `parity`, `jobs` |
   | `Jobs/` | `jobs` |
   | `Enrich/` | `enrich`, `corrections` |
   | `Catalog/` | `parity`, `corrections` |
   | `Requests/` | `demandes` |
   | `Inbox/` | `boite` |
   | `Backup/` | `pages` |
   | `Cli/` | `commandes` |
   | `Accounts/` | `parity`, `pages`, `commandes` |
   | `Playback/`, `Playlists/`, `Progress/`, `Suggestions/` | `parity` |
   | `Http/`, `Program.cs`, `HubConfig.cs`, `HubInfo.cs` | les neuf |
   | rien (tests, doc, `.claude/`, `deploy/`) | aucun |

   Un banc à la fois : `pages` et `boite` dépendent de l'heure et donnent de faux écarts sous charge. ffmpeg doit être dans le `PATH` ; s'il n'y est pas, dis-le au lieu de lancer.
6. **Rendre compte** avec les chiffres exacts : tests réussis, échoués, **sautés** ; pour chaque banc, comparaisons et écarts. Un test sauté n'est pas un test réussi : dis-le. Un écart déjà décrit dans `docs/PORTAGE.md` (« écarts connus ») se signale comme tel ; tout autre écart est un défaut.
7. Dis en une ligne quels bancs n'ont pas été lancés.

## Garde-fous

- Jamais sur la vraie médiathèque ni le vrai `hub.db`, et jamais `musicbrainz_reel.py` ni `tmdb_reel.py` ici.
- Ne modifie ni test, ni banc, ni code pour faire passer le contrôle : rapporte.
