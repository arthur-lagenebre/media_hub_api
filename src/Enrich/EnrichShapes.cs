using System.ComponentModel;
using System.Text.Json;
using MediaHub.Contract;

namespace MediaHub.Enrich;

/// <summary>`Force` : redemander aussi ce qui est encore frais.</summary>
public sealed record EnrichOrder(string Lib, bool Force = false);

public sealed record PersonEnrichOrder(string Name, bool Force = false);

/// <summary>Sans `Lib`, toutes les bibliothèques de films.</summary>
public sealed record PeopleEnrichOrder([MayBeAbsent] string? Lib, bool Force = false);

public sealed record ShowResults(IReadOnlyList<ShowResult> Results);

public sealed record ShowResult(long Tmdb, string Name, string Year, string Overview);

public sealed record ShowChoice([Shapes(typeof(long), typeof(string)), Description("L'identifiant TMDB de la série ou l'adresse de sa fiche ; null retire le choix.")] JsonElement? Tmdb);

public sealed record MusicBrainzResults(IReadOnlyList<MusicBrainzResult> Results);

public sealed record MusicBrainzResult(string Mbid, string Name, string? Type, string? Country, string? Disambiguation, long? Score);

public sealed record ArtistChoice([Description("L'identifiant MusicBrainz ou l'adresse de la fiche ; null revient au rapprochement automatique.")] string? Mbid);
