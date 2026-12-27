using System.Text.Json;
using MediaHub.Accounts;
using MediaHub.Data;
using MediaHub.Http;
using Microsoft.Data.Sqlite;

namespace MediaHub.Catalog;

/// <summary>Ce qu'une requête lit du catalogue pour un compte : une seule connexion, et ce que toutes les vignettes demandent (vu, avis, qualité) lu une seule fois.</summary>
public sealed class CatalogSession : IDisposable
{
    private readonly DerivedCache _cache;
    private readonly Lazy<Dictionary<string, Touched>> _touched;
    private readonly Lazy<Dictionary<string, RatedOpinion>> _opinions;
    private readonly Lazy<Dictionary<string, string>> _labels;

    private CatalogSession(HttpContext context, Caller caller)
    {
        IServiceProvider services = context.RequestServices;
        Caller = caller;
        Config = services.GetRequiredService<HubConfig>();
        Sagas = services.GetRequiredService<SagaFile>();
        Preferences = services.GetRequiredService<PreferenceStore>();
        _cache = services.GetRequiredService<DerivedCache>();
        Connection = services.GetRequiredService<Database>().Open();
        Requests = new RequestMatcher(Config, _cache, Connection);
        InFrench = context.Request.Cookies["hub_lang"] != "en";
        _touched = new(() => Connection.Query("SELECT e.item_id AS item, SUM(p.done) AS seen, COUNT(*) AS touched, MAX(p.updated) AS last FROM progress p JOIN entries e ON e.id=p.entry_id WHERE p.profile=@1 AND e.kind!='audio' GROUP BY e.item_id", x => (x.Text("item"), new Touched(x.Long("seen"), x.Long("touched"), x.Long("last"))), caller.Id).ToDictionary());
        _opinions = new(() => Connection.Query("SELECT item_id, rating, updated FROM ratings WHERE user_id=@1", x => (x.Text("item_id"), new RatedOpinion(x.Text("rating"), x.Long("updated"))), caller.Id).ToDictionary());
        _labels = new(() => Connection.GetElement("library-labels").Fields().Where(x => LibraryLabels.IsUsable(x.Value.Str())).ToDictionary(x => x.Name, x => x.Value.GetString()!));
    }

    public Caller Caller { get; }
    public HubConfig Config { get; }
    public SagaFile Sagas { get; }
    public PreferenceStore Preferences { get; }
    public SqliteConnection Connection { get; }
    public RequestMatcher Requests { get; }

    /// <summary>La langue choisie dans l'interface (cookie `hub_lang`) ; le français par défaut.</summary>
    public bool InFrench { get; }

    /// <summary>Les fichiers vus et entamés de chaque élément ; un élément absent est « à voir ».</summary>
    public IReadOnlyDictionary<string, Touched> Touched => _touched.Value;
    public IReadOnlyDictionary<string, RatedOpinion> Opinions => _opinions.Value;
    public PeopleIndex People => _cache.Get("people", () => new PeopleIndex(MoviesAndShows()));
    public RecommendationIndex Recommendations => _cache.Get("recommend", () => new RecommendationIndex(MoviesAndShows()));

    public static ValueTask<CatalogSession?> BindAsync(HttpContext context)
    {
        var session = new CatalogSession(context, Caller.Of(context));
        context.Response.RegisterForDispose(session);

        return ValueTask.FromResult<CatalogSession?>(session);
    }

    public void Dispose() => Connection.Dispose();

    public LibraryView Describe(MediaLibrary library) => new(library.Id, _labels.Value.GetValueOrDefault(library.Id, library.Label), library.Kind);

    /// <summary>La bibliothèque, si elle existe et que le compte la voit.</summary>
    public MediaLibrary Library(string id)
    {
        MediaLibrary library = Config.Library(id) ?? throw new HttpError(404, "bibliothèque inconnue");
        Caller.RequireView(id);

        return library;
    }

    public ItemRow Item(string id)
    {
        ItemRow item = Connection.One("SELECT * FROM items WHERE id=@1", ItemRow.Read, id) ?? throw new HttpError(404, "élément inconnu");
        Caller.RequireView(item.Library);

        return item;
    }

    public List<ItemRow> Items(string library) => Connection.Query("SELECT * FROM items WHERE lib=@1", ItemRow.Read, library);

    public List<ItemRow> Movies(string library) => Connection.Query("SELECT * FROM items WHERE lib=@1 AND type='movie'", ItemRow.Read, library);

    public List<ItemRow> Items(IEnumerable<string> ids) => Connection.Query("SELECT * FROM items WHERE id IN (SELECT value FROM json_each(@1))", ItemRow.Read, JsonSerializer.Serialize(ids));

    /// <summary>Les éléments tels qu'on les montre : en musique, chaque album porte le nom corrigé de son artiste.</summary>
    public List<ItemRow> ShownItems(MediaLibrary library)
    {
        List<ItemRow> rows = Items(library.Id);

        if (library.Kind != "music" || Corrections.NamesOf(Connection, library.Id) is not { Count: > 0 } names)
            return rows;

        return [.. rows.Select(x => x.Renamed(names))];
    }

    public List<EntryRow> Entries(string itemId) => [.. EntryRow.InOrder(Connection.Query("SELECT * FROM entries WHERE item_id=@1", EntryRow.Read, itemId), x => x)];

    public Dictionary<string, ProgressRow> ProgressIn(string itemId) => Connection.Query("SELECT p.* FROM progress p JOIN entries e ON e.id=p.entry_id WHERE p.profile=@1 AND e.item_id=@2", ProgressRow.Read, Caller.Id, itemId).ToDictionary(x => x.EntryId);

