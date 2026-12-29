"""Démarre le hub Python et media_hub_api sur la même base de départ, chacun sur sa copie, les arrête, puis compare les deux bases et ce qu'ils ont dit.

    python parity/bases.py --hub ../media_hub --api "src/bin/Release/net10.0/media-hub-api.exe"

Les bases de départ : aucune (création), des bases d'anciennes versions (3, 4, 5, 6, 9, 11), un numéro de version de toutes les formes, une migration qui échoue, un premier compte créé ou non par HUB_PASSWORD.
Ce qui est tiré au hasard ou daté (la clé des sessions, l'identifiant d'un compte, l'heure de création, le sel du mot de passe) est vérifié puis masqué.
"""
import argparse, http.client, os, re, shlex, shutil, signal, socket, sqlite3, subprocess, sys, tempfile, time
from pathlib import Path

from jobs import keyless

WINDOWS = os.name == "nt"
PASSWORD = "mot de passe admin"
MESSAGE = re.compile(r"^(?:RuntimeError: |SystemExit: )?((?:ATTENTION : |la migration |HUB_ADMIN invalide).*)$")

V4 = """
CREATE TABLE users(id TEXT PRIMARY KEY, name TEXT NOT NULL UNIQUE COLLATE NOCASE, pass_hash TEXT NOT NULL, role TEXT NOT NULL DEFAULT 'user', token_version INTEGER NOT NULL DEFAULT 1, created INTEGER NOT NULL);
CREATE TABLE rights(user_id TEXT NOT NULL, lib TEXT NOT NULL, view INTEGER NOT NULL DEFAULT 1, play INTEGER NOT NULL DEFAULT 1, download INTEGER NOT NULL DEFAULT 1, PRIMARY KEY(user_id, lib));
CREATE TABLE progress(profile TEXT NOT NULL, entry_id TEXT NOT NULL, position REAL NOT NULL DEFAULT 0, duration REAL NOT NULL DEFAULT 0, done INTEGER NOT NULL DEFAULT 0, updated INTEGER NOT NULL, PRIMARY KEY(profile, entry_id));
CREATE TABLE kv(key TEXT PRIMARY KEY, value TEXT NOT NULL);
INSERT INTO users VALUES('default', 'boss', 'h1', 'admin', 3, 100), ('abc', 'alice', 'h2', 'user', 1, 200);
INSERT INTO rights VALUES('abc', 'films', 1, 0, 0);
INSERT INTO progress VALUES('abc', 'e1', 12.5, 100, 0, 300);
INSERT INTO kv VALUES('schema', '4'), ('secret', '"s"');"""

V6 = """
CREATE TABLE users(id TEXT PRIMARY KEY, name TEXT NOT NULL UNIQUE COLLATE NOCASE, pass_hash TEXT NOT NULL, role TEXT NOT NULL DEFAULT 'user', token_version INTEGER NOT NULL DEFAULT 1, created INTEGER NOT NULL, can_upload INTEGER NOT NULL DEFAULT 0, inbox_dir TEXT);
CREATE TABLE rights(user_id TEXT NOT NULL, lib TEXT NOT NULL, view INTEGER NOT NULL DEFAULT 1, play INTEGER NOT NULL DEFAULT 1, download INTEGER NOT NULL DEFAULT 1, PRIMARY KEY(user_id, lib));
CREATE TABLE progress(profile TEXT NOT NULL, entry_id TEXT NOT NULL, position REAL NOT NULL DEFAULT 0, duration REAL NOT NULL DEFAULT 0, done INTEGER NOT NULL DEFAULT 0, updated INTEGER NOT NULL, PRIMARY KEY(profile, entry_id));
CREATE TABLE playlists(id TEXT PRIMARY KEY, profile TEXT NOT NULL, name TEXT NOT NULL, created INTEGER NOT NULL, updated INTEGER NOT NULL);
CREATE TABLE playlist_tracks(playlist_id TEXT NOT NULL, pos INTEGER NOT NULL, entry_id TEXT NOT NULL, PRIMARY KEY(playlist_id, pos));
CREATE TABLE kv(key TEXT PRIMARY KEY, value TEXT NOT NULL);
INSERT INTO users VALUES('default', 'boss', 'h1', 'admin', 3, 100, 0, NULL), ('abc', 'alice', 'h2', 'user', 1, 200, 1, 'alice');
INSERT INTO rights VALUES('abc', 'films', 1, 0, 0);
INSERT INTO progress VALUES('abc', 'e1', 12.5, 100, 0, 300);
INSERT INTO playlists VALUES('p1', 'abc', 'Ma liste', 400, 500);
INSERT INTO playlist_tracks VALUES('p1', 0, 't1'), ('p1', 1, 't2');
INSERT INTO kv VALUES('schema', '6'), ('secret', '"s"'), ('dismiss:abc:m1', '300');"""

