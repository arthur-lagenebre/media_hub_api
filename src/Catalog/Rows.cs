using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using MediaHub.Data;
using MediaHub.Scan;
using Microsoft.Data.Sqlite;

namespace MediaHub.Catalog;

/// <summary>Une vignette de la grille d'une bibliothèque : un élément, une saga (plusieurs films) ou un artiste (plusieurs albums). Filtres, tris et pages s'y appliquent sans distinguer.</summary>
public abstract class GridRow
{
    public required string Id { get; init; }
    public required string Library { get; init; }
    public required string Type { get; init; }
    public required string Title { get; init; }
    public required string Sort { get; init; }
    public required string Letter { get; init; }
    public required string Year { get; init; }
    public required string Group { get; init; }
    public required long Added { get; init; }
    public required long Count { get; init; }
    public abstract IReadOnlyList<string> Genres { get; }

    /// <summary>La note montrée et son nombre de votes.</summary>
    public abstract (double? Vote, long Votes) Rating { get; }
}

/// <summary>Une ligne de `items` ; `meta` et `genres` ne sont lus qu'au besoin.</summary>
public sealed class ItemRow : GridRow
{
    private const int MinVotes = 25;            // en dessous, une moyenne tient à quelques avis : elle ne se montre pas

    private readonly Lazy<JsonElement> _meta;
    private readonly Lazy<IReadOnlyList<string>> _genres;
    private readonly string _metaText;
    private readonly string _genresText;

    private ItemRow(string meta, string genres)
    {
        (_metaText, _genresText) = (meta, genres);
        _meta = new Lazy<JsonElement>(() => JsonRead.Parse(meta));
        _genres = new Lazy<IReadOnlyList<string>>(() => [.. JsonRead.Parse(genres).Items().Select(x => x.Str()).OfType<string>()]);
    }

    public required string Summary { get; init; }
    public JsonElement Meta => _meta.Value;
    public string MetaText => _metaText;
    public override IReadOnlyList<string> Genres => _genres.Value;

    public override (double? Vote, long Votes) Rating => Meta.Get("tmdb_rating") is var rating && rating.Get("vote").Number() is double vote and not 0 && rating.Get("votes").Integer() is long votes and >= MinVotes ? (vote, votes) : (null, 0);

    /// <summary>Les artistes d'une collaboration ; aucun pour l'album d'un seul artiste.</summary>
    public IReadOnlyList<JsonElement> Credits => Meta.Get("credits") is { ValueKind: JsonValueKind.Array } credits && credits.GetArrayLength() > 1 ? [.. credits.EnumerateArray()] : [];

    /// <summary>Ce qui regroupe les albums d'un même artiste.</summary>
    public string ArtistKey => Meta.Get("artist_id") is var id && id.IsSet() ? id.Loose() : CaseFolding.Key(Group);

    /// <summary>L'identifiant TMDB du film, d'après l'étiquette du fichier.</summary>
    public long? TmdbFilm => SagaFile.FilmId(Meta.Get("tmdb"));

    public string ReleaseDate => Meta.Text("date") is { Length: > 0 } date ? date : Year;

    public static ItemRow Read(SqliteDataReader row) => new(row.Text("meta"), row.Text("genres"))
    {
        Id = row.Text("id"), Library = row.Text("lib"), Type = row.Text("type"), Title = row.Text("title"), Sort = row.Text("sort"), Letter = row.Text("letter"),
        Year = row.Text("year"), Summary = row.Text("summary"), Group = row.Text("grp"), Added = row.Long("added"), Count = row.Long("count")
    };

    /// <summary>L'album avec le nom affiché corrigé de son artiste ; une collaboration garde « A &amp; B », qui n'est pas le nom de son seul artiste principal.</summary>
    public ItemRow Renamed(IReadOnlyDictionary<string, string> names)
    {
        if (!names.TryGetValue(Meta.Text("artist_id"), out string? name) || Credits.Count > 0)
            return this;

        var meta = (JsonObject)JsonNode.Parse(_metaText)!;
        meta["artist"] = name;

        return new ItemRow(meta.ToJsonString(), _genresText) { Id = Id, Library = Library, Type = Type, Title = Title, Sort = Sort, Letter = Letter, Year = Year, Summary = Summary, Group = name, Added = Added, Count = Count };
    }
}

/// <summary>Les films d'une même saga, réunis en une vignette.</summary>
public sealed class SagaRow : GridRow
{
    public required IReadOnlyList<ItemRow> Members { get; init; }
    public required IReadOnlyList<string> Years { get; init; }
    public override IReadOnlyList<string> Genres => [.. Members.SelectMany(x => x.Genres).Distinct()];

    /// <summary>Une saga vaut son meilleur film.</summary>
    public override (double? Vote, long Votes) Rating => Members.Select(x => x.Rating).MaxBy(x => (x.Vote is not null, x.Vote ?? 0, x.Votes));

