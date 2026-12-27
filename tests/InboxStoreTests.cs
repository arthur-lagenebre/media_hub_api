using System.Diagnostics;
using System.Text;
using System.Text.Json.Nodes;
using MediaHub.Data;
using MediaHub.Inbox;
using Microsoft.Data.Sqlite;

namespace MediaHub.Tests;

/// <summary>La boîte de réception sur un dossier temporaire et une base neuve : envois, liste, suppression, ménage et contrôles du démarrage.</summary>
public sealed class InboxStoreTests : IDisposable
{
    private const string Unusable = "la boîte de réception du serveur est inutilisable : préviens l'administrateur";
    private const string Missing = "fichier introuvable";

    private readonly string _folder = Directory.CreateTempSubdirectory("media-hub-api-").FullName;
    private readonly HubConfig _config;
    private readonly Database _db;
    private readonly InboxStore _inbox;
    private readonly List<string> _links = [];

    public InboxStoreTests()
    {
        string data = Directory.CreateDirectory(Path.Combine(_folder, "data")).FullName;
        _config = new HubConfig([], data, System.Net.IPAddress.Loopback, 0, false) { Inbox = Path.Combine(data, "boite"), InboxKeepFree = 0 };
        _db = new Database(_config.DatabasePath);
        _db.Prepare(TextWriter.Null);
        _inbox = new InboxStore(_config, _db);
        AddUser("eric", "Éric");
        AddUser("lea", "Léa");
    }

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        _links.ForEach(Directory.Delete);          // une jonction arrête la suppression récursive
        Directory.Delete(_folder, true);
    }

    // --- Envoyer ---

    [Fact]
    public async Task AFileIsStoredInTheFolderOfItsAccount()
    {
        List<long> sent = [];
        JsonObject stored = await SendAsync("eric", "film.mkv", null, "abcdef", sent.Add);

        Assert.Equal("""{"name":"film.mkv","size":6,"account":"Éric","dir":""}""", stored.ToJsonString(new() { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping }));
        Assert.Equal("abcdef", File.ReadAllText(Box("Éric", "film.mkv")));
        Assert.Equal(6, sent.Sum());
        Assert.Equal(("Éric", null), (_inbox.FolderOf("eric"), _inbox.FolderOf("lea")));
        Assert.Equal(new Dictionary<string, string> { ["Éric"] = "Éric" }, _inbox.Owners());
    }

    [Fact]
    public async Task AFileLargerThanTheBufferIsStoredWholeAndNothingAfterItsLengthIsRead()
    {
        byte[] body = new byte[(1 << 20) + 10];
        Random.Shared.NextBytes(body);
        using MemoryStream source = new(body);
        await _inbox.ReceiveAsync("eric", "film.mkv", source, body.Length - 5, null, _ => { }, TestContext.Current.CancellationToken);

        Assert.Equal(body[..^5], File.ReadAllBytes(Box("Éric", "film.mkv")));
        Assert.Equal(body.Length - 5, source.Position);
    }

    [Fact]
    public async Task ASubfolderIsCreatedThenReusedWhateverItsCase()
    {
        Assert.Equal("Série/Saison 1", await DirOf(SendAsync("eric", "a.mkv", "Série/Saison 1")));
        Assert.Equal("Série/Saison 1", await DirOf(SendAsync("eric", "b.mkv", "SÉRIE/saison 1")));
        Assert.Equal("Série/Saison 2", await DirOf(SendAsync("eric", "a.mkv", "série/Saison 2")));
        Assert.Equal(["Éric/Série/Saison 1/a.mkv", "Éric/Série/Saison 1/b.mkv", "Éric/Série/Saison 2/a.mkv"], Names(_inbox.Listing()).Order(StringComparer.Ordinal));
    }

    [Fact]
    public async Task ATakenNameIsNumberedAndNothingIsOverwritten()
    {
        Directory.CreateDirectory(Box("Éric", "dossier.mkv"));
        Put("en cours", "Éric", "film (2).mkv.part");
        _db.Execute("UPDATE users SET inbox_dir='Éric' WHERE id='eric'");

        Assert.Equal("film.mkv", await NameOf(SendAsync("eric", "film.mkv", null, "un")));
        Assert.Equal("film (3).mkv", await NameOf(SendAsync("eric", "film.mkv", null, "deux")));
        Assert.Equal("dossier (2).mkv", await NameOf(SendAsync("eric", "dossier.mkv")));
        Assert.Equal(("un", "en cours"), (File.ReadAllText(Box("Éric", "film.mkv")), File.ReadAllText(Box("Éric", "film (2).mkv.part"))));
    }

    [Fact]
    public async Task ANameIsNumberedUpTo999()
    {
        _db.Execute("UPDATE users SET inbox_dir='Éric' WHERE id='eric'");
        Put("", "Éric", "f.mkv");

        for (int number = 2; number < 999; number++)
            Put("", "Éric", $"f ({number}).mkv");

        Assert.Equal("f (999).mkv", await NameOf(SendAsync("eric", "f.mkv")));
        await Refuses(409, "trop de fichiers du même nom", SendAsync("eric", "f.mkv"));
    }

    [Fact]
    public async Task AnAccountHasAtMostAThousandSubfolders()
    {
        _db.Execute("UPDATE users SET inbox_dir='Éric' WHERE id='eric'");
        Directory.CreateDirectory(Box("Éric", "a"));

        for (int number = 1; number < 998; number++)
            Directory.CreateDirectory(Box("Éric", $"d{number}"));

        await SendAsync("eric", "film.mkv", "a/b/c");
        await SendAsync("eric", "film.mkv", "a/b/c");
        await Refuses(409, "trop de sous-dossiers dans ton dossier (1000 au plus)", SendAsync("eric", "film.mkv", "a/e"));
        Assert.False(Directory.Exists(Box("Éric", "a", "e")));
    }

    [Fact]
    public async Task AFileOrALinkIsNotASubfolder()
    {
        await SendAsync("eric", "film.mkv", "vrai");
        Put("x", "Éric", "notes");
        Link(Box("Éric", "lien"), Box("Éric", "vrai"));

        await Refuses(409, "« Notes » : un fichier ou un lien porte déjà ce nom", SendAsync("eric", "a.mkv", "Notes"));
        await Refuses(409, "« lien » : un fichier ou un lien porte déjà ce nom", SendAsync("eric", "a.mkv", "lien"));
        Assert.Equal(["film.mkv"], Directory.EnumerateFiles(Box("Éric", "vrai")).Select(Path.GetFileName));
    }

    [Fact]
    public async Task AnInterruptedUploadLeavesNothing()
    {
        await Refuses(400, "envoi interrompu : 3 octets reçus sur 4", ReceiveAsync("eric", "film.mkv", new MemoryStream("abc"u8.ToArray()), 4, "a/b"));
        Assert.Empty(Directory.EnumerateFileSystemEntries(Box("Éric")));

        await Assert.ThrowsAsync<IOException>(() => ReceiveAsync("eric", "film.mkv", new Source(() => throw new IOException("coupé")), 4, null));
        Assert.Empty(Directory.EnumerateFileSystemEntries(Box("Éric")));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ANameTakenDuringTheUploadIsNotOverwritten(bool folder)
    {
        void Appear()
        {
            if (folder)
                Directory.CreateDirectory(Box("Éric", "film.mkv"));
            else
                Put("arrivé avant", "Éric", "film.mkv");
        }

        await Refuses(409, "un fichier de ce nom est apparu pendant l'envoi : recommence", ReceiveAsync("eric", "film.mkv", new Source(Appear), 1, null));
        Assert.Equal([Box("Éric", "film.mkv")], Directory.EnumerateFileSystemEntries(Box("Éric")));
        Assert.True(folder || File.ReadAllText(Box("Éric", "film.mkv")) == "arrivé avant");
    }

    [Fact]
    public async Task UploadsInProgressAreLimited()
    {
        InboxStore inbox = new(_config with { InboxMaxUploads = 1 }, _db);
        TaskCompletionSource gate = new();
        Task<JsonObject> first = inbox.ReceiveAsync("eric", "film.mkv", new Source(() => { }, gate.Task), 1, null, _ => { }, TestContext.Current.CancellationToken);

        await Refuses(429, "trop d'envois en cours : réessaie dans un moment", ReceiveAsync("lea", "film.mkv", new Source(() => { }), 1, null, inbox));
        gate.SetResult();
        await first;
        await ReceiveAsync("lea", "film.mkv", new Source(() => { }), 1, null, inbox);
    }

    /// <summary>Les tailles sont annoncées, jamais écrites : la place libre réelle ne sert que d'échelle.</summary>
    [Fact]
    public async Task TheSpaceOfUploadsInProgressIsReserved()
    {
        const string full = "plus assez de place sur le serveur pour ce fichier";
        long free = InboxStore.FreeSpace(_folder), most = free / 10 * 7;
        TaskCompletionSource gate = new();

        await Refuses(507, full, ReceiveAsync("lea", "film.mkv", new Source(() => { }), free * 2, null));
        await Refuses(507, full, ReceiveAsync("lea", "film.mkv", new Source(() => { }), 1, null, new InboxStore(_config with { InboxKeepFree = free * 2 }, _db)));

        Task<JsonObject> first = ReceiveAsync("eric", "film.mkv", new Source(() => { }, gate.Task), most, null);
        await Refuses(507, full, ReceiveAsync("lea", "film.mkv", new Source(() => { }), most, null));
        gate.SetResult();
        await Refuses(400, $"envoi interrompu : 1 octets reçus sur {most}", first);
        await Refuses(400, $"envoi interrompu : 1 octets reçus sur {most}", ReceiveAsync("lea", "film.mkv", new Source(() => { }), most, null));
    }

    // --- Le dossier du compte ---

    [Fact]
    public async Task AnAccountFolderNameIsNeverShared()
    {
        Directory.CreateDirectory(Box("ÉRIC"));
        Put("x", "Léa");
        AddUser("autre", "Autre", "éric (2)");

        Assert.Equal("Éric (3)", await AccountOf(SendAsync("eric", "film.mkv")));
        Assert.Equal("Léa (2)", await AccountOf(SendAsync("lea", "film.mkv")));
        Assert.Equal("Éric (3)", await AccountOf(SendAsync("eric", "film.mkv")));
    }

    [Fact]
    public async Task AccountFoldersAreNumberedUpTo999()
    {
        _db.Execute("WITH RECURSIVE n(x) AS (SELECT 1 UNION ALL SELECT x+1 FROM n WHERE x<998) INSERT INTO users(id, name, pass_hash, created, inbox_dir) SELECT 'u'||x, 'u'||x, '', 0, CASE x WHEN 1 THEN 'Éric' ELSE 'Éric ('||x||')' END FROM n");
        AddUser("eric2", "Éric.");

        Assert.Equal("Éric (999)", await AccountOf(SendAsync("eric", "film.mkv")));
        await Refuses(409, "trop de dossiers de même nom dans la boîte", SendAsync("eric2", "film.mkv"));
    }

    [Theory]
    [InlineData("x", "x")]
    [InlineData("Ancien nom", "Ancien nom")]
    [InlineData("..", "Éric")]
    [InlineData("", "Éric")]
    public async Task TheFolderOfTheDatabaseIsKeptWhenItIsAFolderName(string stored, string expected)
    {
        _db.Execute("UPDATE users SET inbox_dir=@1 WHERE id='eric'", stored);

        Assert.Equal(stored.Length > 0 ? stored : null, _inbox.FolderOf("eric"));
        Assert.Equal(expected, await AccountOf(SendAsync("eric", "film.mkv")));
        Assert.Equal(expected, _inbox.FolderOf("eric"));
        Assert.True(File.Exists(Box(expected, "film.mkv")));
    }

    /// <summary>Un déclencheur SQLite joue l'autre processus qui écrit la base au même moment.</summary>
    [Fact]
    public async Task AFolderGivenByAnotherProcessWins()
    {
        Trigger("UPDATE users SET inbox_dir='Autre' WHERE id=NEW.id");

        Assert.Equal("Autre", await AccountOf(SendAsync("eric", "film.mkv")));
        Assert.Equal([Box("Autre")], Directory.EnumerateFileSystemEntries(Box()));
    }

    [Theory]
    [InlineData("UPDATE users SET inbox_dir='..' WHERE id=NEW.id")]
    [InlineData("SELECT RAISE(ABORT, 'base en panne')")]
    public async Task AFolderTheDatabaseDoesNotKeepIsRemoved(string action)
    {
        Trigger(action);

        await Assert.ThrowsAnyAsync<Exception>(() => SendAsync("eric", "film.mkv"));
        Assert.Empty(Directory.EnumerateFileSystemEntries(Box()));
    }

    [Fact]
    public async Task AnAccountDeletedMeanwhileStillReceivesItsFile()
    {
        Trigger("DELETE FROM users WHERE id=NEW.id");

        Assert.Equal("Éric", await AccountOf(SendAsync("eric", "film.mkv")));
    }

    [Fact]
    public async Task AnUnknownAccountIsRefused()
    {
        await Refuses(400, "compte invalide", SendAsync("personne", "film.mkv"));
        Assert.False(Directory.Exists(Box()));
    }

    [Fact]
    public async Task AnUnusableInboxIsReportedWithoutItsPath()
    {
        string outside = Directory.CreateDirectory(Path.Combine(_folder, "dehors")).FullName;
        Put("x", "Fichier");
        Link(Box("Lien"), outside);
        _db.Execute("UPDATE users SET inbox_dir='Fichier' WHERE id='eric'");
        _db.Execute("UPDATE users SET inbox_dir='Lien' WHERE id='lea'");

        await Refuses(503, Unusable, SendAsync("eric", "film.mkv"));
        await Refuses(503, Unusable, SendAsync("lea", "film.mkv"));
        await Refuses(503, Unusable, ReceiveAsync("eric", "film.mkv", new Source(() => { }), 1, null, new InboxStore(_config with { Inbox = Box("Fichier") }, _db)));
        Assert.Empty(Directory.EnumerateFileSystemEntries(outside));
    }

    // --- Lister, lire, supprimer ---

    [Fact]
    public void FilesAreListedFromTheMostRecent()
    {
        DateTime day = new(2024, 5, 6, 7, 8, 9, DateTimeKind.Utc);
        _db.Execute("UPDATE users SET inbox_dir='Éric' WHERE id='eric'");
        Put("abc", day, "Éric", "b.mkv");
        Put("", day, "Éric", "a.mkv");
        Put("", day, "Éric", "s", "a.mkv");
        Put("", day, "Zoé", "a.mkv");
        Put("ab", day.AddSeconds(1), "Zoé", "1", "2", "3", "4", "récent.mkv");

        Assert.Equal(["Zoé/1/2/3/4/récent.mkv", "Zoé/a.mkv", "Éric/a.mkv", "Éric/b.mkv", "Éric/s/a.mkv"], Names(_inbox.Listing()));
        Assert.Equal(["Éric/a.mkv", "Éric/b.mkv", "Éric/s/a.mkv"], Names(_inbox.Listing("eric")));
        Assert.Equal(new InboxStore.StoredFile("Éric", "", "b.mkv", 3, 1714979289), _inbox.Listing("eric")[1]);
        Assert.Equal((3, 0), (_inbox.Used("eric"), _inbox.Used("lea")));
    }

    [Fact]
    public void WhatTheInboxDidNotStoreIsNeitherListedNorServed()
    {
        string outside = Directory.CreateDirectory(Path.Combine(_folder, "dehors")).FullName;
        File.WriteAllText(Path.Combine(outside, "secret.mkv"), "");
        Put("", "Éric", "vrai", "film.mkv");
        Put("", "racine.mkv");
        Put("", "Éric", "envoi.mkv.part");
        Put("", "Éric", ".caché.mkv");
        Put("", "Éric", ".git", "film.mkv");
        Put("", "Éric", "1", "2", "3", "4", "5", "film.mkv");
        Put("", ".git", "film.mkv");
        Directory.CreateDirectory(Box("Éric", "dossier.mkv"));
        Link(Box("Éric", "dedans"), Box("Éric", "vrai"));
        Link(Box("Éric", "dehors"), outside);
        Link(Box("Lien"), outside);

        Assert.Equal(["Éric/vrai/film.mkv"], Names(_inbox.Listing()));
        Assert.Equal(Box("Éric", "vrai", "film.mkv"), _inbox.PathOf("Éric", "film.mkv", "vrai"));

        foreach ((string account, string name, string? sub) in new (string, string, string?)[] { ("Éric", "absent.mkv", null), ("Éric", "film.mkv", null), ("Éric", "film.mkv", "absent"), ("Éric", "envoi.mkv.part", null), ("Éric", ".caché.mkv", null), ("Éric", "film.mkv", ".git"), ("Éric", "film.mkv", "1/2/3/4/5"), ("Éric", "dossier.mkv", null), ("Éric", "film.mkv", "dedans"), ("Éric", "secret.mkv", "dehors"), ("Éric", "racine.mkv", ".."), ("Lien", "secret.mkv", null), ("Absent", "film.mkv", null), (".git", "film.mkv", null), ("..", "hub.db", null), ("Éric", "film.mkv", "vrai/film.mkv") })
            Assert.Equal((404, Missing), RefusalOf(() => _inbox.PathOf(account, name, sub)));
    }

    [Fact]
    public void AFileFourLevelsDownIsServed()
    {
        Put("", "Éric", "1", "2", "3", "4", "film.mkv");

        Assert.Equal(Box("Éric", "1", "2", "3", "4", "film.mkv"), _inbox.PathOf("Éric", "film.mkv", "1/2/3/4"));
    }

    [Fact]
    public void RemovingAFileTakesItsEmptyFoldersButNeverTheAccountFolder()
    {
        Put("", "Éric", "a", "b", "c", "film.mkv");
        Put("", "Éric", "a", "autre.mkv");

        _inbox.Remove("Éric", "film.mkv", "a/b/c");
        Assert.Equal([Box("Éric", "a", "autre.mkv")], Directory.EnumerateFileSystemEntries(Box("Éric", "a")));

        _inbox.Remove("Éric", "autre.mkv", "a");
        Assert.Equal([Box("Éric")], Directory.EnumerateFileSystemEntries(Box()));
        Assert.Empty(Directory.EnumerateFileSystemEntries(Box("Éric")));
        Assert.Equal((404, Missing), RefusalOf(() => _inbox.Remove("Éric", "autre.mkv", null)));
    }

    // --- Ménage ---

    [Fact]
    public void OnlyAbandonedUploadsAreSwept()
    {
        DateTime old = DateTime.UtcNow.AddHours(-25), recent = DateTime.UtcNow.AddHours(-23);
        Put("", old, "Éric", "a", "b", "vieux.mkv.part");
        Put("", old, "Éric", "vieux.PART");
        Put("", old, "Éric", "vieux.mkv");
        Put("", recent, "Éric", "récent.mkv.part");
        Directory.CreateDirectory(Box("Éric", "vide"));

        Assert.Equal(2, _inbox.Sweep());
        Assert.Equal([Box("Éric", "récent.mkv.part"), Box("Éric", "vide"), Box("Éric", "vieux.mkv")], Directory.EnumerateFileSystemEntries(Box("Éric")).Order(StringComparer.Ordinal));
        Assert.Equal(0, _inbox.Sweep());
    }

    /// <summary>Sous Windows un fichier ouvert ne se supprime pas ; ailleurs, si.</summary>
    [Fact]
    public void AnUploadThatCannotBeRemovedIsNotCounted()
    {
        Put("", DateTime.UtcNow.AddDays(-2), "Éric", "vieux.mkv.part");
        using FileStream open = new(Box("Éric", "vieux.mkv.part"), FileMode.Open, FileAccess.Read, FileShare.None);

        Assert.Equal(OperatingSystem.IsWindows() ? 0 : 1, _inbox.Sweep());
    }

    [Fact]
    public void TheInboxIsSweptAtStartup()
    {
        Put("", DateTime.UtcNow.AddDays(-2), "Éric", "vieux.mkv.part");
        _inbox.KeepClean();

        Assert.Empty(Directory.EnumerateFileSystemEntries(Box("Éric")));
    }

    // --- Dossiers d'avant, nommés d'après l'identifiant ---

    [Theory]
    [InlineData(null)]
    [InlineData("eric")]
    [InlineData("..")]
    public void AFolderNamedAfterTheIdentifierIsRenamed(string? stored)
    {
        _db.Execute("UPDATE users SET inbox_dir=@1 WHERE id='eric'", stored);
        Put("abc", "eric", "film.mkv");

        Assert.Equal(1, _inbox.Migrate());
        Assert.Equal("abc", File.ReadAllText(Box("Éric", "film.mkv")));
        Assert.Equal([Box("Éric")], Directory.EnumerateFileSystemEntries(Box()));
        Assert.Equal("Éric", _inbox.FolderOf("eric"));
        Assert.Equal(0, _inbox.Migrate());
    }

    [Fact]
    public void MigrationHandlesNamesThatCollide()
    {
        AddUser("bob", "Bob");
        AddUser("max", "max");
        AddUser("sam", "sam", "..");
        Put("", "bob", "film.mkv");
        Put("", "max", "film.mkv");
        Put("", "sam", "film.mkv");
        Put("", "eric", "film.mkv");
        Directory.CreateDirectory(Box("ÉRIC"));

        Assert.Equal(2, _inbox.Migrate());
        Assert.Equal(["Bob", "max", "sam", "ÉRIC", "Éric (2)"], Directory.EnumerateDirectories(Box()).Select(x => Path.GetFileName(x)).Order(StringComparer.Ordinal));
        Assert.Equal(("Bob", "max", "sam", "Éric (2)", null), (_inbox.FolderOf("bob"), _inbox.FolderOf("max"), _inbox.FolderOf("sam"), _inbox.FolderOf("eric"), _inbox.FolderOf("lea")));
    }

    [Fact]
    public void MigrationLeavesTheOtherFoldersAlone()
    {
        AddUser("tom", "Tom", "ERIC");
        AddUser("..", "Points");
        AddUser("lien", "Lien");
        Put("", "eric", "à tom.mkv");
        Put("", "lea", "film.mkv");
        Link(Box("lien"), Directory.CreateDirectory(Path.Combine(_folder, "dehors")).FullName);
        _db.Execute("UPDATE users SET inbox_dir='Choisi' WHERE id='lea'");

        Assert.Equal(0, _inbox.Migrate());
        Assert.Equal(["eric", "lea", "lien"], Directory.EnumerateDirectories(Box()).Select(x => Path.GetFileName(x)).Order(StringComparer.Ordinal));
        Assert.Equal((null, "Choisi", null, null), (_inbox.FolderOf("eric"), _inbox.FolderOf("lea"), _inbox.FolderOf(".."), _inbox.FolderOf("lien")));
    }

    [Fact]
    public void AFailedMigrationPutsTheFolderBackAndGoesOn()
    {
        Put("", "eric", "film.mkv");
        Put("", "lea", "film.mkv");
        _db.Execute("CREATE TRIGGER panne BEFORE UPDATE ON users WHEN NEW.inbox_dir='Éric' BEGIN SELECT RAISE(ABORT, 'base en panne'); END");

        Assert.Equal(1, _inbox.Migrate());
        Assert.True(File.Exists(Box("eric", "film.mkv")));
        Assert.True(File.Exists(Box("Léa", "film.mkv")));
        Assert.Equal(0, new InboxStore(_config, new Database(Path.Combine(_folder, "vide.db"))).Migrate());
    }

    // --- Démarrage ---

    [Fact]
    public void AGoodInboxIsCreatedAndLeftEmpty()
    {
        Assert.Null(Checked(Box(), Path.Combine(_folder, "Films")));
        Assert.Empty(Directory.EnumerateFileSystemEntries(Box()));
    }

    [Fact]
    public void AnInboxThatCannotBeWrittenIsReported()
    {
        Put("", "Fichier");

        Assert.StartsWith($"la boîte de réception ({Box("Fichier")}) n'est pas utilisable : ", Checked(Box("Fichier")));
    }

    [Fact]
    public void AnInboxHoldingTheDataIsReported()
    {
        Assert.Contains($"HUB_INBOX ({_config.Data}) est le dossier de données (HUB_DATA) ou en contient", Checked(_config.Data));
        Assert.Contains($"HUB_INBOX ({_folder}) est le dossier de données (HUB_DATA) ou en contient", Checked(_folder));
    }

    /// <summary>« D:\ » ou « / » : le dossier contient tout, la boîte comprise.</summary>
    [Fact]
    public void AnInboxOnADiskThatIsALibraryIsReportedAndNotCreated()
    {
        string box = Path.Combine(_folder, "boite"), disk = Path.GetPathRoot(_folder)!;

        Assert.Contains($"HUB_INBOX ({box}) recoupe la bibliothèque « Mes films » ({disk})", Checked(box, disk));
        Assert.False(Directory.Exists(box));
    }

    /// <summary>Rien n'est créé dans une médiathèque, même atteinte par une chaîne de liens.</summary>
    [Fact]
    public void AnInboxThatMeetsALibraryIsReportedAndNotCreated()
    {
        string films = Directory.CreateDirectory(Path.Combine(_folder, "Films")).FullName, inside = Path.Combine(films, "boite");
        Link(Path.Combine(_folder, "lien1"), films);
        Link(Path.Combine(_folder, "lien2"), Path.Combine(_folder, "lien1"));

        Assert.StartsWith($"HUB_INBOX ({inside}) recoupe la bibliothèque « Mes films » ({films}) : ", Checked(inside, films));
        Assert.StartsWith($"HUB_INBOX ({films}) recoupe la bibliothèque « Mes films » ({films}) : ", Checked(films, films));
        Assert.StartsWith($"HUB_INBOX ({inside}) recoupe", Checked(inside, Path.Combine(_folder, "lien2")));
        Assert.Matches("est le dossier de données.* recoupe la bibliothèque", Checked(_folder, films));
        Assert.Empty(Directory.EnumerateFileSystemEntries(films));
    }

    // --- Outils ---

    private string Box(params string[] parts) => Path.Combine([_config.Inbox, .. parts]);

    private string? Checked(string box, params string[] libraries) => new InboxStore(_config with { Inbox = box, Libraries = [.. libraries.Select(x => new MediaLibrary("films", "Mes films", "movies", x))] }, _db).Check();

    private void Put(string text, params string[] parts)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(Box(parts))!);
        File.WriteAllText(Box(parts), text);
    }

    private void Put(string text, DateTime date, params string[] parts)
    {
        Put(text, parts);
        File.SetLastWriteTimeUtc(Box(parts), date);
    }

    private void AddUser(string id, string name, string? folder = null) => _db.Execute("INSERT INTO users(id, name, pass_hash, created, inbox_dir) VALUES(@1,@2,'',0,@3)", id, name, folder);

    private void Trigger(string action) => _db.Execute($"CREATE TRIGGER concurrent AFTER UPDATE OF inbox_dir ON users BEGIN {action}; END");

    private Task<JsonObject> SendAsync(string uid, string name, string? dir = null, string text = "abc", Action<long>? sent = null)
    {
        byte[] body = Encoding.UTF8.GetBytes(text);

        return _inbox.ReceiveAsync(uid, name, new MemoryStream(body), body.Length, dir, sent ?? (_ => { }), TestContext.Current.CancellationToken);
    }

    private Task<JsonObject> ReceiveAsync(string uid, string name, Stream source, long length, string? dir, InboxStore? inbox = null) => (inbox ?? _inbox).ReceiveAsync(uid, name, source, length, dir, _ => { }, TestContext.Current.CancellationToken);

    private static async Task<string> NameOf(Task<JsonObject> stored) => (await stored)["name"]!.GetValue<string>();

    private static async Task<string> DirOf(Task<JsonObject> stored) => (await stored)["dir"]!.GetValue<string>();

    private static async Task<string> AccountOf(Task<JsonObject> stored) => (await stored)["account"]!.GetValue<string>();

    private static IEnumerable<string> Names(IEnumerable<InboxStore.StoredFile> files) => files.Select(x => string.Join('/', new[] { x.Account, x.Dir, x.Name }.Where(y => y.Length > 0)));

    private static async Task Refuses(int status, string message, Task<JsonObject> sending)
    {
        InboxError error = await Assert.ThrowsAsync<InboxError>(() => sending);
        Assert.Equal((status, message), (error.Status, error.Message));
    }

    private static (int, string) RefusalOf(Action action)
    {
        InboxError error = Assert.Throws<InboxError>(action);

        return (error.Status, error.Message);
    }

    /// <summary>Un lien vers un dossier ; sous Windows une jonction, qui se crée sans droit particulier.</summary>
    private void Link(string link, string target)
    {
        _links.Insert(0, link);          // le dernier créé s'efface en premier : sous Linux, .NET ne supprime pas un lien dont la cible a disparu
        Directory.CreateDirectory(Path.GetDirectoryName(link)!);

        if (!OperatingSystem.IsWindows())
        {
            Directory.CreateSymbolicLink(link, target);
            return;
        }

        using Process made = Process.Start(new ProcessStartInfo("cmd", ["/c", "mklink", "/J", link, target]) { RedirectStandardOutput = true })!;
        made.WaitForExit();
        Assert.Equal(0, made.ExitCode);
    }

    /// <summary>Un corps d'un seul octet, qui attend `gate` puis fait `before` avant de le rendre.</summary>
    private sealed class Source(Action before, Task? gate = null) : MemoryStream([1])
    {
        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            await (gate ?? Task.CompletedTask);
            before();

            return await base.ReadAsync(buffer, cancellationToken);
        }
    }
}
