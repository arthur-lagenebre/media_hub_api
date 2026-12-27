using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using MediaHub.Backup;
using MediaHub.Data;
using Microsoft.Data.Sqlite;

namespace MediaHub.Tests;

/// <summary>Sauvegarde et restauration : ce que contient l'archive, ce qui est refusé, et que rien ne bouge quand c'est refusé. Les messages sont ceux du hub Python.</summary>
public sealed class HubBackupTests : IDisposable
{
    private const string Damaged = "manifest.json illisible : archive abîmée";
    private const string NotABase = "hub.db n'est pas une base SQLite lisible (archive abîmée)";
    private static readonly byte[] GoodBase = BaseWith($"INSERT INTO kv VALUES('schema', '{Schema.Version}')");

    private readonly string _folder = Directory.CreateTempSubdirectory("media-hub-api-").FullName;

    private string Data => Path.Combine(_folder, "data");

    private string Base => Path.Combine(Data, "hub.db");

    private string Archive => Path.Combine(_folder, "archive.zip");

    public HubBackupTests() => Directory.CreateDirectory(Data);

    public void Dispose() => Directory.Delete(_folder, true);

    // ---- sauvegarde

    [Fact]
    public void AnArchiveNameCarriesTheVersionAndTheTime() => Assert.Matches($@"^media_hub-{HubInfo.Version.Replace(".", "\\.")}-\d{{8}}-\d{{6}}\.zip$", HubBackup.ArchiveName());

    [Fact]
    public void ABackupNeedsABase()
    {
        BackupError error = Assert.Throws<BackupError>(() => HubBackup.Create(Base, Data, Path.Combine(_folder, "sortie", "a.zip")));

        Assert.Equal($"pas de base à sauvegarder : {Base} n'existe pas", error.Message);
        Assert.False(Directory.Exists(Path.Combine(_folder, "sortie")));
    }

    [Fact]
    public void OnlyWhatCannotBeRebuiltIsSaved()
    {
        Put("hub.db", GoodBase);
        string[] kept = ["sagas.json", "posters/a.jpg", "posters/b.png", "artists/x.jpg", "people/y.jpg"];
        string[] left = ["autre.json", "posters/.cache", "posters/c.jpg.tmp", "posters/d.part", "posters/dossier/e.jpg", "people/tmdb/z.jpg", "img/f.jpg", "hub.lock"];

        foreach (string name in kept.Concat(left))
            Put(name, [1]);

        JsonObject manifest = HubBackup.Create(Base, Data, Archive);

        Assert.Equal(["hub.db", .. kept], manifest["files"]!.AsArray().Select(x => x!["path"]!.GetValue<string>()));
        using ZipArchive zip = ZipFile.OpenRead(Archive);
        Assert.Equal(["manifest.json", "hub.db", .. kept], zip.Entries.Select(x => x.FullName));
    }

    [Fact]
    public void TheManifestIsWrittenLikeThePythonOne()
    {
        Put("hub.db", GoodBase);
        Put("posters/été.jpg", "abc"u8.ToArray());
        long before = DateTimeOffset.UtcNow.ToUnixTimeSeconds();

        JsonObject manifest = HubBackup.Create(Base, Data, Archive);

        long created = manifest["created"]!.GetValue<long>();
        Assert.InRange(created, before, DateTimeOffset.UtcNow.ToUnixTimeSeconds());
        byte[] saved = Member("hub.db");
        string expected = $$"""
            {
             "format": 1,
             "hub": "{{HubInfo.Version}}",
             "schema": {{Schema.Version}},
             "created": {{created}},
             "files": [
              {
               "path": "hub.db",
               "size": {{saved.Length}},
               "sha256": "{{Sha256(saved)}}"
              },
              {
               "path": "posters/été.jpg",
               "size": 3,
               "sha256": "ba7816bf8f01cfea414140de5dae2223b00361a396177a9cb410ff61f20015ad"
              }
             ]
            }
            """;
        Assert.Equal(expected.ReplaceLineEndings("\n"), new UTF8Encoding(false).GetString(Member("manifest.json")));
    }

    [Fact]
    public void ImagesAreStoredAndTheRestIsCompressed()
    {
        Put("hub.db", GoodBase);
        Put("sagas.json", new byte[5000]);
        Put("posters/a.jpg", new byte[5000]);
        HubBackup.Create(Base, Data, Archive);

        using ZipArchive zip = ZipFile.OpenRead(Archive);
        Assert.Equal(["manifest.json", "posters/a.jpg"], zip.Entries.Where(x => x.CompressedLength == x.Length).Select(x => x.FullName));
        Assert.All(["hub.db", "sagas.json"], name => Assert.True(zip.GetEntry(name)!.CompressedLength < zip.GetEntry(name)!.Length / 2));
    }

