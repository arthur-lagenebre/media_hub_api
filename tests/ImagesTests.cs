using System.IO.Compression;
using System.Text;
using System.Text.Json.Nodes;
using MediaHub.Accounts;
using MediaHub.Books;
using MediaHub.Data;
using MediaHub.Media;
using Microsoft.Extensions.DependencyInjection;

namespace MediaHub.Tests;

/// <summary>D'où vient l'image d'un élément ou d'un fichier, comment elle est réduite et gardée, et les routes `/img/`. Les étiquettes attendues sont celles que le hub Python calcule pour les mêmes lignes : un cache déjà rempli doit resservir.</summary>
public sealed class ImagesTests : IAsyncLifetime
{
    private static readonly DateTime Dated = new(2020, 1, 1, 0, 0, 0, DateTimeKind.Utc);

    private LocalHub _hub = null!;
    private HubConfig _config = null!;
    private Database _db = null!;
    private Images _images = null!;

    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync() => await StartAsync(x => x);

    public ValueTask DisposeAsync() => _hub.DisposeAsync();

    // ---- d'où vient l'image d'un élément

    /// <summary>Retirer chaque image découvre la suivante.</summary>
    [Fact]
    public async Task TheFirstSourceOfAFilmIsUsed()
    {
        Item("a", """{"poster_file": "tmdb.jpg", "image": "Film/folder.jpg"}""");
        Entry("e1", "a", "Film/a.mkv", "video");
        Put("srv/Film/a.mkv", Mkv("jaquette"));
        Put("srv/Film/folder.jpg", "dossier");
        Put("tmdb/tmdb.jpg", "tmdb");
        Choose("a", "choisie", ".jpg");

        Assert.Equal("choisie", await ItemAsync("a"));
        Clear("a");
        Assert.Equal("tmdb", await ItemAsync("a"));
        Forget("tmdb/tmdb.jpg");
        Assert.Equal("dossier", await ItemAsync("a"));
        Forget("srv/Film/folder.jpg");
        Assert.Equal("jaquette", await ItemAsync("a"));
        Forget("srv/Film/a.mkv");
        Assert.Null(await ItemAsync("a"));
    }

    /// <summary>Un album n'a que sa pochette : ni l'affiche de TMDB, ni l'image du dossier, ni celle d'une piste.</summary>
    [Fact]
    public async Task AnAlbumOnlyHasItsCover()
    {
        Put("srv/B/cover.jpg", "pochette");
        Put("srv/B/folder.jpg", "dossier");
        Put("tmdb/tmdb.jpg", "tmdb");
        Item("a", """{"folder": "B", "cover_file": "cover.jpg"}""", "album");
        Item("b", """{"folder": "B", "poster_file": "tmdb.jpg", "image": "B/folder.jpg"}""", "album");
        Item("c", """{"cover_file": "B/cover.jpg"}""", "album");
        Item("d", """{"folder": "B", "cover_file": "absente.jpg"}""", "album");

        Assert.Equal(("pochette", null, "pochette", null), (await ItemAsync("a"), await ItemAsync("b"), await ItemAsync("c"), await ItemAsync("d")));
    }

    /// <summary>Les quatre premiers fichiers seulement, dans l'ordre des saisons et des numéros.</summary>
    [Fact]
    public async Task TheFirstFilesOfAnItemAreTried()
    {
        Item("a", "{}");

        for (int i = 1; i <= 5; i++)
        {
            Entry($"e{i}", "a", $"{9 - i}.mkv", "video", season: 1, number: i);
            Put($"srv/{9 - i}.mkv", i < 4 ? [] : Mkv($"épisode {i}"));
        }

        Assert.Equal("épisode 4", await ItemAsync("a"));
        Forget("srv/5.mkv");
        Assert.Null(await ItemAsync("a"));
    }

    [Theory]
    [InlineData("poster:a", "\"../secret.jpg\"")]
    [InlineData("poster:a", "\"\"")]
    [InlineData("poster:a", "5")]
    [InlineData("poster:a", "\"absente.jpg\"")]
    public async Task AStrangeChosenPosterIsIgnored(string key, string value)
    {
        Put("secret.jpg", "secret");
        Put("srv/x.jpg", "dossier");
        Item("a", """{"image": "x.jpg"}""");
        _db.Execute("INSERT INTO kv(key, value) VALUES(@1, @2)", key, value);

        Assert.Equal("dossier", await ItemAsync("a"));
    }

