using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using MediaHub.Data;
using MediaHub.Http;
using MediaHub.Scan;

namespace MediaHub.Requests;

/// <summary>Un refus d'une demande ; `Extra` s'ajoute à la réponse (l'élément déjà dans la médiathèque).</summary>
public sealed class RequestError(int status, string message, JsonObject? extra = null) : HttpError(status, message)
{
    public JsonObject? Extra { get; } = extra;
}

/// <summary>Ce que dit le corps d'une demande : `Key` est l'identifiant TMDB d'un film ou d'une série, ou le nom comparable d'un artiste.</summary>
public sealed record AskedRequest(string Kind, string Key, string Note, string Title, string Year, string? Mbid)
{
    public bool IsArtist => Kind == RequestRules.Artist;

    public long Tmdb => IsArtist ? 0 : long.Parse(Key, CultureInfo.InvariantCulture);
}

/// <summary>Les règles des demandes : sortes, états, et la lecture d'un corps, champ par champ, dans l'ordre du hub Python.</summary>
public static partial class RequestRules
{
    public const string Artist = "artist";
    public const int MaxText = 200;

    public static readonly string[] TmdbKinds = ["movie", "show"];
    public static readonly string[] AllKinds = ["movie", "show", Artist];
    public static readonly string[] Statuses = ["pending", "added", "declined"];

    private static readonly string[] UnknownArtists = ["artiste inconnu", "various artists", "artistes divers"];

    /// <summary>Le chemin d'un film ou d'une série chez TMDB, sur son site comme dans son API.</summary>
    public static string TmdbPath(string kind, long tmdb) => $"{(kind == "movie" ? "movie" : "tv")}/{tmdb}";

    public static string TmdbUrl(string kind, long tmdb) => $"https://www.themoviedb.org/{TmdbPath(kind, tmdb)}";

    public static string MusicBrainzUrl(string mbid) => $"https://musicbrainz.org/artist/{mbid}";

    /// <summary>Le nom de l'affiche dans HUB_DATA/tmdb, celui que lui donne l'enrichissement.</summary>
    public static string PosterFile(string kind, long tmdb) => kind == "movie" ? $"film-{tmdb}.jpg" : $"{tmdb}.jpg";

    public static bool IsMbid(string? text) => text is not null && MbidForm().IsMatch(text);

    /// <summary>La sorte de demande, parmi `allowed` ; 400 qui nomme ce qui est accepté.</summary>
    public static string Kind(JsonNode? value, string[] allowed)
    {
        if (RequestBody.AsText(value) is string kind && allowed.Contains(kind))
            return kind;

        throw new RequestError(400, allowed.Length == 2 ? "sorte de demande inconnue (movie ou show)" : "sorte de demande inconnue (movie, show ou artist)");
    }

    /// <summary>(kind, clé, message, titre, année, mbid) d'un corps de demande ; 400 en français pour ce qui ne va pas, dans cet ordre.</summary>
    public static AskedRequest Checked(RequestBody body)
    {
        string kind = Kind(body["kind"], AllKinds);

        if (kind == Artist)
        {
            (string name, string key) = ArtistName(body["name"]);
            string? mbid = Mbid(body["mbid"]);

            return new AskedRequest(kind, key, Text(body["note"], "message"), name, string.Empty, mbid);
        }

        long tmdb = TmdbId(body["tmdb"]);

        return new AskedRequest(kind, tmdb.ToString(CultureInfo.InvariantCulture), Text(body["note"], "message"), Text(body["title"], "titre"), Year(body["year"]), null);
    }

    /// <summary>Un texte facultatif d'au plus `limit` caractères, blancs de bord retirés ; 400 sinon.</summary>
    public static string Text(JsonNode? value, string what, int limit = MaxText)
    {
        if (value is null)
            return string.Empty;

        string text = ScanText.Strip(RequestBody.AsText(value) ?? throw new RequestError(400, $"{what} : un texte est attendu"));

        return ScanText.Length(text) > limit ? throw new RequestError(400, $"{what} trop long ({limit} caractères au plus)") : text;
    }

