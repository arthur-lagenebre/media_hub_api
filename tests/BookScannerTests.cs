using System.IO.Compression;
using System.Text;
using System.Text.Json.Nodes;
using MediaHub.Books;
using MediaHub.Scan;

namespace MediaHub.Tests;

/// <summary>Le scan des livres : noms, fiches et étagère, sur des archives écrites par le test dans un dossier temporaire.</summary>
public sealed class BookScannerTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("media-hub-api-").FullName;

    public void Dispose() => Directory.Delete(_root, true);

    // --- Noms, numéros, tri ---

    [Theory]
    [InlineData("Tome 1,50 fin", """{"Number": "1.50"}""")]
    [InlineData(" #003", """{"Number": "3"}""")]
    [InlineData("Été (1999-12)", """{"Year": 1999, "Month": 12}""")]
    [InlineData("Été (1999-01)", """{"Year": 1999, "Month": 1}""")]
    [InlineData("Été (1999-00)", "{}")]
    [InlineData("Été 1999-05", "{}")]
    public void AFileNameGivesItsNumberAndDate(string stem, string expected) => Assert.Equal(expected, StoredJson.Dump(BookScanner.NameHints(stem)));

    [Theory]
    [InlineData(" 28 ", 28.0)]
    [InlineData("0,5", 0.5)]
    [InlineData("1.25", 1.25)]
    [InlineData("٣", 3.0)]
    [InlineData("HS", null)]
    [InlineData("1 bis", null)]
    public void ANumberMayHaveDecimals(string text, double? expected)
    {
        Assert.Equal(expected, BookScanner.NumberValue(JsonValue.Create(text)));
        Assert.Null(BookScanner.NumberValue(null));
    }

    [Fact]
    public void NamesSortWithTheirNumbersAsNumbers()
    {
        Assert.Equal(["tome ", new System.Numerics.BigInteger(12), " ", new System.Numerics.BigInteger(3), ""], BookScanner.NaturalKey("TOME 12 ٣"));
        Assert.Equal(["Album", "Album 2", "Album 2 bis", "Álbum 10", "b1", "É"], new[] { "É", "b1", "Álbum 10", "Album 2 bis", "Album 2", "Album" }.OrderBy(BookScanner.SortText, BookScanner.NaturalOrder));
        Assert.Equal(0, BookScanner.NaturalOrder.Compare(BookScanner.NaturalKey("a1"), BookScanner.NaturalKey("A1")));
    }

    // --- Texte HTML : les valeurs attendues sont celles de `html.unescape` de Python ---

    [Theory]
    [InlineData("sans rien", "sans rien")]
    [InlineData("&eacute;&#65&#x41;&#X41;", "éAAA")]
    [InlineData("&notit; &ampx &ltx &a & b", "¬it; &x <x &a & b")]
    [InlineData("&xyz; &é𝄞; &notin𝄞;", "&xyz; &é𝄞; ¬in𝄞;")]
    [InlineData("&NotEqualTilde;", "≂̸")]
    [InlineData("&#128;&#x9F;", "€Ÿ")]
    [InlineData("&#0;&#xD800;&#xDFFF;&#x110000;&#99999999999;", "\ufffd\ufffd\ufffd\ufffd\ufffd")]
    [InlineData("&#xD7FF;&#xE000;&#x10FFFD;", "\ud7ff\ue000\udbff\udffd")]
    [InlineData("a&#1;&#x0B;&#xFDD0;&#x10FFFF;b", "ab")]
    public void CharacterReferencesFollowHtml5(string text, string expected) => Assert.Equal(expected, BookScanner.Unescape(text));

    [Theory]
    [InlineData("a\nb\rc\r\nd\ve\ff", "a|b|c|d|e|f")]
    [InlineData("a\x1c" + "b\x1d" + "c\x1e" + "d\x85" + "e\u2028f\u2029g", "a|b|c|d|e|f|g")]
    [InlineData("<p>x</P> \n\n <i>y</i>  z<br />t\r", "x|y z|t")]
    [InlineData("<b></b>", "")]
    public void ADescriptionKeepsItsLinesOnly(string html, string expected) => Assert.Equal(expected, BookScanner.PlainText(html).Replace('\n', '|'));

    // --- Fiches ---

    [Theory]
    [InlineData("<Title> </Title><Count>x</Count><Count>12</Count><PageCount>٤٢</PageCount><Number>07</Number><A>b</A>", """{"Count": 12, "PageCount": 42, "Number": "07", "A": "b"}""")]
    [InlineData("<Pages><Page Image='1' Type='Story'/><Page Image='x' Type='FrontCover'/><Page Type='FrontCover'/><Page Image='3' Type='FrontCover'/><Page Image='4' Type='FrontCover'/></Pages><Day>7</Day>", """{"FrontCover": 3, "Day": 7}""")]
    public void AComicInfoKeepsWhatIsFilledIn(string fields, string expected) => Assert.Equal(expected, StoredJson.Dump(BookScanner.ParseComicInfo(Encoding.UTF8.GetBytes($"<ComicInfo>{fields}</ComicInfo>"))));

    [Theory]
    [InlineData("<dc:title> </dc:title><title>Faux</title><dc:title> T </dc:title><dc:title>U</dc:title>", """{"Title": "T"}""")]
    [InlineData("<dc:creator opf:role='aut'>A</dc:creator><dc:creator opf:role='trl'>B</dc:creator><dc:creator> </dc:creator><creator>C</creator><dc:creator> D </dc:creator>", """{"Writer": "A, D"}""")]
    [InlineData("<dc:creator>A</dc:creator><dc:contributor>B</dc:contributor>", """{"Writer": "A"}""")]
    [InlineData("<dc:publisher>P</dc:publisher><dc:language>fr</dc:language><dc:subject>S</dc:subject>", """{"Publisher": "P", "LanguageISO": "fr", "Genre": "S"}""")]
    [InlineData("<dc:subject>S</dc:subject><dc:subject>R</dc:subject><dc:description>&lt;p&gt;x&lt;/p&gt;</dc:description>", """{"Genre": "S, R", "Summary": "x"}""")]
    [InlineData("<dc:date>1862-04-03T00:00:00</dc:date>", """{"Year": 1862, "Month": 4, "Day": 3}""")]
    [InlineData("<dc:date>1000-01-31</dc:date>", """{"Year": 1000, "Month": 1, "Day": 31}""")]
    [InlineData("<dc:date>2020-00-32</dc:date>", """{"Year": 2020}""")]
    [InlineData("<dc:date>2020</dc:date>", """{"Year": 2020}""")]
    [InlineData("<dc:date>0999-05-05</dc:date>", "{}")]
    [InlineData("<dc:date>vers 2020</dc:date>", "{}")]
    [InlineData("<meta name='calibre:series' content=' S '/><meta name='calibre:series_index' content='2.0'/>", """{"Series": "S", "Number": "2"}""")]
    [InlineData("<meta name='calibre:series' content='S'/><meta name='calibre:series_index' content='3'/>", """{"Series": "S", "Number": "3"}""")]
    [InlineData("<meta name='calibre:series' content=''/><meta name='autre' content='X'/><meta name='calibre:series'/><meta name='calibre:series' content='S'/>", """{"Series": "S"}""")]
    [InlineData("<meta xmlns='' name='calibre:series' content='Sans espace'/><dc:meta name='calibre:series' content='Autre'/><link name='calibre:series' content='Lien'/><meta name='calibre:series' content='Opf'/>", """{"Series": "Opf"}""")]
    [InlineData("<dc:meta name='calibre:series' content='Autre'/><link name='calibre:series' content='Lien'/><link xmlns='' name='calibre:series' content='Lien'/><meta xmlns='' name='calibre:series' content='Sans espace'/>", """{"Series": "Sans espace"}""")]
    [InlineData("<meta name='calibre:series' content=' '/><meta name='calibre:series_index' content='3'/>", "{}")]
    public void AnEpubSheetIsReadUnderComicInfoNames(string metadata, string expected) => Assert.Equal(expected, StoredJson.Dump(BookScanner.ParseOpf(Markup.Parse(Encoding.UTF8.GetBytes(Opf(metadata))))));

    [Fact]
    public void AnEpubSheetWithoutNamespaceIsReadToo()
    {
        Assert.Equal("""{"Series": "Nue"}""", StoredJson.Dump(BookScanner.ParseOpf(Markup.Parse("<package><metadata><title>Rien</title><meta name='calibre:series' content='Nue'/></metadata></package>"u8.ToArray()))));
        Assert.Equal("{}", StoredJson.Dump(BookScanner.ParseOpf(Markup.Parse("<package><manifest/></package>"u8.ToArray()))));
    }

    // --- L'étagère ---

    [Fact]
    public void TheShelfFollowsItsSections()
    {
        foreach (string book in new[] { "Zines 10/a.cbz", "Zines 2/a.cbz", "Zines 2/_X/s/a.cbz", "Zines 2/_10/s/a.cbz", "Zines 2/_9/s/a.cbz", "Seul.mobi", "Autres/_Pas une collection/a.cbz", "Manga/B 10/a.cbr", "Manga/b 2/a.azw3", "Manga/Á/a.EPUB", "BD/a.cbz", "BD/a.epub", "Comics/_ DC/Batman/a.cbz", "Comics/_ DC/_Année/a.cbz", "Comics/_ DC/a.cbz", "Comics/Spawn/a.cbz" })
            Put(book);

        foreach (string ignored in new[] { "__En cours/a.cbz", "#recycle/a.cbz", "@eaDir/a.cbz", ".cache/a.cbz", "Manga/__x/a.cbz", "Manga/#x.cbz", "Manga/B 10/@x/a.cbz", "Manga/B 10/.x.cbz", "Manga/B 10/notes.txt", "Manga/liste.pdf", "lisez-moi.txt", "Vide/notes.txt" })
            Put(ignored);

        Assert.Equal(["Manga/Á", "Manga/b 2", "Manga/B 10", "BD/a", "Comics/Spawn", "Comics · DC/_Année", "Comics · DC/a", "Comics · DC/Batman", "Zines 2/a", "Zines 2 · 9/s", "Zines 2 · 10/s", "Zines 2 · X/s", "Zines 10/a", "Autres/_Pas une collection", "Autres/Seul"], BookScanner.Shelf(_root).Select(x => $"{x.Label}/{x.Name}"));
        Assert.Equal(["epub", "azw3", "cbr", "cbz epub"], BookScanner.Shelf(_root).Take(4).Select(x => string.Join(' ', x.Volumes.Select(v => v.Kind))));
        Assert.Empty(BookScanner.Shelf(At("Absent")));
    }

    [Fact]
    public void VolumesSortByFolderThenNumberThenName()
    {
        foreach (string name in new[] { "Hors série", "Album", "Tome 10", "Tome 2", "Tome 2 bis", "Tome 0,5", "2 - B/Tome 1", "10 - A/Tome 1", "2 - B/x/y/Tome 1" })
            Put($"BD/S/{name}.cbz");

        BookSeries series = Assert.Single(BookScanner.Shelf(_root));

        Assert.Equal(["Tome 0,5", "Tome 2", "Tome 2 bis", "Tome 10", "Album", "Hors série", "2 - B/Tome 1", "2 - B/x/y/Tome 1", "10 - A/Tome 1"], series.Volumes.Select(x => x.Sub.Length > 0 ? $"{x.Sub}/{x.Stem}" : x.Stem));
        Assert.Equal("BD/S/2 - B/x/y/Tome 1.cbz", series.Volumes[7].Rel);
    }

    [Fact]
    public void AFolderNameOfOneLetterStaysInThePath()
    {
        Put("BD/S/a/b/Tome 1.cbz");

        Assert.Equal("a/b", Assert.Single(Assert.Single(BookScanner.Shelf(_root)).Volumes).Sub);
    }

    // --- Le scan ---

    [Fact]
    public void ASeriesBecomesAnItemAndItsVolumes()
    {
        DateTime day = new(2024, 5, 6, 7, 8, 9, DateTimeKind.Utc);
        Comic("Comics/_DC/Batman/Tome 01.cbz", "<Title>Un</Title><Number>1</Number><Count>5</Count><Writer>Kane, Finger</Writer><Penciller>Kane</Penciller><Publisher>DC</Publisher><Genre>Action, Drame</Genre><Year>1941</Year>");
        Comic("Comics/_DC/Batman/Tome 02.cbz", "<Number>2</Number><Publisher>Autre</Publisher><Year>1940</Year><Summary>Gotham.</Summary><Genre>Drame</Genre>");
        Comic("Comics/_DC/Batman/Tome 04.cbz", "<Publisher>DC</Publisher><Year>1942</Year><Summary>Suite.</Summary>");
        Put("Comics/_DC/Batman/Annexe.cbr");
        File.SetLastWriteTimeUtc(At("Comics/_DC/Batman/Annexe.cbr"), day);

        foreach (string name in new[] { "01", "02", "04" })
            File.SetLastWriteTimeUtc(At($"Comics/_DC/Batman/Tome {name}.cbz"), day.AddDays(-1));

        ScanResult result = Scan();
        JsonObject item = Assert.Single(result.Items), first = result.Entries[0], third = result.Entries[2], last = result.Entries[3];
        string[] ids = [.. result.Entries.Select(x => (string)x["id"]!)];

        Assert.Equal(("series", "Batman", "1940", "Gotham.", "[\"Drame\", \"Action\"]", "Comics · DC", 1714979289L, 4L), ((string?)item["type"], (string?)item["title"], (string?)item["year"], (string?)item["summary"], (string?)item["genres"], (string?)item["grp"], (long)item["added"]!, (long)item["count"]!));
        Assert.Equal($$"""{"section": "Comics", "collection": "DC", "label": "Comics · DC", "authors": ["Kane", "Finger"], "publisher": "DC", "missing": [], "unit": "tome", "units": "tomes", "tagged": 3, "years": [1940, 1942], "stack": ["{{ids[1]}}", "{{ids[2]}}"]}""", (string?)item["meta"]);
        Assert.Equal(((string?)item["id"], "book", "Un", 1.0, ""), ((string?)first["item_id"], (string?)first["kind"], (string?)first["title"], (double)first["number"]!, (string?)first["summary"]));
        Assert.Equal(("Tome 04", 4.0, "Suite."), ((string?)third["title"], (double)third["number"]!, (string?)third["summary"]));
        Assert.Equal(("Annexe", null, """{"info": {}, "error": "", "format": "cbr", "sub": "", "label": ""}"""), ((string?)last["title"], last["number"], (string?)last["meta"]));
        Assert.Equal("4", (string?)MetaOf(third)["label"]);
        Assert.Equal((0, 4), (result.Reused, result.Read));
    }

    [Fact]
    public void ASingleBookHasNoStack()
    {
        Epub("Romans/Odes.epub", "<dc:title>Odes</dc:title><dc:date>1822</dc:date>");
        ScanResult result = Scan();
        JsonObject meta = MetaOf(Assert.Single(result.Items));

        Assert.False(meta.ContainsKey("stack"));
        Assert.Equal(("livre", "livres", "[1822, 1822]", "1822"), ((string?)meta["unit"], (string?)meta["units"], StoredJson.Dump(meta["years"]!), (string?)result.Items[0]["year"]));
        Assert.Equal("Odes", (string?)result.Entries[0]["title"]);
    }

    /// <summary>La pile de couvertures suit les numéros puis les chemins, sans tenir compte des sous-dossiers ; un livre sans année ni numéro passe après.</summary>
    [Fact]
    public void TheStackFollowsTheNumbers()
    {
        foreach (string name in new[] { "Annexe", "b/Tome 1", "a/Tome 3", "a/Tome 2", "C/Tome 2" })
            Put($"Manga/S/{name}.cbr");

        ScanResult result = Scan();
        JsonObject meta = MetaOf(Assert.Single(result.Items));

        Assert.Equal(new[] { "a/Tome 2", "C/Tome 2" }.Select(x => ScanRows.Id("livres", $"Manga/S/{x}.cbr")), meta["stack"]!.AsArray().Select(x => (string)x!));
        Assert.Equal(("[]", ""), (StoredJson.Dump(meta["years"]!), (string?)result.Items[0]["year"]));

        Put("Manga/T/Annexe.cbr");
        Put("Manga/T/z/Tome 9.cbr");
        Assert.Equal([ScanRows.Id("livres", "Manga/T/Annexe.cbr")], MetaOf(Scan().Items[1])["stack"]!.AsArray().Select(x => (string)x!));
    }

    [Theory]
    [InlineData("1/3", "[2, 3] 3")]
    [InlineData("1/2", "[2] 2")]
    [InlineData("1/0 3/4 1.5/2", "[2, 4] 4")]
    [InlineData("1/2 2/2", "")]
    [InlineData("2/1", "")]
    [InlineData("1/0", "")]
    [InlineData("1/3 HS/3", "")]
    [InlineData("1/1001", "")]
    public void MissingVolumesAreCountedFromTheSheets(string volumes, string expected)
    {
        int name = 0;

        foreach (string[] volume in volumes.Split(' ').Select(x => x.Split('/')))
            Comic($"BD/S/x{name++}.cbz", $"<Number>{volume[0]}</Number><Count>{volume[1]}</Count>");

        Assert.Equal(expected, string.Join(' ', MissingOf().Select(x => $"{StoredJson.Dump(x!["numbers"]!)} {x["total"]}")));
    }

    [Fact]
    public void MissingVolumesAreGroupedByTheSeriesOfTheirSheets()
    {
        Comic("BD/Sambre/a.cbz", "<Series>Sambre</Series><Number>1</Number><Count>3</Count>");
        Comic("BD/Sambre/b.cbz", "<Series>La Guerre</Series><Number>2</Number><Count>2</Count>");
        Comic("BD/Sambre/c.cbz", "<Series>Sambre</Series><Number>3</Number><Count>3</Count>");
        Comic("BD/Sambre/d.cbz", "<Series>Longue</Series><Number>4</Number><Count>1000</Count>");
        JsonArray missing = MissingOf();

        Assert.Equal(["La Guerre", "Longue", "Sambre"], missing.Select(x => (string)x!["label"]!));
        Assert.Equal(("[1]", 999, "[2]"), (StoredJson.Dump(missing[0]!["numbers"]!), missing[1]!["numbers"]!.AsArray().Count, StoredJson.Dump(missing[2]!["numbers"]!)));
    }

    [Fact]
    public void AnUnreadableBookKeepsItsErrorAndIsReadAgain()
    {
        Put("BD/S/a.cbz");
        Zip("BD/S/b.cbz", ("Sous/ComicInfo.xml", "<ComicInfo><Title>Non</Title></ComicInfo>"), ("COMICINFO.xml", "<ComicInfo><Title>Oui</Title></ComicInfo>"));
        Zip("BD/S/c.cbz", ("1.png", ""));
        ScanResult first = Scan();
        ScanResult second = Scan(Known(first));

        Assert.Equal(["a", "Oui", "c"], first.Entries.Select(x => (string)x["title"]!));
        Assert.NotEqual("", (string?)MetaOf(first.Entries[0])["error"]);
        Assert.Equal((2, 1), (second.Reused, second.Read));
        Assert.Equal(first.Entries.Select(x => x.ToJsonString()), second.Entries.Select(x => x.ToJsonString()));
    }

    [Theory]
    [InlineData("a.cbz")]
    [InlineData("a.epub")]
    public void AnUnreadableBookIsClosedAfterReading(string name)
    {
        Put($"BD/S/{name}");
        Scan();

        using FileStream alone = new(At($"BD/S/{name}"), FileMode.Open, FileAccess.ReadWrite, FileShare.None);
        Assert.Equal(1, alone.Length);
    }

    [Fact]
    public void OnlyWhatChangedIsReadAgain()
    {
        foreach (string name in new[] { "a", "b", "c", "d", "e" })
            Comic($"BD/S/{name}.cbz", $"<Title>Titre {name}</Title>");

        Dictionary<string, KnownEntry> known = Known(Scan());
        Change("a", x => x with { Size = x.Size + 1 });
        Change("b", x => x with { Meta = "{cassé" });
        Change("c", x => x with { Meta = """{"error": ""}""" });
        Change("d", x => x with { Meta = """{"info": null}""" });
        Change("e", x => x with { Meta = """{"info": {"Title": null, "Number": "7"}}""" });
        ScanResult result = Scan(known);

        Assert.Equal((2, 3), (result.Reused, result.Read));
        Assert.Equal([" Titre a", " Titre b", " Titre c", " d", "7 e"], result.Entries.Select(x => $"{x["number"]} {x["title"]}"));

        void Change(string name, Func<KnownEntry, KnownEntry> change) => known[$"BD/S/{name}.cbz"] = change(known[$"BD/S/{name}.cbz"]);
    }

    [Fact]
    public void ABookWithADamagedIndexDoesNotStopTheScan()
    {
        Comic("BD/S/Tome 1.cbz", "<Title>Un</Title>");
        Comic("BD/S/Tome 2.cbz", "<Title>Deux</Title>");
        BookFilesTests.DamageIndex(At("BD/S/Tome 1.cbz"));

        ScanResult result = Scan();

        Assert.Equal(2, result.Entries.Count);
        Assert.Contains("archive illisible : File is not a zip file", (string)result.Entries[0]["meta"]!);
        Assert.Equal("Deux", (string)result.Entries[1]["title"]!);
    }

    // --- Outils ---

    private static string Opf(string metadata) => $"<package xmlns='{BookFiles.Opf}' xmlns:opf='{BookFiles.Opf}' xmlns:dc='http://purl.org/dc/elements/1.1/'><metadata>{metadata}</metadata></package>";

    private ScanResult Scan(Dictionary<string, KnownEntry>? known = null) => BookScanner.Scan(new MediaLibrary("livres", "Livres", "books", _root), known ?? []);

    private static Dictionary<string, KnownEntry> Known(ScanResult result) => result.Entries.ToDictionary(x => (string)x["rel"]!, x => new KnownEntry((long)x["size"]!, (long)x["mtime"]!, (string)x["meta"]!, 0));

    private JsonArray MissingOf() => MetaOf(Assert.Single(Scan().Items))["missing"]!.AsArray();

    private static JsonObject MetaOf(JsonObject row) => JsonNode.Parse((string)row["meta"]!)!.AsObject();

    private string At(string rel) => Path.Combine(_root, rel.Replace('/', Path.DirectorySeparatorChar));

    private void Put(string rel)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(At(rel))!);
        File.WriteAllText(At(rel), "x");
    }

    private void Comic(string rel, string fields) => Zip(rel, ("ComicInfo.xml", $"<ComicInfo>{fields}</ComicInfo>"));

    private void Epub(string rel, string metadata) => Zip(rel, ("META-INF/container.xml", "<container xmlns='urn:oasis:names:tc:opendocument:xmlns:container'><rootfiles><rootfile full-path='livre.opf'/></rootfiles></container>"), ("livre.opf", Opf(metadata)));

    private void Zip(string rel, params (string Name, string Text)[] files)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(At(rel))!);
        using ZipArchive archive = ZipFile.Open(At(rel), ZipArchiveMode.Create);

        foreach ((string name, string text) in files)
        {
            using StreamWriter writer = new(archive.CreateEntry(name).Open());
            writer.Write(text);
        }
    }
}
