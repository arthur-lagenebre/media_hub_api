using System.Globalization;
using MediaHub.Catalog;
using MediaHub.Data;
using Microsoft.Data.Sqlite;

namespace MediaHub.Tests;

/// <summary>Les lignes du catalogue et ce qu'on en déduit : notes, artistes, sagas, films manquants, personnes.</summary>
public sealed class CatalogRowsTests : IDisposable
{
    private readonly string _folder = Directory.CreateTempSubdirectory("media-hub-api-").FullName;
    private readonly Database _db;

    public CatalogRowsTests()
    {
        _db = new Database(Path.Combine(_folder, "hub.db"));
        _db.Prepare(TextWriter.Null);
    }

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        Directory.Delete(_folder, true);
    }

    // ---- un élément

    [Theory]
    [InlineData("""{"tmdb_rating": {"vote": 7.5, "votes": 25}}""", 7.5, 25)]
    [InlineData("""{"tmdb_rating": {"vote": 7.5, "votes": 24}}""", null, 0)]
    [InlineData("""{"tmdb_rating": {"vote": 0, "votes": 100}}""", null, 0)]
    [InlineData("{}", null, 0)]
    [InlineData("abîmé", null, 0)]
    public void ARatingNeedsVotes(string meta, double? vote, long votes) => Assert.Equal((vote, votes), Item("a", meta).Rating);

    [Fact]
    public void AnItemReadsItsMeta()
    {
        ItemRow plain = Item("a", """{"credits": [{"id": "1"}]}""", grp: "Été", year: "1990");
        ItemRow full = Item("b", """{"credits": [{"id": "1"}, {"id": "2"}], "artist_id": "x", "tmdb": "movie/12", "date": "1990-05-01"}""", year: "1991", genres: """["Rock", 5, "Pop"]""");

        Assert.Equal((0, "ete", null, "1990"), (plain.Credits.Count, plain.ArtistKey, plain.TmdbFilm, plain.ReleaseDate));
        Assert.Equal((2, "x", 12, "1990-05-01"), (full.Credits.Count, full.ArtistKey, full.TmdbFilm, full.ReleaseDate));
        Assert.Equal(["Rock", "Pop"], full.Genres);
        Assert.Empty(plain.Genres);
    }

    [Fact]
    public void AnAlbumShowsTheCorrectedNameOfItsArtist()
    {
        Dictionary<string, string> names = new() { ["x"] = "Neuf" };
        ItemRow renamed = Item("a", """{"artist_id": "x", "artist": "Vieux", "k": 1}""", grp: "Vieux", year: "1990", genres: """["Rock"]""").Renamed(names);

        Assert.Equal(("Neuf", """{"artist_id":"x","artist":"Neuf","k":1}""", "a", "1990", "Rock"), (renamed.Group, renamed.MetaText, renamed.Id, renamed.Year, renamed.Genres.Single()));
        ItemRow other = Item("b", """{"artist_id": "y"}""");
        ItemRow shared = Item("c", """{"artist_id": "x", "credits": [{}, {}]}""");
        Assert.Same(other, other.Renamed(names));
        Assert.Same(shared, shared.Renamed(names));
    }

    // ---- les artistes

    [Fact]
    public void AlbumsAreGroupedByArtist()
    {
        List<ArtistRow> artists = ArtistRow.Regroup([Item("3", Of("x"), grp: "Été", genres: """["Rock"]""", added: 5), Item("2", Of("x"), grp: "Été", year: "1990", genres: """["Rock", "Jazz"]""", added: 9), Item("1", Of("x"), grp: "Été", year: "1980"), Item("4", "{}", grp: "Various Artists")]);

        Assert.Equal(("x", "Été", "Été", "ete", "E", 9, 3, "artist", ""), (artists[0].Id, artists[0].Title, artists[0].Group, artists[0].Sort, artists[0].Letter, artists[0].Added, artists[0].Count, artists[0].Type, artists[0].Year));
        Assert.Equal(["1", "2", "3"], artists[0].Albums.Select(x => x.Id));
        Assert.Equal(["Jazz", "Rock"], artists[0].Genres);
        Assert.Equal((null, 0), artists[0].Rating);
        Assert.Equal(("various artists", "Artistes divers", "~artistes divers"), (artists[1].Id, artists[1].Title, artists[1].Sort));

        static string Of(string artist) => $$"""{"artist_id": "{{artist}}"}""";
    }

    [Fact]
    public void AnArtistIsNamedByTheirOwnAlbumFirst()
    {
        ItemRow shared = Item("a", """{"credits": [{"id": "y", "name": "Autre"}, {"id": "x", "name": "Seul"}]}""", grp: "Autre & Seul");

        Assert.Equal("Moi", ArtistRow.TaggedName([shared, Item("b", "{}", grp: "Moi")], "x"));
        Assert.Equal("Artiste inconnu", ArtistRow.TaggedName([Item("c", "{}")], "x"));
        Assert.Equal("Seul", ArtistRow.TaggedName([shared], "x"));
        Assert.Equal("Artiste inconnu", ArtistRow.TaggedName([shared], "z"));
        Assert.Equal("~artiste inconnu", ArtistRow.Regroup([Item("d", "{}")]).Single().Sort);
    }

    // ---- les sagas

    [Fact]
    public void FilmsAreOrderedByRelease()
    {
        ItemRow[] films = [Item("sans", "{}", sort: "a"), Item("p2", """{"date": "1990-01-01", "part": 2}""", sort: "a"), Item("p1", """{"date": "1990-01-01", "part": 1}""", sort: "z"), Item("p", """{"date": "1990-01-01"}""", sort: "b"), Item("q", """{"date": "1990-01-01"}""", sort: "a"), Item("o", """{"date": "1990-01-01"}""", sort: "a"), Item("an", "{}", year: "1989")];

        Assert.Equal(["an", "p1", "p2", "o", "q", "p", "sans"], SagaGroups.ByRelease(films).Select(x => x.Id));
    }

    [Fact]
    public void ASagaIsShownWithItsBestRatingAndItsYears()
    {
        var saga = SagaRow.Of("Épopée", [Rated("a", 7, 100, "1990", "Drame"), Rated("b", 8, 30, "1980", "Action"), Rated("c", 8, 50, "", "Drame"), Item("d", "{}", added: 9)]);

        Assert.Equal(("saga", "Épopée", "epopee", "E", "", "1980", 9, 4), (saga.Type, saga.Title, saga.Sort, saga.Letter, saga.Group, saga.Year, saga.Added, saga.Count));
        Assert.Equal((8.0, 50), saga.Rating);
        Assert.Equal(["1980", "1990"], saga.Years);
        Assert.Equal(["Drame", "Action"], saga.Genres);
        Assert.Equal(Convert.ToHexStringLower(System.Security.Cryptography.SHA1.HashData("films\0saga:Épopée"u8))[..16], saga.Id);
        Assert.Empty(SagaRow.Of("x", [Item("e", "{}")]).Years);

        ItemRow Rated(string id, double vote, int votes, string year, string genre) => Item(id, $$$"""{"tmdb_rating": {"vote": {{{vote.ToString(CultureInfo.InvariantCulture)}}}, "votes": {{{votes}}}} }""", year: year, genres: $"[\"{genre}\"]");
    }

    [Fact]
    public void OwnedSagasKeepTheRankOfTheList()
    {
        List<OwnedSaga> owned = SagaGroups.Owned([new Saga("Une", [3, 1, 2]), new Saga("Vide", [9])], [Film("b1", 1, "b"), Film("a1", 1, "a"), Film("x2", 2), Item("sans", "{}")]);

        Assert.Equal("Une", owned.Single().Name);
        Assert.Equal(["a1 2", "b1 2", "x2 3"], owned[0].Films.Select(x => $"{x.Film.Id} {x.Rank}"));
    }

    /// <summary>« B » n'a plus de film à elle : son seul film rangé l'est dans « A ». « Seule » n'a qu'un film et cache l'étiquette du même nom.</summary>
    [Fact]
    public void SagasBecomeOneCard()
    {
        ItemRow[] rows = [Film("1", 1), Film("2", 2, grp: "Étiquette"), Film("3", 3, grp: "Étiquette"), Film("4", 4, grp: "Étiquette"), Film("5", 5, grp: "Seule"), Film("6", 6, grp: "Seule"), Film("7", 7, grp: "Isolé"), Item("8", "{}", type: "show", grp: "Isolé")];
        List<OwnedSaga> custom = SagaGroups.Owned([new Saga("A", [1, 2]), new Saga("B", [2, 1]), new Saga("Seule", [5])], rows);
        List<GridRow> grid = SagaGroups.Collapse(rows, custom);

        Assert.Equal(["5", "6", "7", "8", "A:1,2", "Étiquette:2,3,4"], grid.Select(x => x is SagaRow saga ? $"{saga.Title}:{string.Join(',', saga.Members.Select(y => y.Id))}" : x.Id));
    }

    // ---- les films manquants

    private const string Info = """
        {"films": {"1": {"title": "Un", "year": 1990, "date": "1990-01-01", "poster": "/a"}, "2": {"title": "Deux", "date": "2999-01-01"}, "3": {"title": "Trois"}, "4": {"title": "Quatre", "date": "2000-01-01T00:00"}, "5": null},
         "collections": {"S": {"films": [1, 4, 2, 3, 5, "x", 6]}, "Vide": {}}}
        """;

    [Fact]
    public void AListSaysWhatIsMissing()
    {
        List<MissingFilm> missing = new MissingFilms(JsonRead.Parse(Info)).OfList([4, 1, 2, 3, 5, 6], new HashSet<long> { 4 });

        Assert.Equal([new MissingFilm(1, "Un", "1990", 2, "/img/film/1"), new MissingFilm(2, "Deux", "", 3, "") { Coming = true }, new MissingFilm(3, "Trois", "", 4, "") { Coming = true }], missing);
    }

    [Fact]
    public void ACollectionRanksOurFilms()
    {
        var films = new MissingFilms(JsonRead.Parse(Info));
        (Dictionary<string, long>? ranks, List<MissingFilm> missing) = films.OfCollection("S", [Film("a", 4), Film("b", 4)], []);

        Assert.Equal(["a 2", "b 2"], ranks!.Select(x => $"{x.Key} {x.Value}"));
        Assert.Equal([new MissingFilm(1, "Un", "1990", 1, "/img/film/1") { Ignorable = true }], missing);
        Assert.Empty(films.OfCollection("S", [Film("a", 4)], [1]).Missing);
    }

    [Theory]
    [InlineData("S", 99)]
    [InlineData("Inconnue", 4)]
    [InlineData("Vide", 4)]
    public void ACollectionThatIsNotOursSaysNothing(string name, long film)
    {
        (Dictionary<string, long>? ranks, List<MissingFilm> missing) = new MissingFilms(JsonRead.Parse(Info)).OfCollection(name, [Film("a", film), Film("b", 1)], []);

        Assert.Null(ranks);
        Assert.Empty(missing);
    }

    // ---- les personnes

    [Fact]
    public void PeopleAreFoundWithWhatALibrarySays()
    {
        var index = new PeopleIndex([
            Item("a", """{"directors": ["Éric  Durand", "éric durand"], "actors": [{"name": "Éric Durand"}, "Zoé", {"role": "x"}, 5, " "], "person_ids": {"eric durand": 5, "Zoé": 0, "": 3}}"""),
            Item("b", """{"actors": ["éric durand"], "person_ids": {"Éric Durand": 6}}"""),
            Item("c", """{"actors": ["éric durand"], "person_ids": {"Éric Durand": 5}}""", library: "series")]);
        Person eric = index.Find("ERIC DURAND")!;

        Assert.Equal(["a"], eric.Directed);
        Assert.Equal(["a", "b", "c"], eric.Played);
        Assert.Equal((2, 1), (eric.Titles["films"], eric.Titles["series"]));
        Assert.Equal((null, 5, null), (eric.TmdbId(["films"]), eric.TmdbId(["series"]), eric.TmdbId(["autre"])));
        Assert.Equal(("éric durand", "éric durand", null), (eric.Spelling(["films"]), eric.Spelling(["series"]), eric.Spelling(["autre"])));
        Assert.Null(index.Find("Zoé")!.TmdbId(["films"]));
        Assert.Null(index.Find("inconnue"));
    }

    [Fact]
    public void ASearchPutsTheExactNameFirst()
    {
        string names = string.Join(',', new[] { "Marianne", "Anne", "Annette", "Annick", "Johanne", "Suzanne", "Roxanne", "Jeanne", "Lianne", "Bob" }.Select(x => $"\"{x}\""));
        var index = new PeopleIndex([Item("a", $$"""{"actors": [{{names}}]}"""), Item("b", """{"actors": ["Annette", "Suzanne"]}"""), Item("c", """{"actors": ["Vanne"]}""", library: "series")]);

        Assert.Equal(["Anne 1", "Annette 2", "Suzanne 2", "Jeanne 1", "Johanne 1", "Lianne 1", "Marianne 1", "Roxanne 1"], index.Search("anne", ["films"]).Select(x => $"{x.Name} {x.Titles}"));
        Assert.Equal(["Vanne 1"], index.Search("anne", ["series"]).Select(x => $"{x.Name} {x.Titles}"));
    }

    // ---- outils

    private ItemRow Film(string id, long tmdb, string sort = "x", string grp = "") => Item(id, $$"""{"tmdb": "movie/{{tmdb}}"}""", sort: sort, grp: grp);

    private ItemRow Item(string id, string meta, string library = "films", string type = "movie", string grp = "", string year = "", string genres = "[]", string sort = "x", long added = 1)
    {
        _db.Execute("INSERT OR REPLACE INTO items(id, lib, type, title, sort, grp, year, genres, added, meta) VALUES(@1, @2, @3, 'Titre', @4, @5, @6, @7, @8, @9)", id, library, type, sort, grp, year, genres, added, meta);

        return _db.One("SELECT * FROM items WHERE id=@1", ItemRow.Read, id)!;
    }
}
