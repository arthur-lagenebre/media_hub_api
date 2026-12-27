using System.Text.Json.Nodes;
using MediaHub.Contract;
using MediaHub.Http;

namespace MediaHub.Accounts;

/// <summary>Se connecter ; se déconnecter, c'est oublier ses jetons.</summary>
public static class SessionEndpoints
{
    private const int CredentialLimit = 4096;

    public static void MapSession(this IEndpointRouteBuilder routes)
    {
        routes.MapPost("/api/token", TokenAsync)
              .Describe("Échanger un nom et un mot de passe contre les deux jetons")
              .Takes<Credentials>()
              .Gives<TokenAnswer>()
              .Refuses(401, 429);
    }

    /// <summary>Un nom et un mot de passe contre le jeton de session et le jeton de média.</summary>
    private static async Task<IResult> TokenAsync(HttpContext context, AccountStore accounts, SessionTokens tokens, LoginThrottle throttle)
    {
        byte[] raw = await RequestBody.ReadBytesAsync(context, CredentialLimit) ?? throw new HttpError(413, "corps trop gros");

        if (!accounts.Any())
            return Reply.Json(new TokenAnswer("", "", null));

        JsonObject body = RequestBody.Parse(raw) ?? [];
        bool malformed = RequestBody.AsText(body["password"]) is null || (body["user"] is JsonNode user && RequestBody.AsText(user) is null);
        Account account = await AttemptAsync(context, accounts, throttle, RequestBody.AsText(body["user"]), RequestBody.AsText(body["password"]), malformed);

        return Reply.Json(new TokenAnswer(tokens.Session(account), tokens.Media(account), AccountView.Of(account)));
    }

    /// <summary>Un essai de connexion, ralenti après chaque échec depuis la même adresse.</summary>
    private static async Task<Account> AttemptAsync(HttpContext context, AccountStore accounts, LoginThrottle throttle, string? name, string? password, bool malformed)
    {
        string address = ClientOrigin.ThrottleKey(context);
        await Task.Delay(throttle.Delay(address), context.RequestAborted);

        try
        {
            Account account = malformed ? throw new HttpError(401, "mot de passe incorrect") : await accounts.AuthenticateAsync(name, password);
            throttle.Passed(address);

            return account;
        }
        catch (HttpError)
        {
            throttle.Failed(address);

            throw;
        }
    }
}
