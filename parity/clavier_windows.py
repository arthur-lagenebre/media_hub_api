"""La saisie du mot de passe au clavier, dans une vraie console Windows : `user add` et `user passwd` du hub Python et du C#, chacun lancé dans sa propre console cachée.

    python parity/clavier_windows.py --hub ../media_hub --api "src/bin/Release/net10.0/media-hub-api.exe"

Le banc s'attache à cette console, y tape les touches (WriteConsoleInputW, comme un clavier) et relit l'écran : invites, écho, messages. Le mot de passe enregistré est vérifié dans la base par accounts.verify_password du hub Python.
Les différences connues (KNOWN) sont signalées sans faire échouer le banc ; le C# doit y donner quand même le résultat attendu. Sous Linux : clavier_linux.py.
"""
import argparse, ctypes, json, os, shutil, sqlite3, subprocess, sys, tempfile, time
from ctypes import wintypes as w
from pathlib import Path

if sys.platform != "win32":
    raise SystemExit("clavier_windows.py demande une console Windows ; sous Linux : clavier_linux.py")

k32 = ctypes.WinDLL("kernel32", use_last_error=True)
u32 = ctypes.WinDLL("user32")
u32.VkKeyScanW.argtypes, u32.VkKeyScanW.restype = [w.WCHAR], ctypes.c_short


class KEY_EVENT_RECORD(ctypes.Structure):
    _fields_ = [("bKeyDown", w.BOOL), ("wRepeatCount", w.WORD), ("wVirtualKeyCode", w.WORD), ("wVirtualScanCode", w.WORD), ("UnicodeChar", w.WCHAR), ("dwControlKeyState", w.DWORD)]


class INPUT_RECORD(ctypes.Structure):
    class _U(ctypes.Union):
        _fields_ = [("KeyEvent", KEY_EVENT_RECORD), ("pad", ctypes.c_byte * 16)]
    _fields_ = [("EventType", w.WORD), ("Event", _U)]


class COORD(ctypes.Structure):
    _fields_ = [("X", ctypes.c_short), ("Y", ctypes.c_short)]


class CSBI(ctypes.Structure):
    _fields_ = [("dwSize", COORD), ("dwCursorPosition", COORD), ("wAttributes", w.WORD), ("srWindow", ctypes.c_short * 4), ("dwMaximumWindowSize", COORD)]


GENERIC_RW, SHARE_RW, OPEN_EXISTING = 0xC0000000, 3, 3
VK = {"\r": 0x0D, "\b": 0x08, "LEFT": 0x25, "RIGHT": 0x27, "ESC": 0x1B, "\t": 0x09}
LEFT_CTRL = 0x0008


def key(vk, char="\0", ctrl=False):
    out = []
    for down in (True, False):
        r = INPUT_RECORD()
        r.EventType = 1
        r.Event.KeyEvent = KEY_EVENT_RECORD(down, 1, vk, u32.MapVirtualKeyW(vk, 0), char, LEFT_CTRL if ctrl else 0)
        out.append(r)
    return out


def keys_for(seq):
    """`seq` : une liste de touches ; une chaîne se tape caractère par caractère, ("LEFT",), ("CTRL", "c") sont des touches spéciales."""
    records = []
    for item in seq:
        if isinstance(item, tuple):
            if item[0] == "CTRL":
                records += key(0x41 + ord(item[1]) - ord("a"), chr(ord(item[1]) - 96), ctrl=True)
            else:
                records += key(VK[item[0]], "\x1b" if item[0] == "ESC" else "\0")
        else:
            for c in item:
                vk = VK.get(c) or (u32.VkKeyScanW(c) & 0xFF if u32.VkKeyScanW(c) != -1 else 0)
                records += key(vk, c)
    return records


