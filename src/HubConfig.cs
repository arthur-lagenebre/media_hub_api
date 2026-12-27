using System.Net;
using System.Text.Json;

namespace MediaHub;

/// <summary>Une bibliothèque configurée ; son identifiant ne change jamais, les droits et les données s'y accrochent.</summary>
public sealed record MediaLibrary(string Id, string Label, string Kind, string Path)
{
    /// <summary>Le chemin sur le disque de ce fichier de la bibliothèque, ou null s'il sortirait de son dossier.</summary>
    public string? PathOf(string relative)
    {
        string root = System.IO.Path.TrimEndingDirectorySeparator(System.IO.Path.GetFullPath(Path));
        string path = System.IO.Path.TrimEndingDirectorySeparator(System.IO.Path.GetFullPath(System.IO.Path.Combine(root, relative)));

        return path == root || DiskPath.IsBelow(path, root) ? path : null;
    }
}

/// <summary>Les réglages du serveur, lus dans les variables d'environnement HUB_*.</summary>
public sealed record HubConfig(IReadOnlyList<MediaLibrary> Libraries, string Data, IPAddress Bind, int Port, bool HasTmdbKey)
{
    private static readonly string[] Kinds = ["movies", "shows", "music", "books"];

    private static readonly (string Id, string Label, string Kind, string[] Folders)[] Defaults =
    [
        ("films", "Films", "movies", ["Films", "Movies"]),
        ("series", "Séries", "shows", ["Series", "Séries", "TV_Shows"]),
        ("musique", "Musique", "music", ["Musique", "Music"]),
        ("livres", "Livres", "books", ["Livres", "Books"])
    ];

    public string DatabasePath => Path.Combine(Data, "hub.db");

    /// <summary>ffmpeg et ffprobe : ceux de HUB_FFMPEG, sinon du PATH, sinon de HUB_DATA/bin ; vide sans eux (lecture directe seulement).</summary>
    public string Ffmpeg { get; init; } = string.Empty;
    public string Ffprobe { get; init; } = string.Empty;

    /// <summary>Les conversions ffmpeg simultanées (HUB_MAX_STREAMS).</summary>
    public int MaxStreams { get; init; } = 2;

    /// <summary>Le rescan de toutes les bibliothèques, toutes les N heures (HUB_AUTOSCAN_HOURS) ; 0 : jamais.</summary>
    public double AutoscanHours { get; init; }

    /// <summary>La place à garder libre sous la boîte de réception (HUB_INBOX_KEEP_FREE, en Mo), en octets.</summary>
    public long InboxKeepFree { get; init; } = 10240L << 20;

    /// <summary>Les envois simultanés dans la boîte de réception (HUB_INBOX_MAX_UPLOADS).</summary>
    public int InboxMaxUploads { get; init; } = 2;

    /// <summary>Les demandes en attente d'un compte (HUB_REQUEST_MAX).</summary>
    public int RequestMax { get; init; } = 20;

    /// <summary>Le bot Discord (HUB_DISCORD_URL, HUB_DISCORD_TOKEN) : sans l'un des deux, l'intégration est éteinte.</summary>
    public string DiscordUrl { get; init; } = string.Empty;
    public string DiscordToken { get; init; } = string.Empty;

    /// <summary>La clé TMDB, qui ne doit apparaître dans aucun message ni journal.</summary>
    public string TmdbKey { get; init; } = string.Empty;

    /// <summary>Pour les bancs d'essai seulement : un faux TMDB, MusicBrainz et Wikipédia sur la boucle locale, qui reçoit chaque appel sous /&lt;hôte&gt;/&lt;chemin&gt;. Absent, le hub parle aux vrais.</summary>
    public Uri? WebFake { get; init; }

    /// <summary>Le mot de passe du premier compte (HUB_PASSWORD), qui ne sert que tant qu'aucun compte n'existe.</summary>
    public string Password { get; init; } = string.Empty;

    /// <summary>Le nom du compte d'un serveur ouvert, et du premier compte (HUB_ADMIN).</summary>
    public string Admin { get; init; } = "admin";

