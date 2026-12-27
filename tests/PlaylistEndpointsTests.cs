using System.Text.Json.Nodes;
using MediaHub.Accounts;
using MediaHub.Data;
using MediaHub.Playlists;
using Microsoft.Extensions.DependencyInjection;

namespace MediaHub.Tests;

/// <summary>Les playlists, vues par leurs routes. Alice voit les deux bibliothèques, Bob seulement la première.</summary>
public sealed class PlaylistEndpointsTests : IAsyncLifetime
{
    private const string NotFound = "404 playlist inconnue";

    private LocalHub _hub = null!;
    private Database _db = null!;
    private Account _alice = null!;
    private Account _bob = null!;

    public async ValueTask InitializeAsync()
    {
        _hub = new LocalHub(x => x.MapPlaylists(), services =>
        {
            var plain = (HubConfig)services.Single(x => x.ServiceType == typeof(HubConfig)).ImplementationInstance!;
            _db = new Database(plain.DatabasePath);
            services.AddSingleton(plain with { Libraries = [new MediaLibrary("musique", "Musique", "music", ""), new MediaLibrary("cachée", "Cachée", "music", "")] }).AddSingleton(new PlaylistStore(_db));
        });
        await _hub.StartAsync();
        (_alice, _bob) = (_hub.Add("alice", "Alice"), _hub.Add("bob", "Bob"));
        _db.Execute("INSERT INTO rights(user_id, lib, view, play, download) VALUES('bob', 'cachée', 0, 0, 0)");

        foreach (int i in Enumerable.Range(1, 5))
        {
            _db.Execute("INSERT INTO items(id, lib, type, title, sort) VALUES(@1, 'musique', 'album', @2, @2)", $"i{i}", $"Album {i}");
            Track($"p{i}", $"i{i}", i);
        }

        Track("p1b", "i1", 6);
        _db.Execute("INSERT INTO items(id, lib, type, title, sort) VALUES('c', 'cachée', 'album', 'Caché', 'c')");
        Track("c1", "c", 1, "cachée");
        _db.Execute("INSERT INTO entries(id, item_id, lib, rel, kind) VALUES('film', 'i1', 'musique', 'film', 'video')");
    }

    public ValueTask DisposeAsync() => _hub.DisposeAsync();

    [Fact]
    public async Task APlaylistIsCreatedWithItsTracks()
    {
        long before = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        HttpResponseMessage reply = await _hub.PostAsync("/api/playlists", """{"name": "  Ma   liste ", "entries": ["p2", 5, "film", "inconnu", "p1", "p2"]}""", _alice);
        JsonObject made = await LocalHub.Json(reply);

        Assert.Equal((201, "Ma liste", 3, 16.5, 0), ((int)reply.StatusCode, (string)made["name"]!, (int)made["count"]!, (double)made["duration"]!, (int)made["missing"]!));
        Assert.Matches(@"\A[0-9a-f]{16}\z", (string)made["id"]!);
        Assert.InRange((long)made["updated"]!, before, before + 60);
        Same("""["i2", "i1"]""", made["covers"]);
        Same("""["/img/item/i2", "/img/item/i1"]""", made["cover_urls"]);
        Same("""{"id": "p2", "title": "Titre p2", "artist": "Éric", "album": "Album 2", "item": "i2", "duration": 5.5, "number": 2, "cover": "/img/item/i2", "file": "/media/p2/file"}""", made["tracks"]![0]);
    }

    [Fact]
    public async Task ThePlaylistsOfACallerAreListed()
    {
        await MakeAsync(_alice, "b", "p1", "p2", "p3", "p4", "p5", "p1b");
        await MakeAsync(_alice, "A");
        await MakeAsync(_bob, "autre", "p1");
        JsonArray mine = (await LocalHub.Json(await _hub.GetAsync("/api/playlists", _alice)))["playlists"]!.AsArray();

        Assert.Equal(["A 0", "b 6"], mine.Select(x => $"{x!["name"]} {x["count"]}"));
        Same("""["i1", "i2", "i3", "i4"]""", mine[1]!["covers"]);
        Assert.False(mine[1]!.AsObject().ContainsKey("tracks") || mine[1]!.AsObject().ContainsKey("missing"));
    }

    /// <summary>Taper deux fois le même nom ne fait pas de doublon.</summary>
    [Fact]
    public async Task ANameTakenGivesTheSamePlaylist()
    {
        string id = await MakeAsync(_alice, "Straße", "p1");

        Assert.Equal(id, await MakeAsync(_alice, "STRASSE", "p2"));
        Assert.Equal("p1 p2", await TracksAsync(id));
        Assert.NotEqual(id, await MakeAsync(_bob, "Straße"));
    }

