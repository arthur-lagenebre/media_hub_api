using System.Text.Json;
using System.Text.Json.Serialization;
using MediaHub.Accounts;
using MediaHub.Contract;
using MediaHub.Data;
using MediaHub.Http;
using static System.Text.Json.Serialization.JsonIgnoreCondition;

namespace MediaHub.Catalog;

/// <summary>L'éditeur de sagas, réservé à l'administrateur.</summary>
public static class SagaEndpoints
{
    public static void MapSagas(this IEndpointRouteBuilder routes)
    {
        RouteGroupBuilder sagas = routes.MapGroup("/api/sagas");

        sagas.MapMethods("", ["GET", "HEAD"], (AdminCaller _, CatalogSession catalog) => Reply.Json(Describe(catalog)))
             .Describe("Les sagas composées à la main")
             .Gives<SagaList>();

        sagas.MapMethods("/films", ["GET", "HEAD"], Films)
             .Describe("Les films de la médiathèque qu'une saga peut recevoir")
             .Query("q", "Filtre sur le titre ou la saga.")
             .Query("group", "Les films d'une saga de l'étiquette.")
             .QueryNumber("limit", "40 par défaut, 600 au plus.")
             .Gives<SagaFilms>();

        sagas.MapPost("", Save).Describe("Remplacer toutes les sagas").Takes<SagaReplacement>().Gives<SagaList>().Refuses(400, 409, 500);

        sagas.MapPost("/add", Add)
             .Describe("Ajouter des films à une saga, créée au besoin")
             .Takes<SagaAddition>()
             .Gives<SagaList>()
             .Refuses(400, 404, 409, 500);

        sagas.MapPost("/ignore", Ignore)
             .Describe("Cacher un film des manquants, ou le montrer de nouveau")
             .Takes<FilmHiding>()
             .Gives<SagaList>()
             .Refuses(400, 409, 500);
    }

    private static IResult Save(AdminCaller _, CatalogSession catalog, RequestBody body)
    {
        if (body["version"] is not null && body.Text("version") is null)
            throw new HttpError(400, "version illisible");

        catalog.Sagas.Save(JsonRead.Of(body["sagas"]), body.Text("version"));

        return Reply.Json(Describe(catalog));
    }

    /// <summary>Ajoute à une saga des films désignés par leur identifiant TMDB (`films`), puis par leur élément (`items`).</summary>
    private static IResult Add(AdminCaller _, CatalogSession catalog, RequestBody body)
    {
        List<long> films = [.. JsonRead.Of(body["films"]).Items().Select(x => SagaFile.FilmId(x) ?? throw new HttpError(400, $"identifiant TMDB illisible ({x.GetRawText()})"))];
        films.AddRange(JsonRead.Of(body["items"]).Items().Select(x => FilmOf(catalog, x.Loose())));

        if (films.Count == 0)
            throw new HttpError(400, "aucun film à ajouter");

        string name = catalog.Sagas.Add(JsonRead.Of(body["name"]), films);

        return Reply.Json(Describe(catalog) with { Name = name });
    }

    /// <summary>Cache un film des manquants des sagas de l'étiquette, ou le rend visible.</summary>
    private static IResult Ignore(AdminCaller _, CatalogSession catalog, RequestBody body)
    {
        long film = SagaFile.FilmId(JsonRead.Of(body["tmdb"])) ?? throw new HttpError(400, "identifiant TMDB illisible");
        bool ignored = !body.Has("ignore") || (RequestBody.AsBoolean(body["ignore"]) ?? throw new HttpError(400, "« ignore » vaut vrai ou faux"));
        catalog.Sagas.Ignore(film, ignored);

        return Reply.Json(Describe(catalog));
    }

