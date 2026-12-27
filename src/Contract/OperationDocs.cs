using System.Reflection;
using Microsoft.AspNetCore.OpenApi;
using Microsoft.AspNetCore.Routing.Patterns;
using Microsoft.OpenApi;

namespace MediaHub.Contract;

/// <summary>Complète chaque route du document : domaine, identifiant, session demandée, paramètres d'adresse, sens de chaque statut.</summary>
public static class OperationDocs
{
    public const string Bearer = "bearer", MediaToken = "media_token";

    /// <summary>Les paramètres de chemin qui ne disent rien de plus que le segment d'avant : ils n'entrent pas dans l'identifiant de la route.</summary>
    private static readonly string[] Identifiers = ["id", "library", "ident"];

    /// <summary>Le dossier du code où la route est déclarée, et le nom de son domaine.</summary>
    private static readonly Dictionary<string, string> Domains = new()
    {
        ["Accounts"] = "Comptes", ["Backup"] = "Sauvegarde", ["Books"] = "Livres", ["Catalog"] = "Catalogue", ["Enrich"] = "Enrichissement", ["Inbox"] = "Boîte de réception", ["Jobs"] = "Tâches et bot Discord",
        ["Media"] = "Images", ["Playback"] = "Lecture et activité", ["Playlists"] = "Playlists", ["Progress"] = "Progression", ["Requests"] = "Demandes", ["Suggestions"] = "Suggestions"
    };

    private static readonly Dictionary<string, string> Statuses = new()
    {
        ["200"] = "Fait", ["201"] = "Créé", ["202"] = "Tâche mise en file", ["206"] = "La partie demandée par `Range`", ["304"] = "Pas changé depuis `If-None-Match`", ["400"] = "Requête invalide",
        ["401"] = "Connexion requise ou refusée", ["403"] = "Droit manquant", ["404"] = "Introuvable", ["409"] = "En conflit avec ce qui existe", ["411"] = "`Content-Length` obligatoire", ["413"] = "Corps trop gros", ["415"] = "Type de fichier refusé", ["416"] = "`Range` hors du fichier",
        ["422"] = "Livre illisible", ["429"] = "Trop d'essais : réessayer plus tard", ["500"] = "Erreur du serveur ou d'un de ses outils", ["501"] = "Outil absent du serveur", ["502"] = "Un service extérieur ne répond pas ou refuse", ["503"] = "Service occupé ou pas configuré", ["507"] = "Pas assez d'espace libre"
    };

    public static Task CompleteAsync(OpenApiOperation operation, OpenApiOperationTransformerContext context, CancellationToken cancel)
    {
        IList<object> metadata = context.Description.ActionDescriptor.EndpointMetadata;
        string path = context.Description.RelativePath ?? string.Empty;
        string domain = metadata.OfType<MethodInfo>().First().DeclaringType!.Namespace!.Split('.')[^1];
        var access = RouteAccess.Of(metadata);

        operation.OperationId = Identify(context.Description.HttpMethod!, path);
        operation.Tags = new HashSet<OpenApiTagReference> { new(Domains[domain], context.Document) };

        if (access.IsAdmin)
            operation.Description = string.Join(' ', new[] { "Administrateur seulement.", operation.Description }.Where(x => !string.IsNullOrEmpty(x)));

        operation.Security = [.. (access.NeedsSession ? access.TakesMediaToken(path) ? new[] { Bearer, MediaToken } : [Bearer] : []).Select(x => new OpenApiSecurityRequirement { [new OpenApiSecuritySchemeReference(x, context.Document)] = [] })];

        // Une route qui lit elle-même un morceau de son chemin (`{**member}`) ne le déclare pas en paramètre.
        foreach (string name in RoutePatternFactory.Parse(path).Parameters.Select(x => x.Name).Where(x => operation.Parameters?.Any(y => y.Name == x) != true))
            (operation.Parameters ??= []).Add(new OpenApiParameter { Name = name, In = ParameterLocation.Path, Required = true, Schema = new OpenApiSchema { Type = JsonSchemaType.String } });

        foreach (QueryDoc query in metadata.OfType<QueryDoc>())
            (operation.Parameters ??= []).Add(new OpenApiParameter { Name = query.Name, In = ParameterLocation.Query, Description = query.Description, Schema = new OpenApiSchema { Type = query.Type, Enum = query.Values.Length > 0 ? [.. query.Values] : null } });

        foreach ((string status, IOpenApiResponse response) in operation.Responses ?? [])
            response.Description = Statuses[status];

        return Task.CompletedTask;
    }

    /// <summary>Les domaines que le document cite, à la place des noms de classes qu'ASP.NET y met.</summary>
    public static HashSet<OpenApiTag> Tags(OpenApiDocument document) => [.. Domains.Values.Intersect(document.Paths.Values.SelectMany(x => x.Operations ?? []).SelectMany(x => x.Value.Tags ?? new HashSet<OpenApiTagReference>()).Select(x => x.Reference.Id)).Select(x => new OpenApiTag { Name = x })];

    /// <summary>`GET /api/library/{id}` donne `getLibrary` : de quoi nommer la méthode d'un client généré.</summary>
    private static string Identify(string method, string path) => method.ToLowerInvariant() + string.Concat(RoutePatternFactory.Parse(path).PathSegments.Select(NameOf).SelectMany(x => x.Split('-', '_', StringSplitOptions.RemoveEmptyEntries)).Select(x => char.ToUpperInvariant(x[0]) + x[1..]));

    /// <summary>Le texte d'un segment ou le nom de son paramètre ; rien pour `api` et pour un paramètre qui ne dit rien de plus que le segment d'avant.</summary>
    private static string NameOf(RoutePatternPathSegment segment)
    {
        if (segment.Parts[0] is RoutePatternParameterPart parameter)
            return Identifiers.Contains(parameter.Name) ? string.Empty : parameter.Name;

        string text = ((RoutePatternLiteralPart)segment.Parts[0]).Content;

        return text == "api" ? string.Empty : text;
    }
}
