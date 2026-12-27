"""Répétition du déploiement : le compose de media_hub, où deploy/docker-compose.extrait.yml remplace le service media_hub, sur la copie d'un hub.db écrit par le hub Python. Sous Windows, avec Docker.

    python parity/deploiement.py --hub ../media_hub [--base <copie de hub.db, ou sauvegarde .zip>]

Sans --base, une base factice est écrite par le hub Python de la version que déploie le compose (0.25.0, schéma 9). Avec --base, la copie donnée n'est que lue ; ni médias, ni valeurs affichées : seulement les adresses et les champs qui diffèrent.
Étapes : le compose fondu ; la même base ouverte par le hub Python 0.59.2 et par le C#, dont on compare les réponses et les tables ; l'usage courant (comptes par un vrai `docker exec -it`, écritures, sauvegarde, redémarrage, en-têtes de tailscale) ; le retour au hub Python ; la restauration d'une sauvegarde.
Le service tailscale est remplacé par un conteneur qui attend (même réseau partagé, aucun compte ni réseau extérieur) ; les proxys fermés bloquent TMDB et le reste.

Images à construire avant, du dossier qui contient les dépôts (`<v0.25.0>` : `git -C media_hub archive v0.25.0 | tar -x -C <v0.25.0>`) :

    docker buildx build -f media_hub_api/deploy/Dockerfile --build-context media_workshop=media_workshop -t media_hub_api:local media_hub_api
    docker buildx build -f media_hub/deploy/Dockerfile --build-context media_library=media_library -t media_hub_essai:0.59.2 media_hub
    docker buildx build -f <v0.25.0>/deploy/Dockerfile --build-context media_library=media_library -t media_hub_essai:0.25.0 <v0.25.0>

ffmpeg est dans un volume `media-hub-essai-ffmpeg`, rempli par deploy/fetch-ffmpeg.sh (fins de ligne Unix).
"""
import argparse, http.client, json, re, shutil, socket, sqlite3, subprocess, sys, tempfile, time
from pathlib import Path

from cleanup import remove_tree

HERE = Path(__file__).resolve().parent
REPO = HERE.parent
OLD, PYTHON, CSHARP = "media_hub_essai:0.25.0", "media_hub_essai:0.59.2", "media_hub_api:local"
NAME, TAIL, PROJECT, FFMPEG = "media-hub-essai", "media-hub-essai-tailscale", "media-hub-essai", "media-hub-essai-ffmpeg"
PASSWORD = "mot de passe essai"
VOLUMES = [f"{PROJECT}-{x}" for x in ("avant", "python", "csharp", "restaure")]
CLOSED = {"HTTPS_PROXY": "http://127.0.0.1:9", "HTTP_PROXY": "http://127.0.0.1:9", "NO_PROXY": "127.0.0.1,localhost"}
CLOCK = {"uptime", "queued", "started", "ended", "last", "seconds", "media_token", "token"}


def docker(*args, check=True, **kw):
    r = subprocess.run(["docker", *args], stdout=subprocess.PIPE, stderr=subprocess.STDOUT, text=True, encoding="utf-8", errors="replace", **kw)
    if check and r.returncode:
        raise SystemExit(f"docker {' '.join(args)[:300]}\n{r.stdout[-1500:]}")
    return r.stdout


