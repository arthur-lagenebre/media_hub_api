using System.ComponentModel;
using System.Text.Json.Serialization;
using MediaHub.Contract;
using MediaHub.Data;
using MediaHub.Http;
using static System.Text.Json.Serialization.JsonIgnoreCondition;

namespace MediaHub.Catalog;

/// <summary>La grille d'une bibliothèque : filtres, tris, pages.</summary>
public static class LibraryEndpoints
{
    private const int MaxGenres = 60;
    private const string LooseSection = "Autres";

    /// <summary>Les sections de livres dans l'ordre de l'étagère ; les autres suivent par ordre alphabétique, « Autres » ferme la marche.</summary>
    private static readonly string[] SectionOrder = ["Manga", "BD", "Comics", "Artbook", "Romans", "Livre dont vous êtes héros", "Magazines", "Manuels"];

    public static void MapLibrary(this IEndpointRouteBuilder routes) => routes.MapMethods(@"/api/library/{id:regex(^[\w-]+$)}", ["GET", "HEAD"], Library)
                                                                              .Describe("La grille d'une bibliothèque : filtres, tris, pages")
                                                                              .Query("q", "Filtre sur le titre ou le groupe.")
                                                                              .Query("genre", "Un genre, écrit comme dans `genres`.")
                                                                              .Query("sort", "L'ordre ; sans effet en musique.", "title", "added", "year", "year-asc", "part", "rating", "my-rating")
                                                                              .Query("filter", "Où en est le compte ; pas pour la musique. `unseen` est l'ancien nom de `todo`.", "todo", "progress", "done", "unseen")
                                                                              .Query("group", "Films : ceux d'une saga, par son nom.")
                                                                              .Query("sagas", "Films : `1` réunit les films d'une saga en une vignette.", "1")
                                                                              .Query("view", "Musique : une vignette par artiste.", "artists")
                                                                              .Query("section", "Livres : une section.")
                                                                              .QueryNumber("offset", "Le premier élément rendu, à partir de 0.")
                                                                              .QueryNumber("limit", "240 par défaut, 600 au plus.")
                                                                              .Gives<LibraryPage>()
                                                                              .Refuses(400, 403, 404);

    /// <summary>« Mieux notés » : la meilleure note d'abord, puis le plus de votes ; ce qui n'a pas de note montrée vient à la fin, par titre.</summary>
    public static IOrderedEnumerable<T> ByRating<T>(IEnumerable<T> rows) where T : GridRow => rows.OrderBy(x => x.Rating.Vote is null)
                                                                                                  .ThenByDescending(x => x.Rating.Vote ?? 0)
                                                                                                  .ThenByDescending(x => x.Rating.Votes)
                                                                                                  .ThenBy(x => x.Sort, StringComparer.Ordinal)
                                                                                                  .ThenBy(x => x.Id, StringComparer.Ordinal);

    public static object CardOf(CatalogSession catalog, GridRow row) => row switch
    {
        ItemRow item => catalog.Card(item),
        ArtistRow artist => new ArtistCard(artist.Id, artist.Library, artist.Type, artist.Title, artist.Count, artist.Letter, artist.Added, artist.Albums[0].Id),
        SagaRow saga => CardOf(catalog, saga),
        _ => throw new InvalidOperationException()
    };

