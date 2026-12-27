# Les routes de l'API

99 routes, rangées par domaine puis par droit d'accès, plus `GET /api/openapi.json` qui les décrit toutes (session exigée). Ces schémas donnent la carte ; les paramètres, les corps et les réponses sont dans ce document OpenAPI, et le comportement de référence dans `docs/api.md` de media_hub.

Relevé du 27/12/2026, version 0.59.2, tiré de `/api/openapi.json`. Une route ajoutée ou retirée est à reporter ici.

## Vue d'ensemble

Le nombre de routes de chaque domaine, par droit d'accès. Chaque `GET` répond aussi à `HEAD`.

| Domaine | Public | Session | Session ou jeton de média | Administrateur |
| --- | --- | --- | --- | --- |
| [Comptes](#comptes) | 1 | 5 |  | 7 |
| [Catalogue : consultation](#catalogue--consultation) |  | 8 | 2 |  |
| [Catalogue : corrections](#catalogue--corrections) |  |  |  | 11 |
| [Catalogue : sagas](#catalogue--sagas) |  |  |  | 5 |
| [Enrichissement](#enrichissement) |  |  |  | 7 |
| [Lecture et activité](#lecture-et-activité) |  | 6 | 3 | 1 |
| [Progression](#progression) |  | 4 |  |  |
| [Playlists](#playlists) |  | 8 |  |  |
| [Livres](#livres) |  | 1 | 2 |  |
| [Images](#images) |  |  | 3 |  |
| [Demandes](#demandes) |  | 6 | 1 | 1 |
| [Suggestions](#suggestions) |  | 3 |  | 1 |
| [Boîte de réception](#boîte-de-réception) |  | 3 |  | 1 |
| [Tâches et bot Discord](#tâches-et-bot-discord) |  | 4 |  | 4 |
| [Sauvegarde](#sauvegarde) |  |  |  | 1 |
| **Total** | **1** | **48** | **11** | **39** |

- **Session** : le jeton de session dans `Authorization: Bearer`. Une route de session peut encore refuser selon la bibliothèque ou un droit global du compte, et quelques-unes réservent une partie de leur réponse à l'administrateur (`GET /api/jobs?log=1`, `GET /api/inbox` sans `mine=1`).
- **Jeton de média** : `?token=`, pour les balises d'image et de vidéo.
- Le détail est dans [acces.md](acces.md).

## Comptes

```mermaid
%%{init: {"flowchart": {"wrappingWidth": 460}}}%%
flowchart LR
  D["Comptes"]:::domaine
  D --> public["Public"]:::public
  public --> r1["<b>POST</b> /api/token<br/>Échanger un nom et un mot de passe contre les deux jetons"]:::public
  D --> session["Session"]:::session
  session --> r2["<b>POST</b> /api/me/password<br/>Changer son mot de passe"]:::session
  session --> r3["<b>POST</b> /api/me/signout-others<br/>Déconnecter ses autres appareils"]:::session
  session --> r4["<b>POST</b> /api/me/name<br/>Changer son nom"]:::session
  session --> r5["<b>GET</b> /api/me/settings<br/>Ses réglages d'affichage et de lecture"]:::session
  session --> r6["<b>POST</b> /api/me/settings<br/>Changer ses réglages"]:::session
  D --> admin["Administrateur"]:::admin
  admin --> r7["<b>GET</b> /api/users<br/>Les comptes et leurs droits"]:::admin
  admin --> r8["<b>POST</b> /api/users<br/>Créer un compte"]:::admin
  admin --> r9["<b>POST</b> /api/user/{id}/rights<br/>Régler les droits d'un compte sur les bibliothèques"]:::admin
  admin --> r10["<b>POST</b> /api/user/{id}/{flag}<br/>Donner ou retirer un droit global"]:::admin
  admin --> r11["<b>POST</b> /api/user/{id}/rename<br/>Renommer un compte"]:::admin
  admin --> r12["<b>POST</b> /api/user/{id}/password<br/>Donner un nouveau mot de passe à un compte"]:::admin
  admin --> r13["<b>POST</b> /api/user/{id}/delete<br/>Supprimer un compte"]:::admin
  classDef domaine fill:#334155,stroke:#1e293b,color:#ffffff
  classDef public fill:#dcfce7,stroke:#16a34a,color:#14532d
  classDef session fill:#dbeafe,stroke:#2563eb,color:#1e3a8a
  classDef media fill:#fef3c7,stroke:#d97706,color:#78350f
  classDef admin fill:#fee2e2,stroke:#dc2626,color:#7f1d1d
```

## Catalogue : consultation

```mermaid
%%{init: {"flowchart": {"wrappingWidth": 460}}}%%
flowchart LR
  D["Catalogue : consultation"]:::domaine
  D --> session["Session"]:::session
  session --> r1["<b>GET</b> /api/home<br/>L'accueil : à reprendre, nouveautés et pas encore vu par bibliothèque, demandes arrivées"]:::session
  session --> r2["<b>GET</b> /api/recommendations<br/>Les rayons « Parce que tu as aimé »"]:::session
  session --> r3["<b>GET</b> /api/search<br/>Chercher un titre, un groupe ou une personne"]:::session
  session --> r4["<b>GET</b> /api/library/{id}<br/>La grille d'une bibliothèque : filtres, tris, pages"]:::session
  session --> r5["<b>GET</b> /api/item/{id}<br/>La fiche d'un film, d'une série, d'un album ou d'une série de livres"]:::session
  session --> r6["<b>GET</b> /api/entry/{id}<br/>Les caractéristiques d'un fichier"]:::session
  session --> r7["<b>GET</b> /api/artist/{library}/{id}<br/>La fiche d'un artiste"]:::session
  session --> r8["<b>GET</b> /api/person<br/>Ce qu'une personne a réalisé ou joué"]:::session
  D --> media["Session ou jeton de média"]:::media
  media --> r9["<b>GET</b> /img/artist/{library}/{id}<br/>La photo d'un artiste"]:::media
  media --> r10["<b>GET</b> /img/wanted/{library}/{id}/{key}<br/>La pochette d'un album qui manque à un artiste"]:::media
  classDef domaine fill:#334155,stroke:#1e293b,color:#ffffff
  classDef public fill:#dcfce7,stroke:#16a34a,color:#14532d
  classDef session fill:#dbeafe,stroke:#2563eb,color:#1e3a8a
  classDef media fill:#fef3c7,stroke:#d97706,color:#78350f
  classDef admin fill:#fee2e2,stroke:#dc2626,color:#7f1d1d
```

## Catalogue : corrections

```mermaid
%%{init: {"flowchart": {"wrappingWidth": 460}}}%%
flowchart LR
  D["Catalogue : corrections"]:::domaine
  D --> admin["Administrateur"]:::admin
  admin --> r1["<b>POST</b> /api/artist/{library}/{id}/edit<br/>Corriger la fiche d'un artiste"]:::admin
  admin --> r2["<b>POST</b> /api/artist/{library}/{id}/links<br/>Ajouter un lien à la fiche d'un artiste"]:::admin
  admin --> r3["<b>POST</b> /api/artist/{library}/{id}/links/remove<br/>Retirer un lien de la fiche d'un artiste"]:::admin
  admin --> r4["<b>POST</b> /api/artist/{library}/{id}/photo<br/>Envoyer la photo d'un artiste"]:::admin
  admin --> r5["<b>POST</b> /api/artist/{library}/{id}/photo/crop<br/>Recadrer la photo d'un artiste"]:::admin
  admin --> r6["<b>POST</b> /api/item/{id}/edit<br/>Corriger un album"]:::admin
  admin --> r7["<b>POST</b> /api/item/{id}/poster<br/>Changer l'affiche d'un film ou d'une série, ou la pochette d'un album"]:::admin
  admin --> r8["<b>POST</b> /api/person/{ident}/sheet<br/>Corriger la fiche d'une personne"]:::admin
  admin --> r9["<b>POST</b> /api/person/{ident}/photo<br/>Envoyer la photo d'une personne"]:::admin
  admin --> r10["<b>POST</b> /api/person/{ident}/photo/crop<br/>Recadrer la photo d'une personne"]:::admin
  admin --> r11["<b>POST</b> /api/person/{ident}/photo/remove<br/>Retirer la photo envoyée d'une personne"]:::admin
  classDef domaine fill:#334155,stroke:#1e293b,color:#ffffff
  classDef public fill:#dcfce7,stroke:#16a34a,color:#14532d
  classDef session fill:#dbeafe,stroke:#2563eb,color:#1e3a8a
  classDef media fill:#fef3c7,stroke:#d97706,color:#78350f
  classDef admin fill:#fee2e2,stroke:#dc2626,color:#7f1d1d
```

## Catalogue : sagas

```mermaid
%%{init: {"flowchart": {"wrappingWidth": 460}}}%%
flowchart LR
  D["Catalogue : sagas"]:::domaine
  D --> admin["Administrateur"]:::admin
  admin --> r1["<b>GET</b> /api/sagas<br/>Les sagas composées à la main"]:::admin
  admin --> r2["<b>POST</b> /api/sagas<br/>Remplacer toutes les sagas"]:::admin
  admin --> r3["<b>GET</b> /api/sagas/films<br/>Les films de la médiathèque qu'une saga peut recevoir"]:::admin
  admin --> r4["<b>POST</b> /api/sagas/add<br/>Ajouter des films à une saga, créée au besoin"]:::admin
  admin --> r5["<b>POST</b> /api/sagas/ignore<br/>Cacher un film des manquants, ou le montrer de nouveau"]:::admin
  classDef domaine fill:#334155,stroke:#1e293b,color:#ffffff
  classDef public fill:#dcfce7,stroke:#16a34a,color:#14532d
  classDef session fill:#dbeafe,stroke:#2563eb,color:#1e3a8a
  classDef media fill:#fef3c7,stroke:#d97706,color:#78350f
  classDef admin fill:#fee2e2,stroke:#dc2626,color:#7f1d1d
```

## Enrichissement

```mermaid
%%{init: {"flowchart": {"wrappingWidth": 460}}}%%
flowchart LR
  D["Enrichissement"]:::domaine
  D --> admin["Administrateur"]:::admin
  admin --> r1["<b>POST</b> /api/enrich<br/>Enrichir une bibliothèque depuis TMDB ou MusicBrainz"]:::admin
  admin --> r2["<b>POST</b> /api/enrich/person<br/>Chercher la fiche et les films d'une personne"]:::admin
  admin --> r3["<b>POST</b> /api/enrich/people<br/>Chercher les films des réalisateurs et acteurs de la médiathèque"]:::admin
  admin --> r4["<b>GET</b> /api/item/{id}/tmdb<br/>Chercher la fiche TMDB d'une série"]:::admin
  admin --> r5["<b>POST</b> /api/item/{id}/tmdb<br/>Choisir la fiche TMDB d'une série"]:::admin
  admin --> r6["<b>GET</b> /api/artist/{library}/{id}/musicbrainz<br/>Chercher la fiche MusicBrainz d'un artiste"]:::admin
  admin --> r7["<b>POST</b> /api/artist/{library}/{id}/musicbrainz<br/>Choisir la fiche MusicBrainz d'un artiste"]:::admin
  classDef domaine fill:#334155,stroke:#1e293b,color:#ffffff
  classDef public fill:#dcfce7,stroke:#16a34a,color:#14532d
  classDef session fill:#dbeafe,stroke:#2563eb,color:#1e3a8a
  classDef media fill:#fef3c7,stroke:#d97706,color:#78350f
  classDef admin fill:#fee2e2,stroke:#dc2626,color:#7f1d1d
```

## Lecture et activité

```mermaid
%%{init: {"flowchart": {"wrappingWidth": 460}}}%%
flowchart LR
  D["Lecture et activité"]:::domaine
  D --> session["Session"]:::session
  session --> r1["<b>POST</b> /api/play/{id}<br/>Le plan de lecture d'une vidéo pour ce lecteur"]:::session
  session --> r2["<b>GET</b> /api/play/{id}/start<br/>D'où part vraiment un flux remux"]:::session
  session --> r3["<b>POST</b> /api/play/{id}/vlc<br/>L'adresse d'une vidéo pour VLC, avec un jeton de ce seul fichier"]:::session
  session --> r4["<b>POST</b> /api/progress<br/>Enregistrer où en est le compte dans un fichier"]:::session
  session --> r5["<b>GET</b> /api/downloads<br/>Où en sont ses téléchargements suivis"]:::session
  session --> r6["<b>GET</b> /api/state<br/>L'état du serveur, les bibliothèques visibles et les droits du compte"]:::session
  D --> media["Session ou jeton de média"]:::media
  media --> r7["<b>GET</b> /media/{id}/file<br/>Le fichier tel quel"]:::media
  media --> r8["<b>GET</b> /media/{id}/stream<br/>La vidéo convertie à la volée, en MP4 fragmenté"]:::media
  media --> r9["<b>GET</b> /api/subs/{id}/{track}<br/>Un sous-titre, en WebVTT ou en PGS"]:::media
  D --> admin["Administrateur"]:::admin
  admin --> r10["<b>GET</b> /api/activity<br/>Ce que fait le serveur en ce moment, et les dernières décisions de lecture"]:::admin
  classDef domaine fill:#334155,stroke:#1e293b,color:#ffffff
  classDef public fill:#dcfce7,stroke:#16a34a,color:#14532d
  classDef session fill:#dbeafe,stroke:#2563eb,color:#1e3a8a
  classDef media fill:#fef3c7,stroke:#d97706,color:#78350f
  classDef admin fill:#fee2e2,stroke:#dc2626,color:#7f1d1d
```

## Progression

```mermaid
%%{init: {"flowchart": {"wrappingWidth": 460}}}%%
flowchart LR
  D["Progression"]:::domaine
  D --> session["Session"]:::session
  session --> r1["<b>POST</b> /api/entry/{id}/seen<br/>Marquer un fichier vu ou pas vu"]:::session
  session --> r2["<b>POST</b> /api/item/{id}/seen<br/>Marquer tout un élément, ou une saison, vu ou pas vu"]:::session
  session --> r3["<b>POST</b> /api/item/{id}/dismiss<br/>Retirer un élément de « Reprendre »"]:::session
  session --> r4["<b>POST</b> /api/item/{id}/rating<br/>Donner son avis sur un film ou une série, ou l'effacer"]:::session
  classDef domaine fill:#334155,stroke:#1e293b,color:#ffffff
  classDef public fill:#dcfce7,stroke:#16a34a,color:#14532d
  classDef session fill:#dbeafe,stroke:#2563eb,color:#1e3a8a
  classDef media fill:#fef3c7,stroke:#d97706,color:#78350f
  classDef admin fill:#fee2e2,stroke:#dc2626,color:#7f1d1d
```

## Playlists

```mermaid
%%{init: {"flowchart": {"wrappingWidth": 460}}}%%
flowchart LR
  D["Playlists"]:::domaine
  D --> session["Session"]:::session
  session --> r1["<b>GET</b> /api/playlists<br/>Ses playlists"]:::session
  session --> r2["<b>POST</b> /api/playlists<br/>Créer une playlist"]:::session
  session --> r3["<b>GET</b> /api/playlist/{id}<br/>Une playlist et ses pistes"]:::session
  session --> r4["<b>POST</b> /api/playlist/{id}/add<br/>Ajouter des pistes"]:::session
  session --> r5["<b>POST</b> /api/playlist/{id}/remove<br/>Retirer une piste"]:::session
  session --> r6["<b>POST</b> /api/playlist/{id}/move<br/>Déplacer une piste"]:::session
  session --> r7["<b>POST</b> /api/playlist/{id}/rename<br/>Renommer une playlist"]:::session
  session --> r8["<b>POST</b> /api/playlist/{id}/delete<br/>Supprimer une playlist"]:::session
  classDef domaine fill:#334155,stroke:#1e293b,color:#ffffff
  classDef public fill:#dcfce7,stroke:#16a34a,color:#14532d
  classDef session fill:#dbeafe,stroke:#2563eb,color:#1e3a8a
  classDef media fill:#fef3c7,stroke:#d97706,color:#78350f
  classDef admin fill:#fee2e2,stroke:#dc2626,color:#7f1d1d
```

## Livres

```mermaid
%%{init: {"flowchart": {"wrappingWidth": 460}}}%%
flowchart LR
  D["Livres"]:::domaine
  D --> session["Session"]:::session
  session --> r1["<b>GET</b> /api/book/{id}<br/>De quoi lire un livre : pages, ou chapitres et sommaire"]:::session
  D --> media["Session ou jeton de média"]:::media
  media --> r2["<b>GET</b> /book/{id}/page/{number}<br/>Une page d'un cbz, numérotée à partir de 0"]:::media
  media --> r3["<b>GET</b> /book/{id}/epub/{member}<br/>Un fichier d'un epub"]:::media
  classDef domaine fill:#334155,stroke:#1e293b,color:#ffffff
  classDef public fill:#dcfce7,stroke:#16a34a,color:#14532d
  classDef session fill:#dbeafe,stroke:#2563eb,color:#1e3a8a
  classDef media fill:#fef3c7,stroke:#d97706,color:#78350f
  classDef admin fill:#fee2e2,stroke:#dc2626,color:#7f1d1d
```

## Images

```mermaid
%%{init: {"flowchart": {"wrappingWidth": 460}}}%%
flowchart LR
  D["Images"]:::domaine
  D --> media["Session ou jeton de média"]:::media
  media --> r1["<b>GET</b> /img/{kind}/{id}<br/>L'image d'un élément ou d'un fichier"]:::media
  media --> r2["<b>GET</b> /img/film/{id}<br/>L'affiche d'un film que la médiathèque n'a pas"]:::media
  media --> r3["<b>GET</b> /img/person/{rest}<br/>La photo d'une personne, par son identifiant TMDB"]:::media
  classDef domaine fill:#334155,stroke:#1e293b,color:#ffffff
  classDef public fill:#dcfce7,stroke:#16a34a,color:#14532d
  classDef session fill:#dbeafe,stroke:#2563eb,color:#1e3a8a
  classDef media fill:#fef3c7,stroke:#d97706,color:#78350f
  classDef admin fill:#fee2e2,stroke:#dc2626,color:#7f1d1d
```

## Demandes

```mermaid
%%{init: {"flowchart": {"wrappingWidth": 460}}}%%
flowchart LR
  D["Demandes"]:::domaine
  D --> session["Session"]:::session
  session --> r1["<b>GET</b> /api/requests<br/>Les demandes"]:::session
  session --> r2["<b>POST</b> /api/requests<br/>Demander un film, une série ou un artiste"]:::session
  session --> r3["<b>GET</b> /api/requests/search<br/>Chercher dans TMDB un titre à demander"]:::session
  session --> r4["<b>GET</b> /api/requests/artists<br/>Chercher dans MusicBrainz un artiste à demander"]:::session
  session --> r5["<b>POST</b> /api/requests/{id}/delete<br/>Retirer sa demande ; pour l'administrateur, la supprimer entière"]:::session
  session --> r6["<b>POST</b> /api/requests/{id}/ack<br/>Dire qu'on a vu sa demande arriver"]:::session
  D --> media["Session ou jeton de média"]:::media
  media --> r7["<b>GET</b> /img/request/{id}<br/>L'affiche d'une demande"]:::media
  D --> admin["Administrateur"]:::admin
  admin --> r8["<b>POST</b> /api/requests/{id}/status<br/>Donner un état à une demande"]:::admin
  classDef domaine fill:#334155,stroke:#1e293b,color:#ffffff
  classDef public fill:#dcfce7,stroke:#16a34a,color:#14532d
  classDef session fill:#dbeafe,stroke:#2563eb,color:#1e3a8a
  classDef media fill:#fef3c7,stroke:#d97706,color:#78350f
  classDef admin fill:#fee2e2,stroke:#dc2626,color:#7f1d1d
```

## Suggestions

```mermaid
%%{init: {"flowchart": {"wrappingWidth": 460}}}%%
flowchart LR
  D["Suggestions"]:::domaine
  D --> session["Session"]:::session
  session --> r1["<b>GET</b> /api/suggestions<br/>Les suggestions et les signalements"]:::session
  session --> r2["<b>POST</b> /api/suggestions<br/>Proposer une amélioration ou signaler un titre"]:::session
  session --> r3["<b>POST</b> /api/suggestions/{id}/delete<br/>Supprimer une suggestion"]:::session
  D --> admin["Administrateur"]:::admin
  admin --> r4["<b>POST</b> /api/suggestions/{id}/status<br/>Donner un état et une réponse à une suggestion"]:::admin
  classDef domaine fill:#334155,stroke:#1e293b,color:#ffffff
  classDef public fill:#dcfce7,stroke:#16a34a,color:#14532d
  classDef session fill:#dbeafe,stroke:#2563eb,color:#1e3a8a
  classDef media fill:#fef3c7,stroke:#d97706,color:#78350f
  classDef admin fill:#fee2e2,stroke:#dc2626,color:#7f1d1d
```

## Boîte de réception

```mermaid
%%{init: {"flowchart": {"wrappingWidth": 460}}}%%
flowchart LR
  D["Boîte de réception"]:::domaine
  D --> session["Session"]:::session
  session --> r1["<b>POST</b> /api/inbox<br/>Envoyer un fichier"]:::session
  session --> r2["<b>GET</b> /api/inbox<br/>Les fichiers envoyés"]:::session
  session --> r3["<b>DELETE</b> /api/inbox/{account}/{name}<br/>Supprimer un fichier envoyé"]:::session
  D --> admin["Administrateur"]:::admin
  admin --> r4["<b>GET</b> /api/inbox/{account}/{name}<br/>Télécharger un fichier envoyé"]:::admin
  classDef domaine fill:#334155,stroke:#1e293b,color:#ffffff
  classDef public fill:#dcfce7,stroke:#16a34a,color:#14532d
  classDef session fill:#dbeafe,stroke:#2563eb,color:#1e3a8a
  classDef media fill:#fef3c7,stroke:#d97706,color:#78350f
  classDef admin fill:#fee2e2,stroke:#dc2626,color:#7f1d1d
```

## Tâches et bot Discord

```mermaid
%%{init: {"flowchart": {"wrappingWidth": 460}}}%%
flowchart LR
  D["Tâches et bot Discord"]:::domaine
  D --> session["Session"]:::session
  session --> r1["<b>GET</b> /api/jobs<br/>Les dernières tâches de fond"]:::session
  session --> r2["<b>POST</b> /api/discord/play/{what}/{id}<br/>Ajouter un morceau ou un album à la file du bot"]:::session
  session --> r3["<b>GET</b> /api/discord/status<br/>Ce que joue le bot"]:::session
  session --> r4["<b>POST</b> /api/discord/{action}<br/>Piloter le bot"]:::session
  D --> admin["Administrateur"]:::admin
  admin --> r5["<b>POST</b> /api/scan<br/>Scanner une bibliothèque, ou toutes"]:::admin
  admin --> r6["<b>POST</b> /api/library/{id}/label<br/>Changer le nom affiché d'une bibliothèque"]:::admin
  admin --> r7["<b>POST</b> /api/images/refresh<br/>Oublier les images réduites d'une bibliothèque"]:::admin
  admin --> r8["<b>POST</b> /api/cleanup<br/>Compter ou supprimer les fichiers parasites de la médiathèque"]:::admin
  classDef domaine fill:#334155,stroke:#1e293b,color:#ffffff
  classDef public fill:#dcfce7,stroke:#16a34a,color:#14532d
  classDef session fill:#dbeafe,stroke:#2563eb,color:#1e3a8a
  classDef media fill:#fef3c7,stroke:#d97706,color:#78350f
  classDef admin fill:#fee2e2,stroke:#dc2626,color:#7f1d1d
```

## Sauvegarde

```mermaid
%%{init: {"flowchart": {"wrappingWidth": 460}}}%%
flowchart LR
  D["Sauvegarde"]:::domaine
  D --> admin["Administrateur"]:::admin
  admin --> r1["<b>GET</b> /api/backup<br/>Télécharger une sauvegarde des données du serveur"]:::admin
  classDef domaine fill:#334155,stroke:#1e293b,color:#ffffff
  classDef public fill:#dcfce7,stroke:#16a34a,color:#14532d
  classDef session fill:#dbeafe,stroke:#2563eb,color:#1e3a8a
  classDef media fill:#fef3c7,stroke:#d97706,color:#78350f
  classDef admin fill:#fee2e2,stroke:#dc2626,color:#7f1d1d
```
