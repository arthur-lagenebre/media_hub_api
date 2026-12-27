# L'accès : jetons et droits

## Se connecter

```mermaid
sequenceDiagram
  participant C as Client
  participant S as Serveur
  C->>S: POST /api/token (nom, mot de passe)
  Note over S: attente qui s'allonge après 3 échecs,<br/>429 après 10 échecs en 5 minutes
  alt mot de passe correct
    S-->>C: token (session) et media_token
  else
    S-->>C: 401
  end
  C->>S: GET /api/home, Authorization: Bearer token
  S-->>C: 200
  C->>S: GET /img/item/id?token=media_token
  S-->>C: 200
```

| Jeton | Où il se présente | Ce qu'il ouvre | Durée |
| --- | --- | --- | --- |
| session | `Authorization: Bearer` | toute l'API | 180 jours |
| média | `?token=` | `/media/`, `/img/`, `/book/`, `/api/subs/` | sans échéance |
| VLC | `?token=` | la lecture d'un seul fichier, sans téléchargement | 24 heures |

Les jetons sont signés, jamais gardés. Un nouveau mot de passe, ou « déconnecter ses autres appareils », change `token_version`, ce qui périme tous ceux du compte.

## Ce que traverse une requête

```mermaid
%%{init: {"flowchart": {"wrappingWidth": 460}}}%%
flowchart TD
  req(["Requête"]) --> pub{"POST /api/token ?"}
  pub -- "oui" --> ok
  pub -- "non" --> open{"Le serveur a-t-il<br/>un compte ?"}
  open -- "non : serveur ouvert,<br/>tous administrateurs" --> known
  open -- "oui" --> bearer{"Jeton de session<br/>valide ?"}
  bearer -- "oui" --> known
  bearer -- "non" --> file{"Adresse de fichier et jeton<br/>de média ou VLC valide ?"}
  file -- "non" --> e401["401"]
  file -- "oui" --> known{"Route connue ?"}
  known -- "non" --> e404["404"]
  known -- "oui" --> admin{"Réservée à<br/>l'administrateur ?"}
  admin -- "oui, et le compte ne l'est pas" --> e403["403"]
  admin -- "non, ou il l'est" --> rights{"Droits du compte<br/>suffisants ?"}
  rights -- "non" --> e403
  rights -- "oui" --> ok(["La route répond"])
  classDef refus fill:#fee2e2,stroke:#dc2626,color:#7f1d1d
  class e401,e403,e404 refus
```

Ce schéma donne la logique, pas l'ordre du code : le routage passe en premier, et c'est la route trouvée, ou celle des chemins inconnus, qui vérifie la session.

## Les droits

```mermaid
%%{init: {"flowchart": {"wrappingWidth": 460}}}%%
flowchart LR
  admin["Administrateur"] --> tout["Tous les droits"]
  compte["Compte"] --> lib["Par bibliothèque<br/>table rights"]
  compte --> global["Globaux<br/>table users"]
  lib --> view["view<br/>voir la bibliothèque"]
  view --> play["play<br/>lire en ligne"]
  view --> download["download<br/>télécharger"]
  global --> remote["remote_download<br/>télécharger hors du réseau local"]
  global --> upload["can_upload<br/>envoyer dans la boîte de réception"]
  global --> request["can_request<br/>faire une demande"]
  global --> discord["can_discord<br/>piloter le bot"]
  download -. "hors du réseau local,<br/>exige aussi" .-> remote
```

- `play` et `download` ne valent rien sans `view`.
- Tout est donné par défaut, sauf `can_upload`.
- Une liste ne montre que les bibliothèques visibles ; une fiche ou un fichier d'une autre répond 403.
- Sans compte, personne n'envoie dans la boîte de réception.
