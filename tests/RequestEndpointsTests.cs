using System.Text.Json.Nodes;
using MediaHub.Accounts;
using MediaHub.Catalog;
using MediaHub.Data;
using MediaHub.Jobs;
using MediaHub.Media;
using MediaHub.Requests;
using MediaHub.Scan;
using Microsoft.Extensions.DependencyInjection;

namespace MediaHub.Tests;

/// <summary>Les demandes, vues par leurs routes : qui voit quoi, ce qui est refusé, ce qui passe à « added » tout seul. Alice et Bob peuvent demander ; Bob ne voit pas la bibliothèque « autres ».</summary>
public sealed class RequestEndpointsTests : IAsyncLifetime
{
    private const string Mbid = "cc197bad-dc9c-440d-a5b5-d52ba2e14234";
    private const string OtherMbid = "00000000-dc9c-440d-a5b5-d52ba2e14234";
    private const string Forbidden = "403 tu n'as pas le droit de demander des films, des séries ni des artistes";
    private const string Artists = "/musicbrainz.org/ws/2/artist/";

    private FakeWeb _web = null!;
    private LocalHub _hub = null!;
    private HubConfig _config = null!;
    private Database _db = null!;
    private DerivedCache _cache = null!;
    private JobQueue _jobs = null!;
    private Account _chief = null!;
    private Account _alice = null!;
    private Account _bob = null!;

    public async ValueTask InitializeAsync()
    {
        _web = await FakeWeb.StartAsync();
        await StartAsync(x => x);
    }

    public async ValueTask DisposeAsync()
    {
        await StopAsync();
        await _web.DisposeAsync();
    }

    // ---- demander

    [Fact]
    public async Task ARequestIsMadeThenJoined()
    {
        Assert.Equal("""201 {"id": 1, "kind": "movie", "tmdb": 5, "status": "pending", "mine": true}""", await AskAsync(_alice, """{"kind": "movie", "tmdb": 5, "title": "Un film", "year": "2010", "note": "merci"}"""));
        Assert.Equal("""200 {"id": 1, "kind": "movie", "tmdb": 5, "status": "pending", "mine": true}""", await AskAsync(_bob, """{"kind": "movie", "tmdb": 5, "title": "Autre titre", "note": "moi aussi"}"""));
        Assert.StartsWith("200 ", await AskAsync(_bob, """{"kind": "movie", "tmdb": 5, "note": "encore"}"""));
        Assert.Equal("""201 {"id": 2, "kind": "show", "tmdb": 5, "status": "pending", "mine": true}""", await AskAsync(_bob, """{"kind": "show", "tmdb": 5}"""));
        Assert.Equal("""201 {"id": 3, "kind": "artist", "status": "pending", "mine": true}""", await AskAsync(_bob, """{"kind": "artist", "name": "Éric"}"""));

        Assert.Equal(["artist Éric  [bob:]", "show   [bob:]", "movie Un film 2010 [alice:merci bob:moi aussi]"], await AllAsync());
    }

    [Fact]
    public async Task WhatACallerAskedIsListed()
    {
        await AskAsync(_alice, """{"kind": "movie", "tmdb": 5, "title": "Un film", "year": "2010", "note": "merci"}""");
        await AskAsync(_bob, """{"kind": "show", "tmdb": 6, "title": "Une série"}""");
        await AskAsync(_alice, $$"""{"kind": "artist", "name": "Éric", "mbid": "{{Mbid}}"}""");
        _db.Execute("UPDATE requests SET created=id, updated=id * 10");
        _db.Execute("UPDATE request_users SET created=request_id * 100");

        Same($$"""
            [{"id": 3, "kind": "artist", "title": "Éric", "year": "", "status": "pending", "reason": "", "created": 3, "updated": 30, "cover": "", "mbid": "{{Mbid}}", "url": "https://musicbrainz.org/artist/{{Mbid}}", "note": "", "ack": false, "asked": 300, "mine": true},
             {"id": 1, "kind": "movie", "title": "Un film", "year": "2010", "status": "pending", "reason": "", "created": 1, "updated": 10, "tmdb": 5, "cover": "", "url": "https://www.themoviedb.org/movie/5", "note": "merci", "ack": false, "asked": 100, "mine": true}]
            """, await MineAsync(_alice));

        Put("tmdb/film-5.jpg", "x");
        Put("tmdb/6.jpg", "x");
        Assert.Equal(("/img/film/5", "/img/request/2", "https://www.themoviedb.org/tv/6"), ((string)(await MineAsync(_alice))[1]!["cover"]!, (string)(await MineAsync(_bob))[0]!["cover"]!, (string)(await MineAsync(_bob))[0]!["url"]!));
    }

