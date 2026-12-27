"""La boîte de réception : le hub Python et media_hub_api démarrent chacun sur sa copie de la même médiathèque factice, avec un ancien dossier de compte à migrer, puis reçoivent les mêmes envois.

    python parity/boite.py --hub ../media_hub --api "src/bin/Release/net10.0/media-hub-api.exe"

Comparés : chaque réponse (envois refusés ou rangés, listes, téléchargements avec Range, suppressions), l'arborescence de la boîte (noms et contenus), et le dossier de chaque compte dans la base.
"""
import argparse, hashlib, http.client, json, os, shlex, shutil, sqlite3, sys, tempfile
from pathlib import Path

sys.path.insert(0, str(Path(__file__).parent))
import jobs
from cleanup import remove_tree
from jobs import ADMIN, Server, masked

LONG = "Très long titre " * 20
DATED = 1_700_000_000          # la première des dates données aux fichiers de la boîte


def chunked(side, path, token):
    """Un envoi en morceaux, sans Content-Length."""
    conn = http.client.HTTPConnection("127.0.0.1", side.port, timeout=60)
    conn.request("POST", path, iter([b"abc", b"def"]), {"Authorization": f"Bearer {side.token if token == 'admin' else token}"}, encode_chunked=True)
    reply = conn.getresponse()
    text = reply.read()
    conn.close()
    return reply.status, json.loads(text)


def ranged(side, path, token, span):
    conn = http.client.HTTPConnection("127.0.0.1", side.port, timeout=60)
    conn.request("GET", path, headers={"Authorization": f"Bearer {side.token if token == 'admin' else token}", **({"Range": span} if span else {})})
    reply = conn.getresponse()
    body = reply.read()
    conn.close()
    headers = {k: reply.getheader(k) for k in ("Content-Type", "Content-Range", "Content-Length", "Content-Disposition", "X-Content-Type-Options", "Cache-Control", "Accept-Ranges")}
    return reply.status, headers, body if reply.status >= 400 else hashlib.sha1(body).hexdigest()


def q(text):
    from urllib.parse import quote
    return quote(text, safe="")


def steps():
    """(nom, compte, méthode, chemin, corps brut)."""
    up = "/api/inbox?name="
    for who, path, body in (("lecteur", up + "a.mkv", b"x"), ("envoyeur", "/api/inbox", b"x"), ("envoyeur", up, b"x"), ("envoyeur", up + "film.exe", b"x"), ("envoyeur", up + "sans", b"x"), ("envoyeur", up + q(".mkv"), b"x"),
                            ("envoyeur", up + q(" .. "), b"x"), ("envoyeur", up + "a.mkv", b""), ("envoyeur", up + q("dossier/sous\\dir:x?.MKV"), b"un"), ("envoyeur", up + "CON.srt", b"deux"), ("envoyeur", up + q("lpt¹.txt.zip"), b"trois"),
                            ("envoyeur", up + q(LONG + ".mkv"), b"quatre"), ("envoyeur", up + q("été.mkv"), b"cinq"), ("envoyeur", up + q("été.mkv"), b"six"), ("envoyeur", up + q("‮fichier.mkv"), b"sept"),
                            ("envoyeur", up + "a.mkv&dir=" + q("../x"), b"x"), ("envoyeur", up + "a.mkv&dir=" + q("a\\b"), b"x"), ("envoyeur", up + "a.mkv&dir=" + q("a/b/c/d/e"), b"x"), ("envoyeur", up + "a.mkv&dir=" + q("a//b"), b"x"),
                            ("envoyeur", up + "a.mkv&dir=" + q("Série/Saison 1"), b"huit"), ("envoyeur", up + "a.mkv&dir=" + q("série/SAISON 1"), b"neuf"), ("envoyeur", up + "b.mkv&dir=" + q("a/b/c/d"), b"dix"),
                            ("envoyeur", up + "c.mkv&dir=" + q(" CON / x. "), b"onze"), ("admin", up + "admin.mkv", b"douze"), ("admin", up + "admin.mkv&dir=", b"treize")):
        yield f"envoi {who} {path[:70]}", who, "POST", path, body
    yield "envoi en morceaux", "envoyeur", "CHUNKED", up + "m.mkv", None
    for who, query in (("admin", ""), ("admin", "?mine=1"), ("envoyeur", "?mine=1"), ("lecteur", "?mine=1"), ("envoyeur", "")):
        yield f"liste {who} {query}", who, "GET", "/api/inbox" + query, None
    for who, path, span in (("admin", "/api/inbox/envoyeur/a.mkv", None), ("admin", "/api/inbox/envoyeur/a.mkv?dir=" + q("Série/Saison 1"), None), ("admin", "/api/inbox/envoyeur/a.mkv?dir=" + q("série/saison 1"), "bytes=1-2"),
                            ("admin", "/api/inbox/envoyeur/a%20(2).mkv?dir=" + q("Série/Saison 1"), "bytes=9-"), ("admin", "/api/inbox/envoyeur/a.mkv?dir=" + q("../envoyeur"), None), ("admin", "/api/inbox/envoyeur/a.mkv.part", None),
                            ("admin", "/api/inbox/admin/old.mkv", "bytes=0-0"), ("admin", "/api/inbox/nulle/a.mkv", None), ("envoyeur", "/api/inbox/envoyeur/a.mkv", None), ("admin", "/api/inbox/envoyeur/" + q("été.mkv"), None),
                            ("admin", "/api/inbox/envoyeur/" + q("_CON.srt"), None)):
        yield f"fichier {who} {path[:70]} {span}", who, "RANGE", path, span
    for who, path in (("envoyeur", "/api/inbox/admin/admin.mkv"), ("lecteur", "/api/inbox/envoyeur/a.mkv"), ("envoyeur", "/api/inbox/envoyeur/b.mkv?dir=" + q("a/b/c/d")), ("envoyeur", "/api/inbox/envoyeur/b.mkv?dir=" + q("a/b/c/d")),
                      ("envoyeur", "/api/inbox/envoyeur/a.mkv?dir=" + q("Série/Saison 1")), ("admin", "/api/inbox/envoyeur/a%20(2).mkv?dir=" + q("Série/Saison 1")), ("admin", "/api/inbox/admin/old.mkv")):
        yield f"suppression {who} {path[:70]}", who, "DELETE", path, None
    yield "renommage", "admin", "RENAME", None, None
    yield "envoi après renommage", "envoyeur", "POST", up + "apres.mkv", b"quatorze"
    yield "suppression du compte", "admin", "DROP", None, None
    yield "liste finale", "admin", "GET", "/api/inbox", None


