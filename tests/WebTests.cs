using System.Net;
using System.Net.Sockets;
using System.Text.Json.Nodes;
using MediaHub.Enrich;
using MediaHub.Scan;

namespace MediaHub.Tests;

/// <summary>Les appels à TMDB et à MusicBrainz : adresse, clé, réessais, refus et cache. Un faux service répond sur la boucle locale.</summary>
public sealed class WebTests : IAsyncLifetime
{
    private readonly string _folder = Directory.CreateTempSubdirectory("media-hub-api-").FullName;
    private FakeWeb _web = null!;
    private HubConfig _config = null!;

    public async ValueTask InitializeAsync()
    {
        _web = await FakeWeb.StartAsync();
        _config = new HubConfig([], _folder, IPAddress.Loopback, 0, false) { TmdbKey = "clé", WebFake = _web.Address };
    }

    public async ValueTask DisposeAsync()
    {
        await _web.DisposeAsync();
        Directory.Delete(_folder, true);
    }

    // ---- le cache

    [Fact]
    public void AnAnswerIsKeptAWeek()
    {
        var cache = new WebCache(Path.Combine(_folder, "cache"), true);
        Assert.Null(cache.Get("a"));
        cache.Put("a", JsonNode.Parse("""{"titre": "Été"}"""));
        Assert.Equal("""{"titre": "Été"}""", StoredJson.Dump(cache.Get("a")));
        Assert.Null(cache.Get("b"));
        Assert.Null(new WebCache(Path.Combine(_folder, "cache"), false).Get("a"));

        string file = Directory.GetFiles(Path.Combine(_folder, "cache")).Single();
        Assert.Equal("""{"key": "a", "body": {"titre": "\u00c9t\u00e9"}}""", File.ReadAllText(file));
        File.SetLastWriteTimeUtc(file, DateTime.UtcNow.AddDays(-7).AddMinutes(1));
        Assert.NotNull(cache.Get("a"));
        File.SetLastWriteTimeUtc(file, DateTime.UtcNow.AddDays(-7).AddMinutes(-1));
        Assert.Null(cache.Get("a"));
    }

    [Theory]
    [InlineData("abîmé")]
    [InlineData("[]")]
    [InlineData("""{"key": "autre", "body": 1}""")]
    [InlineData("""{"key": 5, "body": 1}""")]
    [InlineData("""{"key": "a"}""")]
    public void ADamagedAnswerIsForgotten(string text)
    {
        var cache = new WebCache(_folder, true);
        cache.Put("a", 1);
        File.WriteAllText(Directory.GetFiles(_folder, "*.json").Single(), text);

        Assert.Null(cache.Get("a"));
    }

    [Fact]
    public void OldAnswersAreRemovedOnce()
    {
        string old = Path.Combine(_folder, "vieux.json"), other = Path.Combine(_folder, "vieux.txt"), fresh = Path.Combine(_folder, "neuf.json");
        foreach (string file in new[] { old, other, fresh })
            File.WriteAllText(file, "x");

        File.SetLastWriteTimeUtc(old, DateTime.UtcNow.AddDays(-8));
        File.SetLastWriteTimeUtc(other, DateTime.UtcNow.AddDays(-8));
        var cache = new WebCache(_folder, true);
        cache.Put("a", 1);
        Assert.Equal((false, true, true), (File.Exists(old), File.Exists(other), File.Exists(fresh)));

        File.WriteAllText(old, "x");
        File.SetLastWriteTimeUtc(old, DateTime.UtcNow.AddDays(-8));
        cache.Put("b", 1);
        Assert.True(File.Exists(old));
    }

    [Fact]
    public void ACacheThatCannotBeWrittenIsIgnored()
    {
        File.WriteAllText(Path.Combine(_folder, "fichier"), "x");
        var cache = new WebCache(Path.Combine(_folder, "fichier"), true);
        cache.Put("a", 1);

        Assert.Null(cache.Get("a"));
    }

    // ---- TMDB

    [Fact]
    public void AKeyGoesInTheAddress()
    {
        _web.Tmdb("tv/5", """{"name": "Dark"}""");
        _web.Tmdb("search/tv", """{"results": [{"id": 1}]}""");
        var tmdb = new Tmdb(_config with { TmdbKey = "k1" }, true);

        Assert.Equal("Dark", (string)tmdb.Series("5")!["name"]!);
        Assert.Single(tmdb.SearchTv("Été & l'hiver/2", "1990"));
        Assert.Equal(["/api.themoviedb.org/3/tv/5?api_key=k1&language=fr-FR", "/api.themoviedb.org/3/search/tv?query=%C3%89t%C3%A9%20%26%20l%27hiver/2&first_air_date_year=1990&api_key=k1&language=fr-FR"], _web.Asked);
        Assert.Null(_web.Authorizations[0]);

        tmdb.Series("5");
        Assert.Equal(2, _web.Asked.Length);
        Assert.DoesNotContain("k1", string.Concat(Directory.GetFiles(Path.Combine(_folder, "tmdb-cache")).Select(File.ReadAllText)));
    }

