using System.Text.Json.Nodes;
using MediaHub.Scan;

namespace MediaHub.Enrich;

/// <summary>Lire un JSON de TMDB ou de MusicBrainz comme le hub Python le lit : un champ absent, ou d'un objet qui n'en est pas un, vaut null.</summary>
public static class Node
{
    public static JsonNode? Field(this JsonNode? node, string name) => node is JsonObject found ? found[name] : null;

    public static string? Str(this JsonNode? node) => node is JsonValue value && value.GetValueKind() == System.Text.Json.JsonValueKind.String ? value.GetValue<string>() : null;

    /// <summary>`node or ""` d'un texte : le texte, ou vide pour ce qui est faux (null, "", 0).</summary>
    public static string TextOr(this JsonNode? node) => node.Str() ?? (Values.Truthy(node) ? Values.Show(node) : string.Empty);

    public static IEnumerable<JsonNode?> List(this JsonNode? node) => node as JsonArray ?? [];

    /// <summary>`int(x)` d'un entier JSON, ou null.</summary>
    public static long? Integer(this JsonNode? node) => node is JsonValue value && value.GetValueKind() == System.Text.Json.JsonValueKind.Number && long.TryParse(value.ToJsonString(), out long number) ? number : null;

    /// <summary>`x or 0` d'un nombre JSON.</summary>
    public static double Number(this JsonNode? node) => node is JsonValue value && value.GetValueKind() == System.Text.Json.JsonValueKind.Number ? double.Parse(value.ToJsonString(), System.Globalization.CultureInfo.InvariantCulture) : 0;
}

/// <summary>La ressemblance de deux textes selon difflib.SequenceMatcher(None, a, b).ratio(), caractère par caractère (points de code), heuristique des éléments trop fréquents comprise.</summary>
public static class Similarity
{
    public static double Ratio(string a, string b)
    {
        int[] first = [.. a.EnumerateRunes().Select(x => x.Value)], second = [.. b.EnumerateRunes().Select(x => x.Value)];
        int total = first.Length + second.Length;

        return total == 0 ? 1.0 : 2.0 * Matches(first, second) / total;
    }

    private static int Matches(int[] a, int[] b)
    {
        Dictionary<int, List<int>> b2j = [];

        for (int j = 0; j < b.Length; j++)
            (b2j.TryGetValue(b[j], out List<int>? found) ? found : b2j[b[j]] = []).Add(j);

        if (b.Length >= 200)
        {
            int limit = b.Length / 100 + 1;

            foreach (int popular in b2j.Where(x => x.Value.Count > limit).Select(x => x.Key).ToList())
                b2j.Remove(popular);
        }

        int matches = 0;
        Stack<(int, int, int, int)> queue = new([(0, a.Length, 0, b.Length)]);

        while (queue.TryPop(out (int Alo, int Ahi, int Blo, int Bhi) range))
        {
            (int i, int j, int k) = Longest(a, b, b2j, range.Alo, range.Ahi, range.Blo, range.Bhi);

            if (k == 0)
                continue;

            matches += k;

            if (range.Alo < i && range.Blo < j)
                queue.Push((range.Alo, i, range.Blo, j));

            if (i + k < range.Ahi && j + k < range.Bhi)
                queue.Push((i + k, range.Ahi, j + k, range.Bhi));
        }

        return matches;
    }

    private static (int, int, int) Longest(int[] a, int[] b, Dictionary<int, List<int>> b2j, int alo, int ahi, int blo, int bhi)
    {
        (int besti, int bestj, int bestsize) = (alo, blo, 0);
        Dictionary<int, int> j2len = [];

        for (int i = alo; i < ahi; i++)
        {
            Dictionary<int, int> next = [];

            foreach (int j in b2j.GetValueOrDefault(a[i]) ?? [])
            {
                if (j < blo)
                    continue;

                if (j >= bhi)
                    break;

                int k = next[j] = j2len.GetValueOrDefault(j - 1) + 1;

                if (k > bestsize)
                    (besti, bestj, bestsize) = (i - k + 1, j - k + 1, k);
            }

            j2len = next;
        }

        while (besti > alo && bestj > blo && a[besti - 1] == b[bestj - 1])
            (besti, bestj, bestsize) = (besti - 1, bestj - 1, bestsize + 1);

        while (besti + bestsize < ahi && bestj + bestsize < bhi && a[besti + bestsize] == b[bestj + bestsize])
            bestsize++;

        return (besti, bestj, bestsize);
    }
}

