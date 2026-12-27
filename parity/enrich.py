"""L'enrichissement depuis le web, sur un faux TMDB, MusicBrainz et Wikipédia (fakeweb.py) : le hub Python et media_hub_api démarrent chacun sur sa copie de la même médiathèque factice et son propre faux service, puis on compare.

    python parity/enrich.py --hub ../media_hub --api "src/bin/Release/net10.0/media-hub-api.exe"

Comparés : chaque réponse des routes d'enrichissement (tâches, fiche TMDB d'une série, fiche MusicBrainz d'un artiste), les journaux et bilans des tâches (séries, notes, sagas, personnes, artistes), les tables items et kv
(heures masquées), les affiches et photos posées sous HUB_DATA/tmdb, les deux caches disque (noms et contenus des fichiers), et chaque appel reçu par le faux service (adresse, User-Agent, Accept, Authorization).
ENRICH_SHOW=1 affiche en plus les journaux Python, les appels reçus et les tables. Aucun appel ne sort de la machine : un proxy fermé est donné aux deux serveurs, la boucle locale seule y échappe. ffmpeg doit être dans le PATH.
"""
import argparse, hashlib, json, os, shlex, shutil, sqlite3, subprocess, sys, tempfile
from pathlib import Path

sys.path.insert(0, str(Path(__file__).parent))
import jobs
from cleanup import remove_tree
from fakeweb import FakeWeb, clean
from jobs import ADMIN, Server, masked

KEY = "cle-de-test-0123456789"
API, IMG, MB = "api.themoviedb.org", "image.tmdb.org", "musicbrainz.org"
B, C, CHOSEN, ABSENT = ("aaaaaaaa-1111-2222-3333-444444444444", "bbbbbbbb-1111-2222-3333-444444444444", "cccccccc-1111-2222-3333-444444444444", "dddddddd-1111-2222-3333-444444444444")
CLOCK = {"at", "fetched"}
SLOW = (503, {"status_message": "surchargé"}, {"Retry-After": "0"})


def ok(body, headers=None):
    return (200, body, headers or {})


def image(root, name, size):
    path = root / name
    subprocess.run(["ffmpeg", "-v", "error", "-y", "-f", "lavfi", "-i", f"testsrc=size={size}:rate=1", "-frames:v", "1", "-q:v", "4", str(path)], check=True)
    return path.read_bytes()