    // ---- d'où vient l'image d'un fichier

    [Theory]
    [InlineData("a.mkv", "video", "{}", "jaquette")]
    [InlineData("a.MKV", "video", "{}", "jaquette")]
    [InlineData("a.mp4", "video", "{}", null)]
    [InlineData("a.mkv", "audio", "{}", null)]
    [InlineData("a.mkv", "book", """{"format": "cbz"}""", null)]
    [InlineData("a.mkv", "book", """{"format": "pdf"}""", null)]
    public async Task AVideoHasTheCoverItCarries(string name, string kind, string meta, string? expected)
    {
        Item("a", "{}");
        Entry("e", "a", name, kind, meta);
        Put($"srv/{name}", Mkv("jaquette"));

        Assert.Equal(expected, Text(await _images.GetAsync("entry", "e", 0, Cancel)));
    }

    [Theory]
    [InlineData("null", "page 1")]
    [InlineData("""{"FrontCover": 2}""", "page 3")]
    [InlineData("""{"FrontCover": 0}""", "page 1")]
    [InlineData("""{"FrontCover": 3}""", "page 1")]
    [InlineData("""{"FrontCover": -1}""", "page 1")]
    [InlineData("""{"FrontCover": null}""", "page 1")]
    [InlineData("""{"FrontCover": "2"}""", null)]
    public async Task AComicShowsThePageItsSheetNames(string info, string? expected)
    {
        Comic(info, ("1.jpg", "page 1"), ("2.jpg", "page 2"), ("3.jpg", "page 3"));

        Assert.Equal(expected, Text(await _images.GetAsync("entry", "e", 0, Cancel)));
    }

    [Fact]
    public async Task AComicWithoutPagesHasNoCover()
    {
        Comic("null", ("notes.txt", "x"));

        Assert.Null(await _images.GetAsync("entry", "e", 0, Cancel));
    }

    [Fact]
    public async Task AnEpubShowsItsCover()
    {
        Item("a", "{}");
        Entry("e", "a", "a.epub", "book", """{"format": "epub"}""");
        Zip("srv/a.epub", ("META-INF/container.xml", """<container xmlns="urn:oasis:names:tc:opendocument:xmlns:container"><rootfiles><rootfile full-path="livre.opf"/></rootfiles></container>"""), ("livre.opf", $"<package xmlns='{BookFiles.Opf}'><manifest><item id='cover' href='1.jpg'/></manifest></package>"), ("1.jpg", "couverture"));

        Assert.Equal("couverture", Text(await _images.GetAsync("entry", "e", 0, Cancel)));
    }

    /// <summary>Une image vide ne cache pas la suivante, et n'est jamais servie.</summary>
    [Fact]
    public async Task AnEmptyImageCountsAsAbsent()
    {
        Item("a", """{"poster_file": "tmdb.jpg", "image": "Film/folder.jpg"}""");
        Entry("e1", "a", "Film/a.mkv", "video");
        Put("srv/Film/a.mkv", Mkv("jaquette"));
        Put("srv/Film/folder.jpg", "");
        Put("tmdb/tmdb.jpg", "");
        Put("tmdb/film-12.jpg", "");
        Choose("a", "", ".jpg");

        Assert.Equal("jaquette", await ItemAsync("a"));
        Assert.Equal("404 pas d'affiche", await SaidAsync("/img/film/12"));
    }

    // ---- étiquettes et cache

    [Fact]
    public async Task TheKeysAreThoseOfTheHub()
    {
        Item("a", """{"image": "a.jpg"}""");
        Put("srv/a.jpg", "x");
        Assert.Equal(("01010b9d5e7f532e964e6f77", "ab3d5b0b4b7fc6bbc5791e9c"), ((await _images.GetAsync("item", "a", 0, Cancel))!.Key, (await _images.GetAsync("item", "a", 160, Cancel))!.Key));

        _db.Execute("UPDATE items SET meta='{}'");
        _db.Execute("INSERT INTO kv(key, value) VALUES('poster:a', '\"a-0123456789.png\"')");
        Put("posters/a-0123456789.png", "x");
        Assert.Equal("3b0657e0b236d9236679ca5c", (await _images.GetAsync("item", "a", 0, Cancel))!.Key);

        Entry("e", "a", "e.mkv", "video");
        Put("srv/e.mkv", Mkv("x"));
        Assert.Equal("8caec6e818989622a35a4002", (await _images.GetAsync("entry", "e", 0, Cancel))!.Key);

        Item("al", """{"folder": "B", "cover_file": "cover.jpg"}""", "album");
        Put("srv/B/cover.jpg", "abcd");
        Assert.Equal("7011b4598c6ea48e9721c59d", (await _images.GetAsync("item", "al", 0, Cancel))!.Key);
        Assert.Equal("d1937d51e049368ee558e99a", (await _images.FileAsync("film:12", At("srv/B/cover.jpg"), 320, Cancel))!.Key);
    }

