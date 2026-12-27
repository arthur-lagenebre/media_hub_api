using System.Globalization;
using System.Numerics;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using MediaHub.Scan;

namespace MediaHub.Data;

/// <summary>Le texte et les nombres tels que le contrat les compte : un caractère est un point de code (un emoji compte pour un), un nombre envoyé en texte se lit comme le hub l'a toujours lu.</summary>
public static partial class Lenient
{
    private const double FirstWithoutDecimals = 1L << 52;          // à partir d'ici, un double n'a plus de partie décimale

    /// <summary>Les `limit` premiers caractères.</summary>
    public static string Cut(string text, int limit)
    {
        if (text.Length <= limit)
            return text;

        var builder = new StringBuilder();
        int count = 0;

        foreach (Rune rune in text.EnumerateRunes())
        {
            if (count++ == limit)
                break;

            builder.Append(rune.ToString());
        }

        return builder.ToString();
    }

    /// <summary>Sans les blancs des bords, au sens large d'Unicode.</summary>
    public static string Strip(string text) => ScanText.Strip(text);

    /// <summary>Un nombre décimal au sens large : un nombre JSON, un booléen (1 ou 0), ou un texte qui en écrit un (« 12.5 », « 1_000 », « inf », « nan ») ; null pour tout le reste (absent, null, liste, texte illisible).</summary>
    public static double? Float(JsonNode? node)
    {
        if (node is not JsonValue value)
            return null;

        return value.GetValueKind() switch
        {
            JsonValueKind.True => 1,
            JsonValueKind.False => 0,
            JsonValueKind.Number => double.Parse(value.ToJsonString(), NumberStyles.Float, CultureInfo.InvariantCulture),
            JsonValueKind.String => Float(value.GetValue<string>()),
            _ => null
        };
    }

    /// <summary>Un texte qui écrit un nombre décimal, blancs des bords permis ; null sinon.</summary>
    public static double? Float(string text)
    {
        string clean = Strip(text);

        if (SpecialFloat().Match(clean) is { Success: true } special)
        {
            double magnitude = special.Groups[2].Value.StartsWith('n') || special.Groups[2].Value.StartsWith('N') ? double.NaN : double.PositiveInfinity;

            return special.Groups[1].Value == "-" ? -magnitude : magnitude;
        }

        return DecimalFloat().IsMatch(clean) && double.TryParse(clean.Replace("_", string.Empty), NumberStyles.Float, CultureInfo.InvariantCulture, out double number) ? number : null;
    }

    /// <summary>Un entier au sens large : un nombre JSON entier (sans partie décimale), un booléen, ou un texte d'entier (« 12 », « +3 », « 1_0 ») ; null sinon. Les très grands se ramènent aux bornes.</summary>
    public static long? Int(string text)
    {
        string clean = Strip(text).Replace("_", string.Empty);

        return IntegerText().IsMatch(Strip(text)) && BigInteger.TryParse(clean, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out BigInteger number) ? (long)BigInteger.Clamp(number, long.MinValue, long.MaxValue) : null;
    }

    /// <summary>`round(x, digits)` du hub Python : au plus près sur la valeur exacte du nombre (Math.Round multiplie d'abord, et se trompe sur 0.0025), à égalité vers le chiffre pair.</summary>
    public static double Round(double value, int digits)
    {
        if (!double.IsFinite(value) || Math.Abs(value) >= FirstWithoutDecimals)
            return value;

        decimal exact = decimal.Parse(value.ToString("F25", CultureInfo.InvariantCulture), CultureInfo.InvariantCulture);

        return double.Parse(Math.Round(exact, digits, MidpointRounding.ToEven).ToString(CultureInfo.InvariantCulture), CultureInfo.InvariantCulture);          // (double)exact perd parfois le dernier chiffre
    }

    [GeneratedRegex(@"\A([+-]?)(inf|infinity|nan)\z", RegexOptions.IgnoreCase)]
    private static partial Regex SpecialFloat();

    [GeneratedRegex(@"\A[+-]?(?:[0-9](?:_?[0-9])*(?:\.(?:[0-9](?:_?[0-9])*)?)?|\.[0-9](?:_?[0-9])*)(?:[eE][+-]?[0-9](?:_?[0-9])*)?\z")]
    private static partial Regex DecimalFloat();

    [GeneratedRegex(@"\A[+-]?[0-9](?:_?[0-9])*\z")]
    private static partial Regex IntegerText();
}
