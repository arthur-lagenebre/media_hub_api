using System.Net;
using System.Text.Json.Nodes;
using MediaHub.Enrich;

namespace MediaHub.Tests;

/// <summary>De quelle série parle un dossier, et les outils de lecture qui servent à le dire.</summary>
public sealed class ShowLookupTests : IAsyncLifetime
{
    private const string Shared = "titre partagé avec Dark (1990) [id 2]";
    private const string Far = "titre trouvé éloigné de la recherche";

    private readonly string _folder = Directory.CreateTempSubdirectory("media-hub-api-").FullName;
    private FakeWeb _web = null!;
    private Tmdb _tmdb = null!;

    public async ValueTask InitializeAsync()
    {
        _web = await FakeWeb.StartAsync();
        _tmdb = new Tmdb(new HubConfig([], _folder, IPAddress.Loopback, 0, false) { TmdbKey = "k", WebFake = _web.Address }, false);
    }

    public async ValueTask DisposeAsync()
    {
        await _web.DisposeAsync();
        Directory.Delete(_folder, true);
    }

    [Theory]
    [InlineData("Dark {tmdb-7}", "9", "9")]
    [InlineData("Dark {tmdb-7}", null, "7")]
    [InlineData("Dark {tmdb-7}", "", "7")]
    public void AChosenNumberNeedsNoSearch(string folder, string? forced, string expected)
    {
        Assert.Equal((expected, 0), (Resolve(folder, forced).Id, _web.Asked.Length));
    }

    [Fact]
    public void ASeasonFolderBelongsToItsShow() => Assert.Equal("7", Resolve(Path.Combine("Dark {tmdb-7}", "Saison 1"), null).Id);

    [Fact]
    public void TheYearIsForgottenWhenItFindsNothing()
    {
        _web.Tmdb("search/tv", """{"results": []}""");

        Assert.Null(Resolve("Dark (2017)", null).Id);
        Assert.Equal([true, false], _web.Asked.Select(x => x.Contains("query=Dark&first_air_date_year=2017&")));
        _web.Forget();
        Assert.Null(Resolve("Dark", null).Id);
        Assert.Single(_web.Asked);
    }

    [Fact]
    public void AFailedSearchFindsNothing() => Assert.Null(Resolve("Dark", null).Id);

    [Theory]
    [InlineData("""{"id": 1, "name": "Dark"}""", "1", "")]
    [InlineData("""{"id": 1, "name": "Dark Matter", "vote_count": 500}, {"id": 2, "name": " DARK ", "vote_count": 50}""", "2", "")]                                       // un titre exact qui pèse assez
    [InlineData("""{"id": 1, "name": "Dark Matter", "vote_count": 501}, {"id": 2, "name": "Dark", "vote_count": 50}""", "1", Far)]
    [InlineData("""{"id": 1, "name": "Dark Matter"}, {"id": 2, "name": "Dark", "vote_count": 49}""", "1", Far)]
    [InlineData("""{"id": 1, "name": "Dark", "first_air_date": "2017-01-01"}, {"id": 2, "name": "Dark", "first_air_date": "1990-01-01"}""", "1", Shared)]
    public void TheBestResultIsChosen(string results, string expected, string doubts)
    {
        _web.Tmdb("search/tv", $$"""{"results": [{{results}}]}""");

        Assert.Equal((expected, doubts), Resolve("Dark", null));
    }

    [Fact]
    public void AnUndatedTwinIsStillNamed()
    {
        _web.Tmdb("search/tv", """{"results": [{"id": 1, "name": "Dark"}, {"id": 2, "name": "Dark"}]}""");

        Assert.Equal("titre partagé avec Dark (?) [id 2]", Resolve("Dark", null).Doubts);
    }

    // ---- la ressemblance, comparée à difflib

    [Theory]
    [InlineData("", "", 1.0)]
    [InlineData("a", "", 0.0)]
    [InlineData("abcd", "bcde", 0.75)]
    [InlineData("les soprano", "the sopranos", 0.782608695652174)]
    [InlineData("dark", "dark matter", 0.5333333333333333)]
    [InlineData("abab", "baba", 0.75)]
    [InlineData("été \U0001F600", "ete \U0001F600", 0.6)]
    [InlineData("private thread volatile", "private volatile thread", 0.6956521739130435)]
    public void TextsAreComparedLikePython(string a, string b, double expected) => Assert.Equal(expected, Similarity.Ratio(a, b));

    /// <summary>À partir de 200 caractères, difflib ignore ceux qui reviennent trop souvent.</summary>
    [Fact]
    public void FrequentCharactersOfALongTextAreIgnored()
    {
        Assert.Equal(0.0, Similarity.Ratio(string.Concat(Enumerable.Repeat("ab", 100)), string.Concat(Enumerable.Repeat("ba", 100))));
        Assert.Equal(0.5826330532212886, Similarity.Ratio(new string('a', 150) + "bcd", new string('x', 100) + new string('a', 101) + "bcd"));
        Assert.Equal(0.0761904761904762, Similarity.Ratio("bcd" + new string('a', 5), "bcd" + new string('a', 199)));
    }

    // ---- lire un JSON

    [Fact]
    public void MissingFieldsAreNull()
    {
        JsonNode node = JsonNode.Parse("""{"t": "x", "n": 5, "d": 5.5, "z": 0, "l": [1], "o": {"a": 1}, "b": true}""")!;

        Assert.Equal(("x", null, null), (node.Field("t").Str(), node.Field("n").Str(), node.Field("absent").Field("a")));
        Assert.Equal(("x", "5", "", "", "True"), (node.Field("t").TextOr(), node.Field("n").TextOr(), node.Field("z").TextOr(), node.Field("absent").TextOr(), node.Field("b").TextOr()));
        Assert.Equal((5, null, null), (node.Field("n").Integer(), node.Field("d").Integer(), node.Field("t").Integer()));
        Assert.Equal((5.5, 0, 0), (node.Field("d").Number(), node.Field("t").Number(), node.Field("absent").Number()));
        Assert.Equal((1, 0), (node.Field("l").List().Count(), node.Field("o").List().Count()));
    }

    private (string? Id, string Doubts) Resolve(string folder, string? forced)
    {
        List<string> doubts = [];
        string? id = ShowLookup.Resolve(_tmdb, Path.Combine(_folder, folder), forced, doubts);

        return (id, string.Join('|', doubts));
    }
}
