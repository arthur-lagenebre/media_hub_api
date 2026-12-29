"""Rejoue la même séquence de requêtes sur le hub Python et sur media_hub_api, chacun sur sa copie de la même base, et compare les réponses puis les deux bases.

    python parity/parity.py --hub ../media_hub --api "dotnet run --project src"

`media_library` doit être voisin de `media_hub`. La médiathèque est celle, factice, des tests de media_hub, plus deux vidéos, des sous-titres voisins et de vraies images pour la lecture (ffmpeg doit être dans le PATH) ; rien d'existant n'est touché.
Enfin le scan à blanc (`scan --dry-run`) est comparé à celui du hub Python (voir scans.py), sur une troisième copie de la base et une copie de la médiathèque augmentée d'albums et de livres piégés (voir music_fixtures.py et book_fixtures.py).
Sous Windows, écrire la commande de l'API avec des barres obliques : `--api "src/bin/Release/net10.0/media-hub-api.exe"`.
"""
import argparse, collections, http.client, itertools, json, os, re, shlex, shutil, signal, socket, sqlite3, subprocess, sys, tempfile, time
from pathlib import Path

import book_fixtures, catalogue, music_fixtures, scans, voulus
from cleanup import remove_tree
from jobs import keyless

ADMIN = "mot de passe admin"
WINDOWS = os.name == "nt"
TOKEN = re.compile(r"\w+\.\w+\.\d{9,12}\.[0-9a-f]{64}|\w+\.\d{9,12}\.[0-9a-f]{64}|\w+\.[0-9a-f]{64}")        # VLC, session, média


def free_port():
    with socket.socket() as s:
        s.bind(("127.0.0.1", 0))
        return s.getsockname()[1]


class Side:
    """Un des deux serveurs ; `names` retient ce qu'il a tiré au hasard (identifiants, jetons) sous un nom commun aux deux."""
    def __init__(self, label, port):
        self.label, self.port, self.names = label, port, {}

    def fill(self, value):
        if isinstance(value, str):
            return re.sub(r"\{(\w+)\}", lambda m: str(self.names.get(m[1], m[0])), value)
        if isinstance(value, dict):
            return {self.fill(k): self.fill(v) for k, v in value.items()}
        return [self.fill(v) for v in value] if isinstance(value, list) else value

    def send(self, method, path, body=None, headers=None, peer="127.0.0.1"):
        conn = http.client.HTTPConnection("127.0.0.1", self.port, timeout=60, source_address=(peer, 0))
        data = body if isinstance(body, bytes) else None if body is None else json.dumps(self.fill(body)).encode()
        conn.request(method, self.fill(path), data, self.fill(headers or {}))
        reply = conn.getresponse()
        raw = reply.read()
        conn.close()
        return reply.status, {k.lower(): v for k, v in reply.getheaders()}, raw

    def plain(self, text):
        for name, value in sorted(self.names.items(), key=lambda x: -len(str(x[1]))):
            if len(str(value)) > 6 and not name.startswith("_"):          # `_x` : une valeur retenue pour la rejouer, qui doit rester comparée
                text = text.replace(str(value), "{" + name + "}")
        return re.sub(r"\{\w+\}\.[0-9a-f]{64}", "<jeton>", TOKEN.sub("<jeton>", text))


def comparable(side, status, headers, raw):
    kept = {k: side.plain(headers[k]) for k in ("content-type", "cache-control", "location", "set-cookie", "content-range", "accept-ranges", "etag") if k in headers}
    try:
        body = json.loads(side.plain(raw.decode()))
    except ValueError:
        body = raw
    return status, kept, timeless(body)


def timeless(value):
    """Sans les heures, qui diffèrent d'une seconde d'un serveur à l'autre : dates des lignes, et dans l'activité, celles des transferts (`started`, `last`), des décisions (`at`), du serveur (`uptime`) et des fichiers de la boîte de réception (`date`, l'heure de leur envoi)."""
    if isinstance(value, dict):
        clock = {"updated", "created"} | ({"started", "last"} if "connections" in value else set()) | ({"at"} if "mode" in value else set()) | ({"uptime"} if "busy" in value else set()) | ({"date"} if "deleted" in value else set())
        return {k: "<empreinte>" if k == "version" and re.fullmatch("[0-9a-f]{12}", str(v)) else "<heure>" if k in clock else shuffled(k, timeless(v)) for k, v in value.items()}
    return [timeless(v) for v in value] if isinstance(value, list) else value


