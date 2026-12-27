using System.ComponentModel;
using System.ComponentModel.DataAnnotations;
using System.Text.Json;
using MediaHub.Catalog;
using MediaHub.Contract;

namespace MediaHub.Requests;

/// <summary>Un film ou une série par `Tmdb`, un artiste par `Name`.</summary>
public sealed record RequestCreation([AllowedValues("movie", "show", "artist")] string Kind, [MayBeAbsent] long? Tmdb, [MayBeAbsent] string? Name, [MayBeAbsent, Description("L'identifiant MusicBrainz d'un artiste.")] string? Mbid, [MayBeAbsent] string? Note, [MayBeAbsent] string? Title, [MayBeAbsent, Shapes(typeof(string), typeof(long))] JsonElement? Year);

public sealed record RequestAnswer(long Id, string Kind, [MayBeAbsent] long? Tmdb, string Status, bool Mine);

/// <summary>Un refus ; `Item` ou `Artist` quand la demande est déjà dans la médiathèque.</summary>
public sealed record RequestConflict(string Error, [MayBeAbsent] string? Item, [MayBeAbsent] ArtistPlace? Artist);

/// <summary>Sans `?mine=1`, celles de tous les comptes, avec leurs demandeurs.</summary>
public sealed record RequestList([Shapes(typeof(OwnRequest), typeof(RequestListing))] IEnumerable<object?> Requests);

public record RequestView(long Id, [AllowedValues("movie", "show", "artist")] string Kind, string Title, string Year, [AllowedValues("pending", "added", "declined")] string Status, string Reason, long Created, long Updated, string Cover, bool Mine, [MayBeAbsent] long? Tmdb, [MayBeAbsent] string? Url, [MayBeAbsent] string? Mbid, [MayBeAbsent] string? Item, [MayBeAbsent] ArtistPlace? Artist);

public sealed record OwnRequest : RequestView
{
    public OwnRequest(RequestView request) : base(request)
    { }

    public required string Note { get; init; }
    public required bool Ack { get; init; }
    public required long Asked { get; init; }
}

public sealed record RequestListing : RequestView
{
    public RequestListing(RequestView request) : base(request)
    { }

    public required IReadOnlyList<Requester> Users { get; init; }
}

public sealed record Requester(string Id, string Name, string Note, long Created);

public sealed record RequestStatusChange([AllowedValues("pending", "added", "declined")] string Status, [MayBeAbsent, Description("Le motif d'un refus.")] string? Reason);

public sealed record TitleResults(IReadOnlyList<TitleResult> Results);

public sealed record TitleResult([AllowedValues("movie", "show")] string Kind, long Tmdb, string Title, string Year, string Date, string Overview, string Url, [MayBeAbsent] RequestMark? Request, [MayBeAbsent] string? Item);

public sealed record ArtistResults(IReadOnlyList<ArtistResult> Results);

public sealed record ArtistResult(string Mbid, string Name, string Type, string Country, string Disambiguation, string Begin, string End, string Url, [MayBeAbsent] RequestMark? Request, [MayBeAbsent] ArtistPlace? Artist);
