using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using MediaHub.Data;
using MediaHub.Enrich;
using MediaHub.Http;
using MediaHub.Scan;

namespace MediaHub.Requests;

/// <summary>Les recherches de chaque compte, en mémoire : au plus 30 par minute, 429 au-delà avec le délai. Chaque recherche compte, même celle que la mémoire sert.</summary>
public sealed class Pace
{
    private const int Limit = 30;
    private const double Window = 60;
    private const int Sweep = 1024;

    private readonly Lock _lock = new();
    private readonly Dictionary<string, List<double>> _calls = [];

    public void Take(string key)
    {
        lock (_lock)
        {
            double now = Stopwatch.GetElapsedTime(0).TotalSeconds;

            if (_calls.Count > Sweep)
                foreach (string other in _calls.Keys.ToList())
                    Recent(other, now);

            List<double> kept = Recent(key, now);

            if (kept.Count >= Limit)
                throw new RequestError(429, $"trop de recherches : réessaie dans {(int)(Window - (now - kept[0])) + 1} s");

            _calls[key] = [.. kept, now];
        }
    }

    private List<double> Recent(string key, double now)
    {
        List<double> kept = [.. _calls.GetValueOrDefault(key, []).Where(x => now - x < Window)];

        if (kept.Count > 0)
            _calls[key] = kept;
        else
            _calls.Remove(key);

        return kept;
    }
}

/// <summary>Les réponses gardées en mémoire : 200 au plus (la plus ancienne part la première), 10 minutes chacune.</summary>
public sealed class Memo<T> where T : class
{
    private const int Size = 200;
    private const double Ttl = 600;

    private readonly Lock _lock = new();
    private readonly LinkedList<(string Key, double At, T Value)> _kept = [];

    public T? Get(string key)
    {
        lock (_lock)
        {
            LinkedListNode<(string Key, double At, T Value)>? hit = Find(key);

            if (hit is null)
                return null;

            if (Stopwatch.GetElapsedTime(0).TotalSeconds - hit.Value.At >= Ttl)
            {
                _kept.Remove(hit);

                return null;
            }

            return hit.Value.Value;
        }
    }

    public void Put(string key, T value)
    {
        lock (_lock)
        {
            if (Find(key) is { } old)
                _kept.Remove(old);

            _kept.AddLast((key, Stopwatch.GetElapsedTime(0).TotalSeconds, value));

            while (_kept.Count > Size)
                _kept.RemoveFirst();
        }
    }

    private LinkedListNode<(string Key, double At, T Value)>? Find(string key)
    {
        for (LinkedListNode<(string Key, double At, T Value)>? node = _kept.First; node is not null; node = node.Next)
            if (node.Value.Key == key)
                return node;

        return null;
    }
}

/// <summary>Le texte d'une recherche : blancs de bord retirés, au moins `minimum` caractères utiles (ni contrôle, ni format, ni blanc, ni séparateur) et au plus `maximum` en tout ; 400 sinon.</summary>
public static class SearchText
{
    public static string Bounded(string? value, int minimum, int maximum, string message)
    {
        string text = ScanText.Strip(value ?? string.Empty);
        int useful = text.EnumerateRunes().Count(x => !RequestRules.IsOther(x) && !RequestRules.IsSeparator(x));

        return useful < minimum || ScanText.Length(text) > maximum ? throw new RequestError(400, message) : text;
    }
}

/// <summary>Ce que le serveur demande à TMDB pour les demandes : les recherches, et la fiche d'un titre qu'on demande. Un essai de 10 s, deux appels à la fois au plus (503 au-delà), sans cache disque ; le message d'un échec ne part jamais, il peut porter la clé.</summary>
public sealed partial class TmdbFinder(HubConfig config)
{
    public const string Unconfigured = "la recherche n'est pas configurée sur ce serveur";
    public const string BadText = "texte à chercher : de 2 à 100 caractères";
    private const string Busy = "le serveur est occupé, réessaie dans un instant";
    private const string Unreachable = "TMDB ne répond pas, réessaie plus tard";
    private const string Unknown = "titre inconnu sur TMDB";
    private const int PerKind = 10;
    private const int Overview = 300;

    private readonly SemaphoreSlim _slots = new(2);
    private readonly Memo<List<JsonObject>> _searches = new();
    private readonly Memo<Tuple<string, string>> _details = new();

    public Pace Pace { get; } = new();

    public bool Configured => config.TmdbKey.Length > 0;

    /// <summary>Le client de la recherche : un essai, 10 s, sans cache disque.</summary>
    public static Tmdb Client(HubConfig config) => new(config, read: false, cached: false, timeout: 10, attempts: 1);

