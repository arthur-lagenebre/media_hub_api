using System.Globalization;
using System.Numerics;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using MediaHub.Accounts;
using MediaHub.Catalog;
using MediaHub.Contract;
using MediaHub.Data;
using MediaHub.Http;
using MediaHub.Jobs;
using MediaHub.Scan;

namespace MediaHub.Enrich;

/// <summary>L'enrichissement depuis le web, à la demande de l'administrateur : les tâches de fond, la fiche TMDB choisie pour une série, la fiche MusicBrainz choisie pour un artiste.</summary>
public static partial class EnrichEndpoints
{
    private const int TmdbResults = 10;
    private const int MusicBrainzResults = 10;
    private const int MusicBrainzQueryMax = 200;
    private const string NoKey = "pas de clé TMDB : renseigne TMDB_KEY sur le serveur";

    public static void MapEnrich(this IEndpointRouteBuilder routes)
    {
        routes.MapPost("/api/enrich", Enrich)
              .Describe("Enrichir une bibliothèque depuis TMDB ou MusicBrainz")
              .Takes<EnrichOrder>()
              .Gives<JobAnswer>(202)
              .Refuses(400, 404);

        routes.MapPost("/api/enrich/person", EnrichPerson)
              .Describe("Chercher la fiche et les films d'une personne")
              .Takes<PersonEnrichOrder>()
              .Gives<JobAnswer>(202)
              .Refuses(400, 404);

        routes.MapPost("/api/enrich/people", EnrichPeople)
              .Describe("Chercher les films des réalisateurs et acteurs de la médiathèque")
              .Takes<PeopleEnrichOrder>()
              .Gives<JobAnswer>(202)
              .Refuses(400, 404);

        routes.MapMethods(@"/api/item/{id:regex(^\w+$)}/tmdb", ["GET", "HEAD"], SearchShow)
              .Describe("Chercher la fiche TMDB d'une série")
              .Query("q", "Le titre cherché.")
              .Gives<ShowResults>()
              .Refuses(400, 404, 502);

        routes.MapPost(@"/api/item/{id:regex(^\w+$)}/tmdb", ChooseShowAsync)
              .Describe("Choisir la fiche TMDB d'une série")
              .Takes<ShowChoice>()
              .Gives<OkAnswer>()
              .Refuses(400, 404, 500, 502);

        routes.MapMethods(@"/api/artist/{library:regex(^[\w-]+$)}/{id:regex(^\w+$)}/musicbrainz", ["GET", "HEAD"], SearchArtist)
              .Describe("Chercher la fiche MusicBrainz d'un artiste")
              .Query("q", "Le nom cherché, de 1 à 200 caractères.")
              .Gives<MusicBrainzResults>()
              .Refuses(400, 404, 502);

        routes.MapPost(@"/api/artist/{library:regex(^[\w-]+$)}/{id:regex(^\w+$)}/musicbrainz", ChooseArtistAsync)
              .Describe("Choisir la fiche MusicBrainz d'un artiste")
              .Takes<ArtistChoice>()
              .Gives<EditedAnswer>()
              .Refuses(400, 404, 502);
    }

    private static IResult Submitted(Job job) => Reply.Json(new JsonObject { ["job"] = job.Public() }, 202);

    private static IResult Enrich(AdminCaller admin, RequestBody body, HubConfig config, JobQueue jobs)
    {
        MediaLibrary library = config.Library(body.Has("lib") ? Values.Show(body["lib"]) : string.Empty) ?? throw new HttpError(404, "bibliothèque inconnue");
        bool force = body.Truthy("force", false);

        if (library.Kind == "music")          // MusicBrainz et Wikipédia : pas de clé
            return Submitted(jobs.EnrichArtists(library, force));

        if (library.Kind is not ("shows" or "movies"))
            throw new HttpError(400, "l'enrichissement ne concerne que les films (sagas), les séries et la musique");

        if (!config.HasTmdbKey)
            throw new HttpError(400, NoKey);

        return Submitted(library.Kind == "movies" ? jobs.EnrichSagas(library, force) : jobs.Enrich(library, force));
    }

