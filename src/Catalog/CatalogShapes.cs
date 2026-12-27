using System.ComponentModel;
using System.ComponentModel.DataAnnotations;
using System.Text.Json;
using MediaHub.Contract;

namespace MediaHub.Catalog;

/// <summary>La fiche d'un élément : sa vignette, ses fichiers, et ce que les étiquettes en disent. La forme de `Seasons`, `Discs`, `Units`, `Years` et `Tmdb` vient de l'étiquetage, le serveur ne la fixe pas.</summary>
public sealed record ItemPage : ItemCard
{
    public ItemPage(ItemCard card) : base(card)
    { }

    public required LibraryView Library { get; init; }
    public required string Summary { get; init; }
    public required bool Tagged { get; init; }
    [Description("Le fichier à proposer : l'entamé le plus récent, sinon le premier non vu, sinon le premier.")] public required string? Resume { get; init; }
    public required IReadOnlyList<EntryCard> Entries { get; init; }
    [MayBeAbsent] public IReadOnlyList<Link>? Links { get; init; }
    [MayBeAbsent, Description("Les tomes qui manquent à une série de livres. Dans une liste, le même champ en est le nombre.")] public new IReadOnlyList<MissingVolumes>? Missing { get; init; }
    [MayBeAbsent] public IReadOnlyList<string>? Directors { get; init; }
    [MayBeAbsent] public IReadOnlyList<string>? Writers { get; init; }
    [MayBeAbsent] public IReadOnlyList<CastMember>? Actors { get; init; }
    [MayBeAbsent] public string? Artist { get; init; }
    [MayBeAbsent] public IReadOnlyList<string>? ArtistMbids { get; init; }
    [MayBeAbsent] public string? Label { get; init; }
    [MayBeAbsent] public string? Catalog { get; init; }
    [MayBeAbsent] public IReadOnlyList<string>? Formats { get; init; }
    [MayBeAbsent] public IReadOnlyList<string>? Authors { get; init; }
    [MayBeAbsent] public string? Publisher { get; init; }
    [MayBeAbsent] public string? Section { get; init; }
    [MayBeAbsent] public string? Collection { get; init; }
    [MayBeAbsent] public string? Status { get; init; }
    [MayBeAbsent] public long? EpisodesTotal { get; init; }
    [MayBeAbsent] public long? SeasonsTotal { get; init; }
    [MayBeAbsent] public long? TracksTotal { get; init; }
    [MayBeAbsent, Shapes(typeof(string), typeof(long)), Description("L'étiquette d'un film (`movie/603`), ou l'identifiant de la fiche d'une série.")] public JsonElement? Tmdb { get; init; }
    [MayBeAbsent] public string? Unit { get; init; }
    [MayBeAbsent] public string? Units { get; init; }
    [MayBeAbsent, Shapes(typeof(long)), Description("Première et dernière année d'une série de livres, telles que l'étiquette les écrit.")] public IReadOnlyList<JsonElement>? Years { get; init; }
    [MayBeAbsent] public long? Discs { get; init; }
    [MayBeAbsent, Description("Le titre de chaque disque qui en a un, par numéro de disque.")] public IReadOnlyDictionary<string, string>? DiscTitles { get; init; }
    [MayBeAbsent] public IReadOnlyList<string>? ReleaseTypes { get; init; }
    [MayBeAbsent, Description("Le résumé de chaque saison, par numéro de saison.")] public IReadOnlyDictionary<string, string>? SeasonSummaries { get; init; }
    [MayBeAbsent, Description("Ce que la recherche TMDB n'a pas pu trancher.")] public IReadOnlyList<string>? Doubts { get; init; }
    [MayBeAbsent, Description("Les numéros de saison présents.")] public IReadOnlyList<double>? Seasons { get; init; }
    [MayBeAbsent, Description("Ce que disent les épisodes sondés, par numéro de saison.")] public IReadOnlyDictionary<string, VideoBadges>? SeasonBadges { get; init; }
    [MayBeAbsent, Description("Vrai quand la fiche TMDB a été choisie à la main.")] public bool? Pinned { get; init; }
    [MayBeAbsent, Description("Les films de la saga de l'étiquette ; voir `sagas` pour toutes.")] public IReadOnlyList<ItemCard>? Saga { get; init; }
    [MayBeAbsent] public IReadOnlyList<FilmSaga>? Sagas { get; init; }
    [MayBeAbsent, Description("Les champs corrigés d'un album ; pour l'administrateur seulement.")] public IReadOnlyList<string>? Edited { get; init; }
}

