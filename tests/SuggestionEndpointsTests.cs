using System.Text.Json.Nodes;
using MediaHub.Accounts;
using MediaHub.Data;
using MediaHub.Playback;
using MediaHub.Scan;
using MediaHub.Suggestions;
using Microsoft.Extensions.DependencyInjection;

namespace MediaHub.Tests;

/// <summary>Les idées et les signalements : ce qu'un compte envoie, ce qu'il relit, ce que l'administrateur en fait. Bob ne voit pas la bibliothèque « cachée ».</summary>
public sealed class SuggestionEndpointsTests : IAsyncLifetime
{
    private const string BadCategory = "400 catégorie inconnue (evolution, improvement, bug ou other)";
    private const string BadStatus = "400 statut inconnu (new, planned, done ou declined)";
    private const string BadCause = "400 la cause est obligatoire (image, sound, subtitles, playback ou other)";

    private readonly Activity _activity = new(TimeProvider.System);
    private LocalHub _hub = null!;
    private Database _db = null!;
    private Account _chief = null!;
    private Account _alice = null!;
    private Account _bob = null!;

    public async ValueTask InitializeAsync()
    {
        _hub = new LocalHub(x => x.MapSuggestions(), services =>
        {
            var plain = (HubConfig)services.Single(x => x.ServiceType == typeof(HubConfig)).ImplementationInstance!;
            _db = new Database(plain.DatabasePath);
            services.AddSingleton(plain with { Libraries = [new MediaLibrary("films", "Films", "movies", ""), new MediaLibrary("cachée", "Cachée", "movies", "")] }).AddSingleton(_db).AddSingleton(new SuggestionStore(_db)).AddSingleton(_activity);
        });
        await _hub.StartAsync();
        (_chief, _alice, _bob) = (_hub.Add("chef", "Chef", "admin"), _hub.Add("alice", "Alice"), _hub.Add("bob", "Bob"));
        _db.Execute("INSERT INTO rights(user_id, lib, view, play, download) VALUES('bob', 'cachée', 0, 0, 0)");
        _db.Execute("INSERT INTO items(id, lib, type, title, sort) VALUES('f', 'films', 'movie', 'Un film', 'x'), ('c', 'cachée', 'movie', 'Caché', 'x')");
        _db.Execute("INSERT INTO entries(id, item_id, lib, rel, kind, title) VALUES('e1', 'f', 'films', '1', 'video', 'Partie 1'), ('e2', 'f', 'films', '2', 'video', 'Partie 2'), ('ec', 'c', 'cachée', 'c', 'video', 'x')");
    }

    public ValueTask DisposeAsync() => _hub.DisposeAsync();

    // ---- envoyer

    [Fact]
    public async Task AnIdeaIsSent()
    {
        Assert.Equal("""201 {"id": 1, "category": "evolution", "text": "Une idée", "status": "new", "reply": "", "item": "", "entry": "", "cause": "", "subject": ""}""", await SendAsync("""{"category": "evolution", "text": " Une idée\n", "cause": "sound"}"""));
        await SendAsync("""{"category": "bug", "text": "Autre"}""", _bob);

        Assert.Equal(["1"], await IdsAsync("?mine=1", _alice));
        Assert.Equal(["2", "1"], await IdsAsync("", _chief));
    }

    [Theory]
    [InlineData("{}", BadCategory)]
    [InlineData("""{"category": "autre", "text": "x"}""", BadCategory)]
    [InlineData("""{"category": 5, "text": "x"}""", BadCategory)]
    [InlineData("""{"category": "other"}""", "400 le texte est vide")]
    [InlineData("""{"category": "other", "text": " \n"}""", "400 le texte est vide")]
    [InlineData("""{"category": "other", "text": 5}""", "400 texte : un texte est attendu")]
    [InlineData("""{"item": "f"}""", BadCause)]
    [InlineData("""{"item": "f", "cause": "autre"}""", BadCause)]
    [InlineData("""{"item": "f", "cause": 5}""", BadCause)]
    [InlineData("""{"item": 5, "cause": "sound"}""", "400 item : un identifiant est attendu")]
    [InlineData("""{"item": "f", "entry": 5, "cause": "sound"}""", "400 entry : un identifiant est attendu")]
    [InlineData("""{"item": "f", "entry": "ec", "cause": "sound"}""", "400 ce fichier n'est pas dans cet élément")]
    [InlineData("""{"item": "x", "cause": "sound"}""", "404 élément inconnu")]
    [InlineData("""{"item": "c", "cause": "sound"}""", "404 élément inconnu")]
    public async Task AWrongSuggestionIsRefused(string body, string expected)
    {
        Assert.Equal(expected, await SendAsync(body, _bob));
        Assert.Empty(await IdsAsync("", _chief));
    }

