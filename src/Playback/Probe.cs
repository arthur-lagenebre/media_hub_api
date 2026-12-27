using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using MediaHub.Data;
using MediaHub.Http;
using MediaHub.Media;
using MediaHub.Scan;

namespace MediaHub.Playback;

public sealed record VideoTrack(string Codec, long Width, long Height, long Depth, bool Hdr, JsonObject Raw);

public sealed record AudioTrack(int Index, string Codec, long Channels, string Lang, string Title, bool Default, bool Commentary);

public sealed record SubTrack(int Index, string Codec, string Lang, string Title, bool Forced, bool Default, bool Text);

/// <summary>Ce qui décide de la lecture d'un fichier, tel que la sonde le résume : conteneur, débit, image, pistes audio et de sous-titres, chapitres.</summary>
public sealed record ProbeSummary(string Container, double Duration, long Bitrate, VideoTrack? Video, IReadOnlyList<AudioTrack> Audio, IReadOnlyList<SubTrack> Subs, JsonArray Chapters)
{
    private static readonly HashSet<string> WebmVideo = ["vp8", "vp9", "av1"];
    private static readonly HashSet<string> WebmAudio = ["opus", "vorbis"];

    /// <summary>Le résumé gardé en base ; null si ce n'en est pas un (vide, illisible).</summary>
    public static ProbeSummary? Parse(string? text)
    {
        if (string.IsNullOrEmpty(text))
            return null;

        try
        {
            return JsonNode.Parse(text) is JsonObject { Count: > 0 } found ? Read(found) : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    public static ProbeSummary Read(JsonObject probe)
    {
        VideoTrack? video = probe["video"] is JsonObject image ? new VideoTrack(Str(image["codec"]), Long(image["width"]), Long(image["height"]), Long(image["depth"]), Truthy(image["hdr"]), image) : null;
        List<AudioTrack> audio = [.. Objects(probe["audio"]).Select(x => new AudioTrack((int)Long(x["index"]), Str(x["codec"]), x["channels"] is null ? 2 : Long(x["channels"]), Str(x["lang"]), Str(x["title"]), Truthy(x["default"]), Truthy(x["commentary"])))];
        List<SubTrack> subs = [.. Objects(probe["subs"]).Select(x => new SubTrack((int)Long(x["index"]), Str(x["codec"]), Str(x["lang"]), Str(x["title"]), Truthy(x["forced"]), Truthy(x["default"]), Truthy(x["text"])))];

        return new ProbeSummary(Str(probe["container"]), Lenient.Float(probe["duration"]) ?? 0, Long(probe["bitrate"]), video, audio, subs, probe["chapters"] is JsonArray chapters ? (JsonArray)chapters.DeepClone() : []);
    }

    /// <summary>Le résumé de ce fichier. ffprobe nomme « matroska,webm » un .mkv comme un .webm, et la base garde « mkv » : un .webm se reconnaît à son extension, si ses codecs sont ceux du format.</summary>
    public ProbeSummary For(string path) => Container == "mkv" && Path.GetExtension(path).Equals(".webm", StringComparison.OrdinalIgnoreCase) && Video is not null && WebmVideo.Contains(Video.Codec) && Audio.All(x => WebmAudio.Contains(x.Codec)) ? this with { Container = "webm" } : this;

    /// <summary>La piste que le lecteur choisirait seul : la piste par défaut qui n'est pas un commentaire, sinon la première.</summary>
    public AudioTrack? DefaultAudio => Audio.FirstOrDefault(x => x.Default && !x.Commentary) ?? Audio.FirstOrDefault();

    private static IEnumerable<JsonObject> Objects(JsonNode? node) => node is JsonArray list ? list.OfType<JsonObject>() : [];
    private static string Str(JsonNode? node) => RequestBody.AsText(node) ?? string.Empty;
    private static long Long(JsonNode? node) => Lenient.Float(node) is double number && double.IsFinite(number) ? (long)number : 0;
    private static bool Truthy(JsonNode? node) => MediaWorkshop.Common.Json.Truthy(node);
}

/// <summary>La décision de lecture : direct (le fichier tel quel), remux (image recopiée, son converti) ou transcode (image ré-encodée).</summary>
public sealed record PlayDecision(string Mode, int? Audio, List<string> Why, bool CopyVideo, bool CopyAudio);

/// <summary>Ce que le lecteur annonce savoir lire, lu comme la décision le lit.</summary>
public sealed class PlayerCaps(JsonObject caps)
{
    public HashSet<string> Video => Words("video");
    public HashSet<string> AudioCodecs => Words("audio");
    public HashSet<string> Containers => caps["containers"] is JsonArray { Count: > 0 } ? Words("containers") : ["mp4", "webm"];
    public bool Hdr => MediaWorkshop.Common.Json.Truthy(caps["hdr"]);

    /// <summary>Les voies audio que le lecteur prend (2 par défaut).</summary>
    public CapsNumber Channels => Number("channels") is { Value: not 0 } found ? found : new CapsNumber(2, "2");

    /// <summary>La hauteur d'image du lecteur, 0 quand il ne la dit pas.</summary>
    public CapsNumber Height => Number("height") ?? new CapsNumber(0, "0");

    private HashSet<string> Words(string key) => caps[key] is JsonArray list ? [.. list.Select(x => RequestBody.AsText(x)).OfType<string>()] : [];

    private CapsNumber? Number(string key) => caps[key] is JsonValue value && value.GetValueKind() == JsonValueKind.Number && Lenient.Float(value) is double number ? new CapsNumber(number, Probe.Shown(value)) : null;
}

/// <summary>Un nombre du lecteur et la façon de l'écrire dans un message.</summary>
public sealed record CapsNumber(double Value, string Text);

/// <summary>Comment jouer un fichier : ce qu'il contient (ffprobe), ce que le lecteur sait lire, et ce qu'il faut faire entre les deux.</summary>
public static partial class Probe
{
    public const double KeyframeMargin = 0.25;            // secondes : ffmpeg retire parfois 0,13 s à l'instant demandé avant de chercher (MKV avec images B) et retomberait sur l'image clé d'avant
    public const int Version = 1;
    private const int MaxChapters = 200;
    private const int MaxChapterTitle = 120;

    private static readonly Dictionary<string, string> VideoNames = new() { ["h264"] = "h264", ["hevc"] = "hevc", ["vp9"] = "vp9", ["av1"] = "av1", ["vp8"] = "vp8", ["mpeg4"] = "mpeg4" };
    private static readonly Dictionary<string, string> AudioNames = new() { ["aac"] = "aac", ["mp3"] = "mp3", ["opus"] = "opus", ["vorbis"] = "vorbis", ["flac"] = "flac", ["ac3"] = "ac3", ["eac3"] = "eac3", ["dts"] = "dts", ["truehd"] = "truehd", ["alac"] = "alac" };
    private static readonly HashSet<string> TextSubs = ["subrip", "srt", "ass", "ssa", "webvtt", "mov_text", "text", "microdvd", "subviewer"];
    private static readonly (string Key, string Family)[] ContainerFamily = [("matroska", "mkv"), ("webm", "webm"), ("mov", "mp4"), ("mp4", "mp4"), ("avi", "avi")];
    private static readonly Dictionary<string, string> AloneSkips = new() { ["op"] = "intro", ["opening"] = "intro", ["ed"] = "credits", ["ending"] = "credits" };

    /// <summary>Le résumé de ffprobe pour ce fichier ; HttpError 500 s'il ne tourne pas ou échoue.</summary>
    public static async Task<JsonObject> RunAsync(string ffprobe, string path, CancellationToken cancel)
    {
        if (ffprobe.Length == 0)
            throw new HttpError(500, "ffprobe est introuvable : installe ffmpeg sur le serveur (voir deploy/README.md).");

        ToolOutput done;

        try
        {
            done = await ToolRun.RunAsync(ffprobe, ["-v", "error", "-print_format", "json", "-show_format", "-show_streams", "-show_chapters", path], TimeSpan.FromSeconds(60), cancel);
        }
        catch (ToolFailure e)
        {
            throw new HttpError(500, $"ffprobe a échoué : {e.Message}");
        }

        if (done.Code != 0)
        {
            string said = Lenient.Cut(done.Errors.Trim(), 300);

            throw new HttpError(500, said.Length > 0 ? $"ffprobe a échoué : {said}" : "ffprobe a échoué");
        }

        if (done.Output.Length == 0)
            return Summarize([]);

        JsonElement root = JsonRead.Parse(Encoding.UTF8.GetString(done.Output));

        return root.ValueKind == JsonValueKind.Undefined ? throw new JsonException("réponse de ffprobe illisible") : Summarize(RequestBody.Convert(root) as JsonObject ?? []);
    }

    /// <summary>Où une image recopiée commence vraiment quand on reprend à `at` secondes : l'image clé qui le contient, à la milliseconde ; `at` si ffprobe ne répond pas.</summary>
    public static async Task<double> KeyframeAtAsync(string ffprobe, string path, double at, CancellationToken cancel)
    {
        if (at <= 0 || ffprobe.Length == 0)
            return Math.Max(0, at);

        ToolOutput done;

        try
        {
            done = await ToolRun.RunAsync(ffprobe, ["-v", "error", "-select_streams", "v:0", "-show_entries", "packet=pts_time,flags", "-of", "csv=p=0", "-read_intervals", $"{Fixed(at)}%+#1", path], TimeSpan.FromSeconds(30), cancel);
        }
        catch (ToolFailure)
        {
            return at;
        }

        string first = Encoding.UTF8.GetString(done.Output).Split(["\r\n", "\n", "\r"], StringSplitOptions.None) is [string line, ..] && done.Output.Length > 0 ? line : string.Empty;
        string[] parts = first.Split(',', 2);
        string flags = parts.Length > 1 ? parts[1] : string.Empty;

        return done.Code == 0 && flags.Contains('K') && Lenient.Float(parts[0]) is double when && double.IsFinite(when) ? Lenient.Round(when, 3) : at;
    }

    /// <summary>La sortie de ffprobe réduite à ce qui décide de la lecture, avec les chapitres.</summary>
    public static JsonObject Summarize(JsonObject data)
    {
        List<JsonObject> streams = data["streams"] is JsonArray list ? [.. list.OfType<JsonObject>()] : [];
        JsonObject? video = streams.FirstOrDefault(x => Text(x["codec_type"]) == "video" && !Truthy(Field(x, "disposition")["attached_pic"]));
        JsonObject format = data["format"] as JsonObject ?? [];
        double duration = Finite(Lenient.Float(format["duration"]));
        var summary = new JsonObject
        {
            ["container"] = Container(Text(format["format_name"]).Split(',')), ["duration"] = duration, ["bitrate"] = Integer(format["bit_rate"]), ["size"] = Integer(format["size"]),
            ["video"] = video is null ? null : VideoOf(video),
            ["audio"] = new JsonArray([.. streams.Where(x => Text(x["codec_type"]) == "audio").Select(AudioOf)]),
            ["subs"] = new JsonArray([.. streams.Where(x => Text(x["codec_type"]) == "subtitle").Select(SubOf)]),
            ["chapters"] = Chapters(data["chapters"], Seconds(JsonValue.Create(duration)) ?? 0),
            ["probe_version"] = Version
        };

        return summary;
    }

    /// <summary>Ce qu'un chapitre de ce titre permet de passer : intro, credits ou null. Des mots entiers, sans tenir compte de la casse ni des accents.</summary>
    public static string? ChapterSkip(string title)
    {
        string bare = CaseFolding.Fold(new string([.. ScanText.ToForm(title, NormalizationForm.FormKD).Where(x => CharUnicodeInfo.GetUnicodeCategory(x) is not (UnicodeCategory.NonSpacingMark or UnicodeCategory.SpacingCombiningMark or UnicodeCategory.EnclosingMark))]));
        string words = NotWord().Replace(bare, " ").Trim();

        if (AloneSkip().Match(words) is { Success: true } alone)
            return AloneSkips[alone.Groups[1].Value];

        return IntroTitle().IsMatch(words) ? "intro" : CreditsTitle().IsMatch(words) ? "credits" : null;
    }

    /// <summary>Les chapitres, chacun avec ce qu'il permet de passer ; lu sur le titre à chaque plan de lecture, jamais gardé.</summary>
    public static JsonArray WithSkips(JsonArray chapters) => new([.. chapters.Select(x =>
    {
        JsonObject chapter = x as JsonObject is { } found ? (JsonObject)found.DeepClone() : [];
        chapter["skip"] = ChapterSkip(RequestBody.AsText(chapter["title"]) ?? string.Empty);

        return chapter;
    })]);

    /// <summary>Décide comment jouer.</summary>
    public static PlayDecision Plan(ProbeSummary probe, PlayerCaps caps, int? audio = null, long maxKbps = 0, long maxHeight = 0)
    {
        VideoTrack? video = probe.Video;
        AudioTrack? track = (audio is null ? null : probe.Audio.FirstOrDefault(x => x.Index == audio)) ?? probe.DefaultAudio;
        (bool videoOk, List<string> why) = CheckVideo(video, caps);
        (bool tooTall, bool tooHeavy, List<string> limits) = CheckLimits(probe, video, caps, maxKbps, maxHeight);
        (bool audioOk, List<string> sound) = CheckAudio(track, caps);
        why = [.. why, .. limits, .. sound];

        if (!videoOk || tooTall || tooHeavy)
            return new PlayDecision("transcode", track?.Index, why, false, false);

        bool containerOk = caps.Containers.Contains(probe.Container) || (probe.Container == "webm" && caps.Containers.Contains("mkv"));          // un WebM est un Matroska
        bool isDefault = track is null || ReferenceEquals(track, probe.DefaultAudio);

        if (containerOk && audioOk && isDefault)
            return new PlayDecision("direct", track?.Index, [], true, true);

        if (!containerOk)
            why.Add($"conteneur {probe.Container} non lu par ce lecteur");

        if (!isDefault)
            why.Add("autre piste audio que celle par défaut");

        return new PlayDecision("remux", track?.Index, why, true, audioOk);
    }

    /// <summary>La commande qui produit un MP4 fragmenté sur la sortie standard. Une image recopiée commence sur l'image clé qui contient `start` (voir KeyframeAtAsync).</summary>
    public static List<string> FfmpegCommand(string path, ProbeSummary probe, PlayDecision decision, double start = 0, long maxKbps = 0, long maxHeight = 0, long channels = 2, string preset = "veryfast")
    {
        int? track = decision.Audio;

        if (decision.CopyVideo && start > 0)
            start += KeyframeMargin;

        List<string> command = ["-v", "error", "-nostdin", .. start > 0 ? new[] { "-ss", Fixed(start) } : [], "-i", path, "-map", "0:v:0", .. track is null ? [] : new[] { "-map", $"0:a:{track}" }];
        command.AddRange(["-sn", "-dn", "-map_metadata", "-1", "-map_chapters", "-1", .. VideoArguments(probe, decision, maxKbps, maxHeight, preset)]);

        if (track is not null)
            command.AddRange(AudioArguments(probe, decision, channels));

        // ffmpeg n'écrit l'en-tête d'un AC-3 ou d'un E-AC-3 recopié qu'après en avoir lu un paquet : sans delay_moov, le flux est vide (il l'est avec le hub Python). use_editlist 0 garde alors le départ à l'image clé, comme pour les autres sons.
        bool delayed = decision.CopyAudio && probe.Audio.FirstOrDefault(x => x.Index == track)?.Codec is "ac3" or "eac3";
        command.AddRange(["-movflags", .. delayed ? new[] { "frag_keyframe+empty_moov+default_base_moof+delay_moov", "-use_editlist", "0" } : ["frag_keyframe+empty_moov+default_base_moof"], "-f", "mp4", "pipe:1"]);

        return command;
    }

    /// <summary>Un nombre avec trois décimales, comme ffmpeg les lit.</summary>
    public static string Fixed(double value) => Lenient.Round(value, 3).ToString("F3", CultureInfo.InvariantCulture);

    /// <summary>Un nombre JSON tel qu'un message l'écrit : un entier sans décimale, un décimal avec au moins une.</summary>
    public static string Shown(JsonValue value)
    {
        string raw = value.ToJsonString();

        return raw.IndexOfAny(['.', 'e', 'E']) < 0 ? raw : Decimal(double.Parse(raw, NumberStyles.Float, CultureInfo.InvariantCulture));
    }

    /// <summary>Un décimal écrit avec au moins une décimale (« 8.0 », « 12.5 »).</summary>
    public static string Decimal(double value)
    {
        string text = value.ToString("R", CultureInfo.InvariantCulture);

        return text.IndexOfAny(['.', 'E', 'N', 'I']) < 0 ? text + ".0" : text.Replace("E", "e");
    }

    private static (bool Ok, List<string> Why) CheckVideo(VideoTrack? video, PlayerCaps caps)
    {
        HashSet<string> readable = caps.Video;
        bool ok = video is not null && readable.Contains(video.Codec) && (video.Depth <= 8 || readable.Contains($"{video.Codec}10")) && !(video.Hdr && !caps.Hdr);

        if (video is not null && !readable.Contains(video.Codec))
            return (ok, [$"image {video.Codec} non lisible par ce lecteur"]);

        if (video is not null && !ok)
            return (ok, ["image 10 bits / HDR non lisible par ce lecteur"]);

        return (ok, []);
    }

    private static (bool TooTall, bool TooHeavy, List<string> Why) CheckLimits(ProbeSummary probe, VideoTrack? video, PlayerCaps caps, long maxKbps, long maxHeight)
    {
        CapsNumber limit = maxHeight != 0 ? new CapsNumber(maxHeight, maxHeight.ToString(CultureInfo.InvariantCulture)) : caps.Height;
        bool tooTall = video is not null && limit.Value != 0 && video.Height > limit.Value;
        bool tooHeavy = maxKbps != 0 && probe.Bitrate != 0 && probe.Bitrate / 1000.0 > maxKbps * 1.05;
        List<string> why = [];

        if (tooTall)
            why.Add($"image {video!.Height} p au-delà de {limit.Text} p");

        if (tooHeavy)
            why.Add($"débit {Decimal(Lenient.Round(probe.Bitrate / 1e6, 1))} Mb/s au-delà de {Decimal(Lenient.Round(maxKbps / 1000.0, 1))} Mb/s demandés");

        return (tooTall, tooHeavy, why);
    }

    private static (bool Ok, List<string> Why) CheckAudio(AudioTrack? track, PlayerCaps caps)
    {
        CapsNumber channels = caps.Channels;
        HashSet<string> readable = caps.AudioCodecs;
        bool ok = track is null || (readable.Contains(track.Codec) && track.Channels <= channels.Value);

        if (track is not null && !readable.Contains(track.Codec))
            return (ok, [$"son {track.Codec} non lisible par ce lecteur"]);

        if (track is not null && !ok)
            return (ok, [$"son {track.Channels} voies, le lecteur en prend {channels.Text}"]);

        return (ok, []);
    }

    /// <summary>L'image : recopiée (étiquetée hvc1 si c'est du HEVC, pour les lecteurs d'Apple), ou ré-encodée en H.264 8 bits, réduite seulement si elle dépasse la hauteur demandée.</summary>
    private static List<string> VideoArguments(ProbeSummary probe, PlayDecision decision, long maxKbps, long maxHeight, string preset)
    {
        if (decision.CopyVideo)
            return ["-c:v", "copy", .. probe.Video?.Codec == "hevc" ? new[] { "-tag:v", "hvc1" } : []];

        long source = probe.Video?.Height ?? 0;
        long wanted = maxHeight != 0 ? maxHeight : source;
        List<string> filters = source != 0 && source > wanted ? [$"scale=-2:{wanted}"] : [];
        List<string> arguments = ["-c:v", "libx264", "-preset", preset, "-crf", "21", "-profile:v", "high", "-level", "4.1", "-g", "48", "-sc_threshold", "0", "-vf", string.Join(',', [.. filters, "format=yuv420p"])];

        if (maxKbps != 0)
            arguments.AddRange(["-maxrate", $"{(long)(maxKbps * 0.92)}k", "-bufsize", $"{maxKbps * 2}k"]);

        return arguments;
    }

    /// <summary>Le son : recopié, ou converti en AAC avec au plus autant de voies que la source et que le lecteur.</summary>
    private static List<string> AudioArguments(ProbeSummary probe, PlayDecision decision, long channels)
    {
        if (decision.CopyAudio)
            return ["-c:a", "copy"];

        long source = probe.Audio.FirstOrDefault(x => x.Index == decision.Audio)?.Channels ?? 2;
        long output = Math.Max(1, Math.Min(source, channels));

        return ["-c:a", "aac", "-b:a", $"{96 + 64 * output}k", "-ac", output.ToString(CultureInfo.InvariantCulture)];
    }

    private static JsonObject VideoOf(JsonObject video)
    {
        string codec = Text(video["codec_name"]);
        string bits = Loose(video["bits_per_raw_sample"]);
        string pixels = Text(video["pix_fmt"]);
        string transfer = Text(video["color_transfer"]);

        return new JsonObject
        {
            ["codec"] = VideoNames.GetValueOrDefault(codec, codec), ["profile"] = Text(video["profile"]), ["width"] = Integer(video["width"]), ["height"] = Integer(video["height"]), ["fps"] = Fps(Text(video["avg_frame_rate"])),
            ["depth"] = bits.All(char.IsAsciiDigit) && Lenient.Int(bits) is long depth ? depth : pixels.Contains("10", StringComparison.Ordinal) ? 10 : 8,
            ["pix_fmt"] = pixels, ["hdr"] = transfer is "smpte2084" or "arib-std-b67", ["bitrate"] = Integer(video["bit_rate"])
        };
    }

    private static JsonObject AudioOf(JsonObject stream, int index)
    {
        JsonObject tags = Tags(stream);
        JsonObject disposition = Field(stream, "disposition");
        string codec = Text(stream["codec_name"]);
        long channels = Integer(stream["channels"]);

        return new JsonObject
        {
            ["index"] = index, ["codec"] = AudioNames.GetValueOrDefault(codec, codec), ["channels"] = channels != 0 ? channels : 2, ["lang"] = Text(tags["language"]), ["title"] = Text(tags["title"]),
            ["default"] = Truthy(disposition["default"]), ["commentary"] = Truthy(disposition["comment"]) || Truthy(disposition["visual_impaired"])
        };
    }

    private static JsonObject SubOf(JsonObject stream, int index)
    {
        JsonObject tags = Tags(stream);
        JsonObject disposition = Field(stream, "disposition");
        string codec = Text(stream["codec_name"]);

        return new JsonObject { ["index"] = index, ["codec"] = codec, ["lang"] = Text(tags["language"]), ["title"] = Text(tags["title"]), ["forced"] = Truthy(disposition["forced"]), ["default"] = Truthy(disposition["default"]), ["text"] = TextSubs.Contains(codec) };
    }

    /// <summary>Les chapitres utilisables, par début croissant, deux n'ayant jamais le même début ; ce qui ne donne pas un début valable est écarté.</summary>
    private static JsonArray Chapters(JsonNode? raw, double duration)
    {
        var byStart = new Dictionary<double, JsonObject>();

        foreach (JsonNode? node in raw as JsonArray ?? [])
            if (node is JsonObject chapter && Seconds(chapter["start_time"]) is double start)
                byStart.TryAdd(start, chapter);

        List<double> starts = [.. byStart.Keys.Order().Take(MaxChapters + 1)];
        var kept = new JsonArray();

        for (int i = 0; i < Math.Min(starts.Count, MaxChapters); i++)
            if (ChapterEnd(byStart[starts[i]], starts[i], i + 1 < starts.Count ? starts[i + 1] : null, duration) is double end)
            {
                string title = Tags(byStart[starts[i]])["title"] is JsonValue value && RequestBody.AsText(value) is string text ? Lenient.Cut(string.Join(' ', text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)), MaxChapterTitle) : string.Empty;
                kept.Add(new JsonObject { ["title"] = title, ["start"] = starts[i], ["end"] = end });
            }

        return kept;
    }

    private static double? ChapterEnd(JsonObject chapter, double start, double? following, double duration)
    {
        double end = Seconds(chapter["end_time"]) is double given && given > start ? given : following ?? duration;
        end = duration != 0 ? Math.Min(end, duration) : end;

        return end > start ? end : null;
    }

    /// <summary>Une position en secondes, à la milliseconde ; null pour ce qui n'en est pas une (absent, booléen, infini, négatif).</summary>
    private static double? Seconds(JsonNode? value) => value?.GetValueKind() is JsonValueKind.True or JsonValueKind.False ? null : Lenient.Float(value) is double seconds && double.IsFinite(seconds) && seconds >= 0 ? Lenient.Round(seconds, 3) + 0.0 : null;

    private static string Container(string[] names) => ContainerFamily.FirstOrDefault(x => names.Contains(x.Key)).Family ?? names[0];

    private static double Fps(string text)
    {
        string[] parts = (text.Length > 0 ? text : "0/1").Split('/', 2);

        return Lenient.Float(parts[0]) is double top && Lenient.Float(parts.Length > 1 && parts[1].Length > 0 ? parts[1] : "1") is double bottom && bottom != 0 ? Lenient.Round(Finite(top / bottom), 3) : 0;
    }

    /// <summary>0, « inconnu », pour ce qui n'est pas un nombre fini : « nan » et l'infini ne s'écrivent pas en JSON.</summary>
    private static double Finite(double? value) => value is double number && double.IsFinite(number) ? number : 0;

    private static JsonObject Tags(JsonObject stream)
    {
        var tags = new JsonObject();

        foreach ((string key, JsonNode? value) in Field(stream, "tags"))
            tags[key.ToLowerInvariant()] = value?.DeepClone();

        return tags;
    }

    private static JsonObject Field(JsonObject source, string name) => source[name] as JsonObject ?? [];
    private static string Text(JsonNode? node) => RequestBody.AsText(node) ?? string.Empty;
    private static string Loose(JsonNode? node) => node is JsonValue value ? RequestBody.AsText(value) ?? value.ToJsonString() : string.Empty;
    private static long Integer(JsonNode? node) => Lenient.Float(node) is double number && double.IsFinite(number) ? (long)number : 0;
    private static bool Truthy(JsonNode? node) => MediaWorkshop.Common.Json.Truthy(node);

    [GeneratedRegex(@"(?:[^\w-]|_)+")]
    private static partial Regex NotWord();

    [GeneratedRegex(@"\A(op|opening|ed|ending)(?:[ -]?\d+)?\z")]
    private static partial Regex AloneSkip();

    [GeneratedRegex(@"(?<![\w-])(?:intro|introduction|opening[ -]credits|main[ -]titles|generique[ -](?:d[eu][ -]debut|(?:d|de[ -]l)[ -]ouverture))(?![\w-])")]
    private static partial Regex IntroTitle();

    [GeneratedRegex(@"(?<![\w-])(?:(?:end[ -])?credits|end[ -]titles|outro|generique(?:[ -]de[ -]fin)?)(?![\w-])")]
    private static partial Regex CreditsTitle();
}