class Console:
    def __init__(self, pid):
        k32.FreeConsole()
        for _ in range(100):
            if k32.AttachConsole(pid):
                break
            time.sleep(0.05)
        else:
            raise OSError(f"AttachConsole {pid} : {ctypes.get_last_error()}")
        k32.CreateFileW.restype = w.HANDLE
        self.inp = k32.CreateFileW("CONIN$", GENERIC_RW, SHARE_RW, None, OPEN_EXISTING, 0, None)
        self.out = k32.CreateFileW("CONOUT$", GENERIC_RW, SHARE_RW, None, OPEN_EXISTING, 0, None)

    def type(self, seq):
        recs = keys_for(seq)
        arr = (INPUT_RECORD * len(recs))(*recs)
        written = w.DWORD()
        assert k32.WriteConsoleInputW(w.HANDLE(self.inp), arr, len(recs), ctypes.byref(written)), ctypes.get_last_error()

    def ctrl_c(self):
        """Comme le clavier : un signal si la console traite les touches (ENABLE_PROCESSED_INPUT), sinon la touche 0x03 remise au programme."""
        mode = w.DWORD()
        k32.GetConsoleMode(w.HANDLE(self.inp), ctypes.byref(mode))
        if mode.value & 1:
            k32.SetConsoleCtrlHandler(None, True)
            k32.GenerateConsoleCtrlEvent(0, 0)
            return "signal"
        self.type([("CTRL", "c")])
        return "touche"

    def screen(self):
        info = CSBI()
        k32.GetConsoleScreenBufferInfo(w.HANDLE(self.out), ctypes.byref(info))
        width, lines = info.dwSize.X, info.dwCursorPosition.Y + 1
        buf = ctypes.create_unicode_buffer(width * lines)
        got = w.DWORD()
        k32.ReadConsoleOutputCharacterW(w.HANDLE(self.out), buf, width * lines, COORD(0, 0), ctypes.byref(got))
        text = buf.value[:got.value]
        return [text[i:i + width].rstrip() for i in range(0, len(text), width) if text[i:i + width].strip()]

    def wait_for(self, words, seconds=20):
        end = time.time() + seconds
        while time.time() < end:
            shown = "\n".join(self.screen())
            if words in shown:
                return True
            time.sleep(0.1)
        return False

    def close(self):
        k32.CloseHandle(w.HANDLE(self.inp)); k32.CloseHandle(w.HANDLE(self.out))
        k32.FreeConsole()


def run(cmd, cwd, args, data, first, second):
    """Lance la commande dans une console neuve, tape `first` à la première invite et `second` à la seconde (None : rien). Rend (code, écran, durée)."""
    env = {**os.environ, "HUB_DATA": str(data), "HUB_SRV": str(data.parent / "srv"), "PYTHONIOENCODING": "utf-8"}
    env.pop("HUB_PASSWORD", None)
    k32.SetConsoleCtrlHandler(None, False)            # un enfant hérite du « Ctrl+C ignoré » de son parent
    hidden = subprocess.STARTUPINFO(dwFlags=subprocess.STARTF_USESHOWWINDOW, wShowWindow=0)
    p = subprocess.Popen(cmd + args, cwd=cwd, env=env, creationflags=subprocess.CREATE_NEW_CONSOLE, startupinfo=hidden)
    ctrl = None
    con = Console(p.pid)
    try:
        prompts = ["Mot de passe : " if args[1] == "add" else "Nouveau mot de passe : ", "Encore une fois : "]
        ok1 = con.wait_for(prompts[0].strip())
        time.sleep(0.3)                 # l'invite est écrite juste avant que la lecture commence
        if first[-1] == ("CTRL", "c"):
            con.type(first[:-1]); time.sleep(0.5); ctrl = con.ctrl_c()
        else:
            con.type(first)
        ok2 = True
        if second is not None:
            ok2 = con.wait_for(prompts[1].strip())
            time.sleep(0.3)
            con.type(second)
        try:
            code = p.wait(20)
        except subprocess.TimeoutExpired:
            p.kill(); code = "bloqué"
        shown = con.screen()
    finally:
        con.close()
    return {**({"Ctrl+C": ctrl} if ctrl else {}), "code": code, "invites vues": [ok1, ok2], "écran": shown}


def password_ok(accounts, data, name, password):
    conn = sqlite3.connect(f"file:{data / 'hub.db'}?mode=ro", uri=True)
    conn.row_factory = sqlite3.Row
    row = conn.execute("SELECT * FROM users WHERE name=?", (name,)).fetchone()
    conn.close()
    if row is None:
        return "pas de compte"
    return accounts.verify_password(password, row["pass_hash"])


