"""Les tâches de fond et ce qui écrit la médiathèque dans la base : le hub Python et media_hub_api démarrent chacun sur une base neuve et sa copie de la même médiathèque factice, puis on compare.

    python parity/jobs.py --hub ../media_hub --api "src/bin/Release/net10.0/media-hub-api.exe"

Comparés : le premier scan lancé au démarrage et l'analyse des vidéos qui le suit (journaux des tâches, tables items, entries, kv, progress), un rescan après des changements
sur le disque, le nettoyage des fichiers parasites (simulation puis effacement, et ce qui reste sur le disque), le libellé d'une bibliothèque, le vidage des images, et le bot Discord
(un faux bot local par serveur, dont on compare aussi ce qu'il a reçu). Ce qui est daté ou tiré au hasard est masqué ; ffmpeg doit être dans le PATH.
"""
import argparse, atexit, http.client, http.server, json, os, re, shlex, shutil, signal, socket, sqlite3, subprocess, sys, tempfile, threading, time
from pathlib import Path

from cleanup import remove_tree

WINDOWS = os.name == "nt"
ADMIN = "mot de passe admin"
CLOCK = {"queued", "started", "ended", "created", "updated", "seconds"}


_KEYLESS = {}


def keyless(hub):
    """L'environnement d'un serveur sans clé TMDB. Vider TMDB_KEY ne suffit pas : le hub Python lirait la clé du .env de media_library, qu'il trouve seul ; `hub` (son dossier) reçoit donc en HUB_REPO une copie de `libraries`, sans .env."""
    if not hub:
        return {"TMDB_KEY": ""}
    if "repo" not in _KEYLESS:
        repo = Path(tempfile.mkdtemp(prefix="sans-env-")) / "media_library"
        shutil.copytree(Path(os.environ.get("HUB_REPO") or Path(hub).resolve().parent / "media_library") / "libraries", repo / "libraries", ignore=shutil.ignore_patterns("__pycache__"))
        atexit.register(remove_tree, repo.parent)
        _KEYLESS["repo"] = str(repo)
    return {"TMDB_KEY": "", "HUB_REPO": _KEYLESS["repo"]}


def free_port():
    with socket.socket() as s:
        s.bind(("127.0.0.1", 0))
        return s.getsockname()[1]


class FakeBot:
    """Un bot Discord factice : il note chaque appel et répond selon le chemin."""
    REPLIES = {("POST", "/api/reload"): (200, {"tracks": 42}), ("GET", "/api/status"): (200, {"voiceChannelId": 123456789012345678, "current": {"title": "x", "fullPath": "/music/a"}, "queue": [{"title": "y", "fullPath": "/music/b"}, "z"]}),
               ("POST", "/api/play"): (200, {"queued": 1}), ("POST", "/api/skip"): (204, None), ("POST", "/api/pause"): (409, {"error": "aucun salon vocal"}), ("POST", "/api/resume"): (500, {"error": "panne"}),
               ("POST", "/api/stop"): (200, "pas du JSON")}

    def __init__(self):
        self.calls = []
        bot = self

        class Handler(http.server.BaseHTTPRequestHandler):
            def answer(self):
                length = int(self.headers.get("Content-Length") or 0)
                body = self.rfile.read(length) if length else b""
                bot.calls.append((self.command, self.path, self.headers.get("Authorization"), self.headers.get("Content-Type"), body.decode()))
                status, reply = bot.REPLIES.get((self.command, self.path), (404, {"error": "inconnu"}))
                data = b"" if reply is None else (reply if isinstance(reply, str) else json.dumps(reply)).encode()
                self.send_response(status)
                self.send_header("Content-Length", str(len(data)))
                self.end_headers()
                self.wfile.write(data)

            do_GET = do_POST = answer

            def log_message(self, *args):
                pass

        self.server = http.server.ThreadingHTTPServer(("127.0.0.1", 0), Handler)
        self.port = self.server.server_address[1]
        threading.Thread(target=self.server.serve_forever, daemon=True).start()


