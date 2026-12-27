using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace MediaHub.Data;

/// <summary>Lire le JSON que gardent les colonnes `meta`, `genres` et `probe` sans jamais lever d'exception : un champ absent ou d'un autre type vaut « rien ». Un JsonElement ne change plus une fois lu, il peut donc servir à plusieurs requêtes à la fois.</summary>
public static partial class JsonRead
{
    /// <summary>L'élément que contient ce texte, ou un élément indéfini s'il est vide ou illisible. La moitié d'un emoji écrite seule (« \ud800 »), que .NET refuse de lire, y devient « � », dans les noms comme dans les valeurs.</summary>
    public static JsonElement Parse(string? text)
    {
        if (string.IsNullOrEmpty(text))
            return default;

        try
        {
            return JsonElement.Parse(text.Contains(@"\ud", StringComparison.OrdinalIgnoreCase) ? HalfPair().Replace(text, x => x.Groups[1].Success ? x.Value : @"\ufffd") : text);
        }
        catch (JsonException)
        {
            return default;
        }
    }

    /// <summary>L'élément que contient ce nœud ; indéfini s'il n'y en a pas, ou s'il est imbriqué trop profondément.</summary>
    public static JsonElement Of(JsonNode? node)
    {
        if (node is null)
            return default;

        try
        {
            return JsonSerializer.SerializeToElement(node);
        }
        catch (JsonException)
        {
            return Parse(Raw(node));
        }
    }

    public static JsonElement Get(this JsonElement element, string name) => element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out JsonElement value) ? value : default;

    /// <summary>La valeur quand c'est un texte, sinon null.</summary>
    public static string? Str(this JsonElement element) => element.ValueKind == JsonValueKind.String ? element.GetString() : null;

    public static string Text(this JsonElement element, string name) => element.Get(name).Str() ?? string.Empty;

    /// <summary>Un texte ou un nombre, écrit en texte ; vide sinon.</summary>
    public static string Loose(this JsonElement element) => element.ValueKind switch
    {
        JsonValueKind.String => element.GetString()!,
        JsonValueKind.Number => element.GetRawText(),
        _ => string.Empty
    };

    public static double? Number(this JsonElement element) => element.ValueKind == JsonValueKind.Number && element.TryGetDouble(out double value) && double.IsFinite(value) ? value : null;

    /// <summary>Un nombre écrit sans partie décimale ni exposant.</summary>
    public static long? Integer(this JsonElement element) => element.ValueKind == JsonValueKind.Number && long.TryParse(element.GetRawText(), out long value) ? value : null;

    /// <summary>Les éléments d'une liste ; aucun si ce n'en est pas une.</summary>
    public static IEnumerable<JsonElement> Items(this JsonElement element) => element.ValueKind == JsonValueKind.Array ? element.EnumerateArray() : [];

    public static IEnumerable<JsonProperty> Fields(this JsonElement element) => element.ValueKind == JsonValueKind.Object ? element.EnumerateObject() : [];

    /// <summary>Vrai pour ce qui porte quelque chose : ni absent, ni null, ni faux, ni 0, ni vide.</summary>
    public static bool IsSet(this JsonElement element) => element.ValueKind switch
    {
        JsonValueKind.True => true,
        JsonValueKind.Number => element.Number() is not 0,
        JsonValueKind.String => element.GetString()!.Length > 0,
        JsonValueKind.Array => element.GetArrayLength() > 0,
        JsonValueKind.Object => element.EnumerateObject().Any(),
        _ => false
    };

    /// <summary>Le JSON d'un nœud, ses textes tels qu'ils ont été reçus : les écrire autrement lève une exception sur une moitié d'emoji.</summary>
    private static string Raw(JsonNode? node) => node switch
    {
        null => "null",
        JsonObject fields => $"{{{string.Join(',', fields.Select(x => $"{JsonSerializer.Serialize(x.Key)}:{Raw(x.Value)}"))}}}",
        JsonArray items => $"[{string.Join(',', items.Select(Raw))}]",
        _ => node.AsValue().TryGetValue(out JsonElement received) ? received.GetRawText() : node.ToJsonString()
    };

    /// <summary>Une moitié d'emoji seule ; le groupe 1 prend ce qui n'en est pas une, une barre oblique échappée ou une paire complète.</summary>
    [GeneratedRegex(@"(\\\\|\\u[dD][89abAB][0-9a-fA-F]{2}\\u[dD][c-fC-F][0-9a-fA-F]{2})|\\u[dD][89a-fA-F][0-9a-fA-F]{2}")]
    private static partial Regex HalfPair();
}