    [Fact]
    public void ANewBackupReplacesTheOldOne()
    {
        Put("hub.db", GoodBase);
        File.WriteAllText(Archive, "ancienne");
        HubBackup.Create(Base, Data, Archive);

        Assert.Equal(GoodBase.Length, Member("hub.db").Length);
        Assert.Equal(["archive.zip", "data"], Names(_folder));
    }

    [Fact]
    public void ABaseWithoutASchemaNumberIsSavedAsItIs()
    {
        Put("hub.db", BaseWith("INSERT INTO kv VALUES('autre', '1')"));

        Assert.Null(HubBackup.Create(Base, Data, Archive)["schema"]);
        Assert.Contains("\"schema\": null,", Encoding.UTF8.GetString(Member("manifest.json")));
        Assert.Contains("\"files\": [\n  {\n   \"path\": \"hub.db\",\n", Encoding.UTF8.GetString(Member("manifest.json")));
    }

    [Fact]
    public void AFailedBackupLeavesTheOldArchiveAlone()
    {
        Put("hub.db", [.. Enumerable.Repeat((byte)'x', 5000)]);
        File.WriteAllText(Archive, "ancienne");

        Assert.Equal(26, Assert.Throws<SqliteException>(() => HubBackup.Create(Base, Data, Archive)).SqliteErrorCode);          // SQLITE_NOTADB
        Assert.Equal("ancienne", File.ReadAllText(Archive));
        Assert.Equal(["archive.zip", "data"], Names(_folder));
    }

    [Fact]
    public void WhatIsSavedComesBackIdentical()
    {
        Put("hub.db", GoodBase);
        Put("sagas.json", "{\"é\": []}"u8.ToArray());
        Put("posters/l'été 🎬.jpg", [1, 2, 3]);
        HubBackup.Create(Base, Data, Archive);
        string copy = Path.Combine(_folder, "copie", "data");

        (JsonNode? schema, int files, string? aside) = HubBackup.Restore(Archive, Path.Combine(copy, "hub.db"), copy, false);

        Assert.Equal((Schema.Version, 3, null), (schema!.GetValue<int>(), files, aside));
        Assert.Equal(Member("hub.db"), File.ReadAllBytes(Path.Combine(copy, "hub.db")));
        Assert.Equal("{\"é\": []}", File.ReadAllText(Path.Combine(copy, "sagas.json")));
        Assert.Equal([1, 2, 3], File.ReadAllBytes(Path.Combine(copy, "posters", "l'été 🎬.jpg")));
    }

    /// <summary>Copier le seul fichier hub.db perdrait ce qui est encore dans le journal.</summary>
    [Fact]
    public void WhatIsStillInTheJournalIsSavedWhileTheServerWrites()
    {
        Put("hub.db", GoodBase);
        using SqliteConnection server = Open();
        server.Execute("PRAGMA journal_mode=WAL");
        server.Execute("PRAGMA wal_autocheckpoint=0");
        server.Execute("INSERT INTO kv VALUES('validé', '1')");
        server.Execute("BEGIN IMMEDIATE");
        server.Execute("INSERT INTO kv VALUES('en cours', '1')");
        Assert.True(new FileInfo(Base + "-wal").Length > 0);

        HubBackup.Create(Base, Data, Archive);

        string saved = Path.Combine(_folder, "copie.db");
        File.WriteAllBytes(saved, Member("hub.db"));
        Assert.Equal((byte)1, File.ReadAllBytes(saved)[18]);          // plus en mode WAL : la copie tient en un fichier
        using SqliteConnection copy = Open(saved);
        Assert.Equal("schema,validé", copy.One("SELECT group_concat(key) FROM (SELECT key FROM kv ORDER BY key)", x => x.GetString(0)));
    }

    [Fact]
    public async Task ABusyBaseIsSavedOnceItIsFree()
    {
        Put("hub.db", GoodBase);
        using SqliteConnection server = Open();
        server.Execute("BEGIN EXCLUSIVE");
        server.Execute("INSERT INTO kv VALUES('écrit', '1')");

        Task<JsonObject> backup = Task.Run(() => HubBackup.Create(Base, Data, Archive), TestContext.Current.CancellationToken);
        await Task.Delay(400, TestContext.Current.CancellationToken);
        Assert.False(backup.IsCompleted);
        server.Execute("COMMIT");
        await backup;

        Assert.True(Member("hub.db").AsSpan().IndexOf("écrit"u8) > 0);
    }

