using System.Text.Json.Nodes;
using MediaHub.Catalog;
using MediaHub.Enrich;
using MediaHub.Scan;

namespace MediaHub.Tests;

/// <summary>Les films qui manquent aux sagas et aux personnes, demandés à un faux TMDB.</summary>
public sealed class FilmsTests : IAsyncLifetime
{
    private EnrichBench _bench = null!;

    public async ValueTask InitializeAsync() => _bench = await EnrichBench.StartAsync();

    public ValueTask DisposeAsync() => _bench.DisposeAsync();

    [Fact]
    public void AFilmIsReleasedOnItsDay()
    {
        string today = DateTime.Now.ToString("yyyy-MM-dd"), tomorrow = DateTime.Now.AddDays(1).ToString("yyyy-MM-dd");

        Assert.Equal([true, true, true, false, false, false], new[] { "1990-01-01", today, $"{today}T10:00", tomorrow, "", null }.Select(Films.Released));
    }

    // ---- les sagas

    [Fact]
    public void ACollectionIsDescribed()
    {
        Saga();
        Assert.Equal("""{"sagas": 1, "films": 4, "failed": 0}""", StoredJson.Dump(Sagas(false)));

        JsonNode kept = _bench.Kept("sagainfo")!;
        Assert.Equal((50, "[1, 2, 4, 3]"), ((int)kept["collections"]!["Saga"]!["id"]!, StoredJson.Dump(kept["collections"]!["Saga"]!["films"])));
        Assert.Equal("""{"title": "Deux", "date": "1991-01-01", "year": "1991", "poster": "film-2.jpg"}""", StoredJson.Dump(kept["films"]!["2"]));
        Assert.Equal("""{"title": "Trois", "date": "", "year": "", "poster": ""}""", StoredJson.Dump(kept["films"]!["3"]));
        Assert.Equal("image", File.ReadAllText(Path.Combine(_bench.Posters, "film-2.jpg")));
        Assert.Equal(["  Quatre : pas d'affiche (introuvable sur TMDB (HTTP 404))", "  Saga : 4 film(s), 1 absent(s), 2 pas encore sorti(s)"], _bench.Log);
    }

    [Fact]
    public void AKnownCollectionIsNotAskedAgain()
    {
        Saga();
        Sagas(false);
        _bench.Web.Forget();
        Assert.Equal("""{"sagas": 0, "films": 0, "failed": 0}""", StoredJson.Dump(Sagas(false)));
        Assert.Empty(_bench.Web.Asked);

        // Un film dont on a perdu la description est redemandé seul.
        _bench.Web.Tmdb("movie/3", """{"id": 3, "title": "Trois"}""");
        _bench.Db.Execute("UPDATE kv SET value=json_remove(value, '$.films.3', '$.films.1') WHERE key='sagainfo'");
        Assert.Equal("""{"sagas": 0, "films": 1, "failed": 0}""", StoredJson.Dump(Sagas(false)));
        Assert.Equal("movie/3", _bench.Asked);

        _bench.Db.Execute("UPDATE kv SET value=json_set(value, '$.collections.Saga.at', 5) WHERE key='sagainfo'");
        Assert.Equal(1, (int)Sagas(false)["sagas"]!);
        Assert.Equal(1, (int)Sagas(true)["sagas"]!);
    }

    [Fact]
    public void ACollectionMayNotBeFound()
    {
        _bench.Item("a", "films", "movie", "{}", "Sans numéro");
        _bench.Item("b", "films", "movie", """{"tmdb": 1}""", "Seul");
        _bench.Item("c", "films", "movie", """{"tmdb": 404}""", "Perdu");
        _bench.Web.Tmdb("movie/1", """{"id": 1}""");

        Assert.Equal("""{"sagas": 0, "films": 0, "failed": 2}""", StoredJson.Dump(Sagas(false)));
        Assert.Equal(["  Perdu : introuvable sur TMDB (HTTP 404)", "  Sans numéro : aucun film n'a d'identifiant TMDB", "  Seul : TMDB ne rattache ce film à aucune collection"], _bench.Log);
    }

