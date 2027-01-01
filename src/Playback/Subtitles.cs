using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using MediaHub.Catalog;
using MediaHub.Data;
using MediaHub.Http;
using MediaHub.Media;

namespace MediaHub.Playback;

/// <summary>Un fichier de sous-titres posé à côté de la vidéo (« Film.fr.forced.srt »).</summary>
public sealed record SideFile(int Index, string Path, string Label, string Lang, bool Forced);

/// <summary>Sous-titres : ceux posés à côté de la vidéo (.srt, .vtt, .ass) et ceux que le fichier porte, rendus en WebVTT ; les PGS sont extraits tels quels en .sup.</summary>
public static partial class Subtitles
{
    public static readonly Dictionary<string, string> LanguageNames = new()
    {
        ["fr"] = "Français", ["en"] = "English", ["es"] = "Español", ["de"] = "Deutsch", ["it"] = "Italiano", ["ja"] = "日本語", ["pt"] = "Português", ["nl"] = "Nederlands", ["sv"] = "Svenska",
        ["da"] = "Dansk", ["no"] = "Norsk", ["fi"] = "Suomi", ["pl"] = "Polski", ["ru"] = "Русский", ["ko"] = "한국어", ["zh"] = "中文", ["ar"] = "العربية", ["he"] = "עברית", ["tr"] = "Türkçe"
    };

    private static readonly TimeSpan Limit = TimeSpan.FromSeconds(900);          // ffmpeg lit tout le fichier pour en sortir une piste : plus de 120 s pour un film de 30 à 50 Go sur un NAS occupé
    private static readonly HashSet<string> SideExtensions = [".srt", ".vtt", ".ass", ".ssa"];

    // Les octets 0x80 à 0x9F en Windows-1252 ; 0 : octet sans caractère.
    private static readonly char[] Windows1252 =
    [
        '€', '\0', '‚', 'ƒ', '„', '…', '†', '‡', 'ˆ', '‰', 'Š', '‹', 'Œ', '\0', 'Ž', '\0',
        '\0', '‘', '’', '“', '”', '•', '–', '—', '˜', '™', 'š', '›', 'œ', '\0', 'ž', 'Ÿ'
    ];

    /// <summary>Le code à deux lettres d'une langue que le hub nomme ; vide sans langue ou pour une langue qu'il ne nomme pas.</summary>
    public static string Canonical(string? code)
    {
        string two = VideoBadgeReader.LanguageCode(code);

        return LanguageNames.ContainsKey(two) ? two : string.Empty;
    }

    /// <summary>Le nom d'une langue d'après son code ; un code inconnu de deux ou trois lettres en majuscules ; vide sans langue ; autre chose tel quel.</summary>
    public static string Language(string? code)
    {
        string two = Canonical(code);

        if (two.Length > 0)
            return LanguageNames[two];

        string raw = (code ?? string.Empty).Trim();

        if (raw.Equals("und", StringComparison.OrdinalIgnoreCase))
            return string.Empty;

        return raw.Length is 2 or 3 && raw.All(char.IsLetter) ? raw.ToUpperInvariant() : raw;
    }

    public static bool IsPgs(string? codec) => codec == "hdmv_pgs_subtitle";

    /// <summary>Les fichiers de sous-titres qui portent le nom de la vidéo, dans l'ordre de leur nom sans tenir compte de la casse.</summary>
    public static List<SideFile> SideFiles(string video)
    {
        string stem = Path.GetFileNameWithoutExtension(video);
        string folded = CaseFolding.Fold(stem);
        List<SideFile> found = [];

        foreach (string path in Siblings(Path.GetDirectoryName(video)!).Where(x => CaseFolding.Fold(Path.GetFileName(x)).StartsWith(folded, StringComparison.Ordinal)))
        {
            string own = Path.GetFileNameWithoutExtension(path);
            (string label, string lang, bool forced) = DescribeSide((own.Length > stem.Length ? own[stem.Length..] : string.Empty).Trim(' ', '.', '_', '-'));
            found.Add(new SideFile(found.Count, path, label, lang, forced));
        }

        return found;
    }

    /// <summary>(libellé, langue, forcé ?) d'après ce que dit le nom d'un fichier de sous-titres après celui de la vidéo (« fr.forced », « eng SDH »).</summary>
    public static (string Label, string Lang, bool Forced) DescribeSide(string tail)
    {
        string[] words = [.. SideWords().Split(tail).Where(x => x.Length > 0).Select(x => x.ToLowerInvariant())];
        bool forced = words.Any(x => x is "forced" or "force" or "forcé");
        bool sdh = words.Any(x => x is "sdh" or "cc" or "hi");
        string lang = words.FirstOrDefault(x => x == "und" || Canonical(x).Length > 0) ?? string.Empty;
        string label = string.Join(" · ", new[] { Language(lang) is { Length: > 0 } name ? name : lang.Length == 0 ? tail : string.Empty, forced ? "Forcé" : string.Empty, sdh ? "SDH" : string.Empty }.Where(x => x.Length > 0));

        return (label.Length > 0 ? label : "Sous-titres", lang, forced);
    }

    /// <summary>Un texte d'encodage inconnu : UTF-8 (avec ou sans BOM), sinon Windows-1252, sinon Latin-1.</summary>
    public static string Decode(byte[] data)
    {
        ReadOnlySpan<byte> bytes = data.AsSpan().StartsWith((ReadOnlySpan<byte>)[0xEF, 0xBB, 0xBF]) ? data.AsSpan(3) : data;

        try
        {
            return new UTF8Encoding(false, true).GetString(bytes);
        }
        catch (DecoderFallbackException)
        {
        }

        bool windows = !data.Any(x => x is >= 0x80 and <= 0x9F && Windows1252[x - 0x80] == '\0');

        return string.Create(data.Length, (data, windows), (target, state) =>
        {
            for (int i = 0; i < state.data.Length; i++)
                target[i] = state.windows && state.data[i] is >= 0x80 and <= 0x9F ? Windows1252[state.data[i] - 0x80] : (char)state.data[i];
        });
    }

