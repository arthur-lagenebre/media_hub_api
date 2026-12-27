"""Les corrections de l'administrateur : le hub Python et media_hub_api démarrent chacun sur une base neuve et sa copie de la même médiathèque factice, puis on compare.

    python parity/corrections.py --hub ../media_hub --api "src/bin/Release/net10.0/media-hub-api.exe"

Comparés : la correction d'un artiste (nom, genres, résumé, pays, années, fiche choisie), ses liens, sa photo (envoyée, recadrée, ramenée de l'ancien nom), les pochettes des albums
manquants, la correction d'un album et son affiche, la fiche et la photo d'une personne ; chaque réponse, puis les tables items et kv, et les octets de chaque photo écrite (dans
HUB_DATA comme dans la médiathèque). Les images sont faites par ffmpeg, qui doit être dans le PATH ; aucun appel à TMDB ni à MusicBrainz.
"""
import argparse, hashlib, json, shlex, shutil, sqlite3, subprocess, sys, tempfile
from pathlib import Path

sys.path.insert(0, str(Path(__file__).parent))
import jobs
from cleanup import remove_tree
from jobs import ADMIN, Server, masked

MBID = "aaaaaaaa-1111-2222-3333-444444444444"
CHOSEN = "cccccccc-1111-2222-3333-444444444444"
PERSON = 1234


def image(root, name, codec, size="64x48"):
    """Une image de test faite par ffmpeg : un dégradé, pour que recadrer change les octets."""
    path = root / name
    subprocess.run(["ffmpeg", "-v", "error", "-y", "-f", "lavfi", "-i", f"testsrc=size={size}:rate=1", "-frames:v", "1", *codec, str(path)], check=True)
    return path.read_bytes()


def sheet(mbid, name):
    """Une fiche gardée par « Fiches artistes », posée à la main : le banc ne parle pas à MusicBrainz."""
    return {"name": name, "type": "Group", "area": "France", "begin": "1993", "end": "2021", "ended": True, "disambiguation": "", "members": [],
            "links": [{"label": "Site officiel", "url": "https://daftpunk.example/"}, {"label": "Bandcamp", "url": "https://x.bandcamp.com/"}, {"label": "Autre", "url": "https://autre.example/"}],
            "wiki": {"url": "https://fr.wikipedia.org/wiki/X", "extract": "Résumé de Wikipédia.", "lang": "fr"}, "sheet": 3}


def plant(data, srv, ids, png):
    """Ce que la passe d'enrichissement aurait gardé : une fiche d'artiste, une fiche de personne ; une photo à l'ancien nom ; des albums manquants dont un pointe hors de la médiathèque."""
    conn = sqlite3.connect(data / "hub.db")
    rows = [(f"artist:{MBID}", {"fetched": "2026-01-01", "info": sheet(MBID, "Artiste B")}), (f"artist:{CHOSEN}", {"fetched": "2026-01-01", "info": sheet(CHOSEN, "Autre fiche")}),
            (f"personinfo:{PERSON}", {"at": 0, "films": [], "info": {"biography": "Bio de TMDB.", "birthday": "1970-01-01", "deathday": "", "place_of_birth": "Paris", "known_for_department": "Acting", "profile_path": "/p.jpg"}}),
            ("personinfo:4321", {"at": 0, "films": []})]
    wanted = json.loads(conn.execute("SELECT value FROM kv WHERE key='wanted:musique'").fetchone()[0])
    wanted.setdefault(ids["home"], []).extend([{"year": "1990", "title": "Dehors", "key": "dehors", "cover": "../../hors.jpg"}, {"year": "1991", "title": "Sans", "key": "sans", "cover": ""}])
    rows.append(("wanted:musique", wanted))
    conn.executemany("INSERT INTO kv(key, value) VALUES(?, ?) ON CONFLICT(key) DO UPDATE SET value=excluded.value", [(k, json.dumps(v, ensure_ascii=False)) for k, v in rows])
    conn.commit()
    conn.close()
    (data / "artists").mkdir(exist_ok=True)
    (data / "artists" / f"custom-{ids['old']}.jpg").write_bytes(png)
    (srv.parent / "hors.jpg").write_bytes(png)


