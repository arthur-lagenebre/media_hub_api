using System.Collections.Concurrent;
using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using MediaHub.Accounts;
using MediaHub.Data;
using MediaHub.Http;
using MediaHub.Jobs;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace MediaHub.Tests;

/// <summary>Les classes dont le code testé a un délai réel (5 s pour le bot) : lancées seules, après les autres, sinon une machine chargée le fait expirer.</summary>
[CollectionDefinition(DisableParallelization = true)]
public sealed class TimedCollection;

/// <summary>Le relais vers le bot Discord, avec un faux bot sur la boucle locale : ce que le serveur lui envoie, ce qu'il rend au navigateur, et qui peut s'en servir.</summary>
[Collection<TimedCollection>]
public sealed class DiscordBotTests : IAsyncLifetime
{
    private const string Token = "jeton-du-bot";
    private const string Unreachable = "le bot Discord ne répond pas";
    private const string Forbidden = "tu n'as pas le droit d'utiliser le bot Discord";

    private static readonly string[] Routes = ["GET status", "POST play/entry/t1", "POST play/item/al", "POST skip", "POST stop", "POST pause", "POST resume"];

    private readonly ConcurrentQueue<string> _seen = new();
    private readonly ConcurrentDictionary<string, (int Status, byte[] Body)> _answers = new();
    private readonly List<string> _log = [];
    private WebApplication _bot = null!;
    private HubConfig _config = null!;
    private Database _db = null!;
    private LocalHub _hub = null!;
    private Account _chef = null!;
    private Account _bob = null!;

    public async ValueTask InitializeAsync()
    {
        WebApplicationBuilder builder = WebApplication.CreateBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.ConfigureKestrel(x => x.Listen(IPAddress.Loopback, 0));
        _bot = builder.Build();
        _bot.Run(AnswerAsync);
        await _bot.StartAsync(TestContext.Current.CancellationToken);
        _hub = new LocalHub(DiscordBot.Map, Configure);
        await _hub.StartAsync();
        _chef = _hub.Add("chef", "Chef", "admin");
        _bob = _hub.Add("bob", "Bob");
        _db.Execute("INSERT INTO items(id, lib, type, title, sort, meta) VALUES('al', 'musique', 'album', 'x', 'x', '{\"folder\": \"Björk/1995 - Post\"}'), ('vide', 'musique', 'album', 'x', 'x', '{\"folder\": \"\"}'), ('sans', 'musique', 'album', 'x', 'x', '{}'), ('nombre', 'musique', 'album', 'x', 'x', '{\"folder\": 5}'), ('mv', 'films', 'movie', 'x', 'x', '{\"folder\": \"Heat\"}'), ('ailleurs', 'films', 'album', 'x', 'x', '{\"folder\": \"Heat\"}'), ('perdu', 'partie', 'album', 'x', 'x', '{\"folder\": \"Heat\"}')");
        _db.Execute("INSERT INTO entries(id, item_id, lib, rel, kind) VALUES('t1', 'al', 'musique', 'Björk/1995 - Post/01 - Army of Me.flac', 'audio'), ('v1', 'mv', 'films', 'Heat.mkv', 'video'), ('a1', 'mv', 'films', 'Heat.mp3', 'audio')");
    }

    public async ValueTask DisposeAsync()
    {
        await _hub.DisposeAsync();
        await _bot.DisposeAsync();
    }

    // ---- lecture

    [Fact]
    public async Task ATrackIsSentByItsPathWithTheToken()
    {
        Answer("/api/play", 200, """{"queued": 1}""");

        Assert.Equal("""200 {"queued":1}""", await AskAsync("POST play/entry/t1", _chef));
        Assert.Equal($$"""POST /api/play Bearer {{Token}} application/json {"path": "Bj\u00f6rk/1995 - Post/01 - Army of Me.flac", "voiceChannelId": null}""", _seen.Single());
    }

    [Fact]
    public async Task AnAlbumIsSentByItsFolder()
    {
        Answer("/api/play", 200, """{"queued": 12}""");

        Assert.Equal("""200 {"queued":12}""", await AskAsync("POST play/item/al", _chef));
        Assert.Contains("""{"path": "Bj\u00f6rk/1995 - Post", """, _seen.Single());
    }

