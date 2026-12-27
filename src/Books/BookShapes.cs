using System.ComponentModel;
using MediaHub.Contract;

namespace MediaHub.Books;

/// <summary>De quoi lire un livre : `Pages`, `PageUrl` et `Rtl` pour un cbz, `Chapters` et `Toc` pour un epub, `Readable` faux pour un autre format.</summary>
public sealed record BookView(string Id, string Item, string Title, string Format, double Position, BookNext? Next, string File, [MayBeAbsent] int? Pages, [MayBeAbsent, Description("Un gabarit : `{n}` est le numéro de page, à partir de 0.")] string? PageUrl, [MayBeAbsent, Description("Se lit de droite à gauche.")] bool? Rtl, [MayBeAbsent] IReadOnlyList<string>? Chapters, [MayBeAbsent] IReadOnlyList<TocEntry>? Toc, [MayBeAbsent] bool? Readable);

public sealed record BookNext(string Id, string Title);

/// <summary>`Chapter` : l'indice dans `chapters` ; `Level` : la profondeur, à partir de 0.</summary>
public sealed record TocEntry(string Title, int Chapter, string Anchor, int Level);
