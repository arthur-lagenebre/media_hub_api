using System.Text.Json.Nodes;
using MediaHub.Data;
using MediaHub.Http;
using Microsoft.Data.Sqlite;

namespace MediaHub.Accounts;

/// <summary>Les réglages d'un compte, qui le suivent d'un appareil à l'autre ; ce qui dépend de l'écran reste dans le navigateur.</summary>
public sealed class PreferenceStore(Database db)
{
    public const string Key = "prefs:";

    private const int MaxLanguages = 8;

    /// <summary>Chaque réglage, sa valeur par défaut et les valeurs qu'il accepte.</summary>
    private static readonly (string Name, string Default, string[] Values)[] Choices =
    [
        ("music_view", "albums", ["albums", "artists"]),
        ("movie_view", "sagas", ["sagas", "films"]),
        ("home_latest", "show", ["show", "hide"]),
        ("home_unseen", "show", ["show", "hide"]),
        ("home_shelf_rows", "2", ["1", "2", "3"]),
        ("home_unseen_count", "12", ["6", "12", "18", "24"]),
        ("home_unseen_sort", "random", ["random", "rating", "added"]),
        ("home_requests", "show", ["show", "hide"]),
        ("home_recommend", "show", ["show", "hide"]),
        ("hide_spoilers", "show", ["show", "image", "image_summary", "all"]),
        ("sub_mode", "forced", ["never", "forced", "foreign", "always"])
    ];

    private static readonly string[] LanguageLists = ["audio_langs", "sub_langs"];
    private static readonly HashSet<string> Languages = ["fr", "en", "es", "de", "it", "ja", "pt", "nl", "sv", "da", "no", "fi", "pl", "ru", "ko", "zh", "ar", "he", "tr"];

    /// <summary>L'ancien nombre de cartes de l'accueil, en rangées, pour un compte qui n'a pas encore choisi `home_shelf_rows`.</summary>
    private static readonly Dictionary<string, string> RowsOfCards = new() { ["6"] = "1", ["12"] = "2", ["18"] = "3", ["24"] = "3" };

    public JsonObject Load(string id)
    {
        using SqliteConnection connection = db.Open();

        return Complete(Kept(connection, id));
    }

    public JsonObject Save(string id, JsonObject changes)
    {
        if (changes.Count == 0)
            throw new HttpError(400, "aucun réglage à changer");

        foreach ((string name, JsonNode? value) in changes)
        {
            if (!LanguageLists.Contains(name) && Choices.All(x => x.Name != name))
                throw new HttpError(400, $"réglage inconnu : {name}");

            if (!IsValid(name, value))
                throw new HttpError(400, $"valeur inconnue pour {name} : {RequestBody.AsText(value) ?? value?.ToJsonString(Reply.Options) ?? "null"}");
        }

        return db.Write(connection =>
        {
            JsonObject kept = Kept(connection, id);

            foreach ((string name, JsonNode? value) in changes)
                kept[name] = value!.DeepClone();

            connection.SetValue(Key + id, kept);

            return Complete(kept);
        });
    }

    private static JsonObject Kept(SqliteConnection connection, string id) => connection.GetValue(Key + id) as JsonObject ?? [];

    /// <summary>Tous les réglages : ce que le compte a choisi, sinon la valeur par défaut, y compris quand son choix n'est plus permis.</summary>
    private static JsonObject Complete(JsonObject kept)
    {
        var settings = new JsonObject();

        foreach ((string name, string fallback, _) in Choices)
            settings[name] = IsValid(name, kept[name]) ? kept[name]!.DeepClone() : fallback;

        if (!IsValid("home_shelf_rows", kept["home_shelf_rows"]) && IsValid("home_unseen_count", kept["home_unseen_count"]))
            settings["home_shelf_rows"] = RowsOfCards[RequestBody.AsText(kept["home_unseen_count"])!];

        foreach (string name in LanguageLists)
            settings[name] = IsValid(name, kept[name]) ? kept[name]!.DeepClone() : new JsonArray();

        return settings;
    }

    private static bool IsValid(string name, JsonNode? value)
    {
        if (!LanguageLists.Contains(name))
            return RequestBody.AsText(value) is string choice && Choices.First(x => x.Name == name).Values.Contains(choice);

        return value is JsonArray { Count: <= MaxLanguages } codes && codes.All(x => RequestBody.AsText(x) is string code && Languages.Contains(code)) && codes.Select(RequestBody.AsText).Distinct().Count() == codes.Count;
    }
}