class Essai:
    def __init__(self, hub, base):
        self.hub, self.base = hub, base
        self.root = Path(tempfile.mkdtemp(prefix="deploiement-"))
        self.ok = self.total = 0
        with socket.socket() as s:
            s.bind(("127.0.0.1", 0))
            self.port = s.getsockname()[1]
        for lib in ("Films", "Series", "Musique", "Livres"):
            (self.root / "srv" / lib).mkdir(parents=True)
        env = (hub / "deploy" / ".env.example").read_text("utf-8")
        for key, value in {"TS_AUTHKEY": "", "HUB_PASSWORD": PASSWORD, "APPS": (self.root / "apps").as_posix(), "MEDIA": (self.root / "srv").as_posix(), "HUB_INBOX_KEEP_FREE": "0"}.items():
            env = re.sub(rf"(?m)^{key}=.*$", f"{key}={value}", env)
        (self.root / ".env").write_text(env, encoding="utf-8")

    def check(self, name, cond, detail=""):
        self.total += 1
        self.ok += bool(cond)
        print(("OK    " if cond else "ÉCHEC ") + name + (f" — {detail}" if detail and not cond else ""), flush=True)
        return bool(cond)

    # ------------------------------------------------------------------ le compose
    def files(self, image, volume):
        """Le compose de media_hub, l'extrait pour le C#, puis ce que l'essai change : l'image, les noms, le port, /data et /opt/ffmpeg dans des volumes, tailscale remplacé."""
        extra = {"services": {"tailscale": {"image": PYTHON, "container_name": TAIL, "restart": "no", "entrypoint": ["sleep", "infinity"], "stop_grace_period": "1s"},
                              "media_hub": {"image": image, "container_name": NAME, "restart": "no", "environment": CLOSED,
                                            "volumes": [{"type": "volume", "source": "data", "target": "/data"}, {"type": "volume", "source": "ffmpeg", "target": "/opt/ffmpeg", "read_only": True}]}},
                 "volumes": {"data": {"external": True, "name": volume}, "ffmpeg": {"external": True, "name": FFMPEG}}}
        text = json.dumps(extra, ensure_ascii=False)
        text = text.replace('"stop_grace_period": "1s"', f'"stop_grace_period": "1s", "ports": !override ["127.0.0.1:{self.port}:8080"], "volumes": !reset []')
        (self.root / "essai.yml").write_text(text, encoding="utf-8")
        return [self.hub / "deploy" / "docker-compose.yml", *([REPO / "deploy" / "docker-compose.extrait.yml"] if image == CSHARP else []), self.root / "essai.yml"]

    def compose(self, files, *args, check=True):
        return docker("compose", "-p", PROJECT, "--project-directory", str(self.root), "--env-file", str(self.root / ".env"), *[x for f in files for x in ("-f", str(f))], *args, check=check)

    def up(self, image, volume):
        self.current = self.files(image, volume)
        self.compose(self.current, "up", "-d")
        for _ in range(150):
            try:
                if self.send("GET", "/api/state", token=None, raw=True)[0] in (200, 401):
                    return
            except OSError:
                pass
            time.sleep(0.2)
        raise SystemExit(f"{image} ne répond pas\n{docker('logs', NAME, check=False)[-1500:]}")

    def down(self):
        """Arrête comme TrueNAS ; rend (code de sortie, journal)."""
        self.compose(self.current, "stop", "media_hub")
        code, log = docker("inspect", "-f", "{{.State.ExitCode}}", NAME).strip(), docker("logs", NAME)
        self.compose(self.current, "down", "-v")          # les volumes de l'essai sont externes : seuls partent les anonymes
        return code, log

    def clone(self, source, target):
        docker("run", "--rm", "--user", "0", "-v", f"{source}:/a:ro", "-v", f"{target}:/b", "--entrypoint", "sh", PYTHON, "-c", "cp -a /a/. /b/ && chown -R 1000:1000 /b")

    def database(self, volume, name):
        """Une copie de la base du volume (serveur arrêté, WAL compris), ouverte sur l'hôte."""
        out = self.root / name
        out.mkdir(exist_ok=True)
        docker("create", "--name", f"{NAME}-copie", "-v", f"{volume}:/data", PYTHON)
        try:
            docker("cp", f"{NAME}-copie:/data/hub.db", str(out / "hub.db"))
            for tail in ("-wal", "-shm"):
                docker("cp", f"{NAME}-copie:/data/hub.db{tail}", str(out / f"hub.db{tail}"), check=False)
        finally:
            docker("rm", "-v", f"{NAME}-copie")
        conn = sqlite3.connect(out / "hub.db")
        conn.row_factory = sqlite3.Row
        return conn

    # ------------------------------------------------------------------ les requêtes
    def send(self, method, path, body=None, token="admin", raw=False, headers=None):
        conn = http.client.HTTPConnection("127.0.0.1", self.port, timeout=60)
        token = getattr(self, "admin", None) if token == "admin" else token
        data = body if isinstance(body, bytes) or body is None else json.dumps(body).encode()
        conn.request(method, path, data, {**({"Authorization": f"Bearer {token}"} if token else {}), **(headers or {})})
        r = conn.getresponse()
        data = r.read()
        conn.close()
        if raw:
            return r.status, data
        try:
            return r.status, json.loads(data)
        except ValueError:
            return r.status, None

    def login(self, name, password=PASSWORD):
        return (self.send("POST", "/api/token", {"user": name, "password": password}, token=None)[1] or {}).get("token")

    def idle(self):
        for _ in range(600):
            if not self.send("GET", "/api/jobs")[1]["busy"]:
                return
            time.sleep(0.3)
        raise SystemExit("les tâches ne finissent pas")

    def read(self, tokens):
        """Ce que chaque compte voit : {(compte, adresse): (statut, JSON)}."""
        out = {}
        for who, (token, admin) in tokens.items():
            get = lambda path: out.setdefault((who, path), self.send("GET", path, token=token))[1]
            state = get("/api/state") or {}
            for path in ("/api/home", "/api/recommendations", "/api/playlists", "/api/me/settings", "/api/suggestions?mine=1", "/api/requests", "/api/inbox?mine=1", "/api/search?q=a", "/api/search?q=the"):
                get(path)
            for p in (out[who, "/api/playlists"][1] or {}).get("playlists", []):
                get(f"/api/playlist/{p['id']}")
            for lib in state.get("libraries", []):
                for item in (get(f"/api/library/{lib['id']}") or {}).get("items", [])[:40]:
                    get(f"/api/item/{item['id']}")
            if admin:
                for path in ("/api/users", "/api/suggestions", "/api/inbox"):
                    get(path)
        return out


