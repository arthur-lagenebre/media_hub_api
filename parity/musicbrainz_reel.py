"""Le vrai MusicBrainz : les deux hubs lui posent les mêmes questions (recherche, fiches, erreurs) sur la médiathèque factice, à laquelle s'ajoutent des artistes connus. APPELLE INTERNET : à ne lancer qu'avec l'accord du propriétaire.

    python parity/musicbrainz_reel.py --hub ../media_hub --api "src/bin/Release/net10.0/media-hub-api.exe" [--direct [--image media_hub_api:local]]

Avec --direct, pas de relais : chaque hub appelle lui-même MusicBrainz, Wikidata et Wikipédia en HTTPS, avec son vrai `User-Agent` (l'adresse du dépôt de media_hub). --image lance le C# dans cette image Docker, sous le compte 1000:1000 et sans capacité, comme sur le NAS. Sans --direct, les hubs passent par un relais de la boucle locale, qui ne laisse sortir que musicbrainz.org : au plus une requête toutes les 1,5 s, chaque question posée une seule fois (la réponse sert aux deux hubs), et un `User-Agent` neutre
à la place de celui du hub, qui nomme le dépôt de son auteur. Wikidata et Wikipédia reçoivent un 404 du relais, TMDB n'a pas de clé. Le HTTPS de .NET vers MusicBrainz n'est alors pas essayé.
"""
import argparse, collections, http.server, json, os, random, shlex, shutil, sqlite3, subprocess, sys, tempfile, threading, time, urllib.error, urllib.request
from pathlib import Path
from urllib.parse import quote

sys.path.insert(0, str(Path(__file__).parent))
from cleanup import remove_tree
from jobs import ADMIN, Server, free_port
from restes import Bench

HOST, AGENT, SPACING = "musicbrainz.org", "parity-test/1.0", 1.5
# (nom, identifiant MusicBrainz) : groupe, artiste solo, orchestre, artiste spécial, identifiant qui n'existe pas
KNOWN = [("Daft Punk", "056e4f3e-d505-4dad-8ec1-d04f521cbb56"), ("Björk", "87c5dedd-371d-4a53-9f7f-80522fb7f3cb"), ("Radiohead", "a74b1b7f-71a5-4011-9441-d0b5e4122711"), ("Various Artists", "89ad4ac3-39f7-470e-963a-56509c546377"),
         ("Fantome", "12345678-1234-4234-8234-123456789abc")]
SEARCHES = ["Daft Punk", "björk", "Sigur Rós", "AC/DC", "Guns N' Roses", '"Weird Al" Yankovic', "椎名林檎", "Artiste zzqxv introuvable 9871"]


class Relay:
    """GET /<hôte>/<chemin> : transmis à musicbrainz.org, réponse gardée ; tout autre hôte est refusé sans sortir."""

    def __init__(self):
        self.kept, self.real, self.blocked, self.seen, self.lock, self.last = {}, [], [], [], threading.Lock(), 0.0
        self.served = collections.Counter()          # (hub, statut) des réponses venues droit de MusicBrainz, pas de la mémoire du relais
        self.url = {side: self._listen(side) for side in ("py", "cs")}

    def _listen(self, side):
        relay = self

        class Handler(http.server.BaseHTTPRequestHandler):
            protocol_version = "HTTP/1.1"

            def do_GET(self):
                host, _, rest = self.path.lstrip("/").partition("/")
                relay.seen.append((host, "/" + rest, self.headers.get("User-Agent"), self.headers.get("Accept")))
                status, reason, headers, body = relay.answer(side, host, "/" + rest)
                self.send_response(status, reason)
                for name, value in {**headers, "Content-Length": str(len(body))}.items():
                    self.send_header(name, value)
                self.end_headers()
                self.wfile.write(body)

            def log_message(self, *args):
                pass

        server = http.server.ThreadingHTTPServer(("127.0.0.1", 0), Handler)
        server.handle_error = lambda request, address: None
        threading.Thread(target=server.serve_forever, daemon=True).start()
        return f"http://127.0.0.1:{server.server_address[1]}"

    def answer(self, side, host, path):
        if host != HOST or not path.startswith("/ws/2/artist/"):
            self.blocked.append(host)
            return 404, "Not Found", {}, b"{}"
        with self.lock:
            if path not in self.kept:
                time.sleep(max(0, self.last + SPACING - time.monotonic()))
                started = time.monotonic()
                try:
                    with urllib.request.urlopen(urllib.request.Request(f"https://{HOST}{path}", headers={"User-Agent": AGENT, "Accept": "application/json"}), timeout=30) as r:
                        found = r.status, r.reason, r.headers, r.read()
                except urllib.error.HTTPError as e:
                    found = e.code, e.reason, e.headers, e.read()
                self.last = time.monotonic()
                status, reason, headers, body = found
                self.served[side, status] += 1
                self.real.append((status, len(body), round(self.last - started, 2), path))
                reply = status, reason, {k: headers[k] for k in ("Content-Type", "Retry-After") if headers[k]}, body
                if status in (429, 503):
                    return reply          # le hub réessaie : la question repart, toujours espacée
                self.kept[path] = reply
            return self.kept[path]


