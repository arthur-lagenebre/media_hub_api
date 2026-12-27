using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using MediaHub.Accounts;
using MediaHub.Books;
using MediaHub.Contract;
using MediaHub.Data;
using MediaHub.Http;
using MediaHub.Playback;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.Data.Sqlite;

namespace MediaHub.Media;

/// <summary>Une image servie : ses octets, son type et l'étiquette sous laquelle elle est gardée.</summary>
public sealed record ServedImage(byte[] Data, string Mime, string Key);

/// <summary>Affiches, jaquettes, pochettes, couvertures : trouvées dans les fichiers eux-mêmes, réduites par ffmpeg, gardées dans HUB_DATA/img, avec les mêmes noms et les mêmes étiquettes que le hub Python.</summary>
public sealed partial class Images(HubConfig config, Database database)
{
    public static readonly int[] Widths = [160, 320, 480, 720, 1280];      // tailles demandables : le cache ne grossit pas au gré des paramètres

    private static readonly string[] PhotoExtensions = [".jpg", ".png", ".webp"];

    private readonly SemaphoreSlim _convert = new(Math.Max(1, config.MaxStreams));       // chaque réduction lance un ffmpeg : 40 pochettes à l'écran n'en lancent pas 40 d'un coup

    private string Cache => Path.Combine(config.Data, "img");

    public static string Sniff(byte[] data)
    {
        ReadOnlySpan<byte> head = data;

        if (head.StartsWith((ReadOnlySpan<byte>)[0xFF, 0xD8, 0xFF]))
            return "image/jpeg";

        if (head.StartsWith((ReadOnlySpan<byte>)[0x89, (byte)'P', (byte)'N', (byte)'G', 0x0D, 0x0A, 0x1A, 0x0A]))
            return "image/png";

        return head.StartsWith("RIFF"u8) && head.Length >= 12 && head[8..12].SequenceEqual("WEBP"u8) ? "image/webp" : "image/jpeg";
    }

    /// <summary>La largeur demandée ramenée à la première taille servie qui la contient ; 0 pour l'image d'origine.</summary>
    public static int SnapWidth(long width) => width == 0 ? 0 : Widths.FirstOrDefault(x => width <= x, Widths[^1]);

    public static void Map(IEndpointRouteBuilder routes)
    {
        routes.MapMethods(@"/img/{kind:regex(^(item|entry)$)}/{id:regex(^\w+$)}", ["GET", "HEAD"], OwnAsync)
              .Describe("L'image d'un élément ou d'un fichier")
              .GivesImage()
              .Refuses(403, 404);

        routes.MapMethods(@"/img/film/{id:regex(^\d+$)}", ["GET", "HEAD"], (HttpContext context, Caller caller, string id, QueryValues query, Images images) => images.SendPosterAsync(context, query, $"film:{id}", Path.Combine(images.Tmdb, $"film-{id}.jpg"), "pas d'affiche"))
              .Describe("L'affiche d'un film que la médiathèque n'a pas")
              .GivesImage()
              .Refuses(404);

        routes.MapMethods("/img/person/{**rest}", ["GET", "HEAD"], PersonAsync)
              .Describe("La photo d'une personne, par son identifiant TMDB")
              .GivesImage()
              .Refuses(400, 404);
    }

    /// <summary>(octets, type, étiquette) de l'image d'un élément ou d'un fichier ; null sans image.</summary>
    public async Task<ServedImage?> GetAsync(string kind, string id, int width, CancellationToken cancel)
    {
        using SqliteConnection connection = database.Open();
        (Row? row, string stamp) = RowAndStamp(connection, kind, id);

        if (row is null || config.Library(row.Library) is not MediaLibrary library)
            return null;

        string key = Key($"{kind}:{id}", stamp, width);
        string hit = Path.Combine(Cache, $"{key}.jpg");
        string miss = Path.Combine(Cache, $"{key}.none");

        if (File.Exists(hit))
        {
            byte[] data = await File.ReadAllBytesAsync(hit, cancel);

            return new ServedImage(data, Sniff(data), key);
        }

        if (File.Exists(miss))
            return null;

        byte[]? source = kind == "item" ? ItemSource(connection, library, row) : EntrySource(library, row);

        if (source is not { Length: > 0 })
        {
            if (kind == "item")
                Keep(miss, []);          // un élément sans image : on ne la cherche plus tant que son étiquette ne change pas (pas pour un fichier)

            return null;
        }

        return await StoreAsync(hit, source, width, key, cancel);
    }