def timeless(value):
    if isinstance(value, dict):
        return {k: "<heure>" if k in CLOCK else timeless(v) for k, v in value.items()}
    return [timeless(v) for v in value] if isinstance(value, list) else value


def gap(a, b, path=""):
    """Le chemin du premier champ qui diffère, sans sa valeur."""
    if isinstance(a, dict) and isinstance(b, dict):
        return next((g for k in sorted(set(a) | set(b)) if (g := gap(a.get(k, ...), b.get(k, ...), f"{path}.{k}"))), None)
    if isinstance(a, list) and isinstance(b, list) and len(a) == len(b):
        return next((g for i, (x, y) in enumerate(zip(a, b)) if (g := gap(x, y, f"{path}[{i}]"))), None)
    return None if a == b and type(a) is type(b) or a == b and not isinstance(a, bool) and not isinstance(b, bool) else path or "(tout)"


def tables(conn):
    names = [r[0] for r in conn.execute("SELECT name FROM sqlite_master WHERE type='table' AND name NOT LIKE 'sqlite_%' ORDER BY name")]
    rows = {n: sorted((json.dumps({k: r[k] for k in sorted(r.keys())}, ensure_ascii=False, default=repr) for r in conn.execute(f'SELECT * FROM "{n}"'))) for n in names}
    version = next((int(r["value"]) for r in conn.execute("SELECT key, value FROM kv") if r["key"] in ("schema", "schema_version", "version")), None)
    return version, {n: sorted(r[1] for r in conn.execute(f'PRAGMA table_info("{n}")')) for n in names}, rows


def config(e):
    """« À fondre » : une fois l'extrait posé, le service media_hub ne diffère de celui de media_hub que par l'image (et `pull_policy`, puisqu'elle n'est publiée nulle part), et tailscale est intact."""
    main, extract = e.hub / "deploy" / "docker-compose.yml", REPO / "deploy" / "docker-compose.extrait.yml"
    before, after = (json.loads(e.compose(files, "config", "--format", "json"))["services"] for files in ([main], [main, extract]))
    changed = {k for k in set(before["media_hub"]) | set(after["media_hub"]) if before["media_hub"].get(k) != after["media_hub"].get(k)}
    e.check("compose : seules l'image du service media_hub et sa pull_policy changent", changed == {"image", "pull_policy"}, str(changed))
    e.check("compose : tailscale inchangé", before["tailscale"] == after["tailscale"])
    alone = json.loads(e.compose([main, extract], "config", "--format", "json"))["services"]["media_hub"]
    e.check("compose : compte 1000:1000, sans capacité, réseau de tailscale", alone["user"] == "1000:1000" and alone["cap_drop"] == ["ALL"] and alone["network_mode"] == "service:tailscale")


