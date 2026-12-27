using System.Diagnostics;
using System.Net;
using System.Text.Json.Nodes;
using MediaHub.Data;
using MediaHub.Requests;
using MediaHub.Scan;

namespace MediaHub.Tests;

/// <summary>Ce que le serveur demande à TMDB et à MusicBrainz pour les demandes : cadence, mémoire, résultats écartés, échecs qui ne disent jamais la clé, affiches. Un faux service sur la boucle locale répond.</summary>
public sealed class RequestSearchTests : IAsyncLifetime
{
    private const string Key = "0123456789abcdef";
    private const string Unreachable = "TMDB ne répond pas, réessaie plus tard";
    private const string NoMusicBrainz = "MusicBrainz ne répond pas : tu peux envoyer le nom tel quel";
    private const string Mbid = "cc197bad-dc9c-440d-a5b5-d52ba2e14234";
    private const string Movies = "/api.themoviedb.org/3/search/movie";
    private const string Artists = "/musicbrainz.org/ws/2/artist/";

    private readonly string _folder = Directory.CreateTempSubdirectory("media-hub-api-").FullName;

    private FakeWeb _web = null!;
    private HubConfig _config = null!;
    private TmdbFinder _finder = null!;
    private ArtistFinder _artists = null!;

    public async ValueTask InitializeAsync()
    {
        _web = await FakeWeb.StartAsync();
        _config = new HubConfig([new MediaLibrary("films", "Films", "movies", "")], _folder, IPAddress.Loopback, 0, true) { TmdbKey = Key, WebFake = _web.Address };
        (_finder, _artists) = (new TmdbFinder(_config), new ArtistFinder(_config));
    }

    public async ValueTask DisposeAsync()
    {
        await _web.DisposeAsync();
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        Directory.Delete(_folder, true);
    }

    // ---- cadence et mémoire

    [Fact]
    public void AnAccountSearchesThirtyTimesAMinute()
    {
        var pace = new Pace();

        for (int i = 0; i < 30; i++)
            pace.Take("alice");

        RequestError refused = Assert.Throws<RequestError>(() => pace.Take("alice"));
        Assert.Equal(429, refused.Status);
        Assert.Matches(@"\Atrop de recherches : réessaie dans (5[0-9]|60) s\z", refused.Message);
        pace.Take("bob");
    }

    /// <summary>Oublier les vieux comptes n'oublie pas les recherches encore dans la minute.</summary>
    [Fact]
    public void ManyAccountsDoNotForgetTheCount()
    {
        var pace = new Pace();

        for (int i = 0; i < 30; i++)
            pace.Take("alice");

        for (int i = 0; i < 1100; i++)
            pace.Take($"{i}");

        Assert.Throws<RequestError>(() => pace.Take("alice"));
    }

    [Fact]
    public void TwoHundredAnswersAreKept()
    {
        var memo = new Memo<string>();

        for (int i = 0; i < 200; i++)
            memo.Put($"{i}", $"réponse {i}");

        Assert.Equal(("réponse 0", "réponse 199", null), (memo.Get("0"), memo.Get("199"), memo.Get("200")));
        memo.Put("0", "nouvelle");
        memo.Put("200", "la dernière");
        Assert.Equal(("nouvelle", null, "réponse 2", "la dernière"), (memo.Get("0"), memo.Get("1"), memo.Get("2"), memo.Get("200")));
    }

    // ---- texte et sortes

    [Theory]
    [InlineData("ab", "ab")]
    [InlineData("  a b\t", "a b")]
    [InlineData("été", "été")]
    [InlineData("\U0001F600\U0001F600", "\U0001F600\U0001F600")]
    [InlineData(null, null)]
    [InlineData("", null)]
    [InlineData("a", null)]
    [InlineData("a ", null)]
    [InlineData("a\u200b\u0001\u00a0", null)]
    [InlineData("\U0001F600", null)]
    public void ASearchNeedsUsefulCharacters(string? text, string? expected) => Assert.Equal(expected ?? "400 refus", Said(() => SearchText.Bounded(text, 2, 100, "refus")));