def ids_of(data):
    """Les artistes et les éléments visés : `home` a un dossier à la racine de la médiathèque, `guest` n'a que des collaborations, `old` une photo à l'ancien nom."""
    conn = sqlite3.connect(f"file:{data / 'hub.db'}?mode=ro", uri=True)
    albums = [(r[0], json.loads(r[1])) for r in conn.execute("SELECT id, meta FROM items WHERE lib='musique' AND type='album' ORDER BY id")]
    wanted = json.loads(conn.execute("SELECT value FROM kv WHERE key='wanted:musique'").fetchone()[0])
    home = next(m["artist_id"] for _, m in albums if m.get("artist_dir") and m["artist_id"] in wanted)
    mains = {m.get("artist_id") for _, m in albums}
    guest = next(c["id"] for _, m in albums for c in m.get("credits") or [] if c.get("id") and c["id"] not in mains)
    withmbid = next(m["artist_id"] for _, m in albums if m.get("artist_mbid") == MBID)
    old = next(m["artist_id"] for _, m in albums if m.get("artist_id") not in (home, withmbid) and not m.get("artist_dir"))
    first = lambda sql: conn.execute(sql).fetchone()[0]
    out = {"home": home, "guest": guest, "mbid": withmbid, "old": old, "album": albums[0][0], "movie": first("SELECT id FROM items WHERE type='movie' ORDER BY id"),
           "show": first("SELECT id FROM items WHERE type='show' ORDER BY id"), "book": first("SELECT id FROM items WHERE lib='livres' ORDER BY id"), "wanted": [w["key"] for w in wanted[home] if w.get("cover")]}
    conn.close()
    return out


