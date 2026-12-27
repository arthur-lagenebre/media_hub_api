using System.IO.Compression;
using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using MediaHub.Accounts;
using MediaHub.Books;
using MediaHub.Catalog;
using MediaHub.Data;
using Microsoft.Extensions.DependencyInjection;

namespace MediaHub.Tests;

/// <summary>Lire un livre par les routes : ce qui est décrit au liseur, les pages et les fichiers servis depuis l'archive. Bob n'a pas le droit de lire.</summary>
public sealed class BookEndpointsTests : IAsyncLifetime
{
    private const string Png = "\u0089PNG\r\n\u001a\n";
    private const string Container = "<container xmlns='urn:oasis:names:tc:opendocument:xmlns:container'><rootfiles><rootfile full-path='O/livre.opf'/></rootfiles></container>";
    private const string Package = $"<package xmlns='{BookFiles.Opf}'><manifest><item id='a' href='été 1.xhtml' media-type='application/xhtml+xml'/></manifest><spine><itemref idref='a'/></spine></package>";

    private LocalHub _hub = null!;
    private Database _db = null!;
    private Account _alice = null!;
    private Account _bob = null!;
    private string _books = null!;

    public async ValueTask InitializeAsync()
    {
        _hub = new LocalHub(x => x.MapBooks(), services =>
        {
            var plain = (HubConfig)services.Single(x => x.ServiceType == typeof(HubConfig)).ImplementationInstance!;
            _db = new Database(plain.DatabasePath);
            _books = Directory.CreateDirectory(Path.Combine(plain.Data, "Livres")).FullName;
            services.AddSingleton(plain with { Libraries = [new MediaLibrary("livres", "Livres", "books", _books)] }).AddSingleton(_db).AddSingleton<DerivedCache>().AddSingleton<SagaFile>();
        });
        await _hub.StartAsync();
        (_alice, _bob) = (_hub.Add("alice", "Alice"), _hub.Add("bob", "Bob"));
        _db.Execute("INSERT INTO rights(user_id, lib, view, play, download) VALUES('bob', 'livres', 1, 0, 0)");
        _db.Execute("INSERT INTO items(id, lib, type, title, sort, meta) VALUES('s', 'livres', 'book', 'x', 'x', '{}'), ('m', 'livres', 'book', 'x', 'x', '{\"section\": \"Manga\"}')");
        Entry("t1", "s", 1, "cbz");
        Entry("t2", "s", 2, "epub");
        Entry("t3", "s", 3, "pdf");
        Zip("t1", ("10.png", "dix"), ("2.png", Png), ("notes.txt", "x"));
        Zip("t2", ("META-INF/container.xml", Container), ("O/livre.opf", Package), ("O/été 1.xhtml", "<html/>"), ("O/abîmé.xhtml", "<p>"), ("O/style.css", "p{}"), ("O/a%b.txt", "x"));
        File.WriteAllText(Path.Combine(_books, "t3"), "%PDF");
    }

    public ValueTask DisposeAsync() => _hub.DisposeAsync();

    // ---- décrire

    [Fact]
    public async Task AComicSaysItsPages() => Same("""{"id": "t1", "item": "s", "title": "Tome t1", "format": "cbz", "position": 0, "next": {"id": "t2", "title": "Tome t2"}, "file": "/media/t1/file", "pages": 2, "page_url": "/book/t1/page/{n}", "rtl": false}""", await BookAsync("t1"));

    [Fact]
    public async Task AnEpubSaysItsChapters() => Same("""{"id": "t2", "item": "s", "title": "Tome t2", "format": "epub", "position": 0, "next": {"id": "t3", "title": "Tome t3"}, "file": "/media/t2/file", "chapters": ["/book/t2/epub/O/été 1.xhtml"], "toc": []}""", await BookAsync("t2"));

    [Fact]
    public async Task AnotherFormatIsNotReadHere() => Same("""{"id": "t3", "item": "s", "title": "Tome t3", "format": "pdf", "position": 0, "next": null, "file": "/media/t3/file", "readable": false}""", await BookAsync("t3"));