    public static SagaRow Of(string name, IReadOnlyList<ItemRow> members)
    {
        List<string> years = [.. members.Select(x => x.Year).Where(x => x.Length > 0).Order(StringComparer.Ordinal)];

        return new SagaRow
        {
            Id = MakeId(members[0].Library, $"saga:{name}"), Library = members[0].Library, Type = "saga", Title = name, Sort = CaseFolding.Key(name), Letter = ScanText.Initial(name), Group = "",
            Year = years.FirstOrDefault(string.Empty), Years = years.Count > 0 ? [years[0], years[^1]] : [], Added = members.Max(x => x.Added), Count = members.Count, Members = members
        };
    }

    private static string MakeId(string library, string name) => Convert.ToHexStringLower(SHA1.HashData(Encoding.UTF8.GetBytes($"{library}\0{name}")))[..16];
}

/// <summary>Les albums d'un même artiste, réunis en une vignette.</summary>
public sealed class ArtistRow : GridRow
{
    /// <summary>Les noms qui ne désignent aucun artiste : ils se rangent en dernier.</summary>
    public static readonly HashSet<string> Unknown = ["artiste inconnu", "various artists", "artistes divers"];

    /// <summary>Du plus ancien au plus récent.</summary>
    public required IReadOnlyList<ItemRow> Albums { get; init; }
    public override IReadOnlyList<string> Genres => [.. Albums.SelectMany(x => x.Genres).Distinct().Order(StringComparer.Ordinal)];
    public override (double? Vote, long Votes) Rating => (null, 0);

    public static List<ArtistRow> Regroup(IEnumerable<ItemRow> albums) => [.. albums.GroupBy(x => x.ArtistKey).Select(x => Of(x.Key, [.. x.OrderBy(y => y.Year.Length > 0 ? y.Year : "9999", StringComparer.Ordinal).ThenBy(y => y.Sort, StringComparer.Ordinal).ThenBy(y => y.Id, StringComparer.Ordinal)]))];

    /// <summary>Le nom que disent les étiquettes : celui du premier album où l'artiste est seul, sinon celui de son crédit dans une collaboration.</summary>
    public static string TaggedName(IReadOnlyList<ItemRow> albums, string artistId)
    {
        if (albums.FirstOrDefault(x => x.Credits.Count == 0) is ItemRow solo)
            return solo.Group.Length > 0 ? solo.Group : "Artiste inconnu";

        return albums.SelectMany(x => x.Credits).FirstOrDefault(x => x.Text("id") == artistId).Get("name").Str() ?? "Artiste inconnu";
    }

    private static ArtistRow Of(string key, IReadOnlyList<ItemRow> albums)
    {
        string tagged = TaggedName(albums, key);
        string name = CaseFolding.Key(tagged) == "various artists" ? "Artistes divers" : tagged;
        string folded = CaseFolding.Key(name);

        return new ArtistRow { Id = key, Library = albums[0].Library, Type = "artist", Title = name, Group = name, Letter = ScanText.Initial(name), Year = "", Sort = (Unknown.Contains(folded) ? "~" : "") + folded, Added = albums.Max(x => x.Added), Count = albums.Count, Albums = albums };
    }
}

/// <summary>Une ligne de `entries` : un film, un épisode, une piste ou un tome.</summary>
public sealed record EntryRow(string Id, string ItemId, string Library, string Path, string Kind, long? Season, long? Disc, double? Number, string Title, string Summary, double Duration, long Size, JsonElement Meta, string? ProbeText, long Mtime)
{
    public JsonElement Info => Meta.Get("info");

    public static EntryRow Read(SqliteDataReader row) => new(row.Text("id"), row.Text("item_id"), row.Text("lib"), row.Text("rel"), row.Text("kind"), row.LongOrNull("season"), row.LongOrNull("disc"), row.DoubleOrNull("number"), row.Text("title"), row.Text("summary"), row.DoubleOrNull("duration") ?? 0, row.Long("size"), JsonRead.Parse(row.Text("meta")), row.TextOrNull("probe"), row.Long("mtime"));

    /// <summary>L'ordre d'une fiche : saison, disque, numéro (ce qui n'en a pas à la fin), puis nom de fichier.</summary>
    public static IOrderedEnumerable<T> InOrder<T>(IEnumerable<T> rows, Func<T, EntryRow> entry) => rows.OrderBy(x => entry(x).Season ?? -1)
                                                                                                         .ThenBy(x => entry(x).Disc ?? 0)
                                                                                                         .ThenBy(x => entry(x).Number ?? 1e9)
                                                                                                         .ThenBy(x => CaseFolding.Fold(entry(x).Path), StringComparer.Ordinal)
                                                                                                         .ThenBy(x => entry(x).Path, StringComparer.Ordinal);
}

/// <summary>Où en est un compte dans un fichier.</summary>
public sealed record ProgressRow(string EntryId, double Position, double Duration, bool Done, long Updated)
{
    public static ProgressRow Read(SqliteDataReader row) => new(row.Text("entry_id"), row.DoubleOrNull("position") ?? 0, row.DoubleOrNull("duration") ?? 0, row.Flag("done"), row.Long("updated"));
}
