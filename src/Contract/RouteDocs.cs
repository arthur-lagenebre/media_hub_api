using Microsoft.OpenApi;

namespace MediaHub.Contract;

/// <summary>Le corps qu'une route lit elle-même. À part de `Accepts` d'ASP.NET, qui refuserait en 415 un corps sans le bon `Content-Type`, que le hub a toujours accepté.</summary>
public sealed record BodyDoc(Type Shape, string ContentType)
{
    public const string Json = "application/json";
}

public sealed record QueryDoc(string Name, string Description, JsonSchemaType Type, string[] Values);

/// <summary>Les refus propres à la route ; ceux de la session et de l'administrateur se déduisent de ses paramètres.</summary>
public sealed record RefusalDoc(int[] Statuses);

/// <summary>Une réponse qui n'est pas du JSON : un fichier, une image, un flux. `Bare` : les statuts sans corps qu'elle peut rendre aussi.</summary>
public sealed record FileDoc(string[] ContentTypes, int[] Bare);

/// <summary>Ce qu'une route dit d'elle dans le document OpenAPI ; rien de tout cela ne change sa façon de répondre.</summary>
public static class RouteDocs
{
    public static RouteHandlerBuilder Describe(this RouteHandlerBuilder route, string summary, string? detail = null) => detail is null ? route.WithSummary(summary) : route.WithSummary(summary).WithDescription(detail);

    /// <summary>La réponse JSON ; plusieurs statuts quand la route rend le même objet sous chacun.</summary>
    public static RouteHandlerBuilder Gives<T>(this RouteHandlerBuilder route, params int[] statuses)
    {
        foreach (int status in statuses.Length > 0 ? statuses : [200])
            route.Produces<T>(status);

        return route;
    }

    public static RouteHandlerBuilder GivesFile(this RouteHandlerBuilder route, params string[] contentTypes) => route.WithMetadata(new FileDoc(contentTypes, []));

    /// <summary>Un fichier dont on peut demander une partie (`Range`).</summary>
    public static RouteHandlerBuilder GivesRanges(this RouteHandlerBuilder route, string contentType) => route.WithMetadata(new FileDoc([contentType], [206, 416]));

    /// <summary>Une image, réduite à la largeur `w` si l'adresse en donne une.</summary>
    public static RouteHandlerBuilder GivesImage(this RouteHandlerBuilder route) => route.WithMetadata(new FileDoc(["image/*"], [304])).QueryNumber("w", "Largeur voulue, arrondie à 160, 320, 480, 720 ou 1280 ; sans elle, l'image d'origine.");

    public static RouteHandlerBuilder Takes<T>(this RouteHandlerBuilder route) => route.WithMetadata(new BodyDoc(typeof(T), BodyDoc.Json));

    /// <summary>Le corps est le fichier lui-même, en octets bruts.</summary>
    public static RouteHandlerBuilder TakesFile(this RouteHandlerBuilder route, string contentType) => route.WithMetadata(new BodyDoc(typeof(Stream), contentType));

    public static RouteHandlerBuilder Query(this RouteHandlerBuilder route, string name, string description, params string[] values) => route.WithMetadata(new QueryDoc(name, description, JsonSchemaType.String, values));

    public static RouteHandlerBuilder QueryNumber(this RouteHandlerBuilder route, string name, string description, bool isWhole = true) => route.WithMetadata(new QueryDoc(name, description, isWhole ? JsonSchemaType.Integer : JsonSchemaType.Number, []));

    public static RouteHandlerBuilder Refuses(this RouteHandlerBuilder route, params int[] statuses) => route.WithMetadata(new RefusalDoc(statuses));
}
