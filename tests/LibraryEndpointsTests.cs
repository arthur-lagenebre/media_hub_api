using System.Text.Json.Nodes;
using MediaHub.Catalog;

namespace MediaHub.Tests;

/// <summary>La grille d'une bibliothèque : filtres, tris, pages, et ce que chaque sorte de bibliothèque ajoute.</summary>
public sealed class LibraryEndpointsTests : IAsyncLifetime
{
    private readonly CatalogHub _hub = new(x => x.MapLibrary());

    public async ValueTask InitializeAsync() => await _hub.StartAsync();

    public ValueTask DisposeAsync() => _hub.DisposeAsync();

    // ---- les films

    [Theory]
    [InlineData("", "a b c d")]
    [InlineData("sort=title", "a b c d")]
    [InlineData("sort=inconnu", "a b c d")]
    [InlineData("sort=added", "c b a d")]
    [InlineData("sort=year", "c b a d")]
    [InlineData("sort=year-asc", "a b c d")]
    [InlineData("sort=part", "a c b d")]
    [InlineData("sort=rating", "c a b d")]
    [InlineData("sort=my-rating", "d b c a")]
    [InlineData("filter=todo", "c d")]
    [InlineData("filter=unseen", "c d")]
    [InlineData("filter=progress", "b")]
    [InlineData("filter=done", "a")]
    [InlineData("genre=Rire", "a b")]
    [InlineData("genre=rire", "")]
    [InlineData("q=%20ETE%20", "b")]
    [InlineData("q=saga", "a b")]
    [InlineData("group=Saga", "a b")]
    [InlineData("group=saga", "")]
    [InlineData("offset=1&limit=2", "b c")]
    [InlineData("offset=-5&limit=0", "a")]
    [InlineData("offset=99", "")]
    [InlineData("offset=x&limit=1", "a b c d")]
    [InlineData("section=x&view=artists", "a b c d")]
    public async Task FilmsAreFilteredAndSorted(string query, string expected)
    {
        FourFilms();

        Assert.Equal(expected, CatalogHub.Of((await _hub.JsonAsync($"/api/library/films?{query}"))["items"]));
    }

    [Fact]
    public async Task TheGridSaysWhatItHolds()
    {
        FourFilms();
        JsonObject page = await _hub.JsonAsync("/api/library/films?q=saga&genre=Rire&limit=1");

        Assert.Equal("""{"id":"films","label":"Films","kind":"movies"}""", page["library"]!.ToJsonString());
        Assert.Equal((2, 0), ((int)page["total"]!, (int)page["offset"]!));
        Assert.Equal("""[["Drame",1],["Rire",2]]""", page["genres"]!.ToJsonString());
        Assert.Equal(["library", "total", "offset", "items", "genres"], page.Select(x => x.Key));
        Assert.Equal("""{"id":"a","type":"movie","title":"a","year":"1990","grp":"Saga","n":1,"letter":"X","added":5,"genres":["Rire"],"cover":"/img/item/a","tmdb_rating":7,"tmdb_votes":30,"seen":1,"started":0,"quality":"fullhd","hdr":true,"rating":"down"}""", page["items"]![0]!.ToJsonString());
    }

    [Fact]
    public async Task ARareGenreStaysInTheMenuWhenItIsAsked()
    {
        string genres = string.Join(',', Enumerable.Range(10, 61).Select(x => $"'g{x}'"));
        _hub.Item("a", "films", "movie", genres: $"[{genres}]");
        _hub.Item("b", "films", "movie", genres: "['zut', 'g70']");

        JsonArray plain = (await _hub.JsonAsync("/api/library/films"))["genres"]!.AsArray();
        JsonArray asked = (await _hub.JsonAsync("/api/library/films?genre=zut"))["genres"]!.AsArray();
        Assert.Equal((60, 61, "zut"), (plain.Count, asked.Count, (string)asked[^1]![0]!));
        Assert.Contains("""["g70",2]""", plain.ToJsonString());
    }

    [Fact]
    public async Task AWrongRequestIsRefused()
    {
        Assert.Equal("400 filtre inconnu : vu", await _hub.SaidAsync("/api/library/films?filter=vu"));
        Assert.Equal("400 ce filtre n'existe pas pour la musique", await _hub.SaidAsync("/api/library/musique?filter=done"));
        Assert.Equal("404 bibliothèque inconnue", await _hub.SaidAsync("/api/library/absente"));
        Assert.StartsWith("403 ", await _hub.SaidAsync("/api/library/series", _hub.Bob));
        Assert.StartsWith("200 ", await _hub.SaidAsync("/api/library/series"));
    }

    // ---- les sagas

