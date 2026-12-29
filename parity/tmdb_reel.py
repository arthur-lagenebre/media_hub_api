"""Le vrai TMDB : les deux hubs, chacun sur sa copie de la médiathèque factice, appellent eux-mêmes api.themoviedb.org et image.tmdb.org avec la clé du .env de media_library. APPELLE INTERNET : à ne lancer qu'avec l'accord du propriétaire.

    python parity/tmdb_reel.py --hub ../media_hub --api "src/bin/Release/net10.0/media-hub-api.exe" [--image media_hub_api:local]

--image lance le C# dans cette image Docker, sous le compte 1000:1000 et sans capacité, comme sur le NAS (le conteneur de musicbrainz_reel.py). Les identifiants de personnes ne sont alors pas posés sur Inception, ni d'un côté ni de l'autre : la base du conteneur est dans un volume.

Comparés, comme dans enrich.py : réponses des séries, des sagas, des personnes et de la recherche des demandes, journaux des tâches, tables items et kv (heures masquées), affiches et photos sous HUB_DATA/tmdb.
Le C# passe avant le hub Python à chaque étape. La clé n'est jamais affichée : toute la sortie passe par un filtre qui la remplace par <clé>.
"""
import argparse, hashlib, json, os, shlex, shutil, sqlite3, sys, tempfile, time
from pathlib import Path
from urllib.parse import quote

sys.path.insert(0, str(Path(__file__).parent))
import jobs
from cleanup import remove_tree
from enrich import disk, kv, plant
from jobs import ADMIN, Server, masked
from musicbrainz_reel import Container

DARK, INCEPTION, INTERSTELLAR, NOLAN = 70523, 27205, 157336, 525


class Scrub:
    """Une sortie qui remplace la clé par <clé> avant d'écrire."""

    def __init__(self, out, key):
        self.out, self.key = out, key

    def write(self, text):
        return self.out.write(text.replace(self.key, "<clé>"))

    def flush(self):
        self.out.flush()


def tmdb_key(hub):
    """TMDB_KEY du .env de media_library (à côté de media_hub, ou HUB_REPO), sans l'afficher."""
    repo = Path(os.environ.get("HUB_REPO") or Path(hub).resolve().parent / "media_library")
    for env in (repo / ".env", repo.parent / ".env"):
        if env.is_file():
            for line in env.read_text(encoding="utf-8").splitlines():
                name, _, value = line.partition("=")
                if name.strip() == "TMDB_KEY" and value.strip().strip("\"'"):
                    return value.strip().strip("\"'")
    raise SystemExit(f"pas de TMDB_KEY dans {repo / '.env'}")


def steps(ids):
    """(nom, méthode, chemin, corps, jeton) ; `wait` : attendre la fin des tâches et comparer leurs journaux."""
    d = f"/api/item/{ids['dark']}/tmdb"
    yield "séries", "POST", "/api/enrich", {"lib": "series"}, "wait"
    yield "série enrichie", "GET", f"/api/item/{ids['dark']}", None, "admin"
    yield "recherche", "GET", f"{d}?q=Dark", None, "admin"
    yield "recherche accentuée", "GET", f"{d}?q=Le%20Bureau%20des%20l%C3%A9gendes", None, "admin"
    yield "recherche sans résultat", "GET", f"{d}?q=Zzqxv%20introuvable%209871", None, "admin"
    yield "choix par adresse", "POST", d, {"tmdb": f"https://www.themoviedb.org/tv/{DARK}-dark"}, "admin"
    yield "série choisie", "GET", f"/api/item/{ids['dark']}", None, "admin"
    yield "choix retiré", "POST", d, {"tmdb": None}, "admin"
    yield "sagas ajoutées", "POST", "/api/sagas/add", {"name": "Nolan", "films": [INCEPTION, INTERSTELLAR]}, "admin"
    yield "sagas", "POST", "/api/enrich", {"lib": "films"}, "wait"
    yield "bibliothèque de films", "GET", "/api/library/films", None, "admin"
    yield "film Inception", "GET", f"/api/item/{ids['inception']}", None, "admin"
    yield "personne", "POST", "/api/enrich/person", {"name": "Christopher Nolan"}, "wait"
    yield "fiche de la personne", "GET", "/api/person?name=Christopher%20Nolan", None, "admin"
    yield "personnes", "POST", "/api/enrich/people", {}, "wait"
    for q, kind in (("Inception", "movie"), ("Dark", "show"), ("Amélie", ""), ("千と千尋の神隠し", "movie"), ("Zzqxv introuvable 9871", "")):
        yield f"demande : recherche « {q} » {kind}", "GET", f"/api/requests/search?q={quote(q)}" + (f"&kind={kind}" if kind else ""), None, "user"
    yield "demande d'un film", "POST", "/api/requests", {"kind": "movie", "tmdb": INTERSTELLAR}, "user"
    yield "demande d'une série", "POST", "/api/requests", {"kind": "show", "tmdb": 1396}, "user"
    yield "liste des demandes", "GET", "/api/requests", None, "admin"
    yield "affiche d'un film manquant", "GET", f"/img/film/{INTERSTELLAR}?w=160", None, "admin"
    yield "photo de la personne", "GET", f"/img/person/{NOLAN}?w=160", None, "admin"


