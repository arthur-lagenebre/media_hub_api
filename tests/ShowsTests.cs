using System.Text.Json.Nodes;
using MediaHub.Catalog;
using MediaHub.Data;
using MediaHub.Enrich;
using MediaHub.Scan;
using Microsoft.Data.Sqlite;

namespace MediaHub.Tests;

/// <summary>Une base, un dossier et un faux web, pour les passes d'enrichissement.</summary>
internal sealed class EnrichBench : IAsyncDisposable
{
    private readonly string _folder = Directory.CreateTempSubdirectory("media-hub-api-").FullName;

    private EnrichBench(FakeWeb web)
    {
        Web = web;
        Films = new MediaLibrary("films", "Films", "movies", _folder);
        Series = new MediaLibrary("series", "Séries", "shows", _folder);
        Music = new MediaLibrary("musique", "Musique", "music", _folder);
        Config = new HubConfig([Films, Series, Music], _folder, System.Net.IPAddress.Loopback, 0, false) { TmdbKey = "k", WebFake = web.Address };
        Db = new Database(Config.DatabasePath);
        Db.Prepare(TextWriter.Null);
    }

    public FakeWeb Web { get; }
    public HubConfig Config { get; }
    public Database Db { get; }
    public MediaLibrary Films { get; }
    public MediaLibrary Series { get; }
    public MediaLibrary Music { get; }
    public List<string> Log { get; } = [];
    public string Posters => Path.Combine(_folder, "tmdb");

    public static async Task<EnrichBench> StartAsync() => new(await FakeWeb.StartAsync());

    public async ValueTask DisposeAsync()
    {
        await Web.DisposeAsync();
        SqliteConnection.ClearAllPools();
        Directory.Delete(_folder, true);
    }

    public ItemRow Item(string id, string library, string type, string meta, string grp = "")
    {
        Db.Execute("INSERT OR REPLACE INTO items(id, lib, type, title, sort, grp, meta) VALUES(@1, @2, @3, @4, @1, @5, @6)", id, library, type, $"Titre {id}", grp, meta);

        return Db.One("SELECT * FROM items WHERE id=@1", ItemRow.Read, id)!;
    }

    public void Image(string size, string path, string body = "image", int status = 200) => Web.Answer($"/image.tmdb.org/t/p/{size}{path}", body, status);

    public JsonNode? Kept(string key)
    {
        using SqliteConnection connection = Db.Open();

        return connection.GetValue(key);
    }

    public void Keep(string key, string json) => Db.Execute("INSERT OR REPLACE INTO kv(key, value) VALUES(@1, @2)", key, json);

    /// <summary>Un texte qui parle des appels faits, sans la clé ni la langue.</summary>
    public string Asked => string.Join(' ', Web.Asked.Select(x => x.Split('?')[0].Replace("/api.themoviedb.org/3/", "")));
}

/// <summary>Les séries enrichies depuis TMDB, et les notes.</summary>
public sealed class ShowsTests : IAsyncLifetime
{
    private const string Dark = """
        {"id": 7, "name": "Dark", "overview": "Une série", "first_air_date": "2017-12-01", "status": "Ended", "number_of_seasons": 3, "number_of_episodes": 26, "vote_average": 8.44, "vote_count": 100,
         "poster_path": "/p.jpg", "genres": [{"name": "Drame"}, {"name": ""}, {}]}
        """;

    private EnrichBench _bench = null!;

    public async ValueTask InitializeAsync()
    {
        _bench = await EnrichBench.StartAsync();
        _bench.Web.Tmdb("tv/7", Dark);
        _bench.Web.Tmdb("tv/7/season/1", """{"overview": "Le début"}""");
        _bench.Web.Tmdb("tv/7/season/2", """{"overview": ""}""");
        _bench.Web.Tmdb("tv/7/aggregate_credits", """{"cast": [{"id": 1, "name": "Un", "total_episode_count": 5, "roles": [{"character": "A", "episode_count": 1}, {"character": "B", "episode_count": 4}]}]}""");
        _bench.Image("w500", "/p.jpg");
    }

    public ValueTask DisposeAsync() => _bench.DisposeAsync();