    /// <summary>Les films qu'on peut mettre dans une saga : ceux qui portent un identifiant TMDB, par titre, ou ceux d'une saga de l'étiquette par date de sortie.</summary>
    private static IResult Films(AdminCaller _, CatalogSession catalog, QueryValues query)
    {
        string needle = CaseFolding.Key(query.Text("q")).Trim();
        string group = query.Text("group");
        int limit = (int)Math.Clamp(query.Integer("limit", 40) ?? 40, 1, 600);
        IEnumerable<ItemRow> found = Owned(catalog).Values.Where(x => (group.Length == 0 || x.Group == group) && (needle.Length == 0 || CaseFolding.Key(x.Title).Contains(needle, StringComparison.Ordinal) || CaseFolding.Key(x.Group).Contains(needle, StringComparison.Ordinal)));
        List<ItemRow> films = [.. group.Length > 0 ? SagaGroups.ByRelease(found) : found.OrderBy(x => x.Sort, StringComparer.Ordinal).ThenBy(x => x.Year, StringComparer.Ordinal).ThenBy(x => x.Id, StringComparer.Ordinal)];

        return Reply.Json(new SagaFilms(films.Take(limit).Select(x => FilmView(x.TmdbFilm!.Value, x)), films.Count));
    }

    private static long FilmOf(CatalogSession catalog, string id)
    {
        ItemRow? film = catalog.Connection.One("SELECT * FROM items WHERE id=@1 AND type='movie'", ItemRow.Read, id);

        return (film ?? throw new HttpError(404, "film inconnu")).TmdbFilm ?? throw new HttpError(400, $"« {film.Title} » n'a pas d'identifiant TMDB : étiquette-le avec Metadata.py");
    }

    /// <summary>Un film par identifiant TMDB, la première de ses versions.</summary>
    private static Dictionary<long, ItemRow> Owned(CatalogSession catalog) => SagaGroups.Versions(catalog.Config.Libraries.Where(x => x.Kind == "movies").SelectMany(x => catalog.Movies(x.Id))).ToDictionary(x => x.Key, x => x.First());

    private static SagaList Describe(CatalogSession catalog)
    {
        SagaFile.Content file = catalog.Sagas.Read();
        MissingFilms info = catalog.MissingFilms();
        Dictionary<long, ItemRow> owned = Owned(catalog);

        return new SagaList(file.Version, [.. file.Ignored.Select(Hidden)], [.. file.Sagas.Select(x => new SagaView(x.Name, [.. x.Films.Select(Film)]))]) { Damaged = file.Damaged ? true : null };

        SagaFilm Film(long id) => owned.TryGetValue(id, out ItemRow? row) ? FilmView(id, row) : info.Film(id) is { ValueKind: JsonValueKind.Object } film ? new SagaFilm(id, film.Text("date"), null) { Title = film.Text("title"), Year = film.Get("year").Loose(), Cover = MissingFilms.Describe(id, 0, film).Cover } : new SagaFilm(id, "", null);

        HiddenFilm Hidden(long id) => info.Film(id) is { ValueKind: JsonValueKind.Object } film ? new HiddenFilm(id, film.Text("title"), film.Get("year").Loose()) : new HiddenFilm(id, null, null);
    }

    private static SagaFilm FilmView(long id, ItemRow row) => new(id, row.ReleaseDate, CatalogSession.Plain(row));

    /// <summary>`Item` est null pour un film absent, que `Title`, `Year` et `Cover` décrivent alors si TMDB l'a fait.</summary>
    private sealed record SagaFilm(long Tmdb, string Date, ItemCard? Item)
    {
        [JsonIgnore(Condition = WhenWritingNull)] public string? Title { get; init; }
        [JsonIgnore(Condition = WhenWritingNull)] public string? Year { get; init; }
        [JsonIgnore(Condition = WhenWritingNull)] public string? Cover { get; init; }
    }

    private sealed record SagaFilms(IEnumerable<SagaFilm> Films, int Total);

    private sealed record HiddenFilm(long Tmdb, [property: JsonIgnore(Condition = WhenWritingNull)] string? Title, [property: JsonIgnore(Condition = WhenWritingNull)] string? Year);

    private sealed record SagaView(string Name, IReadOnlyList<SagaFilm> Films);

    /// <summary>`Name` : la saga où l'on vient d'ajouter ; `Damaged` : le fichier n'est pas lisible, les écritures sont refusées.</summary>
    private sealed record SagaList(string Version, IReadOnlyList<HiddenFilm> Ignored, IReadOnlyList<SagaView> Sagas)
    {
        [JsonIgnore(Condition = WhenWritingNull)] public string? Name { get; init; }
        [JsonIgnore(Condition = WhenWritingNull)] public bool? Damaged { get; init; }
    }
}