    /// <summary>Un chemin vide serait toute la bibliothèque.</summary>
    [Theory]
    [InlineData("entry/v1", 400, "seuls un morceau ou un album se jouent sur Discord")]
    [InlineData("entry/a1", 400, "seuls un morceau ou un album se jouent sur Discord")]
    [InlineData("item/mv", 400, "seuls un morceau ou un album se jouent sur Discord")]
    [InlineData("item/ailleurs", 400, "seuls un morceau ou un album se jouent sur Discord")]
    [InlineData("item/perdu", 400, "seuls un morceau ou un album se jouent sur Discord")]
    [InlineData("item/vide", 400, "seuls un morceau ou un album se jouent sur Discord")]
    [InlineData("item/sans", 400, "seuls un morceau ou un album se jouent sur Discord")]
    [InlineData("item/nombre", 400, "seuls un morceau ou un album se jouent sur Discord")]
    [InlineData("entry/al", 404, "fichier inconnu")]
    [InlineData("item/t1", 404, "élément inconnu")]
    public async Task OnlyAKnownTrackOrAlbumOfMusicIsPlayed(string what, int status, string message)
    {
        Assert.Equal($"{status} {message}", await AskAsync($"POST play/{what}", _chef));
        Assert.Empty(_seen);
    }

    // ---- télécommande

    [Fact]
    public async Task TheCommandsAreRelayed()
    {
        Answer("/api/skip", 200, """{"skipped": true}""");
        Answer("/api/stop", 204, "");
        Answer("/api/pause", 200, """{"ok": false}""");
        Answer("/api/resume", 200, " \r\n\t");

        Assert.Equal(["""200 {"skipped":true}""", "200 {}", """200 {"ok":false}""", "200 {}"], [await AskAsync("POST skip", _chef), await AskAsync("POST stop", _chef), await AskAsync("POST pause", _chef), await AskAsync("POST resume", _chef)]);
        Assert.Equal(["/api/skip", "/api/stop", "/api/pause", "/api/resume"], _seen.Select(x => x.Split(' ')[1]));
        Assert.StartsWith("404 ", await AskAsync("POST reload", _chef));
    }

    /// <summary>L'identifiant du salon dépasse ce qu'un nombre JavaScript garde ; le chemin complet, dans le conteneur du bot, ne sort pas.</summary>
    [Fact]
    public async Task TheStatusHidesTheFullPathAndGivesTheChannelAsText()
    {
        Answer("/api/status", 200, """{"current": {"id": 1, "fullPath": "/music/a.flac", "title": "A"}, "paused": false, "queue": [{"id": 2, "fullPath": "/music/b.flac"}, null, 5], "voiceChannelId": 123456789012345678901}""");

        Assert.Equal("""200 {"current":{"id":1,"title":"A"},"paused":false,"queue":[{"id":2},null,5],"voiceChannelId":"123456789012345678901"}""", await AskAsync("GET status", _chef));
        Assert.Equal($"GET /api/status Bearer {Token}  ", _seen.Single());
    }

    [Theory]
    [InlineData("""{"current":null,"queue":[],"voiceChannelId":null}""")]
    [InlineData("""{"current":"x","queue":null}""")]
    [InlineData("""{"queue":"abc"}""")]
    [InlineData("""{"queue":{"fullPath":1}}""")]
    [InlineData("""{"queue":5}""")]
    [InlineData("{}")]
    public async Task AStatusOfAnotherShapeIsRelayedAsIs(string status)
    {
        Answer("/api/status", 200, status);
        Assert.Equal($"200 {status}", await AskAsync("GET status", _chef));
    }

    // ---- pannes et refus du bot

    [Theory]
    [InlineData(404, """{"error": "chemin inconnu du bot"}""", 404, "chemin inconnu du bot")]
    [InlineData(409, """{"error": "aucun salon vocal"}""", 409, "aucun salon vocal")]
    [InlineData(409, """{"error": 5}""", 409, "5")]
    [InlineData(409, """{"error": ""}""", 409, "le bot Discord a refusé la demande (409)")]
    [InlineData(409, "", 409, "le bot Discord a refusé la demande (409)")]
    [InlineData(404, "<html>", 404, "le bot Discord a refusé la demande (404)")]
    [InlineData(404, "[1]", 404, "le bot Discord a refusé la demande (404)")]
    [InlineData(401, """{"error": "unauthorized"}""", 502, "le bot Discord a refusé la demande (401)")]
    [InlineData(400, """{"error": "x"}""", 502, "le bot Discord a refusé la demande (400)")]
    [InlineData(500, "", 502, "le bot Discord a refusé la demande (500)")]
    [InlineData(200, "<html>", 502, Unreachable)]
    public async Task ARefusalOfTheBotIsTold(int status, string body, int expected, string message)
    {
        Answer("/api/play", status, body);
        Assert.Equal($"{expected} {message}", await AskAsync("POST play/entry/t1", _chef));
    }

