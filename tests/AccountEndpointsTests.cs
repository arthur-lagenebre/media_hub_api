using System.Net;
using System.Text.Json.Nodes;
using MediaHub.Accounts;

namespace MediaHub.Tests;

/// <summary>La gestion des comptes et de son propre compte par HTTP, sur un serveur local.</summary>
public sealed class AccountEndpointsTests : IAsyncLifetime
{
    private const string NewPassword = "un autre mot de passe";

    private readonly LocalHub _hub = new(x =>
    {
        x.MapAccounts();
        x.MapProfile();
    });

    public async ValueTask InitializeAsync() => await _hub.StartAsync();
    public ValueTask DisposeAsync() => _hub.DisposeAsync();

    [Fact]
    public async Task ListsTheAccountsAndAnAdministratorHasEveryRight()
    {
        Account chef = _hub.Add("chef", "Chef", "admin");
        _hub.Add("eric", "Éric");
        JsonArray users = (await LocalHub.Json(await _hub.GetAsync("/api/users", chef)))["users"]!.AsArray();

        Same("""{"id": "chef", "name": "Chef", "role": "admin", "can_upload": true, "can_request": true, "remote_download": true, "can_discord": true, "created": 0, "rights": {"films": {"view": true, "play": true, "download": true}}}""", users[0]);
        Same("""{"id": "eric", "name": "Éric", "role": "user", "can_upload": false, "can_request": false, "remote_download": false, "can_discord": false, "created": 0, "rights": {"films": {"view": true, "play": true, "download": true}}}""", users[1]);
        Assert.Equal(2, users.Count);
    }

    [Fact]
    public async Task AnAdministratorCreatesAndChangesAnAccount()
    {
        Account chef = _hub.Add("chef", "Chef", "admin");
        HttpResponseMessage reply = await _hub.PostAsync("/api/users", $$"""{"name": "Éric", "password": "{{LocalHub.Password}}"}""", chef);
        JsonObject created = await LocalHub.Json(reply);
        string user = $"/api/user/{created["id"]}";

        Assert.Equal((HttpStatusCode.Created, "user"), (reply.StatusCode, created["role"]!.GetValue<string>()));
        await LocalHub.Refused(HttpStatusCode.BadRequest, "rôle inconnu (admin ou user)", await _hub.PostAsync("/api/users", $$"""{"name": "Léa", "password": "{{LocalHub.Password}}", "role": null}""", chef));

        Assert.Equal("Rico", (await LocalHub.Json(await _hub.PostAsync($"{user}/rename", """{"name": "Rico"}""", chef)))["name"]!.GetValue<string>());
        Assert.True((await LocalHub.Json(await _hub.PostAsync($"{user}/upload", """{"upload": true}""", chef)))["can_upload"]!.GetValue<bool>());
        Same("""{"films": {"view": true, "play": true, "download": false}}""", (await LocalHub.Json(await _hub.PostAsync($"{user}/rights", """{"rights": {"films": {"download": false}}}""", chef)))["rights"]);
    }

    [Theory]
    [InlineData("/api/users")]
    [InlineData("/api/user/lea/rights")]
    [InlineData("/api/user/lea/upload")]
    [InlineData("/api/user/lea/rename")]
    [InlineData("/api/user/lea/password")]
    [InlineData("/api/user/lea/delete")]
    public async Task ManagingAccountsIsReservedForAnAdministratorAndNeedsAccounts(string path)
    {
        await RefusedAsOpen(await _hub.PostAsync(path, "{}"));

        Account eric = _hub.Add("eric", "Éric");
        Account lea = _hub.Add("lea", "Léa");

        await LocalHub.Refused(HttpStatusCode.Forbidden, "réservé à l'administrateur", await _hub.PostAsync(path, $$"""{"name": "Volé", "password": "{{NewPassword}}"}""", eric));
        await LocalHub.Refused(HttpStatusCode.Unauthorized, "connexion requise", await _hub.PostAsync(path, "{}"));
        Assert.Equal(lea, _hub.Accounts.Find("lea"));
    }

    [Fact]
    public async Task AnAdministratorMayDeleteOnesOwnAccount()
    {
        Account chef = _hub.Add("chef", "Chef", "admin");
        _hub.Add("adjoint", "Adjoint", "admin");
        _hub.Add("eric", "Éric");

        HttpResponseMessage other = await _hub.PostAsync("/api/user/eric/delete", "{}", chef);
        HttpResponseMessage own = await _hub.PostAsync("/api/user/chef/delete", "{}", chef);

        Assert.Equal((HttpStatusCode.OK, HttpStatusCode.OK), (other.StatusCode, own.StatusCode));
        Assert.False(own.Headers.Contains("Set-Cookie"));
        Assert.Equal(["adjoint"], _hub.Accounts.All().Select(x => x.Id));
    }

