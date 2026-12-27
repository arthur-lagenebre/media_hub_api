using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using MediaHub.Accounts;
using MediaHub.Contract;
using MediaHub.Data;
using MediaHub.Http;
using MediaHub.Scan;
using Microsoft.Data.Sqlite;

namespace MediaHub.Jobs;

/// <summary>Le bot Discord qui joue la bibliothèque musicale dans un salon vocal : ce serveur relaie, le navigateur ne lui parle jamais (son jeton ne quitte pas le serveur). Un essai de 5 s par appel ; injoignable ou hors contrat, c'est un 502.</summary>
public sealed class DiscordBot(HubConfig config)
{
    private const string Disabled = "le bot Discord n'est pas configuré sur ce serveur";
    private const string Unreachable = "le bot Discord ne répond pas";

    /// <summary>Les refus du bot qui parlent à la personne (chemin hors de son index, aucun salon vocal) : relayés tels quels.</summary>
    private static readonly int[] Relayed = [404, 409];

    private readonly HttpClient _client = new(new SocketsHttpHandler { AllowAutoRedirect = true, UseProxy = false }) { Timeout = TimeSpan.FromSeconds(5) };

    public bool Enabled => config.DiscordUrl.Length > 0 && config.DiscordToken.Length > 0;

    /// <summary>La réponse JSON du bot ({} si elle est vide, comme le 204 de /api/stop) ; une HttpError sinon.</summary>
    public JsonNode? Call(string method, string path, JsonNode? body = null)
    {
        if (!Enabled)
            throw new HttpError(503, Disabled);

        HttpResponseMessage reply;
        byte[] raw;

        try
        {
            using var request = new HttpRequestMessage(new HttpMethod(method), new Uri(config.DiscordUrl.TrimEnd('/') + path));
            request.Headers.TryAddWithoutValidation("Authorization", $"Bearer {config.DiscordToken}");

            if (body is not null)
                request.Content = new ByteArrayContent(Encoding.UTF8.GetBytes(StoredJson.Dump(body, ascii: true))) { Headers = { { "Content-Type", "application/json" } } };

            reply = _client.Send(request);
            raw = reply.Content.ReadAsByteArrayAsync().GetAwaiter().GetResult();
        }
        catch (Exception e) when (e is HttpRequestException or TaskCanceledException or IOException or UriFormatException or InvalidOperationException or NotSupportedException)          // la dernière : une adresse sans « http:// », comme « nas:8095 »
        {
            throw new HttpError(502, Unreachable);
        }

        int status = (int)reply.StatusCode;

        if (status >= 400)
            throw Relayed.Contains(status) ? new HttpError(status, ErrorOf(raw) is { Length: > 0 } said ? said : Refused(status)) : new HttpError(502, Refused(status));

        string text = Encoding.UTF8.GetString(raw);

        if (text.Trim(' ', '\t', '\n', '\r', '\v', '\f').Length == 0)
            return new JsonObject();

        JsonElement answer = JsonRead.Parse(text);

        return answer.ValueKind == JsonValueKind.Undefined ? throw new HttpError(502, Unreachable) : RequestBody.Convert(answer);
    }

    /// <summary>Met un morceau, ou le dossier d'un album, dans la file du bot ; `{"queued": n}`.</summary>
    public JsonNode? Play(string path) => Call("POST", "/api/play", new JsonObject { ["path"] = path, ["voiceChannelId"] = null });

    /// <summary>L'état du bot ; l'identifiant du salon passe en texte (64 bits : un nombre JavaScript le perdrait), le chemin complet dans son conteneur ne sort pas.</summary>
    public JsonNode? Status()
    {
        JsonNode? found = Call("GET", "/api/status");

        if (found is not JsonObject state)
            throw new HttpError(500, $"'{PythonType(found)}' object has no attribute 'get'");

        if (state["voiceChannelId"] is JsonNode channel)
            state["voiceChannelId"] = Values.Show(channel);

        IEnumerable<JsonNode?> queue = state["queue"] switch { JsonArray list => list, JsonObject map => map.Select(x => (JsonNode?)JsonValue.Create(x.Key)), JsonValue { } text when text.GetValueKind() == JsonValueKind.String => text.GetValue<string>().Select(x => (JsonNode?)JsonValue.Create(x.ToString())), _ => [] };

        foreach (JsonNode? track in new[] { state["current"] }.Concat(queue))
            if (track is JsonObject fields)
                fields.Remove("fullPath");

        return state;
    }