def fill(e):
    """La base factice, par l'API du hub Python 0.25.0 : comptes, droits, progression, avis, playlists, suggestions."""
    sys.path[1:1] = [str(e.hub), str(e.hub.parent / "media_library")]
    from tests import fixtures
    shutil.rmtree(e.root / "srv")
    fixtures.build_library(e.root / "srv")
    fixtures.write_video(e.root / "srv" / "Films" / "Mire (2020)" / "Mire (2020).mkv")
    e.up(OLD, VOLUMES[0])
    e.admin = e.login("admin")
    for _ in range(300):
        if all(l["scanned"] for l in e.send("GET", "/api/state")[1]["libraries"]):
            break
        time.sleep(0.3)
    e.idle()
    e.send("POST", "/api/users", {"name": "Léa", "password": PASSWORD})
    paul = e.send("POST", "/api/users", {"name": "Paul", "password": PASSWORD})[1]
    e.send("POST", f"/api/user/{paul['id']}/rights", {"rights": {"films": {"view": False}}})
    lea = e.login("Léa")
    films = e.send("GET", "/api/library/films", token=lea)[1]["items"]
    done = []
    for k, film in enumerate(films):
        entry = e.send("GET", f"/api/item/{film['id']}", token=lea)[1]["entries"][0]["id"]
        done.append(e.send("POST", "/api/progress", {"entry": entry, "position": 10 + k, "duration": 100}, token=lea)[0])
        done.append(e.send("POST", f"/api/item/{film['id']}/rating", {"rating": "up" if k % 2 else "down"}, token=lea)[0])
    album = e.send("GET", "/api/library/musique", token=lea)[1]["items"][0]
    tracks = [x["id"] for x in e.send("GET", f"/api/item/{album['id']}", token=lea)[1]["entries"]]
    done.append(e.send("POST", "/api/playlists", {"name": "Été 🎵", "entries": tracks}, token=lea)[0])
    done.append(e.send("POST", "/api/suggestions", {"category": "evolution", "text": "Une « idée »"}, token=lea)[0])
    e.check("base factice écrite par le hub 0.25.0", films and all(s in (200, 201) for s in done), str(done))
    e.issued = {"Léa": lea, "admin": e.admin}              # des jetons émis par l'ancien hub : les appareils déjà connectés
    e.down()


def given(e):
    """La copie donnée, posée dans un volume : l'original n'est jamais ouvert, ni monté."""
    e.issued = {}
    docker("create", "--name", f"{NAME}-pose", "-v", f"{VOLUMES[0]}:/data", PYTHON)
    try:
        docker("cp", str(e.base), f"{NAME}-pose:/data/{'avant.zip' if e.base.suffix == '.zip' else 'hub.db'}")
        for tail in ("-wal", "-shm"):
            if e.base.suffix != ".zip" and Path(f"{e.base}{tail}").exists():
                docker("cp", f"{e.base}{tail}", f"{NAME}-pose:/data/hub.db{tail}")
    finally:
        docker("rm", "-v", f"{NAME}-pose")
    docker("run", "--rm", "--user", "0", "-v", f"{VOLUMES[0]}:/data", "--entrypoint", "sh", PYTHON, "-c", "chown -R 1000:1000 /data")
    if e.base.suffix == ".zip":
        docker("run", "--rm", "--user", "1000:1000", "-v", f"{VOLUMES[0]}:/data", PYTHON, "python", "-m", "hub", "restore", "/data/avant.zip")


def tokens_of(e, conn):
    from hub import accounts
    raw = conn.execute("SELECT value FROM kv WHERE key='secret'").fetchone()[0]
    try:
        raw = json.loads(raw)
    except ValueError:
        pass
    return {r["name"]: (accounts.session_token(raw, r), r["role"] == "admin") for r in conn.execute("SELECT * FROM users ORDER BY id")}