    [Theory]
    [InlineData("eyA.b.c", "Bearer eyA.b.c")]
    [InlineData("eyA.b", null)]
    [InlineData("xyA.b.c", null)]
    public void ATokenGoesInAHeader(string key, string? expected)
    {
        _web.Tmdb("tv/5/season/2", "{}");
        new Tmdb(_config with { TmdbKey = key }, true).Season("5", "2");

        Assert.Equal((expected, expected is null), (_web.Authorizations.Single(), _web.Asked.Single().Contains("api_key")));
    }

    [Fact]
    public void AnAnswerMayBeAskedAgainOrNotKept()
    {
        _web.Tmdb("tv/5/aggregate_credits", "{}");
        new Tmdb(_config, true).AggregateCredits("5");
        new Tmdb(_config, false).AggregateCredits("5");
        Assert.Equal(2, _web.Asked.Length);

        _web.Tmdb("tv/6", "{}");
        new Tmdb(_config, true, cached: false).Series("6");
        new Tmdb(_config, true).Series("6");
        Assert.Equal(4, _web.Asked.Length);
        new Tmdb(_config, true).Get("tv/6", "en-US");
        Assert.EndsWith("language=en-US", _web.Asked[^1]);
    }

    [Theory]
    [InlineData(404, "introuvable sur TMDB (HTTP 404)", 404)]
    [InlineData(400, "HTTP 400 Bad Request", 400)]
    public void ARefusalIsNotTriedAgain(int status, string message, int code)
    {
        _web.Tmdb("tv/5", "", status);
        WebError error = Assert.Throws<WebError>(() => new Tmdb(_config, true).Series("5"));

        Assert.Equal((message, code, 1), (error.Message, error.Code, _web.Asked.Length));
    }

    [Theory]
    [InlineData(401)]
    [InlineData(403)]
    public void ARefusedKeyIsSaid(int status)
    {
        _web.Tmdb("tv/5", "", status);

        Assert.StartsWith($"clé TMDB refusée par l'API (HTTP {status}).", Assert.Throws<TmdbAuthError>(() => new Tmdb(_config, true).Series("5")).Message);
    }

    [Theory]
    [InlineData(500, "HTTP Error 500: Internal Server Error")]
    [InlineData(429, "HTTP Error 429: Too Many Requests")]
    public void AnOutageIsTriedAgain(int status, string message)
    {
        _web.Tmdb("tv/5", "", status);
        WebError error = Assert.Throws<WebError>(() => new Tmdb(_config, true, attempts: 2).Series("5"));

        Assert.Equal((message, null, 2), (error.Message, error.Code, _web.Asked.Length));
    }

    [Fact]
    public async Task AnAnswerThatNeverComesIsSaid()
    {
        await _web.Gate.WaitAsync(TestContext.Current.CancellationToken);

        try
        {
            Assert.Equal("The read operation timed out", Assert.Throws<WebError>(() => new Tmdb(_config, true, timeout: 1, attempts: 1).Series("5")).Message);
        }
        finally
        {
            _web.Gate.Release();
        }
    }

    [Theory]
    [InlineData("pas du json")]
    [InlineData("")]
    [InlineData("[1,]")]
    public void AnUnreadableAnswerIsAnError(string body)
    {
        _web.Tmdb("tv/5", body);

        Assert.StartsWith("réponse TMDB illisible : ", Assert.Throws<WebError>(() => new Tmdb(_config, true).Series("5")).Message);
    }

    [Theory]
    [InlineData("[]")]
    [InlineData("""{"results": 5}""")]
    [InlineData("{}")]
    public void ASearchWithoutResultsIsEmpty(string body)
    {
        _web.Tmdb("search/tv", body);

        Assert.Empty(new Tmdb(_config, true).SearchTv("x"));
    }

    [Fact]
    public void AnImageIsDownloaded()
    {
        _web.Answer("/image.tmdb.org/t/p/w342/a.jpg", "image");

        Assert.Equal("image"u8.ToArray(), new Tmdb(_config, true).Image("/a.jpg", "w342"));
        Assert.Equal("/image.tmdb.org/t/p/w342/a.jpg", _web.Asked.Single());
    }

