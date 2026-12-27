"""La saisie du mot de passe au clavier, dans un terminal Linux (pseudo-terminal, TERM=xterm, comme `docker exec -it`) : `user add` et `user passwd` du hub Python et du C#.

    python parity/clavier_linux.py --hub ../media_hub --api src/bin/Release/net10.0/media-hub-api.dll

`--api` est le .dll (lancé par `dotnet`) ou l'exécutable. Le banc tape les touches, relève ce que le terminal affiche et ses réglages, et vérifie le mot de passe enregistré par accounts.verify_password du hub Python.
Les différences connues (KNOWN) sont signalées sans faire échouer le banc ; le C# doit y donner quand même le résultat attendu.

Depuis Windows, dans un conteneur sans réseau. L'image, à partir de ce Dockerfile (`docker build -t media-hub-tty:local <dossier>`) :

    FROM python:3.14-slim-trixie
    RUN apt-get update && apt-get install -y --no-install-recommends libicu76 libstdc++6 && rm -rf /var/lib/apt/lists/*
    COPY --from=mcr.microsoft.com/dotnet/aspnet:10.0 /usr/share/dotnet /usr/share/dotnet
    RUN ln -s /usr/share/dotnet/dotnet /usr/local/bin/dotnet && useradd -m -u 1000 banc
    USER banc

puis, `<projets>` étant le dossier qui contient media_hub, media_library et media_hub_api :

    docker run --rm --network none -e PYTHONDONTWRITEBYTECODE=1 -v <projets>/media_hub:/work/media_hub:ro -v <projets>/media_library:/work/media_library:ro -v <projets>/media_hub_api:/work/media_hub_api:ro -w /work/media_hub_api media-hub-tty:local python parity/clavier_linux.py --hub ../media_hub --api src/bin/Release/net10.0/media-hub-api.dll
"""
import argparse, json, os, shutil, sqlite3, sys, tempfile, time
from pathlib import Path

if sys.platform == "win32":
    raise SystemExit("clavier_linux.py demande un pseudo-terminal Linux ; sous Windows : clavier_windows.py")
import pty, select, termios

L = "\x1b[D"
IUTF8 = 0o40000         # le terminal sait qu'un caractère peut tenir sur plusieurs octets : réglé par ssh, docker et les terminaux courants
CASES = [
    # nom, commande, première saisie, seconde (None : la même), mots de passe à reconnaître, le bon d'abord (vide : aucun compte ne doit être créé)
    ("simple", ["add", "lea"], "mot de passe secret\r", None, ["mot de passe secret"]),
    ("accents, €, retour arrière", ["add", "eve"], "Étx\x7fé ça va bien €\r", None, ["Été ça va bien €"]),
    ("effacer un accent", ["add", "ana"], "motdepasse longé\x7f\r", None, ["motdepasse long"]),
    ("saisies différentes", ["add", "max"], "premier essai long\r", "second essai long\r", []),
    ("trop court", ["add", "bob"], "court\r", None, []),
    ("vide", ["add", "kim"], "\r", None, []),
    ("flèche gauche", ["add", "noe"], f"abcdefghijkl{L}mn\r", None, ["abcdefghijklmn", f"abcdefghijkl{L}mn"]),
    ("tabulation", ["add", "zoe"], "motdepasse\tlong\r", None, ["motdepasse\tlong"]),
    ("Ctrl+U", ["add", "ugo"], "erreur\x15mot de passe secret\r", None, ["mot de passe secret", "erreur\x15mot de passe secret"]),
    ("Ctrl+W", ["add", "wim"], "mot de passe faux\x17secret\r", None, ["mot de passe secret", "mot de passe faux\x17secret"]),
    ("Ctrl+W, ponctuation", ["add", "pia"], "mot de passe-faux  \x17secret\r", None, ["mot de passe-secret"]),
    ("Ctrl+D au milieu", ["add", "mia"], "mot de passe\x04 secret\r", None, ["mot de passe secret"]),
    ("emoji effacé", ["add", "emi"], "motdepasse long🎬\x7f\r", None, ["motdepasse long"]),
    ("emoji gardé", ["add", "ema"], "motdepasse long🎬\r", None, ["motdepasse long🎬"]),
    ("fin de ligne LF", ["add", "lou"], "mot de passe secret\n", None, ["mot de passe secret"]),
    ("Ctrl+D à vide", ["add", "dan"], "\x04", "", []),
    ("Ctrl+C", ["add", "cyr"], "abc\x03", "", []),
    ("changement", ["passwd", "lea"], "nouveau mot de passe\r", None, ["nouveau mot de passe"]),
]
KNOWN = {
    "effacer un accent": "le hub Python plante (UnicodeDecodeError) quand le terminal n'a pas IUTF8",
    "emoji effacé": "le hub Python plante (UnicodeDecodeError) quand le terminal n'a pas IUTF8",
    "flèche gauche": "le hub Python ajoute les caractères de la flèche au mot de passe, le C# l'ignore",
    "Ctrl+D à vide": "le hub Python affiche une trace d'erreur, le C# « saisie abandonnée. »",
    "Ctrl+C": "le hub Python affiche une trace d'erreur, le C# rien",
}


