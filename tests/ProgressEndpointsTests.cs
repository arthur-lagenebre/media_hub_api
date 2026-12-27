using MediaHub.Accounts;
using MediaHub.Data;
using MediaHub.Progress;
using Microsoft.Extensions.DependencyInjection;

namespace MediaHub.Tests;

/// <summary>Vu ou pas vu, avis, « Reprendre » : ce que chaque route écrit pour le compte, et ce qu'elle refuse. Bob ne voit pas la bibliothèque « cachée ».</summary>
public sealed class ProgressEndpointsTests : IAsyncLifetime
{
    private LocalHub _hub = null!;
    private Database _db = null!;
    private Account _alice = null!;
    private Account _bob = null!;

    public async ValueTask InitializeAsync()
    {
        _hub = new LocalHub(x => x.MapProgress(), services =>
        {
            var plain = (HubConfig)services.Single(x => x.ServiceType == typeof(HubConfig)).ImplementationInstance!;
            _db = new Database(plain.DatabasePath);
            services.AddSingleton(plain with { Libraries = [new MediaLibrary("series", "Séries", "shows", ""), new MediaLibrary("cachée", "Cachée", "shows", "")] }).AddSingleton(new ProgressStore(_db));
        });
        await _hub.StartAsync();
        (_alice, _bob) = (_hub.Add("alice", "Alice"), _hub.Add("bob", "Bob"));
        _db.Execute("INSERT INTO rights(user_id, lib, view, play, download) VALUES('bob', 'cachée', 0, 0, 0)");
        _db.Execute("INSERT INTO items(id, lib, type, title, sort) VALUES('s', 'series', 'show', 'x', 'x'), ('c', 'cachée', 'show', 'x', 'x'), ('f', 'series', 'movie', 'x', 'x'), ('a', 'series', 'album', 'x', 'x'), ('g', 'series', 'saga', 'x', 'x')");
        _db.Execute("INSERT INTO entries(id, item_id, lib, rel, kind, season, duration) VALUES('e0', 's', 'series', '0', 'video', NULL, 10), ('e1', 's', 'series', '1', 'video', 1, 20), ('e2', 's', 'series', '2', 'video', 1, 30.5), ('e3', 's', 'series', '3', 'video', 2, 40), ('ec', 'c', 'cachée', 'c', 'video', 1, 50)");
    }

    public ValueTask DisposeAsync() => _hub.DisposeAsync();

    [Fact]
    public async Task AFileIsMarkedSeenOrNot()
    {
        long before = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        _db.Execute("INSERT INTO progress(profile, entry_id, position, duration, done, updated) VALUES('alice', 'e2', 5, 6, 0, 7), ('bob', 'e2', 5, 6, 0, 7)");

        Assert.Equal("""200 {"ok":true}""", await PostAsync("entry/e2/seen", "{}"));
        Assert.Equal(["alice e2 30.5 30.5 1", "bob e2 5.0 6.0 0"], Kept());
        Assert.InRange(_db.Query("SELECT updated FROM progress WHERE profile='alice'", x => x.Long("updated")).Single(), before, before + 60);
        await PostAsync("entry/e2/seen", """{"done": 0}""");
        await PostAsync("entry/e1/seen", """{"done": "oui"}""");
        Assert.Equal(["alice e1 20.0 20.0 1", "bob e2 5.0 6.0 0"], Kept());
    }

    [Theory]
    [InlineData("{}", 4, "e0 e1 e2 e3")]
    [InlineData("""{"season": 1}""", 2, "e1 e2")]
    [InlineData("""{"season": 1.0}""", 2, "e1 e2")]
    [InlineData("""{"season": 3}""", 0, "")]
    [InlineData("""{"season": "1"}""", 0, "")]
    [InlineData("""{"season": null}""", 4, "e0 e1 e2 e3")]
    public async Task ASeasonOrTheWholeItemIsMarked(string body, int count, string expected)
    {
        Assert.Equal($$"""200 {"ok":true,"count":{{count}}}""", await PostAsync("item/s/seen", body));
        Assert.Equal(expected, string.Join(' ', _db.Query("SELECT entry_id FROM progress ORDER BY entry_id", x => x.Text("entry_id"))));

        await PostAsync("item/s/seen", """{"done": false}""");
        Assert.Empty(Kept());
    }

