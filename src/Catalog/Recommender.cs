using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using MediaHub.Data;

namespace MediaHub.Catalog;

/// <summary>Une particularité d'un titre : sa sorte (réalisateur, saga, acteur, genre, décennie) et sa clé, sans casse ni accents.</summary>
public readonly record struct Feature(string Kind, string Key);

public sealed record RatedOpinion(string Rating, long Updated);

public sealed record Touched(long Seen, long Started, long Updated);

/// <summary>Un titre de l'index ; `Features` dit comment chaque particularité s'écrit.</summary>
public sealed record Candidate(ItemRow Row, Dictionary<Feature, string> Features, double? Vote, string Saga);

public sealed record Shelf(Candidate Anchor, List<(Candidate Title, List<Reason> Why)> Cards);

/// <summary>Les particularités de tous les films et séries, calculées une fois et partagées entre les comptes.</summary>
public sealed class RecommendationIndex
{
    private const int TopActors = 5;

    public RecommendationIndex(IEnumerable<ItemRow> items)
    {
        foreach (ItemRow row in items)
        {
            var title = new Candidate(row, FeaturesOf(row), row.Rating.Vote, CaseFolding.Key(row.Group.Trim()));
            Titles[row.Id] = title;
            (string, string) group = (row.Library, row.Type);
            Sizes[group] = Sizes.GetValueOrDefault(group) + 1;

            if (!Counts.TryGetValue(group, out Dictionary<Feature, int>? counts))
                Counts[group] = counts = [];

            foreach (Feature feature in title.Features.Keys)
            {
                counts[feature] = counts.GetValueOrDefault(feature) + 1;

                if (!Carriers.TryGetValue(feature, out List<Candidate>? carriers))
                    Carriers[feature] = carriers = [];

                carriers.Add(title);
            }
        }
    }

    public Dictionary<string, Candidate> Titles { get; } = [];
    public Dictionary<Feature, List<Candidate>> Carriers { get; } = [];
    public Dictionary<(string Library, string Type), Dictionary<Feature, int>> Counts { get; } = [];
    public Dictionary<(string Library, string Type), int> Sizes { get; } = [];

    private static Dictionary<Feature, string> FeaturesOf(ItemRow row)
    {
        Dictionary<Feature, string> found = [];
        int actors = 0;

        foreach ((bool isDirector, string name) in PeopleIndex.Named(row.Meta))
        {
            if (!isDirector)
                actors++;

            if (isDirector || actors <= TopActors)
                found.TryAdd(new Feature(isDirector ? "director" : "actor", PeopleIndex.KeyOf(name)), name);
        }

        // À clé égale, la première graphie de la liste l'emporte.
        foreach (string genre in row.Genres.Select(x => x.Trim()).Where(x => x.Length > 0).Reverse())
            found[new Feature("genre", CaseFolding.Key(genre))] = genre;

        if (row.Group.Trim() is { Length: > 0 } saga)
            found[new Feature("saga", CaseFolding.Key(saga))] = saga;

        if (row.Year.Length > 0 && row.Year.Take(4).All(char.IsDigit))
        {
            string decade = row.Year[..Math.Min(3, row.Year.Length)] + "0";
            found[new Feature("decade", decade)] = decade;
        }

        return found;
    }
}