def steps(ids, images):
    """(nom, méthode, chemin, corps, jeton) ; un corps en octets part tel quel."""
    png, jpeg, webp = images
    art = lambda artist: f"/api/artist/musique/{artist}"
    a = art(ids["mbid"])
    yield "artiste sans droit", "POST", f"{a}/edit", {"name": "x"}, "user"
    yield "artiste inconnu", "POST", f"{art('nulle')}/edit", {"name": "x"}, "admin"
    yield "artiste hors musique", "POST", "/api/artist/films/x/edit", {"name": "x"}, "admin"
    yield "artiste bibliothèque inconnue", "POST", "/api/artist/nulle/x/edit", {"name": "x"}, "admin"
    for body in ({}, b"[]", b"pas du json", {"foo": 1}, {"name": ""}, {"name": "x" * 201}, {"name": 5}, {"name": "  Artiste​ Bé  "}, {"genres": ["Électro", "Électro", "House"]}, {"genres": "x"},
                 {"genres": [""]}, {"genres": ["x"] * 21}, {"summary": "Ligne 1\r\nLigne 2\x07"}, {"summary": "Para 1\r\n\r\nPara 2 ​"}, {"summary": "é" * 5001}, {"country": "France", "active": "1993 – 2021"},
                 {"country": "x" * 101}, {"active": "a\tb"}, {"mbid": CHOSEN}, {"name": "Nom", "mbid": "x"}, {"country": None}, {"mbid": None, "foo": None}):
        yield f"correction {str(body)[:60]}", "POST", f"{a}/edit", body, "admin"
    yield "fiche corrigée", "GET", a, None, "admin"
    yield "fiche corrigée pour un compte", "GET", a, None, "user"
    yield "liens sans fiche", "POST", f"{art(ids['home'])}/links", {"url": "https://a.example/"}, "admin"
    for body in ({"url": "https://www.facebook.com/x"}, {"url": "https://www.facebook.com/x"}, {"url": "javascript:alert(1)"}, {"url": "http://"}, {"url": " https://exemple.org/a b "},
                 {"url": "https://x.org/" + "a" * 2000}, {"url": 5}, {}, {"url": "   "}, {"url": "https://music.apple.com/fr/artist/x", "label": "  Apple   Music  FR "}, {"url": "https://bandcamp.example/x", "label": 5},
                 {"url": "https://a.example/", "label": "l" * 81}, {"url": "http://[::1]/x"}, {"url": "http://[abc]/x"}, {"url": "http://[::1/x"}, {"url": "HTTPS://Sub.Deezer.COM:443/x"}, {"url": "https://user@www.twitch.tv/x"},
                 {"url": "https://ｅｘａｍｐｌｅ．com/"}, {"url": "https://exa℅mple.com/"}, {"url": "https://daftpunk.example/"}, {"url": "ftp://a.example/"}, {"url": "https://x.example/\x7f"}, {"url": "https://www./"}):
        yield f"lien {str(body)[:60]}", "POST", f"{a}/links", body, "admin"
    for body in ({"url": "https://www.facebook.com/x"}, {"url": f"https://musicbrainz.org/artist/{MBID}"}, {"url": "https://fr.wikipedia.org/wiki/X"}, {"url": " https://daftpunk.example/ "}, {"url": "nulle"}, {}, {"url": 5}):
        yield f"retrait {str(body)[:60]}", "POST", f"{a}/links/remove", body, "admin"
    yield "lien retiré remis", "POST", f"{a}/links", {"url": "https://daftpunk.example/"}, "admin"
    yield "liens sans droit", "POST", f"{a}/links", {"url": "https://a.example/"}, "user"
    yield "fiche et liens", "GET", a, None, "admin"
    yield "retour à la fiche automatique", "POST", f"{a}/edit", {"mbid": None}, "admin"
    yield "liens de la fiche automatique", "POST", f"{a}/links", {"url": "https://b.example/"}, "admin"
    h, g, o = art(ids["home"]), art(ids["guest"]), art(ids["old"])
    yield "photo à l'ancien nom", "GET", o, None, "admin"
    yield "image à l'ancien nom", "GET", f"/img/artist/musique/{ids['old']}?w=160", None, "admin"
    yield "photo absente", "GET", f"/img/artist/musique/{ids['home']}", None, "admin"
    yield "recadrage sans photo", "POST", f"{h}/photo/crop", {"x": 0, "y": 0, "w": 0.5, "h": 0.5}, "admin"
    yield "photo sans droit", "POST", f"{h}/photo", png, "user"
    yield "photo pas une image", "POST", f"{h}/photo", b"pas une image", "admin"
    yield "photo vide", "POST", f"{h}/photo", b"", "admin"
    yield "photo cadre illisible", "POST", f"{h}/photo?crop=1,2", png, "admin"
    yield "photo cadre hors image", "POST", f"{h}/photo?crop=0.9,0,0.5,0.5", png, "admin"
    yield "photo cadre en texte", "POST", f"{h}/photo?crop=a,b,c,d", png, "admin"
    yield "photo du dossier", "POST", f"{h}/photo", png, "admin"
    yield "photo du dossier en WebP", "POST", f"{h}/photo?crop=0.1,0.2,0.5,0.5", webp, "admin"
    yield "photo d'un invité", "POST", f"{g}/photo?crop=0,0,1,1", jpeg, "admin"
    yield "photo à l'ancien nom remplacée", "POST", f"{o}/photo", jpeg, "admin"
    for body in ({"x": 0, "y": 0, "w": 0.5, "h": 0.5}, {"x": "0.25", "y": 0.25, "w": 0.5, "h": 0.5}, {"x": "a"}, {}, {"x": True, "y": 0, "w": 1, "h": 1}, {"x": 0, "y": 0, "w": 1e-05, "h": 1}, {"x": 0, "y": 0, "w": 1, "h": 0}):
        yield f"recadrage {body}", "POST", f"{h}/photo/crop", body, "admin"
    yield "recadrage d'un invité", "POST", f"{g}/photo/crop", {"x": 0.5, "y": 0.5, "w": 0.5, "h": 0.5}, "admin"
    for artist in (ids["home"], ids["guest"], ids["old"]):
        yield f"page {artist}", "GET", art(artist), None, "admin"
        yield f"image {artist}", "GET", f"/img/artist/musique/{artist}?w=320", None, "admin"
    yield "image sans droit", "GET", f"/img/artist/musique/{ids['home']}", None, "user"
    yield "image artiste inconnu", "GET", "/img/artist/musique/nulle", None, "admin"
    for key in [*ids["wanted"], "dehors", "sans", "nulle"]:
        yield f"pochette manquante {key}", "GET", f"/img/wanted/musique/{ids['home']}/{key}?w=160", None, "admin"
    yield "pochette manquante sans droit", "GET", f"/img/wanted/musique/{ids['home']}/{ids['wanted'][0]}", None, "user"
    i = f"/api/item/{ids['album']}"
    yield "album sans droit", "POST", f"{i}/edit", {"title": "x"}, "user"
    yield "album inconnu", "POST", "/api/item/nulle/edit", {"title": "x"}, "admin"
    yield "film corrigé", "POST", f"/api/item/{ids['movie']}/edit", {"title": "x"}, "admin"
    for body in ({}, {"foo": 1}, {"poster": "x"}, {"title": "  Nouveau titre  "}, {"year": "1850", "genres": ["Rock"]}, {"year": 999}, {"label": "Label", "type": "live"}, {"type": "x"}, {"title": None}, {"poster": None}):
        yield f"album {str(body)[:60]}", "POST", f"{i}/edit", body, "admin"
    yield "album corrigé", "GET", f"/api/item/{ids['album']}", None, "admin"
    yield "affiche sans droit", "POST", f"{i}/poster", png, "user"
    yield "affiche d'un livre", "POST", f"/api/item/{ids['book']}/poster", png, "admin"
    yield "affiche inconnue", "POST", "/api/item/nulle/poster", png, "admin"
    yield "affiche pas une image", "POST", f"{i}/poster", b"GIF89a", "admin"
    yield "affiche d'album en WebP", "POST", f"{i}/poster", webp, "admin"
    yield "affiche de film", "POST", f"/api/item/{ids['movie']}/poster", png, "admin"
    yield "affiche de film remplacée", "POST", f"/api/item/{ids['movie']}/poster", jpeg, "admin"
    yield "affiche de série", "POST", f"/api/item/{ids['show']}/poster", jpeg, "admin"
    yield "album avec affiche", "POST", f"{i}/edit", {"label": "Autre"}, "admin"
    yield "affiche d'album retirée", "POST", f"{i}/edit", {"poster": None}, "admin"
    yield "affiche retirée deux fois", "POST", f"{i}/edit", {"poster": None}, "admin"
    p = f"/api/person/{PERSON}"
    yield "personne sans fiche", "POST", "/api/person/999/sheet", {"biography": "x"}, "admin"
    yield "personne fiche ancienne", "POST", "/api/person/4321/sheet", {"biography": "x"}, "admin"
    yield "personne sans droit", "POST", f"{p}/sheet", {"biography": "x"}, "user"
    for body in ({"biography": "  Bio corrigée  "}, {"birthday": "1970-02-30"}, {"birthday": "١٩٧٠-01-01"}, {"birthday": "1971-01-01", "deathday": "1960-01-01"}, {"zeta": "x", "alpha": 1, "biography": 5}, {"department": 5},
                 {"place_of_birth": "x" * 201}, {"biography": "Bio de TMDB."}, {"deathday": "2020-05-05", "place_of_birth": "  Lyon "}, {"deathday": ""}, {}, b"[]"):
        yield f"fiche {str(body)[:60]}", "POST", f"{p}/sheet", body, "admin"
    yield "personne recadrée sans photo", "POST", f"{p}/photo/crop", {"x": 0, "y": 0, "w": 1, "h": 1}, "admin"
    yield "photo de personne", "POST", f"{p}/photo?crop=0,0,0.5,1", png, "admin"
    yield "photo de personne illisible", "POST", f"{p}/photo", b"\x89PNG\r\n\x1a\nabimee", "admin"
    yield "personne recadrée", "POST", f"{p}/photo/crop", {"x": 0.5, "y": 0, "w": 0.5, "h": 1}, "admin"
    yield "photo de personne retirée", "POST", f"{p}/photo/remove", {}, "admin"
    yield "photo de personne retirée deux fois", "POST", f"{p}/photo/remove", None, "admin"
    yield "photo de personne sans fiche", "POST", "/api/person/999/photo", png, "admin"
    yield "image de personne", "GET", f"/img/person/{PERSON}?w=160", None, "admin"


