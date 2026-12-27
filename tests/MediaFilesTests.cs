using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using MediaHub.Accounts;
using MediaHub.Catalog;
using MediaHub.Data;
using MediaHub.Http;
using MediaHub.Playback;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;

namespace MediaHub.Tests;

/// <summary>Retrouver un fichier de la médiathèque et l'envoyer, en entier ou en partie. Les bornes simples d'un Range sont dans PlaybackTests.</summary>
public sealed class MediaFilesTests : IDisposable
{
    private const string Attempt = "tentative1";
    private static readonly Dictionary<string, string> NoHeaders = [];

    /// <summary>Partagé : en créer un coûte un hachage scrypt.</summary>
    private static readonly PasswordVerifier Verifier = new();

    private readonly string _folder = Directory.CreateTempSubdirectory("media-hub-api-").FullName;
    private readonly Activity _activity = new(TimeProvider.System);
    private readonly HubConfig _config;
    private readonly Database _db;
    private readonly SessionTokens _tokens = new("secret", TimeProvider.System);
    private readonly AccountStore _accounts;
    private readonly ServiceProvider _services;
    private Caller? _reader;

    public MediaFilesTests()
    {
        _config = new HubConfig([new MediaLibrary("films", "Films", "movies", Path.Combine(_folder, "Films")), new MediaLibrary("series", "Séries", "shows", Path.Combine(_folder, "Séries") + Path.DirectorySeparatorChar)], _folder, IPAddress.Loopback, 0, false);
        _db = new Database(_config.DatabasePath);
        _db.Prepare(TextWriter.Null);
        _db.Execute("INSERT INTO items(id, lib, type, title, sort) VALUES('i1', 'films', 'movie', 'Alien', 'alien'), ('i2', 'series', 'show', 'Dark', 'dark'), ('i3', 'series', 'show', 'V', 'v')");
        _db.Execute("INSERT INTO entries(id, item_id, lib, rel, kind, title) VALUES('f1', 'i1', 'films', 'Alien/Alien.mkv', 'video', 'Alien'), ('e1', 'i2', 'series', 'Dark/S01E01.mkv', 'video', 'Secrets'), ('v1', 'i3', 'series', 'V/S01E01.mkv', 'video', 'Pilote'), ('o1', 'parti', 'films', 'x.mkv', 'video', 'Orphelin')");
        _accounts = new AccountStore(_db, _config, Verifier);
        _services = new ServiceCollection().AddSingleton(_config).AddSingleton(_accounts).AddSingleton(_tokens).BuildServiceProvider();
    }

    public void Dispose()
    {
        _services.Dispose();
        SqliteConnection.ClearAllPools();
        Directory.Delete(_folder, true);
    }

    // ---- retrouver le fichier

    [Theory]
    [InlineData("view", 1, 0, 0)]
    [InlineData("play", 1, 1, 0)]
    [InlineData("download", 1, 0, 1)]
    public void AFileIsGivenToWhoHasTheRight(string right, int view, int play, int download) => Assert.Equal("Alien/Alien.mkv", Entry(CallerWith(view, play, download), "f1", right).Path);

    [Theory]
    [InlineData("view", 0, 1, 1, "accès à cette bibliothèque non autorisé")]
    [InlineData("play", 1, 0, 1, "lecture non autorisée")]
    [InlineData("download", 1, 1, 0, "téléchargement non autorisé")]
    public void AFileIsRefusedWithoutTheRight(string right, int view, int play, int download, string message)
    {
        Caller caller = CallerWith(view, play, download);

        Refused(403, message, () => Entry(caller, "f1", right));
        Assert.Equal("e1", Entry(caller, "e1", right).Id);          // l'autre bibliothèque reste ouverte
    }

    [Theory]
    [InlineData("inconnu")]
    [InlineData("F1")]
    [InlineData("")]
    public void AnUnknownFileIsNotFound(string id) => Refused(404, "fichier inconnu", () => Entry(CallerWith(1, 1, 1), id, "view"));

    [Fact]
    public void ThePathIsBelowTheLibrary()
    {
        Assert.Equal(Path.Combine(_folder, "Films", "Alien", "Alien.mkv"), PathOf("films", "Alien/Alien.mkv"));
        Assert.Equal(Path.Combine(_folder, "Séries", "Dark"), PathOf("series", "Dark/S01/../"));
        Assert.Equal(Path.Combine(_folder, "Films"), PathOf("films", ""));
    }

