using System.Text.Json.Nodes;
using MediaHub.Accounts;
using MediaHub.Contract;
using MediaHub.Http;

namespace MediaHub.Playlists;

public static class PlaylistEndpoints
{
    public static void MapPlaylists(this IEndpointRouteBuilder routes)
    {
        routes.MapMethods("/api/playlists", ["GET", "HEAD"], (Caller caller, PlaylistStore playlists) => Reply.Json(new PlaylistList(playlists.All(caller.Id, caller.Visible))))
              .Describe("Ses playlists")
              .Gives<PlaylistList>();

        routes.MapPost("/api/playlists", (Caller caller, RequestBody body, PlaylistStore playlists) =>
        {
            string id = playlists.Create(caller.Id, body["name"], body["entries"] as JsonArray ?? [], caller.Visible);

            return Reply.Json(playlists.Detail(caller.Id, id, caller.Visible), 201);
        })
              .Describe("Créer une playlist", "Un nom déjà pris reprend la playlist existante.")
              .Takes<PlaylistCreation>()
              .Gives<PlaylistView>(201)
              .Refuses(400);

        RouteGroupBuilder playlist = routes.MapGroup(@"/api/playlist/{id:regex(^\w+$)}");

        playlist.MapMethods("", ["GET", "HEAD"], (Caller caller, string id, PlaylistStore playlists) => Reply.Json(playlists.Detail(caller.Id, id, caller.Visible)))
                .Describe("Une playlist et ses pistes")
                .Gives<PlaylistView>()
                .Refuses(404);

        MapChange("/add", (caller, id, body, playlists) => playlists.Add(caller.Id, id, body["entries"] as JsonArray ?? [], caller.Visible)).Describe("Ajouter des pistes").Takes<TracksAddition>();
        MapChange("/remove", (caller, id, body, playlists) => playlists.Remove(caller.Id, id, RequestBody.AsInteger(body["index"]), caller.Visible)).Describe("Retirer une piste").Takes<TrackRemoval>();
        MapChange("/move", (caller, id, body, playlists) => playlists.Move(caller.Id, id, RequestBody.AsInteger(body["from"]), RequestBody.AsInteger(body["to"]), caller.Visible)).Describe("Déplacer une piste").Takes<TrackMove>();
        MapChange("/rename", (caller, id, body, playlists) => playlists.Rename(caller.Id, id, body["name"])).Describe("Renommer une playlist").Takes<NameChange>();

        playlist.MapPost("/delete", (Caller caller, string id, RequestBody _, PlaylistStore playlists) =>
        {
            playlists.Delete(caller.Id, id);

            return Reply.Ok();
        })
                .Describe("Supprimer une playlist")
                .Gives<OkAnswer>()
                .Refuses(404);

        // Chaque changement rend la playlist telle qu'elle est devenue.
        RouteHandlerBuilder MapChange(string pattern, Action<Caller, string, RequestBody, PlaylistStore> change) => playlist.MapPost(pattern, (Caller caller, string id, RequestBody body, PlaylistStore playlists) =>
        {
            change(caller, id, body, playlists);

            return Reply.Json(playlists.Detail(caller.Id, id, caller.Visible));
        }).Gives<PlaylistView>().Refuses(400, 404);
    }
}
