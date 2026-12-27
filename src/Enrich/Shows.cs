using System.Globalization;
using System.Numerics;
using System.Text.Json.Nodes;
using MediaHub.Catalog;
using MediaHub.Data;
using MediaHub.Scan;
using Microsoft.Data.Sqlite;

namespace MediaHub.Enrich;

/// <summary>Les séries enrichies depuis TMDB (synopsis de la série et de ses saisons, genres, année, casting, affiche) et les notes TMDB des films et des séries. Gardé dans la base et sur le disque : un rescan ne l'efface pas.</summary>
public static class Shows
{
    private const int CastSize = 20;
    private const int RatingStale = 30 * 24 * 3600;

    public static string ShowKey(string library, string item) => $"enrich:{library}:{item}";

    public static string PinKey(string item) => $"tmdb-pin:{item}";

    public static long Now() => DateTimeOffset.UtcNow.ToUnixTimeSeconds();

    /// <summary>Enrichit une série et garde le résultat (base et affiche) ; (fiche TMDB, données gardées), ou null si TMDB ne la trouve pas.</summary>
    public static (JsonNode? Show, JsonObject Data)? EnrichShow(Tmdb tmdb, string posters, SqliteConnection connection, MediaLibrary library, ItemRow item)
    {
        var meta = JsonNode.Parse(item.MetaText);
        string folder = Path.Combine(library.Path, meta.Field("folder").Str() ?? string.Empty);
        JsonNode? pin = connection.GetValue(PinKey(item.Id));
        JsonNode? forced = Values.Truthy(pin) ? pin : Values.Truthy(meta.Field("tmdb_pinned")) ? meta.Field("tmdb_pinned") : null;
        List<string> doubts = [];
        string? showId = ShowLookup.Resolve(tmdb, folder, forced is null ? null : Values.Show(forced), doubts);

        if (string.IsNullOrEmpty(showId))
            return null;

        JsonNode? show = tmdb.Series(showId);
        long id = long.Parse(showId, NumberStyles.AllowLeadingWhite | NumberStyles.AllowTrailingWhite | NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture);
        JsonObject data = new()
        {
            ["summary"] = show.Field("overview").TextOr(), ["genres"] = new JsonArray([.. show.Field("genres").List().Where(x => Values.Truthy(x.Field("name"))).Select(x => (JsonNode?)x.Field("name")?.DeepClone())]),
            ["year"] = string.Concat(show.Field("first_air_date").TextOr().EnumerateRunes().Take(4)), ["tmdb"] = id, ["tmdb_name"] = show.Field("name").TextOr(),
            ["seasons_total"] = show.Field("number_of_seasons")?.DeepClone(), ["episodes_total"] = show.Field("number_of_episodes")?.DeepClone(), ["status"] = show.Field("status").TextOr(),
            ["tmdb_rating"] = RatingOf(show, id, Now()), ["doubts"] = new JsonArray([.. doubts.Select(x => (JsonNode)x)])
        };

        if (Values.Truthy(show.Field("poster_path")))
        {
            string name = $"{showId}.jpg";
            File.WriteAllBytes(Path.Combine(posters, name), tmdb.Image(Values.Show(show.Field("poster_path")), "w500"));
            data["poster_file"] = name;
        }

        data["season_summaries"] = SeasonSummaries(tmdb, showId, meta.Field("seasons").List());
        (JsonArray? actors, JsonObject? ids) = CastWithIds(tmdb, showId);

        if (actors is null)          // TMDB n'a pas répondu : on garde ce qu'on avait, et sans `person_ids` la série sera refaite à la prochaine passe
        {
            JsonNode? before = connection.GetValue(ShowKey(library.Id, item.Id));
            data["actors"] = before.Field("actors")?.DeepClone() ?? new JsonArray();

            if (before is JsonObject kept && kept.ContainsKey("person_ids"))
                data["person_ids"] = kept["person_ids"]?.DeepClone();
        }
        else
        {
            data["actors"] = actors;
            data["person_ids"] = ids;
        }

        connection.SetValue(ShowKey(library.Id, item.Id), data);
        List<(string, JsonNode?)> fields = [("summary", data["summary"]), ("genres", data["genres"]), ("meta", new JsonObject(data.Where(x => x.Key is not ("summary" or "genres" or "year")).Select(x => KeyValuePair.Create(x.Key, x.Value?.DeepClone()))))];

        if (((string)data["year"]!).Length > 0)
            fields.Add(("year", data["year"]));

        UpdateItem(connection, item.Id, fields);

        return (show, data);
    }

