using System.Text.Json.Nodes;
using MediaHub.Catalog;

namespace MediaHub.Tests;

/// <summary>L'accueil, la recherche et les recommandations, tels qu'un compte les reçoit.</summary>
public sealed class HomeEndpointsTests : IAsyncLifetime
{
    private readonly CatalogHub _hub = new(x => x.MapHome());

    public async ValueTask InitializeAsync() => await _hub.StartAsync();

    public ValueTask DisposeAsync() => _hub.DisposeAsync();

    // ---- les rayons

    [Fact]
    public async Task EachVisibleLibraryHasItsShelf()
    {
        _hub.Item("a", "films", "movie", added: 1);
        _hub.Item("b", "films", "movie", added: 2);
        JsonObject home = await _hub.JsonAsync("/api/home", _hub.Bob);

        Assert.Equal("films musique livres", CatalogHub.Of(home["libraries"]));
        JsonNode films = home["libraries"]![0]!;
        Assert.Equal(("Films", "movies", 2, "b a"), ((string)films["label"]!, (string)films["kind"]!, (int)films["count"]!, CatalogHub.Of(films["recent"])));
        Assert.Equal([true, false, false], home["libraries"]!.AsArray().Select(x => x!.AsObject().ContainsKey("unseen")));
        Assert.Equal("films series musique livres", CatalogHub.Of((await _hub.JsonAsync("/api/home"))["libraries"]));
    }

    [Fact]
    public async Task ShelvesHaveALength()
    {
        foreach (int i in Enumerable.Range(100, 100))
            _hub.Item($"f{i}", "films", "movie", added: i);

        JsonNode films = (await _hub.JsonAsync("/api/home"))["libraries"]![0]!;
        Assert.Equal((100, 48, 96, "f199"), ((int)films["count"]!, films["recent"]!.AsArray().Count, films["unseen"]!.AsArray().Count, (string)films["recent"]![0]!["id"]!));
    }

    [Theory]
    [InlineData("added", "c b")]
    [InlineData("rating", "b c")]
    public async Task NotYetSeenFollowsTheChosenOrder(string order, string expected)
    {
        Films();
        _hub.Keep("prefs:alice", $"{{'home_unseen_sort': '{order}'}}");

        Assert.Equal(expected, CatalogHub.Of((await _hub.JsonAsync("/api/home"))["libraries"]![0]!["unseen"]));
    }

    [Fact]
    public async Task NotYetSeenIsDrawnEachDay()
    {
        Films();
        string expected = string.Join(' ', new[] { "b", "c" }.OrderBy(x => Recommender.DailyRank(Today.Iso, "alice", x), StringComparer.Ordinal));

        Assert.Equal(expected, CatalogHub.Of((await _hub.JsonAsync("/api/home"))["libraries"]![0]!["unseen"]));
    }

    /// <summary>« x » arrive d'un coup : une carte ; « y » reçoit un album de plus ; « z » n'en a qu'un ; un nom inconnu ne se regroupe pas.</summary>
    [Fact]
    public async Task AnArtistWhoArrivesIsOneCard()
    {
        const long Week = 7 * 24 * 3600;
        _hub.Item("x1", "musique", "album", "{'artist_id': 'x'}", grp: "X", added: 1);
        _hub.Item("x2", "musique", "album", "{'artist_id': 'x'}", grp: "X", added: 1 + Week);
        _hub.Item("y1", "musique", "album", "{'artist_id': 'y'}", grp: "Y", added: 2);
        _hub.Item("y2", "musique", "album", "{'artist_id': 'y'}", grp: "Y", added: 3 + Week);
        _hub.Item("z1", "musique", "album", "{'artist_id': 'z'}", grp: "Z", added: 9);
        _hub.Item("v1", "musique", "album", grp: "Various Artists", added: 5);
        _hub.Item("v2", "musique", "album", grp: "Various Artists", added: 6);
        JsonNode music = (await _hub.JsonAsync("/api/home"))["libraries"]![2]!;

        Assert.Equal(("y2 x z1 v2 v1 y1", 7), (CatalogHub.Of(music["recent"]), (int)music["count"]!));
    }

    // ---- reprendre