def run(cmd, cwd, args, data, first, second, utf8):
    """Lance la commande dans un pseudo-terminal neuf, tape `first` à la première invite et `second` à la seconde. Rend (code, texte affiché, réglages du terminal rendus)."""
    env = {**os.environ, "HUB_DATA": str(data), "HUB_SRV": str(data.parent / "srv"), "TERM": "xterm", "LANG": "C.UTF-8"}
    pid, fd = pty.fork()
    if pid == 0:
        os.chdir(cwd)
        os.execvpe(cmd[0], cmd + ["user"] + args, env)
    keep = os.open(os.ptsname(fd), os.O_RDWR | os.O_NOCTTY)      # garde le terminal ouvert pour lire son état à la fin
    before = termios.tcgetattr(keep)
    before[0] = before[0] | IUTF8 if utf8 else before[0] & ~IUTF8
    termios.tcsetattr(keep, termios.TCSANOW, before)
    out, sent, code, end = b"", 0, None, time.time() + 8
    while time.time() < end:
        if select.select([fd], [], [], 0.05)[0]:
            try:
                out += os.read(fd, 65536)
            except OSError:             # EIO : plus personne n'a le terminal
                break
        text = out.decode(errors="replace")
        if sent == 0 and "asse : " in text:
            time.sleep(0.3); os.write(fd, first.encode()); sent = 1
        elif sent == 1 and "Encore une fois : " in text:
            time.sleep(0.3); os.write(fd, (first if second is None else second).encode()); sent = 2
        elif code is None:
            done, status = os.waitpid(pid, os.WNOHANG)
            if done:
                code = os.waitstatus_to_exitcode(status); end = time.time() + 0.3
    if code is None:
        os.kill(pid, 9); os.waitpid(pid, 0); code = "attend encore après 8 s"
    after = termios.tcgetattr(keep)
    os.close(keep); os.close(fd)
    return code, out.decode(errors="replace"), before[:4] == after[:4]

def main():
    ap = argparse.ArgumentParser()
    ap.add_argument("--hub", required=True)
    ap.add_argument("--api", required=True)
    args = ap.parse_args()
    hub, api = Path(args.hub).resolve(), Path(args.api).resolve()
    sys.path.insert(0, str(hub))
    from hub import accounts
    sides = {"py": [sys.executable, "-m", "hub"], "cs": ["dotnet", str(api)] if api.suffix == ".dll" else [str(api)]}
    return max(compare(sides, hub, accounts, utf8) for utf8 in (False, True))


def compare(sides, hub, accounts, utf8):
    root = Path(tempfile.mkdtemp(prefix="clavier-"))
    results, bad, gaps = {}, 0, 0
    try:
        for side, cmd in sides.items():
            data = root / side / "data"
            (root / side / "srv").mkdir(parents=True)
            results[side] = []
            for name, command, first, second, candidates in CASES:
                code, text, restored = run(cmd, hub, command, data, first, second, utf8)
                conn = sqlite3.connect(data / "hub.db")
                row = conn.execute("SELECT pass_hash FROM users WHERE name=?", (command[1],)).fetchone()
                conn.close()
                stored = "pas de compte" if row is None else next((c for c in candidates if accounts.verify_password(c, row[0])), "autre chose")
                shown = text.replace("Mot de passe", "").replace("mot de passe", "")
                typed = first.strip("\r\n")[:3]
                results[side].append({"code": code, "enregistré": stored, "terminal rendu": restored, "écho": len(typed) == 3 and typed in shown, "fin": text.strip().splitlines()[-1] if text.strip() else ""})
        for (name, _, _, _, candidates), p, c in zip(CASES, results["py"], results["cs"]):
            wrong = c["écho"] or not c["terminal rendu"] or c["enregistré"] != (candidates[0] if candidates else "pas de compte")
            if p == c and not wrong:
                print(f"pareil    {name}")
                continue
            known = name in KNOWN and not wrong and not (utf8 and "IUTF8" in KNOWN[name])
            gaps, bad = gaps + known, bad + (not known)
            print(f"{'connu    ' if known else 'DIFFÉRENT'} {name}" + (f" : {KNOWN[name]}" if known else f"\n  py {json.dumps(p, ensure_ascii=False)}\n  cs {json.dumps(c, ensure_ascii=False)}"))
        print(f"{'avec' if utf8 else 'sans'} IUTF8 : {len(CASES)} cas, {gaps} différences connues, {bad} écarts")
        return 1 if bad else 0
    finally:
        shutil.rmtree(root, ignore_errors=True)


if __name__ == "__main__":
    sys.exit(main())
