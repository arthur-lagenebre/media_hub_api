"""Les demandes (films, séries, artistes) et leurs recherches, sur un faux TMDB et un faux MusicBrainz (fakeweb.py) : le hub Python et media_hub_api démarrent chacun sur sa copie de la même médiathèque factice, puis on compare.

    python parity/demandes.py --hub ../media_hub --api "src/bin/Release/net10.0/media-hub-api.exe"

Comparés : chaque réponse (recherches, demandes faites, rejointes, refusées, retirées, états, accusés de réception, affiches), le journal de la tâche « Affiches des demandes », les tables requests et request_users (heures masquées), les affiches posées sous HUB_DATA/tmdb,
et chaque appel reçu par le faux service. Aucun appel ne sort de la machine. ffmpeg doit être dans le PATH (pour fabriquer l'affiche servie).
"""
import argparse, hashlib, json, shlex, shutil, sqlite3, sys, tempfile
from pathlib import Path

sys.path.insert(0, str(Path(__file__).parent))
import jobs
from cleanup import remove_tree
from enrich import KEY, image, ok
from fakeweb import FakeWeb
from jobs import ADMIN, Server, masked

API, IMG, MB = "api.themoviedb.org", "image.tmdb.org", "musicbrainz.org"
GROUP = "AbCdEf01-1111-2222-3333-444444444444"
CLOCK = {"created", "updated", "asked"}


def routes(jpeg):
    pic = (200, jpeg, {"Content-Type": "image/jpeg"})
    found = [{"id": 27205, "title": "Inception", "release_date": "2010-07-15", "overview": "Un rêve. " * 60}, {"id": 600, "title": "Le Prestige", "release_date": "2006-10-17", "overview": "Magie."},
             {"id": 601, "title": "Adulte", "adult": True}, {"id": 0, "title": "Zéro"}, {"id": "x", "title": "Texte"}, {"id": 602.0, "title": "Virgule"}, {"id": True, "title": "Booléen"},
             {"id": 603, "title": None, "release_date": "2010-7-1"}, {"id": 604, "release_date": "２０１０-07-15"}] + [{"id": 700 + n, "title": f"Suite {n}"} for n in range(12)]
    mb = "/ws/2/artist/?query=artist%3A%22{0}%22%20OR%20alias%3A%22{0}%22&limit=10"
    return {
        (API, "/3/search/movie?query=Incep"): ok({"results": found}),
        (API, "/3/search/tv?query=Incep"): ok({"results": [{"id": 1399, "name": "Game", "first_air_date": "2011-04-17", "overview": "Trônes."}]}),
        (API, "/3/search/movie?query=Incep%20%26%20co"): ok([1, 2]),
        (API, "/3/search/movie?query=panne"): (500, {"status_message": "panne"}, {}),
        (API, "/3/search/movie?query=absent"): (404, {"status_message": "absent"}, {}),
        (API, "/3/search/tv?query=cl%C3%A9"): (401, {"status_message": "clé"}, {}),
        (API, "/3/movie/600"): ok({"title": "Le Prestige", "release_date": "2006-10-17", "poster_path": "/prestige.jpg"}),
        (API, "/3/tv/1399"): ok({"name": "Game", "first_air_date": "2011-04-17", "poster_path": "/got.jpg"}),
        (API, "/3/movie/888"): ok({"title": "Adulte", "adult": True}),
        (API, "/3/movie/999"): ok({"title": "  " + "Long " * 60, "release_date": "2099", "poster_path": "pas une image"}),
        (API, "/3/movie/1001"): ok({"title": "Sans image", "poster_path": "/absente.jpg"}),
        (IMG, "/t/p/w342/prestige.jpg"): pic,
        (IMG, "/t/p/w342/got.jpg"): pic,
        (MB, mb.format("Daft%20Punk")): ok({"artists": [{"id": "0123abcd-1111-2222-3333-444444444444", "name": "Daft Punk", "type": "Group", "country": "FR", "life-span": {"begin": "1993-05", "end": "2021-02-22"}, "disambiguation": " duo "},
                                                       {"id": GROUP, "name": "Nouveau Groupe", "type": None, "life-span": {"begin": "19xx"}}, {"id": "pas-un-mbid", "name": "X"}, {"id": "1234abcd-1111-2222-3333-444444444444", "name": "Various Artists"},
                                                       {"id": "2234abcd-1111-2222-3333-444444444444", "name": "Avec\u0007contrôle"}, {"id": "3234abcd-1111-2222-3333-444444444444", "name": 5}, "pas un objet"]}),
        (MB, mb.format("Nouveau%20Groupe")): ok({"artists": [{"id": GROUP, "name": "Nouveau Groupe", "country": "BE"}]}),
        (MB, mb.format("vide")): ok({"count": 0}),
        (MB, mb.format("panne")): (503, {"error": "occupé"}, {"Retry-After": "0"}),
    }


