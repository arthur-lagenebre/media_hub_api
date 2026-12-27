"""Les chemins inconnus, la sauvegarde, l'état et l'activité : le hub Python et media_hub_api démarrent chacun sur sa copie de la même médiathèque factice, puis reçoivent les mêmes requêtes.

    python parity/pages.py --hub ../media_hub --api "src/bin/Release/net10.0/media-hub-api.exe"

Comparés : chaque réponse (statut, en-têtes utiles, corps), les chemins inconnus avec et sans session (voir voulus.py),
le renouvellement d'une session à l'ancienne forme ou à mi-vie, et l'archive de sauvegarde (ses membres, son manifeste, la base qu'elle contient), sans dossier de travail laissé derrière elle.
"""
import argparse, hashlib, hmac, http.client, io, json, re, shlex, shutil, sqlite3, sys, tempfile, time, zipfile
from pathlib import Path

sys.path.insert(0, str(Path(__file__).parent))
import jobs, voulus
from cleanup import remove_tree
from jobs import ADMIN, Server, masked

HEADERS = ("content-type", "content-length", "cache-control", "location", "set-cookie", "etag", "content-disposition", "x-content-type-options", "accept-ranges")


def secret(data):
    conn = sqlite3.connect(f"file:{data / 'hub.db'}?mode=ro", uri=True)
    value = json.loads(conn.execute("SELECT value FROM kv WHERE key='secret'").fetchone()[0])
    conn.close()
    return value


def session(data, user, issued=None):
    """Un jeton de session signé comme le hub le signe : `id.mac` (l'ancienne forme) sans `issued`, sinon `id.émis.mac`."""
    conn = sqlite3.connect(f"file:{data / 'hub.db'}?mode=ro", uri=True)
    version = conn.execute("SELECT token_version FROM users WHERE id=?", (user,)).fetchone()[0]
    conn.close()
    bound = f"session:{user}:{version}" + ("" if issued is None else f":{issued}")
    mac = hmac.new(secret(data).encode(), bound.encode(), hashlib.sha256).hexdigest()
    return f"{user}.{mac}" if issued is None else f"{user}.{issued}.{mac}"


def raw(side, method, path, headers):
    conn = http.client.HTTPConnection("127.0.0.1", side.port, timeout=120)
    conn.putrequest(method, path, skip_accept_encoding=True)          # le chemin tel quel : `..` et `%2e` arrivent au serveur sans être corrigés
    for key, value in headers.items():
        conn.putheader(key, value)
    conn.endheaders()
    reply = conn.getresponse()
    body = reply.read()
    conn.close()
    return reply.status, {k.lower(): v for k, v in reply.getheaders() if k.lower() in HEADERS}, body


def shown(path, status, headers, body, archive, live):
    """Ce qui se compare d'une réponse : le corps JSON, une archive par son contenu, tout autre corps par son empreinte."""
    headers = dict(headers)
    if "content-disposition" in headers:
        headers["content-disposition"] = re.sub(r"\d{8}-\d{6}", "<date>", headers["content-disposition"])
    if path == "/api/backup" and status == 200:
        headers.pop("content-length", None)               # la taille compressée dépend du compresseur (zlib d'un côté, celui de .NET de l'autre) : le contenu est comparé membre par membre
    if path == "/api/activity" and status == 200:
        headers.pop("content-length", None)               # un caractère de plus quand `uptime` passe de 9 à 10 s : les deux serveurs ne démarrent pas ensemble, et le corps est comparé
    if archive and status == 200:
        return status, headers, archive_content(body, live)
    try:
        return status, headers, json.loads(body)
    except ValueError:
        return status, headers, hashlib.sha1(body).hexdigest() if body else ""


