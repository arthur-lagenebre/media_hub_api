using System.Text.Json.Serialization;
using MediaHub.Data;
using Microsoft.Data.Sqlite;

namespace MediaHub.Catalog;

/// <summary>Une demande de film, de série ou d'artiste ; `Mine` dit si le compte en est.</summary>
public sealed record MediaRequest(long Id, string Kind, long? Tmdb, string? NameKey, string? Mbid, string Title, string Year, string Status, bool Mine)
{
    public bool IsArtist => Kind == "artist";

    public static MediaRequest Read(SqliteDataReader row) => new(row.Long("id"), row.Text("kind"), row.LongOrNull("tmdb"), row.TextOrNull("name_key"), row.TextOrNull("mbid"), row.Text("title"), row.Text("year"), row.Text("status"), row.Flag("mine"));
}

/// <summary>Où se trouve ce qu'on a demandé ; `Name` et `Mbids` ne servent que pour un artiste.</summary>
public sealed record Place(string Id, string Library, string Name, IReadOnlySet<string> Mbids);

public sealed record ArtistPlace(string Lib, string Name, [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Id);

/// <summary>Rapproche les demandes de ce que la médiathèque a ; une demande en attente dont l'élément est arrivé passe à « added ».</summary>
public sealed class RequestMatcher(HubConfig config, DerivedCache cache, SqliteConnection connection)
{
    private const string Columns = "SELECT r.*, MAX(u.user_id=@1) AS mine FROM requests r JOIN request_users u ON u.request_id=r.id ";

    private Dictionary<(string Kind, string Key), List<Place>>? _owned;

    /// <summary>Les films demandés, par identifiant TMDB.</summary>
    public Dictionary<long, RequestMark> FilmMarks(string profile) => Refresh(connection.Query(Columns + "WHERE r.kind='movie' GROUP BY r.id", MediaRequest.Read, profile)).ToDictionary(x => x.Tmdb!.Value, x => new RequestMark(x.Status, x.Mine, x.Mine ? x.Id : null));

    /// <summary>Les demandes du compte arrivées dans une bibliothèque qu'il voit et dont il n'a pas encore pris connaissance.</summary>
    public List<(MediaRequest Request, Place Place)> Arrived(string profile, HashSet<string>? visible) => [.. Refresh(connection.Query(Columns + "WHERE u.user_id=@1 AND u.ack=0 AND r.status IN ('pending', 'added') GROUP BY r.id ORDER BY r.updated DESC, r.id DESC", MediaRequest.Read, profile)).Where(x => x.Status == "added").Select(x => (Request: x, Place: Find(x, visible))).Where(x => x.Place is not null).Select(x => (x.Request, x.Place!))];

    private List<MediaRequest> Refresh(List<MediaRequest> requests)
    {
        HashSet<long> arrived = [.. requests.Where(x => x.Status == "pending" && Find(x, null) is not null).Select(x => x.Id)];

        if (arrived.Count == 0)
            return requests;

        Promote(arrived);

        return [.. requests.Select(x => arrived.Contains(x.Id) ? x with { Status = "added" } : x)];
    }

    private Place? Find(MediaRequest request, HashSet<string>? visible) => Find(request.Kind, request.IsArtist ? request.NameKey ?? string.Empty : request.Tmdb.ToString()!, request.Mbid, visible);

    /// <summary>Ce qui répond à une demande (`key` : l'identifiant TMDB, ou le nom comparable d'un artiste) dans une bibliothèque de `visible` (null : toutes). Un artiste se reconnaît à son identifiant MusicBrainz, sinon à son nom, sauf s'il est connu sous un autre identifiant : ce sont alors deux artistes.</summary>
    public Place? Find(string kind, string key, string? mbid, HashSet<string>? visible)
    {
        if (kind != "artist")
            return Seen(kind, key).FirstOrDefault();

        Place? known = mbid is { Length: > 0 } ? Seen("mbid", mbid).FirstOrDefault() : null;

        return known ?? Seen("artist", key).FirstOrDefault(x => string.IsNullOrEmpty(mbid) || x.Mbids.Count == 0);

        IEnumerable<Place> Seen(string kind, string key) => (_owned ??= cache.Get("requests-owned", Owned)).GetValueOrDefault((kind, key), []).Where(x => visible is null || visible.Contains(x.Library));
    }

    /// <summary>Les demandes en attente parmi `ids` passent à « added », en une écriture ; rend l'heure écrite.</summary>
    public long Promote(IReadOnlyCollection<long> ids)
    {
        long now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();

        if (ids.Count > 0)
            connection.Execute("UPDATE requests SET status='added', updated=@1 WHERE status='pending' AND id IN (SELECT value FROM json_each(@2))", now, $"[{string.Join(',', ids)}]");

        return now;
    }

    private Dictionary<(string Kind, string Key), List<Place>> Owned()
    {
        Dictionary<(string, string), List<Place>> found = [];

        foreach (MediaLibrary library in config.Libraries)
        {
            if (library.Kind == "movies")
                foreach (ItemRow film in connection.Query("SELECT * FROM items WHERE lib=@1 AND type='movie'", ItemRow.Read, library.Id))
                    Add("movie", film.TmdbFilm, film.Id, library.Id);

            if (library.Kind == "music")
                AddArtists(library.Id);

            if (library.Kind != "shows")
                continue;

            foreach (ItemRow show in connection.Query("SELECT * FROM items WHERE lib=@1 AND type='show'", ItemRow.Read, library.Id))
                Add("show", SagaFile.FilmId(show.Meta.Get("tmdb")) ?? SagaFile.FilmId(show.Meta.Get("tmdb_pinned")), show.Id, library.Id);

            foreach ((string item, long film) in OwnedFilms.InShows(connection, library.Id))
                Add("movie", film, item, library.Id);
        }

        return found;

        void Add(string kind, long? tmdb, string item, string library)
        {
            if (tmdb is not null)
                AddPlace(kind, tmdb.ToString()!, new Place(item, library, "", new HashSet<string>()));
        }

        void AddPlace(string kind, string key, Place place)
        {
            if (!found.TryGetValue((kind, key), out List<Place>? places))
                found[(kind, key)] = places = [];

            if (places.All(x => x.Id != place.Id || x.Library != place.Library || x.Name != place.Name))
                places.Add(place);
        }

        // Un artiste renommé dans le hub se trouve sous ses deux noms et rend le corrigé.
        void AddArtists(string library)
        {
            Dictionary<string, ArtistCorrections> corrections = Corrections.OfLibrary(connection, library);

            foreach (IGrouping<string, ItemRow> artist in connection.Query("SELECT * FROM items WHERE lib=@1 AND type='album' AND grp!=''", ItemRow.Read, library).GroupBy(x => x.Group))
            {
                string id = artist.Select(x => x.Meta.Text("artist_id")).FirstOrDefault(x => x.Length > 0, string.Empty);
                ArtistCorrections correction = corrections.GetValueOrDefault(id, ArtistCorrections.None);
                HashSet<string> mbids = correction.Mbid is string chosen ? [chosen] : [.. artist.Select(x => x.Meta.Text("artist_mbid").ToLowerInvariant()).Where(x => x.Length > 0)];
                var place = new Place(id, library, correction.Name ?? artist.Key, mbids);

                foreach (string name in new[] { CaseFolding.Comparable(artist.Key), CaseFolding.Comparable(place.Name) }.Distinct().Where(x => x.Length > 0))
                    AddPlace("artist", name, place);

                foreach (string mbid in mbids)
                    AddPlace("mbid", mbid, place);
            }
        }
    }
}

/// <summary>Les films qu'on a, par identifiant TMDB, y compris un long-métrage rangé dans une bibliothèque de séries : seule l'étiquette de son fichier dit que c'est un film.</summary>
public static class OwnedFilms
{
    public static HashSet<long> In(SqliteConnection connection, IEnumerable<MediaLibrary> libraries) => [.. libraries.SelectMany(x => x.Kind switch
    {
        "movies" => connection.Query("SELECT * FROM items WHERE lib=@1 AND type='movie'", ItemRow.Read, x.Id).Select(y => y.TmdbFilm).OfType<long>(),
        "shows" => InShows(connection, x.Id).Select(y => y.Film),
        _ => []
    })];

    public static IEnumerable<(string Item, long Film)> InShows(SqliteConnection connection, string library)
    {
        foreach ((string item, string tag) in connection.Query("SELECT item_id, meta FROM entries WHERE lib=@1 AND meta LIKE '%\"movie/%'", x => (x.Text("item_id"), JsonRead.Parse(x.Text("meta")).Get("info").Text("tmdb")), library))
            if (tag.StartsWith("movie/", StringComparison.Ordinal) && SagaFile.FilmId(JsonRead.Of(tag)) is long film)
                yield return (item, film);
    }
}
