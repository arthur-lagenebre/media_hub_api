using System.Globalization;
using System.Numerics;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using MediaHub.Accounts;
using MediaHub.Catalog;
using MediaHub.Contract;
using MediaHub.Data;
using MediaHub.Http;
using MediaHub.Media;
using MediaWorkshop.Common;

namespace MediaHub.Playback;

/// <summary>Lecture vidéo et audio : le plan de lecture, le fichier lu tel quel (Range), la conversion à la volée par ffmpeg, les sous-titres, la position de lecture et les téléchargements suivis.</summary>
public static partial class PlaybackEndpoints
{
    public const int DownloadsAsked = 50;            // les tentatives de téléchargement que /api/downloads accepte en une question
    public const double WatchedAt = 0.92;            // au-delà de cette part, le film est vu
    public const double ResumeMin = 20;              // en deçà (secondes), on ne reprend pas : on recommence

    private const long FullHd = 1080;                // la hauteur à laquelle on ramène un 4K à convertir
    private const long UhdFrom = 2000;               // à partir de cette hauteur, une image est du 4K

    public static void MapPlayback(this IEndpointRouteBuilder routes)
    {
        routes.MapPost(@"/api/play/{id:regex(^\w+$)}", PlanAsync)
              .Describe("Le plan de lecture d'une vidéo pour ce lecteur", "À demander à l'ouverture, puis à chaque changement de piste audio ou de qualité.")
              .Takes<PlayOrder>()
              .Gives<PlayPlan>()
              .Refuses(400, 403, 404, 500);

        routes.MapMethods(@"/api/play/{id:regex(^\w+$)}/start", ["GET", "HEAD"], StartAsync)
              .Describe("D'où part vraiment un flux `remux`")
              .QueryNumber("t", "L'instant voulu, en secondes.", false)
              .Gives<StreamStart>()
              .Refuses(400, 403, 404);

        routes.MapPost(@"/api/play/{id:regex(^\w+$)}/vlc", VlcAsync)
              .Describe("L'adresse d'une vidéo pour VLC, avec un jeton de ce seul fichier")
              .Gives<VlcLink>()
              .Refuses(400, 403, 404);

        routes.MapMethods(@"/media/{id:regex(^\w+$)}/file", ["GET", "HEAD"], FileAsync)
              .Describe("Le fichier tel quel")
              .Query("download", "Présent : en pièce jointe ; demande le droit de télécharger.")
              .Query("dl", "Avec `download` : l'identifiant de cette tentative, de 8 à 32 lettres ou chiffres, que suit `/api/downloads`.")
              .GivesRanges("*/*")
              .Refuses(400, 403, 404);

        routes.MapMethods(@"/media/{id:regex(^\w+$)}/stream", ["GET", "HEAD"], StreamAsync)
              .Describe("La vidéo convertie à la volée, en MP4 fragmenté", "L'adresse vient du plan de lecture ; pour avancer, la redemander avec `start`.")
              .Query("m", "Recopier l'image ou la ré-encoder.", "remux", "transcode")
              .QueryNumber("a", "La piste audio.")
              .QueryNumber("ca", "1 : recopier le son.")
              .QueryNumber("k", "Débit maximal, en kb/s.")
              .QueryNumber("h", "Hauteur maximale.")
              .QueryNumber("c", "Voies audio, de 1 à 6.")
              .QueryNumber("start", "Le départ, en secondes.", false)
              .GivesFile("video/mp4")
              .Refuses(400, 403, 404, 500, 501, 503);

        routes.MapMethods(@"/api/subs/{id:regex(^\w+$)}/{track}", ["GET", "HEAD"], SubtitlesAsync)
              .Describe("Un sous-titre, en WebVTT ou en PGS", "L'adresse vient du plan de lecture.")
              .GivesFile("text/vtt", "application/octet-stream")
              .Refuses(403, 404, 500);

        routes.MapPost("/api/progress", ProgressAsync)
              .Describe("Enregistrer où en est le compte dans un fichier")
              .Takes<ProgressReport>()
              .Gives<ProgressAnswer>()
              .Refuses(400, 403, 404);

        routes.MapMethods("/api/downloads", ["GET", "HEAD"], Downloads)
              .Describe("Où en sont ses téléchargements suivis")
              .Query("dl", "Les identifiants des tentatives, séparés par des virgules, 50 au plus.")
              .Gives<DownloadList>()
              .Refuses(400);
    }