CASES = [
    # nom, commande, première saisie, seconde, mot de passe attendu (None : aucun compte ne doit être créé ou changé)
    ("simple", ["user", "add", "lea"], ["mot de passe secret\r"], ["mot de passe secret\r"], "mot de passe secret"),
    ("accents et retour arrière", ["user", "add", "eve"], ["Étx\bé ça va bien €\r"], ["Été ça va bien €\r"], "Été ça va bien €"),
    ("saisies différentes", ["user", "add", "max"], ["premier essai long\r"], ["second essai long\r"], None),
    ("flèche gauche au milieu", ["user", "add", "noe"], ["abcdefghijkl", ("LEFT",), "mn\r"], ["abcdefghijkl", ("LEFT",), "mn\r"], "abcdefghijklmn"),
    ("Échap et tabulation", ["user", "add", "zoe"], ["motdepasse", ("ESC",), "\tlong\r"], ["motdepasse", ("ESC",), "\tlong\r"], "motdepasse\x1b\tlong"),
    ("Ctrl+U", ["user", "add", "ula"], ["erreur", ("CTRL", "u"), "mot de passe\r"], ["erreur", ("CTRL", "u"), "mot de passe\r"], "erreur\x15mot de passe"),
    ("Ctrl+W", ["user", "add", "wim"], ["mot de passe faux", ("CTRL", "w"), "secret\r"], ["mot de passe faux", ("CTRL", "w"), "secret\r"], "mot de passe faux\x17secret"),
    ("Ctrl+C à la première invite", ["user", "add", "ugo"], ["abc", ("CTRL", "c")], None, None),
    ("changement de mot de passe", ["user", "passwd", "lea"], ["nouveau mot de passe\r"], ["nouveau mot de passe\r"], "nouveau mot de passe"),
]


KNOWN = {
    "flèche gauche au milieu": "le hub Python ajoute les caractères de la flèche au mot de passe, le C# l'ignore",
    "Ctrl+C à la première invite": "le hub Python affiche une trace d'erreur, le C# rien",
}


def main():
    ap = argparse.ArgumentParser()
    ap.add_argument("--hub", required=True)
    ap.add_argument("--api", required=True)
    args = ap.parse_args()
    hub, api = Path(args.hub).resolve(), Path(args.api).resolve()
    sys.path.insert(0, str(hub))
    from hub import accounts
    sides = {"py": ([sys.executable, "-m", "hub"], str(hub)), "cs": ([str(api)], None)}
    root = Path(tempfile.mkdtemp(prefix="clavier-"))
    results, bad, gaps = {}, 0, 0
    try:
        for side, (cmd, cwd) in sides.items():
            data = root / side / "data"
            (root / side / "srv").mkdir(parents=True)
            results[side] = []
            for name, command, first, second, expected in CASES:
                got = run(cmd, cwd, command, data, first, second)
                if expected is not None:
                    got["mot de passe"] = {True: "attendu", False: "autre"}.get(stored := password_ok(accounts, data, command[2], expected), stored)
                else:
                    got["mot de passe"] = "pas de compte" if password_ok(accounts, data, command[2], "x") == "pas de compte" else "compte créé"
                typed = [t.strip("\r\b")[:3] for t in first if isinstance(t, str) and len(t.strip("\r\b")) >= 3]
                got["écho"] = any(t in line for t in typed for line in got["écran"][1:] if not line.startswith(("Traceback", "  File")))
                results[side].append(got)
        for (name, _, _, _, expected), p, c in zip(CASES, results["py"], results["cs"]):
            wrong = c["écho"] or not all(c["invites vues"]) or c["mot de passe"] != ("attendu" if expected is not None else "pas de compte")
            p, c = ({k: v for k, v in got.items() if k != "Ctrl+C"} for got in (p, c))
            if p == c and not wrong:
                print(f"pareil    {name}")
                continue
            known = name in KNOWN and not wrong
            gaps, bad = gaps + known, bad + (not known)
            print(f"{'connu    ' if known else 'DIFFÉRENT'} {name}" + (f" : {KNOWN[name]}" if known else f"\n  py {json.dumps(p, ensure_ascii=False)}\n  cs {json.dumps(c, ensure_ascii=False)}"))
        print(f"{len(CASES)} cas, {gaps} différences connues, {bad} écarts")
        return 1 if bad else 0
    finally:
        time.sleep(1)                   # la console du dernier enfant se ferme
        shutil.rmtree(root, ignore_errors=True)


if __name__ == "__main__":
    sys.stdout.reconfigure(encoding="utf-8")
    sys.exit(main())