public sealed record MissingVolumes(string Label, IReadOnlyList<double> Numbers, long Total);

public sealed record CastMember(string Name, string Role);

/// <summary>Les caractéristiques d'un fichier ; ce qui suit `Format` est absent tant que ffprobe ne l'a pas lu.</summary>
public sealed record EntryDetails(string Id, string Item, [AllowedValues("video", "audio", "book")] string Kind, string Name, long Size, double Duration, string Format, [MayBeAbsent] string? Container, [MayBeAbsent] long? Bitrate, [MayBeAbsent] IReadOnlyList<AudioDetails>? Audio, [MayBeAbsent] IReadOnlyList<SubDetails>? Subs, [Description("Null pour un fichier sans image.")] VideoDetails? Video = null);

public sealed record VideoDetails(string Codec, string Profile, long Width, long Height, double Fps, long Depth, string PixFmt, bool Hdr, long Bitrate);

public sealed record AudioDetails(long Index, string Codec, long Channels, string Lang, string Title, bool Default, bool Commentary);

public sealed record SubDetails(long Index, string Codec, string Lang, string Title, bool Forced, bool Default, bool Text);

public sealed record WikiExtract(string Lang, string Title, string Url, string Extract);

/// <summary>La fiche TMDB d'une personne, corrigée par l'administrateur ; un texte vide quand on ne sait pas.</summary>
public sealed record PersonSheet(string Biography, string Department, string Birthday, string Deathday, string PlaceOfBirth, bool Photo, bool OwnPhoto, long Tmdb);

public sealed record PersonSheetAnswer([Shapes(typeof(PersonSheet))] IReadOnlyDictionary<string, object> Info);

/// <summary>Un champ vide revient à ce que dit TMDB, un champ absent ne change pas.</summary>
public sealed record PersonSheetEdit([MayBeAbsent] string? Biography, [MayBeAbsent] string? Department, [MayBeAbsent, Description("AAAA-MM-JJ")] string? Birthday, [MayBeAbsent, Description("AAAA-MM-JJ")] string? Deathday, [MayBeAbsent] string? PlaceOfBirth);

/// <summary>Au moins un champ ; null rétablit la valeur d'origine.</summary>
public sealed record ArtistEdit(string? Name = null, IReadOnlyList<string>? Genres = null, string? Summary = null, string? Country = null, string? Active = null, [Description("Null seulement : revient au rapprochement automatique.")] string? Mbid = null);

/// <summary>Au moins un champ ; null rétablit la valeur des étiquettes.</summary>
public sealed record AlbumEdit(string? Title = null, [Shapes(typeof(long), typeof(string))] JsonElement? Year = null, IReadOnlyList<string>? Genres = null, string? Label = null, [AllowedValues("album", "ep", "single", "compilation", "live", "soundtrack", "remix")] string? Type = null, [Description("Null seulement : revient à la pochette d'origine.")] string? Poster = null);

/// <summary>Les champs qui restent corrigés.</summary>
public sealed record EditedAnswer(bool Ok, IEnumerable<string> Edited);

/// <summary>`Label` : le nom du site par défaut.</summary>
public sealed record LinkAddition(string Url, [MayBeAbsent] string? Label);

public sealed record LinkRemoval(string Url);

public sealed record LinksAnswer(IReadOnlyList<Link> Links);

/// <summary>Un cadre, en fractions de l'image.</summary>
public sealed record CropFrame(double X, double Y, double W, double H);

/// <summary>Remplace toutes les sagas ; `Version` : celle du dernier `GET`, pour refuser d'écraser un changement.</summary>
public sealed record SagaReplacement(IReadOnlyList<SagaOrder> Sagas, [MayBeAbsent] string? Version);

/// <summary>`Films` : des identifiants TMDB, dans l'ordre de la saga.</summary>
public sealed record SagaOrder(string Name, [MayBeAbsent, Shapes(typeof(long), typeof(string)), Description("Des identifiants TMDB : `603` ou `movie/603`.")] IReadOnlyList<object>? Films);

/// <summary>`Films` : des identifiants TMDB ; `Items` : des identifiants d'éléments. Au moins un film en tout.</summary>
public sealed record SagaAddition(string Name, [MayBeAbsent, Shapes(typeof(long), typeof(string)), Description("Des identifiants TMDB : `603` ou `movie/603`.")] IReadOnlyList<object>? Films, [MayBeAbsent] IReadOnlyList<string>? Items);

public sealed record FilmHiding([Shapes(typeof(long), typeof(string)), Description("L'identifiant TMDB : `603` ou `movie/603`.")] JsonElement Tmdb, bool Ignore = true);