    [Fact]
    public async Task AnAdministratorResetsAnotherPasswordWithoutKnowingIt()
    {
        Account chef = _hub.Add("chef", "Chef", "admin");
        _hub.Add("eric", "Éric");
        HttpResponseMessage reply = await _hub.PostAsync("/api/user/eric/password", $$"""{"password": "{{NewPassword}}"}""", chef);

        Same("""{"ok": true}""", await LocalHub.Json(reply));
        Assert.False(reply.Headers.Contains("Set-Cookie"));
        Assert.Equal("eric", (await _hub.Accounts.AuthenticateAsync("Éric", NewPassword)).Id);
    }

    [Fact]
    public async Task AnAdministratorGivesTheCurrentPasswordToChangeTheirOwn()
    {
        Account chef = _hub.Add("chef", "Chef", "admin");

        await LocalHub.Refused(HttpStatusCode.BadRequest, "mot de passe actuel incorrect", await _hub.PostAsync("/api/user/chef/password", $$"""{"password": "{{NewPassword}}"}""", chef));
        Assert.Equal(chef, _hub.Accounts.Find("chef"));

        await StaysSignedIn(chef, await _hub.PostAsync("/api/user/chef/password", $$"""{"password": "{{NewPassword}}", "current": "{{LocalHub.Password}}"}""", chef));
        Assert.Equal("chef", (await _hub.Accounts.AuthenticateAsync("Chef", NewPassword)).Id);
    }

    [Theory]
    [InlineData("/api/me/password")]
    [InlineData("/api/me/signout-others")]
    [InlineData("/api/me/name")]
    public async Task ChangingOnesAccountNeedsTheCurrentPassword(string path)
    {
        await RefusedAsOpen(await _hub.PostAsync(path, "{}"));

        Account eric = _hub.Add("eric", "Éric");

        foreach (string current in new[] { "", "\"current\": \"mauvais\", " })
            await LocalHub.Refused(HttpStatusCode.BadRequest, "mot de passe actuel incorrect", await _hub.PostAsync(path, $$"""{{{current}}"new": "{{NewPassword}}", "name": "Rico"}""", eric));

        Assert.Equal(eric, _hub.Accounts.Find("eric"));
    }

    [Fact]
    public async Task EveryoneChangesTheirPasswordNameAndSessions()
    {
        Account eric = _hub.Add("eric", "Éric");
        await StaysSignedIn(eric, await _hub.PostAsync("/api/me/password", $$"""{"current": "{{LocalHub.Password}}", "new": "{{NewPassword}}"}""", eric));

        eric = _hub.Accounts.Find("eric")!;
        await StaysSignedIn(eric, await _hub.PostAsync("/api/me/signout-others", $$"""{"current": "{{NewPassword}}"}""", eric));

        eric = _hub.Accounts.Find("eric")!;
        JsonObject renamed = await LocalHub.Json(await _hub.PostAsync("/api/me/name", $$"""{"current": "{{NewPassword}}", "name": "Rico"}""", eric));
        Assert.Equal("Rico", renamed["name"]!.GetValue<string>());
        Assert.False(renamed.ContainsKey("rights"));
    }

    [Fact]
    public async Task SettingsFollowTheAccount()
    {
        Account eric = _hub.Add("eric", "Éric"), lea = _hub.Add("lea", "Léa");
        await _hub.PostAsync("/api/me/settings", """{"music_view": "artists"}""", eric);

        Assert.Equal("artists", (await LocalHub.Json(await _hub.GetAsync("/api/me/settings", eric)))["settings"]!["music_view"]!.GetValue<string>());
        Assert.Equal("albums", (await LocalHub.Json(await _hub.GetAsync("/api/me/settings", lea)))["settings"]!["music_view"]!.GetValue<string>());
    }

    /// <summary>L'ancien jeton ne vaut plus ; le nouveau est dans la réponse, jamais en cookie.</summary>
    private async Task StaysSignedIn(Account before, HttpResponseMessage reply)
    {
        JsonObject json = await LocalHub.Json(reply);
        string token = json["token"]!.GetValue<string>();

        Assert.Equal((HttpStatusCode.OK, true), (reply.StatusCode, json["ok"]!.GetValue<bool>()));
        Assert.False(reply.Headers.Contains("Set-Cookie"));
        Assert.Equal(before.Id, _hub.Tokens.Verify(token, _hub.Accounts.Find)?.Id);
        Assert.Null(_hub.Tokens.Verify(_hub.Tokens.Session(before), _hub.Accounts.Find));
    }

    private static async Task RefusedAsOpen(HttpResponseMessage reply)
    {
        Assert.Equal(HttpStatusCode.BadRequest, reply.StatusCode);
        Assert.StartsWith("le serveur est ouvert, sans compte", (await LocalHub.Json(reply))["error"]!.GetValue<string>());
    }

    private static void Same(string expected, JsonNode? actual) => Assert.True(JsonNode.DeepEquals(JsonNode.Parse(expected), actual), $"attendu {expected}, reçu {actual?.ToJsonString()}");
}
