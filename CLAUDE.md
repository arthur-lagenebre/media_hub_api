# CLAUDE.md

This file provides guidance to Claude Code (claude.ai/code) when working with code in this repository.

Serveur de médiathèque en C# / .NET 10 (ASP.NET Core minimal API, SQLite), qui remplace le hub Python `media_hub` avec **le même contrat** : mêmes routes et réponses (`../media_hub/docs/api.md`), même `hub.db`, mêmes jetons, mêmes textes en ligne de commande. Le portage est terminé : il n'y a plus de relais vers Python. Réglages `HUB_*`, conteneur et bancs : [README.md](README.md). Vérifications passées et **écarts connus** avec le hub Python : [docs/PORTAGE.md](docs/PORTAGE.md), à lire avant de « corriger » une différence.

## Dépôts voisins

- `../media_workshop` : obligatoire pour compiler (`MediaWorkshop.Core`, sinon `-p:MediaWorkshopRoot=…/`).
- `../media_hub` et `../media_library` : nécessaires aux bancs de parité et à la médiathèque factice.

Ne pas modifier ces dépôts depuis celui-ci.

## Commandes

```bash
dotnet build src -c Release      # le projet, pas la solution : sinon MediaWorkshop.Core est compilé en Debug
dotnet test                                   # tout
dotnet test --filter-class MediaHub.Tests.ScryptTests
dotnet test --filter-method "MediaHub.Tests.ScryptTests.VerifiesItsOwnHash"

# un banc de parité, sur la compilation Release (barres obliques même sous Windows ; ffmpeg dans le PATH)
python parity/parity.py --hub ../media_hub --api "src/bin/Release/net10.0/media-hub-api.exe"
```

Les tests utilisent xunit v3 sur Microsoft.Testing.Platform : les filtres sont `--filter-class` et `--filter-method`, pas `--filter`. Les avertissements de compilation sont des erreurs.

Le README dit quel banc couvre quel domaine. Lancer `pages.py` et `boite.py` sans autre charge : ils dépendent de l'heure et donnent de faux écarts en parallèle.

## Architecture

`Program.cs` traite d'abord la ligne de commande (`scan`, puis `Cli/HubCommands`). Sinon il prend le verrou de `HUB_DATA`, prépare la base, enregistre les services (tous des singletons), puis appelle un `Map…()` par domaine. Chaque dossier de `src` est un domaine, avec ses routes dans `XxxEndpoints.cs` et, pour les domaines qui ont leurs propres données, `XxxStore.cs` (SQL et règles).

**Requêtes**
- L'authentification passe par les paramètres des routes : déclarer `Caller` ou `CatalogSession` (la session, une connexion à la base et les droits) exige une session (401 sinon), présentée par `Authorization: Bearer`, jamais par un cookie, `AdminCaller` un administrateur. Une route qui n'en déclare aucun et n'appelle pas `Caller.Of` est publique. Tant qu'aucun compte n'existe, le serveur est ouvert et tous passent. Droits par bibliothèque : `caller.Visible` filtre une liste, `RequireView`, `RequirePlay` et `RequireDownload` refusent.
- Un refus se lève : `throw new HttpError(statut, "message en français")`. `ErrorMiddleware` en fait `{"error": …}` et retire les chemins du serveur.
- Répondre par `Reply.Json` (snake_case, sans cache), lire le corps par `RequestBody` et l'adresse par `QueryValues`, dont la tolérance fait partie du contrat.
- Décrire chaque route pour `/api/openapi.json` par les méthodes de `Contract/RouteDocs.cs` : `.Describe`, `.Query`, `.Takes`, `.Gives`, `.Refuses` (le 401, le 403 des routes d'administrateur et le 413 se déduisent). `ApiDocumentTests` échoue pour une route sans résumé, sans réponse ou un POST sans corps. Jamais `.Accepts` : il ferait répondre 415 à des corps que le contrat accepte.
- Répondre par un record nommé, pas un objet anonyme : le schéma vient du même type. Pour un JSON écrit à la main (`JsonObject`) ou un corps, un record du fichier `XxxShapes.cs` du domaine sert de description ; le changer avec le code. `[MayBeAbsent]` : champ parfois absent ; `[Shapes]` : les formes d'un `object` ou d'un `JsonElement`.

**Données**
- SQL écrit à la main par `Database` et `SqliteExtensions`, paramètres positionnels `@1`, `@2`… `Database.Write` regroupe lectures et écritures en une transaction.
- Le JSON gardé en base s'écrit avec `StoredJson.Dump` (même texte que Python, comparé par les bancs) et se lit avec `JsonRead`, sauf pour le modifier (`JsonNode`). `Reply.Json` ne sert qu'aux réponses.
- `Data/Schema.cs` est généré par `parity/schema_cs.py` : ne pas le modifier à la main. Les migrations sont dans `SchemaMigrations.Steps`.
- `DerivedCache` garde les calculs faits sur toute la base jusqu'à la prochaine écriture, même d'un autre processus.
- Comparer et compter du texte avec `CaseFolding` et `Lenient` : un caractère est un point de code, un emoji compte pour un.

**Scan et tâches de fond**
- `Scan/LibraryScan` lit les dossiers et remplace en une transaction les `items` et `entries` d'une bibliothèque. Les identifiants viennent du chemin : progression, avis et playlists survivent donc aux scans, mais pas à un renommage.
- `Jobs/JobQueue` exécute une tâche à la fois ; l'analyse ffprobe cède la place à toutes les autres. `Jobs/Startup` lance le premier scan et le rescan périodique.
- `Enrich/` appelle TMDB, MusicBrainz et Wikipédia avec des caches disque dans `HUB_DATA`.

**Interface web** : elle n'est pas dans ce dépôt mais dans media_hub (`hub/web/`), et ne peut pas être remise devant ce serveur : il n'écrit aucune page, n'a ni `/login` ni cookie de session, et un chemin inconnu est un 404 (sans session : 401). Une future interface sera un projet à part, qui se connecte par `POST /api/token`.

## Règles de travail

- Un écart dans un banc se corrige dans le C#, pas dans le banc, sauf preuve que le banc se trompe.
- Jamais d'essai sur la vraie médiathèque ni le vrai `hub.db` : utiliser la médiathèque factice (README, « Essai local »). Pas d'appel au vrai TMDB ou MusicBrainz sans accord (`musicbrainz_reel.py` et `tmdb_reel.py` le font).
- Pas de nouvelle dépendance NuGet sans accord.
- Un test sauté n'est pas un test réussi : le dire.

## Style

Le style C# est celui de `../media_workshop/CLAUDE.md`, à lire avant d'écrire du C# : pas de retour à la ligne manuel (quatre exceptions), `var` seulement si le type se lit à droite, commentaires et summary sur une ligne. Une exception : ici, un commentaire peut citer le hub Python quand son comportement explique le code ; les écarts, eux, vont dans `docs/PORTAGE.md`. Vérifier sans rien modifier :

```bash
dotnet format style MediaHub.slnx --verify-no-changes --severity info --include src/ tests/ --diagnostics IDE0007 IDE0008 IDE0001 IDE0002 IDE0005 IDE0028 IDE0047 IDE0062 IDE0270 IDE0290 IDE0300 IDE0301 IDE0303 IDE0304 IDE0305
```

Commentaires, messages d'erreur et documentation sont en français ; identifiants et noms de tests en anglais.
