using System.Globalization;
using System.Text;
using System.Text.Json.Nodes;
using MediaHub.Catalog;
using MediaHub.Data;
using MediaHub.Http;
using MediaHub.Requests;
using MediaHub.Scan;

namespace MediaHub.Inbox;

/// <summary>Un refus de la boîte de réception.</summary>
public sealed class InboxError(int status, string message) : HttpError(status, message);

/// <summary>Les noms de la boîte : ce qu'un envoi peut s'appeler, et ce qu'un dossier de compte peut s'appeler.</summary>
public static class InboxNames
{
    public const string Part = ".part";
    public const int Depth = 4;
    private const int NameBytes = 200;
    private const int FolderBytes = 120;
    private const string FolderFallback = "compte";

    /// <summary>Vidéo, audio, livre, sous-titres, archive zip : la liste est l'autorisation, tout le reste est refusé.</summary>
    public static readonly string[] Extensions = [.. new[] { ".mkv", ".mp4", ".m4v", ".avi", ".mov", ".wmv", ".webm", ".mpg", ".mpeg", ".m2ts", ".flv", ".ogv", ".flac", ".mp3", ".m4a", ".aac", ".ogg", ".opus", ".wav", ".wma", ".ape", ".wv", ".epub", ".cbz", ".cbr", ".cb7", ".pdf", ".mobi", ".azw3", ".fb2", ".srt", ".ass", ".ssa", ".vtt", ".sub", ".idx", ".sup", ".zip" }.Order(StringComparer.Ordinal)];

    /// <summary>Les noms que Windows n'ouvre pas comme des fichiers, ports à chiffre en exposant et console compris.</summary>
    private static readonly HashSet<string> Reserved = ["CON", "PRN", "AUX", "NUL", "CONIN$", "CONOUT$", .. from port in new[] { "COM", "LPT" } from n in "123456789¹²³" select $"{port}{n}"];

    /// <summary>Ni séparateur, ni caractère que Windows refuse, ni contrôle, mise en forme, substitution, privé, non attribué, ni fin de ligne ou de paragraphe.</summary>
    public static bool IsSafe(Rune rune) => rune.Value >= 128 || !"<>:\"/\\|?*".Contains((char)rune.Value) ? !RequestRules.IsOther(rune) && Rune.GetUnicodeCategory(rune) is not (UnicodeCategory.LineSeparator or UnicodeCategory.ParagraphSeparator) : false;

    /// <summary>Le nom sous lequel ranger un fichier : le dernier élément du chemin, les caractères douteux remplacés par `_`, ni point ni espace aux bords, un nom réservé préfixé, coupé à 200 octets en gardant l'extension. 400 s'il ne reste rien ; 415 pour une extension refusée.</summary>
    public static string CleanName(string? raw)
    {
        if (raw is null)
            throw new InboxError(400, "nom du fichier attendu (?name=…)");

        string name = ScanText.ToForm(raw, NormalizationForm.FormC).Replace('\\', '/');
        name = Safe(name[(name.LastIndexOf('/') + 1)..]).Trim(' ', '.');

        if (name.Length == 0)
            throw new InboxError(400, "nom du fichier vide ou illisible");

        (string stem, string extension) = SplitExtension(name);

        if (!Extensions.Contains(extension.ToLowerInvariant()))
            throw new InboxError(415, "type de fichier refusé : " + (extension.Length > 0 ? $"« {RequestStore.Head(extension, 12)} »" : "pas d'extension"));

        stem = stem.TrimEnd(' ', '.');

        if (IsReserved(stem))
            stem = "_" + stem;

        return Bytes(stem, NameBytes - Encoding.UTF8.GetByteCount(extension)).TrimEnd(' ', '.') + extension;
    }

    /// <summary>Ce nom peut-il être celui d'un fichier fini de la boîte ? Ni séparateur, ni caractère douteux, ni point au début, ni point ou espace à la fin, ni `.part` en toute casse.</summary>
    public static bool IsStoredName(string? name) => name is not null && ByteCount(name) is > 0 and <= 255 && name == name.Trim(' ', '.') && !name.EndsWith(Part, StringComparison.OrdinalIgnoreCase) && name.EnumerateRunes().All(IsSafe);

    /// <summary>Le nom du dossier d'un compte, d'après son nom : les règles de fond de `CleanName`, sans extension, coupé à 120 octets, jamais vide.</summary>
    public static string CleanFolder(string? raw)
    {
        string name = Safe(ScanText.ToForm(raw ?? string.Empty, NormalizationForm.FormC)).Trim(' ', '.');

        if (name.Length > 0 && IsReserved(name))
            name = "_" + name;

        name = Bytes(name, FolderBytes).TrimEnd(' ', '.');

        return name.Length > 0 ? name : FolderFallback;
    }