    [Theory]
    [InlineData("m", "", true)]
    [InlineData("m", "No", false)]
    [InlineData("s", "YesAndRightToLeft", true)]
    [InlineData("s", "", false)]
    public async Task AMangaIsReadFromTheRight(string item, string field, bool expected)
    {
        Entry("t", item, 1, "cbz", $$"""{"Manga": "{{field}}"}""");
        Zip("t", ("1.png", Png));

        Assert.Equal(expected, (bool)(await BookAsync("t"))["rtl"]!);
    }

    /// <summary>Un livre fini se rouvre au début.</summary>
    [Fact]
    public async Task ReadingResumesWhereTheCallerStopped()
    {
        _db.Execute("INSERT INTO progress(profile, entry_id, position, done, updated) VALUES('alice', 't1', 7, 0, 1), ('alice', 't2', 7, 1, 1), ('bob', 't3', 7, 0, 1)");

        Assert.Equal((7, 0, 0), (await PositionAsync("t1"), await PositionAsync("t2"), await PositionAsync("t3")));

        async Task<double> PositionAsync(string id) => (double)(await BookAsync(id))["position"]!;
    }

    [Fact]
    public async Task ADamagedBookSaysWhy()
    {
        File.WriteAllText(Path.Combine(_books, "t1"), "pas une archive");
        Zip("t2", ("a.txt", "x"));

        Assert.StartsWith("422 archive illisible : ", await RefusedAsync("/api/book/t1"));
        Assert.StartsWith("422 epub sans .opf lisible : container.xml illisible : ", await RefusedAsync("/api/book/t2"));
        Assert.StartsWith("404 archive illisible : ", await RefusedAsync("/book/t1/page/0"));
    }

    [Fact]
    public async Task ReadingIsRefusedWithoutTheRight()
    {
        foreach (string path in new[] { "/api/book/t1", "/book/t1/page/0", "/book/t2/epub/O/style.css" })
        {
            Assert.StartsWith("403 ", await RefusedAsync(path, _bob));
            Assert.Equal("404 fichier inconnu", await RefusedAsync(path.Replace("/t1", "/x").Replace("/t2", "/x")));
        }

        _db.Execute("UPDATE entries SET kind='audio' WHERE id='t1'");
        Assert.Equal("400 ce fichier n'est pas un livre", await RefusedAsync("/api/book/t1"));
    }

    // ---- les pages

    [Fact]
    public async Task PagesAreServedInOrder()
    {
        HttpResponseMessage first = await _hub.GetAsync("/book/t1/page/0", _alice);

        Assert.Equal((HttpStatusCode.OK, "image/png", "max-age=86400, private"), (first.StatusCode, first.Content.Headers.ContentType!.ToString(), first.Headers.CacheControl!.ToString()));
        Assert.Equal(Encoding.Latin1.GetBytes(Png), await first.Content.ReadAsByteArrayAsync(TestContext.Current.CancellationToken));
        Assert.Equal("dix", await TextAsync("/book/t1/page/1"));
        Assert.Equal("dix", await TextAsync("/book/t1/page/001"));
    }

    [Theory]
    [InlineData("2")]
    [InlineData("4294967296")]
    [InlineData("99999999999999999999")]
    public async Task APageOutsideTheBookIsNotFound(string number) => Assert.Equal("404 page inexistante", await RefusedAsync($"/book/t1/page/{number}"));

    // ---- les fichiers d'un epub

