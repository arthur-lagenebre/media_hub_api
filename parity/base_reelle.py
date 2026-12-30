"""La copie d'une vraie sauvegarde, sans Docker : chaque hub la restaure dans son propre dossier, puis on compare ce que voit chaque compte, et les tables.

    python parity/base_reelle.py --hub ../media_hub --api "src/bin/Release/net10.0/media-hub-api.exe" --base <sauvegarde .zip>

La sauvegarde n'est que lue. Les bibliothèques sont des dossiers vides : une bibliothèque vide alors qu'elle avait des fichiers n'est pas touchée par le scan (« volume démonté »), si bien que les fiches restent. Rien n'est affiché des données : seulement des nombres, des adresses et les champs qui diffèrent. Des proxys fermés bloquent TMDB, MusicBrainz et le reste.
Ne couvre ni l'image, ni le compose, ni le retour au hub Python : c'est deploiement.py, avec Docker.
"""
import argparse, contextlib, os, sqlite3, subprocess, sys, tempfile
from pathlib import Path

from cleanup import remove_tree
from deploiement import CLOSED, Essai, gap, tables, timeless, tokens_of
from jobs import Server, keyless


def database(path):
    conn = sqlite3.connect(path)
    conn.row_factory = sqlite3.Row
    return contextlib.closing(conn)         # le with de sqlite3 ne ferme pas : Windows refuserait d'effacer la base


def main():
    sys.stdout.reconfigure(encoding="utf-8")
    args = argparse.ArgumentParser()
    args.add_argument("--hub", required=True)
    args.add_argument("--api", required=True)
    args.add_argument("--base", required=True, help="une sauvegarde .zip du hub")
    args = args.parse_args()
    hub, api, base = Path(args.hub).resolve(), str(Path(args.api).resolve()), Path(args.base).resolve()
    if not base.is_file() or base.suffix != ".zip":
        raise SystemExit(f"{base} : il faut une sauvegarde .zip")
    sys.path.insert(1, str(hub))
    root = Path(tempfile.mkdtemp(prefix="base-reelle-"))
    sides = {"py": ([sys.executable, "-m", "hub"], hub), "cs": ([api], None)}
    ok = total = 0

    def check(name, cond, detail=""):
        nonlocal ok, total
        total += 1
        ok += bool(cond)
        print(("OK    " if cond else "ÉCHEC ") + name + (f" — {detail}" if detail and not cond else ""), flush=True)

    try:
        restored = {}
        for side, (command, cwd) in sides.items():
            for lib in ("Films", "Series", "Musique", "Livres"):
                (root / side / "srv" / lib).mkdir(parents=True)
            env = {**os.environ, **keyless(hub), **CLOSED, "HUB_DATA": str(root / side / "data"), "PYTHONIOENCODING": "utf-8"}
            r = subprocess.run([*command, "restore", str(base)], cwd=cwd, env=env, capture_output=True, text=True, encoding="utf-8", errors="replace")
            check(f"{side} : sauvegarde restaurée", r.returncode == 0, (r.stdout + r.stderr)[-800:])
            with database(root / side / "data" / "hub.db") as conn:
                restored[side] = tables(conn)
        check("même base restaurée des deux côtés", restored["py"] == restored["cs"])
        version, _, rows = restored["py"]
        print(f"      base de départ : schéma {version}, {len(rows['users'])} compte(s), {len(rows['items'])} fiches, {len(rows['progress'])} progressions", flush=True)
        with database(root / "py" / "data" / "hub.db") as conn:
            tokens = tokens_of(None, conn)
        seen, dbs = {}, {}
        for side, (command, cwd) in sides.items():
            server = Server(side, command, cwd, root, {"HUB_DATA": str(root / side / "data"), "HUB_SRV": str(root / side / "srv"), **CLOSED})
            server.token = next(t for t, admin in tokens.values() if admin)
            try:
                server.idle()
                seen[side] = Essai.read(server, tokens)
            finally:
                server.stop()
            with database(root / side / "data" / "hub.db") as conn:
                dbs[side] = tables(conn)
                check(f"{side} : base intacte (integrity_check)", conn.execute("PRAGMA integrity_check").fetchone()[0] == "ok")
        p, c = seen["py"], seen["cs"]
        gaps = [(path, p.get((w, path), (None, None))[0], c.get((w, path), (None, None))[0], g) for w, path in sorted(set(p) | set(c)) if (g := gap(timeless(list(p.get((w, path), ()))), timeless(list(c.get((w, path), ())))))]
        check(f"mêmes réponses : {len(p)} adresses ({sum(v[0] == 200 for v in p.values())} en 200) lues par {len(tokens)} compte(s)", not gaps, "\n" + "\n".join(f"        {g}" for g in gaps[:15]) + f"\n        {len(gaps)} écart(s)")
        check(f"même schéma ({dbs['py'][0]}), mêmes tables et colonnes", dbs["py"][:2] == dbs["cs"][:2], f"{dbs['py'][0]} {dbs['cs'][0]}")
        differ = [n for n in dbs["py"][2] if dbs["py"][2][n] != dbs["cs"][2].get(n)]
        check(f"mêmes lignes dans les {len(dbs['py'][2])} tables", not differ, str({n: (len(dbs['py'][2][n]), len(dbs['cs'][2].get(n, []))) for n in differ}))
        lost = [n for n in ("users", "items", "entries", "progress", "playlists", "rights") if len(rows[n]) > len(dbs["cs"][2][n])]
        check("rien de perdu (comptes, fiches, fichiers, progressions, playlists, droits)", not lost, str(lost))
    finally:
        remove_tree(root)
    print(f"base_reelle : {ok} contrôles sur {total}")
    return 0 if ok == total else 1


if __name__ == "__main__":
    sys.exit(main())