    [Fact]
    public async Task WhatWasStartedIsResumed()
    {
        _hub.Item("f", "films", "movie");
        _hub.Entry("f1", "f", "films", "video");
        _hub.Item("s", "series", "show");
        _hub.Entry("s1", "s", "series", "video", number: 1);
        _hub.Entry("s2", "s", "series", "video", number: 2, duration: 50);
        _hub.Item("l", "livres", "series");
        _hub.Entry("l1", "l", "livres", "book");
        _hub.Progress("alice", "f1", 20, false, 3);
        _hub.Progress("alice", "s1", 0, true, 2);
        _hub.Progress("alice", "l1", 1, false, 1);
        JsonObject home = await _hub.JsonAsync("/api/home");

        Assert.Equal("f1 s2 l1", CatalogHub.Of(home["continue"]));
        Assert.Equal(("true false true", "20 0 1", "100 50 100", "3 2 1"), (CatalogHub.Of(home["continue"], "resume"), CatalogHub.Of(home["continue"], "position"), CatalogHub.Of(home["continue"], "total"), CatalogHub.Of(home["continue"], "updated")));
        Assert.Equal(("f", null), ((string)home["continue"]![0]!["item"]!["id"]!, home["continue"]![0]!["item"]!["started"]));

        _hub.Db.Execute("UPDATE progress SET duration=70");
        _hub.Progress("alice", "s2", 5, false, 1);
        home = await _hub.JsonAsync("/api/home");
        Assert.Equal(("5", "70 50 70"), ((string)home["continue"]![1]!["position"]!.ToString(), CatalogHub.Of(home["continue"], "total")));
    }

    [Theory]
    [InlineData("f1", 19, false)]                          // trop peu entamé
    [InlineData("f1", 0, true)]                            // un film fini n'a pas de suite
    [InlineData("s2", 0, true)]                            // le dernier épisode
    [InlineData("a1", 50, false)]                          // la musique ne se reprend pas
    public async Task SomeProgressProposesNothing(string entry, double position, bool done)
    {
        _hub.Item("f", "films", "movie");
        _hub.Entry("f1", "f", "films", "video", number: 1);
        _hub.Entry("f2", "f", "films", "video", number: 2);
        _hub.Item("s", "series", "show");
        _hub.Entry("s1", "s", "series", "video", number: 1);
        _hub.Entry("s2", "s", "series", "video", number: 2);
        _hub.Item("a", "musique", "album");
        _hub.Entry("a1", "a", "musique", "audio");
        _hub.Progress("alice", entry, position, done);

        Assert.Empty((await _hub.JsonAsync("/api/home"))["continue"]!.AsArray());
    }

    [Fact]
    public async Task ResumeSkipsWhatIsDoneDismissedOrForbidden()
    {
        _hub.Item("s", "series", "show");
        _hub.Entry("s1", "s", "series", "video", number: 1);
        _hub.Entry("s2", "s", "series", "video", number: 2);
        _hub.Progress("alice", "s1", 0, true, 9);
        _hub.Progress("bob", "s1", 0, true, 9);
        Assert.Equal("s2", CatalogHub.Of((await _hub.JsonAsync("/api/home"))["continue"]));
        Assert.Empty((await _hub.JsonAsync("/api/home", _hub.Bob))["continue"]!.AsArray());

        _hub.Keep("dismiss:alice:s", "8");
        Assert.Equal("s2", CatalogHub.Of((await _hub.JsonAsync("/api/home"))["continue"]));
        _hub.Keep("dismiss:alice:s", "9");
        Assert.Empty((await _hub.JsonAsync("/api/home"))["continue"]!.AsArray());

        _hub.Keep("dismiss:alice:s", "0");
        _hub.Progress("alice", "s2", 0, true, 1);
        Assert.Empty((await _hub.JsonAsync("/api/home"))["continue"]!.AsArray());
    }

    [Fact]
    public async Task ResumeHasALength()
    {
        foreach (int i in Enumerable.Range(10, 26))
        {
            _hub.Item($"f{i}", "films", "movie");
            _hub.Entry($"e{i}", $"f{i}", "films", "video");
            _hub.Progress("alice", $"e{i}", 50, false, i);
        }

        JsonArray cards = (await _hub.JsonAsync("/api/home"))["continue"]!.AsArray();
        Assert.Equal((24, "e35"), (cards.Count, (string)cards[0]!["id"]!));
    }

    // ---- les demandes arrivées

