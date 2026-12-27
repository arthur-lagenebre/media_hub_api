using System.Text.Json.Nodes;
using MediaHub.Catalog;
using MediaHub.Data;
using MediaHub.Scan;
using Microsoft.Data.Sqlite;

namespace MediaHub.Tests;

/// <summary>Les corrections d'un artiste et d'un album : ce qui s'accepte, ce qui se garde, ce qui se relit d'une base abîmée.</summary>
public sealed class ArtistEditsTests : IDisposable
{
    private const string Mbid = "0383dadf-2a4e-4d10-a46a-e9e041da8eb3";
    private const string BadMbid = "mbid : l'identifiant MusicBrainz de l'artiste (8-4-4-4-12 chiffres hexadécimaux) ou l'adresse de sa fiche";

    private readonly string _folder = Directory.CreateTempSubdirectory("media-hub-api-").FullName;
    private readonly Database _db;
    private readonly SqliteConnection _connection;

    public ArtistEditsTests()
    {
        _db = new Database(Path.Combine(_folder, "hub.db"));
        _db.Prepare(TextWriter.Null);
        _connection = _db.Open();
    }

    public void Dispose()
    {
        _connection.Dispose();
        SqliteConnection.ClearAllPools();
        Directory.Delete(_folder, true);
    }

    // ---- une requête

    [Fact]
    public void ABodyIsSplitIntoChangesAndResets()
    {
        (JsonObject changes, List<string> resets) = ArtistEdits.ParseBody(Body("""{"summary": " Un\r\ndeux ", "name": " Éric ", "genres": ["Rock"], "country": "", "active": null, "mbid": null}"""));

        Assert.Equal("""{"summary": "Un\ndeux", "name": "Éric", "genres": ["Rock"], "country": ""}""", StoredJson.Dump(changes));
        Assert.Equal(["active", "mbid"], resets);
    }

    [Theory]
    [InlineData("{}", "rien à corriger")]
    [InlineData("""{"nom": "x"}""", "champ inconnu : un artiste se corrige par name, genres, summary, country, active, mbid")]
    [InlineData($$"""{"mbid": "{{Mbid}}"}""", "mbid : la fiche MusicBrainz se choisit par /api/artist/<bibliothèque>/<id>/musicbrainz ; seul null la rétablit ici")]
    [InlineData("""{"summary": 5}""", "résumé : du texte, sans caractère de contrôle")]
    [InlineData("""{"summary": "a\tb"}""", "résumé : du texte, sans caractère de contrôle")]
    [InlineData("""{"summary": "a\rb"}""", "résumé : du texte, sans caractère de contrôle")]
    public void AWrongBodyIsRefused(string body, string expected) => Assert.Equal(expected, Assert.Throws<InvalidEdit>(() => ArtistEdits.ParseBody(Body(body))).Message);

    [Fact]
    public void EachFieldHasItsLimit()
    {
        foreach ((string field, int limit) in new[] { ("name", 200), ("summary", 5000), ("country", 100), ("active", 60) })
        {
            string longest = string.Concat(Enumerable.Repeat("\U0001F600", limit));
            Assert.Equal(longest, (string)ArtistEdits.Parse(field, longest)!);
            Assert.Throws<InvalidEdit>(() => ArtistEdits.Parse(field, longest + "a"));
        }

        Assert.Equal("résumé : 5000 caractères au plus", Assert.Throws<InvalidEdit>(() => ArtistEdits.Parse("summary", new string('a', 5001))).Message);
        Assert.Null(ArtistEdits.Parse("autre", "x"));
    }

    [Theory]
    [InlineData(Mbid)]
    [InlineData(" 0383DADF-2A4E-4D10-A46A-E9E041DA8EB3/ ")]
    [InlineData($"https://musicbrainz.org/artist/{Mbid}")]
    [InlineData($"HTTP://www.musicbrainz.org/artist/{Mbid}/")]
    public void AnIdentifierIsReadFromItsPage(string text) => Assert.Equal(Mbid, (string)ArtistEdits.Parse("mbid", text)!);

    [Theory]
    [InlineData($"https://musicbrainz.org/release/{Mbid}")]
    [InlineData($"{Mbid}0")]
    [InlineData("")]
    public void AnythingElseIsNotAnIdentifier(string text) => Assert.Equal(BadMbid, Assert.Throws<InvalidEdit>(() => ArtistEdits.Mbid(text)).Message);

    [Fact]
    public void ANumberIsNotAnIdentifier() => Assert.Equal(BadMbid, Assert.Throws<InvalidEdit>(() => ArtistEdits.Mbid(5)).Message);

    // ---- ce qui est gardé

    [Fact]
    public void CorrectionsAddUp()
    {
        Save("""{"name": "Un", "country": "France"}""");
        JsonObject left = Save("""{"active": "1990", "name": "Deux"}""", "country");

        Assert.Equal(["name", "active"], ArtistEdits.Listed(left));
        Assert.Equal("""{"name": "Deux", "active": "1990"}""", Kept());
        ArtistCorrections read = Corrections.OfArtist(_connection, "m", "a");
        Assert.Equal(("Deux", "1990", null), (read.Name, read.Active, read.Country));
        Assert.Equal(["name", "active"], read.Fields);

        Assert.Empty(Save("{}", "name", "active"));
        Assert.Null(Kept());

        JsonObject Save(string changes, params string[] resets) => ArtistEdits.Save(_connection, "m", "a", Body(changes), [.. resets]);

        string? Kept() => _db.One("SELECT value FROM kv WHERE key='artistedit:m:a'", x => x.Text("value"));
    }