    [Fact]
    public void FilmsOfHandMadeSagasAreDescribed()
    {
        _bench.Item("a", "films", "movie", """{"tmdb": 1}""");
        File.WriteAllText(Path.Combine(_bench.Config.Data, "sagas.json"), """{"sagas": [{"name": "A", "films": [1, 2, 404]}, {"name": "B", "films": [2]}]}""");
        _bench.Web.Tmdb("movie/2", """{"id": 2, "title": "Deux"}""");

        Assert.Equal("""{"sagas": 0, "films": 1, "failed": 1}""", StoredJson.Dump(Sagas(false)));
        Assert.Equal(("movie/2 movie/404", "  film 404 : introuvable sur TMDB (HTTP 404)"), (_bench.Asked, _bench.Log.Single()));
        Assert.Equal("""{"sagas": 0, "films": 0, "failed": 1}""", StoredJson.Dump(Sagas(false)));
        Assert.Equal("""{"sagas": 0, "films": 1, "failed": 1}""", StoredJson.Dump(Sagas(true)));
    }

    /// <summary>Une clé refusée à mi-chemin n'efface pas ce qui est fait.</summary>
    [Fact]
    public void WhatIsDoneIsKeptWhenTheKeyIsRefused()
    {
        Saga();
        _bench.Item("z", "films", "movie", """{"tmdb": 9}""", "Z");
        _bench.Web.Tmdb("movie/9", "", 401);

        Assert.StartsWith("TMDB : clé TMDB refusée", Assert.Throws<InvalidOperationException>(() => Sagas(false)).Message);
        Assert.Equal("Deux", (string)_bench.Kept("sagainfo")!["films"]!["2"]!["title"]!);
    }

    // ---- une personne

    [Fact]
    public void APersonHasTheirFilms()
    {
        _bench.Web.Tmdb("person/5", """
            {"biography": "Sa vie", "birthday": "1950-01-01", "deathday": null, "place_of_birth": 5, "known_for_department": "Directing", "profile_path": "/moi.jpg", "movie_credits": {
              "crew": [{"id": 1, "job": "Director", "title": "Réalisé", "release_date": "1990-05-01", "poster_path": "/1.jpg"}, {"id": 2, "job": "Writer", "title": "Écrit", "release_date": "1990-01-01"}, {"id": 3, "job": "Director", "title": "À venir", "release_date": "2999-01-01"}, {"job": "Director"}, 5],
              "cast": [{"id": 1, "title": "Réalisé et joué", "order": 0, "vote_count": 500, "release_date": "1990-05-01"}, {"id": 4, "title": "Dixième", "order": 10, "vote_count": 100, "release_date": "1995-01-01"}, {"id": 5, "title": "Onzième", "order": 11, "vote_count": 100, "release_date": "1995-01-01"}, {"id": 6, "title": "Peu vu", "order": 1, "vote_count": 99, "release_date": "1995-01-01"}, {"id": 7, "title": "Même jour", "order": 1, "vote_count": 100, "release_date": "1995-01-01"}]}}
            """);
        _bench.Image("w342", "/1.jpg");
        _bench.Image("h632", "/moi.jpg", "photo");
        Assert.Equal("""{"films": 3, "failed": 0}""", StoredJson.Dump(Person(5)));

        JsonNode kept = _bench.Kept("personinfo:5")!;
        Assert.Equal(["7 actor", "4 actor", "1 director"], kept["films"]!.AsArray().Select(x => $"{x!["tmdb"]} {x["role"]}"));
        Assert.Equal("""{"tmdb": 1, "title": "Réalisé", "year": "1990", "date": "1990-05-01", "role": "director", "poster": "film-1.jpg"}""", StoredJson.Dump(kept["films"]![2]));
        Assert.Equal("""{"biography": "Sa vie", "birthday": "1950-01-01", "deathday": "", "place_of_birth": "", "known_for_department": "Directing", "profile_path": "/moi.jpg"}""", StoredJson.Dump(kept["info"]));
        Assert.Equal(("photo", "  personne 5 : 3 film(s) retenu(s)"), (File.ReadAllText(Path.Combine(_bench.Posters, "person-5.jpg")), _bench.Log.Single()));

        _bench.Web.Forget();
        Assert.Equal("""{"films": 3, "failed": 0}""", StoredJson.Dump(Person(5)));
        Assert.Empty(_bench.Web.Asked);
        _bench.Db.Execute("UPDATE kv SET value=json_set(value, '$.at', 5) WHERE key='personinfo:5'");
        Person(5);
        Assert.Empty(_bench.Web.Asked);                    // périmée, mais la réponse de TMDB est dans le cache d'une semaine
        Person(5, true);
        Assert.NotEmpty(_bench.Web.Asked);
    }

