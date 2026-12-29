using System.Text.Json.Nodes;
using MediaHub.Accounts;
using MediaHub.Data;
using MediaHub.Inbox;
using MediaHub.Playback;
using MediaHub.Scan;
using Microsoft.Extensions.DependencyInjection;

namespace MediaHub.Tests;

/// <summary>Les routes de la boîte de réception : qui envoie, qui lit, qui supprime. Alice et Bob ont le droit d'envoyer, Eve non.</summary>
public sealed class InboxEndpointsTests : IAsyncLifetime
{
    private const string Forbidden = "403 tu n'as pas le droit d'envoyer des fichiers";
    private const string NoAccount = "403 pas d'envoi sans compte : crée un compte sur le serveur";

    private LocalHub _hub = null!;
    private Database _db = null!;
    private HubConfig _config = null!;

    public async ValueTask InitializeAsync()
    {
        _hub = new LocalHub(x => x.MapInbox(), services =>
        {
            var plain = (HubConfig)services.Single(x => x.ServiceType == typeof(HubConfig)).ImplementationInstance!;
            _config = plain with { Inbox = Path.Combine(plain.Data, "boite"), InboxKeepFree = 0 };
            _db = new Database(_config.DatabasePath);
            services.AddSingleton(_config).AddSingleton(_db).AddSingleton(new InboxStore(_config, _db)).AddSingleton(new Activity(TimeProvider.System));
        });
        await _hub.StartAsync();
    }

    public ValueTask DisposeAsync() => _hub.DisposeAsync();

    [Fact]
    public async Task AFileIsSentThenListed()
    {
        Accounts();
        Assert.Equal("""201 {"name": "film.mkv", "size": 6, "account": "Alice", "dir": "a/b"}""", await SendAsync("?name=film.mkv&dir=a/b", "abcdef", "alice"));
        await SendAsync("?name=autre.mkv", "abc", "bob");

        JsonObject mine = await ListAsync("?mine=1", "alice");
        Assert.Equal((6, InboxNames.Extensions.Length, """[{"account": "Alice", "dir": "a/b", "name": "film.mkv", "size": 6, "user": "Alice", "deleted": false}]"""), ((int)mine["used"]!, mine["extensions"]!.AsArray().Count, Files(mine)));

        _db.Execute("DELETE FROM users WHERE id='bob'");
        DateTime sent = DateTime.UtcNow;

        foreach (string file in Directory.EnumerateFiles(_config.Inbox, "*", SearchOption.AllDirectories))
            File.SetLastWriteTimeUtc(file, sent);        // les deux envois peuvent tomber dans deux secondes : à la même date, l'ordre est celui des comptes

        JsonObject all = await ListAsync("", "chef");
        Assert.Equal("""[{"account": "Alice", "dir": "a/b", "name": "film.mkv", "size": 6, "user": "Alice", "deleted": false}, {"account": "Bob", "dir": "", "name": "autre.mkv", "size": 3, "user": "Bob", "deleted": true}]""", Files(all));
        Assert.Null(all["used"]);
        Assert.InRange((long)all["files"]![0]!["date"]!, DateTimeOffset.UtcNow.ToUnixTimeSeconds() - 60, DateTimeOffset.UtcNow.ToUnixTimeSeconds() + 1);
    }

    [Fact]
    public async Task TheNewestFileComesFirst()
    {
        Accounts();
        await SendAsync("?name=a.mkv", "a", "alice");
        await SendAsync("?name=z.mkv", "z", "alice");
        await SendAsync("?name=b.mkv", "b", "bob");
        DateTime now = DateTime.UtcNow;

        foreach ((string name, int age) in new[] { ("a.mkv", 60), ("z.mkv", 120), ("b.mkv", 0) })
            File.SetLastWriteTimeUtc(Directory.EnumerateFiles(_config.Inbox, name, SearchOption.AllDirectories).Single(), now.AddSeconds(-age));

        JsonArray files = (await ListAsync("", "chef"))["files"]!.AsArray();
        long seconds = (long)Math.Floor((now - DateTime.UnixEpoch).TotalSeconds);
        Assert.Equal(["b.mkv 0", "a.mkv 60", "z.mkv 120"], files.Select(x => $"{x!["name"]} {seconds - (long)x["date"]!}"));
    }

