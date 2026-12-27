using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using MediaHub.Data;
using MediaHub.Http;

namespace MediaHub.Playback;

/// <summary>Ce que le serveur fait en ce moment pour qui (lectures, téléchargements) et les dernières décisions de lecture : de quoi savoir si on peut le relancer sans couper quelqu'un. Tout est en mémoire, rien ne survit au redémarrage.</summary>
/// <remarks>Une ligne par (compte, fichier, genre, adresse du client) : la lecture directe d'un film se fait en nombreuses requêtes Range, qui ne font qu'une ligne. L'adresse sépare deux appareils d'un même compte ; elle n'est jamais rendue.</remarks>
public sealed partial class Activity(TimeProvider clock)
{
    public const int ActiveSeconds = 60;                 // une ligne reste tant qu'une connexion est ouverte, puis ce temps après sa dernière activité
    public const int MaxLines = 500;
    public const int KeepSeconds = 1800;                 // l'issue d'une tentative de téléchargement : un onglet en arrière-plan ne demande qu'une fois par minute
    public const int AttemptsPerUser = 200;
    public const int AttemptsMax = 2000;
    public const int DecisionsKept = 100;

    private const int TitleMax = 200;
    private const int AgentMax = 60;
    private const int WhyItems = 8;
    private const int WhyText = 300;
    private const int CapsItems = 12;

    private static readonly string[] Playing = ["direct", "audio", "remux", "transcode"];
    private static readonly string[] Devices = ["pc", "phone", "tablet", "tv"];
    private static readonly string[] CapsLists = ["video", "audio", "containers"];
    private static readonly (string Name, long Top)[] CapsNumbers = [("channels", 32), ("height", 8640)];
    private static readonly (string Token, string Name)[] Browsers = [("Edg", "Edge"), ("OPR", "Opera"), ("FxiOS", "Firefox"), ("Firefox", "Firefox"), ("CriOS", "Chrome"), ("Chrome", "Chrome"), ("Version", "Safari"), ("VLC", "VLC")];
    private static readonly (string Token, string Name)[] Systems = [("Android", "Android"), ("iPhone", "iPhone"), ("iPad", "iPad"), ("CrKey", "Chromecast"), ("Tizen", "Tizen"), ("Web0S", "webOS"), ("Windows", "Windows"), ("Macintosh", "macOS"), ("Linux", "Linux")];

    private readonly Lock _lock = new();
    private readonly OrderedDictionary<(string User, string Ref, string Kind, string Address), Line> _lines = [];
    private readonly OrderedDictionary<(string User, string Id), Attempt> _attempts = [];
    private readonly LinkedList<Decision> _decisions = [];

    /// <summary>Un transfert ouvert jusqu'à `Dispose` ; `Complete` dit qu'il s'est fini sans erreur. Un transfert qui échoue avant le moindre octet ne laisse pas de ligne ; avec `leaveEmpty` faux (ffmpeg qui démarre), il n'en laisse pas non plus s'il n'a rien envoyé.</summary>
    public Transfer Open(TransferSource source, string reference, string kind, string title, string library, bool leaveEmpty = true)
    {
        (string User, string Ref, string Kind, string Address) key = (source.User, reference, kind, source.Address);

        lock (_lock)
        {
            double now = Now();
            Prune(now);

            if (!_lines.TryGetValue(key, out Line? line))
            {
                MakeRoom();
                line = _lines[key] = new Line(source.User, reference, source.Address, kind, CleanText(title, TitleMax), CleanText(library, TitleMax), source.Origin, ShortAgent(source.Agent), now) { Name = source.Name, Last = now };
            }

            line.Name = source.Name;
            line.Connections++;
            line.Last = now;

            return new Transfer(this, key, line, leaveEmpty);
        }
    }

    /// <summary>Le lecteur du compte a donné sa position : ses lignes pour ce fichier restent actives. Ne crée jamais de ligne.</summary>
    public void Touch(string user, string reference)
    {
        lock (_lock)
        {
            double now = Now();
            Prune(now);

            foreach (Line line in _lines.Values.Where(x => x.User == user && x.Ref == reference))
                line.Last = now;
        }
    }

    /// <summary>Une requête de la tentative `id` du compte, qui envoie le fichier de `size` octets à partir de `start`. Au plafond, sans place à libérer, la tentative n'est pas suivie : le téléchargement se fait quand même.</summary>
    public AttemptScope? OpenAttempt(string user, string id, long start, long size)
    {
        lock (_lock)
        {
            double now = Now();
            PruneAttempts(now);

            if (!_attempts.TryGetValue((user, id), out Attempt? found) && (found = NewAttempt((user, id), size, now)) is null)
                return null;

            found.Size = size;
            found.Last = now;
            found.Connections++;

            return new AttemptScope(this, found, start, size);
        }
    }

