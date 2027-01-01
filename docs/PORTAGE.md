# Portage de l'API : 99 routes sur 99, sans relais

Depuis le lot 5, media_hub_api remplace le hub Python. Elle crée et migre `hub.db`, écrit `items` et `entries`, et répond seule à toutes les routes de l'API. Le relais (`HUB_LEGACY_URL`) est retiré. L'interface web, livrée jusque-là avec le serveur, a été retirée le 26/12/2026, puis la page de connexion et le cookie de session le 27/12/2026 (`/login`, `/api/login`, `/api/logout`) et les nouveautés (`/api/changelog`) : les essais ci-dessous qui les parcourent datent d'avant.

## Ce qui est vérifié

Le 23/12/2026, sous Windows 10, SDK .NET 10.0.405, avec les vrais paquets NuGet (Microsoft.Data.Sqlite 10.0.16, xunit.v3 4.0.3) et ffmpeg 9.1, contre le hub Python 0.59.2 :

- `dotnet build` (Release) sans avertissement ; `dotnet format style` (règles du style de media_workshop) sans écart ;
- `dotnet test` : 164 tests passés, aucun sauté (le 24/12/2026, après les corrections de la boîte de réception et de la sauvegarde) ;
- les neuf bancs de parité, sur la compilation Release, chacun sur des copies d'une médiathèque factice :