    [Fact]
    public async Task ASagaIsOneCard()
    {
        FourFilms();
        JsonObject page = await _hub.JsonAsync("/api/library/films?sagas=1");

        Assert.Equal((3, 1, 4), ((int)page["total"]!, (int)page["sagas"]!, (int)page["films"]!));
        JsonNode saga = page["items"]!.AsArray().Single(x => (string)x!["type"]! == "saga")!;
        Assert.Equal(("Saga", 2, 1, 1), ((string)saga["title"]!, (int)saga["n"]!, (int)saga["seen"]!, (int)saga["started"]!));
        Assert.Equal("""["/img/item/a","/img/item/b"]""", saga["cover_urls"]!.ToJsonString());
        Assert.Equal("Saga", CatalogHub.Of((await _hub.JsonAsync("/api/library/films?sagas=1&filter=progress"))["items"], "title"));
        Assert.Equal("d c Saga", CatalogHub.Of((await _hub.JsonAsync("/api/library/films?sagas=1&sort=my-rating"))["items"], "title"));
        Assert.Equal("Saga", CatalogHub.Of((await _hub.JsonAsync("/api/library/films?sagas=1&q=ete"))["items"], "title"));
        Assert.Equal("Saga c d", CatalogHub.Of((await _hub.JsonAsync("/api/library/films?sagas=1&sort=part"))["items"], "title"));
        Assert.Equal("a b", CatalogHub.Of((await _hub.JsonAsync("/api/library/films?sagas=1&group=Saga"))["items"]));
    }

    [Fact]
    public async Task ASagaSeenWholeIsDone()
    {
        FourFilms();
        _hub.Progress("bob", "ea", 0, true);
        _hub.Progress("bob", "eb", 0, true);
        _hub.Progress("bob", "eb2", 0, true);

        JsonObject page = await _hub.JsonAsync("/api/library/films?sagas=1&filter=done", _hub.Bob);
        Assert.Equal(("Saga", 2, null), (CatalogHub.Of(page["items"], "title"), (int)page["items"]![0]!["seen"]!, page["items"]![0]!["started"]));
    }

    /// <summary>« Saga » a trois films chez TMDB, dont un qu'on n'a pas ; « Mienne », composée à la main, en a un pas encore sorti.</summary>
    [Fact]
    public async Task MissingFilmsAreNumbered()
    {
        FourFilms();
        _hub.Keep("sagainfo", "{'films': {'9': {'title': 'Neuf', 'date': '2000-01-01'}, '8': {'title': 'Huit', 'date': '2999-01-01'}}, 'collections': {'Saga': {'films': [2, 9, 1]}}}");
        File.WriteAllText(Path.Combine(_hub.Config.Data, "sagas.json"), """{"sagas": [{"name": "Mienne", "films": [8, 3, 1]}]}""");
        _hub.Db.Execute("INSERT INTO requests(id, kind, tmdb, title, status, created, updated) VALUES(1, 'movie', 9, 'Neuf', 'pending', 0, 0)");
        _hub.Db.Execute("INSERT INTO request_users(request_id, user_id, created) VALUES(1, 'alice', 0)");

        JsonObject tagged = await _hub.JsonAsync("/api/library/films?group=Saga&sort=part");
        Assert.Equal(("b a", "1 3"), (CatalogHub.Of(tagged["items"]), CatalogHub.Of(tagged["items"], "part")));
        Assert.Equal("""[{"tmdb":9,"title":"Neuf","year":"","rank":2,"cover":"","ignorable":true,"request":{"status":"pending","mine":true,"id":1}}]""", tagged["missing"]!.ToJsonString());

        JsonObject custom = await _hub.JsonAsync("/api/library/films?group=Mienne&sort=part");
        Assert.Equal(("c a", "2 3"), (CatalogHub.Of(custom["items"]), CatalogHub.Of(custom["items"], "part")));
        Assert.Equal("""[{"tmdb":8,"title":"Huit","year":"","rank":1,"cover":"","coming":true}]""", custom["missing"]!.ToJsonString());
        Assert.Equal("a c", CatalogHub.Of((await _hub.JsonAsync("/api/library/films?q=mienne"))["items"]));
    }

    [Fact]
    public async Task WithoutTmdbPartsFollowTheReleases()
    {
        FourFilms();
        JsonObject page = await _hub.JsonAsync("/api/library/films?group=Saga&sort=part&offset=1");

        Assert.Equal(("b", "2", false), (CatalogHub.Of(page["items"]), CatalogHub.Of(page["items"], "part"), page.ContainsKey("missing")));
    }

    // ---- la musique et les livres