    [Fact]
    public void TheFolderOfTheArchiveIsCreated()
    {
        Put("hub.db", GoodBase);
        string output = Path.Combine(Data, HubBackup.Backups, "2026", "a.zip");
        HubBackup.Create(Base, Data, output);

        Assert.Equal(["a.zip"], Names(Path.GetDirectoryName(output)!));
    }

    [Fact]
    public void AFileOlderThanTheZipFormatIsSavedToo()
    {
        Put("hub.db", GoodBase);
        Put("posters/a.jpg", [7]);
        File.SetLastWriteTimeUtc(Path.Combine(Data, "posters", "a.jpg"), DateTime.UnixEpoch.AddDays(2));
        HubBackup.Create(Base, Data, Archive);

        Assert.Equal([7], Member("posters/a.jpg"));
    }

    [Fact]
    public void AnEmptyFolderAddsNothing()
    {
        Put("hub.db", GoodBase);
        Directory.CreateDirectory(Path.Combine(Data, "posters"));
        Directory.CreateDirectory(Path.Combine(Data, "sagas.json"));

        Assert.Single(HubBackup.Create(Base, Data, Archive)["files"]!.AsArray());
    }

    // ---- restauration acceptée

    [Fact]
    public void AnEmptyInstallationReceivesTheArchive()
    {
        byte[] large = new byte[(1 << 20) + 7];
        new Random(1).NextBytes(large);
        Write(Files(("sagas.json", "{}"u8.ToArray()), ("posters/a", [9]), ("artists/vide.jpg", []), ("people/grand.jpg", large)));

        (JsonNode? schema, int files, string? aside) = HubBackup.Restore(Archive, Base, Data, false);

        Assert.Equal((Schema.Version, 5, null), (schema!.GetValue<int>(), files, aside));
        Assert.Equal(["artists", "hub.db", "hub.lock", "people", "posters", "sagas.json"], Names(Data));
        Assert.Equal(GoodBase, File.ReadAllBytes(Base));
        Assert.Equal("{}", File.ReadAllText(Path.Combine(Data, "sagas.json")));
        Assert.Equal([9], File.ReadAllBytes(Path.Combine(Data, "posters", "a")));
        Assert.Empty(File.ReadAllBytes(Path.Combine(Data, "artists", "vide.jpg")));
        Assert.True(large.AsSpan().SequenceEqual(File.ReadAllBytes(Path.Combine(Data, "people", "grand.jpg"))));
    }

    [Fact]
    public void WhatIsReplacedIsSetAside()
    {
        string[] replaced = ["artists", "hub.db", "hub.db-shm", "hub.db-wal", "people", "posters", "sagas.json"];

        foreach (string name in replaced)
            Put(name is "artists" or "people" or "posters" ? $"{name}/ancien.jpg" : name, "ancien"u8.ToArray());

        Put("img/cache.jpg", [1]);
        Write(Files(("posters/a.jpg", [1])));

        string aside = HubBackup.Restore(Archive, Base, Data, true).Aside!;

        Assert.Matches(@"^avant-restauration-\d{8}-\d{6}$", Path.GetFileName(aside));
        Assert.Equal(Data, Path.GetDirectoryName(aside));
        Assert.Equal(replaced, Names(aside));
        Assert.Equal("ancien", File.ReadAllText(Path.Combine(aside, "hub.db")));
        Assert.Equal("ancien", File.ReadAllText(Path.Combine(aside, "posters", "ancien.jpg")));
        Assert.Equal([Path.GetFileName(aside), "hub.db", "hub.lock", "img", "posters"], Names(Data));
        Assert.Equal(["a.jpg"], Names(Path.Combine(Data, "posters")));
    }

    [Fact]
    public void ASingleLeftoverIsSetAsideToo()
    {
        Put("sagas.json", "ancien"u8.ToArray());
        Write(Files());

        Assert.Equal(["sagas.json"], Names(HubBackup.Restore(Archive, Base, Data, false).Aside!));
    }

    [Fact]
    public void TheBaseCanLiveOutsideTheDataFolder()
    {
        string elsewhere = Path.Combine(_folder, "autre", "dossier", "base.sqlite");
        Write(Files());
        HubBackup.Restore(Archive, elsewhere, Data, false);

        Assert.Equal(GoodBase, File.ReadAllBytes(elsewhere));
        Assert.Equal(["hub.lock"], Names(Data));
    }

