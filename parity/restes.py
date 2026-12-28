"""Les cas serveur que les autres bancs ne couvrent pas : bot Discord éteint ou injoignable, serveur sans clé TMDB, pannes réseau (connexion refusée, coupée sans réponse, sans réponse du tout),
cadence des recherches (429) et places d'appel (503), demande remise en attente alors que l'élément est arrivé (409), `Content-Length` mal formé, verrou de HUB_DATA tenu par l'autre serveur, rescan périodique,\nboîte de réception hors de HUB_DATA qui n'est pas un point de montage.

    python parity/restes.py --hub ../media_hub --api "src/bin/Release/net10.0/media-hub-api.exe" [partie ...]

Parties : discord, sanscle, reseau, cadence, attente, entete, verrou, autoscan, occupe, introuvable, montage (toutes par défaut ; montage regarde RESTES_MONTAGE, un point de montage, sous Linux). Chaque partie lance les deux serveurs sur leur copie de la même médiathèque factice.
Aucun appel ne sort de la machine : TMDB et MusicBrainz sont le faux service de fakeweb.py, ou une adresse de la boucle locale qui refuse, coupe ou se tait. ffmpeg doit être dans le PATH.
"""
import argparse, json, os, re, shlex, shutil, socket, sqlite3, subprocess, sys, tempfile, threading, time
from pathlib import Path

sys.path.insert(0, str(Path(__file__).parent))
import jobs
from cleanup import remove_tree
from enrich import KEY, ok
from fakeweb import FakeWeb
from jobs import ADMIN, Server, free_port, masked

API, MB = "api.themoviedb.org", "musicbrainz.org"
LAUNCHER = str(Path(__file__).with_name("fakeweb.py"))
ARTIST_QUERY = "/ws/2/artist/?query=artist%3A%22{0}%22%20OR%20alias%3A%22{0}%22&limit=10"


class Dead:
    """Une adresse de la boucle locale qui accepte la connexion puis la coupe sans répondre (`cut`), ou la garde ouverte sans jamais répondre (`silent`)."""

    def __init__(self, mode):
        self.sock = socket.socket()
        self.sock.bind(("127.0.0.1", 0))
        self.sock.listen(64)
        self.url, self.held = f"http://127.0.0.1:{self.sock.getsockname()[1]}", []
        threading.Thread(target=self._serve, args=(mode,), daemon=True).start()

    def _serve(self, mode):
        while True:
            try:
                conn, _ = self.sock.accept()
            except OSError:
                return
            if mode == "cut":
                try:
                    conn.recv(65536)
                finally:
                    conn.close()
            else:
                self.held.append(conn)

    def release(self):
        """Coupe ce qui était gardé : les appels suivants sont refusés."""
        self.sock.close()
        for conn in self.held:
            conn.close()


def named(value, side):
    """Les identifiants de comptes, tirés au hasard de chaque côté, remplacés par les noms."""
    text = json.dumps(value, default=repr, ensure_ascii=False)
    for ident, name in getattr(side, "ids", {}).items():
        text = text.replace(ident, name)
    return json.loads(text)


def closed_url():
    return f"http://127.0.0.1:{free_port()}"