    [Fact]
    public async Task TextsHaveALimit()
    {
        string longest = string.Concat(Enumerable.Repeat("\U0001F600", 999)) + "a";

        Assert.StartsWith("201 ", await SendAsync(new JsonObject { ["category"] = "other", ["text"] = $" {longest} " }.ToJsonString()));
        Assert.Equal("400 texte trop long (1000 caractères au plus)", await SendAsync(new JsonObject { ["category"] = "other", ["text"] = longest + "a" }.ToJsonString()));
        Assert.StartsWith("200 ", await StatusAsync(1, new JsonObject { ["status"] = "done", ["reply"] = new string('a', 500) }.ToJsonString()));
        Assert.Equal("400 réponse trop longue (500 caractères au plus)", await StatusAsync(1, new JsonObject { ["status"] = "done", ["reply"] = new string('a', 501) }.ToJsonString()));
    }

    /// <summary>Un signalement garde le titre et la dernière décision de lecture du compte, que seul l'administrateur lit.</summary>
    [Fact]
    public async Task AReportNamesItsTitle()
    {
        _activity.Decide(new Activity.TransferSource("alice", "Alice", "127.0.0.1", "test", null), "tv", "e2", "x", null, "direct", ["une raison"]);

        Assert.Equal("""201 {"id": 1, "category": "bug", "text": "", "status": "new", "reply": "", "item": "f", "entry": "", "cause": "sound", "subject": "Un film", "link": {"item": "f"}}""", await SendAsync("""{"item": "f", "cause": "sound", "category": "other"}"""));
        Assert.Equal("""201 {"id": 2, "category": "bug", "text": "Muet", "status": "new", "reply": "", "item": "f", "entry": "e1", "cause": "image", "subject": "Un film · Partie 1", "link": {"item": "f", "entry": "e1"}}""", await SendAsync("""{"item": "f", "entry": "e1", "cause": "image", "text": "Muet"}"""));

        JsonArray all = await ListAsync("", _chief);
        Assert.Null(all[0]!["context"]);
        Assert.Equal(("tv", "direct", "une raison"), ((string)all[1]!["context"]!["device"]!, (string)all[1]!["context"]!["mode"]!, (string)all[1]!["context"]!["why"]![0]!));
        Assert.Equal("""{"id": "alice", "name": "Alice"}""", StoredJson.Dump(all[1]!["user"]));
        Assert.False((await ListAsync("?mine=1", _alice))[0]!.AsObject().ContainsKey("user"));
    }

    [Fact]
    public void ALongSubjectIsCut() => Assert.Equal((new string('a', 200), new string('a', 198) + " ·", "a"), (SuggestionStore.SubjectOf(new string('a', 201), ""), SuggestionStore.SubjectOf(new string('a', 198), "b"), SuggestionStore.SubjectOf("a", "")));

    [Fact]
    public async Task TheLinkGoesWithWhatItShows()
    {
        await SendAsync("""{"item": "c", "entry": "ec", "cause": "other"}""");
        _db.Execute("UPDATE suggestions SET user_id='bob'");
        Assert.Null((await ListAsync("?mine=1", _bob))[0]!["link"]);
        Assert.Equal("""{"item": "c", "entry": "ec"}""", StoredJson.Dump((await ListAsync("", _chief))[0]!["link"]));

        _db.Execute("DELETE FROM entries WHERE id='ec'");
        Assert.Equal("""{"item": "c"}""", StoredJson.Dump((await ListAsync("", _chief))[0]!["link"]));
        _db.Execute("DELETE FROM items WHERE id='c'");
        _db.Execute("DELETE FROM users WHERE id='bob'");
        JsonNode left = (await ListAsync("", _chief))[0]!;
        Assert.Equal((null, "", "Caché · x"), (left["link"], (string)left["user"]!["name"]!, (string)left["subject"]!));
    }

    // ---- lire