def archive_content(body, live):
    """Ce que contient l'archive ; la base par ses tables, son intégrité et sa taille, qui doit être celle de la base vivante (le nombre de pages d'une base dépend de l'ordre de ses écritures, pas de la sauvegarde)."""
    with zipfile.ZipFile(io.BytesIO(body)) as zip:
        names = [(i.filename, i.compress_type, i.file_size if i.filename != "hub.db" else "<base>") for i in zip.infolist()]
        size = zip.getinfo("hub.db").file_size
        manifest = json.loads(zip.read("manifest.json"))
        manifest["created"] = "<heure>"
        for row in manifest["files"]:
            if row["path"] == "hub.db":
                row["size"] = row["size"] == size
                row["sha256"] = "<base>"
        base = Path(tempfile.mkdtemp(prefix="archive-")) / "hub.db"
        base.write_bytes(zip.read("hub.db"))
        conn = sqlite3.connect(base)
        tables = {name: conn.execute(f'SELECT COUNT(*) FROM "{name}"').fetchone()[0] for (name,) in conn.execute("SELECT name FROM sqlite_master WHERE type='table' ORDER BY name")}
        journal = conn.execute("PRAGMA journal_mode").fetchone()[0]
        check = conn.execute("PRAGMA integrity_check").fetchone()[0]
        conn.close()
        shutil.rmtree(base.parent, ignore_errors=True)
        text = zip.read("manifest.json").decode()
        conn = sqlite3.connect(f"file:{live}?mode=ro", uri=True)
        same = size == conn.execute("PRAGMA page_count").fetchone()[0] * conn.execute("PRAGMA page_size").fetchone()[0]
        conn.close()
        return {"taille de la base vivante": same, "membres": names, "manifeste": manifest, "manifeste indenté": text.startswith("{\n \""), "tables": tables, "journal": journal, "intégrité": check}


def steps(side):
    """(nom, méthode, chemin, en-têtes) ; `{x}` : une valeur propre à chaque côté."""
    admin, user = {"Authorization": "Bearer {admin}"}, {"Authorization": "Bearer {lecteur}"}
    yield "ADD", None, None, None
    # l'interface web n'est plus servie par le C# : seuls les chemins qui sont un 404 des deux côtés se comparent
    for path in ("/absent.js", "/%2e%2e/hub.db", "/../hub.db", "/..%2f..%2fhub.db", "/api/", "/api/rien", "/media/rien", "/img/rien", "/book/rien"):
        yield f"site {path}", "GET", path, admin
    yield "site en POST", "POST", "/style.css", admin
    yield "site en DELETE", "DELETE", "/rien", admin
    for path in ("/", "/style.css", "/tmdb.svg", "/une/route", "/api/rien"):
        yield f"sans session {path}", "GET", path, {}
    yield "sans session, en POST", "POST", "/rien", {}
    yield "jeton de média sur le site", "GET", "/?token={media}", {}
    yield "état", "GET", "/api/state", admin
    yield "état du lecteur", "GET", "/api/state", user
    yield "état, session ancienne forme en Bearer", "GET", "/api/state", {"Authorization": "Bearer {ancien}"}
    yield "état, session à mi-vie", "GET", "/api/state", {"Authorization": "Bearer {mivie}"}
    yield "état, session récente", "GET", "/api/state", {"Authorization": "Bearer {recent}"}
    yield "état, session périmée", "GET", "/api/state", {"Authorization": "Bearer {perime}"}
    yield "état, jeton de média", "GET", "/api/state", {"Authorization": "Bearer {media}"}
    yield "HEAD état", "HEAD", "/api/state", admin
    yield "activité refusée", "GET", "/api/activity", user
    yield "activité", "GET", "/api/activity", admin
    yield "sauvegarde refusée", "GET", "/api/backup", user
    yield "sauvegarde sans session", "GET", "/api/backup", {}
    yield "sauvegarde", "GET", "/api/backup", admin
    yield "HEAD sauvegarde", "HEAD", "/api/backup", admin
    yield "activité après la sauvegarde", "GET", "/api/activity", admin
    yield "sauvegarde en POST", "POST", "/api/backup", admin