    [Theory]
    [InlineData("../autre.mkv")]
    [InlineData("Alien/../../autre.mkv")]
    [InlineData("..")]
    [InlineData("../Films2/x.mkv")]
    [InlineData("/etc/passwd")]
    public void APathOutsideTheLibraryIsRefused(string path) => Refused(400, "chemin refusé", () => PathOf("films", path));

    /// <summary>« D:\ » ou « / » finissent déjà par une barre, contrairement aux autres dossiers.</summary>
    [Fact]
    public void ALibraryCanBeAWholeDisk()
    {
        string disk = Path.GetPathRoot(_folder)!;
        HubConfig config = _config with { Libraries = [new MediaLibrary("films", "Films", "movies", disk)] };
        EntryRow entry = Entry(CallerWith(1, 1, 1), "f1", "view");

        Assert.Equal(Path.Combine(disk, "Alien", "Alien.mkv"), MediaFiles.PathOf(config, entry));
        Assert.Equal(disk, MediaFiles.PathOf(config, entry with { Path = "" }));
    }

    [Fact]
    public void AFileOfALibraryThatIsGoneIsNotFound() => Refused(404, "bibliothèque inconnue", () => PathOf("musique", "x.mp3"));

    [Theory]
    [InlineData("e1", "Dark", "Dark · Secrets")]
    [InlineData("v1", "V", "V · Pilote")]
    [InlineData("f1", "", "Alien")]
    [InlineData("o1", "", "Orphelin")]
    public void OnlyAnEpisodeIsNamedAfterItsShow(string id, string show, string label)
    {
        using SqliteConnection connection = _db.Open();
        EntryRow entry = Entry(CallerWith(1, 1, 1), id, "view");

        Assert.Equal((show, label), (MediaFiles.ShowTitle(connection, entry), MediaFiles.Label(show, entry)));
    }

    // ---- ce que demande Range

    [Theory]
    [InlineData("bytes=0-0", 0L, 0L, 206)]
    [InlineData("bytes=999-", 999L, 999L, 206)]
    [InlineData("bytes=-2000", 0L, 999L, 206)]
    [InlineData("bytes=0-99999999999999999999", 0L, 999L, 206)]
    [InlineData("bytes=-99999999999999999999", 0L, 999L, 206)]
    [InlineData("  bytes=1-2  ", 1L, 2L, 206)]
    [InlineData("bytes=-", 0L, 999L, 200)]
    [InlineData("", 0L, 999L, 200)]
    [InlineData("Bytes=1-2", 0L, 999L, 200)]
    [InlineData("bytes= 1-2", 0L, 999L, 200)]
    public void UnusualRangesAreReadLikeTheHub(string header, long start, long end, int status) => Assert.Equal((start, end, status), MediaFiles.RangeBounds(header, 1000));

    [Theory]
    [InlineData("bytes=99999999999999999999-", 1000)]
    [InlineData("bytes=0-", 0)]
    [InlineData("bytes=-5", 0)]
    public void NothingCanBeSentOutsideTheFile(string header, long size) => Assert.Null(MediaFiles.RangeBounds(header, size));

    [Fact]
    public void ARangeGoesBeyondFourGigabytes() => Assert.Equal((5_000_000_000, 5_000_000_009, 206), MediaFiles.RangeBounds("bytes=5000000000-5000000009", 8_000_000_000));

    // ---- l'envoi

    [Fact]
    public async Task TheWholeFileIsSentAndCounted()
    {
        byte[] content = Bytes((2 * MediaFiles.Chunk) + 5);
        HttpContext context = await SendAsync("a.mkv", content);

        Assert.Equal((200, "video/x-matroska", content.Length, "bytes", ""), Head(context));
        Assert.Equal(content, Sent(context));
        Assert.Equal((content.Length, 0), Line());
        Assert.Equal(("done", content.Length), Reached());
    }

    [Theory]
    [InlineData("bytes=0-3", 0, 4)]
    [InlineData("bytes=262100-262200", 262100, 101)]          // à cheval sur deux morceaux
    [InlineData("bytes=1-262144", 1, 262144)]                 // un morceau exactement
    public async Task OnlyTheAskedPartIsSent(string range, int start, int length)
    {
        byte[] content = Bytes(300_000);
        HttpContext context = await SendAsync("a.mkv", content, range);

        Assert.Equal((206, "video/x-matroska", length, "bytes", $"bytes {start}-{start + length - 1}/300000"), Head(context));
        Assert.Equal(content[start..(start + length)], Sent(context));
        Assert.Equal((length, 0), Line());
        Assert.Equal(("stopped", start + length), Reached());
    }