    /// <summary>Le chemin relatif d'un sous-dossier, en segments nettoyés ; 400 pour un segment vide, `.` ou `..`, un antislash, ou plus de 4 niveaux.</summary>
    public static string[] CleanDir(string? raw)
    {
        if (string.IsNullOrEmpty(raw))
            return [];

        if (raw.Contains('\\'))
            throw new InboxError(400, "« \\ » n'est pas un séparateur de dossiers : sépare-les par « / » (?dir=…)");

        string[] segments = raw.Split('/', Depth + 1);

        if (segments.Length > Depth)
            throw new InboxError(400, $"dossiers trop profonds : {Depth} niveaux au plus");

        return [.. segments.Select(x => ScanText.ToForm(x, NormalizationForm.FormC).Trim(' ', '.').Length == 0 ? throw new InboxError(400, "segment de dossier vide, « . » ou « .. » refusé") : CleanFolder(ScanText.ToForm(x, NormalizationForm.FormC)))];
    }

    /// <summary>Ce nom peut-il être celui d'un dossier de la boîte ? Un seul élément de chemin, sans caractère douteux, ni point ni espace aux bords, pas un nom réservé, 255 octets au plus.</summary>
    public static bool IsFolderName(string? name) => name is not null && ByteCount(name) is > 0 and <= 255 && name == name.Trim(' ', '.') && name.EnumerateRunes().All(IsSafe) && !IsReserved(name);

    /// <summary>La clé qui compare des noms comme NTFS et SMB : sans casse ni forme Unicode.</summary>
    public static string Same(string name) => ScanText.CaseFold(ScanText.ToForm(name, NormalizationForm.FormC));

    /// <summary>(nom, extension) comme os.path.splitext : les points du début ne marquent pas d'extension.</summary>
    public static (string Stem, string Extension) SplitExtension(string name)
    {
        int dot = name.LastIndexOf('.');

        return dot > 0 && name[..dot].Any(x => x != '.') ? (name[..dot], name[dot..]) : (name, string.Empty);
    }

    private static bool IsReserved(string name) => Reserved.Contains(name.Split('.')[0].TrimEnd().ToUpperInvariant());

    private static string Safe(string name) => string.Concat(name.EnumerateRunes().Select(x => IsSafe(x) ? x.ToString() : "_"));

    /// <summary>Les `limit` premiers octets UTF-8 du texte, sans couper un caractère.</summary>
    private static string Bytes(string text, int limit)
    {
        StringBuilder kept = new();
        int used = 0;

        foreach (Rune rune in text.EnumerateRunes())
        {
            if ((used += rune.Utf8SequenceLength) > limit)
                break;

            kept.Append(rune.ToString());
        }

        return kept.ToString();
    }

    private static int ByteCount(string name)
    {
        try
        {
            return new UTF8Encoding(false, true).GetByteCount(name);
        }
        catch (EncoderFallbackException)
        {
            return 0;
        }
    }
}

/// <summary>La boîte de réception : les fichiers que des comptes autorisés envoient, rangés sous HUB_INBOX dans un dossier par compte, nommé d'après le compte et fixé dans la base à la première utilisation. Jamais analysés, servis seulement à l'administrateur ; aucun chemin ne sort de la boîte ni du dossier du compte, aucun lien n'est suivi.</summary>
public sealed class InboxStore(HubConfig config, Database database)
{
    private const int Chunk = 1 << 20;
    private const int SameName = 999;
    private const int MaxSubfolders = 1000;
    private const int Stale = 24 * 3600;

    private readonly Lock _counters = new();
    private readonly object _names = new();
    private int _active;
    private long _pending;

    public string Root => config.Inbox;

    public sealed record StoredFile(string Account, string Dir, string Name, long Size, long Date);

    /// <summary>Le nom du dossier du compte, ou null s'il n'en a pas encore.</summary>
    public string? FolderOf(string uid) => database.One("SELECT inbox_dir FROM users WHERE id=@1", x => x.Text("inbox_dir"), uid) is { Length: > 0 } name ? name : null;

    /// <summary>{dossier: nom du compte} des comptes qui existent ; un dossier absent est celui d'un compte supprimé.</summary>
    public Dictionary<string, string> Owners() => database.Query("SELECT name, inbox_dir FROM users WHERE inbox_dir IS NOT NULL AND inbox_dir <> ''", x => (x.Text("inbox_dir"), x.Text("name"))).GroupBy(x => x.Item1).ToDictionary(x => x.Key, x => x.Last().Item2);