    [Fact]
    public async Task OnlyTheAdministratorSeesWhoAsked()
    {
        await AskAsync(_alice, """{"kind": "movie", "tmdb": 5, "note": "merci"}""");
        await AskAsync(_chief, """{"kind": "movie", "tmdb": 6}""");
        _db.Execute("UPDATE requests SET created=id, updated=id");
        _db.Execute("UPDATE request_users SET created=100");
        _db.Execute("UPDATE requests SET status='declined', reason='non' WHERE id=1");
        _db.Execute("DELETE FROM users WHERE id='alice'");

        Same("""
            [{"id": 2, "kind": "movie", "title": "", "year": "", "status": "pending", "reason": "", "created": 2, "updated": 2, "tmdb": 6, "cover": "", "url": "https://www.themoviedb.org/movie/6", "users": [{"id": "chef", "name": "Chef", "note": "", "created": 100}], "mine": true},
             {"id": 1, "kind": "movie", "title": "", "year": "", "status": "declined", "reason": "non", "created": 1, "updated": 1, "tmdb": 5, "cover": "", "url": "https://www.themoviedb.org/movie/5", "users": [{"id": "alice", "name": "", "note": "merci", "created": 100}], "mine": false}]
            """, await ListAsync("/api/requests", _chief));
        Assert.Equal(["2", "1", ""], [await IdsAsync("pending"), await IdsAsync("declined"), await IdsAsync("added")]);
        Assert.Equal("400 statut inconnu (pending, added ou declined)", await SaidAsync("/api/requests?status=autre", _chief));
        Assert.Equal(["403 réservé à l'administrateur", "403 réservé à l'administrateur"], [await SaidAsync("/api/requests", _bob), await SaidAsync("/api/requests?mine=0", _bob)]);
    }

    [Fact]
    public async Task ARequestNeedsTheRight()
    {
        Account eve = _hub.Add("eve", "Eve");
        const string Body = """{"kind": "movie", "tmdb": 5}""";

        Assert.Equal([Forbidden, Forbidden, Forbidden, Forbidden], [await AskAsync(eve, Body), await AskAsync(eve, "pas du JSON"), await SaidAsync("/api/requests/search?q=a", eve), await SaidAsync("/api/requests/artists", eve)]);
        Assert.StartsWith("201 ", await AskAsync(_chief, Body));
        Assert.StartsWith("400 ", await AskAsync(_alice, "{}"));
    }

    [Fact]
    public async Task ARefusedRequestSaysWhy()
    {
        await AskAsync(_alice, """{"kind": "movie", "tmdb": 5}""");
        await AskAsync(_alice, """{"kind": "artist", "name": "Éric"}""");
        await StatusAsync(1, """{"status": "declined", "reason": " introuvable "}""");
        await StatusAsync(2, """{"status": "declined"}""");

        Assert.Equal(["409 cette demande a été refusée : introuvable", "409 cette demande a été refusée : introuvable", "409 cette demande a été refusée"], [await AskAsync(_bob, """{"kind": "movie", "tmdb": 5}"""), await AskAsync(_alice, """{"kind": "movie", "tmdb": 5}"""), await AskAsync(_bob, """{"kind": "artist", "name": "ERIC"}""")]);
    }

