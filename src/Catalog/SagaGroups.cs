using MediaHub.Data;

namespace MediaHub.Catalog;

public sealed record RankedFilm(ItemRow Film, long Rank);

/// <summary>Une saga composée à la main dont la bibliothèque a au moins un film ; les versions d'un même film ont le même rang.</summary>
public sealed record OwnedSaga(string Name, IReadOnlyList<long> Listed, IReadOnlyList<RankedFilm> Films);

/// <summary>Ranger les films d'une bibliothèque par saga. Une saga composée à la main remplace celle de l'étiquette qui porte le même nom.</summary>
public static class SagaGroups
{
    /// <summary>L'ordre d'une saga : la date de sortie. Le numéro posé sur le disque peut être celui d'un dossier de rangement, il ne départage que deux films du même jour.</summary>
    public static IOrderedEnumerable<ItemRow> ByRelease(IEnumerable<ItemRow> films) => films.OrderBy(x => x.ReleaseDate.Length > 0 ? x.ReleaseDate : "9999", StringComparer.Ordinal)
                                                                                           .ThenBy(x => x.Meta.Get("part").Number() ?? double.MaxValue)
                                                                                           .ThenBy(x => x.Sort, StringComparer.Ordinal)
                                                                                           .ThenBy(x => x.Id, StringComparer.Ordinal);

    /// <summary>Chaque film par identifiant TMDB, toutes versions comprises, dans un ordre qui ne dépend pas de la base.</summary>
    public static ILookup<long, ItemRow> Versions(IEnumerable<ItemRow> films) => films.Where(x => x.TmdbFilm is not null).OrderBy(x => x.Sort, StringComparer.Ordinal).ThenBy(x => x.Id, StringComparer.Ordinal).ToLookup(x => x.TmdbFilm!.Value);

    public static List<OwnedSaga> Owned(IReadOnlyList<Saga> sagas, IEnumerable<ItemRow> films)
    {
        ILookup<long, ItemRow> versions = Versions(films);

        return [.. sagas.Select(x => new OwnedSaga(x.Name, x.Films, [.. x.Films.SelectMany((film, i) => versions[film].Select(row => new RankedFilm(row, i + 1)))])).Where(x => x.Films.Count > 0)];
    }

    /// <summary>La grille : les films d'une même saga (deux au moins) deviennent une vignette, les autres restent seuls. Un film de plusieurs sagas n'est rangé que dans la première, mais figure dans chacune ; une saga où aucun film n'est rangé disparaît.</summary>
    public static List<GridRow> Collapse(IReadOnlyList<ItemRow> rows, IReadOnlyList<OwnedSaga> custom)
    {
        HashSet<string> replaced = [.. custom.Select(x => x.Name)];
        List<(string Name, List<ItemRow> Films)> sagas = [.. custom.Where(x => x.Films.Count > 1).Select(x => (x.Name, x.Films.Select(y => y.Film).ToList()))];
        sagas.AddRange(rows.Where(x => x.Type == "movie" && x.Group.Length > 0 && !replaced.Contains(x.Group)).GroupBy(x => x.Group).Where(x => x.Count() > 1).Select(x => (x.Key, ByRelease(x).ToList())));
        Dictionary<string, string> home = [];

        foreach ((string name, List<ItemRow> films) in sagas)
            foreach (ItemRow film in films)
                home.TryAdd(film.Id, name);

        return [.. rows.Where(x => !home.ContainsKey(x.Id)), .. sagas.Where(x => x.Films.Any(y => home[y.Id] == x.Name)).Select(x => SagaRow.Of(x.Name, x.Films))];
    }
}