    public MissingFilms MissingFilms() => new(Connection.GetElement("sagainfo"));

    /// <summary>Joint aux films absents la demande que quelqu'un en a faite.</summary>
    public List<MissingFilm> Marked(List<MissingFilm> films)
    {
        if (films.Count == 0)
            return films;

        Dictionary<long, RequestMark> marks = Requests.FilmMarks(Caller.Id);

        return [.. films.Select(x => marks.TryGetValue(x.Tmdb, out RequestMark? mark) ? x with { Request = mark } : x)];
    }

    /// <summary>La vignette d'un élément, avec ce que le compte en a vu et l'avis qu'il en a.</summary>
    public ItemCard Card(ItemRow row, bool withSeen = true, bool withQuality = true)
    {
        Touched? touched = withSeen ? Touched.GetValueOrDefault(row.Id) : null;
        (string Name, bool Hdr)? quality = withQuality && row.Type == "movie" && FilmQualities.TryGetValue(row.Id, out (string, bool) found) ? found : null;

        return Plain(row) with
        {
            Seen = touched?.Seen,
            Started = touched is null ? null : touched.Started - touched.Seen,
            Quality = quality?.Name,
            Hdr = quality?.Hdr,
            Rating = row.Type is "movie" or "show" ? Opinions.GetValueOrDefault(row.Id)?.Rating : null
        };
    }

    /// <summary>La vignette sans rien qui dépende du compte.</summary>
    public static ItemCard Plain(ItemRow row)
    {
        (double? vote, long votes) = row.Rating;
        var card = new ItemCard(row.Id, row.Type, row.Title, row.Year, row.Group, row.Count, row.Letter, row.Added, row.Genres, Urls.ItemCover(row.Id)) { TmdbRating = vote, TmdbVotes = vote is null ? null : votes };

        return row.Type switch
        {
            "album" => card with
            {
                Duration = row.Meta.Get("duration").Number() is double duration and not 0 ? duration : null,
                ArtistId = row.Meta.Text("artist_id") is { Length: > 0 } artist ? artist : null,
                Credits = row.Credits.Count > 0 ? [.. row.Credits.Select(x => new Credit(x.Get("name").Str(), x.Get("id").Str()))] : null
            },
            "series" => card with
            {
                Missing = row.Meta.Get("missing").IsSet() ? row.Meta.Get("missing").Items().Sum(x => x.Get("numbers").Items().Count()) : null,
                CoverUrls = row.Meta.Get("stack").IsSet() ? [Urls.ItemCover(row.Id), .. row.Meta.Get("stack").Items().Take(SagaCardCovers - 1).Select(x => Urls.EntryImage(x.Loose()))] : null
            },
            _ => card
        };
    }

    /// <summary>Le nombre d'affiches empilées sur une vignette.</summary>
    public const int SagaCardCovers = 3;

    public static EntryCard Card(EntryRow entry, ProgressRow? progress, VideoBadges? badges = null)
    {
        JsonElement info = entry.Info;
        bool isAudio = entry.Kind == "audio";

        return new EntryCard(entry.Id, entry.Kind, entry.Title, entry.Summary, entry.Season, entry.Disc, entry.Number, entry.Duration, entry.Size, entry.Meta.Text("format"), entry.Meta.Text("label"), entry.Meta.Text("sub"), Urls.EntryFile(entry.Id))
        {
            Image = isAudio ? null : Urls.EntryImage(entry.Id),
            Date = entry.Kind == "video" && info.Get("date").Loose() is { Length: > 0 } date ? date : null,
            Artist = isAudio ? info.Text("artist") : null,
            Artists = isAudio && info.Get("artists").IsSet() ? info.Get("artists") : null,
            Pages = entry.Kind == "book" && info.Get("PageCount").IsSet() ? info.Get("PageCount") : null,
            Progress = progress is null ? null : new ProgressView(progress.Position, progress.Duration, progress.Done, progress.Updated),
            Quality = badges?.Quality,
            Hdr = badges?.Hdr,
            Audio = badges?.Audio,
            Subs = badges?.Subs
        };
    }

    /// <summary>La qualité d'image de chaque film, celle de son premier fichier sondé.</summary>
    private Dictionary<string, (string Quality, bool Hdr)> FilmQualities => _cache.Get("card-quality", () =>
    {
        const string Sql = "SELECT e.*, json_extract(e.probe, '$.video.width') AS width, json_extract(e.probe, '$.video.height') AS height, json_extract(e.probe, '$.video.hdr') AS hdr FROM entries e JOIN items i ON i.id=e.item_id WHERE i.type='movie' AND e.kind='video' AND e.probe IS NOT NULL AND json_valid(e.probe) AND width IS NOT NULL";
        List<(EntryRow Entry, string Quality, bool Hdr)> files = Connection.Query(Sql, x => (EntryRow.Read(x), VideoBadgeReader.Quality(x.DoubleOrNull("width") ?? 0, x.DoubleOrNull("height") ?? 0), x.Flag("hdr")));

        return EntryRow.InOrder(files, x => x.Entry).GroupBy(x => x.Entry.ItemId).ToDictionary(x => x.Key, x => (x.First().Quality, x.First().Hdr));
    });

    private List<ItemRow> MoviesAndShows() => Connection.Query("SELECT * FROM items WHERE type IN ('movie', 'show')", ItemRow.Read);
}
