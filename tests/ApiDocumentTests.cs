using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Net.Sockets;
using System.Text.Json.Nodes;

namespace MediaHub.Tests;

/// <summary>Le serveur entier, lancé comme un vrai processus sur un HUB_DATA neuf, et son document OpenAPI.</summary>
public sealed class RunningHub : IAsyncLifetime
{
    private const string Password = "mot de passe essai";

    private readonly string _folder = Directory.CreateTempSubdirectory("media-hub-doc-").FullName;
    private Process? _process;

    public HttpClient Client { get; } = new(new SocketsHttpHandler { AllowAutoRedirect = false, UseCookies = false });
    public JsonObject Document { get; private set; } = [];

    public async ValueTask InitializeAsync()
    {
        int port = FreePort();
        var start = new ProcessStartInfo("dotnet") { WorkingDirectory = _folder, RedirectStandardOutput = true, RedirectStandardError = true };
        start.ArgumentList.Add(Path.Combine(AppContext.BaseDirectory, "media-hub-api.dll"));

        foreach (string name in start.Environment.Keys.Where(x => x.StartsWith("HUB_", StringComparison.OrdinalIgnoreCase) || x == "TMDB_KEY").ToList())
            start.Environment.Remove(name);

        start.Environment["HUB_DATA"] = Path.Combine(_folder, "data");
        start.Environment["HUB_SRV"] = Path.Combine(_folder, "srv");
        start.Environment["HUB_PORT"] = port.ToString();
        start.Environment["HUB_PASSWORD"] = Password;
        _process = Process.Start(start)!;
        _process.BeginOutputReadLine();
        _process.BeginErrorReadLine();
        Client.BaseAddress = new Uri($"http://127.0.0.1:{port}");
        await WaitAsync();

        using HttpResponseMessage reply = await Client.PostAsync("/api/token", new StringContent($$"""{"user": "admin", "password": "{{Password}}"}"""));
        string token = JsonNode.Parse(await reply.Content.ReadAsStringAsync())!["token"]!.GetValue<string>();
        using var request = new HttpRequestMessage(HttpMethod.Get, "/api/openapi.json");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        using HttpResponseMessage document = await Client.SendAsync(request);
        Document = (await document.EnsureSuccessStatusCode().Content.ReadFromJsonAsync<JsonObject>())!;
    }

    public async ValueTask DisposeAsync()
    {
        Client.Dispose();

        if (_process is not null)
        {
            _process.Kill(true);
            await _process.WaitForExitAsync();
            _process.Dispose();
        }

        await DeleteAsync();
    }

    /// <summary>Windows peut garder un instant les fichiers d'un processus qu'on vient d'arrêter.</summary>
    private async Task DeleteAsync()
    {
        for (int i = 0; ; i++)
        {
            try
            {
                Directory.Delete(_folder, true);

                return;
            }
            catch (Exception e) when (i < 50 && e is IOException or UnauthorizedAccessException)
            {
                await Task.Delay(100);
            }
        }
    }

    /// <summary>Attend que le serveur réponde ; un serveur arrêté ou muet fait échouer les essais.</summary>
    private async Task WaitAsync()
    {
        for (int i = 0; i < 300 && !_process!.HasExited; i++)
        {
            try
            {
                using HttpResponseMessage _ = await Client.GetAsync("/api/state");

                return;
            }
            catch (HttpRequestException)
            {
                await Task.Delay(100);
            }
        }

        throw new InvalidOperationException("le serveur d'essai n'écoute pas");
    }

    private static int FreePort()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();

        return ((IPEndPoint)listener.LocalEndpoint).Port;
    }
}

/// <summary>Toute route est décrite : une nouvelle route sans résumé, sans réponse ou sans corps fait échouer ces essais.</summary>
public sealed class ApiDocumentTests(RunningHub hub) : IClassFixture<RunningHub>
{
    /// <summary>Les POST dont le serveur ne lit pas le corps.</summary>
    private static readonly string[] WithoutBody =
    [
        "/api/user/{id}/delete", "/api/item/{id}/dismiss", "/api/playlist/{id}/delete", "/api/suggestions/{id}/delete", "/api/requests/{id}/delete", "/api/requests/{id}/ack", "/api/person/{ident}/photo/remove", "/api/play/{id}/vlc",
        "/api/discord/play/{what}/{id}", "/api/discord/{action}"
    ];

    private JsonObject Schemas => hub.Document["components"]!["schemas"]!.AsObject();

    [Fact]
    public async Task NeedsASession()
    {
        using HttpResponseMessage reply = await hub.Client.GetAsync("/api/openapi.json", TestContext.Current.CancellationToken);

        await LocalHub.Refused(HttpStatusCode.Unauthorized, "connexion requise", reply);
    }

