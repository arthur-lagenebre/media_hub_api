"""La ligne de commande : `python -m hub <commande>` et `media-hub-api <commande>`, chacun sur sa copie de la même médiathèque factice, reçoivent les mêmes commandes (comptes, sauvegarde, restauration, recommandations).

    python parity/commandes.py --hub ../media_hub --api "src/bin/Release/net10.0/media-hub-api.exe"

Comparés : la sortie, la sortie d'erreur et le code de chaque commande (le nom du programme, les dossiers d'essai et les dates écrits pareil des deux côtés), puis les comptes, les droits et les fichiers de HUB_DATA après chaque commande qui écrit.
"""
import argparse, hashlib, json, random, re, shlex, shutil, sqlite3, subprocess, sys, tempfile, time
from pathlib import Path

sys.path.insert(0, str(Path(__file__).parent))
import jobs
from cleanup import remove_tree
from jobs import ADMIN, Server

GENRES = ["Drame", "Comédie", "Science-Fiction", "Thriller", "Animation", "Aventure"]
DIRECTORS = ["Agnès Varda", "Jacques Demy", "Céline Sciamma", "Bong Joon-ho"]
ACTORS = ["Ana", "Bruno", "Chloé", "Driss", "Émile", "Fanny", "Gaël", "Hélène"]


def plant(data):
    """Des films aux genres, réalisateurs et acteurs choisis (toujours les mêmes), et des avis : de quoi faire des rayons, et en abandonner."""
    conn = sqlite3.connect(data / "hub.db")
    conn.row_factory = sqlite3.Row
    model = dict(conn.execute("SELECT * FROM items WHERE type='movie' ORDER BY id LIMIT 1").fetchone())
    draw = random.Random(7)
    ids = []
    for n in range(24):
        row = dict(model, id=f"reco{n:02d}", title=f"Film {n:02d}", sort=f"film {n:02d}", year=str(1960 + 3 * n), grp="Saga A" if n in (3, 4) else "",
                   genres=json.dumps(draw.sample(GENRES, 2), ensure_ascii=False),
                   meta=json.dumps({"directors": [draw.choice(DIRECTORS)], "actors": [{"name": a} for a in draw.sample(ACTORS, 3)], "tmdb_rating": {"vote": round(draw.uniform(4, 9), 1), "votes": 100}}, ensure_ascii=False))
        conn.execute(f"INSERT INTO items({', '.join(row)}) VALUES({', '.join('?' * len(row))})", list(row.values()))
        ids.append(row["id"])
    user = conn.execute("SELECT id FROM users WHERE name='Alice Durand'").fetchone()[0]
    for n, (item, rating) in enumerate([(ids[0], "up"), (ids[5], "up"), (ids[9], "up"), (ids[13], "down")]):
        conn.execute("INSERT INTO ratings(user_id, item_id, rating, updated) VALUES(?,?,?,?)", (user, item, rating, 1000 + n))
    conn.commit()
    conn.close()


