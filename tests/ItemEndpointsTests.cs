using System.Text.Json.Nodes;
using MediaHub.Catalog;

namespace MediaHub.Tests;

/// <summary>La fiche d'un élément et les caractéristiques d'un fichier.</summary>
public sealed class ItemEndpointsTests : IAsyncLifetime
{
    private const string Mbid = "0383dadf-2a4e-4d10-a46a-e9e041da8eb3";

    private readonly CatalogHub _hub = new(x => x.MapItem());

    public async ValueTask InitializeAsync() => await _hub.StartAsync();

    public ValueTask DisposeAsync() => _hub.DisposeAsync();

    // ---- la fiche

    [Fact]
    public async Task AFilmIsDescribed()
    {
        _hub.Item("f", "films", "movie", "{'tmdb': 'movie/5', 'tagged': true, 'directors': ['Un'], 'writers': [], 'label': '', 'status': null, 'units': 0, 'doubts': false, 'secret': 'x'}");
        _hub.Entry("e", "f", "films", "video", "{'format': 'mkv', 'label': 'VF', 'sub': 'x', 'info': {'date': '1990', 'artist': 'x', 'PageCount': 5}}", probe: "{'video': {'width': 1920, 'height': 1080}}");
        _hub.Progress("alice", "e", 5, false);
        JsonObject sheet = await _hub.JsonAsync("/api/item/f");

        Assert.Equal(["id", "type", "title", "year", "grp", "n", "letter", "added", "genres", "cover", "library", "summary", "tagged", "resume", "directors", "tmdb", "units", "doubts", "links", "entries"], sheet.Select(x => x.Key));
        Assert.Equal(("""{"id":"films","label":"Films","kind":"movies"}""", true, "e"), (sheet["library"]!.ToJsonString(), (bool)sheet["tagged"]!, (string)sheet["resume"]!));
        Assert.Equal("""[{"label":"TMDB","url":"https://www.themoviedb.org/movie/5"}]""", sheet["links"]!.ToJsonString());
        Assert.Equal("""{"id":"e","kind":"video","title":"Titre e","summary":"","season":null,"disc":null,"number":null,"duration":100,"size":5,"format":"mkv","label":"VF","sub":"x","file":"/media/e/file","image":"/img/entry/e","date":"1990","progress":{"position":5,"duration":0,"done":false,"updated":1},"quality":"fullhd","hdr":false,"audio":[],"subs":[]}""", sheet["entries"]![0]!.ToJsonString());
    }

    [Fact]
    public async Task AnUnknownOrHiddenItemIsRefused()
    {
        _hub.Item("s", "series", "show");
        _hub.Entry("e", "s", "series", "video");

        Assert.Equal("404 élément inconnu", await _hub.SaidAsync("/api/item/x"));
        Assert.StartsWith("403 ", await _hub.SaidAsync("/api/item/s", _hub.Bob));
        Assert.Equal("404 fichier inconnu", await _hub.SaidAsync("/api/entry/x"));
        Assert.StartsWith("403 ", await _hub.SaidAsync("/api/entry/e", _hub.Bob));
    }

    [Theory]
    [InlineData("movie", "'tmdb': 'TV/5'", "https://www.themoviedb.org/tv/5")]
    [InlineData("movie", "'tmdb': ' 5 '", "https://www.themoviedb.org/movie/5")]
    [InlineData("show", "'tmdb': 5", "https://www.themoviedb.org/tv/5")]
    [InlineData("show", "'tmdb': '', 'tmdb_pinned': 6", "https://www.themoviedb.org/tv/6")]
    [InlineData("show", "'tmdb': 'x'", null)]
    [InlineData("series", "'tmdb': 5", null)]
    [InlineData("album", $"'mbid': '{Mbid}'", $"https://musicbrainz.org/release/{Mbid}")]
    [InlineData("album", "'mbid': 'x'", null)]
    [InlineData("album", "'tmdb': 5", null)]
    public async Task AnItemLinksToItsPage(string type, string meta, string? expected)
    {
        _hub.Item("a", "films", type, $"{{{meta}}}");

        Assert.Equal(expected, (string?)(await _hub.JsonAsync("/api/item/a"))["links"]?[0]!["url"]);
    }

