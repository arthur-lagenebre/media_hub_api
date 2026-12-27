# Les tâches de fond

## La file

Une seule tâche tourne à la fois, dans l'ordre d'arrivée. Demander une tâche déjà en attente ou en cours rend celle-ci au lieu d'en créer une autre.

```mermaid
%%{init: {"flowchart": {"wrappingWidth": 460}}}%%
flowchart LR
  boot["Démarrage"]
  timer["HUB_AUTOSCAN_HOURS"]
  admin["Administrateur"]
  compte["Demande d'un compte"]

  subgraph file["JobQueue"]
    scan["Scan"]
    probe["Analyse des vidéos<br/>ffprobe"]
    enrich["Enrichissement<br/>séries, sagas, personnes, artistes"]
    clean["Fichiers parasites<br/>compter ou supprimer"]
    posters["Affiches des demandes"]
  end

  boot -- "bibliothèque jamais scannée" --> scan
  boot -- "vidéos à analyser" --> probe
  timer -- "si aucune autre tâche<br/>que l'analyse" --> scan
  admin -- "POST /api/scan" --> scan
  admin -- "POST /api/enrich..." --> enrich
  admin -- "POST /api/cleanup" --> clean
  compte -- "POST /api/requests<br/>film ou série, avec une clé TMDB" --> posters
  scan -- "ensuite" --> probe
  probe -. "une autre tâche attend :<br/>s'arrête et se remet en file" .-> probe
```

Choisir à la main une fiche TMDB ou MusicBrainz ne passe pas par la file : la requête attend la réponse du service.

```mermaid
stateDiagram-v2
  [*] --> waiting : mise en file
  waiting --> running : son tour
  running --> done : finie, avec son bilan
  running --> failed : erreur, écrite au journal
  done --> [*]
  failed --> [*]
```

Les tâches vivent en mémoire : un redémarrage les oublie. Une tâche qui échoue n'arrête pas les suivantes.

## Le scan d'une bibliothèque

```mermaid
%%{init: {"flowchart": {"wrappingWidth": 460}}}%%
flowchart TD
  start(["Scan"]) --> exists{"Le dossier<br/>existe ?"}
  exists -- "non" --> keep["Rien n'est changé,<br/>l'erreur est dans le bilan"]
  exists -- "oui" --> read["Lire les dossiers ; un fichier dont la taille<br/>et la date n'ont pas bougé n'est pas relu"]
  read --> empty{"Vide, alors qu'elle<br/>avait des fichiers ?"}
  empty -- "oui : volume démonté ?" --> keep
  empty -- "non" --> edits["Réappliquer les corrections d'albums"]
  edits --> replace

  subgraph transaction["Une transaction"]
    replace["Remplacer les items et entries<br/>de la bibliothèque"]
    replace --> probes["Garder le résumé ffprobe<br/>des fichiers inchangés"]
    probes --> orphans["Retirer les progressions de fichiers<br/>disparus, vieilles de plus de 90 jours"]
  end

  orphans --> date["Noter les albums manquants (musique)<br/>et la date du scan"]
  date --> bot["Musique : le bot Discord relit sa bibliothèque"]
  bot --> probe(["Mettre en file l'analyse des vidéos restantes"])
```