    /// <summary>On retient la date de la dernière lecture de l'élément, par ce compte.</summary>
    [Fact]
    public async Task AnItemLeavesResume()
    {
        _db.Execute("INSERT INTO progress(profile, entry_id, updated) VALUES('alice', 'e1', 7), ('alice', 'e2', 9), ('alice', 'ec', 11), ('bob', 'e3', 12)");

        Assert.Equal("""200 {"ok":true}""", await PostAsync("item/s/dismiss", "{}"));
        await PostAsync("item/f/dismiss", "{}");
        Assert.Equal(["dismiss:alice:f 0", "dismiss:alice:s 9"], _db.Query("SELECT key || ' ' || value AS v FROM kv WHERE key LIKE 'dismiss:%' ORDER BY key", x => x.Text("v")));
    }

    [Fact]
    public async Task AnOpinionIsGivenChangedThenRemoved()
    {
        Assert.Equal("""200 {"id":"s","rating":"up"}""", await PostAsync("item/s/rating", """{"rating": "up"}"""));
        await PostAsync("item/s/rating", """{"rating": "down"}""", _bob);
        await PostAsync("item/s/rating", """{"rating": "mid"}""");
        await PostAsync("item/f/rating", """{"rating": "down"}""");
        Assert.Equal(["alice f down", "alice s mid", "bob s down"], Ratings());

        Assert.Equal("""200 {"id":"s","rating":null}""", await PostAsync("item/s/rating", """{"rating": null}"""));
        await PostAsync("item/f/rating", "{}");
        Assert.Equal(["bob s down"], Ratings());
    }

    [Theory]
    [InlineData("s", """{"rating": "bof"}""", "400 avis inconnu : bof")]
    [InlineData("s", """{"rating": ""}""", "400 avis inconnu : ")]
    [InlineData("s", """{"rating": 5}""", "400 avis inconnu : 5")]
    [InlineData("s", """{"rating": "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaabbb"}""", "400 avis inconnu : aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa")]
    [InlineData("a", """{"rating": "up"}""", "400 cette bibliothèque ne se note pas")]
    [InlineData("g", """{"rating": "up"}""", "400 une saga ne se note pas")]
    [InlineData("c", """{"rating": "up"}""", "404 élément inconnu")]
    [InlineData("inconnu", """{"rating": "up"}""", "404 élément inconnu")]
    public async Task AWrongOpinionIsRefused(string item, string body, string expected)
    {
        Assert.Equal(expected, await PostAsync($"item/{item}/rating", body, _bob));
        Assert.Empty(Ratings());
    }

    [Fact]
    public async Task WhatIsHiddenIsNotChanged()
    {
        foreach (string path in new[] { "entry/ec/seen", "item/c/seen", "item/c/dismiss" })
            Assert.StartsWith("403 ", await PostAsync(path, "{}", _bob));

        Assert.Equal(("404 fichier inconnu", "404 élément inconnu", "404 élément inconnu"), (await PostAsync("entry/x/seen", "{}"), await PostAsync("item/x/seen", "{}"), await PostAsync("item/x/dismiss", "{}")));
        Assert.Empty(Kept());
    }

    private async Task<string> PostAsync(string path, string body, Account? caller = null)
    {
        HttpResponseMessage reply = await _hub.PostAsync($"/api/{path}", body, caller ?? _alice);
        System.Text.Json.Nodes.JsonObject json = await LocalHub.Json(reply);

        return $"{(int)reply.StatusCode} {(json["error"] is { } error ? (string)error! : json.ToJsonString())}";
    }

    private List<string> Kept() => _db.Query("SELECT profile || ' ' || entry_id || ' ' || position || ' ' || duration || ' ' || done AS v FROM progress ORDER BY v", x => x.Text("v"));

    private List<string> Ratings() => _db.Query("SELECT user_id || ' ' || item_id || ' ' || rating AS v FROM ratings ORDER BY v", x => x.Text("v"));
}