def routes(jpeg):
    """Ce que le faux service sait répondre ; le reste est un 404."""
    long_text = " ".join(f"Phrase numéro {n} sur l'histoire du groupe, ses disques et ses tournées." for n in range(1, 30))
    pic = (200, jpeg, {"Content-Type": "image/jpeg"})
    cast = [{"id": 1, "name": "Louis Hofmann", "total_episode_count": 26, "order": 0, "roles": [{"character": "Jonas", "episode_count": 26}, {"character": "Jonas âgé", "episode_count": 30}]},
            {"id": 2, "name": "Oliver  Masucci", "total_episode_count": 20, "order": 1, "roles": []}, {"id": 3, "name": "Homonyme", "total_episode_count": 5, "order": 3, "roles": [{"character": "A", "episode_count": 1}]},
            {"id": 4, "name": "homonyme", "total_episode_count": 5, "order": 2, "roles": [{"character": "B"}]}, {"id": 0, "name": "Zéro", "total_episode_count": 1, "order": 9},
            {"name": "Sans id", "total_episode_count": 1, "order": 5}, {"id": 5, "name": "", "total_episode_count": 30, "order": 0}, {"id": 6, "name": "Sans ordre", "total_episode_count": 1}]
    found = {
        (API, "/3/search/tv?query=Dark"): ok({"results": [{"id": 70523, "name": "Dark", "first_air_date": "2017-12-01", "vote_count": 5000, "overview": "Une série."}, {"id": 99999, "name": "dark ", "first_air_date": "2005-01-01", "vote_count": 3},
                                                       {"id": 4242, "name": "Darkness", "first_air_date": None, "vote_count": 10}]}),
        (API, "/3/search/tv?query=Ailleurs%20%26%20autre"): ok({"results": []}),
        (API, "/3/tv/70523"): ok({"id": 70523, "name": "Dark", "overview": "Résumé de Dark.", "genres": [{"id": 1, "name": "Drame"}, {"id": 2, "name": ""}, {"id": 3, "name": "Mystère"}], "first_air_date": "2017-12-01",
                                   "number_of_seasons": 3, "number_of_episodes": 26, "status": "Ended", "vote_average": 8.25, "vote_count": 4000, "poster_path": "/dark.jpg"}),
        (API, "/3/tv/70523/season/1"): ok({"overview": "Saison un."}),
        (API, "/3/tv/70523/season/2"): SLOW,
        (API, "/3/tv/70523/aggregate_credits"): ok({"cast": cast}),
        (API, "/3/tv/1234"): ok({"name": "Autre", "overview": "", "genres": [], "first_air_date": "", "vote_count": 0, "vote_average": 0, "status": None}),
        (IMG, "/t/p/w500/dark.jpg"): pic,
        (API, "/3/movie/209112"): ok({"id": 209112, "title": "Batman v Superman : L'Aube de la justice", "release_date": "2016-03-23", "poster_path": "/bvs.jpg", "belongs_to_collection": {"id": 999}, "vote_average": 6.04, "vote_count": 17000}),
        (API, "/3/collection/999"): ok({"parts": [{"id": 49521, "title": "Man of Steel", "release_date": "2013-06-12", "poster_path": "/mos.jpg"}, {"id": 209112, "title": "Batman v Superman", "release_date": "2016-03-23", "poster_path": "/bvs.jpg"},
                                               {"id": 555, "title": "Justice League", "release_date": "2017-11-15", "poster_path": "/jl.jpg"}, {"id": 556, "title": "Futur", "release_date": "2099-01-01", "poster_path": ""},
                                               {"id": 557, "title": "Sans date", "release_date": "", "poster_path": "/absente.jpg"}, {"title": "Sans identifiant"}]}),
        (API, "/3/movie/600"): ok({"id": 600, "title": "Le Prestige", "release_date": "2006-10-17", "poster_path": "/prestige.jpg"}),
        (API, "/3/movie/27205"): ok({"id": 27205, "vote_average": 8.4, "vote_count": 0}),
        (API, "/3/movie/49521"): [(500, {"status_message": "panne"}, {"Retry-After": "0"})],
        (API, "/3/person/525?append_to_response=movie_credits"): ok({"biography": "Réalisateur.", "birthday": "1970-07-30", "deathday": None, "place_of_birth": "Londres", "known_for_department": "Directing", "profile_path": "/nolan.jpg",
                                                                  "movie_credits": {"crew": [{"id": 27205, "job": "Director", "title": "Inception", "release_date": "2010-07-15", "poster_path": "/inc.jpg"},
                                                                                             {"id": 600, "job": "Director", "title": "Le Prestige", "release_date": "2006-10-17", "poster_path": "/prestige.jpg"},
                                                                                             {"id": 601, "job": "Writer", "title": "Écrit", "release_date": "2000-01-01"}, {"id": 602, "job": "Director", "title": "Futur", "release_date": "2099-01-01"},
                                                                                             {"id": "x", "job": "Director"}],
                                                                                    "cast": [{"id": 603, "title": "Caméo", "order": 3, "vote_count": 500, "release_date": "2001-01-01", "poster_path": ""},
                                                                                             {"id": 604, "title": "Figurant", "order": 20, "vote_count": 500, "release_date": "2001-01-01"}, {"id": 600, "title": "Le Prestige", "order": 1, "vote_count": 900, "release_date": "2006-10-17"}]}}),
        (API, "/3/person/6193?append_to_response=movie_credits"): ok({"biography": "  ", "profile_path": "/leo.jpg", "movie_credits": {"cast": [{"id": 27205, "order": 0, "vote_count": 30000, "release_date": "2010-07-15", "title": "Inception"}]}}),
        (API, "/3/person/6193?language=en-US"): ok({"biography": "Actor."}),
        (API, "/3/person/777?append_to_response=movie_credits"): (401, {"status_message": "clé"}, {}),
        (IMG, "/t/p/h632/nolan.jpg"): pic,
        (IMG, "/t/p/w342/prestige.jpg"): pic,
        (IMG, "/t/p/w342/mos.jpg"): (200, b"", {"Content-Type": "image/jpeg"}),
        (MB, f"/ws/2/artist/{B}?inc=url-rels+artist-rels+genres"): ok({"id": B, "name": "Artiste B", "type": "Group", "area": {"name": "France"}, "life-span": {"begin": "1993-05-01", "end": "2021-02-22", "ended": True}, "disambiguation": "groupe de test", "relations": [
            {"type": "official homepage", "url": {"resource": "https://artisteb.example/"}}, {"type": "social network", "url": {"resource": "https://www.facebook.com/artisteb"}},
            {"type": "social network", "url": {"resource": "javascript:alert(1)"}}, {"type": "youtube", "url": {"resource": "https://youtube.com/@b"}}, {"type": "bandcamp", "url": {"resource": "https://b.bandcamp.com/"}},
            {"type": "official homepage", "url": {"resource": "https://second.example/"}}, {"type": "discogs", "url": {"resource": "https://discogs.com/b"}}, {"type": "streaming", "url": {"resource": "https://open.spotify.com/b"}},
            {"type": "wikidata", "url": {"resource": "https://www.wikidata.org/wiki/Q42"}}, {"type": "wikipedia", "url": {"resource": "https://de.wikipedia.org/wiki/Artiste_B%C3%A9"}},
            {"type": "member of band", "direction": "backward", "artist": {"id": "m1", "name": "Zoé"}, "begin": "1993", "end": "2001", "ended": True, "attributes": ["guitar", "original"]},
            {"type": "member of band", "direction": "backward", "artist": {"id": "m1", "name": "Zoé"}, "begin": "2005", "ended": False, "attributes": ["vocals", "guitar"]},
            {"type": "member of band", "direction": "backward", "artist": {"id": "m2", "name": "alain"}, "begin": "1995-01", "end": "1999", "ended": True, "attributes": []},
            {"type": "member of band", "direction": "backward", "artist": {"id": "m4", "name": "Bob"}, "ended": True}, {"type": "member of band", "direction": "forward", "artist": {"id": "m3", "name": "X"}}]}),
        ("www.wikidata.org", "/wiki/Special:EntityData/Q42.json"): ok({"entities": {"Q42": {"sitelinks": {"enwiki": {"title": "Artist B"}, "frwiki": {"title": "Artiste Bé (groupe)"}}}}}),
        ("fr.wikipedia.org", "/api/rest_v1/page/summary/Artiste_B%C3%A9_%28groupe%29"): ok({"type": "standard", "title": "Artiste Bé (groupe)", "extract": long_text, "content_urls": {"desktop": {"page": "https://fr.wikipedia.org/wiki/Artiste_B%C3%A9_(groupe)"}}}),
        (MB, f"/ws/2/artist/{CHOSEN}?inc=url-rels+artist-rels+genres"): ok({"name": "Autre", "type": "Person", "life-span": {"begin": "1970"}, "relations": [{"type": "wikipedia", "url": {"resource": "https://en.wikipedia.org/wiki/Other_Person"}}]}),
        ("en.wikipedia.org", "/api/rest_v1/page/summary/Other_Person"): ok({"type": "disambiguation", "extract": "Plusieurs personnes."}),
        (MB, "/ws/2/artist/?query=artist%3A%22Artiste%20B%22%20OR%20alias%3A%22Artiste%20B%22&limit=10"): ok({"artists": [{"id": B, "name": "Artiste B", "score": 100, "type": "Group", "country": "FR"}, {"id": "x", "name": "Y", "score": None}]}),
    }
    return found


