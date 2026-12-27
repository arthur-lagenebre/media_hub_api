using System.Text.Json.Nodes;
using MediaHub.Data;
using MediaHub.Scan;
using Microsoft.Data.Sqlite;

namespace MediaHub.Tests;

/// <summary>Les corrections d'un album : ce qu'une requête peut demander, la ligne corrigée, et ce que valaient les champs avant.</summary>
public sealed class AlbumEditsTests : IDisposable
{
    private const string Unknown = "champ inconnu : un album se corrige par title, year, genres, label, type, poster";

    private readonly string _folder = Directory.CreateTempSubdirectory("media-hub-api-").FullName;

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        Directory.Delete(_folder, true);
    }

    // ---- la requête

    [Fact]
    public void ARequestChangesOrResetsFields()
    {
        (JsonObject changes, List<string> resets) = AlbumEdits.ParseBody(Json("""{"title": " Un ", "year": 1999, "genres": ["Rock"], "label": "", "type": "ep", "poster": null}"""));

        Assert.Equal("""{"title": "Un", "year": "1999", "genres": ["Rock"], "label": "", "type": "ep"}""", StoredJson.Dump(changes));
        Assert.Equal(["poster"], resets);
        Assert.Equal(["title", "type"], AlbumEdits.ParseBody(Json("""{"title": null, "type": null}""")).Resets);
    }

    [Theory]
    [InlineData("{}", "rien à corriger")]
    [InlineData("""{"autre": 1}""", Unknown)]
    [InlineData("""{"autre": null}""", Unknown)]
    [InlineData("""{"title": "Un", "poster": "x"}""", "poster : seul null le rétablit ; l'image s'envoie à /api/item/<id>/poster")]
    [InlineData("""{"title": " "}""", "titre : de 1 à 300 caractères")]
    [InlineData("""{"year": "99"}""", "année : quatre chiffres, de 1000 à l'an prochain")]
    [InlineData("""{"genres": "Rock"}""", "genres : une liste de 20 au plus")]
    [InlineData("""{"label": 5}""", "label : du texte, sans caractère de contrôle")]
    [InlineData("""{"type": "Album"}""", "type : album, ep, single, compilation, live, soundtrack, remix")]
    [InlineData("""{"type": 5}""", "type : album, ep, single, compilation, live, soundtrack, remix")]
    public void AWrongRequestIsRefused(string body, string message) => Assert.Equal(message, Assert.Throws<InvalidEdit>(() => AlbumEdits.ParseBody(Json(body))).Message);

    [Fact]
    public void TextsHaveALimit()
    {
        AlbumEdits.ParseBody(new JsonObject { ["title"] = new string('a', 300), ["label"] = new string('a', 200) });

        Assert.Equal("titre : 300 caractères au plus", Assert.Throws<InvalidEdit>(() => AlbumEdits.ParseBody(new JsonObject { ["title"] = new string('a', 301) })).Message);
        Assert.Equal("label : 200 caractères au plus", Assert.Throws<InvalidEdit>(() => AlbumEdits.ParseBody(new JsonObject { ["label"] = new string('a', 201) })).Message);
    }

    // ---- la ligne

    [Fact]
    public void ACorrectedAlbumKeepsItsOriginal()
    {
        JsonObject row = Album("""{"release_types": ["album", "live", "ep"], "label": "Ancien", "disque": 1}""");
        JsonObject written = AlbumEdits.Apply(row, Json("""{"title": "Été", "year": "2001", "genres": ["Pop"], "label": "", "type": "live"}"""));

        Assert.Equal(("Été", "ete", "E", "2001", """["Pop"]"""), ((string)written["title"]!, (string)written["sort"]!, (string)written["letter"]!, (string)written["year"]!, (string)written["genres"]!));
        Assert.Equal("""{"release_types": ["live", "ep"], "label": "", "disque": 1, "original": {"title": "Zoo", "year": "1999", "genres": ["Rock"], "label": "Ancien", "type": ["album", "live", "ep"]}}""", (string)written["meta"]!);
        Assert.Equal("Zoo", (string)row["title"]!);

        Same(row, AlbumEdits.Apply(written, []));
    }

    [Fact]
    public void ACorrectionReplacesTheOneBefore()
    {
        JsonObject first = AlbumEdits.Apply(Album("{}"), Json("""{"title": "Un", "type": "ep", "label": "L"}"""));
        Assert.Equal("""{"label": "L", "release_types": ["ep"], "original": {"title": "Zoo", "label": "", "type": []}}""", (string)first["meta"]!);

        JsonObject second = AlbumEdits.Apply(first, Json("""{"year": "2001"}"""));
        Assert.Equal(("Zoo", "2001", """{"label": "", "original": {"year": "1999"}}"""), ((string)second["title"]!, (string)second["year"]!, (string)second["meta"]!));
    }

    [Fact]
    public void OnlyCorrectedAlbumsOfAScanChange()
    {
        Dictionary<string, JsonObject> edits = new() { ["a"] = Json("""{"title": "Corrigé"}"""), ["b"] = Json("""{"title": "Non"}""") };
        JsonObject film = Album("{}");
        (film["id"], film["type"]) = ("b", "movie");
        JsonObject other = Album("{}");
        other["id"] = "c";

        Assert.Equal(["Corrigé", "Zoo", "Zoo"], AlbumEdits.ApplyAll([Album("{}"), film, other], edits).Select(x => (string)x["title"]!));
    }

    // ---- la base

    [Fact]
    public void CorrectionsAreSavedAndRemoved()
    {
        Database db = Base();
        using SqliteConnection connection = db.Open();
        db.Execute("INSERT INTO items(id, lib, type, title, sort, letter, year, genres, meta) VALUES('a', 'musique', 'album', 'Zoo', 'zoo', 'Z', '1999', '[\"Rock\"]', '{}'), ('b', 'musique', 'album', 'Autre', 'autre', 'A', '', '[]', '{}')");

        Assert.Equal(["title", "year"], AlbumEdits.Listed(AlbumEdits.Save(connection, Album("{}"), Json("""{"year": "2001", "title": "Un"}"""), [])));
        Assert.Equal(["Un|un|U|2001|[\"Rock\"]|{\"original\": {\"title\": \"Zoo\", \"year\": \"1999\"}}", "Autre|autre|A||[]|{}"], Rows(db));
        Assert.Equal("""{"year": "2001", "title": "Un"}""", Kept(db));

        JsonObject corrected = Album("""{"original": {"title": "Zoo", "year": "1999"}}""");
        (corrected["title"], corrected["year"]) = ("Un", "2001");
        Assert.Equal(["year", "label"], AlbumEdits.Listed(AlbumEdits.Save(connection, corrected, Json("""{"label": "L"}"""), ["title", "poster"])));
        Assert.StartsWith("Zoo|zoo|Z|2001|", Rows(db)[0]);

        AlbumEdits.Save(connection, corrected, [], ["year", "label"]);
        Assert.Equal(["Zoo|zoo|Z|1999|[\"Rock\"]|{}", "Autre|autre|A||[]|{}"], Rows(db));
        Assert.Null(Kept(db));
    }

    [Fact]
    public void DamagedCorrectionsOfALibraryAreIgnored()
    {
        Database db = Base();
        db.Execute("INSERT INTO kv(key, value) VALUES('edit:musique:a', '{\"title\": \"Un\", \"year\": \"x\", \"autre\": 1}'), ('edit:musique:b', '{\"year\": \"x\"}'), ('edit:musique:c', 'abîmé'), ('edit:autre:d', '{\"title\": \"Un\"}')");
        using SqliteConnection connection = db.Open();
        KeyValuePair<string, JsonObject> kept = Assert.Single(AlbumEdits.OfLibrary(connection, "musique"));

        Assert.Equal(("a", """{"title": "Un"}"""), (kept.Key, StoredJson.Dump(kept.Value)));
    }

    // ---- outils

    private Database Base()
    {
        var db = new Database(Path.Combine(_folder, "hub.db"));
        db.Prepare(TextWriter.Null);

        return db;
    }

    private static string[] Rows(Database db) => [.. db.Query("SELECT title || '|' || sort || '|' || letter || '|' || year || '|' || genres || '|' || meta AS v FROM items ORDER BY id", x => x.Text("v"))];

    private static string? Kept(Database db) => db.One("SELECT value FROM kv WHERE key='edit:musique:a'", x => x.Text("value"));

    private static JsonObject Album(string meta) => new() { ["id"] = "a", ["lib"] = "musique", ["type"] = "album", ["title"] = "Zoo", ["sort"] = "zoo", ["letter"] = "Z", ["year"] = "1999", ["genres"] = """["Rock"]""", ["meta"] = meta };

    private static JsonObject Json(string text) => JsonNode.Parse(text)!.AsObject();

    private static void Same(JsonNode expected, JsonNode given) => Assert.Equal(StoredJson.Dump(expected), StoredJson.Dump(given));
}