    /// <summary>Le dernier entamé ; sinon le premier qui n'est pas vu ; sinon le premier.</summary>
    [Fact]
    public async Task TheFileToPlayDependsOnProgress()
    {
        _hub.Item("s", "series", "show");
        Assert.Null(await ResumeAsync());

        foreach (int i in Enumerable.Range(1, 3))
            _hub.Entry($"e{i}", "s", "series", "video", number: i);

        Assert.Equal("e1", await ResumeAsync());
        _hub.Progress("alice", "e1", 0, true);
        Assert.Equal("e2", await ResumeAsync());
        _hub.Progress("alice", "e2", 5, false, 2);
        _hub.Progress("alice", "e3", 5, false, 3);
        Assert.Equal("e3", await ResumeAsync());
        _hub.Db.Execute("UPDATE progress SET position=0");
        Assert.Equal("e2", await ResumeAsync());
        _hub.Db.Execute("UPDATE progress SET done=1, position=5");
        Assert.Equal("e1", await ResumeAsync());

        async Task<string?> ResumeAsync() => (string?)(await _hub.JsonAsync("/api/item/s"))["resume"];
    }

    [Fact]
    public async Task AShowHasSeasons()
    {
        _hub.Item("s", "series", "show", "{'seasons': [{'n': 1}]}");
        _hub.Item("v", "series", "show");
        _hub.Entry("e1", "s", "series", "video", season: 1, probe: "{'video': {'width': 1920, 'height': 1080}}");
        _hub.Entry("e2", "s", "series", "video", probe: "{'video': {'width': 1920, 'height': 1080}}");
        _hub.Entry("e3", "s", "series", "video", season: 2);
        _hub.Keep("tmdb-pin:s", "5");
        (JsonObject full, JsonObject bare) = (await _hub.JsonAsync("/api/item/s"), await _hub.JsonAsync("/api/item/v"));

        Assert.Equal(("""[{"n":1}]""", true), (full["seasons"]!.ToJsonString(), (bool)full["pinned"]!));
        Assert.Equal("""{"1":{"quality":"fullhd","hdr":false,"audio":[],"subs":[]}}""", full["season_badges"]!.ToJsonString());
        Assert.Equal(("[]", false, false), (bare["seasons"]!.ToJsonString(), bare.ContainsKey("pinned"), bare.ContainsKey("season_badges")));
    }

    [Fact]
    public async Task AnAlbumTakesTheCorrectedNameOfItsArtist()
    {
        _hub.Item("a", "musique", "album", "{'artist_id': 'x', 'artist': 'Vieux'}", grp: "Vieux");
        _hub.Entry("e1", "a", "musique", "audio", "{'info': {'artist': 'Vieux', 'artists': [{'name': 'Vieux'}]}}", number: 1);
        _hub.Entry("e2", "a", "musique", "audio", "{'info': {'artist': 'Vieux feat. Y'}}", number: 2);
        _hub.Keep("artistedit:musique:x", "{'name': 'Neuf'}");
        _hub.Keep("edit:musique:a", "{'title': 'x'}");
        JsonObject sheet = await _hub.JsonAsync("/api/item/a", _hub.Chief);

        Assert.Equal(("Neuf", "Neuf", 2, """["title"]"""), ((string)sheet["grp"]!, (string)sheet["artist"]!, (int)sheet["tracks_total"]!, sheet["edited"]!.ToJsonString()));
        Assert.Equal(["Neuf", "Vieux feat. Y"], sheet["entries"]!.AsArray().Select(x => (string)x!["artist"]!));
        Assert.False(sheet["entries"]![0]!.AsObject().ContainsKey("image"));
        Assert.Equal("""[{"name":"Vieux"}]""", sheet["entries"]![0]!["artists"]!.ToJsonString());
        Assert.False((await _hub.JsonAsync("/api/item/a")).ContainsKey("edited"));
    }

    [Fact]
    public async Task ABookSaysItsPages()
    {
        _hub.Item("l", "livres", "series");
        _hub.Entry("e", "l", "livres", "book", "{'info': {'PageCount': 50, 'date': '1990'}}");
        JsonNode book = (await _hub.JsonAsync("/api/item/l"))["entries"]![0]!;

        Assert.Equal((50, false), ((int)book["pages"]!, book.AsObject().ContainsKey("date")));
    }

    // ---- les sagas d'un film