    /// <summary>Seules les demandes en attente comptent ; l'administrateur n'a pas de plafond.</summary>
    [Fact]
    public async Task ACallerHasSoManyRequestsWaiting()
    {
        await RestartAsync(x => x with { RequestMax = 2 });
        await AskAsync(_alice, """{"kind": "movie", "tmdb": 1}""");
        await AskAsync(_alice, """{"kind": "movie", "tmdb": 2}""");
        await AskAsync(_bob, """{"kind": "movie", "tmdb": 3}""");
        await AskAsync(_bob, """{"kind": "movie", "tmdb": 4}""");

        Assert.Equal(["409 trop de demandes en attente (2)", "409 trop de demandes en attente (2)", "409 trop de demandes en attente (2)"], [await AskAsync(_alice, """{"kind": "movie", "tmdb": 5}"""), await AskAsync(_alice, """{"kind": "movie", "tmdb": 3}"""), await AskAsync(_alice, """{"kind": "artist", "name": "Éric"}""")]);
        Assert.StartsWith("200 ", await AskAsync(_alice, """{"kind": "movie", "tmdb": 1}"""));
        await StatusAsync(3, """{"status": "added"}""");
        Assert.StartsWith("200 ", await AskAsync(_alice, """{"kind": "movie", "tmdb": 3}"""));

        foreach (int tmdb in new[] { 6, 7, 8 })
            Assert.StartsWith("201 ", await AskAsync(_chief, $$"""{"kind": "movie", "tmdb": {{tmdb}}}"""));
    }

    // ---- ce que la médiathèque a déjà

    [Fact]
    public async Task WhatIsInTheLibraryIsNotAsked()
    {
        Own();

        Assert.Equal("""409 {"error": "déjà dans la médiathèque", "item": "f"}""", await AskAsync(_alice, """{"kind": "movie", "tmdb": 1}""", true));
        Assert.Equal("""409 {"error": "déjà dans la médiathèque", "item": "s"}""", await AskAsync(_alice, """{"kind": "show", "tmdb": 1}""", true));
        Assert.Equal("""409 {"error": "déjà dans la médiathèque", "artist": {"lib": "musique", "name": "Éric", "id": "fiche"}}""", await AskAsync(_alice, """{"kind": "artist", "name": "ERIC"}""", true));
        Assert.Equal("""409 {"error": "déjà dans la médiathèque", "artist": {"lib": "musique", "name": "Sans fiche"}}""", await AskAsync(_alice, """{"kind": "artist", "name": "Sans fiche"}""", true));
        Assert.StartsWith("201 ", await AskAsync(_alice, """{"kind": "show", "tmdb": 2}""", true));
    }

    /// <summary>Un même nom sous un autre identifiant est un autre artiste ; le bon identifiant suffit, sous un autre nom.</summary>
    [Fact]
    public async Task AnArtistIsKnownByItsIdentifierFirst()
    {
        Own();

        Assert.StartsWith("409 ", await AskAsync(_alice, $$"""{"kind": "artist", "name": "Autre nom", "mbid": "{{Mbid}}"}"""));
        Assert.StartsWith("201 ", await AskAsync(_alice, $$"""{"kind": "artist", "name": "Éric", "mbid": "{{OtherMbid}}"}"""));
        Assert.StartsWith("409 ", await AskAsync(_alice, $$"""{"kind": "artist", "name": "Sans fiche", "mbid": "{{OtherMbid}}"}"""));
    }

    /// <summary>Bob ne voit pas « autres » : sa demande est acceptée, déjà arrivée, sans lui dire où.</summary>
    [Fact]
    public async Task WhatIsHiddenArrivesWithoutItsPlace()
    {
        Own();
        Assert.Equal("""201 {"id": 1, "kind": "movie", "tmdb": 2, "status": "added", "mine": true}""", await AskAsync(_bob, """{"kind": "movie", "tmdb": 2}"""));
        JsonNode hidden = (await MineAsync(_bob))[0]!;
        Assert.Equal(("added", null, ""), ((string)hidden["status"]!, hidden["item"], (string)hidden["cover"]!));

        JsonNode shown = (await ListAsync("/api/requests", _chief))[0]!;
        Assert.Equal(("cache", "/img/item/cache"), ((string)shown["item"]!, (string)shown["cover"]!));
    }