class Server:
    def __init__(self, label, command, cwd, root, env):
        self.label, self.port, self.root = label, free_port(), root
        errors = open(Path(os.environ["PARITY_LOG"]) / f"{label}.log", "ab") if os.environ.get("PARITY_LOG") else subprocess.DEVNULL       # PARITY_LOG=<dossier> : la sortie d'erreur de chaque serveur y est gardée
        self.process = subprocess.Popen(command, cwd=cwd, stdout=errors, stderr=errors, env={**os.environ, "HUB_PORT": str(self.port), "HUB_INBOX_KEEP_FREE": "0", **keyless(cwd), "PYTHONIOENCODING": "utf-8", **env},
                                        **({"creationflags": subprocess.CREATE_NEW_PROCESS_GROUP} if WINDOWS else {"start_new_session": True}))
        for _ in range(300):
            try:
                socket.create_connection(("127.0.0.1", self.port), 0.5).close()
                break
            except OSError:
                time.sleep(0.2)
        else:
            raise SystemExit(f"{label} n'écoute pas")
        self.token = (self.send("POST", "/api/token", {"user": "admin", "password": ADMIN}, token=None)[1] or {}).get("token")         # None sur une vraie base, dont le mot de passe n'est pas celui du banc

    def send(self, method, path, body=None, token="admin", raw=None):
        conn = http.client.HTTPConnection("127.0.0.1", self.port, timeout=120)
        headers = {} if token is None else {"Authorization": f"Bearer {self.token if token == 'admin' else token}"}
        data = raw if raw is not None else None if body is None else json.dumps(body).encode()
        conn.request(method, path, data, headers)
        reply = conn.getresponse()
        text = reply.read()
        conn.close()
        try:
            return reply.status, json.loads(text)
        except ValueError:
            return reply.status, text[:40]

    def idle(self):
        for _ in range(1200):
            if not self.send("GET", "/api/jobs")[1]["busy"]:
                return
            time.sleep(0.25)
        raise SystemExit(f"{self.label} : les tâches ne finissent pas")

    def stop(self):
        if WINDOWS:
            os.kill(self.process.pid, signal.CTRL_BREAK_EVENT)
        else:
            os.killpg(self.process.pid, signal.SIGINT)
        try:
            self.process.wait(30)
        except subprocess.TimeoutExpired:
            self.process.kill()


def masked(value, srv):
    """Sans les heures ni les durées, et le dossier de la médiathèque écrit <srv>."""
    if isinstance(value, dict):
        return {k: "<heure>" if k in CLOCK and v is not None else masked(v, srv) for k, v in value.items()}
    if isinstance(value, (list, tuple)):
        return [masked(v, srv) for v in value]
    if isinstance(value, str):
        for form in sorted({str(srv), srv.as_posix()}, key=len, reverse=True):
            value = value.replace(form, "<srv>")
        return re.sub(r" en \d+\.\d+ s$", " en <durée> s", value)
    return value


def submitted(reply):
    """La réponse 202 d'une tâche mise en file : son état dépend de l'instant (en attente, ou déjà commencée)."""
    status, body = reply
    if isinstance(body, dict) and isinstance(body.get("job"), dict):
        body["job"]["status"] = body["job"]["started"] = "<selon l'instant>"
    return status, body


def tables(data):
    conn = sqlite3.connect(f"file:{data / 'hub.db'}?mode=ro", uri=True)
    out = {}
    for table in ("items", "entries", "kv", "progress"):
        columns = [r[1] for r in conn.execute(f"PRAGMA table_info({table})")]
        rows = []
        for row in conn.execute(f"SELECT * FROM {table}"):
            row = dict(zip(columns, row))
            if table == "kv" and (row["key"].startswith("scanned:") or row["key"] == "secret"):
                row["value"] = "<masqué>"
            rows.append(tuple((k, repr(v)) for k, v in row.items()))          # repr : un entier et un décimal ne sont pas égaux ici
        out[table] = sorted(rows)
    conn.close()
    return out


