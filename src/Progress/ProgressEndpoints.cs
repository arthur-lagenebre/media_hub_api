using System.Text.Json.Nodes;
using MediaHub.Accounts;
using MediaHub.Contract;
using MediaHub.Http;
using MediaWorkshop.Common;

namespace MediaHub.Progress;

/// <summary>Vu / pas vu, avis personnel, « Reprendre ». La position de lecture (/api/progress) est avec la lecture (voir PlaybackEndpoints).</summary>
public static class ProgressEndpoints
{
    public static void MapProgress(this IEndpointRouteBuilder routes)
    {
        routes.MapPost(@"/api/entry/{id:regex(^\w+$)}/seen", (Caller caller, string id, RequestBody body, ProgressStore progress) =>
        {
            MediaEntry entry = progress.Entry(id);
            caller.RequireView(entry.Library);
            progress.Mark(caller.Id, [entry], body.Truthy("done", true));

            return Reply.Ok();
        })
              .Describe("Marquer un fichier vu ou pas vu")
              .Takes<SeenChange>()
              .Gives<OkAnswer>()
              .Refuses(403, 404);

        RouteGroupBuilder item = routes.MapGroup(@"/api/item/{id:regex(^\w+$)}");

        item.MapPost("/seen", (Caller caller, string id, RequestBody body, ProgressStore progress) =>
        {
            caller.RequireView(progress.Item(id).Library);
            JsonNode? season = body["season"];
            List<MediaEntry> entries = [.. progress.Entries(id).Where(x => season is null || (RequestBody.AsText(season) is null && Json.Double(season) == x.Season && x.Season is not null))];
            progress.Mark(caller.Id, entries, body.Truthy("done", true));

            return Reply.Json(new SeenAnswer(true, entries.Count));
        })
            .Describe("Marquer tout un élément, ou une saison, vu ou pas vu")
            .Takes<ItemSeenChange>()
            .Gives<SeenAnswer>()
            .Refuses(403, 404);

        item.MapPost("/dismiss", (Caller caller, string id, RequestBody _, ProgressStore progress) =>
        {
            caller.RequireView(progress.Item(id).Library);
            progress.Dismiss(caller.Id, id);

            return Reply.Ok();
        })
            .Describe("Retirer un élément de « Reprendre »")
            .Gives<OkAnswer>()
            .Refuses(403, 404);

        item.MapPost("/rating", Rate)
            .Describe("Donner son avis sur un film ou une série, ou l'effacer")
            .Takes<RatingChange>()
            .Gives<RatingAnswer>()
            .Refuses(400, 404);
    }

    private static IResult Rate(Caller caller, string id, StrictBody body, ProgressStore progress)
    {
        MediaItem item = progress.Item(id);

        // Même réponse que pour un élément absent : le refus ne dit rien d'une bibliothèque cachée.
        if (!caller.CanView(item.Library))
            throw new HttpError(404, "élément inconnu");

        if (item.Type is not ("movie" or "show"))
            throw new HttpError(400, item.Type == "saga" ? "une saga ne se note pas" : "cette bibliothèque ne se note pas");

        string? rating = RequestBody.AsText(body["rating"]);

        if (body["rating"] is JsonNode given && rating is not ("up" or "mid" or "down"))
        {
            string shown = rating ?? given.ToJsonString(Reply.Options);

            throw new HttpError(400, $"avis inconnu : {(shown.Length > 40 ? shown[..40] : shown)}");
        }

        progress.Rate(caller.Id, id, rating);

        return Reply.Json(new RatingAnswer(id, rating));
    }
}