def main():
    args = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    args.add_argument("--hub", required=True)
    args.add_argument("--api", required=True)
    args.add_argument("--image", help="l'image Docker où lancer le C#")
    args = args.parse_args()
    hub, key = Path(args.hub).resolve(), tmdb_key(args.hub)
    sys.stdout.reconfigure(errors="backslashreplace")
    sys.stdout = sys.stderr = Scrub(sys.stdout, key)
    api = shlex.split(args.api)
    api[0] = str(Path(shutil.which(api[0]) or api[0]).resolve())
    root = Path(tempfile.mkdtemp(prefix="tmdb-"))
    gaps, count, servers = [], 0, {}

    def start(side):
        command, cwd = ([sys.executable, "-m", "hub"], hub) if side == "py" else (api, None)
        return Server(side, command, cwd, root, {"HUB_DATA": str(root / side / "data"), "HUB_SRV": str(root / side / "srv"), "HUB_PASSWORD": ADMIN, "TMDB_KEY": key})

    def check(name, left, right):
        nonlocal count
        count += 1
        left, right = masked(left, srv["py"]), masked(right, srv["cs"])
        if left != right:
            gaps.append(name)
            print(f"DIFFÉRENT  {name}\n  Python {json.dumps(left, ensure_ascii=False, default=repr)[:2500]}\n  C#     {json.dumps(right, ensure_ascii=False, default=repr)[:2500]}", flush=True)

    try:
        jobs.build(root / "srv", hub)
        for side in ("py", "cs"):
            shutil.copytree(root / "srv", root / side / "srv", copy_function=shutil.copy2)
        for side in ("cs", "py"):
            if side == "cs" and args.image:
                servers[side] = Container(args.image, root / "cs" / "srv", root, key)
                continue
            servers[side] = start(side)
            if not args.image:
                servers[side].idle()
                servers[side].stop()
                plant(root / side / "data")
                servers[side] = start(side)
        py, cs = servers["py"], servers["cs"]
        srv = {"py": root / "py" / "srv", "cs": Path("/srv")} if args.image else {"py": root / "py", "cs": root / "cs"}
        data = lambda side: (Path(cs.database()).parent if args.image else root / "cs" / "data") if side == "cs" else root / "py" / "data"
        for side in (cs, py):
            side.idle()
            status, made = side.send("POST", "/api/users", {"name": "lecteur", "password": "mot de passe lecteur"})
            assert status == 201, made
            side.send("POST", f"/api/user/{made['id']}/request", {"request": True})
            side.reader = made["id"]          # tiré au hasard par chaque hub : masqué dans les réponses
            side.user = side.send("POST", "/api/token", {"user": "lecteur", "password": "mot de passe lecteur"})[1]["token"]
        conn = sqlite3.connect(f"file:{root / 'py' / 'data' / 'hub.db'}?mode=ro", uri=True)
        ids = {"dark": conn.execute("SELECT id FROM items WHERE title='Dark'").fetchone()[0], "inception": conn.execute("SELECT id FROM items WHERE title='Inception'").fetchone()[0]}
        conn.close()
        statuses = {}
        for name, method, path, body, token in steps(ids):
            replies = {}
            for side in (cs, py):
                side.idle()          # une demande lance la tâche « Affiches des demandes » : la liste suivante attend sa fin
                started = time.time()
                status, reply = side.send(method, path, body, side.user if token == "user" else "admin")
                if token == "wait":
                    side.idle()
                    if isinstance(reply, dict) and isinstance(reply.get("job"), dict):
                        reply["job"]["status"] = reply["job"]["started"] = "<selon l'instant>"
                replies[side.label] = (status, hashlib.sha1(reply).hexdigest() if isinstance(reply, bytes) else json.loads(json.dumps(reply).replace(side.reader, "<lecteur>")))
                print(f"  {side.label} {status} {time.time() - started:.1f} s  {name} : {json.dumps(replies[side.label][1], ensure_ascii=False)[:200]}", flush=True)
            statuses[replies["py"][0]] = statuses.get(replies["py"][0], 0) + 1
            check(f"{name} : {method} {path[:80]}", replies["py"], replies["cs"])
            if token == "wait":
                check(f"{name} : journaux des tâches", *(side.send("GET", "/api/jobs?log=1") for side in (py, cs)))
        print("réponses du hub Python : " + ", ".join(f"{n} en {status}" for status, n in sorted(statuses.items())))
        kept = {side: data(side) for side in ("py", "cs")}
        left, right = kv(kept["py"]), kv(kept["cs"])
        for table in left:
            check(f"table {table}", left[table], right[table])
        check("fichiers sous HUB_DATA", disk(kept["py"]), disk(kept["cs"]))
        print(f"fichiers sous HUB_DATA : {len(disk(kept['py']))} (Python), {len(disk(kept['cs']))} (C#)")
    finally:
        for side in servers.values():
            side.stop()
        remove_tree(root)
    print(f"tmdb_reel : {count} comparaisons, {len(gaps)} écart(s)")
    return 1 if gaps else 0


if __name__ == "__main__":
    sys.exit(main())