    [Fact]
    public async Task TheAdministratorSortsWhatWasSent()
    {
        await SendAsync("""{"category": "bug", "text": "x"}""");
        await SendAsync("""{"category": "other", "text": "x"}""");
        await SendAsync("""{"item": "f", "cause": "sound"}""");
        await StatusAsync(2, """{"status": "planned"}""");
        _db.Execute("UPDATE suggestions SET created=5 WHERE id=1");
        _db.Execute("UPDATE suggestions SET created=4 WHERE id>1");

        Assert.Equal(("1 3 2", "2", "1 3", "3", "", "1 3"), (await Joined(""), await Joined("?status=planned"), await Joined("?category=bug"), await Joined("?reports=1"), await Joined("?status=planned&category=bug"), await Joined("?status=new")));
        Assert.Equal((BadStatus, BadCategory, "403 réservé à l'administrateur"), (await SaidAsync(await _hub.GetAsync("/api/suggestions?status=x", _chief)), await SaidAsync(await _hub.GetAsync("/api/suggestions?category=x", _chief)), await SaidAsync(await _hub.GetAsync("/api/suggestions", _alice))));

        async Task<string> Joined(string query) => string.Join(' ', await IdsAsync(query, _chief));
    }

    // ---- traiter

    [Fact]
    public async Task TheAdministratorAnswers()
    {
        await SendAsync("""{"category": "bug", "text": "x"}""");
        _db.Execute("UPDATE suggestions SET updated=0");

        Assert.Contains("\"status\": \"planned\", \"reply\": \"Bientôt\"", await StatusAsync(1, """{"status": "planned", "reply": " Bientôt "}"""));
        Assert.True((long)(await ListAsync("?mine=1", _alice))[0]!["updated"]! > 0);
        Assert.Contains("\"status\": \"done\", \"reply\": \"Bientôt\"", await StatusAsync(1, """{"status": "done"}"""));
        Assert.Contains("\"reply\": \"Fait\"", await StatusAsync(1, """{"status": "done", "reply": "\u001c Fait\u001f"}"""));
        Assert.Contains("\"status\": \"declined\", \"reply\": \"\"", await StatusAsync(1, """{"status": "declined", "reply": ""}"""));
        Assert.Equal((BadStatus, BadStatus, "400 réponse : un texte est attendu", "404 suggestion inconnue"), (await StatusAsync(1, "{}"), await StatusAsync(1, """{"status": "x"}"""), await StatusAsync(1, """{"status": "new", "reply": 5}"""), await StatusAsync(9, """{"status": "new"}""")));
        Assert.StartsWith("403 ", await SaidAsync(await _hub.PostAsync("/api/suggestions/1/status", """{"status": "new"}""", _alice)));
    }

    [Fact]
    public async Task ASuggestionIsRemovedByItsAuthorOrTheAdministrator()
    {
        await SendAsync("""{"category": "bug", "text": "x"}""");
        await SendAsync("""{"category": "bug", "text": "x"}""");

        Assert.Equal(("404 suggestion inconnue", """200 {"ok": true}""", "404 suggestion inconnue", """200 {"ok": true}"""), (await DeleteAsync(1, _bob), await DeleteAsync(1, _alice), await DeleteAsync(1, _chief), await DeleteAsync(2, _chief)));
        Assert.Empty(await IdsAsync("", _chief));
    }

    // ---- outils

    private async Task<string> SendAsync(string body, Account? caller = null) => await SaidAsync(await _hub.PostAsync("/api/suggestions", body, caller ?? _alice));

    private async Task<string> StatusAsync(int id, string body) => await SaidAsync(await _hub.PostAsync($"/api/suggestions/{id}/status", body, _chief));

    private async Task<string> DeleteAsync(int id, Account caller) => await SaidAsync(await _hub.PostAsync($"/api/suggestions/{id}/delete", "{}", caller));

    private async Task<JsonArray> ListAsync(string query, Account caller) => (await LocalHub.Json(await _hub.GetAsync($"/api/suggestions{query}", caller)))["suggestions"]!.AsArray();

    private async Task<string[]> IdsAsync(string query, Account caller) => [.. (await ListAsync(query, caller)).Select(x => $"{x!["id"]}")];

    /// <summary>Le statut, puis le motif d'un refus ou le JSON sans ses dates.</summary>
    private static async Task<string> SaidAsync(HttpResponseMessage reply)
    {
        JsonObject json = await LocalHub.Json(reply);
        json.Remove("created");
        json.Remove("updated");

        return $"{(int)reply.StatusCode} {(json["error"] is JsonNode error ? (string)error! : StoredJson.Dump(json))}";
    }
}