def docker(*args, env=None):
    return subprocess.run(["docker", *args], check=True, capture_output=True, text=True, encoding="utf-8", env=env).stdout.strip()


class Container(Server):
    """Le C# dans son image : /data dans un volume à part, la médiathèque en lecture seule. `key` : la clé TMDB, passée par l'environnement de docker, jamais sur sa ligne de commande."""

    def __init__(self, image, srv, root, key=""):
        self.label, self.port, self.root, self.dir, self.name = "cs", free_port(), root, Path("/"), f"musicbrainz-essai-{os.getpid()}"
        docker("volume", "create", self.name)
        try:
            docker("run", "--rm", "--user", "0", "-v", f"{self.name}:/data", "--entrypoint", "chown", image, "1000:1000", "/data")
            docker("run", "-d", "--name", self.name, "--user", "1000:1000", "--cap-drop", "ALL", "--security-opt", "no-new-privileges:true", "-p", f"127.0.0.1:{self.port}:8080", "-e", f"HUB_PASSWORD={ADMIN}",
                   "-e", "HUB_INBOX_KEEP_FREE=0", "-e", "TMDB_KEY", "-v", f"{self.name}:/data", "-v", f"{srv}:/srv:ro", image, env={**os.environ, "TMDB_KEY": key})
            for _ in range(150):
                try:
                    self.token = self.send("POST", "/api/token", {"user": "admin", "password": ADMIN}, token=None)[1]["token"]
                    break
                except OSError:
                    time.sleep(0.2)
            else:
                raise SystemExit("le conteneur n'écoute pas\n" + docker("logs", self.name))
            self.idle()
        except BaseException:
            self.stop()
            raise

    def database(self):
        """La base du conteneur et son journal, copiés sur l'hôte."""
        out = Path(tempfile.mkdtemp(dir=self.root))
        docker("cp", f"{self.name}:/data/.", str(out))
        return out / "hub.db"

    def stop(self):
        if self.name:
            for args in (("stop", self.name), ("rm", "-f", "-v", self.name), ("volume", "rm", "-f", self.name)):
                subprocess.run(["docker", *args], capture_output=True)
            self.name = None


def sheets(server):
    base = server.database() if isinstance(server, Container) else server.dir / "data" / "hub.db"
    conn = sqlite3.connect(base) if isinstance(server, Container) else sqlite3.connect(f"file:{base}?mode=ro", uri=True)
    rows = {k: json.loads(v) for k, v in conn.execute("SELECT key, value FROM kv WHERE key LIKE 'artist:%' ORDER BY key")}
    ids = dict(conn.execute("SELECT grp, id FROM items WHERE type='album' ORDER BY id"))
    conn.close()
    return rows, ids


