using MediaHub.Accounts;

namespace MediaHub.Http;

/// <summary>Un chemin qu'aucune route ne connaît : 401 sans session, 404 sinon.</summary>
public static class UnknownPaths
{
    public static void MapUnknown(this IEndpointRouteBuilder routes) => routes.MapFallback("{**path}", Refuse);

    private static void Refuse(HttpContext context)
    {
        _ = Caller.Of(context);

        throw new HttpError(404, "introuvable");
    }
}