    [Fact]
    public void ASearchHasABoundedLength()
    {
        string longest = string.Concat(Enumerable.Repeat("\U0001F600", 100));

        Assert.Equal(longest, Said(() => SearchText.Bounded($" {longest} ", 2, 100, "refus")));
        Assert.Equal("400 refus", Said(() => SearchText.Bounded(longest + "a", 2, 100, "refus")));
    }

    [Theory]
    [InlineData(null, "movie show")]
    [InlineData("movie", "movie")]
    [InlineData("show", "show")]
    [InlineData("artist", "400 sorte de demande inconnue (movie ou show)")]
    [InlineData("", "400 sorte de demande inconnue (movie ou show)")]
    public void FilmsAndShowsAreSearched(string? kind, string expected) => Assert.Equal(expected, Said(() => string.Join(' ', TmdbFinder.Kinds(kind))));

    [Fact]
    public void TheSearchNeedsAKey() => Assert.Equal((true, false), (_finder.Configured, new TmdbFinder(_config with { TmdbKey = "" }).Configured));

    // ---- chercher dans TMDB

    [Fact]
    public void FilmsComeBeforeShows()
    {
        _web.Tmdb("search/movie", """{"results": [{"id": 2, "title": "Un film", "release_date": "2010-07-16", "overview": "Résumé", "name": "non"}]}""");
        _web.Tmdb("search/tv", """{"results": [{"id": 1, "name": "Une série", "first_air_date": "2001-02-03", "title": "non"}, {"id": 9007199254740991}]}""");

        Same("""[{"kind": "movie", "tmdb": 2, "title": "Un film", "year": "2010", "date": "2010-07-16", "overview": "Résumé"}, {"kind": "show", "tmdb": 1, "title": "Une série", "year": "2001", "date": "2001-02-03", "overview": ""}, {"kind": "show", "tmdb": 9007199254740991, "title": "", "year": "", "date": "", "overview": ""}]""", _finder.Search("Été & co", ["movie", "show"]));
        Assert.Equal([$"{Movies}?query=%C3%89t%C3%A9%20%26%20co&api_key={Key}&language=fr-FR", $"/api.themoviedb.org/3/search/tv?query=%C3%89t%C3%A9%20%26%20co&api_key={Key}&language=fr-FR"], _web.Asked);
        Assert.False(Directory.Exists(Path.Combine(_folder, "tmdb-cache")));
    }

    /// <summary>La mémoire sert le même texte sans regarder la casse, sorte par sorte ; changer un résultat rendu ne la change pas.</summary>
    [Fact]
    public void AnAnswerIsAskedOnce()
    {
        _web.Tmdb("search/movie", """{"results": [{"id": 2}]}""");
        _web.Tmdb("search/tv", "{}");
        _finder.Search("Straße", ["movie"])[0]["tmdb"] = 5;

        Assert.Equal(2, (long)Assert.Single(_finder.Search("STRASSE", ["movie", "show"]))["tmdb"]!);
        _finder.Search("strasse", ["show"]);
        Assert.Equal([Movies, "/api.themoviedb.org/3/search/tv"], _web.Asked.Select(x => x.Split('?')[0]));
    }

    [Theory]
    [InlineData("""{"id": 0}""")]
    [InlineData("""{"id": -1}""")]
    [InlineData("""{"id": 9007199254740992}""")]
    [InlineData("""{"id": 5.0}""")]
    [InlineData("""{"id": "5"}""")]
    [InlineData("""{"id": true}""")]
    [InlineData("""{"title": "Sans identifiant"}""")]
    [InlineData("""{"id": 5, "adult": true}""")]
    [InlineData("[]")]
    [InlineData("null")]
    public void AStrangeResultIsLeftOut(string result)
    {
        _web.Tmdb("search/movie", $$"""{"results": [{{result}}, {"id": 7, "adult": 1}]}""");

        Assert.Equal(7, (long)Assert.Single(_finder.Search("ab", ["movie"]))["tmdb"]!);
    }

