using System.Reflection;
using MediaHub.Accounts;
using MediaHub.Catalog;

namespace MediaHub.Contract;

/// <summary>Ce qu'une route exige, lu dans ses paramètres comme le fait la liaison : `Caller` ou `CatalogSession` une session, `AdminCaller` un administrateur.</summary>
public sealed record RouteAccess(bool NeedsSession, bool IsAdmin)
{
    /// <summary>Les adresses de fichiers, où le jeton de média vaut une session.</summary>
    private static readonly string[] FileRoutes = ["media/", "img/", "book/", "api/subs/"];

    public static RouteAccess Of(IEnumerable<object> metadata)
    {
        List<Type> types = [.. metadata.OfType<MethodInfo>().First().GetParameters().Select(x => x.ParameterType)];
        bool isAdmin = types.Contains(typeof(AdminCaller));

        return new RouteAccess(isAdmin || types.Contains(typeof(Caller)) || types.Contains(typeof(CatalogSession)), isAdmin);
    }

    public bool TakesMediaToken(string path) => NeedsSession && FileRoutes.Any(x => path.StartsWith(x, StringComparison.Ordinal));
}
