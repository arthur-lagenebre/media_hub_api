using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using MediaHub.Accounts;
using MediaHub.Catalog;
using MediaHub.Data;
using MediaHub.Jobs;
using MediaHub.Media;
using MediaHub.Scan;
using Microsoft.Extensions.DependencyInjection;

namespace MediaHub.Tests;

/// <summary>Les routes des tâches de fond sur un vrai serveur : qui y a droit, ce que chaque corps lance, et ce qui est refusé.</summary>
public sealed class JobEndpointsTests : IAsyncLifetime
{
    private const string Unknown = "404 bibliothèque inconnue";
    private const string Reserved = "403 réservé à l'administrateur";

    private readonly ManualResetEventSlim _gate = new();
    private readonly LocalHub _hub;
    private HubConfig _config = null!;
    private Database _db = null!;
    private DerivedCache _cache = null!;
    private JobQueue _jobs = null!;
    private Account? _chef;
    private Account? _bob;

    public JobEndpointsTests() => _hub = new LocalHub(x => x.MapJobs(), Configure);

    public async ValueTask InitializeAsync()
    {
        await _hub.StartAsync();
        _chef = _hub.Add("chef", "Chef", "admin");
        _bob = _hub.Add("bob", "Bob");
    }

    /// <summary>La file se vide avant que son dossier disparaisse.</summary>
    public async ValueTask DisposeAsync()
    {
        _gate.Set();
        Idle();
        _cache.Dispose();
        await _hub.DisposeAsync();
    }

    // ---- droits

    [Fact]
    public async Task OnlyTheAdministratorStartsAnything()
    {
        foreach (string route in new[] { "scan", "library/films/label", "library/nulle/label", "images/refresh", "cleanup" })
        {
            Assert.Equal(Reserved, await PostAsync(route, "{}", _bob));
            Assert.StartsWith("401 ", await PostAsync(route, "{}", null));
        }

        Assert.Empty(_jobs.Snapshot());
    }

    // ---- liste

    /// <summary>Tout compte sait si le serveur est occupé ; le journal, qui montre des chemins, est réservé à l'administrateur.</summary>
    [Fact]
    public async Task TheLogIsForTheAdministratorOnly()
    {
        Assert.Equal("""200 {"jobs":[],"busy":false}""", await GetAsync("", _bob));

        _jobs.Submit("a", log => { log("une ligne"); return new JsonObject { ["found"] = 1 }; });
        Idle();

        JsonObject job = Job(await GetAsync("", _bob));
        Assert.Equal(("a", "done", "1", false), ((string)job["label"]!, (string)job["status"]!, $"{job["result"]!["found"]}", job.ContainsKey("log")));
        Assert.False(Job(await GetAsync("?log=0", _bob)).ContainsKey("log"));
        Assert.False(Job(await GetAsync("?log=true", _bob)).ContainsKey("log"));

        Assert.Equal(Reserved, await GetAsync("?log=1", _bob));
        Assert.Equal("""["une ligne"]""", StoredJson.Dump(Job(await GetAsync("?log=1", _chef))["log"]));
        Assert.StartsWith("401 ", await GetAsync("", null));
    }

    [Fact]
    public async Task TheListSaysWhenTheServerIsBusy()
    {
        Hold();
        Assert.EndsWith("\"busy\":true}", await GetAsync("", _bob));
    }

    // ---- scan

    [Theory]
    [InlineData("""{"lib": "films"}""", "Mise à jour · Films")]
    [InlineData("""{"lib": "series"}""", "Mise à jour · Séries")]
    [InlineData("{}", "Mise à jour · tout")]
    [InlineData("""{"lib": ""}""", "Mise à jour · tout")]
    [InlineData("""{"lib": null}""", "Mise à jour · tout")]
    [InlineData("""{"lib": 0}""", "Mise à jour · tout")]
    [InlineData("", "Mise à jour · tout")]
    [InlineData("[]", "Mise à jour · tout")]
    public async Task AScanIsQueued(string body, string label)
    {
        Hold();
        string answer = await PostAsync("scan", body, _chef);

        Assert.StartsWith($$"""202 {"job":{"id":2,"label":"{{label}}","status":"waiting","queued":""", Plain(answer));
        Assert.Equal(answer, await PostAsync("scan", body, _chef));
        Assert.Equal(2, _jobs.Snapshot().Count);
    }

