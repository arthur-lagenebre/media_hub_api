using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using MediaHub.Accounts;
using MediaHub.Contract;
using MediaHub.Data;
using MediaHub.Http;
using MediaHub.Media;
using MediaHub.Scan;
using Microsoft.Data.Sqlite;

namespace MediaHub.Catalog;

/// <summary>Ce que l'administrateur corrige dans le hub, sans rien écrire dans la médiathèque : la fiche d'un artiste, ses liens et sa photo ; un album et son affiche ; la fiche et la photo d'une personne.</summary>
public static partial class CorrectionEndpoints
{
    private const int LinkUrlMax = 2000, LinkLabelMax = 80;
    private const string Artist = @"/api/artist/{library:regex(^[\w-]+$)}/{id:regex(^\w+$)}";
    private const string Person = "/api/person/{ident:regex(^[0-9]{{1,9}}$)}";

    private static readonly string[] PosterTypes = ["movie", "show", "album"];

    /// <summary>Un champ de la fiche d'une personne : le champ de TMDB qu'il corrige, sa longueur au plus, son nom dans les messages, « trop long » accordé.</summary>
    private static readonly (string Field, string Source, int Limit, string Label, string TooLong)[] PersonFields = [("biography", "biography", 10000, "biographie", "trop longue"), ("department", "known_for_department", 80, "métier", "trop long"), ("birthday", "birthday", 10, "date de naissance", "trop longue"), ("deathday", "deathday", 10, "date de décès", "trop longue"), ("place_of_birth", "place_of_birth", 200, "lieu de naissance", "trop long")];

    private static readonly Lock LinksWriting = new();
    private static readonly Lock PersonWriting = new();

    public static void MapCorrections(this IEndpointRouteBuilder routes)
    {
        routes.MapPost($"{Artist}/edit", ArtistEditAsync)
              .Describe("Corriger la fiche d'un artiste")
              .Takes<ArtistEdit>()
              .Gives<EditedAnswer>()
              .Refuses(400, 404);

        routes.MapPost($"{Artist}/links", LinkAddAsync)
              .Describe("Ajouter un lien à la fiche d'un artiste")
              .Takes<LinkAddition>()
              .Gives<LinksAnswer>()
              .Refuses(400, 404);

        routes.MapPost($"{Artist}/links/remove", LinkRemoveAsync)
              .Describe("Retirer un lien de la fiche d'un artiste")
              .Takes<LinkRemoval>()
              .Gives<LinksAnswer>()
              .Refuses(400, 404);

        routes.MapPost($"{Artist}/photo", ArtistPhotoAsync)
              .Describe("Envoyer la photo d'un artiste", "JPEG, PNG ou WebP, 10 Mo au plus.")
              .Query("crop", "Le cadre à garder, `x,y,largeur,hauteur` en fractions de l'image.")
              .TakesFile("image/*")
              .Gives<OkAnswer>()
              .Refuses(400, 404, 413, 415, 500, 501);

        routes.MapPost($"{Artist}/photo/crop", ArtistCropAsync)
              .Describe("Recadrer la photo d'un artiste")
              .Takes<CropFrame>()
              .Gives<OkAnswer>()
              .Refuses(400, 404, 415, 500, 501);

        routes.MapMethods(@"/img/artist/{library:regex(^[\w-]+$)}/{id:regex(^\w+$)}", ["GET", "HEAD"], ArtistImageAsync)
              .Describe("La photo d'un artiste")
              .GivesImage()
              .Refuses(403, 404);

        routes.MapMethods(@"/img/wanted/{library:regex(^[\w-]+$)}/{id:regex(^\w+$)}/{key:regex(^[\w-]+$)}", ["GET", "HEAD"], WantedImageAsync)
              .Describe("La pochette d'un album qui manque à un artiste")
              .GivesImage()
              .Refuses(403, 404);

        routes.MapPost(@"/api/item/{id:regex(^\w+$)}/edit", ItemEditAsync)
              .Describe("Corriger un album")
              .Takes<AlbumEdit>()
              .Gives<EditedAnswer>()
              .Refuses(400, 404);

        routes.MapPost(@"/api/item/{id:regex(^\w+$)}/poster", ItemPosterAsync)
              .Describe("Changer l'affiche d'un film ou d'une série, ou la pochette d'un album", "JPEG, PNG ou WebP, 10 Mo au plus.")
              .TakesFile("image/*")
              .Gives<OkAnswer>()
              .Refuses(400, 404, 413, 415, 501);

        routes.MapPost($"{Person}/sheet", PersonSheetAsync)
              .Describe("Corriger la fiche d'une personne")
              .Takes<PersonSheetEdit>()
              .Gives<PersonSheetAnswer>()
              .Refuses(400, 404);

        routes.MapPost($"{Person}/photo", PersonPhotoAsync)
              .Describe("Envoyer la photo d'une personne", "JPEG, PNG ou WebP, 10 Mo au plus.")
              .Query("crop", "Le cadre à garder, `x,y,largeur,hauteur` en fractions de l'image.")
              .TakesFile("image/*")
              .Gives<OkAnswer>()
              .Refuses(400, 404, 413, 415, 500, 501);

        routes.MapPost($"{Person}/photo/crop", PersonCropAsync)
              .Describe("Recadrer la photo d'une personne")
              .Takes<CropFrame>()
              .Gives<OkAnswer>()
              .Refuses(400, 404, 415, 500, 501);

        routes.MapPost($"{Person}/photo/remove", PersonRemoveAsync)
              .Describe("Retirer la photo envoyée d'une personne")
              .Gives<OkAnswer>()
              .Refuses(404, 500);
    }