    [Fact]
    public void AShowIsFilledIn()
    {
        _bench.Item("s", "series", "show", """{"folder": "Dark {tmdb-7}", "seasons": [1, 2, 3], "gardé": 1}""");
        Assert.Equal("""{"enriched": 1, "failed": 0}""", StoredJson.Dump(Shows.EnrichAll(_bench.Config, _bench.Db, _bench.Series, _bench.Log.Add, false)));

        ItemRow item = Row("s");
        Assert.Equal(("Une série", "2017", "Drame", "Titre s"), (item.Summary, item.Year, item.Genres.Single(), item.Title));
        JsonObject meta = JsonNode.Parse(item.MetaText)!.AsObject();
        Assert.True((long)meta["tmdb_rating"]!["at"]! > 0);
        meta["tmdb_rating"]!.AsObject().Remove("at");
        Assert.Equal("""{"folder": "Dark {tmdb-7}", "seasons": [1, 2, 3], "gardé": 1, "tmdb": 7, "tmdb_name": "Dark", "seasons_total": 3, "episodes_total": 26, "status": "Ended", "tmdb_rating": {"tmdb": 7, "vote": 8.4, "votes": 100}, "doubts": [], "poster_file": "7.jpg", "season_summaries": {"1": "Le début"}, "actors": [{"name": "Un", "role": "B"}], "person_ids": {"Un": 1}}""", StoredJson.Dump(meta));
        Assert.Equal("Une série", (string)_bench.Kept("enrich:series:s")!["summary"]!);
        Assert.Equal("image", File.ReadAllText(Path.Combine(_bench.Posters, "7.jpg")));
        Assert.Equal(["  Titre s -> Dark (2017)"], _bench.Log);
    }

    [Fact]
    public void AShowIsEnrichedOnce()
    {
        _bench.Item("s", "series", "show", """{"folder": "Dark {tmdb-7}"}""");
        Assert.Equal((1, 0, 1), (Pass(false), Pass(false), Pass(true)));

        foreach (string field in new[] { "season_summaries", "doubts", "person_ids" })
        {
            JsonObject kept = _bench.Kept("enrich:series:s")!.AsObject();
            kept.Remove(field);
            _bench.Keep("enrich:series:s", kept.ToJsonString());
            Assert.Equal(1, Pass(false));
        }

        int Pass(bool force) => (int)Shows.EnrichAll(_bench.Config, _bench.Db, _bench.Series, _bench.Log.Add, force)["enriched"]!;
    }

    [Fact]
    public void FailuresAreCountedAndDoubtsSaid()
    {
        _bench.Item("a", "series", "show", """{"folder": "Dark {tmdb-404}"}""");
        _bench.Item("b", "series", "show", """{"folder": "Rien"}""");
        _bench.Item("c", "series", "show", """{"folder": "Autre chose"}""");
        _bench.Web.Tmdb("search/tv", """{"results": [{"id": 7, "name": "Dark"}]}""");
        _bench.Item("d", "films", "movie", "{}");
        JsonObject counts = Shows.EnrichAll(_bench.Config, _bench.Db, _bench.Series, _bench.Log.Add, false);

        Assert.Equal("""{"enriched": 2, "failed": 1}""", StoredJson.Dump(counts));
        Assert.Equal(["  Titre a : introuvable sur TMDB (HTTP 404)", "  Titre b -> Dark (2017)", "    /!\\ titre trouvé éloigné de la recherche : à vérifier sur la fiche (Changer la fiche TMDB)"], _bench.Log.Take(3));

        _bench.Web.Tmdb("search/tv", "{}");
        _bench.Item("e", "series", "show", """{"folder": "Encore"}""");
        Shows.EnrichAll(_bench.Config, _bench.Db, _bench.Series, _bench.Log.Add, false);
        Assert.Equal("  Titre e : série introuvable sur TMDB", _bench.Log[^1]);
    }

    [Fact]
    public void ARefusedKeyStopsThePass()
    {
        _bench.Item("a", "series", "show", """{"folder": "x {tmdb-7}", "tmdb": 7}""");
        _bench.Web.Tmdb("tv/7", "", 401);

        Assert.StartsWith("TMDB : clé TMDB refusée", Assert.Throws<InvalidOperationException>(() => Shows.EnrichAll(_bench.Config, _bench.Db, _bench.Series, _bench.Log.Add, false)).Message);
        Assert.StartsWith("TMDB : clé TMDB refusée", Assert.Throws<InvalidOperationException>(() => Shows.Ratings(_bench.Config, _bench.Db, _bench.Series, _bench.Log.Add, false, 0)).Message);
    }

    /// <summary>Sans réponse sur le casting, la série garde celui d'avant ; elle sera refaite s'il n'a jamais eu d'identifiants.</summary>
    [Fact]
    public void TheCastSurvivesAFailure()
    {
        ItemRow item = _bench.Item("s", "series", "show", """{"folder": "Dark {tmdb-7}"}""");
        _bench.Web.Tmdb("tv/7/aggregate_credits", "", 404);
        Assert.Equal(("[]", false), Cast(item));

        _bench.Keep("enrich:series:s", """{"actors": [{"name": "Zoé"}], "person_ids": {"Zoé": 3}}""");
        Assert.Equal(("""[{"name": "Zoé"}]""", true), Cast(item));

        (string, bool) Cast(ItemRow row)
        {
            JsonObject data = Enrich(row)!.Value.Data;

            return (StoredJson.Dump(data["actors"]), data.ContainsKey("person_ids"));
        }
    }

