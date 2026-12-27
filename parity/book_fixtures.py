"""Livres d'essai pour comparer le scan des livres : collections, sous-dossiers, numéros tirés des noms, fiches ComicInfo et .opf piégées, archives abîmées."""

import zipfile

CONTAINER = '<?xml version="1.0"?><container version="1.0" xmlns="urn:oasis:names:tc:opendocument:xmlns:container"><rootfiles><rootfile full-path="{}" media-type="application/oebps-package+xml"/></rootfiles></container>'


def _zip(path, files):
    path.parent.mkdir(parents=True, exist_ok=True)
    with zipfile.ZipFile(path, "w") as archive:
        for name, data in files.items():
            archive.writestr(name, data)
    return path


def _cbz(path, info=None, pages=1):
    files = {f"{n:03d}.png": b"\x89PNG\r\n\x1a\n" for n in range(1, pages + 1)}
    if info is not None:
        files["ComicInfo.xml"] = info
    return _zip(path, files)


def _comic(**fields):
    body = "".join(f"<{k}>{v}</{k}>" for k, v in fields.items())
    return f'<?xml version="1.0"?><ComicInfo xmlns:xsi="http://www.w3.org/2001/XMLSchema-instance">{body}</ComicInfo>'


def _epub(path, metadata, opf_path="OEBPS/content.opf", container=None, opf=None):
    package = opf if opf is not None else ('<?xml version="1.0" encoding="utf-8"?><package xmlns="http://www.idpf.org/2007/opf" xmlns:dc="http://purl.org/dc/elements/1.1/" xmlns:opf="http://www.idpf.org/2007/opf" version="2.0">'
                                          f'<metadata>{metadata}</metadata><manifest/><spine/></package>')
    files = {"mimetype": "application/epub+zip", opf_path: package}
    if container is not False:
        files["META-INF/container.xml"] = container if container is not None else CONTAINER.format(opf_path)
    return _zip(path, files)