    private static IResult Library(CatalogSession catalog, string id, QueryValues query)
    {
        MediaLibrary library = catalog.Library(id);
        List<ItemRow> items = catalog.ShownItems(library);
        bool isMovies = library.Kind == "movies";
        SagaFile.Content sagas = catalog.Sagas.Read();
        List<OwnedSaga> custom = isMovies ? SagaGroups.Owned(sagas.Sagas, items) : [];
        string group = query.Text("group");
        bool showsSagas = isMovies && query["sagas"] == "1" && group.Length == 0;
        bool showsArtists = library.Kind == "music" && query["view"] == "artists";
        IReadOnlyList<GridRow> rows = showsArtists ? ArtistRow.Regroup(items) : showsSagas ? SagaGroups.Collapse(items, custom) : items;
        (Dictionary<string, long>? ranks, List<MissingFilm> missing) = isMovies && group.Length > 0 ? Ranks(catalog, sagas, items, custom, group) : (null, []);
        List<GridRow> chosen = [.. rows.Where(Filter(catalog, library.Kind, query, ranks, custom))];
        string sort = library.Kind == "music" ? "title" : query["sort"] ?? "title";
        (long offset, int limit) = Page(query);
        List<object> page = [.. Sorted(catalog, library.Kind, sort, chosen, ranks, showsArtists).Skip((int)Math.Min(offset, int.MaxValue)).Take(limit).Select(x => CardOf(catalog, x))];

        if (group.Length > 0 && sort == "part")
            page = [.. page.Select((x, i) => x is ItemCard card ? card with { Part = ranks?[card.Id] ?? offset + i + 1 } : x)];

        return Reply.Json(new LibraryPage(catalog.Describe(library), chosen.Count, offset, page, GenreMenu(rows, query.Text("genre")))
        {
            Sections = library.Kind == "books" ? Sections(items) : null,
            Missing = missing.Count > 0 ? catalog.Marked(missing) : null,
            Sagas = showsSagas ? chosen.Count(x => x is SagaRow) : null,
            Films = showsSagas ? chosen.SelectMany(x => x is SagaRow saga ? saga.Members : [(ItemRow)x]).DistinctBy(x => x.Id).Count() : null,
            Artists = library.Kind == "music" ? showsArtists ? chosen.Count : chosen.Cast<ItemRow>().DistinctBy(x => x.ArtistKey).Count() : null,
            Albums = Releases("albums"),
            Eps = Releases("eps"),
            Singles = Releases("singles")
        });

        int? Releases(string kind) => library.Kind == "music" ? chosen.SelectMany(x => x is ArtistRow artist ? artist.Albums : [(ItemRow)x]).Count(x => ReleaseKind(x) == kind) : null;
    }

    private static SagaCard CardOf(CatalogSession catalog, SagaRow saga)
    {
        List<string> covers = [.. saga.Members.Take(CatalogSession.SagaCardCovers).Select(x => x.Id)];
        int done = saga.Members.Count(x => IsDone(catalog, x));
        int started = saga.Members.Count(x => !IsDone(catalog, x) && catalog.Touched.ContainsKey(x.Id));

        return new SagaCard(saga.Id, saga.Library, saga.Type, saga.Title, saga.Year, saga.Years, "", saga.Count, saga.Letter, saga.Added, saga.Genres, covers, [.. covers.Select(Urls.ItemCover)]) { Seen = done > 0 ? done : null, Started = started > 0 ? started : null };
    }

    /// <summary>Le rang de chaque film de la saga demandée et les films qui lui manquent ; les rangs sont null quand elle garde l'ordre de sortie.</summary>
    private static (Dictionary<string, long>? Ranks, List<MissingFilm> Missing) Ranks(CatalogSession catalog, SagaFile.Content sagas, List<ItemRow> items, List<OwnedSaga> custom, string group)
    {
        MissingFilms info = catalog.MissingFilms();

        if (custom.Find(x => x.Name == group) is OwnedSaga saga)
            return (saga.Films.ToDictionary(x => x.Film.Id, x => x.Rank), info.OfList(saga.Listed, items.Select(x => x.TmdbFilm).OfType<long>().ToHashSet()));

        return info.OfCollection(group, [.. items.Where(x => x.Group == group)], sagas.Ignored);
    }