def compare(hub, api, root):
    jobs.build(root / "srv", hub)
    gaps, count, servers = [], 0, {}
    for side in ("py", "cs"):
        shutil.copytree(root / "srv", root / side / "srv", copy_function=shutil.copy2)
    try:
        for side in ("py", "cs"):
            command, cwd = ([sys.executable, "-m", "hub"], hub) if side == "py" else (api, None)
            servers[side] = Server(side, command, cwd, root, {"HUB_DATA": str(root / side / "data"), "HUB_SRV": str(root / side / "srv"), "HUB_PASSWORD": ADMIN})
        py, cs = servers["py"], servers["cs"]
        for side in servers.values():
            side.idle()
            data = root / side.label / "data"
            now = int(time.time())
            side.names = {"admin": side.token, "media": side.send("POST", "/api/token", {"user": "admin", "password": ADMIN}, token=None)[1]["media_token"], "ancien": session(data, "default"),
                          "mivie": session(data, "default", now - 91 * 86400), "recent": session(data, "default", now - 60), "perime": session(data, "default", now - 181 * 86400)}

        def fill(side, text):
            return re.sub(r"\{(\w+)\}", lambda m: str(side.names.get(m[1], m[0])), text)

        def plain(side, value):
            text = json.dumps(value, ensure_ascii=False, default=repr)
            for name, known in sorted(side.names.items(), key=lambda x: -len(str(x[1]))):
                if len(str(known)) > 6:
                    text = text.replace(str(known), "{" + name + "}")
            text = re.sub(r"default\.\d{10}\.[0-9a-f]{64}", "<jeton neuf>", text)
            return masked(json.loads(text), root)

        def check(name, left, right):
            nonlocal count
            count += 1
            left, right = timeless(plain(py, left)), timeless(plain(cs, right))
            if left != right:
                gaps.append(name)
                print(f"DIFFÉRENT  {name}\n  Python {json.dumps(left, ensure_ascii=False, default=repr)[:3000]}\n  C#     {json.dumps(right, ensure_ascii=False, default=repr)[:3000]}")

        statuses = {}
        for name, method, path, headers in steps(None):
            replies = []
            for side in (py, cs):
                if method is None:
                    status, made = side.send("POST", "/api/users", {"name": "lecteur", "password": "mot de passe lecteur"})
                    assert status == 201, made
                    side.names["lecteurid"] = made["id"]
                    side.names["lecteur"] = side.send("POST", "/api/token", {"user": "lecteur", "password": "mot de passe lecteur"}, token=None)[1]["token"]
                    continue
                status, kept, body = raw(side, method, fill(side, path), {k: fill(side, v) for k, v in headers.items()})
                if side is py:
                    status, kept, body = voulus.expected(method, status, kept, body)
                replies.append(shown(path, status, kept, body, path == "/api/backup" and method == "GET", root / side.label / "data" / "hub.db"))
            if method is None:
                continue
            statuses[replies[0][0]] = statuses.get(replies[0][0], 0) + 1
            check(f"{name} : {method} {path}", *replies)
        print("réponses : " + ", ".join(f"{n} en {status}" for status, n in sorted(statuses.items())))
        left, right = ([p.name for p in (root / side / "data").iterdir() if p.name.startswith(".")] for side in ("py", "cs"))
        check("dossiers de travail laissés dans HUB_DATA", sorted(left), sorted(right))
        if left or right:
            gaps.append("dossier de travail laissé")
            print(f"DOSSIER DE TRAVAIL LAISSÉ  Python {left}  C# {right}")
    finally:
        for side in servers.values():
            side.stop()
    return count, gaps


def timeless(value):
    """Sans les heures : celles de l'activité (`started`, `last`, `at`, `uptime`), la date d'un scan et celle du nom d'une sauvegarde ; ni la taille compressée d'une sauvegarde envoyée."""
    if isinstance(value, dict):
        clock = {"started", "last", "uptime", "at", "scanned"} | ({"bytes"} if value.get("kind") == "backup" else set())          # les octets d'une sauvegarde : sa taille compressée
        shown = {k: "<heure>" if k in clock and isinstance(v, (int, float)) else timeless(v) for k, v in value.items()}
        if value.get("kind") == "backup" and isinstance(shown.get("title"), str):
            shown["title"] = re.sub(r"\d{8}-\d{6}", "<date>", shown["title"])          # les deux sauvegardes peuvent tomber de part et d'autre d'une seconde
        return shown
    return [timeless(v) for v in value] if isinstance(value, list) else value


def main():
    sys.stdout.reconfigure(errors="backslashreplace")
    args = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    args.add_argument("--hub", required=True, help="le dépôt media_hub")
    args.add_argument("--api", required=True, help="la commande qui lance media_hub_api")
    args = args.parse_args()
    hub = Path(args.hub).resolve()
    command = shlex.split(args.api)
    command[0] = str(Path(shutil.which(command[0]) or command[0]).resolve())
    root = Path(tempfile.mkdtemp(prefix="pages-"))
    try:
        count, gaps = compare(hub, command, root)
    finally:
        remove_tree(root)
    print(f"site, sauvegarde et état : {count} comparaisons, {len(gaps)} écart(s)")
    return 1 if gaps else 0


if __name__ == "__main__":
    sys.exit(main())