def play(bench, relay):
    py, cs = bench.pair({}, relay.url)
    try:
        bench.accounts(py, cs)
        libs = py.send("GET", "/api/library/musique")[1]
        artists = {}
        for item in libs["items"]:
            meta = py.send("GET", f"/api/item/{item['id']}")[1]
            who = (meta.get("item") or meta)
            if who.get("artist_id"):
                artists[who.get("artist") or item["title"]] = who["artist_id"]
        print("artistes :", artists)
        # Le C# d'abord : c'est lui qui reçoit les réponses de MusicBrainz, 503 et réessais compris ; le hub Python les relit ensuite dans la mémoire du relais.
        for side in (cs, py):
            assert side.send("POST", "/api/enrich", {"lib": "musique"})[0] in (200, 202)
            side.idle()
        bench.logs(py, cs, "fiches")
        log = py.send("GET", "/api/jobs?log=1")[1]
        print(json.dumps(next(j for j in log["jobs"] if j["result"] and "enriched" in json.dumps(j["result"])), ensure_ascii=False))
        left, right = sheets(py)[0], sheets(cs)[0]
        bench.check("fiches : ce que garde la base", left, right)
        print("fiches gardées :", {k[7:15]: sorted(v["info"]) for k, v in left.items()})
        for name, ident in artists.items():
            bench.both(py, cs, f"page de {name}", "GET", f"/api/artist/musique/{ident}")
        first = next(iter(artists.values()))
        for text in SEARCHES:
            q = quote(text)
            cs.send("GET", f"/api/artist/musique/{first}/musicbrainz?q={q}")
            status, found = bench.both(py, cs, f"recherche « {text} »", "GET", f"/api/artist/musique/{first}/musicbrainz?q={q}")[0]
            print(f"  « {text} » : {status}, {json.dumps(found, ensure_ascii=False)[:230]}")
            bench.both(py, cs, f"demande « {text} »", "GET", f"/api/requests/artists?q={q}", token="lecteur")
        for name, mbid in (KNOWN[2], KNOWN[4], ("Sigur Rós", "f6f2326f-6b25-4170-b89d-e235b25508e8")):
            cs.send("POST", f"/api/artist/musique/{first}/musicbrainz", {"mbid": mbid})
            print("  choisir :", bench.both(py, cs, f"choisir {mbid[:8]}", "POST", f"/api/artist/musique/{first}/musicbrainz", {"mbid": mbid})[0])
            bench.both(py, cs, f"page après {mbid[:8]}", "GET", f"/api/artist/musique/{first}")
            print("  demander :", str(bench.both(py, cs, f"demander {mbid[:8]}", "POST", "/api/requests", {"kind": "artist", "mbid": mbid, "name": name}, token="lecteur")[0])[:300])
        bench.check("fiches à la fin", sheets(py)[0], sheets(cs)[0])
    finally:
        for s in (py, cs):
            s.stop()


def patient(side, path, token="admin"):
    """Une recherche réelle : MusicBrainz répond 503 par vagues de quelques secondes, plus longues que les quatre essais des hubs ; on redemande alors (compté), après une pause au hasard pour ne pas suivre ses vagues.
    Le score et l'ordre sont ôtés : MusicBrainz lui-même les change d'un appel à l'autre (un point d'écart, deux voisins inversés)."""
    for turn in range(5):
        time.sleep(random.uniform(1.5, 5))
        status, found = side.send("GET", path, token=getattr(side, "tokens", {}).get(token, token))
        if status not in (502, 503):
            break
    for row in found.get("results", []):
        row.pop("score", None)
    if "results" in found:
        found["results"].sort(key=lambda row: row["mbid"])
    return (status, found), turn