    /// <summary>Le plan de lecture d'un fichier vidéo pour CE lecteur, à l'ouverture et à chaque changement de piste audio. Sans piste demandée, la piste audio suit les langues audio du compte ; un sous-titre peut être choisi d'office.</summary>
    private static async Task<IResult> PlanAsync(HttpContext context, CatalogSession catalog, string id, ProbeCache probes, Activity activity)
    {
        EntryRow entry = Video(catalog, id);
        JsonObject body = (await RequestBody.BindAsync(context))!.Fields;
        string path = MediaFiles.PathOf(catalog.Config, entry);
        ProbeSummary probe = await probes.OfAsync(entry, path, context.RequestAborted);
        (JsonObject caps, int? audio, long kbps, long height) = Settings(body);
        JsonObject settings = catalog.Preferences.Load(catalog.Caller.Id);
        List<string> audioLanguages = Words(settings["audio_langs"]);
        audio ??= Tracks.PickAudio(probe.Audio, audioLanguages);
        PlayDecision decision = Probe.Plan(probe, new PlayerCaps(caps), audio, kbps, height);
        string show = MediaFiles.ShowTitle(catalog.Connection, entry);
        activity.Decide(MediaFiles.Source(context, catalog.Caller), body["device"], entry.Id, MediaFiles.Label(show, entry), caps, decision.Mode, decision.Why);
        VideoTrack? video = probe.Video;
        height = decision.Mode == "transcode" && height == 0 && (video?.Height ?? FullHd) > FullHd ? FullHd : height;
        JsonArray subs = Subtitles.Listing(entry.Id, probe, path, catalog.InFrench);
        string heard = probe.Audio.FirstOrDefault(x => x.Index == decision.Audio)?.Lang ?? string.Empty;
        List<string> subLanguages = Words(settings["sub_langs"]);
        string? picked = Tracks.PickSub(subs, RequestBody.AsText(settings["sub_mode"]) ?? string.Empty, subLanguages.Count > 0 ? subLanguages : [catalog.InFrench ? "fr" : "en"], heard, audioLanguages);

        foreach (JsonObject sub in subs.Cast<JsonObject>())
            sub["selected"] = RequestBody.AsText(sub["id"]) == picked;

        var plan = new JsonObject
        {
            ["entry"] = entry.Id, ["item"] = entry.ItemId, ["title"] = entry.Title, ["show"] = show, ["season"] = entry.Season, ["number"] = entry.Number,
            ["mode"] = decision.Mode, ["why"] = new JsonArray([.. decision.Why.Select(x => JsonValue.Create(x))]), ["url"] = PlayUrl(entry, decision, caps, kbps, height), ["seekable"] = decision.Mode == "direct",
            ["duration"] = probe.Duration != 0 ? probe.Duration : entry.Duration, ["resume"] = Resume(catalog, entry), ["warning"] = Warning(decision, video),
            ["audio"] = new JsonArray([.. probe.Audio.Select(x => new JsonObject { ["index"] = x.Index, ["label"] = Tracks.TrackLabel(x, catalog.InFrench), ["lang"] = x.Lang, ["selected"] = x.Index == decision.Audio, ["commentary"] = x.Commentary })]),
            ["subs"] = subs,
            ["video"] = video is null ? null : new JsonObject { ["codec"] = video.Raw["codec"]?.DeepClone(), ["width"] = video.Raw["width"]?.DeepClone(), ["height"] = video.Raw["height"]?.DeepClone(), ["hdr"] = video.Raw["hdr"]?.DeepClone() },
            ["next"] = Next(catalog, entry),
            ["chapters"] = Probe.WithSkips(probe.Chapters)
        };

        return Reply.Json(WithProgress(plan, ProgressOf(catalog, entry.Id)));
    }