    [Fact]
    public async Task ARequestArrivesWithItsItem()
    {
        await AskAsync(_alice, """{"kind": "movie", "tmdb": 1}""");
        await AskAsync(_alice, """{"kind": "show", "tmdb": 9}""");
        await AskAsync(_alice, """{"kind": "artist", "name": "eric"}""");
        _db.Execute("UPDATE requests SET created=5, updated=5");
        Assert.Equal(3, Store.PendingCount());
        Own();

        Assert.Equal(1, Store.PendingCount());
        JsonArray mine = await MineAsync(_alice);
        Assert.Equal(["added", "pending", "added"], mine.Select(x => (string)x!["status"]!));
        Assert.Equal(("f", "/img/item/f"), ((string)mine[2]!["item"]!, (string)mine[2]!["cover"]!));
        Same("""{"lib": "musique", "name": "Éric", "id": "fiche"}""", mine[0]!["artist"]);
        Assert.Equal((true, 5, true), ((long)mine[0]!["updated"]! > 5, (long)mine[1]!["updated"]!, (long)mine[2]!["updated"]! > 5));
        Assert.Equal(["added", "pending", "added"], _db.Query("SELECT status FROM requests ORDER BY id DESC", x => x.Text("status")));
    }

    [Fact]
    public async Task JoiningARequestGivesItsFirstIdentifier()
    {
        await AskAsync(_alice, """{"kind": "artist", "name": "Éric"}""");
        await AskAsync(_bob, $$"""{"kind": "artist", "name": "eric", "mbid": "{{Mbid}}"}""");
        await AskAsync(_chief, $$"""{"kind": "artist", "name": "eric", "mbid": "{{OtherMbid}}"}""");

        Assert.Equal((Mbid, "Éric"), ((string)(await MineAsync(_alice))[0]!["mbid"]!, (string)(await MineAsync(_alice))[0]!["title"]!));
    }

    // ---- titre et année

    /// <summary>Ce que l'enrichissement sait passe avant TMDB ; une série n'y est pas cherchée.</summary>
    [Theory]
    [InlineData("sagainfo", """{"films": {"5": {"title": "Connu", "year": "2010"}}}""", "Connu 2010")]
    [InlineData("sagainfo", """{"films": {"5": {"title": "Connu"}}}""", "Connu ")]
    [InlineData("sagainfo", """{"films": {"5": {"title": ""}, "6": {"title": "Autre"}}}""", "De TMDB 1999")]
    [InlineData("personinfo:7", """{"films": [{"tmdb": 6, "title": "Autre"}, {"tmdb": 5, "title": ""}, {"tmdb": 5, "title": "Joué", "year": "2011"}]}""", "Joué 2011")]
    [InlineData("personinfo:7", """{"films": [{"tmdb": 55, "title": "Autre"}]}""", "De TMDB 1999")]
    [InlineData("autre", """{"films": [{"tmdb": 5, "title": "Joué"}]}""", "De TMDB 1999")]
    public async Task AFilmHasTheTitleTheServerKnows(string key, string kept, string expected)
    {
        await OnlineAsync();
        _web.Tmdb("movie/5", """{"title": "De TMDB", "release_date": "1999-01-02"}""");
        _db.Execute("INSERT INTO kv(key, value) VALUES(@1, @2)", key, kept);
        await AskAsync(_alice, """{"kind": "movie", "tmdb": 5, "title": "Du corps", "year": "2020"}""");

        Assert.Equal(expected, Titles().Single());
    }

    [Fact]
    public async Task ANewRequestIsDescribedByTmdb()
    {
        await OnlineAsync();
        _web.Tmdb("tv/5", """{"name": "De TMDB", "first_air_date": "1999-01-02", "poster_path": "/a.jpg"}""");
        _web.Answer("/image.tmdb.org/t/p/w342/a.jpg", "affiche");

        Assert.Equal("404 titre inconnu sur TMDB", await AskAsync(_alice, """{"kind": "movie", "tmdb": 5, "title": "x"}"""));
        Assert.Empty(Titles());
        Assert.StartsWith("201 ", await AskAsync(_alice, """{"kind": "show", "tmdb": 5, "title": "x"}"""));
        Assert.Equal(["De TMDB 1999"], Titles());
        await IdleAsync();
        Assert.Equal("200 affiche", await SaidAsync("/img/request/1", _alice));
        Assert.Equal(["Affiches des demandes"], _jobs.Snapshot().Select(x => (string)x!["label"]!));

        _web.Forget();
        await AskAsync(_bob, """{"kind": "show", "tmdb": 5}""");
        await AskAsync(_bob, """{"kind": "artist", "name": "Éric"}""");
        await IdleAsync();
        Assert.Empty(_web.Asked);
        Assert.Single(_jobs.Snapshot());
    }

