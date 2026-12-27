using System.Net;
using System.Text.Json.Nodes;
using MediaHub.Accounts;
using MediaHub.Data;
using MediaHub.Http;
using Microsoft.AspNetCore.Http;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;

namespace MediaHub.Tests;

/// <summary>Qui est reconnu, par quel jeton et avec quels droits, sur une vraie base.</summary>
public sealed class CallerTests : IDisposable
{
    private const string Internet = "8.8.8.8";

    /// <summary>Partagé : en créer un coûte un hachage scrypt.</summary>
    private static readonly PasswordVerifier Verifier = new();

    private readonly string _folder = Directory.CreateTempSubdirectory("media-hub-api-").FullName;
    private readonly Database _db;
    private readonly AccountStore _accounts;
    private readonly SessionTokens _tokens = new("secret", TimeProvider.System);
    private readonly ServiceProvider _services;

    public CallerTests()
    {
        var config = new HubConfig([new MediaLibrary("films", "Films", "movies", ""), new MediaLibrary("series", "Séries", "shows", ""), new MediaLibrary("livres", "Livres", "books", "")], _folder, IPAddress.Loopback, 0, false) { Admin = "patron" };
        _db = new Database(config.DatabasePath);
        _db.Prepare(TextWriter.Null);
        _accounts = new AccountStore(_db, config, Verifier);
        _services = new ServiceCollection().AddSingleton(config).AddSingleton(_accounts).AddSingleton(_tokens).BuildServiceProvider();
    }

    public void Dispose()
    {
        _services.Dispose();
        SqliteConnection.ClearAllPools();
        Directory.Delete(_folder, true);
    }

    [Fact]
    public void WithoutAnyAccountEveryoneIsTheAdministratorButCannotUpload()
    {
        var caller = Caller.Of(Request("/api/home"));

        Assert.Equal((Account.FirstId, "patron", true, true), (caller.Id, caller.Name, caller.IsAdmin, caller.RemoteDownload));
        Assert.Equal((false, true, true), (caller.CanUpload, caller.CanRequest, caller.CanDiscord));
        Assert.Null(caller.Session);
    }

    [Theory]
    [InlineData("admin", "", true, true, true, true)]
    [InlineData("user", "", false, false, false, false)]
    [InlineData("user", "remote_download", true, false, false, false)]
    [InlineData("user", "can_upload", false, true, false, false)]
    [InlineData("user", "can_request", false, false, true, false)]
    [InlineData("user", "can_discord", false, false, false, true)]
    public void GivesTheRightsOfTheAccount(string role, string flag, bool remote, bool upload, bool request, bool discord)
    {
        Account account = Add("alice", role, flag);

        foreach (HttpContext context in new[] { SignedIn("/api/home", _tokens.Session(account)), Request("/img/a", $"?token={_tokens.Media(account)}") })
        {
            var caller = Caller.Of(context);

            Assert.Equal(("alice", "Nom de alice", role == "admin"), (caller.Id, caller.Name, caller.IsAdmin));
            Assert.Equal((remote, upload, request, discord), (caller.RemoteDownload, caller.CanUpload, caller.CanRequest, caller.CanDiscord));
        }
    }

    [Fact]
    public void ReadsTheBearerTokenOnly()
    {
        string bob = _tokens.Session(Add("bob"));
        HttpContext lower = Request("/api/home");
        lower.Request.Headers.Authorization = $"bearer {bob}";
        Assert.Equal(bob, Caller.Of(lower).Session);

        HttpContext basic = Request("/api/home");
        basic.Request.Headers.Authorization = $"Basic {bob}";
        RequiresLogin(basic);

        HttpContext cookie = Request("/api/home");
        cookie.Request.Headers.Cookie = $"hub={bob}";
        RequiresLogin(cookie);
    }

    [Fact]
    public void AVisitorGets401Everywhere()
    {
        Add("alice");

        RequiresLogin(SignedIn("/api/home", "faux"));

        foreach (string? path in new[] { "/api/home", "/", "/media/a/file", null })
            RequiresLogin(Request(path));
    }

    [Fact]
    public void AMediaTokenOnlyOpensTheFileRoutes()
    {
        string token = _tokens.Media(Add("alice"));

        foreach (string path in new[] { "/media/a/file", "/img/a", "/book/a", "/api/subs/a" })
        {
            var caller = Caller.Of(Request(path, $"?token={token}"));

            Assert.Equal("alice", caller.Id);
            Assert.Null(caller.Session);
        }

        RequiresLogin(Request("/api/home", $"?token={token}"));
        RequiresLogin(SignedIn("/api/home", token));
        RequiresLogin(Request("/", $"?token={token}"));
        RequiresLogin(Request("/img/a", "?token=faux"));
    }

    [Theory]
    [InlineData("GET", "/media/film1/file", "", true)]
    [InlineData("HEAD", "/media/film1/file", "", true)]
    [InlineData("POST", "/media/film1/file", "", false)]
    [InlineData("GET", "/media/film2/file", "", false)]
    [InlineData("GET", "/media/film1/hls", "", false)]
    [InlineData("GET", "/img/film1", "", false)]
    [InlineData("GET", "/media/film1/file", "&download", false)]
    [InlineData("GET", "/media/film1/file", "&download=1", false)]
    public void AVlcTokenOnlyReadsItsOwnFile(string method, string path, string more, bool allowed)
    {
        HttpContext context = Request(path, $"?token={_tokens.Vlc(Add("alice"), "film1")}{more}", method: method);

        if (allowed)
            Assert.Equal("alice", Caller.Of(context).Id);
        else
            RequiresLogin(context);
    }