/// <summary>Les rayons « Parce que tu as aimé » d'un compte : des titres proches d'un titre aimé ou terminé, chacun avec ce qu'ils partagent. Seules comptent les données de ce compte, dans les bibliothèques qu'il peut lire.</summary>
public sealed class Recommender(RecommendationIndex index, IReadOnlyDictionary<string, RatedOpinion> opinions, IReadOnlyDictionary<string, Touched> progress, IReadOnlySet<string> readable, string profile, string day)
{
    private const double MaxShare = 0.40;             // portée par plus de titres, une particularité ne rapproche rien (« Drame »)
    private const int AnchorPool = 10;                // les titres aimés les plus récents, d'où partent les rayons
    private const int MinAnchors = 2;                 // en dessous, pas assez de signal
    private const int MaxShelves = 2;
    private const int ShelfMin = 4;
    private const int ShelfFirst = 12;                // retenus avant de passer au rayon suivant, pour lui laisser de quoi exister
    private const int ShelfMax = 48;
    private const int WhyMax = 2;
    private const double QualityPivot = 6.5;          // la note qui ne change rien
    private const double QualitySlope = 0.3;
    private const double QualityCap = 0.6;            // la note départage, elle ne fait pas la proximité
    private const double DownWeight = 0.3;            // part de la ressemblance avec ce que le compte n'aime pas
    private const double DownCap = 1.5;

    /// <summary>L'ordre départage deux explications de même poids. La décennie ne suffit jamais seule.</summary>
    private static readonly string[] Kinds = ["director", "saga", "actor", "genre", "decade"];
    private static readonly Dictionary<string, double> Weights = new() { ["director"] = 3.0, ["saga"] = 2.5, ["actor"] = 1.5, ["genre"] = 1.0, ["decade"] = 0.5 };

    private readonly Dictionary<string, Scope> _scopes = [];
    private readonly HashSet<string> _used = [];

    public List<Shelf> Shelves() => [.. Attempts().Where(x => x.Kept).Select(x => x.Shelf)];

    /// <summary>Chaque ancre essayée, dans l'ordre du jour, avec son rayon et s'il est gardé ; s'arrête au dernier rayon gardé. Rien sans assez de signal.</summary>
    public List<(Shelf Shelf, bool Kept)> Attempts()
    {
        List<Candidate> anchors = Anchors();
        List<(Shelf Shelf, bool Kept)> tried = [];
        List<(Shelf Shelf, Queue<(Candidate, List<Reason>)> Spare)> kept = [];

        if (anchors.Count < MinAnchors)
            return [];

        foreach (Candidate anchor in anchors.OrderBy(x => DailyRank(day, profile, x.Row.Id), StringComparer.Ordinal))
        {
            List<(Candidate Title, List<Reason> Why)> found = Near(anchor);
            var shelf = new Shelf(anchor, [.. found.Take(ShelfFirst)]);
            tried.Add((shelf, found.Count >= ShelfMin));

            if (found.Count < ShelfMin)
                continue;

            _used.UnionWith(shelf.Cards.Select(x => x.Title.Row.Id));
            kept.Add((shelf, new Queue<(Candidate, List<Reason>)>(found.Skip(ShelfFirst))));

            if (kept.Count == MaxShelves)
                break;
        }

        TopUp(kept);

        return tried;
    }

    /// <summary>Les ancres possibles, les plus récentes d'abord ; il en faut au moins deux pour un rayon.</summary>
    public List<Candidate> PossibleAnchors() => Anchors();

    public static int MinimumAnchors => MinAnchors;
    public static int ShelfMinimum => ShelfMin;

    /// <summary>Les poids et les bornes du calcul, pour la ligne de commande qui aide à les régler.</summary>
    public static string Settings => string.Create(CultureInfo.InvariantCulture, $"réglages : {string.Join(" · ", Kinds.Select(x => $"{Label(x)} {Weights[x].ToString("G6", CultureInfo.InvariantCulture)}"))} · MAX_SHARE {MaxShare:G6} · note autour de {QualityPivot:G6} (×{QualitySlope:G6}, ±{QualityCap:G6} au plus) · malus ×{DownWeight:G6} ({DownCap:G6} au plus)");

    /// <summary>Le nom d'une sorte de particularité, tel que la ligne de commande l'écrit.</summary>
    public static string Label(string kind) => kind switch { "director" => "réalisateur", "saga" => "saga", "actor" => "acteur", "genre" => "genre", _ => "décennie" };

