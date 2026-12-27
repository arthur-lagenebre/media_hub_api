using System.Text.Json.Nodes;
using MediaHub.Catalog;

namespace MediaHub.Tests;

/// <summary>L'éditeur de sagas, tel que l'administrateur s'en sert. Les règles du fichier sont dans SagaFileTests.</summary>
public sealed class SagaEndpointsTests : IAsyncLifetime
{
    private readonly CatalogHub _hub = new(x => x.MapSagas());

    public async ValueTask InitializeAsync()
    {
        await _hub.StartAsync();
        _hub.Item("a", "films", "movie", "{'tmdb': 1, 'date': '1990-05-01'}", grp: "Étoile", year: "1990", sort: "b");
        _hub.Item("a2", "films", "movie", "{'tmdb': 1}", sort: "c");
        _hub.Item("b", "films", "movie", "{'tmdb': 2}", title: "Été", grp: "Étoile", year: "1980", sort: "d");
        _hub.Item("c", "films", "movie", title: "Sans numéro");
        _hub.Item("s", "series", "show", "{'tmdb': 7}");
        _hub.Keep("sagainfo", "{'films': {'9': {'title': 'Neuf', 'year': 2000, 'date': '2000-01-01', 'poster': '/x'}}}");
    }

    public ValueTask DisposeAsync() => _hub.DisposeAsync();

    [Fact]
    public async Task OnlyTheAdministratorEditsSagas()
    {
        foreach (string path in new[] { "/api/sagas", "/api/sagas/films" })
            Assert.StartsWith("403 ", await _hub.SaidAsync(path));

        foreach (string path in new[] { "/api/sagas", "/api/sagas/add", "/api/sagas/ignore" })
            Assert.StartsWith("403 ", await _hub.PostAsync(path, "{}", _hub.Alice));
    }

    [Fact]
    public async Task SagasAreSavedThenDescribed()
    {
        Assert.Equal("""200 {"version":"","ignored":[],"sagas":[]}""", await _hub.SaidAsync("/api/sagas", _hub.Chief));
        Assert.StartsWith("200 ", await _hub.PostAsync("/api/sagas", "{'version': '', 'sagas': [{'name': 'Une', 'films': [1, 9, 8]}]}"));
        JsonObject list = await _hub.JsonAsync("/api/sagas", _hub.Chief);

        JsonArray films = list["sagas"]![0]!["films"]!.AsArray();
        Assert.Equal(("Une", "a", "1990-05-01"), ((string)list["sagas"]![0]!["name"]!, (string)films[0]!["item"]!["id"]!, (string)films[0]!["date"]!));
        Assert.Equal("""{"tmdb":9,"date":"2000-01-01","item":null,"title":"Neuf","year":"2000","cover":"/img/film/9"}""", films[1]!.ToJsonString());
        Assert.Equal("""{"tmdb":8,"date":"","item":null}""", films[2]!.ToJsonString());

        Assert.StartsWith("409 ", await _hub.PostAsync("/api/sagas", "{'version': 'x', 'sagas': []}"));
        Assert.Equal("400 version illisible", await _hub.PostAsync("/api/sagas", "{'version': 5, 'sagas': []}"));
        Assert.StartsWith("200 ", await _hub.PostAsync("/api/sagas", "{'sagas': []}"));
        Assert.Empty((await _hub.JsonAsync("/api/sagas", _hub.Chief))["sagas"]!.AsArray());
    }

    [Fact]
    public async Task FilmsAreAddedByNumberOrByItem()
    {
        Assert.StartsWith("200 ", await _hub.PostAsync("/api/sagas/add", "{'name': 'Une', 'films': ['movie/9'], 'items': ['b', 'a']}"));
        JsonObject added = JsonNode.Parse((await _hub.PostAsync("/api/sagas/add", "{'name': 'UNE', 'films': [8]}"))[4..])!.AsObject();

        Assert.Equal(("Une", "9 2 1 8"), ((string)added["name"]!, CatalogHub.Of(added["sagas"]![0]!["films"], "tmdb")));
    }

    [Theory]
    [InlineData("add", "{'name': 'Une'}", "400 aucun film à ajouter")]
    [InlineData("add", "{'name': 'Une', 'films': ['x']}", "400 identifiant TMDB illisible (\"x\")")]
    [InlineData("add", "{'films': [1]}", "400 donne un nom à la saga")]
    [InlineData("add", "{'name': 'Une', 'items': ['x']}", "404 film inconnu")]
    [InlineData("add", "{'name': 'Une', 'items': ['s']}", "404 film inconnu")]
    [InlineData("add", "{'name': 'Une', 'items': ['c']}", "400 « Sans numéro » n'a pas d'identifiant TMDB : étiquette-le avec Metadata.py")]
    [InlineData("ignore", "{}", "400 identifiant TMDB illisible")]
    [InlineData("ignore", "{'tmdb': 9, 'ignore': 'oui'}", "400 « ignore » vaut vrai ou faux")]
    public async Task AWrongRequestIsRefused(string action, string body, string expected)
    {
        Assert.Equal(expected, await _hub.PostAsync($"/api/sagas/{action}", body));
        Assert.False(File.Exists(Path.Combine(_hub.Config.Data, "sagas.json")));
    }

    [Fact]
    public async Task AMissingFilmIsHiddenThenShown()
    {
        await _hub.PostAsync("/api/sagas/ignore", "{'tmdb': 9}");
        await _hub.PostAsync("/api/sagas/ignore", "{'tmdb': 8, 'ignore': true}");
        Assert.Equal("""[{"tmdb":8},{"tmdb":9,"title":"Neuf","year":"2000"}]""", new JsonArray([.. (await _hub.JsonAsync("/api/sagas", _hub.Chief))["ignored"]!.AsArray().OrderBy(x => (int)x!["tmdb"]!).Select(x => x!.DeepClone())]).ToJsonString());

        await _hub.PostAsync("/api/sagas/ignore", "{'tmdb': 9, 'ignore': false}");
        Assert.Equal("8", CatalogHub.Of((await _hub.JsonAsync("/api/sagas", _hub.Chief))["ignored"], "tmdb"));
    }

    [Fact]
    public async Task ADamagedFileIsSaid()
    {
        File.WriteAllText(Path.Combine(_hub.Config.Data, "sagas.json"), "abîmé");

        Assert.True((bool)(await _hub.JsonAsync("/api/sagas", _hub.Chief))["damaged"]!);
    }

    [Theory]
    [InlineData("", "1 2", 2)]
    [InlineData("?q=ETE", "2", 1)]
    [InlineData("?q=etoile", "1 2", 2)]
    [InlineData("?group=%C3%89toile", "2 1", 2)]
    [InlineData("?group=etoile", "", 0)]
    [InlineData("?limit=1", "1", 2)]
    [InlineData("?limit=0", "1", 2)]
    [InlineData("?limit=x", "1 2", 2)]
    public async Task FilmsThatMayJoinASagaAreListed(string query, string expected, int total)
    {
        JsonObject found = await _hub.JsonAsync($"/api/sagas/films{query}", _hub.Chief);

        Assert.Equal((expected, total), (CatalogHub.Of(found["films"], "tmdb"), (int)found["total"]!));
    }
}