    /// <summary>Une demande perdue d'avance ne coûte pas d'appel à TMDB.</summary>
    [Fact]
    public async Task ALostRequestDoesNotAskTmdb()
    {
        await RestartAsync(x => x with { TmdbKey = "clé", WebFake = _web.Address, RequestMax = 1 });
        _db.Execute("INSERT INTO requests(kind, tmdb, status, created, updated) VALUES('movie', 5, 'declined', 0, 0), ('movie', 6, 'pending', 0, 0)");
        _db.Execute("INSERT INTO request_users(request_id, user_id, created) VALUES(2, 'alice', 0)");

        Assert.Equal(["409 cette demande a été refusée", "409 trop de demandes en attente (1)"], [await AskAsync(_alice, """{"kind": "movie", "tmdb": 5}"""), await AskAsync(_alice, """{"kind": "movie", "tmdb": 7}""")]);
        Assert.Empty(_web.Asked);
    }

    // ---- retirer, décider, prendre connaissance

    [Fact]
    public async Task ARequestLeavesWithItsLastCaller()
    {
        await AskAsync(_alice, """{"kind": "movie", "tmdb": 5}""");
        await AskAsync(_bob, """{"kind": "movie", "tmdb": 5}""");
        await AskAsync(_bob, """{"kind": "movie", "tmdb": 6}""");

        Assert.Equal(["""200 {"ok": true}""", "404 demande inconnue", "404 demande inconnue"], [await PostAsync("1/delete", _alice), await PostAsync("1/delete", _alice), await PostAsync("9/delete", _alice)]);
        Assert.Equal(["movie   [bob:]", "movie   [bob:]"], await AllAsync());
        await PostAsync("1/delete", _bob);
        Assert.Equal(1, _db.Query("SELECT COUNT(*) AS n FROM requests", x => x.Long("n")).Single());

        await AskAsync(_alice, """{"kind": "movie", "tmdb": 6}""");
        Assert.Equal(["""200 {"ok": true}""", "404 demande inconnue"], [await PostAsync("2/delete", _chief), await PostAsync("2/delete", _chief)]);
        Assert.Equal(0, _db.Query("SELECT COUNT(*) AS n FROM request_users", x => x.Long("n")).Single());
    }

    [Fact]
    public async Task TheAdministratorDecides()
    {
        await AskAsync(_alice, """{"kind": "movie", "tmdb": 5}""");
        await AskAsync(_alice, """{"kind": "movie", "tmdb": 6}""");
        _db.Execute("UPDATE request_users SET ack=1");
        _db.Execute("UPDATE requests SET updated=5");

        Assert.Matches("""^200 \{"id": 1, .*"status": "declined", "reason": "trop vieux", .*"users": \[\{"id": "alice", .*"mine": false\}$""", await StatusAsync(1, """{"status": "declined", "reason": " trop vieux "}"""));
        Assert.Equal([0, 1], _db.Query("SELECT ack FROM request_users ORDER BY request_id", x => x.Long("ack")));
        Assert.NotEqual(5, _db.Query("SELECT updated FROM requests WHERE id=1", x => x.Long("updated")).Single());
        Assert.Contains("\"status\": \"added\", \"reason\": \"\"", await StatusAsync(1, """{"status": "added", "reason": 5}"""));
        Assert.Contains("\"status\": \"pending\"", await StatusAsync(1, """{"status": "pending"}"""));
    }

    [Theory]
    [InlineData("{}", "400 statut inconnu (pending, added ou declined)")]
    [InlineData("""{"status": "autre"}""", "400 statut inconnu (pending, added ou declined)")]
    [InlineData("""{"status": 5}""", "400 statut inconnu (pending, added ou declined)")]
    [InlineData("""{"status": "declined", "reason": 5}""", "400 motif : un texte est attendu")]
    [InlineData("""{"status": "pending"}""", "409 L'élément est déjà dans la médiathèque : la demande ne peut pas rester en attente.")]
    public async Task AWrongDecisionIsRefused(string body, string expected)
    {
        await AskAsync(_alice, """{"kind": "movie", "tmdb": 1}""");
        Own();

        Assert.Equal(expected, await StatusAsync(1, body));
    }