def tree(inbox):
    return sorted((p.relative_to(inbox).as_posix(), hashlib.sha1(p.read_bytes()).hexdigest() if p.is_file() else "<dossier>") for p in inbox.rglob("*")) if inbox.is_dir() else []


def date_files(inbox):
    """Les mêmes dates des deux côtés avant chaque liste, qui se range par date à la seconde : deux envois du même fichier peuvent tomber dans deux secondes différentes. Cinq dates seulement, mêlées : des fichiers de même date se rangent alors par compte, dossier et nom."""
    for n, path in enumerate(sorted((p for p in inbox.rglob("*") if p.is_file()), key=lambda p: p.relative_to(inbox).as_posix())):
        os.utime(path, (DATED + n * 7 % 5 * 60,) * 2)


def folders(data):
    conn = sqlite3.connect(f"file:{data / 'hub.db'}?mode=ro", uri=True)
    rows = sorted(conn.execute("SELECT name, inbox_dir FROM users"))
    conn.close()
    return rows


def compare(hub, api, root):
    jobs.build(root / "srv", hub)
    gaps, count, servers = [], 0, {}
    for side in ("py", "cs"):
        shutil.copytree(root / "srv", root / side / "srv", copy_function=shutil.copy2)
        old = root / side / "data" / "inbox" / "default"
        old.mkdir(parents=True)
        (old / "old.mkv").write_bytes(b"ancien envoi")
        (old / "abandon.mkv.part").write_bytes(b"x")
    try:
        for side in ("py", "cs"):
            command, cwd = ([sys.executable, "-m", "hub"], hub) if side == "py" else (api, None)
            servers[side] = Server(side, command, cwd, root, {"HUB_DATA": str(root / side / "data"), "HUB_SRV": str(root / side / "srv"), "HUB_PASSWORD": ADMIN})
        py, cs = servers["py"], servers["cs"]
        for side in servers.values():
            side.idle()
            side.tokens, side.ids = {"admin": "admin"}, {}
            for name in ("envoyeur", "lecteur"):
                status, made = side.send("POST", "/api/users", {"name": name, "password": f"mot de passe {name}"})
                assert status == 201, made
                side.ids[name] = made["id"]
                if name == "envoyeur":
                    side.send("POST", f"/api/user/{made['id']}/upload", {"upload": True})
                side.tokens[name] = side.send("POST", "/api/token", {"user": name, "password": f"mot de passe {name}"})[1]["token"]

        def check(name, left, right):
            nonlocal count
            count += 1
            left, right = (json.loads(json.dumps(masked(x, root), default=repr).replace(side.ids["envoyeur"], "<envoyeur>").replace(side.ids["lecteur"], "<lecteur>")) for x, side in ((left, py), (right, cs)))
            if left != right:
                gaps.append(name)
                print(f"DIFFÉRENT  {name}\n  Python {json.dumps(left, ensure_ascii=False, default=repr)[:2500]}\n  C#     {json.dumps(right, ensure_ascii=False, default=repr)[:2500]}")

        check("dossiers migrés au démarrage", tree(root / "py" / "data" / "inbox"), tree(root / "cs" / "data" / "inbox"))
        statuses = {}
        for name, who, method, path, body in steps():
            replies = []
            for side in (py, cs):
                token = side.tokens[who]
                if method == "GET":
                    date_files(root / side.label / "data" / "inbox")
                if method == "CHUNKED":
                    reply = chunked(side, path, token)
                elif method == "RANGE":
                    reply = ranged(side, path, token, body)
                elif method == "RENAME":
                    reply = side.send("POST", f"/api/user/{side.ids['envoyeur']}/rename", {"name": "Envoyeur Renommé"})
                elif method == "DROP":
                    reply = side.send("POST", f"/api/user/{side.ids['envoyeur']}/delete", {})
                else:
                    reply = side.send(method, path, None, token, raw=body)
                replies.append(reply)
            statuses[replies[0][0]] = statuses.get(replies[0][0], 0) + 1
            check(f"{name} : {method} {(path or '')[:80]}", *replies)
        print("réponses : " + ", ".join(f"{n} en {status}" for status, n in sorted(statuses.items())))
        left, right = tree(root / "py" / "data" / "inbox"), tree(root / "cs" / "data" / "inbox")
        check("arborescence de la boîte", left, right)
        check("dossier de chaque compte", folders(root / "py" / "data"), folders(root / "cs" / "data"))
        print(f"boîte : {len(left)} fichiers et dossiers")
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
    root = Path(tempfile.mkdtemp(prefix="boite-"))
    try:
        count, gaps = compare(hub, command, root)
    finally:
        remove_tree(root)
    print(f"boîte de réception : {count} comparaisons, {len(gaps)} écart(s)")
    return 1 if gaps else 0


if __name__ == "__main__":
    sys.exit(main())