    /// <summary>Les fichiers finis, du plus récent au plus ancien, de tous les comptes ou de `uid`, sous-dossiers compris.</summary>
    public List<StoredFile> Listing(string? uid = null)
    {
        IEnumerable<string> accounts = uid is null ? AccountFolders() : FolderOf(uid) is string name && Folder(name) is string folder ? [folder] : [];

        return [.. accounts.SelectMany(FilesOf).OrderByDescending(x => x.Date).ThenBy(x => x.Account, ScanText.CodePointOrder).ThenBy(x => x.Dir, ScanText.CodePointOrder).ThenBy(x => x.Name, ScanText.CodePointOrder)];
    }

    public long Used(string uid) => Listing(uid).Sum(x => x.Size);

    /// <summary>Le fichier fini `name` du dossier `folderName` (et de son sous-dossier `sub`) ; 404 pour tout le reste.</summary>
    public string PathOf(string folderName, string name, string? sub)
    {
        (string account, string folder) = Locate(folderName, sub);

        if (!InboxNames.IsStoredName(name))
            throw new InboxError(404, "fichier introuvable");

        string path = Path.Combine(folder, name);
        bool listed = Entries(folder).Any(x => InboxNames.Same(x.Name) == InboxNames.Same(name) && InboxNames.IsStoredName(x.Name) && IsRegularFile(x));

        return listed && File.Exists(path) && !IsLink(path) && Confined(path, account) ? path : throw new InboxError(404, "fichier introuvable");
    }

    /// <summary>Supprime le fichier ; le sous-dossier qu'il laisse vide part avec lui, jamais le dossier du compte.</summary>
    public void Remove(string folderName, string name, string? sub)
    {
        string path = PathOf(folderName, name, sub);

        try
        {
            if (!File.Exists(path))
                throw new InboxError(404, "fichier introuvable");

            File.Delete(path);
        }
        catch (Exception e) when (e is FileNotFoundException or DirectoryNotFoundException)
        {
            throw new InboxError(404, "fichier introuvable");
        }

        Prune([Path.GetDirectoryName(path)!], Folder(folderName));
    }

    /// <summary>Range les `length` octets de `source` dans le dossier du compte (ou son sous-dossier), sous un nom nettoyé, sans jamais écraser ; le fichier s'écrit dans `.part`, renommé quand tout est là.</summary>
    public async Task<JsonObject> ReceiveAsync(string uid, string? rawName, Stream source, long length, string? rawDir, Action<long> sent, CancellationToken cancel)
    {
        string name = InboxNames.CleanName(rawName);
        string[] parts = InboxNames.CleanDir(rawDir);

        using (Admit(uid, length))
        {
            string folderName = FolderFor(uid);
            string account = Folder(folderName) ?? throw Unusable($"le dossier « {folderName} » n'est pas un dossier de la boîte", "lien, jonction ou dossier absent");
            List<string> touched = [];
            string folder, final;

            try
            {
                FileStream output;
                (folder, final, output) = Stage(account, parts, name, touched);
                await WriteAsync(folder, final, output, source, length, sent, cancel);
            }
            finally
            {
                Prune(touched, account);
            }

            return new JsonObject { ["name"] = final, ["size"] = length, ["account"] = folderName, ["dir"] = Path.GetRelativePath(account, folder) is "." ? string.Empty : Path.GetRelativePath(account, folder).Replace('\\', '/') };
        }
    }

    /// <summary>Au démarrage : la boîte existe, le serveur peut y écrire, et elle ne recoupe ni HUB_DATA ni une bibliothèque ; null si tout va bien, sinon le message à montrer.</summary>
    public string? Check()
    {
        List<string> found = Overlaps();

        if (config.Libraries.Any(x => Overlap(Root, x.Path).Length > 0))
            return string.Join(' ', found);

        List<string> problems = [];

        try
        {
            Directory.CreateDirectory(Root);
            using (new FileStream(Path.Combine(Root, $".essai-{Guid.NewGuid():N}"), FileMode.CreateNew, FileAccess.Write, FileShare.None, 1, FileOptions.DeleteOnClose))
            { }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            problems.Add($"la boîte de réception ({Root}) n'est pas utilisable : {e.Message} ; les envois seront refusés (vérifie HUB_INBOX et les droits d'écriture du conteneur).");
        }

        if (Unmounted())
            problems.Add($"HUB_INBOX ({Root}) est donné hors de HUB_DATA mais n'est pas un point de montage : si le dataset n'est pas monté sur ce chemin dans le yaml, les envois s'écrivent dans le conteneur lui-même et seront perdus au redéploiement. (Un sous-dossier d'un volume monté est normal : ignore ce message.)");

        problems.AddRange(found);

        return problems.Count > 0 ? string.Join(' ', problems) : null;
    }

