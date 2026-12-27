using System.Text.Json.Nodes;
using MediaHub.Data;
using MediaHub.Http;
using Microsoft.Data.Sqlite;

namespace MediaHub.Scan;

/// <summary>Les corrections qu'un album reçoit dans le hub (titre, année, genres, label, type de sortie), gardées dans kv sous « edit:&lt;bibliothèque&gt;:&lt;album&gt; » et réappliquées à chaque scan ; la ligne corrigée garde dans meta["original"] ce que valaient les champs corrigés.</summary>
public static class AlbumEdits
{
    /// <summary>Lire les corrections puis écrire la bibliothèque (scan), lire une ligne puis la réécrire (correction) : l'un après l'autre, jamais entrelacés.</summary>
    public static readonly Lock Writing = new();

    private static readonly string[] Fields = ["title", "year", "genres", "label", "type"];
    private static readonly string[] ReleaseTypes = ["album", "ep", "single", "compilation", "live", "soundtrack", "remix"];
    private const int TitleMax = 300, GenresMax = 20, GenreMax = 60, LabelMax = 200, YearMin = 1000;

    /// <summary>{id d'album: corrections encore valables} gardées pour une bibliothèque.</summary>
    public static Dictionary<string, JsonObject> OfLibrary(SqliteConnection connection, string library)
    {
        string prefix = $"edit:{library}:";
        Dictionary<string, JsonObject> found = [];

        foreach ((string key, string value) in connection.Query("SELECT key, value FROM kv WHERE key LIKE @1", x => (x.Text("key"), x.Text("value")), prefix + "%"))
        {
            JsonObject corrections = Kept(ScanRows.Parse(value));

            if (corrections.Count > 0)
                found[Skip(key, ScanText.Length(prefix))] = corrections;
        }

        return found;
    }

    /// <summary>Les lignes d'un scan, chaque album corrigé avec ses corrections.</summary>
    public static List<JsonObject> ApplyAll(List<JsonObject> items, Dictionary<string, JsonObject> edits) => [.. items.Select(x => (string?)x["type"] == "album" && edits.TryGetValue((string)x["id"]!, out JsonObject? corrections) ? Apply(x, corrections) : x)];

    /// <summary>Les corrections de `stored` encore valables : un champ inconnu ou abîmé est ignoré.</summary>
    public static JsonObject Kept(JsonNode? stored)
    {
        return EditRules.StillValid(stored, Parse);
    }

    /// <summary>La ligne d'un album avec ses corrections, les valeurs d'origine gardées dans meta["original"].</summary>
    public static JsonObject Apply(JsonObject row, JsonObject corrections)
    {
        row = Restore(row);

        if (corrections.Count == 0)
            return row;

        var meta = (JsonObject)JsonNode.Parse((string)row["meta"]!)!;
        JsonNode types = meta["release_types"]?.DeepClone() ?? new JsonArray();
        JsonObject original = new() { ["title"] = row["title"]?.DeepClone(), ["year"] = row["year"]?.DeepClone(), ["genres"] = JsonNode.Parse((string)row["genres"]!), ["label"] = meta.ContainsKey("label") ? meta["label"]?.DeepClone() : "", ["type"] = types.DeepClone() };

        if (corrections["title"] is JsonNode title)
            PutTitle(row, (string)title!);

        if (corrections["year"] is JsonNode year)
            row["year"] = year.DeepClone();

        if (corrections["genres"] is JsonNode genres)
            row["genres"] = StoredJson.Dump(genres);

        if (corrections["label"] is JsonNode label)
            meta["label"] = label.DeepClone();

        if (corrections["type"] is JsonNode type)
            PutTypes(meta, new JsonArray([type.DeepClone(), .. (types as JsonArray ?? []).Skip(1).Where(x => !Values.Same(x, type)).Select(x => x?.DeepClone())]));

        meta["original"] = new JsonObject(Fields.Where(corrections.ContainsKey).Select(x => KeyValuePair.Create(x, original[x]?.DeepClone())));
        row["meta"] = StoredJson.Dump(meta);

        return row;
    }

