using System.Text.Json.Nodes;
using MediaHub.Accounts;
using MediaHub.Catalog;
using MediaHub.Contract;
using MediaHub.Data;
using MediaHub.Http;
using MediaHub.Media;
using MediaHub.Scan;
using Microsoft.Data.Sqlite;

namespace MediaHub.Jobs;

/// <summary>Les tâches de fond vues de l'interface : leur liste, le scan, le nettoyage, les images à relire, le libellé d'une bibliothèque.</summary>
public static class JobEndpoints
{
    public static void MapJobs(this IEndpointRouteBuilder routes)
    {
        routes.MapMethods("/api/jobs", ["GET", "HEAD"], (Caller caller, QueryValues query, JobQueue jobs) =>
        {
            bool withLog = query["log"] == "1";

            if (withLog && !caller.IsAdmin)
                throw new HttpError(403, "réservé à l'administrateur");          // le journal des tâches est réservé à l'administrateur ; l'état « occupé » reste ouvert à tout compte

            return Reply.Json(new JsonObject { ["jobs"] = jobs.Snapshot(withLog), ["busy"] = jobs.Busy() });
        })
              .Describe("Les dernières tâches de fond")
              .Query("log", "`1` : avec leur journal, pour l'administrateur seulement.", "1")
              .Gives<JobList>()
              .Refuses(403);

        routes.MapPost("/api/scan", (AdminCaller caller, RequestBody body, JobQueue jobs, HubConfig config) =>
        {
            Job job = Values.Truthy(body["lib"]) ? jobs.Scan(LibraryOf(config, RequestBody.AsText(body["lib"]))) : jobs.ScanAll();

            return Reply.Json(new JsonObject { ["job"] = job.Public() }, 202);
        })
              .Describe("Scanner une bibliothèque, ou toutes")
              .Takes<ScanOrder>()
              .Gives<JobAnswer>(202)
              .Refuses(404);

        routes.MapPost("/api/library/{id:regex(^[\\w-]+$)}/label", async (HttpContext context, AdminCaller caller, Database db, HubConfig config, string id) =>
        {
            MediaLibrary library = LibraryOf(config, id);
            StrictBody body = (await StrictBody.BindAsync(context))!;
            LibraryLabels.Rename(db, config.Libraries, library, body["label"]);
            using SqliteConnection connection = db.Open();

            return Reply.Json(LibraryLabels.Describe(connection, library));
        })
              .Describe("Changer le nom affiché d'une bibliothèque")
              .Takes<LabelChange>()
              .Gives<LibraryNaming>()
              .Refuses(400, 404);

        routes.MapPost("/api/images/refresh", (AdminCaller caller, RequestBody body, HubConfig config, Images images) =>
        {
            MediaLibrary library = LibraryOf(config, body.Has("lib") ? Values.Show(body["lib"]) : string.Empty);

            return Reply.Json(new JsonObject { ["ok"] = true, ["removed"] = images.ForgetLibrary(library.Id) });
        })
              .Describe("Oublier les images réduites d'une bibliothèque")
              .Takes<LibraryChoice>()
              .Gives<RemovedImages>()
              .Refuses(404);

        routes.MapPost("/api/cleanup", (AdminCaller caller, RequestBody body, JobQueue jobs) => Reply.Json(new JsonObject { ["job"] = jobs.Cleanup(body.Truthy("apply", false)).Public() }, 202))
              .Describe("Compter ou supprimer les fichiers parasites de la médiathèque")
              .Takes<CleanupOrder>()
              .Gives<JobAnswer>(202);
    }

    public static MediaLibrary LibraryOf(HubConfig config, string? id) => (id is null ? null : config.Library(id)) ?? throw new HttpError(404, "bibliothèque inconnue");
}