V11_REQUESTS = """
CREATE TABLE requests(
    id      INTEGER PRIMARY KEY AUTOINCREMENT,
    kind    TEXT NOT NULL CHECK (kind IN ('movie', 'show')),
    tmdb    INTEGER NOT NULL,
    title   TEXT NOT NULL DEFAULT '',
    year    TEXT NOT NULL DEFAULT '',
    status  TEXT NOT NULL DEFAULT 'pending' CHECK (status IN ('pending', 'added', 'declined')),
    reason  TEXT NOT NULL DEFAULT '',
    created INTEGER NOT NULL,
    updated INTEGER NOT NULL,
    UNIQUE(kind, tmdb)
);
INSERT INTO requests(id, kind, tmdb, title, year, status, reason, created, updated) VALUES(1, 'movie', 603, 'Matrix', '1999', 'pending', '', 100, 100), (2, 'show', 1399, 'Une série', '', 'added', '', 110, 150),
    (3, 'movie', 27205, 'Inception', '2010', 'declined', 'mauvaise version', 120, 160), (5, 'movie', 11, 'Un autre', '1977', 'added', '', 130, 170);
INSERT INTO requests(id, kind, tmdb, created, updated) VALUES(6, 'movie', 99, 1, 1);
DELETE FROM requests WHERE id=6;
INSERT INTO request_users(request_id, user_id, note, created, ack) VALUES(1, 'u1', 'pour ce soir', 100, 0), (1, 'u2', '', 105, 0), (2, 'u1', '', 110, 1), (5, 'u3', 'vite', 131, 0);
"""


def current(path, sql=""):
    """Une base à la version de ce hub, faite par lui (hub.db), puis changée par `sql`."""
    from hub.db import Database
    db = Database(path)
    db.close()
    conn = sqlite3.connect(path)
    conn.executescript(sql)
    conn.commit()
    conn.close()


def written(path, sql):
    conn = sqlite3.connect(path)
    conn.executescript(sql)
    conn.commit()
    conn.close()


def scenarios():
    """(nom, préparation de la base de départ ou None, variables d'environnement)."""
    yield "base neuve, serveur ouvert", None, {}
    yield "base neuve, premier compte", None, {"HUB_PASSWORD": PASSWORD, "HUB_ADMIN": "  Alice   Martin "}
    yield "base neuve, mot de passe court", None, {"HUB_PASSWORD": "x"}
    yield "base neuve, HUB_ADMIN trop long", None, {"HUB_PASSWORD": PASSWORD, "HUB_ADMIN": "a" * 41}
    yield "base neuve, HUB_ADMIN invisible", None, {"HUB_PASSWORD": PASSWORD, "HUB_ADMIN": "bo​ss"}
    yield "comptes déjà là, HUB_PASSWORD ignoré", lambda p: current(p, "INSERT INTO users(id, name, pass_hash, created) VALUES('abc', 'bob', 'h', 5);"), {"HUB_PASSWORD": PASSWORD}
    yield "clé gardée", lambda p: current(p, "UPDATE kv SET value='\"ma clé\"' WHERE key='secret';"), {}
    yield "clé vide", lambda p: current(p, "UPDATE kv SET value='\"\"' WHERE key='secret';"), {}
    yield "sans clé", lambda p: current(p, "DELETE FROM kv WHERE key='secret';"), {}
    yield "version 3", lambda p: written(p, V4 + "UPDATE kv SET value='3' WHERE key='schema'; DROP TABLE rights; CREATE TABLE rights(user_id TEXT NOT NULL, lib TEXT NOT NULL, view INTEGER NOT NULL DEFAULT 1, download INTEGER NOT NULL DEFAULT 1, PRIMARY KEY(user_id, lib)); INSERT INTO rights VALUES('abc', 'films', 0, 1);"), {}
    yield "version 4", lambda p: written(p, V4), {"HUB_PASSWORD": PASSWORD}
    yield "version 5", lambda p: written(p, V4 + "ALTER TABLE users ADD COLUMN can_upload INTEGER NOT NULL DEFAULT 0; UPDATE users SET can_upload=1 WHERE id='abc'; UPDATE kv SET value='5' WHERE key='schema';"), {}
    yield "version 6", lambda p: written(p, V6), {}
    yield "version 9, suggestions d'avant les signalements", lambda p: current(p, "DROP INDEX IF EXISTS suggestions_open; " + "".join(f"ALTER TABLE suggestions DROP COLUMN {c};" for c in ("item_id", "entry_id", "cause", "subject", "context")) + "UPDATE kv SET value='9' WHERE key='schema';"), {}
    yield "version 11, ancienne table des demandes", lambda p: current(p, "DROP TABLE requests;" + V11_REQUESTS + "UPDATE kv SET value='11' WHERE key='schema';"), {}
    yield "version 11, demandes vides et suite gardée", lambda p: current(p, "DROP TABLE requests;" + V11_REQUESTS + "DELETE FROM request_users; DELETE FROM requests; UPDATE kv SET value='11' WHERE key='schema';"), {}
    yield "version 11, un déclencheur", lambda p: current(p, "DROP TABLE requests;" + V11_REQUESTS + "CREATE TRIGGER garde AFTER DELETE ON requests BEGIN SELECT 1; END; UPDATE kv SET value='11' WHERE key='schema';"), {}
    yield "version 11, une vue", lambda p: current(p, "DROP TABLE requests;" + V11_REQUESTS + "CREATE VIEW attentes AS SELECT id FROM requests WHERE status='pending'; UPDATE kv SET value='11' WHERE key='schema';"), {}
    yield "version 11, index impossible", lambda p: current(p, "DROP INDEX requests_artist; INSERT INTO requests(kind, name_key, created, updated) VALUES('artist', 'daft punk', 1, 1), ('artist', 'daft punk', 2, 2); UPDATE kv SET value='11' WHERE key='schema';"), {}
    yield "version 12 sans colonne Discord", lambda p: current(p, "ALTER TABLE users DROP COLUMN can_discord; UPDATE kv SET value='12' WHERE key='schema';"), {}
    for value in ("18", "13", "12.9", "1e1", '"12"', '" 1_2 "', '"١٢"', '"1__2"', "true", "false", "null", "[]", "{}", "pas un nombre", "-2", "99999999999999999999999"):
        yield f"version écrite {value}", lambda p, v=value: current(p, "UPDATE kv SET value=" + "'" + v.replace("'", "''") + "'" + " WHERE key='schema';"), {}
    yield "sans numéro de version", lambda p: current(p, "DELETE FROM kv WHERE key='schema';"), {}