    [Theory]
    [InlineData("{}", "400 donne un nom à la playlist")]
    [InlineData("""{"name": " \t"}""", "400 donne un nom à la playlist")]
    [InlineData("""{"name": "Une", "entries": ["inconnu"]}""", "400 aucune piste valide à ajouter")]
    [InlineData("""{"name": "Une", "entries": [5]}""", "400 aucune piste valide à ajouter")]
    public async Task ARefusedCreationLeavesNothing(string body, string expected)
    {
        Assert.Equal(expected, await SaidAsync("/api/playlists", body, _alice));
        Assert.Equal(0, _db.Query("SELECT COUNT(*) AS n FROM playlists", x => x.Long("n")).Single());
    }

    /// <summary>Un nom qui n'est pas un texte s'écrit comme la base l'écrirait ; zéro, faux et les listes vides comptent pour rien.</summary>
    [Theory]
    [InlineData("5", "5")]
    [InlineData("5.0", "5.0")]
    [InlineData("1e3", "1000.0")]
    [InlineData("true", "True")]
    [InlineData("0", null)]
    [InlineData("false", null)]
    [InlineData("null", null)]
    [InlineData("[]", null)]
    public async Task ANameMayBeANumber(string name, string? expected)
    {
        string body = $$"""{"name": {{name}} }""";
        string id = await MakeAsync(_alice, "x");
        HttpResponseMessage made = await _hub.PostAsync("/api/playlists", body, _alice);
        HttpResponseMessage renamed = await _hub.PostAsync($"/api/playlist/{id}/rename", body, _alice);

        if (expected is null)
        {
            await LocalHub.Refused(System.Net.HttpStatusCode.BadRequest, "donne un nom à la playlist", made);
            await LocalHub.Refused(System.Net.HttpStatusCode.BadRequest, "donne un nom à la playlist", renamed);
        }
        else
        {
            Assert.Equal((expected, expected), ((string?)(await LocalHub.Json(made))["name"], (string?)(await LocalHub.Json(renamed))["name"]));
        }
    }

    [Fact]
    public async Task ALongNameIsCut()
    {
        string emojis = string.Concat(Enumerable.Repeat("\U0001F600", 80));

        Assert.Equal(emojis, (string)(await LocalHub.Json(await _hub.PostAsync("/api/playlists", new JsonObject { ["name"] = emojis + "a", ["entries"] = "x" }.ToJsonString(), _alice)))["name"]!);
    }

    /// <summary>Une piste disparue ou cachée garde sa place ; les positions sont celles de la liste affichée.</summary>
    [Fact]
    public async Task PositionsIgnoreMissingTracks()
    {
        string id = await MakeAsync(_alice, "x", "p1", "p2", "p3", "p4");
        _db.Execute("DELETE FROM entries WHERE id='p2'");
        Assert.Equal(("p1 p3 p4", 1), (await TracksAsync(id), (int)(await DetailAsync(id))["missing"]!));

        await ChangeAsync(id, "remove", """{"index": 1}""");
        Assert.Equal(["p1", "p2", "p4"], Stored(id));
        await ChangeAsync(id, "move", """{"from": 1, "to": 0}""");
        Assert.Equal(["p4", "p1", "p2"], Stored(id));
        await ChangeAsync(id, "add", """{"entries": ["p5", "p1"]}""");
        await ChangeAsync(id, "move", """{"from": 0, "to": 3}""");
        Assert.Equal(["p1", "p5", "p1", "p4", "p2"], Stored(id));

        Track("p2", "i2", 2);
        Assert.Equal("p1 p5 p1 p4 p2", await TracksAsync(id));
    }

    [Fact]
    public async Task HiddenTracksAreNotShown()
    {
        string id = await MakeAsync(_alice, "x", "c1", "p1");
        _db.Execute("UPDATE playlists SET profile='bob'");

        JsonObject seen = await LocalHub.Json(await _hub.GetAsync($"/api/playlist/{id}", _bob));
        Assert.Equal((1, 1, "p1"), ((int)seen["count"]!, (int)seen["missing"]!, (string)seen["tracks"]![0]!["id"]!));
        Assert.Equal("400 aucune piste valide à ajouter", await SaidAsync($"/api/playlist/{id}/add", """{"entries": ["c1"]}""", _bob));
        Assert.Equal("400 position invalide", await SaidAsync($"/api/playlist/{id}/remove", """{"index": 1}""", _bob));
    }

    [Theory]
    [InlineData("remove", """{"index": 2}""", "400 position invalide")]
    [InlineData("remove", """{"index": -1}""", "400 position invalide")]
    [InlineData("remove", """{"index": "0"}""", "400 position invalide")]
    [InlineData("remove", "{}", "400 position invalide")]
    [InlineData("move", """{"from": 0, "to": 2}""", "400 position invalide")]
    [InlineData("move", """{"from": 2, "to": 0}""", "400 position invalide")]
    [InlineData("move", """{"from": 0}""", "400 position invalide")]
    [InlineData("add", "{}", "400 aucune piste valide à ajouter")]
    [InlineData("rename", """{"name": ""}""", "400 donne un nom à la playlist")]
    public async Task AWrongChangeIsRefused(string action, string body, string expected)
    {
        string id = await MakeAsync(_alice, "x", "p1", "p2");

        Assert.Equal(expected, await SaidAsync($"/api/playlist/{id}/{action}", body, _alice));
        Assert.Equal(["p1", "p2"], Stored(id));
    }