    /// <summary>Fixe la fiche TMDB de la série et l'enrichit à nouveau ; si TMDB refuse, le choix d'avant est rendu.</summary>
    public static (JsonNode? Show, JsonObject Data)? Choose(Tmdb tmdb, string posters, SqliteConnection connection, MediaLibrary library, ItemRow item, BigInteger showId)
    {
        JsonNode? before = connection.GetValue(PinKey(item.Id));
        connection.SetValue(PinKey(item.Id), JsonNode.Parse(showId.ToString(CultureInfo.InvariantCulture)));

        try
        {
            return EnrichShow(tmdb, posters, connection, library, item);
        }
        catch
        {
            if (Values.Truthy(before))
                connection.SetValue(PinKey(item.Id), before);
            else
                connection.Execute("DELETE FROM kv WHERE key=@1", PinKey(item.Id));

            throw;
        }
    }

    /// <summary>Retire la fiche choisie et enrichit la série comme avant (le nom du dossier décide) ; si TMDB échoue ou ne trouve rien, le choix est rendu.</summary>
    public static (JsonNode? Show, JsonObject Data)? Unpin(Tmdb tmdb, string posters, SqliteConnection connection, MediaLibrary library, ItemRow item)
    {
        JsonNode? before = connection.GetValue(PinKey(item.Id));
        connection.Execute("DELETE FROM kv WHERE key=@1", PinKey(item.Id));
        (JsonNode?, JsonObject)? found = null;

        try
        {
            found = EnrichShow(tmdb, posters, connection, library, item);
        }
        finally
        {
            if (found is null && Values.Truthy(before))
                connection.SetValue(PinKey(item.Id), before);
        }

        return found;
    }

    public static JsonObject EnrichAll(HubConfig config, Database db, MediaLibrary library, Action<string> log, bool force)
    {
        (Tmdb tmdb, string posters) = Tmdb.Open(config);
        using SqliteConnection connection = db.Open();
        int done = 0, failed = 0;

        foreach (ItemRow item in connection.Query("SELECT * FROM items WHERE lib=@1 AND type='show' ORDER BY sort", ItemRow.Read, library.Id))
        {
            if (IsDone(connection, library, item, force))
                continue;

            (JsonNode? Show, JsonObject Data)? found;

            try
            {
                found = EnrichShow(tmdb, posters, connection, library, item);
            }
            catch (TmdbAuthError e)
            {
                throw new InvalidOperationException($"TMDB : {e.Message}");
            }
            catch (Exception e) when (e is WebError or IOException or UnauthorizedAccessException)
            {
                log($"  {item.Title} : {e.Message}");
                failed++;

                continue;
            }

            if (found is not (JsonNode show, JsonObject data))
            {
                log($"  {item.Title} : série introuvable sur TMDB");
                failed++;

                continue;
            }

            done++;
            log($"  {item.Title} -> {Values.Show(show.Field("name"))} ({(string)data["year"]!})");

            foreach (JsonNode? doubt in data["doubts"].List())
                log($"    /!\\ {(string)doubt!} : à vérifier sur la fiche (Changer la fiche TMDB)");
        }

        return new JsonObject { ["enriched"] = done, ["failed"] = failed };
    }

