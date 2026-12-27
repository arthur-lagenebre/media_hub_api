"""Un faux TMDB, MusicBrainz et Wikipédia sur la boucle locale : il sert des réponses enregistrées et note chaque appel. Aucun banc ne parle aux vrais services, sauf musicbrainz_reel.py, à lancer exprès.

Le hub C# y est envoyé par HUB_WEB_FAKE (chaque appel arrive sous /<hôte>/<chemin>). Le hub Python, qu'on ne modifie pas, est lancé par ce fichier :

    python fakeweb.py http://127.0.0.1:<port>      (depuis le dossier de media_hub : lance « python -m hub »)

qui remplace urlopen dans libraries.common.http par un urlopen qui réécrit l'adresse de la même façon.
"""
import http.server, json, os, runpy, sys, threading, time
from urllib.parse import urlsplit


class FakeWeb:
    """`routes` : {(hôte, chemin et requête sans api_key ni language ni fmt): réponse} ; une réponse est (statut, corps JSON ou octets, en-têtes[, secondes d'attente]) ou une liste de réponses servies tour à tour (la dernière se répète)."""

    def __init__(self, routes):
        self.routes, self.calls, self.served = routes, [], {}
        fake = self

        class Handler(http.server.BaseHTTPRequestHandler):
            protocol_version = "HTTP/1.1"

            def do_GET(self):
                host, _, rest = self.path.lstrip("/").partition("/")
                target = clean("/" + rest)
                fake.calls.append({"host": host, "path": "/" + rest, "user_agent": self.headers.get("User-Agent"), "accept": self.headers.get("Accept"), "authorization": self.headers.get("Authorization")})
                reply = fake.routes.get((host, target), (404, {"status_message": "inconnu du faux service"}, {}))
                if isinstance(reply, list):
                    turn = fake.served.get((host, target), 0)
                    fake.served[(host, target)] = turn + 1
                    reply = reply[min(turn, len(reply) - 1)]
                status, body, headers, *pause = reply
                if pause:
                    time.sleep(pause[0])          # une réponse lente : (statut, corps, en-têtes, secondes)
                data = body if isinstance(body, bytes) else json.dumps(body).encode()
                self.send_response(status)
                for name, value in {"Content-Length": str(len(data)), **headers}.items():
                    self.send_header(name, value)
                self.end_headers()
                self.wfile.write(data)

            def log_message(self, *args):
                pass

        self.server = http.server.ThreadingHTTPServer(("127.0.0.1", 0), Handler)
        self.server.handle_error = lambda request, address: None          # un client qui ferme sa connexion gardée ouverte n'est pas une erreur
        self.url = f"http://127.0.0.1:{self.server.server_address[1]}"
        threading.Thread(target=self.server.serve_forever, daemon=True).start()


def clean(path):
    """Le chemin sans les paramètres que le client ajoute de lui-même (clé, langue, format) ; la langue reste quand ce n'est pas le français."""
    base, _, query = path.partition("?")
    kept = [p for p in query.split("&") if p and not p.startswith(("api_key=", "fmt=", "language=fr-FR"))]
    return base + ("?" + "&".join(kept) if kept else "")


def redirected(url, fake):
    parts = urlsplit(url)
    return f"{fake}/{parts.hostname}{parts.path}" + (f"?{parts.query}" if parts.query else "")


if __name__ == "__main__":
    fake = sys.argv[1]
    sys.argv = ["hub"]
    sys.path.insert(0, ".")
    from hub import config
    config.use_media_library(config._find_repo(os.environ))          # media_library, trouvé comme le hub le trouve : HUB_REPO, sinon à côté de media_hub
    from libraries.common import http as web
    real = web.urlopen

    def urlopen(request, timeout=None):
        request.full_url = redirected(request.full_url, fake)
        return real(request, timeout=timeout)

    web.urlopen = urlopen
    runpy.run_module("hub", run_name="__main__", alter_sys=True)
