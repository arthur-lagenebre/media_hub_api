using System.Text.Json.Nodes;
using MediaHub.Accounts;
using MediaHub.Contract;
using MediaHub.Data;
using MediaHub.Http;
using MediaHub.Jobs;
using MediaHub.Media;

namespace MediaHub.Requests;

/// <summary>Les demandes : une liste d'attente que l'administrateur lit ; le hub ne télécharge rien. La recherche passe par le serveur, seul à parler à TMDB et à MusicBrainz.</summary>
public static class RequestEndpoints
{
    private const string Forbidden = "tu n'as pas le droit de demander des films, des séries ni des artistes";
    private const string Id = "{id:regex(^[0-9]{{1,15}}$)}";

    public static void MapRequests(this IEndpointRouteBuilder routes)
    {
        routes.MapMethods("/api/requests", ["GET", "HEAD"], (Caller caller, QueryValues query, RequestStore requests) =>
        {
            if (query["mine"] == "1")
                return Reply.Json(new RequestList(requests.Mine(caller.Id, caller.Visible)));

            if (!caller.IsAdmin)
                throw new HttpError(403, "réservé à l'administrateur");

            return Reply.Json(new RequestList(requests.All(caller.Id, query["status"])));
        })
              .Describe("Les demandes", "Les siennes avec `mine=1` ; sinon celles de tous, pour l'administrateur seulement.")
              .Query("mine", "`1` : les siennes.", "1")
              .Query("status", "Un seul état.", "pending", "added", "declined")
              .Gives<RequestList>()
              .Refuses(400, 403);

        routes.MapPost("/api/requests", async (HttpContext context, Caller caller, RequestStore requests, TmdbFinder finder, JobQueue jobs, HubConfig config) =>
        {
            if (!caller.CanRequest)
            {
                await RequestBody.ReadBytesAsync(context, RequestBody.Limit);

                throw new HttpError(403, Forbidden);
            }

            StrictBody body = (await StrictBody.BindAsync(context))!;
            Func<string, long, (string, string)>? describe = finder.Configured ? (kind, tmdb) => finder.Details(kind, tmdb, caller.Id) : null;
            (RequestRow row, bool created) = Refused(() => requests.Create(caller.Id, body, caller.Visible, caller.IsAdmin ? null : config.RequestMax, describe));

            if (created && row.Status == "pending" && describe is not null && !row.IsArtist)
                jobs.RequestPosters();

            return Reply.Json(RequestStore.Reply(row), created ? 201 : 200);
        })
              .Describe("Demander un film, une série ou un artiste", "201 pour une nouvelle demande, 200 quand le compte en rejoint une ou l'avait déjà faite.")
              .Takes<RequestCreation>()
              .Gives<RequestAnswer>(200, 201)
              .Gives<RequestConflict>(409)
              .Refuses(400, 403, 404, 429, 502, 503);

        routes.MapMethods("/api/requests/search", ["GET", "HEAD"], (Caller caller, QueryValues query, RequestStore requests, TmdbFinder finder) =>
        {
            Allowed(caller);
            string text = SearchText.Bounded(query["q"], 2, 100, TmdbFinder.BadText);
            string[] kinds = TmdbFinder.Kinds(query["kind"]);

            if (!finder.Configured)
                throw new HttpError(503, TmdbFinder.Unconfigured);

            finder.Pace.Take(caller.Id);
            List<JsonObject> results = finder.Search(text, kinds);
            requests.MarkResults(caller.Id, results, caller.Visible);

            return Reply.Json(new { Results = results });
        })
              .Describe("Chercher dans TMDB un titre à demander")
              .Query("q", "Le titre, de 2 à 100 caractères.")
              .Query("kind", "Films ou séries ; les deux sans lui.", "movie", "show")
              .Gives<TitleResults>()
              .Refuses(400, 403, 404, 429, 502, 503);

        routes.MapMethods("/api/requests/artists", ["GET", "HEAD"], (Caller caller, QueryValues query, RequestStore requests, ArtistFinder finder) =>
        {
            Allowed(caller);
            string text = SearchText.Bounded(query["q"], 1, 200, ArtistFinder.BadText);
            finder.Pace.Take(caller.Id);

            return Reply.Json(new { Results = requests.ArtistResults(caller.Id, finder.Search(text), caller.Visible) });
        })
              .Describe("Chercher dans MusicBrainz un artiste à demander")
              .Query("q", "Le nom, de 1 à 200 caractères.")
              .Gives<ArtistResults>()
              .Refuses(400, 403, 429, 502, 503);

        routes.MapMethods($"/img/request/{Id}", ["GET", "HEAD"], (HttpContext context, Caller caller, long id, QueryValues query, Database database, Images images, HubConfig config) =>
        {
            (string Kind, long Tmdb)? row = database.Query("SELECT r.kind, r.tmdb FROM requests r WHERE r.id=@1 AND (@2 OR EXISTS (SELECT 1 FROM request_users u WHERE u.request_id = r.id AND u.user_id=@3))", x => (x.Text("kind"), x.Long("tmdb")), id, caller.IsAdmin, caller.Id).Cast<(string, long)?>().FirstOrDefault();

            if (row is not (string kind, long tmdb) || kind == RequestRules.Artist)
                throw new HttpError(404, "pas d'affiche");

            return images.SendPosterAsync(context, query, $"request:{kind}:{tmdb}", Path.Combine(config.Data, "tmdb", RequestRules.PosterFile(kind, tmdb)), "pas d'affiche");
        })
              .Describe("L'affiche d'une demande")
              .GivesImage()
              .Refuses(404);

        RouteGroupBuilder request = routes.MapGroup($"/api/requests/{Id}");

        request.MapPost("/delete", (Caller caller, long id, RequestBody _, RequestStore requests) =>
        {
            requests.Withdraw(caller.Id, id, caller.IsAdmin);

            return Reply.Ok();
        })
               .Describe("Retirer sa demande ; pour l'administrateur, la supprimer entière")
               .Gives<OkAnswer>()
               .Refuses(404);

        request.MapPost("/status", (AdminCaller caller, long id, StrictBody body, RequestStore requests) =>
        {
            requests.SetStatus(id, body["status"], body["reason"]);

            return Reply.Json(requests.All(caller.Id, null).FirstOrDefault(x => x?["id"]?.GetValue<long>() == id) ?? throw new HttpError(404, "demande inconnue"));
        })
               .Describe("Donner un état à une demande")
               .Takes<RequestStatusChange>()
               .Gives<RequestListing>()
               .Refuses(400, 404, 409);

        request.MapPost("/ack", (Caller caller, long id, RequestBody _, RequestStore requests) =>
        {
            requests.Acknowledge(caller.Id, id);

            return Reply.Ok();
        })
               .Describe("Dire qu'on a vu sa demande arriver")
               .Gives<OkAnswer>()
               .Refuses(404);
    }

    /// <summary>403 quand le compte n'a pas le droit « Peut demander ».</summary>
    private static void Allowed(Caller caller)
    {
        if (!caller.CanRequest)
            throw new HttpError(403, Forbidden);
    }

    /// <summary>`call()` ; un refus qui porte des champs en plus (l'élément déjà là) devient une réponse qui les donne.</summary>
    private static T Refused<T>(Func<T> call)
    {
        try
        {
            return call();
        }
        catch (RequestError e) when (e.Extra is JsonObject extra)
        {
            JsonObject reply = new() { ["error"] = e.Message };

            foreach ((string name, JsonNode? value) in extra)
                reply[name] = value?.DeepClone();

            throw new RepliedError(e.Status, reply);
        }
    }
}

/// <summary>Un refus dont la réponse est déjà faite, champs en plus compris.</summary>
public sealed class RepliedError(int status, JsonObject reply) : HttpError(status, reply["error"]?.GetValue<string>() ?? string.Empty)
{
    public JsonObject Reply { get; } = reply;
}
