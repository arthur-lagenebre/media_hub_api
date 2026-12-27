using System.Globalization;
using System.Text;
using System.Text.Json.Nodes;
using MediaHub.Http;

namespace MediaHub.Scan;

/// <summary>Une valeur de correction refusée ; le message est celui que l'administrateur lit (400).</summary>
public sealed class InvalidEdit(string message) : HttpError(400, message);

/// <summary>Ce qu'une correction d'album ou d'artiste accepte : du texte nettoyé comme un titre lu dans une étiquette, des listes de genres, une année.</summary>
public static class EditRules
{
    public const int GenresMax = 20, GenreMax = 60, YearMin = 1000;

    /// <summary>`value` nettoyé (sans marques invisibles ni blancs aux bords) ; texte seul, sans caractère de contrôle, d'au plus `limit` caractères.</summary>
    public static string Text(JsonNode? value, int limit, string what)
    {
        if (RequestBody.AsText(value) is not string text || text.EnumerateRunes().Any(x => Rune.GetUnicodeCategory(x) == UnicodeCategory.Control))
            throw new InvalidEdit($"{what} : du texte, sans caractère de contrôle");

        string cleaned = ScanText.Clean(text);

        return ScanText.Length(cleaned) > limit ? throw new InvalidEdit($"{what} : {limit} caractères au plus") : cleaned;
    }

    /// <summary>Comme Text, mais jamais vide : de 1 à `limit` caractères.</summary>
    public static string Required(JsonNode? value, int limit, string what) => Text(value, limit, what) is { Length: > 0 } cleaned ? cleaned : throw new InvalidEdit($"{what} : de 1 à {limit} caractères");

    /// <summary>Une liste de 20 genres au plus, chacun de 60 caractères au plus et non vide, une fois chacun dans l'ordre.</summary>
    public static JsonArray GenreList(JsonNode? value)
    {
        if (value is not JsonArray list || list.Count > GenresMax)
            throw new InvalidEdit($"genres : une liste de {GenresMax} au plus");

        List<string> genres = [.. list.Select(x => Text(x, GenreMax, "genre"))];

        return genres.Any(x => x.Length == 0) ? throw new InvalidEdit("genres : aucun genre vide") : new JsonArray([.. genres.Distinct(StringComparer.Ordinal).Select(x => (JsonNode)x)]);
    }

    /// <summary>Un nombre ou un texte de quatre chiffres, de l'an 1000 à l'an prochain, rendu en texte.</summary>
    public static string Year(JsonNode? value)
    {
        string text = Values.Show(value);

        return text.Length == 4 && text.All(char.IsAsciiDigit) && int.Parse(text, CultureInfo.InvariantCulture) is int year && year >= YearMin && year <= DateTime.Now.Year + 1 ? text : throw new InvalidEdit($"année : quatre chiffres, de {YearMin} à l'an prochain");
    }

    /// <summary>Les corrections de `stored` que `parse` accepte encore : un champ inconnu ou abîmé (la base touchée à la main) est ignoré, jamais une erreur.</summary>
    public static JsonObject StillValid(JsonNode? stored, Func<string, JsonNode?, JsonNode?> parse)
    {
        JsonObject found = [];

        foreach ((string field, JsonNode? value) in stored as JsonObject ?? [])
        {
            try
            {
                if (parse(field, value) is JsonNode parsed)
                    found[field] = parsed;
            }
            catch (InvalidEdit)
            {
            }
        }

        return found;
    }

    /// <summary>Garde `corrections` sous `key`, ou retire la clé quand il n'en reste aucune.</summary>
    public static void Store(Microsoft.Data.Sqlite.SqliteConnection connection, string key, JsonObject corrections)
    {
        if (corrections.Count > 0)
            Data.SqliteExtensions.SetValue(connection, key, corrections);
        else
            Data.SqliteExtensions.Execute(connection, "DELETE FROM kv WHERE key=@1", key);
    }
}