def free_port():
    with socket.socket() as s:
        s.bind(("127.0.0.1", 0))
        return s.getsockname()[1]


def answering(port):
    """Vrai dès que le serveur répond, quoi que ce soit : le hub Python ouvre son port avant d'écrire ses avertissements, et ne répond qu'après."""
    conn = http.client.HTTPConnection("127.0.0.1", port, timeout=0.5)          # court : sous Windows, un port encore fermé fait attendre tout ce délai
    try:
        conn.connect()
        conn.sock.settimeout(5)
        conn.request("GET", "/api/inconnu")
        conn.getresponse().read()
        return True
    except (OSError, http.client.HTTPException):
        return False
    finally:
        conn.close()


def run(command, cwd, data, srv, env):
    """Démarre un serveur ; dès qu'il répond, l'arrête (Ctrl+Break, SIGINT ailleurs). Rend (répondait-il, ce qu'il a dit d'utile)."""
    port = free_port()
    process = subprocess.Popen(command, cwd=cwd, stdout=subprocess.DEVNULL, stderr=subprocess.PIPE,
                               env={**os.environ, "HUB_DATA": str(data), "HUB_SRV": str(srv), "HUB_PORT": str(port), "HUB_INBOX_KEEP_FREE": "0", **keyless(cwd), "PYTHONIOENCODING": "utf-8", **env},
                               **({"creationflags": subprocess.CREATE_NEW_PROCESS_GROUP} if WINDOWS else {"start_new_session": True}))
    served = False
    for _ in range(600):
        if process.poll() is not None:
            break
        if answering(port):
            served = True
            if WINDOWS:
                os.kill(process.pid, signal.CTRL_BREAK_EVENT)
            else:
                os.killpg(process.pid, signal.SIGINT)
            break
        time.sleep(0.1)
    try:
        process.wait(30)
    except subprocess.TimeoutExpired:
        process.kill()
        process.wait(30)
    raw = process.stderr.read()
    try:
        text = raw.decode("utf-8")
    except UnicodeDecodeError:
        text = raw.decode("cp850")
    said = [m[1] for m in map(MESSAGE.match, (x.strip() for x in text.splitlines())) if m]
    return served, said