    /// <summary>D'où part vraiment un flux remux redemandé à `t` secondes : une image recopiée ne commence que sur une image clé.</summary>
    private static async Task<IResult> StartAsync(HttpContext context, CatalogSession catalog, string id, QueryValues query)
    {
        EntryRow entry = Video(catalog, id);
        double at = Positive(QueryNumber(query, "t", 0.0));
        string path = MediaFiles.PathOf(catalog.Config, entry);

        return Reply.Json(new StreamStart(await Probe.KeyframeAtAsync(catalog.Config.Ffprobe, path, at, context.RequestAborted)));
    }

    /// <summary>Pour « Ouvrir dans VLC » : l'adresse relative du fichier (avec un jeton VLC de ce seul fichier quand il y a des comptes), son titre et la position à reprendre.</summary>
    private static async Task<IResult> VlcAsync(HttpContext context, CatalogSession catalog, string id, AccountStore accounts, SessionTokens tokens)
    {
        await RequestBody.BindAsync(context);
        EntryRow entry = Video(catalog, id);
        string url = $"/media/{entry.Id}/file";

        if (accounts.Any() && accounts.Find(catalog.Caller.Id) is Account account)
            url += "?token=" + tokens.Vlc(account, entry.Id);

        return Reply.Json(new JsonObject { ["url"] = url, ["title"] = MediaFiles.Label(MediaFiles.ShowTitle(catalog.Connection, entry), entry), ["resume"] = Resume(catalog, entry) });
    }

    /// <summary>Le fichier tel quel, avec les Range. `?download=1` demande le droit de télécharger ; sans lui, c'est la lecture directe : le droit de lire.</summary>
    private static async Task FileAsync(HttpContext context, CatalogSession catalog, string id, QueryValues query, Activity activity)
    {
        bool download = query["download"] is not null;
        EntryRow entry = MediaFiles.Entry(catalog.Connection, catalog.Caller, id, download ? "download" : "play");
        string path = MediaFiles.PathOf(catalog.Config, entry);
        Dictionary<string, string> headers = new() { ["Cache-Control"] = "private, max-age=3600" };

        if (download)
            headers["Content-Disposition"] = "attachment; filename*=UTF-8''" + Uri.EscapeDataString(Path.GetFileName(path));

        string? kind = download ? "download" : entry.Kind switch { "video" => "direct", "audio" => "audio", _ => null };         // un livre qu'on lit n'est pas suivi : ses pages arrivent d'un coup
        Activity.TransferSource source = MediaFiles.Source(context, catalog.Caller);
        Func<Activity.Transfer>? track = kind is null ? null : () => activity.Open(source, entry.Id, kind, MediaFiles.Label(MediaFiles.ShowTitle(catalog.Connection, entry), entry), entry.Library);
        string attempt = download ? Activity.AttemptId(query["dl"]) : string.Empty;

        await MediaFiles.SendAsync(context, path, headers, track, attempt.Length > 0 ? (start, size) => activity.OpenAttempt(catalog.Caller.Id, attempt, start, size) : null);
    }