def compare(e):
    """La même base ouverte par chacun des deux hubs : les réponses, puis les tables."""
    old = e.database(VOLUMES[0], "avant")
    version, _, rows = tables(old)
    print(f"      base de départ : schéma {version}, {len(rows['users'])} compte(s), {len(rows['items'])} fiches, {len(rows['progress'])} progressions", flush=True)
    tokens = tokens_of(e, old)
    old.close()
    admin = next(t for t, a in tokens.values() if a)
    seen, dbs = {}, {}
    for side, image, volume in (("python", PYTHON, VOLUMES[1]), ("csharp", CSHARP, VOLUMES[2])):
        e.clone(VOLUMES[0], volume)
        e.admin = admin
        e.up(image, volume)
        e.idle()
        seen[side] = e.read(tokens)
        if side == "python":
            zipped = docker("exec", NAME, "python", "-m", "hub", "backup", "/data/python.zip")
            e.check("sauvegarde faite par le hub Python", "python.zip" in zipped, zipped[-300:])
        if side == "csharp" and e.issued:
            e.check("les jetons émis par l'ancien hub ouvrent toujours la session", all(e.send("GET", "/api/me/settings", token=t)[0] == 200 for t in e.issued.values()))
        code, log = e.down()
        e.check(f"{side} : " + ("arrêt propre, " if side == "csharp" else "") + "journal sans alerte ni exception", (code == "0" or side == "python") and not re.search(r"ATTENTION|Traceback|Exception|Unhandled", log), f"{code}\n{log[-1500:]}")
        if code != "0":
            print(f"      {side} : arrêté en force par Docker (code {code})", flush=True)
        conn = e.database(volume, side)
        dbs[side] = tables(conn)
        e.check(f"{side} : base intacte (integrity_check)", conn.execute("PRAGMA integrity_check").fetchone()[0] == "ok")
        conn.close()
    p, c = seen["python"], seen["csharp"]
    gaps = [(path, p.get((w, path), (None, None))[0], c.get((w, path), (None, None))[0], g) for w, path in sorted(set(p) | set(c)) if (g := gap(timeless(list(p.get((w, path), ()))), timeless(list(c.get((w, path), ())))))]
    bad = [k for k, v in c.items() if v[0] != 200 and p.get(k, (0,))[0] == 200]
    e.check(f"mêmes réponses : {len(p)} adresses ({sum(v[0] == 200 for v in p.values())} en 200) lues par {len(tokens)} compte(s)", not gaps and not bad, "\n" + "\n".join(f"        {g}" for g in gaps[:15]) + f"\n        {len(gaps)} écart(s)")
    e.check(f"migrée au même schéma ({dbs['python'][0]}), mêmes tables et colonnes", dbs["python"][:2] == dbs["csharp"][:2], f"{dbs['python'][0]} {dbs['csharp'][0]}")
    differ = [n for n in dbs["python"][2] if dbs["python"][2][n] != dbs["csharp"][2].get(n)]
    e.check(f"mêmes lignes dans les {len(dbs['python'][2])} tables", not differ, str({n: (len(dbs['python'][2][n]), len(dbs['csharp'][2].get(n, []))) for n in differ}))
    lost = [n for n in ("users", "progress", "playlists", "rights") if n in rows and len(rows[n]) > len(dbs["csharp"][2][n])]
    e.check("rien de perdu (comptes, progressions, playlists, droits)", not lost, str(lost))


def inside(e, script):
    """Un script Python dans le conteneur de tailscale : même boucle locale que `tailscale serve`."""
    return docker("exec", TAIL, "python", "-c", script)


