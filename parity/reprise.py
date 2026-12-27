"""Les points de reprise sur image clé (`/api/play/<id>/start`) : le même film, instant par instant, demandé aux deux hubs lancés côte à côte.

    python parity/reprise.py --hub ../media_hub --api "src/bin/Release/net10.0/media-hub-api.exe"

ffmpeg doit être dans le PATH.
"""
import argparse, json, shlex, shutil, sys, tempfile
from pathlib import Path

from cleanup import remove_tree
from jobs import ADMIN, Server

SECONDS = {"Son": 30, "Mire": 8, "Grand": 8, "Image": 8}


def build(srv, hub):
    sys.path.insert(0, str(hub))
    from tests import fixtures
    fixtures.build_library(srv)
    films = srv / "Films"
    sup = fixtures.pgs_show(0.5, [[(1, 400)]] * 60, {1: fixtures.RED}) + fixtures.pgs_clear(6)
    fixtures.write_video(films / "Mire (2020)" / "Mire (2020).mkv", seconds=SECONDS["Mire"], subtitle="1\n00:00:00,500 --> 00:00:06,000\nBonjour « là »\n", sup=sup)
    fixtures.write_video(films / "Son (2022)" / "Son (2022).mkv", seconds=SECONDS["Son"], acodec="ac3")
    fixtures.write_video(films / "Image (2023)" / "Image (2023).mkv", seconds=SECONDS["Image"], vcodec="mpeg4")
    fixtures.write_video(films / "Grand (2024)" / "Grand (2024).mkv", seconds=SECONDS["Grand"], size="1280x720")


def compare(hub, api, root):
    build(root / "srv", hub)
    total = gaps = 0
    servers = []
    try:
        for side, command, cwd in (("py", [sys.executable, "-m", "hub"], hub), ("cs", api, None)):
            shutil.copytree(root / "srv", root / side / "srv", copy_function=shutil.copy2)
            servers.append(Server(side, command, cwd, root, {"HUB_DATA": str(root / side / "data"), "HUB_SRV": str(root / side / "srv"), "HUB_PASSWORD": ADMIN}))
        for server in servers:
            server.idle()
        films = servers[0].send("GET", "/api/library/films")[1]["items"]
        for title in SECONDS:
            item = next(i for i in films if i["title"] == title)
            entry = servers[0].send("GET", f"/api/item/{item['id']}")[1]["entries"][0]["id"]
            starts = set()
            for k in range((20 if title == "Son" else 8) * 20 + 1):
                t = round(k * 0.05, 2)
                p, c = (server.send("GET", f"/api/play/{entry}/start?t={t}") for server in servers)
                assert p[0] == 200, p
                total += 1
                starts.add(json.dumps(p[1]))
                if p != c:
                    gaps += 1
                    print("DIFFÉRENT", title, t, p, c)
            print(f"{title} : {len(starts)} départs distincts")
    finally:
        for server in servers:
            server.stop()
    return total, gaps


def main():
    sys.stdout.reconfigure(errors="backslashreplace")
    args = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    args.add_argument("--hub", required=True, help="le dépôt media_hub")
    args.add_argument("--api", required=True, help="la commande qui lance media_hub_api")
    args = args.parse_args()
    command = shlex.split(args.api)
    command[0] = str(Path(shutil.which(command[0]) or command[0]).resolve())
    root = Path(tempfile.mkdtemp(prefix="reprise-"))
    try:
        total, gaps = compare(Path(args.hub).resolve(), command, root)
    finally:
        remove_tree(root)
    print(f"{total} positions comparées, {gaps} écart(s)")
    return 1 if gaps else 0


if __name__ == "__main__":
    sys.exit(main())
