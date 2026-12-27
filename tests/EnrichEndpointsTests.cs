using System.Text.Json.Nodes;
using MediaHub.Accounts;
using MediaHub.Catalog;
using MediaHub.Data;
using MediaHub.Enrich;
using MediaHub.Jobs;
using Microsoft.Extensions.DependencyInjection;

namespace MediaHub.Tests;

/// <summary>Ce que l'administrateur demande au web : les tâches d'enrichissement, la fiche choisie d'une série ou d'un artiste. La file est tenue : aucune tâche ne tourne.</summary>
public sealed class EnrichEndpointsTests : IAsyncLifetime
{
    private const string Mbid = "0383dadf-2a4e-4d10-a46a-e9e041da8eb3";
    private const string NoKey = "400 pas de clé TMDB : renseigne TMDB_KEY sur le serveur";

    private readonly ManualResetEventSlim _held = new();
    private FakeWeb _web = null!;
    private LocalHub _hub = null!;
    private Database _db = null!;
    private JobQueue _jobs = null!;
    private DerivedCache _cache = null!;
    private Account _chief = null!;

    public async ValueTask InitializeAsync()
    {
        _web = await FakeWeb.StartAsync();
        await StartAsync(true);
    }

    public async ValueTask DisposeAsync()
    {
        await StopAsync();
        await _web.DisposeAsync();
        _held.Dispose();
    }

    // ---- les tâches

    [Theory]
    [InlineData("enrich", """{"lib": "series"}""", "202 Enrichissement TMDB · Séries")]
    [InlineData("enrich", """{"lib": "films", "force": true}""", "202 Sagas TMDB · Films")]
    [InlineData("enrich", """{"lib": "musique"}""", "202 Fiches artistes · Musique")]
    [InlineData("enrich", """{"lib": "livres"}""", "400 l'enrichissement ne concerne que les films (sagas), les séries et la musique")]
    [InlineData("enrich", "{}", "404 bibliothèque inconnue")]
    [InlineData("enrich/people", "{}", "202 Films manquants · bibliothèques de films")]
    [InlineData("enrich/people", """{"lib": "series"}""", "202 Films manquants · Séries")]
    [InlineData("enrich/people", """{"lib": 5}""", "400 bibliothèque attendue : {\"lib\": \"<identifiant>\"}")]
    [InlineData("enrich/people", """{"lib": "x"}""", "404 bibliothèque inconnue")]
    [InlineData("enrich/people", """{"lib": "musique"}""", "400 les films manquants des personnes ne concernent que les bibliothèques de films et de séries")]
    [InlineData("enrich/person", """{"name": " éric  DURAND "}""", "202 Films de Éric Durand")]
    [InlineData("enrich/person", "{}", "400 nom attendu : {\"name\": \"<nom>\"}")]
    [InlineData("enrich/person", """{"name": " "}""", "400 nom attendu : {\"name\": \"<nom>\"}")]
    [InlineData("enrich/person", """{"name": "Inconnue"}""", "404 personne inconnue")]
    [InlineData("enrich/person", """{"name": "sosie"}""", "400 plusieurs personnes s'appellent « Sosie » : impossible de savoir laquelle enrichir")]
    [InlineData("enrich/person", """{"name": "sans numéro"}""", "400 « Sans numéro » n'a pas d'identifiant TMDB : les étiquettes de ses films ne le portent pas")]
    public async Task ATaskIsStarted(string path, string body, string expected) => Assert.Equal(expected, await PostAsync($"/api/{path}", body));

    [Fact]
    public async Task ALongNameIsRefused()
    {
        Assert.StartsWith("404 ", await PostAsync("/api/enrich/person", $$"""{"name": "{{new string('a', 200)}}"}"""));
        Assert.StartsWith("400 nom attendu", await PostAsync("/api/enrich/person", $$"""{"name": "{{new string('a', 201)}}"}"""));
    }