def direct(bench, image=None):
    """Sans relais : le C# puis le hub Python posent chacun leurs questions aux vrais sites."""
    py, cs = bench.pair({"HUB_REPO": str(bench.root)}, proxy="")
    try:
        if image:
            cs.stop()
            cs = Container(image, cs.dir / "srv", bench.root)
        bench.accounts(py, cs)
        for side in (cs, py):
            started = time.time()
            side.send("POST", "/api/enrich", {"lib": "musique"})
            side.idle()
            job = side.send("GET", "/api/jobs?log=1")[1]["jobs"][0]
            print(f"{side.label} : {time.time() - started:.0f} s, {job['result']}", *job["log"], sep="\n    ", flush=True)
        if image:          # le scan du démarrage ne voit pas les noms de fichiers comme sous Windows : seule la tâche des fiches est comparée
            bench.check("direct : journal des fiches", *([(j["label"], j["status"], j["result"], j["log"]) for j in side.send("GET", "/api/jobs?log=1")[1]["jobs"][:1]] for side in (py, cs)))
        else:
            bench.logs(py, cs, "direct : fiches")
        left, right = sheets(py)[0], sheets(cs)[0]
        bench.check("direct : ce que garde la base", left, right)
        for key, kept in right.items():
            info = kept["info"]
            print(f"  C# {key[7:15]} : {info['type']}, {info['area']}, {len(info['members'])} membre(s), {len(info['links'])} lien(s), résumé : {json.dumps(info['wiki'], ensure_ascii=False)[:170]}")
        artists = {i["artist"]: i["artist_id"] for x in cs.send("GET", "/api/library/musique")[1]["items"] for i in [cs.send("GET", f"/api/item/{x['id']}")[1]] for i in [i.get("item") or i] if i.get("artist_id")}
        for name in ("Björk", "Daft Punk", "Radiohead"):
            bench.both(py, cs, f"direct : page de {name}", "GET", f"/api/artist/musique/{artists[name]}")
        for text in ("Sigur Rós", "AC/DC", "椎名林檎"):
            (right, again), (left, more) = (patient(side, f"/api/artist/musique/{artists['Björk']}/musicbrainz?q={quote(text)}") for side in (cs, py))
            print(f"  « {text} » : C# {right[0]} ({again} échec(s) avant), Python {left[0]} ({more} avant), {json.dumps(right[1], ensure_ascii=False)[:150]}")
            bench.check(f"direct : recherche « {text} »", left, right)
        (right, _), (left, _) = (patient(side, f"/api/requests/artists?q={quote('Sigur Rós')}", "lecteur") for side in (cs, py))
        bench.check("direct : recherche d'une demande", left, right)
        made = bench.both(py, cs, "direct : demander Sigur Rós", "POST", "/api/requests", {"kind": "artist", "mbid": "f6f2326f-6b25-4170-b89d-e235b25508e8", "name": "Sigur Rós"}, token="lecteur")[1]
        print("  demande créée :", str(made)[:250])
        bench.both(py, cs, "direct : liste des demandes", "GET", "/api/requests")
    finally:
        for s in (py, cs):
            s.stop()


def main():
    sys.stdout.reconfigure(errors="backslashreplace")
    args = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    args.add_argument("--hub", required=True)
    args.add_argument("--api", required=True)
    args.add_argument("--direct", action="store_true", help="sans relais, avec le vrai User-Agent des hubs")
    args.add_argument("--image", help="avec --direct : l'image Docker où lancer le C#")
    args = args.parse_args()
    command = shlex.split(args.api)
    command[0] = str(Path(shutil.which(command[0]) or command[0]).resolve())
    root, relay = Path(tempfile.mkdtemp(prefix="musicbrainz-")), Relay()
    try:
        bench = Bench(Path(args.hub).resolve(), command, root)
        from tests import fixtures
        for name, mbid in KNOWN:
            path = fixtures.write_flac(root / "srv" / "Musique" / name / "2001 - Essai" / "01 - Piste.flac", "Piste", "Essai", name, 1, 1)
            fixtures.add_tags(path, ("MUSICBRAINZ_ALBUMARTISTID", mbid), ("MUSICBRAINZ_ARTISTID", mbid))
        direct(bench, args.image) if args.direct else play(bench, relay)
    finally:
        remove_tree(root)
    if args.direct:
        print(f"musicbrainz_reel --direct : {bench.count} comparaisons, {len(bench.gaps)} écart(s)")
        return 1 if bench.gaps else 0
    print(f"appels réels : {len(relay.real)} ; statuts {[r[0] for r in relay.real]} ; durées {min(r[2] for r in relay.real)} à {max(r[2] for r in relay.real)} s" if relay.real else "aucun appel réel")
    for status, size, took, path in relay.real:
        print(f"  {status} {size:>7} o {took} s  {path[:130]}")
    print("réponses reçues en direct :", {f"{'C#' if side == 'cs' else 'Python'} {status}": n for (side, status), n in sorted(relay.served.items())})
    agents = {(a, b) for host, _, a, b in relay.seen if host == HOST}
    print("arrêtés au relais :", {h: relay.blocked.count(h) for h in sorted(set(relay.blocked))}, "\nen-têtes que les hubs auraient envoyés :", agents)
    print(f"musicbrainz_reel : {bench.count} comparaisons, {len(bench.gaps)} écart(s)")
    return 1 if bench.gaps or not relay.real else 0


if __name__ == "__main__":
    sys.exit(main())
