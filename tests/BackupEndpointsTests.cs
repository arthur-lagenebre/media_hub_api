using System.IO.Compression;
using System.Net;
using System.Text.Json.Nodes;
using MediaHub.Accounts;
using MediaHub.Backup;
using MediaHub.Playback;
using Microsoft.Extensions.DependencyInjection;

namespace MediaHub.Tests;

/// <summary>GET /api/backup sur un vrai serveur : qui peut télécharger l'archive, ce qu'elle contient, et que rien ne reste dans HUB_DATA ensuite.</summary>
public sealed class BackupEndpointsTests : IAsyncLifetime
{
    private const string Route = "/api/backup";

    private readonly OpeningClock _clock = new();
    private readonly Activity _activity;
    private readonly LocalHub _hub;
    private Account _chef = null!;

    public BackupEndpointsTests()
    {
        _activity = new Activity(_clock);
        _hub = new LocalHub(x => x.MapBackup(), x => x.AddSingleton(_activity));
    }

    private string[] WorkFolders => Directory.GetDirectories(_hub.Data, ".sauvegarde-*");

    public async ValueTask InitializeAsync()
    {
        await _hub.StartAsync();
        _chef = _hub.Add("chef", "Chef", "admin");
    }

    public ValueTask DisposeAsync() => _hub.DisposeAsync();