def steps(ids):
    """(nom, méthode, chemin, corps) ; `wait` : attendre la fin des tâches et comparer leurs journaux."""
    yield "enrichir sans droit", "POST", "/api/enrich", {"lib": "series"}, "user"
    for body in ({}, {"lib": "nulle"}, {"lib": 5}, {"lib": None}, {"lib": "livres"}):
        yield f"enrichir {body}", "POST", "/api/enrich", body, "admin"
    yield "séries", "POST", "/api/enrich", {"lib": "series"}, "wait"
    yield "série enrichie", "GET", f"/api/item/{ids['dark']}", None, "admin"
    yield "séries déjà faites", "POST", "/api/enrich", {"lib": "series"}, "wait"
    d = f"/api/item/{ids['dark']}/tmdb"
    yield "fiche TMDB sans droit", "GET", f"{d}?q=Dark", None, "user"
    yield "fiche TMDB d'un film", "GET", f"/api/item/{ids['movie']}/tmdb?q=Dark", None, "admin"
    yield "fiche TMDB inconnue", "GET", "/api/item/nulle/tmdb?q=Dark", None, "admin"
    yield "recherche vide", "GET", f"{d}?q=%20", None, "admin"
    yield "recherche", "GET", f"{d}?q=Dark", None, "admin"
    yield "recherche sans résultat", "GET", f"{d}?q=Ailleurs%20%26%20autre", None, "admin"
    for body in ({}, {"tmdb": "abc"}, {"tmdb": 5.5}, {"tmdb": True}, {"tmdb": "https://www.themoviedb.org/tv/1234-autre-serie?x=1"}):
        yield f"choix {body}", "POST", d, body, "admin"
    yield "série choisie", "GET", f"/api/item/{ids['dark']}", None, "admin"
    yield "choix retiré", "POST", d, {"tmdb": None}, "admin"
    yield "série revenue", "GET", f"/api/item/{ids['dark']}", None, "admin"
    yield "choix d'une fiche absente", "POST", d, {"tmdb": 31337}, "admin"
    yield "sagas ajoutées", "POST", "/api/sagas/add", {"name": "Nolan", "films": [27205, 600, 600]}, "admin"
    yield "sagas", "POST", "/api/enrich", {"lib": "films"}, "wait"
    yield "sagas de nouveau", "POST", "/api/enrich", {"lib": "films"}, "wait"
    yield "bibliothèque de films", "GET", "/api/library/films", None, "admin"
    for body in ({}, {"name": ""}, {"name": 5}, {"name": "x" * 201}, {"name": "Inconnu Total"}, {"name": "Joseph Gordon-Levitt"}):
        yield f"personne {str(body)[:40]}", "POST", "/api/enrich/person", body, "admin"
    yield "personne", "POST", "/api/enrich/person", {"name": "  christopher   NOLAN "}, "wait"
    yield "personne déjà connue", "POST", "/api/enrich/person", {"name": "Christopher Nolan"}, "wait"
    yield "fiche de la personne", "GET", "/api/person?name=Christopher%20Nolan", None, "admin"
    for body in ({"lib": 5}, {"lib": "musique"}, {"lib": "nulle"}):
        yield f"personnes {body}", "POST", "/api/enrich/people", body, "admin"
    yield "personnes", "POST", "/api/enrich/people", {}, "wait"
    yield "personnes des séries", "POST", "/api/enrich/people", {"lib": "series"}, "wait"
    a = f"/api/artist/musique/{ids['artist']}/musicbrainz"
    yield "MusicBrainz sans droit", "GET", f"{a}?q=Artiste%20B", None, "user"
    yield "MusicBrainz vide", "GET", f"{a}?q=", None, "admin"
    yield "MusicBrainz trop long", "GET", f"{a}?q={'x' * 201}", None, "admin"
    yield "MusicBrainz artiste inconnu", "GET", "/api/artist/musique/nulle/musicbrainz?q=x", None, "admin"
    yield "MusicBrainz", "GET", f"{a}?q=%20Artiste%20B%20", None, "admin"
    for body in ({}, {"mbid": "x"}, {"mbid": ABSENT}, {"mbid": f"https://musicbrainz.org/artist/{CHOSEN.upper()}/"}):
        yield f"fiche choisie {str(body)[:50]}", "POST", a, body, "admin"
    yield "artistes", "POST", "/api/enrich", {"lib": "musique"}, "wait"
    yield "artistes forcés", "POST", "/api/enrich", {"lib": "musique", "force": True}, "wait"
    yield "fiche d'artiste", "GET", f"/api/artist/musique/{ids['artist']}", None, "admin"
    yield "fiche choisie retirée", "POST", a, {"mbid": None}, "admin"
    yield "fiche d'artiste automatique", "GET", f"/api/artist/musique/{ids['artist']}", None, "admin"
    yield "affiche d'un film manquant", "GET", "/img/film/555?w=160", None, "admin"
    yield "photo de la personne", "GET", "/img/person/525?w=160", None, "admin"


