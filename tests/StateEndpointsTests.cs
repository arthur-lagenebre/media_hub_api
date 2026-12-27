using System.Diagnostics;
using System.Net;
using System.Text.Json.Nodes;
using MediaHub.Accounts;
using MediaHub.Catalog;
using MediaHub.Data;
using MediaHub.Jobs;
using MediaHub.Playback;
using MediaHub.Requests;
using MediaHub.Scan;
using Microsoft.Extensions.DependencyInjection;
using Activity = MediaHub.Playback.Activity;

namespace MediaHub.Tests;

/// <summary>L'état du serveur et son activité, sur un vrai serveur : ce que chaque compte en voit, et le jeton de session qui se renouvelle en route.</summary>
public sealed class StateEndpointsTests : IAsyncLifetime
{
    private static readonly string[] AdminOnly = ["requests_pending", "suggestions_new"];

    private readonly ManualResetEventSlim _gate = new();
    private LocalHub _hub = null!;
    private HubConfig _config = null!;
    private Database _db = null!;
    private DerivedCache _cache = null!;
    private JobQueue _jobs = null!;
    private Streams _streams = null!;
    private Activity _activity = null!;

    public async ValueTask InitializeAsync() => await StartAsync(x => x);
    public ValueTask DisposeAsync() => StopAsync();

    // ---- comptes

    /// <summary>Sans compte, le serveur est ouvert : tous les droits sauf envoyer, et personne à reconnaître.</summary>
    [Fact]
    public async Task WithoutAnyAccountTheServerIsOpen()
    {
        JsonObject state = await StateAsync(null);

        Assert.False((bool)state["auth"]!);
        Same($$"""{"id": "{{Account.FirstId}}", "name": "{{_config.Admin}}", "role": "admin", "can_upload": false, "can_request": true, "remote_download": true, "can_discord": true}""", state["user"]);
        Assert.Equal(2, state["libraries"]!.AsArray().Count);
        Assert.False(state.ContainsKey("token"));
        Assert.StartsWith("{\"version\":", await TextAsync("/api/activity", null));
    }

    [Fact]
    public async Task EachAccountSeesItsOwnRights()
    {
        Account chef = _hub.Add("chef", "Chef", "admin"), bob = _hub.Add("bob", "Bob");

        JsonObject state = await StateAsync(chef);
        Assert.True((bool)state["auth"]!);
        Same("""{"id": "chef", "name": "Chef", "role": "admin", "can_upload": true, "can_request": true, "remote_download": true, "can_discord": true}""", state["user"]);
        Assert.True((bool)state["can_request"]!);

        state = await StateAsync(bob);
        Same("""{"id": "bob", "name": "Bob", "role": "user", "can_upload": false, "can_request": false, "remote_download": false, "can_discord": false}""", state["user"]);
        Assert.False((bool)state["can_request"]!);

        foreach (string right in new[] { "can_upload", "can_request", "remote_download", "can_discord" })
        {
            _db.Execute($"UPDATE users SET can_upload=0, can_request=0, remote_download=0, can_discord=0 WHERE id='bob'");
            _db.Execute($"UPDATE users SET {right}=1 WHERE id='bob'");
            JsonObject user = (await StateAsync(bob))["user"]!.AsObject();
            Assert.Equal([right], user.Where(x => $"{x.Value}" == "true").Select(x => x.Key));
        }
    }

    [Fact]
    public async Task AStrangerSeesNothing()
    {
        _hub.Add("bob", "Bob");

        foreach (string path in new[] { "/api/state", "/api/activity" })
            await LocalHub.Refused(HttpStatusCode.Unauthorized, "connexion requise", await _hub.GetAsync(path));
    }

    [Fact]
    public async Task TheSettingsAreThoseOfTheAccount()
    {
        Account bob = _hub.Add("bob", "Bob"), eve = _hub.Add("eve", "Eve");
        var store = new PreferenceStore(_db);
        store.Save("bob", new JsonObject { ["audio_langs"] = new JsonArray("ja") });

        Same(store.Load("bob").ToJsonString(), (await StateAsync(bob))["settings"]);
        Same(store.Load("eve").ToJsonString(), (await StateAsync(eve))["settings"]);
        Assert.NotEqual(store.Load("bob").ToJsonString(), store.Load("eve").ToJsonString());
    }

