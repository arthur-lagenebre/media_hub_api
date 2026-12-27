using System.Text.Json.Nodes;
using MediaHub.Catalog;
using MediaHub.Data;
using MediaHub.Http;
using MediaHub.Scan;
using Microsoft.Data.Sqlite;

namespace MediaHub.Tests;

/// <summary>Le nom donné à une bibliothèque : ce qui s'affiche, ce qui est refusé, ce qui reste d'une base abîmée.</summary>
public sealed class LibraryLabelsTests : IDisposable
{
    private const string BadCharacter = "le libellé ne doit contenir ni caractère de contrôle ni caractère de mise en forme";

    private static readonly MediaLibrary Films = new("films", "Films", "movies", "");
    private static readonly MediaLibrary Series = new("series", "Séries", "shows", "");

    private readonly string _folder = Directory.CreateTempSubdirectory("media-hub-api-").FullName;
    private readonly Database _db;

    public LibraryLabelsTests()
    {
        _db = new Database(Path.Combine(_folder, "hub.db"));
        _db.Prepare(TextWriter.Null);
    }

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        Directory.Delete(_folder, true);
    }

    [Fact]
    public void ALibraryIsRenamedThenGivenItsNameBack()
    {
        Rename(Films, " Cine\u0301ma \u001F");
        Assert.Equal(("Cinéma", """{"films": "Cinéma"}"""), (LibraryLabels.Shown(_db, Films), Kept()));

        Rename(Series, "Feuilletons");
        using (SqliteConnection connection = _db.Open())
            Assert.Equal("""{"id": "films", "label": "Cinéma", "default_label": "Films", "kind": "movies"}""", StoredJson.Dump(LibraryLabels.Describe(connection, Films)));

        Rename(Films, null);
        Assert.Equal(("Films", """{"series": "Feuilletons"}"""), (LibraryLabels.Shown(_db, Films), Kept()));
        Rename(Series, " ");
        Assert.Equal("{}", Kept());
    }

    [Fact]
    public void TheOriginalNameIsNotKept()
    {
        Rename(Series, "Se\u0301ries");
        Assert.Equal("{}", Kept());
    }

    [Fact]
    public void TwoLibrariesDoNotShareAName()
    {
        _db.Execute("INSERT INTO kv(key, value) VALUES('library-labels', @1)", """{"partie": "Ancienne", "series": "Feuilletons"}""");

        Assert.Equal("« Séries » est déjà le nom d'une autre bibliothèque", Refused("SÉRIES"));
        Assert.Equal("« Feuilletons » est déjà le nom d'une autre bibliothèque", Refused("feuilletons"));
        Assert.Equal("« Ancienne » est déjà le nom d'une autre bibliothèque", Refused("ancienne"));
        Rename(Series, "FEUILLETONS");
        Assert.Equal("""{"partie": "Ancienne", "series": "FEUILLETONS"}""", Kept());
    }

    [Fact]
    public void AWrongNameIsRefused()
    {
        Assert.Equal("le libellé doit être un texte", Refused(5));
        Assert.Equal("le libellé fait 40 caractères au plus", Refused(new string('a', 41)));
        Assert.All(new[] { "a\nb", "a\u200Bb", "a\u2028b", "a\uE000b", "a\u0378b", "a\U000E0001b" }, x => Assert.Equal(BadCharacter, Refused(x)));
        Assert.Equal("Films", LibraryLabels.Shown(_db, Films));

        Assert.Equal(string.Concat(Enumerable.Repeat("\U0001F600", 40)), LibraryLabels.Clean(string.Concat(Enumerable.Repeat("\U0001F600", 40))));
    }

    /// <summary>Ce qui a été écrit à la main dans la base et ne serait pas accepté ne s'affiche pas.</summary>
    [Fact]
    public void WhatIsNotSafeIsIgnored()
    {
        _db.Execute("INSERT INTO kv(key, value) VALUES('library-labels', @1)", """{"films": "a\u200bb", "series": " x", "a": 5, "b": "", "c": "Bon"}""");
        using SqliteConnection connection = _db.Open();

        Assert.Equal([KeyValuePair.Create("c", "Bon")], LibraryLabels.Stored(connection));
        Assert.Equal("Films", LibraryLabels.Shown(connection, Films));
    }

    [Fact]
    public void ADamagedDictionaryIsReplaced()
    {
        _db.Execute("INSERT INTO kv(key, value) VALUES('library-labels', '[1]')");
        Rename(Films, "Cinéma");

        Assert.Equal("""{"films": "Cinéma"}""", Kept());
    }

    private void Rename(MediaLibrary library, JsonNode? given) => LibraryLabels.Rename(_db, [Films, Series], library, given);

    private string Refused(JsonNode given)
    {
        HttpError error = Assert.Throws<HttpError>(() => Rename(Films, given));
        Assert.Equal(400, error.Status);

        return error.Message;
    }

    private string Kept() => _db.Query("SELECT value FROM kv WHERE key='library-labels'", x => x.Text("value")).Single();
}