    /// <summary>Un MP4 fragmenté produit à la volée. Pas de taille, pas de Range : pour avancer, le client redemande avec `?start=`.</summary>
    private static async Task StreamAsync(HttpContext context, CatalogSession catalog, string id, QueryValues query, ProbeCache probes, Streams streams, Activity activity)
    {
        EntryRow entry = MediaFiles.Entry(catalog.Connection, catalog.Caller, id, "play");
        string path = MediaFiles.PathOf(catalog.Config, entry);

        if (catalog.Config.Ffmpeg.Length == 0)
            throw new HttpError(501, "ffmpeg est introuvable sur le serveur : seule la lecture directe est possible.");

        List<string> command = StreamCommand(path, await probes.OfAsync(entry, path, context.RequestAborted), query);
        using IDisposable slot = streams.TryEnter() ?? throw new HttpError(503, $"{streams.Max} conversions en cours : attends la fin de l'une d'elles.");
        string kind = query["m"] == "transcode" ? "transcode" : "remux";
        using Activity.Transfer sent = activity.Open(MediaFiles.Source(context, catalog.Caller), entry.Id, kind, MediaFiles.Label(MediaFiles.ShowTitle(catalog.Connection, entry), entry), entry.Library, false);        // dès le lancement : ffmpeg peut mettre des secondes à produire son premier bloc
        using System.Diagnostics.Process process = ToolRun.Start(catalog.Config.Ffmpeg, command);

        try
        {
            Task<string> errors = process.StandardError.ReadToEndAsync(CancellationToken.None);
            Stream output = process.StandardOutput.BaseStream;
            byte[] buffer = new byte[MediaFiles.Chunk];
            int read = await output.ReadAsync(buffer, context.RequestAborted);

            if (read == 0)
            {
                using var patience = new CancellationTokenSource(TimeSpan.FromSeconds(5));
                await process.WaitForExitAsync(patience.Token);
                string[] lines = (await errors).Trim().Split(["\r\n", "\n", "\r"], StringSplitOptions.None);

                throw new HttpError(500, "ffmpeg n'a rien produit : " + (lines is [.., { Length: > 0 } last] ? last : "erreur inconnue"));
            }

            HttpResponse response = context.Response;
            response.StatusCode = 200;
            response.ContentType = "video/mp4";
            response.Headers.CacheControl = "no-store";
            response.Headers.AcceptRanges = "none";
            response.Headers.Connection = "close";

            if (HttpMethods.IsHead(context.Request.Method))
            {
                sent.Complete();

                return;
            }

            while (read > 0)
            {
                await response.Body.WriteAsync(buffer.AsMemory(0, read), context.RequestAborted);
                sent.Count(read);
                read = await output.ReadAsync(buffer, context.RequestAborted);
            }

            sent.Complete();
        }
        finally
        {
            ToolRun.Stop(process);
        }
    }

    private static async Task SubtitlesAsync(HttpContext context, CatalogSession catalog, string id, string track, ProbeCache probes)
    {
        if (TrackName().Match(track) is not { Success: true } name)
            throw new HttpError(404, "introuvable");

        EntryRow entry = MediaFiles.Entry(catalog.Connection, catalog.Caller, id, "play");
        string path = MediaFiles.PathOf(catalog.Config, entry);
        string kind = name.Groups[1].Value;
        int index = (int)Math.Min(int.MaxValue, Digits(name.Groups[2].Value));
        string cache = Directory.CreateDirectory(Path.Combine(catalog.Config.Data, "subs")).FullName;
        HubConfig config = catalog.Config;

        if (name.Groups[3].Value == "sup")
        {
            if (kind != "e" || !(await probes.OfAsync(entry, path, context.RequestAborted)).Subs.Any(x => x.Index == index && Subtitles.IsPgs(x.Codec)))
                throw new HttpError(404, "sous-titres introuvables");

            string pgs = $"{entry.Id}-{entry.Mtime}-e{index}";
            string image = Path.Combine(cache, $"{pgs}.sup");

            if (!File.Exists(image))
                Disk.WriteAtomic(image, await Subtitles.FfmpegSupAsync(config.Ffmpeg, path, index, context.RequestAborted));

            await MediaFiles.SendTaggedAsync(context, $"\"{pgs}\"", () => File.ReadAllBytes(image), "application/octet-stream");

            return;
        }

        (string? side, string suffix) = kind == "s" ? SideFile(path, index) : (null, string.Empty);
        string stamp = $"{entry.Id}-{entry.Mtime}-{kind}{index}{suffix}";
        string target = Path.Combine(cache, $"{stamp}.vtt");

        if (!File.Exists(target))
        {
            string text = side is null ? await Subtitles.FfmpegVttAsync(config.Ffmpeg, path, index, context.RequestAborted) : await Subtitles.SideVttAsync(config.Ffmpeg, side, context.RequestAborted);
            Disk.WriteAtomic(target, new UTF8Encoding(false).GetBytes(text));
        }

        await MediaFiles.SendTaggedAsync(context, $"\"{stamp}\"", () => File.ReadAllBytes(target), "text/vtt; charset=utf-8");
    }

