using System.Text.Json.Nodes;
using MediaHub.Http;

namespace MediaHub.Playback;

/// <summary>Les libellés des pistes et leur choix d'office d'après les réglages du compte. Une piste sans langue connue n'est jamais choisie d'office, un sous-titre en image non plus.</summary>
public static class Tracks
{
    public static readonly string[] SubModes = ["never", "forced", "foreign", "always"];

    private static readonly Dictionary<string, string> CodecNames = new() { ["ac3"] = "AC-3", ["eac3"] = "E-AC-3", ["dts"] = "DTS", ["truehd"] = "TrueHD", ["aac"] = "AAC", ["flac"] = "FLAC", ["opus"] = "Opus" };

    public static string TrackLabel(AudioTrack track, bool inFrench)
    {
        string language = Subtitles.Language(track.Lang);
        string[] parts = [language.Length > 0 ? language : track.Title.Length == 0 ? $"{(inFrench ? "Piste" : "Track")} {track.Index + 1}" : string.Empty, track.Title];
        string codec = CodecNames.GetValueOrDefault(track.Codec, track.Codec.ToUpperInvariant());
        string channels = track.Channels switch { 1 => "mono", 2 => inFrench ? "stéréo" : "stereo", 6 => "5.1", 8 => "7.1", _ => string.Empty };
        string detail = string.Join(' ', new[] { codec, channels }.Where(x => x.Length > 0));

        return string.Join(" · ", parts.Where(x => x.Length > 0)) + (detail.Length > 0 ? $" ({detail})" : string.Empty);
    }

    public static string SubLabel(SubTrack track, bool inFrench)
    {
        string language = Subtitles.Language(track.Lang);
        string[] parts = [language.Length > 0 ? language : $"{(inFrench ? "Piste" : "Track")} {track.Index + 1}", track.Title, track.Forced ? inFrench ? "Forcé" : "Forced" : string.Empty];

        return string.Join(" · ", parts.Where(x => x.Length > 0));
    }

    /// <summary>Le libellé d'un fichier de sous-titres voisin dans la langue de la page : seuls les mots du hub changent.</summary>
    public static string SideLabel(string label, bool inFrench) => inFrench ? label : string.Join(" · ", label.Split(" · ").Select(x => x switch { "Forcé" => "Forced", "Sous-titres" => "Subtitles", _ => x }));

    /// <summary>L'index de la piste audio à jouer : la première langue préférée présente, hors commentaires ; null sinon (le plan prend la piste par défaut du fichier).</summary>
    public static int? PickAudio(IReadOnlyList<AudioTrack> audio, IEnumerable<string> languages)
    {
        List<AudioTrack> spoken = [.. audio.Where(x => !x.Commentary)];

        foreach (string language in languages)
            if (spoken.Where(x => Subtitles.Canonical(x.Lang) == language).OrderBy(x => !x.Default).FirstOrDefault() is AudioTrack found)
                return found.Index;

        return null;
    }

    /// <summary>L'id du sous-titre à afficher d'office, ou null, d'après le mode du compte, ses langues de sous-titres, la langue du son et les langues qu'il comprend.</summary>
    public static string? PickSub(JsonArray subs, string mode, IReadOnlyList<string> languages, string audioLanguage, IReadOnlyCollection<string> understood)
    {
        List<JsonObject> text = [.. subs.OfType<JsonObject>().Where(x => Flag(x["text"]))];
        string heard = Subtitles.Canonical(audioLanguage);
        bool full = mode == "always" || (mode == "foreign" && heard.Length > 0 && !languages.Contains(heard) && !understood.Contains(heard));

        if (!SubModes.Contains(mode) || mode == "never")
            return null;

        return (full ? First(text, languages, false) : null) ?? First(text, languages, true);
    }

    private static string? First(List<JsonObject> subs, IReadOnlyList<string> languages, bool forced)
    {
        foreach (string language in languages)
            if (subs.Where(x => Flag(x["forced"]) == forced && Subtitles.Canonical(RequestBody.AsText(x["lang"])) == language).OrderBy(x => !Flag(x["default"])).FirstOrDefault() is JsonObject found)
                return RequestBody.AsText(found["id"]);

        return null;
    }

    private static bool Flag(JsonNode? node) => MediaWorkshop.Common.Json.Truthy(node);
}