    [Fact]
    public void CorrectionsAreReadByLibrary()
    {
        Keep("artistedit:m:a:b", """{"name": "Un"}""");
        Keep("artistedit:m:c", """{"country": "x"}""");
        Keep("artistedit:mm:a", """{"name": "Autre"}""");
        Keep("artistedit:m:d", "[]");

        Dictionary<string, ArtistCorrections> found = Corrections.OfLibrary(_connection, "m");
        Assert.Equal(["a:b", "c", "d"], found.Keys.Order(StringComparer.Ordinal));
        Assert.Empty(found["d"].Fields);
        Assert.Equal([KeyValuePair.Create("a:b", "Un")], Corrections.NamesOf(_connection, "m"));
    }

    /// <summary>Un champ abîmé dans la base s'ignore, sans perdre les autres.</summary>
    [Theory]
    [InlineData("""{"name": "", "genres": ["a", ""], "summary": 5, "country": "a\nb", "active": [], "mbid": "x"}""", "")]
    [InlineData("""{"name": " ", "genres": "a", "summary": "", "country": "", "active": ""}""", "summary country active")]
    [InlineData("""{"genres": [], "summary": "a\r\nb"}""", "genres summary")]
    [InlineData("""{"genres": [5], "summary": "a\tb", "mbid": "0383DADF-2a4e-4d10-a46a-e9e041da8eb3"}""", "mbid")]
    public void DamagedCorrectionsAreIgnored(string kept, string expected)
    {
        Keep("artistedit:m:a", kept);

        Assert.Equal(expected, string.Join(' ', Corrections.OfArtist(_connection, "m", "a").Fields));
    }

    [Fact]
    public void KeptTextsAreCleaned()
    {
        Keep("artistedit:m:a", $$"""{"name": " \u200bÉ\u200dric ", "genres": ["a", " a", "b"], "summary": "a\r\nb", "mbid": "https://musicbrainz.org/artist/{{Mbid.ToUpperInvariant()}}/"}""");
        ArtistCorrections read = Corrections.OfArtist(_connection, "m", "a");

        Assert.Equal(("É\u200dric", "a\nb", Mbid), (read.Name, read.Summary, read.Mbid));
        Assert.Equal(["a", "b"], read.Genres!);
    }

    [Fact]
    public void KeptTextsHaveALimit()
    {
        foreach ((string field, int limit) in new[] { ("name", 200), ("summary", 5000), ("country", 100), ("active", 60) })
            Assert.Equal((1, 0), (Count(field, new string('a', limit)), Count(field, new string('a', limit + 1))));

        Assert.Equal((1, 0), (Count("genres", Genres(20)), Count("genres", Genres(21))));

        int Count(string field, JsonNode value)
        {
            Keep("artistedit:m:a", new JsonObject { [field] = value }.ToJsonString());

            return Corrections.OfArtist(_connection, "m", "a").Fields.Count();
        }

        static JsonArray Genres(int count) => [.. Enumerable.Range(0, count).Select(x => (JsonNode)$"g{x}")];
    }

    // ---- un album

    [Theory]
    [InlineData("{}", "")]
    [InlineData("""{"title": "x", "year": "1990", "genres": ["a"], "label": "", "type": "ep"}""", "title year genres label type")]
    [InlineData("""{"title": "", "year": "0999", "genres": 5, "label": 5, "type": "EP"}""", "")]
    [InlineData("""{"year": 1000}""", "year")]
    [InlineData("""{"year": "9999"}""", "")]
    [InlineData("""{"year": "199"}""", "")]
    [InlineData("""{"year": "19x0"}""", "")]
    public void AnAlbumSaysWhatWasCorrected(string kept, string expected)
    {
        ItemRow album = Album();
        Keep("edit:m:al", kept);

        Assert.Equal(expected, string.Join(' ', Corrections.AlbumFields(_connection, album)));
    }

    [Fact]
    public void AChosenCoverIsACorrection()
    {
        ItemRow album = Album();
        Assert.Empty(Corrections.AlbumFields(_connection, album));
        Keep("poster:al", "\"x\"");
        Keep("edit:m:al", $$"""{"year": {{DateTime.Today.Year + 1}}}""");

        Assert.Equal(["year", "poster"], Corrections.AlbumFields(_connection, album));
    }

    private ItemRow Album()
    {
        _db.Execute("INSERT INTO items(id, lib, type, title, sort) VALUES('al', 'm', 'album', 'x', 'x')");

        return _db.One("SELECT * FROM items", ItemRow.Read)!;
    }

    private void Keep(string key, string json) => _db.Execute("INSERT OR REPLACE INTO kv(key, value) VALUES(@1, @2)", key, json);

    private static JsonObject Body(string json) => JsonNode.Parse(json)!.AsObject();
}