    /// <summary>(nom, nom comparable) d'un nom d'artiste : 1 à 200 caractères, sans caractère de contrôle ni de mise en forme ; 400 sinon.</summary>
    public static (string Name, string Key) ArtistName(JsonNode? value)
    {
        string name = ScanText.Strip(RequestBody.AsText(value) ?? throw new RequestError(400, "nom d'artiste attendu : un texte"));

        if (name.EnumerateRunes().Any(x => IsOther(x) || Rune.GetUnicodeCategory(x) is UnicodeCategory.LineSeparator or UnicodeCategory.ParagraphSeparator))
            throw new RequestError(400, "nom d'artiste : aucun caractère de contrôle permis");

        if (ScanText.Length(name) > MaxText)
            throw new RequestError(400, $"nom d'artiste trop long ({MaxText} caractères au plus)");

        string key = CaseFolding.Comparable(name);

        if (key.Length == 0)
            throw new RequestError(400, "nom d'artiste vide");

        return UnknownArtists.Contains(key) ? throw new RequestError(400, "ce nom ne désigne pas un artiste") : (name, key);
    }

    /// <summary>Un caractère de contrôle, de mise en forme, de substitution, privé ou non attribué (catégories Unicode C*).</summary>
    public static bool IsOther(Rune rune) => Rune.GetUnicodeCategory(rune) is UnicodeCategory.Control or UnicodeCategory.Format or UnicodeCategory.Surrogate or UnicodeCategory.PrivateUse or UnicodeCategory.OtherNotAssigned;

    /// <summary>Un blanc ou un séparateur (catégories Unicode Z*).</summary>
    public static bool IsSeparator(Rune rune) => Rune.GetUnicodeCategory(rune) is UnicodeCategory.SpaceSeparator or UnicodeCategory.LineSeparator or UnicodeCategory.ParagraphSeparator;

    /// <summary>L'identifiant MusicBrainz facultatif d'un artiste, en minuscules ; 400 pour autre chose qu'un UUID tel quel.</summary>
    private static string? Mbid(JsonNode? value)
    {
        if (value is null)
            return null;

        return RequestBody.AsText(value) is string text && IsMbid(text) ? text.ToLowerInvariant() : throw new RequestError(400, "mbid : l'identifiant MusicBrainz de l'artiste (8-4-4-4-12 chiffres hexadécimaux)");
    }

    /// <summary>Un identifiant TMDB : un entier JSON (ni booléen ni nombre à virgule) de 1 à 2⁵³ exclu ; 400 sinon.</summary>
    public static long TmdbId(JsonNode? value) => Integer(value) is long id && id is > 0 and < 1L << 53 ? id : throw new RequestError(400, "identifiant TMDB attendu : un entier positif");

    /// <summary>Un entier écrit comme tel en JSON (pas `5.0` ni `1e3`, qui sont des nombres à virgule) ; null sinon.</summary>
    public static long? Integer(JsonNode? value) => value is JsonValue number && number.GetValueKind() == JsonValueKind.Number && IntegerForm().IsMatch(number.ToJsonString()) && long.TryParse(number.ToJsonString(), NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out long found) ? found : null;

    /// <summary>Une année facultative : absente ou vide, sinon 4 chiffres, en texte ou en entier ; 400 sinon.</summary>
    private static string Year(JsonNode? value)
    {
        if (value is null || RequestBody.AsText(value) == string.Empty)
            return string.Empty;

        string text = RequestBody.AsText(value) ?? (value is JsonValue number && number.GetValueKind() == JsonValueKind.Number && IntegerForm().IsMatch(number.ToJsonString()) ? number.ToJsonString() : string.Empty);

        return YearForm().IsMatch(text) ? text : throw new RequestError(400, "année attendue : 4 chiffres");
    }

    [GeneratedRegex(@"\A[0-9a-f]{8}(?:-[0-9a-f]{4}){3}-[0-9a-f]{12}\z", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex MbidForm();

    [GeneratedRegex(@"\A-?[0-9]+\z")]
    private static partial Regex IntegerForm();

    [GeneratedRegex(@"\A[0-9]{4}\z")]
    public static partial Regex YearForm();
}
