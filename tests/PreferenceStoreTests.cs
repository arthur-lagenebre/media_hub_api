using System.Text.Json.Nodes;
using MediaHub.Accounts;
using MediaHub.Data;
using MediaHub.Http;
using Microsoft.Data.Sqlite;

namespace MediaHub.Tests;

/// <summary>Les réglages d'un compte, sur une vraie base.</summary>
public sealed class PreferenceStoreTests : IDisposable
{
    private const string Defaults = """{"music_view": "albums", "movie_view": "sagas", "home_latest": "show", "home_unseen": "show", "home_shelf_rows": "2", "home_unseen_count": "12", "home_unseen_sort": "random", "home_requests": "show", "home_recommend": "show", "hide_spoilers": "show", "sub_mode": "forced", "audio_langs": [], "sub_langs": []}""";

    private readonly string _folder = Directory.CreateTempSubdirectory("media-hub-api-").FullName;
    private readonly Database _db;
    private readonly PreferenceStore _preferences;

    public PreferenceStoreTests()
    {
        _db = new Database(Path.Combine(_folder, "hub.db"));
        _db.Prepare(TextWriter.Null);
        _preferences = new PreferenceStore(_db);
    }

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        Directory.Delete(_folder, true);
    }

    [Fact]
    public void AnAccountStartsWithTheDefaults() => Same(Defaults, _preferences.Load("eric"));

    [Fact]
    public void ChangesAddUpAndStayWithTheirAccount()
    {
        _preferences.Save("eric", Read("""{"music_view": "artists", "sub_langs": ["fr", "en"]}"""));
        JsonObject saved = _preferences.Save("eric", Read("""{"sub_mode": "never"}"""));

        JsonObject expected = Read(Defaults);
        expected["music_view"] = "artists";
        expected["sub_langs"] = new JsonArray("fr", "en");
        expected["sub_mode"] = "never";
        Same(expected.ToJsonString(), saved);
        Same(expected.ToJsonString(), _preferences.Load("eric"));
        Same(Defaults, _preferences.Load("lea"));
    }

    [Theory]
    [InlineData("""{"audio_langs": []}""")]
    [InlineData("""{"audio_langs": ["fr", "en", "es", "de", "it", "ja", "pt", "nl"]}""")]
    [InlineData("""{"home_shelf_rows": "3"}""")]
    [InlineData("""{"hide_spoilers": "image_summary"}""")]
    public void AcceptsAPermittedValue(string changes)
    {
        JsonObject wanted = Read(changes);

        Same(wanted.Single().Value!.ToJsonString(), _preferences.Save("eric", wanted)[wanted.Single().Key]);
    }

    [Theory]
    [InlineData("""{}""", "aucun réglage à changer")]
    [InlineData("""{"couleur": "bleu"}""", "réglage inconnu : couleur")]
    [InlineData("""{"music_view": "sagas"}""", "valeur inconnue pour music_view : sagas")]
    [InlineData("""{"home_shelf_rows": 2}""", "valeur inconnue pour home_shelf_rows : 2")]
    [InlineData("""{"music_view": null}""", "valeur inconnue pour music_view : null")]
    [InlineData("""{"audio_langs": null}""", "valeur inconnue pour audio_langs : null")]
    [InlineData("""{"audio_langs": "fr"}""", "valeur inconnue pour audio_langs : fr")]
    [InlineData("""{"audio_langs": ["xx"]}""", "valeur inconnue pour audio_langs : [\"xx\"]")]
    [InlineData("""{"audio_langs": [1]}""", "valeur inconnue pour audio_langs : [1]")]
    [InlineData("""{"audio_langs": ["fr","fr"]}""", "valeur inconnue pour audio_langs : [\"fr\",\"fr\"]")]
    [InlineData("""{"sub_langs": ["fr","en","es","de","it","ja","pt","nl","sv"]}""", "valeur inconnue pour sub_langs : [\"fr\",\"en\",\"es\",\"de\",\"it\",\"ja\",\"pt\",\"nl\",\"sv\"]")]
    public void RefusesAnythingElse(string changes, string message)
    {
        HttpError error = Assert.Throws<HttpError>(() => _preferences.Save("eric", Read(changes)));

        Assert.Equal((400, message), (error.Status, error.Message));
    }

    [Fact]
    public void OneBadValueSavesNothing()
    {
        Assert.Throws<HttpError>(() => _preferences.Save("eric", Read("""{"music_view": "artists", "sub_mode": "parfois"}""")));

        Same(Defaults, _preferences.Load("eric"));
    }

    /// <summary>Un réglage gardé par une version plus ancienne, que celle-ci ne permet plus.</summary>
    [Theory]
    [InlineData("""{"music_view": "genres", "home_unseen_count": "13", "audio_langs": ["xx"], "sub_langs": "fr"}""")]
    [InlineData("[]")]
    public void AStoredValueNoLongerPermittedFallsBackToTheDefault(string stored)
    {
        Keep("eric", stored);

        Same(Defaults, _preferences.Load("eric"));
    }

    [Theory]
    [InlineData("""{"home_unseen_count": "6"}""", "1")]
    [InlineData("""{"home_unseen_count": "12"}""", "2")]
    [InlineData("""{"home_unseen_count": "18"}""", "3")]
    [InlineData("""{"home_unseen_count": "24"}""", "3")]
    [InlineData("""{"home_unseen_count": "6", "home_shelf_rows": "3"}""", "3")]
    [InlineData("""{"home_unseen_count": "6", "home_shelf_rows": "9"}""", "1")]
    public void TheOldNumberOfCardsBecomesRowsUntilRowsAreChosen(string stored, string rows)
    {
        Keep("eric", stored);

        Assert.Equal(rows, _preferences.Load("eric")["home_shelf_rows"]!.GetValue<string>());
    }

    private static JsonObject Read(string json) => JsonNode.Parse(json)!.AsObject();

    private static void Same(string expected, JsonNode? actual) => Assert.True(JsonNode.DeepEquals(JsonNode.Parse(expected), actual), $"attendu {expected}, reçu {actual?.ToJsonString()}");

    private void Keep(string id, string json) => _db.Execute("INSERT INTO kv(key, value) VALUES(@1, @2)", $"prefs:{id}", json);
}
