using System.Security.Cryptography;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using MediaHub.Data;
using MediaHub.Http;
using MediaHub.Scan;
using MediaWorkshop.Common;
using Microsoft.Data.Sqlite;

namespace MediaHub.Playlists;

public sealed record PlaylistTrack(string Id, string Title, string Artist, string Album, string Item, double Duration, double? Number, string Cover, string File);

/// <summary>Une playlist ; `Tracks` et `Missing` (les pistes disparues ou cachées) ne sont là que dans le détail.</summary>
public sealed record PlaylistView(string Id, string Name, int Count, double Duration, IReadOnlyList<string> Covers, IReadOnlyList<string> CoverUrls, long Updated)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<PlaylistTrack>? Tracks { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? Missing { get; init; }
}

/// <summary>Les playlists d'un compte. Seuls des identifiants de pistes sont gardés : une piste dont le fichier disparaît n'est plus montrée, et revient avec lui.</summary>
public sealed class PlaylistStore(Database db)
{
    private const int MaxNameLength = 80;
    private const int MaxTracks = 5000;

    public List<PlaylistView> All(string profile, HashSet<string>? visible)
    {
        using SqliteConnection connection = db.Open();

        return [.. connection.Query("SELECT * FROM playlists WHERE profile=@1 ORDER BY name COLLATE NOCASE", Row.Read, profile).Select(x => View(connection, x, visible, false))];
    }

    public PlaylistView Detail(string profile, string id, HashSet<string>? visible)
    {
        using SqliteConnection connection = db.Open();

        return View(connection, Get(connection, profile, id), visible, true);
    }