    /// <summary>Les sortes cherchées : `movie`, `show`, ou les deux sans `kind`.</summary>
    public static string[] Kinds(string? value) => value is null ? RequestRules.TmdbKinds : [RequestRules.Kind(JsonValue.Create(value), RequestRules.TmdbKinds)];

    /// <summary>Les résultats de `text` pour ces sortes, les films d'abord ; un appel par sorte que la mémoire n'a pas.</summary>
    public List<JsonObject> Search(string text, string[] kinds)
    {
        Dictionary<string, List<JsonObject>?> found = kinds.ToDictionary(x => x, x => _searches.Get($"{x}\0{ScanText.CaseFold(text)}"));
        string[] todo = [.. kinds.Where(x => found[x] is null)];

        if (todo.Length > 0)
            using (Slot())
            {
                Tmdb tmdb = Client(config);

                foreach (string kind in todo)
                {
                    string endpoint = $"{(kind == "movie" ? "search/movie" : "search/tv")}?query={Tmdb.Quote(text)}";
                    found[kind] = Shaped(kind, Asked(() => tmdb.Get(endpoint)));
                    _searches.Put($"{kind}\0{ScanText.CaseFold(text)}", found[kind]!);
                }
            }

        return [.. kinds.SelectMany(x => found[x]!).Select(x => x.DeepClone().AsObject())];
    }

    /// <summary>(titre, année) du film ou de la série selon TMDB ; 404 s'il n'existe pas, 502 si TMDB ne répond pas, 503 si les places sont prises. L'appel compte dans la cadence du compte.</summary>
    public (string Title, string Year) Details(string kind, long tmdb, string? who)
    {
        if (who is not null)
            Pace.Take(who);

        string key = $"{kind}\0{tmdb}";

        if (_details.Get(key) is not { } hit)
        {
            JsonNode? data;

            using (Slot())
                data = Asked(() => Client(config).Get(RequestRules.TmdbPath(kind, tmdb)));

            hit = Tuple.Create(Described(kind, data).Title, Described(kind, data).Year);
            _details.Put(key, hit);
        }

        return (hit.Item1, hit.Item2);
    }

    /// <summary>Les résultats d'une page de recherche TMDB, 10 au plus : un résultat sans identifiant lisible, ou marqué adulte, est écarté.</summary>
    private static List<JsonObject> Shaped(string kind, JsonNode? data)
    {
        (string title, string date) = kind == "movie" ? ("title", "release_date") : ("name", "first_air_date");
        List<JsonObject> found = [];

        foreach (JsonNode? raw in data is JsonObject page && page["results"] is JsonArray rows ? rows : [])
        {
            if (raw is not JsonObject result || IsTrue(result["adult"]) || RequestRules.Integer(result["id"]) is not long id || id is <= 0 or >= 1L << 53)
                continue;

            string when = Date(result[date]);
            found.Add(new JsonObject { ["kind"] = kind, ["tmdb"] = id, ["title"] = RequestBody.AsText(result[title]) ?? string.Empty, ["year"] = when.Length > 0 ? when[..4] : string.Empty, ["date"] = when, ["overview"] = RequestStore.Head(RequestBody.AsText(result["overview"]) ?? string.Empty, Overview) });

            if (found.Count == PerKind)
                break;
        }

        return found;
    }

    /// <summary>(titre, année) d'une fiche TMDB ; 404 quand elle n'en est pas une, ou qu'elle est marquée adulte.</summary>
    private static (string Title, string Year) Described(string kind, JsonNode? data)
    {
        (string title, string date) = kind == "movie" ? ("title", "release_date") : ("name", "first_air_date");

        if (data is not JsonObject sheet || IsTrue(sheet["adult"]) || ScanText.Strip(RequestBody.AsText(sheet[title]) ?? string.Empty).Length == 0)
            throw new RequestError(404, Unknown);

        string when = Date(sheet[date]);

        return (RequestStore.Head(ScanText.Strip(RequestBody.AsText(sheet[title])!), RequestRules.MaxText), when.Length > 0 ? when[..4] : string.Empty);
    }

    private static bool IsTrue(JsonNode? node) => node?.GetValueKind() == JsonValueKind.True;

    private static string Date(JsonNode? node) => RequestBody.AsText(node) is string text && DateForm().IsMatch(text) ? text : string.Empty;