    [Theory]
    [InlineData("""{"results": {}}""")]
    [InlineData("""{"results": null}""")]
    [InlineData("[]")]
    [InlineData("null")]
    public void AnAnswerWithoutResultsIsEmpty(string answer)
    {
        _web.Tmdb("search/movie", answer);

        Assert.Empty(_finder.Search("ab", ["movie"]));
    }

    [Fact]
    public void TenResultsAreGivenWithAShortSummary()
    {
        string overview = string.Concat(Enumerable.Repeat("\U0001F600", 301));
        IEnumerable<string> films = Enumerable.Range(1, 11).Select(x => $$"""{"id": {{x}}, "title": 5, "overview": "{{overview}}", "release_date": "{{(x == 1 ? "2010" : "2010-07-1a")}}"}""");
        _web.Tmdb("search/movie", $$"""{"results": [{{string.Join(',', films)}}]}""");
        List<JsonObject> found = _finder.Search("ab", ["movie"]);

        Assert.Equal(Enumerable.Range(1, 10).Select(x => (long)x), found.Select(x => (long)x["tmdb"]!));
        Assert.All(found, x => Assert.Equal(("", "", "", overview[..600]), ((string)x["title"]!, (string)x["year"]!, (string)x["date"]!, (string)x["overview"]!)));
    }

    /// <summary>Le motif ne dit rien de TMDB ; un échec n'est pas gardé, et rend la place qu'il avait prise.</summary>
    [Theory]
    [InlineData(500, "", "502 " + Unreachable)]
    [InlineData(429, "", "502 " + Unreachable)]
    [InlineData(400, "", "502 " + Unreachable)]
    [InlineData(401, "", "502 " + Unreachable)]
    [InlineData(200, "pas du JSON", "502 " + Unreachable)]
    [InlineData(404, "", "404 titre inconnu sur TMDB")]
    public void AFailureOfTmdbIsSaidWithoutTheKey(int status, string body, string expected)
    {
        _web.Tmdb("search/movie", body, status);

        for (int i = 0; i < 3; i++)
            Assert.Equal(expected, Said(() => $"{_finder.Search("ab", ["movie"]).Count}"));

        Assert.Equal(3, _web.Asked.Length);
        _web.Tmdb("search/movie", """{"results": [{"id": 1}]}""");
        Assert.Single(_finder.Search("ab", ["movie"]));
    }

    [Fact]
    public async Task TwoCallsAtMostAreMadeAtOnce()
    {
        _web.Tmdb("search/movie", """{"results": [{"id": 1}]}""");
        _web.Tmdb("movie/5", """{"title": "T"}""");
        await _web.Gate.WaitAsync(TestContext.Current.CancellationToken);
        Task<string>[] running = [.. new[] { "ab", "cd" }.Select(x => Task.Run(() => Said(() => $"{_finder.Search(x, ["movie"]).Count}")))];
        Assert.True(SpinWait.SpinUntil(() => _web.Asked.Length == 2, 8000));

        Assert.Equal("503 le serveur est occupé, réessaie dans un instant", Said(() => _finder.Details("movie", 5, null).Title));
        _web.Gate.Release();
        Assert.Equal(["1", "1"], await Task.WhenAll(running));
        Assert.Equal("T", Said(() => _finder.Details("movie", 5, null).Title));
    }

    // ---- la fiche d'un titre