    /// <summary>Oublie les images gardées des éléments et des fichiers d'une bibliothèque : elles se refont depuis le disque à la prochaine demande ; ni l'affiche choisie à la main ni celle de TMDB ne bougent. Rend le nombre de fichiers retirés du cache.</summary>
    public int ForgetLibrary(string library)
    {
        using SqliteConnection connection = database.Open();
        int removed = 0;

        foreach (string id in connection.Query("SELECT id FROM items WHERE lib=@1", x => x.Text("id"), library))
            removed += ForgetCached("item", id, RowAndStamp(connection, "item", id).Item2);

        foreach ((string id, string stamp) in connection.Query("SELECT e.id, e.size, e.mtime FROM entries e JOIN items i ON i.id=e.item_id WHERE i.lib=@1", x => (x.Text("id"), $"{Shown(x, "size")}|{Shown(x, "mtime")}"), library))
            removed += ForgetCached("entry", id, stamp);

        return removed;
    }

    /// <summary>Retire du cache l'image (à chaque largeur possible) et la marque « pas d'image » d'un élément ou d'un fichier ; le nombre de fichiers retirés.</summary>
    private int ForgetCached(string kind, string id, string stamp)
    {
        int removed = 0;

        foreach (int width in (int[])[0, .. Widths])
            foreach (string suffix in (string[])[".jpg", ".none"])
            {
                string file = Path.Combine(Cache, $"{Key($"{kind}:{id}", stamp, width)}{suffix}");

                try
                {
                    if (File.Exists(file))
                    {
                        File.Delete(file);
                        removed++;
                    }
                }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException)
                {
                }
            }