def files(srv):
    return sorted(p.relative_to(srv).as_posix() for p in srv.rglob("*"))


def build(srv, hub):
    sys.path.insert(0, str(hub))
    from tests import fixtures
    import book_fixtures, music_fixtures
    fixtures.build_library(srv)
    fixtures.write_video(srv / "Films" / "Mire (2020)" / "Mire (2020).mkv")
    fixtures.write_video(srv / "Films" / "Direct (2021)" / "Direct (2021).mkv")
    music_fixtures.build(srv / "Musique", fixtures.add_tags)
    book_fixtures.build(srv / "Livres")
    for rel in ("Films/Thumbs.db", "Films/Inception (2010)/desktop.ini", "Series/Dark/.DS_Store", "Musique/Daft Punk/2001 - Discovery/AlbumArt_{01234567-89ab-cdef-0123-456789abcdef}_Large.jpg",
                "Musique/Daft Punk/2001 - Discovery/folder.jpg", "Musique/Daft Punk/2001 - Discovery/Cover.PNG", "Musique/Daft Punk/artist.webp", "Musique/Daft Punk/2005 - Human After All.jpg",
                "Musique/_covers/a.jpg", "Musique/Daft Punk/_COVERS/b.jpg", "Films/.zfs/Thumbs.db", "Musique/.jpg", "Livres/scan.jpg", "Musique/Daft Punk/AlbumArtSmall.JPG"):
        (srv / rel).parent.mkdir(parents=True, exist_ok=True)
        (srv / rel).write_bytes(b"x")
    locked = srv / "Series" / "Thumbs.db"
    locked.write_bytes(b"x")
    os.chmod(locked, 0o444)


def change(srv):
    """Ce qui bouge sur le disque entre deux scans : un film retiré, un fichier réécrit, un livre ajouté."""
    shutil.rmtree(srv / "Films" / "Sans Etiquette (1999)")
    target = srv / "Films" / "Direct (2021)" / "Direct (2021).mkv"
    os.utime(target, (target.stat().st_atime, target.stat().st_mtime + 100))
    shutil.copy2(srv / "Livres" / "Manga" / "Naruto" / "Tome 02.cbz", srv / "Livres" / "Manga" / "Naruto" / "Tome 03.cbz")


def progress(data, now):
    """Des progressions : une orpheline ancienne (retirée au prochain scan), une orpheline récente (gardée), une ancienne d'un fichier présent (gardée). `now` : la même heure des deux côtés, la table est comparée telle quelle."""
    conn = sqlite3.connect(data / "hub.db")
    entry = conn.execute("SELECT id FROM entries ORDER BY id LIMIT 1").fetchone()[0]
    conn.executemany("INSERT INTO progress(profile, entry_id, position, duration, done, updated) VALUES(?,?,?,?,?,?)", [("default", "orpheline-vieille", 1, 2, 0, 5), ("default", "orpheline-recente", 1, 2, 0, now), ("default", entry, 3.5, 10, 0, 7)])
    conn.commit()
    conn.close()