    [Fact]
    public async Task TheLastPartEndsTheAttempt()
    {
        await SendAsync("a.mkv", Bytes(100), "bytes=40-");

        Assert.Equal(("done", 100), Reached());
    }

    [Theory]
    [InlineData("GET", "bytes=100-", 416, 0, "bytes */100")]
    [InlineData("HEAD", "bytes=100-", 416, 0, "bytes */100")]
    [InlineData("HEAD", null, 200, 100, "")]
    [InlineData("HEAD", "bytes=1-2", 206, 2, "bytes 1-2/100")]
    public async Task WhatSendsNothingLeavesNoTrace(string method, string? range, int status, int length, string shown)
    {
        HttpContext context = await SendAsync("a.mkv", Bytes(100), range, method);

        Assert.Equal((status, "video/x-matroska", length, status == 416 ? "" : "bytes", shown), Head(context));
        Assert.Empty(Sent(context));
        Assert.Empty(_activity.Report().Transfers);
        Assert.Equal(("unknown", 0), Reached());
    }

    [Fact]
    public async Task AnEmptyFileIsSentAsItIs()
    {
        HttpContext context = await SendAsync("vide.mkv", []);

        Assert.Equal((200, "video/x-matroska", 0, "bytes", ""), Head(context));
        Assert.Empty(Sent(context));
        Assert.Equal((0, 0), Line());
    }

    [Theory]
    [InlineData("a.zzz", null, "application/octet-stream")]
    [InlineData("sans extension", null, "application/octet-stream")]
    [InlineData("a.mp4", null, "video/mp4")]
    [InlineData("a.mp4", "application/zip", "application/zip")]
    public async Task TheTypeComesFromTheNameUnlessItIsGiven(string name, string? type, string expected)
    {
        DefaultHttpContext context = Request();
        await MediaFiles.SendAsync(context, Put(name, [1]), NoHeaders, null, null, type);

        Assert.Equal(expected, context.Response.ContentType);
        Assert.Equal([1], Sent(context));
    }

    [Fact]
    public async Task TheGivenHeadersGoWithTheFileButNotWithARefusal()
    {
        Dictionary<string, string> headers = new() { ["Cache-Control"] = "private" };
        string path = Put("a.mkv", [1]);
        DefaultHttpContext sent = Request(), refused = Request("bytes=5-");
        await MediaFiles.SendAsync(sent, path, headers);
        await MediaFiles.SendAsync(refused, path, headers);

        Assert.Equal("private", sent.Response.Headers.CacheControl);
        Assert.False(refused.Response.Headers.ContainsKey("Cache-Control"));
    }

    [Fact]
    public async Task AFileThatCannotBeOpenedIsNotFound()
    {
        Directory.CreateDirectory(Path.Combine(_folder, "dossier.mkv"));
        string locked = Put("pris.mkv", [1]);
        using FileStream held = new(locked, FileMode.Open, FileAccess.ReadWrite, FileShare.None);

        foreach (string path in new[] { Path.Combine(_folder, "absent.mkv"), Path.Combine(_folder, "absent", "a.mkv"), Path.Combine(_folder, "dossier.mkv"), locked })
        {
            HttpError error = await Assert.ThrowsAsync<HttpError>(() => MediaFiles.SendAsync(Request(), path, NoHeaders, Track, Follow));

            Assert.Equal((404, "fichier introuvable"), (error.Status, error.Message));
        }

        Assert.Empty(_activity.Report().Transfers);
    }