    /// <summary>La ligne telle que les étiquettes la donnent : les valeurs de meta["original"] remises.</summary>
    private static JsonObject Restore(JsonObject source)
    {
        var row = (JsonObject)source.DeepClone();
        var meta = (JsonObject)JsonNode.Parse((string)row["meta"]!)!;
        JsonNode? original = meta["original"];
        meta.Remove("original");

        if (Values.Truthy(original) && original is JsonObject kept)
        {
            if (kept.ContainsKey("title"))
                PutTitle(row, Values.Show(kept["title"]));

            if (kept.ContainsKey("year"))
                row["year"] = kept["year"]?.DeepClone();

            if (kept.ContainsKey("genres"))
                row["genres"] = StoredJson.Dump(kept["genres"]);

            if (kept.ContainsKey("label"))
                meta["label"] = kept["label"]?.DeepClone();

            if (kept.ContainsKey("type"))
                PutTypes(meta, kept["type"]?.DeepClone());
        }

        row["meta"] = StoredJson.Dump(meta);

        return row;
    }

    private static void PutTitle(JsonObject row, string title)
    {
        row["title"] = title;
        row["sort"] = ScanText.SortKey(title);
        row["letter"] = ScanText.Initial(title);
    }

    private static void PutTypes(JsonObject meta, JsonNode? types)
    {
        if (Values.Truthy(types))
            meta["release_types"] = types;
        else
            meta.Remove("release_types");
    }

    /// <summary>La valeur d'un champ, acceptée et nettoyée ; InvalidEdit sinon, et pour un champ inconnu null.</summary>
    private static JsonNode? Parse(string field, JsonNode? value) => field switch
    {
        "title" => EditRules.Required(value, TitleMax, "titre"),
        "year" => EditRules.Year(value),
        "genres" => EditRules.GenreList(value),
        "label" => EditRules.Text(value, LabelMax, "label"),
        "type" => RequestBody.AsText(value) is string kind && ReleaseTypes.Contains(kind) ? kind : throw new InvalidEdit("type : " + string.Join(", ", ReleaseTypes)),
        _ => null
    };

    /// <summary>(corrections, champs à rétablir) d'une requête : null rétablit un champ ; `poster` ne se rétablit que ainsi (l'image s'envoie à part). InvalidEdit au moindre champ inconnu ou hors bornes : tout ou rien.</summary>
    public static (JsonObject Changes, List<string> Resets) ParseBody(JsonObject body)
    {
        JsonObject changes = [];
        List<string> resets = [];

        foreach ((string field, JsonNode? value) in body)
        {
            if (!Fields.Contains(field) && field != "poster")
                throw new InvalidEdit("champ inconnu : un album se corrige par " + string.Join(", ", [.. Fields, "poster"]));

            if (value is null)
                resets.Add(field);
            else if (field == "poster")
                throw new InvalidEdit("poster : seul null le rétablit ; l'image s'envoie à /api/item/<id>/poster");
            else
                changes[field] = Parse(field, value);
        }

        return body.Count == 0 ? throw new InvalidEdit("rien à corriger") : (changes, resets);
    }

    /// <summary>Les champs corrigés, dans l'ordre où l'API les cite.</summary>
    public static List<string> Listed(JsonObject corrections) => [.. Fields.Where(corrections.ContainsKey)];

    /// <summary>Garde les corrections de l'album `row` (sa ligne de items) et réécrit la ligne tout de suite ; rend les corrections qui restent. À appeler sous Writing.</summary>
    public static JsonObject Save(SqliteConnection connection, JsonObject row, JsonObject changes, List<string> resets)
    {
        string key = $"edit:{(string)row["lib"]!}:{(string)row["id"]!}";
        JsonObject corrections = Kept(connection.GetValue(key));

        foreach ((string field, JsonNode? value) in changes)
            corrections[field] = value?.DeepClone();

        foreach (string field in resets)
            corrections.Remove(field);

        EditRules.Store(connection, key, corrections);
        JsonObject written = Apply(row, corrections);
        connection.Execute("UPDATE items SET title=@1, sort=@2, letter=@3, year=@4, genres=@5, meta=@6 WHERE id=@7", (string?)written["title"], (string?)written["sort"], (string?)written["letter"], LibraryScan.Bound(written["year"]), (string?)written["genres"], (string?)written["meta"], (string)written["id"]!);

        return corrections;
    }

    private static string Skip(string text, int count) => string.Concat(text.EnumerateRunes().Skip(count).Select(x => x.ToString()));
}