def dump(path, start_secret):
    """Le contenu de la base : sqlite_master (sans les numéros de page), toutes les lignes, la suite des identifiants ; masqué ce qui ne peut être égal."""
    from hub.accounts import verify_password
    if not path.exists():
        return None
    conn = sqlite3.connect(f"file:{path}?mode=ro", uri=True)
    out = {"journal": conn.execute("PRAGMA journal_mode").fetchone()[0], "user_version": conn.execute("PRAGMA user_version").fetchone()[0],
           "master": [tuple(r) for r in conn.execute("SELECT type, name, tbl_name, sql FROM sqlite_master ORDER BY rowid")]}
    now = time.time()
    for (table,) in conn.execute("SELECT name FROM sqlite_master WHERE type='table' ORDER BY name").fetchall():
        names = [r[1] for r in conn.execute(f"PRAGMA table_info(\"{table}\")")]
        rows = []
        for row in conn.execute(f"SELECT * FROM \"{table}\""):
            row = dict(zip(names, row))
            if table == "kv" and row["key"] == "secret" and row["value"] != start_secret:
                row["value"] = "<clé neuve>" if re.fullmatch(r'"[0-9a-f]{64}"', row["value"]) else f"<clé mal formée {row['value']}>"
            if table == "users":
                if abs(now - row["created"]) < 600:
                    row["created"] = "<maintenant>"
                if any(verify_password(p, row["pass_hash"]) for p in (PASSWORD, "x")):
                    row["pass_hash"] = "<haché de HUB_PASSWORD>"
                if re.fullmatch(r"[0-9a-f]{16}", row["id"]) and row["id"] != "0123456789abcdef":
                    row["id"] = "<aléatoire>"
            rows.append(tuple(sorted(row.items())))
        out[table] = sorted(rows, key=repr)
    conn.close()
    return out


def first_gap(left, right, path=""):
    if type(left) is not type(right):
        return f"{path}: {left!r} / {right!r}"
    if isinstance(left, dict):
        for key in sorted(set(left) | set(right), key=str):
            if key not in left or key not in right:
                return f"{path}/{key}: {'absent' if key not in left else 'présent'} côté Python, {'absent' if key not in right else 'présent'} côté C#"
            gap = first_gap(left[key], right[key], f"{path}/{key}")
            if gap:
                return gap
        return None
    if isinstance(left, (list, tuple)):
        for i, (a, b) in enumerate(zip(left, right)):
            gap = first_gap(a, b, f"{path}[{i}]")
            if gap:
                return gap
        return None if len(left) == len(right) else f"{path}: {len(left)} éléments / {len(right)}"
    return None if left == right else f"{path}: {left!r} / {right!r}"


def compare(hub, api, root):
    """Rend (scénarios comparés, écarts)."""
    srv = root / "srv-vide"
    srv.mkdir(parents=True, exist_ok=True)
    gaps, count = [], 0
    for name, prepare, env in scenarios():
        count += 1
        case = root / f"base-{count:02d}"
        start = case / "depart"
        start.mkdir(parents=True)
        if prepare:
            prepare(start / "hub.db")
        secret = None
        if (start / "hub.db").exists():
            conn = sqlite3.connect(start / "hub.db")
            row = conn.execute("SELECT value FROM kv WHERE key='secret'").fetchone()
            secret = row[0] if row else None
            conn.close()
        results = []
        for side, command, cwd in (("py", [sys.executable, "-m", "hub"], hub), ("cs", api, None)):
            data = case / side
            shutil.copytree(start, data)
            served, said = run(command, cwd, data, srv, env)
            results.append({"répond": served, "dit": said, "base": dump(data / "hub.db", secret)})
        gap = first_gap(results[0], results[1])
        status = "écart" if gap else "même"
        print(f"  {status:5} {name} : répond {results[0]['répond']}/{results[1]['répond']}{', dit : ' + ' | '.join(results[0]['dit']) if results[0]['dit'] else ''}")
        if gap:
            gaps.append(f"{name} : {gap}")
            print(f"        {gap}")
    return count, gaps


def main():
    sys.stdout.reconfigure(errors="backslashreplace")
    args = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    args.add_argument("--hub", required=True, help="le dépôt media_hub")
    args.add_argument("--api", required=True, help="la commande qui lance media_hub_api")
    args = args.parse_args()
    hub = Path(args.hub).resolve()
    sys.path.insert(0, str(hub))
    root = Path(tempfile.mkdtemp(prefix="bases-"))
    try:
        command = shlex.split(args.api)
        command[0] = str(Path(shutil.which(command[0]) or command[0]).resolve())
        count, gaps = compare(hub, command, root)
    finally:
        shutil.rmtree(root, ignore_errors=True)
    print(f"bases : {count} démarrages comparés, {len(gaps)} écart(s)")
    return 1 if gaps else 0


if __name__ == "__main__":
    sys.exit(main())