class Bench:
    def __init__(self, hub, api, root):
        self.hub, self.api, self.root = hub, api, root
        self.count, self.gaps, self.run = 0, [], 0
        jobs.build(root / "srv", hub)

    def check(self, name, left, right, srv=None):
        self.count += 1
        if srv:
            left, right = masked(left, srv[0]), masked(right, srv[1])
        if left != right:
            self.gaps.append(name)
            print(f"DIFFÉRENT  {name}\n  Python {json.dumps(left, ensure_ascii=False, default=repr)[:1500]}\n  C#     {json.dumps(right, ensure_ascii=False, default=repr)[:1500]}", flush=True)
        return left == right

    def pair(self, env, web=None, keep=False, proxy=None):
        """Les deux serveurs, chacun sur sa copie de la médiathèque et son dossier de données. `web` : {côté: adresse} du faux service (TMDB, MusicBrainz) ; `env` : le reste."""
        self.run += 1
        servers, dirs = {}, {}
        for side in ("py", "cs"):
            base = self.root / f"{self.run}-{side}"
            shutil.copytree(self.root / "srv", base / "srv", copy_function=shutil.copy2)
            dirs[side] = base
        try:
            for side in ("py", "cs"):
                if side == "py":
                    command, cwd = ([sys.executable, LAUNCHER, web["py"]] if web else [sys.executable, "-m", "hub"]), self.hub
                else:
                    command, cwd = self.api, None
                extra = {"HUB_WEB_FAKE": web["cs"]} if web and side == "cs" else {}
                closed = proxy if proxy is not None else closed_url()
                servers[side] = Server(side, command, cwd, self.root, {"HUB_DATA": str(dirs[side] / "data"), "HUB_SRV": str(dirs[side] / "srv"), "HUB_PASSWORD": ADMIN, "HTTPS_PROXY": closed, "HTTP_PROXY": closed,
                                                                       "https_proxy": closed, "http_proxy": closed, "NO_PROXY": "127.0.0.1,localhost", "no_proxy": "127.0.0.1,localhost", **extra, **env})
                servers[side].dir = dirs[side]
            for s in servers.values():
                s.idle()
            return servers["py"], servers["cs"]
        except BaseException:
            for s in servers.values():
                s.stop()
            raise

    def both(self, py, cs, name, method, path, body=None, token="admin", raw=None):
        replies = [named(side.send(method, path, body, getattr(side, "tokens", {}).get(token, token), raw), side) for side in (py, cs)]
        if path == "/api/scan" or path == "/api/enrich":
            replies = [jobs.submitted(r) for r in replies]          # la tâche part tout de suite ou un instant après : son état au moment de la réponse n'est pas comparé
        self.check(f"{name} : {method} {path[:90]}", *replies, srv=(py.dir / "srv", cs.dir / "srv"))
        return replies

    def logs(self, py, cs, name):
        for side in (py, cs):
            side.idle()
        self.check(f"{name} : journal des tâches", py.send("GET", "/api/jobs?log=1"), cs.send("GET", "/api/jobs?log=1"), srv=(py.dir / "srv", cs.dir / "srv"))

    def accounts(self, py, cs, names=("lecteur",)):
        for side in (py, cs):
            side.tokens, side.ids = {"admin": "admin"}, {}
            for name in names:
                status, made = side.send("POST", "/api/users", {"name": name, "password": f"mot de passe {name}"})
                assert status == 201, made
                side.ids[made["id"]] = f"<{name}>"
                side.send("POST", f"/api/user/{made['id']}/request", {"request": True})
                side.tokens[name] = side.send("POST", "/api/token", {"user": name, "password": f"mot de passe {name}"})[1]["token"]

    @staticmethod
    def ids(server):
        conn = sqlite3.connect(f"file:{server.dir / 'data' / 'hub.db'}?mode=ro", uri=True)
        first = lambda sql: conn.execute(sql).fetchone()[0]
        out = {"audio": first("SELECT id FROM entries WHERE kind='audio' ORDER BY id"), "album": first("SELECT id FROM items WHERE type='album' ORDER BY id"),
               "movie": first("SELECT id FROM items WHERE type='movie' ORDER BY id"), "show": first("SELECT id FROM items WHERE type='show' ORDER BY id")}
        conn.close()
        return out

    # ------------------------------------------------------------------ les parties

    def discord(self):
        """Le bot éteint (ni adresse ni jeton, puis une adresse sans jeton), puis injoignable (une adresse qui refuse, une qui coupe)."""
        cut = Dead("cut")
        for label, env in (("éteint", {}), ("adresse sans jeton", {"HUB_DISCORD_URL": closed_url()}), ("jeton sans adresse", {"HUB_DISCORD_TOKEN": "jeton"}),
                           ("refusé", {"HUB_DISCORD_URL": closed_url() + "/", "HUB_DISCORD_TOKEN": "jeton"}), ("coupé", {"HUB_DISCORD_URL": cut.url, "HUB_DISCORD_TOKEN": "jeton"})):
            py, cs = self.pair(env)
            try:
                ids = self.ids(py)
                self.check(f"Discord {label} : /api/state discord", py.send("GET", "/api/state")[1].get("discord"), cs.send("GET", "/api/state")[1].get("discord"))
                self.both(py, cs, f"Discord {label} état", "GET", "/api/discord/status")
                self.both(py, cs, f"Discord {label} morceau", "POST", f"/api/discord/play/entry/{ids['audio']}")
                self.both(py, cs, f"Discord {label} album", "POST", f"/api/discord/play/item/{ids['album']}")
                self.both(py, cs, f"Discord {label} inconnu", "POST", "/api/discord/play/entry/nulle")
                for action in ("skip", "stop", "pause", "resume"):
                    self.both(py, cs, f"Discord {label} {action}", "POST", f"/api/discord/{action}")
            finally:
                py.stop(); cs.stop()

    def sanscle(self):
        """Sans TMDB_KEY : tout ce qui demande TMDB est refusé, sans appel ; MusicBrainz reste permis. Le faux service note les appels."""
        fakes = {"py": FakeWeb({}), "cs": FakeWeb({})}
        # le hub Python lit sinon la clé du .env de media_library, qu'il trouve seul : on lui donne une copie de `libraries`, sans .env ni dossier parent qui en ait un
        repo = self.root / "sans-env" / "media_library"
        if not repo.exists():
            shutil.copytree(Path(os.environ.get("HUB_REPO") or Path(self.hub).resolve().parent / "media_library") / "libraries", repo / "libraries", ignore=shutil.ignore_patterns("__pycache__"))
        py, cs = self.pair({"TMDB_KEY": "", "HUB_REPO": str(repo)}, {side: f.url for side, f in fakes.items()})
        try:
            self.accounts(py, cs)
            ids = self.ids(py)
            state = [s.send("GET", "/api/state")[1] for s in (py, cs)]
            self.check("sans clé : /api/state tmdb", state[0].get("tmdb"), state[1].get("tmdb"))
            for lib in ("films", "series", "livres", "nulle"):
                self.both(py, cs, f"sans clé : enrichir {lib}", "POST", "/api/enrich", {"lib": lib})
            for force in (False, True):
                self.both(py, cs, f"sans clé : enrichir films force={force}", "POST", "/api/enrich", {"lib": "films", "force": force})
            self.both(py, cs, "sans clé : personnes", "POST", "/api/enrich/people", {})
            self.both(py, cs, "sans clé : une personne", "POST", "/api/enrich/person", {"name": "Personne"})
            self.both(py, cs, "sans clé : fiche TMDB d'une série", "GET", f"/api/item/{ids['show']}/tmdb?q=Dark")
            self.both(py, cs, "sans clé : choisir la fiche TMDB", "POST", f"/api/item/{ids['show']}/tmdb", {"tmdb": 1399})
            self.both(py, cs, "sans clé : fiche TMDB d'un film", "GET", f"/api/item/{ids['movie']}/tmdb?q=Mire")
            for query in ("q=Incep", "q=Incep&kind=show", "q=a"):
                self.both(py, cs, f"sans clé : recherche {query}", "GET", f"/api/requests/search?{query}", token="lecteur")
            self.both(py, cs, "sans clé : demande d'un film", "POST", "/api/requests", {"kind": "movie", "tmdb": 600}, token="lecteur")
            self.both(py, cs, "sans clé : demande d'une série", "POST", "/api/requests", {"kind": "show", "tmdb": 1399}, token="lecteur")
            self.both(py, cs, "sans clé : demande d'un artiste", "POST", "/api/requests", {"kind": "artist", "name": "Nouveau Groupe"}, token="lecteur")
            self.both(py, cs, "sans clé : liste des demandes", "GET", "/api/requests")
            self.logs(py, cs, "sans clé")
            self.check("sans clé : appels reçus par le faux service", [c["host"] + c["path"] for c in fakes["py"].calls], [c["host"] + c["path"] for c in fakes["cs"].calls])
            print(f"sans clé : {len(fakes['py'].calls)} appel(s) au faux service (Python), {len(fakes['cs'].calls)} (C#)", flush=True)
        finally:
            py.stop(); cs.stop()

    def reseau(self):
        """TMDB et MusicBrainz injoignables : connexion refusée, coupée sans réponse, sans réponse du tout (10 s d'attente). Les textes d'erreur des réponses et du journal."""
        for label in ("refusée", "coupée", "muette"):
            if label == "refusée":
                web = {"py": closed_url(), "cs": closed_url()}
            else:
                deads = {side: Dead("cut" if label == "coupée" else "silent") for side in ("py", "cs")}
                web = {side: d.url for side, d in deads.items()}
            py, cs = self.pair({"TMDB_KEY": KEY}, web)
            try:
                self.accounts(py, cs)
                ids = self.ids(py)
                started = time.time()
                self.both(py, cs, f"réseau {label} : recherche de film", "GET", "/api/requests/search?q=Incep&kind=movie", token="lecteur")
                self.both(py, cs, f"réseau {label} : recherche d'artiste", "GET", "/api/requests/artists?q=Daft%20Punk", token="lecteur")
                self.both(py, cs, f"réseau {label} : demande d'un film", "POST", "/api/requests", {"kind": "movie", "tmdb": 600}, token="lecteur")
                if label != "muette":          # sans réponse, chaque essai attend son délai : la recherche et la demande suffisent
                    self.both(py, cs, f"réseau {label} : fiche TMDB d'une série", "GET", f"/api/item/{ids['show']}/tmdb?q=Dark")
                    self.both(py, cs, f"réseau {label} : une personne", "POST", "/api/enrich/person", {"name": "Personne"})
                    for lib in ("series", "films", "musique"):
                        self.both(py, cs, f"réseau {label} : enrichir {lib}", "POST", "/api/enrich", {"lib": lib})
                        self.logs(py, cs, f"réseau {label} : enrichir {lib}")
                print(f"réseau {label} : {time.time() - started:.0f} s", flush=True)
            finally:
                py.stop(); cs.stop()

    def cadence(self):
        """Trente recherches par minute et par compte (429 au-delà), deux appels à TMDB à la fois (503 tout de suite au-delà), une recherche d'artiste qui attend son tour 5 s au plus (503 ensuite)."""
        def routes():
            out = {(API, f"/3/search/movie?query=r{n:02d}"): ok({"results": [{"id": 100 + n, "title": f"R {n}"}]}) for n in range(40)}
            out.update({(API, f"/3/search/movie?query=lent{n}"): (200, {"results": [{"id": 900 + n, "title": f"Lent {n}"}]}, {}, 3) for n in range(4)})
            out.update({(MB, ARTIST_QUERY.format(f"Groupe%20{n}")): ok({"artists": [{"id": f"{n}234abcd-1111-2222-3333-444444444444", "name": f"Groupe {n}"}]}) for n in range(8)})
            return out
        fakes = {"py": FakeWeb(routes()), "cs": FakeWeb(routes())}
        py, cs = self.pair({"TMDB_KEY": KEY}, {side: f.url for side, f in fakes.items()})
        try:
            self.accounts(py, cs, ("lecteur", "voisin", "tiers"))
            for side in (py, cs):
                side.burst = [side.send("GET", f"/api/requests/search?q=r{n:02d}&kind=movie", token=side.tokens["lecteur"]) for n in range(32)]
            shape = lambda burst: [(status, re.sub(r"\d+ s", "N s", r["error"]) if status == 429 else "ok" if status == 200 else r) for status, r in burst]
            self.check("cadence : 32 recherches d'un compte", shape(py.burst), shape(cs.burst))
            print("cadence : " + " ; ".join(f"{s.label} {[st for st, _ in s.burst].count(200)} en 200, {[st for st, _ in s.burst].count(429)} en 429, délai annoncé {s.burst[-1][1].get('error') if isinstance(s.burst[-1][1], dict) else s.burst[-1][1]}" for s in (py, cs)), flush=True)
            self.both(py, cs, "cadence : un autre compte cherche encore", "GET", "/api/requests/search?q=r35&kind=movie", token="voisin")
            made = [side.send("POST", "/api/requests", {"kind": "movie", "tmdb": 600}, token=side.tokens["lecteur"]) for side in (py, cs)]
            self.check("cadence : la demande compte aussi", *([status, re.sub(r"\d+ s", "N s", json.dumps(r, ensure_ascii=False))] for status, r in made))      # la rafale du C# part après celle du Python : le délai restant diffère d'une seconde

            def together(side, calls):
                out = [None] * len(calls)
                def one(i, path, who):
                    out[i] = side.send("GET", path, token=side.tokens[who])
                threads = [threading.Thread(target=one, args=(i, path, who)) for i, (path, who) in enumerate(calls)]
                for t in threads:
                    t.start(); time.sleep(0.05)
                for t in threads:
                    t.join()
                return out
            for side in (py, cs):
                side.slots = together(side, [(f"/api/requests/search?q=lent{n}&kind=movie", "voisin") for n in range(3)])
            self.check("places : trois recherches lentes à la fois", py.slots, cs.slots)
            for side in (py, cs):
                start = time.time()
                side.artists = together(side, [(f"/api/requests/artists?q=Groupe%20{n}", "tiers") for n in range(7)])
                side.artists_time = time.time() - start
            self.check("places : sept recherches d'artistes à la fois", py.artists, cs.artists)
            print("places : " + " ; ".join(f"{s.label} artistes {[st for st, _ in s.artists]} en {s.artists_time:.1f} s" for s in (py, cs)), flush=True)
            self.check("cadence : appels reçus par le faux service", sorted(c["host"] + c["path"] for c in fakes["py"].calls), sorted(c["host"] + c["path"] for c in fakes["cs"].calls))
        finally:
            py.stop(); cs.stop()

    def attente(self):
        """Une demande d'artiste qui arrive dans la musique : la lecture des demandes la passe à « added », la remettre en attente est refusé (409) ; une demande sans arrivée, elle, y retourne."""
        py, cs = self.pair({})
        try:
            self.accounts(py, cs)
            for name in ("Artiste Arrivé", "Artiste Absent"):
                self.both(py, cs, f"attente : demande {name}", "POST", "/api/requests", {"kind": "artist", "name": name}, token="lecteur")
            for side in (py, cs):
                music = side.dir / "srv" / "Musique"
                track = next(p for p in sorted(music.rglob("*")) if p.suffix.lower() in (".mp3", ".flac", ".m4a", ".ogg", ".opus"))
                target = music / "Artiste Arrivé" / "2024 - Premier" / ("01 - Ouverture" + track.suffix)
                target.parent.mkdir(parents=True)
                shutil.copy2(track, target)
            self.both(py, cs, "attente : scan de la musique", "POST", "/api/scan", {"lib": "musique"})
            self.logs(py, cs, "attente : scan")
            self.both(py, cs, "attente : liste après le scan", "GET", "/api/requests")
            for rid, status in ((1, "pending"), (1, "declined"), (1, "pending"), (2, "declined"), (2, "pending"), (1, "added")):
                self.both(py, cs, f"attente : demande {rid} vers {status}", "POST", f"/api/requests/{rid}/status", {"status": status})
            self.both(py, cs, "attente : liste finale", "GET", "/api/requests")
            self.both(py, cs, "attente : redemander l'artiste arrivé", "POST", "/api/requests", {"kind": "artist", "name": "artiste arrivé"}, token="lecteur")
        finally:
            py.stop(); cs.stop()

    def entete(self):
        """Des `Content-Length` mal formés, envoyés tels quels sur une connexion : la ligne de statut et le corps de la réponse."""
        body = json.dumps({"user": "admin", "password": ADMIN}).encode()
        cases = [("lettres", [b"abc"]), ("négatif", [b"-5"]), ("signe plus", [f"+{len(body)}".encode()]), ("liste", [f"{len(body)}, {len(body)}".encode()]), ("deux en-têtes égaux", [str(len(body)).encode()] * 2),
                 ("deux en-têtes différents", [str(len(body)).encode(), b"3"]), ("énorme", [b"99999999999999999999"]), ("blancs", [f"  {len(body)}  ".encode()]), ("vide", [b""]), ("trop court", [b"5"]),
                 ("hexadécimal", [b"0x10"]), ("chiffres arabes", ["٥".encode()])]
        py, cs = self.pair({})
        try:
            for label, values in cases:
                replies = []
                for side in (py, cs):
                    head = b"POST /api/token HTTP/1.1\r\nHost: 127.0.0.1\r\nContent-Type: application/json\r\n" + b"".join(b"Content-Length: " + v + b"\r\n" for v in values) + b"Connection: close\r\n\r\n"
                    conn = socket.create_connection(("127.0.0.1", side.port), 10)
                    conn.settimeout(8)
                    got = b""
                    try:
                        conn.sendall(head + body)
                        while True:
                            chunk = conn.recv(65536)
                            if not chunk:
                                break
                            got += chunk
                    except socket.timeout:
                        got += b"<attente de 8 s sans fin>"
                    except OSError as e:
                        got += f"<{type(e).__name__}>".encode()
                    finally:
                        conn.close()
                    head_part, _, rest = got.partition(b"\r\n\r\n")
                    lines = head_part.decode(errors="replace").split("\r\n")
                    replies.append({"statut": lines[0], "corps": rest.decode(errors="replace")[:200] if not rest.startswith(b'{"token"') else "<jeton>"})
                self.check(f"en-tête Content-Length {label}", *replies)
                print(f"  Content-Length {label} : Python {replies[0]['statut']!r} {replies[0]['corps'][:80]!r} | C# {replies[1]['statut']!r} {replies[1]['corps'][:80]!r}", flush=True)
        finally:
            py.stop(); cs.stop()

    def verrou(self):
        """Un serveur tient HUB_DATA : l'autre démarre quand même en le disant, et une restauration de l'un comme de l'autre est refusée. Dans les deux sens."""
        python_cmd, api_cmd = [sys.executable, "-m", "hub"], self.api
        base = self.root / "verrou"
        shutil.copytree(self.root / "srv", base / "srv", copy_function=shutil.copy2)
        data = base / "data"
        env = {**os.environ, "HUB_DATA": str(data), "HUB_SRV": str(base / "srv"), "HUB_PASSWORD": ADMIN, "TMDB_KEY": "", "PYTHONIOENCODING": "utf-8", "HUB_INBOX_KEEP_FREE": "0"}
        archive = base / "archive.zip"

        def restore(command, cwd):
            time.sleep(1.1)             # le dossier « avant-restauration-<seconde> » d'une restauration précédente ferait échouer celle-ci, des deux côtés
            r = subprocess.run(command + ["restore", "--replace", str(archive)], cwd=cwd, env=env, capture_output=True, timeout=120)
            return {"code": r.returncode, "sortie": masked(r.stdout.decode("utf-8", "replace").strip(), data), "erreurs": masked(r.stderr.decode("utf-8", "replace").strip(), data)}

        def second(command, cwd):
            port = free_port()
            log = base / f"second-{port}.log"
            with open(log, "wb") as out:
                p = subprocess.Popen(command, cwd=cwd, env={**env, "HUB_PORT": str(port)}, stdout=out, stderr=out, **({"creationflags": subprocess.CREATE_NEW_PROCESS_GROUP} if jobs.WINDOWS else {"start_new_session": True}))
                answer = None
                for _ in range(150):
                    try:
                        socket.create_connection(("127.0.0.1", port), 0.5).close()
                        answer = Server.send(type("S", (), {"port": port, "token": None})(), "GET", "/api/state", token=None)[0]
                        break
                    except OSError:
                        if p.poll() is not None:
                            break
                        time.sleep(0.2)
                time.sleep(1)
                stopper = type("S", (), {"process": p})()
                Server.stop(stopper)
            text = log.read_text("utf-8", "replace")
            return {"écoute": answer is not None, "avertissement": [l.strip() for l in text.splitlines() if "ATTENTION" in l]}

        for holder, command, cwd in (("python", python_cmd, self.hub), ("csharp", api_cmd, None)):
            server = Server(holder, command, cwd, self.root, {"HUB_DATA": str(data), "HUB_SRV": str(base / "srv"), "HUB_PASSWORD": ADMIN})
            try:
                server.idle()
                if not archive.exists():           # une sauvegarde se fait serveur en marche ; la restauration, elle, le veut arrêté
                    done = subprocess.run(python_cmd + ["backup", str(archive)], cwd=self.hub, env=env, capture_output=True, timeout=120)
                    assert archive.exists(), done.stderr.decode(errors="replace")
                restores = {"python": restore(python_cmd, self.hub), "csharp": restore(api_cmd, None)}
                self.check(f"verrou tenu par le serveur {holder} : restauration", restores["python"], restores["csharp"])
                print(f"  verrou tenu par {holder} : restauration Python {restores['python']} | C# {restores['csharp']}", flush=True)
                seconds = {"python": second(python_cmd, self.hub), "csharp": second(api_cmd, None)}
                self.check(f"verrou tenu par le serveur {holder} : second serveur", seconds["python"], seconds["csharp"])
                print(f"  verrou tenu par {holder} : second serveur Python {seconds['python']} | C# {seconds['csharp']}", flush=True)
                self.check(f"verrou tenu par le serveur {holder} : il répond toujours", server.send("GET", "/api/state")[0], 200)
            finally:
                server.stop()
        free = {"python": restore(python_cmd, self.hub), "csharp": restore(api_cmd, None)}
        self.check("verrou libre : restauration", {k: v["code"] for k, v in free.items()}, {"python": 0, "csharp": 0})
        print(f"  verrou libre : restauration Python {free['python']} | C# {free['csharp']}", flush=True)

    def autoscan(self):
        """HUB_AUTOSCAN_HOURS à 0,0015 (5,4 s) : un film ajouté apparaît sans qu'on lance de scan ; à 0, rien ne se passe."""
        for hours, wait in (("0.0015", 14), ("0", 14)):
            py, cs = self.pair({"HUB_AUTOSCAN_HOURS": hours})
            try:
                time.sleep(1)
                for side in (py, cs):
                    folder = side.dir / "srv" / "Films" / "Arrivé (2024)"
                    folder.mkdir()
                    shutil.copy2(side.dir / "srv" / "Films" / "Mire (2020)" / "Mire (2020).mkv", folder / "Arrivé (2024).mkv")
                time.sleep(wait)
                for side in (py, cs):
                    side.idle()
                runs = [[j for j in s.send("GET", "/api/jobs?log=1")[1]["jobs"] if j["label"] == "Mise à jour · tout"] for s in (py, cs)]
                last = [masked({k: v for k, v in r[0].items() if k != "id"}, s.dir / "srv") if r else None for r, s in zip(runs, (py, cs))]
                self.check(f"rescan toutes les {hours} h : le dernier rescan", *last)          # leur nombre dépend de l'instant où chaque serveur a démarré : comparé à part
                found = []
                for side in (py, cs):
                    conn = sqlite3.connect(f"file:{side.dir / 'data' / 'hub.db'}?mode=ro", uri=True)
                    found.append(sorted(r[0] for r in conn.execute("SELECT title FROM items WHERE type='movie'")))
                    conn.close()
                self.check(f"rescan toutes les {hours} h : films en base", *found)
                scans = [len(r) for r in runs]
                print(f"  rescan toutes les {hours} h : « Arrivé » en base Python {'Arrivé' in found[0]}, C# {'Arrivé' in found[1]} ; rescans de tout au journal {scans}", flush=True)
            finally:
                py.stop(); cs.stop()

    def occupe(self):
        """Le rescan périodique (toutes les 5,4 s) pendant qu'un enrichissement tourne, faute de réponse du faux TMDB : il est sauté, puis reprend une fois la place libre."""
        deads = {side: Dead("silent") for side in ("py", "cs")}
        py, cs = self.pair({"HUB_AUTOSCAN_HOURS": "0.0015", "TMDB_KEY": KEY}, {side: d.url for side, d in deads.items()})
        jobs_of = lambda s: s.send("GET", "/api/jobs?log=1")[1]["jobs"]
        rescans = lambda s: {j["id"] for j in jobs_of(s) if j["label"] == "Mise à jour · tout"}
        try:
            started = [s.send("POST", "/api/enrich", {"lib": "films"}) for s in (py, cs)]
            self.check("rescan sauté : enrichir films", *[(status, reply["job"]["label"]) for status, reply in started])          # son numéro dépend des rescans déjà passés
            time.sleep(2)
            before = [rescans(s) for s in (py, cs)]
            time.sleep(14)
            busy = [s.send("GET", "/api/jobs")[1]["busy"] for s in (py, cs)]
            during = [len(rescans(s) - b) for s, b in zip((py, cs), before)]
            for d in deads.values():
                d.release()
            for s in (py, cs):
                s.idle()
            time.sleep(14)
            after = [len(rescans(s) - b) for s, b in zip((py, cs), before)]
            self.check("rescan sauté : l'enrichissement tourne encore après 16 s", [True, True], busy)
            self.check("rescan sauté : aucun pendant l'enrichissement", [0, 0], during)
            self.check("rescan sauté : il reprend ensuite", [True, True], [n > 0 for n in after])
            print(f"  rescans pendant l'enrichissement {during}, ensuite {after}", flush=True)
        finally:
            for d in deads.values():
                d.release()
            py.stop(); cs.stop()

    def introuvable(self):
        """Un nom introuvable : celui du proxy (`.invalid`, qui n'existe nulle part), et sans réseau du tout (RESTES_SANS_RESEAU=1, dans un conteneur `--network none`) celui de TMDB et de MusicBrainz eux-mêmes."""
        cases = [("proxy introuvable", "http://proxy.invalid:9")]
        if os.environ.get("RESTES_SANS_RESEAU"):
            cases.append(("service introuvable", ""))
        for label, proxy in cases:
            py, cs = self.pair({"TMDB_KEY": KEY}, proxy=proxy)
            try:
                self.accounts(py, cs)
                for name, path in (("recherche de film", "/api/requests/search?q=Incep&kind=movie"), ("recherche d'artiste", "/api/requests/artists?q=Daft%20Punk")):
                    reply = self.both(py, cs, f"{label} : {name}", "GET", path, token="lecteur")
                    print(f"  {label}, {name} : {reply[0]}", flush=True)
                self.both(py, cs, f"{label} : enrichir films", "POST", "/api/enrich", {"lib": "films"})
                self.logs(py, cs, f"{label} : enrichir films")
            finally:
                py.stop(); cs.stop()

    def montage(self):
        """HUB_INBOX hors de HUB_DATA : un simple dossier (alerte sous Linux), un point de montage (RESTES_MONTAGE, pas d'alerte), un sous-dossier de ce point de montage (alerte, que le message dit d'ignorer).
        Les avertissements écrits au démarrage, sur la sortie d'erreur. Sous Windows, aucun des deux serveurs ne sait dire si un dossier est monté : aucune alerte attendue."""
        mount = os.environ.get("RESTES_MONTAGE")
        base = self.root / "montage"
        cases = [("dossier simple", base / "boite"), ("défaut, dans HUB_DATA", None)]
        if mount:
            cases += [("point de montage", Path(mount)), ("sous-dossier du point de montage", Path(mount) / "envois")]
        for label, inbox in cases:
            warned = {}
            for side, command, cwd in (("python", [sys.executable, "-m", "hub"], self.hub), ("csharp", self.api, None)):
                data, port = base / f"data-{side}-{len(warned)}-{label.replace(' ', '_')}", free_port()
                env = {**os.environ, "HUB_DATA": str(data), "HUB_SRV": str(self.root / "srv"), "HUB_PASSWORD": ADMIN, "TMDB_KEY": "", "PYTHONIOENCODING": "utf-8", "HUB_PORT": str(port), **({"HUB_INBOX": str(inbox)} if inbox else {})}
                log = base / f"{side}-{port}.log"
                log.parent.mkdir(parents=True, exist_ok=True)
                with open(log, "wb") as out:
                    p = subprocess.Popen(command, cwd=cwd, env=env, stdout=out, stderr=out, **({"creationflags": subprocess.CREATE_NEW_PROCESS_GROUP} if jobs.WINDOWS else {"start_new_session": True}))
                    for _ in range(150):
                        try:
                            socket.create_connection(("127.0.0.1", port), 0.5).close()
                            break
                        except OSError:
                            time.sleep(0.2)
                    time.sleep(1)
                    Server.stop(type("S", (), {"process": p})())
                text = log.read_text("utf-8", "replace")
                shown = str(inbox) if inbox else str(data / "inbox")
                warned[side] = [l.strip().replace(shown, "<boîte>") for l in text.splitlines() if "ATTENTION" in l]
            self.check(f"montage {label} : avertissements", warned["python"], warned["csharp"])
            print(f"  montage {label} : Python {warned['python']} | C# {warned['csharp']}", flush=True)


