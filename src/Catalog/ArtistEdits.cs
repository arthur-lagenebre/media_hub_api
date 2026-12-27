using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using MediaHub.Data;
using MediaHub.Http;
using MediaHub.Scan;
using Microsoft.Data.Sqlite;

namespace MediaHub.Catalog;

/// <summary>Ce que l'administrateur corrige d'un artiste : nom affiché, genres, résumé, pays, années d'activité, fiche MusicBrainz choisie. Gardé sous `artistedit:&lt;bibliothèque&gt;:&lt;id&gt;`, jamais dans la médiathèque.</summary>
public static partial class ArtistEdits
{
    public const int NameMax = 200, SummaryMax = 5000, CountryMax = 100, ActiveMax = 60;

    /// <summary>Lire puis réécrire `artistedit:` : deux administrateurs ne s'écrasent pas.</summary>
    public static readonly Lock Writing = new();

    /// <summary>L'ordre où `edited` rend les champs.</summary>
    private static readonly string[] Fields = ["name", "genres", "summary", "country", "active", "mbid"];

    public static string Key(string library, string artistId) => $"artistedit:{library}:{artistId}";

    /// <summary>La valeur d'un champ, nettoyée ; InvalidEdit si elle n'y va pas, null pour un champ inconnu.</summary>
    public static JsonNode? Parse(string field, JsonNode? value) => field switch
    {
        "name" => EditRules.Required(value, NameMax, "nom"),
        "genres" => EditRules.GenreList(value),
        "summary" => Summary(value),
        "country" => EditRules.Text(value, CountryMax, "pays"),
        "active" => EditRules.Text(value, ActiveMax, "années d'activité"),
        "mbid" => Mbid(value),
        _ => null
    };

    /// <summary>L'identifiant MusicBrainz d'un artiste, en minuscules, tiré d'un identifiant ou de l'adresse de sa fiche ; InvalidEdit sinon.</summary>
    public static string Mbid(JsonNode? value) => RequestBody.AsText(value) is string text && MbidForm().Match(ScanText.Strip(text)) is { Success: true } found ? found.Groups[1].Value.ToLowerInvariant() : throw new InvalidEdit("mbid : l'identifiant MusicBrainz de l'artiste (8-4-4-4-12 chiffres hexadécimaux) ou l'adresse de sa fiche");

    /// <summary>(corrections, champs à rétablir) d'une requête : null rétablit un champ ; `mbid` ne se rétablit que ainsi. InvalidEdit au moindre champ inconnu ou hors bornes : tout ou rien.</summary>
    public static (JsonObject Changes, List<string> Resets) ParseBody(JsonObject body)
    {
        if (body.Count == 0)
            throw new InvalidEdit("rien à corriger");

        JsonObject changes = [];
        List<string> resets = [];

        foreach ((string field, JsonNode? value) in body)
        {
            if (!Fields.Contains(field))
                throw new InvalidEdit("champ inconnu : un artiste se corrige par " + string.Join(", ", Fields));

            if (value is null)
                resets.Add(field);
            else if (field == "mbid")
                throw new InvalidEdit("mbid : la fiche MusicBrainz se choisit par /api/artist/<bibliothèque>/<id>/musicbrainz ; seul null la rétablit ici");
            else
                changes[field] = Parse(field, value);
        }

        return (changes, resets);
    }

    /// <summary>Les champs corrigés, dans l'ordre où l'API les cite.</summary>
    public static List<string> Listed(JsonObject corrections) => [.. Fields.Where(corrections.ContainsKey)];

    /// <summary>Garde les corrections de l'artiste : `changes` posées, `resets` retirées ; rend celles qui restent. À appeler sous Writing.</summary>
    public static JsonObject Save(SqliteConnection connection, string library, string artistId, JsonObject changes, List<string> resets)
    {
        string key = Key(library, artistId);
        JsonObject corrections = EditRules.StillValid(connection.GetValue(key), Parse);

        foreach ((string field, JsonNode? value) in changes)
            corrections[field] = value?.DeepClone();

        foreach (string field in resets)
            corrections.Remove(field);

        EditRules.Store(connection, key, corrections);

        return corrections;
    }

    /// <summary>Le résumé : des paragraphes (retours à la ligne gardés), sans autre caractère de contrôle.</summary>
    private static string Summary(JsonNode? value)
    {
        string joined = RequestBody.AsText(value)?.Replace("\r\n", "\n") ?? throw new InvalidEdit("résumé : du texte, sans caractère de contrôle");

        if (joined.Any(x => char.IsControl(x) && x != '\n'))
            throw new InvalidEdit("résumé : du texte, sans caractère de contrôle");

        string summary = ScanText.Clean(joined);

        return ScanText.Length(summary) > SummaryMax ? throw new InvalidEdit($"résumé : {SummaryMax} caractères au plus") : summary;
    }

    [GeneratedRegex(@"\A(?:https?://(?:www\.)?musicbrainz\.org/artist/)?([0-9a-f]{8}(?:-[0-9a-f]{4}){3}-[0-9a-f]{12})/?\z", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex MbidForm();
}