def usage(e):
    """L'usage courant sur la base migrée par le C#."""
    from clavier_windows import run
    e.up(CSHARP, VOLUMES[2])
    who = docker("exec", NAME, "sh", "-c", "id -u; id -g; grep -E '^(CapEff|NoNewPrivs)' /proc/1/status").split()
    e.check("conteneur : 1000:1000, aucune capacité, no-new-privileges", who[:2] == ["1000", "1000"] and "0000000000000000" in who and who[-1] == "1", str(who))
    state = e.send("GET", "/api/state")[1]
    e.check("ffmpeg et ffprobe de /opt/ffmpeg", state.get("ffmpeg") and state.get("ffprobe"))
    command = ["docker", "exec", "-it", NAME, "dotnet", "/app/media-hub-api.dll"]
    typed = ["mot de passé tapé €\r"]
    got = run(command, None, ["user", "add", "Essai-Déploiement", "--admin"], e.root / "x", typed, typed)
    e.check("`docker exec -it … user add` au clavier", got["code"] == 0 and not any("tapé €" in line for line in got["écran"]), json.dumps(got, ensure_ascii=False))
    mine = e.login("essai-déploiement", "mot de passé tapé €")
    e.check("connexion avec ce mot de passe", mine)
    typed = ["un autre mot de passe\r"]
    got = run(command, None, ["user", "passwd", "essai-déploiement"], e.root / "x", typed, typed)
    e.check("`docker exec -it … user passwd`, l'ancienne session tombe", got["code"] == 0 and e.send("GET", "/api/me/settings", token=mine)[0] == 401, json.dumps(got, ensure_ascii=False))
    mine = e.login("essai-déploiement", "un autre mot de passe")
    e.mine = mine
    done = [e.send("POST", "/api/suggestions", {"category": "evolution", "text": "écrite par le C#"}, token=mine)[0], e.send("POST", "/api/inbox?name=essai.mkv", b"x" * 100_000, token=mine)[0]]
    films = (e.send("GET", "/api/library/films", token=mine)[1] or {}).get("items", [])
    if films:
        entry = e.send("GET", f"/api/item/{films[0]['id']}", token=mine)[1]["entries"][0]["id"]
        done += [e.send("POST", "/api/progress", {"entry": entry, "position": 33, "duration": 100}, token=mine)[0], e.send("POST", f"/api/item/{films[0]['id']}/rating", {"rating": "up"}, token=mine)[0]]
        if not e.base:
            mire = next(f for f in films if f["title"] == "Mire")
            entry = e.send("GET", f"/api/item/{mire['id']}", token=mine)[1]["entries"][0]["id"]
            status, data = e.send("GET", f"/media/{entry}/stream?m=remux&ca=0&k=0&h=0&c=2&a=0", token=mine, raw=True)
            e.check("remux par le ffmpeg figé", status == 200 and len(data) > 1000, f"{status} {data[:200]}")
    e.check("écritures : suggestion, envoi, progression, avis", all(s in (200, 201) for s in done), str(done))
    out = json.loads(inside(e, f"""
import http.client, json
def ask(address, path, method='GET', body=None, extra={{}}):
    c = http.client.HTTPConnection('127.0.0.1', 8080, timeout=20)
    c.request(method, path, body, {{'X-Forwarded-For': address, 'X-Forwarded-Proto': 'https', 'X-Forwarded-Host': 'nas.exemple.ts.net', 'Host': 'nas.exemple.ts.net', **extra}})
    r = c.getresponse(); data = r.read(); return r.status, r.getheader('Set-Cookie'), data
body = json.dumps({{'user': 'essai-d\\u00e9ploiement', 'password': 'un autre mot de passe'}})
login = ask('203.0.113.7', '/api/token', 'POST', body)
bearer = {{'Authorization': 'Bearer ' + json.loads(login[2])['token']}}
print(json.dumps([login[0], login[1], ask('100.100.1.2', '/api/state', extra=bearer)[0]]))
"""))
    e.check("par la boucle locale avec les en-têtes de tailscale : connexion sans cookie, état", out == [200, None, 200], str(out))
    saved = docker("exec", NAME, "dotnet", "/app/media-hub-api.dll", "backup", "/data/apres.zip")
    e.check("`docker exec … backup`", "apres.zip" in saved, saved[-300:])
    started = time.time()
    docker("restart", NAME)
    for _ in range(100):
        try:
            if e.send("GET", "/api/me/settings", token=mine)[0] == 200:
                break
        except OSError:
            time.sleep(0.2)
    e.check("redémarrage : la session tient", e.send("GET", "/api/me/settings", token=mine)[0] == 200)
    print(f"      redémarré en {time.time() - started:.1f} s", flush=True)
    code, log = e.down()
    e.check("arrêt propre, journal sans alerte ni exception", code == "0" and not re.search(r"ATTENTION|Exception|Unhandled", log), f"{code}\n{log[-1500:]}")