    [Fact]
    public void ALibraryIsOpenUntilItsRightsAreRestricted()
    {
        Account alice = Add("alice");
        _accounts.SetRights("alice", JsonNode.Parse("""{"films": {"view": false}, "series": {"play": false, "download": false}}"""));
        var caller = Caller.Of(SignedIn("/api/home", _tokens.Session(alice)));

        Assert.Equal(["series", "livres"], caller.VisibleLibraries.Select(x => x.Id));
        Assert.Equal(["livres", "series"], caller.Visible!.Order());
        Assert.Equal((false, false, false), (caller.CanView("films"), caller.CanPlay("films"), caller.CanDownload("films")));
        Assert.Equal((true, false, false), (caller.CanView("series"), caller.CanPlay("series"), caller.CanDownload("series")));
        Assert.Equal((true, true, true), (caller.CanView("livres"), caller.CanPlay("livres"), caller.CanDownload("livres")));

        Forbids("accès à cette bibliothèque non autorisé", () => caller.RequireView("films"));
        Forbids("lecture non autorisée", () => caller.RequirePlay("series"));
        Forbids("téléchargement non autorisé", () => caller.RequireDownload("series"));
        caller.RequireView("series");
        caller.RequirePlay("livres");
        caller.RequireDownload("livres");
    }

    [Fact]
    public void AnAdministratorSeesEverything()
    {
        var caller = Caller.Of(SignedIn("/api/home", _tokens.Session(Add("alice", "admin")), Internet));

        Assert.Null(caller.Visible);
        Assert.Equal(["films", "series", "livres"], caller.VisibleLibraries.Select(x => x.Id));
        caller.RequireView("retirée");
        caller.RequirePlay("retirée");
        caller.RequireDownload("retirée");
    }

    [Fact]
    public void DownloadingAwayFromHomeNeedsItsOwnRight()
    {
        string home = _tokens.Session(Add("alice")), anywhere = _tokens.Session(Add("bob", flag: "remote_download"));
        var away = Caller.Of(SignedIn("/api/home", home, Internet));

        Assert.Equal(ClientOrigin.Local, Caller.Of(SignedIn("/api/home", home)).Origin);
        Assert.True(Caller.Of(SignedIn("/api/home", home)).CanDownload("films"));
        Assert.True(Caller.Of(SignedIn("/api/home", anywhere, Internet)).CanDownload("films"));
        Assert.False(away.CanDownload("films"));
        Assert.True(away.CanPlay("films"));
        Forbids("téléchargement non autorisé à distance", () => away.RequireDownload("films"));
    }

    [Fact]
    public async Task AdministrationIsReservedForAdministrators()
    {
        (string admin, string user) = (_tokens.Session(Add("alice", "admin")), _tokens.Session(Add("bob")));

        Assert.Equal("alice", (await AdminCaller.BindAsync(SignedIn("/api/users", admin)))!.Id);
        Assert.Equal("bob", (await Caller.BindAsync(SignedIn("/api/users", user)))!.Id);
        Assert.Equal(403, (await Assert.ThrowsAsync<HttpError>(async () => await AdminCaller.BindAsync(SignedIn("/api/users", user)))).Status);
        Assert.Equal(401, (await Assert.ThrowsAsync<HttpError>(async () => await AdminCaller.BindAsync(Request("/api/users")))).Status);
    }

    private static void RequiresLogin(HttpContext context) => Assert.Equal(401, Assert.Throws<HttpError>(() => Caller.Of(context)).Status);

    private static void Forbids(string message, Action action)
    {
        HttpError error = Assert.Throws<HttpError>(action);

        Assert.Equal((403, message), (error.Status, error.Message));
    }

    /// <summary>Un compte sans aucun droit global, sauf celui de la colonne `flag`.</summary>
    private Account Add(string id, string role = "user", string flag = "")
    {
        _db.Execute("INSERT INTO users(id, name, pass_hash, role, token_version, created, remote_download, can_upload, can_request, can_discord) VALUES(@1,@2,'',@3,1,0,@4,@5,@6,@7)", id, $"Nom de {id}", role, flag == "remote_download" ? 1 : 0, flag == "can_upload" ? 1 : 0, flag == "can_request" ? 1 : 0, flag == "can_discord" ? 1 : 0);

        return _accounts.Find(id)!;
    }

    private DefaultHttpContext SignedIn(string path, string token, string peer = "192.168.0.5")
    {
        DefaultHttpContext context = Request(path, peer: peer);
        context.Request.Headers.Authorization = $"Bearer {token}";

        return context;
    }

    private DefaultHttpContext Request(string? path, string query = "", string peer = "192.168.0.5", string method = "GET")
    {
        var context = new DefaultHttpContext { RequestServices = _services };
        context.Connection.RemoteIpAddress = IPAddress.Parse(peer);
        context.Request.Method = method;
        context.Request.Path = new PathString(path);
        context.Request.QueryString = new QueryString(query);

        return context;
    }
}
