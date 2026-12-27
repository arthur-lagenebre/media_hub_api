using System.Globalization;
using System.IO.Compression;
using System.Text.Json.Nodes;
using MediaHub.Backup;
using MediaHub.Catalog;
using MediaHub.Data;
using MediaHub.Inbox;
using Microsoft.Data.Sqlite;

namespace MediaHub.Tests;

/// <summary>La sauvegarde et la restauration, les noms de la boîte de réception, la ligne des réglages des recommandations ; les valeurs attendues sont celles du hub Python.</summary>
public sealed class Lot5Tests : IDisposable
{
    private readonly string _folder = Directory.CreateTempSubdirectory("media-hub-api-").FullName;

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        Directory.Delete(_folder, true);
    }

    [Theory]
    [InlineData("film.mkv", "film.mkv")]
    [InlineData("CON.srt", "_CON.srt")]
    [InlineData("dossier/sous\\dir:x?.MKV", "dir_x_.MKV")]
    [InlineData("lpt¹.txt.zip", "_lpt¹.txt.zip")]
    [InlineData("été.mkv", "été.mkv")]
    public void InboxNamesAreCleanedLikeThePythonHub(string raw, string expected) => Assert.Equal(expected, InboxNames.CleanName(raw));

    [Fact]
    public void InboxRefusesAnEmptyName() => Assert.Throws<InboxError>(() => InboxNames.CleanName("  .. "));

    [Fact]
    public void InboxComparesNamesWithoutCaseNorComposition() => Assert.Equal(InboxNames.Same("SÉRIE"), InboxNames.Same("série"));

    [Fact]
    public void RecommenderSettingsIgnoreTheCulture()
    {
        CultureInfo kept = CultureInfo.CurrentCulture;

        try
        {
            CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo("fr-FR");
            Assert.Equal("réglages : réalisateur 3 · saga 2.5 · acteur 1.5 · genre 1 · décennie 0.5 · MAX_SHARE 0.4 · note autour de 6.5 (×0.3, ±0.6 au plus) · malus ×0.3 (1.5 au plus)", Recommender.Settings);
        }
        finally
        {
            CultureInfo.CurrentCulture = kept;
        }
    }

    [Fact]
    public async Task BackupWaitsForALockedBase()
    {
        string data = Path.Combine(_folder, "data");
        Directory.CreateDirectory(data);
        string database = Path.Combine(data, "hub.db");
        new Database(database).Prepare(TextWriter.Null);
        SqliteConnection.ClearAllPools();
        using SemaphoreSlim held = new(0);

        CancellationToken cancel = TestContext.Current.CancellationToken;
        var holder = Task.Run(async () =>
        {
            using var locker = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = database, Pooling = false }.ToString());
            locker.Open();
            locker.Execute("PRAGMA locking_mode=EXCLUSIVE");
            locker.Execute("BEGIN EXCLUSIVE");
            locker.Execute("INSERT INTO kv(key, value) VALUES('verrou', '1')");
            held.Release();
            await Task.Delay(1500, cancel);
            locker.Execute("COMMIT");
        }, cancel);

        await held.WaitAsync(cancel);
        JsonObject manifest = HubBackup.Create(database, data, Path.Combine(_folder, "archive.zip"));          // le hub Python attend que la base se libère, sans échouer
        await holder;

        Assert.Equal(Schema.Version, manifest["schema"]!.GetValue<int>());
    }

    [Fact]
    public void BackupThenRestoreBringsTheDataBack()
    {
        string data = Path.Combine(_folder, "data");
        Directory.CreateDirectory(Path.Combine(data, "posters"));
        File.WriteAllText(Path.Combine(data, "posters", "a.jpg"), "affiche");
        File.WriteAllText(Path.Combine(data, "sagas.json"), "{}");
        string database = Path.Combine(data, "hub.db");
        new Database(database).Prepare(TextWriter.Null);
        string archive = Path.Combine(_folder, "sortie", "archive.zip");

        JsonObject manifest = HubBackup.Create(database, data, archive);

        Assert.Equal(Schema.Version, manifest["schema"]!.GetValue<int>());
        Assert.Equal(["hub.db", "posters/a.jpg", "sagas.json"], manifest["files"]!.AsArray().Select(x => x!["path"]!.GetValue<string>()).Order(StringComparer.Ordinal));
        Assert.Empty(Directory.GetDirectories(Path.Combine(_folder, "sortie")));          // le dossier de travail est parti

        using (ZipArchive zip = ZipFile.OpenRead(archive))
            Assert.Equal("manifest.json", zip.Entries[0].FullName);

        SqliteConnection.ClearAllPools();
        Assert.Throws<BackupError>(() => HubBackup.Restore(archive, database, data, false));          // une base existe : rien n'est remplacé sans --replace

        File.WriteAllText(Path.Combine(data, "posters", "a.jpg"), "changée");
        (JsonNode? schema, int files, string? aside) = HubBackup.Restore(archive, database, data, true);

        Assert.Equal(Schema.Version, schema!.GetValue<int>());
        Assert.Equal(3, files);
        Assert.Equal("affiche", File.ReadAllText(Path.Combine(data, "posters", "a.jpg")));
        Assert.NotNull(aside);
        Assert.Equal("changée", File.ReadAllText(Path.Combine(aside, "posters", "a.jpg")));
    }

    [Fact]
    public void RestoreRefusesWhatIsNotAnArchive()
    {
        string data = Path.Combine(_folder, "data");
        Directory.CreateDirectory(data);
        string fake = Path.Combine(_folder, "faux.zip");
        File.WriteAllText(fake, "pas une archive");

        Assert.Throws<BackupError>(() => HubBackup.Restore(fake, Path.Combine(data, "hub.db"), data, false));
        Assert.Throws<BackupError>(() => HubBackup.Restore(Path.Combine(_folder, "absente.zip"), Path.Combine(data, "hub.db"), data, false));
    }
}