def rollback(e):
    """Retour en arrière : le hub Python reprend la base que le C# a migrée et écrite."""
    for image in (PYTHON, OLD):
        e.up(image, VOLUMES[2])
        mine = e.login("essai-déploiement", "un autre mot de passe")
        users = e.send("GET", "/api/users", token=mine)[0]
        ideas = json.dumps(e.send("GET", "/api/suggestions", token=mine)[1], ensure_ascii=False)
        e.check(f"retour à {image.split(':')[1]} : compte créé par le C#, session du C#, suggestion du C#", mine and users == 200 and e.send("GET", "/api/me/settings", token=e.mine)[0] == 200 and "écrite par le C#" in ideas, f"{bool(mine)} {users}")
        code, log = e.down()
        warned = [line.strip()[:200] for line in log.splitlines() if "ATTENTION" in line]
        e.check(f"retour à {image.split(':')[1]} : journal sans trace d'erreur", "Traceback" not in log, log[-1200:])
        if warned:
            print(f"      il avertit : {warned}", flush=True)
    conn = e.database(VOLUMES[2], "retour")
    e.check("base intacte après l'aller-retour", conn.execute("PRAGMA integrity_check").fetchone()[0] == "ok")
    conn.close()


def restore(e):
    """La sauvegarde faite par le hub Python, restaurée par le C# dans un /data vide (comme dans deploy/README.md)."""
    docker("run", "--rm", "--user", "0", "-v", f"{VOLUMES[3]}:/data", "--entrypoint", "sh", PYTHON, "-c", "chown 1000:1000 /data")
    out = docker("run", "--rm", "--user", "1000:1000", "-v", f"{VOLUMES[3]}:/data", "-v", f"{VOLUMES[1]}:/avant:ro", CSHARP, "dotnet", "/app/media-hub-api.dll", "restore", "/avant/python.zip", check=False)
    e.up(CSHARP, VOLUMES[3])
    e.check("sauvegarde du hub Python restaurée par le C#, sessions gardées", e.send("GET", "/api/users")[0] == 200, out[-400:])
    e.down()


def main():
    sys.stdout.reconfigure(encoding="utf-8")
    sys.path.insert(0, str(HERE))
    ap = argparse.ArgumentParser()
    ap.add_argument("--hub", required=True)
    ap.add_argument("--base", help="une copie de hub.db, ou une sauvegarde .zip")
    args = ap.parse_args()
    hub, base = Path(args.hub).resolve(), Path(args.base).resolve() if args.base else None
    if base and not base.is_file():
        raise SystemExit(f"{base} introuvable")
    sys.path.insert(1, str(hub))
    if docker("ps", "-aq", "--filter", f"name={NAME}").strip():
        raise SystemExit(f"des conteneurs {NAME} existent déjà")
    docker("volume", "inspect", FFMPEG)
    for v in VOLUMES:
        if not docker("volume", "inspect", v, check=False).startswith("[]"):
            raise SystemExit(f"le volume {v} existe déjà")
    e = Essai(hub, base)
    try:
        for v in VOLUMES:
            docker("volume", "create", v)
        docker("run", "--rm", "--user", "0", "-v", f"{VOLUMES[0]}:/data", "--entrypoint", "sh", PYTHON, "-c", "chown 1000:1000 /data")
        config(e)
        (given if base else fill)(e)
        for step in (compare, usage, rollback, restore):
            step(e)
    finally:
        for name in (NAME, TAIL, f"{NAME}-copie", f"{NAME}-pose"):
            docker("rm", "-f", "-v", name, check=False)
        docker("network", "rm", f"{PROJECT}_default", check=False)
        for v in VOLUMES:
            docker("volume", "rm", "-f", v, check=False)
        remove_tree(e.root)
    print(f"{e.ok} contrôles sur {e.total}")
    return 0 if e.ok == e.total else 1


if __name__ == "__main__":
    sys.exit(main())
