using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Unicode;
using MediaHub.Data;
using MediaWorkshop.Common;

namespace MediaHub.Http;

/// <summary>Le corps JSON d'une requête, 1 Mo au plus ; ce qui n'est pas un objet (rien, une liste, du bruit) vaut un objet vide.</summary>
public class RequestBody(JsonObject fields)
{
    public const int Limit = 1 << 20;

    public JsonNode? this[string name] => fields[name];

    public JsonObject Fields => fields;

    public bool Has(string name) => fields.ContainsKey(name);

    /// <summary>La valeur quand c'est un texte, sinon null.</summary>
    public string? Text(string name) => AsText(fields[name]);

    /// <summary>Vrai ou faux au sens large (0, "", [] et null sont faux) ; `fallback` quand le champ manque.</summary>
    public bool Truthy(string name, bool fallback) => fields.TryGetPropertyValue(name, out JsonNode? node) ? Json.Truthy(node) : fallback;

    public static string? AsText(JsonNode? node) => node is JsonValue value && value.GetValueKind() == JsonValueKind.String ? value.GetValue<string>() : null;

    /// <summary>Un entier écrit comme tel : 1 en est un, 1.0, "1" et true n'en sont pas.</summary>
    public static int? AsInteger(JsonNode? node) => node is JsonValue value && value.GetValueKind() == JsonValueKind.Number && int.TryParse(value.ToJsonString(), out int number) ? number : null;

    public static bool? AsBoolean(JsonNode? node) => node?.GetValueKind() switch
    {
        JsonValueKind.True => true,
        JsonValueKind.False => false,
        _ => null
    };

    public static async ValueTask<RequestBody?> BindAsync(HttpContext context) => new(Parse(await ReadAsync(context)) ?? []);

    /// <summary>Les octets du corps ; 413 au-delà de la limite.</summary>
    protected static async Task<byte[]> ReadAsync(HttpContext context) => await ReadBytesAsync(context, Limit) ?? throw new HttpError(413, "corps trop gros");

    /// <summary>L'objet JSON que contiennent ces octets, ou null s'il n'y en a pas de lisible. Un octet qui n'est pas de l'UTF-8 y devient « � », comme dans le hub Python.</summary>
    public static JsonObject? Parse(ReadOnlySpan<byte> bytes) => Convert(JsonRead.Parse(Encoding.UTF8.GetString(bytes))) as JsonObject;

    /// <summary>Au plus `limit` octets du corps, ou null s'il est plus gros.</summary>
    public static async Task<byte[]?> ReadBytesAsync(HttpContext context, int limit)
    {
        if (context.Request.ContentLength > limit)
            return null;

        using var buffer = new MemoryStream();
        byte[] chunk = new byte[16384];
        int read;

        while ((read = await context.Request.Body.ReadAsync(chunk, context.RequestAborted)) > 0)
        {
            if (buffer.Length + read > limit)
                return null;

            buffer.Write(chunk, 0, read);
        }

        return buffer.ToArray();
    }

    /// <summary>Une clé répétée garde sa dernière valeur ; JsonNode.Parse, lui, lève une exception au premier accès.</summary>
    public static JsonNode? Convert(JsonElement element)
    {
        switch (element.ValueKind)
        {
            case JsonValueKind.Object:
                var fields = new JsonObject();

                foreach (JsonProperty property in element.EnumerateObject())
                    fields[property.Name] = Convert(property.Value);

                return fields;
            case JsonValueKind.Array:
                return new JsonArray([.. element.EnumerateArray().Select(Convert)]);
            case JsonValueKind.Null or JsonValueKind.Undefined:
                return null;
            default:
                return JsonValue.Create(element.Clone());
        }
    }
}

/// <summary>Les paramètres de l'adresse ; une valeur vide compte pour absente, et d'un paramètre répété c'est la dernière qui compte.</summary>
public sealed class QueryValues(IQueryCollection query)
{
    public string? this[string name] => query[name].LastOrDefault(x => !string.IsNullOrEmpty(x));

    public string Text(string name) => this[name] ?? string.Empty;

    /// <summary>Un nombre entier, lu par Lenient ; null quand le paramètre est là mais n'en est pas un.</summary>
    public long? Integer(string name, long fallback) => this[name] is not string text ? fallback : Lenient.Int(text);

    public static ValueTask<QueryValues?> BindAsync(HttpContext context) => ValueTask.FromResult<QueryValues?>(new QueryValues(context.Request.Query));
}

/// <summary>Un corps qui doit être un objet JSON en UTF-8 : 400 sinon. Pour les routes où « aucun champ » a un sens et ne doit pas se confondre avec une requête mal formée.</summary>
public sealed class StrictBody(JsonObject fields) : RequestBody(fields)
{
    public static new async ValueTask<StrictBody?> BindAsync(HttpContext context) => new(await ReadAsync(context) is var raw && Utf8.IsValid(raw) && Parse(raw) is JsonObject fields ? fields : throw new HttpError(400, "le corps doit être un objet JSON"));
}