def steps(sides, ids):
    """(nom, méthode, chemin, corps, jeton) ; `raw` : un corps tel quel. Le jeton « user » est celui d'un compte sans droit."""
    yield "tâches sans compte", "GET", "/api/jobs", None, None
    yield "journal pour un compte", "GET", "/api/jobs?log=1", None, "user"
    yield "tâches d'un compte", "GET", "/api/jobs", None, "user"
    yield "scan sans droit", "POST", "/api/scan", {}, "user"
    yield "scan inconnu", "POST", "/api/scan", {"lib": "nulle"}, "admin"
    yield "scan d'un nombre", "POST", "/api/scan", {"lib": 5}, "admin"
    for body in ({"label": "Mes films"}, {"label": "  Cinéma  "}, {"label": "Séries"}, {"label": "SERIES"}, {"label": "x" * 41}, {"label": "a​b"}, {"label": "Films\x1f"}, {"label": 5}, {"label": None}, {}, {"label": "Ｍｕｓｉｑｕｅ"}, {"label": "Films"}, {"label": "Mes films"}):
        yield f"libellé {body}", "POST", "/api/library/films/label", body, "admin"
    yield "libellé corps liste", "POST", "/api/library/series/label", b"[]", "admin"
    yield "libellé corps vide", "POST", "/api/library/series/label", b"", "admin"
    yield "libellé inconnu", "POST", "/api/library/nulle/label", {"label": "x"}, "admin"
    yield "libellé sans droit", "POST", "/api/library/films/label", {"label": "x"}, "user"
    yield "libellé d'une autre", "POST", "/api/library/series/label", {"label": "Mes Films"}, "admin"
    for image in ids["images"]:
        yield "image", "GET", image, None, "admin"
    for body in ({"lib": "musique"}, {"lib": "musique"}, {"lib": "nulle"}, {"lib": 5}, {}, {"lib": None}):
        yield f"images {body}", "POST", "/api/images/refresh", body, "admin"
    yield "images sans droit", "POST", "/api/images/refresh", {"lib": "films"}, "user"
    yield "Discord état", "GET", "/api/discord/status", None, "admin"
    yield "Discord morceau", "POST", f"/api/discord/play/entry/{ids['audio']}", None, "admin"
    yield "Discord album", "POST", f"/api/discord/play/item/{ids['album']}", None, "admin"
    yield "Discord vidéo", "POST", f"/api/discord/play/entry/{ids['video']}", None, "admin"
    yield "Discord film", "POST", f"/api/discord/play/item/{ids['movie']}", None, "admin"
    yield "Discord inconnu", "POST", "/api/discord/play/entry/nulle", None, "admin"
    for action in ("skip", "stop", "pause", "resume"):
        yield f"Discord {action}", "POST", f"/api/discord/{action}", None, "admin"
    yield "Discord sans droit", "GET", "/api/discord/status", None, "user"
    yield "Discord morceau sans droit", "POST", f"/api/discord/play/entry/{ids['audio']}", None, "user"


