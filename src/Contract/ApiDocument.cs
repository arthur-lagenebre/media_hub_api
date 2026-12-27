using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using MediaHub.Accounts;
using MediaHub.Http;
using Microsoft.AspNetCore.Mvc.ApiExplorer;
using Microsoft.AspNetCore.Mvc.ModelBinding;
using Microsoft.AspNetCore.OpenApi;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.OpenApi;

namespace MediaHub.Contract;

/// <summary>Le document OpenAPI de l'API, tiré des routes déclarées ; il demande une session, comme le reste de l'API.</summary>
public static class ApiDocument
{
    public const string Path = "/api/openapi.json";

    public static IServiceCollection AddApiDocument(this IServiceCollection services)
    {
        // Ces options ne servent qu'aux schémas : le hub écrit ses réponses par Reply et lit ses corps par RequestBody.
        services.ConfigureHttpJsonOptions(options => (options.SerializerOptions.PropertyNamingPolicy, options.SerializerOptions.NumberHandling) = (Reply.Options.PropertyNamingPolicy, JsonNumberHandling.Strict));
        services.TryAddEnumerable(ServiceDescriptor.Transient<IApiDescriptionProvider, BodyProvider>());

        return services.AddOpenApi(options =>
        {
            options.CreateSchemaReferenceId = type => IsInline(type.Type) ? null : OpenApiOptions.CreateDefaultSchemaReferenceId(type);
            options.ShouldInclude = route => route.HttpMethod != HttpMethods.Head;           // un HEAD répond comme le GET, sans corps
            options.AddDocumentTransformer(DescribeServerAsync);
            options.AddOperationTransformer(OperationDocs.CompleteAsync);
            options.AddSchemaTransformer(SchemaDocs.CompleteAsync);
        });
    }

    public static void MapApiDocument(this IEndpointRouteBuilder routes) => routes.MapOpenApi(Path).AddEndpointFilter((context, next) =>
    {
        _ = Caller.Of(context.HttpContext);

        return next(context);
    });

    /// <summary>Un JSON libre ou un fichier n'ont pas de forme à nommer.</summary>
    private static bool IsInline(Type type) => typeof(JsonNode).IsAssignableFrom(type) || type == typeof(JsonElement) || type == typeof(JsonElement?) || type == typeof(Stream);

    private static Task DescribeServerAsync(OpenApiDocument document, OpenApiDocumentTransformerContext _, CancellationToken cancel)
    {
        document.Info = new OpenApiInfo { Title = "media_hub", Version = HubInfo.Version };
        document.Servers = [new OpenApiServer { Url = "/" }];
        document.Tags = OperationDocs.Tags(document);
        document.AddComponent<IOpenApiSecurityScheme>(OperationDocs.Bearer, new OpenApiSecurityScheme { Type = SecuritySchemeType.Http, Scheme = "bearer", Description = "Le jeton de session (`token` de `POST /api/token`)." });
        document.AddComponent<IOpenApiSecurityScheme>(OperationDocs.MediaToken, new OpenApiSecurityScheme { Type = SecuritySchemeType.ApiKey, In = ParameterLocation.Query, Name = "token", Description = "Le jeton de média (`media_token` de `POST /api/token`), pour les seules adresses de fichiers et d'images." });

        return Task.CompletedTask;
    }
}

/// <summary>Donne au document le corps que chaque route lit elle-même.</summary>
public sealed class BodyProvider : IApiDescriptionProvider
{
    /// <summary>Après celui d'ASP.NET, qui crée les descriptions.</summary>
    public int Order => 0;

    public void OnProvidersExecuting(ApiDescriptionProviderContext context)
    { }

    public void OnProvidersExecuted(ApiDescriptionProviderContext context)
    {
        foreach (ApiDescription route in context.Results)
        {
            IList<object> metadata = route.ActionDescriptor.EndpointMetadata;

            if (metadata.OfType<BodyDoc>().LastOrDefault() is BodyDoc body)
            {
                route.ParameterDescriptions.Add(new ApiParameterDescription { Name = "body", Type = body.Shape, Source = BindingSource.Body, IsRequired = true });
                route.SupportedRequestFormats.Add(new ApiRequestFormat { MediaType = body.ContentType });
            }

            if (metadata.OfType<FileDoc>().LastOrDefault() is FileDoc file)
                Replace(route, [Response(200, typeof(Stream), file.ContentTypes), .. file.Bare.Select(x => Response(x))]);

            var access = RouteAccess.Of(metadata);
            IEnumerable<int> refusals = [.. access.NeedsSession ? [401] : Array.Empty<int>(), .. access.IsAdmin ? [403] : Array.Empty<int>(), .. metadata.OfType<BodyDoc>().Any(x => x.ContentType == BodyDoc.Json) ? [413] : Array.Empty<int>(), .. metadata.OfType<RefusalDoc>().SelectMany(x => x.Statuses)];

            foreach (int status in refusals.Distinct().Order())
                route.SupportedResponseTypes.Add(Response(status, typeof(ErrorView), BodyDoc.Json));
        }
    }

    /// <summary>À la place du 200 en JSON qu'ASP.NET suppose quand la route ne dit rien.</summary>
    private static void Replace(ApiDescription route, List<ApiResponseType> responses)
    {
        route.SupportedResponseTypes.Clear();
        responses.ForEach(route.SupportedResponseTypes.Add);
    }

    private static ApiResponseType Response(int status, Type? shape = null, params string[] contentTypes) => new() { StatusCode = status, Type = shape, ApiResponseFormats = [.. contentTypes.Select(x => new ApiResponseFormat { MediaType = x })] };
}
