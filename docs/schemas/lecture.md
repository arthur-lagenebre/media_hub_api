# La lecture d'une vidéo

## L'échange

```mermaid
sequenceDiagram
  participant L as Lecteur
  participant S as Serveur
  participant B as hub.db
  participant F as ffmpeg, ffprobe
  L->>S: POST /api/play/{id} (capacités, piste audio, débit, hauteur)
  S->>B: fichier, droit de lire, résumé ffprobe
  opt pas encore de résumé
    S->>F: ffprobe
    F-->>S: pistes, codecs, durée
    S->>B: garder le résumé
  end
  S-->>L: le plan : mode, adresse, pistes, sous-titres, reprise, suite
  alt mode direct
    L->>S: GET /media/{id}/file (avec Range)
    S-->>L: le fichier tel quel
  else mode remux ou transcode
    opt remux, pour partir d'un instant précis
      L->>S: GET /api/play/{id}/start?t=
      S-->>L: l'image clé d'où part vraiment le flux
    end
    L->>S: GET /media/{id}/stream?m=...&start=
    S->>F: ffmpeg
    F-->>S: MP4 fragmenté
    S-->>L: le flux, sans taille ni Range
  end
  L->>S: GET /api/subs/{id}/{piste}
  S-->>L: WebVTT ou PGS
  loop pendant la lecture
    L->>S: POST /api/progress (position)
    S->>B: position, et vu à partir de 92 %
  end
```

## Le choix du mode

```mermaid
%%{init: {"flowchart": {"wrappingWidth": 460}}}%%
flowchart TD
  start(["Fichier et capacités du lecteur"]) --> video{"Image lisible ?<br/>codec, 10 bits, HDR"}
  video -- "non" --> transcode
  video -- "oui" --> limits{"Hauteur et débit<br/>dans les limites ?"}
  limits -- "non" --> transcode["<b>transcode</b><br/>image en H.264, son en AAC"]
  limits -- "oui" --> rest{"Conteneur lu, son lisible<br/>et piste audio par défaut ?"}
  rest -- "oui" --> direct["<b>direct</b><br/>fichier tel quel"]
  rest -- "non" --> remux["<b>remux</b><br/>image recopiée ; son recopié<br/>s'il est lisible, sinon en AAC"]
  transcode --> slot{"Une place parmi<br/>HUB_MAX_STREAMS ?"}
  remux --> slot
  slot -- "non" --> busy["503"]
  slot -- "oui" --> stream(["Flux ffmpeg"])
  classDef refus fill:#fee2e2,stroke:#dc2626,color:#7f1d1d
  class busy refus
```

Le plan se calcule sans prendre de place : le 503 arrive à l'ouverture du flux. Sans ffmpeg, `/stream` répond 501.
