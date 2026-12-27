using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using MediaHub.Data;
using Microsoft.Data.Sqlite;

namespace MediaHub.Catalog;

/// <summary>Ce que l'administrateur a corrigé d'un artiste ; null pour ce qui ne l'est pas.</summary>
public sealed record ArtistCorrections(string? Name, IReadOnlyList<string>? Genres, string? Summary, string? Country, string? Active, string? Mbid)
{
    public static readonly ArtistCorrections None = new(null, null, null, null, null, null);

    /// <summary>Les champs corrigés, dans l'ordre où l'API les cite.</summary>
    public IEnumerable<string> Fields => new (string Name, object? Value)[] { ("name", Name), ("genres", Genres), ("summary", Summary), ("country", Country), ("active", Active), ("mbid", Mbid) }.Where(x => x.Value is not null).Select(x => x.Name);
}

/// <summary>Relire les corrections gardées dans la base : un champ abîmé est ignoré, jamais une erreur.</summary>
public static partial class Corrections
{
    private const string ArtistPrefix = "artistedit:";
    private const int MaxGenres = 20;

    private static readonly string[] ReleaseTypes = ["album", "ep", "single", "compilation", "live", "soundtrack", "remix"];

    public static ArtistCorrections OfArtist(SqliteConnection connection, string library, string artistId) => Artist(connection.GetElement($"{ArtistPrefix}{library}:{artistId}"));

    /// <summary>Les corrections des artistes d'une bibliothèque, par identifiant d'artiste.</summary>
    public static Dictionary<string, ArtistCorrections> OfLibrary(SqliteConnection connection, string library)
    {
        string prefix = $"{ArtistPrefix}{library}:";

        return connection.Query("SELECT key, value FROM kv WHERE substr(key, 1, length(@1))=@1", x => (Id: x.Text("key")[prefix.Length..], Kept: Artist(JsonRead.Parse(x.Text("value")))), prefix).ToDictionary(x => x.Id, x => x.Kept);
    }

    public static Dictionary<string, string> NamesOf(SqliteConnection connection, string library) => OfLibrary(connection, library).Where(x => x.Value.Name is not null).ToDictionary(x => x.Key, x => x.Value.Name!);

    /// <summary>Les champs corrigés d'un album, et `poster` si une pochette a été choisie.</summary>
    public static List<string> AlbumFields(SqliteConnection connection, ItemRow album)
    {
        JsonElement kept = connection.GetElement($"edit:{album.Library}:{album.Id}");
        List<string> fields = [];
        AddIf("title", Clean(kept.Get("title"), 300) is { Length: > 0 });
        AddIf("year", kept.Get("year").Loose() is { Length: 4 } year && year.All(char.IsAsciiDigit) && int.Parse(year) >= 1000 && int.Parse(year) <= DateTime.Today.Year + 1);
        AddIf("genres", Genres(kept.Get("genres")) is not null);
        AddIf("label", Clean(kept.Get("label"), 200) is not null);
        AddIf("type", ReleaseTypes.Contains(kept.Get("type").Str()));
        AddIf("poster", connection.GetElement($"poster:{album.Id}").IsSet());

        return fields;

        void AddIf(string field, bool isKept)
        {
            if (isKept)
                fields.Add(field);
        }
    }

    private static ArtistCorrections Artist(JsonElement kept) => kept.ValueKind != JsonValueKind.Object ? ArtistCorrections.None : new(Clean(kept.Get("name"), 200) is { Length: > 0 } name ? name : null, Genres(kept.Get("genres")), Clean(kept.Get("summary"), 5000, true), Clean(kept.Get("country"), 100), Clean(kept.Get("active"), 60), Mbid(kept.Get("mbid")));

    private static string? Mbid(JsonElement value) => MbidForm().Match(value.Str()?.Trim() ?? string.Empty) is { Success: true } found ? found.Groups[1].Value.ToLowerInvariant() : null;

    private static List<string>? Genres(JsonElement value)
    {
        if (value.ValueKind != JsonValueKind.Array || value.GetArrayLength() > MaxGenres)
            return null;

        List<string?> genres = [.. value.EnumerateArray().Select(x => Clean(x, 60))];

        return genres.All(x => x is { Length: > 0 }) ? [.. genres.OfType<string>().Distinct()] : null;
    }

    /// <summary>Le texte sans caractère invisible ni blanc aux bords ; null s'il n'est pas un texte, porte un caractère de contrôle ou est trop long. Les deux liants (U+200C, U+200D) restent : ils font partie de certaines écritures.</summary>
    private static string? Clean(JsonElement value, int limit, bool multiline = false)
    {
        if (value.Str() is not string text)
            return null;

        text = multiline ? text.Replace("\r\n", "\n") : text;

        if (text.Any(x => char.IsControl(x) && !(multiline && x == '\n')))
            return null;

        string clean = string.Concat(text.EnumerateRunes().Where(x => Rune.GetUnicodeCategory(x) != UnicodeCategory.Format || x.Value is 0x200C or 0x200D)).Trim();

        return CaseFolding.Length(clean) <= limit ? clean : null;
    }

    [GeneratedRegex(@"\A(?:https?://(?:www\.)?musicbrainz\.org/artist/)?([0-9a-f]{8}(?:-[0-9a-f]{4}){3}-[0-9a-f]{12})/?\z", RegexOptions.IgnoreCase)]
    private static partial Regex MbidForm();
}
