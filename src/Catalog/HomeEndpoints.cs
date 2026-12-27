using System.ComponentModel.DataAnnotations;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using MediaHub.Contract;
using MediaHub.Data;
using MediaHub.Http;
using static System.Text.Json.Serialization.JsonIgnoreCondition;

namespace MediaHub.Catalog;

/// <summary>L'accueil, les recommandations et la recherche.</summary>
public static class HomeEndpoints
{
    private const int ShelfCards = 48;
    private const int UnseenCards = 2 * ShelfCards;                  // le navigateur en retire ce que « Nouveautés » montre déjà, et doit encore pouvoir remplir le rayon
    private const int MaxContinue = 24;
    private const int ResumeMin = 20;                                // en deçà (secondes), on ne reprend pas : on recommence
    private const int MaxHits = 40;
    private const long ArtistArrival = 7 * 24 * 3600;                // des albums arrivés à moins d'une semaine les uns des autres sont l'arrivée de leur artiste

    public static void MapHome(this IEndpointRouteBuilder routes)
    {
        routes.MapMethods("/api/home", ["GET", "HEAD"], Home)
              .Describe("L'accueil : à reprendre, nouveautés et pas encore vu par bibliothèque, demandes arrivées")
              .Gives<HomePage>();

        routes.MapMethods("/api/recommendations", ["GET", "HEAD"], Recommendations)
              .Describe("Les rayons « Parce que tu as aimé »")
              .Gives<RecommendationPage>();

        routes.MapMethods("/api/search", ["GET", "HEAD"], Search)
              .Describe("Chercher un titre, un groupe ou une personne")
              .Query("q", "Le texte cherché ; rien en dessous de 2 caractères.")
              .Gives<SearchPage>();
    }

    private static IResult Home(CatalogSession catalog)
    {
        JsonObject settings = catalog.Preferences.Load(catalog.Caller.Id);
        string order = RequestBody.AsText(settings["home_unseen_sort"])!;
        List<HomeShelf> shelves = [];

        foreach (MediaLibrary library in catalog.Caller.VisibleLibraries)
        {
            List<ItemRow> items = catalog.ShownItems(library);
            LibraryView view = catalog.Describe(library);
            IReadOnlyList<object> recent = library.Kind == "music" ? RecentMusic(catalog, items) : [.. ByArrival(items).Take(ShelfCards).Select(x => catalog.Card(x))];
            shelves.Add(new HomeShelf(view.Id, view.Label, view.Kind, recent, items.Count) { Unseen = library.Kind is "movies" or "shows" ? Unseen(catalog, items, order) : null });
        }

        return Reply.Json(new HomePage(Continue(catalog), shelves, RequestBody.AsText(settings["home_requests"]) == "show" ? Arrived(catalog) : []));
    }

    private static IResult Recommendations(CatalogSession catalog)
    {
        HashSet<string> readable = [.. catalog.Config.Libraries.Where(x => x.Kind is "movies" or "shows" && catalog.Caller.CanPlay(x.Id)).Select(x => x.Id)];
        var recommender = new Recommender(catalog.Recommendations, catalog.Opinions, catalog.Touched, readable, catalog.Caller.Id, Today.Iso);

        return Reply.Json(new RecommendationPage(recommender.Shelves().Select(x => new RecommendationShelf(new Anchor(x.Anchor.Row.Id, x.Anchor.Row.Title, x.Anchor.Row.Year, x.Anchor.Row.Type), x.Cards.Select(y => catalog.Card(y.Title.Row) with { Why = y.Why })))));
    }

    private static IResult Search(CatalogSession catalog, QueryValues query)
    {
        string needle = CaseFolding.Key(query.Text("q")).Trim();

        if (needle.Length < 2)
            return Reply.Json(new SearchPage([], []));

        List<LibraryItems> results = [];
        IReadOnlyList<MediaLibrary> libraries = catalog.Caller.VisibleLibraries;

        foreach (MediaLibrary library in libraries)
        {
            List<ItemCard> found = [.. catalog.ShownItems(library).OrderBy(x => x.Sort, StringComparer.Ordinal).Where(x => Has(x.Title) || Has(x.Group) || x.Credits.Any(y => Has(y.Text("name")))).Take(MaxHits).Select(x => catalog.Card(x))];

            if (found.Count > 0)
                results.Add(LibraryItems.Of(catalog.Describe(library), found));
        }

        return Reply.Json(new SearchPage(results, catalog.People.Search(PeopleIndex.KeyOf(needle), [.. libraries.Select(x => x.Id)]).Select(x => new PersonHit(x.Name, x.Titles))));

        bool Has(string text) => CaseFolding.Key(text).Contains(needle, StringComparison.Ordinal);
    }

