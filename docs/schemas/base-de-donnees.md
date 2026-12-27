# La base de données

`hub.db` est une base SQLite en mode WAL, au schéma version 13 : 12 tables. La source est [Schema.cs](../../src/Data/Schema.cs), généré depuis le hub Python ; les migrations sont dans [SchemaMigrations.cs](../../src/Data/SchemaMigrations.cs).

**Aucune clé étrangère n'est déclarée** : les liens ci-dessous (`FK`) sont tenus par le code. Une ligne peut donc rester sans sa cible, par exemple une progression dont le fichier a disparu. Les dates sont en secondes Unix.

## Vue d'ensemble

```mermaid
erDiagram
  items ||..o{ entries : "contient"
  entries |o..o{ progress : "position de lecture"
  entries |o..o{ playlist_tracks : "piste"
  playlists ||..o{ playlist_tracks : "contient"
  items |o..o{ ratings : "avis"
  items |o..o{ suggestions : "titre signalé"
  entries |o..o{ suggestions : "fichier signalé"
  users ||..o{ progress : "profile"
  users ||..o{ playlists : "profile"
  users ||..o{ ratings : "donne"
  users ||..o{ rights : "restreint par"
  users ||..o{ suggestions : "écrit"
  users ||..o{ request_users : "demande"
  requests ||..|{ request_users : "demandée par"
  kv {
    TEXT key PK
    TEXT value "JSON"
  }
```

- Les bibliothèques ne sont pas une table : elles viennent de la configuration (`HUB_SRV` ou `HUB_LIBRARIES`), et les colonnes `lib` portent leur identifiant.
- `profile` est l'identifiant du compte. Sur un serveur sans compte, c'est `default`, que le premier compte reprend.

## Médiathèque

Un scan remplace d'un bloc les `items` et les `entries` d'une bibliothèque. Leurs identifiants viennent du chemin : ce qui s'y rattache survit à un scan, pas à un renommage.

```mermaid
erDiagram
  items ||..o{ entries : "contient"
  entries |o..o{ progress : "position"
  items |o..o{ ratings : "avis"
  entries |o..o{ playlist_tracks : "piste"
  playlists ||..o{ playlist_tracks : "contient"

  items {
    TEXT id PK
    TEXT lib "bibliothèque"
    TEXT type "movie, show, album, series"
    TEXT title
    TEXT sort "clé de tri"
    TEXT letter
    TEXT year
    TEXT summary
    TEXT genres "liste JSON"
    TEXT grp "saga, artiste ou section"
    TEXT meta "objet JSON"
    INTEGER added
    INTEGER count
  }
  entries {
    TEXT id PK
    TEXT item_id FK
    TEXT lib "bibliothèque"
    TEXT rel "chemin relatif"
    TEXT kind "video, audio, book"
    INTEGER season
    INTEGER disc
    REAL number
    TEXT title
    TEXT summary
    REAL duration "secondes"
    INTEGER size
    INTEGER mtime
    TEXT meta "objet JSON"
    TEXT probe "résumé ffprobe, JSON"
  }
  progress {
    TEXT profile PK, FK "compte"
    TEXT entry_id PK, FK
    REAL position "secondes, ou page"
    REAL duration
    INTEGER done "0 ou 1"
    INTEGER updated
  }
  ratings {
    TEXT user_id PK, FK
    TEXT item_id PK, FK
    TEXT rating "up, mid, down"
    INTEGER updated
  }
  playlists {
    TEXT id PK
    TEXT profile FK "compte"
    TEXT name
    INTEGER created
    INTEGER updated
  }
  playlist_tracks {
    TEXT playlist_id PK, FK
    INTEGER pos PK "0, 1, 2, sans trou"
    TEXT entry_id FK
  }
```

Un scan retire les progressions de fichiers disparus quand elles datent de plus de 90 jours.

## Comptes, demandes et suggestions

