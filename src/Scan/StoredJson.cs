using System.Globalization;
using System.Numerics;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace MediaHub.Scan;

/// <summary>Le JSON tel que la base le garde dans ses colonnes de texte : « , » et « : » suivis d'une espace, les caractères hors ASCII écrits tels quels, un nombre décimal toujours avec sa partie décimale (« 60.0 »).</summary>
public static class StoredJson
{
    /// <summary>Un entier, qui s'écrit sans décimale.</summary>
    public static JsonValue Int(long value) => JsonValue.Create(value);

    /// <summary>Un nombre décimal, qui s'écrit toujours avec une décimale ou un exposant.</summary>
    public static JsonValue Real(double value) => JsonValue.Create(value);

    /// <summary>Le texte JSON ; `ascii` échappe tout caractère hors ASCII en \uXXXX, comme json.dumps sans ensure_ascii=False.</summary>
    public static string Dump(JsonNode? node, bool ascii = false)
    {
        var text = new StringBuilder();
        Write(text, node, ascii);

        return text.ToString();
    }

    /// <summary>Un décimal sous sa forme la plus courte qui se relit à l'identique : « 60.0 », « 0.0001 », « 1e-05 », « 1e+16 ».</summary>
    public static string Shown(double value)
    {
        if (double.IsNaN(value))
            return "NaN";

        if (double.IsInfinity(value))
            return value > 0 ? "Infinity" : "-Infinity";

        string sign = double.IsNegative(value) ? "-" : string.Empty;

        if (value == 0)
            return sign + "0.0";

        string shortest = Math.Abs(value).ToString("R", CultureInfo.InvariantCulture);
        string[] parts = shortest.Split('E');
        int exponent = parts.Length > 1 ? int.Parse(parts[1], CultureInfo.InvariantCulture) : 0;
        int dot = parts[0].IndexOf('.');
        string digits = parts[0].Replace(".", string.Empty);
        int point = (dot < 0 ? parts[0].Length : dot) + exponent;
        int leading = digits.Length - digits.TrimStart('0').Length;

        digits = digits.Trim('0');
        point -= leading;

        int power = point - 1;

        if (power is >= -4 and < 16)
        {
            if (point >= digits.Length)
                return sign + digits + new string('0', point - digits.Length) + ".0";

            return point > 0 ? sign + digits[..point] + "." + digits[point..] : sign + "0." + new string('0', -point) + digits;
        }

        string mantissa = digits.Length > 1 ? $"{digits[0]}.{digits[1..]}" : digits;

        return $"{sign}{mantissa}e{(power < 0 ? '-' : '+')}{Math.Abs(power):00}";
    }

    private static void Write(StringBuilder text, JsonNode? node, bool ascii)
    {
        switch (node)
        {
            case null:
                text.Append("null");
                break;
            case JsonObject map:
                text.Append('{');
                bool first = true;

                foreach ((string key, JsonNode? value) in map)
                {
                    text.Append(first ? string.Empty : ", ");
                    Quote(text, key, ascii);
                    text.Append(": ");
                    Write(text, value, ascii);
                    first = false;
                }

                text.Append('}');
                break;
            case JsonArray list:
                text.Append('[');

                for (int i = 0; i < list.Count; i++)
                {
                    text.Append(i > 0 ? ", " : string.Empty);
                    Write(text, list[i], ascii);
                }

                text.Append(']');
                break;
            case JsonValue value:
                WriteValue(text, value, ascii);
                break;
        }
    }

    private static void WriteValue(StringBuilder text, JsonValue value, bool ascii)
    {
        if (value.TryGetValue(out JsonElement element))
        {
            switch (element.ValueKind)
            {
                case JsonValueKind.String:
                    Quote(text, element.GetString()!, ascii);
                    return;
                case JsonValueKind.True or JsonValueKind.False:
                    text.Append(element.ValueKind == JsonValueKind.True ? "true" : "false");
                    return;
                case JsonValueKind.Null:
                    text.Append("null");
                    return;
            }

            string raw = element.GetRawText();

            text.Append(raw.IndexOfAny(['.', 'e', 'E']) < 0 ? BigInteger.Parse(raw, CultureInfo.InvariantCulture).ToString(CultureInfo.InvariantCulture) : Shown(double.Parse(raw, NumberStyles.Float, CultureInfo.InvariantCulture)));
            return;
        }

        if (value.TryGetValue(out string? textValue))
            Quote(text, textValue, ascii);
        else if (value.TryGetValue(out bool flag))
            text.Append(flag ? "true" : "false");
        else if (value.TryGetValue(out double real))
            text.Append(Shown(real));
        else if (value.TryGetValue(out float single))
            text.Append(Shown(single));
        else
            text.Append(value.ToJsonString());
    }

    private static void Quote(StringBuilder text, string value, bool ascii)
    {
        text.Append('"');

        foreach (char c in value)
            text.Append(c switch
            {
                '"' => "\\\"",
                '\\' => "\\\\",
                '\n' => "\\n",
                '\r' => "\\r",
                '\t' => "\\t",
                '\b' => "\\b",
                '\f' => "\\f",
                < ' ' => $"\\u{(int)c:x4}",
                > '\u007f' when ascii => $"\\u{(int)c:x4}",
                _ => c.ToString()
            });

        text.Append('"');
    }
}