    private static IOrderedEnumerable<T> ByArrival<T>(IEnumerable<T> rows) where T : GridRow => rows.OrderByDescending(x => x.Added).ThenBy(x => x.Sort, StringComparer.Ordinal).ThenBy(x => x.Id, StringComparer.Ordinal);

    /// <summary>Les films ou séries que le compte n'a pas entamés, sauf ce qu'il n'aime pas, dans l'ordre qu'il a choisi.</summary>
    private static List<ItemCard> Unseen(CatalogSession catalog, List<ItemRow> items, string order)
    {
        IEnumerable<ItemRow> pool = items.Where(x => !catalog.Touched.ContainsKey(x.Id) && catalog.Opinions.GetValueOrDefault(x.Id)?.Rating != "down");
        string day = Today.Iso;

        pool = order switch
        {
            "rating" => LibraryEndpoints.ByRating(pool),
            "added" => ByArrival(pool),
            _ => pool.OrderBy(x => Recommender.DailyRank(day, catalog.Caller.Id, x.Id), StringComparer.Ordinal)
        };

        return [.. pool.Take(UnseenCards).Select(x => catalog.Card(x))];
    }

    /// <summary>Un album ajouté à un artiste qu'on avait déjà reste un album ; l'arrivée d'un artiste n'est qu'une carte. Les compilations restent des albums, les regrouper cacherait ce qui est arrivé.</summary>
    private static List<object> RecentMusic(CatalogSession catalog, List<ItemRow> items)
    {
        List<GridRow> rows = [];

        foreach (IGrouping<string, ItemRow> artist in items.GroupBy(x => x.ArtistKey))
        {
            bool arrived = artist.Count() > 1 && artist.Max(x => x.Added) - artist.Min(x => x.Added) <= ArtistArrival && !ArtistRow.Unknown.Contains(CaseFolding.Key(artist.First().Group));
            rows.AddRange(arrived ? ArtistRow.Regroup(artist) : artist);
        }

        return [.. ByArrival(rows).Take(ShelfCards).Select(x => LibraryEndpoints.CardOf(catalog, x))];
    }

    /// <summary>Ce qu'on a commencé : le film ou l'épisode à reprendre, ou celui qui suit le dernier fini ; un seul par élément, dans les bibliothèques que le compte peut lire.</summary>
    private static List<ContinueCard> Continue(CatalogSession catalog)
    {
        const string Sql = "SELECT e.*, p.entry_id, p.position, p.duration AS pduration, p.done, p.updated FROM progress p JOIN entries e ON e.id=p.entry_id WHERE p.profile=@1 AND e.kind IN ('video', 'book') ORDER BY p.updated DESC LIMIT 200";
        HashSet<string> seen = [];
        List<ContinueCard> cards = [];

        foreach ((EntryRow entry, ProgressRow progress) in catalog.Connection.Query(Sql, x => (EntryRow.Read(x), new ProgressRow(x.Text("entry_id"), x.DoubleOrNull("position") ?? 0, x.DoubleOrNull("pduration") ?? 0, x.Flag("done"), x.Long("updated"))), catalog.Caller.Id))
        {
            bool isReadable = catalog.Caller.IsAdmin || (catalog.Config.Library(entry.Library) is not null && catalog.Caller.CanPlay(entry.Library));

            if (seen.Contains(entry.ItemId) || !isReadable)
                continue;

            seen.Add(entry.ItemId);

            if (progress.Updated <= (catalog.Connection.GetElement($"dismiss:{catalog.Caller.Id}:{entry.ItemId}").Integer() ?? -1))
                continue;

            if (catalog.Connection.One("SELECT * FROM items WHERE id=@1", ItemRow.Read, entry.ItemId) is ItemRow item && CardOf(catalog, item, entry, progress) is ContinueCard card)
                cards.Add(card);

            if (cards.Count >= MaxContinue)
                break;
        }

        return cards;
    }