        return removed;
    }

    /// <summary>(octets, type, étiquette) d'une image posée sur le disque (une affiche, une photo), réduite et gardée comme les autres ; null si elle n'y est plus.</summary>
    public async Task<ServedImage?> FileAsync(string reference, string path, int width, CancellationToken cancel)
    {
        var info = new FileInfo(path);

        if (!info.Exists)
            return null;

        string key = Key($"file:{reference}", $"{info.Length}|{FileTimes.Nanoseconds(info)}", width);
        string hit = Path.Combine(Cache, $"{key}.jpg");

        if (File.Exists(hit))
        {
            byte[] data = await File.ReadAllBytesAsync(hit, cancel);

            return new ServedImage(data, Sniff(data), key);
        }

        return ReadFile(path) is byte[] source ? await StoreAsync(hit, source, width, key, cancel) : null;
    }

    private string Tmdb => Path.Combine(config.Data, "tmdb");
    private string People => Path.Combine(config.Data, "people");

    private static async Task OwnAsync(HttpContext context, Caller caller, string kind, string id, QueryValues query, Images images, Database database)
    {
        if (kind is not ("item" or "entry"))
            throw new HttpError(404, "introuvable");

        if (database.One($"SELECT lib FROM {(kind == "item" ? "items" : "entries")} WHERE id=@1", x => x.Text("lib"), id) is string library)
            caller.RequireView(library);

        ServedImage found = await images.GetAsync(kind, id, SnapWidth(Lenient.Int(query.Text("w")) ?? 0), context.RequestAborted) ?? throw new HttpError(404, "pas d'image");
        await MediaFiles.SendTaggedAsync(context, $"\"{found.Key}\"", () => found.Data, found.Mime);
    }

    /// <summary>La photo d'une personne : celle que l'administrateur a envoyée (HUB_DATA/people), sinon celle de TMDB (HUB_DATA/tmdb) ; 400 pour un identifiant qui n'est pas un nombre de neuf chiffres au plus, 404 sans photo.</summary>
    private static Task PersonAsync(HttpContext context, Caller caller, QueryValues query, Images images)
    {
        string target = context.Features.GetRequiredFeature<IHttpRequestFeature>().RawTarget;
        int cut = target.IndexOfAny(['?', '#']);

        if (PersonRoute().Match(BookFiles.Unquote(cut < 0 ? target : target[..cut])) is not { Success: true } found)
            throw new HttpError(404, "introuvable");

        string ident = found.Groups[1].Value;

        if (!PersonId().IsMatch(ident))
            throw new HttpError(400, "identifiant de personne invalide : un nombre de 9 chiffres au plus");

        string own = PhotoExtensions.Select(x => Path.Combine(images.People, $"{long.Parse(ident)}{x}")).FirstOrDefault(File.Exists) ?? string.Empty;
        string tmdb = Path.Combine(images.Tmdb, $"person-{long.Parse(ident)}.jpg");
        string path = own.Length > 0 ? own : File.Exists(tmdb) ? tmdb : Path.Combine(images.Tmdb, $"person-{ident}.jpg");

        return images.SendPosterAsync(context, query, $"person:{ident}", path, "pas de photo");
    }

    /// <summary>Garde `data` comme affiche de l'item (`extension` : .jpg ou .png) à la place de toute autre, l'image d'origine comprise ; l'affiche d'avant disparaît.</summary>
    public void SetPoster(SqliteConnection connection, string itemId, byte[] data, string extension)
    {
        string folder = Path.Combine(config.Data, "posters");
        Directory.CreateDirectory(folder);
        string name = $"{itemId}-{Convert.ToHexStringLower(SHA1.HashData(data))[..10]}{extension}";
        Disk.WriteAtomic(Path.Combine(folder, name), data);
        JsonNode? before = connection.GetValue($"poster:{itemId}");
        connection.SetValue($"poster:{itemId}", name);

        if (before?.GetValueKind() != JsonValueKind.String || (string)before! != name)
            ForgetPosterFile(before);
    }

    /// <summary>Retire l'affiche choisie de l'item, son fichier aussi : l'image d'origine revient.</summary>
    public void ClearPoster(SqliteConnection connection, string itemId)
    {
        if (connection.GetValue($"poster:{itemId}") is not JsonNode name)
            return;

        connection.Execute("DELETE FROM kv WHERE key=@1", $"poster:{itemId}");
        ForgetPosterFile(name);
    }

    private void ForgetPosterFile(JsonNode? name)
    {
        if (name?.GetValueKind() != JsonValueKind.String || (string)name! is not { Length: > 0 } file || Path.GetFileName(file) != file)
            return;

        try
        {
            File.Delete(Path.Combine(config.Data, "posters", file));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
        }
    }

    /// <summary>Envoie l'image `path`, réduite à `?w=` et gardée sous `reference` ; 404 (`absent`) quand le fichier n'y est pas.</summary>
    public async Task SendPosterAsync(HttpContext context, QueryValues query, string reference, string path, string absent)
    {
        ServedImage found = (File.Exists(path) ? await FileAsync(reference, path, SnapWidth(Lenient.Int(query.Text("w")) ?? 0), context.RequestAborted) : null) ?? throw new HttpError(404, absent);
        await MediaFiles.SendTaggedAsync(context, $"\"{found.Key}\"", () => found.Data, found.Mime);
    }

    private sealed record Row(string Id, string Library, string Type, string Meta, string Path, string Kind, string Stamp)
    {
        public static Row Item(SqliteDataReader x) => new(x.Text("id"), x.Text("lib"), x.Text("type"), x.Text("meta"), string.Empty, string.Empty, $"{Shown(x, "added")}|{Shown(x, "count")}|{Shown(x, "meta")}");
        public static Row Entry(SqliteDataReader x) => new(x.Text("id"), x.Text("lib"), string.Empty, x.Text("meta"), x.Text("rel"), x.Text("kind"), $"{Shown(x, "size")}|{Shown(x, "mtime")}");
    }

    /// <summary>(ligne, ce qui change quand l'image doit changer) d'un élément ou d'un fichier ; (null, "") s'il n'existe pas.</summary>
    private (Row?, string) RowAndStamp(SqliteConnection connection, string kind, string id)
    {
        if (kind != "item")
            return connection.One("SELECT * FROM entries WHERE id=@1", Row.Entry, id) is Row entry ? (entry, entry.Stamp) : (null, string.Empty);

        if (connection.One("SELECT * FROM items WHERE id=@1", Row.Item, id) is not Row item)
            return (null, string.Empty);

        string stamp = item.Stamp;

        if (connection.GetElement($"poster:{id}") is var chosen && Truthy(chosen))
            stamp += $"|poster:{(chosen.ValueKind == JsonValueKind.String ? chosen.GetString() : chosen.GetRawText())}";          // une autre affiche choisie : une autre image, donc un autre nom dans le cache

        return (item, stamp + (item.Type == "album" ? CoverStamp(config.Library(item.Library), item) : string.Empty));
    }

    /// <summary>Taille et date de la pochette d'un album : remplacer l'image par une autre du même nom doit invalider le cache.</summary>
    private static string CoverStamp(MediaLibrary? library, Row row)
    {
        JsonElement meta = JsonRead.Parse(row.Meta);

        if (library is null || meta.Get("cover_file").Str() is not { Length: > 0 } cover)
            return string.Empty;

        var info = new FileInfo(Path.Combine(library.Path, meta.Text("folder"), cover));

        return info.Exists ? $"|{info.Length}|{FileTimes.Nanoseconds(info)}" : string.Empty;
    }

    /// <summary>L'image d'un élément : l'affiche choisie à la main, sinon (album) la pochette du dossier, sinon l'affiche TMDB gardée, l'image posée à côté, ou celle d'un de ses fichiers.</summary>
    private byte[]? ItemSource(SqliteConnection connection, MediaLibrary library, Row item)
    {
        if (connection.GetElement($"poster:{item.Id}").Str() is { Length: > 0 } name && Path.GetFileName(name) == name && ReadFile(Path.Combine(config.Data, "posters", name)) is byte[] custom)
            return custom;

        JsonElement meta = JsonRead.Parse(item.Meta);

        if (item.Type == "album")
            return meta.Get("cover_file").Str() is { Length: > 0 } cover ? ReadFile(Path.Combine(library.Path, meta.Text("folder"), cover)) : null;

        if (meta.Get("poster_file").Str() is { Length: > 0 } poster && ReadFile(Path.Combine(Tmdb, poster)) is byte[] kept)
            return kept;

        if (meta.Get("image").Str() is { Length: > 0 } image && ReadFile(Path.Combine(library.Path, image)) is byte[] beside)
            return beside;

        foreach (Row entry in connection.Query("SELECT * FROM entries WHERE item_id=@1 ORDER BY season, disc, number, rel LIMIT 4", x => Row.Entry(x), item.Id))
            if (EntrySource(library, entry) is { Length: > 0 } found)
                return found;

        return null;
    }

    /// <summary>L'image propre à un fichier : la jaquette d'un .mkv, la couverture d'un tome ; null sinon.</summary>
    private static byte[]? EntrySource(MediaLibrary library, Row entry)
    {
        string path = Path.Combine(library.Path, entry.Path);
        JsonElement meta = JsonRead.Parse(entry.Meta);

        if (entry.Kind == "video")
            return Path.GetExtension(path).Equals(".mkv", StringComparison.OrdinalIgnoreCase) ? Matroska.Cover(path)?.Data : null;

        if (entry.Kind != "book")
            return null;

        try
        {
            return meta.Text("format") switch
            {
                "cbz" => ComicCover(path, meta.Get("info").Get("FrontCover")),
                "epub" => BookFiles.EpubCover(path),
                _ => null
            };
        }
        catch (Exception e) when (e is BookError or IOException or InvalidDataException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    /// <summary>La page que la fiche désigne comme couverture, sinon la première ; null sans image, ou quand la fiche désigne la couverture autrement que par un rang.</summary>
    private static byte[]? ComicCover(string path, JsonElement front)
    {
        using System.IO.Compression.ZipArchive archive = BookFiles.Open(path);
        List<System.IO.Compression.ZipArchiveEntry> pages = BookFiles.Pages(archive);

        if (pages.Count == 0)
            return null;

        if (front.ValueKind is not (JsonValueKind.Undefined or JsonValueKind.Null) && front.Integer() is not long)
            return null;

        long rank = front.Integer() ?? -1;

        return BookFiles.Read(pages[rank >= 0 && rank < pages.Count ? (int)rank : 0], "couverture");
    }

    private async Task<ServedImage> StoreAsync(string hit, byte[] source, int width, string key, CancellationToken cancel)
    {
        (byte[] data, string mime) = await ResizeAsync(source, width, cancel);
        Keep(hit, data);

        return new ServedImage(data, mime, key);
    }

    /// <summary>L'image réduite à `width` (jamais agrandie) en JPEG par ffmpeg ; telle quelle sans largeur, sans ffmpeg ou s'il échoue.</summary>
    private async Task<(byte[] Data, string Mime)> ResizeAsync(byte[] data, int width, CancellationToken cancel)
    {
        if (width == 0 || config.Ffmpeg.Length == 0)
            return (data, Sniff(data));

        await _convert.WaitAsync(cancel);

        try
        {
            ToolOutput done = await ToolRun.RunAsync(config.Ffmpeg, ["-v", "error", "-nostdin", "-i", "pipe:0", "-vf", $"scale='min({width},iw)':-2", "-frames:v", "1", "-q:v", "4", "-f", "mjpeg", "pipe:1"], TimeSpan.FromSeconds(30), cancel, data);

            return done.Code == 0 && done.Output.Length > 0 ? (done.Output, "image/jpeg") : (data, Sniff(data));
        }
        catch (ToolFailure)
        {
            return (data, Sniff(data));
        }
        finally
        {
            _convert.Release();
        }
    }

    /// <summary>Écrit dans le cache, qu'on recrée s'il a disparu en cours de route ; sans bruit si le disque refuse.</summary>
    private void Keep(string path, byte[] data)
    {
        try
        {
            Directory.CreateDirectory(Cache);
            Disk.WriteAtomic(path, data);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
        }
    }

    /// <summary>Les octets d'une image posée sur le disque ; null si elle manque, ne se lit pas ou est vide.</summary>
    private static byte[]? ReadFile(string path)
    {
        try
        {
            return File.Exists(path) && File.ReadAllBytes(path) is { Length: > 0 } data ? data : null;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    private static string Key(string reference, string stamp, int width) => Convert.ToHexStringLower(SHA1.HashData(Encoding.UTF8.GetBytes($"{reference}|{stamp}|{width}")))[..24];

    /// <summary>Une valeur de la base écrite comme le hub l'écrit dans une étiquette : un entier tel quel, un décimal avec au moins une décimale, un texte tel quel.</summary>
    private static string Shown(SqliteDataReader row, string column)
    {
        object value = row.GetValue(row.GetOrdinal(column));

        return value switch
        {
            long number => number.ToString(System.Globalization.CultureInfo.InvariantCulture),
            double number => Probe.Decimal(number),
            string text => text,
            DBNull => "None",
            _ => Convert.ToString(value, System.Globalization.CultureInfo.InvariantCulture) ?? string.Empty
        };
    }

    private static bool Truthy(JsonElement value) => value.ValueKind switch
    {
        JsonValueKind.String => value.GetString()!.Length > 0,
        JsonValueKind.False => false,
        JsonValueKind.Number => value.GetDouble() != 0,
        JsonValueKind.Array => value.GetArrayLength() > 0,
        JsonValueKind.Object => value.EnumerateObject().Any(),
        JsonValueKind.True => true,
        _ => false
    };

    [GeneratedRegex(@"\A/img/person/([^/]*)\z")]
    private static partial Regex PersonRoute();

    [GeneratedRegex(@"\A[0-9]{1,9}\z")]
    private static partial Regex PersonId();
}
