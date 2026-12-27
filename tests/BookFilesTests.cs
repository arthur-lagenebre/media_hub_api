using System.IO.Compression;
using System.Text;
using System.Text.Json.Nodes;
using MediaHub.Books;

namespace MediaHub.Tests;

/// <summary>Lire de petits .cbz et .epub écrits pour l'essai : pages, chapitres, sommaire, couverture, fichiers servis.</summary>
public sealed class BookFilesTests : IDisposable
{
    private const string ContainerXml = "<container xmlns='urn:oasis:names:tc:opendocument:xmlns:container'><rootfiles><rootfile full-path='OEBPS/livre.opf'/></rootfiles></container>";
    private const string NoOpf = "epub sans .opf lisible : ";
    private const string TwoChapters = "<item id='a' href='a.xhtml'/><item id='b' href='b.xhtml'/>";
    private const string TwoReferences = "<itemref idref='a'/><itemref idref='b'/>";
    private const string NavItem = "<item id='nav' href='nav.xhtml' properties='nav'/>";
    private const string NcxItem = "<item id='ncx' href='toc.ncx' media-type='application/x-dtbncx+xml'/>";

    private readonly string _path = Path.Combine(Path.GetTempPath(), $"media-hub-livre-{Guid.NewGuid():N}.zip");

    public void Dispose() => File.Delete(_path);

    // ---- archive