    [Theory]
    [InlineData("O/%C3%A9t%C3%A9%201.xhtml", "application/xhtml+xml; charset=utf-8", "<html/>")]
    [InlineData("O/ab%C3%AEm%C3%A9.xhtml?v=1", "text/html; charset=utf-8", "<p>")]
    [InlineData("O/x/%252E%252E/style.css", "text/css; charset=utf-8", "p{}")]
    [InlineData("O/a%2525b.txt", "text/plain; charset=utf-8", "x")]
    public async Task AFileOfTheEpubIsServedWithoutScripts(string name, string type, string text)
    {
        HttpResponseMessage reply = await _hub.GetAsync($"/book/t2/epub/{name}", _alice);

        Assert.Equal((HttpStatusCode.OK, type, "max-age=86400, private"), (reply.StatusCode, reply.Content.Headers.ContentType!.ToString(), reply.Headers.CacheControl!.ToString()));
        Assert.Contains("script-src 'none'", reply.Headers.GetValues("Content-Security-Policy").Single());
        Assert.Equal(text, await reply.Content.ReadAsStringAsync(TestContext.Current.CancellationToken));
    }

    [Theory]
    [InlineData("absent.css", "404 fichier absent de l'epub")]
    [InlineData("%252E%252E/secret", "404 chemin refusé")]
    [InlineData("", "404 introuvable")]
    public async Task AFileOutsideTheEpubIsNotFound(string name, string expected) => Assert.Equal(expected, await RefusedAsync($"/book/t2/epub/{name}"));

    [Theory]
    [InlineData("<a/>", "application/xhtml+xml", "application/xhtml+xml; charset=utf-8")]
    [InlineData("<a/>", "text/html", "application/xhtml+xml; charset=utf-8")]
    [InlineData("<a>", "text/html", "text/html; charset=utf-8")]
    [InlineData("<a/>", "image/svg+xml", "image/svg+xml; charset=utf-8")]
    [InlineData("<a>", "image/svg+xml", "image/svg+xml; charset=utf-8")]
    [InlineData("<?xml version='1.0'?><a/>", "application/octet-stream", "application/xhtml+xml; charset=utf-8")]
    [InlineData("<?xml version='1.0'?><a>", "application/octet-stream", "text/html; charset=utf-8")]
    [InlineData("<a/>", "application/octet-stream", "application/octet-stream")]
    [InlineData("x", "application/xml", "application/xml; charset=utf-8")]
    [InlineData("x", "text/css", "text/css; charset=utf-8")]
    [InlineData("x", "image/png", "image/png")]
    public void TheTypeFollowsTheContent(string data, string mime, string expected) => Assert.Equal(expected, BookEndpoints.EpubMime(Encoding.UTF8.GetBytes(data), mime));

    // ---- outils

    private void Entry(string id, string item, int number, string format, string info = "{}") => _db.Execute("INSERT INTO entries(id, item_id, lib, rel, kind, title, number, meta) VALUES(@1, @2, 'livres', @1, 'book', @3, @4, @5)", id, item, $"Tome {id}", number, $$"""{"format": "{{format}}", "info": {{info}} }""");

    /// <summary>Le texte est écrit en UTF-8, sauf l'en-tête d'une image.</summary>
    private void Zip(string id, params (string Name, string Text)[] files)
    {
        string path = Path.Combine(_books, id);
        File.Delete(path);
        using ZipArchive archive = ZipFile.Open(path, ZipArchiveMode.Create);

        foreach ((string name, string text) in files)
        {
            using Stream entry = archive.CreateEntry(name).Open();
            entry.Write(text == Png ? Encoding.Latin1.GetBytes(text) : Encoding.UTF8.GetBytes(text));
        }
    }

    private async Task<JsonObject> BookAsync(string id)
    {
        HttpResponseMessage reply = await _hub.GetAsync($"/api/book/{id}", _alice);
        Assert.Equal(HttpStatusCode.OK, reply.StatusCode);

        return await LocalHub.Json(reply);
    }

    private async Task<string> TextAsync(string path) => await (await _hub.GetAsync(path, _alice)).Content.ReadAsStringAsync(TestContext.Current.CancellationToken);

    private async Task<string> RefusedAsync(string path, Account? caller = null)
    {
        HttpResponseMessage reply = await _hub.GetAsync(path, caller ?? _alice);

        return $"{(int)reply.StatusCode} {(await LocalHub.Json(reply))["error"]}";
    }

    private static void Same(string expected, JsonNode given) => Assert.Equal(JsonNode.Parse(expected)!.ToJsonString(), given.ToJsonString());
}