    [Theory]
    [InlineData("http://127.0.0.1:1")]
    [InlineData("pas une adresse")]
    [InlineData("nas:8095")]
    [InlineData("localhost:8095")]
    [InlineData("ftp://127.0.0.1:1")]
    [InlineData("127.0.0.1:8095")]
    [InlineData("http://")]
    [InlineData("/api")]
    public void ABotThatCannotBeReachedDoesNotAnswer(string url)
    {
        HttpError error = Assert.Throws<HttpError>(() => new DiscordBot(_config with { DiscordUrl = url }).Call("GET", "/api/status"));
        Assert.Equal((502, Unreachable), (error.Status, error.Message));
    }

    [Fact]
    public void ATokenThatCannotBeSentIsNotAnswered()
    {
        HttpError error = Assert.Throws<HttpError>(() => new DiscordBot(_config with { DiscordToken = "jeton-😀" }).Call("GET", "/api/status"));
        Assert.Equal((502, Unreachable), (error.Status, error.Message));
    }

    /// <summary>« http:// » oublié dans HUB_DISCORD_URL : le scan de la musique réussit quand même.</summary>
    [Fact]
    public void AnAddressWithoutItsSchemeDoesNotFailTheScan()
    {
        new DiscordBot(_config with { DiscordUrl = "nas:8095" }).ReloadAfterScan(_config.Libraries, _log.Add);
        Assert.Equal($"Bot Discord : bibliothèque pas relue ({Unreachable}).", _log.Single());
    }

    /// <summary>Une clé répétée garde sa dernière valeur ; une moitié d'emoji, ou un octet qui n'est pas de l'UTF-8 (ici « ÿ » en latin-1), devient « � ».</summary>
    [Theory]
    [InlineData(200, """{"queue": [{"fullPath": "/a"}], "queue": [{"fullPath": "/b", "id": 1}]}""", """200 {"queue":[{"id":1}]}""")]
    [InlineData(200, """{"current": {"title": "a\ud800"}, "voiceChannelId": "\ud800"}""", """200 {"current":{"title":"a�"},"voiceChannelId":"�"}""")]
    [InlineData(200, """{"current": {"title": "ÿ"}}""", """200 {"current":{"title":"�"}}""")]
    [InlineData(409, """{"error": "a", "error": "b"}""", "409 b")]
    [InlineData(409, """{"error": "a\ud800"}""", "409 a�")]
    [InlineData(409, """{"error": "ÿ"}""", "409 �")]
    public async Task AStrangeTextIsReadAnyway(int status, string body, string expected)
    {
        _answers["/api/status"] = (status, Encoding.Latin1.GetBytes(body));
        Assert.Equal(expected, (await AskAsync("GET status", _chef)).Replace("\\uFFFD", "�"));
    }

    [Theory]
    [InlineData("", Token)]
    [InlineData("http://127.0.0.1:1", "")]
    public void WithoutAnAddressOrATokenTheBotIsOff(string url, string token)
    {
        var bot = new DiscordBot(_config with { DiscordUrl = url, DiscordToken = token });
        bot.ReloadAfterScan(_config.Libraries, _log.Add);
        HttpError error = Assert.Throws<HttpError>(() => bot.Call("GET", "/api/status"));

        Assert.Equal((false, 503, "le bot Discord n'est pas configuré sur ce serveur"), (bot.Enabled, error.Status, error.Message));
        Assert.Empty(_log);
        Assert.True(new DiscordBot(_config).Enabled);
    }

    // ---- droits

    [Fact]
    public async Task WithoutASessionNothingIsRelayed()
    {
        foreach (string route in Routes)
            Assert.StartsWith("401 ", await AskAsync(route, null));

        Assert.Empty(_seen);
    }

    [Fact]
    public async Task WithoutTheDiscordRightNothingIsRelayed()
    {
        foreach (string route in Routes)
            Assert.Equal($"403 {Forbidden}", await AskAsync(route, _bob));

        Assert.Empty(_seen);
    }

    /// <summary>La file du bot mêle les choix de tous : il faut pouvoir écouter une bibliothèque de musique, pas de films.</summary>
    [Fact]
    public async Task WithoutListeningToMusicNothingIsRelayed()
    {
        _db.Execute("UPDATE users SET can_discord=1");
        _db.Execute("INSERT INTO rights(user_id, lib, view, play, download) VALUES('bob', 'musique', 1, 0, 1)");

        foreach (string route in Routes)
            Assert.Equal("403 lecture non autorisée", await AskAsync(route, _bob));

        Assert.Empty(_seen);
    }