    [Fact]
    public async Task OnlyTheAdministratorDecides()
    {
        await AskAsync(_alice, """{"kind": "movie", "tmdb": 5}""");

        Assert.Equal(["403 réservé à l'administrateur", "404 demande inconnue", "404 demande inconnue"], [await PostAsync("1/status", _alice, """{"status": "added"}"""), await StatusAsync(9, """{"status": "added"}"""), await StatusAsync(9, """{"status": "pending"}""")]);
    }

    [Fact]
    public async Task AnArrivalIsAcknowledgedByWhoAsked()
    {
        await AskAsync(_alice, """{"kind": "movie", "tmdb": 5}""");
        await AskAsync(_bob, """{"kind": "movie", "tmdb": 5}""");

        Assert.Equal(["""200 {"ok": true}""", "404 demande inconnue", "404 demande inconnue"], [await PostAsync("1/ack", _alice), await PostAsync("1/ack", _chief), await PostAsync("2/ack", _alice)]);
        Assert.Equal((true, false), ((bool)(await MineAsync(_alice))[0]!["ack"]!, (bool)(await MineAsync(_bob))[0]!["ack"]!));
    }

    // ---- chercher

    [Fact]
    public async Task ATmdbResultSaysWhatIsKnownOfIt()
    {
        await OnlineAsync();
        _web.Tmdb("search/movie", """{"results": [{"id": 1}, {"id": 2}, {"id": 5}, {"id": 6}, {"id": 7}]}""");
        _web.Tmdb("search/tv", """{"results": [{"id": 5}]}""");
        Own();
        _db.Execute("INSERT INTO requests(kind, tmdb, status, created, updated) VALUES('movie', 5, 'pending', 0, 0), ('movie', 6, 'declined', 0, 0), ('movie', 2, 'pending', 0, 0)");
        _db.Execute("INSERT INTO request_users(request_id, user_id, created) VALUES(1, 'alice', 0), (1, 'bob', 0), (2, 'alice', 0), (3, 'alice', 0)");

        Assert.Equal(["movie 1 item=f", "movie 2 {\"status\": \"added\", \"mine\": false}", "movie 5 {\"status\": \"pending\", \"mine\": true, \"id\": 1}", "movie 6 {\"status\": \"declined\", \"mine\": false}", "movie 7", "show 5"], await FoundAsync("/api/requests/search?q=ab", _bob));
        Assert.Contains("movie 2 item=cache {\"status\": \"added\", \"mine\": false}", await FoundAsync("/api/requests/search?q=ab&kind=movie", _chief));
        Assert.Equal("https://www.themoviedb.org/tv/5", (string)(await ResultsAsync("/api/requests/search?q=ab&kind=show", _bob))[0]!["url"]!);
        Assert.Equal(2, _web.Asked.Length);
    }

    [Fact]
    public async Task ATmdbSearchIsChecked()
    {
        _web.Tmdb("search/movie", "{}");
        Assert.Equal(["400 texte à chercher : de 2 à 100 caractères", "400 sorte de demande inconnue (movie ou show)", "503 la recherche n'est pas configurée sur ce serveur"], [await SaidAsync("/api/requests/search?q=a", _bob), await SaidAsync("/api/requests/search?q=ab&kind=autre", _bob), await SaidAsync("/api/requests/search?q=ab", _bob)]);

        await OnlineAsync();

        for (int i = 0; i < 30; i++)
            Assert.Equal("""200 {"results": []}""", await SaidAsync("/api/requests/search?q=ab&kind=movie", _bob));

        Assert.StartsWith("429 ", await SaidAsync("/api/requests/search?q=ab&kind=movie", _bob));
        Assert.StartsWith("200 ", await SaidAsync("/api/requests/search?q=ab&kind=movie", _alice));
    }