    /// <summary>Crée une playlist, ou reprend celle qui porte déjà ce nom ; rien n'est créé si aucune des pistes données n'est valide.</summary>
    public string Create(string profile, JsonNode? name, JsonArray tracks, HashSet<string>? visible)
    {
        string clean = CleanName(name);

        return db.Write(connection =>
        {
            string? id = connection.Query("SELECT * FROM playlists WHERE profile=@1", Row.Read, profile).FirstOrDefault(x => CaseFolding.Fold(x.Name) == CaseFolding.Fold(clean))?.Id;

            if (id is null)
            {
                id = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(8));
                connection.Execute("INSERT INTO playlists(id, profile, name, created, updated) VALUES(@1,@2,@3,@4,@4)", id, profile, clean, Now());
            }

            if (tracks.Count > 0)
                Append(connection, id, tracks, visible);

            return id;
        });
    }

    public void Add(string profile, string id, JsonArray tracks, HashSet<string>? visible) => db.Write(connection =>
    {
        Get(connection, profile, id);

        return Append(connection, id, tracks, visible);
    });

    /// <summary>Retire la piste à cette position de la liste affichée, donc sans compter les pistes disparues.</summary>
    public void Remove(string profile, string id, int? index, HashSet<string>? visible) => db.Write(connection =>
    {
        Get(connection, profile, id);
        List<string> order = Order(connection, id);
        List<int> shown = Shown(connection, order, visible);
        order.RemoveAt(shown[Position(index, shown.Count)]);

        return Save(connection, id, order);
    });

    /// <summary>Déplace une piste dans la liste affichée ; les pistes disparues passent à la fin.</summary>
    public void Move(string profile, string id, int? from, int? to, HashSet<string>? visible) => db.Write(connection =>
    {
        Get(connection, profile, id);
        List<string> order = Order(connection, id);
        List<int> shown = Shown(connection, order, visible);
        List<string> tracks = [.. shown.Select(x => order[x])];
        int target = Position(to, shown.Count);
        string moved = tracks[Position(from, shown.Count)];
        tracks.RemoveAt(from!.Value);
        tracks.Insert(target, moved);

        return Save(connection, id, [.. tracks, .. order.Where((_, i) => !shown.Contains(i))]);
    });

    public void Rename(string profile, string id, JsonNode? name) => db.Write(connection =>
    {
        Get(connection, profile, id);

        return connection.Execute("UPDATE playlists SET name=@1, updated=@2 WHERE id=@3", CleanName(name), Now(), id);
    });

    public void Delete(string profile, string id) => db.Write(connection =>
    {
        Get(connection, profile, id);
        connection.Execute("DELETE FROM playlist_tracks WHERE playlist_id=@1", id);

        return connection.Execute("DELETE FROM playlists WHERE id=@1", id);
    });

    private static PlaylistView View(SqliteConnection connection, Row row, HashSet<string>? visible, bool detailed)
    {
        List<string> order = Order(connection, row.Id);
        Dictionary<string, PlaylistTrack> known = Known(connection, order, visible);
        List<PlaylistTrack> tracks = [.. order.Where(known.ContainsKey).Select(x => known[x])];
        List<string> covers = [.. tracks.Select(x => x.Item).Distinct().Take(4)];

        return new PlaylistView(row.Id, row.Name, tracks.Count, tracks.Sum(x => x.Duration), covers, [.. covers.Select(Cover)], row.Updated) { Tracks = detailed ? tracks : null, Missing = detailed ? order.Count - tracks.Count : null };
    }

    private static int Append(SqliteConnection connection, string id, JsonArray tracks, HashSet<string>? visible)
    {
        List<string> wanted = [.. tracks.Select(RequestBody.AsText).OfType<string>()];
        Dictionary<string, PlaylistTrack> known = Known(connection, wanted, visible);
        List<string> fresh = [.. wanted.Where(known.ContainsKey)];
        List<string> order = Order(connection, id);

        if (fresh.Count == 0)
            throw new HttpError(400, "aucune piste valide à ajouter");

        if (order.Count + fresh.Count > MaxTracks)
            throw new HttpError(400, $"une playlist ne peut pas dépasser {MaxTracks} pistes");

        return Save(connection, id, [.. order, .. fresh]);
    }

    private static int Save(SqliteConnection connection, string id, List<string> order)
    {
        connection.Execute("DELETE FROM playlist_tracks WHERE playlist_id=@1", id);

        for (int i = 0; i < order.Count; i++)
            connection.Execute("INSERT INTO playlist_tracks(playlist_id, pos, entry_id) VALUES(@1,@2,@3)", id, i, order[i]);

        return connection.Execute("UPDATE playlists SET updated=@1 WHERE id=@2", Now(), id);
    }

    /// <summary>Les pistes audio qui existent encore et que le compte voit. La liste passe en un seul paramètre JSON : pas de limite au nombre d'identifiants.</summary>
    private static Dictionary<string, PlaylistTrack> Known(SqliteConnection connection, IEnumerable<string> ids, HashSet<string>? visible)
    {
        var wanted = new JsonArray([.. ids.Distinct().Select(x => (JsonNode?)x)]);
        List<(string Library, PlaylistTrack Track)> found = connection.Query("SELECT e.id, e.lib, e.title, e.duration, e.number, e.meta, i.title AS album, i.id AS album_id FROM entries e JOIN items i ON i.id=e.item_id WHERE e.kind='audio' AND e.id IN (SELECT value FROM json_each(@1))", x => (x.Text("lib"), Track(x)), wanted.ToJsonString());

        return found.Where(x => visible is null || visible.Contains(x.Library)).ToDictionary(x => x.Track.Id, x => x.Track);
    }

    private static PlaylistTrack Track(SqliteDataReader row)
    {
        JsonObject info = Json.Object(RequestBody.Parse(System.Text.Encoding.UTF8.GetBytes(row.Text("meta")))?["info"]);

        return new PlaylistTrack(row.Text("id"), row.Text("title"), Json.Text(info["artist"]), row.Text("album"), row.Text("album_id"), row.DoubleOrNull("duration") ?? 0, row.DoubleOrNull("number"), Cover(row.Text("album_id")), $"/media/{row.Text("id")}/file");
    }

    private static Row Get(SqliteConnection connection, string profile, string id) => connection.One("SELECT * FROM playlists WHERE id=@1 AND profile=@2", Row.Read, id, profile) ?? throw new HttpError(404, "playlist inconnue");

    private static List<string> Order(SqliteConnection connection, string id) => connection.Query("SELECT entry_id FROM playlist_tracks WHERE playlist_id=@1 ORDER BY pos", x => x.Text("entry_id"), id);

    private static List<int> Shown(SqliteConnection connection, List<string> order, HashSet<string>? visible)
    {
        Dictionary<string, PlaylistTrack> known = Known(connection, order, visible);

        return [.. Enumerable.Range(0, order.Count).Where(x => known.ContainsKey(order[x]))];
    }

    private static int Position(int? index, int count) => index >= 0 && index < count ? index.Value : throw new HttpError(400, "position invalide");

    /// <summary>Le nom sans espaces de trop, coupé ; un nombre s'écrit en texte, 400 pour un nom vide.</summary>
    private static string CleanName(JsonNode? name)
    {
        string clean = CaseFolding.Squeeze(Values.Text(name));

        return clean.Length > 0 ? string.Concat(clean.EnumerateRunes().Take(MaxNameLength)) : throw new HttpError(400, "donne un nom à la playlist");
    }

    private static string Cover(string itemId) => $"/img/item/{itemId}";

    private static long Now() => DateTimeOffset.UtcNow.ToUnixTimeSeconds();

    private sealed record Row(string Id, string Name, long Updated)
    {
        public static Row Read(SqliteDataReader row) => new(row.Text("id"), row.Text("name"), row.Long("updated"));
    }
}
