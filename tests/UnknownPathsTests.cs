using System.Net;
using MediaHub.Accounts;
using MediaHub.Http;

namespace MediaHub.Tests;

/// <summary>Ce que répond un chemin inconnu, anciennes adresses du hub Python comprises.</summary>
public sealed class UnknownPathsTests : IAsyncLifetime
{
    private readonly LocalHub _hub = new(x => x.MapUnknown());

    public async ValueTask InitializeAsync() => await _hub.StartAsync();
    public ValueTask DisposeAsync() => _hub.DisposeAsync();

    [Theory]
    [InlineData("/")]
    [InlineData("/inconnu")]
    [InlineData("/api/inconnu")]
    [InlineData("/login")]
    [InlineData("/api/login")]
    [InlineData("/api/logout")]
    [InlineData("/api/changelog")]
    public async Task AnUnknownPathIsNotFound(string path)
    {
        Account chief = _hub.Add("chef", "Chef", "admin");

        await LocalHub.Refused(HttpStatusCode.NotFound, "introuvable", await _hub.GetAsync(path, chief));
        await LocalHub.Refused(HttpStatusCode.Unauthorized, "connexion requise", await _hub.GetAsync(path));
        await LocalHub.Refused(HttpStatusCode.Unauthorized, "connexion requise", await _hub.PostAsync(path, ""));
    }
}