    [Theory]
    [InlineData("posters//a.jpg")]
    [InlineData("./posters/a.jpg")]
    [InlineData("posters/a b..jpg")]
    public void PathsThatStayInTheirFolderAreAccepted(string name)
    {
        Write(Files((name, [1])));

        Assert.Equal(2, HubBackup.Restore(Archive, Base, Data, false).Files);
        Assert.Single(Names(Path.Combine(Data, "posters")));
    }

    [Theory]
    [InlineData("1")]
    [InlineData("1.0")]
    [InlineData("true")]
    public void TheFormatIsComparedByValue(string format)
    {
        Write(Files(), manifest => manifest["format"] = JsonNode.Parse(format));

        Assert.Equal(1, HubBackup.Restore(Archive, Base, Data, false).Files);
    }

    [Theory]
    [InlineData("null")]
    [InlineData("true")]
    [InlineData("false")]
    [InlineData("\"9999\"")]
    [InlineData("9999.5")]
    [InlineData("3")]
    public void OnlyAWholeNumberAboveOursIsTooRecent(string schema)
    {
        Write(Files(), manifest => manifest["schema"] = JsonNode.Parse(schema));

        Assert.Equal(schema, HubBackup.Restore(Archive, Base, Data, false).Schema?.ToJsonString() ?? "null");
    }

    [Fact]
    public void AManifestInUtf16IsReadToo()
    {
        List<(string, byte[])> files = Files();
        WriteRaw([.. files, ("manifest.json", [0xFF, 0xFE, .. Encoding.Unicode.GetBytes(ManifestOf(files).ToJsonString())])]);

        Assert.Equal(1, HubBackup.Restore(Archive, Base, Data, false).Files);
    }

    [Fact]
    public void TheLastOfTwoMembersOfTheSameNameCounts()
    {
        List<(string, byte[])> files = Files(("posters/a.jpg", "bon"u8.ToArray()));
        WriteRaw([("manifest.json", "abîmé"u8.ToArray()), ("posters/a.jpg", "faux"u8.ToArray()), .. files, ("manifest.json", Text(ManifestOf(files)))]);
        HubBackup.Restore(Archive, Base, Data, false);

        Assert.Equal("bon", File.ReadAllText(Path.Combine(Data, "posters", "a.jpg")));
    }

    [Fact]
    public void ARepeatedKeyKeepsItsLastValue()
    {
        List<(string, byte[])> files = Files();
        string manifest = ManifestOf(files).ToJsonString().Replace("{\"path\":", "{\"path\":\"autre.txt\",\"path\":");
        WriteRaw([.. files, ("manifest.json", Encoding.UTF8.GetBytes("{\"format\":2," + manifest[1..]))]);

        Assert.Equal(1, HubBackup.Restore(Archive, Base, Data, false).Files);
    }

    [Fact]
    public void FolderEntriesAreIgnored()
    {
        List<(string, byte[])> files = Files(("posters/a.jpg", [1]));
        WriteRaw([("posters/", []), ("inconnu/", []), .. files, ("manifest.json", Text(ManifestOf(files)))]);

        Assert.Equal(2, HubBackup.Restore(Archive, Base, Data, false).Files);
    }

    // ---- restauration refusée

    [Fact]
    public void AMissingArchiveIsRefused()
    {
        Assert.Equal($"archive introuvable : {Archive}", Assert.Throws<BackupError>(() => HubBackup.Restore(Archive, Base, Data, true)).Message);
        Assert.Empty(Names(Data));
    }

    [Fact]
    public void ARunningServerPreventsTheRestoration()
    {
        Write(Files());
        FileStream held = RunLock.Hold(Data)!;

        try
        {
            Refused($"le serveur tourne sur ces données ({Data}) : arrête-le avant de restaurer (rien n'a été modifié)");
        }
        finally
        {
            RunLock.Release(held);
        }

        Assert.Equal(1, HubBackup.Restore(Archive, Base, Data, true).Files);
    }

    [Fact]
    public void AnExistingBaseIsKeptUnlessAskedOtherwise()
    {
        Put("hub.db", "ancienne"u8.ToArray());
        Write(Files());

        Assert.Equal($"une base existe déjà ({Base}) : arrête le serveur, puis relance avec --replace (l'installation actuelle sera mise de côté dans avant-restauration-<date>/, rien n'est effacé)", Assert.Throws<BackupError>(() => HubBackup.Restore(Archive, Base, Data, false)).Message);
        Assert.Equal("ancienne", File.ReadAllText(Base));
    }