    [Fact]
    public void OpeningNeedsAKey()
    {
        Assert.StartsWith("Pas de clé TMDB", Assert.Throws<InvalidOperationException>(() => Tmdb.Open(_config with { TmdbKey = "" })).Message);
        Assert.Equal(Path.Combine(_folder, "tmdb"), Tmdb.Open(_config).Posters);
        Assert.True(Directory.Exists(Path.Combine(_folder, "tmdb")));
    }

    // ---- MusicBrainz

    [Fact]
    public void AnArtistIsAskedOnce()
    {
        _web.Answer("/musicbrainz.org/ws/2/artist/m1", """{"name": "Un"}""");
        _web.Answer("/musicbrainz.org/ws/2/artist/", """{"artists": [{"id": "x"}]}""");
        _web.Answer("/fr.wikipedia.org/x", "[1]");
        var mb = new MusicBrainz(_config, attempts: 1);

        Assert.Equal("Un", (string)mb.Artist("m1")!["name"]!);
        Assert.Equal("Un", (string)new MusicBrainz(_config).Artist("m1")!["name"]!);
        Assert.Single(new MusicBrainz(_config).SearchArtists("a\"b\\c"));
        Assert.Equal("[1]", mb.External("https://fr.wikipedia.org/x")!.ToJsonString());
        mb.External("https://fr.wikipedia.org/x");
        Assert.Equal(["/musicbrainz.org/ws/2/artist/m1?inc=url-rels+artist-rels+genres&fmt=json", "/musicbrainz.org/ws/2/artist/?query=artist%3A%22a%20b%20c%22%20OR%20alias%3A%22a%20b%20c%22&limit=10&fmt=json", "/fr.wikipedia.org/x"], _web.Asked);
    }

    /// <summary>MusicBrainz demande au plus une requête par seconde, d'un début à l'autre : le chronomètre part donc avant la première.</summary>
    [Fact]
    public void RequestsAreSpacedOut()
    {
        _web.Answer("/musicbrainz.org/ws/2/a", "{}");
        _web.Answer("/musicbrainz.org/ws/2/b", "{}");
        var mb = new MusicBrainz(_config);
        var watch = System.Diagnostics.Stopwatch.StartNew();
        mb.Get("a");
        mb.Get("b");

        Assert.InRange(watch.Elapsed.TotalSeconds, 1, 20);
    }

    [Theory]
    [InlineData(404, "introuvable (HTTP 404)")]
    [InlineData(400, "HTTP 400 Bad Request")]
    [InlineData(503, "HTTP Error 503: Service Unavailable")]
    public void MusicBrainzMayRefuse(int status, string expected)
    {
        _web.Answer("/musicbrainz.org/ws/2/a", "", status);

        Assert.Equal(expected, Assert.Throws<WebError>(() => new MusicBrainz(_config, attempts: 1).Get("a")).Message);
    }

    // ---- les pannes, comme les dit urllib

    /// <summary>.NET rouvre lui-même une connexion coupée sans réponse : le serveur les accepte toutes. Il lit chaque demande en entier, car fermer sur des octets non lus est une autre panne sous Windows.</summary>
    [Fact]
    public void AClosedConnectionIsNamed()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        HubConfig config = _config with { WebFake = new Uri($"http://127.0.0.1:{((IPEndPoint)listener.LocalEndpoint).Port}") };
        _ = Task.Run(async () =>
        {
            while (true)
            {
                using TcpClient client = await listener.AcceptTcpClientAsync(TestContext.Current.CancellationToken);
                using var reader = new StreamReader(client.GetStream());

                while (await reader.ReadLineAsync(TestContext.Current.CancellationToken) is { Length: > 0 })
                {
                }
            }
        }, TestContext.Current.CancellationToken);

        Assert.Equal("Remote end closed connection without response", Assert.Throws<WebError>(() => new Tmdb(config, true, attempts: 1).Series("5")).Message);
    }

    /// <summary>Un port de la boucle locale que personne n'écoute.</summary>
    [Fact]
    public void ARefusedConnectionCarriesItsCode()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();
        string said = Assert.Throws<WebError>(() => new Tmdb(_config with { WebFake = new Uri($"http://127.0.0.1:{port}") }, true, attempts: 1).Series("5")).Message;

        Assert.Contains(OperatingSystem.IsWindows() ? "<urlopen error [WinError 10061] " : "<urlopen error [Errno 111] ", said);
        Assert.DoesNotContain(".>", said);
    }

    [Theory]
    [InlineData("a b/é~_.-", "", "a%20b%2F%C3%A9~_.-")]
    [InlineData("a/b", "/", "a/b")]
    public void AddressesAreQuotedLikePython(string text, string safe, string expected) => Assert.Equal(expected, Tmdb.Quote(text, safe));
}
