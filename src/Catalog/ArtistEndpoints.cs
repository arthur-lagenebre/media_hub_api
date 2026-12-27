using System.Text.Json;
using System.Text.Json.Serialization;
using MediaHub.Contract;
using MediaHub.Data;
using MediaHub.Http;
using static System.Text.Json.Serialization.JsonIgnoreCondition;

namespace MediaHub.Catalog;

/// <summary>La fiche d'un artiste ou d'un groupe.</summary>
public static partial class ArtistEndpoints
{
    private const int TopGenres = 5;

    public static void MapArtist(this IEndpointRouteBuilder routes) => routes.MapMethods(@"/api/artist/{library:regex(^[\w-]+$)}/{id:regex(^\w+$)}", ["GET", "HEAD"], Artist)
                                                                             .Describe("La fiche d'un artiste")
                                                                             .Gives<ArtistPage>()
                                                                             .Refuses(403, 404);

    /// <summary>La bibliothèque de musique et les albums d'un artiste, les siens comme ses collaborations, du plus ancien au plus récent ; 404 sinon.</summary>
    public static (MediaLibrary Library, List<ItemRow> Albums) AlbumsOf(CatalogSession catalog, string library, string id)
    {
        MediaLibrary home = catalog.Library(library);

        if (home.Kind != "music")
            throw new HttpError(404, "pas une bibliothèque de musique");

        List<ItemRow> albums = [.. catalog.Items(library).Where(x => x.Type == "album" && (x.Meta.Text("artist_id") == id || x.Credits.Any(y => y.Text("id") == id)))
                                                        .OrderBy(x => x.Group.Length == 0)
                                                        .ThenBy(x => CaseFolding.Key(x.Group), StringComparer.Ordinal)
                                                        .ThenBy(x => x.Year.Length > 0 ? x.Year : "9999", StringComparer.Ordinal)
                                                        .ThenBy(x => x.Sort, StringComparer.Ordinal)
                                                        .ThenBy(x => x.Id, StringComparer.Ordinal)];

        return albums.Count == 0 ? throw new HttpError(404, "artiste inconnu") : (home, albums);
    }

    /// <summary>La fiche gardée par « Fiches artistes » : celle du premier album qui donne à l'artiste un identifiant MusicBrainz et qui en a une. C'est le rapprochement automatique ; la photo s'en tient à lui.</summary>
    public static (string Mbid, JsonElement Info)? Matched(CatalogSession catalog, List<ItemRow> albums, string id) => albums.Select(x => Sheet(catalog, MbidIn(x, id))).FirstOrDefault(x => x is not null);

    /// <summary>La fiche montrée : celle que l'administrateur a choisie si elle est gardée, sinon le rapprochement automatique.</summary>
    public static (string Mbid, JsonElement Info)? Shown(CatalogSession catalog, List<ItemRow> albums, string id, ArtistCorrections corrections) => Sheet(catalog, corrections.Mbid) ?? Matched(catalog, albums, id);

    /// <summary>Le dossier de l'artiste à la racine de la médiathèque, où va sa photo ; null si le dernier scan ne lui en a pas trouvé ou s'il n'est plus là. Seuls comptent les albums dont il est l'artiste principal.</summary>
    public static string? Home(MediaLibrary library, List<ItemRow> albums, string id) => albums.Where(x => x.Meta.Text("artist_id") == id).Select(x => x.Meta.Text("artist_dir")).Where(x => x.Length > 0).Select(x => Path.Combine(library.Path, x)).FirstOrDefault(Directory.Exists);

    /// <summary>La photo de l'artiste dont `albums` sont les albums, ou null.</summary>
    public static string? PhotoOf(CatalogSession catalog, MediaLibrary library, List<ItemRow> albums, string id) => Photos.OfArtist(Path.Combine(catalog.Config.Data, "artists"), id, Matched(catalog, albums, id)?.Mbid ?? string.Empty, Home(library, albums, id));