    [Fact]
    public async Task WithoutAKeyOnlyArtistsAreEnriched()
    {
        await StopAsync();
        await StartAsync(false);

        foreach ((string path, string body) in new[] { ("enrich", """{"lib": "films"}"""), ("enrich", """{"lib": "series"}"""), ("enrich/people", "{}"), ("enrich/person", """{"name": "Éric Durand"}""") })
            Assert.Equal(NoKey, await PostAsync($"/api/{path}", body));

        Assert.StartsWith("202 ", await PostAsync("/api/enrich", """{"lib": "musique"}"""));
        Assert.StartsWith("400 Pas de clé TMDB", await GetAsync("/api/item/s/tmdb?q=dark"));
    }

    [Fact]
    public async Task OnlyTheAdministratorEnriches()
    {
        Account alice = _hub.Add("alice", "Alice");

        foreach (string path in new[] { "/api/enrich", "/api/enrich/person", "/api/enrich/people", "/api/item/s/tmdb", "/api/artist/musique/x/musicbrainz" })
            Assert.Equal(403, (int)(await _hub.PostAsync(path, "{}", alice)).StatusCode);

        foreach (string path in new[] { "/api/item/s/tmdb?q=x", "/api/artist/musique/x/musicbrainz?q=x" })
            Assert.Equal(403, (int)(await _hub.GetAsync(path, alice)).StatusCode);
    }

    // ---- une série

    [Fact]
    public async Task ShowsAreSearched()
    {
        _web.Tmdb("search/tv", $$"""{"results": [{"id": 7, "name": "Dark", "first_air_date": "2017-12-01", "overview": "x"}, {}, {{string.Join(',', Enumerable.Repeat("{}", 9))}}]}""");
        JsonArray found = (await LocalHub.Json(await _hub.GetAsync("/api/item/s/tmdb?q=%20dark%20", _chief)))["results"]!.AsArray();

        Assert.Equal((10, """{"tmdb":7,"name":"Dark","year":"2017","overview":"x"}""", """{"tmdb":null,"name":"","year":"","overview":""}"""), (found.Count, found[0]!.ToJsonString(), found[1]!.ToJsonString()));
        Assert.Contains("query=dark&", _web.Asked.Single());
    }

    [Theory]
    [InlineData("s", "%20", "400 q est vide")]
    [InlineData("s", "dark", "502 TMDB : introuvable sur TMDB (HTTP 404)")]
    [InlineData("f", "x", "400 seule une série a une fiche TMDB à choisir")]
    [InlineData("z", "x", "404 élément inconnu")]
    public async Task ASearchMayFail(string id, string query, string expected) => Assert.Equal(expected, await GetAsync($"/api/item/{id}/tmdb?q={query}"));

    [Fact]
    public async Task ARefusedKeyIsSaid()
    {
        _web.Tmdb("search/tv", "", 401);
        _web.Tmdb("tv/7", "", 401);

        Assert.StartsWith("502 TMDB : clé TMDB refusée", await GetAsync("/api/item/s/tmdb?q=x"));
        Assert.StartsWith("502 TMDB : clé TMDB refusée", await PostAsync("/api/item/s/tmdb", """{"tmdb": 7}"""));
    }

    [Theory]
    [InlineData("7")]
    [InlineData("\" 7 \"")]
    [InlineData("\"https://www.themoviedb.org/tv/7-dark?language=fr\"")]
    [InlineData("\"HTTP://themoviedb.org/TV/7/season/1\"")]
    public async Task AShowIsChosen(string tmdb)
    {
        _web.Tmdb("tv/7", """{"overview": "Une série"}""");

        Assert.Equal("200 ", await PostAsync("/api/item/s/tmdb", $$"""{"tmdb": {{tmdb}} }"""));
        Assert.Equal(("Une série", "7"), (Summary(), Kept("tmdb-pin:s")));
    }

    [Theory]
    [InlineData("{}")]
    [InlineData("""{"tmdb": "dark"}""")]
    [InlineData("""{"tmdb": "https://www.themoviedb.org/movie/7"}""")]
    [InlineData("""{"tmdb": 7.5}""")]
    [InlineData("""{"tmdb": -7}""")]
    public async Task AWrongShowIsRefused(string body) => Assert.Equal("400 tmdb doit être l'identifiant d'une série TMDB, ou l'adresse de sa fiche", await PostAsync("/api/item/s/tmdb", body));