    [Fact]
    public void AFileThatIsNotAZipIsRefused()
    {
        File.WriteAllText(Archive, "pas une archive");

        Refused($"{Archive} n'est pas une archive zip lisible");
    }

    [Fact]
    public void AnArchiveWithoutAManifestIsRefused()
    {
        WriteRaw(Files());

        Refused("archive sans manifest.json : ce n'est pas une sauvegarde de media_hub");
    }

    [Theory]
    [InlineData("{")]
    [InlineData("[]")]
    [InlineData("null")]
    [InlineData("")]
    public void AManifestThatIsNotAnObjectIsRefused(string text)
    {
        WriteRaw([.. Files(), ("manifest.json", Encoding.UTF8.GetBytes(text))]);

        Refused(Damaged);
    }

    [Fact]
    public void AManifestWithInvalidTextIsRefused()
    {
        WriteRaw([.. Files(), ("manifest.json", [.. "{\"format\": 1, \"hub\": \""u8, 0xE9, .. "\"}"u8])]);

        Refused(Damaged);
    }

    [Theory]
    [InlineData("2", "2")]
    [InlineData("0", "0")]
    [InlineData("false", "False")]
    [InlineData("null", "None")]
    [InlineData("\"1\"", "1")]
    [InlineData("[1]", "[1]")]
    public void AnUnknownFormatIsRefused(string format, string shown)
    {
        Write(Files(), manifest => manifest["format"] = JsonNode.Parse(format));

        Refused($"format d'archive inconnu ({shown}) : ce hub lit le format 1");
    }

    [Fact]
    public void AnArchiveFromANewerHubIsRefused()
    {
        Write(Files(), manifest => manifest["schema"] = Schema.Version + 1);

        Refused($"archive d'un hub plus récent (base en version {Schema.Version + 1}, ce hub n'en connaît que {Schema.Version}) : mets le hub à jour avant de restaurer");
    }

    [Fact]
    public void ASchemaNumberTooLongForTheMachineIsTooRecent()
    {
        const string Huge = "99999999999999999999";
        Write(Files(), manifest => manifest["schema"] = JsonNode.Parse(Huge));
        Refused($"archive d'un hub plus récent (base en version {Huge}, ce hub n'en connaît que {Schema.Version}) : mets le hub à jour avant de restaurer");

        Write([("hub.db", BaseWith($"INSERT INTO kv VALUES('schema', '{Huge}')"))]);
        Refused($"hub.db est en version {Huge}, ce hub n'en connaît que {Schema.Version} : mets le hub à jour avant de restaurer");
    }

    [Theory]
    [InlineData("null")]
    [InlineData("{}")]
    [InlineData("\"hub.db\"")]
    [InlineData("[\"hub.db\"]")]
    [InlineData("[null]")]
    public void AManifestWithoutAListOfFilesIsRefused(string files)
    {
        Write(Files(), manifest => manifest["files"] = JsonNode.Parse(files));

        Refused("manifest.json sans liste de fichiers : archive abîmée");
    }

    [Theory]
    [InlineData("null", "None")]
    [InlineData("5", "5")]
    [InlineData("true", "True")]
    [InlineData("""["l'été", 1.0, null, {"b": false}]""", """["l'été", 1.0, None, {'b': False}]""")]
    [InlineData("[]", "[]")]
    [InlineData("{}", "{}")]
    public void APathThatIsNotTextIsRefused(string path, string shown)
    {
        Write(Files(), manifest => manifest["files"]!.AsArray().Add(new JsonObject { ["path"] = JsonNode.Parse(path) }));

        Refused($"chemin refusé dans l'archive : {shown}");
    }

