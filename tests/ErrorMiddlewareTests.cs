using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json.Nodes;
using MediaHub.Http;
using MediaHub.Requests;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.Extensions.Logging;

namespace MediaHub.Tests;

/// <summary>Une exception devient une réponse qui ne dit rien du serveur, et un corps non lu ne coupe pas cette réponse.</summary>
public sealed class ErrorMiddlewareTests : ILogger<ErrorMiddleware>
{
    private static readonly string Root = Path.Combine(Path.GetTempPath(), "médias");

    private readonly List<string> _log = [];

    [Theory]
    [InlineData(400, null)]
    [InlineData(500, "Warning 500 GET /api/x : non")]
    [InlineData(501, null)]
    [InlineData(502, "Warning 502 GET /api/x : non")]
    public async Task ARefusalGivesItsMessage(int status, string? logged)
    {
        Assert.Equal($$"""{{status}} {"error":"non"}""", await RunAsync(new HttpError(status, "non")));
        Assert.Equal(logged is null ? [] : [logged], _log);
    }

    [Fact]
    public async Task AnInternalErrorKeepsItsDetailForTheLog()
    {
        Assert.Equal("""500 {"error":"erreur interne"}""", await RunAsync(new InvalidOperationException("secret")));
        Assert.Equal(["Error Erreur interne sur GET /api/x secret"], _log);
    }

    [Fact]
    public async Task ARefusalMayCarryMoreThanAMessage() => Assert.Equal("""409 {"error":"non","id":5}""", await RunAsync(new RepliedError(409, new JsonObject { ["error"] = "non", ["id"] = 5 })));

    [Fact]
    public async Task NothingIsSaidToAClientThatLeft()
    {
        var context = new DefaultHttpContext { RequestAborted = new CancellationToken(true) };

        Assert.Equal("200 ", await RunAsync(new InvalidOperationException("x"), context));
        Assert.Empty(_log);
    }

    /// <summary>Le serveur coupe alors la connexion : le client sait que sa réponse est incomplète.</summary>
    [Fact]
    public async Task AReplyAlreadyStartedIsNotReplaced()
    {
        Exception[] errors = [new HttpError(400, "x"), new RepliedError(400, []), new InvalidOperationException("x")];

        foreach (Exception error in errors)
        {
            var context = new DefaultHttpContext();
            context.Features.Set<IHttpResponseFeature>(new Started());
            Assert.Same(error, await Record.ExceptionAsync(() => RunAsync(error, context)));
        }
    }

    [Fact]
    public void FoldersOfTheServerAreHidden()
    {
        ErrorMiddleware middleware = Middleware(_ => Task.CompletedTask);
        string[] roots = [Root, Path.Combine(Root, "données"), Path.Combine(Root, "boîte"), Path.Combine(Root, "dépôt")];

        foreach (string root in roots.SelectMany(x => new[] { x, x.Replace('\\', '/'), x.Replace("\\", "\\\\") }))
            Assert.Equal("« …/a.mkv » : non", middleware.Scrub($"« {root}/a.mkv » : non"));
    }

    [Fact]
    public void ARootTooShortIsNotSearched()
    {
        var config = new HubConfig([new MediaLibrary("a", "A", "movies", "abc"), new MediaLibrary("b", "B", "movies", "")], Root, IPAddress.Loopback, 0, false);

        Assert.Equal("abc abcd", new ErrorMiddleware(_ => Task.CompletedTask, config, this).Scrub("abc abcd"));
    }

    // ---- un corps non lu

    [Fact]
    public async Task TheReplyArrivesDespiteAnUnreadBody()
    {
        await using LocalHub hub = Refusing();
        await hub.StartAsync();
        HttpResponseMessage reply = await hub.PostAsync("/plein", new string('a', 20_000_000));

        await LocalHub.Refused(HttpStatusCode.InsufficientStorage, "plein", reply);
        Assert.True(reply.Headers.ConnectionClose);
    }

    /// <summary>Le client annonce plus qu'il n'envoie : la réponse part, puis la connexion est coupée au bout de cinq secondes.</summary>
    [Fact]
    public async Task ASilentClientIsCutOff()
    {
        string address = "";
        await using LocalHub hub = Refusing(x => address = x);
        await hub.StartAsync();
        await hub.GetAsync("/adresse");
        using var client = new TcpClient();
        CancellationToken stop = TestContext.Current.CancellationToken;
        await client.ConnectAsync(IPEndPoint.Parse(address), stop);
        await client.GetStream().WriteAsync("POST /plein HTTP/1.1\r\nHost: x\r\nContent-Length: 1000\r\n\r\nabc"u8.ToArray(), stop);
        var watch = System.Diagnostics.Stopwatch.StartNew();
        byte[] buffer = new byte[4096];
        var said = new StringBuilder();

        try
        {
            while (await client.GetStream().ReadAsync(buffer, stop).AsTask().WaitAsync(TimeSpan.FromSeconds(30), stop) is > 0 and int read)
                said.Append(Encoding.UTF8.GetString(buffer, 0, read));
        }
        catch (IOException)
        { }

        Assert.Contains("HTTP/1.1 507", said.ToString());
        Assert.Contains("""{"error":"plein"}""", said.ToString());
        Assert.InRange(watch.Elapsed.TotalSeconds, 3, 25);
    }

    // ---- outils

    private static LocalHub Refusing(Action<string>? address = null) => new(x =>
    {
        x.MapGet("/adresse", (HttpContext context) => address?.Invoke($"127.0.0.1:{context.Connection.LocalPort}"));
        x.MapPost("/plein", (HttpContext context) =>
        {
            UnreadBody.Mark(context);

            throw new HttpError(507, "plein");
        });
    });

    private ErrorMiddleware Middleware(RequestDelegate next) => new(next, new HubConfig([new MediaLibrary("films", "Films", "movies", Root + Path.DirectorySeparatorChar)], Path.Combine(Root, "données"), IPAddress.Loopback, 0, false) { Inbox = Path.Combine(Root, "boîte"), Repo = Path.Combine(Root, "dépôt") }, this);

    /// <summary>Le statut et le corps de la réponse à une requête qui lève cette exception.</summary>
    private async Task<string> RunAsync(Exception error, DefaultHttpContext? context = null)
    {
        context ??= new DefaultHttpContext();
        (context.Request.Method, context.Request.Path) = ("GET", "/api/x");
        var body = new MemoryStream();

        if (!context.Response.HasStarted)
            context.Response.Body = body;

        await Middleware(_ => throw error).InvokeAsync(context);

        return $"{context.Response.StatusCode} {Encoding.UTF8.GetString(body.ToArray())}";
    }

    IDisposable? ILogger.BeginScope<TState>(TState state) => null;

    bool ILogger.IsEnabled(LogLevel level) => true;

    void ILogger.Log<TState>(LogLevel level, EventId id, TState state, Exception? error, Func<TState, Exception?, string> format) => _log.Add($"{level} {format(state, error)} {error?.Message}".TrimEnd());

    private sealed class Started : HttpResponseFeature
    {
        public override bool HasStarted => true;
    }
}
