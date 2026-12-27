using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using MediaHub.Data;
using Microsoft.Data.Sqlite;

namespace MediaHub.Scan;

/// <summary>Ce qu'un scan a lu d'un fichier au passage précédent : de quoi ne relire que ce qui a bougé.</summary>
public sealed record KnownEntry(long Size, long Mtime, string Meta, double Duration);

/// <summary>La forme d'une ligne de items et de entries, telle qu'un scan l'écrirait : mêmes colonnes, mêmes valeurs, le JSON des colonnes de texte écrit comme la base le garde.</summary>
public static class ScanRows
{
    public const int StackMax = 3;          // couvertures empilées sur la carte d'une saga ou d'une série de livres : la première, puis celles des tomes suivants

    /// <summary>Identifiant stable : il ne change que si le chemin change.</summary>
    public static string Id(params string[] parts) => Convert.ToHexStringLower(SHA1.HashData(Encoding.UTF8.GetBytes(string.Join('\0', parts))))[..16];

    public static JsonObject Item(string library, string key, string kind, string title, string year = "", string summary = "", IEnumerable<string>? genres = null, string group = "", JsonObject? meta = null, long added = 0, long count = 0)
    {
        title = ScanText.Clean(title);

        return new JsonObject
        {
            ["id"] = Id(library, key), ["lib"] = library, ["type"] = kind, ["title"] = title, ["sort"] = ScanText.SortKey(title), ["letter"] = ScanText.Initial(title), ["year"] = year, ["summary"] = summary,
            ["genres"] = StoredJson.Dump(new JsonArray([.. (genres ?? []).Select(x => (JsonNode)x)])), ["grp"] = ScanText.Clean(group), ["meta"] = StoredJson.Dump(meta ?? []), ["added"] = added, ["count"] = count
        };
    }

    public static JsonObject Entry(string library, string itemId, string rel, string kind, string title = "", string summary = "", JsonNode? season = null, JsonNode? disc = null, JsonNode? number = null, double duration = 0, long size = 0, long mtime = 0, JsonObject? meta = null) => new()
    {
        ["id"] = Id(library, rel), ["item_id"] = itemId, ["lib"] = library, ["rel"] = rel, ["kind"] = kind, ["season"] = season, ["disc"] = disc, ["number"] = number, ["title"] = ScanText.Clean(title), ["summary"] = summary,
        ["duration"] = StoredJson.Real(duration), ["size"] = size, ["mtime"] = mtime, ["meta"] = StoredJson.Dump(meta ?? []), ["probe"] = null
    };

    /// <summary>Le fichier est-il tel que le dernier scan l'a lu ?</summary>
    public static bool Unchanged(KnownEntry? row, long size, long mtime) => row is not null && row.Size == size && row.Mtime == mtime;

    /// <summary>{chemin relatif: ce que le dernier scan en a lu} des entrées d'une bibliothèque.</summary>
    public static Dictionary<string, KnownEntry> Known(SqliteConnection connection, string library) => connection.Query("SELECT rel, size, mtime, meta, duration FROM entries WHERE lib=@1", x => (Rel: x.Text("rel"), Row: new KnownEntry(x.Long("size"), x.Long("mtime"), x.Text("meta"), x.DoubleOrNull("duration") ?? 0)), library).GroupBy(x => x.Rel, StringComparer.Ordinal).ToDictionary(x => x.Key, x => x.Last().Row, StringComparer.Ordinal);

    /// <summary>Le JSON d'une colonne de texte, lu pour être réécrit.</summary>
    public static JsonNode? Parse(string text)
    {
        try
        {
            return JsonNode.Parse(text);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>La valeur d'un dictionnaire JSON, recopiée pour être posée ailleurs.</summary>
    public static JsonNode? Copy(this JsonObject map, string key) => map[key]?.DeepClone();
}

/// <summary>Le contenu d'un dossier tel que le scan le lit : tout ce qu'il contient (fichiers cachés compris), un dossier illisible valant un dossier vide.</summary>
public static class Folder
{
    private static readonly EnumerationOptions Everything = new() { AttributesToSkip = 0, IgnoreInaccessible = false, RecurseSubdirectories = false };

    /// <summary>Les dossiers qu'il contient, dans l'ordre des noms (en minuscules sous Windows).</summary>
    public static List<string> Subfolders(string folder) => [.. List(() => Directory.EnumerateDirectories(folder, "*", Everything)).Order(PathOrder)];

    /// <summary>Les fichiers qu'il contient, dans le même ordre.</summary>
    public static List<string> Files(string folder) => [.. List(() => Directory.EnumerateFiles(folder, "*", Everything)).Order(PathOrder)];

    /// <summary>Les fichiers et dossiers, dans l'ordre des noms tels quels (point de code par point de code).</summary>
    public static List<string> Entries(string folder) => [.. List(() => Directory.EnumerateFileSystemEntries(folder, "*", Everything)).OrderBy(x => Path.GetFileName(x) ?? string.Empty, ScanText.CodePointOrder)];

    /// <summary>Les fichiers d'un dossier dont l'extension (en minuscules) est dans `extensions`, dans l'ordre des noms.</summary>
    public static List<string> FilesWithExtensions(string folder, IReadOnlySet<string> extensions) => [.. Files(folder).Where(x => extensions.Contains(Suffix(Path.GetFileName(x)).ToLowerInvariant()))];

    /// <summary>L'ordre de deux chemins d'un même dossier : leurs noms, en minuscules sous Windows.</summary>
    public static readonly IComparer<string> PathOrder = Comparer<string>.Create((x, y) => ScanText.NameOrder.Compare(Path.GetFileName(x), Path.GetFileName(y)));

    /// <summary>(taille, date de modification en secondes) d'un fichier, ou null s'il ne se lit pas.</summary>
    public static (long Size, long Mtime)? Stat(string path)
    {
        try
        {
            var info = new FileInfo(path);

            return info.Exists ? (info.Length, Seconds(info.LastWriteTimeUtc)) : null;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    /// <summary>Les secondes depuis 1970, arrondies vers le bas.</summary>
    public static long Seconds(DateTime utc) => (long)Math.Floor((utc - DateTime.UnixEpoch).TotalSeconds);

    public static bool IsFile(string path) => File.Exists(path);

    public static bool IsFolder(string path) => Directory.Exists(path);

    /// <summary>L'extension d'un nom : à partir du dernier point, sauf en tête (« .cache » n'en a pas) ; « nom. » a l'extension « . ».</summary>
    public static string Suffix(string name)
    {
        int dot = name.LastIndexOf('.');

        return dot > 0 ? name[dot..] : string.Empty;
    }

    /// <summary>Le nom sans son extension.</summary>
    public static string Stem(string name)
    {
        int dot = name.LastIndexOf('.');

        return dot > 0 ? name[..dot] : name;
    }

    /// <summary>Le chemin relatif à `root`, séparé par « / » ; « . » pour `root` lui-même.</summary>
    public static string Relative(string root, string path) => Path.GetRelativePath(root, path).Replace('\\', '/');

    private static List<string> List(Func<IEnumerable<string>> read)
    {
        try
        {
            return [.. read()];
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return [];
        }
    }
}