    private static async Task<RequestBody> BodyAsync(HttpContext context) => (await RequestBody.BindAsync(context))!;

    private static async Task<IResult> ArtistEditAsync(HttpContext context, AdminCaller admin, CatalogSession catalog, string library, string id)
    {
        ArtistEndpoints.AlbumsOf(catalog, library, id);
        (JsonObject changes, List<string> resets) = ArtistEdits.ParseBody((await BodyAsync(context)).Fields);
        JsonObject kept;

        lock (ArtistEdits.Writing)
            kept = ArtistEdits.Save(catalog.Connection, library, id, changes, resets);

        return Reply.Json(new EditedAnswer(true, ArtistEdits.Listed(kept)));
    }

    /// <summary>(mbid, fiche) de la fiche montrée de l'artiste : les liens corrigés, rangés sous son mbid, suivent la fiche choisie ; 404 sans fiche.</summary>
    private static (string Mbid, JsonElement Info) LinkTarget(CatalogSession catalog, string library, string id)
    {
        (_, List<ItemRow> albums) = ArtistEndpoints.AlbumsOf(catalog, library, id);

        return ArtistEndpoints.Shown(catalog, albums, id, Corrections.OfArtist(catalog.Connection, library, id)) ?? throw new HttpError(404, "pas de fiche pour cet artiste");
    }

    private static async Task<IResult> LinkAddAsync(HttpContext context, AdminCaller admin, CatalogSession catalog, string library, string id)
    {
        (string mbid, JsonElement info) = LinkTarget(catalog, library, id);
        RequestBody body = await BodyAsync(context);
        string url = LinkUrl(body["url"]);
        string label = LinkLabel(body["label"], url);

        lock (LinksWriting)
        {
            LinkEdits edits = ArtistSheet.EditsOf(catalog.Connection, mbid);
            bool wasRemoved = edits.Removed.Contains(url);
            edits.Removed.RemoveAll(x => x == url);

            if (ArtistSheet.LinksOf(info, mbid, edits).Any(x => x.Url == url))
            {
                if (!wasRemoved)
                    throw new HttpError(400, "ce lien est déjà sur la fiche");
            }
            else
            {
                edits.Added.Add(new Link(label, url));
            }

            StoreLinks(catalog.Connection, mbid, edits);

            return Reply.Json(new LinksAnswer(ArtistSheet.LinksOf(info, mbid, edits)));
        }
    }

    private static async Task<IResult> LinkRemoveAsync(HttpContext context, AdminCaller admin, CatalogSession catalog, string library, string id)
    {
        (string mbid, JsonElement info) = LinkTarget(catalog, library, id);
        string url = RequestBody.AsText((await BodyAsync(context))["url"]) is string text && ScanText.Strip(text) is { Length: > 0 } stripped ? stripped : throw new HttpError(400, "adresse du lien manquante");

        lock (LinksWriting)
        {
            LinkEdits edits = ArtistSheet.EditsOf(catalog.Connection, mbid);

            if (!ArtistSheet.LinksOf(info, mbid, edits).Any(x => x.Url == url))
                throw new HttpError(404, "ce lien n'est pas sur la fiche");

            edits.Added.RemoveAll(x => x.Url == url);          // un lien ajouté à la main s'oublie tout simplement

            if (ArtistSheet.LinksOf(info, mbid, edits).Any(x => x.Url == url))          // encore là : c'est aussi un lien de la fiche
                edits.Removed.Add(url);

            StoreLinks(catalog.Connection, mbid, edits);

            return Reply.Json(new LinksAnswer(ArtistSheet.LinksOf(info, mbid, edits)));
        }
    }

