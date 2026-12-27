using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json.Nodes;
using MediaHub.Accounts;
using MediaHub.Data;
using MediaHub.Http;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Routing;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace MediaHub.Tests;

/// <summary>Un serveur sur la boucle locale, avec les seules routes demandées, une base vide et une bibliothèque « films ».</summary>
public sealed class LocalHub : IAsyncDisposable
{
    public const string Password = "mot de passe éric";

    /// <summary>Le mot de passe ci-dessus, en pbkdf2 à peu de tours pour que les essais soient rapides.</summary>
    private const string Hash = "pbkdf2$1000$00112233445566778899aabbccddeeff$69f8d56da21ebb302c7824d833778801a12e2c7134018728d970806caf4e48a3";

    /// <summary>Partagé : en créer un coûte un hachage scrypt.</summary>
    private static readonly PasswordVerifier Verifier = new();

    private readonly string _folder = Directory.CreateTempSubdirectory("media-hub-api-").FullName;
    private readonly HttpClient _client = new(new SocketsHttpHandler { AllowAutoRedirect = false, UseCookies = false });
    private readonly Database _db;
    private readonly WebApplication _app;

    /// <summary>`services` ajoute ce dont ces routes ont besoin en plus, ou remplace un service.</summary>
    public LocalHub(Action<IEndpointRouteBuilder> map, Action<IServiceCollection>? services = null)
    {
        var config = new HubConfig([new MediaLibrary("films", "Films", "movies", "")], _folder, IPAddress.Loopback, 0, false);
        _db = new Database(config.DatabasePath);
        _db.Prepare(TextWriter.Null);
        Accounts = new AccountStore(_db, config, Verifier);

        WebApplicationBuilder builder = WebApplication.CreateBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.ConfigureKestrel(x => x.Listen(IPAddress.Loopback, 0));
        builder.Services.AddSingleton(config).AddSingleton(Accounts).AddSingleton(Verifier).AddSingleton(Tokens).AddSingleton(Throttle).AddSingleton(new PreferenceStore(_db));
        services?.Invoke(builder.Services);
        _app = builder.Build();
        _app.UseMiddleware<ErrorMiddleware>();
        _app.UseRouting();
        map(_app);
    }

    public string Data => _folder;
    public Uri Address => _client.BaseAddress!;
    public AccountStore Accounts { get; }
    public SessionTokens Tokens { get; } = new("secret", TimeProvider.System);
    public LoginThrottle Throttle { get; } = new(TimeProvider.System);

    public async Task StartAsync()
    {
        await _app.StartAsync(TestContext.Current.CancellationToken);
        _client.BaseAddress = new Uri(_app.Urls.Single());
    }

    public async ValueTask DisposeAsync()
    {
        _client.Dispose();
        await _app.DisposeAsync();
        SqliteConnection.ClearAllPools();
        Directory.Delete(_folder, true);
    }

    /// <summary>Un compte dont le mot de passe est `Password`, sans aucun droit global.</summary>
    public Account Add(string id, string name, string role = "user")
    {
        _db.Execute("INSERT INTO users(id, name, pass_hash, role, created, can_upload, can_request, remote_download, can_discord) VALUES(@1,@2,@3,@4,0,0,0,0,0)", id, name, Hash, role);

        return Accounts.Find(id)!;
    }

    public Task<HttpResponseMessage> GetAsync(string path, Account? caller = null, params (string Name, string Value)[] headers) => SendAsync(HttpMethod.Get, path, null, caller, headers);

    public Task<HttpResponseMessage> PostAsync(string path, string body, Account? caller = null, params (string Name, string Value)[] headers) => SendAsync(HttpMethod.Post, path, body, caller, headers);

    public static async Task<JsonObject> Json(HttpResponseMessage reply) => JsonNode.Parse(await reply.Content.ReadAsStringAsync(TestContext.Current.CancellationToken))!.AsObject();

    public static async Task Refused(HttpStatusCode status, string message, HttpResponseMessage reply)
    {
        Assert.Equal(status, reply.StatusCode);
        Assert.Equal(message, (await Json(reply))["error"]!.GetValue<string>());
    }

    /// <summary>Avec `ResponseHeadersRead`, le corps reste à lire : la réponse peut être abandonnée en route.</summary>
    public async Task<HttpResponseMessage> SendAsync(HttpMethod method, string path, string? body, Account? caller, (string Name, string Value)[] headers, HttpCompletionOption until = HttpCompletionOption.ResponseContentRead)
    {
        using var request = new HttpRequestMessage(method, path);

        if (body is not null)
            request.Content = new StringContent(body, Encoding.UTF8);

        if (caller is not null)
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", Tokens.Session(caller));

        foreach ((string name, string value) in headers)
            request.Headers.Add(name, value);

        return await _client.SendAsync(request, until, TestContext.Current.CancellationToken);
    }
}