    private static IResult EnrichPerson(AdminCaller admin, CatalogSession catalog, RequestBody body, JobQueue jobs)
    {
        if (body.Text("name") is not string name || ScanText.Strip(name).Length == 0 || ScanText.Length(name) > PeopleIndex.MaxNameLength)
            throw new HttpError(400, "nom attendu : {\"name\": \"<nom>\"}");

        if (!catalog.Config.HasTmdbKey)
            throw new HttpError(400, NoKey);

        Person person = catalog.People.Find(name) ?? throw new HttpError(404, "personne inconnue");
        List<string> libraries = [.. catalog.Caller.VisibleLibraries.Select(x => x.Id)];
        string shown = person.Spelling(libraries) ?? string.Join(" ", ScanText.Words(name));

        if (person.TmdbId(libraries) is not long id)
            throw new HttpError(400, libraries.Any(person.TmdbIds.ContainsKey) ? $"plusieurs personnes s'appellent « {shown} » : impossible de savoir laquelle enrichir" : $"« {shown} » n'a pas d'identifiant TMDB : les étiquettes de ses films ne le portent pas");

        return Submitted(jobs.EnrichPerson(shown, id, body.Truthy("force", false)));
    }

    private static IResult EnrichPeople(AdminCaller admin, RequestBody body, HubConfig config, Database db, JobQueue jobs)
    {
        if (!config.HasTmdbKey)
            throw new HttpError(400, NoKey);

        List<MediaLibrary> libraries = [.. config.Libraries.Where(x => x.Kind == "movies")];
        string label = "bibliothèques de films";

        if (body.Has("lib"))
        {
            if (body.Text("lib") is not string id)
                throw new HttpError(400, "bibliothèque attendue : {\"lib\": \"<identifiant>\"}");

            MediaLibrary library = config.Library(id) ?? throw new HttpError(404, "bibliothèque inconnue");

            if (library.Kind is not ("movies" or "shows"))
                throw new HttpError(400, "les films manquants des personnes ne concernent que les bibliothèques de films et de séries");

            (libraries, label) = ([library], LibraryLabels.Shown(db, library));
        }

        return Submitted(jobs.EnrichPeople(libraries, label, body.Truthy("force", false)));
    }

    /// <summary>(série, bibliothèque, client TMDB, dossier des affiches) pour choisir sa fiche ; 400 pour autre chose qu'une série, ou sans clé.</summary>
    private static (ItemRow, MediaLibrary, Tmdb, string) ShowTarget(CatalogSession catalog, string id)
    {
        ItemRow item = catalog.Connection.One("SELECT * FROM items WHERE id=@1", ItemRow.Read, id) ?? throw new HttpError(404, "élément inconnu");

        if (item.Type != "show")
            throw new HttpError(400, "seule une série a une fiche TMDB à choisir");

        MediaLibrary library = catalog.Config.Library(item.Library) ?? throw new HttpError(404, "bibliothèque inconnue");

        try
        {
            (Tmdb tmdb, string posters) = Tmdb.Open(catalog.Config);

            return (item, library, tmdb, posters);
        }
        catch (InvalidOperationException e)
        {
            throw new HttpError(400, e.Message);
        }
    }

    private static HttpError TmdbFailure(Exception e) => new(502, $"TMDB : {e.Message}");

    private static IResult SearchShow(AdminCaller admin, CatalogSession catalog, QueryValues query, string id)
    {
        (_, _, Tmdb tmdb, _) = ShowTarget(catalog, id);
        string wanted = ScanText.Strip(query.Text("q"));

        if (wanted.Length == 0)
            throw new HttpError(400, "q est vide");

        JsonArray found;

        try
        {
            found = tmdb.SearchTv(wanted);
        }
        catch (Exception e) when (e is WebError or TmdbAuthError)
        {
            throw TmdbFailure(e);
        }

        return Reply.Json(new JsonObject { ["results"] = new JsonArray([.. found.Take(TmdbResults).Select(x => (JsonNode)new JsonObject { ["tmdb"] = x.Field("id")?.DeepClone(), ["name"] = x.Field("name").TextOr(), ["year"] = string.Concat(x.Field("first_air_date").TextOr().EnumerateRunes().Take(4)), ["overview"] = x.Field("overview").TextOr() })]) });
    }