    /// <summary>Un identifiant plus grand que tout entier est demandé à TMDB, qui ne le connaît pas ; le choix d'avant reste.</summary>
    [Theory]
    [InlineData("99999999999999999999")]
    [InlineData("\"https://www.themoviedb.org/tv/99999999999999999999-dark\"")]
    public async Task AHugeShowIsUnknown(string tmdb)
    {
        _db.Execute("INSERT INTO kv(key, value) VALUES('tmdb-pin:s', '7')");

        Assert.Equal("502 TMDB : introuvable sur TMDB (HTTP 404)", await PostAsync("/api/item/s/tmdb", $$"""{"tmdb": {{tmdb}} }"""));
        Assert.Contains(_web.Asked, x => x.Contains("tv/99999999999999999999"));
        Assert.Equal("7", Kept("tmdb-pin:s"));
    }

    [Fact]
    public async Task AChosenShowIsForgotten()
    {
        _db.Execute("INSERT INTO kv(key, value) VALUES('tmdb-pin:s', '7')");
        Assert.Equal("404 TMDB ne trouve pas cette série sans choix manuel : la fiche choisie est gardée", await PostAsync("/api/item/s/tmdb", """{"tmdb": null}"""));
        Assert.Equal("7", Kept("tmdb-pin:s"));

        _web.Tmdb("search/tv", """{"results": [{"id": 8, "name": "Dark"}]}""");
        _web.Tmdb("tv/8", """{"overview": "L'autre"}""");
        Assert.Equal("200 ", await PostAsync("/api/item/s/tmdb", """{"tmdb": null}"""));
        Assert.Equal(("L'autre", null), (Summary(), Kept("tmdb-pin:s")));
    }

    /// <summary>Un fichier occupe la place de l'affiche.</summary>
    [Fact]
    public async Task APosterThatCannotBeWrittenIsSaid()
    {
        _web.Tmdb("tv/7", """{"poster_path": "/p.jpg"}""");
        _web.Answer("/image.tmdb.org/t/p/w500/p.jpg", "image");
        Directory.CreateDirectory(Path.Combine(_hub.Data, "tmdb", "7.jpg"));

        Assert.StartsWith("500 affiche impossible à écrire : ", await PostAsync("/api/item/s/tmdb", """{"tmdb": 7}"""));
        Assert.Null(Kept("tmdb-pin:s"));
    }

    // ---- un artiste

    [Fact]
    public async Task ArtistsAreSearched()
    {
        _web.Answer("/musicbrainz.org/ws/2/artist/", """{"artists": [{"id": "m1", "name": "Un", "type": null, "country": "FR", "disambiguation": "x", "score": 99}, {}]}""");

        Assert.Equal("""{"results":[{"mbid":"m1","name":"Un","type":null,"country":"FR","disambiguation":"x","score":99},{"mbid":"","name":"","type":"","country":"","disambiguation":"","score":0}]}""", (await LocalHub.Json(await _hub.GetAsync("/api/artist/musique/x/musicbrainz?q=un", _chief))).ToJsonString());
    }

    [Fact]
    public async Task AWrongArtistSearchIsRefused()
    {
        const string Path = "/api/artist/musique/x/musicbrainz?q=";

        Assert.Equal("400 q : de 1 à 200 caractères", await GetAsync(Path + "%20"));
        Assert.Equal("400 q : de 1 à 200 caractères", await GetAsync(Path + new string('a', 201)));
        Assert.Equal("502 MusicBrainz : introuvable (HTTP 404)", await GetAsync(Path + new string('a', 200)));
        Assert.Equal("404 artiste inconnu", await GetAsync("/api/artist/musique/z/musicbrainz?q=x"));
    }