    [Fact]
    public async Task AlbumsAreSortedByArtist()
    {
        Albums();
        JsonObject page = await _hub.JsonAsync("/api/library/musique?sort=added");

        Assert.Equal("m3 m2 m1 m5 m4", CatalogHub.Of(page["items"]));
        Assert.Equal((3, 3, 1, 1, false), ((int)page["artists"]!, (int)page["albums"]!, (int)page["eps"]!, (int)page["singles"]!, page.ContainsKey("sections")));
    }

    [Fact]
    public async Task ArtistsAreOneCardEach()
    {
        Albums();
        JsonObject page = await _hub.JsonAsync("/api/library/musique?view=artists");

        Assert.Equal((3, 3, 3), ((int)page["total"]!, (int)page["artists"]!, (int)page["albums"]!));
        Assert.Equal("""{"id":"x","lib":"musique","type":"artist","title":"Abba","n":2,"letter":"A","added":2,"album":"m3"}""", page["items"]![0]!.ToJsonString());
        Assert.Equal("Abba", CatalogHub.Of((await _hub.JsonAsync("/api/library/musique?view=artists&q=m2"))["items"], "title"));

        _hub.Keep("artistedit:musique:x", "{'name': 'Zorro'}");
        Assert.Equal("Bob Zorro Artiste inconnu", CatalogHub.Of((await _hub.JsonAsync("/api/library/musique?view=artists"))["items"], "title"));
    }

    [Fact]
    public async Task BooksHaveSections()
    {
        _hub.Item("a", "livres", "series", "{'section': 'Zines', 'missing': [{'numbers': [1, 2]}, {'numbers': [5]}], 'stack': ['t1', 't2', 't3']}", grp: "Z");
        _hub.Item("b", "livres", "series", "{'section': 'BD'}", grp: "A");
        _hub.Item("c", "livres", "series", grp: "b");
        _hub.Item("d", "livres", "series", "{'section': 'Manga'}", grp: "b");
        _hub.Item("e", "livres", "series", "{'section': 'BD'}", grp: "c");
        JsonObject page = await _hub.JsonAsync("/api/library/livres");

        Assert.Equal("""[["Manga",1],["BD",2],["Zines",1],["Autres",1]]""", page["sections"]!.ToJsonString());
        Assert.Equal("b c d e a", CatalogHub.Of(page["items"]));
        Assert.Equal((3, """["/img/item/a","/img/entry/t1","/img/entry/t2"]"""), ((int)page["items"]![4]!["missing"]!, page["items"]![4]!["cover_urls"]!.ToJsonString()));
        Assert.Equal("c", CatalogHub.Of((await _hub.JsonAsync("/api/library/livres?section=Autres"))["items"]));
        Assert.Equal("a b c d e", CatalogHub.Of((await _hub.JsonAsync("/api/library/livres?sort=my-rating"))["items"]));
    }

    // ---- outils

    /// <summary>« a » est vu, « b » (deux fichiers) à moitié ; « c » et « d » n'ont pas été ouverts.</summary>
    private void FourFilms()
    {
        _hub.Item("a", "films", "movie", "{'tmdb': 1, 'tmdb_rating': {'vote': 7, 'votes': 30}}", grp: "Saga", year: "1990", genres: "['Rire']", added: 5);
        _hub.Item("b", "films", "movie", "{'tmdb': 2, 'date': '1991-05-01'}", title: "Été", grp: "Saga", year: "1991", genres: "['Rire', 'Drame']", added: 6, count: 2);
        _hub.Item("c", "films", "movie", "{'tmdb': 3, 'date': '1991-02-01', 'tmdb_rating': {'vote': 7, 'votes': 40}}", year: "1991", added: 6, sort: "ca");
        _hub.Item("d", "films", "movie", added: 1);
        _hub.Entry("ea", "a", "films", "video", probe: "{'video': {'width': 1920, 'height': 1080, 'hdr': true}}");
        _hub.Entry("eb", "b", "films", "video");
        _hub.Entry("eb2", "b", "films", "video");
        _hub.Progress("alice", "ea", 0, true);
        _hub.Progress("alice", "eb", 0, true);
        _hub.Opinion("alice", "a", "down");
        _hub.Opinion("alice", "b", "mid");
        _hub.Opinion("alice", "d", "up");
        _hub.Opinion("bob", "c", "up");
    }

    private void Albums()
    {
        _hub.Item("m1", "musique", "album", "{'release_types': ['EP']}", grp: "Bob", year: "1980");
        _hub.Item("m2", "musique", "album", "{'artist_id': 'x', 'release_types': ['live']}", grp: "Abba", year: "1990", added: 2);
        _hub.Item("m3", "musique", "album", "{'artist_id': 'x', 'release_types': ['single']}", grp: "Abba", year: "1980");
        _hub.Item("m4", "musique", "album");
        _hub.Item("m5", "musique", "album", grp: "Bob");
    }
}