    /// <summary>{id: {state, bytes, size}} des tentatives demandées de ce compte seulement ; `unknown` pour une qu'il n'a pas (jamais vue, oubliée, ou d'un autre compte).</summary>
    public JsonObject AttemptsOf(string user, IEnumerable<string> ids)
    {
        lock (_lock)
        {
            PruneAttempts(Now());
            var found = new JsonObject();

            foreach (string id in ids)
                found[id] = _attempts.TryGetValue((user, id), out Attempt? attempt) ? attempt.Public() : new JsonObject { ["state"] = "unknown" };

            return found;
        }
    }

    /// <summary>Garde une décision de lecture. Ce que le client a dit (appareil, capacités, agent) est nettoyé ici, jamais gardé tel quel.</summary>
    public void Decide(TransferSource source, JsonNode? device, string entry, string title, JsonNode? caps, string mode, IEnumerable<string> why)
    {
        var decision = new Decision(Now(), source.User, source.Name, source.Address, ShortAgent(source.Agent), CleanDevice(device), entry, CleanText(title, TitleMax), CleanCaps(caps), CleanText(mode, 20), [.. why.Select(x => CleanText(x, WhyText)).Where(x => x.Length > 0).Take(WhyItems)]);

        lock (_lock)
        {
            _decisions.AddLast(decision);

            if (_decisions.Count > DecisionsKept)
                _decisions.RemoveFirst();
        }
    }

    /// <summary>Ce que la dernière décision de ce compte pour l'un de ces fichiers dit à un signalement : la date, le mode, les raisons, l'appareil et les capacités ; null si le registre n'en a plus.</summary>
    public JsonObject? LastContext(string user, IReadOnlyCollection<string> entries)
    {
        lock (_lock)
        {
            Decision? found = _decisions.Reverse().FirstOrDefault(x => x.User == user && entries.Contains(x.Entry));

            return found is null ? null : new JsonObject { ["at"] = (long)found.At, ["mode"] = found.Mode, ["why"] = new JsonArray([.. found.Why.Select(x => JsonValue.Create(x))]), ["device"] = found.Device, ["caps"] = found.Caps.DeepClone() };
        }
    }

    /// <summary>{counts, transfers, decisions} : les lignes actives (avec l'appareil quand une décision du même compte, du même fichier et du même client le donne), les décisions de la plus récente à la plus ancienne.</summary>
    public (JsonArray Transfers, JsonArray Decisions) Report()
    {
        lock (_lock)
        {
            Prune(Now());
            List<Decision> decisions = [.. _decisions.Reverse()];
            Dictionary<(string, string, string), string> devices = [];

            foreach (Decision decision in decisions)
                devices.TryAdd((decision.User, decision.Entry, decision.Address), decision.Device);

            return (new JsonArray([.. _lines.Values.Select(x => x.Public(devices))]), new JsonArray([.. decisions.Select(x => x.Public())]));
        }
    }

    /// <summary>Le nombre de lignes par genre.</summary>
    public static JsonObject Counts(IEnumerable<string> kinds)
    {
        List<string> all = [.. kinds];

        return new JsonObject { ["playing"] = all.Count(x => Playing.Contains(x)), ["downloads"] = all.Count(x => x == "download"), ["uploads"] = all.Count(x => x == "upload"), ["remux"] = all.Count(x => x == "remux"), ["transcodes"] = all.Count(x => x == "transcode"), ["backups"] = all.Count(x => x == "backup") };
    }

    /// <summary>L'identifiant de tentative tel que l'interface le tire (8 à 32 lettres ou chiffres ASCII), sinon vide : un `dl` mal formé est ignoré, jamais corrigé.</summary>
    public static string AttemptId(string? value) => value is not null && AttemptForm().IsMatch(value) ? value : string.Empty;

    /// <summary>L'agent utilisateur en quelques mots (« Firefox 120 · Windows ») ; un client qui n'est pas un navigateur reste tel quel, tronqué.</summary>
    public static string ShortAgent(string? text)
    {
        string clean = CleanText(text, 400);
        string browser = Browsers.Select(x => Regex.Match(clean, $@"\b{x.Token}/(\d+)") is { Success: true } found ? $"{x.Name} {found.Groups[1].Value}" : null).FirstOrDefault(x => x is not null) ?? string.Empty;
        string system = Systems.FirstOrDefault(x => clean.Contains(x.Token, StringComparison.Ordinal)).Name ?? string.Empty;
        string joined = string.Join(" · ", new[] { browser, system }.Where(x => x.Length > 0));

        return joined.Length > 0 ? Lenient.Cut(joined, AgentMax) : Lenient.Cut(clean, AgentMax);
    }

