"""Les écarts voulus de la session : media_hub_api n'a ni page de connexion, ni cookie. Un client présente son jeton, et un visiteur reçoit 401 partout.

La réponse du hub Python est ramenée à celle que le C# doit rendre, au lieu d'ignorer ces cas : un autre statut, un autre message ou un cookie côté C# reste un écart.
"""
import json

REFUSAL = json.dumps({"error": "connexion requise"}, ensure_ascii=False, separators=(",", ":")).encode()


def expected(method, status, headers, body):
    """(statut, en-têtes, corps) attendus du C# pour cette réponse du hub Python ; les noms d'en-têtes sont en minuscules."""
    headers = dict(headers)
    if headers.get("set-cookie", "").startswith("hub="):
        del headers["set-cookie"]
    if status == 302 and headers.get("location") == "/login":
        del headers["location"]
        headers.update({"content-type": "application/json; charset=utf-8", "cache-control": "no-store", "content-length": str(len(REFUSAL))})
        return 401, headers, b"" if method == "HEAD" else REFUSAL
    return status, headers, body