    // ---- bibliothèques

    [Fact]
    public async Task ALibraryIsDescribedWithWhatItHolds()
    {
        _db.Execute("INSERT INTO items(id, lib, type, title, sort) VALUES('a', 'films', 'movie', 'x', 'x'), ('b', 'films', 'movie', 'x', 'x'), ('c', 'autre', 'movie', 'x', 'x')");
        _db.Execute("INSERT INTO kv(key, value) VALUES('scanned:films', '1700000000.5'), ('library-labels', '{\"films\": \"Cinéma\"}')");
        Directory.Delete(_config.Libraries[1].Path);

        Same("""
        [{"id": "films", "label": "Cinéma", "default_label": "Films", "kind": "movies", "count": 2, "scanned": 1700000000.5, "exists": true, "play": true, "download": true},
         {"id": "series", "label": "Séries", "default_label": "Séries", "kind": "shows", "count": 0, "scanned": null, "exists": false, "play": true, "download": true}]
        """, (await StateAsync(null))["libraries"]);
    }

    /// <summary>Une bibliothèque cachée n'existe pas pour ce compte ; lire et télécharger se disent à part.</summary>
    [Fact]
    public async Task OnlyVisibleLibrariesAreListed()
    {
        Account chef = _hub.Add("chef", "Chef", "admin"), bob = _hub.Add("bob", "Bob");
        Assert.Equal("films+play+download series+play+download", await LibrariesAsync(bob));

        _db.Execute("INSERT INTO rights(user_id, lib, view, play, download) VALUES('bob', 'films', 0, 1, 1), ('bob', 'series', 1, 0, 1)");
        Assert.Equal("series+download", await LibrariesAsync(bob));
        Assert.Equal("films+play+download series+play+download", await LibrariesAsync(chef));

        _db.Execute("UPDATE rights SET play=1, download=0");
        Assert.Equal("series+play", await LibrariesAsync(bob));
    }

    [Fact]
    public async Task FarFromHomeDownloadingNeedsItsOwnRight()
    {
        Account bob = _hub.Add("bob", "Bob");
        Assert.Equal("films+play series+play", await LibrariesAsync(bob, ("X-Forwarded-For", "8.8.8.8")));

        _db.Execute("UPDATE users SET remote_download=1");
        Assert.Equal("films+play+download series+play+download", await LibrariesAsync(bob, ("X-Forwarded-For", "8.8.8.8")));
    }

    // ---- ce que le serveur sait faire

    [Fact]
    public async Task ABareServerOffersNothing()
    {
        JsonObject state = await StateAsync(null);

        Assert.Equal((HubInfo.Version, HubInfo.ApiVersion), ((string)state["version"]!, (int)state["api"]!));
        Assert.Equal("", On(state, "ffmpeg", "ffprobe", "tmdb", "discord", "request_search", "busy"));
    }

    [Theory]
    [InlineData("ffmpeg", "ffmpeg")]
    [InlineData("ffprobe", "ffprobe")]
    [InlineData("tmdb", "tmdb request_search")]
    [InlineData("discord", "discord")]
    public async Task EachToolIsAnnouncedOnItsOwn(string tool, string expected)
    {
        await RestartAsync(x => tool switch
        {
            "ffmpeg" => x with { Ffmpeg = "ffmpeg" },
            "ffprobe" => x with { Ffprobe = "ffprobe" },
            "tmdb" => x with { TmdbKey = "cle" },
            _ => x with { DiscordUrl = "http://127.0.0.1:1", DiscordToken = "jeton" }
        });

        Assert.Equal(expected, On(await StateAsync(null), "ffmpeg", "ffprobe", "tmdb", "discord", "request_search"));
    }

    /// <summary>Piloter le bot et chercher une demande demandent chacun le réglage du serveur et le droit du compte.</summary>
    [Fact]
    public async Task TheBotAndTheSearchAlsoNeedTheRightOfTheAccount()
    {
        await RestartAsync(x => x with { TmdbKey = "cle", DiscordUrl = "http://127.0.0.1:1", DiscordToken = "jeton" });
        Account bob = _hub.Add("bob", "Bob");
        Assert.Equal("tmdb", On(await StateAsync(bob), "tmdb", "discord", "can_request", "request_search"));

        _db.Execute("UPDATE users SET can_discord=1");
        Assert.Equal("tmdb discord", On(await StateAsync(bob), "tmdb", "discord", "can_request", "request_search"));

        _db.Execute("UPDATE users SET can_discord=0, can_request=1");
        Assert.Equal("tmdb can_request request_search", On(await StateAsync(bob), "tmdb", "discord", "can_request", "request_search"));
    }