    /// <summary>La position de lecture d'un fichier ; un fichier assez avancé devient vu (une piste dès 80 %, un livre à sa dernière page).</summary>
    private static async Task<IResult> ProgressAsync(HttpContext context, CatalogSession catalog, Activity activity, Database database)
    {
        JsonObject body = (await RequestBody.BindAsync(context))!.Fields;
        EntryRow entry = MediaFiles.Entry(catalog.Connection, catalog.Caller, body.ContainsKey("entry") ? Shown(body["entry"]) : string.Empty);
        double position = Positive(Seconds(body, "position"));
        double duration = Positive(Seconds(body, "duration"));

        if (!double.IsFinite(position) || !double.IsFinite(duration))
            throw new HttpError(400, "position invalide");

        duration = duration != 0 ? duration : entry.Duration;
        bool done = Json.Truthy(body["done"]) || IsFinished(entry.Kind, position, duration);

        if (entry.Kind == "audio")                   // la musique n'a pas de reprise : seulement « écouté »
            done = done || (duration > 0 && position / duration > 0.8);

        double saved = done && entry.Kind != "book" ? duration : position;
        database.Execute("INSERT INTO progress(profile, entry_id, position, duration, done, updated) VALUES(@1,@2,@3,@4,@5,@6) ON CONFLICT(profile, entry_id) DO UPDATE SET position=excluded.position, duration=excluded.duration, done=excluded.done, updated=excluded.updated", catalog.Caller.Id, entry.Id, saved, duration, done ? 1 : 0, DateTimeOffset.UtcNow.ToUnixTimeSeconds());
        activity.Touch(catalog.Caller.Id, entry.Id);          // un film lu depuis la mémoire tampon du navigateur ne demande plus rien : sa ligne d'activité ne doit pas s'éteindre pour autant

        return Reply.Json(new ProgressAnswer(true, done));
    }

    /// <summary>Où en sont les tentatives de téléchargement demandées (`?dl=<id>,<id>,…`), pour le compte de la requête seulement.</summary>
    private static IResult Downloads(Caller caller, QueryValues query, Activity activity)
    {
        string[] parts = query.Text("dl").Split(',', StringSplitOptions.RemoveEmptyEntries);

        if (parts.Length > DownloadsAsked)
            throw new HttpError(400, $"trop de téléchargements demandés d'un coup ({DownloadsAsked} au plus)");

        return Reply.Json(new JsonObject { ["downloads"] = activity.AttemptsOf(caller.Id, [.. parts.Select(Activity.AttemptId).Where(x => x.Length > 0)]) });
    }

    public static bool IsFinished(string kind, double position, double duration) => duration > 0 && (kind == "book" ? position >= duration - 1 : position / duration >= WatchedAt);

    /// <summary>Le fichier vidéo `id`, que le compte a le droit de lire ; 400 si ce n'est pas une vidéo.</summary>
    private static EntryRow Video(CatalogSession catalog, string id)
    {
        EntryRow entry = MediaFiles.Entry(catalog.Connection, catalog.Caller, id, "play");

        return entry.Kind == "video" ? entry : throw new HttpError(400, "ce fichier n'est pas une vidéo");
    }

