using System.Globalization;
using System.Numerics;
using System.Text.RegularExpressions;
using MediaHub.Accounts;
using MediaHub.Catalog;
using MediaHub.Data;
using MediaHub.Http;
using MediaHub.Media;
using Microsoft.Data.Sqlite;

namespace MediaHub.Playback;

/// <summary>Les fichiers de la médiathèque : le fichier d'une entrée, son chemin sur le disque, et son envoi avec les requêtes Range.</summary>
public static partial class MediaFiles
{
    public const int Chunk = 256 * 1024;

    /// <summary>Le fichier `id` (404 s'il n'existe pas), à condition que le compte ait ce droit sur sa bibliothèque (403 sinon).</summary>
    public static EntryRow Entry(SqliteConnection connection, Caller caller, string id, string right = "view")
    {
        EntryRow entry = connection.One("SELECT * FROM entries WHERE id=@1", EntryRow.Read, id) ?? throw new HttpError(404, "fichier inconnu");

        switch (right)
        {
            case "play":
                caller.RequirePlay(entry.Library);
                break;
            case "download":
                caller.RequireDownload(entry.Library);
                break;
            default:
                caller.RequireView(entry.Library);
                break;
        }

        return entry;
    }

    /// <summary>Le chemin du fichier sur le disque ; 404 si sa bibliothèque n'est plus configurée, 400 s'il sortirait de son dossier.</summary>
    public static string PathOf(HubConfig config, EntryRow entry) => (config.Library(entry.Library) ?? throw new HttpError(404, "bibliothèque inconnue")).PathOf(entry.Path) ?? throw new HttpError(400, "chemin refusé");

    /// <summary>Le titre de la série d'un épisode ; vide pour un film.</summary>
    public static string ShowTitle(SqliteConnection connection, EntryRow entry) => connection.One("SELECT title, type FROM items WHERE id=@1", x => (Title: x.Text("title"), Type: x.Text("type")) is var found && found.Type == "show" ? found.Title : string.Empty, entry.ItemId) ?? string.Empty;

    /// <summary>Le titre d'un fichier pour l'administrateur : « Série · Épisode », ou le titre seul.</summary>
    public static string Label(string show, EntryRow entry) => show.Length > 0 ? $"{show} · {entry.Title}" : entry.Title;

    /// <summary>Qui fait le transfert de cette requête, d'où et avec quoi.</summary>
    public static Activity.TransferSource Source(HttpContext context, Caller caller) => new(caller.Id, caller.Name, ClientOrigin.ThrottleKey(context), caller.Origin, context.Request.Headers.UserAgent.FirstOrDefault());

    /// <summary>(début, fin, statut) de ce que demande l'en-tête Range : 206 pour une partie, 200 pour le tout (pas d'en-tête, ou un qu'on ne comprend pas) ; null quand la partie sort du fichier (416).</summary>
    public static (long Start, long End, int Status)? RangeBounds(string? header, long size)
    {
        Match found = header is null ? Match.Empty : RangeForm().Match(header.Trim());
        string first = found.Success ? found.Groups[1].Value : string.Empty;
        string last = found.Success ? found.Groups[2].Value : string.Empty;

        if (first.Length == 0 && last.Length == 0)
            return (0, size - 1, 200);

        (long start, long end) = first.Length > 0 ? (Digits(first), last.Length > 0 ? Digits(last) : size) : (Math.Max(0, size - Digits(last)), size);
        end = Math.Min(end, size - 1);

        return start > end ? null : (start, end, 206);
    }

    /// <summary>Le fichier, avec les requêtes Range. `track` inscrit l'envoi dans l'activité et `attempt` une tentative de téléchargement, autour de l'envoi réel seulement : ni un HEAD, ni un 404, ni un 416 n'y laissent de trace.</summary>
    public static async Task SendAsync(HttpContext context, string path, IReadOnlyDictionary<string, string> headers, Func<Activity.Transfer>? track = null, Func<long, long, Activity.AttemptScope?>? attempt = null, string? type = null)
    {
        FileStream file;

        try
        {
            file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 1, FileOptions.Asynchronous | FileOptions.SequentialScan);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            throw new HttpError(404, "fichier introuvable");
        }

