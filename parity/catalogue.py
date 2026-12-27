"""Une médiathèque inventée (toujours la même) et toutes les façons de la lire : grilles, tris, filtres, fiches, personnes, sagas, recommandations, demandes."""
import itertools, json, random, sqlite3, time
from urllib.parse import quote

READER = "lectrice0000001"             # des comptes à l'identifiant fixe : l'ordre du jour en dépend
LIMITED = "limite000000001"
PASSWORD = "mot de passe admin"
WORDS = ["Éden", "Dune", "Œuvre", "nuit", "Straße", "l’été", "Alien", "Zorro", "2001", "10", "2", "été", "Ça", "naïve", "Łódź", "東京", "The", "of", "«", "Rocky", "Æon", "Star", "Å", "ß"]
GENRES = ["Drame", "Action", "Comédie", "Science-Fiction", "Épouvante", "épouvante", "Western", "Animation", "Policier", "Œuvre"]


def seed(data, srv):
    rnd, now = random.Random(7), int(time.time())
    db = sqlite3.connect(data / "hub.db")
    put = lambda key, value: db.execute("INSERT OR REPLACE INTO kv VALUES(?,?)", (key, json.dumps(value, ensure_ascii=False)))
    admin = db.execute("SELECT pass_hash FROM users").fetchone()[0]
    for uid, name in ((READER, "Lectrice"), (LIMITED, "Limité")):
        db.execute("INSERT INTO users(id,name,pass_hash,role,token_version,created) VALUES(?,?,?,'user',1,1)", (uid, name, admin))
    db.execute("INSERT INTO rights VALUES(?,'livres',0,0,0)", (LIMITED,))
    db.execute("INSERT INTO rights VALUES(?,'series',1,0,0)", (LIMITED,))
    title = lambda: " ".join(rnd.choice(WORDS) for _ in range(rnd.randint(1, 3)))
    people = [f"{a} {b}" for a in ("Zoé", "Ann", "Ridley", "José", "ANN", "Björk") for b in ("Scott", "Müller", "Nolan", "Œil")] + ["Zoe  Scott", "ZOÉ SCOTT", "", "  "]
    ident = lambda kind, n: f"{kind}{n:04d}"

    def item(id, lib, kind, name, meta, year="", grp="", genres=None, added=None, count=1):
        db.execute("INSERT INTO items(id,lib,type,title,sort,letter,year,summary,genres,grp,meta,added,count) VALUES(?,?,?,?,?,?,?,?,?,?,?,?,?)",
                   (id, lib, kind, name, name.lower(), name[0].upper() if name[0].isascii() and name[0].isalpha() else "#", year, "Résumé de " + name, json.dumps(genres or [], ensure_ascii=False) if genres != "abîmé" else "{[", grp, meta if isinstance(meta, str) else json.dumps(meta, ensure_ascii=False), added or rnd.randint(1, 60), count))

    def entry(id, item_id, lib, rel, kind, season=None, disc=None, number=None, name="", meta=None, probe=None, duration=100.5):
        db.execute("INSERT INTO entries(id,item_id,lib,rel,kind,season,disc,number,title,summary,duration,size,mtime,meta,probe) VALUES(?,?,?,?,?,?,?,?,?,?,?,?,0,?,?)", (id, item_id, lib, rel, kind, season, disc, number, name, "", duration, 1234, json.dumps(meta or {}, ensure_ascii=False), probe if probe is None or isinstance(probe, str) else json.dumps(probe)))

    def probe():
        if rnd.random() < .3:
            return rnd.choice([None, "", "{abîmé", "{}", "[]"])
        w, h = rnd.choice([(3840, 1600), (1920, 800), (1440, 1080), (1280, 720), (720, 576)])
        track = lambda extra: {"lang": rnd.choice(["fre", "FRA", "fr-FR", "eng", "und", "", "jpn", "qaa"]), extra: rnd.random() < .2, "text": True}
        return {"container": "mkv", "bitrate": 1000, "video": {"width": w, "height": h, "hdr": rnd.random() < .3} if rnd.random() < .95 else None, "audio": [track("commentary") for _ in range(rnd.randint(0, 3))], "subs": [track("forced") for _ in range(rnd.randint(0, 3))], "chapters": []}

    def cast():
        meta = {"directors": rnd.sample(people, rnd.randint(0, 2)), "actors": [rnd.choice([{"name": p, "role": "X"}, p]) for p in rnd.sample(people, rnd.randint(0, 7))]}
        named = [p for p in meta["directors"] if p.strip()] + [a["name"] if isinstance(a, dict) else a for a in meta["actors"]]
        meta["person_ids"] = {p: people.index(p) + 100 for p in named if p.strip() and rnd.random() < .8}
        if "José Nolan" in named:
            meta["person_ids"]["José Nolan"] = rnd.choice([900, 901])            # des homonymes
        return meta

    rating = lambda: rnd.choice([None, {"vote": 7.5, "votes": 100}, {"vote": 7.5, "votes": 300}, {"vote": 8, "votes": 24}, {"vote": 0, "votes": 90}, {"vote": "8", "votes": 90}, {"vote": 5.123, "votes": 9000}, "abîmé", {"vote": 9.1, "votes": 25}])
    sagas = ["Saga Étoile", "Saga B", "Rocky", "Solo", "Trilogie"]
    for n in range(260):
        year = rnd.choice(["", str(rnd.randint(1975, 2025))])
        meta = {**cast(), "tmdb_rating": rating(), "tagged": n % 2 == 0, "label": rnd.choice(["", 0, None, "Studio"])}
        if rnd.random() < .85:
            meta["tmdb"] = rnd.choice([f"movie/{1000 + n % 240}", 1000 + n % 240, f"MOVIE/{1000 + n % 240}", " 12x"])
        if rnd.random() < .5 and year:
            meta["date"] = f"{year}-0{rnd.randint(1, 9)}-11"
        if rnd.random() < .4:
            meta["part"] = rnd.choice([1, 2, 2.5, 30])
        item(ident("film", n), "films", "movie", title(), rnd.choice(["", "null", "[]", "{abîmé"]) if n % 41 == 0 else meta, year, rnd.choice(sagas) if rnd.random() < .25 else "", "abîmé" if n % 53 == 0 else rnd.sample(GENRES, rnd.randint(0, 3)))
        for part in range(rnd.choice([1, 1, 1, 2])):
            entry(ident(f"ef{part}", n), ident("film", n), "films", f"Dossier {n}/Film {n} {part}.mkv", "video", number=rnd.choice([None, part + 1]), name=f"Partie {part}", meta={"format": "mkv", "info": {"date": "2001-01-01"}}, probe=probe())
    (srv / "Films" / "Dossier 3").mkdir()
    for name in ("Film 3 0.fr.srt", "film 3 0.eng.forced.ass", "Film 3 0.und.srt", "Film 3 0 pt SDH.vtt", "Autre.fr.srt", "Film 3 0.xx.srt", "Film 3 0.txt"):
        (srv / "Films" / "Dossier 3" / name).write_text("")
    for n in range(60):
        episodes = rnd.randint(1, 8)
        meta = {**cast(), "tmdb_rating": rating(), "seasons": [{"n": 1}], "status": "Ended", "season_summaries": {"1": "x"}}
        meta.update(rnd.choice([{}, {"tmdb": 5000 + n}, {"tmdb_pinned": f"tv/{5000 + n}"}]))
        item(ident("serie", n), "series", "show", title(), meta, str(rnd.randint(1990, 2024)), "", rnd.sample(GENRES, 2), count=episodes)
        for e in range(episodes):
            entry(ident(f"ep{e}", n), ident("serie", n), "series", f"S{n}/{'É' if e % 2 else 'e'}p {e}.mkv", "video", season=rnd.choice([None, 0, 1, 1, 2]), number=rnd.choice([None, e, e + .5]), name=f"Épisode {e}", meta={"format": "mkv", "info": {"date": rnd.choice(["", "2010-01-02"]), "tmdb": rnd.choice(["tv/1", f"movie/{1000 + n}", None])}}, probe=probe())
    put("tmdb-pin:serie0002", 5002)
    artists = ["Daft Punk", "Björk", "Various Artists", "", "Œdipe", "AC/DC", "Guns N’ Roses", "Zebda"]
    mbid = lambda n: f"{n:08x}-0000-4000-8000-000000000000"
    for n in range(120):
        a = rnd.randrange(len(artists))
        meta = {"artist": artists[a], "artist_id": f"art{a}" if artists[a] else "", "artist_mbid": rnd.choice([mbid(a), "", mbid(a).upper() if a == 5 else ""]), "duration": rnd.choice([0, 3000.5]), "release_types": rnd.choice([[], ["EP"], ["single", "live"], ["album"], None]), "mbid": rnd.choice(["", mbid(n), "x"]), "label": rnd.choice(["", "Virgin"]), "artist_dir": artists[a]}
        if rnd.random() < .15 and a < 6:
            b = (a + 1) % 6
            meta["credits"] = [{"name": artists[a] or "Anonyme", "id": f"art{a}", "mbid": mbid(a)}, {"name": artists[b] or "Anonyme", "id": f"art{b}", "mbid": mbid(b)}]
        grp = " & ".join(c["name"] for c in meta["credits"]) if "credits" in meta else artists[a]
        item(ident("album", n), "musique", "album", title(), meta, rnd.choice(["", str(rnd.randint(1980, 2024))]), grp, rnd.sample(GENRES, rnd.randint(0, 2)), added=rnd.choice([10, 20, 9_000_000]) + a * 100)
        for t in range(rnd.randint(1, 4)):
            entry(ident(f"pi{t}", n), ident("album", n), "musique", f"A{n}/{t}.flac", "audio", disc=rnd.choice([None, 1, 2]), number=t, name=f"Piste {t}", meta={"format": "flac", "info": {"artist": rnd.choice([grp, grp + " feat. X", ""]), "artists": rnd.choice([None, [grp, "X"]])}})
    put("artistedit:musique:art1", {"name": "Björk Guðmundsdóttir", "genres": ["Drame", "Rare"], "summary": "Une\r\nartiste", "country": "Islande", "mbid": mbid(77).upper(), "zz": 1})
    put("artistedit:musique:art4", {"name": "a\u0007b", "active": "1990", "genres": [""]})
    put("artistedit:musique:art7", {"name": "Zebda Nouveau"})
    info = {"type": "Group", "area": "Sweden", "begin": "1993", "end": "", "ended": False, "disambiguation": "groupe", "wiki": {"url": "https://fr.wikipedia.org/x", "text": "…"}, "members": [{"name": "A", "roles": ["voix"], "begin": "1993", "end": "2001", "ended": True}, {"name": "B", "begin": "1995", "end": "1995"}, {"name": "C", "ended": True, "begin": "2000"}, {"name": "D", "end": "2002"}, {"name": "E"}], "links": [{"label": "YouTube", "url": "https://y/1"}, {"label": "Facebook", "url": "https://f"}, {"label": "Site officiel", "url": "https://s"}, {"label": "YouTube", "url": "https://y/2"}]}
    for a, extra in ((0, {}), (5, {"type": "Person", "area": "Lyon"}), (77, {"begin": "1977", "ended": True}), (4, {"begin": "", "end": "2002", "wiki": None})):
        put("artist:" + mbid(a), {"info": {**info, **extra}, "at": 1, "version": 2})
    put("artistlinks:" + mbid(0), {"removed": ["https://s", 3], "added": [{"label": "Blog", "url": "https://b"}, {"url": "https://y/1"}, "x"]})
    put("wanted:musique", {"art0": [{"year": "1997", "title": "Homework", "key": "k1", "cover": True}, {"year": "2005", "title": "Human", "key": "k2", "cover": ""}]})
    put("edit:musique:album0001", {"title": "T", "year": 1999, "genres": ["a", "a"], "label": "", "type": "ep"})
    put("edit:musique:album0002", {"title": "", "year": "19999", "genres": [""], "label": "x" * 201, "type": "zz"})
    put("poster:album0001", "x.jpg")
    (data / "artists").mkdir(exist_ok=True)
    (data / "artists" / "art0.png").write_bytes(b"\x89PNG")
    (data / "artists" / "custom-art5.jpg").write_bytes(b"\xff\xd8\xff")
    sections = ["Manga", "BD", "Zines", "", "Autres", "Essais", "Romans"]
    for n in range(50):
        section = rnd.choice(sections)
        item(ident("livre", n), "livres", "series", title(), {"section": section, "authors": ["A"], "missing": rnd.choice([[], [{"numbers": [1, 2]}, {"numbers": [5]}]]), "stack": rnd.choice([[], ["t1", "t2", "t3"]]), "unit": "tome"}, "", rnd.choice(["", "Éditeur", "Collection"]), rnd.sample(GENRES, 1), count=2)
        for t in range(2):
            entry(ident(f"to{t}", n), ident("livre", n), "livres", f"L{n}/{t}.cbz", "book", number=t + 1, name=f"Tome {t}", meta={"format": "cbz", "label": f"Tome {t}", "sub": "x", "info": {"PageCount": rnd.choice([0, 120, "120"])}}, duration=120)
    entries = [r[0] for r in db.execute("SELECT id FROM entries WHERE kind!='audio' ORDER BY id")]
    items = [r[0] for r in db.execute("SELECT id FROM items WHERE type IN ('movie','show') ORDER BY id")]
    for user in (READER, LIMITED, "default"):
        for n, e in enumerate(rnd.sample(entries, 140)):
            done = rnd.random() < .6
            db.execute("INSERT OR REPLACE INTO progress VALUES(?,?,?,?,?,?)", (user, e, 100.5 if done else rnd.choice([0, 3, 40.25]), rnd.choice([0, 100.5]), done, 1000 + n))
        for n, i in enumerate(rnd.sample(items, 45)):
            db.execute("INSERT INTO ratings VALUES(?,?,?,?)", (user, i, rnd.choice(["up", "up", "mid", "down"]), 2000 + n // 2))
    for e in db.execute("SELECT item_id FROM entries JOIN progress ON entry_id=id WHERE profile=? ORDER BY updated DESC LIMIT 3", (READER,)).fetchall()[1:]:
        put(f"dismiss:{READER}:{e[0]}", 99999)
    db.execute("INSERT INTO progress VALUES(?,?,5,10,0,1)", (READER, "fantome"))
    films = {str(i): {"title": f"Film TMDB {i}", "year": "1999", "date": rnd.choice(["1999-01-01", "2999-01-01", "", None]), "poster": rnd.choice(["", "x.jpg"])} for i in range(1230, 1260)}
    tagged = {name: sorted({1000 + int(r[0][4:]) % 240 for r in db.execute("SELECT id FROM items WHERE grp=? AND type='movie'", (name,))}) for name in sagas}
    clean = lambda name: [r[0] for r in db.execute("SELECT id FROM items WHERE grp=? AND lib='films'", (name,))]
    for i in clean("Trilogie"):          # une saga dont chaque film a un identifiant : la seule que la collection TMDB peut numéroter
        meta = json.loads(db.execute("SELECT meta FROM items WHERE id=?", (i,)).fetchone()[0] or "null") if db.execute("SELECT json_valid(meta) FROM items WHERE id=?", (i,)).fetchone()[0] else {}
        db.execute("UPDATE items SET meta=? WHERE id=?", (json.dumps({**(meta if isinstance(meta, dict) else {}), "tmdb": f"movie/{1000 + int(i[4:]) % 240}"}), i))
    order = tagged["Trilogie"]
    rnd.shuffle(order)
    put("sagainfo", {"films": films, "collections": {"Trilogie": {"id": 1, "films": [1231, *order, 1232, 1233, 1234, 1777], "at": 1}, "Rocky": {"id": 2, "films": [1000], "at": 1}}})
    (data / "sagas.json").write_text(json.dumps({"sagas": [{"name": "Ma  saga", "films": [1003, 1240, "movie/1004", 1241, 1005, 1003, "zz"]}, {"name": "Saga B", "films": [1010, 1242]}, {"name": "ma saga", "films": [1]}, {"films": [2]}, {"name": "Rien d'ici", "films": [77]}, {"name": "Seconde", "films": [1005, 1004, 1020]}], "ignore": [1233, "1234", None, 5]}, ensure_ascii=False), encoding="utf-8")
    for p in (100, 105, 110):
        put(f"personinfo:{p}", {"films": [{"tmdb": t, "title": f"T{t}", "year": "2001", "date": "2001-01-01", "poster": "x" if t % 2 else "", "role": "actor"} for t in (1001, 8001, 8002, 1050)], "info": {"biography": "Bio", "birthday": "1950-01-01", "deathday": None, "place_of_birth": "Lyon", "known_for_department": "Acting", "profile_path": "/x"}, "at": 1})
    put("personinfo:101", {"films": [{"tmdb": 8001, "title": "T", "year": "", "poster": "", "role": "director"}], "at": 1})
    put("personedit:105", {"biography": "Corrigée", "zz": "x", "birthday": ""})
    (data / "people").mkdir(exist_ok=True)
    (data / "people" / "105.webp").write_bytes(b"RIFF")
    (data / "tmdb").mkdir(exist_ok=True)
    (data / "tmdb" / "person-100.jpg").write_bytes(b"\xff\xd8\xff")
    asked = [("movie", 8001, None, None, "pending"), ("movie", 1003, None, None, "pending"), ("movie", 1240, None, None, "declined"), ("movie", 1231, None, None, "pending"), ("movie", 1001, None, None, "added"), ("show", 5000, None, None, "pending"), ("show", 5010, None, None, "added"),
             ("artist", None, "bjork", None, "pending"), ("artist", None, "guns n' roses", mbid(6), "pending"), ("artist", None, "zebda", mbid(99), "pending"), ("artist", None, "inconnu", None, "pending"), ("artist", None, "zebda nouveau", None, "added")]
    for n, (kind, tmdb, key, mb, status) in enumerate(asked, 500):
        db.execute("INSERT INTO requests(id,kind,tmdb,name_key,mbid,title,year,status,created,updated) VALUES(?,?,?,?,?,?,'2001',?,1,?)", (n, kind, tmdb, key, mb, f"Demande {n}", status, n))
        for user in rnd.sample([READER, LIMITED, "default"], 2):
            db.execute("INSERT INTO request_users VALUES(?,?,'',1,?)", (n, user, rnd.random() < .2))
    put("library-labels", {"films": "Cinéma", "series": " x", "zz": "y"})
    db.commit()
    db.close()


def script(data):
    db = sqlite3.connect(data / "hub.db")
    column = lambda sql: [r[0] for r in db.execute(sql)]
    items, entries = column("SELECT id FROM items ORDER BY id"), column("SELECT id FROM entries ORDER BY id")
    db.close()
    yield "jeton lectrice", "POST", "/api/token", {"user": "lectrice", "password": PASSWORD}, {}, {"reader": "token"}
    yield "jeton limité", "POST", "/api/token", {"user": "limité", "password": PASSWORD}, {}, {"limited": "token"}
    accounts = {who: {"Authorization": "Bearer {" + who + "}"} for who in ("admin", "reader", "limited")}
    get = lambda who, path: (f"{who}", "GET", path, None, accounts[who], {})
    for who in accounts:
        for order in ("random", "rating", "added"):
            yield f"{who} : ordre {order}", "POST", "/api/me/settings", {"home_unseen_sort": order, "home_requests": "show"}, accounts[who], {}
            yield get(who, "/api/home")
        yield get(who, "/api/recommendations")
        for q in ("", "a", "ann", "zoe scott", "ÉDEN", "oeuvre", "strasse", "bjork", "daft", "saga", "東京", " été ", "%"):
            yield get(who, "/api/search?q=" + quote(q))
        for name in ("Zoé Scott", "zoe  scott", "ann müller", "José Nolan", "Björk Œil", "Ridley Scott", "ANN NOLAN", "Personne", "", " ", "x" * 201, *(f"{a} {b}" for a in ("Zoé", "Ann", "Ridley", "Björk") for b in ("Scott", "Müller", "Nolan"))):
            yield get(who, "/api/person?name=" + quote(name))
        sorts = ("", "title", "added", "year", "year-asc", "part", "rating", "my-rating", "zz")
        for lib, sort, extra in itertools.product(("films", "series", "livres"), sorts, ("", "&sagas=1", "&filter=todo", "&filter=progress", "&sagas=1&filter=done")):
            yield get(who, f"/api/library/{lib}?sort={sort}{extra}&limit=600")
        for query in ("group=Trilogie&sort=part", "group=Trilogie", "group=Trilogie&sort=part&offset=2&limit=3", "group=Rocky&sort=part", "group=Rocky&sort=part&offset=1", "group=Ma%20saga&sort=part", "group=Saga%20B&sort=part", "group=Saga%20B&sagas=1", "group=zz&sort=part", "genre=Drame", "genre=%C3%A9pouvante&q=e", "q=ma%20saga&sagas=1", "q=dune&sagas=1", "q=seconde",
                      "filter=unseen", "filter=zz", "filter=done&sagas=1&q=a", "sagas=1&filter=progress", "limit=5&offset=10", "limit=x", "offset=-4&limit=0", "offset=99999", "limit=9999"):
            yield get(who, "/api/library/films?" + query)
        for query in ("", "view=artists", "view=artists&q=dune", "q=daft", "view=artists&genre=Drame", "sort=added", "view=artists&sort=added", "genre=Rare", "filter=todo", "view=artists&limit=3&offset=2"):
            yield get(who, "/api/library/musique?" + query)
        for query in ("section=Manga", "section=Autres", "section=zz", "q=editeur", "filter=done"):
            yield get(who, "/api/library/livres?" + query)
        yield get(who, "/api/library/zz")
        for artist in [f"musique/art{n}" for n in range(9)] + ["films/art0", "zz/art0"]:
            yield get(who, "/api/artist/" + artist)
        for path in ("/api/sagas", "/api/sagas/films", "/api/sagas/films?q=dune&limit=3", "/api/sagas/films?group=Rocky", "/api/sagas/films?limit=x", "/api/item/zz", "/api/entry/zz"):
            yield get(who, path)
    yield "artiste en anglais", "GET", "/api/artist/musique/art0", None, {**accounts["reader"], "Cookie": "hub_lang=en"}, {}
    for id in items:
        yield get("reader", "/api/item/" + id)
    for id in items[::3]:
        yield get("admin", "/api/item/" + id)
    for id in items[::7]:
        yield get("limited", "/api/item/" + id)
    for id in entries[::3]:
        yield get("limited", "/api/entry/" + id)
    A = accounts["admin"]
    for name, path, body in (("vide", "", {}), ("liste", "", {"sagas": "x"}), ("sans nom", "", {"sagas": [{"films": []}]}), ("nom long", "", {"sagas": [{"name": "é" * 81}]}), ("doublon", "", {"sagas": [{"name": "A"}, {"name": "a"}]}), ("pas un objet", "", {"sagas": [3]}), ("films", "", {"sagas": [{"name": "A", "films": 3}]}), ("film illisible", "", {"sagas": [{"name": "A", "films": [1.5]}]}),
                             ("version", "", {"sagas": [], "version": "zz"}), ("version illisible", "", {"sagas": [], "version": 3}), ("ajout sans film", "/add", {"name": "A"}), ("ajout sans nom", "/add", {"films": [3]}), ("ajout illisible", "/add", {"name": "A", "films": [True]}), ("ajout élément inconnu", "/add", {"name": "A", "items": ["zz"]}), ("ajout série", "/add", {"name": "A", "items": ["serie0001"]}),
                             ("ajout", "/add", {"name": " MA saga ", "films": [1240, "movie/1300"], "items": ["film0009"]}), ("ajout nouvelle", "/add", {"name": "Étoiles 🎬 « 2 »", "films": [1250, 1003]}), ("cacher", "/ignore", {"tmdb": "movie/1231"}), ("cacher encore", "/ignore", {"tmdb": 1231}), ("montrer", "/ignore", {"tmdb": 1233, "ignore": False}), ("cacher rien", "/ignore", {}), ("cacher mal", "/ignore", {"tmdb": 3, "ignore": 1})):
        yield "sagas : " + name, "POST", "/api/sagas" + path, body, A, {}
        yield "sagas après : " + name, "GET", "/api/sagas", None, A, {"version": "version"}
    yield "sagas : enregistrement", "POST", "/api/sagas", {"version": "{version}", "sagas": [{"name": "Nouvelle", "films": ["movie/1003", 1004, 1004]}, {"name": "Vide"}]}, A, {}
    yield "sagas : version périmée", "POST", "/api/sagas", {"version": "{version}", "sagas": []}, A, {}
    yield "sagas : refus", "POST", "/api/sagas", {"sagas": []}, accounts["reader"], {}
    yield get("admin", "/api/library/films?sagas=1&limit=600")
    yield "renommer un artiste ailleurs (relais)", "POST", "/api/artist/musique/art0", {"name": "Daft Punk 2"}, A, {}
    yield get("reader", "/api/library/musique?view=artists")
    yield get("reader", "/api/search?q=daft")