    [Fact]
    public void EveryRouteHasASummaryAndAUniqueName()
    {
        List<(string Route, JsonObject Operation)> operations = Operations();

        Assert.True(operations.Count > 90);
        Assert.Empty(operations.Where(x => string.IsNullOrEmpty((string?)x.Operation["summary"])).Select(x => x.Route));
        Assert.Empty(operations.GroupBy(x => (string?)x.Operation["operationId"]).Where(x => x.Key is null || x.Count() > 1).Select(x => x.Key));
    }

    [Fact]
    public void EveryRouteDescribesWhatItAnswers() => Assert.Empty(Operations().Where(x => !Replies(x.Operation).Any(IsDescribed)).Select(x => x.Route));

    [Fact]
    public void EveryPostDescribesItsBody() => Assert.Equal(WithoutBody.Select(x => $"post {x}").Order(), Operations().Where(x => x.Route.StartsWith("post ", StringComparison.Ordinal) && x.Operation["requestBody"] is null).Select(x => x.Route).Order());

    [Fact]
    public void EveryPathParameterIsDescribed() => Assert.Empty(Operations().Where(x => x.Route.Split('{').Skip(1).Select(y => y.Split('}')[0]).Except(PathParameters(x.Operation)).Any()).Select(x => x.Route));

    [Fact]
    public void EveryReferenceLeadsToASchema() => Assert.Empty(References(hub.Document).Where(x => x.StartsWith("#/components/schemas/", StringComparison.Ordinal)).Select(x => x.Split('/')[^1]).Where(x => !Schemas.ContainsKey(x)).Distinct());

    [Fact]
    public void OnlyFieldsThatMayBeMissingAreOptional()
    {
        Assert.Equal(["id", "title", "type", "year"], Required("Anchor").Order());
        Assert.DoesNotContain("season_badges", Required("ItemPage"));
        Assert.Contains("entries", Required("ItemPage"));
        Assert.DoesNotContain("tmdb", Required("OwnRequest"));
        Assert.Contains("status", Required("OwnRequest"));
    }

    /// <summary>Dans une liste mêlée, seule la valeur de `type` dit quelle vignette on lit.</summary>
    [Fact]
    public void CardsAreToldApartByTheirType()
    {
        Assert.Equal(["album", "movie", "series", "show"], Types("ItemCard"));
        Assert.Equal(["saga"], Types("SagaCard"));
        Assert.Equal(["artist"], Types("ArtistCard"));

        IEnumerable<string> Types(string schema) => Schemas[schema]!["properties"]!["type"]!["enum"]!.AsArray().Select(x => (string)x!).Order();
    }

    /// <summary>Derrière une référence, NSwag n'y reconnaît pas un fichier et l'enverrait en JSON.</summary>
    [Fact]
    public void AnUploadedFileIsDescribedInPlace() => Assert.Equal("binary", (string?)hub.Document["paths"]!["/api/inbox"]!["post"]!["requestBody"]!["content"]!["application/octet-stream"]!["schema"]!["format"]);

    [Fact]
    public void AdministratorRoutesSaySo()
    {
        JsonObject users = hub.Document["paths"]!["/api/users"]!["get"]!.AsObject();

        Assert.StartsWith("Administrateur seulement.", (string?)users["description"]);
        Assert.NotNull(users["responses"]!["403"]);
        Assert.Null(hub.Document["paths"]!["/api/playlists"]!["get"]!["responses"]!["403"]);
    }

    [Fact]
    public void AFileAlsoTakesAMediaTokenAndRefusesWith401()
    {
        JsonObject image = hub.Document["paths"]!["/img/request/{id}"]!["get"]!.AsObject();

        Assert.Equal(["bearer", "media_token"], image["security"]!.AsArray().Select(x => x!.AsObject().Single().Key));
        Assert.NotNull(image["responses"]!["401"]);
        Assert.Null(image["responses"]!["302"]);
    }

    private List<(string Route, JsonObject Operation)> Operations() => [.. hub.Document["paths"]!.AsObject().SelectMany(x => x.Value!.AsObject().Select(y => ($"{y.Key} {x.Key}", y.Value!.AsObject())))];

    private IEnumerable<string> Required(string schema) => Schemas[schema]!["required"]!.AsArray().Select(x => (string)x!);

    private static IEnumerable<string> PathParameters(JsonObject operation) => (operation["parameters"] as JsonArray ?? []).Where(x => (string?)x!["in"] == "path").Select(x => (string)x!["name"]!);

    private static IEnumerable<KeyValuePair<string, JsonNode?>> Replies(JsonObject operation) => operation["responses"]!.AsObject().Where(x => x.Key[0] == '2');

    /// <summary>La réponse a un corps, d'un type connu.</summary>
    private static bool IsDescribed(KeyValuePair<string, JsonNode?> reply) => reply.Value!["content"] is JsonObject content && content.All(x => x.Value!["schema"] is JsonObject { Count: > 0 });

    private static IEnumerable<string> References(JsonNode? node) => node switch
    {
        JsonObject fields => fields.SelectMany(x => x is { Key: "$ref", Value: JsonValue value } ? [(string)value!] : References(x.Value)),
        JsonArray items => items.SelectMany(References),
        _ => []
    };
}
