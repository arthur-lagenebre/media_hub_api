using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using MediaHub.Catalog;
using MediaHub.Data;
using MediaHub.Http;
using Microsoft.Data.Sqlite;

namespace MediaHub.Requests;

/// <summary>Une ligne de `requests`, avec ce que la requête y a joint (message, date et `ack` du compte, ou s'il en est).</summary>
public sealed class RequestRow
{
    public long Id { get; init; }
    public string Kind { get; init; } = string.Empty;
    public long? Tmdb { get; init; }
    public string? NameKey { get; init; }
    public string? Mbid { get; init; }
    public string Title { get; init; } = string.Empty;
    public string Year { get; init; } = string.Empty;
    public string Status { get; set; } = string.Empty;
    public string Reason { get; init; } = string.Empty;
    public long Created { get; init; }
    public long Updated { get; set; }
    public bool Mine { get; init; }

    public bool IsArtist => Kind == RequestRules.Artist;

    /// <summary>Ce qui désigne la demande parmi celles de sa sorte : l'identifiant TMDB, ou le nom comparable d'un artiste.</summary>
    public string Key => IsArtist ? NameKey ?? string.Empty : Tmdb?.ToString(CultureInfo.InvariantCulture) ?? string.Empty;

    public static RequestRow Read(SqliteDataReader row) => new()
    {
        Id = row.Long("id"), Kind = row.Text("kind"), Tmdb = row.LongOrNull("tmdb"), NameKey = Optional(row, "name_key"), Mbid = Optional(row, "mbid"), Title = Optional(row, "title") ?? string.Empty, Year = Optional(row, "year") ?? string.Empty,
        Status = row.Text("status"), Reason = Optional(row, "reason") ?? string.Empty, Created = Has(row, "created") ? row.Long("created") : 0, Updated = row.Long("updated"), Mine = Has(row, "mine") && row.Flag("mine")
    };

    private static bool Has(SqliteDataReader row, string column) => Enumerable.Range(0, row.FieldCount).Any(x => row.GetName(x) == column);

    private static string? Optional(SqliteDataReader row, string column) => Has(row, column) ? row.TextOrNull(column) : null;
}

/// <summary>Les demandes : la liste d'attente des films, séries et artistes qu'un compte aimerait voir arriver. Un compte ne sait des autres que « quelqu'un l'a demandé » ; l'état « added » se calcule à la lecture.</summary>
public sealed class RequestStore(HubConfig config, Database database, DerivedCache cache)
{
    private const string Marked = "SELECT r.id, r.kind, r.tmdb, r.name_key, r.mbid, r.status, r.updated, MAX(u.user_id = @1) AS mine FROM requests r JOIN request_users u ON u.request_id = r.id ";

    /// <summary>Les demandes du compte, de la plus récente à la plus ancienne, avec son message et `ack`.</summary>
    public JsonArray Mine(string uid, HashSet<string>? visible)
    {
        using SqliteConnection connection = database.Open();
        var matcher = new RequestMatcher(config, cache, connection);
        List<(RequestRow Row, string Note, bool Ack, long Asked)> rows = connection.Query("SELECT r.*, u.note, u.ack, u.created AS asked FROM requests r JOIN request_users u ON u.request_id = r.id WHERE u.user_id=@1 ORDER BY u.created DESC, r.id DESC", x => (RequestRow.Read(x), x.Text("note"), x.Flag("ack"), x.Long("asked")), uid);
        Refresh(matcher, rows.Select(x => x.Row));

        return [.. rows.Select(x => (JsonNode)With(Shown(x.Row, matcher, visible), ("note", x.Note), ("ack", x.Ack), ("asked", x.Asked), ("mine", true)))];
    }