def compare(hub, api, root):
    """Rend (comparaisons, écarts)."""
    build(root / "srv", hub)
    gaps, count = [], 0
    bots = {"py": FakeBot(), "cs": FakeBot()}
    servers = {}
    for side in ("py", "cs"):
        shutil.copytree(root / "srv", root / f"srv-{side}", copy_function=shutil.copy2)
    try:
        for side, command, cwd in (("py", [sys.executable, "-m", "hub"], hub), ("cs", api, None)):
            servers[side] = Server(side, command, cwd, root, {"HUB_DATA": str(root / side), "HUB_SRV": str(root / f"srv-{side}"), "HUB_PASSWORD": ADMIN, "HUB_DISCORD_URL": f"http://127.0.0.1:{bots[side].port}/", "HUB_DISCORD_TOKEN": "jeton-du-bot"})
        py, cs = servers["py"], servers["cs"]

        def check(name, left, right):
            nonlocal count
            count += 1
            left, right = masked(left, root / "srv-py"), masked(right, root / "srv-cs")
            if left != right:
                gaps.append(name)
                print(f"DIFFÉRENT  {name}\n  Python {json.dumps(left, ensure_ascii=False)[:1500]}\n  C#     {json.dumps(right, ensure_ascii=False)[:1500]}")

        def state(name):
            for side in servers.values():
                side.idle()
            check(f"{name} : journaux des tâches", py.send("GET", "/api/jobs?log=1"), cs.send("GET", "/api/jobs?log=1"))
            left, right = tables(root / "py"), tables(root / "cs")
            for table in left:
                check(f"{name} : table {table}", left[table], right[table])

        state("premier scan et analyse")
        for side in servers.values():
            side.stop()
        now = int(time.time())
        for side in ("py", "cs"):
            progress(root / side, now)
            change(root / f"srv-{side}")
        for side, command, cwd in (("py", [sys.executable, "-m", "hub"], hub), ("cs", api, None)):
            servers[side] = Server(side, command, cwd, root, {"HUB_DATA": str(root / side), "HUB_SRV": str(root / f"srv-{side}"), "HUB_PASSWORD": ADMIN, "HUB_DISCORD_URL": f"http://127.0.0.1:{bots[side].port}/", "HUB_DISCORD_TOKEN": "jeton-du-bot"})
        py, cs = servers["py"], servers["cs"]
        state("redémarrage sans scan")
        for name, body in (("rescan de tout", {}), ("rescan des films", {"lib": "films"}), ("rescan vide", {"lib": ""})):
            check(name, *(submitted(side.send("POST", "/api/scan", body)) for side in (py, cs)))
            state(name)
        for side in servers.values():
            status, made = side.send("POST", "/api/users", {"name": "lecteur", "password": "mot de passe lecteur"})
            assert status == 201, made
            side.send("POST", f"/api/user/{made['id']}/discord", {"discord": False})
            side.user = side.send("POST", "/api/token", {"user": "lecteur", "password": "mot de passe lecteur"})[1]["token"]
        conn = sqlite3.connect(root / "py" / "hub.db")
        first = lambda sql: conn.execute(sql).fetchone()[0]
        ids = {"audio": first("SELECT id FROM entries WHERE kind='audio' ORDER BY id"), "album": first("SELECT id FROM items WHERE type='album' ORDER BY id"), "video": first("SELECT id FROM entries WHERE kind='video' ORDER BY id"),
               "movie": first("SELECT id FROM items WHERE type='movie' ORDER BY id"), "images": [f"/img/item/{r[0]}?w=160" for r in conn.execute("SELECT id FROM items WHERE lib='musique' ORDER BY id LIMIT 4")]}
        conn.close()
        statuses = {}
        for name, method, path, body, token in steps(servers, ids):
            replies = []
            for side in (py, cs):
                raw = body if isinstance(body, bytes) else None
                replies.append(side.send(method, path, None if raw is not None else body, side.user if token == "user" else token, raw))
            statuses[replies[0][0]] = statuses.get(replies[0][0], 0) + 1
            check(f"{name} : {method} {path}", *replies)
        print("réponses : " + ", ".join(f"{n} en {status}" for status, n in sorted(statuses.items())))
        state("après les libellés")
        check("Discord : appels reçus par le bot", [list(c) for c in bots["py"].calls], [list(c) for c in bots["cs"].calls])
        for apply in (False, True):
            check(f"nettoyage {apply}", *(submitted(side.send("POST", "/api/cleanup", {"apply": apply})) for side in (py, cs)))
            state(f"nettoyage {apply}")
        check("nettoyage : fichiers restants", files(root / "srv-py"), files(root / "srv-cs"))
    finally:
        for side in servers.values():
            side.stop()
    return count, gaps


def main():
    sys.stdout.reconfigure(errors="backslashreplace")
    args = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    args.add_argument("--hub", required=True, help="le dépôt media_hub")
    args.add_argument("--api", required=True, help="la commande qui lance media_hub_api")
    args = args.parse_args()
    hub = Path(args.hub).resolve()
    command = shlex.split(args.api)
    command[0] = str(Path(shutil.which(command[0]) or command[0]).resolve())
    root = Path(tempfile.mkdtemp(prefix="taches-"))
    try:
        count, gaps = compare(hub, command, root)
    finally:
        for path in root.rglob("*"):
            try:
                os.chmod(path, 0o666)
            except OSError:
                pass
        remove_tree(root)
    print(f"tâches : {count} comparaisons, {len(gaps)} écart(s)")
    return 1 if gaps else 0


if __name__ == "__main__":
    sys.exit(main())
