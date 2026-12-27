"""Albums d'essai pour comparer le scan de musique : plusieurs disques, MP3 en ID3v2.3 et v2.4, fichiers abîmés, albums manquants, noms de dossiers qui parlent à défaut de tags."""

import subprocess
from pathlib import Path

PNG = bytes.fromhex("89504e470d0a1a0a0000000d4948445200000001000000010806000000")


def _audio(path, codec, seconds=1, frequency=440, tags=None, extra=()):
    path.parent.mkdir(parents=True, exist_ok=True)
    cmd = ["ffmpeg", "-v", "error", "-y", "-f", "lavfi", "-i", f"sine=frequency={frequency}:duration={seconds}", "-map_metadata", "-1"]
    for key, value in (tags or {}).items():
        cmd += ["-metadata", f"{key}={value}"]
    cmd += ["-c:a", codec, *extra, str(path)]
    subprocess.run(cmd, check=True)
    return path


def build(musique, add_tags):
    """Ajoute les albums d'essai sous `musique` ; `add_tags` est celui des fixtures du hub (l'écrivain de media_library)."""
    double = musique / "Artiste B" / "2005 - Double"
    for disc in (1, 2):
        for n in (1, 2):
            path = _audio(double / f"CD{disc}" / f"{n:02d} - Piste {disc}-{n}.flac", "flac", frequency=300 + disc * 40 + n, tags={"title": f"Piste {disc}-{n}", "album": "Double", "artist": "Artiste B", "albumartist": "Artiste B & C", "track": f"{n}/3", "disc": f"{disc}/3", "date": "2005-03-01"})
            add_tags(path, ("ARTISTS", "Artiste B"), ("ARTISTS", "Artiste C"), ("ALBUMARTISTS", "Artiste B"), ("ALBUMARTISTS", "Artiste C"), ("MUSICBRAINZ_ARTISTID", "AAAAAAAA-1111-2222-3333-444444444444"),
                     ("MUSICBRAINZ_ALBUMARTISTID", "aaaaaaaa-1111-2222-3333-444444444444"), ("MUSICBRAINZ_ALBUMARTISTID", "bbbbbbbb-1111-2222-3333-444444444444"), ("RELEASETYPE", "Album"), ("RELEASETYPE", " Live "),
                     ("DISCSUBTITLE", "Bonus" if disc == 2 else "CD 1"), ("GENRE", "Rock; Pop"), ("LABEL", "[no label]"), ("CATALOGNUMBER", "CAT-01"), ("ORIGINALYEAR", "1999"))
    (double / "Cover.JPG").write_bytes(PNG)
    (double / "folder.png").write_bytes(PNG)

    mp3 = musique / "Artiste B" / "2010 - En MP3"
    _audio(mp3 / "01 - Trois.mp3", "libmp3lame", seconds=2, tags={"title": "Trois", "album": "En MP3", "artist": "Artiste B", "track": "1/2", "genre": "(17)Rock", "TXXX_MusicBrainz Album Id": "x", "MusicBrainz Album Id": "22222222-3333-4444-5555-666666666666"}, extra=["-id3v2_version", "3"])
    _audio(mp3 / "02 - Quatre.mp3", "libmp3lame", seconds=1, tags={"title": "Quatre", "album": "En MP3", "artist": "Artiste B", "track": "2", "date": "2010"}, extra=["-id3v2_version", "4", "-write_xing", "0"])
    _audio(mp3 / "03 - Cinq.mp3", "libmp3lame", seconds=1, tags={}, extra=["-id3v2_version", "0", "-write_id3v1", "1"])
    _audio(mp3 / "06 - Variable.mp3", "libmp3lame", seconds=3, tags={"title": "VBR"}, extra=["-q:a", "6"])
    forged(musique / "Artiste B" / "2015 - Forge", mp3 / "03 - Cinq.mp3")
    (mp3 / "04 - Faux.mp3").write_bytes(b"pas du son" * 20)
    (mp3 / "05 - ID3.mp3").write_bytes(b"ID3\x05\x00\x00\x00\x00\x00\x00")

    broken = musique / "Artiste B" / "2012 - Abime"
    (broken / "01 - Texte.flac").parent.mkdir(parents=True, exist_ok=True)
    (broken / "01 - Texte.flac").write_bytes(b"hello world")
    (broken / "02 - Etiquette.flac").write_bytes(b"ID3\x03\x00\x00\x00\x00\x00\x00fLaC")
    good = _audio(broken / "03 - Tronque.flac", "flac", tags={"title": "Tronqué"})
    data = good.read_bytes()
    (broken / "03 - Tronque.flac").write_bytes(data[:60])
    (broken / "04 - Vide.flac").write_bytes(b"")
    _audio(broken / "05 - Sain.flac", "flac", tags={"title": "Sain", "album": "Abîmé", "artist": "Artiste B", "tracknumber": "5", "tracktotal": "6"})

    _audio(musique / "Inconnu - Sans Tags (1999) FLAC 24bit [mbid-33333333-4444-5555-6666-777777777777]" / "03 Morceau.flac", "flac")
    _audio(musique / "Artiste B" / "1998 - Paire" / "Paire - 01-02 Nom.flac", "flac")
    _audio(musique / "Artiste B" / "1998 - Paire" / "Paire - 01-03 Autre.flac", "flac")
    _audio(musique / "Seul a la racine.flac", "flac", tags={"title": "Racine", "artist": "Quelqu'un"})
    _audio(musique / "Autre" / "Ogg" / "x.ogg", "libvorbis") if False else (musique / "Autre" / "Ogg").mkdir(parents=True, exist_ok=True)
    (musique / "Autre" / "Ogg" / "x.ogg").write_bytes(b"OggS")
    _audio(musique / "__Data__" / "cache.flac", "flac")
    _audio(musique / "#recycle" / "jete.flac", "flac")

    numbered = musique / "Compilations" / "2003 - Melange"
    for disc, name in ((1, "1 - Premier"), (2, "2 - Second")):
        _audio(numbered / name / f"0{disc} - Titre.flac", "flac", tags={"title": f"Titre {disc}", "album": "Mélange", "artist": f"Interprète {disc}", "albumartist": "Various Artists"})
    _audio(musique / "Compilations" / "2004 - Autre" / "01.flac", "flac", tags={"album": "Autre", "albumartist": "Various Artists"})
    _audio(musique / "Compilations" / "Artiste B - Invite (2006)" / "01.flac", "flac", tags={"album": "Invité", "albumartist": "Artiste B"})

    artist = musique / "Daft Punk"
    (artist / "1997 - Homework.jpg").write_bytes(PNG)
    (artist / "1997 - Homework.png").write_bytes(PNG)
    (artist / "2013 - Random Access Memories").write_bytes(b"")
    (artist / "2001 - Discovery.txt").write_bytes(b"")
    (artist / "2005 - Human After All.txt").write_bytes(b"")
    (artist / "notes.nfo").write_bytes(b"")
    (musique / "Artiste B" / "2005 - Double.webp").write_bytes(PNG)
    (musique / "Artiste B" / "2020 - Futur.gif").write_bytes(PNG)
    (musique / "Compilations" / "2099 - Plus tard").write_bytes(b"")