    [Theory]
    [InlineData("movie", "movie/5", """{"title": " Un film ", "name": "non", "release_date": "2010-07-16"}""", "Un film (2010)")]
    [InlineData("show", "tv/5", """{"name": "Une série", "title": "non", "first_air_date": "2001-02-03"}""", "Une série (2001)")]
    [InlineData("movie", "movie/5", """{"title": "Un film", "release_date": "2010-07"}""", "Un film ()")]
    [InlineData("movie", "movie/5", """{"title": "Un film", "adult": true}""", "404 titre inconnu sur TMDB")]
    [InlineData("movie", "movie/5", """{"title": " "}""", "404 titre inconnu sur TMDB")]
    [InlineData("movie", "movie/5", """{"title": 5}""", "404 titre inconnu sur TMDB")]
    [InlineData("movie", "movie/5", "[]", "404 titre inconnu sur TMDB")]
    [InlineData("movie", "tv/5", """{"title": "Un film"}""", "404 titre inconnu sur TMDB")]
    public void ATitleIsDescribedByTmdb(string kind, string path, string sheet, string expected)
    {
        _web.Tmdb(path, sheet);

        Assert.Equal(expected, Said(() => _finder.Details(kind, 5, null) is (string title, string year) ? $"{title} ({year})" : ""));
    }

    [Fact]
    public void ALongTitleIsCut()
    {
        _web.Tmdb("movie/5", $$"""{"title": "{{new string('a', 201)}}"}""");

        Assert.Equal(new string('a', 200), _finder.Details("movie", 5, null).Title);
    }

    /// <summary>Un titre connu n'est plus demandé à TMDB, mais compte quand même dans la cadence.</summary>
    [Fact]
    public void AskingForATitleCountsAsASearch()
    {
        _web.Tmdb("movie/5", """{"title": "T"}""");

        for (int i = 0; i < 30; i++)
            _finder.Details("movie", 5, "alice");

        Assert.Single(_web.Asked);
        Assert.StartsWith("429 ", Said(() => _finder.Details("movie", 5, "alice").Title));
        Assert.Equal("T", _finder.Details("movie", 5, null).Title);
    }

    // ---- chercher un artiste

    [Fact]
    public void AnArtistIsFoundInMusicBrainz()
    {
        _web.Answer(Artists, $$"""{"artists": [{"id": "{{Mbid.ToUpperInvariant()}}", "name": " Éric ", "type": " Person ", "country": "FR", "disambiguation": "{{new string('d', 201)}}", "life-span": {"begin": "1993-05-21", "end": "2001"} }, {"id": "{{Mbid}}", "name": "Autre", "type": 5, "life-span": {"begin": "93", "end": null} }, {"id": "{{Mbid}}", "name": "Sans dates", "life-span": []}]}""");

        Same($$"""[{"mbid": "{{Mbid}}", "name": "Éric", "type": "Person", "country": "FR", "disambiguation": "{{new string('d', 200)}}", "begin": "1993", "end": "2001"}, {"mbid": "{{Mbid}}", "name": "Autre", "type": "", "country": "", "disambiguation": "", "begin": "", "end": ""}, {"mbid": "{{Mbid}}", "name": "Sans dates", "type": "", "country": "", "disambiguation": "", "begin": "", "end": ""}]""", _artists.Search("""Éric "le\grand" """));
        Assert.Equal([$"{Artists}?query=artist%3A%22%C3%89ric%20%20le%20grand%20%20%22%20OR%20alias%3A%22%C3%89ric%20%20le%20grand%20%20%22&limit=10&fmt=json"], _web.Asked);
    }

    [Theory]
    [InlineData("""{"id": "cc197bad", "name": "Éric"}""")]
    [InlineData("""{"name": "Éric"}""")]
    [InlineData("""{"id": "MBID"}""")]
    [InlineData("""{"id": "MBID", "name": 5}""")]
    [InlineData("""{"id": "MBID", "name": "Various Artists"}""")]
    [InlineData("""{"id": "MBID", "name": " "}""")]
    [InlineData("5")]
    public void AnArtistNobodyCouldAskForIsLeftOut(string artist)
    {
        _web.Answer(Artists, $$"""{"artists": [{{artist.Replace("MBID", Mbid)}}, {"id": "{{Mbid}}", "name": "Bon"}]}""");

        Assert.Equal("Bon", (string)Assert.Single(_artists.Search("a"))["name"]!);
    }