def first_gap(left, right, path=""):
    """L'endroit et les deux valeurs du premier écart de deux corps JSON."""
    if isinstance(left, dict) and isinstance(right, dict):
        keys = sorted(set(left) | set(right))
        return next((gap for k in keys if (gap := first_gap(left.get(k, "<absent>"), right.get(k, "<absent>"), f"{path}.{k}"))), "")
    if isinstance(left, list) and isinstance(right, list) and len(left) == len(right):
        return next((gap for i, (a, b) in enumerate(zip(left, right)) if (gap := first_gap(a, b, f"{path}[{i}]"))), "")
    return "" if left == right else f"\n  à {path} : {str(left)[:300]} <> {str(right)[:300]}"


def shuffled(key, value):
    """Une liste citée dans une erreur s'écrit en JSON côté C#."""
    return value.replace("'", '"').replace('", "', '","').replace("True", "true") if key == "error" and ("valeur inconnue" in value or "illisible (" in value) else value


def dump(data, side):
    db = sqlite3.connect(data / "hub.db")
    db.row_factory = sqlite3.Row
    out = {}
    for table in ("users", "rights", "progress", "ratings", "playlists", "playlist_tracks", "suggestions", "requests", "request_users", "kv"):
        rows = [dict(r) for r in db.execute(f"SELECT * FROM {table}")]
        for row in rows:
            if "pass_hash" in row:
                row["pass_hash"] = row["pass_hash"].rsplit("$", 2)[0]
            if table == "suggestions" and row["context"]:
                row["context"] = timeless(json.loads(row["context"]))          # la décision de lecture jointe à un signalement, avec son heure
            if table == "kv":
                row["value"] = "<heure>" if row["key"].startswith(("dismiss:", "scanned:")) or row["key"] == "secret" else json.loads(row["value"])
        out[table] = sorted((json.loads(side.plain(json.dumps(timeless(r)))) for r in rows), key=lambda r: json.dumps(r, sort_keys=True))
    db.close()
    return out