# --- Étiquettes ID3 forgées octet par octet : ce que ffmpeg n'écrit pas ------------------------
def _syncsafe(n):
    return bytes((n >> s) & 0x7F for s in (21, 14, 7, 0))


def _text(encoding, *values):
    codec = {0: "latin-1", 1: "utf-16", 2: "utf-16-be", 3: "utf-8"}[encoding]
    stop = b"\x00\x00" if encoding in (1, 2) else b"\x00"
    return bytes([encoding]) + stop.join(v.encode(codec) for v in values)


def _f22(ident, body):
    return ident.encode() + len(body).to_bytes(3, "big") + body


def _f23(ident, body, flags=b"\x00\x00"):
    return ident.encode() + len(body).to_bytes(4, "big") + flags + body


def _f24(ident, body, flags=b"\x00\x00"):
    return ident.encode() + _syncsafe(len(body)) + flags + body


def _tag(version, frames, flags=0, padding=16):
    body = b"".join(frames) + bytes(padding)
    if flags & 0x80 and version in (2, 3):
        body = body.replace(b"\xff", b"\xff\x00")
    return b"ID3" + bytes([version, 0, flags]) + _syncsafe(len(body)) + body


def _unsync(data):
    return data.replace(b"\xff", b"\xff\x00")


def forged(folder, audio):
    """Des .mp3 dont l'étiquette est écrite à la main devant les trames audio de `audio` (un .mp3 sans ID3v2)."""
    import zlib
    sound = audio.read_bytes()
    picture = b"\x00image/png\x00\x03desc\x00" + PNG
    files = {
        "01 - V22.mp3": _tag(2, [_f22("TT2", _text(0, "Vieux titre")), _f22("TP1", _text(1, "Ancien", "Second")), _f22("TAL", _text(0, "Forgé")), _f22("TRK", _text(0, " 4 / 9 ")), _f22("TYE", _text(0, "1995")),
                                 _f22("TDA", _text(0, "0503")), _f22("TCO", _text(0, "(13)Pop")), _f22("PIC", b"\x00JPG\x03\x00" + PNG), _f22("ZZZ", b"rien"), _f22("COM", b"\x00fraabc\x00note"), _f22("TPA", _text(0, "1/2"))]),
        "02 - V23.mp3": _tag(3, [b"\x00\x00\x00\x06\x00\x00\x00\x00\x00\x00", _f23("TIT2", _text(1, "Désynchroniséÿ")), _f23("TPE1", _text(0, "Artiste B")), _f23("TALB", _text(0, "Forgé")), _f23("TYER", _text(0, "2001")), _f23("TDAT", _text(0, "1503")), _f23("TORY", _text(0, "1990")),
                                 _f23("TXXX", _text(0, "MusicBrainz Album Type", "album")), _f23("TXXX", _text(1, "MusicBrainz Album Id", "44444444-5555-6666-7777-888888888888")), _f23("UFID", b"http://musicbrainz.org\x00abc-\xff"),
                                 _f23("TCON", len(_text(3, "Électro")).to_bytes(4, "big") + zlib.compress(_text(3, "Électro")), b"\x00\x80"), _f23("TPUB", b"\x01" + _text(0, "Secret"), b"\x00\x40"), _f23("TCOM", b"\x00x" * 3, b"\x00\x80"),
                                 _f23("APIC", picture), _f23("RVAD", b"\x00"), _f23("IPLS", _text(0, "role", "nom"))], flags=0xC0),
        "03 - V24.mp3": _tag(4, [_f24("TIT2", b"\x07" + _unsync(_text(3, "Ligneÿÿdeux")), b"\x00\x43"), _f24("TDRC", _text(3, "2008-05-06")), _f24("TPOS", _text(3, "2/2")), _f24("TRCK", _text(3, "/7")), _f24("TCON", _text(3, "Jazz", "Blues", "")),
                                 _f24("TXXX", _text(3, "CATALOGNUMBER", "CAT-9")), _f24("TXXX", _text(3, "replaygain_track_gain", "-3 dB")), _f24("TPE2", _text(2, "Groupe")), _f24("TSST", _text(3, "Face B")), _f24("TYER", _text(0, "1970")),
                                 _f24("APIC", b"\x00\x00")], flags=0x10) + b"3DI" + bytes(7),
        "04 - Trame invalide.mp3": _tag(3, [_f23("TIT2", _text(0, "ok")), b"ab\x01c" + bytes(6) + b"xx"]),
        "05 - Deborde.mp3": _tag(4, [b"TIT2" + _syncsafe(400) + b"\x00\x00" + b"\x00court"]),
        "06 - Tronque.mp3": b"ID3\x04\x00\x00\x00\x00\x10\x00" + b"TIT2",
        "07 - V22 compresse.mp3": b"ID3\x02\x00\x40" + _syncsafe(10) + bytes(10),
        "08 - Sans son.mp3": _tag(3, [_f23("TIT2", _text(0, "Silence"))]),
    }
    folder.mkdir(parents=True, exist_ok=True)
    for name, tag in files.items():
        (folder / name).write_bytes(tag + (b"" if "Sans son" in name else sound))
