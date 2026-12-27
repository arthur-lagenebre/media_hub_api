using System.Text.Json;
using MediaHub.Data;

namespace MediaHub.Catalog;

/// <summary>Une personne des étiquettes. Graphies, titres et identifiants se comptent par bibliothèque : on ne dit d'elle que ce que le compte peut voir.</summary>
public sealed class Person
{
    public Dictionary<string, Dictionary<string, int>> Names { get; } = [];
    public Dictionary<string, int> Titles { get; } = [];
    public Dictionary<string, HashSet<long>> TmdbIds { get; } = [];
    public List<string> Directed { get; } = [];
    public List<string> Played { get; } = [];

    /// <summary>La graphie la plus fréquente dans ces bibliothèques ; null si la personne n'y est pas.</summary>
    public string? Spelling(IReadOnlyCollection<string> libraries) => libraries.Where(Names.ContainsKey)
                                                                              .SelectMany(x => Names[x])
                                                                              .GroupBy(x => x.Key, x => x.Value)
                                                                              .OrderByDescending(x => x.Sum())
                                                                              .ThenBy(x => x.Key, StringComparer.Ordinal)
                                                                              .FirstOrDefault()?.Key;

    /// <summary>L'identifiant TMDB, quand ces bibliothèques n'en disent qu'un ; avec deux, ce sont des homonymes.</summary>
    public long? TmdbId(IReadOnlyCollection<string> libraries) => libraries.Where(TmdbIds.ContainsKey).SelectMany(x => TmdbIds[x]).Distinct().Take(2).ToArray() is [long id] ? id : null;
}

/// <summary>Qui a réalisé ou joué dans quoi, d'après les étiquettes des films et des séries. Deux personnes de même nom n'en font qu'une.</summary>
public sealed class PeopleIndex
{
    public const int MaxNameLength = 200;

    private const int MaxHits = 8;

    private readonly Dictionary<string, Person> _people = [];

    public PeopleIndex(IEnumerable<ItemRow> items)
    {
        foreach (ItemRow item in items)
            Add(item);
    }

    public static string KeyOf(string name) => CaseFolding.Key(CaseFolding.Squeeze(name));

    /// <summary>Réalisateurs puis acteurs, tels que les étiquettes les écrivent.</summary>
    public static IEnumerable<(bool IsDirector, string Name)> Named(JsonElement meta)
    {
        IEnumerable<(bool, string?)> directors = meta.Get("directors").Items().Select(x => (true, x.Str()));
        IEnumerable<(bool, string?)> actors = meta.Get("actors").Items().Select(x => (false, x.ValueKind == JsonValueKind.Object ? x.Get("name").Str() : x.Str()));

        return directors.Concat(actors).Where(x => !string.IsNullOrWhiteSpace(x.Item2)).Select(x => (x.Item1, CaseFolding.Squeeze(x.Item2!)));
    }

    public Person? Find(string name) => _people.GetValueOrDefault(KeyOf(name));

    /// <summary>Les personnes dont le nom contient `needle` : le nom exact, puis ceux qui commencent ainsi, puis les autres, les plus présentes d'abord.</summary>
    public IEnumerable<(string Name, int Titles)> Search(string needle, IReadOnlyCollection<string> libraries) => _people.Where(x => x.Key.Contains(needle, StringComparison.Ordinal))
                                                                                                                         .Select(x => (x.Key, x.Value, Titles: libraries.Sum(y => x.Value.Titles.GetValueOrDefault(y))))
                                                                                                                         .Where(x => x.Titles > 0)
                                                                                                                         .OrderBy(x => x.Key == needle ? 0 : x.Key.StartsWith(needle, StringComparison.Ordinal) ? 1 : 2)
                                                                                                                         .ThenByDescending(x => x.Titles)
                                                                                                                         .ThenBy(x => x.Key, StringComparer.Ordinal)
                                                                                                                         .Take(MaxHits)
                                                                                                                         .Select(x => (x.Value.Spelling(libraries)!, x.Titles));

    private void Add(ItemRow item)
    {
        Dictionary<string, long> ids = [];

        foreach (JsonProperty property in item.Meta.Get("person_ids").Fields())
            if (property.Value.Integer() is long id and > 0 && KeyOf(property.Name) is { Length: > 0 } key)
                ids[key] = id;

        HashSet<string> counted = [];
        HashSet<string> spelled = [];

        foreach ((bool isDirector, string name) in Named(item.Meta))
        {
            string key = KeyOf(name);

            if (key.Length == 0)
                continue;

            if (!_people.TryGetValue(key, out Person? person))
                _people[key] = person = new Person();

            // Un titre compte une fois pour une personne, quel que soit son rôle.
            if (counted.Add(key))
            {
                person.Titles[item.Library] = person.Titles.GetValueOrDefault(item.Library) + 1;

                if (ids.TryGetValue(key, out long id))
                {
                    if (!person.TmdbIds.TryGetValue(item.Library, out HashSet<long>? known))
                        person.TmdbIds[item.Library] = known = [];

                    known.Add(id);
                }
            }

            List<string> titles = isDirector ? person.Directed : person.Played;

            if (titles.Count == 0 || titles[^1] != item.Id)
                titles.Add(item.Id);

            if (!spelled.Add(name))
                continue;

            if (!person.Names.TryGetValue(item.Library, out Dictionary<string, int>? names))
                person.Names[item.Library] = names = [];

            names[name] = names.GetValueOrDefault(name) + 1;
        }
    }
}