    private static IResult Artist(CatalogSession catalog, string library, string id)
    {
        catalog.Caller.RequireView(library);
        (MediaLibrary home, List<ItemRow> albums) = AlbumsOf(catalog, library, id);
        ArtistCorrections corrections = Corrections.OfArtist(catalog.Connection, library, id);
        string name = corrections.Name ?? ArtistRow.TaggedName(albums, id);
        List<ItemRow> shown = corrections.Name is null ? albums : [.. albums.Select(x => x.Renamed(new Dictionary<string, string> { [id] = corrections.Name }))];
        List<ArtistTrack> tracks = [.. albums.SelectMany(x => Tracks(catalog, x, name))];
        (string Mbid, JsonElement Info)? matched = Matched(catalog, albums, id);
        bool hasPhoto = PhotoOf(catalog, home, albums, id) is not null;          // la photo suit le rapprochement automatique, jamais la fiche choisie
        (List<string> genres, List<string> linkable) = Genres(catalog, library, albums, corrections);

        return Reply.Json(new ArtistPage(catalog.Describe(home), id, name, tracks, Cards(x => x.Credits.Count == 0), Cards(x => x.Credits.Count > 0), genres, linkable, tracks.Sum(x => x.Duration), Wanted(catalog, library, id), hasPhoto)
        {
            Info = ArtistSheet.Build(catalog.Connection, Sheet(catalog, corrections.Mbid) ?? matched, corrections, catalog.InFrench),
            Image = hasPhoto ? Urls.Artist(library, id) : null,
            Edited = catalog.Caller.IsAdmin ? corrections.Fields : null
        });

        List<ItemCard> Cards(Func<ItemRow, bool> isListed) => [.. shown.Where(isListed).Select(x => catalog.Card(x))];
    }

    private static IEnumerable<ArtistTrack> Tracks(CatalogSession catalog, ItemRow album, string name)
    {
        foreach (EntryRow entry in catalog.Entries(album.Id))
        {
            string credited = entry.Kind == "audio" ? entry.Info.Text("artist") : "";
            string artist = credited == album.Group && album.Credits.Count == 0 ? name : credited;

            yield return new ArtistTrack(entry.Id, entry.Title, artist.Length > 0 ? artist : name, album.Title, album.Id, entry.Duration, Urls.ItemCover(album.Id), Urls.EntryFile(entry.Id));
        }
    }

    /// <summary>Les genres les plus fréquents, ou ceux que l'administrateur a donnés ; `Linkable` : ceux que le filtre de la bibliothèque connaît.</summary>
    private static (List<string> Genres, List<string> Linkable) Genres(CatalogSession catalog, string library, List<ItemRow> albums, ArtistCorrections corrections)
    {
        if (corrections.Genres is null)
        {
            List<string> top = [.. albums.SelectMany(x => x.Genres).CountBy(x => x).OrderByDescending(x => x.Value).ThenBy(x => x.Key, StringComparer.Ordinal).Take(TopGenres).Select(x => x.Key)];

            return (top, top);
        }

        HashSet<string> known = [.. catalog.Items(library).SelectMany(x => x.Genres)];

        return ([.. corrections.Genres], [.. corrections.Genres.Where(known.Contains)]);
    }

    /// <summary>L'identifiant MusicBrainz qu'un album donne à cet artiste : celui de son crédit dans une collaboration, sinon celui de l'artiste de l'album.</summary>
    private static string MbidIn(ItemRow album, string id) => album.Credits.FirstOrDefault(x => x.Text("id") == id) is { ValueKind: JsonValueKind.Object } credit ? credit.Text("mbid") : album.Meta.Text("artist_mbid");

    /// <summary>La fiche MusicBrainz gardée sous cet identifiant.</summary>
    public static (string Mbid, JsonElement Info)? Sheet(CatalogSession catalog, string? mbid) => !string.IsNullOrEmpty(mbid) && catalog.Connection.GetElement($"artist:{mbid}") is { ValueKind: JsonValueKind.Object } kept && kept.IsSet() ? (mbid, kept.Get("info")) : null;

    /// <summary>Les albums qui manquent à l'artiste, tels que le dernier scan les a vus.</summary>
    private static List<WantedAlbum> Wanted(CatalogSession catalog, string library, string id) => [.. catalog.Connection.GetElement($"wanted:{library}").Get(id).Items().Select(x => new WantedAlbum(x.Get("year"), x.Text("title"), x.Get("cover").IsSet() ? $"/img/wanted/{library}/{id}/{x.Get("key").Loose()}" : ""))];

    private sealed record ArtistTrack(string Id, string Title, string Artist, string Album, string Item, double Duration, string Cover, string File);

    private sealed record WantedAlbum([Shapes(typeof(string))] JsonElement Year, string Title, string Cover);

    private sealed record ArtistPage(LibraryView Library, string Id, string Name, IReadOnlyList<ArtistTrack> Tracks, IReadOnlyList<ItemCard> Albums, IReadOnlyList<ItemCard> Collaborations, IReadOnlyList<string> Genres, IReadOnlyList<string> GenresLinkable, double Duration, IReadOnlyList<WantedAlbum> Wanted, bool Photo)
    {
        [JsonIgnore(Condition = WhenWritingNull)] public ArtistSheet? Info { get; init; }
        [JsonIgnore(Condition = WhenWritingNull)] public string? Image { get; init; }

        /// <summary>Pour l'administrateur seul : les autres comptes ne savent pas que la fiche a été corrigée.</summary>
        [JsonIgnore(Condition = WhenWritingNull)] public IEnumerable<string>? Edited { get; init; }
    }

}