    [Theory]
    [InlineData("autre.txt", "'autre.txt'")]
    [InlineData("manifest.json", "'manifest.json'")]
    [InlineData("", "''")]
    [InlineData("posters", "'posters'")]
    [InlineData("posters/a/b.jpg", "'posters/a/b.jpg'")]
    [InlineData("autre/a.jpg", "'autre/a.jpg'")]
    [InlineData("posters/.cache", "'posters/.cache'")]
    [InlineData("posters/..", "'posters/..'")]
    [InlineData("../hub.db", "'../hub.db'")]
    [InlineData("/posters/a.jpg", "'/posters/a.jpg'")]
    [InlineData("posters/a:b", "'posters/a:b'")]
    [InlineData("posters/..\\a", @"'posters/..\\a'")]
    [InlineData("l'été", "\"l'été\"")]
    [InlineData("dit \"non\"", "'dit \"non\"'")]
    [InlineData("l'\"été\"", "'l\\'\"été\"'")]
    [InlineData("a\tb\nc\rd e", @"'a\tb\nc\rd e'")]
    [InlineData("a\u0001b\u007f", @"'a\x01b\x7f'")]
    [InlineData("a\u00a0b\u0085c", @"'a\xa0b\x85c'")]
    [InlineData("a\u200bb\u2028c\ue000d\uffff", @"'a\u200bb\u2028c\ue000d\uffff'")]
    [InlineData("🎬\U000e0001", @"'🎬\U000e0001'")]
    [InlineData("posters/a\0b", @"'posters/a\x00b'")]
    public void APathOutsideTheExpectedOnesIsRefused(string path, string shown)
    {
        Write(Files(), manifest => manifest["files"]!.AsArray().Add(new JsonObject { ["path"] = path }));

        Refused($"chemin refusé dans l'archive : {shown}");
    }

    [Fact]
    public void AnArchiveWithoutABaseIsRefused()
    {
        Write([("sagas.json", "{}"u8.ToArray())]);

        Refused("archive sans hub.db");
    }

    [Fact]
    public void TheArchiveHoldsExactlyWhatTheManifestLists()
    {
        List<(string, byte[])> files = Files();
        WriteRaw([.. files, ("posters/z.jpg", [1]), ("intrus.txt", [1]), ("manifest.json", Text(ManifestOf(files)))]);
        Refused("fichier que le manifeste ne liste pas : intrus.txt");

        WriteRaw([.. files, ("manifest.json", Text(ManifestOf([.. files, ("posters/b.jpg", [1]), ("posters/a.jpg", [1])])))]);
        Refused("fichier listé mais absent de l'archive : posters/a.jpg");
    }

    [Theory]
    [InlineData("size", "2", "taille")]
    [InlineData("size", "\"3\"", "taille")]
    [InlineData("size", "null", "taille")]
    [InlineData("sha256", "null", "empreinte")]
    [InlineData("sha256", "\"ba7816bf\"", "empreinte")]
    [InlineData("sha256", "\"BA7816BF8F01CFEA414140DE5DAE2223B00361A396177A9CB410FF61F20015AD\"", "empreinte")]
    public void AFileThatDiffersFromTheManifestIsRefused(string field, string value, string what)
    {
        Write(Files(("posters/a.jpg", "abc"u8.ToArray())), manifest => manifest["files"]![1]![field] = JsonNode.Parse(value));

        Refused($"posters/a.jpg : {what} différente de celle du manifeste (archive abîmée)");
    }

    [Fact]
    public void ABaseThatIsNotSqliteIsRefused()
    {
        Write([("hub.db", [.. Enumerable.Repeat((byte)'x', 5000)])]);
        Refused(NotABase);

        Write([("hub.db", BaseWith("DROP TABLE kv"))]);
        Refused(NotABase);

        Write([("hub.db", BaseWith("INSERT INTO kv VALUES('schema', '{')"))]);
        Refused(NotABase);
    }

    [Fact]
    public void ABaseThatFailsItsOwnCheckIsRefused()
    {
        Write([("hub.db", BaseWith("CREATE TABLE t(x)", "INSERT INTO t VALUES(NULL)", "PRAGMA writable_schema=ON", "UPDATE sqlite_schema SET sql='CREATE TABLE t(x NOT NULL)' WHERE name='t'"))]);

        Refused("hub.db ne passe pas la vérification d'intégrité de SQLite (archive abîmée)");
    }

    [Fact]
    public void ABaseNewerThanItsManifestSaysIsRefused()
    {
        Write([("hub.db", BaseWith($"INSERT INTO kv VALUES('schema', '{Schema.Version + 1}')"))]);

        Refused($"hub.db est en version {Schema.Version + 1}, ce hub n'en connaît que {Schema.Version} : mets le hub à jour avant de restaurer");
    }

    /// <summary>Le hub n'écrit qu'un nombre entier ; le reste se lit comme `int(json.loads(…))` du hub Python.</summary>
    [Theory]
    [InlineData("\"3\"")]
    [InlineData("3.0")]
    [InlineData("true")]
    [InlineData("false")]
    public void ASchemaNumberWrittenOtherwiseIsStillRead(string schema)
    {
        Write([("hub.db", BaseWith($"INSERT INTO kv VALUES('schema', '{schema}')"))]);

        Assert.Equal(1, HubBackup.Restore(Archive, Base, Data, false).Files);
    }