def plant(data):
    """Des identifiants TMDB de personnes dans les étiquettes d'Inception, comme les écrit Metadata.py."""
    conn = sqlite3.connect(data / "hub.db")
    ident, meta = conn.execute("SELECT id, meta FROM items WHERE title='Inception'").fetchone()
    meta = json.loads(meta)
    meta["person_ids"] = {"Christopher Nolan": 525, "Leonardo DiCaprio": 6193, "Elliot Page": 777}
    meta["actors"] = [*meta.get("actors", []), "Joseph Gordon-Levitt"]
    conn.execute("UPDATE items SET meta=? WHERE id=?", (json.dumps(meta, ensure_ascii=False), ident))
    conn.commit()
    conn.close()


def kv(data):
    """Les tables items et kv, les heures masquées dans le JSON."""
    def mask(value):
        if isinstance(value, dict):
            return {k: "<heure>" if k in CLOCK and v is not None else mask(v) for k, v in value.items()}
        return [mask(v) for v in value] if isinstance(value, list) else value
    conn = sqlite3.connect(f"file:{data / 'hub.db'}?mode=ro", uri=True)
    rows = {"kv": sorted((k, json.dumps(mask(json.loads(v)), ensure_ascii=False)) for k, v in conn.execute("SELECT key, value FROM kv") if not k.startswith("scanned:") and k != "secret"),
            "items": sorted((r[0], r[1], r[2], r[3], json.dumps(mask(json.loads(r[4])), ensure_ascii=False)) for r in conn.execute("SELECT id, title, year, genres, meta FROM items")),
            "summaries": sorted(conn.execute("SELECT id, summary FROM items"))}
    conn.close()
    return rows


