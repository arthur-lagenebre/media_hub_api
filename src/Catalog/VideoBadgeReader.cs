using System.Text.Json;
using MediaHub.Data;

namespace MediaHub.Catalog;

/// <summary>Les badges d'une vidéo, tirés de sa sonde et des sous-titres posés à côté d'elle ; et ceux d'une saison, tirés de ses épisodes. Un fichier pas encore sondé n'en a pas.</summary>
public sealed class VideoBadgeReader(HubConfig config)
{
    private static readonly HashSet<string> SubtitleExtensions = new(StringComparer.OrdinalIgnoreCase) { ".srt", ".vtt", ".ass", ".ssa" };

    /// <summary>De la meilleure à la moins bonne. La largeur ou la hauteur suffit : un film en 2.39:1 fait 1920x800, un 4:3 fait 1440x1080.</summary>
    private static readonly (string Name, long Width, long Height)[] Qualities = [("4k", 3200, 1800), ("fullhd", 1800, 1000), ("hd", 1200, 700), ("sd", 0, 0)];

    /// <summary>Les codes ISO 639-2, bibliographiques et terminologiques, vers ISO 639-1.</summary>
    private static readonly Dictionary<string, string> ThreeLetters = new()
    {
        ["fre"] = "fr", ["fra"] = "fr", ["eng"] = "en", ["ger"] = "de", ["deu"] = "de", ["spa"] = "es", ["ita"] = "it", ["por"] = "pt",
        ["jpn"] = "ja", ["chi"] = "zh", ["zho"] = "zh", ["kor"] = "ko", ["rus"] = "ru", ["dut"] = "nl", ["nld"] = "nl", ["swe"] = "sv",
        ["nor"] = "no", ["nob"] = "nb", ["nno"] = "nn", ["dan"] = "da", ["fin"] = "fi", ["ice"] = "is", ["isl"] = "is", ["pol"] = "pl",
        ["cze"] = "cs", ["ces"] = "cs", ["slo"] = "sk", ["slk"] = "sk", ["slv"] = "sl", ["hun"] = "hu", ["rum"] = "ro", ["ron"] = "ro",
        ["bul"] = "bg", ["gre"] = "el", ["ell"] = "el", ["tur"] = "tr", ["ara"] = "ar", ["heb"] = "he", ["hin"] = "hi", ["tha"] = "th",
        ["vie"] = "vi", ["ind"] = "id", ["may"] = "ms", ["msa"] = "ms", ["ukr"] = "uk", ["hrv"] = "hr", ["srp"] = "sr", ["bos"] = "bs",
        ["cat"] = "ca", ["baq"] = "eu", ["eus"] = "eu", ["glg"] = "gl", ["est"] = "et", ["lav"] = "lv", ["lit"] = "lt", ["per"] = "fa",
        ["fas"] = "fa", ["ben"] = "bn", ["tam"] = "ta", ["tel"] = "te", ["urd"] = "ur", ["lat"] = "la", ["gle"] = "ga", ["wel"] = "cy",
        ["cym"] = "cy", ["mac"] = "mk", ["mkd"] = "mk", ["alb"] = "sq", ["sqi"] = "sq", ["arm"] = "hy", ["hye"] = "hy", ["geo"] = "ka",
        ["kat"] = "ka", ["bre"] = "br", ["cos"] = "co", ["oci"] = "oc", ["fil"] = "tl", ["tgl"] = "tl"
    };

    /// <summary>Les langues que le hub nomme : les seules reconnues dans le nom d'un fichier de sous-titres.</summary>
    private static readonly HashSet<string> Named = ["fr", "en", "es", "de", "it", "ja", "pt", "nl", "sv", "da", "no", "fi", "pl", "ru", "ko", "zh", "ar", "he", "tr"];

    /// <summary>Un dossier n'est lu qu'une fois, même pour une saison entière.</summary>
    private readonly Dictionary<string, string[]> _folders = [];

    public static string Quality(double width, double height) => Qualities.First(x => width >= x.Width || height >= x.Height).Name;

