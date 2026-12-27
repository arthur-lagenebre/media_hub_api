using System.Diagnostics;
using System.Text.Json.Nodes;
using MediaHub.Accounts;
using MediaHub.Catalog;
using MediaHub.Contract;
using MediaHub.Data;
using MediaHub.Http;
using MediaHub.Jobs;
using MediaHub.Requests;
using Microsoft.Data.Sqlite;

namespace MediaHub.Playback;

/// <summary>/api/state (ce que l'interface sait du serveur et du compte) et /api/activity (ce qui se passe en ce moment).</summary>
public static class StateEndpoints
{
    /// <summary>Le départ du serveur, pour `uptime`.</summary>
    private static readonly long Started = Stopwatch.GetTimestamp();

    public static void MapState(this IEndpointRouteBuilder routes)
    {
        _ = Started;

        routes.MapMethods("/api/state", ["GET", "HEAD"], State)
              .Describe("L'état du serveur, les bibliothèques visibles et les droits du compte")
              .Gives<StateView>();

        routes.MapMethods("/api/activity", ["GET", "HEAD"], (AdminCaller _, HubConfig config, Streams streams, Activity activity, JobQueue jobs) =>
        {
            (JsonArray transfers, JsonArray decisions) = activity.Report();
            JsonObject counts = Activity.Counts(transfers.Select(x => RequestBody.AsText(x?["kind"]) ?? string.Empty));

            return Reply.Json(new JsonObject { ["version"] = HubInfo.Version, ["uptime"] = (long)Stopwatch.GetElapsedTime(Started).TotalSeconds, ["busy"] = jobs.Busy(), ["blocking"] = jobs.Blocking(), ["streams"] = streams.Active, ["max_streams"] = config.MaxStreams, ["counts"] = counts, ["transfers"] = transfers, ["decisions"] = decisions });
        })
              .Describe("Ce que fait le serveur en ce moment, et les dernières décisions de lecture")
              .Gives<ActivityView>();
    }

    private static IResult State(Caller caller, HubConfig config, Database db, AccountStore accounts, SessionTokens tokens, PreferenceStore preferences, Streams streams, JobQueue jobs, DiscordBot discord, RequestStore requests, TmdbFinder finder)
    {
        JsonArray libraries = [];

        using (SqliteConnection connection = db.Open())
            foreach (MediaLibrary library in caller.VisibleLibraries)           // une bibliothèque qu'on ne voit pas n'existe pas pour ce compte
            {
                JsonObject shown = LibraryLabels.Describe(connection, library);
                shown["count"] = Count(connection, "SELECT COUNT(*) FROM items WHERE lib=@1", library.Id);
                shown["scanned"] = connection.GetValue($"scanned:{library.Id}");
                shown["exists"] = Directory.Exists(library.Path);
                shown["play"] = caller.CanPlay(library.Id);
                shown["download"] = caller.CanDownload(library.Id);
                libraries.Add(shown);
            }

        JsonObject user = new() { ["id"] = caller.Id, ["name"] = caller.Name, ["role"] = caller.IsAdmin ? "admin" : "user", ["can_upload"] = caller.CanUpload, ["can_request"] = caller.CanRequest, ["remote_download"] = caller.RemoteDownload, ["can_discord"] = caller.CanDiscord };
        JsonObject state = new()
        {
            ["version"] = HubInfo.Version,
            ["libraries"] = libraries,
            ["ffmpeg"] = config.Ffmpeg.Length > 0,
            ["ffprobe"] = config.Ffprobe.Length > 0,
            ["tmdb"] = config.TmdbKey.Length > 0,
            ["discord"] = discord.Enabled && caller.CanDiscord,
            ["auth"] = accounts.Any(),
            ["user"] = user,
            ["settings"] = preferences.Load(caller.Id),
            ["api"] = HubInfo.ApiVersion,
            ["busy"] = jobs.Busy(),
            ["streams"] = streams.Active,
            ["max_streams"] = config.MaxStreams,
            ["can_request"] = caller.CanRequest,
            ["request_search"] = caller.CanRequest && finder.Configured
        };

        if (caller.IsAdmin)
        {
            state["requests_pending"] = requests.PendingCount();

            using SqliteConnection connection = db.Open();
            state["suggestions_new"] = Count(connection, "SELECT COUNT(*) FROM suggestions WHERE status='new'");
        }

        if (caller.Session is string token && tokens.IsDue(token) && accounts.Find(caller.Id) is Account account)
            state["token"] = tokens.Session(account);

        return Reply.Json(state);
    }

    private static long Count(SqliteConnection connection, string sql, params object?[] values) => connection.One(sql, x => (object)x.GetInt64(0), values) is long n ? n : 0;
}