    [Fact]
    public async Task SendingNeedsTheRight()
    {
        Assert.Equal((NoAccount, NoAccount), (await SendAsync("?name=a.mkv", "x"), await SaidAsync(await _hub.GetAsync("/api/inbox?mine=1"))));
        Accounts();

        Assert.Equal((Forbidden, Forbidden, Forbidden), (await SendAsync("?name=a.mkv", "x", "eve"), await SaidAsync(await _hub.GetAsync("/api/inbox?mine=1", Who("eve"))), await DeleteAsync("Alice/a.mkv", "eve")));
        Assert.Equal(("403 réservé à l'administrateur", "403 réservé à l'administrateur"), (await SaidAsync(await _hub.GetAsync("/api/inbox", Who("alice"))), await SaidAsync(await _hub.GetAsync("/api/inbox/Alice/a.mkv", Who("alice")))));
        Assert.StartsWith("201 ", await SendAsync("?name=a.mkv", "x", "chef"));
    }

    /// <summary>La taille doit être annoncée, et un refus n'attend pas le corps.</summary>
    [Fact]
    public async Task AFileSaysItsSize()
    {
        Accounts();

        Assert.Equal(("411 Content-Length obligatoire", "400 fichier vide"), (await SendAsync("?name=a.mkv", "x", "alice", ("Transfer-Encoding", "chunked")), await SendAsync("?name=a.mkv", "", "alice")));
        Assert.StartsWith("415 ", await SendAsync("?name=a.exe", "x", "alice"));
        Assert.StartsWith("400 ", await SendAsync("", "x", "alice"));
        Assert.Equal("[]", Files(await ListAsync("", "chef")));
    }

    [Fact]
    public async Task TheAdministratorDownloadsAFile()
    {
        Accounts();
        await SendAsync("?name=l'été 1.mkv&dir=a/b", "abcdef", "alice");
        HttpResponseMessage reply = await _hub.GetAsync("/api/inbox/Alice/l'%C3%A9t%C3%A9%201.mkv?dir=a/b", Who("chef"), ("Range", "bytes=1-2"));

        Assert.Equal((206, "bc", "application/octet-stream", "attachment; filename*=UTF-8''l%27%C3%A9t%C3%A9%201.mkv", "nosniff", "no-store, private"), ((int)reply.StatusCode, await reply.Content.ReadAsStringAsync(TestContext.Current.CancellationToken), $"{reply.Content.Headers.ContentType}", $"{reply.Content.Headers.ContentDisposition}", reply.Headers.GetValues("X-Content-Type-Options").Single(), $"{reply.Headers.CacheControl}"));
        Assert.StartsWith("404 ", await SaidAsync(await _hub.GetAsync("/api/inbox/Alice/l'%C3%A9t%C3%A9%201.mkv", Who("chef"))));
    }

    [Fact]
    public async Task AFileIsRemovedByItsOwnerOrTheAdministrator()
    {
        Accounts();

        foreach (string name in new[] { "un.mkv", "deux.mkv" })
            await SendAsync($"?name={name}&dir=a", "x", "alice");

        Assert.Equal("403 ce fichier n'est pas à toi", await DeleteAsync("Alice/un.mkv?dir=a", "bob"));
        Assert.StartsWith("404 ", await DeleteAsync("Alice/un.mkv", "alice"));
        Assert.Equal(("""200 {"ok": true}""", """200 {"ok": true}"""), (await DeleteAsync("Alice/un.mkv?dir=a", "alice"), await DeleteAsync("Alice/deux.mkv?dir=a", "chef")));
        Assert.Equal("[]", Files(await ListAsync("", "chef")));
    }

    private void Accounts()
    {
        _hub.Add("chef", "Chef", "admin");

        foreach (string name in new[] { "Alice", "Bob", "Eve" })
            _hub.Add(name.ToLowerInvariant(), name);

        _db.Execute("UPDATE users SET can_upload=1 WHERE id IN ('alice', 'bob')");
    }

    private Account? Who(string? id) => id is null ? null : _hub.Accounts.Find(id);

    private async Task<string> SendAsync(string query, string body, string? caller = null, params (string Name, string Value)[] headers) => await SaidAsync(await _hub.PostAsync($"/api/inbox{query}", body, Who(caller), headers));

    private async Task<string> DeleteAsync(string file, string caller) => await SaidAsync(await _hub.SendAsync(HttpMethod.Delete, $"/api/inbox/{file}", null, Who(caller), []));

    private async Task<JsonObject> ListAsync(string query, string caller) => await LocalHub.Json(await _hub.GetAsync($"/api/inbox{query}", Who(caller)));

    /// <summary>Les fichiers d'une liste, sans leur date.</summary>
    private static string Files(JsonObject listing)
    {
        JsonNode files = listing["files"]!.DeepClone();

        foreach (JsonNode? file in files.AsArray())
            file!.AsObject().Remove("date");

        return StoredJson.Dump(files);
    }

    private static async Task<string> SaidAsync(HttpResponseMessage reply)
    {
        JsonObject json = await LocalHub.Json(reply);

        return $"{(int)reply.StatusCode} {(json["error"] is JsonNode error ? (string)error! : StoredJson.Dump(json))}";
    }
}