def steps(ids):
    """(nom, compte, méthode, chemin, corps) ; un corps `bytes` part tel quel."""
    for who, query in (("sans", "q=Incep"), ("lecteur", ""), ("lecteur", "q=a"), ("lecteur", "q=%20%E2%80%8Ba%20"), ("lecteur", "q=" + "x" * 101), ("lecteur", "q=Incep&kind=book"), ("lecteur", "q=Incep&kind="),
                       ("lecteur", "q=Incep&kind=movie"), ("voisin", "q=%20Incep%20"), ("lecteur", "q=INCEP"), ("lecteur", "q=Incep%20%26%20co"), ("lecteur", "q=panne"), ("lecteur", "q=absent"), ("lecteur", "q=cl%C3%A9&kind=show")):
        yield f"recherche {who} {query}", who, "GET", f"/api/requests/search?{query}", None
    for who, query in (("sans", "q=x"), ("lecteur", "q="), ("lecteur", "q=%20%20"), ("lecteur", "q=" + "x" * 201), ("lecteur", "q=Daft%20Punk"), ("voisin", "q=Daft%20Punk"), ("lecteur", "q=Nouveau%20Groupe"), ("lecteur", "q=vide"), ("lecteur", "q=panne")):
        yield f"artistes {who} {query}", who, "GET", f"/api/requests/artists?{query}", None
    for who, body in (("sans", {"kind": "movie", "tmdb": 600}), ("lecteur", b"pas du json"), ("lecteur", b"[1]"), ("lecteur", {}), ("lecteur", {"kind": "book"}), ("lecteur", {"kind": "movie"}), ("lecteur", {"kind": "movie", "tmdb": 5.0}),
                      ("lecteur", {"kind": "movie", "tmdb": True}), ("lecteur", {"kind": "movie", "tmdb": -3}), ("lecteur", {"kind": "movie", "tmdb": 1 << 53}), ("lecteur", {"kind": "movie", "tmdb": 27205}),
                      ("lecteur", {"kind": "movie", "tmdb": 600, "note": 5}), ("lecteur", {"kind": "movie", "tmdb": 600, "note": "x" * 201}), ("lecteur", {"kind": "movie", "tmdb": 600, "year": "20x"}), ("lecteur", {"kind": "movie", "tmdb": 600, "year": True}),
                      ("lecteur", {"kind": "movie", "tmdb": 600, "note": "  merci  ", "title": "ignoré", "year": 2000}), ("lecteur", {"kind": "movie", "tmdb": 600}), ("voisin", {"kind": "movie", "tmdb": 600, "note": "moi aussi"}),
                      ("lecteur", {"kind": "movie", "tmdb": 777}), ("lecteur", {"kind": "movie", "tmdb": 888}), ("lecteur", {"kind": "show", "tmdb": 1399, "year": ""}),
                      ("lecteur", {"kind": "artist"}), ("lecteur", {"kind": "artist", "name": 5}), ("lecteur", {"kind": "artist", "name": "Various Artists"}), ("lecteur", {"kind": "artist", "name": " ́ "}), ("lecteur", {"kind": "artist", "name": "a b"}),
                      ("lecteur", {"kind": "artist", "name": "x" * 201}), ("lecteur", {"kind": "artist", "name": "Daft  PUNK"}), ("lecteur", {"kind": "artist", "name": "Nouveau Groupe", "mbid": "pas-un-mbid"}),
                      ("lecteur", {"kind": "artist", "name": "Nouveau Groupe", "mbid": GROUP, "note": "svp"}), ("voisin", {"kind": "artist", "name": "nouveau  groupe", "mbid": "bbbbbbbb-1111-2222-3333-444444444444"}),
                      ("lecteur", {"kind": "movie", "tmdb": 999}), ("admin", {"kind": "movie", "tmdb": 999}), ("admin", {"kind": "movie", "tmdb": 1001, "title": "Titre du corps"}), ("voisin", {"kind": "show", "tmdb": 1399})):
        yield f"demande {who} {str(body)[:60]}", who, "POST", "/api/requests", body
    yield "attente", "wait", None, None, None
    for who, query in (("lecteur", "mine=1"), ("voisin", "mine=1"), ("sans", "mine=1"), ("lecteur", ""), ("admin", ""), ("admin", "status=pending"), ("admin", "status=bogus"), ("admin", "status=")):
        yield f"liste {who} {query}", who, "GET", f"/api/requests?{query}", None
    first, show, artist, late = 1, 2, 3, 4
    for who, rid, body in (("lecteur", late, {"status": "declined"}), ("admin", late, {}), ("admin", late, {"status": "bogus"}), ("admin", late, {"status": "declined", "reason": 5}), ("admin", late, {"status": "declined", "reason": "x" * 201}),
                           ("admin", 99, {"status": "added"}), ("admin", late, {"status": "declined", "reason": "  pas dispo "}), ("admin", show, {"status": "added", "reason": "ignoré"}), ("admin", show, {"status": "pending"})):
        yield f"état {who} {rid} {str(body)[:40]}", who, "POST", f"/api/requests/{rid}/status", body
    yield "refusée redemandée", "voisin", "POST", "/api/requests", {"kind": "movie", "tmdb": 999}
    for who, rid in (("lecteur", show), ("lecteur", 99), ("sans", first)):
        yield f"vu {who} {rid}", who, "POST", f"/api/requests/{rid}/ack", {}
    for who, rid in (("lecteur", artist), ("sans", first), ("voisin", 99), ("voisin", artist), ("admin", show), ("lecteur", show)):
        yield f"retrait {who} {rid}", who, "POST", f"/api/requests/{rid}/delete", {}
    for who, rid in (("lecteur", first), ("voisin", first), ("sans", first), ("admin", 5), ("admin", artist), ("admin", 99)):
        yield f"affiche {who} {rid}", who, "GET", f"/img/request/{rid}?w=160", None
    yield "liste finale", "admin", "GET", "/api/requests", None
    yield "liste finale du lecteur", "lecteur", "GET", "/api/requests?mine=1", None