    /// <summary>Le texte sans caractère de contrôle, au plus `limit` caractères ; vide quand ce n'est pas un texte.</summary>
    public static string CleanText(string? value, int limit) => value is null ? string.Empty : Lenient.Cut(Lenient.Strip(Control().Replace(value, string.Empty)), limit);

    /// <summary>Seulement les clés que lit la décision de lecture, chacune du bon type : des listes de mots courts, des entiers bornés, un booléen.</summary>
    public static JsonObject CleanCaps(JsonNode? caps)
    {
        JsonObject given = caps as JsonObject ?? [];
        var clean = new JsonObject();

        foreach (string key in CapsLists)
        {
            List<string> words = given[key] is JsonArray list ? [.. list.Select(x => RequestBody.AsText(x)).OfType<string>().Where(x => CapsWord().IsMatch(x)).Take(CapsItems)] : [];

            if (words.Count > 0)
                clean[key] = new JsonArray([.. words.Select(x => JsonValue.Create(x))]);
        }

        foreach ((string key, long top) in CapsNumbers)
            if (CapsNumber(given[key], top) is long number)
                clean[key] = number;

        if (given["hdr"]?.GetValueKind() is JsonValueKind.True or JsonValueKind.False)
            clean["hdr"] = given["hdr"]!.GetValueKind() == JsonValueKind.True;

        return clean;
    }

    /// <summary>Un entier de 0 à `top` (un nombre décimal entier compte) ; null pour le reste, booléens compris.</summary>
    private static long? CapsNumber(JsonNode? node, long top)
    {
        if (node is not JsonValue value || value.GetValueKind() != JsonValueKind.Number)
            return null;

        double number = double.Parse(value.ToJsonString(), System.Globalization.CultureInfo.InvariantCulture);

        return double.IsInteger(number) && number >= 0 && number <= top ? (long)number : null;
    }

    private static string CleanDevice(JsonNode? device) => RequestBody.AsText(device) is string text && Devices.Contains(text) ? text : string.Empty;

    private double Now() => clock.GetUtcNow().ToUnixTimeMilliseconds() / 1000.0;

    private void Count(Line line, long size)
    {
        lock (_lock)
        {
            line.Bytes += size;
            line.Last = Now();
        }
    }

    private void Close((string, string, string, string) key, Line line, bool dropIfEmpty)
    {
        lock (_lock)
        {
            double now = Now();
            line.Connections--;
            line.Last = now;

            if (dropIfEmpty && line.Bytes == 0 && line.Connections == 0 && _lines.TryGetValue(key, out Line? kept) && kept == line)
                _lines.Remove(key);

            Prune(now);
        }
    }

    private void Reach(AttemptScope scope, long count)
    {
        lock (_lock)
        {
            scope.Position += count;
            scope.Found.Bytes = Math.Max(scope.Found.Bytes, scope.Position);
            scope.Found.Last = Now();
        }
    }

    private void Finish(AttemptScope scope, bool failed)
    {
        lock (_lock)
        {
            scope.Found.Connections--;
            scope.Found.Last = Now();
            scope.Found.Done = scope.Found.Done || (!failed && scope.Position >= scope.Size);
        }
    }

    /// <summary>Retire les lignes sans connexion dont la dernière activité est trop ancienne.</summary>
    private void Prune(double now)
    {
        foreach ((string User, string Ref, string Kind, string Address) key in _lines.Where(x => x.Value.Connections == 0 && now - x.Value.Last >= ActiveSeconds).Select(x => x.Key).ToList())
            _lines.Remove(key);
    }

    /// <summary>Au plafond, retire la ligne sans connexion la plus ancienne ; une connexion ouverte n'est jamais retirée.</summary>
    private void MakeRoom()
    {
        if (_lines.Count < MaxLines)
            return;

        if (_lines.Where(x => x.Value.Connections == 0).OrderBy(x => x.Value.Last).Select(x => (KeyValuePair<(string, string, string, string), Line>?)x).FirstOrDefault() is { } oldest)
            _lines.Remove(oldest.Key);
    }