    private static void StoreLinks(SqliteConnection connection, string mbid, LinkEdits edits)
    {
        if (edits.Removed.Count == 0 && edits.Added.Count == 0)
        {
            connection.Execute("DELETE FROM kv WHERE key=@1", $"artistlinks:{mbid}");

            return;
        }

        connection.SetValue($"artistlinks:{mbid}", new JsonObject { ["removed"] = new JsonArray([.. edits.Removed.Select(x => (JsonNode)x)]), ["added"] = new JsonArray([.. edits.Added.Select(x => (JsonNode)new JsonObject { ["label"] = x.Label, ["url"] = x.Url })]) });
    }

    /// <summary>L'adresse d'un lien à ajouter, nettoyée ; 400 si ce n'est pas une adresse web (http ou https, avec un nom d'hôte) ou si elle dépasse 2000 caractères.</summary>
    private static string LinkUrl(JsonNode? value)
    {
        if (RequestBody.AsText(value) is not string text || ScanText.Strip(text) is not { Length: > 0 } url)
            throw new HttpError(400, "adresse du lien manquante");

        if (ScanText.Length(url) > LinkUrlMax)
            throw new HttpError(400, $"adresse trop longue ({LinkUrlMax} caractères au plus)");

        bool web = WebAddress.Hostname(url, out string scheme) is { Length: > 0 } && scheme is "http" or "https";

        return web && !url.Any(x => char.IsWhiteSpace(x) || x < 33) ? url : throw new HttpError(400, "l'adresse doit être un lien web (http:// ou https://)");
    }

    /// <summary>Le libellé d'un lien : celui qu'on donne (espaces compactés), sinon le nom du site ; 400 s'il n'est pas un texte ou s'il est trop long.</summary>
    private static string LinkLabel(JsonNode? value, string url)
    {
        if (value is not null && RequestBody.AsText(value) is null)
            throw new HttpError(400, "libellé du lien invalide");

        string label = string.Join(" ", ScanText.Words(RequestBody.AsText(value) ?? string.Empty));
        label = label.Length > 0 ? label : WebAddress.HostLabel(url);

        return ScanText.Length(label) > LinkLabelMax ? throw new HttpError(400, $"libellé trop long ({LinkLabelMax} caractères au plus)") : label;
    }

    private static async Task<IResult> ArtistPhotoAsync(HttpContext context, AdminCaller admin, CatalogSession catalog, QueryValues query, string library, string id)
    {
        (MediaLibrary home, List<ItemRow> albums) = ArtistEndpoints.AlbumsOf(catalog, library, id);
        CropBox? box = PhotoConvert.OfQuery(query);
        (byte[] data, _) = await PhotoConvert.ReadAsync(context);
        await SaveArtistAsync(catalog, home, albums, id, data, box, context.RequestAborted);

        return Reply.Ok();
    }

    private static async Task<IResult> ArtistCropAsync(HttpContext context, AdminCaller admin, CatalogSession catalog, string library, string id)
    {
        (MediaLibrary home, List<ItemRow> albums) = ArtistEndpoints.AlbumsOf(catalog, library, id);
        CropBox box = PhotoConvert.OfBody(await BodyAsync(context));
        string path = ArtistEndpoints.PhotoOf(catalog, home, albums, id) ?? throw new HttpError(404, "pas de photo à recadrer");
        await SaveArtistAsync(catalog, home, albums, id, Photos.Read(path), box, context.RequestAborted);

        return Reply.Ok();
    }

    private static Task SaveArtistAsync(CatalogSession catalog, MediaLibrary home, List<ItemRow> albums, string id, byte[] data, CropBox? box, CancellationToken cancel) => Photos.SaveArtistAsync(catalog.Config, id, data, ArtistEndpoints.Home(home, albums, id), box, ArtistEndpoints.Matched(catalog, albums, id)?.Mbid ?? string.Empty, cancel);

    private static async Task ArtistImageAsync(HttpContext context, CatalogSession catalog, QueryValues query, Images images, string library, string id)
    {
        catalog.Caller.RequireView(library);
        (MediaLibrary home, List<ItemRow> albums) = ArtistEndpoints.AlbumsOf(catalog, library, id);
        string path = ArtistEndpoints.PhotoOf(catalog, home, albums, id) ?? throw new HttpError(404, "pas de photo");
        await images.SendPosterAsync(context, query, $"artist:{library}:{id}", path, "pas de photo");
    }