    /// <summary>Le code à deux lettres de ce qu'une piste donne pour langue (« fre », « FRA », « fr-FR » : « fr ») ; vide sans langue connue.</summary>
    public static string LanguageCode(string? code)
    {
        string clean = (code ?? string.Empty).Trim().ToLowerInvariant().Replace('_', '-').Split('-')[0];

        return clean.Length == 2 && clean.All(char.IsLetter) ? clean : ThreeLetters.GetValueOrDefault(clean, string.Empty);
    }

    /// <summary>Un commentaire n'est pas une langue du film, des sous-titres forcés ne sont pas des sous-titres du film.</summary>
    public VideoBadges? Read(EntryRow entry)
    {
        JsonElement probe = entry.Kind == "video" ? JsonRead.Parse(entry.ProbeText) : default;

        if (probe.Get("video") is not { ValueKind: JsonValueKind.Object } video)
            return null;

        IEnumerable<string?> audio = probe.Get("audio").Items().Where(x => !x.Get("commentary").IsSet()).Select(x => x.Get("lang").Str());
        IEnumerable<string?> subtitles = probe.Get("subs").Items().Where(x => !x.Get("forced").IsSet()).Select(x => x.Get("lang").Str());

        return new VideoBadges(Quality(video.Get("width").Number() ?? 0, video.Get("height").Number() ?? 0), video.Get("hdr").IsSet(), Languages(audio), Languages(subtitles.Concat(SideLanguages(entry))));
    }

    /// <summary>La qualité du plus grand nombre d'épisodes (la meilleure à égalité), HDR si tous le sont, et les langues que tous ont.</summary>
    public static VideoBadges OfSeason(IReadOnlyList<VideoBadges> episodes)
    {
        string quality = episodes.GroupBy(x => x.Quality).OrderByDescending(x => x.Count()).ThenBy(x => Array.FindIndex(Qualities, y => y.Name == x.Key)).First().Key;

        return new VideoBadges(quality, episodes.All(x => x.Hdr), Shared(x => x.Audio), Shared(x => x.Subs));

        List<string> Shared(Func<VideoBadges, IReadOnlyList<string>> languages) => [.. languages(episodes[0]).Where(x => episodes.All(y => languages(y).Contains(x)))];
    }

    private static List<string> Languages(IEnumerable<string?> codes) => [.. codes.Select(LanguageCode).Where(x => x.Length > 0).Distinct()];

    /// <summary>Les langues des sous-titres non forcés qui portent le nom de la vidéo (« Film.fr.srt »).</summary>
    private IEnumerable<string> SideLanguages(EntryRow entry)
    {
        if (config.Library(entry.Library)?.PathOf(entry.Path) is not string video || Path.GetDirectoryName(video) is not string folder)
            return [];

        string stem = CaseFolding.Fold(Path.GetFileNameWithoutExtension(video));

        return Beside(folder).Where(x => CaseFolding.Fold(x).StartsWith(stem, StringComparison.Ordinal)).Select(x => Path.GetFileNameWithoutExtension(x)).Where(x => x.Length >= stem.Length).Select(x => LanguageOf(x[stem.Length..])).OfType<string>();
    }

    private string[] Beside(string folder)
    {
        if (_folders.TryGetValue(folder, out string[]? names))
            return names;

        try
        {
            names = [.. Directory.EnumerateFiles(folder).Select(x => Path.GetFileName(x)).Where(x => SubtitleExtensions.Contains(Path.GetExtension(x))).OrderBy(CaseFolding.Fold, StringComparer.Ordinal)];
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            names = [];
        }

        return _folders[folder] = names;
    }

    private static string? LanguageOf(string tail)
    {
        string[] words = tail.ToLowerInvariant().Split([' ', '.', '_', '-'], StringSplitOptions.RemoveEmptyEntries);

        return words.Any(x => x is "forced" or "force" or "forcé") ? null : words.FirstOrDefault(x => x == "und" || Named.Contains(LanguageCode(x)));
    }
}