    /// <summary>`call()` ; un échec de TMDB devient un refus sans rien de son message : 404 pour une fiche inconnue, 502 pour le reste. Le journal dit seulement la sorte d'échec.</summary>
    private static JsonNode? Asked(Func<JsonNode?> call)
    {
        string failure;

        try
        {
            return call();
        }
        catch (WebError e) when (e.Code == 404)
        {
            throw new RequestError(404, Unknown);
        }
        catch (WebError)
        {
            failure = "pas de réponse";
        }
        catch (TmdbAuthError)
        {
            failure = "clé refusée";
        }
        catch (Exception e) when (e is IOException or FormatException)
        {
            failure = "pas de réponse";
        }

        Console.Error.WriteLine($"TMDB (recherche des demandes) : {failure}");

        throw new RequestError(502, Unreachable);
    }

    /// <summary>Une des deux places d'appel à TMDB ; 503 tout de suite quand elles sont prises.</summary>
    private Releaser Slot() => _slots.Wait(0) ? new Releaser(_slots) : throw new RequestError(503, Busy);

    [GeneratedRegex(@"\A[0-9]{4}-[0-9]{2}-[0-9]{2}\z")]
    private static partial Regex DateForm();
}

/// <summary>Rend la place prise à la sortie du bloc.</summary>
public sealed class Releaser(SemaphoreSlim slots) : IDisposable
{
    public void Dispose() => slots.Release();
}

/// <summary>Ce que le serveur demande à MusicBrainz pour les demandes d'artistes : une recherche à la fois (la suivante attend 5 s, puis 503), une requête par 1,1 s au plus, un essai de 10 s. La recherche n'est qu'une aide : le nom peut toujours s'envoyer tel quel.</summary>
public sealed class ArtistFinder(HubConfig config)
{
    public const string BadText = "texte à chercher : de 1 à 200 caractères";
    private const string Unreachable = "MusicBrainz ne répond pas : tu peux envoyer le nom tel quel";
    private const string Busy = "la recherche d'artistes est occupée : tu peux envoyer le nom tel quel";
    private const double Interval = 1.1;
    private const int Results = 10;
    private const int Field = 200;

    private readonly SemaphoreSlim _turn = new(1);
    private readonly Memo<List<JsonObject>> _memo = new();
    private long? _last;

    public Pace Pace { get; } = new();

    /// <summary>Les résultats de `text`, gardés en mémoire 10 minutes (un échec ne l'est pas).</summary>
    public List<JsonObject> Search(string text)
    {
        string key = ScanText.CaseFold(text);

        if (_memo.Get(key) is not { } found)
        {
            found = Asked(text);
            _memo.Put(key, found);
        }

        return [.. found.Select(x => x.DeepClone().AsObject())];
    }

    private List<JsonObject> Asked(string text)
    {
        if (!_turn.Wait(TimeSpan.FromSeconds(5)))
            throw new RequestError(503, Busy);

        string failure;

        try
        {
            WaitForTheInterval();
            string safe = text.Replace("\\", " ").Replace("\"", " ");
            JsonNode? data = new MusicBrainz(config, timeout: 10, attempts: 1).Get($"artist/?query={Tmdb.Quote($"artist:\"{safe}\" OR alias:\"{safe}\"")}&limit={Results}");

            return data is JsonObject page ? Shaped(page["artists"]) : throw new FormatException("réponse d'une autre forme");
        }
        catch (WebError e)
        {
            failure = e.Code is int code ? $"HTTP {code}" : "pas de réponse";
        }
        catch (Exception e) when (e is IOException or FormatException or InvalidOperationException)
        {
            failure = $"réponse inattendue ({e.GetType().Name})";
        }
        finally
        {
            _turn.Release();
        }

        Console.Error.WriteLine($"MusicBrainz (recherche des demandes) : {failure}");

        throw new RequestError(502, Unreachable);
    }

    private void WaitForTheInterval()
    {
        if (_last is long last && Interval - Stopwatch.GetElapsedTime(last).TotalSeconds is double wait && wait > 0)
            Thread.Sleep(TimeSpan.FromSeconds(wait));

        _last = Stopwatch.GetTimestamp();
    }

    /// <summary>Les artistes trouvés, 10 au plus, dans l'ordre de MusicBrainz ; un résultat qu'on ne pourrait pas demander (nom refusé, identifiant illisible) est écarté.</summary>
    private static List<JsonObject> Shaped(JsonNode? found) => [.. (found is JsonArray list ? list : []).Select(Result).OfType<JsonObject>().Take(Results)];

    private static JsonObject? Result(JsonNode? raw)
    {
        if (raw is not JsonObject artist || RequestBody.AsText(artist["id"]) is not string id || !RequestRules.IsMbid(id) || RequestBody.AsText(artist["name"]) is null)
            return null;

        string name;

        try
        {
            (name, _) = RequestRules.ArtistName(artist["name"]);
        }
        catch (RequestError)
        {
            return null;
        }

        var span = artist["life-span"] as JsonObject;

        return new JsonObject { ["mbid"] = id.ToLowerInvariant(), ["name"] = name, ["type"] = Text(artist["type"]), ["country"] = Text(artist["country"]), ["disambiguation"] = Text(artist["disambiguation"]), ["begin"] = Year(span?["begin"]), ["end"] = Year(span?["end"]) };
    }

    private static string Text(JsonNode? node) => RequestBody.AsText(node) is string text ? RequestStore.Head(ScanText.Strip(text), Field) : string.Empty;

    private static string Year(JsonNode? node) => RequestBody.AsText(node) is string text && RequestRules.YearForm().IsMatch(RequestStore.Head(text, 4)) ? RequestStore.Head(text, 4) : string.Empty;
}