    /// <summary>La boîte est hors de HUB_DATA et n'est pas un point de montage ; faux quand on ne sait pas (Windows, /proc illisible).</summary>
    private bool Unmounted()
    {
        if (OperatingSystem.IsWindows() || Overlap(Root, config.Data).Length > 0)
            return false;

        try
        {
            string root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(Root));

            return !File.ReadLines("/proc/self/mounts").Select(x => x.Split(' ')).Where(x => x.Length > 1).Any(x => System.Text.RegularExpressions.Regex.Replace(x[1], @"\\([0-7]{3})", y => ((char)Convert.ToInt32(y.Groups[1].Value, 8)).ToString()) == root);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    /// <summary>Au démarrage : le dossier d'un compte nommé d'après son identifiant (celui d'avant) est renommé d'après le nom du compte ; rien n'est écrasé, un dossier qui résiste garde son ancien nom.</summary>
    public int Migrate()
    {
        List<(string Id, string Name)> users;

        try
        {
            users = database.Query("SELECT id, name FROM users", x => (x.Text("id"), x.Text("name")));
        }
        catch (Exception e)
        {
            Console.Error.WriteLine($"boîte de réception : migration impossible ({e.Message})");

            return 0;
        }

        int done = 0;

        foreach ((string id, string name) in users)
        {
            try
            {
                done += MigrateOne(id, name);
            }
            catch (Exception e)
            {
                Console.Error.WriteLine($"boîte de réception : le dossier du compte « {name} » garde son ancien nom ({e.Message})");
            }
        }

        return done;
    }

    /// <summary>Efface les `.part` vieux de plus d'un jour (un envoi abandonné par un arrêt brutal), sous-dossiers compris ; rend leur nombre.</summary>
    public int Sweep()
    {
        DateTime limit = DateTime.UtcNow.AddSeconds(-Stale);
        int removed = 0;

        foreach (string account in AccountFolders())
        {
            List<string> emptied = [];

            foreach ((string folder, _, List<FileSystemInfo> entries) in Tree(account))
            {
                int gone = entries.Count(x => x.Name.EndsWith(InboxNames.Part, StringComparison.OrdinalIgnoreCase) && IsRegularFile(x) && x.LastWriteTimeUtc < limit && Discard(x.FullName));
                removed += gone;

                if (gone > 0)
                    emptied.Add(folder);
            }

            Prune(emptied, account);
        }

        return removed;
    }

    /// <summary>Nettoie tout de suite, puis une fois par jour.</summary>
    public void KeepClean()
    {
        SweepQuietly();
        new Thread(() =>
        {
            while (true)
            {
                Thread.Sleep(TimeSpan.FromSeconds(Stale));
                SweepQuietly();
            }
        }) { Name = "inbox-sweep", IsBackground = true }.Start();
    }

    private void SweepQuietly()
    {
        try
        {
            Sweep();
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            Console.Error.WriteLine($"boîte de réception : nettoyage impossible ({e.Message})");
        }
    }

    // --- Le dossier d'un compte ---------------------------------------------------

    /// <summary>Le dossier du compte, créé à la première utilisation sous le verrou des noms : le nom du compte nettoyé, avec « (2) »… s'il est pris à la casse près. 400 pour un compte inconnu.</summary>
    private string FolderFor(string uid)
    {
        lock (_names)
        {
            (string Name, string Dir) row = database.Query("SELECT name, inbox_dir FROM users WHERE id=@1", x => (x.Text("name"), x.Text("inbox_dir")), uid).Cast<(string, string)?>().FirstOrDefault() ?? throw new InboxError(400, "compte invalide");
            Usable();

            if (row.Dir.Length > 0 && InboxNames.IsFolderName(row.Dir))
            {
                MakeFolder(row.Dir);

                return row.Dir;
            }

            HashSet<string> taken = Taken();

            foreach (string candidate in Numbered(InboxNames.CleanFolder(row.Name)))
                if (!taken.Contains(InboxNames.Same(candidate)) && Created(candidate))
                    return Keep(uid, candidate, row.Dir);

            throw new InboxError(409, "trop de dossiers de même nom dans la boîte");
        }
    }

    /// <summary>Les noms de dossier pris, à la casse près : ceux du disque et ceux que la base attribue.</summary>
    private HashSet<string> Taken() => [.. Entries(Root).Select(x => InboxNames.Same(x.Name)), .. database.Query("SELECT inbox_dir FROM users WHERE inbox_dir IS NOT NULL AND inbox_dir <> ''", x => InboxNames.Same(x.Text("inbox_dir")))];

    private static IEnumerable<string> Numbered(string name)
    {
        yield return name;

        for (int number = 2; number <= SameName; number++)
            yield return $"{name} ({number})";
    }

    private bool Created(string name)
    {
        string path = Path.Combine(Root, name);

        if (Directory.Exists(path) || File.Exists(path))
            return false;

        try
        {
            Directory.CreateDirectory(path);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            throw Unusable($"dossier « {name} » impossible à créer", e.Message);
        }

        return true;
    }

    /// <summary>Fixe `candidate` dans la base ; si la base en garde un autre, le dossier qu'on vient de faire est retiré (vide) et l'autre est repris.</summary>
    private string Keep(string uid, string candidate, string stale)
    {
        string kept;

        try
        {
            kept = Record(uid, candidate, stale);
        }
        catch
        {
            RemoveEmpty(candidate);

            throw;
        }

        if (kept != candidate)
        {
            RemoveEmpty(candidate);

            if (!InboxNames.IsFolderName(kept))
                throw Unusable($"le dossier « {kept} » de la base n'est pas un nom de dossier", "base modifiée pendant l'envoi");

            MakeFolder(kept);
        }

        return kept;
    }

    private string Record(string uid, string name, string stale = "")
    {
        database.Execute("UPDATE users SET inbox_dir=@1 WHERE id=@2 AND (inbox_dir IS NULL OR inbox_dir='' OR inbox_dir=@3)", name, uid, stale);

        return FolderOf(uid) ?? name;
    }

    private void RemoveEmpty(string name)
    {
        try
        {
            Directory.Delete(Path.Combine(Root, name), false);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        { }
    }

    private void MakeFolder(string name)
    {
        try
        {
            Directory.CreateDirectory(Path.Combine(Root, name));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            throw Unusable($"dossier « {name} » impossible à créer", e.Message);
        }
    }

    private void Usable()
    {
        try
        {
            Directory.CreateDirectory(Root);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            throw Unusable($"{Root} introuvable et impossible à créer", e.Message);
        }
    }

    /// <summary>Le journal dit quoi (avec le chemin), le client lit un message sans chemin : 503.</summary>
    private static InboxError Unusable(string what, string error)
    {
        Console.Error.WriteLine($"boîte de réception : {what} ({error})");

        return new InboxError(503, "la boîte de réception du serveur est inutilisable : préviens l'administrateur");
    }

    private int MigrateOne(string uid, string accountName)
    {
        lock (_names)
        {
            string? current = FolderOf(uid);

            if ((current is not null && InboxNames.IsFolderName(current) && current != uid) || !InboxNames.IsFolderName(uid) || !IsRealFolder(Path.Combine(Root, uid)) || HeldByOther(uid, uid))
                return 0;

            if (current is null || !InboxNames.IsFolderName(current))
                Record(uid, uid, current ?? string.Empty);

            HashSet<string> taken = Taken();
            taken.Remove(InboxNames.Same(uid));
            string target = Numbered(InboxNames.CleanFolder(accountName)).FirstOrDefault(x => !taken.Contains(InboxNames.Same(x))) ?? throw new InboxError(409, "trop de dossiers de même nom dans la boîte");

            if (target == uid)
                return 0;

            string old = Path.Combine(Root, uid), renamed = Path.Combine(Root, target);

            if ((Directory.Exists(renamed) || File.Exists(renamed)) && InboxNames.Same(target) != InboxNames.Same(uid))
                throw new InboxError(409, $"« {target} » existe déjà");

            Directory.Move(old, renamed);

            try
            {
                database.Execute("UPDATE users SET inbox_dir=@1 WHERE id=@2", target, uid);
            }
            catch
            {
                Directory.Move(renamed, old);

                throw;
            }

            return 1;
        }
    }

    private bool HeldByOther(string uid, string name) => database.Query("SELECT inbox_dir FROM users WHERE id<>@1 AND inbox_dir IS NOT NULL AND inbox_dir<>''", x => x.Text("inbox_dir"), uid).Any(x => InboxNames.Same(x) == InboxNames.Same(name));

    // --- Chemins ------------------------------------------------------------------

    private static bool IsLink(string path) => (File.Exists(path) || Directory.Exists(path)) && new FileInfo(path).Attributes.HasFlag(FileAttributes.ReparsePoint);

    private static bool IsRealFolder(string path) => Directory.Exists(path) && !IsLink(path);

    private static bool IsRegularFile(FileSystemInfo entry) => entry is FileInfo && !entry.Attributes.HasFlag(FileAttributes.ReparsePoint) && entry.Exists;

    /// <summary>Le chemin avec chaque lien ou jonction remplacé par sa cible.</summary>
    private static string Real(string path)
    {
        string full = Path.GetFullPath(path);
        string current = Path.GetPathRoot(full)!;

        foreach (string part in full[current.Length..].Split(Path.DirectorySeparatorChar, StringSplitOptions.RemoveEmptyEntries))
        {
            current = Path.Combine(current, part);
            FileSystemInfo info = Directory.Exists(current) ? new DirectoryInfo(current) : new FileInfo(current);

            if (info.Exists && info.LinkTarget is not null && info.ResolveLinkTarget(true) is FileSystemInfo target)
                current = target.FullName;
        }

        return current;
    }

    /// <summary>`path` résolu reste-t-il sous `parent` résolu ? La casse est ignorée sous Windows ; une résolution qui échoue refuse.</summary>
    private static bool Inside(string path, string parent)
    {
        try
        {
            StringComparison casing = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
            string real = Path.TrimEndingDirectorySeparator(Real(path)), wanted = Path.TrimEndingDirectorySeparator(Real(parent));

            return real.Equals(wanted, casing) || DiskPath.IsBelow(real, wanted, casing);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return false;
        }
    }

    private bool Confined(string path, string account) => Inside(path, Root) && Inside(path, account);

    /// <summary>Le dossier `name` de la boîte, ou null : pas un nom de dossier, absent, lien ou jonction, ou hors de la boîte une fois résolu.</summary>
    private string? Folder(string? name)
    {
        if (!InboxNames.IsFolderName(name))
            return null;

        string folder = Path.Combine(Root, name!);

        return IsRealFolder(folder) && Inside(folder, Root) ? folder : null;
    }

    private List<string> AccountFolders() => [.. Entries(Root).Where(x => x is DirectoryInfo).Select(x => Folder(x.Name)).OfType<string>()];

    private static List<FileSystemInfo> Entries(string folder)
    {
        try
        {
            return [.. new DirectoryInfo(folder).EnumerateFileSystemInfos()];
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or System.Security.SecurityException)
        {
            return [];
        }
    }

    private bool IsSubfolder(FileSystemInfo entry, string account) => entry is DirectoryInfo && InboxNames.IsFolderName(entry.Name) && IsRealFolder(entry.FullName) && Confined(entry.FullName, account);

    /// <summary>(dossier, chemin relatif, entrées) du dossier du compte puis de ses sous-dossiers, jusqu'à 4 niveaux ; aucun lien n'est descendu.</summary>
    private IEnumerable<(string Folder, string[] Relative, List<FileSystemInfo> Entries)> Tree(string account)
    {
        Stack<(string, string[])> pending = new([(account, Array.Empty<string>())]);

        while (pending.TryPop(out (string Folder, string[] Relative) next))
        {
            List<FileSystemInfo> entries = Entries(next.Folder);

            yield return (next.Folder, next.Relative, entries);

            if (next.Relative.Length < InboxNames.Depth)
                foreach (FileSystemInfo entry in entries.Where(x => IsSubfolder(x, account)))
                    pending.Push((entry.FullName, [.. next.Relative, entry.Name]));
        }
    }

    /// <summary>(dossier du compte, dossier du fichier) ; 404 pour un compte inconnu, un chemin invalide, un dossier absent ou que la liste ne donne pas sous ce nom, un lien ou un chemin qui sort du dossier du compte.</summary>
    private (string Account, string Folder) Locate(string folderName, string? sub)
    {
        string? account = Folder(folderName);
        string[] parts = string.IsNullOrEmpty(sub) ? [] : sub.Split('/', InboxNames.Depth + 1);

        if (parts.Length > InboxNames.Depth || !parts.All(InboxNames.IsFolderName) || account is null)
            throw new InboxError(404, "fichier introuvable");

        string folder = account;

        foreach (string segment in parts)
        {
            bool listed = Entries(folder).Any(x => InboxNames.Same(x.Name) == InboxNames.Same(segment));
            folder = Path.Combine(folder, segment);

            if (!listed || !IsRealFolder(folder) || !Confined(folder, account))
                throw new InboxError(404, "fichier introuvable");
        }

        return (account, folder);
    }

    private IEnumerable<StoredFile> FilesOf(string account)
    {
        foreach ((_, string[] relative, List<FileSystemInfo> entries) in Tree(account))
            foreach (FileInfo file in entries.OfType<FileInfo>().Where(x => InboxNames.IsStoredName(x.Name) && IsRegularFile(x)))
                yield return new StoredFile(Path.GetFileName(account), string.Join('/', relative), file.Name, file.Length, (long)Math.Floor((file.LastWriteTimeUtc - DateTime.UnixEpoch).TotalSeconds));
    }

    /// <summary>Retire de `folders` ceux qui sont vides, et remonte aux parents devenus vides, sans jamais toucher au dossier du compte.</summary>
    private void Prune(IEnumerable<string> folders, string? account)
    {
        if (account is null)
            return;

        lock (_names)
            foreach (string start in folders)
                for (string? folder = start; folder is not null && IsBelow(folder, account); folder = Path.GetDirectoryName(folder))
                {
                    try
                    {
                        Directory.Delete(folder, false);
                    }
                    catch (Exception e) when (e is IOException or UnauthorizedAccessException)
                    {
                        break;
                    }
                }
    }

    private static bool IsBelow(string folder, string account) => DiskPath.IsBelow(Path.GetFullPath(folder), Path.TrimEndingDirectorySeparator(Path.GetFullPath(account)));

    // --- Réception ----------------------------------------------------------------

    /// <summary>La place libre du volume où se trouve ce dossier, comme `shutil.disk_usage` du hub Python : hors Windows, `statvfs` du dossier lui-même, pas de `/`, sinon un volume monté sur la boîte n'est pas celui que l'on mesure.</summary>
    public static long FreeSpace(string folder)
    {
        if (OperatingSystem.IsWindows())
            return new DriveInfo(Path.GetPathRoot(Path.GetFullPath(folder))!).TotalFreeSpace;

        return new DriveInfo(Path.GetFullPath(folder)).AvailableFreeSpace;
    }

    /// <summary>Accepte (ou refuse) un envoi avant d'en lire un octet : compte inconnu (400), boîte inutilisable (503), place (507), envois en cours (429).</summary>
    private Releasing Admit(string uid, long length)
    {
        if (database.One("SELECT id FROM users WHERE id=@1", x => x.Text("id"), uid) is null)
            throw new InboxError(400, "compte invalide");

        Usable();

        lock (_counters)
        {
            long free;

            try
            {
                free = FreeSpace(Root);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException)
            {
                throw Unusable($"espace libre illisible sur {Root}", e.Message);
            }

            if (free - _pending - length < config.InboxKeepFree)
                throw new InboxError(507, "plus assez de place sur le serveur pour ce fichier");

            if (_active >= config.InboxMaxUploads)
                throw new InboxError(429, "trop d'envois en cours : réessaie dans un moment");

            _active++;
            _pending += length;
        }

        return new Releasing(() =>
        {
            lock (_counters)
            {
                _active--;
                _pending -= length;
            }
        });
    }

    /// <summary>(dossier, nom retenu, `.part` ouvert) : le dossier du chemin sous celui du compte, créé s'il manque, tout sous le verrou des noms.</summary>
    private (string, string, FileStream) Stage(string account, string[] parts, string name, List<string> touched)
    {
        lock (_names)
        {
            string folder = account;
            int index = 0;

            for (; index < parts.Length; index++)
            {
                string? found = Child(account, folder, parts[index]);

                if (found is null)
                    break;

                folder = found;
            }

            if (index < parts.Length)
            {
                int have = Tree(account).Count() - 1;

                if (have + parts.Length - index > MaxSubfolders)
                    throw new InboxError(409, $"trop de sous-dossiers dans ton dossier ({MaxSubfolders} au plus)");

                foreach (string segment in parts[index..])
                {
                    folder = Path.Combine(folder, segment);

                    if (Directory.Exists(folder) || File.Exists(folder))
                        throw new InboxError(409, $"« {segment} » existe déjà sous un autre nom ou n'est pas un dossier ordinaire : choisis un autre nom");

                    try
                    {
                        Directory.CreateDirectory(folder);
                    }
                    catch (Exception e) when (e is IOException or UnauthorizedAccessException)
                    {
                        throw Unusable($"dossier « {folder} » impossible à créer", e.Message);
                    }

                    touched.Add(folder);
                }
            }

            if (!Confined(folder, account))
                throw Unusable($"le dossier « {folder} » sort du dossier du compte", "lien ou jonction non reconnu");

            touched.Add(folder);
            (string final, FileStream output) = OpenPart(folder, name);

            return (folder, final, output);
        }
    }

    /// <summary>Le sous-dossier de `parent` qui se confond avec `segment`, ou null ; 409 si ce nom est pris par un fichier ou un lien.</summary>
    private string? Child(string account, string parent, string segment)
    {
        foreach (FileSystemInfo entry in Entries(parent).Where(x => InboxNames.Same(x.Name) == InboxNames.Same(segment)))
        {
            if (!(InboxNames.IsFolderName(entry.Name) && IsRealFolder(entry.FullName)))
            {
                Console.Error.WriteLine($"boîte de réception : « {entry.FullName} » n'est pas un dossier ordinaire (fichier, lien ou jonction)");

                throw new InboxError(409, $"« {segment} » : un fichier ou un lien porte déjà ce nom");
            }

            return Confined(entry.FullName, account) ? entry.FullName : throw Unusable($"le dossier « {entry.FullName} » sort du dossier du compte", "lien ou jonction non reconnu");
        }

        return null;
    }

    /// <summary>(nom retenu, `.part` ouvert) : `name`, ou « nom (2).ext » s'il est pris, par un fichier ou un envoi en cours ; le `.part` est créé sans écraser.</summary>
    private (string, FileStream) OpenPart(string folder, string name)
    {
        (string stem, string extension) = InboxNames.SplitExtension(name);

        for (int number = 1; number <= SameName; number++)
        {
            string candidate = number == 1 ? name : $"{stem} ({number}){extension}";
            string path = Path.Combine(folder, candidate);

            if (File.Exists(path) || Directory.Exists(path))
                continue;

            try
            {
                return (candidate, new FileStream(path + InboxNames.Part, FileMode.CreateNew, FileAccess.Write, FileShare.None, 1, FileOptions.Asynchronous));
            }
            catch (IOException) when (File.Exists(path + InboxNames.Part) || Directory.Exists(path + InboxNames.Part))
            {
                continue;
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                throw Unusable($"« {candidate + InboxNames.Part} » impossible à créer dans {folder}", e.Message);
            }
        }

        throw new InboxError(409, "trop de fichiers du même nom");
    }

    /// <summary>Copie le corps dans `.part` puis le publie sans rien écraser ; le `.part` est effacé si l'envoi échoue.</summary>
    private async Task WriteAsync(string folder, string final, FileStream output, Stream source, long length, Action<long> sent, CancellationToken cancel)
    {
        string part = Path.Combine(folder, final + InboxNames.Part);
        bool stored = false;

        try
        {
            long got = 0;

            await using (output)
            {
                byte[] buffer = new byte[Chunk];

                while (got < length)
                {
                    int read = await source.ReadAsync(buffer.AsMemory(0, (int)Math.Min(Chunk, length - got)), cancel);

                    if (read == 0)
                        break;

                    sent(read);

                    try
                    {
                        await output.WriteAsync(buffer.AsMemory(0, read), cancel);
                    }
                    catch (IOException)
                    {
                        throw new InboxError(507, "écriture impossible : le disque du serveur est peut-être plein");
                    }

                    got += read;
                }
            }

            if (got != length)
                throw new InboxError(400, $"envoi interrompu : {got} octets reçus sur {length}");

            lock (_names)
            {
                string target = Path.Combine(folder, final);

                if (File.Exists(target) || Directory.Exists(target))
                    throw new InboxError(409, "un fichier de ce nom est apparu pendant l'envoi : recommence");

                try
                {
                    File.Move(part, target);
                }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException)
                {
                    throw Unusable($"« {final + InboxNames.Part} » impossible à renommer dans {folder}", e.Message);
                }
            }

            stored = true;
        }
        finally
        {
            if (!stored)
                Discard(part);
        }
    }

    private static bool Discard(string path)
    {
        try
        {
            if (!File.Exists(path))
                return false;

            File.Delete(path);

            return true;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    // --- Démarrage ------------------------------------------------------------------

    /// <summary>"same", "inside_it" (`other` est dans la boîte), "inside" (la boîte est dans `other`) ou "" : rien en commun.</summary>
    private static string Overlap(string box, string other)
    {
        try
        {
            StringComparison casing = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
            string one = Path.TrimEndingDirectorySeparator(Real(box)), two = Path.TrimEndingDirectorySeparator(Real(other));

            if (one.Equals(two, casing))
                return "same";

            return DiskPath.IsBelow(two, one, casing) ? "inside_it" : DiskPath.IsBelow(one, two, casing) ? "inside" : string.Empty;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return string.Empty;
        }
    }

    private List<string> Overlaps()
    {
        List<string> found = [];

        if (Overlap(Root, config.Data) is "same" or "inside_it")
            found.Add($"HUB_INBOX ({Root}) est le dossier de données (HUB_DATA) ou en contient : hub.db, img/ et posters/ y seraient pris pour des dossiers de compte et leur contenu pour des envois, listés et supprimables par l'administrateur. Choisis un dossier dédié (HUB_DATA/inbox par défaut, ou un dossier à côté).");

        foreach (MediaLibrary library in config.Libraries.Where(x => Overlap(Root, x.Path).Length > 0))
            found.Add($"HUB_INBOX ({Root}) recoupe la bibliothèque « {LibraryLabels.Shown(database, library)} » ({library.Path}) : les envois se mêleraient à la médiathèque (ou la boîte la contiendrait), que le hub ne doit jamais modifier. Choisis un dossier hors des bibliothèques.");

        return found;
    }
}

/// <summary>Fait `release` à la sortie du bloc.</summary>
public sealed class Releasing(Action release) : IDisposable
{
    public void Dispose() => release();
}
