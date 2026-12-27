using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using MediaHub.Contract;
using MediaHub.Data;
using MediaHub.Http;
using MediaHub.Playback;

namespace MediaHub.Catalog;

/// <summary>La fiche d'un film, d'une série, d'un album ou d'une série de livres, et les caractéristiques d'un fichier.</summary>
public static partial class ItemEndpoints
{
    /// <summary>Ce que la fiche reprend tel quel des étiquettes, quand elles le disent.</summary>
    private static readonly string[] MetaKeys = ["directors", "writers", "actors", "artist", "artist_id", "artist_mbids", "label", "catalog", "formats", "authors", "publisher", "section", "collection", "status", "episodes_total", "seasons_total", "tmdb", "missing", "unit", "units", "years", "discs", "disc_titles", "release_types", "season_summaries", "doubts"];

    public static void MapItem(this IEndpointRouteBuilder routes)
    {
        routes.MapMethods(@"/api/item/{id:regex(^\w+$)}", ["GET", "HEAD"], Item)
              .Describe("La fiche d'un film, d'une série, d'un album ou d'une série de livres")
              .Gives<ItemPage>()
              .Refuses(403, 404);

        routes.MapMethods(@"/api/entry/{id:regex(^\w+$)}", ["GET", "HEAD"], Entry)
              .Describe("Les caractéristiques d'un fichier")
              .Gives<EntryDetails>()
              .Refuses(403, 404);
    }

    private static IResult Item(CatalogSession catalog, string id)
    {
        ItemRow tagged = catalog.Item(id);
        MediaLibrary library = catalog.Library(tagged.Library);
        ItemRow item = library.Kind == "music" ? tagged.Renamed(Corrections.NamesOf(catalog.Connection, library.Id)) : tagged;
        List<EntryRow> entries = catalog.Entries(id);
        Dictionary<string, ProgressRow> progress = catalog.ProgressIn(id);
        var badges = new VideoBadgeReader(catalog.Config);
        List<(EntryRow Entry, VideoBadges? Badges)> files = [.. entries.Select(x => (x, badges.Read(x)))];
        var sheet = (JsonObject)ToNode(catalog.Card(item, false, false));

        sheet["library"] = ToNode(catalog.Describe(library));
        sheet["summary"] = item.Summary;
        sheet["tagged"] = item.Meta.Get("tagged").IsSet();
        sheet["resume"] = ResumeTarget(entries, progress);

        foreach (string key in MetaKeys)
            if (IsWorthShowing(item.Meta.Get(key)))
                sheet[key] = JsonNode.Parse(item.Meta.Get(key).GetRawText());

        if (LinkOf(item) is Link link)
            sheet["links"] = ToNode(new[] { link });

        switch (item.Type)
        {
            case "show":
                AddSeasons(catalog, sheet, item, files);
                break;
            case "movie":
                AddSagas(catalog, sheet, item);
                break;
            case "album":
                sheet["tracks_total"] = entries.Count;

                if (catalog.Caller.IsAdmin)
                    sheet["edited"] = ToNode(Corrections.AlbumFields(catalog.Connection, tagged));

                break;
        }

        List<EntryCard> cards = [.. files.Select(x => CatalogSession.Card(x.Entry, progress.GetValueOrDefault(x.Entry.Id), x.Badges))];

        // Une piste créditée du nom des étiquettes prend le nom corrigé ; « X feat. Y » reste.
        sheet["entries"] = ToNode(item.Type == "album" && item.Group.Length > 0 ? cards.Select(x => x.Artist == tagged.Group ? x with { Artist = item.Group } : x) : cards);

        return Reply.Json(sheet);
    }

    /// <summary>Ce que la base sait d'un fichier : jamais de lecture du disque, jamais de chemin, le nom seul.</summary>
    private static IResult Entry(CatalogSession catalog, ProbeCache probes, string id)
    {
        EntryRow entry = catalog.Connection.One("SELECT * FROM entries WHERE id=@1", EntryRow.Read, id) ?? throw new HttpError(404, "fichier inconnu");
        catalog.Caller.RequireView(entry.Library);
        string name = entry.Path.Replace('\\', '/').Split('/')[^1];
        JsonElement probe = JsonRead.Parse(probes.TextOf(entry));
        var sheet = (JsonObject)ToNode(new { entry.Id, Item = entry.ItemId, entry.Kind, Name = name, entry.Size, entry.Duration, Format = entry.Meta.Text("format") is { Length: > 0 } format ? format : name.Split('.')[^1].ToLowerInvariant() });

        if (probe.Get("container").ValueKind == JsonValueKind.Undefined)
            return Reply.Json(sheet);

        foreach (string key in new[] { "container", "bitrate", "video", "audio", "subs" })
            if (probe.Get(key) is { ValueKind: not JsonValueKind.Undefined } value)
                sheet[key] = JsonNode.Parse(value.GetRawText());

        if (ProbeSummary.Parse(probes.TextOf(entry))?.For(name).Container == "webm")
            sheet["container"] = "webm";

        foreach (string key in new[] { "audio", "subs" })
            if (sheet.ContainsKey(key))
                foreach (JsonObject track in (sheet[key] as JsonArray ?? []).OfType<JsonObject>())
                    track["lang"] = RequestBody.AsText(track["lang"]) is string language ? VideoBadgeReader.LanguageCode(language) is { Length: > 0 } code ? code : language : "";

        return Reply.Json(sheet);
    }

    private static JsonNode ToNode<T>(T value) => JsonSerializer.SerializeToNode(value, Reply.Options)!;