    /// <summary>La boîte de réception (HUB_INBOX) et le dépôt media_library (HUB_REPO) : des chemins qu'aucun message d'erreur ne doit montrer.</summary>
    public string Inbox { get; init; } = string.Empty;
    public string? Repo { get; init; }

    public static HubConfig FromEnvironment() => Load(Environment.GetEnvironmentVariable);

    public static HubConfig Load(Func<string, string?> env)
    {
        string bind = Value("HUB_BIND", "127.0.0.1");
        string? declared = env("HUB_LIBRARIES");
        IReadOnlyList<MediaLibrary> libraries = string.IsNullOrEmpty(declared) ? KnownLibraries(Value("HUB_SRV", "/srv")) : DeclaredLibraries(declared);

        string data = Path.GetFullPath(Value("HUB_DATA", "data"));
        string key = ReadKey(env);

        return new HubConfig(libraries, data, bind == "localhost" ? IPAddress.Loopback : IPAddress.Parse(bind), int.Parse(Value("HUB_PORT", "8080")), key.Length > 0)
        {
            Ffmpeg = FindTool("ffmpeg", env, data),
            Ffprobe = FindTool("ffprobe", env, data),
            MaxStreams = AtLeastOne(Value("HUB_MAX_STREAMS", "2")),
            TmdbKey = key,
            WebFake = FakeAddress(env("HUB_WEB_FAKE")),
            AutoscanHours = PythonFloat(env("HUB_AUTOSCAN_HOURS") ?? "0"),
            InboxKeepFree = Math.Clamp(PythonInt(env("HUB_INBOX_KEEP_FREE") ?? "10240"), 0, long.MaxValue >> 20) << 20,
            InboxMaxUploads = AtLeastOne(env("HUB_INBOX_MAX_UPLOADS") ?? "2"),
            RequestMax = AtLeastOne(env("HUB_REQUEST_MAX") ?? "20"),
            DiscordUrl = (env("HUB_DISCORD_URL") ?? string.Empty).Trim(),
            DiscordToken = (env("HUB_DISCORD_TOKEN") ?? string.Empty).Trim(),
            Password = env("HUB_PASSWORD") ?? string.Empty,
            Admin = Value("HUB_ADMIN", "admin"),
            Inbox = Path.GetFullPath(Value("HUB_INBOX", Path.Combine(data, "inbox"))),
            Repo = env("HUB_REPO") is { Length: > 0 } repo ? Path.GetFullPath(repo) : null
        };

        string Value(string name, string fallback) => env(name)?.Trim() is { Length: > 0 } value ? value : fallback;
    }

    public MediaLibrary? Library(string id) => Libraries.FirstOrDefault(x => x.Id == id);

    /// <summary>Un texte sans la clé TMDB (remplacée par « … ») : le message d'une erreur du client peut porter l'adresse demandée, donc la clé.</summary>
    public string WithoutKey(string text) => TmdbKey.Length > 0 ? text.Replace(TmdbKey, "…", StringComparison.Ordinal) : text;

    /// <summary>Un outil de ffmpeg : HUB_FFMPEG (le fichier, son voisin de l'autre nom, ou le dossier qui le contient), puis le PATH, puis HUB_DATA/bin.</summary>
    private static string FindTool(string name, Func<string, string?> env, string data)
    {
        if (env("HUB_FFMPEG") is { Length: > 0 } pinned && Explicit(name, pinned) is { Length: > 0 } given)
            return given;

        string[] names = OperatingSystem.IsWindows() ? [name, .. (env("PATHEXT") ?? ".EXE").Split(';', StringSplitOptions.RemoveEmptyEntries).Select(x => name + x.ToLowerInvariant())] : [name];
        IEnumerable<string> folders = (env("PATH") ?? string.Empty).Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries);

