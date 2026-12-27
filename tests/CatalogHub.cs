using System.Globalization;
using System.Net.Http.Headers;
using System.Text.Json.Nodes;
using MediaHub.Accounts;
using MediaHub.Catalog;
using MediaHub.Data;
using MediaHub.Media;
using MediaHub.Playback;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;

namespace MediaHub.Tests;

/// <summary>Un serveur avec les seules routes demandées du catalogue et quatre bibliothèques vides : films, series, musique, livres. Alice voit tout, Bob ne voit pas « series », Chef est administrateur.</summary>
internal sealed class CatalogHub : IAsyncDisposable
{
    private readonly LocalHub _hub;

    public CatalogHub(Action<IEndpointRouteBuilder> map)
    {
        Database? db = null;
        HubConfig? config = null;
        _hub = new LocalHub(map, services =>
        {
            var plain = (HubConfig)services.Single(x => x.ServiceType == typeof(HubConfig)).ImplementationInstance!;
            config = plain with { TmdbKey = "clé", HasTmdbKey = true, Libraries = [Library("films", "Films", "movies"), Library("series", "Séries", "shows"), Library("musique", "Musique", "music"), Library("livres", "Livres", "books")] };
            db = new Database(plain.DatabasePath);
            services.AddSingleton(config).AddSingleton(db).AddSingleton<DerivedCache>().AddSingleton<SagaFile>().AddSingleton<ProbeCache>().AddSingleton<Images>();

            MediaLibrary Library(string id, string label, string kind) => new(id, label, kind, Directory.CreateDirectory(Path.Combine(plain.Data, "médias", id)).FullName);
        });
        (Db, Config) = (db!, config!);
    }

    public Database Db { get; }
    public HubConfig Config { get; }
    public Account Alice { get; private set; } = null!;
    public Account Bob { get; private set; } = null!;
    public Account Chief { get; private set; } = null!;

    public async Task StartAsync()
    {
        await _hub.StartAsync();
        (Alice, Bob, Chief) = (_hub.Add("alice", "Alice"), _hub.Add("bob", "Bob"), _hub.Add("chef", "Chef", "admin"));
        Db.Execute("INSERT INTO rights(user_id, lib, view, play, download) VALUES('bob', 'series', 0, 0, 0)");
    }

    public ValueTask DisposeAsync() => _hub.DisposeAsync();

    /// <summary>`meta` s'écrit avec des apostrophes à la place des guillemets.</summary>
    public void Item(string id, string library, string type, string meta = "{}", string title = "", string sort = "", string grp = "", string year = "", string genres = "[]", long added = 0, long count = 1) => Db.Execute("INSERT INTO items(id, lib, type, title, sort, letter, grp, year, genres, added, count, meta) VALUES(@1, @2, @3, @4, @5, 'X', @6, @7, @8, @9, @10, @11)", id, library, type, title.Length > 0 ? title : id, sort.Length > 0 ? sort : id, grp, year, Quoted(genres), added, count, Quoted(meta));

    public void Entry(string id, string item, string library, string kind, string meta = "{}", long? season = null, double? number = null, double duration = 100, string? probe = null) => Db.Execute("INSERT INTO entries(id, item_id, lib, rel, kind, title, season, number, duration, size, meta, probe) VALUES(@1, @2, @3, @4, @5, @6, @7, @8, @9, 5, @10, @11)", id, item, library, $"Dossier/{id}.MKV", kind, $"Titre {id}", season, number, duration, Quoted(meta), probe is null ? null : Quoted(probe));

    public void Progress(string account, string entry, double position, bool done, long updated = 1) => Db.Execute("INSERT INTO progress(profile, entry_id, position, duration, done, updated) VALUES(@1, @2, @3, 0, @4, @5)", account, entry, position, done ? 1 : 0, updated);

    public void Opinion(string account, string item, string rating, long updated = 1) => Db.Execute("INSERT INTO ratings(user_id, item_id, rating, updated) VALUES(@1, @2, @3, @4)", account, item, rating, updated);

    public void Keep(string key, string json) => Db.Execute("INSERT OR REPLACE INTO kv(key, value) VALUES(@1, @2)", key, Quoted(json));

    public string? Kept(string key) => Db.One("SELECT value FROM kv WHERE key=@1", x => x.Text("value"), key);

    public Task<HttpResponseMessage> GetAsync(string path, Account? caller = null, params (string Name, string Value)[] headers) => _hub.GetAsync(path, caller ?? Alice, headers);

    public async Task<JsonObject> JsonAsync(string path, Account? caller = null)
    {
        HttpResponseMessage reply = await GetAsync(path, caller);
        Assert.Equal(200, (int)reply.StatusCode);

        return await LocalHub.Json(reply);
    }

    /// <summary>Le statut, puis le motif d'un refus ou la réponse.</summary>
    public async Task<string> SaidAsync(string path, Account? caller = null) => await SaidAsync(await GetAsync(path, caller));

    public async Task<string> PostAsync(string path, string body, Account? caller = null) => await SaidAsync(await _hub.PostAsync(path, Quoted(body), caller ?? Chief));

    /// <summary>Envoie un fichier, en administrateur.</summary>
    public async Task<string> SendAsync(string path, byte[] data)
    {
        using var client = new HttpClient();
        using var request = new HttpRequestMessage(HttpMethod.Post, new Uri(_hub.Address, path)) { Content = new ByteArrayContent(data) };
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _hub.Tokens.Session(Chief));

        return await SaidAsync(await client.SendAsync(request, TestContext.Current.CancellationToken));
    }

    /// <summary>Les identifiants (ou un autre champ) d'une liste de la réponse.</summary>
    public static string Of(JsonNode? list, string field = "id") => string.Join(' ', (list as JsonArray ?? []).Select(x => x![field] switch { null => "null", JsonValue value when value.TryGetValue(out double number) => number.ToString(CultureInfo.InvariantCulture), JsonNode node => node.ToString() }));

    private static async Task<string> SaidAsync(HttpResponseMessage reply)
    {
        JsonObject json = await LocalHub.Json(reply);

        return $"{(int)reply.StatusCode} {(json["error"] is JsonNode error ? (string)error! : json.ToJsonString(Http.Reply.Options))}";
    }

    private static string Quoted(string json) => json.Replace('\'', '"');
}