    [Fact]
    public void TheCastIsSortedAndCut()
    {
        string cast = string.Join(',', Enumerable.Range(1, 22).Select(x => $$"""{"id": {{x}}, "name": "N{{x}}", "order": {{30 - x}}, "total_episode_count": {{(x == 22 ? 9 : 5)}}}"""));
        _bench.Web.Tmdb("tv/7/aggregate_credits", $$"""{"cast": [{"id": 90, "name": "Sans ordre", "total_episode_count": 9}, {"id": 91, "name": "Sosie", "total_episode_count": 8}, {"id": 92, "name": "SOSIE", "total_episode_count": 8}, {"id": 0, "name": "Zéro", "total_episode_count": 7}, {"name": "", "total_episode_count": 99}, {{cast}}]}""");
        JsonObject data = Enrich(_bench.Item("s", "series", "show", """{"folder": "Dark {tmdb-7}"}"""))!.Value.Data;

        string[] names = [.. data["actors"]!.AsArray().Select(x => (string)x!["name"]!)];
        Assert.Equal((20, "N22 Sans ordre Sosie SOSIE Zéro N21 N20"), (names.Length, string.Join(' ', names.Take(7))));
        Assert.Equal(["N22", "Sans ordre", "N21"], data["person_ids"]!.AsObject().Select(x => x.Key).Take(3));
        Assert.Equal("", (string)data["actors"]![0]!["role"]!);
    }

    // ---- la fiche choisie

    [Fact]
    public void AChosenSheetIsKept()
    {
        ItemRow item = _bench.Item("s", "series", "show", """{"folder": "Dark {tmdb-8}"}""");
        _bench.Web.Tmdb("tv/8", """{"name": "Autre"}""");

        Assert.Equal("Dark", Choose(7));
        Assert.Equal(7, (int)_bench.Kept("tmdb-pin:s")!);
        Assert.Throws<WebError>(() => Choose(404));
        Assert.Equal(7, (int)_bench.Kept("tmdb-pin:s")!);
        using (SqliteConnection connection = _bench.Db.Open())
            Assert.Equal("Autre", (string)Shows.Unpin(Client(), _bench.Posters, connection, _bench.Series, item)!.Value.Show!["name"]!);

        Assert.Null(_bench.Kept("tmdb-pin:s"));
        Assert.Throws<WebError>(() => Choose(404));
        Assert.Null(_bench.Kept("tmdb-pin:s"));

        string Choose(long id)
        {
            using SqliteConnection connection = _bench.Db.Open();

            return (string)Shows.Choose(Client(), _bench.Posters, connection, _bench.Series, item, id)!.Value.Show!["name"]!;
        }
    }

    [Fact]
    public void AChoiceThatCannotBeReplacedStays()
    {
        ItemRow lost = _bench.Item("s", "series", "show", """{"folder": "Inconnue"}""");
        ItemRow failing = _bench.Item("t", "series", "show", """{"folder": "x {tmdb-404}"}""");
        _bench.Keep("tmdb-pin:s", "7");
        _bench.Keep("tmdb-pin:t", "7");
        using SqliteConnection connection = _bench.Db.Open();

        Assert.Null(Shows.Unpin(Client(), _bench.Posters, connection, _bench.Series, lost));
        Assert.Throws<WebError>(() => Shows.Unpin(Client(), _bench.Posters, connection, _bench.Series, failing));
        Assert.Equal((7, 7), ((int)_bench.Kept("tmdb-pin:s")!, (int)_bench.Kept("tmdb-pin:t")!));
    }

    [Fact]
    public void ThePinnedNumberOfTheMetaServesToo()
    {
        ItemRow item = _bench.Item("s", "series", "show", """{"folder": "Inconnue", "tmdb_pinned": 7}""");

        Assert.Equal("Dark", (string)Enrich(item)!.Value.Show!["name"]!);
    }

    /// <summary>Une fiche sans date ne retire pas l'année que le dossier donne.</summary>
    [Fact]
    public void AnUndatedSheetKeepsTheYear()
    {
        _bench.Web.Tmdb("tv/8", "{}");
        ItemRow item = _bench.Item("s", "series", "show", """{"folder": "x {tmdb-8}"}""");
        _bench.Db.Execute("UPDATE items SET year='1990'");
        Enrich(item);

        Assert.Equal(("1990", ""), (Row("s").Year, Row("s").Summary));
    }