def steps():
    """(nom, arguments, entrée standard) ; `{archive}`, `{data}` : des chemins de chaque côté."""
    yield "comptes, base vide", ["user", "list"], ""
    yield "commande de compte manquante", ["user"], ""
    yield "commande de compte inconnue", ["user", "frob"], ""
    yield "création, mot de passe court", ["user", "add", "Alice"], "court\ncourt\n"
    yield "création, saisies différentes", ["user", "add", "Alice"], "mot de passe alice\nautre chose ici\n"
    yield "création, rien à lire", ["user", "add", "Alice"], ""
    yield "création du premier compte", ["user", "add", "  Alice   Durand "], "mot de passe alice\nmot de passe alice\n"
    yield "création d'un lecteur", ["user", "add", "Bob"], "mot de passe bob!\nmot de passe bob!\n"
    yield "création d'un administrateur", ["user", "add", "Chloé", "--admin"], "mot de passe chloé\nmot de passe chloé\n"
    yield "nom pris", ["user", "add", "BOB"], "mot de passe bob!\nmot de passe bob!\n"
    yield "nom vide", ["user", "add", "  "], "mot de passe bob!\nmot de passe bob!\n"
    yield "création sans nom", ["user", "add"], ""
    yield "comptes", ["user", "list"], ""
    yield "comptes, argument de trop", ["user", "list", "x"], ""
    yield "nouveau mot de passe", ["user", "passwd", "bob"], "nouveau mot de passe\nnouveau mot de passe\n"
    yield "nouveau mot de passe trop court", ["user", "passwd", "bob"], "x\nx\n"
    yield "mot de passe d'un inconnu", ["user", "passwd", "personne"], ""
    yield "droits du lecteur", ["user", "rights", "bob"], ""
    yield "droits changés", ["user", "rights", "  BOB ", "--set", "films=play", "--set", "series=none", "--set=livres=view"], ""
    yield "droits, niveau inconnu", ["user", "rights", "bob", "--set", "films=tout"], ""
    yield "droits, sans signe égal", ["user", "rights", "bob", "--set", "films"], ""
    yield "droits, bibliothèque inconnue", ["user", "rights", "bob", "--set", "inconnue=all"], ""
    yield "droits, --set sans valeur", ["user", "rights", "bob", "--set"], ""
    yield "droits d'un administrateur", ["user", "rights", "alice durand"], ""
    yield "droits d'un administrateur changés", ["user", "rights", "alice durand", "--set", "films=view"], ""
    yield "comptes après", ["user", "list"], ""
    yield "PLANT", None, None
    yield "recommandations", ["recommend", "Alice Durand", "--day", "2026-12-01"], ""
    yield "recommandations limitées", ["recommend", "alice durand", "--limit", "2", "--day=2026-12-02"], ""
    yield "recommandations, limite nulle", ["recommend", "alice durand", "--limit", "0"], ""
    yield "recommandations, limite illisible", ["recommend", "alice durand", "--limit", "deux"], ""
    yield "recommandations sans signal", ["recommend", "bob", "--day", "2026-12-01"], ""
    yield "recommandations d'un inconnu", ["recommend", "personne"], ""
    yield "recommandations sans nom", ["recommend"], ""
    yield "suppression du lecteur", ["user", "rm", "Bob"], ""
    yield "suppression d'un administrateur", ["user", "rm", "chloé"], ""
    yield "suppression du dernier administrateur", ["user", "rm", "alice durand"], ""
    yield "suppression d'un inconnu", ["user", "rm", "bob"], ""
    yield "sauvegarde nommée", ["backup", "{root}/sortie/archive.zip"], ""
    yield "sauvegarde datée", ["backup"], ""
    yield "sauvegarde, argument de trop", ["backup", "a.zip", "b.zip"], ""
    yield "restauration sans --replace", ["restore", "{root}/sortie/archive.zip"], ""
    yield "restauration d'une archive absente", ["restore", "{root}/absente.zip"], ""
    yield "restauration d'un fichier qui n'est pas une archive", ["restore", "{data}/hub.db", "--replace"], ""
    yield "restauration sans archive", ["restore"], ""
    yield "comptes changés avant restauration", ["user", "add", "Denis"], "mot de passe denis\nmot de passe denis\n"
    yield "restauration", ["restore", "--replace", "{root}/sortie/archive.zip"], ""
    yield "comptes restaurés", ["user", "list"], ""
    for command in ("user", "user list", "user add", "user passwd", "user rm", "user rights", "backup", "restore", "recommend"):
        yield f"aide de {command}", [*command.split(), "-h"], ""
    yield "aide après un nom", ["user", "add", "Eva", "--help"], ""
    yield "option prise pour un nom", ["user", "add", "--foo"], "mot de passe eva!\nmot de passe eva!\n"
    yield "option avant le nom", ["user", "add", "--foo", "Eva"], "mot de passe eva!\nmot de passe eva!\n"
    yield "option après le nom", ["user", "rights", "bob", "--foo"], ""
    yield "sauvegarde, option inconnue", ["backup", "--foo"], ""
    yield "restauration, option inconnue", ["restore", "--foo"], ""
    yield "recommandations, option inconnue", ["recommend", "--foo"], ""
    yield "nom derrière --", ["user", "add", "--", "--foo"], "mot de passe foo!\nmot de passe foo!\n"
    yield "comptes à la fin", ["user", "list"], ""