    [Fact]
    public async Task APlaylistIsRenamedThenDeleted()
    {
        string id = await MakeAsync(_alice, "x", "p1");
        _db.Execute("UPDATE playlists SET updated=0");
        JsonObject renamed = await LocalHub.Json(await _hub.PostAsync($"/api/playlist/{id}/rename", """{"name": " Autre "}""", _alice));
        Assert.Equal(("Autre", true, 1), ((string)renamed["name"]!, (long)renamed["updated"]! > 0, (int)renamed["count"]!));

        Assert.Equal("200 ", await SaidAsync($"/api/playlist/{id}/delete", "{}", _alice));
        Assert.Equal((0, 0), (_db.Query("SELECT COUNT(*) AS n FROM playlists", x => x.Long("n")).Single(), _db.Query("SELECT COUNT(*) AS n FROM playlist_tracks", x => x.Long("n")).Single()));
        Assert.Equal(NotFound, await SaidAsync($"/api/playlist/{id}/delete", "{}", _alice));
    }

    [Fact]
    public async Task APlaylistBelongsToItsAccount()
    {
        string id = await MakeAsync(_alice, "x", "p1");
        await LocalHub.Refused(System.Net.HttpStatusCode.NotFound, "playlist inconnue", await _hub.GetAsync($"/api/playlist/{id}", _bob));

        foreach (string action in new[] { "add", "remove", "move", "rename", "delete" })
            Assert.Equal(NotFound, await SaidAsync($"/api/playlist/{id}/{action}", """{"entries": ["p1"], "index": 0, "from": 0, "to": 0, "name": "x"}""", _bob));

        Assert.Equal(["p1"], Stored(id));
    }

    [Fact]
    public async Task APlaylistHoldsFiveThousandTracks()
    {
        string id = await MakeAsync(_alice, "x");
        string entries = string.Join(',', Enumerable.Repeat("\"p1\"", 5000));

        Assert.Equal("200 ", await SaidAsync($"/api/playlist/{id}/add", $$"""{"entries": [{{entries}}]}""", _alice));
        Assert.Equal("400 une playlist ne peut pas dépasser 5000 pistes", await SaidAsync($"/api/playlist/{id}/add", """{"entries": ["p2"]}""", _alice));
        Assert.Equal(5000, Stored(id).Length);
    }

    // ---- outils

    private void Track(string id, string item, int number, string library = "musique") => _db.Execute("INSERT INTO entries(id, item_id, lib, rel, kind, title, number, duration, meta) VALUES(@1, @2, @3, @1, 'audio', @4, @5, 5.5, '{\"info\": {\"artist\": \"Éric\"}}')", id, item, library, $"Titre {id}", number);

    private async Task<string> MakeAsync(Account caller, string name, params string[] tracks)
    {
        HttpResponseMessage reply = await _hub.PostAsync("/api/playlists", new JsonObject { ["name"] = name, ["entries"] = new JsonArray([.. tracks.Select(x => (JsonNode)x)]) }.ToJsonString(), caller);
        Assert.Equal(201, (int)reply.StatusCode);

        return (string)(await LocalHub.Json(reply))["id"]!;
    }

    private async Task ChangeAsync(string id, string action, string body) => Assert.Equal("200 ", await SaidAsync($"/api/playlist/{id}/{action}", body, _alice));

    private async Task<JsonObject> DetailAsync(string id) => await LocalHub.Json(await _hub.GetAsync($"/api/playlist/{id}", _alice));

    private async Task<string> TracksAsync(string id) => string.Join(' ', (await DetailAsync(id))["tracks"]!.AsArray().Select(x => $"{x!["id"]}"));

    private string[] Stored(string id) => [.. _db.Query("SELECT entry_id FROM playlist_tracks WHERE playlist_id=@1 ORDER BY pos", x => x.Text("entry_id"), id)];

    /// <summary>Le statut, et le motif d'un refus.</summary>
    private async Task<string> SaidAsync(string path, string body, Account caller)
    {
        HttpResponseMessage reply = await _hub.PostAsync(path, body, caller);

        return $"{(int)reply.StatusCode} {(await LocalHub.Json(reply))["error"]}";
    }

    private static void Same(string expected, JsonNode? given) => Assert.Equal(JsonNode.Parse(expected)!.ToJsonString(), given!.ToJsonString());
}
