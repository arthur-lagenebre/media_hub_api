using System.Text.Json.Nodes;
using MediaHub.Scan;

namespace MediaHub.Tests;

/// <summary>Les valeurs JSON lues et écrites comme Python : vide ou non, texte, somme, arrondi, forme gardée en base. Les résultats attendus sont ceux de Python.</summary>
public sealed class ValuesTests
{
    [Theory]
    [InlineData("null", false, "None")]
    [InlineData("false", false, "False")]
    [InlineData("true", true, "True")]
    [InlineData("0", false, "0")]
    [InlineData("0.0", false, "0.0")]
    [InlineData("1", true, "1")]
    [InlineData("0.5", true, "0.5")]
    [InlineData("\"\"", false, "")]
    [InlineData("\"é\"", true, "é")]
    [InlineData("[]", false, "[]")]
    [InlineData("[0]", true, "[0]")]
    [InlineData("{}", false, "{}")]
    [InlineData("{\"a\": null}", true, "{\"a\": null}")]
    public void EmptyValuesAreFalse(string json, bool expected, string shown)
    {
        var node = JsonNode.Parse(json);

        Assert.Equal((expected, shown, expected ? shown : "", expected ? node : null), (Values.Truthy(node), Values.Show(node), Values.Text(node), Values.OrNull(node)));
    }

    [Theory]
    [InlineData("1", true, false, 1.0)]
    [InlineData("-12345678901234567890123", true, false, -12345678901234567890123.0)]
    [InlineData("true", true, false, 1.0)]
    [InlineData("false", true, false, 0.0)]
    [InlineData("1.0", false, true, 1.0)]
    [InlineData("1e3", false, true, 1000.0)]
    [InlineData("1E3", false, true, 1000.0)]
    [InlineData("\"1\"", false, false, null)]
    [InlineData("null", false, false, null)]
    [InlineData("[1]", false, false, null)]
    public void ANumberIsWholeOrNot(string json, bool whole, bool real, double? value)
    {
        var node = JsonNode.Parse(json);

        Assert.Equal((whole, real, value), (Values.IsInteger(node), Values.IsReal(node), Values.Number(node)));
    }

    /// <summary>Un nombre fait par le code compte comme un nombre lu.</summary>
    [Fact]
    public void ANumberMadeHereIsWholeOrNot() => Assert.Equal([true, true, false], [Values.IsInteger(JsonValue.Create(5)), Values.IsInteger(StoredJson.Int(5)), Values.IsInteger(StoredJson.Real(5))]);

    [Theory]
    [InlineData("1", "1.0", true)]
    [InlineData("1", "true", true)]
    [InlineData("0", "false", true)]
    [InlineData("1", "\"1\"", false)]
    [InlineData("1", "2", false)]
    [InlineData("null", "null", true)]
    [InlineData("null", "0", false)]
    [InlineData("\"a\"", "\"a\"", true)]
    [InlineData("[1, {\"a\": 2}]", "[1, {\"a\": 2}]", true)]
    public void NumbersAreEqualByTheirValue(string left, string right, bool expected) => Assert.Equal(expected, Values.Same(JsonNode.Parse(left), JsonNode.Parse(right)));

    [Theory]
    [InlineData("2", "10", -1)]
    [InlineData("2.5", "2", 1)]
    [InlineData("1", "1.0", 0)]
    [InlineData("\"2\"", "\"10\"", 1)]
    [InlineData("\"a\"", "\"a\"", 0)]
    [InlineData("\"\ue000\"", "\"\U0001F600\"", -1)]
    public void ValuesAreOrdered(string left, string right, int expected) => Assert.Equal(expected, Math.Sign(Values.Compare(JsonNode.Parse(left), JsonNode.Parse(right))));

    [Theory]
    [InlineData("[]", "0")]
    [InlineData("[1, 2, 3]", "6")]
    [InlineData("[true, 2]", "3")]
    [InlineData("[1, 0.5]", "1.5")]
    [InlineData("[3, 0.1, 2]", "5.1")]
    [InlineData("[0.1, 0.2, 0.3]", "0.6")]
    [InlineData("[0.1, 0.1, 0.1, 0.1, 0.1, 0.1, 0.1, 0.1, 0.1, 0.1]", "1.0")]
    [InlineData("[1e100, 1.0, -1e100]", "1.0")]
    [InlineData("[1.0, 1e100, 1.0, -1e100]", "2.0")]
    [InlineData("[1e308, 1e308]", "Infinity")]
    public void NumbersAreAddedLikePython(string numbers, string expected) => Assert.Equal(expected, StoredJson.Dump(Values.Sum(JsonNode.Parse(numbers)!.AsArray())));

