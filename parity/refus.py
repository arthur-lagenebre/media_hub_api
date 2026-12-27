"""Un envoi refusé dont le client envoie encore le corps : quand la réponse arrive, ce qu'elle dit, et comment la connexion se coupe ; le hub Python puis le C#.

    python parity/refus.py --hub ../media_hub --api "src/bin/Release/net10.0/media-hub-api.exe"

Le statut et le corps doivent être les mêmes ; les durées, les octets envoyés et la façon de couper sont montrés, sans compter (voir les écarts connus dans docs/PORTAGE.md).
"""
import argparse, json, shutil, socket, sys, tempfile, threading, time
from pathlib import Path

sys.path.insert(0, str(Path(__file__).parent))
from charge import server

CASES = {"refus 415, client lent (1,3 Mo/s, 20 Mo annoncés)": ("notes.exe", 20 << 20, 1.3 * 2**20), "refus 415, client rapide (64 Mo annoncés)": ("notes.exe", 64 << 20, 200 * 2**20),
         "refus 415, petit corps (2 Ko)": ("notes.exe", 2048, 10 * 2**20), "accepté (2 Ko)": ("petit.srt", 2048, 10 * 2**20)}


def attempt(port, token, name, total, rate):
    s = socket.create_connection(("127.0.0.1", port))
    s.sendall(f"POST /api/inbox?name={name} HTTP/1.1\r\nHost: 127.0.0.1\r\nAuthorization: Bearer {token}\r\nContent-Type: application/octet-stream\r\nContent-Length: {total}\r\n\r\n".encode())
    start, sent, stop, failure = time.time(), [0], threading.Event(), [None]

    def pump():
        chunk = bytes(65536)
        try:
            while sent[0] < total and not stop.is_set():
                s.sendall(chunk[:min(len(chunk), total - sent[0])]); sent[0] += min(len(chunk), total - sent[0])
                time.sleep(len(chunk) / rate)
        except OSError as e:
            failure[0] = type(e).__name__
    threading.Thread(target=pump, daemon=True).start()
    data, first, end, how = b"", None, None, None
    s.settimeout(30)
    try:
        while True:
            chunk = s.recv(65536)
            if not chunk:
                end, how = time.time(), "fin (FIN)"; break
            first = first or time.time()
            data += chunk
    except ConnectionResetError:
        end, how = time.time(), "coupure (RST)"
    except socket.timeout:
        how = "toujours ouverte après 30 s"
    stop.set(); time.sleep(0.2); s.close()
    head, _, body = data.partition(b"\r\n\r\n")
    lines = head.decode(errors="replace").split("\r\n")
    return {"statut": lines[0] if lines else None, "Connection": next((l.split(":", 1)[1].strip() for l in lines if l.lower().startswith("connection:")), None), "corps": body.decode(errors="replace"),
            "réponse après (s)": round(first - start, 1) if first else None, "connexion": how, "fermée après (s)": round(end - start, 1) if end else None, "octets envoyés (Mo)": round(sent[0] / 2**20, 1), "erreur d'envoi": failure[0]}


def answer(got):
    """Le statut et le corps ; l'identifiant et l'heure d'un envoi accepté sont propres à chaque serveur."""
    try:
        body = json.loads(got["corps"])
    except ValueError:
        body = got["corps"]
    return got["statut"], sorted(body) if got["statut"] and " 201 " in got["statut"] + " " else body


def main():
    ap = argparse.ArgumentParser()
    ap.add_argument("--hub", required=True)
    ap.add_argument("--api", required=True)
    args = ap.parse_args()
    root, found, gaps = Path(tempfile.mkdtemp(prefix="refus-")), {}, 0
    try:
        for label in ("python", "csharp"):
            with server(label, args, root) as (hub, lea):
                found[label] = {name: attempt(hub.port, lea, *case) for name, case in CASES.items()}
    finally:
        shutil.rmtree(root, ignore_errors=True)
    for name in CASES:
        p, c = found["python"][name], found["csharp"][name]
        same = p["statut"] is not None and answer(p) == answer(c)
        gaps += not same
        print(f"{'pareil   ' if same else 'DIFFÉRENT'} {name}\n  Python {json.dumps(p, ensure_ascii=False)}\n  C#     {json.dumps(c, ensure_ascii=False)}")
    print(f"{len(CASES)} cas, {gaps} écarts")
    return 1 if gaps else 0


if __name__ == "__main__":
    sys.stdout.reconfigure(encoding="utf-8")
    sys.exit(main())