    /// <summary>(capacités du lecteur, piste audio demandée, débit et hauteur demandés) ; 400 si un réglage n'est pas un nombre.</summary>
    private static (JsonObject Caps, int? Audio, long Kbps, long Height) Settings(JsonObject body)
    {
        JsonNode? given = body["caps"];
        JsonObject caps = given as JsonObject ?? (Json.Truthy(given) ? throw new InvalidOperationException("capacités du lecteur illisibles") : []);
        long? audio = body["audio"] is null ? null : IntegerOf(body["audio"]) ?? throw new HttpError(400, "réglages invalides");
        long kbps = Json.Truthy(body["max_kbps"]) ? IntegerOf(body["max_kbps"]) ?? throw new HttpError(400, "réglages invalides") : 0;
        long height = Json.Truthy(body["max_height"]) ? IntegerOf(body["max_height"]) ?? throw new HttpError(400, "réglages invalides") : 0;

        return (caps, audio is null ? null : (int)Math.Clamp(audio.Value, int.MinValue, int.MaxValue), kbps, height);
    }

    /// <summary>Où le lecteur va chercher le fichier : tel quel (avec des Range) ou converti à la volée par /stream.</summary>
    private static string PlayUrl(EntryRow entry, PlayDecision decision, JsonObject caps, long kbps, long height)
    {
        string root = $"/media/{entry.Id}";

        if (decision.Mode == "direct")
            return $"{root}/file";

        long channels = Json.Truthy(caps["channels"]) ? IntegerOf(caps["channels"]) ?? throw new InvalidOperationException("voies du lecteur illisibles") : 2;
        List<string> arguments = [$"m={decision.Mode}", $"ca={(decision.CopyAudio ? 1 : 0)}", $"k={kbps}", $"h={height}", $"c={Math.Min(channels, 6)}"];

        if (decision.Audio is int audio)
            arguments.Add($"a={audio}");

        return $"{root}/stream?" + string.Join('&', arguments);
    }

    private static string Warning(PlayDecision decision, VideoTrack? video) => decision.Mode == "transcode" && (video?.Height ?? UhdFrom - 1) >= UhdFrom && video?.Codec is "hevc" or "av1"
        ? "Image 4K à convertir : le serveur n'a pas de carte vidéo pour cela, la lecture risque de saccader. Le débit demandé peut être baissé."
        : string.Empty;

    /// <summary>Où reprendre : la position enregistrée, tant que le fichier n'est pas fini et qu'on n'en est pas au tout début.</summary>
    private static double Resume(CatalogSession catalog, EntryRow entry) => ProgressOf(catalog, entry.Id) is { Done: false, Position: >= ResumeMin } progress ? progress.Position : 0;

    private static ProgressRow? ProgressOf(CatalogSession catalog, string entryId) => catalog.Connection.One("SELECT * FROM progress WHERE profile=@1 AND entry_id=@2", ProgressRow.Read, catalog.Caller.Id, entryId);

    private static JsonObject WithProgress(JsonObject target, ProgressRow? progress)
    {
        if (progress is not null)
            target["progress"] = new JsonObject { ["position"] = progress.Position, ["duration"] = progress.Duration, ["done"] = progress.Done, ["updated"] = progress.Updated };

        return target;
    }

    /// <summary>Ce qui suit : le fichier suivant de l'élément s'il est une vidéo, avec la progression du compte ; après la dernière partie d'un film, le film suivant de sa saga.</summary>
    private static JsonObject? Next(CatalogSession catalog, EntryRow entry)
    {
        List<EntryRow> rows = catalog.Entries(entry.ItemId);
        int index = rows.FindIndex(x => x.Id == entry.Id);

        if (index < 0)
            return null;

        if (index + 1 == rows.Count)
            return NextInSaga(catalog, entry);

        EntryRow following = rows[index + 1];

        return following.Kind == "video" ? WithProgress(Summary(following), ProgressOf(catalog, following.Id)) : null;
    }