    /// <summary>La proximité d'un titre à l'ancre et ce qui la compose : les particularités partagées (de la plus lourde à la plus légère), la note, le malus.</summary>
    public (double Score, List<(double Weight, string Kind, string Text)> Common, double Bonus, double Malus) Breakdown(Candidate anchor, Candidate title)
    {
        Scope scope = ScopeOf(anchor.Row.Type);
        List<(double Weight, string Kind, string Text)> common = [.. Shared(anchor, title, scope).Select(x => (x.Weight, x.Reason.Kind, x.Reason.Value))];
        (double bonus, double malus) = (Quality(title.Vote), scope.Penalty(title));

        return (Sum(common.Select(x => x.Weight)) + bonus - malus, common, bonus, malus);
    }

    private static List<(double Weight, Reason Reason)> Shared(Candidate anchor, Candidate title, Scope scope) => [.. anchor.Features.Where(x => title.Features.ContainsKey(x.Key)).Select(x => (scope.Weight(x.Key), new Reason(x.Key.Kind, x.Value))).Where(x => x.Item1 > 0).OrderByDescending(x => x.Item1).ThenBy(x => Array.IndexOf(Kinds, x.Item2.Kind)).ThenBy(x => x.Item2.Value, StringComparer.Ordinal)];

    /// <summary>Un rang tiré au sort qui ne dépend que du compte et du jour : le même toute la journée, un autre demain.</summary>
    public static string DailyRank(string day, string profile, string id) => Convert.ToHexStringLower(SHA1.HashData(Encoding.UTF8.GetBytes($"{day}:{profile}:{id}")));

    /// <summary>Ce que le compte aime, du plus récent au plus ancien, puis ce qu'il a terminé sans l'avoir noté.</summary>
    private List<Candidate> Anchors()
    {
        IEnumerable<string> liked = opinions.Where(x => x.Value.Rating == "up").OrderByDescending(x => x.Value.Updated).ThenBy(x => x.Key, StringComparer.Ordinal).Select(x => x.Key);
        IEnumerable<string> finished = progress.Where(x => !opinions.ContainsKey(x.Key) && index.Titles.TryGetValue(x.Key, out Candidate? title) && x.Value.Seen >= Math.Max(1, title.Row.Count)).OrderByDescending(x => x.Value.Updated).ThenBy(x => x.Key, StringComparer.Ordinal).Select(x => x.Key);

        return [.. liked.Concat(finished).Select(x => index.Titles.GetValueOrDefault(x)).OfType<Candidate>().Where(x => readable.Contains(x.Row.Library)).Take(AnchorPool)];
    }

    /// <summary>Tous les candidats, du plus proche au moins proche, un seul par saga.</summary>
    private List<(Candidate Title, List<Reason> Why)> Near(Candidate anchor)
    {
        Scope scope = ScopeOf(anchor.Row.Type);
        HashSet<Candidate> reached = new(ReferenceEqualityComparer.Instance);

        foreach (Feature feature in anchor.Features.Keys.Where(x => x.Kind != "decade" && scope.Weight(x) > 0))
            reached.UnionWith(index.Carriers[feature].Where(x => IsAllowed(anchor, x)));

        List<(double Score, Candidate Title, List<Reason> Why)> scored = [];

        foreach (Candidate title in reached)
        {
            List<(double Weight, Reason Reason)> common = Shared(anchor, title, scope);
            double score = Sum(common.Select(x => x.Weight)) + Quality(title.Vote) - scope.Penalty(title);

            if (score > 0)
                scored.Add((score, title, [.. common.Take(WhyMax).Select(x => x.Reason)]));
        }

        HashSet<string> sagas = [];

        return [.. scored.OrderByDescending(x => x.Score)
                         .ThenByDescending(x => x.Title.Vote ?? 0)
                         .ThenBy(x => x.Title.Row.Sort, StringComparer.Ordinal)
                         .ThenBy(x => x.Title.Row.Id, StringComparer.Ordinal)
                         .Where(x => x.Title.Saga.Length == 0 || sagas.Add(x.Title.Saga))
                         .Select(x => (x.Title, x.Why))];
    }

