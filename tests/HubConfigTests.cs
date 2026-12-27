using System.Net;

namespace MediaHub.Tests;

/// <summary>Les réglages lus dans un environnement fictif : jamais celui de la machine. Les chemins d'une bibliothèque sont aussi essayés dans LibraryPathTests et MediaFilesTests.</summary>
public sealed class HubConfigTests : IDisposable
{
    private readonly string _folder = Directory.CreateTempSubdirectory("media-hub-api-").FullName;

    public void Dispose() => Directory.Delete(_folder, true);

    // ---- valeurs par défaut et valeurs données

    [Fact]
    public void EverythingHasADefault()
    {
        HubConfig config = Load();

        Assert.Equal((IPAddress.Loopback, 8080, "admin", ""), (config.Bind, config.Port, config.Admin, config.Password));
        Assert.Equal((2, 0.0, 10240L * 1024 * 1024, 2, 20), (config.MaxStreams, config.AutoscanHours, config.InboxKeepFree, config.InboxMaxUploads, config.RequestMax));
        Assert.Equal(("", "", "", "", ""), (config.Ffmpeg, config.Ffprobe, config.DiscordUrl, config.DiscordToken, config.TmdbKey));
        Assert.Equal((false, null, null), (config.HasTmdbKey, config.Repo, config.WebFake));
        Assert.Empty(config.Libraries);
    }

    [Fact]
    public void TheDataFolderHoldsTheBaseAndTheInbox()
    {
        HubConfig config = Load(("HUB_DATA", Path.Combine(_folder, "x", "..", "donnees")));

        Assert.Equal(Path.Combine(_folder, "donnees"), config.Data);
        Assert.Equal(Path.Combine(_folder, "donnees", "hub.db"), config.DatabasePath);
        Assert.Equal(Path.Combine(_folder, "donnees", "inbox"), config.Inbox);
        Assert.Equal(Path.GetFullPath("data"), Load(("HUB_DATA", null)).Data);
    }

    [Fact]
    public void GivenValuesAreUsed()
    {
        HubConfig config = Load(("HUB_BIND", "0.0.0.0"), ("HUB_PORT", "9000"), ("HUB_PASSWORD", " secret "), ("HUB_ADMIN", " chef "), ("HUB_MAX_STREAMS", "5"), ("HUB_AUTOSCAN_HOURS", "1.5"),
                                ("HUB_INBOX", Path.Combine(_folder, "boite")), ("HUB_INBOX_KEEP_FREE", "16"), ("HUB_INBOX_MAX_UPLOADS", "3"), ("HUB_REQUEST_MAX", "1_0"),
                                ("HUB_DISCORD_URL", " http://nas:8095 "), ("HUB_DISCORD_TOKEN", " jeton "), ("TMDB_KEY", "cle"), ("HUB_REPO", _folder));

        Assert.Equal((IPAddress.Any, 9000, "chef", " secret "), (config.Bind, config.Port, config.Admin, config.Password));          // un mot de passe garde ses espaces
        Assert.Equal((5, 1.5, 16L * 1024 * 1024, 3, 10), (config.MaxStreams, config.AutoscanHours, config.InboxKeepFree, config.InboxMaxUploads, config.RequestMax));
        Assert.Equal((Path.Combine(_folder, "boite"), "http://nas:8095", "jeton"), (config.Inbox, config.DiscordUrl, config.DiscordToken));
        Assert.Equal((true, "cle", _folder), (config.HasTmdbKey, config.TmdbKey, config.Repo));
    }

    [Theory]
    [InlineData("localhost", "127.0.0.1")]
    [InlineData(" 192.168.0.5 ", "192.168.0.5")]
    [InlineData("::", "::")]
    [InlineData("", "127.0.0.1")]
    public void TheAddressIsAnIpOrLocalhost(string bind, string expected) => Assert.Equal(IPAddress.Parse(expected), Load(("HUB_BIND", bind)).Bind);

    [Fact]
    public void EmptyValuesCountAsMissing()
    {
        HubConfig config = Load(("HUB_PORT", ""), ("HUB_MAX_STREAMS", " "), ("HUB_ADMIN", "  "), ("HUB_INBOX", " "), ("HUB_REPO", ""), ("HUB_LIBRARIES", ""), ("HUB_FFMPEG", ""), ("HUB_WEB_FAKE", " "), ("TMDB_KEY", ""));

        Assert.Equal((8080, 2, "admin", Path.Combine(_folder, "data", "inbox")), (config.Port, config.MaxStreams, config.Admin, config.Inbox));
        Assert.Equal((null, null, false), (config.Repo, config.WebFake, config.HasTmdbKey));
    }