    private static JsonObject Summary(EntryRow entry) => new() { ["id"] = entry.Id, ["title"] = entry.Title, ["season"] = entry.Season, ["number"] = entry.Number };

    /// <summary>Le film qui suit un film fini dans l'une de ses sagas : celles composées à la main dans leur ordre, puis celle de l'étiquette (sauf si une saga composée porte son nom). Seule sa bibliothèque compte.</summary>
    private static JsonObject? NextInSaga(CatalogSession catalog, EntryRow entry)
    {
        List<ItemRow> movies = catalog.Movies(entry.Library);

        if (movies.FirstOrDefault(x => x.Id == entry.ItemId) is not ItemRow item)
            return null;

        SagaFile.Content file = catalog.Sagas.Read();
        List<OwnedSaga> custom = SagaGroups.Owned(file.Sagas, movies);
        IEnumerable<(string Name, IReadOnlyList<RankedFilm> Films)> sagas = custom.Where(x => x.Films.Any(y => y.Film.Id == item.Id)).Select(x => (x.Name, x.Films));

        if (item.Group.Length > 0 && custom.All(x => x.Name != item.Group))
            sagas = sagas.Append((item.Group, TaggedPlaces(catalog, item.Group, movies, file)));

        foreach ((string name, IReadOnlyList<RankedFilm> films) in sagas)
        {
            long rank = films.First(x => x.Film.Id == item.Id).Rank;

            foreach (RankedFilm later in films.Where(x => x.Rank > rank))
                if (EntryRow.InOrder(catalog.Connection.Query("SELECT * FROM entries WHERE item_id=@1 AND kind='video'", EntryRow.Read, later.Film.Id), x => x).FirstOrDefault() is EntryRow first)
                {
                    JsonObject found = Summary(first);
                    found["title"] = later.Film.Title;
                    found["saga"] = name;

                    return found;
                }
        }

        return null;
    }

    /// <summary>Les films de la saga d'une étiquette, dans l'ordre de sa page : rangés par la collection TMDB quand on la connaît ; sinon les versions d'un même film prennent la place de la première sortie.</summary>
    private static List<RankedFilm> TaggedPlaces(CatalogSession catalog, string group, List<ItemRow> movies, SagaFile.Content file)
    {
        List<ItemRow> tagged = [.. SagaGroups.ByRelease(movies.Where(x => x.Group == group))];
        (Dictionary<string, long>? ranks, _) = catalog.MissingFilms().OfCollection(group, tagged, file.Ignored);

        if (ranks is not null)
            return [.. tagged.OrderBy(x => ranks[x.Id]).Select(x => new RankedFilm(x, ranks[x.Id]))];

        Dictionary<string, long> places = [];
        List<RankedFilm> films = [];

        foreach (ItemRow film in tagged)
        {
            string key = film.TmdbFilm is long tmdb and not 0 ? $"tmdb:{tmdb}" : $"id:{film.Id}";
            places.TryAdd(key, places.Count);
            films.Add(new RankedFilm(film, places[key]));
        }

        return [.. films.OrderBy(x => x.Rank)];
    }

    /// <summary>La commande ffmpeg qui répond à la requête : copie de l'image (remux) ou ré-encodage (transcode), départ, plafonds et nombre de voies demandés.</summary>
    private static List<string> StreamCommand(string path, ProbeSummary probe, QueryValues query)
    {
        string mode = query["m"] == "transcode" ? "transcode" : "remux";
        long? audio = query["a"] is null ? null : QueryInteger(query, "a", 0);
        bool copyAudio = mode == "remux" && QueryInteger(query, "ca", 1) == 1;
        var decision = new PlayDecision(mode, probe.Audio.Count > 0 && audio is not null ? (int)Math.Clamp(audio.Value, int.MinValue, int.MaxValue) : null, [], mode == "remux", copyAudio);
        double start = Positive(QueryNumber(query, "start", 0.0));

        return Probe.FfmpegCommand(path, probe, decision, start, QueryInteger(query, "k", 0), QueryInteger(query, "h", 0), Math.Max(1, Math.Min(6, QueryInteger(query, "c", 2))));
    }