```mermaid
erDiagram
  users ||..o{ rights : "restreint par"
  users ||..o{ request_users : "demande"
  requests ||..|{ request_users : "demandée par"
  users ||..o{ suggestions : "écrit"

  users {
    TEXT id PK "default pour le premier"
    TEXT name UK "sans casse"
    TEXT pass_hash
    TEXT role "admin, user"
    INTEGER token_version "périme les jetons"
    INTEGER created
    INTEGER can_upload "0 par défaut"
    INTEGER can_request "1 par défaut"
    INTEGER remote_download "1 par défaut"
    INTEGER can_discord "1 par défaut"
    TEXT inbox_dir "dossier d'envoi"
  }
  rights {
    TEXT user_id PK, FK
    TEXT lib PK "bibliothèque"
    INTEGER view
    INTEGER play
    INTEGER download
  }
  requests {
    INTEGER id PK
    TEXT kind "movie, show, artist"
    INTEGER tmdb "film ou série"
    TEXT name_key "artiste"
    TEXT mbid "artiste, facultatif"
    TEXT title
    TEXT year
    TEXT status "pending, added, declined"
    TEXT reason "motif du refus"
    INTEGER created
    INTEGER updated
  }
  request_users {
    INTEGER request_id PK, FK
    TEXT user_id PK, FK
    TEXT note "lue par l'administrateur"
    INTEGER created
    INTEGER ack "arrivée vue"
  }
  suggestions {
    INTEGER id PK
    TEXT user_id FK
    TEXT category "evolution, improvement, bug, other"
    TEXT text
    TEXT status "new, planned, done, declined"
    TEXT reply
    INTEGER created
    INTEGER updated
    TEXT item_id FK "vide sans signalement"
    TEXT entry_id FK "vide sans signalement"
    TEXT cause "image, sound, subtitles..."
    TEXT subject
    TEXT context "JSON"
  }
```

- Pas de ligne dans `rights` : tout est autorisé.
- Deux index uniques évitent les doublons de `requests` : (`kind`, `tmdb`) et, pour les artistes, (`kind`, `name_key`).
- Supprimer un compte efface ses lignes dans toutes ces tables, ses playlists et ses clés de `kv`. Une demande sans demandeur disparaît. Ses fichiers dans la boîte de réception restent.

### Les états d'une demande

```mermaid
stateDiagram-v2
  [*] --> pending : demandée
  [*] --> added : déjà là, dans une bibliothèque que le compte ne voit pas
  pending --> added : l'élément est arrivé, vu à la lecture
  pending --> added : administrateur
  pending --> declined : administrateur, motif facultatif
  added --> declined : administrateur
  declined --> added : administrateur
  added --> pending : administrateur, si l'élément n'est pas là
  declined --> pending : administrateur, si l'élément n'est pas là
```

Aucune tâche ne passe une demande à `added` : le serveur compare les demandes en attente à la médiathèque quand il les lit.

## Les clés de `kv`

`kv` garde des valeurs JSON sous des clés préfixées. C'est là que vivent les corrections et les enrichissements, pour qu'un scan ne les efface pas. Les sagas composées à la main, elles, sont hors de la base, dans `HUB_DATA/sagas.json`.

| Clé | Contenu |
| --- | --- |
| `schema` | la version du schéma |
| `secret` | la clé qui signe les jetons |
| `scanned:<bibliothèque>` | la date du dernier scan réussi |
| `wanted:<bibliothèque>` | les albums qui manquent aux artistes, relevés par le scan |
| `library-labels` | les noms de bibliothèques changés par l'administrateur |
| `enrich:<bibliothèque>:<élément>` | la fiche TMDB d'une série, ou la note TMDB d'un film |
| `tmdb-pin:<série>` | la fiche TMDB choisie à la main |
| `sagainfo` | les films des sagas selon TMDB |
| `personinfo:<tmdb>` | la fiche et les films d'une personne |
| `artist:<mbid>` | la fiche MusicBrainz d'un artiste |
| `edit:<bibliothèque>:<album>` | les corrections d'un album |
| `artistedit:<bibliothèque>:<artiste>` | les corrections d'un artiste |
| `artistlinks:<mbid>` | les liens ajoutés ou retirés d'un artiste |
| `personedit:<tmdb>` | les corrections d'une personne |
| `poster:<élément>` | le nom du fichier de l'affiche envoyée |
| `prefs:<compte>` | les réglages du compte |
| `dismiss:<compte>:<élément>` | l'élément retiré de « Reprendre » |
