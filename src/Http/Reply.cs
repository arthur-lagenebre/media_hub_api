using System.Text.Encodings.Web;
using System.Text.Json;

namespace MediaHub.Http;

public sealed record OkAnswer(bool Ok);

/// <summary>Un refus : le message, en français.</summary>
public sealed record ErrorView(string Error);

/// <summary>Les réponses de l'API : JSON compact, noms en snake_case, jamais gardées en cache.</summary>
public static class Reply
{
    public static readonly JsonSerializerOptions Options = new(JsonSerializerDefaults.Web) { PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower, Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    public static IResult Json<T>(T value, int status = 200) => new JsonReply(JsonSerializer.SerializeToUtf8Bytes(value, Options), status);

    public static IResult Ok() => Json(new OkAnswer(true));

    public static IResult Error(int status, string message) => Json(new ErrorView(message), status);

    private sealed class JsonReply(byte[] body, int status) : IResult
    {
        public Task ExecuteAsync(HttpContext context)
        {
            HttpResponse response = context.Response;
            response.StatusCode = status;
            response.ContentType = "application/json; charset=utf-8";
            response.ContentLength = body.Length;
            response.Headers.CacheControl = "no-store";

            return HttpMethods.IsHead(context.Request.Method) ? Task.CompletedTask : response.Body.WriteAsync(body, context.RequestAborted).AsTask();
        }
    }
}