    /// <summary>Toutes les demandes, pour l'administrateur, chacune avec ses demandeurs ; `status` en garde une sorte.</summary>
    public JsonArray All(string uid, string? status)
    {
        if (status is not null && !RequestRules.Statuses.Contains(status))
            throw new RequestError(400, "statut inconnu (pending, added ou declined)");

        using SqliteConnection connection = database.Open();
        var matcher = new RequestMatcher(config, cache, connection);
        Dictionary<long, RequestRow> requests = [];
        Dictionary<long, JsonArray> users = [];
        List<long> order = [];

        foreach ((RequestRow row, JsonObject user) in connection.Query("SELECT r.*, u.user_id, u.note, u.created AS asked, COALESCE(a.name, '') AS name FROM requests r JOIN request_users u ON u.request_id = r.id LEFT JOIN users a ON a.id = u.user_id ORDER BY r.created DESC, r.id DESC, u.rowid", x => (RequestRow.Read(x), new JsonObject { ["id"] = x.Text("user_id"), ["name"] = x.Text("name"), ["note"] = x.Text("note"), ["created"] = x.Long("asked") })))
        {
            if (requests.TryAdd(row.Id, row))
            {
                order.Add(row.Id);
                users[row.Id] = [];
            }

            users[row.Id].Add(user);
        }

        Refresh(matcher, requests.Values);

        return [.. order.Select(x => requests[x]).Where(x => status is null || x.Status == status).Select(x => (JsonNode)With(Shown(x, matcher, null), ("users", users[x.Id]), ("mine", users[x.Id].Any(y => y?["id"]?.GetValue<string>() == uid))))];
    }

    /// <summary>Le nombre de demandes en attente, une fois retirées celles qui sont arrivées.</summary>
    public long PendingCount()
    {
        using SqliteConnection connection = database.Open();
        List<RequestRow> rows = connection.Query("SELECT id, kind, tmdb, name_key, mbid, status, updated FROM requests WHERE status='pending'", RequestRow.Read);
        Refresh(new RequestMatcher(config, cache, connection), rows);

        return rows.Count(x => x.Status == "pending");
    }

    /// <summary>Pour la recherche dans TMDB : la marque de chaque résultat déjà demandé, et l'élément qui y répond dans une bibliothèque que le compte voit.</summary>
    public void MarkResults(string uid, List<JsonObject> results, HashSet<string>? visible)
    {
        if (results.Count == 0)
            return;

        using SqliteConnection connection = database.Open();
        var matcher = new RequestMatcher(config, cache, connection);
        string ids = $"[{string.Join(',', results.Select(x => x["tmdb"]!.ToJsonString()).Distinct())}]";
        List<RequestRow> rows = connection.Query(Marked + "WHERE r.tmdb IN (SELECT value FROM json_each(@2)) GROUP BY r.id", RequestRow.Read, uid, ids);
        Promote(matcher, rows);
        Dictionary<(string, string), JsonObject> marks = rows.GroupBy(x => (x.Kind, x.Key)).ToDictionary(x => x.Key, x => Mark(x.Last()));

        foreach (JsonObject result in results)
        {
            (string kind, string tmdb) = (result["kind"]!.GetValue<string>(), result["tmdb"]!.ToJsonString());
            result["url"] = RequestRules.TmdbUrl(kind, long.Parse(tmdb, CultureInfo.InvariantCulture));

            if (marks.TryGetValue((kind, tmdb), out JsonObject? mark))
                result["request"] = mark.DeepClone();

            if (matcher.Find(kind, tmdb, null, visible) is Place place)
                result["item"] = place.Id;
        }
    }

    /// <summary>Les résultats d'une recherche d'artistes, chacun avec sa fiche MusicBrainz, la demande de ce nom quand quelqu'un l'a faite, et l'artiste quand il est déjà dans une bibliothèque que le compte voit.</summary>
    public JsonArray ArtistResults(string uid, List<JsonObject> results, HashSet<string>? visible)
    {
        if (results.Count == 0)
            return [];

        using SqliteConnection connection = database.Open();
        var matcher = new RequestMatcher(config, cache, connection);
        List<string> keys = [.. results.Select(x => CaseFolding.Comparable(x["name"]!.GetValue<string>()))];
        List<RequestRow> rows = connection.Query(Marked + "WHERE r.kind=@2 AND r.name_key IN (SELECT value FROM json_each(@3)) GROUP BY r.id", RequestRow.Read, uid, RequestRules.Artist, new JsonArray([.. keys.Distinct().Select(x => (JsonNode)x)]).ToJsonString());
        Promote(matcher, rows);
        var marks = rows.GroupBy(x => x.NameKey ?? string.Empty).ToDictionary(x => x.Key, x => Mark(x.Last()));
        JsonArray found = [];

        foreach ((JsonObject result, string key) in results.Zip(keys))
        {
            JsonObject row = With(result, ("url", RequestRules.MusicBrainzUrl(result["mbid"]!.GetValue<string>())));

            if (marks.TryGetValue(key, out JsonObject? mark))
                row["request"] = mark.DeepClone();

            if (matcher.Find(RequestRules.Artist, key, result["mbid"]!.GetValue<string>(), visible) is Place place)
                row["artist"] = ArtistPlace(place);

            found.Add(row);
        }

        return found;
    }

