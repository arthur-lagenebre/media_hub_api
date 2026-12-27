"""Compare le scan de media_hub_api (`scan --dry-run`, qui n'écrit rien) à celui du hub Python, appelé ici sans écrire, sur la même médiathèque et la même base.

Deux passes : avec ce que la base sait déjà (fichiers repris), puis comme un premier scan (`--fresh` : tout est relu). Les lignes de items et de entries, le JSON de leurs colonnes de texte, les valeurs de kv et les comptes de fichiers lus et repris doivent être identiques.
`seed` pose dans kv ce qu'un scan relit sans le lire sur le disque : des corrections d'albums et des fiches d'enrichissement, valables ou non.
"""
import hashlib, json, os, sqlite3, subprocess


def seed(db_path):
    """Corrections d'albums (`edit:`) et fiches d'enrichissement (`enrich:`), comme l'interface et l'enrichissement les écrivent, plus quelques-unes qui ne valent rien."""
    from hub.db import make_id
    values = {
        f"edit:musique:{make_id('musique', 'Daft Punk/2001 - Discovery')}": {"title": " Discovery (édition) ", "year": "2002", "genres": ["House", "Disco", "House"], "label": "Virgin", "type": ["album", "compilation"]},
        f"edit:musique:{make_id('musique', 'Artiste B/2005 - Double')}": {"year": "abc", "type": ["inconnu"], "poster": "x", "label": None},
        f"edit:musique:{make_id('musique', 'Artiste B/2010 - En MP3')}": {"genres": [], "type": []},
        f"edit:musique:{make_id('musique', 'Rien/Nulle part')}": {"title": "Fantôme"},
        f"edit:musique:{make_id('musique', 'Compilations/2003 - Melange')}": "pas un objet",
        f"enrich:series:{make_id('series', 'Dark')}": {"title": "Dark (TMDB)", "year": "2017", "summary": "Résumé TMDB.", "genres": ["Drame", "Mystère"], "tmdb": 70523, "rating": 8.4, "networks": ["Netflix"]},
        f"enrich:films:{make_id('films', 'Inception (2010)/Inception (2010).mkv')}": {"tmdb_rating": {"tmdb": 27205, "vote": 8.4, "count": 36000, "at": 1700000000}},
        f"enrich:films:{make_id('films', '_DC/1 - Man of Steel.mkv')}": {"tmdb_rating": {"tmdb": 1, "vote": 7.1}},
        f"enrich:films:{make_id('films', '_DC/2 - Batman v Superman.mkv')}": {"tmdb_rating": [209112]},
    }
    db = sqlite3.connect(db_path)
    with db:
        for key, value in values.items():
            db.execute("INSERT OR REPLACE INTO kv(key, value) VALUES(?, ?)", (key, json.dumps(value, ensure_ascii=False)))
        db.execute("INSERT OR REPLACE INTO kv(key, value) VALUES(?, ?)", (f"edit:musique:{make_id('musique', 'Artiste B/2012 - Abime')}", "{pas du json"))
    db.close()


def python_scan(db, cfg, fresh):
    """Le bilan de chaque bibliothèque tel que scan_library l'écrirait, sans rien écrire."""
    from hub.scan import SCANNERS, edits, enriched_for
    out = []
    for lib in cfg.libraries:
        if not lib.path.is_dir():
            out.append({"lib": lib.id, "error": "dossier introuvable", "items": 0, "entries": 0})
            continue
        known = {} if fresh else db.known_entries(lib.id)
        items, entries, counts = SCANNERS[lib.kind](lib, known, enriched_for(db, lib.id))
        if not items and known:
            out.append({"lib": lib.id, "error": "dossier vide : volume démonté ? rien n'a été retiré", "items": 0, "entries": 0})
            continue
        out.append({"lib": lib.id, "items": edits.apply_all(items, edits.of_library(db, lib.id)), "entries": entries, "kv": getattr(counts, "kv", {}), "read": counts.read, "reused": counts.reused})
    return out


def typed(value):
    """La valeur avec ses types : 1 et 1.0, True et 1 ne se confondent pas."""
    return json.dumps(value, ensure_ascii=False, sort_keys=False)


def differences(python, csharp, label):
    found = []
    left, right = {s["lib"]: s for s in python}, {s["lib"]: s for s in csharp}
    for lib in sorted(set(left) | set(right)):
        a, b = left.get(lib), right.get(lib)
        if a is None or b is None:
            found.append(f"{label} {lib} : présente d'un seul côté")
            continue
        for key in sorted(set(a) | set(b)):
            if key in ("items", "entries") and isinstance(a.get(key), list) and isinstance(b.get(key), list):
                rows_a, rows_b = a[key], b[key]
                if [r["id"] for r in rows_a] != [r["id"] for r in rows_b]:
                    found.append(f"{label} {lib} {key} : ordre ou ensemble différent\n  Python {[r.get('rel') or r.get('title') for r in rows_a]}\n  C#     {[r.get('rel') or r.get('title') for r in rows_b]}")
                    continue
                for ra, rb in zip(rows_a, rows_b):
                    for column in list(ra) + [c for c in rb if c not in ra]:
                        if typed(ra.get(column, "<absent>")) != typed(rb.get(column, "<absent>")):
                            found.append(f"{label} {lib} {key} {ra.get('rel') or ra.get('title')} · {column}\n  Python {typed(ra.get(column, '<absent>'))}\n  C#     {typed(rb.get(column, '<absent>'))}")
            elif typed(a.get(key)) != typed(b.get(key)):
                found.append(f"{label} {lib} · {key}\n  Python {typed(a.get(key))}\n  C#     {typed(b.get(key))}")
    return found


def compare(api, data, srv, kinds=None):
    """[écarts] entre les deux scans de la médiathèque `srv`, la base étant celle de `data` (ouverte en lecture par l'API, par Database côté Python)."""
    from hub import config
    from hub.db import Database
    env = {**os.environ, "HUB_SRV": str(srv), "HUB_DATA": str(data)}
    env.pop("HUB_LIBRARIES", None)
    cfg = config.load(env)
    cfg.libraries[:] = [lib for lib in cfg.libraries if kinds is None or lib.kind in kinds]
    db = Database(data / "hub.db")
    files = lambda: {p.name: hashlib.sha256(p.read_bytes()).hexdigest() for p in sorted(data.glob("hub.db*"))}
    before = files()
    found, count = [], 0
    for fresh in (False, True):
        csharp = []
        for lib in cfg.libraries:
            done = subprocess.run([*api, *(["--"] if "run" in api and "--" not in api else []), "scan", "--dry-run", "--library", lib.id, *(["--fresh"] if fresh else [])], env=env, capture_output=True)
            if done.returncode:
                raise SystemExit(f"scan --dry-run a échoué ({done.returncode}) : {done.stderr.decode('utf-8', 'replace')[-2000:]}")
            csharp += json.loads(done.stdout.decode("utf-8"))["libraries"]
        python = python_scan(db, cfg, fresh)
        count += sum(len(s.get("items") or []) + len(s.get("entries") or []) for s in python)
        found += differences(python, csharp, "premier scan" if fresh else "scan suivant")
    if files() != before:
        found.append("la base a changé pendant les scans à blanc")
    return found, count
