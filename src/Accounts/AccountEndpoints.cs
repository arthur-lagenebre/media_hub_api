using MediaHub.Contract;
using MediaHub.Http;

namespace MediaHub.Accounts;

/// <summary>La gestion des comptes par l'administrateur, et ce que chacun change au sien.</summary>
public static class AccountEndpoints
{
    public static void MapAccounts(this IEndpointRouteBuilder routes)
    {
        routes.MapMethods("/api/users", ["GET", "HEAD"], (AdminCaller _, AccountStore accounts) => Reply.Json(new AccountList(accounts.All().Select(accounts.Listing))))
              .Describe("Les comptes et leurs droits")
              .Gives<AccountList>();

        routes.MapPost("/api/users", (AdminCaller _, RequestBody body, AccountStore accounts) =>
        {
            accounts.RequireAny();

            return Reply.Json(accounts.Listing(accounts.Create(body.Text("name"), body.Text("password"), body.Has("role") ? body["role"] : "user")), 201);
        })
              .Describe("Créer un compte")
              .Takes<NewAccount>()
              .Gives<AccountListing>(201)
              .Refuses(400, 409);

        RouteGroupBuilder user = routes.MapGroup(@"/api/user/{id:regex(^\w+$)}");

        user.MapPost("/rights", (AdminCaller _, string id, RequestBody body, AccountStore accounts) =>
        {
            accounts.RequireAny();

            return Reply.Json(accounts.Listing(accounts.SetRights(id, body["rights"])));
        })
            .Describe("Régler les droits d'un compte sur les bibliothèques", "Seules les bibliothèques citées changent. Retirer `view` retire aussi `play` et `download`.")
            .Takes<RightsChange>()
            .Gives<AccountListing>()
            .Refuses(400, 404);

        user.MapPost("/{flag:regex(^(upload|request|remote_download|discord)$)}", (AdminCaller _, string id, string flag, RequestBody body, AccountStore accounts) =>
        {
            accounts.RequireAny();

            return Reply.Json(accounts.Listing(accounts.SetFlag(id, flag, body[flag])));
        })
            .Describe("Donner ou retirer un droit global", "`upload` : envoyer dans la boîte de réception ; `request` : demander ; `remote_download` : télécharger hors de la maison ; `discord` : piloter le bot.")
            .Takes<FlagChange>()
            .Gives<AccountListing>()
            .Refuses(400, 404);

        user.MapPost("/rename", (AdminCaller _, string id, RequestBody body, AccountStore accounts) =>
        {
            accounts.RequireAny();

            return Reply.Json(accounts.Listing(accounts.Rename(id, body.Text("name"))));
        })
            .Describe("Renommer un compte")
            .Takes<NameChange>()
            .Gives<AccountListing>()
            .Refuses(400, 404, 409);

        user.MapPost("/password", ResetPasswordAsync)
            .Describe("Donner un nouveau mot de passe à un compte", "Ferme les sessions du compte. Pour le sien, `current` est obligatoire et la réponse porte le nouveau jeton.")
            .Takes<PasswordReset>()
            .Gives<PasswordResetAnswer>()
            .Refuses(400, 404);

        user.MapPost("/delete", (AdminCaller _, string id, RequestBody _, AccountStore accounts) =>
        {
            accounts.RequireAny();
            accounts.Delete(id);

            return Reply.Ok();
        })
            .Describe("Supprimer un compte", "Avec sa progression, ses playlists et ses avis ; ses fichiers envoyés restent.")
            .Gives<OkAnswer>()
            .Refuses(400, 404);
    }

    public static void MapProfile(this IEndpointRouteBuilder routes)
    {
        RouteGroupBuilder me = routes.MapGroup("/api/me");

        me.MapPost("/password", async (Caller caller, RequestBody body, AccountStore accounts, PasswordVerifier passwords, SessionTokens tokens) =>
        {
            await RequireCurrentAsync(caller, body, accounts, passwords);

            return Renewed(tokens, accounts.SetPassword(caller.Id, body.Text("new")));
        })
          .Describe("Changer son mot de passe", "Ferme les autres sessions du compte.")
          .Takes<PasswordChange>()
          .Gives<RenewedSession>()
          .Refuses(400);

        me.MapPost("/signout-others", async (Caller caller, RequestBody body, AccountStore accounts, PasswordVerifier passwords, SessionTokens tokens) =>
        {
            await RequireCurrentAsync(caller, body, accounts, passwords);

            return Renewed(tokens, accounts.RevokeSessions(caller.Id));
        })
          .Describe("Déconnecter ses autres appareils")
          .Takes<PasswordProof>()
          .Gives<RenewedSession>()
          .Refuses(400);

        me.MapPost("/name", async (Caller caller, RequestBody body, AccountStore accounts, PasswordVerifier passwords) =>
        {
            await RequireCurrentAsync(caller, body, accounts, passwords);

            return Reply.Json(AccountView.Of(accounts.Rename(caller.Id, body.Text("name"))));
        })
          .Describe("Changer son nom")
          .Takes<OwnNameChange>()
          .Gives<AccountView>()
          .Refuses(400, 409);

        me.MapMethods("/settings", ["GET", "HEAD"], (Caller caller, PreferenceStore preferences) => Reply.Json(new SettingsAnswer(preferences.Load(caller.Id))))
          .Describe("Ses réglages d'affichage et de lecture")
          .Gives<SettingsAnswer>();

        me.MapPost("/settings", (Caller caller, RequestBody body, PreferenceStore preferences) => Reply.Json(new SettingsAnswer(preferences.Save(caller.Id, body.Fields))))
          .Describe("Changer ses réglages")
          .Takes<SettingsChange>()
          .Gives<SettingsAnswer>()
          .Refuses(400);
    }

    /// <summary>L'administrateur change le mot de passe d'un autre sans connaître l'ancien, mais redonne l'actuel pour le sien : un jeton volé ne suffit pas à prendre le compte.</summary>
    private static async Task<IResult> ResetPasswordAsync(AdminCaller caller, string id, RequestBody body, AccountStore accounts, PasswordVerifier passwords, SessionTokens tokens)
    {
        accounts.RequireAny();

        if (id == caller.Id)
            await RequireCurrentAsync(caller, body, accounts, passwords);

        Account account = accounts.SetPassword(id, body.Text("password"));

        return id == caller.Id ? Renewed(tokens, account) : Reply.Ok();
    }

    private static async Task RequireCurrentAsync(Caller caller, RequestBody body, AccountStore accounts, PasswordVerifier passwords)
    {
        accounts.RequireAny();
        await Task.Delay(400);

        if (!await passwords.MatchesAsync(body.Text("current"), accounts.Find(caller.Id)))
            throw new HttpError(400, "mot de passe actuel incorrect");
    }

    /// <summary>L'ancien jeton ne vaut plus : le nouveau part dans la réponse, pour que cet appareil reste connecté.</summary>
    private static IResult Renewed(SessionTokens tokens, Account account) => Reply.Json(new RenewedSession(true, tokens.Session(account)));
}