def script(ids):
    """(nom, méthode, chemin, corps, en-têtes, {nom à retenir: champ de la réponse}). `{x}` : une valeur retenue."""
    A, B, NONE = {"Authorization": "Bearer {admin}"}, {"Authorization": "Bearer {bob}"}, {}
    audio, video, movie, album = ids["audio"], ids["video"], ids["movie"], ids["album"]
    show, episodes = ids["show"], ids["episodes"]
    yield "sans connexion", "GET", "/api/users", None, NONE, {}
    yield "jeton faux", "GET", "/api/playlists", None, {"Authorization": "Bearer default.123456789." + "0" * 64}, {}
    yield "mauvais mot de passe", "POST", "/api/token", {"user": "admin", "password": "non"}, NONE, {}
    yield "corps illisible", "POST", "/api/token", b"{oups", NONE, {}
    yield "mot de passe non texte", "POST", "/api/token", {"password": 12}, NONE, {}
    yield "corps trop gros", "POST", "/api/token", b"x" * 5000, NONE, {}
    yield "jeton admin", "POST", "/api/token", {"user": "admin", "password": ADMIN}, NONE, {"admin": "token", "media": "media_token"}
    yield "jeton de media sur l'API", "GET", "/api/users", None, {"Authorization": "Bearer {media}"}, {}
    yield "comptes", "GET", "/api/users", None, A, {}
    yield "HEAD comptes", "HEAD", "/api/users", None, A, {}
    for name, body in {"nom vide": {"name": " ", "password": "x" * 12}, "court": {"name": "Bob", "password": "court"}, "role": {"name": "Bob", "password": "x" * 12, "role": "roi"},
                       "role null": {"name": "Bob", "password": "x" * 12, "role": None}, "nom pris": {"name": "ADMIN", "password": "x" * 12}, "invisible": {"name": "a\u200bb", "password": "x" * 12}, "liste": [1]}.items():
        yield "creation refusee : " + name, "POST", "/api/users", body, A, {}
    yield "creation", "POST", "/api/users", {"name": "  Éric   Le Roux ", "password": "mot de passe éric"}, A, {"bobid": "id"}
    yield "nom pris a la casse pres", "POST", "/api/users", {"name": "éric le roux", "password": "x" * 12}, A, {}
    yield "nom requis", "POST", "/api/token", {"password": ADMIN}, NONE, {}
    yield "jeton de l'autre", "POST", "/api/token", {"user": "éRIC le roux", "password": "mot de passe éric"}, NONE, {"bob": "token"}
    yield "reserve a l'admin", "GET", "/api/users", None, B, {}
    yield "reserve a l'admin (POST)", "POST", "/api/user/{bobid}/rename", {"name": "x"}, B, {}
    for flag in ("upload", "request", "remote_download", "discord"):
        yield f"droit {flag}", "POST", f"/api/user/{{bobid}}/{flag}", {flag: flag == "upload"}, A, {}
    yield "droit pas booleen", "POST", "/api/user/{bobid}/upload", {"upload": 1}, A, {}
    yield "droit d'un admin", "POST", "/api/user/default/discord", {"discord": False}, A, {}
    yield "droit d'un inconnu", "POST", "/api/user/zzz/discord", {"discord": False}, A, {}
    for name, rights in {"vide": {}, "inconnue": {"zz": {"view": True}}, "nombre": {"films": {"view": 1}}, "droit inconnu": {"films": {"voir": True}}, "partiel puis faux": {"musique": {"view": False}, "zz": {}},
                         "ok": {"films": {"download": False}, "livres": {"view": False}}, "retour": {"livres": {"view": True, "play": True, "download": True}}, "cache livres": {"livres": {"view": False}}}.items():
        yield "bibliotheques : " + name, "POST", "/api/user/{bobid}/rights", {"rights": rights}, A, {}
    yield "bibliotheques d'un admin", "POST", "/api/user/default/rights", {"rights": {"films": {"view": False}}}, A, {}
    yield "renommer", "POST", "/api/user/{bobid}/rename", {"name": "Éric"}, A, {}
    yield "renommer pris", "POST", "/api/user/{bobid}/rename", {"name": "Admin"}, A, {}
    yield "renommer inconnu", "POST", "/api/user/zzz/rename", {"name": "Zoé"}, A, {}
    yield "reglages", "GET", "/api/me/settings", None, B, {}
    for name, body in {"vide": {}, "inconnu": {"zz": 1}, "valeur": {"music_view": "zz"}, "ok": {"music_view": "artists", "audio_langs": ["fr", "ja"]}, "langue": {"sub_langs": ["fre"]}, "doublon": {"sub_langs": ["fr", "fr"]},
                       "ancien": {"home_unseen_count": "24"}, "rangees": {"home_shelf_rows": "1"}}.items():
        yield "reglages : " + name, "POST", "/api/me/settings", body, B, {}
    yield "episode vu", "POST", f"/api/entry/{episodes[0]}/seen", {}, B, {}
    yield "episode pas vu", "POST", f"/api/entry/{episodes[0]}/seen", {"done": 0}, B, {}
    yield "fichier inconnu", "POST", "/api/entry/zzz/seen", {}, B, {}
    yield "livre cache", "POST", f"/api/entry/{ids['book']}/seen", {}, B, {}
    yield "saison vue", "POST", f"/api/item/{show}/seen", {"season": 1}, B, {}
    yield "saison en texte", "POST", f"/api/item/{show}/seen", {"season": "1"}, B, {}
    yield "serie vue", "POST", f"/api/item/{show}/seen", None, B, {}
    yield "progression", "POST", "/api/progress", {"entry": video, "position": 10, "duration": 100}, B, {}
    yield from playback(ids, A, B)
    yield "retirer de reprendre", "POST", f"/api/item/{movie}/dismiss", {}, B, {}
    for name, body in {"up": {"rating": "up"}, "faux": {"rating": "bof"}, "nombre": {"rating": 3}, "vide": None, "liste": [], "efface": {"rating": None}, "down": {"rating": "down"}}.items():
        yield "avis : " + name, "POST", f"/api/item/{movie}/rating", body, B, {}
    yield "avis sur un album", "POST", f"/api/item/{album}/rating", {"rating": "up"}, B, {}
    yield "avis sur un livre cache", "POST", f"/api/item/{ids['series']}/rating", {"rating": "up"}, B, {}
    yield "fiche", "GET", f"/api/item/{movie}", None, B, {}
    yield "playlist sans nom", "POST", "/api/playlists", {"name": "  "}, B, {}
    yield "playlist sans piste valide", "POST", "/api/playlists", {"name": "Rien", "entries": ["zzz", 3]}, B, {}
    yield "playlist", "POST", "/api/playlists", {"name": "Été", "entries": [*audio[:3], audio[0], video]}, B, {"pl": "id"}
    yield "playlist reprise", "POST", "/api/playlists", {"name": "éTÉ", "entries": [audio[1]]}, B, {}
    yield "ajouter", "POST", "/api/playlist/{pl}/add", {"entries": audio}, B, {}
    yield "ajouter rien", "POST", "/api/playlist/{pl}/add", {"entries": "x"}, B, {}
    for name, body in {"debut": {"from": 0, "to": 2}, "fin": {"from": 3, "to": 0}, "hors": {"from": 0, "to": 99}, "texte": {"from": "0", "to": 1}, "reel": {"from": 1.0, "to": 0}, "vide": {}}.items():
        yield "deplacer : " + name, "POST", "/api/playlist/{pl}/move", body, B, {}
    yield "retirer", "POST", "/api/playlist/{pl}/remove", {"index": 1}, B, {}
    yield "retirer hors", "POST", "/api/playlist/{pl}/remove", {"index": -1}, B, {}
    yield "renommer playlist", "POST", "/api/playlist/{pl}/rename", {"name": "L’été  « 2026 » 🎵"}, B, {}
    yield "playlist d'un autre", "GET", "/api/playlist/{pl}", None, A, {}
    yield "musique cachee", "POST", "/api/user/{bobid}/rights", {"rights": {"musique": {"view": False}}}, A, {}
    yield "playlists sans musique", "GET", "/api/playlists", None, B, {}
    yield "playlist sans musique", "GET", "/api/playlist/{pl}", None, B, {}
    yield "musique rendue", "POST", "/api/user/{bobid}/rights", {"rights": {"musique": {"view": True, "play": True, "download": True}}}, A, {}
    yield "playlists", "GET", "/api/playlists", None, B, {}
    yield "suggestion", "POST", "/api/suggestions", {"category": "evolution", "text": "Une « idée » & <b>"}, B, {"s1": "id"}
    yield "signalement", "POST", "/api/suggestions", {"item": show, "entry": episodes[0], "cause": "sound"}, B, {"s2": "id"}
    yield "signalement film", "POST", "/api/suggestions", {"item": movie, "cause": "image", "text": "flou"}, B, {"s3": "id"}
    yield "signalement d'une lecture", "POST", "/api/suggestions", {"item": ids["mire_item"], "cause": "playback"}, B, {}
    yield "signalement d'un fichier etranger", "POST", "/api/suggestions", {"item": movie, "entry": episodes[0], "cause": "sound"}, B, {}
    yield "signalement sans cause", "POST", "/api/suggestions", {"item": movie}, B, {}
    yield "signalement identifiant nombre", "POST", "/api/suggestions", {"item": 3, "cause": "image"}, B, {}
    yield "signalement inconnu", "POST", "/api/suggestions", {"item": "zzz", "cause": "image"}, B, {}
    yield "suggestion trop longue", "POST", "/api/suggestions", {"category": "bug", "text": "é" * 1001}, B, {}
    yield "suggestion vide", "POST", "/api/suggestions", {"category": "bug", "text": "  "}, B, {}
    yield "suggestion sans categorie", "POST", "/api/suggestions", {"text": "x"}, B, {}
    yield "suggestion pas un objet", "POST", "/api/suggestions", [1], B, {}
    yield "mes suggestions", "GET", "/api/suggestions?mine=1", None, B, {}
    yield "toutes, refuse", "GET", "/api/suggestions", None, B, {}
    for query in ("", "?status=new", "?status=zz", "?category=bug", "?category=zz", "?reports=1", "?status=&reports=1", "?status=zz&status=done"):
        yield "suggestions " + query, "GET", "/api/suggestions" + query, None, A, {}
    for name, body in {"ok": {"status": "planned", "reply": " Oui "}, "sans reponse": {"status": "done"}, "efface": {"status": "done", "reply": ""}, "faux": {"status": "zz"}, "long": {"status": "done", "reply": "x" * 501}, "nombre": {"status": "done", "reply": 3}, "vide": None}.items():
        yield "etat : " + name, "POST", "/api/suggestions/{s1}/status", body, A, {}
    yield "etat inconnu", "POST", "/api/suggestions/999/status", {"status": "done"}, A, {}
    yield "etat refuse", "POST", "/api/suggestions/{s1}/status", {"status": "done"}, B, {}
    yield "retirer la sienne", "POST", "/api/suggestions/{s1}/delete", {}, B, {}
    yield "retirer deux fois", "POST", "/api/suggestions/{s1}/delete", {}, B, {}
    yield "etat general", "GET", "/api/state", None, B, {}
    yield "accueil sans session", "GET", "/", None, NONE, {}
    yield "fichier", "GET", f"/media/{audio[0]}/file", None, {**B, "Range": "bytes=2-9"}, {}
    yield "hors du fichier", "GET", f"/media/{audio[0]}/file", None, {**B, "Range": "bytes=99999999-"}, {}
    yield "telechargement refuse a distance", "GET", f"/media/{audio[0]}/file?download=1", None, {**B, "X-Forwarded-For": "8.8.8.8"}, {}
    yield "telechargement a la maison", "GET", f"/media/{audio[0]}/file?download=1", None, B, {}
    yield "mauvaise methode (relais)", "GET", "/api/progress", None, B, {}
    yield "route inconnue (relais)", "GET", "/api/rien%2Fdu/tout?a=%C3%A9", None, B, {}
    yield "envoi (relais)", "POST", "/api/inbox?name=test.mkv", os.urandom(3 << 20), B, {}
    yield "boite (relais)", "GET", "/api/inbox", None, A, {}
    yield "mdp actuel faux", "POST", "/api/me/password", {"current": "non", "new": "x" * 12}, B, {}
    yield "mdp court", "POST", "/api/me/password", {"current": "mot de passe éric", "new": "x"}, B, {}
    yield "mdp change", "POST", "/api/me/password", {"current": "mot de passe éric", "new": "un autre mot de passe"}, B, {"bob2": "token"}
    yield "ancien jeton", "GET", "/api/me/settings", None, B, {}
    C = {"Authorization": "Bearer {bob2}"}
    yield "nouveau jeton", "GET", "/api/me/settings", None, C, {}
    yield "nom change", "POST", "/api/me/name", {"current": "un autre mot de passe", "name": "Rico"}, C, {}
    yield "autres appareils", "POST", "/api/me/signout-others", {"current": "un autre mot de passe"}, C, {"bob3": "token"}
    yield "jeton deconnecte", "GET", "/api/playlists", None, C, {}
    yield "mdp par l'admin", "POST", "/api/user/{bobid}/password", {"password": "donné par l'admin"}, A, {}
    yield "le sien sans l'actuel", "POST", "/api/user/default/password", {"password": "x" * 12}, A, {}
    yield "dernier admin", "POST", "/api/user/default/delete", {}, A, {}
    yield "second compte", "POST", "/api/users", {"name": "Zoé", "password": "x" * 12, "role": "admin"}, A, {"zoe": "id"}
    yield "suppression", "POST", "/api/user/{zoe}/delete", {}, A, {}
    yield "suppression inconnue", "POST", "/api/user/{zoe}/delete", {}, A, {}