    [Theory]
    [InlineData("\"9999\"", "9999")]
    [InlineData("9999.5", "9999")]
    [InlineData("1e3", "1000")]
    public void ANewerSchemaNumberIsRefusedHoweverItIsWritten(string schema, string shown)
    {
        Write([("hub.db", BaseWith($"INSERT INTO kv VALUES('schema', '{schema}')"))]);

        Refused($"hub.db est en version {shown}, ce hub n'en connaît que {Schema.Version} : mets le hub à jour avant de restaurer");
    }

    [Theory]
    [InlineData("null")]
    [InlineData("[]")]
    [InlineData("{}")]
    [InlineData("\"abc\"")]
    [InlineData("\"\\ud800\"")]
    [InlineData("1e400")]
    [InlineData("")]
    public void ASchemaThatIsNotANumberIsRefused(string schema)
    {
        Write([("hub.db", BaseWith($"INSERT INTO kv VALUES('schema', '{schema}')"))]);

        Refused(NotABase);
    }

    [Fact]
    public void ABaseWithoutASchemaNumberIsRestored()
    {
        Write([("hub.db", BaseWith("INSERT INTO kv VALUES('autre', '1')"))], manifest => manifest.Remove("schema"));

        Assert.Null(HubBackup.Restore(Archive, Base, Data, false).Schema);
    }

    [Fact]
    public void AManifestThatCannotBeDecompressedIsRefused()
    {
        Write(Files());
        Damage("manifest.json", 13, 30);

        Refused(Damaged);
    }

    /// <summary>Le hub Python, lui, s'arrête sur une erreur de zlib.</summary>
    [Fact]
    public void AFileThatCannotBeDecompressedIsRefused()
    {
        Write(Files(("sagas.json", Encoding.UTF8.GetBytes(string.Join(',', Enumerable.Range(0, 5000))))));
        Damage("sagas.json", 200, 40);

        Refused("sagas.json : contenu illisible (archive abîmée)");
    }

    [Fact]
    public void AnArchiveWithADamagedDirectoryIsRefused()
    {
        Write(Files());
        byte[] raw = File.ReadAllBytes(Archive);
        raw.AsSpan(raw.AsSpan().LastIndexOf("PK\u0001\u0002"u8), 4).Fill(0xFF);
        File.WriteAllBytes(Archive, raw);

        Refused($"{Archive} n'est pas une archive zip lisible");
        File.Delete(Archive);          // l'archive refusée n'est pas restée ouverte
    }

    [Fact]
    public void AManifestThatStartsWithAByteOrderMarkIsRead()
    {
        List<(string, byte[])> files = Files();
        WriteRaw([.. files, ("manifest.json", [0xEF, 0xBB, 0xBF, .. Text(ManifestOf(files))])]);

        Assert.Equal(1, HubBackup.Restore(Archive, Base, Data, false).Files);
    }

    [Fact]
    public void HalfAnEmojiInTheManifestDoesNotStopTheRestoration()
    {
        List<(string, byte[])> files = Files();
        string manifest = ManifestOf(files).ToJsonString();

        WriteRaw([.. files, ("manifest.json", Encoding.UTF8.GetBytes(manifest.Replace("\"hub\":\"essai\"", "\"\\ud800\":\"\\udfac\"")))]);
        Assert.Equal(1, HubBackup.Restore(Archive, Base, Data, false).Files);
        File.Delete(Base);

        WriteRaw([.. files, ("manifest.json", Encoding.UTF8.GetBytes(manifest.Replace("\"sha256\":\"", "\"sha256\":\"\\ud800")))]);
        Refused("hub.db : empreinte différente de celle du manifeste (archive abîmée)");
    }

    [Fact]
    public void AFileListedTwiceIsCheckedAgainstItsLastLine()
    {
        Write(Files(("posters/a.jpg", [1])), manifest => manifest["files"]!.AsArray().Insert(0, new JsonObject { ["path"] = "posters/a.jpg", ["size"] = 99 }));

        Assert.Equal(3, HubBackup.Restore(Archive, Base, Data, false).Files);
        Assert.Equal([1], File.ReadAllBytes(Path.Combine(Data, "posters", "a.jpg")));
    }

    [Fact]
    public void AFolderIsNotAnArchive()
    {
        Directory.CreateDirectory(Archive);

        Assert.Equal($"archive introuvable : {Archive}", Assert.Throws<BackupError>(() => HubBackup.Restore(Archive, Base, Data, true)).Message);
        Assert.Empty(Names(Data));
    }