    [Fact]
    public void ASingleCharacterIsAValue()
    {
        HubConfig config = Load(("HUB_ADMIN", "a"), ("HUB_PORT", "9"), ("HUB_REPO", "r"), ("TMDB_KEY", "k"));

        Assert.Equal(("a", 9, Path.GetFullPath("r"), "k", true), (config.Admin, config.Port, config.Repo, config.TmdbKey, config.HasTmdbKey));
        Assert.Equal("?a=…", config.WithoutKey("?a=k"));
    }

    [Theory]
    [InlineData("0")]
    [InlineData("-4")]
    public void LimitsNeverGoBelowWhatWorks(string value)
    {
        HubConfig config = Load(("HUB_MAX_STREAMS", value), ("HUB_INBOX_KEEP_FREE", value), ("HUB_INBOX_MAX_UPLOADS", value), ("HUB_REQUEST_MAX", value));

        Assert.Equal((1, 0L, 1, 1), (config.MaxStreams, config.InboxKeepFree, config.InboxMaxUploads, config.RequestMax));
    }

    /// <summary>« Sans limite » s'écrit souvent avec un très grand nombre : il doit rester grand.</summary>
    [Theory]
    [InlineData("3000000000", 3000000000L << 20)]
    [InlineData("10000000000000", long.MaxValue >> 20 << 20)]
    [InlineData("99999999999999999999", long.MaxValue >> 20 << 20)]
    public void AHugeLimitStaysHuge(string value, long keepFree)
    {
        HubConfig config = Load(("HUB_MAX_STREAMS", value), ("HUB_INBOX_KEEP_FREE", value), ("HUB_INBOX_MAX_UPLOADS", value), ("HUB_REQUEST_MAX", value));

        Assert.Equal((int.MaxValue, keepFree, int.MaxValue, int.MaxValue), (config.MaxStreams, config.InboxKeepFree, config.InboxMaxUploads, config.RequestMax));
        Assert.Equal(1, Load(("HUB_REQUEST_MAX", "-99999999999999999999")).RequestMax);
    }

    [Theory]
    [InlineData("HUB_AUTOSCAN_HOURS", "souvent", "could not convert string to float: 'souvent'")]
    [InlineData("HUB_AUTOSCAN_HOURS", "", "could not convert string to float: ''")]
    [InlineData("HUB_INBOX_KEEP_FREE", "10 Go", "invalid literal for int() with base 10: '10 Go'")]
    [InlineData("HUB_INBOX_MAX_UPLOADS", "1.5", "invalid literal for int() with base 10: '1.5'")]
    [InlineData("HUB_MAX_STREAMS", "2.5", "invalid literal for int() with base 10: '2.5'")]
    [InlineData("HUB_REQUEST_MAX", "", "invalid literal for int() with base 10: ''")]
    public void ANumberThatIsNotOneStopsTheStart(string name, string value, string message) => Assert.Equal(message, Assert.Throws<InvalidOperationException>(() => Load((name, value))).Message);

    [Theory]
    [InlineData("HUB_PORT", "http")]
    [InlineData("HUB_BIND", "mon-nas")]
    public void AValueThatCannotBeReadStopsTheStart(string name, string value) => Assert.Throws<FormatException>(() => Load((name, value)));

    // ---- bibliothèques

    [Fact]
    public void KnownFoldersBecomeLibraries()
    {
        Folder("srv/livres");
        Folder("srv/TV_Shows");
        Folder("srv/MOVIES");
        Folder("srv/Photos");
        File.WriteAllText(Path.Combine(_folder, "srv", "Musique"), "pas un dossier");

        Assert.Equal([new MediaLibrary("films", "Films", "movies", InSrv("MOVIES")), new MediaLibrary("series", "Séries", "shows", InSrv("TV_Shows")), new MediaLibrary("livres", "Livres", "books", InSrv("livres"))], Load().Libraries);
    }

    [Fact]
    public void TheFirstKnownNameWins()
    {
        Folder("srv/Movies");
        Folder("srv/Films");
        Folder("srv/Music");
        Folder("srv/Séries");

        Assert.Equal([InSrv("Films"), InSrv("Séries"), InSrv("Music")], Load().Libraries.Select(x => x.Path));
    }

