using System.Collections.Concurrent;
using System.Text.Json.Nodes;
using MediaHub.Catalog;
using MediaHub.Data;
using MediaHub.Enrich;
using MediaHub.Scan;

namespace MediaHub.Jobs;

/// <summary>Une tâche de fond : son journal (les 400 dernières lignes), son état (waiting, running, done, failed) et son bilan.</summary>
public sealed class Job(long id, string label, string key, Func<Action<string>, JsonNode?> work)
{
    public const int LogLines = 400;

    private readonly Lock _lock = new();
    private readonly Queue<string> _log = new();

    public long Id { get; } = id;
    public string Label { get; } = label;

    /// <summary>Ce qui reconnaît la même demande ; l'intitulé, lui, n'est que ce qu'on affiche.</summary>
    public string Key { get; } = key;
    public Func<Action<string>, JsonNode?> Work { get; } = work;
    public string Status { get; set; } = "waiting";
    public double Queued { get; } = JobQueue.Now();
    public double? Started { get; set; }
    public double? Ended { get; set; }
    public JsonNode? Result { get; set; }

    public bool Pending => Status is "waiting" or "running";

    public void Line(string text)
    {
        lock (_lock)
        {
            _log.Enqueue(text);

            if (_log.Count > LogLines)
                _log.Dequeue();
        }
    }

    public JsonObject Public(bool withLog = false)
    {
        var shown = new JsonObject
        {
            ["id"] = Id, ["label"] = Label, ["status"] = Status, ["queued"] = (long)Queued, ["started"] = Started is double started && started != 0 ? (long)started : null,
            ["ended"] = Ended is double ended && ended != 0 ? (long)ended : null, ["result"] = Result?.DeepClone()
        };

        if (withLog)
            lock (_lock)
                shown["log"] = new JsonArray([.. _log.Select(x => (JsonNode)x)]);

        return shown;
    }
}

/// <summary>Les tâches de fond (scans, analyse des vidéos, nettoyage, enrichissements) : une seule à la fois, dans l'ordre d'arrivée ; une tâche qui échoue n'arrête pas les suivantes.</summary>
public sealed class JobQueue
{
    public const string ProbeLabel = "Analyse des vidéos";
    private const int HistoryKept = 30;
    private const string ProbeKey = "\u0001probe";

    private readonly Lock _lock = new();
    private readonly LinkedList<Job> _history = new();
    private readonly BlockingCollection<Job> _queue = [];
    private readonly HubConfig _config;
    private readonly Database _db;
    private readonly DiscordBot _discord;
    private readonly SagaFile _sagas;
    private long _counter;

    private readonly DerivedCache _cache;

    public JobQueue(HubConfig config, Database db, DiscordBot discord, SagaFile sagas, DerivedCache cache)
    {
        _cache = cache;
        (_config, _db, _discord, _sagas) = (config, db, discord, sagas);
        new Thread(Run) { Name = "jobs", IsBackground = true }.Start();
    }

    /// <summary>Les vidéos que ffprobe n'a pas su lire, telles qu'elles étaient (identifiant, taille, date) : pas redemandées à chaque scan, seulement au redémarrage ou quand le fichier change.</summary>
    public ConcurrentDictionary<(string Id, long Size, long Mtime), bool> Unreadable { get; } = new();

    public static double Now() => DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() / 1000.0;

    /// <summary>Une clé faite de plusieurs parties, qui ne peut pas être confondue avec un intitulé.</summary>
    public static string KeyOf(params string[] parts) => "\u0001" + string.Join('\0', parts);

    /// <summary>Met la tâche en file, ou rend celle qui attend ou tourne déjà pour la même demande (reconnue à `key`, sans lui à l'intitulé). `again` : la tâche en cours se remet elle-même en file et ne doit pas se reconnaître.</summary>
    public Job Submit(string label, Func<Action<string>, JsonNode?> work, string? key = null, bool again = false, params string[] joined)
    {
        key ??= label;
        string[] states = joined.Length > 0 ? joined : ["waiting", "running"];
        Job job;

        lock (_lock)
        {
            if (!again && _history.FirstOrDefault(x => x.Key == key && states.Contains(x.Status)) is Job same)
                return same;

            job = new Job(++_counter, label, key, work);
            _history.AddFirst(job);

            // La plus ancienne n'est oubliée qu'une fois finie : sinon elle quitterait la liste en tournant encore, et la même demande partirait en double.
            while (_history.Count > HistoryKept && !_history.Last!.Value.Pending)
                _history.RemoveLast();
        }

        _queue.Add(job);

        return job;
    }

    public JsonArray Snapshot(bool withLog = false)
    {
        lock (_lock)
            return [.. _history.Select(x => (JsonNode)x.Public(withLog))];
    }

    public bool Busy()
    {
        lock (_lock)
            return _history.Any(x => x.Pending);
    }

    /// <summary>Une tâche autre que l'analyse des vidéos tourne ou attend : l'analyse cède la place à toute autre et reprend d'elle-même, elle n'empêche ni le scan automatique ni de relancer le serveur.</summary>
    public bool Blocking()
    {
        lock (_lock)
            return _history.Any(x => x.Pending && x.Key != ProbeKey);
    }