    [Theory]
    [InlineData(2.675, 2, 2.67)]
    [InlineData(0.125, 2, 0.12)]
    [InlineData(0.375, 2, 0.38)]
    [InlineData(-1.005, 2, -1.0)]
    [InlineData(0.5, 0, 0)]
    [InlineData(1.5, 0, 2)]
    [InlineData(2.5, 0, 2)]
    [InlineData(-2.5, 0, -2)]
    [InlineData(123.456, 1, 123.5)]
    [InlineData(7.35, 1, 7.3)]
    [InlineData(0.25, 1, 0.2)]
    [InlineData(0.35, 1, 0.3)]
    [InlineData(1e22, 2, 1e22)]
    [InlineData(5e-324, 2, 0)]
    [InlineData(0, 2, 0)]
    [InlineData(double.PositiveInfinity, 2, double.PositiveInfinity)]
    [InlineData(double.NaN, 2, double.NaN)]
    public void NumbersAreRoundedLikePython(double value, int digits, double expected) => Assert.Equal(expected, Values.Round(value, digits));

    // ---- la forme gardée en base

    [Theory]
    [InlineData("60.0", "60.0")]
    [InlineData("1e3", "1000.0")]
    [InlineData("1E2", "100.0")]
    [InlineData("-0", "0")]
    [InlineData("-0.0", "-0.0")]
    [InlineData("0.0001", "0.0001")]
    [InlineData("0.00001", "1e-05")]
    [InlineData("0.00012345", "0.00012345")]
    [InlineData("1.5e-7", "1.5e-07")]
    [InlineData("5e-324", "5e-324")]
    [InlineData("1e15", "1000000000000000.0")]
    [InlineData("9999999999999998.0", "9999999999999998.0")]
    [InlineData("1e16", "1e+16")]
    [InlineData("123456789012345680.0", "1.2345678901234568e+17")]
    [InlineData("1.7976931348623157e308", "1.7976931348623157e+308")]
    [InlineData("0.1234567890123456789", "0.12345678901234568")]
    [InlineData("-2.5", "-2.5")]
    [InlineData("12345678901234567890123", "12345678901234567890123")]
    [InlineData("1e400", "Infinity")]
    [InlineData("-1e400", "-Infinity")]
    public void NumbersAreKeptLikePython(string json, string expected) => Assert.Equal(expected, StoredJson.Dump(JsonNode.Parse(json)));

    [Fact]
    public void ValuesMadeHereAreKeptLikePython()
    {
        JsonObject made = new() { ["a"] = StoredJson.Int(60), ["b"] = StoredJson.Real(60), ["c"] = 1.5f, ["d"] = 5, ["e"] = true, ["f"] = false, ["g"] = "é", ["h"] = null, ["i"] = new JsonArray(1, new JsonObject(), new JsonArray()), ["j"] = double.NaN };

        Assert.Equal("""{"a": 60, "b": 60.0, "c": 1.5, "d": 5, "e": true, "f": false, "g": "é", "h": null, "i": [1, {}, []], "j": NaN}""", StoredJson.Dump(made));
        Assert.Equal("""{"a": [true, false, null, "b"], "c": {}}""", StoredJson.Dump(JsonNode.Parse("""{"a":[true,false,null,"b"],"c":{}}""")));
    }

    [Fact]
    public void TextIsEscapedLikePython()
    {
        const string Text = "\"\\/\n\r\t\b\f\u001f <é\U0001F600";

        Assert.Equal("""
            "\"\\/\n\r\t\b\f\u001f <é😀"
            """, StoredJson.Dump(Text));
        Assert.Equal("""
            {"\u00e9": "\"\\/\n\r\t\b\f\u001f <\u00e9\ud83d\ude00"}
            """, StoredJson.Dump(new JsonObject { ["é"] = Text }, true));
    }
}
