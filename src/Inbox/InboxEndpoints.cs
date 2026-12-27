using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using MediaHub.Accounts;
using MediaHub.Contract;
using MediaHub.Enrich;
using MediaHub.Http;
using MediaHub.Playback;

namespace MediaHub.Inbox;

/// <summary>La boîte de réception : les envois des comptes qui en ont le droit, que l'administrateur lit, télécharge et supprime ; un compte voit et supprime les siens.</summary>
public static partial class InboxEndpoints
{
    public static void MapInbox(this IEndpointRouteBuilder routes)
    {
        routes.MapPost("/api/inbox", async (HttpContext context, Caller caller, QueryValues query, InboxStore inbox, AccountStore accounts, Activity activity) =>
        {
            string name = query["name"] ?? string.Empty;
            using Activity.Transfer sent = activity.Open(MediaFiles.Source(context, caller), $"upload:{query["dir"] ?? string.Empty}/{name}", "upload", name, string.Empty);
            JsonObject stored;

            try
            {
                Sender(caller, accounts);
                stored = await inbox.ReceiveAsync(caller.Id, query["name"], context.Request.Body, Announced(context.Request), query["dir"], sent.Count, context.RequestAborted);
            }
            catch (Exception)          // un refus, ou une erreur avant ou pendant la lecture : le corps n'est pas lu, ou à moitié
            {
                UnreadBody.Mark(context);
                throw;
            }

            sent.Complete();

            return Reply.Json(stored, 201);
        })
              .Describe("Envoyer un fichier", "Le corps est le fichier lui-même, avec `Content-Length`. Demande le droit d'envoyer.")
              .Query("name", "Le nom du fichier.")
              .Query("dir", "Le sous-dossier, en segments séparés par `/`, 4 au plus.")
              .TakesFile("application/octet-stream")
              .Gives<InboxReceipt>(201)
              .Refuses(400, 403, 409, 411, 415, 429, 503, 507);

        routes.MapMethods("/api/inbox", ["GET", "HEAD"], (Caller caller, QueryValues query, InboxStore inbox, AccountStore accounts) =>
        {
            if (query["mine"] != "1")
            {
                if (!caller.IsAdmin)
                    throw new HttpError(403, "réservé à l'administrateur");

                return Reply.Json(new JsonObject { ["files"] = Files(inbox, inbox.Listing()) });
            }

            Sender(caller, accounts);

            return Reply.Json(new JsonObject { ["files"] = Files(inbox, inbox.Listing(caller.Id)), ["used"] = inbox.Used(caller.Id), ["extensions"] = new JsonArray([.. InboxNames.Extensions.Select(x => (JsonNode)x)]) });
        })
              .Describe("Les fichiers envoyés", "Les siens avec `mine=1` ; sinon ceux de tous, pour l'administrateur seulement.")
              .Query("mine", "`1` : les siens.", "1")
              .Gives<InboxListing>()
              .Refuses(403);

        routes.MapMethods("/api/inbox/{account}/{name}", ["GET", "HEAD"], (HttpContext context, AdminCaller caller, string account, string name, QueryValues query, InboxStore inbox, Activity activity) =>
        {
            string path = inbox.PathOf(account, name, query["dir"]);
            string file = Path.GetFileName(path);
            Dictionary<string, string> headers = new() { ["Content-Disposition"] = "attachment; filename*=UTF-8''" + Tmdb.Quote(file, "/"), ["X-Content-Type-Options"] = "nosniff", ["Cache-Control"] = "private, no-store" };

            return MediaFiles.SendAsync(context, path, headers, () => activity.Open(MediaFiles.Source(context, caller), $"inbox:{account}/{query["dir"] ?? string.Empty}/{file}", "download", file, string.Empty), null, "application/octet-stream");
        })
              .Describe("Télécharger un fichier envoyé")
              .Query("dir", "Le sous-dossier, en segments séparés par `/`, 4 au plus.")
              .GivesRanges("application/octet-stream")
              .Refuses(404);

        routes.MapDelete("/api/inbox/{account}/{name}", (Caller caller, string account, string name, QueryValues query, InboxStore inbox, AccountStore accounts) =>
        {
            if (!caller.IsAdmin)
            {
                Sender(caller, accounts);

                if (account != inbox.FolderOf(caller.Id))
                    throw new HttpError(403, "ce fichier n'est pas à toi");
            }

            inbox.Remove(account, name, query["dir"]);

            return Reply.Ok();
        })
              .Describe("Supprimer un fichier envoyé")
              .Query("dir", "Le sous-dossier, en segments séparés par `/`, 4 au plus.")
              .Gives<OkAnswer>()
              .Refuses(403, 404);
    }

    /// <summary>403 sans compte (un serveur ouvert n'a pas d'envoi) ou pour un compte à qui l'administrateur n'a pas donné le droit d'envoyer.</summary>
    private static void Sender(Caller caller, AccountStore accounts)
    {
        if (!accounts.Any())
            throw new HttpError(403, "pas d'envoi sans compte : crée un compte sur le serveur");

        if (!caller.CanUpload)
            throw new HttpError(403, "tu n'as pas le droit d'envoyer des fichiers");
    }

    /// <summary>La taille annoncée par `Content-Length` : obligatoire (411 sans lui, ou avec un corps en morceaux), des chiffres seulement, jamais 0.</summary>
    private static long Announced(HttpRequest request)
    {
        string[] values = [.. request.Headers.ContentLength is null && request.Headers["Content-Length"].Count == 0 ? [] : request.Headers["Content-Length"].Select(x => x ?? string.Empty)];

        if (values.Length == 0 || request.Headers.TransferEncoding.Count > 0)
            throw new HttpError(411, "Content-Length obligatoire");

        if (values.Length != 1 || !LengthForm().IsMatch(values[0].Trim()))
            throw new HttpError(400, "Content-Length illisible");

        long length = long.Parse(values[0].Trim(), System.Globalization.CultureInfo.InvariantCulture);

        return length == 0 ? throw new HttpError(400, "fichier vide") : length;
    }

    /// <summary>Les fichiers avec le nom du compte qui les a envoyés ; le dossier d'un compte supprimé garde son nom de dossier, et `deleted`.</summary>
    private static JsonArray Files(InboxStore inbox, List<InboxStore.StoredFile> files)
    {
        Dictionary<string, string> names = inbox.Owners();

        return [.. files.Select(x => (JsonNode)new JsonObject { ["account"] = x.Account, ["dir"] = x.Dir, ["name"] = x.Name, ["size"] = x.Size, ["date"] = x.Date, ["user"] = names.GetValueOrDefault(x.Account, x.Account), ["deleted"] = !names.ContainsKey(x.Account) })];
    }

    [GeneratedRegex(@"\A[0-9]{1,15}\z")]
    private static partial Regex LengthForm();
}