    public Job Scan(MediaLibrary library) => Submit($"Mise à jour · {LibraryLabels.Shown(_db, library)}", ThenProbe(log => LibraryScan.Run(_db, library, log), [library]), KeyOf("scan", library.Id));

    public Job ScanAll() => Submit("Mise à jour · tout", ThenProbe(log => new JsonArray([.. _config.Libraries.Select(x => (JsonNode)LibraryScan.Run(_db, x, log))]), _config.Libraries), KeyOf("scan-all"));

    /// <summary>Met l'analyse des vidéos en file s'il reste à sonder et que ffprobe est là : après un scan, et au démarrage.</summary>
    public void ProbePending()
    {
        if (_config.Ffprobe.Length > 0 && VideoProbes.Unprobed(_config, _db, Unreadable).Count > 0)
            Probe();
    }

    /// <summary>L'analyse des vidéos pas encore sondées : dès qu'une autre tâche attend, elle s'arrête entre deux fichiers et se remet en file derrière elle.</summary>
    public Job Probe(bool again = false) => Submit(ProbeLabel, log =>
    {
        JsonObject result = VideoProbes.Run(_config, _db, log, Unreadable, () => _queue.Count > 0);

        if (result["interrupted"]?.GetValue<bool>() == true)
            Probe(again: true);

        return result;
    }, ProbeKey, again);

    /// <summary>Les fiches TMDB des séries d'une bibliothèque, puis leurs notes.</summary>
    public Job Enrich(MediaLibrary library, bool force) => Submit($"Enrichissement TMDB · {LibraryLabels.Shown(_db, library)}", ThenRatings((log, since) => Shows.EnrichAll(_config, _db, library, log, force), library, force), KeyOf("enrich", library.Id));

    /// <summary>Les films qui manquent aux sagas d'une bibliothèque de films, puis les notes de ses films.</summary>
    public Job EnrichSagas(MediaLibrary library, bool force) => Submit($"Sagas TMDB · {LibraryLabels.Shown(_db, library)}", ThenRatings((log, since) => Films.Sagas(_config, _db, _sagas, library, log, force), library, force), KeyOf("sagas", library.Id));

    public Job EnrichArtists(MediaLibrary library, bool force) => Submit($"Fiches artistes · {LibraryLabels.Shown(_db, library)}", log => Artists.EnrichAll(_config, _db, library, log, force), KeyOf("artists", library.Id));

    public Job EnrichPerson(string name, long id, bool force) => Submit($"Films de {name}", log => Films.Person(_config, _db, id, log, force));

    /// <summary>Les films des réalisateurs et des acteurs de premier plan de ces bibliothèques ; `label` : « bibliothèques de films » ou le nom de la catégorie.</summary>
    public Job EnrichPeople(IReadOnlyList<MediaLibrary> libraries, string label, bool force) => Submit($"Films manquants · {label}", log => Films.People(_config, _db, libraries, log, force), KeyOf(["people", .. libraries.Select(x => x.Id)]));

    /// <summary>Les affiches des demandes qui n'en ont pas, après chaque nouvelle demande ; seule une tâche en attente est rejointe : celle qui tourne a peut-être déjà lu les demandes.</summary>
    public Job RequestPosters() => Submit(Requests.RequestPosters.Label, log => Requests.RequestPosters.Fetch(_config, _db, _cache, log), KeyOf("request-posters"), false, "waiting");

    public Job Cleanup(bool apply) => Submit("Fichiers parasites · " + (apply ? "Nettoyage" : "Compter"), log => Junk.Clean(_config.Libraries, apply, log));

    /// <summary>Le scan, puis la relecture de la bibliothèque du bot Discord s'il y avait de la musique, puis l'analyse des vidéos en tâche à part : le scan rend la main tout de suite.</summary>
    private Func<Action<string>, JsonNode?> ThenProbe(Func<Action<string>, JsonNode?> first, IReadOnlyList<MediaLibrary> libraries) => log =>
    {
        JsonNode? result = first(log);
        _discord.ReloadAfterScan(libraries, log);
        ProbePending();

        return result;
    };

    /// <summary>`first` (fiches des séries, sagas des films) puis la passe des notes TMDB de la même bibliothèque : un seul bilan, les échecs des deux additionnés.</summary>
    private Func<Action<string>, JsonNode?> ThenRatings(Func<Action<string>, long, JsonObject> first, MediaLibrary library, bool force) => log =>
    {
        long started = Shows.Now();
        JsonObject counts = first(log, started);
        JsonObject ratings = Shows.Ratings(_config, _db, library, log, force, started);
        counts["rated"] = ratings["rated"]!.DeepClone();
        counts["failed"] = (int)counts["failed"]! + (int)ratings["failed"]!;

        return counts;
    };

    private void Run()
    {
        foreach (Job job in _queue.GetConsumingEnumerable())
        {
            job.Started = Now();
            job.Status = "running";

            try
            {
                job.Result = job.Work(job.Line);
                job.Status = "done";
            }
            catch (Exception e)
            {
                job.Line($"ERREUR : {_config.WithoutKey(e.Message)}");
                job.Status = "failed";
            }

            job.Ended = Now();
        }
    }
}