    [Fact]
    public async Task AKeptImageIsServedWithoutItsSource()
    {
        Item("a", """{"image": "a.jpg"}""");
        Put("srv/a.jpg", "avant");
        ServedImage first = (await _images.GetAsync("item", "a", 0, Cancel))!;
        Assert.Equal([$"{first.Key}.jpg"], Cached());

        Put("srv/a.jpg", "après");
        Assert.Equal("avant", await ItemAsync("a"));
        File.WriteAllBytes(At($"img/{first.Key}.jpg"), [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A]);
        Assert.Equal("image/png", (await _images.GetAsync("item", "a", 0, Cancel))!.Mime);

        _db.Execute("UPDATE items SET added=6");
        Assert.Equal("après", await ItemAsync("a"));
    }

    /// <summary>Un élément sans image n'est plus cherché tant qu'il ne change pas ; un fichier l'est toujours.</summary>
    [Fact]
    public async Task AnItemWithoutAnImageIsRemembered()
    {
        Item("a", """{"image": "a.jpg"}""");
        Entry("e", "a", "e.mkv", "video");
        Assert.Null(await _images.GetAsync("entry", "e", 0, Cancel));
        Assert.Empty(Cached());
        Assert.Null(await ItemAsync("a"));
        Assert.EndsWith(".none", Cached().Single());

        Put("srv/a.jpg", "x");
        Put("srv/e.mkv", Mkv("y"));
        Assert.Equal((null, "y"), (await ItemAsync("a"), Text(await _images.GetAsync("entry", "e", 0, Cancel))));
        _db.Execute("UPDATE items SET count=2");
        Assert.Equal("x", await ItemAsync("a"));
    }

    [Fact]
    public async Task AnotherCoverOfTheSameNameIsSeen()
    {
        Item("a", """{"folder": "B", "cover_file": "cover.jpg"}""", "album");
        Put("srv/B/cover.jpg", "abcd");
        Assert.Equal("abcd", await ItemAsync("a"));

        Put("srv/B/cover.jpg", "efgh");
        File.SetLastWriteTimeUtc(At("srv/B/cover.jpg"), Dated.AddSeconds(1));
        Assert.Equal("efgh", await ItemAsync("a"));
    }

    [Theory]
    [InlineData("item", "inconnu")]
    [InlineData("entry", "inconnu")]
    [InlineData("item", "partie")]
    public async Task WhatIsNotInTheLibraryHasNoImage(string kind, string id)
    {
        Item("partie", "{}", library: "ancienne");

        Assert.Null(await _images.GetAsync(kind, id, 0, Cancel));
        Assert.Empty(Cached());
    }

    [Fact]
    public async Task ForgettingALibraryEmptiesItsCache()
    {
        Item("a", """{"image": "a.jpg"}""");
        Item("b", "{}");
        Item("autre", """{"image": "a.jpg"}""", library: "series");
        Entry("e", "a", "e.mkv", "video");
        Put("srv/a.jpg", "x");
        Put("srv/e.mkv", Mkv("y"));
        Put("srv2/a.jpg", "z");
        Choose("a", "choisie", ".jpg");

        foreach (int width in new[] { 0, 160, 1280 })
        {
            await _images.GetAsync("item", "a", width, Cancel);
            await _images.GetAsync("entry", "e", width, Cancel);
        }

        await _images.GetAsync("item", "b", 0, Cancel);
        await _images.GetAsync("item", "autre", 0, Cancel);
        Assert.Equal(8, Cached().Length);

        Assert.Equal(7, _images.ForgetLibrary("films"));
        Assert.Single(Cached());
        Assert.Equal(0, _images.ForgetLibrary("films"));
        Assert.Equal("choisie", await ItemAsync("a"));
    }

    // ---- affiche choisie

