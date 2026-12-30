# media_hub_api

[![Tests](https://github.com/arthur-lagenebre/media_hub_api/actions/workflows/tests.yml/badge.svg?branch=main)](https://github.com/arthur-lagenebre/media_hub_api/actions/workflows/tests.yml)
![Nombre de tests](https://github.com/arthur-lagenebre/media_hub_api/blob/badges/tests.svg?raw=true)
![Version de l'API](https://github.com/arthur-lagenebre/media_hub_api/blob/badges/api.svg?raw=true)
![Version de media_hub reprise](https://github.com/arthur-lagenebre/media_hub_api/blob/badges/version.svg?raw=true)

L'API de `media_hub` en C# / .NET 10. Elle remplace le hub Python avec le même contrat (`docs/api.md` de media_hub), la même base `hub.db`, les mêmes jetons et les mêmes mots de passe : un client de l'API n'a rien à changer, sauf dans de rares cas (voir les [écarts connus](docs/PORTAGE.md#écarts-connus)). Elle ne sert pas l'interface web. Elle crée et migre la base, scanne, enrichit et répond seule à toutes les routes de l'API ; il n'y a plus de relais. L'état du portage est dans [docs/PORTAGE.md](docs/PORTAGE.md).

```text
clients de l'API ──> media_hub_api (C#, 8080) ──> hub.db, HUB_DATA, bibliothèques
                                              └─> music-bot (Discord), TMDB, MusicBrainz, Wikipédia
```

Des schémas, dans `docs/schemas/` (Mermaid, affichés par GitHub) :

- [architecture.md](docs/schemas/architecture.md) : le serveur, ce qui l'entoure, son démarrage
- [base-de-donnees.md](docs/schemas/base-de-donnees.md) : les tables, leurs liens, les clés de `kv`
- [api.md](docs/schemas/api.md) : toutes les routes, par domaine et par droit d'accès
- [acces.md](docs/schemas/acces.md) : les jetons et les droits
- [lecture.md](docs/schemas/lecture.md) : la lecture d'une vidéo et le choix du mode
- [taches.md](docs/schemas/taches.md) : la file des tâches et le scan

## Lancer

`media_workshop` doit être voisin de ce dépôt (ou désigné par `-p:MediaWorkshopRoot=…/`).

```bash
HUB_SRV=/medias HUB_DATA=/donnees HUB_PASSWORD='mot de passe du premier compte' dotnet run --project src -c Release
```

Les variables sont celles de media_hub, avec les mêmes défauts, sauf `HUB_REPO` ; `HUB_BIND` accepte moins de valeurs (voir les [écarts connus](docs/PORTAGE.md#écarts-connus)) :

| Variable | Rôle | Défaut |
| --- | --- | --- |
| `HUB_SRV` | la racine des bibliothèques, où les dossiers connus (`Films`, `Series`, `Musique`, `Livres`…) sont reconnus | `/srv` |
| `HUB_LIBRARIES` | un fichier JSON `[{"id","label","kind","path"}]` qui décrit d'autres dossiers ; `kind` : `movies`, `shows`, `music`, `books` | les dossiers connus sous `HUB_SRV` |
| `HUB_DATA` | la base `hub.db`, les caches et les images | `./data` |
| `HUB_BIND`, `HUB_PORT` | l'adresse d'écoute (une adresse IP ou `localhost`, pas un autre nom) et le port | `127.0.0.1`, `8080` |
| `HUB_PASSWORD`, `HUB_ADMIN` | le mot de passe et le nom du premier compte, administrateur, créé si la base n'a aucun compte | aucun (serveur ouvert), `admin` |
| `HUB_FFMPEG` | ffmpeg et ffprobe : le dossier, ou l'un des deux fichiers | le `PATH`, puis `HUB_DATA/bin` |
| `HUB_MAX_STREAMS` | le nombre de conversions simultanées | `2` |
| `HUB_AUTOSCAN_HOURS` | le rescan de toutes les bibliothèques, toutes les N heures ; `0` : jamais | `0` |
| `HUB_INBOX` | le dossier de la boîte de réception | `HUB_DATA/inbox` |
| `HUB_INBOX_KEEP_FREE` | la place à garder libre sur le volume de la boîte, en Mo | `10240` |
| `HUB_INBOX_MAX_UPLOADS` | les envois simultanés dans la boîte | `2` |
| `HUB_REQUEST_MAX` | les demandes en attente d'un compte ; l'administrateur n'a pas de plafond | `20` |
| `TMDB_KEY` | la clé TMDB ; elle l'emporte sur celle de `HUB_REPO` | aucune |
| `HUB_REPO` | le dossier `media_library`, dont le `.env` (ou celui du dossier parent) contient `TMDB_KEY` | aucun : rien n'est cherché |
| `HUB_DISCORD_URL`, `HUB_DISCORD_TOKEN` | l'adresse et le jeton du bot Discord ; sans l'un des deux, l'intégration est éteinte | aucun |

L'image Docker fixe `HUB_DATA=/data` et `HUB_BIND=0.0.0.0`. `deploy/docker-compose.extrait.yml` ne transmet ni `HUB_INBOX` ni `HUB_REQUEST_MAX` : les écrire dans le `.env` ne suffit pas, il faut les ajouter sous `environment` (et monter le volume de la boîte s'il est à part).

`HUB_LEGACY_URL` n'existe plus : elle est ignorée.

`HUB_WEB_FAKE` ne sert qu'aux bancs d'essai et ne vaut que sur la boucle locale (`http://127.0.0.1:…`). Elle envoie chaque appel à TMDB, MusicBrainz ou Wikipédia vers un faux service local (`/<hôte>/<chemin>`), jamais vers le vrai.

Le serveur ne livre pas l'interface web : elle est dans media_hub (`hub/web/`). Il n'a pas non plus de page de connexion ni de cookie de session : un client échange un nom et un mot de passe contre deux jetons par `POST /api/token`, puis présente le jeton de session dans `Authorization: Bearer …`, ou le jeton de média dans `?token=` pour les images et les fichiers. Sans session, toute adresse répond 401, sauf `/api/token` ; avec une session, une adresse inconnue répond 404. Le serveur n'envoie pas d'en-têtes CORS : une interface web servie à une autre adresse ne peut pas lire l'API depuis un navigateur sans un proxy qui les réunit.

### Description OpenAPI

`GET /api/openapi.json` décrit toute l'API en OpenAPI 3.1 : paramètres, corps, réponses, refus et droits de chaque route. Le document est tiré du code et demande une session, comme le reste ; il n'y a pas de page pour l'explorer. Pour le donner à un générateur de client ou à un lecteur OpenAPI, l'enregistrer d'abord :

```bash
jeton=$(curl -s http://127.0.0.1:8080/api/token -d '{"user":"admin","password":"…"}' | python -c 'import json,sys; print(json.load(sys.stdin)["token"])')
curl -s -H "Authorization: Bearer $jeton" http://127.0.0.1:8080/api/openapi.json -o openapi.json
```

Le document dit la forme normale des corps ; le serveur en accepte de plus libres (`"season": "1"` pour `1`), comme le hub Python. `docs/api.md` de media_hub reste la référence du comportement.

### Ligne de commande

`user`, `backup`, `restore` et `recommend` sont les commandes de `python -m hub`, avec les mêmes textes et les mêmes codes de sortie, à quelques messages d'erreur près (voir les [écarts connus](docs/PORTAGE.md#écarts-connus)). `scan --dry-run` n'existe qu'ici.

`media-hub-api` est l'exécutable compilé, dans `src/bin/Release/net10.0/`. Lui donner les mêmes variables `HUB_*` qu'au serveur, surtout `HUB_DATA` : sans elle, il travaille dans `./data`, et `user` y crée une base neuve.

```bash
media-hub-api user list
media-hub-api user add <nom> [--admin]          # le mot de passe est demandé deux fois ; depuis un tube, une ligne par saisie
media-hub-api user passwd <nom>
media-hub-api user rm <nom>
media-hub-api user rights <nom> [--set <bibliothèque>=all|play|view|none ...]
media-hub-api backup [archive.zip]              # serveur allumé ou non
media-hub-api restore <archive.zip> [--replace] # serveur arrêté
media-hub-api recommend <nom> [--limit N] [--day AAAA-MM-JJ]
media-hub-api scan --dry-run [--fresh] [--library <id>]   # ce qu'écrirait un scan ; la base doit exister, elle est ouverte en lecture seule
```

### Conteneur

```bash
# depuis ce dépôt, media_workshop à côté
docker buildx build -f deploy/Dockerfile --build-context media_workshop=../media_workshop -t media_hub_api:local --load .
docker run --rm -e HUB_PASSWORD=… -v <données>:/data -v <Films>:/srv/Films:ro -p 127.0.0.1:8080:8080 media_hub_api:local
docker run --rm -i -v <données>:/data --entrypoint dotnet media_hub_api:local /app/media-hub-api.dll user list
```

Sans `HUB_PASSWORD`, le conteneur refuse de démarrer tant que `/data` n'a pas de base avec au moins un compte : il écoute tout le réseau. `deploy/docker-compose.extrait.yml` décrit le service qui remplace celui de media_hub.

### Porter l'image sur le NAS

**Remplacer media_hub par cette image retire l'interface web** : l'adresse du serveur ne montre plus qu'une erreur 401, au navigateur comme à la télé, et celle de media_hub ne peut pas être remise devant ce serveur, qui n'a plus ni `/login` ni cookie. Seuls les clients de l'API continuent de marcher.

L'image n'est publiée sur aucun registre : elle se charge à la main sur le NAS. Une étiquette par image permet de revenir en arrière.

Sans Docker sur le poste, le workflow « Image » de GitHub Actions la construit, l'essaie et la donne en `.tar` avec sa somme, sous l'étiquette `<version>-<commit>`. Le fichier n'est gardé qu'un jour :

```bash
gh workflow run image.yml --ref main
gh run watch                                      # choisir l'exécution « Image »
gh run download <numéro de l'exécution> -D ..     # à côté du dépôt, pas dedans
```

Avec Docker :

```bash
# ici (Git Bash), après la construction ; environ 270 Mo
docker tag media_hub_api:local media_hub_api:0.59.2
docker save media_hub_api:0.59.2 -o ../media_hub_api-0.59.2.tar   # à côté du dépôt, pas dedans
sha256sum ../media_hub_api-0.59.2.tar
# sur le NAS, une fois le fichier copié : la somme doit être la même
sha256sum media_hub_api-0.59.2.tar
sudo docker load -i media_hub_api-0.59.2.tar
```

Dans le YAML de l'application, remplacer le bloc du service `media_hub` par celui de `deploy/docker-compose.extrait.yml`, avec `image: media_hub_api:0.59.2`. Reporter dans le nouveau bloc ce qui avait été adapté sur place : `HUB_INBOX` et son volume (sans eux, les envois vont dans `/data/inbox`), les `:ro` retirés, les valeurs écrites à la main.

- Mettre à jour : charger la nouvelle image sous une nouvelle étiquette, changer l'étiquette dans le YAML, enregistrer. Revenir en arrière : remettre l'ancienne.
- Ne pas utiliser « Pull images » : TrueNAS cherche alors l'image sur Docker Hub malgré `pull_policy: never`, et échoue. L'application en place continue de tourner.
- Supprimer l'application en cochant la suppression des images efface aussi celle-ci : garder le `.tar`. Les données de `media_hub-data` restent.

### Essayer à côté de media_hub

`deploy/docker-compose.a-cote.yml` lance l'API dans une application TrueNAS à part : media_hub et son interface ne changent pas. Elle répond sur le port 8081 du réseau local seulement, sans tailscale, et travaille sur une copie de la base : ce qui est écrit d'un côté (progression, avis, comptes) n'arrive jamais de l'autre.

Une fois l'image chargée, dans le shell du NAS (`APPS` : le dossier qui contient `media_hub-data` ; `1000:1000` : le compte du conteneur) :

```bash
APPS=/mnt/tank/apps/media; IMAGE=media_hub_api:<étiquette>
sudo docker exec media-hub python -m hub backup /data/pour-api.zip
sudo mkdir "$APPS/media_hub_api-data" && sudo chown 1000:1000 "$APPS/media_hub_api-data"
sudo docker run --rm --user 1000:1000 -v "$APPS/media_hub_api-data:/data" -v "$APPS/media_hub-data/pour-api.zip:/pour-api.zip:ro" "$IMAGE" dotnet /app/media-hub-api.dll restore /pour-api.zip
sudo rm "$APPS/media_hub-data/pour-api.zip"       # elle contient les comptes
```

Créer ensuite l'application avec ce YAML, puis vérifier avec un compte de media_hub : `POST http://<nas>:8081/api/token` rend deux jetons. Pour tout retirer : supprimer l'application, puis le dossier `media_hub_api-data`.

### Essai local

Sous Windows (PowerShell), sur la médiathèque factice des tests de media_hub, jamais sur la vraie (ffmpeg dans le `PATH`) :

```powershell
# depuis ce dépôt ; $essai doit être neuf (le supprimer pour recommencer)
$essai = "$env:TEMP\media_hub_essai"
python -c "import sys; from pathlib import Path; sys.path.insert(0, r'C:\Projets\media_hub'); from tests import fixtures; fixtures.build_library(Path(sys.argv[1]))" "$essai\srv"
$env:HUB_SRV = "$essai\srv"; $env:HUB_DATA = "$essai\data"; $env:HUB_PASSWORD = "mot de passe essai"; $env:HUB_PORT = "8080"
dotnet build src -c Release
$api = Start-Process src\bin\Release\net10.0\media-hub-api.exe -PassThru
# pas d'interface à ouvrir : se connecter à l'API, puis lire l'état du serveur
$jeton = (Invoke-RestMethod http://127.0.0.1:8080/api/token -Method Post -ContentType "application/json" -Body '{"user":"admin","password":"mot de passe essai"}').token
Invoke-RestMethod http://127.0.0.1:8080/api/state -Headers @{ Authorization = "Bearer $jeton" }
# pour arrêter :
Stop-Process -Id $api.Id
```

Le serveur doit tourner sur la même machine que `hub.db` : le mode WAL de SQLite ne marche pas à travers un partage réseau. Un deuxième serveur sur les mêmes données est signalé au démarrage (verrou de `HUB_DATA`).

## Vérifier

```bash
dotnet test
dotnet build src -c Release
api="src/bin/Release/net10.0/media-hub-api.exe"
for banc in parity bases jobs corrections enrich demandes boite pages commandes; do
  python parity/$banc.py --hub ../media_hub --api "$api"
done
```

Sur GitHub, chaque pull request et chaque push sur `main` lancent la compilation, les tests et le style sous Linux (`.github/workflows/tests.yml`), sans les bancs. Le secret `MEDIA_WORKSHOP_KEY` y donne la lecture de media_workshop, qui est privé : une clé de déploiement. Sur `main`, elle refait aussi les badges ci-dessus (nombre de tests, version de l'API, version de media_hub reprise) dans la branche `badges`.

Compiler le projet de l'API, pas la solution : `MediaWorkshop.Core` n'est pas dans `MediaHub.slnx` et serait sinon compilé en Debug.

Chaque banc lance le hub Python et cette API, chacun sur sa copie de la même médiathèque inventée. Il leur envoie les mêmes requêtes ou les mêmes commandes, puis compare les réponses, les tables et les fichiers. Aucun ne touche une vraie médiathèque. Aucun n'est fait pour appeler le vrai TMDB ni le vrai MusicBrainz (sauf `musicbrainz_reel.py` et `tmdb_reel.py`, à lancer exprès). Dans `enrich.py`, `demandes.py` et `restes.py`, les deux serveurs parlent à un faux service local (`parity/fakeweb.py`, et `HUB_WEB_FAKE` pour le C#), et un proxy fermé bloque toute autre sortie. Les autres bancs du tableau n'ont pas ce proxy : ils vident `TMDB_KEY` et ne demandent rien au web. Comme le hub Python lirait sinon la clé du `.env` de media_library, qu'il trouve seul, `jobs.keyless` lui donne en `HUB_REPO` une copie de `libraries` sans `.env`.

| Banc | Ce qu'il compare |
| --- | --- |
| `parity.py` | 2 057 requêtes sur toute l'API et dix tables, puis le scan à blanc sur une troisième copie ; une réponse signée par le hub Python côté C# compte comme un écart |
| `bases.py` | la création de `hub.db`, sa migration depuis d'anciennes versions, un numéro de version mal écrit, une migration qui échoue |
| `jobs.py` | les tâches : premier scan, analyse des vidéos, rescan, nettoyage, images, bot Discord |
| `corrections.py` | les corrections d'artistes, d'albums et de personnes, les liens, les photos |
| `enrich.py` | l'enrichissement TMDB, MusicBrainz et Wikipédia, sur des réponses enregistrées |
| `demandes.py` | les demandes de films, de séries et d'artistes, et leurs recherches |
| `boite.py` | la boîte de réception : envois, listes, téléchargements, suppressions, migration des dossiers |
| `pages.py` | les chemins inconnus, l'état, l'activité, la sauvegarde |
| `commandes.py` | la ligne de commande |

`parity.py` et `pages.py` attendent les écarts voulus de la session (ni `/login` ni cookie, 401 au lieu d'une redirection) : `voulus.py` dit ce que le C# doit alors répondre.

`restes.py` se lance à part, avec les mêmes `--hub` et `--api` : bot Discord éteint ou injoignable, serveur sans clé TMDB, pannes réseau, limites de cadence, verrou de `HUB_DATA`, rescan périodique. On peut ne lancer que certaines parties, nommées dans son en-tête. Il signale 9 écarts connus, sur les `Content-Length` mal formés.

Deux autres essais se lancent à part, avec les mêmes `--hub` et `--api` : `clavier_windows.py` tape les mots de passe de `user add` et `user passwd` dans une vraie console Windows, `clavier_linux.py` dans un pseudo-terminal Linux (son en-tête donne l'image et la commande Docker). Ils signalent les différences connues sans échouer.

Pour les envois refusés de la boîte de réception, sous Windows ou Linux : `charge.py` vérifie qu'aucune réponse ne se perd quand ils arrivent en nombre, `refus.py` montre quand la réponse arrive et comment la connexion se coupe.

`deploiement.py` répète le déploiement avec Docker : le compose de media_hub avec l'extrait de `deploy/`, sur une base factice ou, avec `--base`, sur la copie d'un vrai `hub.db` (ou une sauvegarde `.zip`), jamais modifiée. Son en-tête donne les images à construire.

`base_reelle.py` fait la même comparaison sans Docker, avec les mêmes `--hub` et `--api` et `--base <sauvegarde .zip>` : chaque hub restaure la copie dans un dossier temporaire, sur des bibliothèques vides que le scan ne touche pas, puis on compare ce que lit chaque compte et les tables. Il n'affiche que des nombres, des adresses et les champs qui diffèrent. Il ne couvre ni l'image, ni le compose, ni le retour au hub Python.

`tmdb_reel.py` fait appeler le vrai TMDB aux deux hubs, avec la clé du `.env` de media_library, qu'il n'affiche jamais. Il compare les séries, les sagas, les personnes, la recherche des demandes, les tables et les affiches. Il se lance à part, avec les mêmes `--hub` et `--api`, et seulement avec l'accord du propriétaire. Avec `--image`, le C# tourne dans son image Docker, comme sur le NAS.

`reprise.py` compare les points de reprise sur image clé (`/api/play/<id>/start`), instant par instant, sur quatre films ; il se lance à part, avec les mêmes `--hub` et `--api`.

Les bancs demandent Python 3.12 ou plus, `media_library` voisin de `media_hub` et ffmpeg dans le `PATH` : les fixtures de media_hub en tirent les `.flac` et les vidéos. Le Python des bancs ne doit pas voir Pillow : le hub Python s'en sert pour les images quand il le trouve, le C# toujours ffmpeg, et les octets comparés par `corrections.py`, `enrich.py` et `demandes.py` diffèrent alors. Pour un Pillow installé dans le dossier de l'utilisateur, `PYTHONNOUSERSITE=1` suffit à le cacher. Avec `PARITY_LOG=<dossier>`, `jobs.py` et les bancs qui s'en servent gardent la sortie de chaque serveur dans `<dossier>/<côté>.log`. Sous Windows, écrire la commande de l'API avec des barres obliques ; sous Linux, l'exécutable n'a pas de `.exe`.
