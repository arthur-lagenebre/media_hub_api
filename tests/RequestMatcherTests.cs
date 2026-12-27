using System.Net;
using MediaHub.Catalog;
using MediaHub.Data;
using Microsoft.Data.Sqlite;

namespace MediaHub.Tests;

/// <summary>Rapprocher ce qui est demandé de ce que la médiathèque a.</summary>
public sealed class RequestMatcherTests : IDisposable
{
    private readonly string _folder = Directory.CreateTempSubdirectory("media-hub-api-").FullName;
    private readonly HubConfig _config;
    private readonly Database _db;
    private readonly DerivedCache _cache;
    private readonly SqliteConnection _connection;

    public RequestMatcherTests()
    {
        _config = new HubConfig([new MediaLibrary("films", "Films", "movies", ""), new MediaLibrary("series", "Séries", "shows", ""), new MediaLibrary("musique", "Musique", "music", "")], _folder, IPAddress.Loopback, 0, false);
        _db = new Database(_config.DatabasePath);
        _db.Prepare(TextWriter.Null);
        _cache = new DerivedCache(_db);
        _connection = _db.Open();
        Item("f1", "films", "movie", """{"tmdb": "movie/1"}""");
        Item("s1", "series", "show", """{"tmdb": 5}""");
        Item("s2", "series", "show", """{"tmdb_pinned": 6}""");
        _db.Execute("INSERT INTO entries(id, item_id, lib, rel, kind, meta) VALUES('e1', 's1', 'series', 'a', 'video', '{\"info\": {\"tmdb\": \"movie/2\"}}'), ('e2', 's1', 'series', 'b', 'video', '{\"info\": {\"tmdb\": \"tv/7\", \"x\": \"movie/9\"}}'), ('e3', 's1', 'series', 'c', 'video', '{\"info\": {\"tmdb\": \"movie/2\"}}')");
    }

    public void Dispose()
    {
        _connection.Dispose();
        _cache.Dispose();
        SqliteConnection.ClearAllPools();
        Directory.Delete(_folder, true);
    }

    [Theory]
    [InlineData("movie", "1", "f1 films")]
    [InlineData("movie", "2", "s1 series")]
    [InlineData("movie", "9", null)]
    [InlineData("show", "5", "s1 series")]
    [InlineData("show", "6", "s2 series")]
    [InlineData("show", "1", null)]
    public void AFilmOrAShowIsFoundByItsNumber(string kind, string key, string? expected) => Assert.Equal(expected, Matcher().Find(kind, key, null, null) is { } place ? $"{place.Id} {place.Library}" : null);

    [Fact]
    public void OnlyVisibleLibrariesAnswer()
    {
        Assert.Null(Matcher().Find("movie", "1", null, ["series"]));
        Assert.NotNull(Matcher().Find("movie", "1", null, ["films"]));
    }

    /// <summary>« Nom » est connu sous l'identifiant m1 ; « Autre » n'en a pas ; « Vieux » a été renommé « Neuf » et porte l'identifiant choisi.</summary>
    [Fact]
    public void AnArtistIsFoundByIdentifierThenByName()
    {
        Item("a1", "musique", "album", """{"artist_id": "x", "artist_mbid": "M1"}""", "Nom");
        Item("a2", "musique", "album", """{"artist_id": "x"}""", "Nom");
        Item("a3", "musique", "album", "{}", "Autre");
        Item("a4", "musique", "album", """{"artist_id": "z", "artist_mbid": "m9"}""", "Vieux");
        Item("a5", "musique", "album", "{}");
        _db.Execute("INSERT INTO kv(key, value) VALUES('artistedit:musique:z', @1)", """{"name": "Neuf", "mbid": "0383dadf-2a4e-4d10-a46a-e9e041da8eb3"}""");

        Assert.Equal("x Nom", Artist("nom", null));
        Assert.Equal("x Nom", Artist("rien", "m1"));
        Assert.Null(Artist("nom", "m2"));
        Assert.Equal("x Nom", Artist("nom", ""));
        Assert.Equal(" Autre", Artist("autre", "m2"));
        Assert.Equal("z Neuf", Artist("vieux", null));
        Assert.Equal("z Neuf", Artist("neuf", null));
        Assert.Equal("z Neuf", Artist("rien", "0383dadf-2a4e-4d10-a46a-e9e041da8eb3"));
        Assert.Null(Artist("rien", "m9"));
        Assert.Null(Artist("", null));

        string? Artist(string name, string? mbid) => Matcher().Find("artist", name, mbid, null) is { } place ? $"{place.Id} {place.Name}" : null;
    }

    [Fact]
    public void ARequestThatArrivedIsMarked()
    {
        Request(1, "movie", 1, "pending", "alice", "bob");
        Request(2, "movie", 3, "pending", "bob");
        Request(3, "movie", 4, "declined", "alice");
        Request(4, "show", 5, "pending", "alice");

        Dictionary<long, RequestMark> marks = Matcher().FilmMarks("alice");
        Assert.Equal(new() { [1] = new("added", true, 1), [3] = new("pending", false, null), [4] = new("declined", true, 3) }, marks);
        Assert.Equal(["1 added True", "2 pending False", "3 declined False", "4 pending False"], _db.Query("SELECT id, status, updated>0 AS dated FROM requests ORDER BY id", x => $"{x.Long("id")} {x.Text("status")} {x.Flag("dated")}"));
    }

    [Fact]
    public void ArrivalsNotYetSeenAreGiven()
    {
        Request(1, "movie", 1, "added", "alice", "bob");
        Request(2, "show", 5, "pending", "alice");
        Request(3, "movie", 77, "added", "alice");
        Request(4, "movie", 2, "added", "bob");

        Assert.Equal(["2 s1", "1 f1"], Arrived(null));
        Assert.Equal(["1 f1"], Arrived(["films"]));
        _db.Execute("UPDATE request_users SET ack=1 WHERE request_id=1");
        Assert.Equal(["2 s1"], Arrived(null));

        IEnumerable<string> Arrived(HashSet<string>? visible) => Matcher().Arrived("alice", visible).Select(x => $"{x.Request.Id} {x.Place.Id}");
    }

    [Fact]
    public void OwnedFilmsIncludeThoseOfShows()
    {
        Assert.Equal([1, 2], OwnedFilms.In(_connection, _config.Libraries).Order());
        Assert.Empty(OwnedFilms.In(_connection, [_config.Libraries[2]]));
    }

    private RequestMatcher Matcher() => new(_config, _cache, _connection);

    private void Item(string id, string library, string type, string meta, string grp = "") => _db.Execute("INSERT INTO items(id, lib, type, title, sort, grp, meta) VALUES(@1, @2, @3, 'x', 'x', @4, @5)", id, library, type, grp, meta);

    private void Request(long id, string kind, long tmdb, string status, params string[] accounts)
    {
        _db.Execute("INSERT INTO requests(id, kind, tmdb, title, year, status, created, updated) VALUES(@1, @2, @3, 'x', '', @4, 0, 0)", id, kind, tmdb, status);

        foreach (string account in accounts)
            _db.Execute("INSERT INTO request_users(request_id, user_id, created, ack) VALUES(@1, @2, 0, 0)", id, account);
    }
}