    [Fact]
    public async Task AFileBeingWrittenCanBeSentAndTheFileIsFreedAfterwards()
    {
        string path = Put("a.mkv", [1, 2]);
        DefaultHttpContext context = Request();

        using (new FileStream(path, FileMode.Open, FileAccess.Write, FileShare.ReadWrite))
            await MediaFiles.SendAsync(context, path, NoHeaders);

        Assert.Equal([1, 2], Sent(context));
        using FileStream alone = new(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
    }

    /// <summary>La taille annoncée est alors fausse : le client doit voir une connexion coupée, pas un fichier complet.</summary>
    [Fact]
    public async Task AFileThatShrinksCutsTheConnection()
    {
        string path = Put("a.mkv", Bytes(3 * MediaFiles.Chunk));
        DefaultHttpContext context = Request();
        var lifetime = new Lifetime();
        context.Features.Set<IHttpRequestLifetimeFeature>(lifetime);
        context.Response.Body = new Hooked(() =>
        {
            using FileStream file = new(path, FileMode.Open, FileAccess.Write, FileShare.ReadWrite);
            file.SetLength(MediaFiles.Chunk + 10);
        });

        await MediaFiles.SendAsync(context, path, NoHeaders, Track, Follow);

        Assert.True(lifetime.Aborted);
        Assert.Equal(3 * MediaFiles.Chunk, context.Response.ContentLength);
        Assert.Equal((MediaFiles.Chunk + 10, 0), Line());
        Assert.Equal(("stopped", MediaFiles.Chunk + 10), Reached());
    }

    [Fact]
    public async Task AClientThatLeavesStopsTheTransfer()
    {
        string path = Put("a.mkv", Bytes(3 * MediaFiles.Chunk));
        using var gone = new CancellationTokenSource();
        DefaultHttpContext context = Request();
        context.RequestAborted = gone.Token;
        context.Response.Body = new Hooked(gone.Cancel);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => MediaFiles.SendAsync(context, path, NoHeaders, Track, Follow));

        Assert.Equal((MediaFiles.Chunk, 0), Line());
        Assert.Equal(("stopped", MediaFiles.Chunk), Reached());
        using FileStream alone = new(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
    }

    [Theory]
    [InlineData("GET", 201, new byte[] { 1, 2 }, 2)]
    [InlineData("GET", 200, new byte[0], 0)]
    [InlineData("HEAD", 200, new byte[] { 1, 2 }, 0)]
    public async Task ABodyInMemoryIsSentWithItsHeaders(string method, int status, byte[] body, int sent)
    {
        DefaultHttpContext context = Request(null, method);
        await MediaFiles.SendBodyAsync(context, body, "image/png", status, new Dictionary<string, string> { ["Cache-Control"] = "private" });

        Assert.Equal((status, "image/png", body.Length, "", ""), Head(context));
        Assert.Equal("private", context.Response.Headers.CacheControl);
        Assert.Equal(sent, Sent(context).Length);
    }

    [Theory]
    [InlineData("\"abc\"", 304, "")]
    [InlineData("\"autre\"", 200, "image")]
    [InlineData("W/\"abc\"", 200, "image")]
    [InlineData("*", 200, "image")]
    [InlineData(null, 200, "image")]
    public async Task ABodyTheClientAlreadyHasIsNotSentAgain(string? known, int status, string body)
    {
        DefaultHttpContext context = Request();
        int built = 0;

        if (known is not null)
            context.Request.Headers.IfNoneMatch = known;

        await MediaFiles.SendTaggedAsync(context, "\"abc\"", () =>
        {
            built++;

            return "image"u8.ToArray();
        }, "image/png");

        Assert.Equal((status, body, status == 304 ? 0 : 1), (context.Response.StatusCode, Encoding.UTF8.GetString(Sent(context)), built));
        Assert.Equal(("\"abc\"", "private, no-cache"), (context.Response.Headers.ETag.ToString(), context.Response.Headers.CacheControl.ToString()));
    }

    [Fact]
    public async Task ARealServerAcceptsTheRepliesWithoutABody()
    {
        string empty = Put("vide.mkv", []);
        await using var hub = new LocalHub(x =>
        {
            x.MapGet("/vide", context => MediaFiles.SendAsync(context, empty, NoHeaders));
            x.MapGet("/image", context => MediaFiles.SendTaggedAsync(context, "\"abc\"", () => [1], "image/png"));
        });
        await hub.StartAsync();

        Assert.Equal((200, 0), await Status("/vide"));
        Assert.Equal((416, 0), await Status("/vide", ("Range", "bytes=0-")));
        Assert.Equal((200, 1), await Status("/image"));
        Assert.Equal((304, 0), await Status("/image", ("If-None-Match", "\"abc\"")));

        async Task<(int, int)> Status(string path, params (string, string)[] headers)
        {
            using HttpResponseMessage reply = await hub.GetAsync(path, null, headers);

            return ((int)reply.StatusCode, (await reply.Content.ReadAsByteArrayAsync(TestContext.Current.CancellationToken)).Length);
        }
    }

    [Fact]
    public void ATransferSaysWhoAsksFromWhereAndWithWhat()
    {
        _db.Execute("INSERT INTO users(id, name, pass_hash, role, created) VALUES('lea', 'Léa', '', 'user', 0)");
        DefaultHttpContext context = Request();
        context.RequestServices = _services;
        context.Connection.RemoteIpAddress = IPAddress.Loopback;
        context.Request.Path = "/api/home";
        context.Request.Headers.Authorization = "Bearer " + _tokens.Session(_accounts.Find("lea")!);
        context.Request.Headers["X-Forwarded-For"] = "100.64.0.7";
        context.Request.Headers.UserAgent = "VLC/3.0";

        Assert.Equal(new Activity.TransferSource("lea", "Léa", "100.64.0.7", "tailscale", "VLC/3.0"), MediaFiles.Source(context, Caller.Of(context)));
    }

    // ---- outils

    private static void Refused(int status, string message, Func<object> action)
    {
        HttpError error = Assert.Throws<HttpError>(action);

        Assert.Equal((status, message), (error.Status, error.Message));
    }

    /// <summary>Un compte à la maison, avec ces droits sur « films » seulement.</summary>
    private Caller CallerWith(int view, int play, int download)
    {
        _db.Execute("INSERT INTO users(id, name, pass_hash, role, created) VALUES('lea', 'Léa', '', 'user', 0)");
        _db.Execute("INSERT INTO rights(user_id, lib, view, play, download) VALUES('lea', 'films', @1, @2, @3)", view, play, download);
        DefaultHttpContext context = Request();
        context.RequestServices = _services;
        context.Connection.RemoteIpAddress = IPAddress.Parse("192.168.0.5");
        context.Request.Path = "/api/home";
        context.Request.Headers.Authorization = "Bearer " + _tokens.Session(_accounts.Find("lea")!);

        return Caller.Of(context);
    }

    private EntryRow Entry(Caller caller, string id, string right)
    {
        using SqliteConnection connection = _db.Open();

        return MediaFiles.Entry(connection, caller, id, right);
    }

    private string PathOf(string library, string path) => MediaFiles.PathOf(_config, Entry(_reader ??= CallerWith(1, 1, 1), "f1", "view") with { Library = library, Path = path });

    private string Put(string name, byte[] content)
    {
        string path = Path.Combine(_folder, name);
        File.WriteAllBytes(path, content);

        return path;
    }

    private static byte[] Bytes(int size) => [.. Enumerable.Range(0, size).Select(x => (byte)(x % 251))];

    private static DefaultHttpContext Request(string? range = null, string method = "GET")
    {
        var context = new DefaultHttpContext();
        context.Request.Method = method;
        context.Response.Body = new MemoryStream();

        if (range is not null)
            context.Request.Headers.Range = range;

        return context;
    }

    private async Task<HttpContext> SendAsync(string name, byte[] content, string? range = null, string method = "GET")
    {
        DefaultHttpContext context = Request(range, method);
        await MediaFiles.SendAsync(context, Put(name, content), NoHeaders, Track, Follow);

        return context;
    }

    private Activity.Transfer Track() => _activity.Open(new Activity.TransferSource("lea", "Léa", "192.168.0.5", "local", null), "f1", "direct", "Alien", "Films");

    private Activity.AttemptScope? Follow(long start, long size) => _activity.OpenAttempt("lea", Attempt, start, size);

    private static byte[] Sent(HttpContext context) => ((MemoryStream)context.Response.Body).ToArray();

    private static (int Status, string? Type, long? Length, string Accepts, string Range) Head(HttpContext context) => (context.Response.StatusCode, context.Response.ContentType, context.Response.ContentLength, context.Response.Headers.AcceptRanges.ToString(), context.Response.Headers.ContentRange.ToString());

    /// <summary>Les octets comptés et les connexions ouvertes de la seule ligne de l'activité.</summary>
    private (long Bytes, int Connections) Line()
    {
        JsonNode line = _activity.Report().Transfers.Single()!;

        return ((long)line["bytes"]!, (int)line["connections"]!);
    }

    private (string State, long Bytes) Reached()
    {
        JsonNode found = _activity.AttemptsOf("lea", [Attempt])[Attempt]!;

        return ((string)found["state"]!, (long?)found["bytes"] ?? 0);
    }

    /// <summary>Un client qui fait quelque chose après avoir reçu le premier morceau.</summary>
    private sealed class Hooked(Action first) : MemoryStream
    {
        private bool _done;

        public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            await base.WriteAsync(buffer, cancellationToken);

            if (!_done)
                first();

            _done = true;
        }
    }

    private sealed class Lifetime : IHttpRequestLifetimeFeature
    {
        public bool Aborted { get; private set; }
        public CancellationToken RequestAborted { get; set; }

        public void Abort() => Aborted = true;
    }
}
