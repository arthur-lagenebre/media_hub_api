using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using MediaHub.Scan;

namespace MediaHub.Jobs;

/// <summary>Les fichiers parasites : ceux que Windows et macOS sèment dans les dossiers, et les images de musique autres que la pochette ; comptés (les premiers nommés), et effacés sur demande.</summary>
public static partial class Junk
{
    private const int Sample = 20;              // les premiers fichiers que la simulation nomme : de quoi voir ce qui partirait avant de confirmer
    private const string ArtistPhoto = "artist.webp";
    private const string CandidatesFolder = "_covers";         // les pochettes entre lesquelles choisir : elles n'ont pas encore été choisies
    private const int ReadOnlyVolume = 30;      // EROFS

    private static readonly string[] Names = ["thumbs.db", "desktop.ini", ".ds_store", "albumartsmall.jpg"];
    private static readonly string[] SkippedFolders = [".zfs"];      // instantanés ZFS : lecture seule, et copies de tout

    /// <summary>Ce nom de fichier est-il un déchet ? Ceux de Windows ou de macOS ; en musique, toute image qui n'est ni la pochette, ni celle d'un album manquant, ni la photo d'un artiste.</summary>
    public static bool IsJunk(string name, bool music)
    {
        string folded = ScanText.CaseFold(name);

        if (Names.Contains(folded) || AlbumArt().IsMatch(name))
            return true;

        return music && MusicScanner.CoverExtensions.Contains(Extension(folded)) && !MusicScanner.IsAlbumCover(name) && folded != ArtistPhoto && MusicScanner.ParseWanted(name) is null;
    }

    /// <summary>Compte les fichiers parasites, et les efface si `apply` (de force) ; rend {found, removed, sample}.</summary>
    public static JsonObject Clean(IReadOnlyList<MediaLibrary> libraries, bool apply, Action<string> log)
    {
        int found = 0, removed = 0;
        List<string> sample = [];

        foreach (MediaLibrary library in libraries)
        {
            int readOnly = 0;

            foreach (string path in Walk(library.Path, library.Kind == "music"))
            {
                found++;

                if (sample.Count < Sample)
                    sample.Add($"{Path.GetFileName(Path.TrimEndingDirectorySeparator(library.Path))}/{Path.GetRelativePath(library.Path, path).Replace(Path.DirectorySeparatorChar, '/')}");

                if (apply)
                {
                    (bool erased, readOnly) = Erase(path, library, readOnly, log);
                    removed += erased ? 1 : 0;
                }
            }

            if (readOnly > 1)
                log($"  … et {readOnly - 1} autre(s) fichier(s) de {library.Path} sur ce volume en lecture seule.");
        }

        sample.Sort(ScanText.CodePointOrder);

        if (!apply)
        {
            foreach (string name in sample)
                log($"  {name}");

            if (found > sample.Count)
                log($"  … et {found - sample.Count} autre(s).");
        }

        log($"{found} fichier(s) de ce genre" + (apply ? $", {removed} effacé(s)." : " (simulation : rien n'a été effacé)."));

        return new JsonObject { ["found"] = found, ["removed"] = removed, ["sample"] = new JsonArray([.. sample.Select(x => (JsonNode)x)]) };
    }

    /// <summary>Le suffixe comme os.path.splitext le lit : les points de tête n'en font pas un.</summary>
    private static string Extension(string name)
    {
        int dot = name.LastIndexOf('.');
        int start = name.Length - name.TrimStart('.').Length;

        return dot > start ? name[dot..] : string.Empty;
    }

    /// <summary>Les chemins des fichiers parasites sous `root`, sans suivre les liens symboliques ni entrer dans .zfs (ni, en musique, dans les pochettes à choisir).</summary>
    private static IEnumerable<string> Walk(string root, bool music)
    {
        var pending = new Stack<string>([root]);

        while (pending.Count > 0)
        {
            string folder = pending.Pop();
            List<FileSystemInfo> children;

            try
            {
                children = [.. new DirectoryInfo(folder).EnumerateFileSystemInfos("*", new EnumerationOptions { AttributesToSkip = 0, IgnoreInaccessible = false })];
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                continue;
            }

            foreach (FileSystemInfo child in children.Where(x => x is FileInfo && x.LinkTarget is null && IsJunk(x.Name, music)))
                yield return child.FullName;

            foreach (FileSystemInfo child in children.Where(x => x is DirectoryInfo && x.LinkTarget is null && !SkippedFolders.Contains(x.Name) && !(music && ScanText.CaseFold(x.Name) == CandidatesFolder)).Reverse())
                pending.Push(child.FullName);
        }
    }

    /// <summary>Efface `path` de force ; rend (effacé ?, fichiers vus sur un volume en lecture seule). Une erreur est dite pour son fichier ; un volume en lecture seule, une seule fois.</summary>
    private static (bool Erased, int ReadOnly) Erase(string path, MediaLibrary library, int readOnly, Action<string> log)
    {
        try
        {
            ForceDelete(path);

            return (true, readOnly);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            bool frozen = !OperatingSystem.IsWindows() && e.HResult == ReadOnlyVolume;

            if (!frozen)
                log($"  impossible d'effacer {path} : {e.Message}");
            else if (readOnly == 0)
                log($"  impossible d'effacer {path} : volume en lecture seule (retire « :ro » du volume {library.Path} dans docker-compose.yml)");

            return (false, readOnly + (frozen ? 1 : 0));
        }
    }

    /// <summary>Efface comme `rm -f` : si les droits l'interdisent (fichier en lecture seule, dossier non modifiable), les rend le temps d'effacer, puis remet ceux du dossier.</summary>
    private static void ForceDelete(string path)
    {
        try
        {
            File.Delete(path);

            return;
        }
        catch (UnauthorizedAccessException)
        {
        }

        string folder = Path.GetDirectoryName(path)!;

        if (OperatingSystem.IsWindows())
        {
            File.SetAttributes(path, File.GetAttributes(path) & ~FileAttributes.ReadOnly);
            File.Delete(path);

            return;
        }

        UnixFileMode mode = File.GetUnixFileMode(folder);

        try
        {
            File.SetUnixFileMode(folder, mode | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            File.SetUnixFileMode(path, UnixFileMode.UserWrite | UnixFileMode.UserRead);
            File.Delete(path);
        }
        finally
        {
            File.SetUnixFileMode(folder, mode);
        }
    }

    /// <summary>Lecteur Windows Media : AlbumArt_{identifiant}_Large.jpg et AlbumArt_{identifiant}_Small.jpg, semés dans chaque dossier d'album.</summary>
    [GeneratedRegex(@"^albumart_\{[0-9a-f-]{36}\}_(large|small)\.jpg$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex AlbumArt();
}
