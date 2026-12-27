using System.Text.Json;
using System.Text.Json.Serialization;
using MediaHub.Contract;
using MediaHub.Data;
using MediaHub.Http;
using static System.Text.Json.Serialization.JsonIgnoreCondition;

namespace MediaHub.Catalog;

/// <summary>Ce qu'une personne a réalisé ou joué. Un nom connu seulement d'une bibliothèque que le compte ne voit pas répond comme un inconnu.</summary>
public static class PersonEndpoints
{
    /// <summary>Un champ de la fiche et son nom chez TMDB.</summary>
    private static readonly (string Field, string Source)[] SheetFields = [("biography", "biography"), ("department", "known_for_department"), ("birthday", "birthday"), ("deathday", "deathday"), ("place_of_birth", "place_of_birth")];

    public static void MapPerson(this IEndpointRouteBuilder routes) => routes.MapMethods("/api/person", ["GET", "HEAD"], Person)
                                                                             .Describe("Ce qu'une personne a réalisé ou joué", "Un nom inconnu répond 200, sans résultat.")
                                                                             .Query("name", "Le nom complet, sans égard aux accents ni à la casse.")
                                                                             .Gives<PersonPage>()
                                                                             .Refuses(400);

    private static IResult Person(CatalogSession catalog, QueryValues query)
    {
        string name = query.Text("name");

        if (CaseFolding.Length(name) > PeopleIndex.MaxNameLength)
            throw new HttpError(400, $"nom trop long ({PeopleIndex.MaxNameLength} caractères au plus)");

        if (string.IsNullOrWhiteSpace(name))
            throw new HttpError(400, "nom attendu : /api/person?name=<nom>");

        IReadOnlyList<MediaLibrary> libraries = catalog.Caller.VisibleLibraries;
        HashSet<string> visible = [.. libraries.Select(x => x.Id)];
        Person? person = catalog.People.Find(name);
        string? spelling = person?.Spelling(visible);

        if (spelling is null)
            return Reply.Json(new PersonPage(CaseFolding.Squeeze(name), new Roles(0, 0), [], false));

        var rows = catalog.Items(person!.Directed.Union(person.Played)).Where(x => visible.Contains(x.Library)).ToDictionary(x => x.Id);
        List<LibraryItems> results = [.. libraries.Select(x => LibraryItems.Of(catalog.Describe(x), [.. Newest(rows.Values.Where(y => y.Library == x.Id)).Select(y => catalog.Card(y))])).Where(x => x.Items.Count > 0)];
        long? tmdb = person.TmdbId(visible);
        JsonElement known = tmdb is null ? default : catalog.Connection.GetElement($"personinfo:{tmdb}");
        List<MissingFilm> missing = known.Get("films").IsSet() ? Missing(known.Get("films"), OwnedFilms.In(catalog.Connection, libraries)) : [];

        return Reply.Json(new PersonPage(spelling, new Roles(person.Directed.Count(rows.ContainsKey), person.Played.Count(rows.ContainsKey)), results, tmdb is not null && catalog.Config.HasTmdbKey)
        {
            Missing = missing.Count > 0 ? catalog.Marked(missing) : null,
            Info = known.Get("info").ValueKind == JsonValueKind.Object ? Sheet(catalog, tmdb!.Value, known.Get("info")) : null
        });
    }

    private static IEnumerable<ItemRow> Newest(IEnumerable<ItemRow> rows) => rows.OrderByDescending(x => x.Year, StringComparer.Ordinal).ThenBy(x => x.Sort, StringComparer.Ordinal).ThenBy(x => x.Id, StringComparer.Ordinal);

    /// <summary>Les films de sa filmographie que la médiathèque n'a pas, numérotés dans cette liste.</summary>
    private static List<MissingFilm> Missing(JsonElement films, HashSet<long> owned) => [.. films.Items().Where(x => x.Get("tmdb").Integer() is long id && !owned.Contains(id)).Select((x, i) => MissingFilms.Describe(x.Get("tmdb").Integer()!.Value, i + 1, x) with { Role = x.Text("role") })];

    /// <summary>La fiche gardée de TMDB, corrigée champ par champ par l'administrateur.</summary>
    public static Dictionary<string, object> Sheet(CatalogSession catalog, long tmdb, JsonElement info)
    {
        JsonElement edits = catalog.Connection.GetElement($"personedit:{tmdb}");
        Dictionary<string, object> sheet = SheetFields.ToDictionary(x => x.Field, x => (object)(edits.Text(x.Field) is { Length: > 0 } edited ? edited : info.Text(x.Source)));
        bool hasOwnPhoto = new[] { ".jpg", ".png", ".webp" }.Any(x => File.Exists(Path.Combine(catalog.Config.Data, "people", $"{tmdb}{x}")));
        sheet["photo"] = hasOwnPhoto || File.Exists(Path.Combine(catalog.Config.Data, "tmdb", $"person-{tmdb}.jpg"));
        sheet["own_photo"] = hasOwnPhoto;
        sheet["tmdb"] = tmdb;

        return sheet;
    }

    private sealed record Roles(int Director, int Actor);

    /// <summary>`Enrichable` : chercher ses films manquants a un sens, son identifiant est unique et le serveur a une clé TMDB.</summary>
    private sealed record PersonPage(string Name, Roles Roles, IReadOnlyList<LibraryItems> Results, bool Enrichable)
    {
        [JsonIgnore(Condition = WhenWritingNull)] public IReadOnlyList<MissingFilm>? Missing { get; init; }
        [JsonIgnore(Condition = WhenWritingNull)] [Shapes(typeof(PersonSheet))] public Dictionary<string, object>? Info { get; init; }
    }
}