    [Fact]
    public void AnArchiveThatCannotBeOpenedSaysWhy()
    {
        Assert.Equal($"archive illisible : [Errno 2] No such file or directory: '{_path}'", Assert.Throws<BookError>(() => BookFiles.Open(_path)).Message);
        string lost = Path.Combine(_path, "a.cbz");
        Assert.Equal($"archive illisible : [Errno 2] No such file or directory: '{lost}'", Assert.Throws<BookError>(() => BookFiles.Open(lost)).Message);

        File.WriteAllText(_path, "pas une archive");
        Assert.Equal("archive illisible : File is not a zip file", Assert.Throws<BookError>(() => BookFiles.Open(_path)).Message);

        using FileStream held = new(_path, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
        Assert.StartsWith("archive illisible : ", Assert.Throws<BookError>(() => BookFiles.Open(_path)).Message);
    }

    /// <summary>.NET ne lit l'index qu'au premier accès : sans cela, l'erreur échappait à qui ouvre le livre.</summary>
    [Fact]
    public void AnArchiveWithADamagedIndexIsRefusedWhenItIsOpened()
    {
        Zip(("a.jpg", "x"), ("b.jpg", "x"));
        DamageIndex(_path);

        Assert.Equal("archive illisible : File is not a zip file", Assert.Throws<BookError>(() => BookFiles.Open(_path)).Message);
    }

    [Fact]
    public void TheLastOfTwoFilesOfTheSameNameIsRead()
    {
        Zip(("a.css", "premier"), ("a.css", "dernier"));

        Assert.Equal("dernier", Encoding.UTF8.GetString(BookFiles.EpubMember(_path, "a.css").Data));
    }

    [Fact]
    public void AnOldNameIsReadAsDosWroteIt()
    {
        Zip(("ete.jpg", "x"));
        byte[] raw = File.ReadAllBytes(_path);

        for (int at = 0; at < raw.Length - 3; at++)
            if (raw.AsSpan(at, 3).SequenceEqual("ete"u8))
                raw[at] = raw[at + 2] = 0x82;

        File.WriteAllBytes(_path, raw);
        using ZipArchive archive = BookFiles.Open(_path);

        Assert.Equal("été.jpg", Assert.Single(archive.Entries).FullName);
    }

    [Theory]
    [InlineData(0, 0)]
    [InlineData(1, 1)]
    [InlineData(100_000, 100_000)]
    [InlineData(200_000, 200_000)]
    [InlineData(int.MaxValue, 200_000)]
    public void AnEntryIsReadUpToItsLimit(int limit, int expected)
    {
        string text = string.Concat(Enumerable.Range(0, 200_000).Select(x => (char)('a' + x % 26)));
        Zip(("long.txt", text));
        using ZipArchive archive = BookFiles.Open(_path);

        Assert.Equal(text[..expected], Encoding.ASCII.GetString(BookFiles.Read(archive.Entries[0], "essai", limit)));
    }

    [Fact]
    public void ADamagedEntrySaysWhatWasRead()
    {
        Zip(("page.jpg", string.Join(',', Enumerable.Range(0, 5000))));
        byte[] raw = File.ReadAllBytes(_path);
        raw.AsSpan(100, 40).Fill(0xFF);
        File.WriteAllBytes(_path, raw);
        using ZipArchive archive = BookFiles.Open(_path);

        Assert.StartsWith("page illisible : ", Assert.Throws<BookError>(() => BookFiles.Read(archive.Entries[0], "page")).Message);
    }

    [Fact]
    public void PagesAreSortedAsAReaderCounts()
    {
        Zip([.. new[] { "p2b.jpg", "10.jpg", "p2.jpg", "9.jpg", "p10a.jpg", "p.jpg", "p2a10.jpg", "P2A9.JPEG", "p99999999999999999999.gif", "p100000000000000000000.bmp", "x/.cache.jpg", "x/a.webp", "x/a.txt", "x/jpg" }.Select(x => (x, ""))]);
        using ZipArchive archive = BookFiles.Open(_path);

        Assert.Equal("9.jpg 10.jpg p2.jpg P2A9.JPEG p2a10.jpg p2b.jpg p10a.jpg p99999999999999999999.gif p100000000000000000000.bmp p.jpg x/a.webp", string.Join(' ', BookFiles.Pages(archive).Select(x => x.FullName)));
    }

    /// <summary>« P1 » et « p01 » ont la même place : ils gardent l'ordre de l'archive.</summary>
    [Fact]
    public void PagesOfTheSameNumberKeepTheOrderOfTheArchive()
    {
        Zip(("p2.jpg", ""), ("P1.jpg", ""), ("p01.jpg", ""), ("p1.jpg", ""));
        using ZipArchive archive = BookFiles.Open(_path);

        Assert.Equal("P1.jpg p01.jpg p1.jpg p2.jpg", string.Join(' ', BookFiles.Pages(archive).Select(x => x.FullName)));
    }

    [Theory]
    [InlineData("YesAndRightToLeft", "BD", true)]
    [InlineData(" yesandrighttoleft ", "", true)]
    [InlineData("Yes", "Manga", false)]
    [InlineData("No", "Manga", false)]
    [InlineData("Unknown", "Manga", true)]
    [InlineData("", "Manga", true)]
    [InlineData("", "BD", false)]
    [InlineData("Unknown", "BD", false)]
    public void TheSheetDecidesTheReadingDirectionBeforeTheSection(string manga, string section, bool expected) => Assert.Equal(expected, BookFiles.ReadsRightToLeft(manga, section));

    // ---- chemins

    [Theory]
    [InlineData("//a", "//a")]
    [InlineData("///a", "/a")]
    [InlineData("/", "/")]
    [InlineData("/../a", "/a")]
    [InlineData("../../a", "../../a")]
    [InlineData("a/../../../b", "../../b")]
    [InlineData("./a//b/.", "a/b")]
    [InlineData("a/..", ".")]
    public void PathsAreNormalizedLikePosix(string path, string expected) => Assert.Equal(expected, BookFiles.NormPath(path));

    [Theory]
    [InlineData("a/b/c", "a/b")]
    [InlineData("a", "")]
    [InlineData("", "")]
    [InlineData("/a", "/")]
    [InlineData("//a", "//")]
    [InlineData("a//b", "a")]
    [InlineData("a/", "a")]
    public void TheFolderOfAPathIsWhatPrecedesItsLastSlash(string path, string expected) => Assert.Equal(expected, BookFiles.DirName(path));

    [Theory]
    [InlineData("", "a", "a")]
    [InlineData("x", "a", "x/a")]
    [InlineData("x/", "a", "x/a")]
    [InlineData("x", "/a", "/a")]
    public void AFolderAndANameAreJoined(string folder, string name, string expected) => Assert.Equal(expected, BookFiles.Join(folder, name));

    [Theory]
    [InlineData("%41", "A")]
    [InlineData("%4", "%4")]
    [InlineData("%", "%")]
    [InlineData("%4G", "%4G")]
    [InlineData("%G4", "%G4")]
    [InlineData("a+b%2Bc", "a+b+c")]
    [InlineData("%C3xy%A9z", "\ufffdxy\ufffdz")]
    [InlineData("é%C3%A9%2541", "éé%41")]
    public void OnlyCompleteSequencesAreUnquoted(string text, string expected) => Assert.Equal(expected, BookFiles.Unquote(text));

    [Fact]
    public void AMemberIsFoundFromTheFolderOfItsLink() => Assert.Equal("OEBPS/été 1.xhtml", BookFiles.MemberPath("OEBPS/texte", "../%C3%A9t%C3%A9%201.xhtml"));

    [Theory]
    [InlineData("<a><b/></a>", true)]
    [InlineData("<a><b></a>", false)]
    [InlineData("", false)]
    public void WellFormedXmlIsRecognized(string text, bool expected) => Assert.Equal(expected, BookFiles.IsValidXml(Encoding.UTF8.GetBytes(text)));

    // ---- .opf

    [Fact]
    public void AnEpubWithoutAReadableOpfSaysWhy()
    {
        Zip(("a.txt", ""));
        Assert.Equal(NoOpf + "container.xml illisible : \"There is no item named 'META-INF/container.xml' in the archive\"", Failure());

        Zip(("META-INF/container.xml", ContainerXml));
        Assert.Equal(NoOpf + ".opf illisible : \"There is no item named 'OEBPS/livre.opf' in the archive\"", Failure());

        foreach (string container in new[] { "<container/>", ContainerXml.Replace("urn:", "autre:"), ContainerXml.Replace("full-path", "chemin"), "<rootfile xmlns='urn:oasis:names:tc:opendocument:xmlns:container' full-path='OEBPS/livre.opf'/>" })
        {
            Zip(("META-INF/container.xml", container), ("OEBPS/livre.opf", "<package/>"));
            Assert.Equal(NoOpf + "'NoneType' object has no attribute 'get'", Failure());
        }

        Zip(("META-INF/container.xml", "<container"), ("OEBPS/livre.opf", "<package/>"));
        Assert.StartsWith(NoOpf, Failure());

        Zip(("META-INF/container.xml", ContainerXml), ("OEBPS/livre.opf", "<package>"));
        Assert.StartsWith(NoOpf, Failure());

        string Failure() => Assert.Throws<BookError>(() => BookFiles.Epub(_path)).Message;
    }

    // ---- chapitres

    [Fact]
    public void ChaptersFollowTheSpine()
    {
        Epub("<item id='un' href='texte/1.xhtml'/><item id='deux' href='../2%20bis.xhtml'/><item id='vide' href=''/><item id='sans'/><item id='c' href='c'/><item id='hors' href='hors.xhtml'/>",
            "<itemref idref='deux'/><itemref idref='un' linear='yes'/><itemref idref='hors' linear='no'/><itemref idref='vide'/><itemref idref='sans'/><itemref idref='inconnu'/><itemref/><itemref idref='c'/>");
        EpubBook book = BookFiles.Epub(_path);

        Assert.Equal(["2 bis.xhtml", "OEBPS/texte/1.xhtml", "OEBPS/c"], book.Spine);
        Assert.Equal("OEBPS", book.Root);
        Assert.Empty(book.Toc);
    }

    [Fact]
    public void AnItemWithoutANameGoesWithAReferenceWithoutAName()
    {
        Epub("<item href='a.xhtml'/>", "<itemref/>");

        Assert.Equal(["OEBPS/a.xhtml"], BookFiles.Epub(_path).Spine);
    }

    [Fact]
    public void AnOpfWithoutManifestNorSpineIsAnEmptyBook()
    {
        Zip(("META-INF/container.xml", ContainerXml), ("OEBPS/livre.opf", "<package/>"));

        Assert.Empty(BookFiles.Epub(_path).Spine);
        Assert.Empty(BookFiles.Epub(_path).Toc);
        Assert.Null(BookFiles.EpubCover(_path));
    }

    // ---- sommaire

    [Fact]
    public void TheNavGivesTitlesChaptersAnchorsAndLevels()
    {
        Assert.Equal("0 Un > 0 | 1 Un un > 0 # été | 2 Fond > 1 | 1 Un deux > 1 | 0 Deux > 1",
            NavToc("<ol><li><a href='a.xhtml'> Un\n </a><ol><li><a href='a.xhtml#%C3%A9t%C3%A9'>Un <b>un</b></a><ol><li><a href='b.xhtml'>Fond</a></li></ol></li><li><a href='b.xhtml'>Un deux</a></li></ol></li><li><a href='b.xhtml'>Deux</a></li></ol>"));
    }

    [Fact]
    public void ChildrenOfADroppedEntryMoveUp()
    {
        Assert.Equal("0 Un > 0 | 0 Deux > 1 | 1 Trois > 0",
            NavToc("<ol><li><span>Partie</span><ol><li><a href='a.xhtml'>Un</a></li><li><a href='b.xhtml'>Deux</a><ol><li><a href='a.xhtml'> </a><ol><li><a href='a.xhtml'>Trois</a></li></ol></li></ol></li></ol></li></ol>"));
    }

    [Theory]
    [InlineData("http://exemple.test/a.xhtml")]
    [InlineData("MAILTO:a@exemple.test")]
    [InlineData("//exemple.test/a.xhtml")]
    [InlineData("absent.xhtml")]
    [InlineData("/a.xhtml")]
    [InlineData("a.xhtml%23x")]
    [InlineData("")]
    public void ALinkThatLeadsNowhereIsDropped(string href) => Assert.Equal("0 Bon > 0", NavToc($"<ol><li><a href='{href}'>Perdu</a></li><li><a>Sans lien</a></li><li><a href='a.xhtml'>Bon</a></li></ol>"));

    [Fact]
    public void ALinkIsReadFromTheFolderOfTheToc()
    {
        Epub("<item id='a' href='a%231.xhtml'/><item id='nav' href='nav/toc.xhtml' properties='scripted nav'/>", "<itemref idref='a'/><itemref idref='nav'/><itemref idref='a'/>",
            ("OEBPS/nav/toc.xhtml", Nav("<ol><li><a href='../a%231.xhtml#x#y'>A</a></li><li><a href='#ici'>Ici</a></li><li><a href='toc.xhtml'>Moi</a></li></ol>")));

        Assert.Equal("0 A > 0 # x#y | 0 Ici > 1 # ici | 0 Moi > 1", Toc());
    }

    [Fact]
    public void AChapterMayHaveAOneLetterName()
    {
        Epub("<item id='a' href='a'/>" + NavItem, "<itemref idref='a'/>", ("OEBPS/nav.xhtml", Nav("<ol><li><a href='a#x'>A</a></li></ol>")));

        Assert.Equal("0 A > 0 # x", Toc());
    }

    [Fact]
    public void AChapterOutsideTheArchiveIsNotATarget()
    {
        Epub("<item id='a' href='../../a.xhtml'/><item id='b' href='b.xhtml'/>" + NavItem, TwoReferences, ("OEBPS/nav.xhtml", Nav("<ol><li><a href='../../a.xhtml'>A</a></li><li><a href='b.xhtml'>B</a></li></ol>")));

        Assert.Equal("0 B > 1", Toc());
    }

    [Theory]
    [InlineData("<nav e:type='landmarks'>1</nav><nav e:type='x toc'>2</nav><nav e:type='toc'>3</nav><nav>4</nav>", "2")]
    [InlineData("<nav e:type='landmarks'>1</nav><nav>2</nav>", "2")]
    [InlineData("<nav>1</nav><nav>2</nav>", "")]
    [InlineData("<nav e:type='landmarks'>1</nav>", "")]
    [InlineData("<p/>", "")]
    public void TheTocIsTheNavThatSaysSo(string body, string expected)
    {
        for (int i = 1; i <= 4; i++)
            body = body.Replace($">{i}<", $"><ol><li><a href='a.xhtml'>{i}</a></li></ol><");

        Epub(TwoChapters + NavItem, TwoReferences, ("OEBPS/nav.xhtml", $"<html xmlns:e='http://www.idpf.org/2007/ops'>{body}</html>"));

        Assert.Equal(expected.Length > 0 ? $"0 {expected} > 0" : "", Toc());
    }

    [Fact]
    public void TheNcxGivesTheSameToc()
    {
        Epub(TwoChapters + NcxItem, TwoReferences, ("OEBPS/toc.ncx", Ncx("<navPoint><navLabel><text>Un</text></navLabel><content src='a.xhtml#x'/><navPoint><navLabel><text>Sous</text></navLabel><content src='b.xhtml'/></navPoint></navPoint><navPoint><content src='b.xhtml'/></navPoint><navPoint><navLabel/><content src='b.xhtml'/></navPoint><navPoint><navLabel><text>Sans lien</text></navLabel></navPoint><navPoint><navLabel><text>Deux</text></navLabel><content src='b.xhtml'/></navPoint>")));

        Assert.Equal("0 Un > 0 # x | 1 Sous > 1 | 0 Deux > 1", Toc());
    }

    [Theory]
    [InlineData(null)]
    [InlineData("<html><nav>")]
    [InlineData("<html/>")]
    [InlineData("<html><nav><ol><li><a href='absent.xhtml'>Perdu</a></li></ol></nav></html>")]
    [InlineData("<!DOCTYPE html [<!ENTITY x 'y'>]><html><nav><ol><li><a href='a.xhtml'>&x;</a></li></ol></nav></html>")]
    public void TheNcxReplacesANavThatLeadsNowhere(string? nav)
    {
        (string, string) ncx = ("OEBPS/toc.ncx", Ncx(Point("Du NCX")));
        Epub(TwoChapters + NcxItem + NavItem, TwoReferences, nav is null ? [ncx] : [ncx, ("OEBPS/nav.xhtml", nav)]);

        Assert.Equal("0 Du NCX > 0", Toc());
    }

    [Fact]
    public void ABadlyEncodedNavIsReplacedToo()
    {
        Epub(TwoChapters + NcxItem + NavItem, TwoReferences, ("OEBPS/toc.ncx", Ncx(Point("Du NCX"))));

        using (ZipArchive zip = ZipFile.Open(_path, ZipArchiveMode.Update))
        using (Stream output = zip.CreateEntry("OEBPS/nav.xhtml").Open())
            output.Write([0xEF, 0xBB, 0xBF, .. "<html>"u8, 0xE9, .. "</html>"u8]);

        Assert.Equal("0 Du NCX > 0", Toc());
    }

    [Fact]
    public void TheNavIsReadBeforeTheNcx()
    {
        Epub(TwoChapters + NcxItem + NavItem, TwoReferences, ("OEBPS/toc.ncx", Ncx(Point("Du NCX"))), ("OEBPS/nav.xhtml", Nav("<ol><li><a href='b.xhtml'>Du nav</a></li></ol>")));

        Assert.Equal("0 Du nav > 1", Toc());
    }

    [Fact]
    public void TheSpineNamesTheNcxBeforeItsType()
    {
        const string Items = TwoChapters + "<item id='autre' href='autre.ncx' media-type='application/x-dtbncx+xml'/><item id='choisi' href='choisi.xml'/>";
        (string, string)[] files = [("OEBPS/autre.ncx", Ncx(Point("Autre"))), ("OEBPS/choisi.xml", Ncx(Point("Choisi")))];

        Epub(Items, TwoReferences, "toc='choisi'", files);
        Assert.Equal("0 Choisi > 0", Toc());

        Epub(Items, TwoReferences, "toc='inconnu'", files);
        Assert.Equal("0 Autre > 0", Toc());

        Epub("<item href='a.xhtml'/>" + Items, TwoReferences, files);
        Assert.Equal("0 Autre > 0", Toc());
    }

    [Fact]
    public void OnlyOneNavAndOneNcxAreTried()
    {
        Epub(TwoChapters + "<item id='vide' properties='nav'/><item id='n1' href='n1.xhtml' properties='nav'/><item id='n2' href='n2.xhtml' properties='nav'/>", TwoReferences,
            ("OEBPS/n1.xhtml", "<html/>"), ("OEBPS/n2.xhtml", Nav("<ol><li><a href='a.xhtml'>Second</a></li></ol>")));
        Assert.Equal("", Toc());

        Epub(TwoChapters + "<item id='n1' href='n1.ncx' media-type='application/x-dtbncx+xml'/><item id='n2' href='n2.ncx' media-type='application/x-dtbncx+xml'/>", TwoReferences, ("OEBPS/n1.ncx", "<ncx/>"), ("OEBPS/n2.ncx", Ncx(Point("Second"))));
        Assert.Equal("", Toc());
    }

    [Fact]
    public void ATitleDoesNotHoldEntries() => Assert.Equal("0 UnDeux > 0", NavToc("<ol><li><a href='a.xhtml'>Un<li><a href='b.xhtml'>Deux</a></li></a></li></ol>"));

    [Fact]
    public void ATitleIsCutAtTwoHundredCharacters()
    {
        string title = string.Concat(Enumerable.Repeat("😀", 200));

        Assert.Equal($"0 {title} > 0 | 0 {title} > 1", NavToc($"<ol><li><a href='a.xhtml'>{title}</a></li><li><a href='b.xhtml'>{title}a</a></li></ol>"));
    }

    [Fact]
    public void TenLevelsAreKept()
    {
        string nested = "";

        for (int i = 12; i > 0; i--)
            nested = $"<ol><li><a href='a.xhtml'>N{i}</a>{nested}</li></ol>";

        Assert.Equal(string.Join(" | ", Enumerable.Range(1, 10).Select(x => $"{x - 1} N{x} > 0")) + " | 0 Fin > 1", NavToc(nested + "<ol><li><a href='b.xhtml'>Fin</a></li></ol>"));
    }

    [Fact]
    public void FiveThousandEntriesAreKept()
    {
        NavToc($"<ol>{string.Concat(Enumerable.Range(1, 5001).Select(x => $"<li><a href='a.xhtml'>{x}</a></li>"))}</ol>");
        JsonArray toc = BookFiles.Epub(_path).Toc;

        Assert.Equal((5000, "5000"), (toc.Count, toc[^1]!["title"]!.GetValue<string>()));
    }

    [Theory]
    [InlineData(0, "0 Un > 0")]
    [InlineData(1, "")]
    public void ATocOfEightMegabytesIsRead(int extra, string expected)
    {
        string nav = Nav("<ol><li><a href='a.xhtml'>Un</a></li></ol>");

        Epub(TwoChapters + NavItem, TwoReferences, ("OEBPS/nav.xhtml", nav + new string(' ', 8 * 1024 * 1024 - nav.Length + extra)));
        Assert.Equal(expected, Toc());
    }

    [Theory]
    [InlineData(0, "0 Un > 0")]
    [InlineData(1, "")]
    public void ATocOfTwoHundredThousandElementsIsRead(int extra, string expected)
    {
        const int Others = 5;          // html, nav, ol, li, a

        Assert.Equal(expected, NavToc($"<ol><li><a href='a.xhtml'>Un</a></li></ol>{string.Concat(Enumerable.Repeat("<b/>", 200_000 - Others + extra))}"));
    }

    // ---- fichiers servis

    [Theory]
    [InlineData("OEBPS/a.css", "text/css")]
    [InlineData("/OEBPS/a.css", "text/css")]
    [InlineData("OEBPS/x/../a.css", "text/css")]
    [InlineData("OEBPS%2Fa.css", "text/css")]
    [InlineData("OEBPS/sans-type", "application/octet-stream")]
    public void AFileOfTheEpubIsServedWithItsType(string name, string mime)
    {
        Zip(("OEBPS/a.css", "contenu"), ("OEBPS/sans-type", "contenu"));
        (byte[] data, string found) = BookFiles.EpubMember(_path, name);

        Assert.Equal(("contenu", mime), (Encoding.UTF8.GetString(data), found));
    }

    [Theory]
    [InlineData("../secret", "chemin refusé")]
    [InlineData("OEBPS/../../secret", "chemin refusé")]
    [InlineData("%2e%2e/secret", "chemin refusé")]
    [InlineData("absent.css", "fichier absent de l'epub")]
    [InlineData("oebps/A.CSS", "fichier absent de l'epub")]
    [InlineData("", "fichier absent de l'epub")]
    public void AFileThatIsNotInTheEpubIsRefused(string name, string message)
    {
        Zip(("OEBPS/a.css", "contenu"), ("../secret", "contenu"));

        Assert.Equal(message, Assert.Throws<BookError>(() => BookFiles.EpubMember(_path, name)).Message);
    }

    // ---- couverture

    [Theory]
    [InlineData("<item id='x' href='1.jpg'/><item id='y' href='2.jpg' properties='svg cover-image'/>", "", "2.jpg")]
    [InlineData("<item id='cover' href='1.jpg'/><item id='x' href='2.jpg'/><item id='y' href='3.jpg' properties='cover-image'/>", "<meta name='cover' content='x'/>", "3.jpg")]
    [InlineData("<item id='cover' href='1.jpg'/><item id='x' href='2.jpg'/>", "<meta name='autre' content='cover'/><meta name='cover'/><meta name='cover' content=' x '/>", "2.jpg")]
    [InlineData("<item id='cover' href='1.jpg'/><item id='x' href='2.jpg'/>", "<meta name='cover' content='absent'/>", "1.jpg")]
    [InlineData("<item id='x' href='1.jpg'/><item id='y' href='2.jpg'/>", "<meta xmlns='' name='cover' content='y'/>", "2.jpg")]
    [InlineData("<item id='x' href='1.jpg'/><item id='y' href='2.jpg'/>", "<meta xmlns='' name='cover' content='y'/><meta name='cover' content='x'/>", "1.jpg")]
    [InlineData("<item id='x' href='1.jpg'/><item id='y' href='2.jpg'/>", "<meta xmlns='autre' name='cover' content='y'/><autre name='cover' content='x'/>", null)]
    [InlineData("<item href='2.jpg'/><item id='COVER' href='1.jpg'/>", "", "1.jpg")]
    [InlineData("<item id='Cover-Image' href='1.jpg'/>", "", "1.jpg")]
    [InlineData("<item id='coverimage' href='1.jpg'/>", "", "1.jpg")]
    [InlineData("<item id='couverture' href='1.jpg'/>", "", null)]
    [InlineData("<item id='cover' href='page.xhtml'/><item id='cover-image' href='1.jpg'/>", "", "1.jpg")]
    [InlineData("<item id='cover'/>", "", null)]
    [InlineData("<item id='cover' href='absente.jpg'/><item id='cover-image' href='1.jpg'/>", "", null)]
    [InlineData("<item id='cover' href='../images/%C3%A9t%C3%A9.PNG'/>", "", "été")]
    public void TheCoverIsTheOneTheOpfDeclares(string manifest, string metadata, string? expected)
    {
        Zip(("META-INF/container.xml", ContainerXml), ("OEBPS/livre.opf", $"<package xmlns='{BookFiles.Opf}'><metadata>{metadata}</metadata><manifest>{manifest}</manifest></package>"), ("OEBPS/1.jpg", "1.jpg"), ("OEBPS/2.jpg", "2.jpg"), ("OEBPS/3.jpg", "3.jpg"), ("OEBPS/page.xhtml", "page"), ("images/été.PNG", "été"));

        Assert.Equal(expected, BookFiles.EpubCover(_path) is byte[] data ? Encoding.UTF8.GetString(data) : null);
    }

    // ---- écriture des essais

    /// <summary>Écrase l'en-tête de la dernière ligne de l'index du zip.</summary>
    internal static void DamageIndex(string path)
    {
        byte[] raw = File.ReadAllBytes(path);
        raw.AsSpan(raw.AsSpan().LastIndexOf("PK\u0001\u0002"u8), 4).Fill(0xFF);
        File.WriteAllBytes(path, raw);
    }

    private void Zip(params (string Name, string Text)[] files)
    {
        File.Delete(_path);
        using ZipArchive archive = ZipFile.Open(_path, ZipArchiveMode.Create);

        foreach ((string name, string text) in files)
        {
            using var writer = new StreamWriter(archive.CreateEntry(name).Open());
            writer.Write(text);
        }
    }

    private void Epub(string manifest, string spine, params (string Name, string Text)[] files) => Epub(manifest, spine, "", files);

    private void Epub(string manifest, string spine, string spineAttributes, (string Name, string Text)[] files) => Zip([("META-INF/container.xml", ContainerXml), ("OEBPS/livre.opf", $"<package xmlns='{BookFiles.Opf}'><manifest>{manifest}</manifest><spine {spineAttributes}>{spine}</spine></package>"), .. files]);

    private static string Nav(string content) => $"<html xmlns='http://www.w3.org/1999/xhtml'><nav>{content}</nav></html>";

    private static string Ncx(string points) => $"<ncx xmlns='http://www.daisy.org/z3986/2005/ncx/'><navMap>{points}</navMap></ncx>";

    private static string Point(string title) => $"<navPoint><navLabel><text>{title}</text></navLabel><content src='a.xhtml'/></navPoint>";

    /// <summary>Le sommaire d'un livre de deux chapitres (0 et 1) dont le nav contient ceci.</summary>
    private string NavToc(string content)
    {
        Epub(TwoChapters + NavItem, TwoReferences, ("OEBPS/nav.xhtml", Nav(content)));

        return Toc();
    }

    private string Toc() => string.Join(" | ", BookFiles.Epub(_path).Toc.Select(x => $"{x!["level"]} {x["title"]} > {x["chapter"]}{(x["anchor"]!.GetValue<string>() is { Length: > 0 } anchor ? $" # {anchor}" : "")}"));
}