    /// <summary>Après le scan de bibliothèques : le bot relit la sienne s'il y en avait une de musique. Un échec se note au journal de la tâche, il ne fait pas échouer le scan.</summary>
    public void ReloadAfterScan(IReadOnlyList<MediaLibrary> libraries, Action<string> log)
    {
        if (!libraries.Any(x => x.Kind == "music") || !Enabled)
            return;

        JsonNode? answer;

        try
        {
            answer = Call("POST", "/api/reload");
        }
        catch (HttpError e)
        {
            log($"Bot Discord : bibliothèque pas relue ({e.Message}).");

            return;
        }

        if (answer is not JsonObject fields)
            throw new InvalidOperationException($"'{PythonType(answer)}' object has no attribute 'get'");

        log($"Bot Discord : {(fields.TryGetPropertyValue("tracks", out JsonNode? tracks) ? tracks is null ? "None" : Values.Show(tracks) : "?")} morceau(x) relu(s).");
    }

    public static void Map(IEndpointRouteBuilder routes)
    {
        routes.MapPost("/api/discord/play/{what:regex(^(entry|item)$)}/{id:regex(^\\w+$)}", (HttpContext context, Caller caller, DiscordBot bot, Database db, HubConfig config, string what, string id) => Reply.Json(bot.Play(PathOf(caller, db, config, what, id))))
              .Describe("Ajouter un morceau ou un album à la file du bot")
              .Gives<DiscordQueued>()
              .Refuses(400, 403, 404, 409, 502, 503);

        routes.MapMethods("/api/discord/status", ["GET", "HEAD"], (HttpContext context, Caller caller, DiscordBot bot, HubConfig config) => Listener(caller, config, () => bot.Status()))
              .Describe("Ce que joue le bot")
              .Gives<DiscordStatus>()
              .Refuses(403, 404, 409, 502, 503);

        routes.MapPost("/api/discord/{action:regex(^(skip|stop|pause|resume)$)}", (Caller caller, DiscordBot bot, HubConfig config, string action) => Listener(caller, config, () => bot.Call("POST", "/api/" + action)))
              .Describe("Piloter le bot")
              .Gives<DiscordDone>()
              .Refuses(403, 404, 409, 502, 503);
    }

    private static void NeedDiscord(Caller caller)
    {
        if (!caller.CanDiscord)
            throw new HttpError(403, "tu n'as pas le droit d'utiliser le bot Discord");
    }

    /// <summary>Pour piloter le bot, lire une bibliothèque de musique au moins : sa file mêle tout ce que les comptes y ont mis.</summary>
    private static IResult Listener(Caller caller, HubConfig config, Func<JsonNode?> call)
    {
        NeedDiscord(caller);

        if (!config.Libraries.Any(x => x.Kind == "music" && caller.CanPlay(x.Id)))
            throw new HttpError(403, "lecture non autorisée");

        return Reply.Json(call());
    }

    /// <summary>Le chemin, relatif à la racine musicale, d'un morceau ou du dossier d'un album que le compte a le droit de lire ; jamais un chemin venu du client.</summary>
    private static string PathOf(Caller caller, Database db, HubConfig config, string what, string id)
    {
        NeedDiscord(caller);
        using SqliteConnection connection = db.Open();
        (string Library, string Kind, string Rel, string Meta)? row = what == "entry"
            ? connection.Query("SELECT lib, kind, rel, meta FROM entries WHERE id=@1", x => (x.Text("lib"), x.Text("kind"), x.Text("rel"), x.Text("meta")), id).Cast<(string, string, string, string)?>().FirstOrDefault()
            : connection.Query("SELECT lib, type, '' AS rel, meta FROM items WHERE id=@1", x => (x.Text("lib"), x.Text("type"), x.Text("rel"), x.Text("meta")), id).Cast<(string, string, string, string)?>().FirstOrDefault();

        if (row is not (string library, string kind, string rel, string meta))
            throw new HttpError(404, what == "entry" ? "fichier inconnu" : "élément inconnu");

        caller.RequirePlay(library);
        string? path = what == "entry" && kind == "audio" ? rel : what == "item" && kind == "album" ? RequestBody.AsText((ScanRows.Parse(meta) as JsonObject)?["folder"]) : null;

        if (config.Library(library) is not { Kind: "music" } || string.IsNullOrEmpty(path))
            throw new HttpError(400, "seuls un morceau ou un album se jouent sur Discord");

        return path;
    }

    private static string Refused(int status) => $"le bot Discord a refusé la demande ({status})";

    /// <summary>Le message `{"error": ...}` d'un refus du bot, ou "".</summary>
    private static string ErrorOf(byte[] raw) => Values.Text(RequestBody.Parse(raw)?["error"]);

    private static string PythonType(JsonNode? node) => node switch
    {
        null => "NoneType",
        JsonArray => "list",
        JsonValue value => value.GetValueKind() switch { JsonValueKind.String => "str", JsonValueKind.True or JsonValueKind.False => "bool", _ => Values.IsInteger(value) ? "int" : "float" },
        _ => "dict"
    };
}