    private static async Task WantedImageAsync(HttpContext context, CatalogSession catalog, QueryValues query, Images images, string library, string id, string key)
    {
        catalog.Caller.RequireView(library);
        (MediaLibrary home, _) = ArtistEndpoints.AlbumsOf(catalog, library, id);
        JsonElement found = catalog.Connection.GetElement($"wanted:{library}").Get(id).Items().FirstOrDefault(x => x.Get("key").Str() == key && x.Get("cover").IsSet());
        string path = (found.Get("cover").Str() is string cover ? home.PathOf(cover) : null) ?? throw new HttpError(404, "pas de pochette");
        await images.SendPosterAsync(context, query, $"wanted:{library}:{id}:{key}", path, "pas de pochette");
    }

    /// <summary>L'item `id` quand son type est l'un de `types` ; 404 s'il n'existe pas, 400 `refusal` sinon.</summary>
    private static string AdminItem(CatalogSession catalog, string id, string[] types, string refusal) => catalog.Connection.One("SELECT type FROM items WHERE id=@1", x => x.Text("type"), id) switch
    {
        null => throw new HttpError(404, "élément inconnu"),
        string type when types.Contains(type) => id,
        _ => throw new HttpError(400, refusal)
    };

    private static async Task<IResult> ItemEditAsync(HttpContext context, AdminCaller admin, CatalogSession catalog, Images images, string id)
    {
        AdminItem(catalog, id, ["album"], "seul un album se corrige");
        (JsonObject changes, List<string> resets) = AlbumEdits.ParseBody((await BodyAsync(context)).Fields);
        string library;

        lock (AlbumEdits.Writing)          // le même verrou que le scan : la ligne est relue sous le verrou, celle d'avant peut avoir changé
        {
            JsonObject row = catalog.Connection.One("SELECT * FROM items WHERE id=@1", RowObject, id) ?? throw new HttpError(404, "élément inconnu");
            library = (string)row["lib"]!;
            AlbumEdits.Save(catalog.Connection, row, changes, resets);

            if (resets.Contains("poster"))
                images.ClearPoster(catalog.Connection, id);
        }

        List<string> edited = AlbumEdits.Listed(AlbumEdits.Kept(catalog.Connection.GetValue($"edit:{library}:{id}")));

        if (Values.Truthy(catalog.Connection.GetValue($"poster:{id}")))
            edited.Add("poster");

        return Reply.Json(new EditedAnswer(true, edited));
    }

    private static async Task<IResult> ItemPosterAsync(HttpContext context, AdminCaller admin, CatalogSession catalog, Images images, string id)
    {
        AdminItem(catalog, id, PosterTypes, "seuls un film, une série ou un album ont une affiche à changer");
        (byte[] data, string extension) = await PhotoConvert.ReadAsync(context);

        if (extension == ".webp")
            (data, extension) = (await PhotoConvert.ToJpegAsync(catalog.Config.Ffmpeg, data, context.RequestAborted), ".jpg");

        images.SetPoster(catalog.Connection, id, data, extension);

        return Reply.Ok();
    }

    /// <summary>Une ligne lue telle quelle, colonne par colonne.</summary>
    private static JsonObject RowObject(SqliteDataReader row)
    {
        JsonObject found = [];

        for (int i = 0; i < row.FieldCount; i++)
            found[row.GetName(i)] = row.IsDBNull(i) ? null : row.GetValue(i) switch
            {
                long number => JsonValue.Create(number),
                double real => JsonValue.Create(real),
                string text => JsonValue.Create(text),
                _ => null
            };

        return found;
    }

    /// <summary>(identifiant, fiche gardée) de la personne ; 404 quand la passe ne lui a pas fait de fiche : on corrige une fiche, on n'en crée pas.</summary>
    private static (long Tmdb, JsonElement Info) PersonTarget(CatalogSession catalog, string ident)
    {
        long tmdb = long.Parse(ident, CultureInfo.InvariantCulture);
        JsonElement info = catalog.Connection.GetElement($"personinfo:{tmdb}").Get("info");

        return info.ValueKind == JsonValueKind.Object ? (tmdb, info) : throw new HttpError(404, "pas de fiche pour cette personne : lance d'abord « Chercher ses films manquants »");
    }

    private static async Task<IResult> PersonSheetAsync(HttpContext context, AdminCaller admin, CatalogSession catalog, string ident)
    {
        (long tmdb, JsonElement info) = PersonTarget(catalog, ident);
        JsonObject body = (await BodyAsync(context)).Fields;

        lock (PersonWriting)
        {
            JsonObject edits = NewPersonEdits(info, PersonEdits(catalog.Connection, tmdb), body);
            EditRules.Store(catalog.Connection, $"personedit:{tmdb}", edits);
        }

        return Reply.Json(new PersonSheetAnswer(PersonEndpoints.Sheet(catalog, tmdb, info)));
    }