    private bool IsAllowed(Candidate anchor, Candidate title)
    {
        string id = title.Row.Id;

        return title.Row.Type == anchor.Row.Type && readable.Contains(title.Row.Library) && !progress.ContainsKey(id) && opinions.GetValueOrDefault(id)?.Rating != "down" && id != anchor.Row.Id && !_used.Contains(id);
    }

    /// <summary>Complète les rayons gardés, une carte chacun à son tour, pour qu'aucun ne prenne tout.</summary>
    private void TopUp(List<(Shelf Shelf, Queue<(Candidate Title, List<Reason> Why)> Spare)> kept)
    {
        bool added = true;

        while (added)
        {
            added = false;

            foreach ((Shelf shelf, Queue<(Candidate Title, List<Reason> Why)> spare) in kept)
            {
                while (spare.TryPeek(out (Candidate Title, List<Reason> Why) next) && _used.Contains(next.Title.Row.Id))
                    spare.Dequeue();

                if (shelf.Cards.Count >= ShelfMax || !spare.TryDequeue(out (Candidate Title, List<Reason> Why) card))
                    continue;

                shelf.Cards.Add(card);
                _used.Add(card.Title.Row.Id);
                added = true;
            }
        }
    }

    private Scope ScopeOf(string type)
    {
        if (!_scopes.TryGetValue(type, out Scope? scope))
            _scopes[type] = scope = new Scope(index, opinions, readable, type);

        return scope;
    }

    private static double Quality(double? vote) => vote is null ? 0 : Math.Clamp((vote.Value - QualityPivot) * QualitySlope, -QualityCap, QualityCap);

    /// <summary>Une somme compensée : deux titres qui partagent la même chose ont exactement le même score, quel que soit l'ordre d'addition.</summary>
    private static double Sum(IEnumerable<double> values)
    {
        double sum = 0;
        double lost = 0;

        foreach (double value in values)
        {
            double next = sum + value;
            lost += Math.Abs(sum) >= Math.Abs(value) ? sum - next + value : value - next + sum;
            sum = next;
        }

        return sum + lost;
    }

    /// <summary>La rareté de chaque particularité parmi les titres d'une sorte que ce compte peut lire, et ce qu'il n'aime pas.</summary>
    private sealed class Scope(RecommendationIndex index, IReadOnlyDictionary<string, RatedOpinion> opinions, IReadOnlySet<string> readable, string type)
    {
        private readonly List<Dictionary<Feature, int>> _groups = [.. readable.Select(x => index.Counts.GetValueOrDefault((x, type))).OfType<Dictionary<Feature, int>>()];
        private readonly HashSet<Feature> _disliked = [.. opinions.Where(x => x.Value.Rating == "down").Select(x => index.Titles.GetValueOrDefault(x.Key)).OfType<Candidate>().Where(x => x.Row.Type == type && readable.Contains(x.Row.Library)).SelectMany(x => x.Features.Keys).Where(x => x.Kind != "decade")];
        private readonly Dictionary<Feature, double> _weights = [];
        private readonly int _total = readable.Sum(x => index.Sizes.GetValueOrDefault((x, type)));

        /// <summary>0 pour une particularité absente ou trop répandue.</summary>
        public double Weight(Feature feature)
        {
            if (_weights.TryGetValue(feature, out double weight))
                return weight;

            int carried = _groups.Sum(x => x.GetValueOrDefault(feature));

            return _weights[feature] = carried == 0 || carried > MaxShare * _total ? 0 : Weights[feature.Kind] * Math.Log((double)_total / carried);
        }

        public double Penalty(Candidate title) => Math.Min(DownCap, DownWeight * Sum(title.Features.Keys.Where(_disliked.Contains).Select(Weight)));
    }
}