    [Fact]
    public void TenArtistsAreGivenAndRemembered()
    {
        IEnumerable<string> artists = Enumerable.Range(1, 11).Select(x => $$"""{"id": "{{Mbid}}", "name": "Artiste {{x}}"}""");
        _web.Answer(Artists, $$"""{"artists": [{"id": "non"}, {{string.Join(',', artists)}}]}""");
        _artists.Search("Éric")[0]["name"] = "changé";
        List<JsonObject> found = _artists.Search("éRIC");

        Assert.Equal(Enumerable.Range(1, 10).Select(x => $"Artiste {x}"), found.Select(x => (string)x["name"]!));
        Assert.Single(_web.Asked);
    }

    /// <summary>MusicBrainz refuse plus d'une requête par seconde.</summary>
    [Fact]
    public void ArtistSearchesAreSpaced()
    {
        _web.Answer(Artists, """{"artists": {}}""");
        long start = Stopwatch.GetTimestamp();

        Assert.Empty(_artists.Search("un"));
        Assert.Empty(_artists.Search("deux"));
        Assert.InRange(Stopwatch.GetElapsedTime(start).TotalSeconds, 1.05, 30);
    }

    [Theory]
    [InlineData(503, "")]
    [InlineData(404, "")]
    [InlineData(200, "pas du JSON")]
    [InlineData(200, "[]")]
    public void AFailureOfMusicBrainzIsSaid(int status, string body)
    {
        _web.Answer(Artists, body, status);
        Assert.Equal($"502 {NoMusicBrainz}", Said(() => $"{_artists.Search("a").Count}"));

        _web.Answer(Artists, "{}");
        Assert.Equal(status == 200 && body == "[]" ? $"502 {NoMusicBrainz}" : "0", Said(() => $"{_artists.Search("a").Count}"));
    }

    [Fact]
    public async Task OneArtistSearchRunsAtOnce()
    {
        _web.Answer(Artists, "{}");
        await _web.Gate.WaitAsync(TestContext.Current.CancellationToken);
        Task<string> running = Task.Run(() => Said(() => $"{_artists.Search("un").Count}"));
        Assert.True(SpinWait.SpinUntil(() => _web.Asked.Length == 1, 8000));

        Assert.Equal("503 la recherche d'artistes est occupée : tu peux envoyer le nom tel quel", Said(() => $"{_artists.Search("deux").Count}"));
        _web.Gate.Release();
        Assert.Equal("0", await running);
        Assert.Single(_web.Asked);
    }

    // ---- les affiches des demandes

    [Fact]
    public void PostersOfTheRequestsAreFetched()
    {
        Database db = Base();
        Asked(db, "movie", 1, "Arrivé", 1);
        Asked(db, "movie", 2, "Déjà là", 2);
        Asked(db, "movie", 3, "Refusé", 3, "declined");
        Asked(db, "movie", 4, "Sans", 4);
        Asked(db, "movie", 5, "En panne", 5);
        Asked(db, "movie", 6, "Bon", 6, "added");
        Asked(db, "show", 6, "Bonne", 7);
        Asked(db, "show", 1, "Étrange", 8);
        db.Execute("INSERT INTO requests(kind, name_key, title, created, updated) VALUES('artist', 'eric', 'Éric', 9, 9)");
        db.Execute("""INSERT INTO items(id, lib, type, title, sort, meta) VALUES('f', 'films', 'movie', 'x', 'x', '{"tmdb": 1}')""");
        Directory.CreateDirectory(Path.Combine(_folder, "tmdb"));
        File.WriteAllText(Path.Combine(_folder, "tmdb", "film-2.jpg"), "déjà");
        _web.Tmdb("movie/4", """{"poster_path": null}""");
        _web.Tmdb("movie/6", """{"poster_path": "/film.jpg"}""");
        _web.Tmdb("tv/6", """{"poster_path": "/serie.webp"}""");
        _web.Tmdb("tv/1", """{"poster_path": "/../autre.jpg"}""");
        _web.Answer("/image.tmdb.org/t/p/w342/film.jpg", "affiche du film");
        _web.Answer("/image.tmdb.org/t/p/w342/serie.webp", "affiche de la série");
        List<string> log = [];

        Same("""{"saved": 2, "failed": 1, "without": 2}""", Fetch(db, log));
        Assert.Equal(["  sans affiche sur TMDB : Étrange", "  échec : En panne (TmdbError)", "  sans affiche sur TMDB : Sans", "2 affiche(s) téléchargée(s), 2 sans affiche sur TMDB, 1 échec(s)."], log);
        Assert.Equal(["6.jpg", "film-2.jpg", "film-6.jpg"], Directory.GetFiles(Path.Combine(_folder, "tmdb")).Select(x => Path.GetFileName(x)).Order(StringComparer.Ordinal));
        Assert.Equal(("affiche de la série", "affiche du film"), (File.ReadAllText(Path.Combine(_folder, "tmdb", "6.jpg")), File.ReadAllText(Path.Combine(_folder, "tmdb", "film-6.jpg"))));

        _web.Forget();
        Fetch(db, log);
        Assert.Equal(3, _web.Asked.Length);
    }

