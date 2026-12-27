using System.Text.Json;
using System.Text.Json.Nodes;
using MediaHub.Data;

namespace MediaHub.Tests;

/// <summary>Lire le JSON gardé en base sans jamais lever d'exception : un champ absent, abîmé ou d'un autre type vaut « rien ».</summary>
public sealed class JsonReadTests
{
    private const string Mixed = """{"text": "a", "number": 5, "true": true, "null": null, "list": [1, "b"], "object": {"x": 1}}""";

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData(" ")]
    [InlineData("{")]
    [InlineData("{'a': 1}")]
    [InlineData("[1,]")]
    [InlineData("{} {}")]
    [InlineData("NaN")]
    public void AnUnreadableTextIsNothing(string? text) => Assert.Equal(JsonValueKind.Undefined, JsonRead.Parse(text).ValueKind);

    [Theory]
    [InlineData("{}", JsonValueKind.Object)]
    [InlineData(" [1] ", JsonValueKind.Array)]
    [InlineData("null", JsonValueKind.Null)]
    [InlineData("\"é\"", JsonValueKind.String)]
    public void AReadableTextIsItsValue(string text, JsonValueKind expected) => Assert.Equal(expected, JsonRead.Parse(text).ValueKind);

    [Fact]
    public void ANodeIsReadLikeAText()
    {
        Assert.Equal(JsonValueKind.Undefined, JsonRead.Of(null).ValueKind);
        Assert.Equal("é", JsonRead.Of(new JsonObject { ["a"] = "é" }).Text("a"));
        Assert.Equal(5, JsonRead.Of(JsonNode.Parse("[5]")).Items().Single().Integer());
        Assert.Equal("movie/5", JsonRead.Of("movie/5").Str());
    }

    [Fact]
    public void AFieldOfAnythingElseThanAnObjectIsNothing()
    {
        JsonElement root = JsonRead.Parse(Mixed);

        Assert.Equal(1, root.Get("object").Get("x").Integer());
        Assert.All([root.Get("absent"), root.Get("TEXT"), root.Get("text").Get("x"), root.Get("list").Get("x"), root.Get("null").Get("x"), default(JsonElement).Get("x")], x => Assert.Equal(JsonValueKind.Undefined, x.ValueKind));
        Assert.Equal("b", JsonRead.Parse("""{"a": "a", "a": "b"}""").Text("a"));
    }

    [Theory]
    [InlineData("text", "a", "a")]
    [InlineData("number", null, "5")]
    [InlineData("true", null, "")]
    [InlineData("null", null, "")]
    [InlineData("list", null, "")]
    [InlineData("object", null, "")]
    [InlineData("absent", null, "")]
    public void OnlyATextIsATextAndANumberMayBeWritten(string name, string? text, string loose)
    {
        JsonElement root = JsonRead.Parse(Mixed);

        Assert.Equal((text, text ?? "", loose), (root.Get(name).Str(), root.Text(name), root.Get(name).Loose()));
    }

    [Theory]
    [InlineData("5", 5.0, 5L, "5")]
    [InlineData("-5", -5.0, -5L, "-5")]
    [InlineData("5.0", 5.0, null, "5.0")]
    [InlineData("5e0", 5.0, null, "5e0")]
    [InlineData("0.25", 0.25, null, "0.25")]
    [InlineData("9223372036854775807", 9223372036854775807.0, long.MaxValue, "9223372036854775807")]
    [InlineData("9223372036854775808", 9223372036854775808.0, null, "9223372036854775808")]
    [InlineData("1e999", null, null, "1e999")]
    [InlineData("\"5\"", null, null, "5")]
    [InlineData("true", null, null, "")]
    [InlineData("null", null, null, "")]
    [InlineData("", null, null, "")]
    public void ANumberIsReadAsItIsWritten(string json, double? number, long? integer, string loose)
    {
        JsonElement value = JsonRead.Parse(json);

        Assert.Equal((number, integer, loose), (value.Number(), value.Integer(), value.Loose()));
    }

    [Fact]
    public void OnlyAListHasItemsAndOnlyAnObjectHasFields()
    {
        JsonElement root = JsonRead.Parse(Mixed);

        Assert.Equal(["1", "b"], root.Get("list").Items().Select(x => x.Loose()));
        Assert.Equal(["text", "number", "true", "null", "list", "object"], root.Fields().Select(x => x.Name));
        Assert.All(["text", "number", "null", "object", "absent"], x => Assert.Empty(root.Get(x).Items()));
        Assert.All(["text", "number", "null", "list", "absent"], x => Assert.Empty(root.Get(x).Fields()));
    }

    [Theory]
    [InlineData("true", true)]
    [InlineData("1", true)]
    [InlineData("-0.5", true)]
    [InlineData("1e999", true)]
    [InlineData("\" \"", true)]
    [InlineData("\"0\"", true)]
    [InlineData("\"\\ud800\"", true)]
    [InlineData("[null]", true)]
    [InlineData("{\"a\": null}", true)]
    [InlineData("false", false)]
    [InlineData("0", false)]
    [InlineData("-0.0", false)]
    [InlineData("\"\"", false)]
    [InlineData("[]", false)]
    [InlineData("{}", false)]
    [InlineData("null", false)]
    [InlineData("", false)]
    public void EmptyValuesAreNotSet(string json, bool expected) => Assert.Equal(expected, JsonRead.Parse(json).IsSet());

    [Theory]
    [InlineData(@"a\ud800b", "a\ufffdb")]
    [InlineData(@"\udc00\uDBFF", "\ufffd\ufffd")]
    [InlineData(@"\ud83d\ud83d\ude00", "\ufffd😀")]
    [InlineData(@"\uD83D\uDE00\ud83d", "😀\ufffd")]
    [InlineData(@"\\ud800\ud800", "\\ud800\ufffd")]
    [InlineData(@"\\\ud800", "\\\ufffd")]
    [InlineData(@"é\n\""\u00e9\ud800", "é\n\"é\ufffd")]
    [InlineData(@"\ud7ff\ue000\ud800", "\ud7ff\ue000\ufffd")]
    public void HalfAnEmojiBecomesAReplacementCharacter(string written, string expected)
    {
        JsonElement value = JsonRead.Parse($"\"{written}\"");

        Assert.Equal((expected, expected), (value.Str(), value.Loose()));
    }

    [Fact]
    public void HalfAnEmojiElsewhereHidesNothing()
    {
        JsonElement root = JsonRead.Parse("""{"a": "\ud800", "b": "c", "list": ["\ud800", "d"]}""");

        Assert.Equal(("\ufffd", "c"), (root.Text("a"), root.Text("b")));
        Assert.Equal(["\ufffd", "d"], root.Get("list").Items().Select(x => x.Str()));
    }

    [Fact]
    public void HalfAnEmojiInAFieldNameHidesNothing()
    {
        JsonElement root = JsonRead.Parse("""{"\uD800": 1, "a": "b"}""");

        Assert.Equal(("b", ""), (root.Text("a"), root.Text("title")));
        Assert.Equal(["\ufffd", "a"], root.Fields().Select(x => x.Name));
        Assert.Equal(1, root.Get("\ufffd").Integer());
    }

    /// <summary>Le corps d'une requête : les sagas envoyées par l'éditeur, par exemple.</summary>
    [Fact]
    public void HalfAnEmojiInANodeBecomesAReplacementCharacter()
    {
        JsonNode body = JsonNode.Parse("""{"é\"": "\ud800", "list": [null, 1.50, true, {"x": "\\ud800\ud83d\ude00\udc00"}]}""")!;
        body["mine"] = "é";
        JsonElement root = JsonRead.Of(body);

        Assert.Equal(("\ufffd", "é"), (root.Text("é\""), root.Text("mine")));
        Assert.Equal(["", "1.50", "", ""], root.Get("list").Items().Select(x => x.Loose()));
        Assert.Equal((JsonValueKind.Null, JsonValueKind.True), (root.Get("list")[0].ValueKind, root.Get("list")[2].ValueKind));
        Assert.Equal("\\ud800😀\ufffd", root.Get("list")[3].Text("x"));
        Assert.Equal("\ufffd", JsonRead.Of(body["é\""]).Str());
    }

    [Fact]
    public void ANodeTooDeepIsNothing() => Assert.Equal(JsonValueKind.Undefined, JsonRead.Of(Enumerable.Range(0, 80).Aggregate(new JsonArray(), (x, _) => new JsonArray(x))).ValueKind);
}
