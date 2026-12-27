using System.Globalization;
using System.Numerics;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace MediaHub.Scan;

/// <summary>Les valeurs JSON d'une fiche lues comme le scan les lit : ce qui compte pour vide, un nombre entier ou décimal, un texte, une somme, un arrondi.</summary>
public static class Values
{
    /// <summary>Faux pour l'absence, null, faux, zéro, un texte vide, une liste ou un dictionnaire vides.</summary>
    public static bool Truthy(JsonNode? node) => node switch
    {
        null => false,
        JsonObject map => map.Count > 0,
        JsonArray list => list.Count > 0,
        JsonValue value => value.GetValueKind() switch
        {
            JsonValueKind.String => value.GetValue<string>().Length > 0,
            JsonValueKind.True => true,
            JsonValueKind.Number => Number(value) != 0,
            _ => false
        },
        _ => false
    };

    /// <summary>La valeur si elle n'est pas vide (voir Truthy), sinon null : de quoi écrire « a or b ».</summary>
    public static JsonNode? OrNull(JsonNode? node) => Truthy(node) ? node : null;

    /// <summary>Le texte d'une valeur : un texte tel quel, un nombre écrit comme la base l'écrit, faux et vrai en « False » et « True », null en « None ».</summary>
    public static string Show(JsonNode? node) => node switch
    {
        null => "None",
        JsonValue value when value.GetValueKind() == JsonValueKind.String => value.GetValue<string>(),
        JsonValue value when value.GetValueKind() == JsonValueKind.True => "True",
        JsonValue value when value.GetValueKind() == JsonValueKind.False => "False",
        _ => StoredJson.Dump(node)
    };

    /// <summary>Le texte d'une valeur non vide, sinon "".</summary>
    public static string Text(JsonNode? node) => Truthy(node) ? Show(node) : string.Empty;

    public static bool IsReal(JsonNode? node) => node is JsonValue value && value.GetValueKind() == JsonValueKind.Number && !IsInteger(value);

    public static bool IsInteger(JsonNode? node)
    {
        if (node is not JsonValue value || value.GetValueKind() is not (JsonValueKind.Number or JsonValueKind.True or JsonValueKind.False))
            return false;

        if (value.GetValueKind() != JsonValueKind.Number)
            return true;

        if (value.TryGetValue(out JsonElement element))
            return element.GetRawText().IndexOfAny(['.', 'e', 'E']) < 0;

        return value.TryGetValue(out long _) || value.TryGetValue(out int _);
    }

    /// <summary>La valeur numérique (vrai vaut 1) ; null pour ce qui n'est pas un nombre.</summary>
    public static double? Number(JsonNode? node) => node is JsonValue value ? value.GetValueKind() switch
    {
        JsonValueKind.Number => double.Parse(value.ToJsonString(), NumberStyles.Float, CultureInfo.InvariantCulture),
        JsonValueKind.True => 1,
        JsonValueKind.False => 0,
        _ => null
    } : null;

    /// <summary>Deux valeurs égales comme deux valeurs JSON lues : les nombres par leur valeur (1 et 1.0, vrai et 1), le reste par leur JSON.</summary>
    public static bool Same(JsonNode? left, JsonNode? right)
    {
        if (Number(left) is double x && Number(right) is double y)
            return x == y;

        return JsonNode.DeepEquals(left, right);
    }

    /// <summary>L'ordre de deux valeurs : les nombres par leur valeur, les textes point de code par point de code.</summary>
    public static int Compare(JsonNode? left, JsonNode? right)
    {
        if (Number(left) is double x && Number(right) is double y)
            return x.CompareTo(y);

        return ScanText.CompareCodePoints(Show(left), Show(right));
    }

    /// <summary>La somme de nombres : un entier tant qu'il n'y a que des entiers, sinon un décimal additionné avec compensation (Neumaier), au bit près.</summary>
    public static JsonValue Sum(IEnumerable<JsonNode?> numbers)
    {
        BigInteger whole = 0;
        double total = 0;
        double compensation = 0;
        bool real = false;

        foreach (JsonNode? number in numbers)
        {
            if (!real && IsInteger(number))
            {
                whole += Integer(number);
                continue;
            }

            double x = IsInteger(number) ? (double)Integer(number) : Number(number) ?? 0;

            if (!real)
            {
                real = true;
                total = (double)whole + x;
                continue;
            }

            double t = total + x;

            if (Math.Abs(total) >= Math.Abs(x))
                compensation += total - t + x;
            else
                compensation += x - t + total;

            total = t;
        }

        if (!real)
            return JsonValue.Create((long)whole);

        if (compensation != 0 && double.IsFinite(compensation))
            total += compensation;

        return StoredJson.Real(total);
    }

    /// <summary>Un décimal arrondi à `digits` chiffres après la virgule, au plus proche d'après sa valeur exacte, à égalité vers le chiffre pair.</summary>
    public static double Round(double value, int digits)
    {
        if (!double.IsFinite(value) || value == 0)
            return value;

        long bits = BitConverter.DoubleToInt64Bits(value);
        bool negative = bits < 0;
        int exponent = (int)((bits >> 52) & 0x7FF);
        long mantissa = bits & 0xFFFFFFFFFFFFFL;

        if (exponent == 0)
            exponent = 1;
        else
            mantissa |= 1L << 52;

        exponent -= 1075;

        BigInteger scaled = new BigInteger(mantissa) * BigInteger.Pow(10, digits);
        BigInteger rounded;

        if (exponent >= 0)
        {
            rounded = scaled << exponent;
        }
        else
        {
            BigInteger divisor = BigInteger.One << -exponent;
            var quotient = BigInteger.DivRem(scaled, divisor, out BigInteger remainder);
            int half = (remainder * 2).CompareTo(divisor);

            rounded = half > 0 || (half == 0 && !quotient.IsEven) ? quotient + 1 : quotient;
        }

        double result = double.Parse($"{rounded}e-{digits}", NumberStyles.Float, CultureInfo.InvariantCulture);

        return negative ? -result : result;
    }

    private static BigInteger Integer(JsonNode? node)
    {
        if (node is JsonValue value && value.TryGetValue(out JsonElement element) && element.ValueKind == JsonValueKind.Number)
            return BigInteger.Parse(element.GetRawText(), CultureInfo.InvariantCulture);

        return new BigInteger(Number(node) ?? 0);
    }
}