def disk(data):
    """{fichier: empreinte} des affiches, photos et caches."""
    return {f"{folder}/{p.name}": hashlib.sha1(p.read_bytes()).hexdigest() for folder in ("tmdb", "tmdb-cache", "musicbrainz-cache") if (data / folder).is_dir() for p in sorted((data / folder).iterdir())}


def compare(hub, api, root):
    """Rend (comparaisons, écarts)."""
    jobs.build(root / "srv", hub)
    jpeg = image(root, "photo.jpg", "40x30")
    gaps, count, servers, fakes = [], 0, {}, {"py": FakeWeb(routes(jpeg)), "cs": FakeWeb(routes(jpeg))}
    for side in ("py", "cs"):
        shutil.copytree(root / "srv", root / side / "srv", copy_function=shutil.copy2)
    closed = f"http://127.0.0.1:{jobs.free_port()}"
    launcher = str(Path(__file__).with_name("fakeweb.py"))

    def start(side):
        command, cwd = ([sys.executable, launcher, fakes["py"].url], hub) if side == "py" else (api, None)
        return Server(side, command, cwd, root, {"HUB_DATA": str(root / side / "data"), "HUB_SRV": str(root / side / "srv"), "HUB_PASSWORD": ADMIN, "TMDB_KEY": KEY, "HUB_WEB_FAKE": fakes["cs"].url,
                                                 "HTTPS_PROXY": closed, "HTTP_PROXY": closed, "https_proxy": closed, "http_proxy": closed, "NO_PROXY": "127.0.0.1,localhost", "no_proxy": "127.0.0.1,localhost"})

    try:
        for side in ("py", "cs"):
            servers[side] = start(side)
            servers[side].idle()
            servers[side].stop()
            plant(root / side / "data")
            servers[side] = start(side)
        py, cs = servers["py"], servers["cs"]
        for side in servers.values():
            side.idle()
            status, made = side.send("POST", "/api/users", {"name": "lecteur", "password": "mot de passe lecteur"})
            assert status == 201, made
            side.user = side.send("POST", "/api/token", {"user": "lecteur", "password": "mot de passe lecteur"})[1]["token"]

        def check(name, left, right):
            nonlocal count
            count += 1
            left, right = masked(left, root / "py"), masked(right, root / "cs")
            if left != right:
                gaps.append(name)
                print(f"DIFFÉRENT  {name}\n  Python {json.dumps(left, ensure_ascii=False, default=repr)[:2500]}\n  C#     {json.dumps(right, ensure_ascii=False, default=repr)[:2500]}")

        conn = sqlite3.connect(f"file:{root / 'py' / 'data' / 'hub.db'}?mode=ro", uri=True)
        first = lambda sql: conn.execute(sql).fetchone()[0]
        ids = {"dark": first("SELECT id FROM items WHERE title='Dark'"), "movie": first("SELECT id FROM items WHERE type='movie' ORDER BY id"), "artist": next(json.loads(m)["artist_id"] for (m,) in conn.execute("SELECT meta FROM items WHERE type='album'") if json.loads(m).get("artist_mbid") == B)}
        conn.close()
        statuses = {}
        for name, method, path, body, token in steps(ids):
            replies = []
            for side in (py, cs):
                status, reply = side.send(method, path, body, side.user if token == "user" else "admin")
                if token == "wait" and isinstance(reply, dict) and isinstance(reply.get("job"), dict):
                    reply["job"]["status"] = reply["job"]["started"] = "<selon l'instant>"
                replies.append((status, reply if isinstance(reply, (dict, list)) else hashlib.sha1(reply).hexdigest() if isinstance(reply, bytes) else reply))
            statuses[replies[0][0]] = statuses.get(replies[0][0], 0) + 1
            check(f"{name} : {method} {path[:80]}", *replies)
            if token == "wait":
                for side in servers.values():
                    side.idle()
                check(f"{name} : journaux des tâches", *(side.send("GET", "/api/jobs?log=1") for side in (py, cs)))
        print("réponses : " + ", ".join(f"{n} en {status}" for status, n in sorted(statuses.items())))
        left, right = kv(root / "py" / "data"), kv(root / "cs" / "data")
        for table in left:
            check(f"table {table}", left[table], right[table])
        check("fichiers sous HUB_DATA", disk(root / "py" / "data"), disk(root / "cs" / "data"))
        check("appels reçus par le faux service", fakes["py"].calls, fakes["cs"].calls)
        if os.environ.get("ENRICH_SHOW"):
            print(json.dumps(py.send("GET", "/api/jobs?log=1")[1], ensure_ascii=False, indent=1)[:20000])
            for call in fakes["py"].calls:
                reply = fakes["py"].routes.get((call["host"], clean(call["path"])), [(404,)])
                print(call["host"], call["path"], (reply[0] if isinstance(reply, list) else reply)[0])
            print(json.dumps(left, ensure_ascii=False, indent=0)[:15000])
        print(f"appels au faux service : {len(fakes['py'].calls)} (Python), {len(fakes['cs'].calls)} (C#) ; fichiers : {len(disk(root / 'py' / 'data'))}")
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
    root = Path(tempfile.mkdtemp(prefix="enrichissement-"))
    try:
        count, gaps = compare(hub, command, root)
    finally:
        remove_tree(root)
    print(f"enrichissement : {count} comparaisons, {len(gaps)} écart(s)")
    return 1 if gaps else 0


if __name__ == "__main__":
    sys.exit(main())