    private Attempt? NewAttempt((string User, string Id) key, long size, double now)
    {
        if (!Room([.. _attempts.Keys.Where(x => x.User == key.User)], AttemptsPerUser) || !Room([.. _attempts.Keys], AttemptsMax))
            return null;

        return _attempts[key] = new Attempt { Size = size, Last = now };
    }

    /// <summary>Vrai quand `keys` est sous `top`, au besoin en retirant la plus ancienne sans connexion.</summary>
    private bool Room(List<(string, string)> keys, int top)
    {
        if (keys.Count < top)
            return true;

        List<(string, string)> idle = [.. keys.Where(x => _attempts[x].Connections == 0)];

        if (idle.Count == 0)
            return false;

        _attempts.Remove(idle.MinBy(x => _attempts[x].Last));

        return true;
    }

    private void PruneAttempts(double now)
    {
        foreach ((string User, string Id) key in _attempts.Where(x => x.Value.Connections == 0 && now - x.Value.Last >= KeepSeconds).Select(x => x.Key).ToList())
            _attempts.Remove(key);
    }

    [GeneratedRegex(@"\A[A-Za-z0-9]{8,32}\z")]
    private static partial Regex AttemptForm();

    [GeneratedRegex(@"\A[A-Za-z0-9_.+:-]{1,24}\z")]
    private static partial Regex CapsWord();

    [GeneratedRegex(@"[\x00-\x1f\x7f]")]
    private static partial Regex Control();

    /// <summary>Qui transfère, d'où et avec quoi.</summary>
    public sealed record TransferSource(string User, string Name, string Address, string Origin, string? Agent);

    /// <summary>Un transfert en cours : compter ce qui part, puis le fermer.</summary>
    public sealed class Transfer(Activity owner, (string, string, string, string) key, Line line, bool leaveEmpty) : IDisposable
    {
        private bool _completed;
        private bool _closed;

        public void Count(long size) => owner.Count(line, size);

        public void Complete() => _completed = true;

        /// <summary>Ferme le transfert une seule fois : une sauvegarde le tient ouvert autour de l'envoi, qui le ferme aussi.</summary>
        public void Dispose()
        {
            if (!_closed)
                owner.Close(key, line, !_completed || !leaveEmpty);

            _closed = true;
        }
    }

    /// <summary>Une requête d'une tentative de téléchargement : elle est finie quand elle atteint le dernier octet sans erreur.</summary>
    public sealed class AttemptScope(Activity owner, Attempt found, long start, long size) : IDisposable
    {
        private bool _completed;

        internal Attempt Found { get; } = found;
        internal long Position { get; set; } = start;

        /// <summary>La taille du fichier que cette requête envoie : une autre a pu en donner une nouvelle à la tentative.</summary>
        internal long Size { get; } = size;

        public void Count(long size) => owner.Reach(this, size);

        public void Complete() => _completed = true;

        public void Dispose() => owner.Finish(this, !_completed);
    }

    public sealed class Line(string user, string reference, string address, string kind, string title, string library, string origin, string agent, double started)
    {
        public string User { get; } = user;
        public string Ref { get; } = reference;
        public string Address { get; } = address;
        public required string Name { get; set; }
        public required double Last { get; set; }
        public long Bytes { get; set; }
        public int Connections { get; set; }

        public JsonObject Public(Dictionary<(string, string, string), string> devices)
        {
            var shown = new JsonObject { ["user"] = Name, ["title"] = title, ["library"] = library, ["kind"] = kind, ["origin"] = origin, ["agent"] = agent, ["started"] = (long)started, ["last"] = (long)Last, ["bytes"] = Bytes, ["connections"] = Connections };

            if (devices.TryGetValue((User, Ref, Address), out string? device) && device.Length > 0)
                shown["device"] = device;

            return shown;
        }
    }

    public sealed class Attempt
    {
        public required long Size { get; set; }
        public required double Last { get; set; }
        public long Bytes { get; set; }
        public int Connections { get; set; }
        public bool Done { get; set; }

        public JsonObject Public() => new() { ["state"] = Done ? "done" : Connections > 0 ? "running" : "stopped", ["bytes"] = Bytes, ["size"] = Size };
    }

    private sealed record Decision(double At, string User, string Name, string Address, string Agent, string Device, string Entry, string Title, JsonObject Caps, string Mode, List<string> Why)
    {
        public JsonObject Public() => new() { ["at"] = (long)At, ["user"] = Name, ["device"] = Device, ["agent"] = Agent, ["entry"] = Entry, ["title"] = Title, ["caps"] = Caps.DeepClone(), ["mode"] = Mode, ["why"] = new JsonArray([.. Why.Select(x => JsonValue.Create(x))]) };
    }
}