    [Theory]
    [InlineData("\"nulle\"")]
    [InlineData("\"Films\"")]
    [InlineData("5")]
    [InlineData("true")]
    [InlineData("[\"films\"]")]
    public async Task AnUnknownLibraryIsNotScanned(string library)
    {
        Assert.Equal(Unknown, await PostAsync("scan", $$"""{"lib": {{library}}}""", _chef));
        Assert.Empty(_jobs.Snapshot());
    }

    // ---- nettoyage

    /// <summary>Sans un `apply` vrai, rien n'est effacé.</summary>
    [Theory]
    [InlineData("""{"apply": true}""", true)]
    [InlineData("""{"apply": 1}""", true)]
    [InlineData("""{"apply": false}""", false)]
    [InlineData("""{"apply": null}""", false)]
    [InlineData("""{"apply": 0}""", false)]
    [InlineData("{}", false)]
    [InlineData("", false)]
    [InlineData("""{"apply": true""", false)]
    public async Task TheCleanupErasesOnlyWhenAsked(string body, bool erases)
    {
        string junk = Path.Combine(_config.Libraries[0].Path, "Thumbs.db");
        await File.WriteAllTextAsync(junk, "x", TestContext.Current.CancellationToken);
        string answer = await PostAsync("cleanup", body, _chef);
        Idle();

        Assert.StartsWith($$"""202 {"job":{"id":1,"label":"Fichiers parasites · {{(erases ? "Nettoyage" : "Compter")}}",""", Plain(answer));
        Assert.Equal(!erases, File.Exists(junk));
    }

    // ---- libellé

    [Fact]
    public async Task ALibraryIsRenamedThenGivenItsNameBack()
    {
        Assert.Equal("""200 {"id":"films","label":"Cinéma","default_label":"Films","kind":"movies"}""", Plain(await PostAsync("library/films/label", """{"label": " Cinéma "}""", _chef)));
        Assert.Equal("Cinéma", LibraryLabels.Shown(_db, _config.Libraries[0]));

        foreach (string body in new[] { "{}", """{"label": null}""", """{"label": ""}""" })
        {
            LibraryLabels.Rename(_db, _config.Libraries, _config.Libraries[0], "Cinéma");
            Assert.Equal("""200 {"id":"films","label":"Films","default_label":"Films","kind":"movies"}""", await PostAsync("library/films/label", body, _chef));
        }
    }

    /// <summary>Un corps illisible ne rétablit pas le nom d'origine : il est refusé, et le nom choisi reste.</summary>
    [Theory]
    [InlineData("", "400 le corps doit être un objet JSON")]
    [InlineData("[]", "400 le corps doit être un objet JSON")]
    [InlineData("{", "400 le corps doit être un objet JSON")]
    [InlineData("""{"label": 5}""", "400 le libellé doit être un texte")]
    [InlineData("""{"label": "SERIES"}""", "400 « Séries » est déjà le nom d'une autre bibliothèque")]
    public async Task ARefusedNameChangesNothing(string body, string refusal)
    {
        LibraryLabels.Rename(_db, _config.Libraries, _config.Libraries[0], "Cinéma");

        Assert.Equal(refusal, await PostAsync("library/films/label", body, _chef));
        Assert.Equal("Cinéma", LibraryLabels.Shown(_db, _config.Libraries[0]));
    }

    [Fact]
    public async Task AnUnknownLibraryIsNotRenamed()
    {
        Assert.Equal(Unknown, await PostAsync("library/nulle/label", "", _chef));
        Assert.StartsWith("404", await PostAsync("library/a.b/label", "{}", _chef));
        Assert.StartsWith("404", await PostAsync("library/é b/label", "{}", _chef));
    }

    // ---- images

    [Fact]
    public async Task TheImagesOfOneLibraryAreForgotten()
    {
        string films = Image("films"), series = Image("series");

        Assert.Equal("""200 {"ok":true,"removed":1}""", await PostAsync("images/refresh", """{"lib": "films"}""", _chef));
        Assert.Equal((false, true), (File.Exists(films), File.Exists(series)));
        Assert.Equal("""200 {"ok":true,"removed":0}""", await PostAsync("images/refresh", """{"lib": "films"}""", _chef));
    }

