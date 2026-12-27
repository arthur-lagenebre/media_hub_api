using System.Net;
using System.Text.Json.Nodes;
using MediaHub.Accounts;

namespace MediaHub.Tests;

/// <summary>La connexion par HTTP, sur un serveur local avec la vraie route.</summary>
public sealed class SessionEndpointsTests : IAsyncLifetime
{
    private const string Local = "127.0.0.1";

    private readonly LocalHub _hub = new(x => x.MapSession());

    public async ValueTask InitializeAsync() => await _hub.StartAsync();
    public ValueTask DisposeAsync() => _hub.DisposeAsync();

    [Fact]
    public async Task SigningInGivesBothTokensAndTheAccount()
    {
        _hub.Add("eric", "Éric");

        foreach (string body in new[] { """{"user": "Éric", "password": "mot de passe éric"}""", """{"user": null, "password": "mot de passe éric"}""", """{"password": "mot de passe éric"}""" })
        {
            HttpResponseMessage reply = await _hub.PostAsync("/api/token", body);
            JsonObject json = await LocalHub.Json(reply);

            Assert.Equal(HttpStatusCode.OK, reply.StatusCode);
            Assert.False(reply.Headers.Contains("Set-Cookie"));
            Assert.Equal("eric", _hub.Tokens.Verify(json["token"]!.GetValue<string>(), _hub.Accounts.Find)?.Id);
            Assert.Equal("eric", _hub.Tokens.VerifyMedia(json["media_token"]!.GetValue<string>(), _hub.Accounts.Find)?.Id);
            Assert.Equal(("eric", "Éric"), (json["user"]!["id"]!.GetValue<string>(), json["user"]!["name"]!.GetValue<string>()));
        }
    }

    [Theory]
    [InlineData("illisible")]
    [InlineData("""{"user": "Éric", "password": "mauvais"}""")]
    [InlineData("""{"user": "Éric"}""")]
    [InlineData("""{"password": 12}""")]
    [InlineData("""{"user": 12, "password": "mot de passe éric"}""")]
    public async Task ARefusalIsA401AndCountsAsAFailure(string body)
    {
        _hub.Add("eric", "Éric");
        Fail(Local, 3);
        await LocalHub.Refused(HttpStatusCode.Unauthorized, "mot de passe incorrect", await _hub.PostAsync("/api/token", body));

        Assert.Equal(0.8, _hub.Throttle.Delay(Local).TotalSeconds);
    }

    [Fact]
    public async Task ATooLargeBodyAndAnOpenServerAreToldApart()
    {
        JsonObject open = await LocalHub.Json(await _hub.PostAsync("/api/token", "{}"));
        Assert.Equal(("", "", false), (open["token"]!.GetValue<string>(), open["media_token"]!.GetValue<string>(), open.ContainsKey("user")));

        await LocalHub.Refused(HttpStatusCode.RequestEntityTooLarge, "corps trop gros", await _hub.PostAsync("/api/token", new string(' ', 4097)));
    }

    [Fact]
    public async Task SigningInForgetsTheFailuresOfTheAddress()
    {
        _hub.Add("eric", "Éric");
        Fail(Local, 4);
        await _hub.PostAsync("/api/token", """{"password": "mot de passe éric"}""");

        Assert.Equal(0.4, _hub.Throttle.Delay(Local).TotalSeconds);
    }

    [Fact]
    public async Task ABlockedAddressIsRefusedEvenWithTheRightPassword()
    {
        _hub.Add("eric", "Éric");
        Fail("8.8.8.8", 10);
        (string, string) blocked = ("X-Forwarded-For", "8.8.8.8");

        Assert.Equal(HttpStatusCode.TooManyRequests, (await _hub.PostAsync("/api/token", """{"password": "mot de passe éric"}""", null, blocked)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await _hub.PostAsync("/api/token", """{"password": "mot de passe éric"}""")).StatusCode);          // les autres adresses entrent toujours
    }

    private void Fail(string address, int times)
    {
        for (int i = 0; i < times; i++)
            _hub.Throttle.Failed(address);
    }
}
