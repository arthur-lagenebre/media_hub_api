"""Écrit les badges du README : le nombre de tests, lu dans la sortie de `dotnet test`, et les versions, lues dans HubInfo.cs.

    python .github/scripts/badges.py <sortie de dotnet test> <dossier>

Le dépôt est privé : un service comme shields.io ne peut pas le lire, les images sont donc faites ici.
"""
import re
import sys
from pathlib import Path

GREEN, ORANGE, BLUE = "#2f7d32", "#b35900", "#0b66a8"


def width(text):
    """Largeur approchée en Verdana 11 ; textLength y ajuste ensuite le texte."""
    return round(sum(3.6 if c in "il.,:|' " else 5 if c in "trs" else 7 if c.isdigit() or c.isupper() else 6.6 for c in text))


def badge(label, value, color):
    a, b = width(label) + 12, width(value) + 12
    texts = "".join(f'<text x="{x}" y="14" textLength="{w}">{t}</text>' for x, w, t in ((6, a - 12, label), (a + 6, b - 12, value)))
    return (f'<svg xmlns="http://www.w3.org/2000/svg" width="{a + b}" height="20" role="img" aria-label="{label} : {value}"><title>{label} : {value}</title>'
            f'<clipPath id="r"><rect width="{a + b}" height="20" rx="3"/></clipPath><g clip-path="url(#r)"><rect width="{a}" height="20" fill="#444"/><rect x="{a}" width="{b}" height="20" fill="{color}"/></g>'
            f'<g fill="#fff" font-family="Verdana,DejaVu Sans,sans-serif" font-size="11">{texts}</g></svg>\n')


def only(pattern, text, what):
    found = re.findall(pattern, text, re.M)
    if len(found) != 1:
        sys.exit(f"{what} : {len(found)} trouvé(s) au lieu d'un")
    return found[0]


def tests_badge(output):
    output = re.sub(r"\x1b\[[\d;]*m", "", output)          # sur GitHub, dotnet test écrit en couleur
    passed, failed, skipped = (int(only(rf"^\s*{name}: (\d+)\s*$", output, name)) for name in ("succeeded", "failed", "skipped"))
    if failed or not passed:
        sys.exit(f"{passed} réussis, {failed} en échec : pas de badge")
    text = f"{passed:,}".replace(",", " ") + " réussis" + (f", {skipped} sauté{'s' if skipped > 1 else ''}" if skipped else "")
    return badge("tests", text, ORANGE if skipped else GREEN)


def main(output, target):
    info = Path("src/HubInfo.cs").read_text(encoding="utf-8")
    badges = {
        "tests.svg": tests_badge(Path(output).read_text(encoding="utf-8-sig")),
        "api.svg": badge("API", "v" + only(r"ApiVersion = (\d+);", info, "ApiVersion"), BLUE),
        "version.svg": badge("version", only(r' Version = "([^"]+)";', info, "Version"), BLUE),
    }
    Path(target).mkdir(parents=True, exist_ok=True)
    for name, svg in badges.items():
        (Path(target) / name).write_text(svg, encoding="utf-8", newline="\n")


if __name__ == "__main__":
    main(*sys.argv[1:])