    [Fact]
    public async Task AFilmShowsItsSagas()
    {
        _hub.Item("a", "films", "movie", "{'tmdb': 1}", grp: "Saga", year: "1990");
        _hub.Item("b", "films", "movie", "{'tmdb': 2}", grp: "Saga", year: "1980");
        _hub.Item("c", "films", "movie", "{'tmdb': 3}", year: "1970");
        Sagas("""[{"name": "Mienne", "films": [9, 1, 3]}, {"name": "Autre", "films": [3, 2]}, {"name": "Seule", "films": [1]}]""");
        JsonObject sheet = await _hub.JsonAsync("/api/item/a");

        Assert.Equal(("b a", "1 2"), (CatalogHub.Of(sheet["saga"]), CatalogHub.Of(sheet["saga"], "part")));
        Assert.Equal("Saga Mienne", CatalogHub.Of(sheet["sagas"], "name"));
        Assert.Equal(("a c", "2 3", false), (CatalogHub.Of(sheet["sagas"]![1]!["films"]), CatalogHub.Of(sheet["sagas"]![1]!["films"], "part"), sheet["sagas"]![1]!.AsObject().ContainsKey("missing")));

        _hub.Keep("sagainfo", "{'films': {'9': {'title': 'Neuf', 'date': '2000-01-01'}}, 'collections': {'Saga': {'films': [1, 9, 2]}}}");
        sheet = await _hub.JsonAsync("/api/item/a");
        Assert.Equal(("a b", "1 3"), (CatalogHub.Of(sheet["saga"]), CatalogHub.Of(sheet["saga"], "part")));
        Assert.Equal(["2", "1"], sheet["sagas"]!.AsArray().Select(x => CatalogHub.Of(x!["missing"], "rank")));
    }

    /// <summary>Une saga composée à la main du même nom que l'étiquette la remplace ; une saga d'un seul film ne se montre pas.</summary>
    [Fact]
    public async Task ASagaIsShownOnce()
    {
        _hub.Item("a", "films", "movie", "{'tmdb': 1}", grp: "Saga");
        JsonObject alone = await _hub.JsonAsync("/api/item/a");
        Assert.Equal(("a", false), (CatalogHub.Of(alone["saga"]), alone.ContainsKey("sagas")));

        _hub.Item("b", "films", "movie", "{'tmdb': 2}");
        Sagas("""[{"name": "Saga", "films": [2, 1]}]""");
        Assert.Equal("b a", CatalogHub.Of((await _hub.JsonAsync("/api/item/a"))["sagas"]!.AsArray().Single()!["films"]));
    }

    // ---- un fichier

    [Fact]
    public async Task AFileSaysWhatFfprobeSaw()
    {
        _hub.Item("a", "films", "movie");
        _hub.Entry("e", "a", "films", "video", probe: "{'container': 'matroska', 'bitrate': 5, 'video': {'width': 10}, 'audio': [{'lang': 'fre', 'codec': 'aac'}, {'lang': 'klingon'}, {'lang': 5}, 'x'], 'subs': null, 'secret': 1}");
        _hub.Entry("n", "a", "films", "video", "{'format': 'mp4'}");

        Assert.Equal("""{"id":"e","item":"a","kind":"video","name":"e.MKV","size":5,"duration":100,"format":"mkv","container":"matroska","bitrate":5,"video":{"width":10},"audio":[{"lang":"fr","codec":"aac"},{"lang":"klingon"},{"lang":""},"x"],"subs":null}""", (await _hub.JsonAsync("/api/entry/e")).ToJsonString());
        Assert.Equal("""{"id":"n","item":"a","kind":"video","name":"n.MKV","size":5,"duration":100,"format":"mp4"}""", (await _hub.JsonAsync("/api/entry/n")).ToJsonString());
    }

    [Fact]
    public async Task AWebmSaysItsContainer()
    {
        _hub.Item("a", "films", "show");
        _hub.Entry("e", "a", "films", "video", probe: "{'container': 'mkv', 'video': {'codec': 'vp9'}, 'audio': [{'codec': 'opus'}]}");
        Assert.Equal("mkv", (string)(await _hub.JsonAsync("/api/entry/e"))["container"]!);

        _hub.Db.Execute("UPDATE entries SET rel='Dossier/e.webm' WHERE id='e'");
        JsonObject sheet = await _hub.JsonAsync("/api/entry/e");
        Assert.Equal(("webm", "webm"), ((string)sheet["container"]!, (string)sheet["format"]!));
    }

    private void Sagas(string sagas) => File.WriteAllText(Path.Combine(_hub.Config.Data, "sagas.json"), $$"""{"sagas": {{sagas}} }""");
}