    private static Func<GridRow, bool> Filter(CatalogSession catalog, string kind, QueryValues query, Dictionary<string, long>? ranks, List<OwnedSaga> custom)
    {
        string group = query.Text("group");
        string genre = query.Text("genre");
        string section = kind == "books" ? query.Text("section") : "";
        string needle = CaseFolding.Key(query.Text("q")).Trim();
        string state = AskedState(kind, query.Text("filter"));
        ILookup<string, string> sagaNames = custom.SelectMany(x => x.Films.Select(y => (y.Film.Id, x.Name))).ToLookup(x => x.Id, x => x.Name);

        return x => (group.Length == 0 || (ranks is null ? x.Group == group : ranks.ContainsKey(x.Id)))
                    && (section.Length == 0 || SectionOf((ItemRow)x) == section)
                    && (genre.Length == 0 || x.Genres.Contains(genre))
                    && (needle.Length == 0 || Texts(x).Any(y => CaseFolding.Key(y).Contains(needle, StringComparison.Ordinal)))
                    && (state.Length == 0 || StateOf(catalog, x) == state);

        IEnumerable<string> Texts(GridRow x) => [x.Title, x.Group, .. sagaNames[x.Id], .. x is SagaRow saga ? saga.Members.Select(y => y.Title) : x is ArtistRow artist ? artist.Albums.Select(y => y.Title) : []];
    }

    /// <summary>`todo`, `progress` ou `done` ; `unseen` est l'ancien nom de `todo`, encore dans des favoris.</summary>
    private static string AskedState(string kind, string asked)
    {
        if (asked is not ("" or "unseen" or "todo" or "progress" or "done"))
            throw new HttpError(400, $"filtre inconnu : {asked}");

        if (asked.Length > 0 && kind == "music")
            throw new HttpError(400, "ce filtre n'existe pas pour la musique");

        return asked == "unseen" ? "todo" : asked;
    }

    /// <summary>« À voir » : aucun fichier entamé ; « Terminé » : tous vus ; « En cours » : le reste. Une saga se juge sur ses films.</summary>
    private static string StateOf(CatalogSession catalog, GridRow row)
    {
        if (row is not SagaRow saga)
            return IsDone(catalog, row) ? "done" : catalog.Touched.ContainsKey(row.Id) ? "progress" : "todo";

        List<string> states = [.. saga.Members.Select(x => StateOf(catalog, x)).Distinct()];

        return states is [string only] ? only : "progress";
    }

    private static bool IsDone(CatalogSession catalog, GridRow row) => (catalog.Touched.GetValueOrDefault(row.Id)?.Seen ?? 0) >= Math.Max(1, row.Count);

    private static IEnumerable<GridRow> Sorted(CatalogSession catalog, string kind, string sort, List<GridRow> rows, Dictionary<string, long>? ranks, bool isArtists) => sort switch
    {
        "added" => rows.OrderByDescending(x => x.Added).ThenByDescending(x => x.Sort, StringComparer.Ordinal).ThenByDescending(x => x.Id, StringComparer.Ordinal),
        "year" => rows.OrderByDescending(x => x.Year.Length > 0 ? x.Year : "0000", StringComparer.Ordinal).ThenByDescending(x => x.Sort, StringComparer.Ordinal).ThenByDescending(x => x.Id, StringComparer.Ordinal),
        "year-asc" => ByTitle(rows.OrderBy(x => x.Year.Length > 0 ? x.Year : "9999", StringComparer.Ordinal)),
        "part" when ranks is not null => rows.OrderBy(x => ranks[x.Id]),
        "part" => ByRelease(rows),
        "rating" => ByRating(rows),
        "my-rating" when kind is "movies" or "shows" => ByTitle(rows.OrderBy(x => catalog.Opinions.GetValueOrDefault(x.Id)?.Rating switch { "up" => 0, "mid" => 1, "down" => 3, _ => 2 })),
        "title" when kind == "music" && !isArtists => ByTitle(rows.OrderBy(x => x.Group.Length == 0).ThenBy(x => CaseFolding.Key(x.Group), StringComparer.Ordinal).ThenBy(x => x.Year.Length > 0 ? x.Year : "9999", StringComparer.Ordinal)),
        "title" when kind == "books" => ByTitle(rows.OrderBy(x => CaseFolding.Key(x.Group), StringComparer.Ordinal)),
        _ => rows.OrderBy(x => x.Sort, StringComparer.Ordinal).ThenBy(x => x.Id, StringComparer.Ordinal)
    };