    [Fact]
    public async Task ASheetIsChosenThenForgotten()
    {
        const string Path = "/api/artist/musique/x/musicbrainz";
        _db.Execute("INSERT INTO kv(key, value) VALUES('artistedit:musique:x', '{\"name\": \"Moi\"}')");
        Assert.StartsWith("400 mbid : ", await PostAsync(Path, "{}"));
        Assert.Equal("502 MusicBrainz : introuvable (HTTP 404)", await PostAsync(Path, $$"""{"mbid": "{{Mbid}}"}"""));
        Assert.Equal("""{"name": "Moi"}""", Kept("artistedit:musique:x"));

        _web.Answer($"/musicbrainz.org/ws/2/artist/{Mbid}", """{"type": "Group"}""");
        Assert.Equal("200 name mbid", await PostAsync(Path, $$"""{"mbid": "{{Mbid}}"}"""));
        Assert.Contains("\"type\": \"Group\"", Kept($"artist:{Mbid}"));
        Assert.Equal("200 name", await PostAsync(Path, """{"mbid": null}"""));
        Assert.Equal("""{"name": "Moi"}""", Kept("artistedit:musique:x"));
    }

    // ---- outils

    private async Task StartAsync(bool hasKey)
    {
        _held.Reset();
        _hub = new LocalHub(x => x.MapEnrich(), services =>
        {
            var plain = (HubConfig)services.Single(x => x.ServiceType == typeof(HubConfig)).ImplementationInstance!;
            HubConfig config = plain with { TmdbKey = hasKey ? "k" : "", HasTmdbKey = hasKey, WebFake = _web.Address, Libraries = [new MediaLibrary("films", "Films", "movies", plain.Data), new MediaLibrary("series", "Séries", "shows", plain.Data), new MediaLibrary("musique", "Musique", "music", plain.Data), new MediaLibrary("livres", "Livres", "books", plain.Data)] };
            _db = new Database(config.DatabasePath);
            _cache = new DerivedCache(_db);
            var sagas = new SagaFile(config);
            _jobs = new JobQueue(config, _db, new DiscordBot(config), sagas, _cache);
            services.AddSingleton(config).AddSingleton(_db).AddSingleton(_cache).AddSingleton(sagas).AddSingleton(_jobs);
        });
        await _hub.StartAsync();
        _chief = _hub.Add("chef", "Chef", "admin");
        _db.Execute("INSERT INTO items(id, lib, type, title, sort, meta) VALUES('s', 'series', 'show', 'Dark', 'dark', '{\"folder\": \"Dark\"}'), ('a', 'musique', 'album', 'x', 'x', '{\"artist_id\": \"x\"}'), ('f', 'films', 'movie', 'x', 'x', @1), ('g', 'films', 'movie', 'x', 'x', @2)", """{"directors": ["Éric Durand", "Sosie", "Sans numéro"], "person_ids": {"Éric Durand": 5, "Sosie": 6}}""", """{"directors": ["Sosie"], "person_ids": {"Sosie": 7}}""");
        _jobs.Submit("Attente", _ =>
        {
            _held.Wait(TimeSpan.FromSeconds(60));

            return null;
        });
    }

    private async Task StopAsync()
    {
        _held.Set();
        Assert.True(SpinWait.SpinUntil(() => !_jobs.Busy(), TimeSpan.FromSeconds(60)), "la file ne se vide pas");
        _cache.Dispose();
        await _hub.DisposeAsync();
    }

    private async Task<string> GetAsync(string path) => await SaidAsync(await _hub.GetAsync(path, _chief));

    private async Task<string> PostAsync(string path, string body) => await SaidAsync(await _hub.PostAsync(path, body, _chief));

    /// <summary>Le statut, puis le motif d'un refus, le nom de la tâche ou les champs corrigés.</summary>
    private static async Task<string> SaidAsync(HttpResponseMessage reply)
    {
        JsonObject json = await LocalHub.Json(reply);

        return $"{(int)reply.StatusCode} {json["error"] ?? json["job"]?["label"] ?? string.Join(' ', (json["edited"] as JsonArray ?? []).Select(x => (string)x!))}";
    }

    private string? Kept(string key) => _db.One("SELECT value FROM kv WHERE key=@1", x => x.Text("value"), key);

    private string Summary() => _db.Query("SELECT summary FROM items WHERE id='s'", x => x.Text("summary")).Single();
}
