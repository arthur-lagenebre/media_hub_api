using System.Globalization;
using MediaHub.Data;
using MediaHub.Http;
using MediaHub.Scan;

namespace MediaHub.Media;

/// <summary>Un cadre dans une image, en fractions de sa largeur et de sa hauteur.</summary>
public readonly record struct CropBox(double X, double Y, double Width, double Height);

/// <summary>Les photos envoyées par l'administrateur : reconnues, recadrées, converties par ffmpeg. Les échecs sont des réponses : 415 (image illisible), 501 (rien pour convertir).</summary>
public static class PhotoConvert
{
    public const int UploadMax = 10 << 20;
    public const int Side = 1280;      // la photo d'un artiste ne dépasse pas ce côté : c'est la plus grande taille que le serveur sert
    public static readonly string[] Extensions = [".jpg", ".png", ".webp"];

    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(60);

    /// <summary>L'extension (.jpg, .png ou .webp) de l'image que ces octets contiennent, d'après leur début ; null si ce n'en est pas une.</summary>
    public static string? Extension(byte[] data) => data switch
    {
        [0xFF, 0xD8, 0xFF, ..] => ".jpg",
        [0x89, (byte)'P', (byte)'N', (byte)'G', (byte)'\r', (byte)'\n', 0x1A, (byte)'\n', ..] => ".png",
        [(byte)'R', (byte)'I', (byte)'F', (byte)'F', ..] => data.Length >= 12 && data.AsSpan(8, 4).SequenceEqual("WEBP"u8) ? ".webp" : null,
        _ => null,
    };

    /// <summary>Le corps de la requête, une image de 10 Mo au plus ; 413 au-delà, 415 si ce n'est ni du JPEG, ni du PNG, ni du WebP.</summary>
    public static async Task<(byte[] Data, string Extension)> ReadAsync(HttpContext context)
    {
        if (context.Request.ContentLength > UploadMax)
            throw new HttpError(413, $"fichier trop gros (au plus {UploadMax >> 20} Mo)");

        byte[] data = await RequestBody.ReadBytesAsync(context, UploadMax) ?? throw new HttpError(413, $"fichier trop gros (au plus {UploadMax >> 20} Mo)");

        return Extension(data) is string extension ? (data, extension) : throw new HttpError(415, "ce n'est pas une image JPEG, PNG ou WebP");
    }

    /// <summary>Le cadre d'après "x,y,l,h" ; 400 si ce n'est pas un rectangle dans l'image.</summary>
    public static CropBox Box(string text)
    {
        string[] parts = text.Split(',');

        if (parts.Length != 4 || parts.Select(Lenient.Float).ToArray() is not [double x, double y, double w, double h])
            throw new HttpError(400, "recadrage attendu : x,y,largeur,hauteur");

        if (!(x >= 0 && x < 1 && y >= 0 && y < 1 && w > 0 && w <= 1 && h > 0 && h <= 1 && x + w <= 1.0001 && y + h <= 1.0001))
            throw new HttpError(400, "le recadrage sort de l'image");

        return new CropBox(x, y, w, h);
    }

    /// <summary>Le cadre `crop=x,y,largeur,hauteur` de l'adresse, ou null.</summary>
    public static CropBox? OfQuery(QueryValues query) => query["crop"] is string text ? Box(text) : null;

    /// <summary>Le cadre `{"x", "y", "w", "h"}` d'un corps de requête ; un champ absent compte pour vide.</summary>
    public static CropBox OfBody(RequestBody body) => Box(string.Join(",", new[] { "x", "y", "w", "h" }.Select(x => body.Has(x) ? Values.Show(body[x]) : string.Empty)));

    /// <summary>(octets, extension) de la photo à garder : en WebP rognée à `box` quand ffmpeg est là ; telle quelle sinon, ce qui exclut de la rogner.</summary>
    public static async Task<(byte[] Data, string Extension)> ForPhotoAsync(HubConfig config, byte[] data, CropBox? box, CancellationToken cancel)
    {
        if (config.Ffmpeg.Length > 0)
            return (await ToWebpAsync(config.Ffmpeg, data, box, cancel), ".webp");

        return box is null ? (data, Extension(data)!) : throw new HttpError(501, "ni Pillow ni ffmpeg : pas de recadrage possible");
    }

    /// <summary>Les octets WebP de `data`, rognés à `box` puis réduits à 1280 px au plus.</summary>
    public static Task<byte[]> ToWebpAsync(string ffmpeg, byte[] data, CropBox? box, CancellationToken cancel)
    {
        string crop = box is CropBox b ? $"crop=iw*{Repr(b.Width)}:ih*{Repr(b.Height)}:iw*{Repr(b.X)}:ih*{Repr(b.Y)}," : string.Empty;

        return RunAsync(ffmpeg, ["-v", "error", "-nostdin", "-i", "pipe:0", "-vf", $"{crop}scale='min({Side},iw)':'min({Side},ih)':force_original_aspect_ratio=decrease", "-frames:v", "1", "-c:v", "libwebp", "-q:v", "85", "-f", "webp", "pipe:1"], data, cancel);
    }

    /// <summary>Les octets JPEG de `data`, à la taille d'origine ; 501 sans ffmpeg.</summary>
    public static Task<byte[]> ToJpegAsync(string ffmpeg, byte[] data, CancellationToken cancel) => ffmpeg.Length == 0 ? throw new HttpError(501, "ni Pillow ni ffmpeg : pas de conversion en JPEG possible") : RunAsync(ffmpeg, ["-v", "error", "-nostdin", "-i", "pipe:0", "-frames:v", "1", "-q:v", "2", "-f", "mjpeg", "pipe:1"], data, cancel);

    /// <summary>Le nombre écrit comme le hub Python l'écrit dans la commande de ffmpeg : 0.5, 1.0, 1e-05.</summary>
    public static string Repr(double value)
    {
        string text = value.ToString("R", CultureInfo.InvariantCulture);

        if (text.IndexOf('E') is int e and >= 0)
        {
            string exponent = text[(e + 1)..];
            string sign = exponent.StartsWith('-') ? "-" : "+";

            return $"{text[..e]}e{sign}{exponent.TrimStart('+', '-').PadLeft(2, '0')}";
        }

        return text.Contains('.') || text.Contains('N') || text.Contains('∞') ? text : $"{text}.0";
    }

    private static async Task<byte[]> RunAsync(string ffmpeg, string[] arguments, byte[] data, CancellationToken cancel)
    {
        ToolOutput done;

        try
        {
            done = await ToolRun.RunAsync(ffmpeg, arguments, Timeout, cancel, data);
        }
        catch (ToolFailure e)
        {
            throw new HttpError(415, $"ffmpeg n'a pas répondu ({e.Message})");
        }

        return done.Code == 0 && done.Output.Length > 0 ? done.Output : throw new HttpError(415, "image illisible");
    }
}