def photos(data, srv):
    """{fichier: empreinte} des photos et affiches écrites, dans HUB_DATA et dans la médiathèque."""
    found = {}
    for folder in ("artists", "people", "posters", "tmdb"):
        for path in sorted((data / folder).glob("*")) if (data / folder).is_dir() else ():
            found[f"{folder}/{path.name}"] = hashlib.sha1(path.read_bytes()).hexdigest()
    for path in sorted(srv.rglob("artist.*")):
        found[f"srv/{path.relative_to(srv).as_posix()}"] = hashlib.sha1(path.read_bytes()).hexdigest()
    return found


def compare(hub, api, root):
    """Rend (comparaisons, écarts)."""
    jobs.build(root / "srv", hub)
    (root / "srv" / "Musique" / "Daft Punk" / "artist.webp").unlink()
    (root / "img").mkdir()
    images = (image(root / "img", "a.png", []), image(root / "img", "a.jpg", ["-q:v", "3"]), image(root / "img", "a.webp", ["-c:v", "libwebp"], "80x60"))
    gaps, count, servers = [], 0, {}
    for side in ("py", "cs"):
        shutil.copytree(root / "srv", root / side / "srv", copy_function=shutil.copy2)
    try:
        for side, command, cwd in (("py", [sys.executable, "-m", "hub"], hub), ("cs", api, None)):
            servers[side] = Server(side, command, cwd, root, {"HUB_DATA": str(root / side / "data"), "HUB_SRV": str(root / side / "srv"), "HUB_PASSWORD": ADMIN})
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
                print(f"DIFFÉRENT  {name}\n  Python {json.dumps(left, ensure_ascii=False, default=repr)[:1500]}\n  C#     {json.dumps(right, ensure_ascii=False, default=repr)[:1500]}")

        ids = ids_of(root / "py" / "data")
        check("cibles", ids, ids_of(root / "cs" / "data"))
        for side in ("py", "cs"):
            plant(root / side / "data", root / side / "srv", ids, images[0])
        statuses = {}
        for name, method, path, body, token in steps(ids, images):
            replies = []
            for side in (py, cs):
                raw = body if isinstance(body, bytes) else None
                status, reply = side.send(method, path, None if raw is not None else body, side.user if token == "user" else token, raw)
                replies.append((status, reply if isinstance(reply, (dict, list)) else hashlib.sha1(reply).hexdigest() if isinstance(reply, bytes) else reply))
            statuses[replies[0][0]] = statuses.get(replies[0][0], 0) + 1
            check(f"{name} : {method} {path[:90]}", *replies)
        print("réponses : " + ", ".join(f"{n} en {status}" for status, n in sorted(statuses.items())))
        left, right = jobs.tables(root / "py" / "data"), jobs.tables(root / "cs" / "data")
        for table in ("items", "kv"):
            check(f"table {table}", left[table], right[table])
        written = photos(root / "py" / "data", root / "py" / "srv")
        print("photos écrites : " + ", ".join(sorted(written)))
        check("photos écrites", written, photos(root / "cs" / "data", root / "cs" / "srv"))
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
    root = Path(tempfile.mkdtemp(prefix="corrections-"))
    try:
        count, gaps = compare(hub, command, root)
    finally:
        remove_tree(root)
    print(f"corrections : {count} comparaisons, {len(gaps)} écart(s)")
    return 1 if gaps else 0


if __name__ == "__main__":
    sys.exit(main())