    [Theory]
    [InlineData("{}")]
    [InlineData("")]
    [InlineData("""{"lib": ""}""")]
    [InlineData("""{"lib": null}""")]
    [InlineData("""{"lib": 5}""")]
    [InlineData("""{"lib": "nulle"}""")]
    [InlineData("""{"lib": ["films"]}""")]
    public async Task WithoutAKnownLibraryNoImageIsForgotten(string body)
    {
        string films = Image("films");

        Assert.Equal(Unknown, await PostAsync("images/refresh", body, _chef));
        Assert.True(File.Exists(films));
    }

    // ---- outils

    private void Configure(IServiceCollection services)
    {
        var plain = (HubConfig)services.Single(x => x.ServiceType == typeof(HubConfig)).ImplementationInstance!;
        MediaLibrary Library(string id, string label, string kind) => new(id, label, kind, Directory.CreateDirectory(Path.Combine(plain.Data, "srv", label)).FullName);

        _config = plain with { Libraries = [Library("films", "Films", "movies"), Library("series", "Séries", "shows")] };
        _db = new Database(_config.DatabasePath);
        _cache = new DerivedCache(_db);
        _jobs = new JobQueue(_config, _db, new DiscordBot(_config), new SagaFile(_config), _cache);
        services.AddSingleton(_config).AddSingleton(_db).AddSingleton(_jobs).AddSingleton<Images>();
    }

    /// <summary>Tient la file occupée jusqu'à la fin de l'essai.</summary>
    private void Hold()
    {
        Job job = _jobs.Submit("attente", _ => { _gate.Wait(TimeSpan.FromSeconds(20)); return null; });
        Assert.True(SpinWait.SpinUntil(() => job.Status == "running", TimeSpan.FromSeconds(20)));
    }

    private void Idle() => Assert.True(SpinWait.SpinUntil(() => _jobs.Snapshot().All(x => x!["ended"] is not null), TimeSpan.FromSeconds(20)), "la file ne se vide pas");

    /// <summary>Un film de cette bibliothèque dont le cache dit qu'il n'a pas d'image ; rend cette marque.</summary>
    private string Image(string library)
    {
        _db.Execute("INSERT INTO items(id, lib, type, title, sort) VALUES(@1, @1, 'movie', 'x', 'x')", library);
        _db.Execute("INSERT INTO entries(id, item_id, lib, rel, kind, size, mtime) VALUES(@1, @1, @1, 'x.mkv', 'video', 5, 1)", library);
        string folder = Directory.CreateDirectory(Path.Combine(_config.Data, "img")).FullName;
        string mark = Path.Combine(folder, $"{Convert.ToHexStringLower(SHA1.HashData(Encoding.UTF8.GetBytes($"entry:{library}|5|1|0")))[..24]}.none");
        File.WriteAllText(mark, string.Empty);

        return mark;
    }

    private static JsonObject Job(string answer) => JsonNode.Parse(answer[4..])!["jobs"]!.AsArray().Single()!.AsObject();

    /// <summary>Les accents tels quels, quelle que soit la façon dont la réponse les écrit.</summary>
    private static string Plain(string answer) => Regex.Replace(answer, @"\\u([0-9a-fA-F]{4})", x => $"{(char)Convert.ToInt32(x.Groups[1].Value, 16)}");

    private async Task<string> GetAsync(string query, Account? caller) => await SaidAsync(await _hub.GetAsync($"/api/jobs{query}", caller));

    private async Task<string> PostAsync(string route, string body, Account? caller) => await SaidAsync(await _hub.PostAsync($"/api/{route}", body, caller));

    /// <summary>« statut corps », ou « statut message » pour un refus.</summary>
    private static async Task<string> SaidAsync(HttpResponseMessage reply)
    {
        string body = await reply.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);

        return $"{(int)reply.StatusCode} {(reply.IsSuccessStatusCode || body.Length == 0 ? body : JsonNode.Parse(body)!["error"]!.GetValue<string>())}";
    }
}