def state(data):
    """Les comptes et leurs droits, et les noms des fichiers de HUB_DATA (les dossiers datés écrits pareil)."""
    if not (data / "hub.db").is_file():
        return {"base": None}
    conn = sqlite3.connect(f"file:{data / 'hub.db'}?mode=ro", uri=True)
    users = sorted((name, role, version, hashed.split("$")[0]) for name, role, version, hashed in conn.execute("SELECT name, role, token_version, pass_hash FROM users"))
    rights = sorted(conn.execute("SELECT u.name, r.lib, r.view, r.play, r.download FROM rights r JOIN users u ON u.id=r.user_id"))
    conn.close()
    names = sorted(re.sub(r"\d{8}-\d{6}", "<date>", p.relative_to(data).as_posix()) for p in data.rglob("*") if "-shm" not in p.name and "-wal" not in p.name and "runlock" not in p.name and "inbox" not in p.parts)
    return {"comptes": users, "droits": rights, "fichiers": names}


def run(command, cwd, env, args, text):
    done = subprocess.run(command + args, cwd=cwd, env=env, input=text.encode(), capture_output=True, timeout=300)
    return done.returncode, done.stdout.decode("utf-8", "replace"), done.stderr.decode("utf-8", "replace")


def compare(hub, api, root):
    jobs.build(root / "srv", hub)
    gaps, count = [], 0
    sides = {}
    for side, command, cwd in (("py", [sys.executable, "-m", "hub"], hub), ("cs", api, None)):
        shutil.copytree(root / "srv", root / side / "srv", copy_function=shutil.copy2)
        (root / side / "sortie").mkdir(parents=True)
        server = Server(side, command, cwd, root, {"HUB_DATA": str(root / side / "data"), "HUB_SRV": str(root / side / "srv"), "HUB_PASSWORD": ADMIN})          # le scan, pour les recommandations
        server.idle()
        server.stop()
        conn = sqlite3.connect(root / side / "data" / "hub.db")
        conn.execute("DELETE FROM users")              # le compte de HUB_PASSWORD n'existe pas : la ligne de commande crée le premier
        conn.execute("DELETE FROM kv WHERE key LIKE 'prefs:%'")
        conn.commit()
        conn.close()
        env = {**jobs.os.environ, "HUB_DATA": str(root / side / "data"), "HUB_SRV": str(root / side / "srv"), "PYTHONIOENCODING": "utf-8", **jobs.keyless(cwd)}
        env.pop("HUB_PASSWORD", None)
        sides[side] = (command, cwd, env)

    def plain(side, text):
        for path, name in ((root / side, "<racine>"),):
            for form in sorted({str(path), path.as_posix(), str(path).replace("\\", "\\\\")}, key=len, reverse=True):
                text = text.replace(form, name)
        text = text.replace("\\", "/").replace("python -m hub", "media-hub-api")
        text = re.sub(r"\b[0-9a-f]{16}\b", "<identifiant>", text)          # tiré au hasard à la création du compte
        return re.sub(r"\d{8}-\d{6}", "<date>", text)

    statuses = {}
    for name, args, text in steps():
        if args is None:
            for side in sides:
                plant(root / side / "data")
            continue
        replies = []
        for side, (command, cwd, env) in sides.items():
            given = [a.replace("{root}", str(root / side)).replace("{data}", str(root / side / "data")) for a in args]
            code, out, err = run(command, cwd, env, given, text)
            replies.append((code, plain(side, out), plain(side, err), state(root / side / "data")))
        count += 1
        statuses[replies[0][0]] = statuses.get(replies[0][0], 0) + 1
        if replies[0] != replies[1]:
            gaps.append(name)
            print(f"DIFFÉRENT  {name} : {' '.join(args)}")
            for label, reply in zip(("Python", "C#"), replies):
                print(f"  {label} code {reply[0]}\n    sortie : {reply[1][:3000]!r}\n    erreur : {reply[2][:1500]!r}\n    état : {json.dumps(reply[3], ensure_ascii=False)[:1500]}")
    print("codes : " + ", ".join(f"{n} en {code}" for code, n in sorted(statuses.items())))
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
    root = Path(tempfile.mkdtemp(prefix="commandes-"))
    try:
        count, gaps = compare(hub, command, root)
    finally:
        remove_tree(root)
    print(f"ligne de commande : {count} comparaisons, {len(gaps)} écart(s)")
    return 1 if gaps else 0


if __name__ == "__main__":
    sys.exit(main())