    /// <summary>Le compte demande un film, une série ou un artiste ; rend (demande, nouvelle ?). 409 quand l'élément est déjà dans une bibliothèque qu'il voit, quand la demande a été refusée, ou au-delà de `limit` demandes en attente.</summary>
    public (RequestRow Row, bool New) Create(string uid, RequestBody body, HashSet<string>? visible, int? limit, Func<string, long, (string Title, string Year)>? describe)
    {
        AskedRequest asked = RequestRules.Checked(body);

        using (SqliteConnection reading = database.Open())
            if (new RequestMatcher(config, cache, reading).Find(asked.Kind, asked.Key, asked.Mbid, visible) is Place place)
                throw new RequestError(409, "déjà dans la médiathèque", asked.IsArtist ? new JsonObject { ["artist"] = ArtistPlace(place) } : new JsonObject { ["item"] = place.Id });

        asked = Described(asked, uid, limit, describe);
        long now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        (RequestRow? existing, long? created) = database.Write(connection =>
        {
            (RequestRow? row, bool mine) = Existing(connection, asked, uid);

            if (mine)
                return (row, (long?)null);

            CheckRoom(connection, row, uid, limit);

            return (row, Store(connection, row, uid, asked, now));
        });

        if (created is not long id)
            return (existing!, false);

        using SqliteConnection connection = database.Open();
        RequestRow stored = connection.One("SELECT * FROM requests WHERE id=@1", RequestRow.Read, id)!;
        Promote(new RequestMatcher(config, cache, connection), [stored]);

        return (stored, existing is null);
    }

    /// <summary>Un compte retire sa demande (le dernier demandeur parti, elle disparaît) ; l'administrateur la supprime entière. 404 pour une demande inconnue ou qui n'est pas la sienne.</summary>
    public void Withdraw(string uid, long id, bool admin) => database.Write(connection =>
    {
        int gone;

        if (admin)
        {
            gone = connection.Execute("DELETE FROM requests WHERE id=@1", id);
            connection.Execute("DELETE FROM request_users WHERE request_id=@1", id);
        }
        else
        {
            gone = connection.Execute("DELETE FROM request_users WHERE request_id=@1 AND user_id=@2", id, uid);
            connection.Execute("DELETE FROM requests WHERE id=@1 AND NOT EXISTS (SELECT 1 FROM request_users WHERE request_id=@1)", id);
        }

        return gone == 0 ? throw new RequestError(404, "demande inconnue") : gone;
    });

    /// <summary>L'administrateur passe une demande à « added », « declined » (motif facultatif) ou la remet en « pending » ; 409 pour remettre en attente ce qui est déjà dans la médiathèque.</summary>
    public void SetStatus(long id, JsonNode? status, JsonNode? reason)
    {
        string state = RequestBody.AsText(status) is string text && RequestRules.Statuses.Contains(text) ? text : throw new RequestError(400, "statut inconnu (pending, added ou declined)");
        string motive = state == "declined" ? RequestRules.Text(reason, "motif") : string.Empty;

        if (state == "pending")
        {
            using SqliteConnection connection = database.Open();

            if (connection.One("SELECT id, kind, tmdb, name_key, mbid, status, updated FROM requests WHERE id=@1", RequestRow.Read, id) is RequestRow row && new RequestMatcher(config, cache, connection).Find(row.Kind, row.Key, row.Mbid, null) is not null)
                throw new RequestError(409, "L'élément est déjà dans la médiathèque : la demande ne peut pas rester en attente.");
        }

        database.Write(connection =>
        {
            if (connection.Execute("UPDATE requests SET status=@1, reason=@2, updated=@3 WHERE id=@4", state, motive, DateTimeOffset.UtcNow.ToUnixTimeSeconds(), id) == 0)
                throw new RequestError(404, "demande inconnue");

            return connection.Execute("UPDATE request_users SET ack=0 WHERE request_id=@1", id);
        });
    }

    /// <summary>Le compte a vu que sa demande est arrivée ; 404 pour une demande inconnue ou qui n'est pas la sienne.</summary>
    public void Acknowledge(string uid, long id)
    {
        if (database.Execute("UPDATE request_users SET ack=1 WHERE request_id=@1 AND user_id=@2", id, uid) == 0)
            throw new RequestError(404, "demande inconnue");
    }

