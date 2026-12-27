using System.Text.RegularExpressions;
using MediaHub.Http;
using MediaHub.Media;

namespace MediaHub.Catalog;

/// <summary>La photo d'un artiste : artist.webp dans son dossier à la racine de la médiathèque, sinon artists/&lt;id&gt;.&lt;ext&gt; sous HUB_DATA. Celle d'une personne : people/&lt;id&gt;.&lt;ext&gt; si l'administrateur en a envoyé une, sinon celle de TMDB.</summary>
public static partial class Photos
{
    public const string Stem = "artist";

    /// <summary>Le fichier de la photo d'un artiste, ou null. Une photo à l'ancien nom (custom-&lt;id&gt;, sinon &lt;mbid&gt;) est ramenée au nom d'aujourd'hui au passage ; elle garde son nom si le renommage échoue.</summary>
    public static string? OfArtist(string folder, string artistId, string mbid, string? home)
    {
        if (home is not null && File.Exists(Path.Combine(home, $"{Stem}.webp")))
            return Path.Combine(home, $"{Stem}.webp");

        return Find(folder, artistId) ?? RenameOld(folder, artistId, mbid);
    }

    /// <summary>Le premier fichier &lt;stem&gt;.jpg, .png ou .webp de `folder` qui existe.</summary>
    public static string? Find(string folder, string stem) => PhotoConvert.Extensions.Select(x => Path.Combine(folder, $"{stem}{x}")).FirstOrDefault(File.Exists);

    /// <summary>Pose une photo sous &lt;stem&gt;&lt;ext&gt; dans `folder` à la place de l'ancienne (même nom, autre extension comprise), qui ne disparaît qu'une fois la nouvelle écrite ; son chemin.</summary>
    public static string Store(string folder, string stem, byte[] data, string extension)
    {
        Directory.CreateDirectory(folder);
        string target = Path.Combine(folder, $"{stem}{extension}");
        string part = Path.Combine(folder, $"{stem}.part");
        File.WriteAllBytes(part, data);
        File.Move(part, target, true);

        foreach (string other in PhotoConvert.Extensions.Where(x => x != extension))
            File.Delete(Path.Combine(folder, $"{stem}{other}"));

        return target;
    }

    /// <summary>Garde `data` comme photo de l'artiste, à la place de la sienne : en WebP rognée à `box` et réduite, dans son dossier (`home`) ; sans ffmpeg, telle quelle sous HUB_DATA/artists. Il ne lui reste qu'une photo.</summary>
    public static async Task SaveArtistAsync(HubConfig config, string artistId, byte[] data, string? home, CropBox? box, string mbid, CancellationToken cancel)
    {
        string legacy = Path.Combine(config.Data, "artists");
        (byte[] converted, string extension) = await PhotoConvert.ForPhotoAsync(config, data, box, cancel);

        Written(() =>
        {
            string target = home is not null && extension == ".webp" ? Store(home, Stem, converted, extension) : Store(legacy, artistId, converted, extension);

            foreach (string path in Everywhere(legacy, artistId, mbid, home).Where(x => !SamePath(x, target)))
            {
                try
                {
                    File.Delete(path);
                }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException)
                {
                }
            }
        });
    }

    /// <summary>La photo envoyée pour cette personne, ou null.</summary>
    public static string? OwnOfPerson(HubConfig config, long tmdb) => Find(Path.Combine(config.Data, "people"), $"{tmdb}");

    /// <summary>La photo montrée d'une personne : celle envoyée, sinon celle de TMDB ; null s'il n'y en a pas.</summary>
    public static string? OfPerson(HubConfig config, long tmdb) => OwnOfPerson(config, tmdb) ?? (Path.Combine(config.Data, "tmdb", $"person-{tmdb}.jpg") is var kept && File.Exists(kept) ? kept : null);

    /// <summary>Garde `data` comme photo envoyée de la personne, convertie et rognée comme celle d'un artiste.</summary>
    public static async Task SavePersonAsync(HubConfig config, long tmdb, byte[] data, CropBox? box, CancellationToken cancel)
    {
        (byte[] converted, string extension) = await PhotoConvert.ForPhotoAsync(config, data, box, cancel);
        Written(() => Store(Path.Combine(config.Data, "people"), $"{tmdb}", converted, extension));
    }

    /// <summary>Les octets de la photo `path` ; 500 si elle ne se lit pas.</summary>
    public static byte[] Read(string path)
    {
        try
        {
            return File.ReadAllBytes(path);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            throw new HttpError(500, $"photo illisible : {e.Message}");
        }
    }

    private static void Written(Action write)
    {
        try
        {
            write();
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            throw new HttpError(500, $"photo non enregistrée : {e.Message}");
        }
    }

    private static string? RenameOld(string folder, string artistId, string mbid)
    {
        foreach (string stem in new[] { $"custom-{artistId}", mbid })
        {
            if (stem.Length == 0 || !SafeStem().IsMatch(stem) || Find(folder, stem) is not string old)
                continue;

            string renamed = Path.Combine(folder, $"{artistId}{Path.GetExtension(old)}");

            try
            {
                File.Move(old, renamed, true);

                return renamed;
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                return old;
            }
        }

        return null;
    }

    /// <summary>Tous les fichiers où l'artiste a pu avoir une photo, ancien nom compris.</summary>
    private static IEnumerable<string> Everywhere(string legacy, string artistId, string mbid, string? home)
    {
        IEnumerable<string> stale = new[] { artistId, $"custom-{artistId}", mbid }.Where(x => x.Length > 0 && SafeStem().IsMatch(x)).SelectMany(x => PhotoConvert.Extensions.Select(y => Path.Combine(legacy, $"{x}{y}")));

        return home is null ? stale : stale.Append(Path.Combine(home, $"{Stem}.webp"));
    }

    private static bool SamePath(string a, string b) => string.Equals(Path.GetFullPath(a), Path.GetFullPath(b), OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);

    [GeneratedRegex(@"\A[\w-]+\z")]
    private static partial Regex SafeStem();
}
