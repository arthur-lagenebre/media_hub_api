using System.Globalization;
using System.Text.Json;
using MediaHub.Data;

namespace MediaHub.Catalog;

/// <summary>Ce que l'enrichissement TMDB a gardé des sagas (clé `sagainfo`) : la description de leurs films, et l'ordre de chaque collection.</summary>
public sealed class MissingFilms(JsonElement info)
{
    private readonly JsonElement _films = info.Get("films");
    private readonly JsonElement _collections = info.Get("collections");

    /// <summary>La description d'un film ; un élément indéfini si TMDB n'a pas été interrogé à son sujet.</summary>
    public JsonElement Film(long tmdb) => _films.Get(tmdb.ToString(CultureInfo.InvariantCulture));

    public static MissingFilm Describe(long tmdb, long rank, JsonElement film) => new(tmdb, film.Text("title"), film.Get("year").Loose(), rank, film.Get("poster").IsSet() ? Urls.Film(tmdb) : "");

    /// <summary>Les films d'une saga composée à la main qu'on n'a pas ; un film pas encore sorti y figure, marqué `coming`.</summary>
    public List<MissingFilm> OfList(IReadOnlyList<long> films, IReadOnlySet<long> owned)
    {
        List<MissingFilm> missing = [];

        for (int i = 0; i < films.Count; i++)
            if (!owned.Contains(films[i]) && Film(films[i]) is { ValueKind: JsonValueKind.Object } film)
                missing.Add(Describe(films[i], i + 1, film) with { Coming = IsReleased(film) ? null : true });

        return missing;
    }

    /// <summary>Le rang de chaque film d'une saga de l'étiquette dans la collection TMDB, et les films déjà sortis qui lui manquent. Les rangs sont null quand la collection est inconnue ou ne contient pas tous nos films : le nom désigne alors peut-être deux sagas.</summary>
    public (Dictionary<string, long>? Ranks, List<MissingFilm> Missing) OfCollection(string name, IReadOnlyCollection<ItemRow> members, IReadOnlyCollection<long> ignored)
    {
        List<long> films = [.. _collections.Get(name).Get("films").Items().Select(x => x.Integer()).OfType<long>()];

        if (!_collections.Get(name).IsSet())
            return (null, []);

        ILookup<long?, ItemRow> versions = members.ToLookup(x => x.TmdbFilm);
        Dictionary<string, long> ranks = [];
        List<MissingFilm> missing = [];

        for (int i = 0; i < films.Count; i++)
        {
            foreach (ItemRow version in versions[films[i]])
                ranks[version.Id] = i + 1;

            if (!versions.Contains(films[i]) && !ignored.Contains(films[i]) && Film(films[i]) is { ValueKind: JsonValueKind.Object } film && IsReleased(film))
                missing.Add(Describe(films[i], i + 1, film) with { Ignorable = true });
        }

        return ranks.Count == members.Count ? (ranks, missing) : (null, []);
    }

    /// <summary>Un film annoncé, ou sans date, ne manque encore à personne.</summary>
    private static bool IsReleased(JsonElement film) => film.Text("date") is { Length: > 0 } date && string.CompareOrdinal(date.Length > 10 ? date[..10] : date, Today.Iso) <= 0;
}

/// <summary>Le jour, qui décide des sorties et de l'ordre tiré au sort chaque matin.</summary>
public static class Today
{
    public static string Iso => DateTime.Today.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
}
