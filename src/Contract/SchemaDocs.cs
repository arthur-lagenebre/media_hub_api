using System.ComponentModel;
using System.ComponentModel.DataAnnotations;
using System.Reflection;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;
using Microsoft.AspNetCore.OpenApi;
using Microsoft.OpenApi;

namespace MediaHub.Contract;

/// <summary>Un champ absent plutôt que null ; pour les types qui ne servent qu'à décrire un JSON écrit ou lu à la main (les autres disent `JsonIgnore`).</summary>
[AttributeUsage(AttributeTargets.Parameter | AttributeTargets.Property)]
public sealed class MayBeAbsentAttribute : Attribute;

/// <summary>Les formes que prend un champ, ou les éléments d'une liste, que son type C# ne dit pas (`object`, `JsonElement`).</summary>
[AttributeUsage(AttributeTargets.Parameter | AttributeTargets.Property)]
public sealed class ShapesAttribute(params Type[] shapes) : Attribute
{
    public Type[] Shapes => shapes;
}

/// <summary>Complète chaque objet du document d'après la façon dont il s'écrit : un champ que `JsonIgnore` ou `MayBeAbsent` peut taire, ou qui a une valeur par défaut, est facultatif ; tous les autres sont toujours là.</summary>
public static class SchemaDocs
{
    public static async Task CompleteAsync(OpenApiSchema schema, OpenApiSchemaTransformerContext context, CancellationToken cancel)
    {
        // ASP.NET range tout fichier sous le nom `IFormFile` ; derrière une référence, NSwag ne reconnaît pas un fichier et l'envoie en JSON.
        if (schema.Format == "binary")
            schema.Metadata?.Remove("x-schema-id");

        if (context.JsonTypeInfo.Kind != JsonTypeInfoKind.Object || schema.Properties is not { Count: > 0 } fields)
            return;

        schema.Required = new HashSet<string>();

        foreach (JsonPropertyInfo property in context.JsonTypeInfo.Properties)
        {
            if (!fields.TryGetValue(property.Name, out IOpenApiSchema? field) || field is not OpenApiSchema value)
                continue;

            bool mayBeAbsent = Find<JsonIgnoreAttribute>(property) is not null || Find<MayBeAbsentAttribute>(property) is not null;
            bool mayBeNull = !mayBeAbsent && property.IsGetNullable;

            if (Find<ShapesAttribute>(property) is ShapesAttribute given)
                fields[property.Name] = value = await ShapedAsync(value, given.Shapes, mayBeNull, context, cancel);

            if (Find<AllowedValuesAttribute>(property) is AllowedValuesAttribute allowed)
                value.Enum = [.. allowed.Values.Select(x => (JsonNode)JsonValue.Create((string)x!)), .. mayBeNull ? new[] { JsonNullSentinel.JsonNull } : []];

            if (Find<DescriptionAttribute>(property) is DescriptionAttribute described)
                value.Description = described.Description;

            // Dit en clair : beaucoup de générateurs rendent obligatoire un champ qui annonce `default`.
            if (value.Default is JsonNode usual)
                (value.Description, value.Default) = ($"{value.Description} Par défaut : {usual.ToJsonString()}.".TrimStart(), null);

            if (mayBeAbsent)
                NeverNull(value);
            else if (ParameterOf(property) is not { HasDefaultValue: true })
                schema.Required.Add(property.Name);
        }
    }

    private static async Task<OpenApiSchema> ShapedAsync(OpenApiSchema value, Type[] shapes, bool mayBeNull, OpenApiSchemaTransformerContext context, CancellationToken cancel)
    {
        bool isList = value.Type is JsonSchemaType type && type.HasFlag(JsonSchemaType.Array);
        List<IOpenApiSchema> found = [];

        foreach (Type shape in shapes)
            found.Add(await context.GetOrCreateSchemaAsync(shape, null, cancel));

        if (mayBeNull && !isList)
            found.Add(new OpenApiSchema { Type = JsonSchemaType.Null });

        OpenApiSchema shaped = found is [OpenApiSchema only] ? only : new OpenApiSchema { AnyOf = found };          // sans discriminant : NSwag exigerait un héritage entre les formes, et échouerait à lire la liste

        if (!isList)
            return shaped;

        value.Items = shaped;

        return value;
    }

    /// <summary>Retire null des valeurs permises ; pour un objet nommé, ASP.NET ne l'ajoute qu'à la fin, d'après cette marque.</summary>
    private static void NeverNull(OpenApiSchema value)
    {
        value.Type &= ~JsonSchemaType.Null;
        value.Metadata?.Remove("x-is-nullable-property");
    }

    /// <summary>L'attribut posé sur la propriété, ou sur le paramètre du record qui la déclare.</summary>
    private static T? Find<T>(JsonPropertyInfo property) where T : Attribute => (property.AttributeProvider as MemberInfo)?.GetCustomAttribute<T>() ?? ParameterOf(property)?.GetCustomAttribute<T>();

    /// <summary>Cherché dans le type qui déclare la propriété : pour un record dérivé, System.Text.Json ne relie pas celles de sa base à leur paramètre.</summary>
    private static ParameterInfo? ParameterOf(JsonPropertyInfo property) => property.AttributeProvider is MemberInfo member ? member.DeclaringType!.GetConstructors().SelectMany(x => x.GetParameters()).FirstOrDefault(x => x.Name == member.Name) : null;
}