    [Fact]
    public void FiftyPostersAreAskedAtOnce()
    {
        Database db = Base();

        for (int i = 1; i <= 52; i++)
        {
            Asked(db, "movie", i, $"{i}", i);
            _web.Tmdb($"movie/{i}", "{}");
        }

        List<string> log = [];
        Same("""{"saved": 0, "failed": 0, "without": 50}""", Fetch(db, log));
        Assert.Equal(("  sans affiche sur TMDB : 52", "  sans affiche sur TMDB : 3", "2 affiche(s) laissée(s) pour la prochaine fois."), (log[0], log[49], log[50]));
    }

    [Fact]
    public void ARefusedKeyStopsTheTask()
    {
        Database db = Base();
        Asked(db, "movie", 1, "Un", 1);
        Asked(db, "movie", 2, "Deux", 2);
        _web.Tmdb("movie/2", "", 401);

        Assert.Equal("clé TMDB refusée par l'API", Assert.Throws<InvalidOperationException>(() => Fetch(db, [])).Message);
        Assert.Single(_web.Asked);
    }

    [Fact]
    public void WithoutAKeyNoPosterIsAsked()
    {
        List<string> log = [];
        _config = _config with { TmdbKey = "" };

        Same("""{"saved": 0, "failed": 0, "without": 0}""", Fetch(Base(), log));
        Assert.Equal(["Pas de clé TMDB : aucune affiche demandée."], log);
        Assert.Empty(_web.Asked);
    }

    // ---- outils

    private Database Base()
    {
        var db = new Database(_config.DatabasePath);
        db.Prepare(TextWriter.Null);

        return db;
    }

    private static void Asked(Database db, string kind, int tmdb, string title, int created, string status = "pending") => db.Execute("INSERT INTO requests(kind, tmdb, title, status, created, updated) VALUES(@1, @2, @3, @4, @5, @5)", kind, tmdb, title, status, created);

    private JsonNode? Fetch(Database db, List<string> log)
    {
        using var cache = new DerivedCache(db);

        return RequestPosters.Fetch(_config, db, cache, log.Add);
    }

    /// <summary>Ce que rend l'appel, ou le statut et le motif du refus.</summary>
    private static string Said(Func<string> call)
    {
        try
        {
            return call();
        }
        catch (RequestError e)
        {
            Assert.DoesNotContain(Key, e.ToString());

            return $"{e.Status} {e.Message}";
        }
    }

    private static void Same(string expected, List<JsonObject> given) => Same(expected, new JsonArray([.. given]));

    private static void Same(string expected, JsonNode? given) => Assert.Equal(StoredJson.Dump(JsonNode.Parse(expected)), StoredJson.Dump(given));
}