    [Fact]
    public void AnotherPosterReplacesTheFirst()
    {
        Choose("a", "une", ".jpg");
        Assert.Equal(["a-e3bae98dee.jpg"], Posters());
        Choose("a", "une", ".jpg");
        Assert.Equal(["a-e3bae98dee.jpg"], Posters());
        Choose("b", "une", ".png");
        Choose("a", "deux", ".png");
        Assert.Equal(["a-503c02f0c4.png", "b-e3bae98dee.png"], Posters());

        Clear("a");
        Clear("a");
        Assert.Equal(["b-e3bae98dee.png"], Posters());
        using Microsoft.Data.Sqlite.SqliteConnection connection = _db.Open();
        Assert.Null(connection.GetValue("poster:a"));
    }

    [Theory]
    [InlineData("\"../garde.jpg\"")]
    [InlineData("\"\"")]
    [InlineData("5")]
    public void AStrangeNameDeletesNothing(string value)
    {
        Put("garde.jpg", "x");
        Put("posters/reste.jpg", "x");
        _db.Execute("INSERT INTO kv(key, value) VALUES('poster:a', @1)", value);
        Clear("a");

        Assert.True(File.Exists(At("garde.jpg")));
        Assert.Equal(["reste.jpg"], Posters());
        Assert.Null(_db.One("SELECT value FROM kv WHERE key='poster:a'", x => x.Text("value")));
    }

    // ---- réduction

    [Fact]
    public async Task AWidthReducesTheImage()
    {
        Item("a", """{"image": "a.jpg"}""");
        Put("srv/a.jpg", "grande");
        FakeTool.Write(_config.Data, "petite"u8.ToArray());

        Assert.Equal(("petite", "image/jpeg"), Shown(await _images.GetAsync("item", "a", 320, Cancel)));
        Assert.Equal("grande", await ItemAsync("a"));
        Assert.Equal(["-v error -nostdin -i pipe:0 -vf scale='min(320,iw)':-2 -frames:v 1 -q:v 4 -f mjpeg pipe:1"], FakeTool.Asked(_config.Data));
        Assert.Equal("petite", Text(await _images.GetAsync("item", "a", 320, Cancel)));
        Assert.Single(FakeTool.Asked(_config.Data));
    }

    [Theory]
    [InlineData("", 0)]
    [InlineData("x", 1)]
    public async Task AFailedReductionGivesTheImageAsItIs(string output, int code)
    {
        Item("a", """{"image": "a.png"}""");
        byte[] png = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A];
        Put("srv/a.png", png);
        FakeTool.Write(_config.Data, Encoding.UTF8.GetBytes(output), code);
        ServedImage found = (await _images.GetAsync("item", "a", 160, Cancel))!;

