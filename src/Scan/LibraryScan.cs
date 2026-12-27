using System.Text;
using System.Text.Json.Nodes;
using MediaHub.Data;
using Microsoft.Data.Sqlite;

namespace MediaHub.Scan;

/// <summary>Le scan d'une bibliothèque : lit les dossiers et range le résultat dans la base, en une transaction ; un fichier dont la taille et la date n'ont pas bougé n'est pas relu.</summary>
public static class LibraryScan
{
    private const int OrphanProgressDays = 90;            // une progression dont le fichier a disparu se garde ce temps : un volume démonté ne doit pas effacer ce qu'on avait vu
    private const string Missing = "dossier introuvable";
    private const string Unmounted = "dossier vide : volume démonté ? rien n'a été retiré";

    /// <summary>Scanne une bibliothèque et l'écrit ; rend le bilan. Une bibliothèque sans dossier, ou vide alors qu'elle avait des fichiers (volume démonté), reste telle quelle.</summary>
    public static JsonObject Run(Database db, MediaLibrary library, Action<string> log)
    {
        double started = Jobs.JobQueue.Now();
        using SqliteConnection connection = db.Open();

        if (!Directory.Exists(library.Path))
        {
            log($"[{Catalog.LibraryLabels.Shown(connection, library)}] dossier introuvable : {library.Path}");

            return Failed(library, Missing);
        }

        Dictionary<string, KnownEntry> known = ScanRows.Known(connection, library.Id);
        ScanResult result = Read(connection, library, known);

        if (result.Items.Count == 0 && known.Count > 0)
        {
            log($"[{Catalog.LibraryLabels.Shown(connection, library)}] dossier vide alors que la bibliothèque avait {known.Count} élément(s) : volume démonté ? Rien n'a été retiré.");

            return Failed(library, Unmounted);
        }

        List<JsonObject> items;

        lock (AlbumEdits.Writing)
        {
            items = AlbumEdits.ApplyAll(result.Items, AlbumEdits.OfLibrary(connection, library.Id));
            Replace(connection, library.Id, items, result.Entries);
        }

        foreach ((string key, JsonNode? value) in result.Kv)
            connection.SetValue(key, value?.DeepClone());

        double seconds = Values.Round(Jobs.JobQueue.Now() - started, 1);
        log($"[{Catalog.LibraryLabels.Shown(connection, library)}] {items.Count} élément(s), {result.Entries.Count} fichier(s) ({result.Read} lu(s), {result.Reused} repris) en {StoredJson.Shown(seconds)} s");
        connection.SetValue($"scanned:{library.Id}", (long)Jobs.JobQueue.Now());

        return new JsonObject { ["lib"] = library.Id, ["items"] = items.Count, ["entries"] = result.Entries.Count, ["read"] = result.Read, ["reused"] = result.Reused, ["seconds"] = StoredJson.Real(seconds) };
    }

    /// <summary>Remplace le contenu d'une bibliothèque en une transaction ; les sondes ffprobe déjà faites sont gardées si le fichier n'a pas bougé. Seules les progressions de fichiers disparus depuis plus de 90 jours sont retirées.</summary>
    private static void Replace(SqliteConnection connection, string library, List<JsonObject> items, List<JsonObject> entries)
    {
        using SqliteTransaction transaction = connection.BeginTransaction(deferred: false);
        Dictionary<string, (long Size, long Mtime, string Probe)> probes = connection.Query("SELECT id, size, mtime, probe FROM entries WHERE lib=@1 AND probe IS NOT NULL", x => (x.Text("id"), (x.Long("size"), x.Long("mtime"), x.Text("probe"))), library).GroupBy(x => x.Item1).ToDictionary(x => x.Key, x => x.Last().Item2);
        connection.Execute("DELETE FROM items WHERE lib=@1", library);
        connection.Execute("DELETE FROM entries WHERE lib=@1", library);

        foreach (JsonObject item in items)
            connection.Execute("INSERT INTO items(id, lib, type, title, sort, letter, year, summary, genres, grp, meta, added, count) VALUES(@1, @2, @3, @4, @5, @6, @7, @8, @9, @10, @11, @12, @13)", [.. ItemColumns.Select(x => Bound(item[x]))]);

        foreach (JsonObject entry in entries)
        {
            string? probe = probes.TryGetValue((string)entry["id"]!, out (long Size, long Mtime, string Probe) kept) && Same(entry["size"], kept.Size) && Same(entry["mtime"], kept.Mtime) ? kept.Probe : null;
            connection.Execute("INSERT INTO entries(id, item_id, lib, rel, kind, season, disc, number, title, summary, duration, size, mtime, meta, probe) VALUES(@1, @2, @3, @4, @5, @6, @7, @8, @9, @10, @11, @12, @13, @14, @15)", [.. EntryColumns.Select(x => Bound(entry[x])), probe]);
        }

        connection.Execute("DELETE FROM progress WHERE updated < @1 AND entry_id NOT IN (SELECT id FROM entries)", DateTimeOffset.UtcNow.ToUnixTimeSeconds() - OrphanProgressDays * 86400L);
        transaction.Commit();
    }