        return folders.SelectMany(x => names.Select(y => Path.Combine(x, y))).FirstOrDefault(File.Exists) ?? FirstFile(Path.Combine(data, "bin", name), Path.Combine(data, "bin", $"{name}.exe"));
    }

    private static string Explicit(string name, string given)
    {
        if (File.Exists(given))
            return Path.GetFileName(given).StartsWith(name, StringComparison.Ordinal) ? given : FirstFile(Path.Combine(Path.GetDirectoryName(given)!, name + Path.GetExtension(given)));

        return FirstFile(Path.Combine(given, name), Path.Combine(given, $"{name}.exe"));
    }

    private static string FirstFile(params string[] candidates) => candidates.FirstOrDefault(File.Exists) ?? string.Empty;

    /// <summary>Un entier écrit comme int() le lit : blancs autour, un signe, des chiffres séparés au plus par un « _ » ; les très grands se ramènent aux bornes.</summary>
    private static long PythonInt(string text) => MediaHub.Data.SchemaMigrations.ParseInteger(text) is System.Numerics.BigInteger value ? (long)System.Numerics.BigInteger.Clamp(value, long.MinValue, long.MaxValue) : throw new InvalidOperationException($"invalid literal for int() with base 10: '{text}'");

    private static int AtLeastOne(string text) => (int)Math.Clamp(PythonInt(text), 1, int.MaxValue);

    /// <summary>Un nombre écrit comme float() le lit (« 1.5 », « 1_0 », « inf ») ; une erreur sinon, qui arrête le démarrage.</summary>
    private static double PythonFloat(string text) => MediaHub.Data.Lenient.Float(text) ?? throw new InvalidOperationException($"could not convert string to float: '{text}'");

    /// <summary>La clé TMDB : celle de TMDB_KEY, sinon celle du .env de HUB_REPO ou du dossier qui le contient ; vide sans elle. Un .env illisible est sauté.</summary>
    private static string ReadKey(Func<string, string?> env)
    {
        if (env("TMDB_KEY") is { Length: > 0 } given)
            return given;

        string? repository = env("HUB_REPO");

        if (string.IsNullOrEmpty(repository))
            return string.Empty;

        foreach (string folder in new[] { repository, Path.Combine(repository, "..") })
            try
            {
                foreach (string line in File.ReadLines(Path.Combine(folder, ".env")))
                    if (line.Split('=', 2) is [string name, string value] && name.Trim() == "TMDB_KEY" && value.Trim().Length > 0)
                        return value.Trim().Trim('\'', '"');
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            { }

        return string.Empty;
    }

    /// <summary>L'adresse du faux service web des bancs d'essai, forcément sur la boucle locale : jamais un relais vers ailleurs.</summary>
    private static Uri? FakeAddress(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
            return null;

        var address = new Uri(text.Trim(), UriKind.Absolute);

        return address.IsLoopback && address.Scheme == Uri.UriSchemeHttp ? address : throw new InvalidOperationException($"HUB_WEB_FAKE doit être une adresse http:// de la boucle locale (127.0.0.1) : {address}");
    }

    private static List<MediaLibrary> KnownLibraries(string root)
    {
        var folders = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        if (Directory.Exists(root))
            foreach (string folder in Directory.EnumerateDirectories(root))
                folders[Path.GetFileName(folder)] = folder;

        List<MediaLibrary> found = [];

        foreach ((string id, string label, string kind, string[] names) in Defaults)
            if (names.FirstOrDefault(folders.ContainsKey) is string name)
                found.Add(new MediaLibrary(id, label, kind, folders[name]));

        return found;
    }

    private static List<MediaLibrary> DeclaredLibraries(string file)
    {
        using var document = JsonDocument.Parse(File.ReadAllText(file));
        JsonElement root = document.RootElement.ValueKind == JsonValueKind.Object ? document.RootElement.GetProperty("libraries") : document.RootElement;

        return [.. root.EnumerateArray().Select(Declared)];
    }

    private static MediaLibrary Declared(JsonElement item)
    {
        string id = item.GetProperty("id").GetString()!;
        string kind = item.GetProperty("kind").GetString()!;
        string label = item.TryGetProperty("label", out JsonElement given) ? given.GetString()! : id;

        return Kinds.Contains(kind) ? new MediaLibrary(id, label, kind, item.GetProperty("path").GetString()!) : throw new InvalidOperationException($"genre de bibliothèque inconnu : {kind} (attendu : {string.Join(", ", Kinds)})");
    }
}