| Banc | Comparaisons | Écarts |
| --- | --- | --- |
| `parity.py` (toute l'API, C# seul, et le scan à blanc) | 2 065 requêtes et 10 tables ; 240 lignes du scan à blanc en deux passes | 0 ; 0 |
| `bases.py` (création et migrations) | 37 démarrages | 0 |
| `jobs.py` (tâches de fond) | 94 | 0 |
| `corrections.py` | 151 | 0 |
| `enrich.py` (faux TMDB, MusicBrainz, Wikipédia) | 73, et 53 appels au faux service de chaque côté | 0 |
| `demandes.py` | 99, et 26 appels au faux service de chaque côté | 0 |
| `boite.py` (boîte de réception) | 56 | 0 |
| `pages.py` (site, connexion, état, activité, sauvegarde) | 76 | 0 |
| `commandes.py` (ligne de commande) | 47 | 0 |

- rejoués le 24/12/2026 après les corrections de la boîte de réception et de la sauvegarde : mêmes comparaisons, 0 écart ; sous Linux, `boite.py`, `jobs.py` et `pages.py` aussi (0 écart) ;
- rejoués le 25/12/2026 après la correction des écarts de style (30 fichiers `.cs`), sous Windows, avec ffmpeg 9.1 portable : les neuf bancs, mêmes comparaisons, 0 écart ; `dotnet build` (Release) sans avertissement, `dotnet format style` sans écart, `dotnet test` : 164 tests passés, aucun sauté. `enrich.py` et `demandes.py` ont d'abord fini sur « py n'écoute pas » sans rien comparer : `fakeweb.py` ne trouvait pas media_library. Il le cherche maintenant comme le hub Python (`HUB_REPO`, sinon le dossier voisin) ; après cette correction, `enrich.py`, `demandes.py` (0 écart) et `restes.py` (143 comparaisons, les 9 écarts connus du `Content-Length`) rejoués ;
- rejoués le 25/12/2026, sous Windows, après l'ajout de `parity/cleanup.py` (sous Windows, les bancs laissaient leur dossier temporaire, à cause d'un `Thumbs.db` en lecture seule dans la médiathèque factice) : les huit bancs qui s'en servent (tous sauf `bases.py`), mêmes comparaisons, 0 écart ; `restes.py`, partie `montage` seule (2 comparaisons, 0 écart) ; `navigateur/reprise.py` (884 positions, 0 écart) et `navigateur/parcours.py` (21 étapes sur 21). Aucun dossier ne reste. `musicbrainz_reel.py` et `deploiement.py` ont le même changement, mais n'ont pas été rejoués ; les autres essais de `navigateur` l'ont été ensuite (voir « Dans un navigateur ») ;
- le 26/12/2026, sous Windows, avec ffmpeg 9.1 portable, après le retrait de l'interface et la correction de la ligne de commande (aide, options inconnues, `scan --dry-run` sans base) : `dotnet build` (Release) sans avertissement, `dotnet format style` sans écart, `dotnet test` : 1 314 tests passés, aucun sauté ; `commandes.py` : 65 comparaisons (18 cas de plus), 0 écart ; `parity.py` : 2 064 requêtes, 10 tables et 240 lignes du scan à blanc, 0 écart ; `jobs.py` : 94 comparaisons, 7 écarts au premier passage, 0 au second, lancé seul. Ces 7 écarts venaient du banc : il datait une progression factice en lisant l'heure séparément pour chaque côté, et la seconde avait changé entre les deux. Il la lit maintenant une seule fois ;
- rejoués le 26/12/2026 au soir, sous Windows, sur la version de 19 h 25 (qui ajoute la description de l'API, `Contract/`) : les neuf bancs, avec `pages.py` à 53 comparaisons depuis le retrait de l'interface et les nombres ci-dessus pour les autres ; 0 écart, sauf dans `boite.py`. Celui-ci a donné 0 écart à deux passages, 2 ou 3 aux quatre autres : la boîte se range par date à la seconde, et un envoi peut tomber dans deux secondes différentes d'un côté à l'autre. Contrôlé sur trois passages : chaque serveur suit l'ordre de ses propres dates, et l'écart n'apparaît que lorsqu'elles diffèrent. Le banc donne maintenant les mêmes dates aux fichiers des deux côtés avant chaque liste, et compare aussi ces dates : 0 écart à six passages de suite, et deux fautes de tri simulées (par date, par nom) sont bien signalées. `dotnet test` : 1 573 tests passés, aucun sauté ; `dotnet format style` sans écart ;
- rejoués le 27/12/2026, sous Windows, après le retrait de la page de connexion, du cookie de session et des nouveautés : les neuf bancs, 0 écart (`parity.py` à 2 057 requêtes et `pages.py` à 35 comparaisons, sans les cas du formulaire, du cookie et des nouveautés ; les autres inchangés). `voulus.py` ramène la réponse du hub Python à celle attendue du C#, si bien qu'un autre statut ou un cookie resterait un écart. `dotnet test` : 3 734 tests passés, 1 sauté (`JunkTests`, les droits d'un dossier Unix) ; `dotnet build` (Release) sans avertissement, `dotnet format style` sans écart. `deploiement.py`, adapté, n'est pas rejoué : seul son passage de connexion est essayé, sur un serveur local ;
- le 27/12/2026 à 14 h 10, sous Windows, après la reconnaissance des `.webm` : `dotnet build` (Release) sans avertissement, `dotnet test` : 3 745 tests passés, 1 sauté (`JunkTests`, les droits d'un dossier Unix) ; `pages.py` 35 comparaisons, puis `parity.py` 2 057 requêtes, 10 tables et 240 lignes de scan, 0 écart. Les sept autres bancs ne sont passés que sous Linux sur cette version ;
- le 28/12/2026, sous Windows, sur ce même code (seule la CI s'y est ajoutée), avec Python 3.14.7 et ffmpeg 8.1.2 (WinGet) : les sept bancs restants, l'un après l'autre. `bases` 37, `jobs` 94, `boite` 56, 0 écart ; `commandes` 65, l'écart connu d'argparse, que Python 3.14.7 a comme 3.14.11. `corrections` (8 écarts), `enrich` (1) et `demandes` (2) ont d'abord différé sur les octets des images : ce Python voyait Pillow 12.2, dont le hub Python se sert à la place de ffmpeg. Rejoués avec `PYTHONNOUSERSITE=1`, sans Pillow : `corrections` 151, `enrich` 73, `demandes` 99, 0 écart. Le README le dit maintenant ;
- le 28/12/2026 aussi, dans les mêmes conditions, sans Pillow : `restes.py`, 143 comparaisons ; les 9 écarts connus de `Content-Length` (`entete`), et 17 dans `sanscle`, venus du banc. Celui-ci vidait `TMDB_KEY`, mais le hub Python lisait alors la clé du `.env` de media_library, qu'il trouve seul, et le C# non (voir « Écarts connus ») : 15 appels au faux service d'un côté, aucun de l'autre. `sanscle` donne maintenant au hub Python un `HUB_REPO` vers une copie de `libraries` sans `.env` ; rejouée seule : 21 comparaisons, 0 écart, aucun appel des deux côtés. Puis `restes.py` en entier : 143 comparaisons, seulement les 9 écarts connus de `Content-Length` ; `reprise.py` : 884 positions, 0 écart ; `clavier_windows.py` : 9 cas, 0 écart, les 2 différences connues (flèche gauche, Ctrl+C) ; le 29/12, `charge.py` : 1 000 envois refusés de chaque côté, 0 réponse perdue ; `refus.py` : 4 cas, mêmes statuts et corps, les coupures connues ;
- le 29/12/2026, sous Windows, mêmes conditions, après la correction de la clé de tri : une clé de tri complétait de zéros « Vol 12 » mais pas « Vol 𝟏𝟐 » (chiffres hors du plan de base), là où le hub Python les compte ; `SortKey` lit maintenant les chiffres point de code par point de code. `ScanTextLimitsTests` (84 cas, valeurs du hub Python) : 3 échecs avant, 0 après. `parity.py` a d'abord donné 31 écarts (`tmdb`, `enrichable`) : la même faute de banc que `sanscle`, corrigée pour tous les bancs par `keyless` dans `jobs.py`. Puis : `parity` 2 057 requêtes, 10 tables et 240 lignes de scan, `bases` 37, `jobs` 94, `corrections` 151, `enrich` 73, `demandes` 99, `pages` 35, `boite` 56, 0 écart ; `commandes` 65, l'écart connu d'argparse ; `restes` 143, les 9 écarts connus de `Content-Length`. `dotnet test` : 3 830 tests, 3 829 passés, 1 sauté (`JunkTests`), mais à deux passages sur quatre 1 échec, `InboxEndpointsTests.AFileIsSentThenListed` : la boîte se range par date à la seconde, et les deux envois du test peuvent tomber dans deux secondes différentes (corrigé ensuite : le test donne la même date aux deux fichiers) ;
- des mutations volontaires du C#, chacune annulée ensuite : un arrondi et une borne de l'enrichissement (5 écarts dans `enrich.py`), le pli de la casse des noms de la boîte (6 écarts dans `boite.py`), la règle « fichier absent avec une extension : 404 » du site (2 écarts dans `pages.py`) ;
- un essai local, le C# seul sur une médiathèque factice neuve, rejoué comme le ferait un navigateur : redirection vers `/login`, page de connexion, formulaire, interface et ses scripts, 304 sur la feuille de style, état après le premier scan, accueil, bibliothèque, fiche, plan de lecture, fichier avec `Range`, position écrite puis relue, scan relancé, sauvegarde téléchargée sans dossier de travail laissé, activité, nouveautés, 404 d'une route inconnue, déconnexion, puis `user list` serveur arrêté : 21 contrôles sur 21.

### Sous Linux et en conteneur

Le 23/12/2026 aussi, avec Docker Desktop 4.103 (moteur 29.10.2, Linux amd64) :

- l'image `deploy/Dockerfile` est construite (SDK 10.0, puis ASP.NET 10.0.16 sur Ubuntu 24.04, ffmpeg 6.1.1 du dépôt Ubuntu) ;
- `dotnet test` dans l'image du SDK (10.0.405) : 164 tests passés, aucun sauté (le 24/12/2026) ;
- les neuf bancs dans une image de test (`python:3.14-slim-trixie`, Python 3.14.11, ffmpeg 7.1.6, le runtime .NET et le `/app` de l'image), lancée sans réseau (`--network none`) : le hub Python et le C# côte à côte sur un disque Linux. Mêmes comparaisons que ci-dessus, 0 écart, sauf un dans `commandes.py` (voir « Écarts connus » : argparse selon la version de Python) ;
- les neuf bancs, rejoués le 26/12/2026 dans une image de test du même genre (Python 3.14.11, ffmpeg 7.1.6, .NET 10.0.16, `--network none`) sur le `/app` de l'image complète, après le retrait de l'interface et la correction de l'AC-3 : `parity` 2 064 requêtes, 10 tables et 240 lignes de scan, `bases` 37, `jobs` 94, `corrections` 151, `enrich` 73, `demandes` 99, `pages` 53, `boite` 56, 0 écart ; `commandes` 65, le même écart d'argparse. Après un dernier changement de `Probe.cs` et de `VideoProbes.cs`, image reconstruite le même jour : les neuf bancs rejoués, mêmes résultats ;
- le 26/12/2026 aussi, sans réseau : `restes.py` sur cette image, 149 comparaisons, les 9 écarts connus de `Content-Length` ; la suite de tests dans l'image du SDK, sous un compte ordinaire, 2 002 tests, 3 sautés (réservés à Windows) et 1 échec, `InboxStoreTests.AnInboxThatMeetsALibraryIsReportedAndNotCreated` : le ménage du test efface `lien1` avant `lien2`, qui pointe dessus, et .NET refuse sous Linux de supprimer un lien cassé. Test corrigé, puis sa classe rejouée : 42 sur 42 sous Linux et sous Windows ;
- le 27/12/2026, la même image dans le compose de media_hub où le bloc du service est remplacé par celui de l'extrait, sur une base neuve, avec le ffmpeg 7.0.2 figé, tailscale remplacé par un conteneur qui attend et proxys fermés : 30 contrôles sur 30. Refus de Compose sans `HUB_PASSWORD`, compte 1000:1000 sans capacité, quatre bibliothèques scannées, lecture, écritures, `/srv` en lecture seule, `docker exec` pour `user` et `backup`, en-têtes de tailscale, redémarrage, conteneurs recréés, arrêt propre ;
- le 27/12/2026 aussi, les neuf bancs dans une image de test du même genre (Debian 13, Python 3.14.11, ffmpeg 7.1.6, .NET 10.0.16, `--network none`), sur le `/app` d'une image construite après la correction des images vides, de l'épisode 0, des numéros de saison et des identifiants TMDB démesurés, des réponses aux suggestions et des noms de playlist, mais **avant** le retrait de la page de connexion et du cookie : `parity` 2 064 requêtes, 10 tables et 240 lignes de scan, `bases` 37, `jobs` 94, `corrections` 151, `enrich` 73, `demandes` 99, `boite` 56, 0 écart ; `commandes` 65, le même écart d'argparse ; `pages` 53, 1 écart à deux passages, 0 aux deux suivants. Cet écart ne portait que sur le `Content-Length` de `/api/activity` (206 contre 205) : `uptime` a probablement un chiffre de plus quand un serveur a passé 10 s et l'autre non. `pages.py` ne compare plus cette taille ; corrigé, il est rejoué sous Windows sur le code sans page de connexion (38 comparaisons, 0 écart), et sous Linux ci-dessous ;
- rejoués le 27/12/2026 à 10 h 40, dans la même image de test, sur le `/app` d'une image reconstruite **après** le retrait de la page de connexion, du cookie et de `CHANGELOG.md` : `parity` 2 057 requêtes, 10 tables et 240 lignes de scan, `jobs` 94, `corrections` 151, `enrich` 73, `pages` 35, `boite` 56, 0 écart ; `commandes` 65, le même écart d'argparse. `demandes` 99, 1 écart, puis 1, 1 et 0 à trois autres passages : l'ordre de deux appels à TMDB (voir « Écarts connus »), le détail relevé aux trois derniers montrant les mêmes appels. `bases` 37, 1 écart, puis 0 à deux autres passages, lancé seul : l'avertissement « HUB_PASSWORD fait moins de 12 caractères » manquait côté Python. Le hub Python écoute avant de l'écrire, et le banc l'arrête dès qu'il écoute : sur une machine chargée, il peut le couper avant. `bases.py` attend maintenant une réponse HTTP, que le hub Python ne donne qu'après ses avertissements : avec un hub Python ralenti d'une seconde avant ceux-ci, 1 écart avant ce changement, 0 après. Même résultat sous Windows et, le même jour, sous Linux dans l'image de test reconstruite ; sans ralentissement, 37 démarrages, 0 écart des deux côtés ;
- rejoués le 27/12/2026 à 14 h, dans une image de test du même genre (mêmes versions, sans réseau), sur le `/app` de l'image reconstruite avec la reconnaissance des `.webm` (voir « Écarts connus ») : les neuf bancs, mêmes comparaisons, 0 écart, sauf les deux déjà connus. `commandes` : le même écart d'argparse. `demandes` : 1 écart, puis 1, 0 et 1 à trois autres passages, dont le détail montre les mêmes appels à TMDB, deux dans l'autre ordre. Aucun banc ne contient de `.webm` : dans l'image complète, trois vidéos générées (un vrai `.webm`, un `.mkv` aux mêmes codecs, un `.webm` en H.264 et AAC) ont le mode de lecture attendu pour un lecteur qui annonce `webm`, `mkv` ou `mp4` ;
- le 27/12/2026 à 14 h 20, cette même image dans le compose de media_hub, dans les mêmes conditions que le 27/12 ci-dessus : 30 contrôles sur 30, adaptés au retrait de la page de connexion (connexion par jeton et sans cookie, même avec les en-têtes de tailscale ; 401 sans session sur `/` et `/login`). Avant l'essai, l'image est comparée à une construction du code du moment : les 37 fichiers de `/app` sont identiques ;
- le 27/12/2026 à 14 h 40, sans réseau, sur cette version : `restes.py` sur le `/app` de la même image, 149 comparaisons, les 9 écarts connus de `Content-Length` ; la suite de tests dans l'image du SDK, sous un compte ordinaire, 3 746 tests, 3 742 passés, 3 sautés (réservés à Windows) et 1 échec, `WebTests.AClosedConnectionIsNamed`. Le test était en cause : .NET rouvre lui-même, jusqu'à trois fois, une connexion coupée sans réponse, et le test n'en acceptait qu'une. Test corrigé, puis sa classe rejouée : 37 sur 37, trois fois sous Linux et trois fois sous Windows ;
- le 27/12/2026 à 15 h, après cette correction, la suite de tests complète sous Windows et sous Linux (image du SDK, sans réseau, compte ordinaire), lancées en même temps : 3 746 tests de chaque côté, aucun échec. Windows : 3 745 passés, 1 sauté (`JunkTests`, les droits d'un dossier Unix) ; Linux : 3 743 passés, 3 sautés (réservés à Windows). Chaque test sauté d'un côté passe de l'autre ;
- un essai de l'image lancée comme le service du compose : utilisateur 1000:1000, `cap_drop: ALL`, `no-new-privileges`, bibliothèques montées en lecture seule, `/data` sur un volume Docker, `HUB_FFMPEG=/opt/ffmpeg` monté en lecture seule. Refus de démarrer sans `HUB_PASSWORD` ni base, connexion, interface et ETag identiques à ceux de l'hôte, quatre bibliothèques scannées, recherche insensible à la casse, plan de lecture, `Range`, remux et pochette réduite par ffmpeg, position relue, scan relancé, sauvegarde, `/srv` resté en lecture seule, arrêt propre sur `docker stop`, journal sans exception, puis `user add`, `user list` et `backup` en ligne de commande, et redémarrage sans `HUB_PASSWORD` sur la base reprise : 37 contrôles sur 37.

### Cas serveur hors des neuf bancs

Le 24/12/2026, un dixième banc, `restes.py`, compare les deux hubs sur la médiathèque factice, sans appel hors de la machine (faux TMDB et MusicBrainz de `fakeweb.py`, qui sait maintenant répondre lentement, ou une adresse de la boucle locale qui refuse, coupe ou se tait). Passé sous Windows (133 comparaisons, plus 2 pour la boîte) puis dans l'image de test Linux, avec un tmpfs comme point de montage (137 comparaisons). Les 9 écarts qui restent sont ceux d'un `Content-Length` mal formé (voir « Écarts connus ») :

| Partie | Windows | Linux | Ce qui est comparé |
| --- | --- | --- | --- |
| bot Discord éteint ou injoignable | 45 / 0 | 45 / 0 | ni adresse ni jeton, adresse seule, jeton seul, adresse qui refuse, adresse qui coupe : `/api/state` et toutes les routes `/api/discord` |
| sans clé TMDB | 21 / 0 | 21 / 0 | enrichissements, fiche TMDB d'une série ou d'un film, recherches et demandes refusés pareil ; demande d'artiste acceptée ; aucun appel au faux service |
| pannes réseau | 25 / 0 | 25 / 0 | connexion refusée, coupée sans réponse, sans réponse du tout (10 s) : réponses des recherches, des demandes, de la fiche TMDB, d'une personne, et journaux des trois enrichissements |
| cadence et places d'appel | 6 / 0 | 6 / 0 | 32 recherches d'un compte : 30 passent puis 429 « réessaie dans 60 s » ; la demande compte aussi ; trois recherches lentes à la fois ; sept recherches d'artistes à la fois : six passent, la septième reçoit 503 au bout de 5,5 s |
| demande remise en attente | 13 / 0 | 13 / 0 | un artiste demandé arrive dans la musique : la lecture des demandes la passe à « added », la remettre en attente est refusé (409), même après un refus ; une demande sans arrivée y retourne |
| `Content-Length` mal formé | 12 / 9 | 12 / 9 | lettres, négatif, liste, deux en-têtes égaux ou différents, énorme, vide, hexadécimal, chiffres arabes ; signe plus, blancs et valeur trop courte répondent pareil |
| verrou de HUB_DATA | 7 / 0 | 7 / 0 | dans les deux sens : l'autre serveur démarre avec le même « ATTENTION », la restauration de l'un comme de l'autre est refusée avec le même message ; verrou libre, elle passe |
| rescan périodique | 4 / 0 | 4 / 0 | `HUB_AUTOSCAN_HOURS=0.0015` : un film ajouté entre en base sans scan demandé, 3 rescans en 14 s des deux côtés ; à 0, rien |
| boîte de réception non montée | 2 / 0 | 4 / 0 | sous Linux, alerte pour un simple dossier hors de HUB_DATA et pour un sous-dossier du point de montage, rien pour le point de montage ni pour le défaut ; sous Windows, aucune alerte des deux côtés |

Le banc a trouvé un écart du C#, corrigé : une connexion refusée ou coupée par TMDB ou MusicBrainz s'écrivait avec le texte de .NET (« … (127.0.0.1:57596) », ou « An error occurred while sending the request. » pour une coupure) au lieu de celui d'urllib. Le C# écrit maintenant « <urlopen error [WinError 10061] …> » (« [Errno 111] … » sous Linux) et « Remote end closed connection without response », comme il le faisait déjà pour « HTTP Error … » et « The read operation timed out » : 6 écarts avant, 0 après, sous Windows comme sous Linux. Après la correction, `dotnet test` (164 passés) et les neuf bancs (mêmes comparaisons, 0 écart) ont été rejoués.

Le 25/12/2026, deux parties de plus : `occupe` (rescan périodique toutes les 5,4 s pendant un enrichissement bloqué : aucun rescan pendant, il reprend ensuite, des deux côtés ; 4 comparaisons) et `introuvable` (nom de domaine qui n'existe pas ; 4 comparaisons sous Windows, 8 sous Linux, sans réseau, où TMDB et MusicBrainz eux-mêmes sont introuvables). La seconde a trouvé un écart du C#, corrigé dans `Web.cs` : le journal d'un enrichissement disait « [WinError 11001] Hôte inconnu » (« [Errno 11] Resource temporarily unavailable » sous Linux) au lieu de « [Errno 11001] getaddrinfo failed » (« [Errno -3] Temporary failure in name resolution »). Après la correction : 0 écart, `reseau` comprise (25 comparaisons), sous Windows et sous Linux ; `dotnet test` (164 passés, aucun sauté) ; les neuf bancs, mêmes comparaisons, 0 écart. Lancés à trois de front, `pages.py` (2 écarts) et `boite.py` (3) ont d'abord différé : durée de marche passée de 9 à 10 s d'un seul côté, fichiers envoyés à cheval sur deux secondes et donc classés autrement ; rejoués seuls, 0 écart. Ces deux bancs se lancent sans autre charge.

`deploy/fetch-ffmpeg.sh` de media_hub, essayé dans un conteneur Debian : ffmpeg et ffprobe 7.0.2 installés, archive à la somme fausse refusée sans rien installer. L'image du C#, reconstruite, avec ce ffmpeg monté en `/opt/ffmpeg` : 37 contrôles sur 37. Le script doit garder ses fins de ligne Unix : la copie d'un dépôt cloné sous Windows avec `core.autocrlf=true` a des CRLF et s'arrête sur « set: Illegal option - ».

### Répétition du déploiement

Le 25/12/2026, `parity/deploiement.py`, avec Docker sous Windows : le compose de media_hub, où l'extrait de `deploy/` remplace le service `media_hub` (seule l'image change, et `pull_policy` ajoutée depuis), sur une base factice écrite par le hub 0.25.0, la version que ce compose déploie. 31 contrôles sur 31 :

- la même base ouverte par le hub Python 0.59.2 et par le C# : migrée du schéma 9 au 13 des deux côtés, mêmes tables et mêmes lignes, 71 adresses lues par trois comptes sans écart, jetons de l'ancien hub toujours valables ;
- le C# en place : compte 1000:1000 sans capacité, ffmpeg 7.0.2 de `/opt/ffmpeg`, `user add` et `user passwd` tapés dans un vrai `docker exec -it`, écritures, remux, sauvegarde, redémarrage en 2 s, connexion par la boucle locale avec les en-têtes que pose tailscale (cookie `Secure`) ;
- le retour en arrière : le hub 0.59.2 puis le 0.25.0 reprennent la base migrée et écrite par le C#, avec ses comptes et ses sessions. Le 0.25.0 avertit que la base est plus récente que lui ;
- une sauvegarde du hub Python restaurée par le C#.

Avec `--base`, essayé sur un `hub.db` factice et son `-wal`, puis sur une sauvegarde `.zip` : 28 sur 28 chaque fois, fichier donné inchangé. À `docker stop`, le C# s'arrête proprement (code 0) ; le hub Python est arrêté en force au bout de 10 s (137), sans dommage pour la base. tailscale est remplacé par un conteneur qui attend : ni son vrai proxy, ni Funnel, ni TrueNAS ne sont essayés.

Rejoué le 27/12/2026 sur l'image reconstruite après le retrait de l'interface : 31 contrôles sur 31. Un premier passage, processeur à 100 %, en donnait 29 : `docker exec -it … user add` et `user passwd` avaient fait leur travail, mais sans rendre la main dans les 20 s que laisse `clavier_windows.py`. Le second est fait avec un délai de 75 s, dans une copie du banc.

Rejoué le 27/12/2026 à 14 h 20, sans changer le banc, sur l'image reconstruite avec la reconnaissance des `.webm`, donc sans page de connexion ni cookie : 31 contrôles sur 31 au premier passage, 70 adresses lues par trois comptes sans écart. La connexion par la boucle locale passe par `POST /api/token` et ne pose aucun cookie.

### Copies de vraies sauvegardes

Le 30/12/2026, sous Windows, sans Docker, `parity/base_reelle.py`, écrit ce jour-là, sur deux sauvegardes `.zip` du vrai hub, copiées dans un dossier temporaire et effacées ensuite. Chaque hub restaure la copie avec sa commande `restore` ; les deux serveurs tournent sur des bibliothèques vides, que le scan laisse en place (« volume démonté »), derrière des proxys fermés ; chaque compte lit les mêmes adresses chez les deux. 9 contrôles sur 9 chaque fois :

- sauvegarde du 30/12/2026, hub 0.59.1 : schéma 13, 8 comptes, 3 710 fiches, 5 232 progressions ; même base restaurée des deux côtés ; 1 395 adresses (1 386 en 200) sans écart ; mêmes tables, colonnes et lignes, `integrity_check` sans faute, rien de perdu ;
- sauvegarde du 16/11/2026, hub 0.26.0 : schéma 9, 6 comptes, 3 131 fiches, 4 384 progressions ; migrée au schéma 13 des deux côtés ; 1 047 adresses (1 041 en 200) sans écart ; mêmes tables, colonnes et lignes, rien de perdu.

Ni l'image, ni le compose, ni le retour au hub Python, ni les écritures, ni le scan d'une vraie médiathèque : `deploiement.py --base` reste à lancer sur ces copies, avec Docker.

### Transfert de l'image vers le NAS

Le 25/12/2026, l'image construite ici est chargée dans un second Docker isolé qui joue le NAS (moteur 27.5.1, Compose 2.33.0, aucune image au départ, dossiers `/mnt/tank/…`, Docker Hub coupé). Les commandes sont celles que lance TrueNAS, relevées dans son code public ([`compose_utils.py`](https://github.com/truenas/middleware/blob/stable/goldeye/src/middlewared/middlewared/plugins/apps/compose_utils.py), branche `stable/goldeye`). tailscale est remplacé par un conteneur qui attend, et le dossier ffmpeg reste vide (celui de l'image sert).

- Transfert : `docker save` donne 268,9 Mo, 266,3 Mo avec gzip, qui ne sert donc à rien. Mêmes sommes SHA-256 et mêmes neuf couches à l'arrivée ; l'identifiant de l'image, lui, change d'un moteur à l'autre. Une archive tronquée est refusée sans rien charger.
- Installation (`up -d --force-recreate --remove-orphans`) : le serveur démarre sans rien télécharger, avec ou sans `pull_policy: never`, sous le compte 1000:1000 ; connexion, interface et scan répondent.
- « Pull images » (`pull --policy always`) échoue, même avec `pull_policy: never` ; le conteneur en place continue de tourner.
- Mise à jour par une nouvelle étiquette, puis retour à l'ancienne : bons. Sous la même étiquette, un simple redémarrage garde l'ancienne image, qu'il faut recréer le conteneur pour remplacer, et l'ancienne perd son nom.
- Redémarrage du moteur (celui du NAS) : les deux conteneurs repartent seuls.
- Suppression de l'application avec ses images : l'image chargée disparaît, `hub.db` reste. Réinstaller échoue (« No such image ») jusqu'au `docker load` suivant.

Trouvé en route : superposer le compose et l'extrait par deux `-f` marche avec Compose 5.8 mais pas avec 2.33 (« security_opt array items[0,1] must be unique »), d'où la consigne de remplacer le bloc du service. Et si `media_hub-data` appartient à root, le conteneur redémarre en boucle avec une trace .NET dans le journal : faire le `chown` décrit dans `deploy/README.md` de media_hub.

### Sur le vrai NAS, à côté de media_hub

Le 31/12/2026, l'image `media_hub_api:0.59.2-e0192d3`, construite par le workflow « Image », tourne sur le NAS (TrueNAS) dans sa propre application, avec le YAML de `deploy/docker-compose.a-cote.yml` où les variables sont remplacées par leurs valeurs. Port 8081 du réseau local, sans tailscale ; media_hub reste en marche. Essai fait à la main par le propriétaire, sans banc ni comparaison réponse par réponse avec le hub Python :

- le `.tar` arrive avec la même somme SHA-256 et `docker load` rend la bonne étiquette ;
- une sauvegarde du vrai hub, faite serveur allumé, est restaurée par l'image dans un dossier neuf, sous le compte 1000:1000 : schéma 13 ;
- le serveur démarre sans `HUB_PASSWORD` sur cette base, trouve les quatre bibliothèques, ffmpeg et ffprobe, et répond 401 sans session ;
- connexion d'un vrai compte par `POST /api/token` depuis un PC du réseau, réglages du compte repris ;
- scan complet des vraies bibliothèques, montées en lecture seule : 5 s, 31 006 fichiers tous repris de la base (`read` à 0), 567 films, 121 séries, 1 349 fiches de musique et 1 676 livres, comme avant le scan. Aucun fichier n'a donc été relu : la lecture des étiquettes n'est pas essayée ici ;
- un film lu dans VLC par l'adresse de `POST /api/play/<id>/vlc`, puis les 20 premières secondes de flux du même film converti en 480p : image et son bons.

Le même jour, livres, musique et sous-titres, par un script lancé depuis un PC du réseau (il n'est pas dans le dépôt) sur des titres répartis dans chaque bibliothèque, un fichier par titre : 796 vérifications, 0 échec.

- Livres : 69 `.cbz` (première page, page du milieu, dernière page, 404 après la fin) et un seul `.epub` (chapitres, ressources, sommaire). Une page de BD regardée : bonne.
- Musique : 116 pistes, toutes en MP3 : début et fin du fichier par `Range`, pochettes réduites. Une piste entière décodée sur le PC, à la bonne durée, et écoutée : bonne.
- Sous-titres : 11 pistes de texte et 1 PGS extraites, puis 304 au second appel. L'extraction la plus longue a pris 7,7 s, pour une vidéo de 3,1 Go. Un épisode regardé dans VLC avec le WebVTT de l'API : textes, accents et calage bons.
- Laissés de côté : 8 pistes de texte et 1 PGS dans des vidéos de plus de 4 Go, et des sous-titres en image d'un autre format, que l'API ne prend pas en charge. Aucun fichier de sous-titres posé à côté d'une vidéo dans les titres essayés. Le PGS est extrait, mais son affichage n'est pas regardé.

Le même soir, le rescan périodique (`HUB_AUTOSCAN_HOURS: "6"`), après l'ajout d'un album FLAC, d'un titre MP3 et d'un `.epub` :

- il part seul 6 h après le démarrage du conteneur (à une seconde près) et dure 4 s ;
- il ne lit que les 17 nouveaux fichiers et reprend les 31 006 autres ;
- les trois fiches sont identiques dans media_hub, comparées à l'œil par le propriétaire ;
- les 15 pistes FLAC et la piste MP3, reçues par l'API, se décodent en entier, sans erreur et à la bonne durée ; les 17 chapitres et les 3 ressources de l'`.epub` se lisent, avec son sommaire. Une piste FLAC écoutée dans VLC : bonne.

Le 01/01/2027, redémarrage du NAS depuis l'interface de TrueNAS, puis ajout d'un film :

- l'API, media_hub et tailscale repartent seuls et ensemble, environ 9 min 30 après le NAS, avec les mêmes images ; l'API démarre du premier coup ;
- base et bibliothèques de l'API intactes : connexion d'un vrai compte, mêmes derniers ajouts, mêmes nombres de dossiers ; media_hub répond sur le réseau local et en 4G ;
- le rescan périodique repart, 6 h après ce démarrage : seul le nouveau film est lu, les 31 023 autres fichiers sont repris, puis « Analyse des vidéos » l'analyse ;
- ce film (HEVC 10 bits, 1,89 Go) a la même fiche que dans media_hub, comparée à l'œil par le propriétaire ; l'affiche est servie, le fichier se lit par `Range` au début, au milieu et à la fin, et ses quatre pistes de texte sont extraites en 1,3 s au plus. Son image et son son ne sont pas regardés ;
- les livres ont pris 76,1 s dans ce rescan, contre 1 s la veille, sans qu'aucun soit relu. Le même jour, sans nouveau redémarrage, ils reviennent à 1,0 s. Cause non vérifiée ; sans doute le cache disque du NAS, vidé par le redémarrage.

Le même jour, fichier modifié, renommé et supprimé, par un script (il n'est pas dans le dépôt) qui crée un faux album de quatre pistes dans la vraie bibliothèque de musique, lance les scans par `POST /api/scan`, puis efface l'album : 12 vérifications, 0 échec.

- Piste modifiée : relue, nouveau titre, même identifiant, progression gardée.
- Piste renommée : lue comme un nouveau fichier, sans progression ; l'ancien identifiant répond 404. Remise à son ancien nom, elle retrouve son identifiant et sa progression.
- Piste supprimée : absente de l'album, 404. Piste intacte : non relue, progression gardée.
- Album effacé : la bibliothèque revient à ses 1 351 éléments et 16 817 fichiers.

Le même jour, les vrais services appelés depuis le NAS, avec l'accord du propriétaire, par un script qui n'est pas dans le dépôt : 10 vérifications, 0 échec, rien au journal du conteneur.

- TMDB : une recherche de titre à demander ; la fiche d'un acteur (`POST /api/enrich/person`), 24 films retenus, sa photo et l'affiche d'un film absent, servies par l'API.
- MusicBrainz, Wikidata et Wikipédia : un artiste trouvé du premier coup et reconnu dans la bibliothèque, sa fiche et son résumé en français (`POST /api/artist/<bibliothèque>/<id>/musicbrainz`), puis le choix manuel retiré. MusicBrainz n'a refusé aucune demande : les réessais ne sont donc pas éprouvés ici.

Le même jour, les sous-titres restants, par un script qui n'est pas dans le dépôt : 12 vérifications, 0 échec.

- Fichiers posés à côté d'un film le temps de l'essai (`.fr.srt` en Windows-1252, `.en.forced.srt` en UTF-8, `.es.ass`) : trouvés sans scan, langue et accents bons.
- PGS d'un film de 4,1 Go : 584 images extraites en 6,4 s. Un extrait de 30 s où ffmpeg les dessine, sur le PC, est regardé : netteté, place et calage bons.
- Texte : 16,7 s pour un film de 10,8 Go, 109,8 s pour un film de 49,0 Go, le plus gros de ceux qui ont du texte. C'est tout près des 120 s après lesquelles ffmpeg est arrêté, comme dans le hub Python : un NAS occupé peut suffire à faire échouer un tel film. Chaque piste relit tout le fichier la première fois, puis vient du cache.
- L'affiche d'un film et la photo d'un acteur, servies réduites, sont regardées : bonnes.

Le même jour, l'enrichissement de bibliothèques entières (`POST /api/enrich`) avec les vrais services, par un script qui n'est pas dans le dépôt : trois tâches au bout, 0 échec. Trois fiches (une série, les films manquants d'une saga, un artiste) sont les mêmes dans media_hub, d'après le propriétaire.

- Séries, avec `force` : 121 fiches sur 121 en 89 s. Deux avertissements « à vérifier sur la fiche » : un titre que deux fiches TMDB partagent, et un titre TMDB éloigné du nom du dossier.
- Films, avec `force` : 115 sagas et 568 notes en 69 s. Les affiches des 13 films manquants, absentes de la base restaurée d'une sauvegarde, sont maintenant servies.
- Musique, sans `force` : 81 fiches en 162 s, les autres ayant moins de 30 jours.
- Restent sans note 7 films et 6 séries, tous avec une fiche TMDB.

Le même jour, les deux plus longues tâches, par des scripts qui ne sont pas dans le dépôt : toutes deux au bout, 0 échec.

- Films manquants des personnes (`POST /api/enrich/people`), avec `force` : 4 602 personnes et 52 074 films retenus en 21,9 min. Sur 299 personnes mesurées, 1 avait sa photo avant et 283 après ; sur 200 affiches de films manquants, 1 avant et 199 après. Trois photos et neuf affiches sont regardées : bonnes. Une fiche est la même dans media_hub, d'après le propriétaire.
- Films manquants des personnes des séries (`{"lib": "<séries>"}`), lancés ensuite avec `force` : 1 175 personnes en 4,7 min, 0 échec. Sur 298 personnes mesurées, 54 avaient leur photo avant et 293 après ; sur 200 affiches, 181 avant, venues de la tâche des films, et 199 après. Trois photos et neuf affiches sont regardées : bonnes. Une fiche est la même dans media_hub, d'après le propriétaire.
- Musique, avec `force` : 225 fiches d'artistes en 288 s.
- Une sauvegarde contient les fiches, pas leurs images. Sans `force`, une personne connue depuis moins de 30 jours est sautée, et ses images restent absentes : après une restauration dans un dossier neuf, relancer ces tâches avec `force`.

Le même jour, film, épisode et livre modifiés, renommés et supprimés, par un script (il n'est pas dans le dépôt) qui crée quatre petits `.mkv` ou `.cbz` dans chacune des trois vraies bibliothèques, lance les scans, puis efface tout : 32 vérifications, 0 échec. Même résultat que pour la musique :

- Modifié : relu, nouvelle fiche, même identifiant, progression gardée.
- Renommé : lu comme un nouveau fichier, sans progression ; remis à son ancien nom, il retrouve son identifiant et sa progression.
- Supprimé : 404. Intact : non relu, progression gardée.
- Après effacement : 568 films, 121 séries et 1 677 éléments de livres, comme avant, et aucun vrai fichier relu.

Le même jour, les sous-titres texte de gros fichiers pendant que le NAS est occupé, par un script qui n'est pas dans le dépôt. **La limite de 120 s, la même que dans le hub Python, ne suffit pas toujours** :

| Fichier | NAS au repos | NAS occupé |
|---|---|---|
| film de 49,0 Go | 104,0 s | arrêt à 120 s, pendant une copie par le réseau à 109 Mo/s |
| film de 29,9 Go | 55,4 s | arrêt à 120 s, pendant une copie à 49 Mo/s et l'extraction d'un PGS |
| épisode de 15,1 Go | 21,0 s | 83,3 s, sans doute pendant la même extraction de PGS |

L'API répond alors 500, « conversion impossible : délai de 120 secondes dépassé », et ne garde rien ; la même piste, redemandée au repos, est extraite. Le hub Python n'est pas essayé dans ces conditions. L'API laisse depuis 900 s (voir « Écarts connus »).

Le même jour, mise à jour vers l'image `media_hub_api:0.59.2-08a4a10` (workflow « Image »), retour à `0.59.2-e0192d3`, puis de nouveau la nouvelle, en changeant l'étiquette dans le YAML de l'application. Entre les deux images, seule la limite des sous-titres change : ni migration ni changement de la base. Par un script qui n'est pas dans le dépôt :

- après chaque changement, les mêmes réponses qu'avant : environ 131 200 valeurs (comptes, listes, demandes, bibliothèques avec leur progression, fiches prises partout), 0 différence ;
- la session ouverte avant la mise à jour marche encore, et la connexion par mot de passe aussi ;
- une piste marquée écoutée sous la nouvelle image l'est encore après le retour ;
- l'image en place à la fin est relevée par `docker inspect` ; celle du retour ne l'est pas, seul le redémarrage du serveur est constaté ;
- avec la nouvelle image, une piste texte du film de 29,9 Go est extraite en 225,7 s, pendant une copie à 61 Mo/s et l'extraction d'un PGS : plus que l'ancienne limite. L'épisode de 15,1 Go : 20,9 s au repos. Le film de 49,0 Go n'est pas remesuré, ses pistes étant en cache.

Le même jour, boîte de réception sur l'image `0.59.2-08a4a10`, avec `HUB_INBOX` et `HUB_INBOX_KEEP_FREE` par défaut (`/data/inbox`, 10 Gio gardés), depuis un PC du réseau local et par un script qui n'est pas dans le dépôt :

- un fichier de 4,7 Go (plus de 4 Gio) envoyé à 115 Mo/s et relu à 119 Mo/s ; même SHA-256 sur le PC, par l'API et sur le disque du NAS. Pendant l'envoi, un 2e envoi est accepté, le 3e refusé (429), et `/api/state` répond en 40 ms au plus ;
- place libre : l'API accepte jusqu'à 7 165 Gio et refuse (507) à 7 166, soit 7 175 à 7 176 Gio libres ; `df` en donne 7 172 avec le gros fichier en place ;
- un envoi coupé après 200 Mo sur 1 000 ne laisse rien, ni dans la liste ni en `.part`, et le même nom resservi est gardé tel quel ;
- accents, caractères japonais, émoji et sous-dossiers : noms corrects sur le disque, fichiers à `1000:1000`, relecture entière et partielle (`Range`) identique ;
- refus attendus : 401 sans session, 415 (`.exe`, même de 30 Mo), 400 (fichier vide, `..`, 5 niveaux), 411 (sans `Content-Length`, en morceaux) ;
- un compte sans le droit d'envoyer est refusé (403) ; avec ce droit, il ne voit que ses fichiers et ne peut ni télécharger ni supprimer ceux d'un autre. Compte supprimé : son fichier reste, marqué `deleted` ;
- deux noms qui ne diffèrent que par la casse donnent deux fichiers, sans « (2) » : le disque du NAS distingue la casse, et le code du hub Python fait le même choix.

Le même jour encore, même image, deux essais de plus dans la boîte de réception :

- deux envois du même nom exact, l'un après l'autre puis en même temps : le second prend « (2) », et les 4 fichiers gardent chacun leur contenu ;
- `docker restart` pendant un envoi (11,0 s) : l'API répond 2 s après la coupure, la session tient, l'envoi coupé n'est pas dans la liste et les fichiers d'avant sont intacts. Mais un `.part` de 1,8 Go reste, et le fichier renvoyé prend « (2) » : le serveur laissait 30 s aux requêtes en cours, et Docker l'arrête en force au bout de 10 s.

Corrigé ensuite : le serveur leur laisse 5 s, puis les coupe, efface le `.part` et s'arrête. Sous Windows, un arrêt pendant un envoi dure 5,2 s au lieu de 30,2 s, sans `.part` (5 arrêts sur 5) ; sous Linux, `ShutdownTests` le vérifie avec SIGTERM. Rejoué sur le NAS le même jour, image `0.59.2-9431c52` relevée par `docker inspect` : `docker restart` pendant un envoi dure 5,9 s, l'API répond 2 s après la coupure, la session tient, aucun `.part` ne reste, le fichier renvoyé garde son nom et les fichiers d'avant sont intacts (un seul arrêt).

### Le vrai MusicBrainz

Le 25/12/2026, `parity/musicbrainz_reel.py`, avec l'accord du propriétaire : la médiathèque factice, plus Daft Punk, Björk, Radiohead, « Various Artists » et un identifiant qui n'existe pas. Les deux hubs passent par un relais local qui ne laisse sortir que MusicBrainz, une requête toutes les 1,5 s, avec un `User-Agent` neutre (celui du hub nomme le dépôt de son auteur). 38 comparaisons, 0 écart : fiches gardées dans la base, pages d'artistes, huit recherches (accents, `/`, apostrophe, guillemets, japonais, aucun résultat), choix d'une fiche, demandes, journal.

MusicBrainz a répondu 32 fois : 13 en 200, 3 en 404, 16 en 503, ces derniers tous au C#. Il a réessayé ; une recherche a épuisé ses quatre essais, et la même, posée ensuite par le hub Python, a réussi.

Rejoué le 29/12/2026 sous Windows, avec Python 3.14.7, dans les mêmes conditions et avec l'accord du propriétaire. Il y a eu deux passages :

- **Premier passage** : 38 comparaisons, 4 écarts, venus tous de la fiche de Björk. Le C# a reçu 503 à ses quatre essais, et sa fiche manque donc dans le journal des fiches, dans les fiches gardées (mesurées deux fois) et dans la page de Björk. Sur 50 appels réels, MusicBrainz a renvoyé 30 réponses 503.
- **Second passage** : 38 comparaisons, 0 écart. Sur 51 appels réels, il y a eu 35 réponses 503. Le relais a arrêté Wikidata 14 fois, et rien d'autre n'est sorti.

Les 503 vont toujours au C# : le banc interroge les hubs dans l'ordre C#, puis Python, et le relais ne garde pas une réponse 503. Le hub Python ne reçoit donc que des réponses déjà gardées. Ces chiffres ne disent pas lequel des deux hubs résiste le mieux aux vagues.

Le même jour, avec `--direct` : 11 comparaisons, 0 écart. Chaque hub a appelé lui-même MusicBrainz, Wikidata et Wikipédia en HTTPS, avec son vrai `User-Agent`. La recherche « Sigur Rós » a échoué quatre fois pour le C# avant de réussir, et aucune fois pour le hub Python. Sur une seule recherche, cela ne dit pas lequel des deux hubs résiste le mieux.

Le même jour, avec `--direct` : sans relais, chaque hub appelle lui-même MusicBrainz, Wikidata et Wikipédia en HTTPS, avec son vrai `User-Agent`. 11 comparaisons, 0 écart au dernier passage : quatre fiches avec leur résumé Wikipédia en français, pages, trois recherches, création d'une demande d'artiste, journal. Les écarts des deux passages précédents venaient de MusicBrainz :

- Il répond 503 par vagues de quelques secondes (`Retry-After: 1`, `X-RateLimit-Zone: global` : sa charge, pas le client). Une vague peut durer plus que les quatre essais d'un hub, environ 3,4 s : la recherche rend alors 502, et il suffit de la refaire. Sur 16 recherches à des moments tirés au hasard : 3 échecs pour le C#, 2 pour le hub Python.
- La même recherche ne donne pas toujours les mêmes scores (un point d'écart) ni tout à fait le même ordre. L'essai compare donc sans eux.

Puis avec `--direct --image media_hub_api:local` : le C# tourne dans son image Linux, sous le compte 1000:1000 et sans capacité, face au hub Python sous Windows. 11 comparaisons, 0 écart : l'image reconnaît les certificats HTTPS des trois sites.

### Le vrai TMDB

Le 29/12/2026, sous Windows, avec Python 3.14.7, `parity/tmdb_reel.py`, écrit ce jour-là et lancé avec l'accord du propriétaire. Les deux hubs appellent eux-mêmes api.themoviedb.org et image.tmdb.org, avec la clé du `.env` de media_library. Ils partent de la médiathèque factice, où des identifiants TMDB de personnes sont posés sur Inception comme dans `enrich.py`. Deux passages de suite donnent 33 comparaisons et 0 écart :

- **les séries** : l'enrichissement, la fiche de Dark, trois recherches (accents, aucun résultat), le choix d'une fiche par son adresse puis son retrait ;
- **les sagas** : l'enrichissement d'une saga de deux films, la bibliothèque de films et la fiche d'Inception ;
- **les personnes** : Christopher Nolan, puis les films manquants de toutes les personnes ;
- **les demandes** : cinq recherches (film, série, les deux, japonais, aucun résultat), une demande de film et une de série, la liste ;
- **les images** : une affiche et une photo ;
- **les données** : les tables `items` et `kv`, et les 95 fichiers gardés sous `HUB_DATA`, identiques à l'octet.

Avant ces deux passages, deux écarts sont venus du banc, qui a été corrigé. L'identifiant du compte « lecteur » est tiré au hasard par chaque hub : il est maintenant masqué. Une demande lance la tâche « Affiches des demandes », et la liste a été lue avant la fin de cette tâche : chaque étape attend maintenant la fin des tâches.

Un troisième passage, le même jour et dans les mêmes conditions, après l'ajout de `--image` au banc (le C# dans son image Docker), mais sans cette option : 33 comparaisons, 0 écart, 95 fichiers identiques, et la clé absente de la sortie. Le mode `--image` n'a pas encore tourné : il n'y a pas de Docker sur ce PC. En mode `--image`, les identifiants de personnes ne sont posés d'aucun côté, car la base du conteneur est dans un volume.

### Mot de passe au clavier

Le 25/12/2026, `user add` et `user passwd` des deux hubs, sans tube : un programme envoie les touches, relève ce que le terminal affiche, puis vérifie le mot de passe enregistré avec `accounts.verify_password` du hub Python. Les deux essais sont dans `parity` : `clavier_windows.py` et `clavier_linux.py`.

| Terminal | Cas | Identiques | Différents |
| --- | --- | --- | --- |
| vraie console Windows (fenêtre cachée) | 9 | 7 | 2 : flèche gauche, Ctrl+C |
| pseudo-terminal Linux en conteneur (`TERM=xterm`, sans réseau), sans `IUTF8` | 18 | 13 | 5 : flèche gauche, Ctrl+C, Ctrl+D à vide, effacer un accent, effacer un emoji |
| le même, avec `IUTF8` | 18 | 15 | 3 : flèche gauche, Ctrl+C, Ctrl+D à vide |

Rien de ce qui est tapé ne s'affiche, et les réglages du terminal Linux sont rendus dans tous les cas. Les différences sont décrites dans « Écarts connus ».

L'essai a trouvé un bogue du C# sous Linux, corrigé : Ctrl+U (effacer la ligne) et Ctrl+W (effacer le dernier mot) entraient dans le mot de passe comme caractères invisibles, et le compte était créé sans avertissement avec un mot de passe presque impossible à retaper dans `/login` ; Ctrl+D sur une saisie vide ne quittait pas. Les deux premières touches effacent maintenant comme avec le hub Python, la troisième arrête la commande. Retour arrière enlève aussi un emoji en entier. Après la correction : les deux essais du clavier rejoués côté C#, `dotnet test` (164 passés, aucun sauté) et `commandes.py` (47 comparaisons, 0 écart) ; les autres bancs n'ont pas été rejoués, la correction ne touchant que l'invite.

### Dans un navigateur

Les essais de cette partie (`tests/parity/navigateur`) ont été supprimés le 26/12/2026 avec l'interface web ; leurs résultats restent ici, car ils ont trouvé des bogues du C#. Seul `reprise.py`, qui n'ouvre pas de navigateur, est gardé, dans `parity`.

Le 24/12/2026, Edge 159 sans fenêtre, piloté par son protocole de débogage (vrais clics, frappe, dépôt de fichiers), le hub Python puis le C# chacun sur sa copie de la même médiathèque factice ; à chaque étape, le texte affiché, les erreurs du navigateur et une capture. Les essais étaient dans `tests/parity/navigateur` ; relancés de là le 25/12/2026, ils ont donné les mêmes résultats (Firefox 162.0.2, archive officielle) :

- parcours de l'interface (connexion, accueil, bibliothèques, fiches, lecture vidéo et audio, livre, recherche, administration, réglages, mobile, déconnexion) : 21 étapes sur 21 des deux côtés, même texte ;
- lecture : directe, son converti (AC3), image convertie (MPEG-4), 720p puis qualité 480p, saut pendant le remux ; quatre pistes de sous-titres (SRT intégrée, PGS, fichiers cp1252 et UTF-8 avec BOM) : 11 étapes sur 11, mêmes modes et mêmes textes. Les points de reprise sur image clé : 884 positions comparées, 0 écart ;
- interface en anglais et envois (droit refusé, type refusé, même nom, dossier, annulation, serveur occupé et 429, suppression, téléchargement par l'administrateur, retour au français) : 28 étapes sur 28, même affichage à l'heure près ;
- glisser-déposer et disque plein, chaque serveur dans un conteneur Linux dont la boîte est un tmpfs de 64 Mo (`HUB_INBOX_KEEP_FREE=16`) : fichiers et dossier déposés, fichier trop gros, place retenue par un envoi en cours, disque rempli pendant un envoi, envoi repris après libération : 7 étapes sur 7, mêmes messages ;
- session qui expire pendant trois envois : l'envoi déjà parti se termine, les deux autres s'arrêtent sur « Arrêté : la session a expiré. », l'alerte mène à `/login`, aucun `.part` ne reste : 8 étapes sur 8 ;
- quitter pendant un envoi : dans l'application, la question « Quitter et annuler » arrête l'envoi et efface le `.part` ; en rechargeant ou en changeant d'adresse, Edge peut laisser l'envoi se terminer (1 500 Mo) même après avoir répondu « quitter ». Même comportement des deux côtés ;
- Firefox (archive officielle, non installée, piloté par WebDriver BiDi) : connexion, envois, type refusé, annulation, refus précoce 507 (Firefox affiche « La connexion a été coupée… »), quitter pendant un envoi (Firefox coupe l'envoi, le `.part` est effacé) : 9 étapes sur 9 ;
- téléphone émulé dans Edge (390×844, tactile, profils Android et iPhone) : mode téléphone reconnu, choix de fichiers au toucher, type refusé, annulation, serveur occupé, paysage, suppression dans « Mes envois », page gelée 8 s puis reprise de l'envoi : 16 étapes sur 16 (8 par profil) ;
- « Ouvrir dans VLC » : Edge télécharge le `.m3u8`, VLC 3.0.12 le lit sans fenêtre (images et son relevés) : lecture depuis le début, activité vue comme « VLC 3 », reprise à 30 s par `start-time` (la première image est bien celle de 30 s), son AC3, image MPEG-4, 720p et sous-titres intégrés lus tels quels, jeton refusé sur un autre fichier, au téléchargement, sur le flux converti et sur l'API, puis après « déconnecter les autres appareils » : 10 étapes sur 10, deux passages, 28 lancements de VLC, même détail des deux côtés au nouveau jeton de session près ;
- télé émulée dans Edge (agent Tizen, 1920×1080, rien qu'aux flèches, OK et Retour 10009 ; la télé annonce HEVC et Matroska, pas l'AC3) : connexion, accueil aux flèches, fiche sans « Ouvrir dans VLC » ni « Changer l'affiche », lecture, pause, avance de 10 s, Retour puis reprise au même instant, sous-titres choisis à la télécommande, son AC3 converti, MPEG-4 converti, 720p direct, repli d'un cran puis d'un autre quand le HEVC annoncé ne se lit pas (fichier et conteneur converti rendus illisibles par le banc), envoi de fichiers refusé, décisions de lecture notées « tv » et « Tizen » : 10 étapes sur 10, deux passages, même détail des deux côtés ;
- WebKit, le moteur de Safari (WebKit 27.2 de Playwright pour Windows, sans fenêtre, agent « Safari 27.2 » sur Mac ; téléchargé dans un dossier temporaire, rien d'ajouté au projet) : connexion, deux fichiers dont un `.exe` refusé (415), même nom enregistré sous « (2) », envoi d'un dossier (question, puis `Saga/sub/` sur le disque), annulation, disque plein refusé d'emblée (507), serveur occupé (429) puis envoi réussi, quitter pendant un envoi par rechargement ou par fin de session (WebKit demande « quitter la page ? », coupe l'envoi, le `.part` est effacé) : 10 étapes sur 10, deux passages, mêmes captures des deux côtés à l'heure près. Au premier relevé après la fin de session, le C# avait encore 1,6 à 1,7 Go de `.part` là où le Python n'avait plus rien ; mesuré au dixième de seconde (deux essais par côté), la page part vers `/login` en 0,5 à 0,6 s et le `.part` disparaît en 0,9 à 1,1 s avec le C#, 1,2 à 2,2 s avec le Python : l'écart venait du banc, dont la réponse à « quitter la page ? » ne part qu'à l'ordre suivant envoyé au navigateur.

Les 25 et 26/12/2026, les quatorze autres essais de `navigateur` rejoués sous Windows après l'ajout de `cleanup.py` (Edge, VLC 3, Firefox 162.0.2, WebKit de Playwright, Docker pour `depot.py`). Aucune différence entre les deux hubs, hors mesures et écarts déjà connus :

| Essai | Étapes réussies (Python ; C#) | Ce qui diffère |
| --- | --- | --- |
| `lecture.py`, `envoi.py`, `session.py`, `vlc.py`, `tele.py` | 11, 28, 8, 10, 10 de chaque côté, toutes | rien |
| `telephone.py` | 16 sur 16 ; 16 sur 16 | rien, sur trois passages de suite, après correction de l'essai (voir plus bas) |
| `quitter.py` | 5 sur 5 ; 5 sur 5 | octets reçus à la coupure |
| `boucle_images.py` | 4 sur 4 ; 4 sur 4 | attendu : 814 à 928 demandes de la même image en 5 s ; 0 ou 1 |
| `depot.py` | 7 sur 7 ; 7 sur 7 | place libre et pourcentage au remplissage |
| `firefox.py` | 9 sur 9 ; 9 sur 9 | place libre, octets reçus à la coupure |
| `webkit.py` | 10 sur 10 ; 10 sur 10 | place libre, octets reçus à la coupure |
| `webkit_fin.py` | 2 sur 2 ; 2 sur 2 | durées : le `.part` disparaît en 2,1 à 3,1 s ; 2,1 à 2,3 s |
| `webkit_lecture.py` | 7 sur 7 ; 7 sur 7 | le fichier placé après un refus : perdu 12 fois sur 12 ; gardé 12 fois sur 12 (connu) |
| `depart.py` | 2 sur 2 ; 2 sur 2 | durées et octets reçus, après correction de l'essai (voir plus bas) |

Deux essais étaient en cause, pas les hubs ; ils ont été corrigés le 26/12/2026, avant leur suppression :

- `depart.py` n'attendait que 11 s la fin d'un envoi de 1 500 Mo, juste ce qu'il fallait sur ce poste : quatre échecs, un côté C# puis trois côté Python. Corrigé, il attendait que le `.part` disparaisse, et échouait si celui-ci ne grossissait plus pendant 20 s. Ensuite, deux passages réussis. Le premier, sur un poste alors très ralenti (cause inconnue) : 40,5 et 41,5 s pour le hub Python ; pour le C#, passé en second, un envoi entier en 123,5 s et un envoi coupé au bout de 60,8 s, `.part` effacé (ce que l'essai admet). Le second, C# en premier, à vitesse normale : 9,1 et 9,2 s pour le C#, 7,2 et 7,6 s pour le hub Python. Avant la correction, une copie temporaire de l'essai avait donné 9,6 à 11,2 s pour le C# et 9,6 à 10,6 s pour le hub Python.
- `telephone.py` comparait des relevés pris à un instant variable. Corrigé, il attendait la ligne « Espace utilisé », montrait l'état de l'envoi pendant le gel sans le comparer (le fichier devait toujours être là), et fixait la date des fichiers reçus : « Mes envois » se range par date à la seconde, puis par nom, des deux côtés, et l'ordre changeait selon que deux envois tombaient ou non dans la même seconde.

Un premier passage de `telephone.py`, coupé par la mise en veille du PC, n'est pas compté.

Le 25/12/2026, `webkit_lecture.py` : WebKit dit savoir tout lire mais ne décode rien sous Windows ; les deux hubs passent par les mêmes modes et affichent le même refus (4 films), la lecture elle-même n'est donc pas vérifiée. Trois fichiers déposés ou choisis d'un coup, celui du milieu refusé : le C# garde les deux autres (12 fois sur 12), le hub Python perd le troisième (12 fois sur 12, « La connexion a été coupée… »), car il ferme la connexion sans l'annoncer là où le C# répond `Connection: close`. À voir sur un vrai Safari, dont la couche réseau n'est pas celle de cette version.

L'essai du glisser-déposer et du disque plein a trouvé deux bogues du C#, corrigés : sous Linux, la place libre était mesurée sur `/` et non sur le volume de la boîte (un volume monté sur `HUB_INBOX` n'était pas celui que l'on contrôlait : un fichier de 50 Mo passait sur un disque de 64 Mo) ; un envoi refusé dont le corps n'était pas lu laissait la connexion ouverte, et le navigateur renvoyait le fichier plusieurs fois. Un test instable a montré un troisième écart, corrigé lui aussi : la copie de la base d'une sauvegarde échouait d'emblée sur une base occupée, là où le hub Python attend et réessaie.

L'essai de la télé a trouvé un bogue de l'interface web, corrigé dans la copie du C# le 24/12/2026, toujours présent dans media_hub : quand un film de « Reprendre » n'a ni image d'épisode ni image de film, l'accueil redemandait sans fin `img/item/<id>?w=480` (environ 1 000 requêtes en 5 s avec le hub Python, 2 000 avec le C#, qui répond plus vite ; profil télé comme PC ; la boucle continuait même une fois l'image retirée de la page). Dans `views.js`, `resumePicture` attache `tryItem` par `addEventListener`, puis `this.onerror = drop` ajoutait un second gestionnaire sans retirer le premier ; `tryItem` retire maintenant le sien et attache `drop`. Avec la copie corrigée, l'accueil demande une image d'épisode et une image de film, puis s'arrête (hub Python inchangé : toujours environ 1 000 en 5 s) ; l'essai de la télé passe toujours 10 étapes sur 10 des deux côtés, `pages.py` 76 comparaisons et `parity.py` 2 065 requêtes sans écart. La même correction reste à faire dans media_hub. Après Retour, la fiche affiche aussi « Lire » et non « Reprendre », alors qu'OK reprend bien où l'on était.

Restent à regarder : une vraie télé (navigateur Tizen, webOS ou Android TV, ses décodeurs, sa télécommande et son clavier à l'écran, le son multicanal, le Chromecast) ; dans VLC, l'affichage dans une fenêtre (sous-titres à l'écran), un saut fait à la main, VLC 4 et VLC sur téléphone ou télé ; le vrai Safari sur Mac, iPhone ou iPad (sélecteur de fichiers d'iOS, mise en veille pendant un envoi), le dépôt à la souris ou d'un dossier et la lecture dans WebKit, dont la version Windows n'a pas les décodeurs d'Apple ; un vrai téléphone (sélecteur de fichiers d'Android et d'iOS, mise en veille qui coupe le réseau, réseau mobile qui décroche) ; dans Firefox, l'envoi d'un dossier et le glisser-déposer, que WebDriver BiDi ne sait pas simuler.

Aucun banc n'appelle le vrai TMDB ni le vrai MusicBrainz, sauf `musicbrainz_reel.py` et `tmdb_reel.py`, à lancer exprès. Le hub Python est lancé par `parity/fakeweb.py`, qui détourne ses appels vers un faux service local. Le C# y est envoyé par `HUB_WEB_FAKE`, une variable des bancs qui ne vaut que sur la boucle locale. Dans `enrich.py`, `demandes.py` et `restes.py`, un proxy fermé bloque toute autre sortie ; les autres bancs du tableau vident `TMDB_KEY`, sans proxy.

## Lots 1 à 4

| Lot | Contenu |
| --- | --- |
| 1 | session, comptes, réglages, avis, playlists, suggestions (26 routes) |
| 2 | catalogue : accueil, recherche, recommandations, fiches, sagas (13 routes) |
| 3 | lecture : plans, fichiers, flux ffmpeg, sous-titres, progression, livres, images, état et activité (17 routes) |
| 4 | le scan en C#, à blanc (`scan --dry-run`) |

## Lot 5 : écritures et bascule (43 routes, et la ligne de commande)

| Domaine | Ce qui est porté |
| --- | --- |
| Base | création de `hub.db` et migrations depuis toutes les versions connues, une base plus récente laissée telle quelle avec un avertissement, clé des sessions, verrou de `HUB_DATA` |
| Scan et tâches | le scan qui écrit (celui du lot 4), l'analyse ffprobe des vidéos, le rescan périodique, le nettoyage, le vidage des images, la file des tâches et leurs journaux (`/api/scan`, `/api/jobs`, `/api/cleanup`, `/api/images/refresh`) |
| Corrections | artistes (fiche, liens, photo envoyée ou recadrée, fiche MusicBrainz), albums et films (`…/edit`, `…/tmdb`, `…/poster`), personnes (fiche, photo), libellés des bibliothèques |
| Enrichissement | séries, films, notes, sagas, personnes (TMDB), artistes (MusicBrainz, Wikipédia), avec les mêmes caches disque |
| Demandes | demandes de films, de séries et d'artistes, recherches TMDB et MusicBrainz, affiches, états, accusés de réception |
| Boîte de réception | envois, listes, téléchargements, suppressions, migration et nettoyage des dossiers |
| Discord | télécommande du bot |
| Chemins inconnus | 404, ou 401 sans session |
| État | `/api/state` (renouvellement de la session compris) et `/api/activity`, sans fusion |
| Sauvegarde | `GET /api/backup`, et `backup` / `restore` en ligne de commande |
| Ligne de commande | `user list/add/passwd/rm/rights`, `backup`, `restore`, `recommend`, avec les textes et les codes de sortie du hub Python |

L'interface web n'est plus ici ; sa copie ne différait de `hub/web/` de media_hub que par la correction de la boucle d'images (voir « Dans un navigateur »), à reporter à la ligne 456 de `hub/web/js/views.js` :

```js
var tryItem = function () { this.removeEventListener('error', tryItem); this.addEventListener('error', drop); this.src = '/img/item/' + c.item.id + '?w=480'; };
```

## Écarts connus

- L'interface web n'est pas servie : avec une session, `/`, `/style.css` ou une route de l'application répondent 404, là où le hub Python rend un fichier. Remplacer le hub Python par ce serveur retire l'interface au navigateur et à la télé.
- Ni page de connexion, ni cookie de session (écart voulu) : `/login`, `POST /api/login` et `/api/logout` n'existent pas, le cookie `hub` n'est ni lu ni posé, et le nouveau jeton (mot de passe changé, autres appareils déconnectés, session à mi-vie) n'est que dans la réponse. Un client se connecte par `POST /api/token` et se déconnecte en oubliant ses jetons. L'interface web de media_hub ne marche donc pas devant ce serveur. Le cookie `hub_lang`, qui choisit la langue des libellés, est toujours lu.
- `GET /api/changelog` n'existe pas (404, écart voulu) : ces nouveautés sont celles de l'interface de media_hub.
- Sans session, une adresse hors de `/api/` (`/media/…`, `/img/…`, `/book/…`, `/`) répond 401 `connexion requise`, là où le hub Python redirige (302) vers `/login` (écart voulu). `/icon.svg` et `/favicon.svg`, publics côté Python, répondent 401 aussi.
- `GET /api/openapi.json` (la description OpenAPI de l'API) n'existe qu'ici ; le hub Python répond 404.
- Sans `HUB_REPO`, le C# ne cherche pas `media_library` : il ne lit la clé TMDB que dans `TMDB_KEY`. Le hub Python trouve seul ce dépôt (à côté de media_hub, ou `/app/media_library`) et lit la clé dans son `.env`. Si elle n'est que là, TMDB s'éteint en passant au C# : donner `TMDB_KEY`, comme le fait le compose, ou `HUB_REPO`.
- `HUB_BIND` n'accepte qu'une adresse IP ou `localhost` : un autre nom de machine arrête le démarrage, là où le hub Python l'accepte. Une valeur vide écoute sur `127.0.0.1` ; le hub Python écoute alors sur tout le réseau.
- D'autres réglages vides prennent leur défaut en C#, pas en Python : avec `HUB_PORT` ou `HUB_MAX_STREAMS` vide, le hub Python ne démarre pas ; avec `HUB_SRV` ou `HUB_DATA` vide, il prend le dossier courant.
- La moitié d'un emoji écrite seule dans du JSON (`\ud800`) se lit « � », dans un nom de champ comme dans une valeur ; le hub Python la garde telle quelle. Envoyée dans le nom d'une saga, elle est enregistrée « � », là où le hub Python échoue en écrivant le fichier. Le cas ne vient que d'un JSON modifié ou fabriqué à la main.
- Un emoji s'écrit `\ud83c…` dans les réponses et dans `sagas.json` : le même texte en JSON, mais l'empreinte `version` d'une saga qui en porte un diffère d'un serveur à l'autre.
- Une durée entière s'écrit `120` et non `120.0` : la même valeur en JSON.
- Un refus cite la valeur en JSON (`["fre"]`, `true`) et non à la façon de Python (`['fre']`, `True`).
- Une erreur interne (500) répond « erreur interne » sans détail ; le détail est au journal.
- Les chemins ne tiennent pas compte de la casse ni d'une barre oblique finale (`/API/users/` répond), l'authentification s'appliquant de la même façon.
- Un son AC-3 ou E-AC-3 recopié (`m=remux&ca=1`, pour un lecteur qui l'annonce) est lisible avec le C#, qui ajoute `delay_moov` aux options `-movflags` de ffmpeg, et `-use_editlist 0` pour que le flux commence toujours à l'image clé ; le hub Python répond 200 avec un flux vide (écart voulu). Les autres flux gardent les mêmes options.
- L'extraction d'une piste de sous-titres texte, ou la conversion d'un `.ass` ou `.ssa` voisin, est arrêtée au bout de 900 s, comme celle d'un PGS ; le hub Python s'arrête à 120 s, trop peu pour un gros film sur un NAS occupé (écart voulu).
- Le flux converti (`/media/<id>/stream`) est envoyé par morceaux (`Transfer-Encoding: chunked`), là où le hub Python ferme la connexion pour marquer la fin. Les deux annoncent `Connection: close`. Les lecteurs ne voient pas la différence.
- Un fichier `.webm` a pour conteneur `webm` dans le plan de lecture et dans `GET /api/entry/<id>`, si son image est en VP8, VP9 ou AV1 et tous ses sons en Opus ou Vorbis : un lecteur qui annonce `webm` (ou `mkv`) le reçoit tel quel. Le hub Python le prend pour un `mkv`, car ffprobe nomme les deux « matroska,webm », et l'envoie en remux à un lecteur qui n'annonce pas `mkv` (écart voulu). Le résumé gardé en base reste `mkv` des deux côtés : rien n'est à sonder de nouveau.
- La table des matières d'un epub lit les entités HTML non déclarées (`&nbsp;`…) avec la table de .NET ; une entité très rare peut s'y écrire autrement.
- Une archive ou un XML illisible donne le même statut (422, 404), mais pas toujours le même texte d'erreur que le hub Python.
- Scan : le texte d'une erreur système (« lecture impossible : … ») reprend le message de .NET, pas celui de Python. De même pour un `container.xml` ou un `.opf` mal formé, et pour une entrée de zip abîmée : le fichier est en erreur des deux côtés, avec un autre texte.
- Scan, cas limites de texte, non rencontrés dans les bancs. `ScanTextLimitsTests` compare au hub Python la clé de tri, le nettoyage, le pli, l'initiale, les blancs et les mots (chiffres hors du plan de base, séparateurs `\x1c` à `\x1f`, « İ », sigma final, « ß », ligatures) et les entités suivies d'emojis : mêmes valeurs. Reste non vérifié : les 38 expressions régulières du C# qui lisent un nombre par `\d` (saisons, épisodes, pistes, disques, années, tomes…) : le `\d` de .NET ne voit pas un chiffre hors du plan de base (« 𝟏 »), celui de Python si. Un dossier « Saison 𝟏 » est une saison pour le hub Python seulement. Écart gardé (décision du 29/12/2026) : un tel nom est invraisemblable dans une vraie médiathèque.
- Nombre écrit en texte (adresse, corps d'une requête, réglage) : le C# refuse les chiffres non latins (« ٣ », « ５ »), que le hub Python lit ; il accepte un nombre bordé d'un séparateur `\x1c` à `\x1f`, que le hub Python refuse.
- Scan : une trame ID3 compressée dont le flux zlib est tronqué peut être lue en partie par .NET, là où Python l'écarte ; là où le scan du hub Python s'arrête sur une exception (numéro de partie « inf »), le C# ne fait pas forcément pareil. Un `.mp3` dont l'en-tête ID3 fait moins de 6 octets arrête le scan du hub Python ; en C#, la piste garde l'erreur « étiquette ID3 tronquée » et le scan continue (écart voulu).
- Scan : un dossier « Saison N » dont le numéro dépasse 18 chiffres n'est pas une saison pour le C#. Le hub Python échoue en écrivant dans la base un numéro qui dépasse 64 bits.
- Playlist : un nom envoyé comme une liste ou un objet JSON s'écrit en JSON (`["a"]`), là où le hub Python l'écrit à sa façon (`['a']`).
- Scan : deux albums manquants de même année dont les titres ne diffèrent que par la casse ou les accents se rangent dans l'ordre où ils sont trouvés. Côté Python, cet ordre dépend du hachage.
- Les pages d'une base que les deux serveurs ont remplie ne sont pas rangées pareil (46 pages contre 47 dans `pages.py`, mêmes lignes) : l'ordre des écritures diffère. Une sauvegarde copie fidèlement la base de son serveur.
- Restauration : un fichier compressé abîmé dans l'archive est refusé avec « … : contenu illisible (archive abîmée) », là où le hub Python s'arrête sur une erreur de zlib (écart voulu). Un manifeste qui contient `NaN`, ou imbriqué sur plus de 64 niveaux, est refusé comme illisible, là où le hub Python l'accepte ; un caractère nul dans un chemin est refusé des deux côtés, avec un autre message. Aucun hub n'écrit de telles archives. Un refus ne modifie rien, des deux côtés.
- L'archive de sauvegarde n'a pas la même taille compressée : zlib d'un côté, le compresseur de .NET de l'autre. Ses membres, son manifeste et sa base sont les mêmes.
- La ligne de commande reproduit les messages d'argparse pour les erreurs courantes (argument manquant ou de trop, choix inconnu, valeur illisible), et l'aide (`-h`, `--help`), toujours sur 80 colonnes, là où le hub Python suit la largeur du terminal. Pas les abréviations d'options (`--li` pour `--limit`), refusées comme options inconnues, ni une option placée avant l'action (`user --foo list`), refusée avec un autre message.
- Les messages d'argparse sont ceux de Python 3.14.3 : `(choose from list, add)`. Python 3.14.11 remet les guillemets (`'list', 'add'`), d'où le seul écart de `commandes.py` sous Linux, et sous Windows avec Python 3.14.7.
- Sous Linux, la tâche « Affiches des demandes » du C# peut atteindre TMDB un peu plus tard que celle du hub Python : quand une autre demande arrive entre-temps, deux appels partent dans l'autre ordre. Les réponses, la base et le nombre d'appels restent les mêmes. Sept passes de `demandes.py` ont montré cet écart, la dernière non ; avec une demi-seconde entre deux demandes, il disparaît.
- À l'arrêt, le C# laisse 5 s aux envois et aux lectures en cours, puis les coupe et s'arrête proprement, `.part` effacé ; le hub Python est arrêté en force par Docker au bout de 10 s, et le `.part` d'un envoi en cours reste jusqu'au nettoyage (écart voulu).
- Un envoi refusé de la boîte de réception (`POST /api/inbox`) répond avec `Connection: close`, puis le C# lit et jette le reste du corps (5 s, 64 Mo au plus) avant de couper ; le hub Python ferme d'abord son côté de la connexion, puis lit et jette pareil. Même statut, même message. Quand un envoi lent est refusé en cours de route, Chrome a renvoyé le fichier une fois au hub Python, jusqu'à quatre fois au C# : chaque nouvel essai est refusé tout de suite, et le navigateur affiche le même message. Sous WebKit, quand trois fichiers partent d'un coup et que celui du milieu est refusé, le hub Python perd le troisième, le C# le garde (12 fois sur 12). Fermer l'écriture comme le hub Python a été essayé (`Socket.Shutdown` 100 ms après la réponse, Kestrel ne disant pas quand elle a quitté son tampon) puis retiré : sous charge (1 000 envois refusés, 64 à la fois), 5 à 9 réponses étaient perdues sous Windows, 3 sur 3 000 sous Linux en conteneur, contre 0 sans cette fermeture (2 000 envois sous Windows, 3 000 sous Linux ; le hub Python : 0 sur 1 000 sous Linux). Les essais sont `parity/charge.py` et `refus.py` ; rejoués le 25/12/2026 sous Windows et sous Linux, 0 réponse perdue sur 1 000 de chaque côté.
- Le conteneur du C# refuse de démarrer sans `HUB_PASSWORD` quand la base n'a aucun compte ; celui de media_hub ne regarde que la présence de `hub.db` et démarre alors ouvert à tout le réseau (écart voulu).
- Le conseil « crée un compte avec … » d'un serveur ouvert cite `media-hub-api user add` et non plus `python -m hub user add`.
- Sous Windows, ce que le serveur écrit au démarrage sort dans la page de code de la console (« S�ries » dans un journal redirigé) ; la ligne de commande et le JSON de `scan --dry-run` sont toujours en UTF-8.
- Un `Content-Length` mal formé est refusé par Kestrel avant la route : 400 sans corps. Le hub Python répond `{"error":"Content-Length illisible"}` (400), 413 « corps trop gros » pour une valeur énorme, prend la valeur vide pour 0, et accepte deux en-têtes, même différents, en gardant le premier. Kestrel est le plus prudent (deux longueurs différentes sont la forme d'une requête dissimulée) ; ni un navigateur ni VLC n'envoie ces en-têtes, et changer ce comportement demanderait un autre serveur HTTP.
- Deux restaurations `--replace` dans la même seconde visent le même dossier `avant-restauration-<seconde>` : la seconde est refusée des deux côtés sans rien déplacer, avec le message système de Python (« [WinError 183] … : '<chemin>' ») d'un côté, celui de .NET de l'autre.
- Tâches de fond : `GET /api/jobs` montre les 30 dernières tâches, et en plus toutes celles qui attendent ou tournent encore. Le hub Python s'arrête à 30 : une longue tâche suivie de 30 autres y quitte la liste avant d'avoir fini et peut être lancée en double (écart voulu).
- Réponse étrange de ffprobe : une durée ou une cadence infinie ou « nan » vaut 0 (inconnue), et un texte mal codé (moitié d'emoji, octet qui n'est pas de l'UTF-8) porte « � » ; la vidéo s'analyse et se lit. Le hub Python garde « NaN », qui n'est pas du JSON valide, et resonde la vidéo à chaque scan, ou compte la vidéo comme illisible (écart voulu).
- Une panne réseau autre qu'une connexion refusée ou coupée, un nom introuvable ou un délai dépassé garde le texte de .NET.
- Mot de passe tapé au clavier : le C# ignore les flèches, là où le hub Python ajoute leurs caractères au mot de passe. Sur Ctrl+C, et sur Ctrl+D à vide sous Linux, aucun compte n'est créé des deux côtés, avec le même code de sortie ; le hub Python affiche une trace d'erreur, le C# rien pour Ctrl+C et « saisie abandonnée. » pour Ctrl+D. Sous Linux, effacer un accent ou un emoji fait planter le hub Python (`UnicodeDecodeError`) quand le terminal n'a pas le réglage UTF-8 `IUTF8` ; le C# efface le caractère. Avec ce réglage, les deux font pareil. Sous Windows, Ctrl+U et Ctrl+W entrent dans le mot de passe des deux côtés.

## Non vérifié

- Depuis le retrait de l'interface (26/12/2026), les neuf bancs et l'essai de l'image lancée comme le service du compose sont rejoués sous Linux (voir « Sous Linux et en conteneur »), ainsi que `deploiement.py` (voir « Répétition du déploiement »). Les trois sont passés sur l'image du 27/12/2026 à 14 h, ainsi qu'un essai de lecture et `restes.py`. L'image complète est reconstruite et essayée le 26/12/2026 sur des volumes jetables : ni `.env`, ni base, ni archive, ni code source dedans ; refus sans base et sur une base sans compte, démarrage avec `HUB_PASSWORD` ou un compte existant ; connexion, scan, plan de lecture, image réduite, vidéo recopiée avec son converti et vidéo ré-encodée. Reconstruite le même jour avec la correction de l'AC-3 et de l'E-AC-3 recopiés : flux complets depuis le début et après un saut (`start`).
- La correction de la clé de tri du 29/12/2026 est dans l'image du 31/12/2026, mais son effet n'y est pas regardé, et `deploiement.py` n'est pas rejoué.
- Ce qui reste à regarder sur de vrais appareils (télé, VLC, Safari, téléphones) : voir la fin de « Dans un navigateur ».
- La bascule : l'image tourne sur le vrai NAS à côté de media_hub (voir « Sur le vrai NAS, à côté de media_hub »), mais `deploy/docker-compose.extrait.yml`, qui remplace media_hub, n'y est pas lancé, ni derrière le vrai tailscale. L'image n'est construite que pour amd64.
- Sur le NAS : les sous-titres dans une vraie application, plus de deux `.epub`, la musique autre que MP3 et FLAC, dans la boîte de réception un disque plein, un envoi depuis l'extérieur et l'effacement d'un `.part` de plus d'un jour, le bot Discord, le scan d'un `.epub` modifié, renommé ou supprimé, une coupure de courant, une mise à jour de l'image qui migre la base.
- La saisie du mot de passe tapée à la main, ou depuis le shell du NAS.
- Les services extérieurs depuis le NAS : les réessais quand MusicBrainz refuse une demande (le journal ne montre que les échecs définitifs).