    private static async Task<IResult> ChooseShowAsync(HttpContext context, AdminCaller admin, CatalogSession catalog, string id)
    {
        (ItemRow item, MediaLibrary library, Tmdb tmdb, string posters) = ShowTarget(catalog, id);
        RequestBody body = (await RequestBody.BindAsync(context))!;
        bool unpin = body.Has("tmdb") && body["tmdb"] is null;
        Match found = unpin ? Match.Empty : ShowForm().Match(ScanText.Strip(body.Has("tmdb") ? Values.Show(body["tmdb"]) : string.Empty));

        if (!unpin && !found.Success)
            throw new HttpError(400, "tmdb doit être l'identifiant d'une série TMDB, ou l'adresse de sa fiche");

        try
        {
            if (unpin)
            {
                if (Shows.Unpin(tmdb, posters, catalog.Connection, library, item) is null)
                    throw new HttpError(404, "TMDB ne trouve pas cette série sans choix manuel : la fiche choisie est gardée");
            }
            else
            {
                Shows.Choose(tmdb, posters, catalog.Connection, library, item, BigInteger.Parse(found.Groups[1].Value, CultureInfo.InvariantCulture));
            }
        }
        catch (Exception e) when (e is WebError or TmdbAuthError)
        {
            throw TmdbFailure(e);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            throw new HttpError(500, $"affiche impossible à écrire : {e.Message}");
        }

        return Reply.Ok();
    }

    private static HttpError MusicBrainzFailure(WebError e) => new(502, $"MusicBrainz : {e.Message}");

    private static IResult SearchArtist(AdminCaller admin, CatalogSession catalog, QueryValues query, string library, string id)
    {
        ArtistEndpoints.AlbumsOf(catalog, library, id);
        string wanted = ScanText.Strip(query.Text("q"));

        if (wanted.Length == 0 || ScanText.Length(wanted) > MusicBrainzQueryMax)
            throw new HttpError(400, $"q : de 1 à {MusicBrainzQueryMax} caractères");

        JsonArray found;

        try
        {
            found = new MusicBrainz(catalog.Config).SearchArtists(wanted, MusicBrainzResults);
        }
        catch (WebError e)
        {
            throw MusicBrainzFailure(e);
        }

        return Reply.Json(new JsonObject { ["results"] = new JsonArray([.. found.Take(MusicBrainzResults).Select(x => (JsonNode)new JsonObject { ["mbid"] = Or(x, "id", ""), ["name"] = Or(x, "name", ""), ["type"] = Or(x, "type", ""), ["country"] = Or(x, "country", ""), ["disambiguation"] = Or(x, "disambiguation", ""), ["score"] = Or(x, "score", 0) })]) });
    }

    /// <summary>`x.get(name, fallback)` : la valeur telle quelle quand le champ est là, même nulle.</summary>
    private static JsonNode? Or(JsonNode? x, string name, JsonNode fallback) => x is JsonObject found && found.ContainsKey(name) ? found[name]?.DeepClone() : fallback;

    private static async Task<IResult> ChooseArtistAsync(HttpContext context, AdminCaller admin, CatalogSession catalog, string library, string id)
    {
        ArtistEndpoints.AlbumsOf(catalog, library, id);
        RequestBody body = (await RequestBody.BindAsync(context))!;
        (JsonObject changes, List<string> resets) = ([], []);

        if (body.Has("mbid") && body["mbid"] is null)
        {
            resets.Add("mbid");
        }
        else
        {
            string mbid = ArtistEdits.Mbid(body["mbid"]);

            try
            {
                Artists.Choose(catalog.Config, catalog.Connection, mbid);
            }
            catch (WebError e)
            {
                throw MusicBrainzFailure(e);
            }

            changes["mbid"] = mbid;
        }

        JsonObject kept;

        lock (ArtistEdits.Writing)
            kept = ArtistEdits.Save(catalog.Connection, library, id, changes, resets);

        return Reply.Json(new EditedAnswer(true, ArtistEdits.Listed(kept)));
    }

    [GeneratedRegex(@"\A(?:https?://(?:www\.)?themoviedb\.org/tv/)?([0-9]+)(?:[-/?#].*)?\z", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex ShowForm();
}