    [Fact]
    public async Task TheAdministratorDownloadsAnArchiveThatCanBeRestored()
    {
        Put("posters/a.jpg", [1, 2, 3]);

        HttpResponseMessage reply = await _hub.GetAsync(Route, _chef);

        Assert.Equal(HttpStatusCode.OK, reply.StatusCode);
        string archive = Path.Combine(_hub.Data, "recue.zip"), copy = Path.Combine(_hub.Data, "copie");
        await File.WriteAllBytesAsync(archive, await Body(reply), TestContext.Current.CancellationToken);
        Assert.Equal(2, HubBackup.Restore(archive, Path.Combine(copy, "hub.db"), copy, false).Files);
        Assert.Equal([1, 2, 3], await File.ReadAllBytesAsync(Path.Combine(copy, "posters", "a.jpg"), TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task TheReplyIsAFileThatNoCacheKeeps()
    {
        HttpResponseMessage reply = await _hub.GetAsync(Route, _chef);

        Assert.Equal("application/zip", reply.Content.Headers.ContentType!.ToString());
        Assert.Matches($@"^attachment; filename\*=UTF-8''media_hub-{HubInfo.Version.Replace(".", "\\.")}-\d{{8}}-\d{{6}}\.zip$", reply.Content.Headers.GetValues("Content-Disposition").Single());
        Assert.Equal(["no-store", "private"], reply.Headers.GetValues("Cache-Control").Single().Split(", ").Order());
        Assert.Equal("nosniff", reply.Headers.GetValues("X-Content-Type-Options").Single());
        Assert.Equal((await Body(reply)).Length, reply.Content.Headers.ContentLength);
    }

    [Fact]
    public async Task OnlyTheAdministratorCanAsk()
    {
        await LocalHub.Refused(HttpStatusCode.Forbidden, "réservé à l'administrateur", await _hub.GetAsync(Route, _hub.Add("lea", "Léa")));
        Assert.Equal(HttpStatusCode.Unauthorized, (await _hub.GetAsync(Route)).StatusCode);
        Assert.Equal(HttpStatusCode.MethodNotAllowed, (await _hub.PostAsync(Route, "{}", _chef)).StatusCode);

        Assert.Empty(WorkFolders);
        Assert.Empty(Transfers());
    }

    [Fact]
    public async Task AnyoneCanAskWhileThereIsNoAccount()
    {
        await using var open = new LocalHub(x => x.MapBackup(), x => x.AddSingleton(new Activity(TimeProvider.System)));
        await open.StartAsync();

        Assert.Equal(HttpStatusCode.OK, (await open.GetAsync(Route)).StatusCode);
    }

    [Fact]
    public async Task NothingIsLeftOnTheServer()
    {
        string[] before = Entries();

        await _hub.GetAsync(Route, _chef);

        await Eventually(() => WorkFolders.Length == 0);
        Assert.Equal(before, Entries());
    }

    [Fact]
    public async Task TheDownloadIsListedInTheActivity()
    {
        HttpResponseMessage reply = await _hub.GetAsync(Route, _chef, ("User-Agent", "VLC/3.0"));

        await Eventually(() => (int)Transfers().Single()!["connections"]! == 0);
        JsonNode line = Transfers().Single()!;
        Assert.Equal(("Chef", "backup", "", "local", "VLC 3"), ((string)line["user"]!, (string)line["kind"]!, (string)line["library"]!, (string)line["origin"]!, (string)line["agent"]!));
        Assert.EndsWith("''" + (string)line["title"]!, reply.Content.Headers.GetValues("Content-Disposition").Single());
        Assert.Equal(reply.Content.Headers.ContentLength, (long)line["bytes"]!);
    }

    /// <summary>Relancer le serveur pendant la construction de l'archive la couperait : elle doit déjà se voir.</summary>
    [Fact]
    public async Task TheDownloadIsListedBeforeTheArchiveIsBuilt()
    {
        List<string> found = [];
        _clock.Read = () => found.AddRange(WorkFolders.Select(x => $"{Directory.GetFileSystemEntries(x).Length} fichier"));

        await _hub.GetAsync(Route, _chef);

        Assert.Equal("0 fichier", found[0]);
    }

    [Fact]
    public async Task APartOfTheArchiveCanBeAsked()
    {
        HttpResponseMessage reply = await _hub.GetAsync(Route, _chef, ("Range", "bytes=0-1"));

        Assert.Equal(HttpStatusCode.PartialContent, reply.StatusCode);
        Assert.Equal("PK"u8.ToArray(), await Body(reply));
        Assert.StartsWith("bytes 0-1/", reply.Content.Headers.GetValues("Content-Range").Single());
    }

    [Theory]
    [InlineData("HEAD", null, 200)]
    [InlineData("GET", "bytes=999999999-", 416)]
    public async Task ARequestWithoutAnyByteSentLeavesNoTrace(string method, string? range, int status)
    {
        HttpResponseMessage reply = await _hub.SendAsync(new HttpMethod(method), Route, null, _chef, range is null ? [] : [("Range", range)]);

        Assert.Equal(status, (int)reply.StatusCode);
        Assert.Equal("application/zip", reply.Content.Headers.ContentType!.ToString());
        Assert.Empty(await Body(reply));
        await Eventually(() => WorkFolders.Length == 0 && Transfers().Count == 0);
    }

    [Fact]
    public async Task TheHeadersOfAHeadGiveTheSize() => Assert.True((await _hub.SendAsync(HttpMethod.Head, Route, null, _chef, [])).Content.Headers.ContentLength > 0);

    /// <summary>Le message du système nomme le fichier, mais pas le dossier du serveur.</summary>
    [Fact]
    public async Task AFileThatCannotBeReadStopsTheBackup()
    {
        Put("posters/a.jpg", [1]);
        using FileStream held = new(Path.Combine(_hub.Data, "posters", "a.jpg"), FileMode.Open, FileAccess.ReadWrite, FileShare.None);

        HttpResponseMessage reply = await _hub.GetAsync(Route, _chef);

        string error = (string)(await LocalHub.Json(reply))["error"]!;
        Assert.Equal(HttpStatusCode.InternalServerError, reply.StatusCode);
        Assert.StartsWith("sauvegarde impossible : ", error);
        Assert.Contains("a.jpg", error);
        Assert.DoesNotContain(_hub.Data, error);
        Assert.Null(reply.Content.Headers.ContentDisposition);
        await Eventually(() => WorkFolders.Length == 0 && Transfers().Count == 0);
    }

    [Fact]
    public async Task AMissingBaseIsSaid()
    {
        string elsewhere = Path.Combine(_hub.Data, "ailleurs");
        Directory.CreateDirectory(elsewhere);
        await using var hub = new LocalHub(x => x.MapBackup(), x => x.AddSingleton(_activity).AddSingleton(new HubConfig([], elsewhere, IPAddress.Loopback, 0, false)));
        await hub.StartAsync();

        await LocalHub.Refused(HttpStatusCode.InternalServerError, $"sauvegarde impossible : pas de base à sauvegarder : …{Path.DirectorySeparatorChar}hub.db n'existe pas", await hub.GetAsync(Route));

        await Eventually(() => Directory.GetFileSystemEntries(elsewhere).Length == 0 && Transfers().Count == 0);
    }

    [Fact]
    public async Task AClientThatLeavesFreesTheArchive()
    {
        byte[] large = new byte[40 << 20];
        Put("posters/grand.jpg", large);

        using (HttpResponseMessage reply = await _hub.SendAsync(HttpMethod.Get, Route, null, _chef, [], HttpCompletionOption.ResponseHeadersRead))
        {
            Assert.Equal(HttpStatusCode.OK, reply.StatusCode);
            Assert.Single(WorkFolders);
            Assert.Equal(1, (int)Transfers().Single()!["connections"]!);
        }

        await Eventually(() => WorkFolders.Length == 0 && (Transfers().Count == 0 || (int)Transfers().Single()!["connections"]! == 0));
    }

    [Fact]
    public async Task TwoBackupsAtOnceDoNotDisturbEachOther()
    {
        HttpResponseMessage[] replies = await Task.WhenAll(_hub.GetAsync(Route, _chef), _hub.GetAsync(Route, _chef));

        foreach (HttpResponseMessage reply in replies)
        {
            using var zip = new ZipArchive(new MemoryStream(await Body(reply)));
            Assert.Equal(["manifest.json", "hub.db"], zip.Entries.Select(x => x.FullName));
        }

        await Eventually(() => WorkFolders.Length == 0);
    }

    private static Task<byte[]> Body(HttpResponseMessage reply) => reply.Content.ReadAsByteArrayAsync(TestContext.Current.CancellationToken);

    private string[] Entries() => [.. Directory.GetFileSystemEntries(_hub.Data).Select(x => Path.GetFileName(x)).Where(x => !x.StartsWith("hub.db-", StringComparison.Ordinal)).Order(StringComparer.Ordinal)];

    private JsonArray Transfers() => _activity.Report().Transfers;

    private void Put(string name, byte[] content)
    {
        string path = Path.Combine(_hub.Data, name);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllBytes(path, content);
    }

    /// <summary>Le serveur range après avoir répondu : le client peut arriver un peu avant.</summary>
    private static async Task Eventually(Func<bool> condition)
    {
        for (int i = 0; i < 200 && !condition(); i++)
            await Task.Delay(50, TestContext.Current.CancellationToken);

        Assert.True(condition());
    }

    /// <summary>L'heure du système, qui prévient quand l'activité la demande.</summary>
    private sealed class OpeningClock : TimeProvider
    {
        public Action? Read { get; set; }

        public override DateTimeOffset GetUtcNow()
        {
            Read?.Invoke();

            return base.GetUtcNow();
        }
    }
}