    private static ContinueCard? CardOf(CatalogSession catalog, ItemRow item, EntryRow entry, ProgressRow progress)
    {
        ItemCard card = catalog.Card(item, false, false);

        if (!progress.Done)
            return progress.Position < (entry.Kind == "book" ? 1 : ResumeMin) ? null : new ContinueCard(CatalogSession.Card(entry, progress), card, progress.Position, progress.Duration > 0 ? progress.Duration : entry.Duration, true, progress.Updated);

        // Un film fini n'a rien à proposer ; une série propose l'épisode suivant, s'il n'est pas fini lui aussi.
        if (item.Type == "movie" || catalog.Entries(item.Id).SkipWhile(x => x.Id != entry.Id).Skip(1).FirstOrDefault() is not EntryRow next)
            return null;

        ProgressRow? started = catalog.ProgressIn(item.Id).GetValueOrDefault(next.Id);

        return started is { Done: true } ? null : new ContinueCard(CatalogSession.Card(next, started), card, started?.Position ?? 0, started is { Duration: > 0 } ? started.Duration : next.Duration, false, progress.Updated);
    }

    /// <summary>Les demandes du compte qui viennent d'arriver : un film ou une série avec sa vignette, un artiste avec sa fiche.</summary>
    private static List<object> Arrived(CatalogSession catalog)
    {
        List<(MediaRequest Request, Place Place)> arrived = catalog.Requests.Arrived(catalog.Caller.Id, catalog.Caller.Visible);
        var rows = catalog.Items(arrived.Where(x => !x.Request.IsArtist).Select(x => x.Place.Id)).ToDictionary(x => x.Id);
        List<object> cards = [];

        foreach ((MediaRequest request, Place place) in arrived)
        {
            if (request.IsArtist)
                cards.Add(new ArrivedArtist(request.Id, request.Kind, request.Title, request.Year, new ArtistPlace(place.Library, place.Name, place.Id.Length > 0 ? place.Id : null), request.Mbid, request.Mbid is null ? null : Urls.MusicBrainzArtist(request.Mbid)));
            else if (rows.TryGetValue(place.Id, out ItemRow? row))
                cards.Add(new ArrivedTitle(request.Id, request.Kind, request.Tmdb, request.Title, request.Year, place.Id, catalog.Card(row)));
        }

        return cards;
    }

    private sealed record HomePage(IReadOnlyList<ContinueCard> Continue, IReadOnlyList<HomeShelf> Libraries, [Shapes(typeof(ArrivedTitle), typeof(ArrivedArtist))] IReadOnlyList<object> RequestsReady);

    private sealed record HomeShelf(string Id, string Label, string Kind, [Shapes(typeof(ItemCard), typeof(ArtistCard))] IReadOnlyList<object> Recent, int Count)
    {
        [JsonIgnore(Condition = WhenWritingNull)] public List<ItemCard>? Unseen { get; init; }
    }

    private sealed record ArrivedTitle(long Id, [AllowedValues("movie", "show")] string Kind, long? Tmdb, string Title, string Year, string Item, ItemCard Card);

    private sealed record ArrivedArtist(long Id, [AllowedValues("artist")] string Kind, string Title, string Year, ArtistPlace Artist, [property: JsonIgnore(Condition = WhenWritingNull)] string? Mbid, [property: JsonIgnore(Condition = WhenWritingNull)] string? Url);

    private sealed record RecommendationPage(IEnumerable<RecommendationShelf> Shelves);

    private sealed record RecommendationShelf(Anchor Anchor, IEnumerable<ItemCard> Items);

    private sealed record Anchor(string Id, string Title, string Year, string Type);

    private sealed record SearchPage(IReadOnlyList<LibraryItems> Results, IEnumerable<PersonHit> People);

    private sealed record PersonHit(string Name, int Titles);
}

/// <summary>Des éléments groupés sous leur bibliothèque.</summary>
public sealed record LibraryItems(string Id, string Label, string Kind, IReadOnlyList<ItemCard> Items)
{
    public static LibraryItems Of(LibraryView library, IReadOnlyList<ItemCard> items) => new(library.Id, library.Label, library.Kind, items);
}