    [Fact]
    public async Task TheStateSaysWhatIsRunning()
    {
        await RestartAsync(x => x with { MaxStreams = 3 });
        Assert.Equal("False 0/3", Load(await StateAsync(null)));

        Hold("scan");
        using IDisposable? first = _streams.TryEnter();
        IDisposable second = _streams.TryEnter()!;
        Assert.Equal("True 2/3", Load(await StateAsync(null)));
        Assert.Equal("True 2/3", Load(await ActivityAsync()));

        second.Dispose();
        Assert.Equal("True 1/3", Load(await StateAsync(null)));
    }

    // ---- compteurs de l'administrateur

    [Fact]
    public async Task WhatAwaitsTheAdministratorIsCountedForThemOnly()
    {
        Account chef = _hub.Add("chef", "Chef", "admin"), bob = _hub.Add("bob", "Bob");
        Assert.Equal((0, 0), Awaiting(await StateAsync(chef)));

        _db.Execute("INSERT INTO requests(id, kind, tmdb, status, created, updated) VALUES(1, 'movie', 1, 'pending', 0, 0), (2, 'show', 2, 'pending', 0, 0), (3, 'movie', 3, 'declined', 0, 0)");
        _db.Execute("INSERT INTO request_users(request_id, user_id, created) VALUES(1, 'bob', 0), (2, 'bob', 0), (3, 'bob', 0)");
        _db.Execute("INSERT INTO suggestions(user_id, category, text, status, created, updated) VALUES('bob', 'bug', 't', 'new', 0, 0), ('bob', 'bug', 't', 'new', 0, 0), ('bob', 'bug', 't', 'new', 0, 0), ('bob', 'bug', 't', 'done', 0, 0)");

        Assert.Equal((2, 3), Awaiting(await StateAsync(chef)));
        JsonObject seen = await StateAsync(bob);
        Assert.DoesNotContain(AdminOnly, seen.ContainsKey);
    }

    // ---- session renouvelée

    [Fact]
    public async Task ASessionPastHalfItsLifeIsRenewed()
    {
        string old = Token(_hub.Add("bob", "Bob"), SessionTokens.SessionDays / 2);
        string? given = await RenewedAsync(old);

        Assert.NotNull(given);
        Assert.NotEqual(old, given);
        Assert.Equal("bob", _hub.Tokens.Verify(given, _hub.Accounts.Find)?.Id);
        Assert.False(_hub.Tokens.IsDue(given));
    }

    [Fact]
    public async Task ARecentSessionIsKept()
    {
        Account bob = _hub.Add("bob", "Bob");

        foreach (int days in new[] { 0, SessionTokens.SessionDays / 2 - 1 })
            Assert.Null(await RenewedAsync(Token(bob, days)));
    }

    // ---- méthodes

    [Theory]
    [InlineData("/api/state")]
    [InlineData("/api/activity")]
    public async Task AHeadGivesTheHeadersOnly(string path)
    {
        HttpResponseMessage reply = await _hub.SendAsync(HttpMethod.Head, path, null, null, []);

        Assert.Equal((200, "application/json; charset=utf-8", true), ((int)reply.StatusCode, $"{reply.Content.Headers.ContentType}", reply.Headers.CacheControl?.NoStore));
        Assert.True(reply.Content.Headers.ContentLength > 2);
        Assert.Empty(await reply.Content.ReadAsByteArrayAsync(TestContext.Current.CancellationToken));
        Assert.Equal(405, (int)(await _hub.PostAsync(path, "{}")).StatusCode);
    }

    // ---- activité

    [Fact]
    public async Task TheActivityIsForTheAdministratorOnly()
    {
        Account chef = _hub.Add("chef", "Chef", "admin"), bob = _hub.Add("bob", "Bob");

        await LocalHub.Refused(HttpStatusCode.Forbidden, "réservé à l'administrateur", await _hub.GetAsync("/api/activity", bob));
        Assert.Equal(200, (int)(await _hub.GetAsync("/api/activity", chef)).StatusCode);
    }