    [Fact]
    public void ABiographyMayBeInEnglish()
    {
        _bench.Web.Tmdb("person/5", """{"biography": " "}""");
        Person(5);
        Assert.Equal(["fr-FR", "en-US"], _bench.Web.Asked.Select(x => x.Split("language=")[1]));
        Assert.Equal(" ", (string)_bench.Kept("personinfo:5")!["info"]!["biography"]!);
    }

    [Fact]
    public void ManyFilmsAreCut()
    {
        string films = string.Join(',', Enumerable.Range(1, 41).Select(x => $$"""{"id": {{x}}, "job": "Director", "release_date": "19{{x + 10}}-01-01"}"""));
        _bench.Web.Tmdb("person/5", $$"""{"biography": "x", "movie_credits": {"crew": [{{films}}]} }""");
        Person(5);
        JsonArray kept = _bench.Kept("personinfo:5")!["films"]!.AsArray();

        Assert.Equal((40, 41), (kept.Count, (int)kept[0]!["tmdb"]!));
    }

    [Fact]
    public void APersonMayNotBeFound()
    {
        Assert.Equal("""{"films": 0, "failed": 1}""", StoredJson.Dump(Person(404)));
        Assert.Null(_bench.Kept("personinfo:404"));
        _bench.Web.Tmdb("person/6", """{"biography": "x", "profile_path": "/absente.jpg"}""");
        Person(6);
        Assert.Equal(["  personne 404 : introuvable sur TMDB (HTTP 404)", "  personne 6 : pas de photo (introuvable sur TMDB (HTTP 404))", "  personne 6 : 0 film(s) retenu(s)"], _bench.Log);

        _bench.Web.Tmdb("person/7", "", 403);
        Assert.StartsWith("TMDB : clé TMDB refusée", Assert.Throws<InvalidOperationException>(() => Person(7)).Message);
    }

    // ---- tout le monde

    [Fact]
    public void EveryoneIsAskedOnce()
    {
        string actors = string.Join(',', Enumerable.Range(1, 12).Select(x => $"\"A{x}\""));
        string ids = string.Join(',', Enumerable.Range(1, 12).Select(x => $"\"A{x}\": {x}"));
        _bench.Item("a", "films", "movie", $$"""{"directors": ["Moi"], "actors": [{{actors}}], "person_ids": {"Moi": 50, {{ids}}}, "tmdb": 70}""");
        _bench.Item("b", "films", "movie", """{"directors": ["Moi", "Sosie"], "person_ids": {"Moi": 50, "Sosie": 60}}""");
        _bench.Item("c", "films", "movie", """{"directors": ["Sosie", "Sans numéro"], "person_ids": {"Sosie": 61}}""");
        _bench.Item("s", "series", "show", """{"actors": ["Ailleurs"], "person_ids": {"Ailleurs": 90}}""");

        foreach (int id in Enumerable.Range(1, 11).Append(50))
            _bench.Web.Tmdb($"person/{id}", """{"biography": "x", "movie_credits": {"crew": [{"id": 70, "job": "Director", "release_date": "1990-01-01", "poster_path": "/x.jpg"}]}}""");

        _bench.Keep("personinfo:3", $$"""{"info": {}, "at": {{Shows.Now()}} }""");
        JsonObject counts = Films.People(_bench.Config, _bench.Db, [_bench.Films], _bench.Log.Add, false);

        Assert.Equal("""{"people": 12, "asked": 11, "fresh": 1, "failed": 0, "films": 11}""", StoredJson.Dump(counts));
        Assert.Equal("person/50 person/1 person/2 person/4 person/5 person/6 person/7 person/8 person/9 person/10 person/11", _bench.Asked);
        Assert.Equal(["  12 personne(s) à parcourir", "  11 interrogée(s), 1 déjà connue(s), 11 film(s) retenu(s), 0 en échec"], _bench.Log);
        Assert.Equal("", (string)_bench.Kept("personinfo:50")!["films"]![0]!["poster"]!);
    }

