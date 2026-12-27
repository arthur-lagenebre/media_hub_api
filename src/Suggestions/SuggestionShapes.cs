using System.ComponentModel;
using System.ComponentModel.DataAnnotations;
using MediaHub.Contract;

namespace MediaHub.Suggestions;

/// <summary>Sans `?mine=1`, celles de tous les comptes, avec leur auteur.</summary>
public sealed record SuggestionList([Shapes(typeof(SuggestionView), typeof(AdminSuggestionView))] IReadOnlyList<object> Suggestions);

/// <summary>Une idée (`Category` et `Text`), ou le signalement d'un titre (`Item` et `Cause`).</summary>
public sealed record SuggestionCreation([MayBeAbsent, AllowedValues("evolution", "improvement", "bug", "other")] string? Category, [MayBeAbsent] string? Text, [MayBeAbsent] string? Item, [MayBeAbsent, Description("Un fichier de cet élément.")] string? Entry, [MayBeAbsent, AllowedValues("image", "sound", "subtitles", "playback", "other")] string? Cause);

public sealed record SuggestionStatusChange([AllowedValues("new", "planned", "done", "declined")] string Status, [MayBeAbsent, Description("Absente, la réponse d'avant reste ; vide, elle s'efface.")] string? Reply);