    /// <summary>(chemin, fin de clé) du sous-titre posé à côté de la vidéo : sa taille et sa date entrent dans la clé, sinon corriger un .srt resterait sans effet.</summary>
    private static (string Path, string Suffix) SideFile(string video, int index)
    {
        List<SideFile> sides = Subtitles.SideFiles(video);

        if (index >= sides.Count)
            throw new HttpError(404, "sous-titres introuvables");

        var file = new FileInfo(sides[index].Path);

        if (!file.Exists)
            throw new HttpError(404, "sous-titres introuvables");

        return (file.FullName, $"-{file.Length}-{FileTimes.Nanoseconds(file)}");
    }

    private static long QueryInteger(QueryValues query, string name, long fallback) => query[name] is not string text ? fallback : Lenient.Int(text) ?? throw new HttpError(400, $"paramètre {name} invalide");

    private static double QueryNumber(QueryValues query, string name, double fallback) => query[name] is not string text ? fallback : Lenient.Float(text) ?? throw new HttpError(400, $"paramètre {name} invalide");

    /// <summary>Le plus grand de zéro et de `value` : ce qui n'est pas un nombre plus grand que zéro vaut zéro.</summary>
    private static double Positive(double value) => value > 0 ? value : 0.0;

    /// <summary>Un entier au sens large : un nombre JSON (sa partie entière), un booléen, un texte d'entier ; null pour le reste.</summary>
    private static long? IntegerOf(JsonNode? node)
    {
        if (node is not JsonValue value)
            return null;

        return value.GetValueKind() switch
        {
            JsonValueKind.True => 1,
            JsonValueKind.False => 0,
            JsonValueKind.Number => Truncated(value.ToJsonString()),
            JsonValueKind.String => Lenient.Int(value.GetValue<string>()),
            _ => null
        };
    }

    private static long Truncated(string number)
    {
        if (BigInteger.TryParse(number, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out BigInteger whole))
            return (long)BigInteger.Clamp(whole, long.MinValue, long.MaxValue);

        double value = double.Parse(number, NumberStyles.Float, CultureInfo.InvariantCulture);

        return double.IsFinite(value) ? (long)Math.Clamp(Math.Truncate(value), long.MinValue, long.MaxValue) : throw new InvalidOperationException("nombre trop grand");
    }

    /// <summary>Un identifiant de fichier tel que le corps le donne : un texte tel quel, un autre scalaire écrit comme le hub l'a toujours écrit.</summary>
    private static string Shown(JsonNode? node) => node switch
        {
            null => "None",
            JsonValue value when value.GetValueKind() == JsonValueKind.String => value.GetValue<string>(),
            JsonValue value when value.GetValueKind() == JsonValueKind.True => "True",
            JsonValue value when value.GetValueKind() == JsonValueKind.False => "False",
            _ => node.ToJsonString()
        };

    /// <summary>Un nombre de secondes du corps, zéro s'il n'y est pas ; 400 si ce n'est pas un nombre.</summary>
    private static double Seconds(JsonObject body, string name) => !body.ContainsKey(name) ? 0 : Lenient.Float(body[name]) ?? throw new HttpError(400, "position invalide");

    private static List<string> Words(JsonNode? node) => node is JsonArray list ? [.. list.Select(x => RequestBody.AsText(x)).OfType<string>()] : [];

    private static long Digits(string text) => (long)BigInteger.Min(text.Aggregate(BigInteger.Zero, (total, x) => total * 10 + CharUnicodeInfo.GetDecimalDigitValue(x)), long.MaxValue);

    [GeneratedRegex(@"\A([es])(\d+)\.(vtt|sup)\z")]
    private static partial Regex TrackName();
}