PARTS = ("discord", "sanscle", "reseau", "cadence", "attente", "entete", "verrou", "autoscan", "occupe", "introuvable", "montage")


def main():
    sys.stdout.reconfigure(errors="backslashreplace")
    args = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    args.add_argument("--hub", required=True, help="le dépôt media_hub")
    args.add_argument("--api", required=True, help="la commande qui lance media_hub_api")
    args.add_argument("parts", nargs="*", help="les parties à jouer (toutes par défaut) : " + ", ".join(PARTS))
    args = args.parse_args()
    unknown = [p for p in args.parts if p not in PARTS]
    if unknown:
        raise SystemExit(f"parties inconnues : {unknown}")
    hub = Path(args.hub).resolve()
    command = shlex.split(args.api)
    command[0] = str(Path(shutil.which(command[0]) or command[0]).resolve())
    root = Path(tempfile.mkdtemp(prefix="restes-"))
    try:
        bench = Bench(hub, command, root)
        for part in args.parts or PARTS:
            before, gaps = bench.count, len(bench.gaps)
            started = time.time()
            getattr(bench, part)()
            print(f"[{part}] {bench.count - before} comparaisons, {len(bench.gaps) - gaps} écart(s), {time.time() - started:.0f} s", flush=True)
    finally:
        remove_tree(root)
    print(f"restes : {bench.count} comparaisons, {len(bench.gaps)} écart(s)")
    return 1 if bench.gaps else 0


if __name__ == "__main__":
    sys.exit(main())