    public static string SrtToVtt(string text) => "WEBVTT\n\n" + Timestamp().Replace(text.Replace("\r\n", "\n").Replace('\r', '\n').TrimStart('﻿'), "$1.$2");

    /// <summary>Le WebVTT d'une piste du fichier (ou de sa première, pour un .ass) via ffmpeg.</summary>
    public static async Task<string> FfmpegVttAsync(string ffmpeg, string source, int? stream, CancellationToken cancel)
    {
        if (ffmpeg.Length == 0)
            throw new HttpError(500, "ffmpeg est introuvable : impossible de convertir ces sous-titres.");

        List<string> command = ["-v", "error", "-nostdin", "-i", source, .. stream is null ? [] : new[] { "-map", $"0:s:{stream}" }, "-f", "webvtt", "pipe:1"];

        return Encoding.UTF8.GetString(await RunFfmpegAsync(ffmpeg, command, "conversion impossible", cancel));
    }

    /// <summary>Une piste PGS du fichier telle quelle (.sup).</summary>
    public static Task<byte[]> FfmpegSupAsync(string ffmpeg, string source, int stream, CancellationToken cancel)
    {
        if (ffmpeg.Length == 0)
            throw new HttpError(500, "ffmpeg est introuvable : impossible d'extraire ces sous-titres.");

        return RunFfmpegAsync(ffmpeg, ["-v", "error", "-nostdin", "-i", source, "-map", $"0:s:{stream}", "-c", "copy", "-f", "sup", "pipe:1"], "extraction impossible", cancel);
    }

    /// <summary>Un fichier voisin en WebVTT : lu tel quel (.vtt), converti (.srt) ou passé à ffmpeg (.ass, .ssa).</summary>
    public static async Task<string> SideVttAsync(string ffmpeg, string path, CancellationToken cancel)
    {
        string extension = Path.GetExtension(path).ToLowerInvariant();

        if (extension is ".vtt" or ".srt")
        {
            byte[] data;

            try
            {
                data = await File.ReadAllBytesAsync(path, cancel);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                throw new HttpError(500, $"sous-titres illisibles : {e.Message}");
            }

            return extension == ".vtt" ? Decode(data) : SrtToVtt(Decode(data));
        }

        return await FfmpegVttAsync(ffmpeg, path, null, cancel);
    }

    /// <summary>Les sous-titres du plan de lecture : ceux du fichier, puis ceux posés à côté, chacun avec son adresse quand le navigateur peut l'afficher.</summary>
    public static JsonArray Listing(string entryId, ProbeSummary probe, string path, bool inFrench)
    {
        var found = new JsonArray();

        foreach (SubTrack sub in probe.Subs)
            found.Add(new JsonObject { ["id"] = $"e{sub.Index}", ["label"] = Tracks.SubLabel(sub, inFrench), ["lang"] = sub.Lang, ["forced"] = sub.Forced, ["default"] = sub.Default, ["text"] = sub.Text, ["image"] = IsPgs(sub.Codec) ? "pgs" : string.Empty, ["where"] = "mkv" });

        foreach (SideFile side in SideFiles(path))
            found.Add(new JsonObject { ["id"] = $"s{side.Index}", ["label"] = Tracks.SideLabel(side.Label, inFrench), ["lang"] = side.Lang, ["forced"] = side.Forced, ["default"] = false, ["text"] = true, ["image"] = string.Empty, ["where"] = "fichier" });

        foreach (JsonObject sub in found.Cast<JsonObject>())
        {
            string extension = sub["text"]!.GetValue<bool>() ? "vtt" : sub["image"]!.GetValue<string>().Length > 0 ? "sup" : string.Empty;
            sub["url"] = extension.Length > 0 ? $"/api/subs/{entryId}/{sub["id"]}.{extension}" : string.Empty;
        }

        return found;
    }

    private static async Task<byte[]> RunFfmpegAsync(string ffmpeg, IEnumerable<string> command, string failure, CancellationToken cancel)
    {
        ToolOutput done;

        try
        {
            done = await ToolRun.RunAsync(ffmpeg, command, Limit, cancel);
        }
        catch (ToolFailure e)
        {
            throw new HttpError(500, $"{failure} : {e.Message}");
        }

        if (done.Code != 0 || done.Output.Length == 0)
        {
            string said = Lenient.Cut(done.Errors.Trim(), 200);

            throw new HttpError(500, said.Length > 0 ? $"{failure} : {said}" : failure);
        }

        return done.Output;
    }

    /// <summary>Les fichiers de sous-titres d'un dossier, triés sans tenir compte de la casse ; aucun si le dossier ne se lit pas.</summary>
    private static List<string> Siblings(string folder)
    {
        try
        {
            return [.. Directory.EnumerateFileSystemEntries(folder).Where(x => Path.GetFileNameWithoutExtension(x).Length > 0).Where(x => SideExtensions.Contains(Path.GetExtension(x).ToLowerInvariant())).OrderBy(x => CaseFolding.Fold(Path.GetFileName(x)), StringComparer.Ordinal)];
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return [];
        }
    }

    [GeneratedRegex(@"[ ._-]+")]
    private static partial Regex SideWords();

    [GeneratedRegex(@"(\d{1,2}:\d{2}:\d{2}),(\d{3})")]
    private static partial Regex Timestamp();
}