    [Fact]
    public async Task AnArtistResultSaysWhatIsKnownOfIt()
    {
        await OnlineAsync();
        _web.Answer(Artists, $$"""{"artists": [{"id": "{{Mbid}}", "name": "Éric"}, {"id": "{{OtherMbid}}", "name": "ERIC"}, {"id": "{{OtherMbid}}", "name": "Demandé"}, {"id": "{{OtherMbid}}", "name": "Inconnu"}]}""");
        Own();
        await AskAsync(_bob, """{"kind": "artist", "name": "demande"}""");
        JsonArray found = await ResultsAsync("/api/requests/artists?q=a", _bob);

        Same("""{"lib": "musique", "name": "Éric", "id": "fiche"}""", found[0]!["artist"]);
        Assert.Equal($"https://musicbrainz.org/artist/{Mbid}", (string)found[0]!["url"]!);
        Assert.Equal((null, null, null), (found[0]!["request"], found[1]!["artist"], found[3]!["request"]));
        Same("""{"status": "pending", "mine": true, "id": 1}""", found[2]!["request"]);
        Same("""{"status": "pending", "mine": false}""", (await ResultsAsync("/api/requests/artists?q=a", _alice))[2]!["request"]);
    }

    [Fact]
    public async Task AnArtistSearchIsChecked()
    {
        await OnlineAsync();
        _web.Answer(Artists, "{}");

        Assert.Equal(["400 texte à chercher : de 1 à 200 caractères", """200 {"results": []}"""], [await SaidAsync("/api/requests/artists?q=%20", _bob), await SaidAsync("/api/requests/artists?q=a", _bob)]);

        for (int i = 0; i < 29; i++)
            await SaidAsync("/api/requests/artists?q=a", _bob);

        Assert.StartsWith("429 ", await SaidAsync("/api/requests/artists?q=a", _bob));
    }

    // ---- l'affiche d'une demande

    [Fact]
    public async Task APosterIsForThoseWhoAsked()
    {
        await AskAsync(_alice, """{"kind": "show", "tmdb": 5}""");
        await AskAsync(_alice, """{"kind": "movie", "tmdb": 5}""");
        await AskAsync(_alice, """{"kind": "artist", "name": "Éric"}""");
        Put("tmdb/5.jpg", "la série");
        Put("tmdb/film-5.jpg", "le film");

        Assert.Equal(["200 la série", "200 le film", "200 la série", "404 pas d'affiche", "404 pas d'affiche", "404 pas d'affiche"], [await SaidAsync("/img/request/1", _alice), await SaidAsync("/img/request/2", _alice), await SaidAsync("/img/request/1", _chief), await SaidAsync("/img/request/1", _bob), await SaidAsync("/img/request/3", _alice), await SaidAsync("/img/request/9", _chief)]);
    }

    // ---- outils

    private RequestStore Store => new(_config, _db, _cache);

    private async Task StartAsync(Func<HubConfig, HubConfig> settings)
    {
        _hub = new LocalHub(x => x.MapRequests(), services =>
        {
            var plain = (HubConfig)services.Single(x => x.ServiceType == typeof(HubConfig)).ImplementationInstance!;
            MediaLibrary Library(string id, string kind) => new(id, id, kind, Directory.CreateDirectory(Path.Combine(plain.Data, "srv", id)).FullName);

            _config = settings(plain with { Libraries = [Library("films", "movies"), Library("autres", "movies"), Library("series", "shows"), Library("musique", "music")] });
            _db = new Database(_config.DatabasePath);
            _cache = new DerivedCache(_db);
            _jobs = new JobQueue(_config, _db, new DiscordBot(_config), new SagaFile(_config), _cache);
            services.AddSingleton(_config).AddSingleton(_db).AddSingleton(_jobs).AddSingleton(new Images(_config, _db)).AddSingleton(Store).AddSingleton(new TmdbFinder(_config)).AddSingleton(new ArtistFinder(_config));
        });
        await _hub.StartAsync();
        (_chief, _alice, _bob) = (_hub.Add("chef", "Chef", "admin"), _hub.Add("alice", "Alice"), _hub.Add("bob", "Bob"));
        _db.Execute("UPDATE users SET can_request=1");
        _db.Execute("INSERT INTO rights(user_id, lib, view, play, download) VALUES('bob', 'autres', 0, 0, 0)");
        (_chief, _alice, _bob) = (_hub.Accounts.Find("chef")!, _hub.Accounts.Find("alice")!, _hub.Accounts.Find("bob")!);
    }

    private async Task StopAsync()
    {
        await IdleAsync();
        _cache.Dispose();
        await _hub.DisposeAsync();
    }

    private async Task RestartAsync(Func<HubConfig, HubConfig> settings)
    {
        await StopAsync();
        await StartAsync(settings);
    }

    private Task OnlineAsync() => RestartAsync(x => x with { TmdbKey = "clé", WebFake = _web.Address });

