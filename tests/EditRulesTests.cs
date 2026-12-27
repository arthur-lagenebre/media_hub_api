using System.Text.Json.Nodes;
using MediaHub.Data;
using MediaHub.Scan;
using Microsoft.Data.Sqlite;

namespace MediaHub.Tests;

/// <summary>Ce qu'une correction d'album ou d'artiste accepte, et le motif de chaque refus.</summary>
public sealed class EditRulesTests : IDisposable
{
    private readonly string _folder = Directory.CreateTempSubdirectory("media-hub-api-").FullName;

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        Directory.Delete(_folder, true);
    }

    [Theory]
    [InlineData("\" un \\u200e\"", "un")]
    [InlineData("\"\"", "")]
    [InlineData("\"\U0001F600\U0001F600\U0001F600\"", "\U0001F600\U0001F600\U0001F600")]
    [InlineData("\"quatre\"", "titre : 3 caractères au plus")]
    [InlineData("\"a\\nb\"", "titre : du texte, sans caractère de contrôle")]
    [InlineData("\"a\\u0085\"", "titre : du texte, sans caractère de contrôle")]
    [InlineData("5", "titre : du texte, sans caractère de contrôle")]
    [InlineData("null", "titre : du texte, sans caractère de contrôle")]
    public void ATextIsCleaned(string json, string expected) => Assert.Equal(expected, Said(() => EditRules.Text(JsonNode.Parse(json), 3, "titre")));

    [Theory]
    [InlineData("\" a \"", "a")]
    [InlineData("\"abc\"", "abc")]
    [InlineData("\" \"", "titre : de 1 à 3 caractères")]
    [InlineData("\"abcd\"", "titre : 3 caractères au plus")]
    public void ARequiredTextIsNotEmpty(string json, string expected) => Assert.Equal(expected, Said(() => EditRules.Required(JsonNode.Parse(json), 3, "titre")));

    [Theory]
    [InlineData("""[" Rock ", "Pop", "Rock", "rock"]""", """["Rock", "Pop", "rock"]""")]
    [InlineData("[]", "[]")]
    [InlineData("""["Rock", " "]""", "genres : aucun genre vide")]
    [InlineData("""["Rock", 5]""", "genre : du texte, sans caractère de contrôle")]
    [InlineData("\"Rock\"", "genres : une liste de 20 au plus")]
    [InlineData("null", "genres : une liste de 20 au plus")]
    public void GenresAreAList(string json, string expected) => Assert.Equal(expected, Said(() => StoredJson.Dump(EditRules.GenreList(JsonNode.Parse(json)))));

    [Fact]
    public void GenresAreLimited()
    {
        Assert.Equal(20, EditRules.GenreList(List(20, "a")).Count);
        Assert.Equal("genres : une liste de 20 au plus", Said(() => $"{EditRules.GenreList(List(21, "a"))}"));
        Assert.Single(EditRules.GenreList(new JsonArray(new string('a', 60))));
        Assert.Equal("genre : 60 caractères au plus", Said(() => $"{EditRules.GenreList(new JsonArray(new string('a', 61)))}"));

        static JsonArray List(int count, string prefix) => [.. Enumerable.Range(0, count).Select(x => (JsonNode)$"{prefix}{x}")];
    }

    [Theory]
    [InlineData("1000", true)]
    [InlineData("\"1999\"", true)]
    [InlineData("999", false)]
    [InlineData("\"0999\"", false)]
    [InlineData("1999.0", false)]
    [InlineData("\" 1999\"", false)]
    [InlineData("\"١٩٩٩\"", false)]
    [InlineData("true", false)]
    [InlineData("null", false)]
    public void AYearHasFourDigits(string json, bool valid) => Assert.Equal(valid ? json.Trim('"') : "année : quatre chiffres, de 1000 à l'an prochain", Said(() => EditRules.Year(JsonNode.Parse(json))));

    [Fact]
    public void AYearIsNextYearAtMost()
    {
        int next = DateTime.Now.Year + 1;

        Assert.Equal($"{next}", EditRules.Year(next));
        Assert.Throws<InvalidEdit>(() => EditRules.Year(DateTime.Now.Year + 2));
    }

    [Fact]
    public void DamagedCorrectionsAreIgnored()
    {
        static JsonNode? Parse(string field, JsonNode? value) => field == "title" || field == "year" ? EditRules.Year(value) : null;

        Assert.Equal("""{"year": "1999"}""", StoredJson.Dump(EditRules.StillValid(JsonNode.Parse("""{"title": "x", "year": 1999, "autre": 1}"""), Parse)));
        Assert.Equal(["{}", "{}"], [StoredJson.Dump(EditRules.StillValid(null, Parse)), StoredJson.Dump(EditRules.StillValid(new JsonArray(1), Parse))]);
    }

    [Fact]
    public void NoCorrectionLeavesNoKey()
    {
        var db = new Database(Path.Combine(_folder, "hub.db"));
        db.Prepare(TextWriter.Null);
        using SqliteConnection connection = db.Open();
        EditRules.Store(connection, "edit:a", new JsonObject { ["title"] = "é" });
        Assert.Equal("""{"title": "é"}""", connection.One("SELECT value FROM kv WHERE key='edit:a'", x => x.Text("value")));

        EditRules.Store(connection, "edit:a", []);
        Assert.Null(connection.One("SELECT value FROM kv WHERE key='edit:a'", x => x.Text("value")));
    }

    private static string Said(Func<string> call)
    {
        try
        {
            return call();
        }
        catch (InvalidEdit e)
        {
            Assert.Equal(400, e.Status);

            return e.Message;
        }
    }
}