    [Theory]
    [InlineData("""[{"id": "docs", "label": "Documentaires", "kind": "movies", "path": "/d"}, {"id": "bd", "kind": "books", "path": "/bd"}]""")]
    [InlineData("""{"libraries": [{"id": "docs", "label": "Documentaires", "kind": "movies", "path": "/d"}, {"id": "bd", "kind": "books", "path": "/bd"}], "autre": 1}""")]
    public void AFileCanDescribeTheLibraries(string text)
    {
        Folder("srv/Films");

        Assert.Equal([new MediaLibrary("docs", "Documentaires", "movies", "/d"), new MediaLibrary("bd", "bd", "books", "/bd")], Declared(text).Libraries);
    }

    [Fact]
    public void AnUnknownKindIsRefused() => Assert.Equal("genre de bibliothèque inconnu : photos (attendu : movies, shows, music, books)", Assert.Throws<InvalidOperationException>(() => Declared("""[{"id": "p", "kind": "photos", "path": "/p"}]""")).Message);

    [Fact]
    public void ALibraryWithoutItsFieldsStopsTheStart()
    {
        Assert.Throws<KeyNotFoundException>(() => Declared("""[{"id": "p", "kind": "music"}]"""));
        Assert.Throws<KeyNotFoundException>(() => Declared("{}"));
        Assert.Throws<FileNotFoundException>(() => Load(("HUB_LIBRARIES", Path.Combine(_folder, "absent.json"))));
    }

    [Fact]
    public void ALibraryIsFoundByItsExactIdentifier()
    {
        HubConfig config = Declared("""[{"id": "bd", "kind": "books", "path": "/bd"}]""");

        Assert.Equal("/bd", config.Library("bd")!.Path);
        Assert.Null(config.Library("BD"));
    }

    // ---- ffmpeg

    [Theory]
    [InlineData("outils", "outils/ffmpeg", "outils/ffprobe")]                                 // le dossier
    [InlineData("outils/ffmpeg", "outils/ffmpeg", "outils/ffprobe")]                          // l'un des deux fichiers
    [InlineData("outils/ffprobe", "outils/ffmpeg", "outils/ffprobe")]
    [InlineData("autres/ffmpeg-7.exe", "autres/ffmpeg-7.exe", "autres/ffprobe.exe")]          // un nom qui commence comme l'outil
    [InlineData("windows", "windows/ffmpeg.exe", "windows/ffprobe.exe")]
    [InlineData("absent", "chemin/ffmpeg", "chemin/ffprobe")]                                 // introuvable : le PATH
    public void FfmpegIsTheGivenOneThenTheOneOfThePath(string given, string ffmpeg, string ffprobe)
    {
        foreach (string name in new[] { "outils/ffmpeg", "outils/ffprobe", "autres/ffmpeg-7.exe", "autres/ffprobe.exe", "windows/ffmpeg.exe", "windows/ffprobe.exe", "chemin/ffmpeg", "chemin/ffprobe", "data/bin/ffmpeg" })
            Touch(name);

        HubConfig config = Load(("HUB_FFMPEG", In(given)), ("PATH", string.Join(Path.PathSeparator, In("vide"), In("chemin"), In("outils"))));

        Assert.Equal((In(ffmpeg), In(ffprobe)), (config.Ffmpeg, config.Ffprobe));
    }

    [Fact]
    public void WithoutThePathTheToolsOfTheDataFolderAreUsed()
    {
        Touch("data/bin/ffmpeg");
        Touch("data/bin/ffprobe.exe");
        HubConfig config = Load(("PATH", In("vide")));

        Assert.Equal((In("data/bin/ffmpeg"), In("data/bin/ffprobe.exe")), (config.Ffmpeg, config.Ffprobe));
    }

    [Fact]
    public void AGivenFileWithoutItsNeighbourLeavesTheOtherToThePath()
    {
        Touch("outils/ffmpeg");
        Touch("chemin/ffprobe");
        HubConfig config = Load(("HUB_FFMPEG", In("outils/ffmpeg")), ("PATH", In("chemin")));

        Assert.Equal((In("outils/ffmpeg"), In("chemin/ffprobe")), (config.Ffmpeg, config.Ffprobe));
    }