    [Fact]
    public async Task AnIdleServerReportsNothing()
    {
        JsonObject report = await ActivityAsync();
        long uptime = (long)report["uptime"]!;
        report.Remove("uptime");

        Assert.InRange(uptime, 0, (long)(DateTime.Now - Process.GetCurrentProcess().StartTime).TotalSeconds + 1);
        Same($$"""{"version": "{{HubInfo.Version}}", "busy": false, "blocking": false, "streams": 0, "max_streams": 2, "counts": {"playing": 0, "downloads": 0, "uploads": 0, "remux": 0, "transcodes": 0, "backups": 0}, "transfers": [], "decisions": []}""", report);
    }

    [Fact]
    public async Task TheUptimeIsInSeconds()
    {
        var watch = Stopwatch.StartNew();
        long before = (long)(await ActivityAsync())["uptime"]!;
        await Task.Delay(1100, TestContext.Current.CancellationToken);
        long after = (long)(await ActivityAsync())["uptime"]!;

        Assert.InRange(after - before, 1, (long)watch.Elapsed.TotalSeconds + 1);
    }

    /// <summary>Chaque transfert compte dans son genre ; ni l'adresse du client ni l'identifiant du fichier ne sortent.</summary>
    [Fact]
    public async Task TransfersAndDecisionsAreReported()
    {
        var source = new Activity.TransferSource("bob", "Bob", "203.0.113.9", "internet", "VLC/3.0");
        _activity.Decide(source, "tv", "fichier1", "Un film", new JsonObject { ["height"] = 1080 }, "transcode", ["codec"]);

        foreach ((string reference, string kind) in new[] { ("fichier1", "transcode"), ("fichier2", "direct"), ("fichier3", "remux"), ("fichier4", "download"), ("fichier5", "download"), ("fichier6", "upload"), ("fichier7", "backup") })
            _ = _activity.Open(source, reference, kind, "Un film", "Films");

        string text = await TextAsync("/api/activity", null);
        Assert.DoesNotContain("203.0.113.9", text);
        JsonObject report = JsonNode.Parse(text)!.AsObject();
        Same("""{"playing": 3, "downloads": 2, "uploads": 1, "remux": 1, "transcodes": 1, "backups": 1}""", report["counts"]);

        JsonArray transfers = report["transfers"]!.AsArray();
        Assert.Equal("transcode direct remux download download upload backup", string.Join(' ', transfers.Select(x => x!["kind"])));
        JsonObject first = transfers[0]!.AsObject();
        Assert.True(first.Remove("started") && first.Remove("last"));
        Same("""{"user": "Bob", "title": "Un film", "library": "Films", "kind": "transcode", "origin": "internet", "agent": "VLC 3", "bytes": 0, "connections": 1, "device": "tv"}""", first);

        JsonObject decision = report["decisions"]!.AsArray().Single()!.AsObject();
        Assert.True(decision.Remove("at"));
        Same("""{"user": "Bob", "device": "tv", "agent": "VLC 3", "entry": "fichier1", "title": "Un film", "caps": {"height": 1080}, "mode": "transcode", "why": ["codec"]}""", decision);
    }

    /// <summary>L'analyse des vidéos occupe le serveur mais n'empêche pas de le relancer ; toute autre tâche, si.</summary>
    [Theory]
    [InlineData("\u0001probe", false)]
    [InlineData("scan", true)]
    public async Task OnlyTheAnalysisDoesNotBlock(string key, bool blocking)
    {
        Hold(key);
        JsonObject report = await ActivityAsync();

        Assert.Equal((true, blocking), ((bool)report["busy"]!, (bool)report["blocking"]!));
    }

    // ---- outils