def playback(ids, A, B):
    """La lecture (lot 3) : plans, fichiers en Range, flux ffmpeg, sous-titres, livres, images, activité."""
    mire, direct, cbz, epub = ids["mire"], ids["direct"], ids["cbz"], ids["epub"]
    caps = {"video": ["h264"], "audio": ["aac"], "containers": ["mp4", "webm"], "channels": 2}
    yield "plan remux", "POST", f"/api/play/{mire}", {"caps": caps, "device": "pc"}, B, {}
    yield "plan direct", "POST", f"/api/play/{direct}", {"caps": {**caps, "containers": ["mkv"]}, "device": "tv"}, B, {}
    yield "plan conversion", "POST", f"/api/play/{mire}", {"caps": {**caps, "video": []}, "max_kbps": "800", "audio": 0}, B, {}
    yield "plan plafonne", "POST", f"/api/play/{direct}", {"caps": {**caps, "height": 100.0}, "max_kbps": 1}, A, {}
    yield "plan sans corps", "POST", f"/api/play/{mire}", None, B, {}
    yield "plan reglages faux", "POST", f"/api/play/{mire}", {"max_kbps": "beaucoup"}, B, {}
    yield "plan piste absente", "POST", f"/api/play/{mire}", {"audio": 7, "caps": caps}, B, {}
    yield "plan d'une piste", "POST", f"/api/play/{ids['audio'][0]}", {}, B, {}
    yield "plan inconnu", "POST", "/api/play/zzz", {}, B, {}
    yield "plan d'un mkv sans image", "POST", f"/api/play/{ids['inception']}", {"caps": caps}, B, {}
    yield "depart", "GET", f"/api/play/{mire}/start?t=1.2", None, B, {}
    yield "depart nul", "GET", f"/api/play/{mire}/start", None, B, {}
    yield "depart faux", "GET", f"/api/play/{mire}/start?t=abc", None, B, {}
    yield "vlc", "POST", f"/api/play/{mire}/vlc", {}, B, {}
    yield "fichier video", "GET", f"/media/{mire}/file", None, {**B, "Range": "bytes=0-99"}, {}
    yield "fin du fichier", "GET", f"/media/{direct}/file", None, {**B, "Range": "bytes=-50"}, {}
    yield "fichier en HEAD", "HEAD", f"/media/{direct}/file", None, B, {}
    yield "fichier sans droit de telecharger", "GET", f"/media/{direct}/file?download=1", None, B, {}
    yield "telechargement suivi", "GET", f"/media/{direct}/file?download=1&dl=essai0001", None, A, {}
    yield "telechargement mal nomme", "GET", f"/media/{direct}/file?download=1&dl=x", None, {**A, "Range": "bytes=0-9"}, {}
    yield "telechargements", "GET", "/api/downloads?dl=essai0001,inconnu01,x,,essai0001", None, A, {}
    yield "telechargements d'un autre", "GET", "/api/downloads?dl=essai0001", None, B, {}
    yield "trop de telechargements", "GET", "/api/downloads?dl=" + ",".join(f"essai{n:04d}" for n in range(51)), None, A, {}
    yield "flux remux", "GET", f"/media/{mire}/stream?m=remux&ca=0&k=0&h=0&c=2&a=0", None, B, {}
    yield "flux converti", "GET", f"/media/{mire}/stream?m=transcode&ca=0&k=500&h=90&c=1&a=0&start=1", None, B, {}
    yield "flux parametre faux", "GET", f"/media/{mire}/stream?k=vite", None, B, {}
    yield "flux d'une piste", "GET", f"/media/{ids['audio'][0]}/stream", None, B, {}
    yield "sous-titres du fichier", "GET", f"/api/subs/{mire}/e0.vtt", None, B, {"_vtt": "en-tête etag"}
    yield "sous-titres voisins", "GET", f"/api/subs/{mire}/s0.vtt", None, B, {}
    yield "sous-titres voisins utf-8", "GET", f"/api/subs/{mire}/s1.vtt", None, B, {}
    yield "sous-titres absents", "GET", f"/api/subs/{mire}/s9.vtt", None, B, {}
    yield "sous-titres deja la", "GET", f"/api/subs/{mire}/e0.vtt", None, {**B, "If-None-Match": "{_vtt}"}, {}
    yield "pgs", "GET", f"/api/subs/{mire}/e1.sup", None, B, {}
    yield "pgs d'un texte", "GET", f"/api/subs/{mire}/e0.sup", None, B, {}
    yield "sous-titres en capitales", "GET", f"/api/subs/{mire}/E0.VTT", None, B, {}
    yield "sous-titres par jeton de media", "GET", f"/api/subs/{mire}/e0.vtt?token={{media}}", None, {}, {}
    yield "progression d'un livre", "POST", "/api/progress", {"entry": cbz, "position": 2, "duration": 3}, A, {}
    yield "progression d'une piste", "POST", "/api/progress", {"entry": ids["audio"][1], "position": "81", "duration": 100, "done": 0}, B, {}
    yield "progression fausse", "POST", "/api/progress", {"entry": mire, "position": [1]}, B, {}
    yield "progression nulle", "POST", "/api/progress", {"entry": mire, "position": None}, B, {}
    yield "progression infinie", "POST", "/api/progress", {"entry": mire, "position": "inf"}, B, {}
    yield "progression sans fichier", "POST", "/api/progress", {"position": 3}, B, {}
    yield "reprise", "POST", "/api/progress", {"entry": mire, "position": 25.5, "duration": 0}, B, {}
    yield "plan avec reprise", "POST", f"/api/play/{mire}", {"caps": caps}, B, {}
    yield "activite", "GET", "/api/activity", None, A, {}
    yield "activite refusee", "GET", "/api/activity", None, B, {}
    yield "livre cbz", "GET", f"/api/book/{cbz}", None, A, {}
    yield "livre epub", "GET", f"/api/book/{epub}", None, A, {}
    yield "livre cache", "GET", f"/api/book/{cbz}", None, B, {}
    yield "livre d'une piste", "GET", f"/api/book/{ids['audio'][0]}", None, A, {}
    yield "page", "GET", f"/book/{cbz}/page/1", None, A, {}
    yield "page absente", "GET", f"/book/{cbz}/page/99", None, A, {}
    yield "chapitre", "GET", f"/book/{epub}/epub/c1.xhtml", None, A, {}
    yield "fiche opf", "GET", f"/book/{epub}/epub/content.opf", None, A, {}
    yield "chapitre absent", "GET", f"/book/{epub}/epub/c9.xhtml", None, A, {}
    yield "chapitre hors du livre", "GET", f"/book/{epub}/epub/..%2Fc1.xhtml", None, A, {}
    yield "chapitre encode deux fois", "GET", f"/book/{epub}/epub/%2563%2531.xhtml", None, A, {}
    yield "page sans session", "GET", f"/book/{cbz}/page/0", None, {}, {}
    for name, path in {"jaquette d'origine": f"/img/item/{ids['inception_item']}", "vignette": f"/img/entry/{ids['pilot']}?w=100",
                       "affiche de serie": f"/img/item/{ids['show']}?w=9999", "pochette": f"/img/item/{ids['album']}?w=abc", "couverture": f"/img/item/{ids['series']}?w=160", "couverture epub": f"/img/entry/{epub}",
                       "sans image": f"/img/item/{ids['mire_item']}", "image inconnue": "/img/item/zzz", "affiche absente": "/img/film/123?w=320", "photo invalide": "/img/person/abc", "photo vide": "/img/person/",
                       "photo absente": "/img/person/0012"}.items():
        yield name, "GET", path, None, A, {}
    yield "jaquette", "GET", f"/img/item/{ids['inception_item']}?w=320", None, A, {"_jaquette": "en-tête etag"}
    yield "jaquette deja la", "GET", f"/img/item/{ids['inception_item']}?w=320", None, {**A, "If-None-Match": "{_jaquette}"}, {}
    yield "image d'un livre cache", "GET", f"/img/entry/{cbz}", None, B, {}
    yield "affiche de serie reduite", "GET", f"/img/item/{ids['show']}?w=160", None, B, {}
    yield "pochette reduite", "GET", f"/img/item/{ids['album']}?w=320", None, B, {}