    [Fact]
    public void WindowsFindsAProgramByItsExtensions()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), "PATHEXT n'existe que sous Windows");
        Touch("chemin/ffmpeg.exe");
        Touch("chemin/ffprobe.cmd");

        HubConfig byDefault = Load(("PATH", In("chemin"))), told = Load(("PATH", In("chemin")), ("PATHEXT", ".COM;.CMD"));

        Assert.Equal((In("chemin/ffmpeg.exe"), ""), (byDefault.Ffmpeg, byDefault.Ffprobe));
        Assert.Equal(("", In("chemin/ffprobe.cmd")), (told.Ffmpeg, told.Ffprobe));
    }

    // ---- clé TMDB

    [Theory]
    [InlineData("TMDB_KEY=abc", "abc")]
    [InlineData("AUTRE=1\n  TMDB_KEY = \"a=b\"  \nTMDB_KEY=non", "a=b")]
    [InlineData("TMDB_KEY='abc'", "abc")]
    [InlineData("TMDB_KEY=\nTMDB_KEY=abc", "abc")]
    [InlineData("TMDB_KEY=k", "k")]
    [InlineData("TMDB_KEY", "")]
    [InlineData("#TMDB_KEY=abc\ntmdb_key=abc", "")]
    public void TheKeyIsReadInTheRepository(string text, string expected)
    {
        Folder("depot");
        File.WriteAllText(In("depot/.env"), text);
        HubConfig config = Load(("HUB_REPO", In("depot")));

        Assert.Equal((expected, expected.Length > 0), (config.TmdbKey, config.HasTmdbKey));
    }

    [Fact]
    public void TheKeyIsAlsoReadAboveTheRepositoryButTheGivenOneWins()
    {
        Folder("depot");
        File.WriteAllText(In(".env"), "TMDB_KEY=dessus");

        Assert.Equal("dessus", Load(("HUB_REPO", In("depot"))).TmdbKey);
        File.WriteAllText(In("depot/.env"), "TMDB_KEY=");
        Assert.Equal("dessus", Load(("HUB_REPO", In("depot"))).TmdbKey);
        File.WriteAllText(In("depot/.env"), "TMDB_KEY=dedans");
        Assert.Equal("dedans", Load(("HUB_REPO", In("depot"))).TmdbKey);
        Assert.Equal("donnée", Load(("HUB_REPO", In("depot")), ("TMDB_KEY", "donnée")).TmdbKey);
    }

    [Fact]
    public void AKeyFileThatCannotBeReadIsSkipped()
    {
        Folder("depot");
        File.WriteAllText(In("depot/.env"), "TMDB_KEY=dedans");
        File.WriteAllText(In(".env"), "TMDB_KEY=dessus");

        using (new FileStream(In("depot/.env"), FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            Assert.Equal("dessus", Load(("HUB_REPO", In("depot"))).TmdbKey);

        Assert.Equal("", Load(("HUB_REPO", In("absent/depot"))).TmdbKey);
    }

    [Fact]
    public void TheKeyIsHiddenInAText()
    {
        Assert.Equal("https://x/?a=…&b=…", Load(("TMDB_KEY", "k1")).WithoutKey("https://x/?a=k1&b=k1"));
        Assert.Equal("https://x/?a=K1", Load(("TMDB_KEY", "k1")).WithoutKey("https://x/?a=K1"));
        Assert.Equal("texte", Load().WithoutKey("texte"));
    }

    // ---- bancs d'essai

    [Theory]
    [InlineData(" http://127.0.0.1:9000/ ")]
    [InlineData("http://localhost:9000")]
    [InlineData("http://[::1]:9000")]
    public void TheFakeWebServiceIsOnThisMachine(string address) => Assert.Equal(new Uri(address.Trim()), Load(("HUB_WEB_FAKE", address)).WebFake);

    [Theory]
    [InlineData("http://exemple.fr/")]
    [InlineData("https://127.0.0.1/")]
    [InlineData("http://127.0.0.1.exemple.fr/")]
    public void AFakeWebServiceElsewhereIsRefused(string address) => Assert.Equal($"HUB_WEB_FAKE doit être une adresse http:// de la boucle locale (127.0.0.1) : {address}", Assert.Throws<InvalidOperationException>(() => Load(("HUB_WEB_FAKE", address))).Message);

    // ---- outils

    private string In(string path) => Path.Combine([_folder, .. path.Split('/')]);

    private string InSrv(string name) => In("srv/" + name);

    private void Folder(string path) => Directory.CreateDirectory(In(path));

    private void Touch(string path)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(In(path))!);
        File.WriteAllText(In(path), "");
    }

    private HubConfig Declared(string text)
    {
        File.WriteAllText(In("bibliotheques.json"), text);

        return Load(("HUB_LIBRARIES", In("bibliotheques.json")));
    }

    /// <summary>Ces variables, et des dossiers à nous pour HUB_SRV et HUB_DATA ; null retire une variable.</summary>
    private HubConfig Load(params (string Name, string? Value)[] given)
    {
        Dictionary<string, string?> values = new() { ["HUB_SRV"] = In("srv"), ["HUB_DATA"] = In("data") };

        foreach ((string name, string? value) in given)
            values[name] = value;

        return HubConfig.Load(values.GetValueOrDefault);
    }
}
