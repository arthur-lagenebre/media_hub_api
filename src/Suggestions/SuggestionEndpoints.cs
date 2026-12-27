using System.Text.Json.Nodes;
using MediaHub.Accounts;
using MediaHub.Contract;
using MediaHub.Data;
using MediaHub.Http;
using MediaHub.Playback;

namespace MediaHub.Suggestions;

/// <summary>Envoyer, lire et traiter les suggestions ; un signalement joint la dernière décision de lecture du compte pour ce titre.</summary>
public static class SuggestionEndpoints
{
    public static void MapSuggestions(this IEndpointRouteBuilder routes)
    {
        routes.MapMethods("/api/suggestions", ["GET", "HEAD"], (Caller caller, QueryValues query, SuggestionStore suggestions) =>
        {
            if (query["mine"] == "1")
                return Reply.Json(new SuggestionList(suggestions.Mine(caller.Id, caller.Visible)));

            if (!caller.IsAdmin)
                throw new HttpError(403, "réservé à l'administrateur");

            return Reply.Json(new SuggestionList(suggestions.All(query["status"], query["category"], query["reports"] == "1")));
        })
              .Describe("Les suggestions et les signalements", "Les siens avec `mine=1` ; sinon ceux de tous, pour l'administrateur seulement.")
              .Query("mine", "`1` : les siens.", "1")
              .Query("status", "Un seul état.", "new", "planned", "done", "declined")
              .Query("category", "Une seule catégorie.", "evolution", "improvement", "bug", "other")
              .Query("reports", "`1` : les signalements seulement.", "1")
              .Gives<SuggestionList>()
              .Refuses(400, 403);

        routes.MapPost("/api/suggestions", (Caller caller, StrictBody body, SuggestionStore suggestions, Database database, Activity activity) =>
        {
            ReportTarget? target = body["item"] is null ? null : Target(caller, body, database, activity);

            return Reply.Json(suggestions.Create(caller.Id, body, caller.Visible, target), 201);
        })
              .Describe("Proposer une amélioration ou signaler un titre")
              .Takes<SuggestionCreation>()
              .Gives<SuggestionView>(201)
              .Refuses(400, 404);

        RouteGroupBuilder suggestion = routes.MapGroup("/api/suggestions/{id:long:min(0)}");

        suggestion.MapPost("/status", (AdminCaller _, long id, StrictBody body, SuggestionStore suggestions) => Reply.Json(suggestions.SetStatus(id, body.Text("status"), body["reply"])))
                  .Describe("Donner un état et une réponse à une suggestion")
                  .Takes<SuggestionStatusChange>()
                  .Gives<AdminSuggestionView>()
                  .Refuses(400, 404);

        suggestion.MapPost("/delete", (Caller caller, long id, RequestBody _, SuggestionStore suggestions) =>
        {
            suggestions.Delete(id, caller.Id, caller.IsAdmin);

            return Reply.Ok();
        })
                  .Describe("Supprimer une suggestion")
                  .Gives<OkAnswer>()
                  .Refuses(404);
    }

    /// <summary>Le titre que désigne un signalement ; 404 pour un élément qui n'existe pas ou que le compte ne voit pas (rien n'est révélé), 400 pour un fichier qui n'est pas dans cet élément.</summary>
    private static ReportTarget Target(Caller caller, StrictBody body, Database database, Activity activity)
    {
        string item = Ident(body["item"], "item");
        string entry = Ident(body["entry"], "entry");
        HashSet<string>? visible = caller.Visible;
        string[] found = database.One("SELECT lib, title FROM items WHERE id=@1", x => new[] { x.Text("lib"), x.Text("title") }, item) ?? throw new HttpError(404, "élément inconnu");

        if (visible is not null && !visible.Contains(found[0]))
            throw new HttpError(404, "élément inconnu");

        string? file = entry.Length > 0 ? database.One("SELECT title FROM entries WHERE id=@1 AND item_id=@2", x => x.Text("title"), entry, item) ?? throw new HttpError(400, "ce fichier n'est pas dans cet élément") : null;
        List<string> files = entry.Length > 0 ? [entry] : database.Query("SELECT id FROM entries WHERE item_id=@1", x => x.Text("id"), item);

        return new ReportTarget(item, entry, SuggestionStore.SubjectOf(found[1], file ?? string.Empty), activity.LastContext(caller.Id, files));
    }

    /// <summary>Un identifiant du corps : un texte, vide quand il est absent ; 400 sinon.</summary>
    private static string Ident(JsonNode? value, string name) => value is null ? string.Empty : RequestBody.AsText(value) ?? throw new HttpError(400, $"{name} : un identifiant est attendu");
}