    /// <summary>La réponse à une demande faite ou rejointe.</summary>
    public static JsonObject Reply(RequestRow row)
    {
        JsonObject reply = new() { ["id"] = row.Id, ["kind"] = row.Kind };

        if (!row.IsArtist)
            reply["tmdb"] = row.Tmdb;

        reply["status"] = row.Status;
        reply["mine"] = true;

        return reply;
    }

    /// <summary>`{"lib", "name", "id"?}` d'un artiste qui répond à une demande ; sans `id` quand sa fiche n'a pas d'adresse stable.</summary>
    public static JsonObject ArtistPlace(Place place)
    {
        JsonObject found = new() { ["lib"] = place.Library, ["name"] = place.Name };

        if (place.Id.Length > 0)
            found["id"] = place.Id;

        return found;
    }

    /// <summary>(titre, année) d'une demande : ce que le serveur sait d'un film ; sinon, pour une demande nouvelle, ce qu'en dit TMDB, après les 409 qui la perdraient d'avance ; sinon ce que le corps a dit.</summary>
    private AskedRequest Described(AskedRequest asked, string uid, int? limit, Func<string, long, (string Title, string Year)>? describe)
    {
        if (asked.IsArtist)
            return asked;

        (string Title, string Year)? known = asked.Kind == "movie" ? KnownFilm(asked.Tmdb) : null;

        if (known is null && describe is not null)
        {
            using SqliteConnection connection = database.Open();
            (RequestRow? row, _) = Existing(connection, asked, uid);

            if (row is null)
            {
                CheckRoom(connection, null, uid, limit);
                known = describe(asked.Kind, asked.Tmdb);
            }
        }

        return known is (string title, string year) ? asked with { Title = Head(title, RequestRules.MaxText), Year = Head(year, 4) } : asked;
    }

    /// <summary>(titre, année) d'un film que l'enrichissement a décrit : absent d'une saga, ou dans la filmographie d'une personne.</summary>
    private (string, string)? KnownFilm(long tmdb)
    {
        using SqliteConnection connection = database.Open();

        if (Named(connection.GetElement("sagainfo").Get("films").Get(tmdb.ToString(CultureInfo.InvariantCulture))) is (string, string) found)
            return found;

        foreach (string text in connection.Query("SELECT value FROM kv WHERE key LIKE 'personinfo:%' AND value LIKE @1", x => x.Text("value"), $"%\"tmdb\": {tmdb},%"))
            foreach (JsonElement film in JsonRead.Parse(text).Get("films").Items())
                if (film.Get("tmdb").Number() == tmdb && Named(film) is (string, string) hit)
                    return hit;

        return null;
    }

    private static (string, string)? Named(JsonElement film) => film.Get("title").Str() is { Length: > 0 } title ? (title, film.Get("year").Str() ?? string.Empty) : null;

    /// <summary>(la demande de cet élément ou null, ce compte en est-il) ; 409 quand elle a été refusée.</summary>
    private static (RequestRow?, bool) Existing(SqliteConnection connection, AskedRequest asked, string uid)
    {
        RequestRow? row = asked.IsArtist ? connection.One("SELECT * FROM requests WHERE kind=@1 AND name_key=@2", RequestRow.Read, asked.Kind, asked.Key) : connection.One("SELECT * FROM requests WHERE kind=@1 AND tmdb=@2", RequestRow.Read, asked.Kind, asked.Tmdb);

        if (row is { Status: "declined" })
            throw new RequestError(409, row.Reason.Length > 0 ? $"cette demande a été refusée : {row.Reason}" : "cette demande a été refusée");

        return (row, row is not null && connection.Number("SELECT 1 FROM request_users WHERE request_id=@1 AND user_id=@2", row.Id, uid) == 1);
    }

    /// <summary>409 quand le compte a déjà `limit` demandes en attente et que celle-ci en serait une de plus.</summary>
    private static void CheckRoom(SqliteConnection connection, RequestRow? row, string uid, int? limit)
    {
        long waiting = connection.Number("SELECT COUNT(*) FROM request_users u JOIN requests r ON r.id = u.request_id WHERE u.user_id=@1 AND r.status='pending'", uid);

        if (limit is int most && (row is null || row.Status == "pending") && waiting >= most)
            throw new RequestError(409, $"trop de demandes en attente ({most})");
    }