    [Fact]
    public async Task AnAccountWithTheRightUsesEverything()
    {
        _db.Execute("UPDATE users SET can_discord=1");

        foreach (string name in new[] { "status", "play", "skip", "stop", "pause", "resume" })
            Answer($"/api/{name}", 200, "{}");

        foreach (string route in Routes)
            Assert.Equal("200 {}", await AskAsync(route, _bob));

        Assert.Equal(Routes.Length, _seen.Count);
    }

    // ---- après un scan

    [Theory]
    [InlineData(200, """{"tracks": 42}""", "Bot Discord : 42 morceau(x) relu(s).")]
    [InlineData(200, """{"tracks": null}""", "Bot Discord : None morceau(x) relu(s).")]
    [InlineData(204, "", "Bot Discord : ? morceau(x) relu(s).")]
    [InlineData(500, "", "Bot Discord : bibliothèque pas relue (le bot Discord a refusé la demande (500)).")]
    public void AMusicScanAsksTheBotToReload(int status, string body, string said)
    {
        Answer("/api/reload", status, body);
        new DiscordBot(_config).ReloadAfterScan(_config.Libraries, _log.Add);

        Assert.Equal(said, _log.Single());
        Assert.StartsWith("POST /api/reload ", _seen.Single());
    }

    [Fact]
    public void AScanWithoutMusicDoesNotCallTheBot()
    {
        new DiscordBot(_config).ReloadAfterScan([_config.Libraries[0]], _log.Add);
        Assert.Equal((0, 0), (_seen.Count, _log.Count));
    }

    [Theory]
    [InlineData("null", "NoneType")]
    [InlineData("[1]", "list")]
    [InlineData("\"x\"", "str")]
    [InlineData("true", "bool")]
    [InlineData("5", "int")]
    [InlineData("5.5", "float")]
    public void AnAnswerThatIsNotAnObjectIsAnError(string body, string type)
    {
        Answer("/api/reload", 200, body);
        Answer("/api/status", 200, body);
        var bot = new DiscordBot(_config);
        string message = $"'{type}' object has no attribute 'get'";

        Assert.Equal(message, Assert.Throws<InvalidOperationException>(() => bot.ReloadAfterScan(_config.Libraries, _log.Add)).Message);
        HttpError error = Assert.Throws<HttpError>(bot.Status);
        Assert.Equal((500, message), (error.Status, error.Message));
    }

    // ---- outils

    /// <summary>Le serveur d'essai, avec une bibliothèque de musique en plus et l'adresse du faux bot, qui se termine par « / » comme on l'écrit souvent.</summary>
    private void Configure(IServiceCollection services)
    {
        var plain = (HubConfig)services.Single(x => x.ServiceType == typeof(HubConfig)).ImplementationInstance!;
        _config = plain with { Libraries = [.. plain.Libraries, new MediaLibrary("musique", "Musique", "music", "")], DiscordUrl = $"{_bot.Urls.Single()}/", DiscordToken = Token };
        _db = new Database(_config.DatabasePath);
        services.AddSingleton(_config).AddSingleton(_db).AddSingleton<DiscordBot>();
    }

    private void Answer(string path, int status, string body) => _answers[path] = (status, Encoding.UTF8.GetBytes(body));

    private async Task AnswerAsync(HttpContext context)
    {
        using var reader = new StreamReader(context.Request.Body);
        _seen.Enqueue($"{context.Request.Method} {context.Request.Path} {context.Request.Headers.Authorization} {context.Request.ContentType} {await reader.ReadToEndAsync()}");
        (int status, byte[] body) = _answers.GetValueOrDefault(context.Request.Path, (404, []));
        context.Response.StatusCode = status;

        if (body.Length > 0)
            await context.Response.Body.WriteAsync(body);
    }

    /// <summary>« statut corps », ou « statut message » pour un refus.</summary>
    private async Task<string> AskAsync(string route, Account? caller)
    {
        string[] parts = route.Split(' ');
        HttpResponseMessage reply = await _hub.SendAsync(new HttpMethod(parts[0]), $"/api/discord/{parts[1]}", null, caller, []);
        string body = await reply.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);

        return $"{(int)reply.StatusCode} {(reply.IsSuccessStatusCode || body.Length == 0 ? body : JsonNode.Parse(body)!["error"]!.GetValue<string>())}";
    }
}
