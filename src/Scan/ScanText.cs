using System.Globalization;
using System.Text;

namespace MediaHub.Scan;

/// <summary>Le texte tel que le scan le range : pli de la casse, accents retirés, initiale, clé de tri, caractères invisibles. Chaque point de code compte pour un, comme dans la base.</summary>
public static partial class ScanText
{
    private static readonly Dictionary<int, string> Folds = Table(UnicodeTables.Folding);
    private static readonly Dictionary<int, string> Uppers = Table(UnicodeTables.MultipleUppercase);
    private static readonly (int Start, int End)[] CombiningRanges = Ranges(UnicodeTables.Combining);
    private static readonly (int Start, int End)[] FormatRanges = Ranges(UnicodeTables.Format);
    private const string Joiners = "‌‍";          // liant sans chasse, liant de chasse nulle : visibles dans l'écriture de certaines langues

    /// <summary>Les points de code dans l'ordre où ils se comparent, et non les unités UTF-16.</summary>
    public static readonly IComparer<string> CodePointOrder = Comparer<string>.Create(CompareCodePoints);

    /// <summary>L'ordre des noms d'un même dossier : en minuscules sous Windows, tels quels ailleurs.</summary>
    public static readonly IComparer<string> NameOrder = OperatingSystem.IsWindows() ? Comparer<string>.Create((x, y) => CompareCodePoints(x.ToLowerInvariant(), y.ToLowerInvariant())) : CodePointOrder;

    /// <summary>Le pli complet de la casse d'Unicode : « Straße » devient « strasse », « ﬁ » devient « fi ».</summary>
    public static string CaseFold(string text)
    {
        var folded = new StringBuilder(text.Length);

        foreach (Rune rune in text.EnumerateRunes())
            if (Folds.TryGetValue(rune.Value, out string? mapped))
                folded.Append(mapped);
            else
                Append(folded, rune);

        return folded.ToString();
    }

    /// <summary>Le texte dans cette forme Unicode. U+FFFE, qui n'est pas un caractère et que .NET refuse, reste tel quel : un nom de fichier ou une recherche peut le contenir.</summary>
    public static string ToForm(string text, NormalizationForm form) => text.Contains('\ufffe') ? string.Join('\ufffe', text.Split('\ufffe').Select(x => x.Normalize(form))) : text.Normalize(form);

    /// <summary>Texte pour classer : sans accents ni casse, les ligatures Œ et Æ lues O et A.</summary>
    public static string Fold(string? text) => CaseFold(WithoutMarks(Ligatures(text ?? string.Empty)));

    /// <summary>Le texte décomposé, sans ses accents (tout point de code de classe de combinaison non nulle).</summary>
    public static string WithoutMarks(string text)
    {
        var kept = new StringBuilder(text.Length);

        foreach (Rune rune in ToForm(text, NormalizationForm.FormD).EnumerateRunes())
            if (rune.IsAscii || !IsCombining(rune))
                Append(kept, rune);

        return kept.ToString();
    }

    /// <summary>Ajoute un point de code sans créer de texte intermédiaire : la recherche plie tous les titres à chaque requête.</summary>
    private static void Append(StringBuilder builder, Rune rune)
    {
        if (rune.IsBmp)
            builder.Append((char)rune.Value);
        else
            builder.Append(rune.ToString());
    }

    /// <summary>La lettre sous laquelle un titre se range : « É » donne « E », un chiffre ou autre chose « # ».</summary>
    public static string Initial(string? text)
    {
        foreach (Rune rune in ToForm(Ligatures(text ?? string.Empty), NormalizationForm.FormD).EnumerateRunes())
        {
            if (IsCombining(rune) || !IsAlphanumeric(rune))
                continue;

            string upper = Uppers.TryGetValue(rune.Value, out string? many) ? many : rune.Value == 'ı' ? "I" : Rune.ToUpperInvariant(rune).ToString();          // .NET laisse « ı » tel quel hors du turc

            return "ABCDEFGHIJKLMNOPQRSTUVWXYZ".Contains(upper, StringComparison.Ordinal) ? upper : "#";
        }

        return "#";
    }

    /// <summary>Titre pour classer : sans accents ni casse, les nombres comptés comme tels (« Rocky 2 » avant « Rocky 10 ») et sans caractère invisible.</summary>
    public static string SortKey(string title)
    {
        StringBuilder key = new(), number = new();

        foreach (Rune rune in Fold(title).EnumerateRunes().Where(x => !IsInvisible(x)))
        {
            if (Rune.GetUnicodeCategory(rune) == UnicodeCategory.DecimalDigitNumber)        // le \d de Python : tous les chiffres décimaux, même hors du plan de base, que le \d de .NET ne voit pas
            {
                number.Append(rune.ToString());
                continue;
            }

            key.Append(ZeroFilled(number)).Append(rune.ToString());
        }

        return key.Append(ZeroFilled(number)).ToString();
    }

    /// <summary>Le nombre en cours, sur six chiffres au moins, puis vidé ; rien s'il n'y en a pas.</summary>
    private static string ZeroFilled(StringBuilder number)
    {
        string digits = number.Length == 0 ? string.Empty : ZeroFill(number.ToString(), 6);
        number.Clear();
        return digits;
    }