    /// <summary>La note d'une fiche TMDB : {"tmdb", "vote", "votes", "at"} ; `vote` vaut null quand personne n'a voté.</summary>
    public static JsonObject RatingOf(JsonNode? sheet, long tmdbId, long now)
    {
        long votes = Values.Truthy(sheet.Field("vote_count")) ? (long)Math.Truncate(Lenient.Float(sheet.Field("vote_count")) ?? 0) : 0;
        JsonNode? vote = sheet.Field("vote_average");
        double? average = votes != 0 && Values.Truthy(vote) ? Lenient.Round(Lenient.Float(vote) ?? 0, 1) : null;

        return new JsonObject { ["tmdb"] = tmdbId, ["vote"] = average is double value ? StoredJson.Real(value) : null, ["votes"] = votes, ["at"] = now };
    }

    /// <summary>Les notes TMDB des films ou des séries d'une bibliothèque qui n'en ont pas de fraîche, demandées à TMDB lui-même (pas au cache). `since` : le début de la tâche.</summary>
    public static JsonObject Ratings(HubConfig config, Database db, MediaLibrary library, Action<string> log, bool force, long since)
    {
        (string kind, string endpoint) = library.Kind == "movies" ? ("movie", "movie/") : ("show", "tv/");
        (Tmdb tmdb, _) = Tmdb.Open(config, read: false);
        long now = Now();
        int rated = 0, failed = 0;
        using SqliteConnection connection = db.Open();

        foreach (ItemRow item in connection.Query("SELECT * FROM items WHERE lib=@1 AND type=@2 ORDER BY sort", ItemRow.Read, library.Id, kind))
        {
            if (TmdbOf(item.MetaText) is not long tmdbId || IsFresh(JsonNode.Parse(item.MetaText).Field("tmdb_rating"), tmdbId, now, force, since))
                continue;

            JsonNode? sheet;

            try
            {
                sheet = tmdb.Get($"{endpoint}{tmdbId}");
            }
            catch (TmdbAuthError e)
            {
                throw new InvalidOperationException($"TMDB : {e.Message}");
            }
            catch (WebError e)
            {
                log($"  {item.Title} : pas de note ({e.Message})");
                failed++;

                continue;
            }

            if (KeepRating(connection, library, item, RatingOf(sheet, tmdbId, now)))
                rated++;
            else
                log($"  {item.Title} : fiche TMDB changée pendant la passe, note laissée");
        }

        log(failed > 0 ? $"  Notes TMDB : {rated} demandée(s), {failed} en échec" : $"  Notes TMDB : {rated} demandée(s)");

        return new JsonObject { ["rated"] = rated, ["failed"] = failed };
    }

    /// <summary>L'identifiant TMDB que porte le `meta` d'un élément, ou null.</summary>
    public static long? TmdbOf(string metaText) => JsonRead.Parse(metaText) is var meta && meta.ValueKind == System.Text.Json.JsonValueKind.Object ? SagaFile.FilmId(meta.Get("tmdb")) : null;

    /// <summary>Complète un élément : `meta` est fusionné, le reste remplace, dans l'ordre donné.</summary>
    public static void UpdateItem(SqliteConnection connection, string id, List<(string Column, JsonNode? Value)> fields)
    {
        if (connection.One("SELECT meta FROM items WHERE id=@1", x => x.Text("meta"), id) is not string before)
            return;

        List<object?> values = [];

        foreach ((string column, JsonNode? value) in fields)
        {
            if (column == "meta")
            {
                var merged = (JsonObject)JsonNode.Parse(before)!;

                foreach ((string key, JsonNode? field) in (JsonObject)value!)
                    merged[key] = field?.DeepClone();

                values.Add(StoredJson.Dump(merged));
            }
            else
            {
                values.Add(column == "genres" ? StoredJson.Dump(value) : LibraryScan.Bound(value));
            }
        }

        values.Add(id);
        connection.Execute($"UPDATE items SET {string.Join(", ", fields.Select((x, i) => $"{x.Column}=@{i + 1}"))} WHERE id=@{fields.Count + 1}", [.. values]);
    }

    private static bool IsDone(SqliteConnection connection, MediaLibrary library, ItemRow item, bool force) => !force && connection.GetValue(ShowKey(library.Id, item.Id)) is JsonObject before && before.Count > 0 && before.ContainsKey("season_summaries") && before.ContainsKey("doubts") && before.ContainsKey("person_ids");

