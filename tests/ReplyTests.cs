using System.Text;
using MediaHub.Http;
using Microsoft.AspNetCore.Http;

namespace MediaHub.Tests;

/// <summary>Les réponses de l'API, telles qu'elles partent.</summary>
public sealed class ReplyTests
{
    [Theory]
    [InlineData("GET", """{"first_name":"été <'&\"","none":null}""")]
    [InlineData("HEAD", "")]
    public async Task JsonIsCompactAndNeverKept(string method, string expected)
    {
        HttpResponse sent = await SendAsync(Reply.Json(new Sample("été <'&\"", null), 201), method);

        Assert.Equal((201, "application/json; charset=utf-8", "no-store", 40L), (sent.StatusCode, sent.ContentType, sent.Headers.CacheControl.ToString(), sent.ContentLength));
        Assert.Equal(expected, Encoding.UTF8.GetString(((MemoryStream)sent.Body).ToArray()));
    }

    [Fact]
    public async Task ShortAnswers()
    {
        HttpResponse ok = await SendAsync(Reply.Ok());
        HttpResponse error = await SendAsync(Reply.Error(404, "non"));

        Assert.Equal((200, """{"ok":true}"""), (ok.StatusCode, Encoding.UTF8.GetString(((MemoryStream)ok.Body).ToArray())));
        Assert.Equal((404, """{"error":"non"}"""), (error.StatusCode, Encoding.UTF8.GetString(((MemoryStream)error.Body).ToArray())));
    }

    private static async Task<HttpResponse> SendAsync(IResult result, string method = "GET")
    {
        var context = new DefaultHttpContext();
        context.Request.Method = method;
        context.Response.Body = new MemoryStream();
        await result.ExecuteAsync(context);

        return context.Response;
    }

    private sealed record Sample(string FirstName, string? None);
}
