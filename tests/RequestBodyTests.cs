using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using MediaHub.Http;
using Microsoft.AspNetCore.Http;

namespace MediaHub.Tests;

/// <summary>Lire le corps JSON d'une requête et les paramètres de son adresse, avec la tolérance du contrat.</summary>
public sealed class RequestBodyTests
{
    [Fact]
    public async Task ReadsTheFieldsOfTheBody()
    {
        RequestBody body = await BodyAsync("""{"name":"Été 🎬","count":3,"none":null}""");

        Assert.Equal("Été 🎬", body.Text("name"));
        Assert.Equal(3, RequestBody.AsInteger(body["count"]));
        Assert.Equal(["name", "count", "none"], body.Fields.Select(x => x.Key));
    }

    [Fact]
    public async Task AFieldSetToNullIsThereButHasNoValue()
    {
        RequestBody body = await BodyAsync("""{"none":null}""");

        Assert.Equal((true, false), (body.Has("none"), body.Has("other")));
        Assert.Null(body["none"]);
        Assert.Null(body["other"]);
    }

    [Theory]
    [InlineData("""{"None":1}""")]
    [InlineData("""{" none":1}""")]
    public async Task FieldNamesAreExact(string text) => Assert.False((await BodyAsync(text)).Has("none"));

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("null")]
    [InlineData("12")]
    [InlineData("\"texte\"")]
    [InlineData("""[{"a":1}]""")]
    [InlineData("du bruit")]
    [InlineData("""{"a":1""")]
    [InlineData("""{"a":1,}""")]
    [InlineData("""{"a":1} x""")]
    [InlineData("{'a':1}")]
    [InlineData("\uFEFF{\"a\":1}")]
    [InlineData("{\"a\":\"x\ty\"}")]
    public async Task WhatIsNotAnObjectCountsAsNoFieldUnlessTheRouteIsStrict(string text)
    {
        Assert.Empty((await BodyAsync(text)).Fields);

        HttpError error = await Assert.ThrowsAsync<HttpError>(async () => await StrictBody.BindAsync(Request(text)));

        Assert.Equal((400, "le corps doit être un objet JSON"), (error.Status, error.Message));
    }

    [Fact]
    public async Task AStrictRouteAcceptsAnObjectEvenEmpty()
    {
        Assert.Empty((await StrictBody.BindAsync(Request("{}")))!.Fields);
        Assert.Equal("Films", (await StrictBody.BindAsync(Request(""" {"label":"Films"} """)))!.Text("label"));
    }

    /// <summary>Un « é » en Latin-1, que les routes strictes refusent comme le hub Python.</summary>
    [Fact]
    public async Task BytesThatAreNotUtf8AreReplacedUnlessTheRouteIsStrict()
    {
        byte[] raw = [.. "{\"m"u8, 0xE9, .. "\":1,\"name\":\"\u00c9t"u8, 0xE9, .. "\"}"u8];
        RequestBody body = (await RequestBody.BindAsync(Request(raw, true)))!;

        Assert.Equal((true, "Ét\ufffd"), (body.Has("m\ufffd"), body.Text("name")));

        HttpError error = await Assert.ThrowsAsync<HttpError>(async () => await StrictBody.BindAsync(Request(raw, true)));

        Assert.Equal((400, "le corps doit être un objet JSON"), (error.Status, error.Message));
    }

    [Fact]
    public async Task HalfAnEmojiIsReplacedInNamesAndValues()
    {
        const string text = """{"\ud800":1,"name":"a\udfac","list":["\ud83c"],"film":"\ud83c\udfac"}""";

        foreach (RequestBody body in new[] { await BodyAsync(text), (await StrictBody.BindAsync(Request(text)))! })
        {
            Assert.Equal((true, "a\ufffd", "🎬"), (body.Has("\ufffd"), body.Text("name"), body.Text("film")));
            Assert.Equal("\ufffd", RequestBody.AsText(body["list"]![0]));
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AcceptsABodyOfExactlyTheLimit(bool announced)
    {
        byte[] raw = Sized(1 << 20);

        Assert.Equal("fin", new RequestBody((await RequestBody.BindAsync(Request(raw, announced)))!.Fields).Text("last"));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task RefusesABodyOneByteOverTheLimit(bool announced)
    {
        byte[] raw = Sized((1 << 20) + 1);

        foreach (Func<Task> bind in new Func<Task>[] { async () => await RequestBody.BindAsync(Request(raw, announced)), async () => await StrictBody.BindAsync(Request(raw, announced)) })
        {
            HttpError error = await Assert.ThrowsAsync<HttpError>(bind);

            Assert.Equal((413, "corps trop gros"), (error.Status, error.Message));
        }
    }

    [Fact]
    public async Task ABodyAnnouncedTooBigIsNotRead()
    {
        HttpContext context = Request(new byte[11], true);

        Assert.Null(await RequestBody.ReadBytesAsync(context, 10));
        Assert.Equal(0, context.Request.Body.Position);
    }

    [Theory]
    [InlineData(0, 0)]
    [InlineData(10, 10)]
    [InlineData(16384, 16384)]
    [InlineData(40000, 50000)]
    public async Task ReadsTheBytesInOrderHoweverTheyArrive(int size, int limit)
    {
        byte[] raw = [.. Enumerable.Range(0, size).Select(x => (byte)(x % 251))];

        Assert.Equal(raw, await RequestBody.ReadBytesAsync(Request(raw, false), limit));

        HttpContext slow = Request(raw, false);
        slow.Request.Body = new SlowStream(raw);

        Assert.Equal(raw, await RequestBody.ReadBytesAsync(slow, limit));
    }

    [Fact]
    public async Task StopsReadingWhenTheClientLeaves()
    {
        HttpContext context = Request("{}");
        context.RequestAborted = new CancellationToken(true);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => RequestBody.ReadBytesAsync(context, 10));
    }

    [Theory]
    [InlineData("\"x\"", "x")]
    [InlineData("\"\"", "")]
    [InlineData("\"\\u00e9\\ud83c\\udfac\"", "é🎬")]
    [InlineData("1", null)]
    [InlineData("true", null)]
    [InlineData("null", null)]
    [InlineData("[\"x\"]", null)]
    [InlineData("{\"x\":\"x\"}", null)]
    public void OnlyATextIsAText(string json, string? expected) => Assert.Equal(expected, RequestBody.AsText(Value(json)));

    [Theory]
    [InlineData("1", 1)]
    [InlineData("-3", -3)]
    [InlineData("-0", 0)]
    [InlineData("2147483647", int.MaxValue)]
    [InlineData("2147483648", null)]
    [InlineData("1.0", null)]
    [InlineData("1e2", null)]
    [InlineData("\"1\"", null)]
    [InlineData("true", null)]
    [InlineData("null", null)]
    [InlineData("[1]", null)]
    public void OnlyAnIntegerWrittenAsSuchIsAnInteger(string json, int? expected) => Assert.Equal(expected, RequestBody.AsInteger(Value(json)));

    [Theory]
    [InlineData("true", true)]
    [InlineData("false", false)]
    [InlineData("1", null)]
    [InlineData("0", null)]
    [InlineData("\"true\"", null)]
    [InlineData("null", null)]
    [InlineData("[true]", null)]
    public void OnlyTrueAndFalseAreBooleans(string json, bool? expected) => Assert.Equal(expected, RequestBody.AsBoolean(Value(json)));

    /// <summary>Le code du hub fabrique aussi ces valeurs lui-même, sans passer par un texte JSON.</summary>
    [Fact]
    public void ReadsTheValuesMadeByTheHubToo()
    {
        Assert.Equal("x", RequestBody.AsText(JsonValue.Create("x")));
        Assert.Equal(7, RequestBody.AsInteger(JsonValue.Create(7)));
        Assert.True(RequestBody.AsBoolean(JsonValue.Create(true)));
    }

    [Theory]
    [InlineData("true", true)]
    [InlineData("1", true)]
    [InlineData("0.5", true)]
    [InlineData("\"0\"", true)]
    [InlineData("[0]", true)]
    [InlineData("{\"x\":null}", true)]
    [InlineData("false", false)]
    [InlineData("0", false)]
    [InlineData("0.0", false)]
    [InlineData("\"\"", false)]
    [InlineData("[]", false)]
    [InlineData("{}", false)]
    [InlineData("null", false)]
    public async Task AFieldIsTrueWhenItHoldsSomething(string json, bool expected)
    {
        RequestBody body = await BodyAsync($$"""{"a":{{json}}}""");

        Assert.Equal((expected, expected), (body.Truthy("a", true), body.Truthy("a", false)));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AMissingFieldTakesTheFallback(bool fallback) => Assert.Equal(fallback, (await BodyAsync("{}")).Truthy("a", fallback));

    [Fact]
    public void ARepeatedNameKeepsItsLastValueAtEveryDepth()
    {
        JsonObject read = RequestBody.Parse("""{"a":1,"b":[{"c":1,"c":"x"}],"a":null,"d":{"e":1,"e":2}}"""u8)!;

        Assert.Equal("""{"a":null,"b":[{"c":"x"}],"d":{"e":2}}""", read.ToJsonString());
    }

    [Fact]
    public void ConvertedValuesOutliveTheDocument()
    {
        JsonNode? converted;

        using (var document = JsonDocument.Parse("""[1.50,"é",true,false,null,[],{}]"""))
            converted = RequestBody.Convert(document.RootElement);

        Assert.Equal("""[1.50,"\u00E9",true,false,null,[],{}]""", converted!.ToJsonString());
    }

    [Theory]
    [InlineData(63, true)]
    [InlineData(64, false)]
    public async Task ABodyNestedTooDeepCountsAsNoField(int lists, bool read) => Assert.Equal(read, (await BodyAsync($$"""{"a":{{new string('[', lists)}}{{new string(']', lists)}}}""")).Has("a"));

    [Theory]
    [InlineData("", null)]
    [InlineData("?q=", null)]
    [InlineData("?q", null)]
    [InlineData("?q=x", "x")]
    [InlineData("?q=x&q=y", "y")]
    [InlineData("?q=x&q=", "x")]
    [InlineData("?q=&q=", null)]
    [InlineData("?q=%C3%A9+%26", "é &")]
    [InlineData("?q=%20", " ")]
    [InlineData("?other=x", null)]
    public async Task AParameterKeepsItsLastValueThatIsNotEmpty(string address, string? expected)
    {
        QueryValues query = await QueryAsync(address);

        Assert.Equal(expected, query["q"]);
        Assert.Equal(expected ?? "", query.Text("q"));
    }

    [Theory]
    [InlineData("", 40L)]
    [InlineData("?n=", 40L)]
    [InlineData("?n=5", 5L)]
    [InlineData("?n=-3", -3L)]
    [InlineData("?n=%2B5", 5L)]
    [InlineData("?n=%205%20", 5L)]
    [InlineData("?n=5000000000", 5000000000L)]
    [InlineData("?n=5&n=", 5L)]
    [InlineData("?n=5.0", null)]
    [InlineData("?n=abc", null)]
    [InlineData("?n=1_000", 1000L)]
    [InlineData("?n=%C2%A05", 5L)]
    [InlineData("?n=5%00", null)]
    [InlineData("?n=99999999999999999999", long.MaxValue)]
    [InlineData("?n=-99999999999999999999", long.MinValue)]
    public async Task AnIntegerIsReadOrMissingOrWrong(string address, long? expected) => Assert.Equal(expected, (await QueryAsync(address)).Integer("n", 40));

    private static JsonNode? Value(string json) => RequestBody.Parse(Encoding.UTF8.GetBytes($$"""{"a":{{json}}}"""))!["a"];

    private static async Task<RequestBody> BodyAsync(string text) => (await RequestBody.BindAsync(Request(text)))!;

    private static async Task<QueryValues> QueryAsync(string address)
    {
        var context = new DefaultHttpContext();
        context.Request.QueryString = new QueryString(address);

        return (await QueryValues.BindAsync(context))!;
    }

    private static HttpContext Request(string text) => Request(Encoding.UTF8.GetBytes(text), true);

    /// <summary>Une requête dont la taille est annoncée ou non (corps envoyé en morceaux).</summary>
    private static HttpContext Request(byte[] raw, bool announced)
    {
        var context = new DefaultHttpContext();
        context.Request.Body = new MemoryStream(raw);
        context.Request.ContentLength = announced ? raw.Length : null;

        return context;
    }

    /// <summary>Un objet JSON de cette taille exacte, dont le dernier champ est `last`.</summary>
    private static byte[] Sized(int size)
    {
        const string start = "{\"fill\":\"", end = "\",\"last\":\"fin\"}";

        return Encoding.UTF8.GetBytes(start + new string('x', size - start.Length - end.Length) + end);
    }

    /// <summary>Un corps qui arrive par petits morceaux, comme sur un réseau lent.</summary>
    private sealed class SlowStream(byte[] raw) : MemoryStream(raw)
    {
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) => base.ReadAsync(buffer[..Math.Min(buffer.Length, 777)], cancellationToken);
    }
}
