# L'architecture

## Le serveur et ce qui l'entoure

```mermaid
%%{init: {"flowchart": {"wrappingWidth": 460}}}%%
flowchart LR
  client["Clients de l'API"]
  cli["Ligne de commande<br/>user, backup, restore,<br/>recommend, scan --dry-run"]

  subgraph serveur["media_hub_api"]
    http["Requête HTTP<br/>ErrorMiddleware, routage"]
    domaines["Domaines<br/>XxxEndpoints, XxxStore"]
    cache["DerivedCache<br/>calculs sur toute la base"]
    jobs["JobQueue<br/>une tâche à la fois"]
    http --> domaines
    domaines --> cache
    domaines -- "met en file" --> jobs
  end

  subgraph disque["Disque"]
    db[("hub.db")]
    data["HUB_DATA<br/>images, caches, sagas.json"]
    inbox["HUB_INBOX<br/>fichiers envoyés"]
    medias["Bibliothèques"]
  end

  subgraph dehors["Outils et services"]
    ff["ffmpeg, ffprobe"]
    web["TMDB, MusicBrainz,<br/>Wikidata, Wikipédia"]
    bot["Bot Discord"]
  end

  client --> http
  cli --> disque
  cache --> db
  domaines --> disque
  domaines --> dehors
  jobs --> disque
  jobs --> dehors
```

- Chaque dossier de `src` est un domaine ; leurs routes sont dans [api.md](api.md).
- `DerivedCache` garde une valeur jusqu'à la prochaine écriture dans la base, même par un autre processus.
- Les tâches de fond n'écrivent pas dans `HUB_INBOX` ; elles sont dans [taches.md](taches.md).

## Le démarrage

```mermaid
%%{init: {"flowchart": {"wrappingWidth": 460}}}%%
flowchart TD
  start(["media-hub-api"]) --> config["Lire les réglages HUB_*"]
  config --> args{"Une commande ?"}
  args -- "scan, user, backup, restore, recommend" --> cli(["L'exécuter et sortir"])
  args -- "non" --> lock["Prendre le verrou de HUB_DATA<br/>déjà pris : un avertissement, sans s'arrêter"]
  lock --> prepare["Créer les tables, migrer la base,<br/>lire ou tirer la clé des jetons"]
  prepare -- "une migration échoue" --> stop(["Arrêt, code 1"])
  prepare --> seed["Créer le premier compte<br/>si HUB_PASSWORD est donné et la base sans compte"]
  seed -- "HUB_ADMIN invalide" --> stop
  seed --> map["Déclarer les routes"]
  map --> jobs["Mettre en file : premier scan des bibliothèques<br/>jamais scannées, analyse des vidéos<br/>Lancer le rescan périodique"]
  jobs --> inbox["Migrer et nettoyer la boîte de réception"]
  inbox --> run(["Écouter HUB_BIND:HUB_PORT"])
```