    private async Task StartAsync(Func<HubConfig, HubConfig> settings)
    {
        _hub = new LocalHub(x => x.MapState(), services =>
        {
            var plain = (HubConfig)services.Single(x => x.ServiceType == typeof(HubConfig)).ImplementationInstance!;
            MediaLibrary Library(string id, string label, string kind) => new(id, label, kind, Directory.CreateDirectory(Path.Combine(plain.Data, "srv", label)).FullName);

            _config = settings(plain with { Libraries = [Library("films", "Films", "movies"), Library("series", "Séries", "shows")] });
            _db = new Database(_config.DatabasePath);
            _cache = new DerivedCache(_db);
            var discord = new DiscordBot(_config);
            (_jobs, _streams, _activity) = (new JobQueue(_config, _db, discord, new SagaFile(_config), _cache), new Streams(_config), new Activity(TimeProvider.System));
            services.AddSingleton(_config).AddSingleton(_db).AddSingleton(discord).AddSingleton(_jobs).AddSingleton(_streams).AddSingleton(_activity).AddSingleton(new RequestStore(_config, _db, _cache)).AddSingleton(new TmdbFinder(_config));
        });
        await _hub.StartAsync();
    }

    /// <summary>La file se vide avant que son dossier disparaisse.</summary>
    private async ValueTask StopAsync()
    {
        _gate.Set();
        Assert.True(SpinWait.SpinUntil(() => !_jobs.Busy(), TimeSpan.FromSeconds(20)), "la file ne se vide pas");
        _cache.Dispose();
        await _hub.DisposeAsync();
        _gate.Reset();
    }

    /// <summary>Le même serveur, vide, avec d'autres réglages.</summary>
    private async Task RestartAsync(Func<HubConfig, HubConfig> settings)
    {
        await StopAsync();
        await StartAsync(settings);
    }

    /// <summary>Tient la file occupée jusqu'à la fin de l'essai.</summary>
    private void Hold(string key) => _jobs.Submit("attente", _ => { _gate.Wait(TimeSpan.FromSeconds(20)); return null; }, key);

    /// <summary>Un jeton de session de ce compte, donné il y a tant de jours.</summary>
    private static string Token(Account account, int days) => new SessionTokens("secret", new PastClock(TimeSpan.FromDays(days))).Session(account);

    /// <summary>Ce que l'état rend pour prolonger la session : un cookie ou un jeton.</summary>
    /// <summary>Le jeton que la réponse donne à la place de celui-ci, ou null.</summary>
    private async Task<string?> RenewedAsync(string token)
    {
        HttpResponseMessage reply = await _hub.GetAsync("/api/state", null, ("Authorization", $"Bearer {token}"));
        Assert.Equal((200, false), ((int)reply.StatusCode, reply.Headers.Contains("Set-Cookie")));

        return (string?)(await LocalHub.Json(reply))["token"];
    }

    private async Task<string> TextAsync(string path, Account? caller, params (string Name, string Value)[] headers)
    {
        HttpResponseMessage reply = await _hub.GetAsync(path, caller, headers);
        Assert.Equal(200, (int)reply.StatusCode);

        return await reply.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);
    }

    private async Task<JsonObject> StateAsync(Account? caller, params (string Name, string Value)[] headers) => JsonNode.Parse(await TextAsync("/api/state", caller, headers))!.AsObject();

    private async Task<JsonObject> ActivityAsync() => JsonNode.Parse(await TextAsync("/api/activity", null))!.AsObject();

    /// <summary>Les bibliothèques que voit ce compte, chacune avec ce qu'il peut y faire.</summary>
    private async Task<string> LibrariesAsync(Account caller, params (string Name, string Value)[] headers) => string.Join(' ', (await StateAsync(caller, headers))["libraries"]!.AsArray().Select(x => $"{x!["id"]} {On(x.AsObject(), "play", "download")}".Trim().Replace(' ', '+')));

    /// <summary>Ceux de ces champs qui sont vrais.</summary>
    private static string On(JsonObject state, params string[] names) => string.Join(' ', names.Where(x => (bool)state[x]!));

    private static string Load(JsonObject state) => $"{(bool)state["busy"]!} {state["streams"]}/{state["max_streams"]}";

    private static (long Requests, long Suggestions) Awaiting(JsonObject state) => ((long)state["requests_pending"]!, (long)state["suggestions_new"]!);

    /// <summary>Le même JSON, dans le même ordre.</summary>
    private static void Same(string expected, JsonNode? given) => Assert.Equal(StoredJson.Dump(JsonNode.Parse(expected)), StoredJson.Dump(given));

    private sealed class PastClock(TimeSpan ago) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => DateTimeOffset.UtcNow - ago;
    }
}
