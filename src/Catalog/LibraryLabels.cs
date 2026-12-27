using System.Globalization;
using System.Text;
using System.Text.Json.Nodes;
using MediaHub.Data;
using MediaHub.Http;
using MediaHub.Scan;
using Microsoft.Data.Sqlite;

namespace MediaHub.Catalog;

/// <summary>Le nom qu'un administrateur a donné à une bibliothèque, gardé dans la clé `library-labels` de kv ; ce qui n'est pas sûr à afficher est ignoré, et le nom d'origine s'affiche.</summary>
public static class LibraryLabels
{
    public const string Key = "library-labels";
    private const int MaxLength = 40;

    /// <summary>Lire puis réécrire le dictionnaire : deux renommages simultanés ne s'écrasent pas.</summary>
    private static readonly Lock Writing = new();

    /// <summary>Les blancs de str.strip() : ceux d'Unicode et les séparateurs \x1c à \x1f.</summary>
    private static readonly char[] WhiteSpace = [.. Enumerable.Range(0, 0x3001).Select(x => (char)x).Where(x => char.IsWhiteSpace(x) || x is >= '\u001c' and <= '\u001f')];

    public static bool IsUsable(string? label)
    {
        if (string.IsNullOrEmpty(label))
            return false;

        try
        {
            return Clean(label) == label;
        }
        catch (HttpError)
        {
            return false;
        }
    }

    /// <summary>{identifiant: libellé} tel que gardé, réduit à ce qui est sûr à afficher.</summary>
    public static Dictionary<string, string> Stored(SqliteConnection connection) => connection.GetElement(Key).Fields().Where(x => IsUsable(x.Value.Str())).ToDictionary(x => x.Name, x => x.Value.GetString()!);

    /// <summary>Le libellé affiché : celui que l'administrateur a choisi, sinon celui de la configuration.</summary>
    public static string Shown(SqliteConnection connection, MediaLibrary library) => Stored(connection).GetValueOrDefault(library.Id) is { Length: > 0 } chosen ? chosen : library.Label;

    public static string Shown(Database db, MediaLibrary library)
    {
        using SqliteConnection connection = db.Open();

        return Shown(connection, library);
    }

    public static JsonObject Describe(SqliteConnection connection, MediaLibrary library) => new() { ["id"] = library.Id, ["label"] = Shown(connection, library), ["default_label"] = library.Label, ["kind"] = library.Kind };

    /// <summary>Le libellé en NFC, blancs de bord retirés ; 400 s'il porte un caractère de contrôle ou de mise en forme, ou s'il fait plus de 40 caractères.</summary>
    public static string Clean(string text)
    {
        text = ScanText.ToForm(text, NormalizationForm.FormC).Trim(WhiteSpace);

        if (Categories(text).Any(x => x is UnicodeCategory.Control or UnicodeCategory.Format or UnicodeCategory.Surrogate or UnicodeCategory.PrivateUse or UnicodeCategory.OtherNotAssigned or UnicodeCategory.LineSeparator or UnicodeCategory.ParagraphSeparator))
            throw new HttpError(400, "le libellé ne doit contenir ni caractère de contrôle ni caractère de mise en forme");

        return CaseFolding.Length(text) > MaxLength ? throw new HttpError(400, $"le libellé fait {MaxLength} caractères au plus") : text;
    }

    /// <summary>Donne à la bibliothèque le libellé `text` ; vide ou absent, il rétablit le nom d'origine. 400, sans rien changer, si le texte est refusé ou déjà le nom d'une autre bibliothèque.</summary>
    public static void Rename(Database db, IReadOnlyList<MediaLibrary> libraries, MediaLibrary library, JsonNode? given)
    {
        if (given is not null && RequestBody.AsText(given) is null)
            throw new HttpError(400, "le libellé doit être un texte");

        string text = Clean(RequestBody.AsText(given) ?? string.Empty);
        bool custom = text.Length > 0 && text != ScanText.ToForm(library.Label, NormalizationForm.FormC);

        lock (Writing)
        {
            using SqliteConnection connection = db.Open();

            if (custom && TakenByAnother(connection, libraries, library, text) is string name)
                throw new HttpError(400, $"« {name} » est déjà le nom d'une autre bibliothèque");

            JsonObject kept = connection.GetValue(Key) as JsonObject ?? [];

            if (custom)
                kept[library.Id] = text;
            else
                kept.Remove(library.Id);

            connection.SetValue(Key, kept);
        }
    }

    /// <summary>Le nom (affiché ou d'origine) d'une autre bibliothèque que `text` reprend, ou celui qu'une bibliothèque absente de la configuration s'est choisi ; null sinon.</summary>
    private static string? TakenByAnother(SqliteConnection connection, IReadOnlyList<MediaLibrary> libraries, MediaLibrary library, string text)
    {
        string wanted = CaseFolding.Comparable(text);
        Dictionary<string, string> kept = Stored(connection);
        List<string> names = [.. libraries.Where(x => x.Id != library.Id).SelectMany(x => new[] { Shown(connection, x), x.Label })];
        names.AddRange(kept.Where(x => libraries.All(y => y.Id != x.Key)).Select(x => x.Value));

        return names.FirstOrDefault(x => CaseFolding.Comparable(x) == wanted);
    }

    /// <summary>Les catégories des caractères, une moitié de paire de substitution isolée comptant comme telle.</summary>
    private static IEnumerable<UnicodeCategory> Categories(string text)
    {
        for (int i = 0; i < text.Length; i++)
        {
            if (char.IsHighSurrogate(text[i]) && i + 1 < text.Length && char.IsLowSurrogate(text[i + 1]))
            {
                yield return CharUnicodeInfo.GetUnicodeCategory(char.ConvertToUtf32(text[i], text[i + 1]));
                i++;
            }
            else
                yield return CharUnicodeInfo.GetUnicodeCategory(text[i]);
        }
    }
}