    // ---- les notes

    [Theory]
    [InlineData("""{"vote_average": 7.25, "vote_count": 10}""", "7.2", 10)]
    [InlineData("""{"vote_average": 7, "vote_count": 10.9}""", "7.0", 10)]
    [InlineData("""{"vote_average": 7, "vote_count": 0}""", "null", 0)]
    [InlineData("""{"vote_average": 0, "vote_count": 5}""", "null", 5)]
    [InlineData("{}", "null", 0)]
    public void ARatingIsRounded(string sheet, string vote, long votes) => Assert.Equal($$"""{"tmdb": 5, "vote": {{vote}}, "votes": {{votes}}, "at": 9}""", StoredJson.Dump(Shows.RatingOf(JsonNode.Parse(sheet), 5, 9)));

    [Fact]
    public void RatingsAreAskedWhenTheyAreOld()
    {
        long now = Shows.Now();
        const long Month = 30 * 24 * 3600;
        _bench.Item("a", "films", "movie", """{"tmdb": "movie/1"}""");
        _bench.Item("b", "films", "movie", Rated(2, now - Month + 100));
        _bench.Item("c", "films", "movie", Rated(3, now - Month - 100));
        _bench.Item("d", "films", "movie", """{"tmdb": 4, "tmdb_rating": {"tmdb": 9, "at": 9999999999}}""");
        _bench.Item("e", "films", "movie", """{"tmdb": 5}""");
        _bench.Item("f", "films", "movie", "{}");
        _bench.Keep("enrich:films:a", """{"autre": 1}""");

        foreach (int id in new[] { 1, 2, 3, 4 })
            _bench.Web.Tmdb($"movie/{id}", """{"vote_average": 5, "vote_count": 30}""");

        Assert.Equal("""{"rated": 3, "failed": 1}""", StoredJson.Dump(Shows.Ratings(_bench.Config, _bench.Db, _bench.Films, _bench.Log.Add, false, 0)));
        Assert.Equal(("movie/1 movie/3 movie/4 movie/5", 5.0), (_bench.Asked, Row("a").Rating.Vote));
        Assert.Equal(["  Titre e : pas de note (introuvable sur TMDB (HTTP 404))", "  Notes TMDB : 3 demandée(s), 1 en échec"], _bench.Log);
        Assert.Equal((1, 30), ((int)_bench.Kept("enrich:films:a")!["autre"]!, (int)_bench.Kept("enrich:films:a")!["tmdb_rating"]!["votes"]!));

        // « Tout refaire » ne reprend que ce qui date d'avant la tâche.
        _bench.Web.Forget();
        _bench.Db.Execute("DELETE FROM items WHERE id IN ('c', 'd', 'e')");
        Shows.Ratings(_bench.Config, _bench.Db, _bench.Films, _bench.Log.Add, true, now);
        Assert.Equal(("movie/2", "  Notes TMDB : 1 demandée(s)"), (_bench.Asked, _bench.Log[^1]));

        static string Rated(int tmdb, long at) => $$"""{"tmdb": {{tmdb}}, "tmdb_rating": {"tmdb": {{tmdb}}, "at": {{at}}} }""";
    }

    [Fact]
    public async Task ARatingIsNotKeptForAnotherSheet()
    {
        _bench.Item("s", "series", "show", """{"tmdb": 7}""");
        await _bench.Web.Gate.WaitAsync(TestContext.Current.CancellationToken);
        Task<JsonObject> pass = Task.Run(() => Shows.Ratings(_bench.Config, _bench.Db, _bench.Series, _bench.Log.Add, false, 0), TestContext.Current.CancellationToken);

        while (_bench.Web.Asked.Length == 0)
            await Task.Delay(10, TestContext.Current.CancellationToken);

        _bench.Db.Execute("""UPDATE items SET meta='{"tmdb": 8}'""");
        _bench.Web.Gate.Release();

        Assert.Equal("""{"rated": 0, "failed": 0}""", StoredJson.Dump(await pass));
        Assert.Equal(("""{"tmdb": 8}""", "  Titre s : fiche TMDB changée pendant la passe, note laissée"), (Row("s").MetaText, _bench.Log[0]));
    }

    private Tmdb Client() => Tmdb.Open(_bench.Config, false).Client;

    private (JsonNode? Show, JsonObject Data)? Enrich(ItemRow item)
    {
        using SqliteConnection connection = _bench.Db.Open();

        return Shows.EnrichShow(Client(), _bench.Posters, connection, _bench.Series, item);
    }

    private ItemRow Row(string id) => _bench.Db.One("SELECT * FROM items WHERE id=@1", ItemRow.Read, id)!;
}