        await using (file)
        {
            HttpResponse response = context.Response;
            long size = file.Length;
            string mime = type ?? MediaTypes.Guess(Path.GetFileName(path)) ?? "application/octet-stream";

            if (RangeBounds(context.Request.Headers.Range.FirstOrDefault(), size) is not (long start, long end, int status))
            {
                response.StatusCode = 416;
                response.ContentType = mime;
                response.ContentLength = 0;
                response.Headers.ContentRange = $"bytes */{size}";

                return;
            }

            response.StatusCode = status;
            response.ContentType = mime;
            response.Headers.AcceptRanges = "bytes";
            response.ContentLength = end - start + 1;

            if (status == 206)
                response.Headers.ContentRange = $"bytes {start}-{end}/{size}";

            foreach ((string name, string value) in headers)
                response.Headers[name] = value;

            if (HttpMethods.IsHead(context.Request.Method))
                return;

            using Activity.Transfer? sent = track?.Invoke();
            using Activity.AttemptScope? reached = attempt?.Invoke(start, size);
            await CopyAsync(context, file, start, end - start + 1, x =>
            {
                sent?.Count(x);
                reached?.Count(x);
            });
            sent?.Complete();
            reached?.Complete();
        }
    }

    /// <summary>Un corps entier, déjà en mémoire.</summary>
    public static Task SendBodyAsync(HttpContext context, byte[] body, string mime, int status, IReadOnlyDictionary<string, string> headers)
    {
        HttpResponse response = context.Response;
        response.StatusCode = status;
        response.ContentType = mime;
        response.ContentLength = body.Length;

        foreach ((string name, string value) in headers)
            response.Headers[name] = value;

        return HttpMethods.IsHead(context.Request.Method) || body.Length == 0 ? Task.CompletedTask : response.Body.WriteAsync(body, context.RequestAborted).AsTask();
    }

    /// <summary>Une réponse gardée sous une étiquette : 304 quand le client a déjà celle-là.</summary>
    public static Task SendTaggedAsync(HttpContext context, string tag, Func<byte[]> body, string mime)
    {
        Dictionary<string, string> headers = new() { ["ETag"] = tag, ["Cache-Control"] = "private, no-cache" };

        return context.Request.Headers.IfNoneMatch.FirstOrDefault() == tag ? SendBodyAsync(context, [], mime, 304, headers) : SendBodyAsync(context, body(), mime, 200, headers);
    }

    private static async Task CopyAsync(HttpContext context, FileStream file, long start, long length, Action<long> sent)
    {
        byte[] buffer = new byte[Chunk];
        file.Seek(start, SeekOrigin.Begin);

        while (length > 0)
        {
            int read = await file.ReadAsync(buffer.AsMemory(0, (int)Math.Min(Chunk, length)), context.RequestAborted);

            if (read == 0)
            {
                context.Abort();            // le fichier a raccourci depuis l'en-tête : la taille annoncée est fausse, la connexion ne peut plus servir

                return;
            }

            await context.Response.Body.WriteAsync(buffer.AsMemory(0, read), context.RequestAborted);
            length -= read;
            sent(read);
        }
    }

    /// <summary>Un nombre écrit en chiffres décimaux, de n'importe quelle écriture ; les très grands se ramènent à la borne.</summary>
    private static long Digits(string text)
    {
        BigInteger value = text.Aggregate(BigInteger.Zero, (total, x) => total * 10 + CharUnicodeInfo.GetDecimalDigitValue(x));

        return (long)BigInteger.Min(value, long.MaxValue);
    }

    [GeneratedRegex(@"\Abytes=(\d*)-(\d*)\z")]
    private static partial Regex RangeForm();
}
