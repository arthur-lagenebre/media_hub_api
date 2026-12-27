using System.Text.RegularExpressions;

namespace MediaHub.Scan;

/// <summary>Un film sur le disque : ses fichiers vidéo, et le nom à interpréter (celui du dossier quand il ne contient que ce film, celui du fichier sinon).</summary>
public sealed record MovieFolder(string Folder, List<string> Files, string RawName, bool OwnsFolder);

/// <summary>Ce que disent les noms de fichiers et de dossiers vidéo : saisons, numéros d'épisode, titre et année d'un film, identifiant TMDB épinglé.</summary>
public static partial class VideoNames
{
    public static readonly HashSet<string> VideoExtensions = [".mkv", ".mp4", ".avi", ".m4v", ".mov", ".wmv", ".ts", ".m2ts", ".flv", ".webm", ".mpg", ".mpeg", ".mts", ".vob", ".ogm"];
    private static readonly HashSet<string> Matroska = [".mkv"];

    /// <summary>Le numéro de saison d'un nom de dossier (« Saison 1 », « S02 », « Specials » vaut 0), ou null.</summary>
    public static long? SeasonNumber(string name)
    {
        string stem = Folder.Stem(name);
        Match found = Season().Match(stem);

        if (found.Success)
            return ScanText.DecimalValue(found.Groups[1].Value);

        return Specials().IsMatch(stem) ? 0 : null;
    }

    /// <summary>[(dossier de saison, numéro)] des sous-dossiers de saison, par numéro ; vide s'il n'y en a pas.</summary>
    public static List<(string Folder, long Number)> FindSeasons(string root)
    {
        if (!Directory.Exists(root))
            return [];

        return [.. Folder.Subfolders(root).Select(x => (Folder: x, Number: SeasonNumber(Path.GetFileName(x)))).Where(x => x.Number is not null).Select(x => (x.Folder, x.Number!.Value)).OrderBy(x => x.Value)];
    }

    /// <summary>Les films sous `root`, sous-dossiers compris, en profondeur : un dossier prête son nom au film qu'il contient quand il n'en contient qu'un et ne cache rien en dessous.</summary>
    public static List<MovieFolder> FindMovies(string root) => Directory.Exists(root) ? ScanMovies(root, root) : [];

    /// <summary>Le numéro d'épisode lu dans un nom de fichier (S01E05, 1x05, Épisode 5, « 05 - Titre »), ou null.</summary>
    public static int? DetectEpisodeNumber(string filename)
    {
        foreach (Regex pattern in new[] { SeasonEpisode(), Cross() })
            if (pattern.Match(filename) is { Success: true } found)
                return (int)ScanText.DecimalValue(found.Groups[2].Value);

        foreach (Regex pattern in new[] { EpisodeWord(), LeadNumber() })
            if (pattern.Match(filename) is { Success: true } found)
                return (int)ScanText.DecimalValue(found.Groups[1].Value);

        return null;
    }

    /// <summary>(titre, année, ordre de saga) d'un nom : « Inception (2010) », « 1 - Iron Man », « dune.2021.1080p.WEB-DL ». L'ordre est un entier, ou un texte pour un demi-numéro (« 1.5 »).</summary>
    public static (string Title, string? Year, object? Order) ParseTitleYear(string name)
    {
        object? order = null;
        Match ordered = Order().Match(name);

        if (ordered.Success)
        {
            string raw = ordered.Groups[1].Value;
            order = ScanText.IsDecimal(raw) ? ScanText.DecimalValue(raw) : raw;
            name = name[(ordered.Index + ordered.Length)..];
        }

        string? year;
        string title;
        Match parenthesized = ParenthesizedYear().Match(name);

        if (parenthesized.Success)
        {
            year = parenthesized.Groups[1].Value;
            title = name[..parenthesized.Index];
        }
        else
        {
            int limit = DateTime.Today.Year + 2;
            List<Match> bare = [.. BareYear().Matches(name).Where(x => ScanText.DecimalValue(x.Value) <= limit)];

            if (bare.Count > 0 && ScanText.Strip(name[(bare[^1].Index + bare[^1].Length)..]).Length > 0)
            {
                year = bare[^1].Value;
                title = name[..bare[^1].Index];
            }
            else
            {
                year = null;
                title = name;
            }
        }

        title = DotOrUnderscore().Replace(title, " ");
        title = Brackets().Replace(title, " ");
        title = Quality().Replace(title, " ");
        title = Spaces().Replace(title, " ").Trim(' ', '-');

        return (title.Length > 0 ? title : year ?? string.Empty, year, order);
    }

    /// <summary>(identifiant épinglé, nom sans le marqueur) : « [tmdbid-27205] » ou « {tmdb-27205} » ; (null, nom) s'il n'y en a pas.</summary>
    public static (string? Id, string Name) ExtractTmdbId(string name)
    {
        Match found = TmdbId().Match(name);

        if (!found.Success)
            return (null, name);

        string rest = name[..found.Index] + " " + name[(found.Index + found.Length)..];

        return (found.Groups[1].Value, Spaces().Replace(rest, " ").Trim(' ', '-'));
    }

    /// <summary>Un nom de bonus posé à côté du film (bande-annonce, making of…).</summary>
    public static bool HasExtraName(string stem) => ExtraName().IsMatch(stem);

    /// <summary>Un dossier qui ne range jamais de film : bonus, dossiers techniques des NAS.</summary>
    public static bool IsSkippedFolder(string name) => SkipFolder().IsMatch(name);