    [Fact]
    public void AnArchiveThatCannotBeOpenedIsRefused()
    {
        Write(Files());

        using (new FileStream(Archive, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            Refused($"{Archive} n'est pas une archive zip lisible");
    }

    [Fact]
    public void AListedPathThatNamesAFolderIsMissing()
    {
        List<(string, byte[])> files = Files(("posters/a/", []));
        Write(files);

        Refused("fichier listé mais absent de l'archive : posters/a/");
    }

    // ---- écriture des essais

    /// <summary>La restauration est refusée avec ce message, et HUB_DATA garde exactement ce qu'il avait.</summary>
    private void Refused(string message)
    {
        Put("hub.db", "ancienne"u8.ToArray());
        Put("posters/ancienne.jpg", [1]);

        Assert.Equal(message, Assert.Throws<BackupError>(() => HubBackup.Restore(Archive, Base, Data, true)).Message);
        Assert.Equal(["hub.db", "hub.lock", "posters"], Names(Data));
        Assert.Equal("ancienne", File.ReadAllText(Base));
        Assert.Equal(["ancienne.jpg"], Names(Path.Combine(Data, "posters")));

        File.Delete(Base);
        Directory.Delete(Path.Combine(Data, "posters"), true);
    }

    /// <summary>Écrase des octets de l'archive, comptés depuis le nom du fichier.</summary>
    private void Damage(string name, int after, int count)
    {
        byte[] raw = File.ReadAllBytes(Archive);
        raw.AsSpan(raw.AsSpan().IndexOf(Encoding.UTF8.GetBytes(name)) + after, count).Fill(0xFF);
        File.WriteAllBytes(Archive, raw);
    }

    private void Put(string name, byte[] content)
    {
        string path = Path.Combine(Data, name);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllBytes(path, content);
    }

    private SqliteConnection Open(string? path = null)
    {
        var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = path ?? Base, Pooling = false }.ToString());
        connection.Open();

        return connection;
    }

    private static string[] Names(string folder) => [.. Directory.GetFileSystemEntries(folder).Select(x => Path.GetFileName(x)).Order(StringComparer.Ordinal)];

    /// <summary>Une base correcte et ces fichiers.</summary>
    private static List<(string Name, byte[] Content)> Files(params (string Name, byte[] Content)[] others) => [("hub.db", GoodBase), .. others];

    private void Write(List<(string Name, byte[] Content)> files, Action<JsonObject>? change = null)
    {
        JsonObject manifest = ManifestOf(files);
        change?.Invoke(manifest);
        WriteRaw([.. files, ("manifest.json", Text(manifest))]);
    }

    private void WriteRaw(List<(string Name, byte[] Content)> members)
    {
        File.Delete(Archive);
        using ZipArchive zip = ZipFile.Open(Archive, ZipArchiveMode.Create);

        foreach ((string name, byte[] content) in members)
        {
            using Stream output = zip.CreateEntry(name).Open();
            output.Write(content);
        }
    }

    private static JsonObject ManifestOf(List<(string Name, byte[] Content)> files) => new()
    {
        ["format"] = 1,
        ["hub"] = "essai",
        ["schema"] = Schema.Version,
        ["files"] = new JsonArray([.. files.Select(x => (JsonNode)new JsonObject { ["path"] = x.Name, ["size"] = x.Content.Length, ["sha256"] = Sha256(x.Content) })])
    };

    private static byte[] Text(JsonNode node) => Encoding.UTF8.GetBytes(node.ToJsonString());

    private static string Sha256(byte[] content) => Convert.ToHexStringLower(SHA256.HashData(content));

    private byte[] Member(string name)
    {
        using ZipArchive zip = ZipFile.OpenRead(Archive);
        using Stream input = zip.GetEntry(name)!.Open();
        using var copy = new MemoryStream();
        input.CopyTo(copy);

        return copy.ToArray();
    }

    /// <summary>Les octets d'une petite base qui a la table `kv`, après ces commandes.</summary>
    private static byte[] BaseWith(params string[] commands)
    {
        string path = Path.GetTempFileName();

        try
        {
            using (var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = path, Pooling = false }.ToString()))
            {
                connection.Open();
                connection.Execute("CREATE TABLE kv(key TEXT PRIMARY KEY, value TEXT)");

                foreach (string command in commands)
                    connection.Execute(command);
            }

            return File.ReadAllBytes(path);
        }
        finally
        {
            File.Delete(path);
        }
    }
}
