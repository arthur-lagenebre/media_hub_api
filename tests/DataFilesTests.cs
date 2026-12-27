using System.Text.Json.Nodes;
using MediaHub.Catalog;
using MediaHub.Data;
using MediaHub.Media;
using Microsoft.Data.Sqlite;

namespace MediaHub.Tests;

/// <summary>Ce que le serveur garde lui-même : la clé des jetons, les valeurs de la table kv, les fichiers écrits d'un bloc, et le nom des pays.</summary>
public sealed class DataFilesTests : IDisposable
{
    private readonly string _folder = Directory.CreateTempSubdirectory("media-hub-api-").FullName;

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        Directory.Delete(_folder, true);
    }

    // ---- la base

    [Fact]
    public void TheSecretIsDrawnOnceInAFolderThatIsCreated()
    {
        string path = Path.Combine(_folder, "nouveau", "hub.db");
        string secret = new Database(path).Prepare(TextWriter.Null);

        Assert.Matches("^[0-9a-f]{64}$", secret);
        Assert.Equal(secret, new Database(path).Prepare(TextWriter.Null));
    }

    [Theory]
    [InlineData("\"\"")]
    [InlineData("5")]
    [InlineData("null")]
    public void AnUnusableSecretIsReplaced(string kept)
    {
        Database db = Prepared();
        db.Execute("UPDATE kv SET value=@1 WHERE key='secret'", kept);
        string secret = db.Prepare(TextWriter.Null);

        Assert.Equal(64, secret.Length);
        Assert.Equal(secret, db.Prepare(TextWriter.Null));
    }

    [Fact]
    public void AValueIsWrittenThenReplaced()
    {
        using SqliteConnection connection = Prepared().Open();
        connection.SetValue("x", new JsonObject { ["é"] = 1.0 });
        Assert.Equal("""{"é": 1.0}""", connection.One("SELECT value FROM kv WHERE key='x'", x => x.Text("value")));

        connection.SetValue("x", "b");
        Assert.Equal(("b", "b"), ((string?)connection.GetValue("x"), connection.GetElement("x").GetString()));
        Assert.Null(connection.GetValue("absente"));
        Assert.Equal(default, connection.GetElement("absente").ValueKind);
    }

    [Fact]
    public void ANumberThatIsMissingIsZero()
    {
        using SqliteConnection connection = Prepared().Open();

        Assert.Equal((7, 0, 0), (connection.Number("SELECT @1", 7), connection.Number("SELECT NULL"), connection.Number("SELECT 1 WHERE 0")));
    }

    [Fact]
    public void AMissingColumnValueIsEmpty()
    {
        (string, string?, long, long?, double?, bool, bool) read = Prepared().Query("SELECT NULL AS a, 2 AS b, 1.5 AS c", x => (x.Text("a"), x.TextOrNull("a"), x.Long("a"), x.LongOrNull("b"), x.DoubleOrNull("c"), x.Flag("a"), x.Flag("b"))).Single();

        Assert.Equal(("", null, 0L, 2L, 1.5, false, true), read);
    }

    // ---- les fichiers

    [Fact]
    public void AFileIsReplacedAndNothingElseIsLeft()
    {
        string path = Path.Combine(_folder, "image.jpg");
        Disk.WriteAtomic(path, [1, 2, 3]);
        Disk.WriteAtomic(path, [4]);

        Assert.Equal([4], File.ReadAllBytes(path));
        Assert.Single(Directory.GetFileSystemEntries(_folder));
    }

    /// <summary>Un dossier occupe la place du fichier : l'erreur est rendue et le fichier temporaire effacé.</summary>
    [Fact]
    public void AFailedWriteLeavesNothing()
    {
        string path = Directory.CreateDirectory(Path.Combine(_folder, "image.jpg")).FullName;

        Assert.ThrowsAny<SystemException>(() => Disk.WriteAtomic(path, [1]));
        Assert.Throws<DirectoryNotFoundException>(() => Disk.WriteAtomic(Path.Combine(_folder, "absent", "a"), [1]));
        Assert.Equal([path], Directory.GetFileSystemEntries(_folder));
    }

    // ---- les pays

    [Theory]
    [InlineData("Germany", "Allemagne")]
    [InlineData("France", "France")]
    [InlineData("Lyon", "Lyon")]
    [InlineData("germany", "germany")]
    [InlineData("[Unknown]", "")]
    [InlineData("", "")]
    public void ACountryHasAFrenchName(string area, string expected) => Assert.Equal(expected, Countries.French(area));

    private Database Prepared()
    {
        var db = new Database(Path.Combine(_folder, "hub.db"));
        db.Prepare(TextWriter.Null);

        return db;
    }
}