    private static JsonObject SeasonSummaries(Tmdb tmdb, string showId, IEnumerable<JsonNode?> seasons)
    {
        JsonObject found = [];

        foreach (JsonNode? number in seasons)
        {
            string overview;

            try
            {
                overview = tmdb.Season(showId, Values.Show(number)).Field("overview").TextOr();
            }
            catch (WebError)
            {
                continue;
            }

            if (overview.Length > 0)
                found[Values.Show(number)] = overview;
        }

        return found;
    }

    /// <summary>([acteurs], {nom: identifiant TMDB}) du casting de la série entière : les plus présents, avec leur rôle principal ; (null, null) quand TMDB ne répond pas. Deux homonymes du casting n'ont pas d'identifiant.</summary>
    private static (JsonArray?, JsonObject?) CastWithIds(Tmdb tmdb, string showId)
    {
        List<JsonNode?> people;

        try
        {
            people = [.. tmdb.AggregateCredits(showId).Field("cast").List()];
        }
        catch (WebError)
        {
            return (null, null);
        }

        people = [.. people.Where(x => Values.Truthy(x.Field("name"))).OrderBy(x => -x.Field("total_episode_count").Number()).ThenBy(x => x is JsonObject o && o.ContainsKey("order") ? o["order"].Number() : 9999).Take(CastSize)];
        List<JsonNode?> valid = [.. people.Where(x => x.Field("id").Integer() is > 0 && x.Field("id")!.GetValueKind() == System.Text.Json.JsonValueKind.Number)];
        Dictionary<string, HashSet<long>> seen = [];

        foreach (JsonNode? person in valid)
            (seen.TryGetValue(PeopleIndex.KeyOf((string)person.Field("name")!), out HashSet<long>? ids) ? ids : seen[PeopleIndex.KeyOf((string)person.Field("name")!)] = []).Add(person.Field("id").Integer()!.Value);

        JsonObject named = [];

        foreach (JsonNode? person in valid.Where(x => seen[PeopleIndex.KeyOf((string)x.Field("name")!)].Count == 1))
            named[(string)person.Field("name")!] = person.Field("id").Integer();

        return (new JsonArray([.. people.Select(x => (JsonNode)new JsonObject { ["name"] = x.Field("name")?.DeepClone(), ["role"] = MainRole(x) })]), named);
    }

    /// <summary>Le rôle où la personne joue le plus d'épisodes ; vide si TMDB n'en donne aucun.</summary>
    private static string MainRole(JsonNode? person) => person.Field("roles").List().OrderBy(x => -x.Field("episode_count").Number()).FirstOrDefault() is JsonNode role ? role.Field("character").TextOr() : string.Empty;

    private static bool IsFresh(JsonNode? rating, long tmdbId, long now, bool force, long since)
    {
        if (rating is not JsonObject || rating.Field("tmdb").Integer() != tmdbId)
            return false;

        long at = rating.Field("at").Integer() ?? 0;

        return force ? at >= since : now - at < RatingStale;
    }

    /// <summary>Garde une note dans la fiche de l'élément et dans l'élément lui-même ; faux, sans rien écrire, si l'élément a changé de fiche TMDB entre-temps.</summary>
    private static bool KeepRating(SqliteConnection connection, MediaLibrary library, ItemRow item, JsonObject rating)
    {
        if (connection.One("SELECT meta FROM items WHERE id=@1", x => x.Text("meta"), item.Id) is not string meta || TmdbOf(meta) != rating["tmdb"].Integer())
            return false;

        string key = ShowKey(library.Id, item.Id);
        JsonObject kept = connection.GetValue(key) as JsonObject ?? [];
        kept["tmdb_rating"] = rating.DeepClone();
        connection.SetValue(key, kept);
        UpdateItem(connection, item.Id, [("meta", new JsonObject { ["tmdb_rating"] = rating.DeepClone() })]);

        return true;
    }
}