/// <summary>De quoi parle un dossier de série : l'identifiant épinglé dans son nom, sinon le premier résultat de la recherche TMDB, avec les doutes rendus visibles plutôt qu'avalés.</summary>
public static class ShowLookup
{
    private const double MinSimilarity = 0.6;
    private const double MinVotes = 50;
    private const double ExactTitleShare = 10;

    /// <summary>L'identifiant TMDB de la série (`forced` d'abord), ou null ; `doubts` reçoit ce qui mérite d'être vérifié. WebError d'une recherche ratée n'en sort pas : la série est alors introuvable.</summary>
    public static string? Resolve(Tmdb tmdb, string directory, string? forced, List<string> doubts)
    {
        if (!string.IsNullOrEmpty(forced))
            return forced;

        string name = Path.GetFileName(SeriesFolder(directory));
        (string? pinned, string rest) = VideoNames.ExtractTmdbId(name);

        if (!string.IsNullOrEmpty(pinned))
            return pinned;

        (string title, string? year, _) = VideoNames.ParseTitleYear(rest);

        if (title.Length == 0)
            return null;

        JsonArray results;

        try
        {
            results = tmdb.SearchTv(title, year);

            if (results.Count == 0 && !string.IsNullOrEmpty(year))
                results = tmdb.SearchTv(title);
        }
        catch (WebError)
        {
            return null;
        }

        if (results.Count == 0)
            return null;

        (JsonNode? best, List<string> notes) = Pick(results, title, "name", "first_air_date");
        doubts.AddRange(notes.Select(x => x.Split(" -> ")[0].Trim()));

        return Values.Show(best.Field("id"));
    }

    /// <summary>Le dossier de la série : `directory`, ou son parent quand c'est un dossier de saison.</summary>
    private static string SeriesFolder(string directory)
    {
        string path = Path.TrimEndingDirectorySeparator(Path.GetFullPath(directory));

        return VideoNames.SeasonNumber(Path.GetFileName(path)) is not null ? Path.GetDirectoryName(path) ?? path : path;
    }

    /// <summary>(résultat, remarques) : un titre exact passe devant le classement de TMDB s'il pèse assez ; restent les doutes qu'on ne lève pas (titre partagé, titre éloigné).</summary>
    private static (JsonNode? Best, List<string> Notes) Pick(JsonArray results, string query, string key, string dateKey)
    {
        JsonNode? best = results[0];
        JsonNode? exact = results.FirstOrDefault(x => Norm(x.Field(key)) == Norm(query));

        if (exact is not null && Credible(exact, best))
            best = exact;

        List<string> notes = [];

        if (results.FirstOrDefault(x => !ReferenceEquals(x, best) && Norm(x.Field(key)) == Norm(best.Field(key))) is JsonNode twin)
            notes.Add($"titre partagé avec {Describe(twin, key, dateKey)} -> vérifie l'année, ou force --tmdb-id");

        if (Similarity.Ratio(Norm(query), Norm(best.Field(key))) < MinSimilarity)
            notes.Add("titre trouvé éloigné de la recherche -> à vérifier");

        return (best, notes);
    }

    private static string Describe(JsonNode item, string key, string dateKey)
    {
        string date = item.Field(dateKey).TextOr() is { Length: > 0 } text ? text : "?";

        return $"{Values.Show(item.Field(key))} ({string.Concat(date.EnumerateRunes().Take(4))}) [id {Values.Show(item.Field("id"))}]";
    }

    private static bool Credible(JsonNode? candidate, JsonNode? reference) => candidate.Field("vote_count").Number() >= Math.Max(MinVotes, reference.Field("vote_count").Number() / ExactTitleShare);

    private static string Norm(JsonNode? value) => Norm(value.Str() ?? string.Empty);

    private static string Norm(string text) => string.Join(" ", ScanText.Words(text.ToLowerInvariant()));
}