/// <summary>La tâche « Affiches des demandes » : l'affiche TMDB de chaque demande (sauf refusées) qui n'en a pas et dont l'élément n'est dans aucune bibliothèque, 50 par passage.</summary>
public static partial class RequestPosters
{
    public const string Label = "Affiches des demandes";
    private const int PerRun = 50;

    public static JsonNode? Fetch(HubConfig config, Database database, DerivedCache cache, Action<string> log)
    {
        JsonObject counts = new() { ["saved"] = 0, ["failed"] = 0, ["without"] = 0 };

        if (config.TmdbKey.Length == 0)
        {
            log("Pas de clé TMDB : aucune affiche demandée.");

            return counts;
        }

        string folder = Path.Combine(config.Data, "tmdb");
        Directory.CreateDirectory(folder);
        using Microsoft.Data.Sqlite.SqliteConnection connection = database.Open();
        List<(string Kind, long Tmdb, string Title)> rows = connection.Query("SELECT kind, tmdb, title FROM requests WHERE status != 'declined' AND kind != @1 ORDER BY created DESC, id DESC", x => (x.Text("kind"), x.Long("tmdb"), x.Text("title")), RequestRules.Artist);
        var matcher = new Catalog.RequestMatcher(config, cache, connection);
        List<(string Kind, long Tmdb, string Title)> todo = [.. rows.Where(x => matcher.Find(x.Kind, x.Tmdb.ToString(CultureInfo.InvariantCulture), null, null) is null && !File.Exists(Path.Combine(folder, RequestRules.PosterFile(x.Kind, x.Tmdb))))];
        Tmdb tmdb = TmdbFinder.Client(config);

        foreach ((string kind, long id, string title) in todo.Take(PerRun))
        {
            string outcome = Outcome(tmdb, folder, kind, id, title, log);
            counts[outcome] = counts[outcome]!.GetValue<int>() + 1;
        }

        if (todo.Count > PerRun)
            log($"{todo.Count - PerRun} affiche(s) laissée(s) pour la prochaine fois.");

        log($"{counts["saved"]} affiche(s) téléchargée(s), {counts["without"]} sans affiche sur TMDB, {counts["failed"]} échec(s).");

        return counts;
    }

    /// <summary>"saved", "without" (TMDB n'en a pas) ou "failed" ; une clé refusée arrête la tâche, et rien du message d'un échec n'est écrit : il peut porter la clé.</summary>
    private static string Outcome(Tmdb tmdb, string folder, string kind, long id, string title, Action<string> log)
    {
        try
        {
            string? path = RequestBody.AsText(tmdb.Get(RequestRules.TmdbPath(kind, id)) is JsonObject data ? data["poster_path"] : null);

            if (path is null || !ImageForm().IsMatch(path))
            {
                log($"  sans affiche sur TMDB : {title}");

                return "without";
            }

            string name = RequestRules.PosterFile(kind, id);
            string partial = Path.Combine(folder, name + ".tmp");

            try
            {
                File.WriteAllBytes(partial, tmdb.Image(path, "w342"));
                File.Move(partial, Path.Combine(folder, name), true);
            }
            finally
            {
                File.Delete(partial);
            }

            return "saved";
        }
        catch (TmdbAuthError)
        {
            throw new InvalidOperationException("clé TMDB refusée par l'API");
        }
        catch (Exception e) when (e is WebError or IOException or UnauthorizedAccessException)
        {
            log($"  échec : {title} ({(e is WebError ? "TmdbError" : "OSError")})");

            return "failed";
        }
    }

    [GeneratedRegex(@"\A/[A-Za-z0-9_-]+\.(jpg|jpeg|png|webp)\z")]
    private static partial Regex ImageForm();
}