    [Fact]
    public void FifteenFailuresInARowStopThePass()
    {
        string names = string.Join(',', Enumerable.Range(1, 20).Select(x => $"\"A{x}\""));
        string ids = string.Join(',', Enumerable.Range(1, 20).Select(x => $"\"A{x}\": {x}"));
        _bench.Item("a", "films", "movie", $$"""{"directors": [{{names}}], "person_ids": {{{ids}}} }""");
        _bench.Web.Tmdb("person/2", """{"biography": "x"}""");

        Assert.Equal("TMDB injoignable : 15 échecs de suite, passe interrompue (relance-la pour reprendre où elle en était)", Assert.Throws<InvalidOperationException>(() => Films.People(_bench.Config, _bench.Db, [_bench.Films], _bench.Log.Add, false)).Message);
        Assert.Equal(17, _bench.Web.Asked.Length);
    }

    /// <summary>Le journal s'arrête à quarante remarques, et dit où en est la passe toutes les cent personnes.</summary>
    [Fact]
    public void TheLogStaysShort()
    {
        string names = string.Join(',', Enumerable.Range(1, 101).Select(x => $"\"A{x}\""));
        string ids = string.Join(',', Enumerable.Range(1, 101).Select(x => $"\"A{x}\": {x}"));
        _bench.Item("a", "films", "movie", $$"""{"directors": [{{names}}], "person_ids": {{{ids}}} }""");

        foreach (int id in Enumerable.Range(1, 101))
            _bench.Web.Tmdb($"person/{id}", """{"biography": "x", "profile_path": "/absente.jpg"}""");

        Films.People(_bench.Config, _bench.Db, [_bench.Films], _bench.Log.Add, false);
        Assert.Equal(40, _bench.Log.Count(x => x.Contains("pas de photo")));
        Assert.Equal(["  … les lignes suivantes de ce genre ne sont pas écrites", "  100/101 personne(s)", "  101 interrogée(s), 0 déjà connue(s), 0 film(s) retenu(s), 0 en échec"], _bench.Log.TakeLast(3));
    }

    // ---- outils

    /// <summary>On a le premier film d'une collection de quatre ; un n'a pas de date, un autre sort dans longtemps.</summary>
    private void Saga()
    {
        _bench.Item("a", "films", "movie", """{"tmdb": 1}""", "Saga");
        _bench.Web.Tmdb("movie/1", """{"id": 1, "belongs_to_collection": {"id": 50}}""");
        _bench.Web.Tmdb("collection/50", """{"parts": [{"id": 3, "title": "Trois"}, {"id": 4, "title": "Quatre", "release_date": "2999-01-01", "poster_path": "/absente.jpg"}, {"id": 2, "title": "Deux", "release_date": "1991-01-01", "poster_path": "/2.jpg"}, {"id": 1, "title": "Un", "release_date": "1990-01-01"}, {"title": "Sans numéro"}]}""");
        _bench.Image("w342", "/2.jpg");
    }

    private JsonObject Sagas(bool force) => Films.Sagas(_bench.Config, _bench.Db, new SagaFile(_bench.Config), _bench.Films, _bench.Log.Add, force);

    private JsonObject Person(long id, bool force = false) => Films.Person(_bench.Config, _bench.Db, id, _bench.Log.Add, force);
}