    /// <summary>Écrit la demande (nouvelle : déjà « added » si l'élément est là) et le compte parmi ses demandeurs ; une demande qu'on rejoint garde son titre et son premier `mbid`.</summary>
    private long Store(SqliteConnection connection, RequestRow? row, string uid, AskedRequest asked, long now)
    {
        long id;

        if (row is null)
        {
            string status = new RequestMatcher(config, cache, connection).Find(asked.Kind, asked.Key, asked.Mbid, null) is null ? "pending" : "added";
            connection.Execute("INSERT INTO requests(kind, tmdb, name_key, mbid, title, year, status, reason, created, updated) VALUES(@1,@2,@3,@4,@5,@6,@7,'',@8,@8)", asked.Kind, asked.IsArtist ? null : asked.Tmdb, asked.IsArtist ? asked.Key : null, asked.Mbid, asked.Title, asked.Year, status, now);
            id = connection.Number("SELECT last_insert_rowid()");
        }
        else
        {
            id = row.Id;

            if (asked.Mbid is not null)
                connection.Execute("UPDATE requests SET mbid=@1 WHERE id=@2 AND mbid IS NULL", asked.Mbid, id);
        }

        connection.Execute("INSERT INTO request_users(request_id, user_id, note, created, ack) VALUES(@1,@2,@3,@4,0)", id, uid, asked.Note, now);

        return id;
    }

    /// <summary>`rows` à jour de ce qui est arrivé ; la médiathèque n'est regardée que s'il y a une demande en attente.</summary>
    private static void Refresh(RequestMatcher matcher, IEnumerable<RequestRow> rows) => Promote(matcher, [.. rows]);

    private static void Promote(RequestMatcher matcher, IReadOnlyCollection<RequestRow> rows)
    {
        List<RequestRow> arrived = [.. rows.Where(x => x.Status == "pending" && matcher.Find(x.Kind, x.Key, x.Mbid, null) is not null)];

        if (arrived.Count == 0)
            return;

        long now = matcher.Promote([.. arrived.Select(x => x.Id).Distinct().Order()]);

        foreach (RequestRow row in arrived)
            (row.Status, row.Updated) = ("added", now);
    }

    /// <summary>Une demande telle que l'API la donne ; l'élément à ouvrir (ou la fiche de l'artiste) quand elle est arrivée dans une bibliothèque que le compte voit.</summary>
    private JsonObject Shown(RequestRow row, RequestMatcher matcher, HashSet<string>? visible)
    {
        Place? place = row.Status == "added" ? matcher.Find(row.Kind, row.Key, row.Mbid, visible) : null;
        JsonObject shown = new() { ["id"] = row.Id, ["kind"] = row.Kind, ["title"] = row.Title, ["year"] = row.Year, ["status"] = row.Status, ["reason"] = row.Reason, ["created"] = row.Created, ["updated"] = row.Updated };

        if (row.IsArtist)
        {
            shown["cover"] = string.Empty;

            if (row.Mbid is { Length: > 0 } mbid)
                (shown["mbid"], shown["url"]) = (mbid, RequestRules.MusicBrainzUrl(mbid));
        }
        else
        {
            long tmdb = row.Tmdb ?? 0;
            shown["tmdb"] = row.Tmdb;
            shown["cover"] = place is not null ? $"/img/item/{place.Id}" : !File.Exists(Path.Combine(config.Data, "tmdb", RequestRules.PosterFile(row.Kind, tmdb))) ? string.Empty : row.Kind == "movie" ? $"/img/film/{tmdb}" : $"/img/request/{row.Id}";
            shown["url"] = RequestRules.TmdbUrl(row.Kind, tmdb);
        }

        if (place is not null)
            shown[row.IsArtist ? "artist" : "item"] = row.IsArtist ? ArtistPlace(place) : place.Id;

        return shown;
    }

    /// <summary>Ce qu'un compte sait d'une demande : son état, si c'est la sienne, et alors seulement son identifiant.</summary>
    private static JsonObject Mark(RequestRow row) => row.Mine ? new JsonObject { ["status"] = row.Status, ["mine"] = true, ["id"] = row.Id } : new JsonObject { ["status"] = row.Status, ["mine"] = false };

    private static JsonObject With(JsonObject target, params (string Name, JsonNode? Value)[] fields)
    {
        foreach ((string name, JsonNode? value) in fields)
            target[name] = value;

        return target;
    }

    /// <summary>Les `count` premiers caractères (points de code) du texte.</summary>
    public static string Head(string text, int count) => string.Concat(text.EnumerateRunes().Take(count).Select(x => x.ToString()));
}