    [Fact]
    public async Task RequestsThatArrivedAreShown()
    {
        _hub.Item("f", "films", "movie", "{'tmdb': 1}");
        _hub.Item("a", "musique", "album", "{'artist_id': 'x'}", grp: "Nom");
        _hub.Item("b", "musique", "album", grp: "Autre");
        _hub.Db.Execute("INSERT INTO requests(id, kind, tmdb, name_key, mbid, title, year, status, created, updated) VALUES(1, 'movie', 1, NULL, NULL, 'Film', '1990', 'added', 0, 5), (2, 'artist', NULL, 'nom', 'm1', 'nom', '', 'added', 0, 4), (3, 'artist', NULL, 'autre', NULL, 'autre', '', 'added', 0, 3)");
        _hub.Db.Execute("INSERT INTO request_users(request_id, user_id, created) VALUES(1, 'alice', 0), (2, 'alice', 0), (3, 'alice', 0)");
        JsonArray ready = (await _hub.JsonAsync("/api/home"))["requests_ready"]!.AsArray();

        Assert.Equal(("1 2 3", "f"), (CatalogHub.Of(ready), (string)ready[0]!["card"]!["id"]!));
        Assert.Equal("""{"id":2,"kind":"artist","title":"nom","year":"","artist":{"lib":"musique","name":"Nom","id":"x"},"mbid":"m1","url":"https://musicbrainz.org/artist/m1"}""", ready[1]!.ToJsonString());
        Assert.Equal("""{"id":3,"kind":"artist","title":"autre","year":"","artist":{"lib":"musique","name":"Autre"}}""", ready[2]!.ToJsonString());

        _hub.Keep("prefs:alice", "{'home_requests': 'hide'}");
        Assert.Empty((await _hub.JsonAsync("/api/home"))["requests_ready"]!.AsArray());
    }

    // ---- chercher

    [Fact]
    public async Task ASearchLooksAtTitlesGroupsAndPeople()
    {
        _hub.Item("a", "films", "movie", "{'actors': ['Étéo Durand']}", title: "L'Été", sort: "z");
        _hub.Item("b", "films", "movie", grp: "Saga d'été");
        _hub.Item("c", "films", "movie");
        _hub.Item("s", "series", "show", title: "Été");
        _hub.Item("m", "musique", "album", "{'credits': [{'name': 'Eté'}, {'name': 'x'}]}");
        JsonObject found = await _hub.JsonAsync("/api/search?q=%20ETE%20");

        Assert.Equal(("films series musique", "b a"), (CatalogHub.Of(found["results"]), CatalogHub.Of(found["results"]![0]!["items"])));
        Assert.Equal("""[{"name":"Étéo Durand","titles":1}]""", found["people"]!.ToJsonString(Http.Reply.Options));
        Assert.Equal("films musique", CatalogHub.Of((await _hub.JsonAsync("/api/search?q=ete", _hub.Bob))["results"]));
    }

    [Theory]
    [InlineData("")]
    [InlineData("?q=%20e%20")]
    [InlineData("?q=introuvable")]
    public async Task AShortOrUnknownTextGivesNothing(string query)
    {
        _hub.Item("a", "films", "movie", title: "Été");

        Assert.Equal("""200 {"results":[],"people":[]}""", await _hub.SaidAsync($"/api/search{query}"));
    }

    [Fact]
    public async Task ASearchHasALength()
    {
        foreach (int i in Enumerable.Range(10, 41))
            _hub.Item($"f{i}", "films", "movie", title: "Le même");

        Assert.Equal(40, (await _hub.JsonAsync("/api/search?q=meme"))["results"]![0]!["items"]!.AsArray().Count);
    }

    // ---- recommander

    [Fact]
    public async Task RecommendationsSayWhy()
    {
        foreach (string director in new[] { "un", "deux" })
        {
            _hub.Item($"aimé_{director}", "films", "movie", $"{{'directors': ['{director}']}}");
            _hub.Opinion("alice", $"aimé_{director}", "up");

            foreach (int i in Enumerable.Range(1, 4))
                _hub.Item($"{director}_{i}", "films", "movie", $"{{'directors': ['{director}']}}");
        }

        foreach (int i in Enumerable.Range(1, 10))
            _hub.Item($"autre_{i}", "films", "movie");

        JsonArray shelves = (await _hub.JsonAsync("/api/recommendations"))["shelves"]!.AsArray();
        Assert.Equal(2, shelves.Count);
        string first = ((string)shelves[0]!["anchor"]!["id"]!)["aimé_".Length..];
        Assert.Equal((4, $$"""[{"kind":"director","value":"{{first}}"}]"""), (shelves[0]!["items"]!.AsArray().Count, shelves[0]!["items"]![0]!["why"]!.ToJsonString()));
        Assert.Empty((await _hub.JsonAsync("/api/recommendations", _hub.Bob))["shelves"]!.AsArray());
    }

    /// <summary>« a » n'est pas aimé, « d » est entamé ; restent « b » et « c ».</summary>
    private void Films()
    {
        _hub.Item("a", "films", "movie");
        _hub.Item("b", "films", "movie", "{'tmdb_rating': {'vote': 8, 'votes': 99}}", added: 1);
        _hub.Item("c", "films", "movie", added: 2);
        _hub.Item("d", "films", "movie");
        _hub.Entry("ed", "d", "films", "video");
        _hub.Progress("alice", "ed", 1, false);
        _hub.Opinion("alice", "a", "down");
        _hub.Opinion("alice", "b", "mid");
    }
}