def tables(data):
    conn = sqlite3.connect(f"file:{data / 'hub.db'}?mode=ro", uri=True)
    out = {}
    for table in ("requests", "request_users"):
        columns = [r[1] for r in conn.execute(f"PRAGMA table_info({table})")]
        out[table] = sorted(tuple((c, "<heure>" if c in ("created", "updated") else repr(v)) for c, v in zip(columns, row)) for row in conn.execute(f"SELECT * FROM {table}"))
    conn.close()
    return out


def posters(data):
    folder = data / "tmdb"
    return {p.name: hashlib.sha1(p.read_bytes()).hexdigest() for p in sorted(folder.iterdir())} if folder.is_dir() else {}


def compare(hub, api, root):
    jobs.build(root / "srv", hub)
    jpeg = image(root, "photo.jpg", "40x30")
    gaps, count, servers, fakes = [], 0, {}, {"py": FakeWeb(routes(jpeg)), "cs": FakeWeb(routes(jpeg))}
    for side in ("py", "cs"):
        shutil.copytree(root / "srv", root / side / "srv", copy_function=shutil.copy2)
    closed = f"http://127.0.0.1:{jobs.free_port()}"
    launcher = str(Path(__file__).with_name("fakeweb.py"))
    try:
        for side in ("py", "cs"):
            command, cwd = ([sys.executable, launcher, fakes["py"].url], hub) if side == "py" else (api, None)
            servers[side] = Server(side, command, cwd, root, {"HUB_DATA": str(root / side / "data"), "HUB_SRV": str(root / side / "srv"), "HUB_PASSWORD": ADMIN, "TMDB_KEY": KEY, "HUB_WEB_FAKE": fakes["cs"].url, "HUB_REQUEST_MAX": "3",
                                                               "HTTPS_PROXY": closed, "HTTP_PROXY": closed, "https_proxy": closed, "http_proxy": closed, "NO_PROXY": "127.0.0.1,localhost", "no_proxy": "127.0.0.1,localhost"})
        py, cs = servers["py"], servers["cs"]
        for side in servers.values():
            side.idle()
            side.tokens, side.ids = {"admin": "admin"}, {}
            for name, flag in (("lecteur", True), ("voisin", True), ("sans", False)):
                status, made = side.send("POST", "/api/users", {"name": name, "password": f"mot de passe {name}"})
                assert status == 201, made
                side.ids[made["id"]] = f"<{name}>"
                if flag:
                    side.send("POST", f"/api/user/{made['id']}/request", {"request": True})
                if name == "voisin":
                    side.send("POST", f"/api/user/{made['id']}/rights", {"rights": {"musique": {"view": False}}})
                side.tokens[name] = side.send("POST", "/api/token", {"user": name, "password": f"mot de passe {name}"})[1]["token"]

        def named(value, side):
            """Les identifiants de comptes, tirés au hasard de chaque côté, remplacés par les noms."""
            text = json.dumps(value, default=repr, ensure_ascii=False).replace('"asked"', '"created"')
            for ident, name in side.ids.items():
                text = text.replace(ident, name)
            return json.loads(text)

        def check(name, left, right):
            nonlocal count
            count += 1
            left, right = named(left, py), named(right, cs)
            left, right = masked(left, root / "py"), masked(right, root / "cs")
            if left != right:
                gaps.append(name)
                print(f"DIFFÉRENT  {name}\n  Python {json.dumps(left, ensure_ascii=False, default=repr)[:2500]}\n  C#     {json.dumps(right, ensure_ascii=False, default=repr)[:2500]}")

        statuses = {}
        for name, who, method, path, body in steps({}):
            if who == "wait":
                for side in (py, cs):
                    side.idle()
                check("journal des tâches", *(side.send("GET", "/api/jobs?log=1") for side in (py, cs)))
                continue
            replies = []
            for side in (py, cs):
                raw = body if isinstance(body, bytes) else None
                status, reply = side.send(method, path, None if raw else body, side.tokens[who], raw=raw)
                replies.append((status, hashlib.sha1(reply).hexdigest() if isinstance(reply, bytes) and status == 200 else reply))
            statuses[replies[0][0]] = statuses.get(replies[0][0], 0) + 1
            check(f"{name} : {method} {path[:80]}", *replies)
        for side in (py, cs):
            side.idle()
        check("journal final des tâches", *(side.send("GET", "/api/jobs?log=1") for side in (py, cs)))
        print("réponses : " + ", ".join(f"{n} en {status}" for status, n in sorted(statuses.items())))
        left, right = tables(root / "py" / "data"), tables(root / "cs" / "data")
        for table in left:
            check(f"table {table}", sorted(named(left[table], py)), sorted(named(right[table], cs)))
        check("affiches sous HUB_DATA/tmdb", posters(root / "py" / "data"), posters(root / "cs" / "data"))
        check("appels reçus par le faux service", fakes["py"].calls, fakes["cs"].calls)
        print(f"appels au faux service : {len(fakes['py'].calls)} (Python), {len(fakes['cs'].calls)} (C#) ; demandes : {len(left['requests'])}, demandeurs : {len(left['request_users'])}")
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
    root = Path(tempfile.mkdtemp(prefix="demandes-"))
    try:
        count, gaps = compare(hub, command, root)
    finally:
        remove_tree(root)
    print(f"demandes : {count} comparaisons, {len(gaps)} écart(s)")
    return 1 if gaps else 0


if __name__ == "__main__":
    sys.exit(main())