def build(livres):
    """Ajoute les livres d'essai sous `livres`."""
    _cbz(livres / "Comics" / "_DC" / "Batman" / "Tome 01.cbz", _comic(Series="Batman", Number="1", Count="4", Writer="Bob Kane, Bill Finger", Penciller="Bob Kane", Publisher="DC", Genre="Super-héros, Action", Year="1940", Summary="  Gotham.  "))
    _cbz(livres / "Comics" / "_DC" / "Batman" / "Tome 03.cbz", _comic(Series="Batman", Number="3", Count="4", Writer="Bob Kane", Publisher="DC", Year="1941", Month="13"))
    _cbz(livres / "Comics" / "_DC" / "Superman" / "Superman 1.cbz", _comic(Series="Superman", Number="1", Year="1938"))
    _cbz(livres / "Comics" / "_ Marvel _" / "Spider-Man" / "n°7.cbz", _comic(Series="Spider-Man", Number="7"))
    _cbz(livres / "Comics" / "Spawn" / "Vol. 2.cbz", None)
    _cbz(livres / "Comics" / "Spawn" / "vol 10.cbz", _comic(Number="HS", Year="abc", Count="0"))
    _cbz(livres / "Comics" / "Seul.cbz", _comic(Title="Un fichier seul", Number="1"))

    sambre = livres / "BD" / "Sambre"
    _cbz(sambre / "Sambre" / "Tome 01.cbz", _comic(Series="Sambre", Number="1", Count="3"))
    _cbz(sambre / "Sambre" / "Tome 02.cbz", _comic(Series="Sambre", Number="2", Count="3"))
    _cbz(sambre / "La Guerre des Sambre" / "2 - Troisième génération" / "Tome 05.cbz", _comic(Series="La Guerre des Sambre", Number="5", Count="6"))
    _cbz(sambre / "La Guerre des Sambre" / "1 - Hugo" / "Tome 01.cbz", _comic(Series="La Guerre des Sambre", Number="1,0", Count="6"))
    _cbz(sambre / "Tome 0,5.cbz", None)
    _cbz(sambre / "HS.cbz", _comic(Number="0.5", Pages='<Page Image="2" Type="Story"/>'))

    tintin = livres / "BD" / "Tintin"
    _cbz(tintin / "Tome 001 (1975-01).cbz", None)
    _cbz(tintin / "28.La rue maudite.cbz", None)
    _cbz(tintin / "21st Century Boys.cbz", None)
    _cbz(tintin / "Tome 2.0.cbz", None)
    _cbz(tintin / "Tome 10.cbz", "<ComicInfo><Pages><Page Image='1' Type='FrontCover'/><Page Image='٣' Type='FrontCover'/></Pages><Title>Dix</Title><Title>Dix bis</Title><Count>12</Count><PageCount>٤٢</PageCount><Year> 1960 </Year></ComicInfo>")
    _cbz(tintin / "Tome 11.cbz", "<ComicInfo><Title>pas fini")
    _cbz(tintin / "Tome 12.cbz", "<Autre><Title>Pas un ComicInfo</Title></Autre>")
    _cbz(tintin / "Tome 13.cbz", '<x:ComicInfo xmlns:x="urn:x"><x:Title>Espace de noms</x:Title><Number> 13 </Number><Day>07</Day></x:ComicInfo>')
    _cbz(tintin / "Tome 14.cbz", "<ComicInfo><Title><![CDATA[Le <secret>]]></Title><Genre>Aventure,  , Mystère</Genre><Summary>Ligne 1\r\nLigne 2</Summary></ComicInfo>")
    _zip(tintin / "Tome 15.cbz", {"Sous/COMICINFO.XML": _comic(Title="Casse"), "comicinfo.xml": _comic(Title="Second")})
    (tintin / "Tome 16.cbz").write_bytes(b"pas un zip")
    (tintin / "Tome 17.cbz").write_bytes(b"")
    (tintin / "Tome 18.cbr").write_bytes(b"Rar!")
    (tintin / "Tome 19.pdf").write_bytes(b"%PDF")

    romans = livres / "Romans" / "Hugo"
    _epub(romans / "Les Misérables.epub", '<dc:title> Les Misérables </dc:title><dc:creator opf:role="aut">Victor Hugo</dc:creator><dc:creator opf:role="trl">Un Traducteur</dc:creator><dc:creator>  </dc:creator><dc:creator>Coauteur</dc:creator>'
          '<dc:publisher>Lacroix</dc:publisher><dc:language>fr</dc:language><dc:subject>Roman</dc:subject><dc:subject>Classique</dc:subject><dc:date>1862-04-03T00:00:00</dc:date>'
          '<dc:description>&lt;p&gt;Un &amp;eacute;t&amp;eacute; &amp;amp; &amp;notit; &amp;#128; &amp;#x110000; &amp;#0; &amp;#xD800; &amp;#1; &amp;inconnu; &amp;amp&lt;/p&gt;&lt;div&gt;Deux   espaces&lt;BR/&gt;fin&lt;/div&gt;\n\n  </dc:description>'
          '<meta name="calibre:series" content=" Les Misérables "/><meta name="calibre:series_index" content="2.0"/>')
    _epub(romans / "Notre-Dame.epub", '<dc:title>Notre-Dame de Paris</dc:title><dc:date>0101-01-01</dc:date><dc:creator>Victor Hugo</dc:creator><opf:meta name="calibre:series" content="  "/>')
    _epub(romans / "Odes.epub", '<dc:title>Odes</dc:title><dc:date>1822-13-40</dc:date><meta name="calibre:series" content="Poésie"/><meta name="calibre:series_index" content="1.5"/>', opf_path="content.opf")
    _epub(romans / "Sans metadata.epub", None, opf='<package xmlns="http://www.idpf.org/2007/opf"><manifest/></package>')
    _epub(romans / "Metadata sans espace.epub", None, opf='<package><metadata><title>Rien</title><meta name="calibre:series" content="Nue"/></metadata></package>')
    _epub(romans / "Sans container.epub", "<dc:title>X</dc:title>", container=False)
    _epub(romans / "Container vide.epub", "<dc:title>X</dc:title>", container='<container xmlns="urn:oasis:names:tc:opendocument:xmlns:container"><rootfiles/></container>')
    _epub(romans / "Opf absent.epub", "<dc:title>X</dc:title>", container=CONTAINER.format("ailleurs.opf"))

    (livres / "Manuels").mkdir(parents=True, exist_ok=True)
    _epub(livres / "Manuels" / "Un guide.epub", "<dc:title>Un guide</dc:title><dc:date>2020</dc:date>")
    _epub(livres / "Zines" / "Fanzine" / "No 3.epub", "<dc:title>Fanzine 3</dc:title>")
    _cbz(livres / "Autres" / "_Pas une collection" / "a.cbz", None)
    _epub(livres / "Posé à la racine.epub", "<dc:title>Racine</dc:title>")
    (livres / "Livre.mobi").write_bytes(b"BOOKMOBI")
    for skipped in ("__En cours", "#recycle", "@eaDir", ".cache"):
        _cbz(livres / skipped / "x.cbz", None)
        _cbz(livres / "Manga" / skipped / "y.cbz", None)
    _cbz(livres / "Manga" / "Naruto" / ".cache" / "z.cbz", None)