    private async Task IdleAsync()
    {
        for (int i = 0; i < 400 && _jobs.Busy(); i++)
            await Task.Delay(50, TestContext.Current.CancellationToken);

        Assert.False(_jobs.Busy());
    }

    /// <summary>Un film visible (1), un film caché à Bob (2), une série (1), et deux artistes.</summary>
    private void Own()
    {
        Item("f", "films", "movie", """{"tmdb": 1}""");
        Item("cache", "autres", "movie", """{"tmdb": 2}""");
        Item("s", "series", "show", """{"tmdb": "1"}""");
        Item("a", "musique", "album", $$"""{"artist_id": "fiche", "artist_mbid": "{{Mbid}}"}""", "Éric");
        Item("b", "musique", "album", "{}", "Sans fiche");
    }

    private void Item(string id, string library, string type, string meta, string group = "") => _db.Execute("INSERT INTO items(id, lib, type, title, sort, meta, grp) VALUES(@1, @2, @3, @1, @1, @4, @5)", id, library, type, meta, group);

    private void Put(string path, string text)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(Path.Combine(_config.Data, path))!);
        File.WriteAllText(Path.Combine(_config.Data, path), text);
    }

    private List<string> Titles() => _db.Query("SELECT title, year FROM requests ORDER BY id", x => $"{x.Text("title")} {x.Text("year")}");

    private Task<string> AskAsync(Account caller, string body, bool whole = false) => SendAsync("/api/requests", caller, body, whole);

    private Task<string> StatusAsync(int id, string body) => PostAsync($"{id}/status", _chief, body);

    private Task<string> PostAsync(string action, Account caller, string body = "{}") => SendAsync($"/api/requests/{action}", caller, body);

    private async Task<string> SendAsync(string path, Account caller, string body, bool whole = false) => await SaidAsync(await _hub.PostAsync(path, body, caller), whole);

    private async Task<string> SaidAsync(string path, Account caller) => await SaidAsync(await _hub.GetAsync(path, caller));

    /// <summary>Le statut, puis le JSON, le texte, ou le seul motif d'un refus sauf avec `whole`.</summary>
    private static async Task<string> SaidAsync(HttpResponseMessage reply, bool whole = false)
    {
        string text = await reply.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);

        if (text.StartsWith('{'))
        {
            JsonObject json = JsonNode.Parse(text)!.AsObject();
            text = json["error"] is JsonNode error && !whole ? (string)error! : StoredJson.Dump(json);
        }

        return $"{(int)reply.StatusCode} {text}";
    }

    private Task<JsonArray> MineAsync(Account caller) => ListAsync("/api/requests?mine=1", caller);

    private async Task<JsonArray> ListAsync(string path, Account caller) => (await LocalHub.Json(await _hub.GetAsync(path, caller)))["requests"]!.AsArray();

    private async Task<JsonArray> ResultsAsync(string path, Account caller) => (await LocalHub.Json(await _hub.GetAsync(path, caller)))["results"]!.AsArray();

    private async Task<string> IdsAsync(string status) => string.Join(' ', (await ListAsync($"/api/requests?status={status}", _chief)).Select(x => $"{x!["id"]}"));

    /// <summary>Chaque demande que voit l'administrateur, avec ses demandeurs et leurs messages.</summary>
    private async Task<string[]> AllAsync() => [.. (await ListAsync("/api/requests", _chief)).Select(x => $"{x!["kind"]} {x["title"]} {x["year"]} [{string.Join(' ', x["users"]!.AsArray().Select(y => $"{y!["id"]}:{y["note"]}"))}]")];

    /// <summary>Chaque résultat, avec l'élément qu'on a et la demande qui en est faite.</summary>
    private async Task<string[]> FoundAsync(string path, Account caller) => [.. (await ResultsAsync(path, caller)).Select(x => $"{x!["kind"]} {x["tmdb"]}{(x["item"] is JsonNode item ? $" item={item}" : "")}{(x["request"] is JsonNode mark ? $" {StoredJson.Dump(mark)}" : "")}")];

    private static void Same(string expected, JsonNode? given) => Assert.Equal(StoredJson.Dump(JsonNode.Parse(expected)), StoredJson.Dump(given));
}