    /// <summary>Les corrections gardées pour cette personne ; ce qui est abîmé est ignoré.</summary>
    private static JsonObject PersonEdits(SqliteConnection connection, long tmdb)
    {
        JsonObject found = [];

        foreach ((string field, JsonNode? value) in connection.GetValue($"personedit:{tmdb}") as JsonObject ?? [])
            if (PersonFields.Any(x => x.Field == field) && RequestBody.AsText(value) is { Length: > 0 } text)
                found[field] = text;

        return found;
    }

    /// <summary>Les corrections après la demande : un champ envoyé vide, ou égal à ce que dit TMDB, revient à TMDB ; un champ non envoyé ne change pas. 400 pour un champ inconnu, une valeur refusée, ou une mort avant la naissance ; rien n'est alors changé.</summary>
    private static JsonObject NewPersonEdits(JsonElement info, JsonObject edits, JsonObject body)
    {
        if (body.Select(x => x.Key).Where(x => !PersonFields.Any(y => y.Field == x)).Order(ScanText.CodePointOrder).FirstOrDefault() is string unknown)
            throw new HttpError(400, $"champ inconnu : {unknown}");

        foreach ((string field, JsonNode? value) in body)
        {
            (string Field, string Source, int Limit, string Label, string TooLong) rule = PersonFields.First(x => x.Field == field);

            if (RequestBody.AsText(value) is not string raw)
                throw new HttpError(400, $"{rule.Label} : texte attendu");

            string text = ScanText.Strip(raw);

            if (ScanText.Length(text) > rule.Limit)
                throw new HttpError(400, $"{rule.Label} {rule.TooLong} ({rule.Limit} caractères au plus)");

            if (text.Length > 0 && field is "birthday" or "deathday" && !IsoDate(text))
                throw new HttpError(400, $"{rule.Label} invalide : AAAA-MM-JJ attendu");

            if (text.Length > 0 && text != info.Text(rule.Source))
                edits[field] = text;
            else
                edits.Remove(field);
        }

        string birthday = Shown(edits, info, "birthday", "birthday"), deathday = Shown(edits, info, "deathday", "deathday");

        return birthday.Length > 0 && deathday.Length > 0 && ScanText.CodePointOrder.Compare(deathday, birthday) < 0 ? throw new HttpError(400, "la date de décès précède la date de naissance") : edits;
    }

    private static string Shown(JsonObject edits, JsonElement info, string field, string source) => RequestBody.AsText(edits[field]) is { Length: > 0 } edited ? edited : info.Text(source);

    private static bool IsoDate(string text) => IsoForm().IsMatch(text) && DateOnly.TryParseExact(text, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out _);

    private static async Task<IResult> PersonPhotoAsync(HttpContext context, AdminCaller admin, CatalogSession catalog, QueryValues query, string ident)
    {
        (long tmdb, _) = PersonTarget(catalog, ident);
        CropBox? box = PhotoConvert.OfQuery(query);
        (byte[] data, _) = await PhotoConvert.ReadAsync(context);
        await Photos.SavePersonAsync(catalog.Config, tmdb, data, box, context.RequestAborted);

        return Reply.Ok();
    }

    private static async Task<IResult> PersonCropAsync(HttpContext context, AdminCaller admin, CatalogSession catalog, string ident)
    {
        (long tmdb, _) = PersonTarget(catalog, ident);
        CropBox box = PhotoConvert.OfBody(await BodyAsync(context));
        string path = Photos.OfPerson(catalog.Config, tmdb) ?? throw new HttpError(404, "pas de photo à recadrer");
        await Photos.SavePersonAsync(catalog.Config, tmdb, Photos.Read(path), box, context.RequestAborted);

        return Reply.Ok();
    }

    private static async Task<IResult> PersonRemoveAsync(HttpContext context, AdminCaller admin, CatalogSession catalog, string ident)
    {
        (long tmdb, _) = PersonTarget(catalog, ident);
        await BodyAsync(context);          // rien à y lire, mais le corps est lu
        string own = Photos.OwnOfPerson(catalog.Config, tmdb) ?? throw new HttpError(404, "pas de photo envoyée");

        try
        {
            File.Delete(own);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            throw new HttpError(500, $"photo non retirée : {e.Message}");
        }

        return Reply.Ok();
    }

    [GeneratedRegex(@"\A[0-9]{4}-[0-9]{2}-[0-9]{2}\z")]
    private static partial Regex IsoForm();
}