        Assert.Equal(png, found.Data);
        Assert.Equal("image/png", found.Mime);
    }

    /// <summary>Même après un échec, une place se libère : la conversion suivante n'attend pas.</summary>
    [Theory]
    [InlineData("")]
    [InlineData("absent")]
    public async Task WithoutFfmpegTheImageIsGivenAsItIs(string ffmpeg)
    {
        await _hub.DisposeAsync();
        await StartAsync(x => x with { MaxStreams = 0, Ffmpeg = ffmpeg.Length > 0 ? Path.Combine(x.Data, ffmpeg) : "" });
        Item("a", """{"image": "a.jpg"}""");
        Put("srv/a.jpg", "grande");

        foreach (int width in Images.Widths)
            Assert.Equal(("grande", "image/jpeg"), Shown(await _images.GetAsync("item", "a", width, Cancel)));
    }

    // ---- routes

    [Fact]
    public async Task AnImageIsServedOncePerKey()
    {
        Item("a", """{"image": "a.jpg"}""");
        Entry("e", "a", "e.mkv", "video");
        Put("srv/a.jpg", "affiche");
        Put("srv/e.mkv", Mkv("vignette"));
        FakeTool.Write(_config.Data, "petite"u8.ToArray());
        HttpResponseMessage reply = await _hub.GetAsync("/img/item/a");

        Assert.Equal((200, "affiche", "image/jpeg", "\"01010b9d5e7f532e964e6f77\""), ((int)reply.StatusCode, await reply.Content.ReadAsStringAsync(Cancel), $"{reply.Content.Headers.ContentType}", $"{reply.Headers.ETag}"));
        Assert.Equal(304, (int)(await _hub.GetAsync("/img/item/a", null, ("If-None-Match", "\"01010b9d5e7f532e964e6f77\""))).StatusCode);
        Assert.Equal(["200 vignette", "200 petite", "200 affiche", "200 affiche"], [await SaidAsync("/img/entry/e"), await SaidAsync("/img/item/a?w=150"), await SaidAsync("/img/item/a?w=0"), await SaidAsync("/img/item/a?w=grand")]);
        Assert.Contains("min(160,iw)", FakeTool.Asked(_config.Data).Single());
    }

    [Fact]
    public async Task AnImageNeedsTheRightToSeeTheLibrary()
    {
        Item("a", """{"image": "a.jpg"}""");
        Entry("e", "a", "e.mkv", "video");
        Put("srv/a.jpg", "x");
        Account bob = _hub.Add("bob", "Bob");
        _db.Execute("INSERT INTO rights(user_id, lib, view, play, download) VALUES('bob', 'films', 0, 1, 1)");

        Assert.Equal(("403", "403", "404", "401"), ((await SaidAsync("/img/item/a", bob))[..3], (await SaidAsync("/img/entry/e", bob))[..3], (await SaidAsync("/img/item/inconnu", bob))[..3], (await SaidAsync("/img/item/a", null, false))[..3]));
        _db.Execute("UPDATE rights SET view=1");
        Assert.Equal("200 x", await SaidAsync("/img/item/a", bob));
    }

    [Theory]
    [InlineData("/img/item/a", "404 pas d'image")]
    [InlineData("/img/film/12", "404 pas d'affiche")]
    [InlineData("/img/person/12", "404 pas de photo")]
    [InlineData("/img/person/", "400 identifiant de personne invalide : un nombre de 9 chiffres au plus")]
    [InlineData("/img/person/abc", "400 identifiant de personne invalide : un nombre de 9 chiffres au plus")]
    [InlineData("/img/person/1234567890", "400 identifiant de personne invalide : un nombre de 9 chiffres au plus")]
    [InlineData("/img/person/%D9%A1", "400 identifiant de personne invalide : un nombre de 9 chiffres au plus")]
    [InlineData("/img/person/1/2", "404 introuvable")]
    public async Task AMissingImageSaysWhich(string path, string expected)
    {
        Item("a", "{}");

        Assert.Equal(expected, await SaidAsync(path));
    }

    /// <summary>La photo envoyée passe avant celle de TMDB ; un identifiant écrit avec des zéros désigne la même personne.</summary>
    [Fact]
    public async Task APersonHasThePhotoSentThenTheOneOfTmdb()
    {
        Put("tmdb/person-12.jpg", "tmdb");
        Put("tmdb/film-12.jpg", "film");
        Put("tmdb/person-007.jpg", "à zéros");
        Assert.Equal(("200 film", "200 tmdb", "200 tmdb", "200 à zéros"), (await SaidAsync("/img/film/12"), await SaidAsync("/img/person/12"), await SaidAsync("/img/person/%31%32?w=0"), await SaidAsync("/img/person/007")));

        foreach ((string extension, string photo) in new[] { ("webp", "un"), ("png", "deux"), ("jpg", "trois") })
        {
            Put($"people/12.{extension}", photo);
            Assert.Equal($"200 {photo}", await SaidAsync("/img/person/0012"));
        }

        Put("people/12.jpg", "abcd");
        Assert.Equal("\"0fe912406511044c12866f83\"", $"{(await _hub.GetAsync("/img/person/0012")).Headers.ETag}");
    }

    // ---- outils

    private async Task StartAsync(Func<HubConfig, HubConfig> settings)
    {
        _hub = new LocalHub(Images.Map, services =>
        {
            var plain = (HubConfig)services.Single(x => x.ServiceType == typeof(HubConfig)).ImplementationInstance!;
            _config = settings(plain with { Libraries = [new MediaLibrary("films", "Films", "movies", Path.Combine(plain.Data, "srv")), new MediaLibrary("series", "Séries", "shows", Path.Combine(plain.Data, "srv2"))], Ffmpeg = FakeTool.Write(plain.Data, [], 1) });
            _db = new Database(_config.DatabasePath);
            _images = new Images(_config, _db);
            services.AddSingleton(_config).AddSingleton(_db).AddSingleton(_images);
        });
        await _hub.StartAsync();
    }

    private string At(string path) => Path.Combine(_config.Data, path);

    private void Put(string path, string text) => Put(path, Encoding.UTF8.GetBytes(text));

    /// <summary>Un fichier de HUB_DATA, ou de la bibliothèque (srv), daté du 1er janvier 2020.</summary>
    private void Put(string path, byte[] content)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(At(path))!);
        File.WriteAllBytes(At(path), content);
        File.SetLastWriteTimeUtc(At(path), Dated);
    }

    /// <summary>Retire un fichier, et tout le cache avec.</summary>
    private void Forget(string path)
    {
        File.Delete(At(path));
        Reset();
    }

    private void Reset() => Directory.Delete(At("img"), true);

    private string[] Cached() => Names("img");

    private string[] Posters() => Names("posters");

    private string[] Names(string folder) => Directory.Exists(At(folder)) ? [.. Directory.GetFiles(At(folder)).Select(x => Path.GetFileName(x)).Order(StringComparer.Ordinal)] : [];

    private void Item(string id, string meta, string type = "movie", string library = "films") => _db.Execute("INSERT INTO items(id, lib, type, title, sort, meta, added, count) VALUES(@1, @2, @3, 'x', 'x', @4, 5, 1)", id, library, type, meta);

    private void Entry(string id, string item, string path, string kind, string meta = "{}", int? season = null, int? number = null) => _db.Execute("INSERT INTO entries(id, item_id, lib, rel, kind, meta, size, mtime, season, number) VALUES(@1, @2, 'films', @3, @4, @5, 13, 7, @6, @7)", id, item, path, kind, meta, season, number);

    private void Comic(string info, params (string Name, string Text)[] pages)
    {
        Item("a", "{}");
        Entry("e", "a", "a.cbz", "book", $$"""{"format": "cbz", "info": {{info}}}""");
        Zip("srv/a.cbz", pages);
    }

    private void Zip(string path, params (string Name, string Text)[] files)
    {
        using var buffer = new MemoryStream();

        using (var archive = new ZipArchive(buffer, ZipArchiveMode.Create, true))
            foreach ((string name, string text) in files)
            {
                using var writer = new StreamWriter(archive.CreateEntry(name).Open());
                writer.Write(text);
            }

        Put(path, buffer.ToArray());
    }

    /// <summary>Un .mkv qui n'a qu'une jaquette.</summary>
    private static byte[] Mkv(string cover)
    {
        byte[] file = [.. VideoScannerTests.Element([0x46, 0x6E], "cover.jpg"u8.ToArray()), .. VideoScannerTests.Element([0x46, 0x60], "image/jpeg"u8.ToArray()), .. VideoScannerTests.Element([0x46, 0x5C], Encoding.UTF8.GetBytes(cover))];

        return [.. VideoScannerTests.Element([0x1A, 0x45, 0xDF, 0xA3], [1]), .. VideoScannerTests.Element([0x18, 0x53, 0x80, 0x67], VideoScannerTests.Element([0x19, 0x41, 0xA4, 0x69], VideoScannerTests.Element([0x61, 0xA7], file)))];
    }

    private void Choose(string item, string content, string extension)
    {
        using Microsoft.Data.Sqlite.SqliteConnection connection = _db.Open();
        _images.SetPoster(connection, item, Encoding.UTF8.GetBytes(content), extension);
    }

    private void Clear(string item)
    {
        using Microsoft.Data.Sqlite.SqliteConnection connection = _db.Open();
        _images.ClearPoster(connection, item);
    }

    private async Task<string?> ItemAsync(string id) => Text(await _images.GetAsync("item", id, 0, Cancel));

    private static string? Text(ServedImage? image) => image is null ? null : Encoding.UTF8.GetString(image.Data);

    private static (string?, string?) Shown(ServedImage? image) => (Text(image), image?.Mime);

    /// <summary>Le statut et le texte ou l'erreur ; sans compte, celui de l'administrateur.</summary>
    private async Task<string> SaidAsync(string path, Account? caller = null, bool signed = true)
    {
        HttpResponseMessage reply = await _hub.GetAsync(path, caller ?? (signed && _hub.Accounts.Find("chef") is Account chef ? chef : null));
        string text = await reply.Content.ReadAsStringAsync(Cancel);

        return $"{(int)reply.StatusCode} {(reply.IsSuccessStatusCode || text.Length == 0 || text[0] != '{' ? text : JsonNode.Parse(text)!["error"])}";
    }
}
