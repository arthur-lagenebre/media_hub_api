using MediaHub.Catalog;
using MediaHub.Data;
using Microsoft.Data.Sqlite;

namespace MediaHub.Tests;

/// <summary>Les rayons « Parce que tu as aimé » : ce qui rapproche deux titres, ce qui en écarte, et le partage entre deux rayons.</summary>
public sealed class RecommenderTests : IDisposable
{
    private const string Day = "2026-01-01";

    private readonly string _folder = Directory.CreateTempSubdirectory("media-hub-api-").FullName;
    private readonly Database _db;
    private readonly Dictionary<string, RatedOpinion> _opinions = [];
    private readonly Dictionary<string, Touched> _touched = [];
    private readonly HashSet<string> _readable = ["films"];

    public RecommenderTests()
    {
        _db = new Database(Path.Combine(_folder, "hub.db"));
        _db.Prepare(TextWriter.Null);
    }

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        Directory.Delete(_folder, true);
    }

    // ---- les particularités d'un titre

    [Fact]
    public void ATitleHasFeatures()
    {
        Film("a", """{"directors": ["Éric"], "actors": ["1", "2", "3", "4", "5", "6"]}""", grp: " Saga ", year: "1994", genres: """[" Rire ", "RIRE", "", "Drame"]""");
        Candidate title = Index().Titles["a"];

        Assert.Equal(["actor 1=1", "actor 2=2", "actor 3=3", "actor 4=4", "actor 5=5", "decade 1990=1990", "director eric=Éric", "genre drame=Drame", "genre rire=Rire", "saga saga=Saga"], title.Features.Select(x => $"{x.Key.Kind} {x.Key.Key}={x.Value}").Order(StringComparer.Ordinal));
        Assert.Equal("saga", title.Saga);
    }

    [Theory]
    [InlineData("", null)]
    [InlineData("19", "190")]
    [InlineData("1994-05", "1990")]
    [InlineData("19x4", null)]
    public void TheDecadeIsReadFromTheYear(string year, string? expected)
    {
        Film("a", "{}", year: year);

        Assert.Equal(expected, Index().Titles["a"].Features.Keys.Where(x => x.Kind == "decade").Select(x => x.Key).SingleOrDefault());
    }

    // ---- les ancres

    [Fact]
    public void AnchorsAreLikedThenFinished()
    {
        foreach (string id in new[] { "a", "b", "c", "d", "e", "f" })
            Film(id, "{}", count: 2);

        Film("s", "{}", library: "series");
        Like("a", 1);
        Like("b", 5);
        Like("absent", 9);
        Like("s", 9);
        _opinions["c"] = new RatedOpinion("mid", 9);
        _touched["c"] = new Touched(2, 2, 9);
        _touched["d"] = new Touched(2, 2, 3);
        _touched["e"] = new Touched(1, 2, 9);
        _touched["f"] = new Touched(2, 2, 4);

        Assert.Equal(["b", "a", "f", "d"], Advise().PossibleAnchors().Select(x => x.Row.Id));
    }

    [Fact]
    public void OnlyTheLatestAnchorsCount()
    {
        foreach (int i in Enumerable.Range(10, 11))
        {
            Film($"f{i}", "{}");
            Like($"f{i}", i);
        }

        Assert.Equal(["f20", "f11"], Advise().PossibleAnchors().Select(x => x.Row.Id) is var found && found.Count() == 10 ? [found.First(), found.Last()] : []);
    }

    // ---- la proximité

    /// <summary>Vingt titres : « eric » est porté par trois d'entre eux, « commun » par neuf (plus de 40 %), « rire » par huit (40 % juste).</summary>
    [Fact]
    public void ARareFeatureWeighsMore()
    {
        Film("a", """{"directors": ["Éric"]}""", genres: """["Commun", "Rire"]""");
        Film("b", """{"directors": ["éric"], "tmdb_rating": {"vote": 7.5, "votes": 100}}""", genres: """["Commun", "Rire"]""");
        Film("c", """{"directors": ["Éric"], "tmdb_rating": {"vote": 2, "votes": 100}}""");

        foreach (int i in Enumerable.Range(10, 17))
            Film($"f{i}", "{}", genres: i < 16 ? """["Commun", "Rire"]""" : i == 16 ? """["Commun"]""" : "[]");

        RecommendationIndex index = Index();
        (double score, List<(double Weight, string Kind, string Text)> common, double bonus, double malus) = Advise(index).Breakdown(index.Titles["a"], index.Titles["b"]);

        Assert.Equal(["director Éric", "genre Rire"], common.Select(x => $"{x.Kind} {x.Text}"));
        Assert.Equal((3 * Math.Log(20 / 3.0), Math.Log(20 / 8.0)), (common[0].Weight, common[1].Weight));
        Assert.Equal((0.3, 0), (Math.Round(bonus, 9), malus));
        Assert.Equal(common[0].Weight + common[1].Weight + 0.3, score, 9);
        Assert.Equal(-0.6, Advise(index).Breakdown(index.Titles["a"], index.Titles["c"]).Bonus);
    }

    [Fact]
    public void WhatLooksLikeADislikedTitleGoesDown()
    {
        Film("a", """{"directors": ["Éric"]}""");
        Film("b", """{"directors": ["Éric", "Zoé"]}""", year: "1990");
        Film("non", """{"directors": ["Zoé"]}""", year: "1990");
        Film("autre", """{"directors": ["Éric"]}""", type: "show");
        Fill(3);
        _opinions["non"] = new RatedOpinion("down", 1);
        _opinions["autre"] = new RatedOpinion("down", 1);
        RecommendationIndex index = Index();

        Assert.Equal(0.3 * 3 * Math.Log(6 / 2.0), Advise(index).Breakdown(index.Titles["a"], index.Titles["b"]).Malus, 9);

        Film("non2", """{"directors": ["A", "B", "C", "D"]}""");
        Film("b", """{"directors": ["Éric", "Zoé", "A", "B", "C", "D"]}""");
        _opinions["non2"] = new RatedOpinion("down", 1);
        index = Index();
        Assert.Equal(1.5, Advise(index).Breakdown(index.Titles["a"], index.Titles["b"]).Malus);
    }

    // ---- les rayons

    [Fact]
    public void AShelfNeedsTwoAnchorsAndFourTitles()
    {
        Group("Éric", 4);
        Group("Zoé", 3);
        Fill(20);
        Assert.Empty(Advise().Attempts());

        Like("aimé Éric", 1);
        Assert.Empty(Advise().Attempts());

        Like("aimé Zoé", 1);
        Assert.Equal(["aimé Zoé 3 False", "aimé Éric 4 True"], Advise().Attempts().Select(x => $"{x.Shelf.Anchor.Row.Id} {x.Shelf.Cards.Count} {x.Kept}").Order(StringComparer.Ordinal));
        Assert.Equal("aimé Éric", Advise().Shelves().Single().Anchor.Row.Id);
        Assert.Equal([new Reason("director", "Éric")], Advise().Shelves()[0].Cards[0].Why);
    }

    [Fact]
    public void SomeTitlesAreNeverProposed()
    {
        Group("Éric", 8);
        Fill(20);
        Film("série", """{"directors": ["Éric"]}""", type: "show");
        Film("ailleurs", """{"directors": ["Éric"]}""", library: "series");
        Film("saga1", """{"directors": ["Éric"], "tmdb_rating": {"vote": 9, "votes": 99}}""", grp: "Saga");
        Film("saga2", """{"directors": ["Éric"]}""", grp: "SAGA");
        Like("aimé Éric", 2);
        Like("f1", 1);
        _touched["Éric 1"] = new Touched(0, 1, 1);
        _opinions["Éric 2"] = new RatedOpinion("down", 1);
        _opinions["Éric 3"] = new RatedOpinion("mid", 1);

        Assert.Equal(["saga1", "Éric 3", "Éric 4", "Éric 5", "Éric 6", "Éric 7", "Éric 8"], Advise().Shelves().Single().Cards.Select(x => x.Title.Row.Id));
    }

    /// <summary>La décennie seule ne rapproche pas ; avec autre chose, elle s'ajoute aux raisons, deux au plus.</summary>
    [Fact]
    public void TheDecadeIsNeverEnough()
    {
        Film("a", """{"directors": ["Éric"]}""", year: "1990", genres: """["Rire"]""");
        Film("b", "{}", year: "1991");
        Film("c", "{}", year: "1992", genres: """["Rire"]""");
        Film("d", """{"directors": ["Éric"]}""", year: "1993", genres: """["Rire"]""");
        Fill(20);
        Like("a", 1);
        Like("f1", 1);
        Shelf shelf = Advise().Attempts().Single(x => x.Shelf.Anchor.Row.Id == "a").Shelf;

        Assert.Equal(["d: director=Éric genre=Rire", "c: genre=Rire decade=1990"], shelf.Cards.Select(x => $"{x.Title.Row.Id}: {string.Join(' ', x.Why.Select(y => $"{y.Kind}={y.Value}"))}"));
    }

    /// <summary>Deux ancres du même réalisateur : chacune prend douze titres, puis une carte à son tour, sans doublon, 48 au plus.</summary>
    [Fact]
    public void TwoShelvesShareWhatIsLeft()
    {
        Group("Éric", 130);
        Film("aimé aussi", """{"directors": ["Éric"]}""");
        Fill(250);
        Like("aimé Éric", 1);
        Like("aimé aussi", 1);
        List<Shelf> shelves = Advise().Shelves();

        Assert.Equal([48, 48], shelves.Select(x => x.Cards.Count));
        Assert.Equal(96, shelves.SelectMany(x => x.Cards).DistinctBy(x => x.Title.Row.Id).Count());
        Assert.Equal(shelves.Select(x => x.Anchor.Row.Id), new[] { "aimé Éric", "aimé aussi" }.OrderBy(x => Recommender.DailyRank(Day, "alice", x), StringComparer.Ordinal));
    }

    [Fact]
    public void ThereAreTwoShelvesAtMost()
    {
        foreach (string name in new[] { "A", "B", "C" })
        {
            Group(name, 5);
            Like($"aimé {name}", 1);
        }

        Fill(30);
        Assert.Equal((2, 2), (Advise().Shelves().Count, Advise().Attempts().Count));
    }

    // ---- outils

    private RecommendationIndex Index() => new(_db.Query("SELECT * FROM items", ItemRow.Read));

    private Recommender Advise(RecommendationIndex? index = null) => new(index ?? Index(), _opinions, _touched, _readable, "alice", Day);

    private void Like(string id, long updated) => _opinions[id] = new RatedOpinion("up", updated);

    /// <summary>Un titre aimable et `count` autres du même réalisateur.</summary>
    private void Group(string director, int count)
    {
        foreach (string id in Enumerable.Range(1, count).Select(x => $"{director} {x}").Prepend($"aimé {director}"))
            Film(id, $$"""{"directors": ["{{director}}"]}""");
    }

    /// <summary>Des titres sans rien de commun.</summary>
    private void Fill(int count)
    {
        foreach (int i in Enumerable.Range(1, count))
            Film($"f{i}", "{}");
    }

    private void Film(string id, string meta, string type = "movie", string library = "films", string grp = "", string year = "", string genres = "[]", long count = 1) => _db.Execute("INSERT OR REPLACE INTO items(id, lib, type, title, sort, grp, year, genres, count, meta) VALUES(@1, @2, @3, @1, @1, @4, @5, @6, @7, @8)", id, library, type, grp, year, genres, count, meta);
}