def settle(port):
    """Attend la fin des tâches du hub qui prépare la base (scans, puis analyse des vidéos) : la copie doit être celle d'un hub au repos."""
    side = Side("graine", port)
    token = json.loads(side.send("POST", "/api/token", {"user": "admin", "password": ADMIN})[2])["token"]
    for _ in range(480):
        if not json.loads(side.send("GET", "/api/jobs", None, {"Authorization": f"Bearer {token}"})[2])["busy"]:
            return
        time.sleep(0.25)
    raise SystemExit("les tâches du hub qui prépare la base ne finissent pas")


def wait(port):
    for _ in range(240):
        try:
            socket.create_connection(("127.0.0.1", port), 1).close()
            return
        except OSError:
            time.sleep(0.25)
    raise SystemExit(f"rien n'écoute sur le port {port}")


def main():
    sys.stdout.reconfigure(errors="backslashreplace")          # une console Windows en cp1252 n'écrit pas un emoji cité dans un écart
    args = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    args.add_argument("--hub", required=True, help="le dépôt media_hub")
    args.add_argument("--api", required=True, help="la commande qui lance media_hub_api")
    args = args.parse_args()
    hub, root, running = Path(args.hub).resolve(), Path(tempfile.mkdtemp(prefix="parite-")), []
    sys.path.insert(0, str(hub))
    from tests import fixtures
    fixtures.build_library(root / "srv")
    mire = root / "srv" / "Films" / "Mire (2020)"
    sup = fixtures.pgs_show(0.5, [[(1, 8)]] * 4, {1: fixtures.RED}) + fixtures.pgs_clear(1.5)
    fixtures.write_video(mire / "Mire (2020).mkv", subtitle="1\n00:00:00,500 --> 00:00:01,500\nBonjour « là »\n", sup=sup)
    (mire / "Mire (2020).fr.forced.srt").write_bytes("1\r\n00:00:01,000 --> 00:00:02,000\r\nForcé, œuvre\r\n".encode("cp1252"))
    (mire / "Mire (2020).eng SDH.srt").write_bytes("\ufeff1\n00:00:01,000 --> 00:00:02,000\nHello ✓\n".encode("utf-8"))
    fixtures.write_video(root / "srv" / "Films" / "Direct (2021)" / "Direct (2021).mkv")
    picture = subprocess.run([shutil.which("ffmpeg") or "ffmpeg", "-v", "error", "-f", "lavfi", "-i", "testsrc=size=400x300", "-frames:v", "1", "-f", "image2", "-c:v", "png", "pipe:1"], capture_output=True, check=True).stdout
    for cover in [*(root / "srv").rglob("folder.png"), *(root / "srv").rglob("cover.png")]:
        cover.write_bytes(picture)          # l'image des fixtures est trop petite pour que ffmpeg la lise : sans celle-ci, aucune réduction ne serait comparée

    def start(command, **env):
        running.append(subprocess.Popen(command, cwd=hub if command[0] == sys.executable else None, env={**os.environ, "HUB_SRV": str(root / "srv"), "HUB_INBOX_KEEP_FREE": "0", **keyless(hub if command[0] == sys.executable else None), **{k: str(v) for k, v in env.items()}},
                                        stdout=subprocess.DEVNULL, **({"creationflags": subprocess.CREATE_NEW_PROCESS_GROUP} if WINDOWS else {"start_new_session": True})))
        wait(int(env["HUB_PORT"]))
        return running[-1]

    def stop(process):
        """Arrête le serveur et ce qu'il a lancé (`dotnet run` lance l'API dans un second processus) : Ctrl+Break à son groupe sous Windows, SIGINT ailleurs."""
        if WINDOWS:
            os.kill(process.pid, signal.CTRL_BREAK_EVENT)
        else:
            os.killpg(process.pid, signal.SIGINT)
        try:
            process.wait(20)
        except subprocess.TimeoutExpired:
            process.kill()
            process.wait(20)

    python = [sys.executable, "-m", "hub"]
    try:
        seed_port = free_port()
        seed = start(python, HUB_DATA=root / "a", HUB_PORT=seed_port, HUB_PASSWORD=ADMIN)
        db = sqlite3.connect(root / "a" / "hub.db")
        libraries = [p.name for p in (root / "srv").iterdir() if p.is_dir()]
        for _ in range(240):
            if db.execute("SELECT COUNT(*) FROM kv WHERE key LIKE 'scanned:%'").fetchone()[0] >= 4:
                break
            time.sleep(0.25)
        settle(seed_port)
        first = lambda sql: [r[0] for r in db.execute(sql)]
        show = first("SELECT id FROM items WHERE type='show' ORDER BY id")[0]
        ids = {"audio": first("SELECT id FROM entries WHERE kind='audio' ORDER BY id LIMIT 6"), "movie": first("SELECT id FROM items WHERE type='movie' ORDER BY id")[0], "album": first("SELECT id FROM items WHERE type='album' ORDER BY id")[0],
               "show": show, "episodes": first(f"SELECT id FROM entries WHERE item_id='{show}' ORDER BY id"), "book": first("SELECT id FROM entries WHERE kind='book' ORDER BY id")[0], "series": first("SELECT item_id FROM entries WHERE kind='book' ORDER BY id")[0]}
        ids["video"] = first(f"SELECT id FROM entries WHERE item_id='{ids['movie']}'")[0]
        one = lambda end, column="id": first(f"SELECT {column} FROM entries WHERE rel LIKE '%{end}' ORDER BY rel")[0]
        ids |= {"mire": one("Mire (2020).mkv"), "mire_item": one("Mire (2020).mkv", "item_id"), "direct": one("Direct (2021).mkv"), "cbz": one(".cbz"), "epub": one(".epub"),
                "inception": one("Inception (2010).mkv"), "inception_item": one("Inception (2010).mkv", "item_id"), "pilot": one("01 - Pilote.mkv")}
        db.close()
        stop(seed)
        catalogue.seed(root / "a", root / "srv")
        shutil.copytree(root / "a", root / "b")
        shutil.copytree(root / "a", root / "c")              # la base du scan à blanc : celle d'avant les requêtes, que le C# n'ouvre qu'en lecture
        shutil.copytree(root / "srv", root / "scan")         # les dates sont gardées : les fichiers déjà lus sont repris
        music_fixtures.build(root / "scan" / "Musique", fixtures.add_tags)
        book_fixtures.build(root / "scan" / "Livres")
        scans.seed(root / "c" / "hub.db")

        old, new = Side("Python", free_port()), Side("C#", free_port())
        start(python, HUB_DATA=root / "a", HUB_PORT=old.port)
        api = shlex.split(args.api)
        if Path(api[0]).is_file():
            api[0] = str(Path(api[0]).resolve())          # Windows ne cherche pas un chemin relatif écrit avec des barres obliques
        start(api, HUB_DATA=root / "b", HUB_PORT=new.port)            # seul : plus aucun relais vers le hub Python

        total = different = 0
        statuses = collections.Counter()
        for name, method, path, body, headers, keep in itertools.chain(script(ids), catalogue.script(root / "a")):
            replies = []
            for side in (old, new):
                status, got, raw = side.send(method, path, body, headers)
                for alias, field in keep.items():
                    side.names[alias] = got.get(field.removeprefix("en-tête ")) if field.startswith("en-tête ") else json.loads(raw).get(field)
                replies.append((status, got, raw))
            left, right = comparable(old, *voulus.expected(method, *replies[0])), comparable(new, *replies[1])
            total += 1
            statuses[left[0]] += 1
            if left[0] == 401 and method == "GET" and "Bearer {" in str(headers) and name in ("admin", "reader", "limited"):
                raise SystemExit(f"le compte d'essai « {name} » n'est pas connecté : la comparaison ne vaudrait rien ({path})")
            relayed = "server" in replies[1][1]              # seul le hub Python signe ses réponses : le C# n'en relaie plus aucune
            if relayed:
                different += 1
                print(f"{'RELAYÉ' if relayed else 'PAS RELAYÉ'}, contre toute attente  {name} : {method} {path}")
            if left != right:
                different += 1
                where = first_gap(left[2], right[2])
                print(f"DIFFÉRENT  {name} : {method} {path}{where}\n  Python {str(left)[:700]}\n  C#     {str(right)[:700]}")
        tables_old, tables_new = dump(root / "a", old), dump(root / "b", new)
        for table in tables_old:
            if tables_old[table] != tables_new[table]:
                different += 1
                print(f"DIFFÉRENT  table {table}\n  Python {str(tables_old[table])[:900]}\n  C#     {str(tables_new[table])[:900]}")
        print("réponses : " + ", ".join(f"{n} en {status}" for status, n in sorted(statuses.items())))
        print(f"{total} requêtes et {len(tables_old)} tables comparées, {different} différence(s)")
        gaps, rows = scans.compare(api, root / "c", root / "scan")
        for gap in gaps:
            print(f"DIFFÉRENT  scan {gap[:1500]}")
        print(f"scan à blanc : {rows} lignes comparées en deux passes, {len(gaps)} différence(s)")
        return 1 if different or gaps else 0
    finally:
        for process in running:
            if process.poll() is None:
                stop(process)
        remove_tree(root)


if __name__ == "__main__":
    sys.exit(main())
