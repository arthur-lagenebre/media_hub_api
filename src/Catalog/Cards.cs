using System.ComponentModel.DataAnnotations;
using System.Text.Json;
using System.Text.Json.Serialization;
using MediaHub.Contract;
using static System.Text.Json.Serialization.JsonIgnoreCondition;

namespace MediaHub.Catalog;

/// <summary>Les adresses que l'API donne aux clients : relatives, sans taille ni jeton.</summary>
public static class Urls
{
    public static string ItemCover(string id) => $"/img/item/{id}";
    public static string EntryImage(string id) => $"/img/entry/{id}";
    public static string EntryFile(string id) => $"/media/{id}/file";
    public static string Film(long tmdb) => $"/img/film/{tmdb}";
    public static string Artist(string library, string id) => $"/img/artist/{library}/{id}";
    public static string MusicBrainzArtist(string mbid) => $"https://musicbrainz.org/artist/{mbid}";
}

public sealed record Link(string Label, string Url);

public sealed record Credit(string? Name, string? Id);

/// <summary>Qualité d'image, HDR, langues du son et des sous-titres d'une vidéo sondée.</summary>
public sealed record VideoBadges([AllowedValues("4k", "fullhd", "hd", "sd")] string Quality, bool Hdr, IReadOnlyList<string> Audio, IReadOnlyList<string> Subs);

/// <summary>La vignette d'un élément. Un champ facultatif sans valeur n'est pas écrit.</summary>
public record ItemCard(string Id, [AllowedValues("movie", "show", "album", "series")] string Type, string Title, string Year, string Grp, long N, string Letter, long Added, IReadOnlyList<string> Genres, string Cover)
{
    [JsonIgnore(Condition = WhenWritingNull)] public double? Duration { get; init; }
    [JsonIgnore(Condition = WhenWritingNull)] public string? ArtistId { get; init; }
    [JsonIgnore(Condition = WhenWritingNull)] public IReadOnlyList<Credit>? Credits { get; init; }
    [JsonIgnore(Condition = WhenWritingNull)] public int? Missing { get; init; }
    [JsonIgnore(Condition = WhenWritingNull)] public IReadOnlyList<string>? CoverUrls { get; init; }
    [JsonIgnore(Condition = WhenWritingNull)] public double? TmdbRating { get; init; }
    [JsonIgnore(Condition = WhenWritingNull)] public long? TmdbVotes { get; init; }
    [JsonIgnore(Condition = WhenWritingNull)] public long? Seen { get; init; }
    [JsonIgnore(Condition = WhenWritingNull)] public long? Started { get; init; }
    [JsonIgnore(Condition = WhenWritingNull)] [AllowedValues("4k", "fullhd", "hd", "sd")] public string? Quality { get; init; }
    [JsonIgnore(Condition = WhenWritingNull)] public bool? Hdr { get; init; }
    [JsonIgnore(Condition = WhenWritingNull)] [AllowedValues("up", "mid", "down")] public string? Rating { get; init; }
    [JsonIgnore(Condition = WhenWritingNull)] public long? Part { get; init; }
    [JsonIgnore(Condition = WhenWritingNull)] public IReadOnlyList<Reason>? Why { get; init; }
}

/// <summary>Ce qu'une recommandation partage avec le titre aimé.</summary>
public sealed record Reason(string Kind, string Value);

/// <summary>La vignette d'une saga : ses premières affiches, empilées.</summary>
public sealed record SagaCard(string Id, string Lib, [AllowedValues("saga")] string Type, string Title, string Year, IReadOnlyList<string> Years, string Grp, long N, string Letter, long Added, IReadOnlyList<string> Genres, IReadOnlyList<string> Covers, IReadOnlyList<string> CoverUrls)
{
    [JsonIgnore(Condition = WhenWritingNull)] public int? Seen { get; init; }
    [JsonIgnore(Condition = WhenWritingNull)] public int? Started { get; init; }
}

/// <summary>La vignette d'un artiste ; `Album` prête sa pochette faute de photo.</summary>
public sealed record ArtistCard(string Id, string Lib, [AllowedValues("artist")] string Type, string Title, long N, string Letter, long Added, string Album);

public sealed record ProgressView(double Position, double Duration, bool Done, long Updated);

/// <summary>Un fichier sur la fiche de son élément. `Season`, `Disc` et `Number` sont toujours écrits, même vides.</summary>
public record EntryCard(string Id, [AllowedValues("video", "audio", "book")] string Kind, string Title, string Summary, long? Season, long? Disc, double? Number, double Duration, long Size, string Format, string Label, string Sub, string File)
{
    [JsonIgnore(Condition = WhenWritingNull)] public string? Image { get; init; }
    [JsonIgnore(Condition = WhenWritingNull)] public string? Date { get; init; }
    [JsonIgnore(Condition = WhenWritingNull)] public string? Artist { get; init; }
    [JsonIgnore(Condition = WhenWritingNull)] [Shapes(typeof(IReadOnlyList<Credit>))] public JsonElement? Artists { get; init; }
    [JsonIgnore(Condition = WhenWritingNull)] [Shapes(typeof(long))] public JsonElement? Pages { get; init; }
    [JsonIgnore(Condition = WhenWritingNull)] public ProgressView? Progress { get; init; }
    [JsonIgnore(Condition = WhenWritingNull)] [AllowedValues("4k", "fullhd", "hd", "sd")] public string? Quality { get; init; }
    [JsonIgnore(Condition = WhenWritingNull)] public bool? Hdr { get; init; }
    [JsonIgnore(Condition = WhenWritingNull)] public IReadOnlyList<string>? Audio { get; init; }
    [JsonIgnore(Condition = WhenWritingNull)] public IReadOnlyList<string>? Subs { get; init; }
}

/// <summary>Une carte « Reprendre » : le fichier, son élément, et de quoi dessiner la barre.</summary>
public sealed record ContinueCard : EntryCard
{
    public ContinueCard(EntryCard entry, ItemCard item, double position, double total, bool resume, long updated) : base(entry) => (Item, Position, Total, Resume, Updated) = (item, position, total, resume, updated);

    public ItemCard Item { get; }
    public double Position { get; }
    public double Total { get; }
    public bool Resume { get; }
    public long Updated { get; }
}

/// <summary>Un film qu'une saga ou une personne a et que la médiathèque n'a pas.</summary>
public sealed record MissingFilm(long Tmdb, string Title, string Year, long Rank, string Cover)
{
    [JsonIgnore(Condition = WhenWritingNull)] public bool? Ignorable { get; init; }
    [JsonIgnore(Condition = WhenWritingNull)] public bool? Coming { get; init; }
    [JsonIgnore(Condition = WhenWritingNull)] public string? Role { get; init; }
    [JsonIgnore(Condition = WhenWritingNull)] public RequestMark? Request { get; init; }
}

/// <summary>Ce qu'un compte sait d'une demande ; `Id`, de quoi la retirer, seulement quand c'est la sienne.</summary>
public sealed record RequestMark(string Status, bool Mine, [property: JsonIgnore(Condition = WhenWritingNull)] long? Id);

public sealed record LibraryView(string Id, string Label, [AllowedValues("movies", "shows", "music", "books")] string Kind);