    private static readonly string[] ItemColumns = ["id", "lib", "type", "title", "sort", "letter", "year", "summary", "genres", "grp", "meta", "added", "count"];
    private static readonly string[] EntryColumns = ["id", "item_id", "lib", "rel", "kind", "season", "disc", "number", "title", "summary", "duration", "size", "mtime", "meta"];

    private static bool Same(JsonNode? value, long stored) => Values.Number(value) is double number && number == stored;

    /// <summary>La valeur d'une colonne telle que SQLite la reçoit : un entier JSON en entier, un décimal en REAL, un booléen en 0 ou 1.</summary>
    public static object? Bound(JsonNode? node) => node switch
    {
        null => null,
        JsonValue value when value.GetValueKind() == System.Text.Json.JsonValueKind.String => value.GetValue<string>(),
        JsonValue value when value.GetValueKind() is System.Text.Json.JsonValueKind.True or System.Text.Json.JsonValueKind.False => value.GetValueKind() == System.Text.Json.JsonValueKind.True ? 1L : 0L,
        JsonValue value when Values.IsInteger(value) => long.Parse(StoredJson.Dump(value), System.Globalization.CultureInfo.InvariantCulture),
        JsonValue value => Values.Number(value),
        _ => StoredJson.Dump(node)
    };

    private static JsonObject Failed(MediaLibrary library, string error) => new() { ["lib"] = library.Id, ["error"] = error, ["items"] = 0, ["entries"] = 0 };

    private static ScanResult Read(SqliteConnection connection, MediaLibrary library, Dictionary<string, KnownEntry> known)
    {
        Dictionary<string, JsonNode?> enriched = Enriched(connection, library.Id);

        return library.Kind switch
        {
            "movies" => VideoScanner.Movies(library, known, enriched),
            "shows" => VideoScanner.Shows(library, known, enriched),
            "music" => MusicScanner.Scan(library, known),
            "books" => BookScanner.Scan(library, known),
            _ => throw new InvalidOperationException($"bibliothèque de type inconnu : {library.Kind}")
        };
    }

    /// <summary>Le bilan d'une bibliothèque, sans rien écrire : ses lignes, ou l'erreur qui l'aurait laissée telle quelle. `fresh` relit tous les fichiers, comme un premier scan.</summary>
    public static JsonObject Preview(SqliteConnection connection, MediaLibrary library, bool fresh)
    {
        if (!Directory.Exists(library.Path))
            return Failed(library, Missing);

        Dictionary<string, KnownEntry> known = fresh ? [] : ScanRows.Known(connection, library.Id);
        ScanResult result = Read(connection, library, known);

        if (result.Items.Count == 0 && known.Count > 0)
            return Failed(library, Unmounted);

        List<JsonObject> items = AlbumEdits.ApplyAll(result.Items, AlbumEdits.OfLibrary(connection, library.Id));

        return new JsonObject
        {
            ["lib"] = library.Id, ["items"] = new JsonArray([.. items]), ["entries"] = new JsonArray([.. result.Entries]), ["kv"] = new JsonObject(result.Kv.Select(x => KeyValuePair.Create(x.Key, x.Value))), ["read"] = result.Read, ["reused"] = result.Reused
        };
    }

    /// <summary>{id d'élément: données TMDB} gardées d'un enrichissement précédent : un scan ne les efface pas.</summary>
    public static Dictionary<string, JsonNode?> Enriched(SqliteConnection connection, string library)
    {
        string prefix = $"enrich:{library}:";
        int skip = ScanText.Length(prefix);

        return connection.Query("SELECT key, value FROM kv WHERE key LIKE @1", x => (x.Text("key"), x.Text("value")), prefix + "%").ToDictionary(x => string.Concat(x.Item1.EnumerateRunes().Skip(skip).Select(y => y.ToString())), x => ScanRows.Parse(x.Item2));
    }

    /// <summary>`media-hub-api scan --dry-run [--fresh] [--library ID]` : écrit sur la sortie standard, en JSON, ce que le scan écrirait ; la base n'est ouverte qu'en lecture.</summary>
    public static int Command(HubConfig config, string[] args)
    {
        if (!args.Contains("--dry-run"))
        {
            Console.Error.WriteLine("seul « scan --dry-run » se lance en ligne de commande : le scan qui écrit passe par le serveur (POST /api/scan)");
            return 2;
        }

        if (!File.Exists(config.DatabasePath))
        {
            Console.Error.WriteLine($"pas de base à lire : {config.DatabasePath} n'existe pas (le serveur la crée à son premier démarrage)");
            return 1;
        }

        int at = Array.IndexOf(args, "--library");
        string? only = at >= 0 && at + 1 < args.Length ? args[at + 1] : null;
        string connectionString = new SqliteConnectionStringBuilder { DataSource = config.DatabasePath, Mode = SqliteOpenMode.ReadOnly, DefaultTimeout = 30 }.ToString();

        using var connection = new SqliteConnection(connectionString);
        connection.Open();

        JsonArray libraries = [.. config.Libraries.Where(x => only is null || x.Id == only).Select(x => (JsonNode)Preview(connection, x, args.Contains("--fresh")))];

        using Stream output = Console.OpenStandardOutput();
        output.Write(Encoding.UTF8.GetBytes(StoredJson.Dump(new JsonObject { ["libraries"] = libraries }) + "\n"));

        return 0;
    }
}