    /// <summary>Le texte sans ses caractères invisibles de mise en forme, hors les deux liants, ni ses espaces aux bords.</summary>
    public static string Clean(string? text) => Strip(string.Concat((text ?? string.Empty).EnumerateRunes().Where(x => !IsInvisible(x) || Joiners.Contains(x.ToString(), StringComparison.Ordinal)).Select(x => x.ToString())));

    /// <summary>Les espaces des bords retirées (tout ce qu'Unicode tient pour un blanc).</summary>
    public static string Strip(string text) => text.Trim(WhiteSpace);

    /// <summary>Les mots d'un texte : ce qui reste entre les blancs, les blancs répétés ou des bords ne comptant pas.</summary>
    public static string[] Words(string text) => text.Split(WhiteSpace, StringSplitOptions.RemoveEmptyEntries);

    /// <summary>Le texte réduit à ses mots, en minuscules : seuls lettres, chiffres et « _ » comptent.</summary>
    public static string Normalize(string? text)
    {
        StringBuilder words = new();

        foreach (Rune rune in (text ?? string.Empty).ToLowerInvariant().EnumerateRunes())
            words.Append(IsAlphanumeric(rune) || rune.Value == '_' ? rune.ToString() : " ");

        return string.Join(' ', Words(words.ToString()));
    }

    /// <summary>Le nombre de points de code.</summary>
    public static int Length(string text) => text.EnumerateRunes().Count();

    /// <summary>Un nombre écrit sur `width` chiffres au moins, des zéros devant.</summary>
    public static string ZeroFill(string digits, int width) => new string('0', Math.Max(0, width - Length(digits))) + digits;

    public static bool IsInvisible(Rune rune) => Within(FormatRanges, rune.Value);

    public static bool IsCombining(Rune rune) => Within(CombiningRanges, rune.Value);

    /// <summary>Une lettre ou un chiffre au sens large (fractions, chiffres romains compris).</summary>
    public static bool IsAlphanumeric(Rune rune) => Rune.GetUnicodeCategory(rune) is UnicodeCategory.UppercaseLetter or UnicodeCategory.LowercaseLetter or UnicodeCategory.TitlecaseLetter or UnicodeCategory.ModifierLetter or UnicodeCategory.OtherLetter or UnicodeCategory.DecimalDigitNumber or UnicodeCategory.LetterNumber or UnicodeCategory.OtherNumber;

    /// <summary>Que des chiffres décimaux, au moins un.</summary>
    public static bool IsDecimal(string text) => text.Length > 0 && text.EnumerateRunes().All(x => Rune.GetUnicodeCategory(x) == UnicodeCategory.DecimalDigitNumber);

    /// <summary>La valeur d'un nombre écrit en chiffres décimaux, de n'importe quelle écriture.</summary>
    public static long DecimalValue(string digits) => digits.EnumerateRunes().Aggregate(0L, (total, x) => checked(total * 10 + (long)CharUnicodeInfo.GetDecimalDigitValue(x.ToString(), 0)));

    public static int CompareCodePoints(string? left, string? right)
    {
        if (ReferenceEquals(left, right))
            return 0;

        if (left is null || right is null)
            return left is null ? -1 : 1;

        StringRuneEnumerator x = left.EnumerateRunes();
        StringRuneEnumerator y = right.EnumerateRunes();

        while (true)
        {
            bool more = x.MoveNext();
            bool other = y.MoveNext();

            if (!more || !other)
                return more == other ? 0 : more ? 1 : -1;

            if (x.Current.Value != y.Current.Value)
                return x.Current.Value.CompareTo(y.Current.Value);
        }
    }

    private static readonly char[] WhiteSpace = [.. Enumerable.Range(0, 0x3001).Select(x => (char)x).Where(x => char.IsWhiteSpace(x) || x is >= '\u001c' and <= '\u001f')];

    private static string Ligatures(string text) => text.Replace('Œ', 'O').Replace('œ', 'o').Replace('Æ', 'A').Replace('æ', 'a');

    private static bool Within((int Start, int End)[] ranges, int value)
    {
        int low = 0;
        int high = ranges.Length - 1;

        while (low <= high)
        {
            int middle = (low + high) / 2;

            if (value < ranges[middle].Start)
                high = middle - 1;
            else if (value > ranges[middle].End)
                low = middle + 1;
            else
                return true;
        }

        return false;
    }

    private static Dictionary<int, string> Table(string data) => data.Split(' ').Select(x => x.Split('=')).ToDictionary(x => int.Parse(x[0], NumberStyles.HexNumber), x => string.Concat(x[1].Split(',').Select(y => char.ConvertFromUtf32(int.Parse(y, NumberStyles.HexNumber)))));

    private static (int, int)[] Ranges(string data) => [.. data.Split(' ').Select(x => x.Split('-')).Select(x => (int.Parse(x[0], NumberStyles.HexNumber), int.Parse(x[^1], NumberStyles.HexNumber)))];
}
