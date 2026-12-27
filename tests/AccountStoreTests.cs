using System.Net;
using System.Text.Json.Nodes;
using MediaHub.Accounts;
using MediaHub.Data;
using MediaHub.Http;
using Microsoft.Data.Sqlite;

namespace MediaHub.Tests;

/// <summary>Les règles des comptes et de leurs droits, sur une vraie base.</summary>
public sealed class AccountStoreTests : IDisposable
{
    private const string Password = "mot de passe éric";

    /// <summary>Partagés : un hachage scrypt coûte cher.</summary>
    private static readonly PasswordVerifier Verifier = new();
    private static readonly string Hash = Passwords.Hash(Password);

    private readonly string _folder = Directory.CreateTempSubdirectory("media-hub-api-").FullName;
    private readonly HubConfig _config;
    private readonly Database _db;
    private readonly AccountStore _accounts;

    public AccountStoreTests()
    {
        _config = new HubConfig([new MediaLibrary("films", "Films", "movies", ""), new MediaLibrary("series", "Séries", "shows", "")], _folder, IPAddress.Loopback, 0, false);
        _db = new Database(_config.DatabasePath);
        _db.Prepare(TextWriter.Null);
        _accounts = Store(_config);
    }

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        Directory.Delete(_folder, true);
    }

    [Fact]
    public void TheFirstAccountIsAlwaysTheDefaultAdministrator()
    {
        Refuses(400, _accounts.RequireAny);

        Account first = _accounts.Create("  Éric   B ", Password, "user");
        Account second = _accounts.Create("Léa", Password, "user");
        Account third = _accounts.Create("Zoé", Password, "admin");

        Assert.Equal((Account.FirstId, "Éric B", "admin"), (first.Id, first.Name, first.Role));
        Assert.Equal(("user", "admin"), (second.Role, third.Role));
        Assert.Equal(3, new[] { first.Id, second.Id, third.Id }.Distinct().Count());
        Assert.Equal(first, _accounts.Find(Account.FirstId));
        _accounts.RequireAny();
    }

    [Fact]
    public void CreationRefusesABadRoleOrPassword()
    {
        Refuses(400, () => _accounts.Create("Éric", Password, "chef"));
        Refuses(400, () => _accounts.Create("Éric", Password, null));
        Refuses(400, () => _accounts.Create("Éric", "trop court", "user"));
        Assert.False(_accounts.Any());
    }

    [Theory]
    [InlineData("E")]
    [InlineData("Éric 😀 (salon)")]
    [InlineData("1234567890123456789012345678901234567890")]
    public void AcceptsAPrintableNameOf1To40Characters(string name)
    {
        Add("eric", "Éric");

        Assert.Equal(name, _accounts.Rename("eric", name).Name);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("  ")]
    [InlineData("12345678901234567890123456789012345678901")]
    [InlineData("a\u0001")]
    [InlineData("a\u200d")]
    [InlineData("a\ue000")]
    [InlineData("a\u0378")]
    public void RefusesAnEmptyTooLongOrUnprintableName(string? name)
    {
        Add("eric", "Éric");

        Refuses(400, () => _accounts.Rename("eric", name));
        Assert.Equal("Éric", _accounts.Find("eric")!.Name);
    }

    [Fact]
    public void ANameIsTakenWhateverItsCase()
    {
        Add("eric", "Éric");
        Add("lea", "Léa");

        Refuses(409, () => _accounts.Rename("lea", "ÉRIC"));
        Refuses(409, () => _accounts.Create("éric", Password, "user"));
        Assert.Equal("ÉRIC", _accounts.Rename("eric", "ÉRIC").Name);          // son propre nom reste libre pour lui
    }

    [Theory]
    [InlineData("", 0)]
    [InlineData("court", 1)]
    public void StartupCreatesTheAdministratorOnlyWithAPassword(string password, int expected)
    {
        AccountStore accounts = Store(_config with { Password = password, Admin = "patron" });
        accounts.Seed();
        accounts.Seed();

        Assert.Equal(expected, accounts.All().Count(x => x is { Id: Account.FirstId, Name: "patron", IsAdmin: true }));
        Assert.Equal(expected, accounts.All().Count);
    }

    [Fact]
    public void StartupLeavesExistingAccountsAloneAndRefusesABadName()
    {
        Assert.Throws<InvalidOperationException>(() => Store(_config with { Password = "court", Admin = "" }).Seed());
        Add("eric", "Éric");
        Store(_config with { Password = "court", Admin = "patron" }).Seed();

        Assert.Equal(["eric"], _accounts.All().Select(x => x.Id));
    }

    [Fact]
    public async Task SigningInGivesTheSameRefusalForAnUnknownNameAndABadPassword()
    {
        Add("eric", "Éric");
        Assert.Equal("eric", (await _accounts.AuthenticateAsync(null, Password)).Id);          // un seul compte : le nom est facultatif

        Add("lea", "Léa", hash: "");
        Assert.Equal("eric", (await _accounts.AuthenticateAsync(" ÉRIC ", Password)).Id);

        Assert.Equal("nom d'utilisateur requis", (await Unauthorized("", Password)).Message);
        Assert.Equal("mot de passe incorrect", (await Unauthorized("Éric", "mauvais")).Message);
        Assert.Equal("mot de passe incorrect", (await Unauthorized("Inconnu", Password)).Message);
    }

    [Fact]
    public async Task ANewPasswordReplacesTheOldOneAndRevokesTheSessions()
    {
        Add("eric", "Éric");
        Add("lea", "Léa");

        Assert.Equal(2, _accounts.SetPassword("eric", "un autre mot de passe").TokenVersion);
        Assert.Equal("eric", (await _accounts.AuthenticateAsync("Éric", "un autre mot de passe")).Id);
        await Unauthorized("Éric", Password);
        Assert.Equal(3, _accounts.RevokeSessions("eric").TokenVersion);
        Assert.Equal(1, _accounts.Find("lea")!.TokenVersion);
    }

    [Fact]
    public void AnUnknownAccountIs404()
    {
        Refuses(404, () => _accounts.Rename("personne", "Éric"));
        Refuses(404, () => _accounts.SetPassword("personne", Password));
        Refuses(404, () => _accounts.RevokeSessions("personne"));
        Refuses(404, () => _accounts.SetFlag("personne", "upload", true));
        Refuses(404, () => _accounts.SetRights("personne", new JsonObject()));
        Refuses(404, () => _accounts.Delete("personne"));
    }

    [Theory]
    [InlineData("upload", "envoyer")]
    [InlineData("request", "demander")]
    [InlineData("remote_download", "télécharger")]
    [InlineData("discord", "utiliser le bot Discord")]
    public void AFlagIsSetForAUserAndRefusedForAnAdministrator(string flag, string action)
    {
        Add("chef", "Chef", "admin");
        Add("eric", "Éric");

        foreach (bool allowed in new[] { true, false, true })
        {
            Account account = _accounts.SetFlag("eric", flag, allowed);

            Assert.Equal(allowed, flag switch { "upload" => account.CanUpload, "request" => account.CanRequest, "remote_download" => account.RemoteDownload, _ => account.CanDiscord });
        }

        Assert.Equal($"« {flag} » vaut vrai ou faux", Refuses(400, () => _accounts.SetFlag("eric", flag, 1)));
        Assert.Equal($"un administrateur peut toujours {action}", Refuses(400, () => _accounts.SetFlag("chef", flag, false)));
    }

    [Theory]
    [InlineData("""{"view": false}""", false, false, false)]
    [InlineData("""{"play": false}""", true, false, true)]
    [InlineData("""{"download": false}""", true, true, false)]
    [InlineData("""{"play": false, "download": false}""", true, false, false)]
    public void ARightLeftOutDoesNotChange(string change, bool view, bool play, bool download)
    {
        Add("eric", "Éric");
        Add("lea", "Léa");
        _accounts.SetRights("eric", new JsonObject { ["films"] = JsonNode.Parse(change) });

        Assert.Equal(new LibraryRights(view, play, download), _accounts.Granted("eric")["films"]);
        IReadOnlyDictionary<string, LibraryRights> listed = _accounts.Listing(_accounts.Find("eric")!).Rights;
        Assert.Equal((new LibraryRights(view, play, download), LibraryRights.All), (listed["films"], listed["series"]));
        Assert.Empty(_accounts.Granted("lea"));

        _accounts.SetRights("eric", JsonNode.Parse("""{"films": {"view": true, "play": true, "download": true}}"""));
        Assert.Empty(_accounts.Granted("eric"));
    }

    [Theory]
    [InlineData("null")]
    [InlineData("[]")]
    [InlineData("{}")]
    [InlineData("""{"films": {"view": false}, "inconnue": {"view": false}}""")]
    [InlineData("""{"films": {"view": false}, "series": null}""")]
    [InlineData("""{"films": {"view": false}, "series": {}}""")]
    [InlineData("""{"films": {"view": false}, "series": {"view": 0}}""")]
    [InlineData("""{"films": {"view": false}, "series": {"autre": true}}""")]
    public void BadRightsChangeNothingAtAll(string changes)
    {
        Add("eric", "Éric");

        Refuses(400, () => _accounts.SetRights("eric", JsonNode.Parse(changes)));
        Assert.Empty(_accounts.Granted("eric"));
    }

    [Fact]
    public void AnAdministratorKeepsEveryRight()
    {
        Account chef = Add("chef", "Chef", "admin");
        _db.Execute("INSERT INTO rights(user_id, lib, view) VALUES('chef', 'films', 0)");          // restreint quand il était simple utilisateur

        Refuses(400, () => _accounts.SetRights("chef", JsonNode.Parse("""{"films": {"view": false}}""")));
        Assert.All(_accounts.Listing(chef).Rights.Values, x => Assert.Equal(LibraryRights.All, x));
    }

    [Fact]
    public void TheLastAdministratorCannotBeDeleted()
    {
        Add("chef", "Chef", "admin");
        Add("eric", "Éric");
        _accounts.Delete("eric");
        Refuses(400, () => _accounts.Delete("chef"));

        Add("adjoint", "Adjoint", "admin");
        _accounts.Delete("chef");
        Assert.Equal(["adjoint"], _accounts.All().Select(x => x.Id));
    }

    [Fact]
    public void DeletingAnAccountTakesOnlyWhatIsItsOwn()
    {
        foreach (string id in new[] { "eric", "eric2" })
        {
            Add(id, id);
            _db.Execute("INSERT INTO progress(profile, entry_id, updated) VALUES(@1, 'e', 0)", id);
            _db.Execute("INSERT INTO rights(user_id, lib, view) VALUES(@1, 'films', 0)", id);
            _db.Execute("INSERT INTO ratings(user_id, item_id, rating, updated) VALUES(@1, 'i', 'up', 0)", id);
            _db.Execute("INSERT INTO suggestions(user_id, category, text, created, updated) VALUES(@1, 'bug', 't', 0, 0)", id);
            _db.Execute("INSERT INTO playlists(id, profile, name, created, updated) VALUES('p-' || @1, @1, 'n', 0, 0)", id);
            _db.Execute("INSERT INTO playlist_tracks(playlist_id, pos, entry_id) VALUES('p-' || @1, 0, 'e')", id);
            _db.Execute("INSERT INTO kv(key, value) VALUES('prefs:' || @1, '{}'), ('dismiss:' || @1 || ':x', '1')", id);
        }

        _db.Execute("INSERT INTO requests(id, kind, tmdb, created, updated) VALUES(1, 'movie', 1, 0, 0), (2, 'movie', 2, 0, 0)");
        _db.Execute("INSERT INTO request_users(request_id, user_id, created) VALUES(1, 'eric', 0), (2, 'eric', 0), (2, 'eric2', 0)");

        _accounts.Delete("eric");

        Assert.Equal(["eric2"], Texts("SELECT id AS v FROM users"));
        Assert.Equal(["eric2"], Texts("SELECT profile AS v FROM progress"));
        Assert.Equal(["eric2"], Texts("SELECT user_id AS v FROM rights"));
        Assert.Equal(["eric2"], Texts("SELECT user_id AS v FROM ratings"));
        Assert.Equal(["eric2"], Texts("SELECT user_id AS v FROM suggestions"));
        Assert.Equal(["eric2"], Texts("SELECT profile AS v FROM playlists"));
        Assert.Equal(["p-eric2"], Texts("SELECT playlist_id AS v FROM playlist_tracks"));
        Assert.Equal(["eric2"], Texts("SELECT user_id AS v FROM request_users"));
        Assert.Equal(["2"], Texts("SELECT CAST(id AS TEXT) AS v FROM requests"));          // demandée aussi par l'autre compte
        Assert.Equal(["dismiss:eric2:x", "prefs:eric2"], Texts("SELECT key AS v FROM kv WHERE key LIKE 'prefs:%' OR key LIKE 'dismiss:%' ORDER BY key"));
    }

    private static string Refuses(int status, Action action)
    {
        HttpError error = Assert.Throws<HttpError>(action);
        Assert.Equal(status, error.Status);

        return error.Message;
    }

    private async Task<HttpError> Unauthorized(string? name, string password)
    {
        HttpError error = await Assert.ThrowsAsync<HttpError>(() => _accounts.AuthenticateAsync(name, password));
        Assert.Equal(401, error.Status);

        return error;
    }

    private AccountStore Store(HubConfig config) => new(_db, config, Verifier);

    private List<string> Texts(string sql) => _db.Query(sql, x => x.Text("v"));

    private Account Add(string id, string name, string role = "user", string? hash = null)
    {
        _db.Execute("INSERT INTO users(id, name, pass_hash, role, created) VALUES(@1,@2,@3,@4,0)", id, name, hash ?? Hash, role);

        return _accounts.Find(id)!;
    }
}