    /// <summary>S01E05 dans un nom : (saison, épisode).</summary>
    public static Match SeasonAndEpisode(string name) => SeasonEpisode().Match(name);

    private static List<MovieFolder> ScanMovies(string folder, string root)
    {
        List<MovieFolder> nested = [];

        foreach (string sub in Folder.Subfolders(folder).Where(x => !Path.GetFileName(x).StartsWith('.') && !IsSkippedFolder(Path.GetFileName(x))))
            nested.AddRange(ScanMovies(sub, root));

        List<List<string>> groups = MovieGroups(Folder.FilesWithExtensions(folder, Matroska));
        bool owns = groups.Count == 1 && nested.Count == 0 && !SamePath(folder, root);

        return [.. groups.Select(x => new MovieFolder(folder, x, owns ? Path.GetFileName(folder) : StripPartMark(Folder.Stem(Path.GetFileName(x[0]))), owns)), .. nested];
    }

    /// <summary>[[fichiers d'un film]] pour les .mkv d'un dossier : les bonus écartés (nom de bonus et plus petit que le plus gros), les parts d'un film (CD1, CD2) réunies.</summary>
    private static List<List<string>> MovieGroups(List<string> files)
    {
        if (files.Count == 0)
            return [];

        List<(string Path, long Size)> sized = [.. files.Select(x => (x, Folder.Stat(x)?.Size ?? 0))];
        long reference = sized.Max(x => x.Size);
        List<(string Key, List<string> Files)> groups = [];

        foreach ((string path, long size) in sized)
        {
            string stem = Folder.Stem(Path.GetFileName(path));

            if (size < reference && HasExtraName(stem))
                continue;

            string key = WithoutPartMark(stem).ToLowerInvariant();
            int at = groups.FindIndex(x => x.Key == key);

            if (at < 0)
                groups.Add((key, [path]));
            else
                groups[at].Files.Add(path);
        }

        return [.. groups.Select(x => x.Files)];
    }

    private static string WithoutPartMark(string stem) => string.Join(' ', PartMark().Replace(stem, " ").Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)).Trim(' ', '-', '_', '.');

    private static string StripPartMark(string stem) => WithoutPartMark(stem) is { Length: > 0 } kept ? kept : stem;

    private static bool SamePath(string left, string right) => Path.GetFullPath(left).TrimEnd(Path.DirectorySeparatorChar).Equals(Path.GetFullPath(right).TrimEnd(Path.DirectorySeparatorChar), OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);

    [GeneratedRegex(@"^(?:saison|season|s)[\s_]*0*(\d{1,18})$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex Season();

    [GeneratedRegex(@"^(?:specials?|hors[\s_-]?series?)$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex Specials();

    [GeneratedRegex(@"^(?:extras?|bonus|suppl[eé]ments?|featurettes?|behind[\s._-]*the[\s._-]*scenes|making[\s._-]*of|trailers?|bandes?[\s._-]*annonces?|samples?|@eadir|#recycle|#snapshot)$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex SkipFolder();

    [GeneratedRegex(@"\b(?:bande[\s._-]*annonce|trailer|teaser|making[\s._-]*of|featurette|sample|bonus|interview|sc[eè]nes?[\s._-]*coup[eé]es?|deleted[\s._-]*scenes)\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex ExtraName();

    [GeneratedRegex(@"\b(?:cd|dvd|disc|disque|part|partie|pt)[\s._-]*\d{1,2}\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex PartMark();

    [GeneratedRegex(@"[Ss](\d{1,2})[\s._-]*[Ee](\d{1,3})")]
    private static partial Regex SeasonEpisode();

    [GeneratedRegex(@"(?<!\d)(\d{1,2})\s*[xX]\s*(\d{2,3})(?!\d)")]
    private static partial Regex Cross();

    [GeneratedRegex(@"[Ee]p(?:isode)?[\s._-]*(\d{1,3})")]
    private static partial Regex EpisodeWord();

    [GeneratedRegex(@"^\s*(\d{1,2})[\s._\-]")]
    private static partial Regex LeadNumber();

    [GeneratedRegex(@"^\s*(\d{1,4}(?:\.\d{1,2})?)\s*[-–—]\s+")]
    private static partial Regex Order();

    [GeneratedRegex(@"[\(\[]\s*((?:19|20)\d{2})\s*[\)\]]")]
    private static partial Regex ParenthesizedYear();

    [GeneratedRegex(@"(?<!\d)(?:19|20)\d{2}(?!\d)")]
    private static partial Regex BareYear();

    [GeneratedRegex(@"\b(1080p|2160p|4k|720p|480p|x265|x264|h ?265|h ?264|hevc|avc|aac|ac3|eac3|dts|truehd|web[- ]?dl|web[- ]?rip|blu[- ]?ray|bdrip|brrip|hdrip|dvdrip|remux|multi|truefrench|vff|vfi|vfq|vf2|vf|vostfr|vo|hdr10?|10bit|8bit|dolby|atmos|imax|extended|remastered)\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex Quality();

    [GeneratedRegex(@"[\[{]\s*tmdb(?:id)?[-=\s]\s*(\d+)\s*[\]}]", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex TmdbId();

    [GeneratedRegex(@"[._]")]
    private static partial Regex DotOrUnderscore();

    [GeneratedRegex(@"[\(\)\[\]{}]")]
    private static partial Regex Brackets();

    [GeneratedRegex(@"\s+")]
    private static partial Regex Spaces();
}