    private static IEnumerable<GridRow> ByTitle(IOrderedEnumerable<GridRow> rows) => rows.ThenBy(x => x.Sort, StringComparer.Ordinal).ThenBy(x => x.Id, StringComparer.Ordinal);

    /// <summary>Par date de sortie ; une vignette de saga se range à son année.</summary>
    private static IEnumerable<GridRow> ByRelease(List<GridRow> rows) => ByTitle(rows.OrderBy(x => (x is ItemRow item ? item.ReleaseDate : x.Year) is { Length: > 0 } date ? date : "9999", StringComparer.Ordinal).ThenBy(x => (x as ItemRow)?.Meta.Get("part").Number() ?? double.MaxValue));

    private static (long Offset, int Limit) Page(QueryValues query) => query.Integer("offset", 0) is long offset && query.Integer("limit", 240) is long limit ? (Math.Max(0, offset), (int)Math.Clamp(limit, 1, 600)) : (0, 240);

    /// <summary>Les genres les plus fréquents, par ordre alphabétique ; celui du filtre y est toujours, même rare.</summary>
    private static List<object[]> GenreMenu(IReadOnlyList<GridRow> rows, string asked)
    {
        List<(string Name, int Count)> genres = [.. rows.SelectMany(x => x.Genres).CountBy(x => x).Select(x => (x.Key, x.Value)).OrderByDescending(x => x.Value).ThenBy(x => x.Key, StringComparer.Ordinal)];

        return [.. genres.Where((x, i) => i < MaxGenres || x.Name == asked).OrderBy(x => CaseFolding.Key(x.Name), StringComparer.Ordinal).ThenBy(x => x.Name, StringComparer.Ordinal).Select(x => new object[] { x.Name, x.Count })];
    }

    private static List<object[]> Sections(List<ItemRow> items) => [.. items.CountBy(SectionOf).OrderBy(x => x.Key == LooseSection).ThenBy(x => Array.IndexOf(SectionOrder, x.Key) is >= 0 and int rank ? rank : SectionOrder.Length).ThenBy(x => CaseFolding.Key(x.Key), StringComparer.Ordinal).Select(x => new object[] { x.Key, x.Value })];

    private static string SectionOf(ItemRow row) => row.Meta.Text("section") is { Length: > 0 } section ? section : LooseSection;

    /// <summary>Tout ce qui n'est ni un EP ni un single (live, compilation, bande originale, rien) compte comme album.</summary>
    private static string ReleaseKind(ItemRow row) => row.Meta.Get("release_types").Items().FirstOrDefault().Loose().ToLowerInvariant() switch
    {
        "ep" => "eps",
        "single" => "singles",
        _ => "albums"
    };

    /// <summary>`Sections` n'existe que pour les livres, `Sagas` et `Films` que pour une grille de sagas, les compteurs de sorties que pour la musique.</summary>
    private sealed record LibraryPage(LibraryView Library, int Total, long Offset, [Shapes(typeof(ItemCard), typeof(SagaCard), typeof(ArtistCard))] IReadOnlyList<object> Items, [Description("Des paires [genre, nombre].")] IReadOnlyList<object[]> Genres)
    {
        [JsonIgnore(Condition = WhenWritingNull), Description("Des paires [section, nombre].")] public IReadOnlyList<object[]>? Sections { get; init; }
        [JsonIgnore(Condition = WhenWritingNull)] public IReadOnlyList<MissingFilm>? Missing { get; init; }
        [JsonIgnore(Condition = WhenWritingNull)] public int? Sagas { get; init; }
        [JsonIgnore(Condition = WhenWritingNull)] public int? Films { get; init; }
        [JsonIgnore(Condition = WhenWritingNull)] public int? Artists { get; init; }
        [JsonIgnore(Condition = WhenWritingNull)] public int? Albums { get; init; }
        [JsonIgnore(Condition = WhenWritingNull)] public int? Eps { get; init; }
        [JsonIgnore(Condition = WhenWritingNull)] public int? Singles { get; init; }
    }
}
