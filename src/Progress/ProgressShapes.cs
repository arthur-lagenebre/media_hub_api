using System.ComponentModel.DataAnnotations;
using MediaHub.Contract;

namespace MediaHub.Progress;

public sealed record SeenChange(bool Done = true);

/// <summary>`Season` : cette saison seulement.</summary>
public sealed record ItemSeenChange([MayBeAbsent] long? Season, bool Done = true);

public sealed record SeenAnswer(bool Ok, int Count);

/// <summary>Null, ou absent, efface l'avis.</summary>
public sealed record RatingChange([AllowedValues("up", "mid", "down")] string? Rating = null);

public sealed record RatingAnswer(string Id, [AllowedValues("up", "mid", "down")] string? Rating);
