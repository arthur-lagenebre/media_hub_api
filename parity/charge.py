"""Charge : des envois refusés en parallèle dans la boîte de réception pendant que d'autres requêtes occupent le serveur ; chaque réponse doit arriver entière avant la fin de la connexion. Le hub Python puis le C#, sous Windows ou Linux.

    python parity/charge.py --hub ../media_hub --api "src/bin/Release/net10.0/media-hub-api.exe" [--cotes csharp] [--envois 1000] [--ensemble 64]

Sous Linux, `--api "dotnet <dossier>/media-hub-api.dll"`. Rend 1 si une réponse est perdue. `server` sert aussi à refus.py.
"""
import argparse, contextlib, shlex, shutil, socket, sys, tempfile, threading, time
from concurrent.futures import ThreadPoolExecutor
from pathlib import Path

sys.path.insert(0, str(Path(__file__).parent))
from jobs import ADMIN, Server

EXPECTED = '{"error":"type de fichier refusé : « .exe »"}'

@contextlib.contextmanager
def server(label, args, root):
    """Un hub sur une base neuve, sans fichiers, avec un compte « lea » qui peut envoyer ; rend (serveur, jeton de lea)."""
    (root / label / "srv").mkdir(parents=True)
    command, cwd = [sys.executable, "-m", "hub"], args.hub
    if label == "csharp":
        command, cwd = shlex.split(args.api), None
        command[0] = str(Path(shutil.which(command[0]) or command[0]).resolve())
    env = {"HUB_SRV": str(root / label / "srv"), "HUB_DATA": str(root / label / "data"), "HUB_PASSWORD": ADMIN, "HTTPS_PROXY": "http://127.0.0.1:9", "HTTP_PROXY": "http://127.0.0.1:9", "NO_PROXY": "127.0.0.1,localhost"}
    hub = Server(label, command, cwd, root / label, env)
    try:
        lea = hub.send("POST", "/api/users", {"name": "lea", "password": ADMIN})[1]
        hub.send("POST", f"/api/user/{lea['id']}/upload", {"upload": True})
        yield hub, hub.send("POST", "/api/token", {"user": "lea", "password": ADMIN}, token=None)[1]["token"]
    finally:
        hub.stop()


def refused(port, token, total, lost):
    s = socket.create_connection(("127.0.0.1", port))
    s.settimeout(30)
    stop = threading.Event()

    def pump():
        chunk = bytes(65536)
        try:
            s.sendall(f"POST /api/inbox?name=notes.exe HTTP/1.1\r\nHost: x\r\nAuthorization: Bearer {token}\r\nContent-Length: {total}\r\n\r\n".encode())
            sent = 0
            while sent < total and not stop.is_set():
                s.sendall(chunk); sent += len(chunk)
        except OSError:
            pass
    threading.Thread(target=pump, daemon=True).start()
    data, how = b"", "fin"
    try:
        while (chunk := s.recv(65536)):
            data += chunk
    except ConnectionResetError:
        how = "rst"
    except socket.timeout:
        how = "délai"
    stop.set(); s.close()
    head, _, body = data.partition(b"\r\n\r\n")
    whole = head.startswith(b"HTTP/1.1 415") and body.decode(errors="replace") == EXPECTED
    if not whole:
        lost.append(f"{how} {data[:120]!r}")
    return how


def busy(hub, done):
    while not done.is_set():
        hub.send("GET", "/api/state")


def main():
    ap = argparse.ArgumentParser()
    ap.add_argument("--hub", required=True)
    ap.add_argument("--api", required=True)
    ap.add_argument("--cotes", nargs="+", choices=["python", "csharp"], default=["python", "csharp"])
    ap.add_argument("--envois", type=int, default=1000)
    ap.add_argument("--ensemble", type=int, default=64)
    args = ap.parse_args()
    root, total = Path(tempfile.mkdtemp(prefix="charge-")), 0
    try:
        for label in args.cotes:
            with server(label, args, root) as (hub, lea):
                lost, start, done = [], time.time(), threading.Event()
                with ThreadPoolExecutor(args.ensemble + 8) as pool:
                    for _ in range(8):
                        pool.submit(busy, hub, done)
                    try:
                        hows = list(pool.map(lambda i: refused(hub.port, lea, (i % 5 + 1) << 20, lost), range(args.envois)))
                    finally:
                        done.set()
            total += len(lost)
            print(f"{label} : {args.envois} envois refusés ({args.ensemble} à la fois, 8 fils de requêtes en plus) en {time.time() - start:.0f} s : {args.envois - len(lost)} réponses entières, {len(lost)} perdues ; "
                  f"fins de connexion { {h: hows.count(h) for h in ('fin', 'rst', 'délai')} }" + (f" ; perdues : {lost[:3]}" if lost else ""), flush=True)
    finally:
        shutil.rmtree(root, ignore_errors=True)
    return 1 if total else 0


if __name__ == "__main__":
    sys.stdout.reconfigure(encoding="utf-8")
    sys.exit(main())