    /// <summary>Tout sauf l'absence, null, un texte vide et une liste vide ; 0 et faux se montrent.</summary>
    private static bool IsWorthShowing(JsonElement value) => value.ValueKind switch
    {
        JsonValueKind.Undefined or JsonValueKind.Null => false,
        JsonValueKind.String or JsonValueKind.Array => value.IsSet(),
        _ => true
    };

    /// <summary>Le fichier à proposer : le dernier entamé, sinon le premier non vu, sinon le premier.</summary>
    private static string? ResumeTarget(List<EntryRow> entries, Dictionary<string, ProgressRow> progress)
    {
        EntryRow? started = entries.Where(x => progress.GetValueOrDefault(x.Id) is { Done: false, Position: > 0 }).MaxBy(x => progress[x.Id].Updated);

        return (started ?? entries.Find(x => progress.GetValueOrDefault(x.Id) is not { Done: true }) ?? entries.FirstOrDefault())?.Id;
    }

    /// <summary>La fiche TMDB d'un film ou d'une série, ou la sortie MusicBrainz d'un album, quand les étiquettes en donnent l'identifiant.</summary>
    private static Link? LinkOf(ItemRow item)
    {
        if (item.Type == "album")
            return MbidForm().IsMatch(item.Meta.Text("mbid")) ? new Link("MusicBrainz", $"https://musicbrainz.org/release/{item.Meta.Text("mbid")}") : null;

        JsonElement tag = item.Meta.Get("tmdb").IsSet() ? item.Meta.Get("tmdb") : item.Meta.Get("tmdb_pinned");

        if (item.Type is not ("movie" or "show") || TmdbForm().Match(tag.Loose().Trim()) is not { Success: true } found)
            return null;

        string kind = found.Groups[1].Success ? found.Groups[1].Value.ToLowerInvariant() : item.Type == "movie" ? "movie" : "tv";

        return new Link("TMDB", $"https://www.themoviedb.org/{kind}/{found.Groups[2].Value}");
    }

    private static void AddSeasons(CatalogSession catalog, JsonObject sheet, ItemRow show, IEnumerable<(EntryRow Entry, VideoBadges? Badges)> files)
    {
        sheet["seasons"] = show.Meta.Get("seasons") is { ValueKind: not JsonValueKind.Undefined } seasons ? JsonNode.Parse(seasons.GetRawText()) : new JsonArray();

        if (catalog.Connection.GetElement($"tmdb-pin:{show.Id}").IsSet())
            sheet["pinned"] = true;                    // la fiche TMDB a été choisie à la main

        var badges = files.Where(x => x.Entry.Season is not null && x.Badges is not null).GroupBy(x => x.Entry.Season!.Value.ToString(), x => x.Badges!).ToDictionary(x => x.Key, x => VideoBadgeReader.OfSeason([.. x]));

        if (badges.Count > 0)
            sheet["season_badges"] = ToNode(badges);
    }

    /// <summary>Les sagas d'un film : celle de l'étiquette (`saga`, gardée pour les clients d'avant `sagas`), puis celles composées à la main.</summary>
    private static void AddSagas(CatalogSession catalog, JsonObject sheet, ItemRow item)
    {
        List<ItemRow> movies = catalog.Movies(item.Library);
        SagaFile.Content file = catalog.Sagas.Read();
        List<OwnedSaga> custom = SagaGroups.Owned(file.Sagas, movies);
        MissingFilms info = catalog.MissingFilms();
        List<FilmSaga> sagas = [];

        if (item.Group.Length > 0)
        {
            List<ItemRow> tagged = [.. SagaGroups.ByRelease(movies.Where(x => x.Group == item.Group))];
            (Dictionary<string, long>? ranks, List<MissingFilm> missing) = info.OfCollection(item.Group, tagged, file.Ignored);
            List<ItemCard> films = [.. (ranks is null ? tagged : tagged.OrderBy(x => ranks[x.Id]).AsEnumerable()).Select((x, i) => catalog.Card(x) with { Part = ranks?[x.Id] ?? i + 1 })];
            sheet["saga"] = ToNode(films);

            if (custom.All(x => x.Name != item.Group))
                sagas.Add(new FilmSaga(item.Group, films, missing));
        }

        HashSet<long> owned = [.. movies.Select(x => x.TmdbFilm).OfType<long>()];
        sagas.AddRange(custom.Where(x => x.Films.Any(y => y.Film.Id == item.Id)).Select(x => new FilmSaga(x.Name, [.. x.Films.Select(y => catalog.Card(y.Film) with { Part = y.Rank })], info.OfList(x.Listed, owned))));
        sagas = [.. sagas.Where(x => x.Films.Count + x.Missing!.Count > 1).Select(x => x with { Missing = x.Missing!.Count > 0 ? catalog.Marked(x.Missing) : null })];

        if (sagas.Count > 0)
            sheet["sagas"] = ToNode(sagas);
    }

    [GeneratedRegex(@"\A(?:(movie|tv)/)?([0-9]+)\z", RegexOptions.IgnoreCase)]
    private static partial Regex TmdbForm();

    [GeneratedRegex(@"\A[0-9a-f]{8}(?:-[0-9a-f]{4}){3}-[0-9a-f]{12}\z", RegexOptions.IgnoreCase)]
    private static partial Regex MbidForm();
}

/// <summary>Une saga d'un film : ce que la médiathèque en a, et ce qui lui manque.</summary>
public sealed record FilmSaga(string Name, List<ItemCard> Films, [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] List<MissingFilm>? Missing);
