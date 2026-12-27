using System.Net.Http.Headers;
using System.Text.RegularExpressions;
using MediaHub.Http;

namespace MediaHub.Accounts;

/// <summary>Le compte de la requête et ce qu'il peut voir ; 401 pour qui n'est pas connecté.</summary>
public partial class Caller
{
    /// <summary>Les routes de fichiers, où un jeton de média (`?token=`) vaut une session : balises img et video, Cast, VLC.</summary>
    private static readonly string[] FileRoutes = ["/media/", "/img/", "/book/", "/api/subs/"];

    private readonly AccountStore _accounts;
    private readonly HubConfig _config;
    private Dictionary<string, LibraryRights>? _granted;

    protected Caller(HttpContext context)
    {
        IServiceProvider services = context.RequestServices;
        _accounts = services.GetRequiredService<AccountStore>();
        _config = services.GetRequiredService<HubConfig>();
        SessionTokens tokens = services.GetRequiredService<SessionTokens>();
        Origin = ClientOrigin.Classify(ClientOrigin.Peer(context), ClientOrigin.Forwarded(context, "X-Forwarded-For"));

        if (!_accounts.Any())
        {
            (Id, Name, IsAdmin, RemoteDownload) = (Account.FirstId, _config.Admin, true, true);            // serveur ouvert : le profil unique que le premier compte reprendra
            (CanUpload, CanRequest, CanDiscord) = (false, true, true);           // sans compte, personne n'envoie : un envoi anonyme serait une porte ouverte sur le disque

            return;
        }

        if (Presented(context.Request) is string token && tokens.Verify(token, _accounts.Find) is Account account)
        {
            Session = token;
            (Id, Name, IsAdmin, RemoteDownload) = (account.Id, account.Name, account.IsAdmin, account.IsAdmin || account.RemoteDownload);
            (CanUpload, CanRequest, CanDiscord) = (account.IsAdmin || account.CanUpload, account.IsAdmin || account.CanRequest, account.IsAdmin || account.CanDiscord);

            return;
        }

        string path = context.Request.Path.Value ?? string.Empty;

        if (FileRoutes.Any(x => path.StartsWith(x, StringComparison.Ordinal)) && new QueryValues(context.Request.Query)["token"] is string given && (tokens.VerifyMedia(given, _accounts.Find) ?? Vlc(context, tokens, path, given)) is Account found)
        {
            (Id, Name, IsAdmin, RemoteDownload) = (found.Id, found.Name, found.IsAdmin, found.IsAdmin || found.RemoteDownload);
            (CanUpload, CanRequest, CanDiscord) = (found.IsAdmin || found.CanUpload, found.IsAdmin || found.CanRequest, found.IsAdmin || found.CanDiscord);

            return;
        }

        throw new HttpError(401, "connexion requise");
    }

    public string Id { get; }
    public string Name { get; }
    public bool IsAdmin { get; }

    /// <summary>Le compte peut télécharger hors de la maison (un administrateur toujours).</summary>
    public bool RemoteDownload { get; }

    /// <summary>Les droits globaux du compte : envoyer dans la boîte de réception, demander, piloter le bot Discord (un administrateur les a toujours).</summary>
    public bool CanUpload { get; }
    public bool CanRequest { get; }
    public bool CanDiscord { get; }

    /// <summary>`local`, `tailscale` ou `internet` : d'où vient la requête.</summary>
    public string Origin { get; }

    /// <summary>Le jeton de session reconnu ; null pour un jeton de média ou un serveur ouvert.</summary>
    public string? Session { get; }

    /// <summary>Les bibliothèques visibles, ou null pour un administrateur : tout, y compris ce qu'une bibliothèque retirée a laissé dans la base.</summary>
    public HashSet<string>? Visible => IsAdmin ? null : [.. _config.Libraries.Select(x => x.Id).Where(CanView)];

    /// <summary>Les bibliothèques visibles, dans l'ordre de la configuration.</summary>
    public IReadOnlyList<MediaLibrary> VisibleLibraries => [.. _config.Libraries.Where(x => CanView(x.Id))];

    public bool CanView(string library) => RightsOn(library).View;
    public bool CanPlay(string library) => RightsOn(library).Play;

    /// <summary>Télécharger demande aussi « Télécharger à distance » quand la requête ne vient pas de la maison ; lire n'en dépend jamais.</summary>
    public bool CanDownload(string library) => RightsOn(library).Download && (RemoteDownload || Origin == ClientOrigin.Local);

    public void RequireView(string library)
    {
        if (!CanView(library))
            throw new HttpError(403, "accès à cette bibliothèque non autorisé");
    }

    public void RequirePlay(string library)
    {
        if (!CanPlay(library))
            throw new HttpError(403, "lecture non autorisée");
    }

    public void RequireDownload(string library)
    {
        if (!CanDownload(library))
            throw new HttpError(403, RightsOn(library).Download ? "téléchargement non autorisé à distance" : "téléchargement non autorisé");
    }

    public static Caller Of(HttpContext context) => new(context);
    public static ValueTask<Caller?> BindAsync(HttpContext context) => ValueTask.FromResult<Caller?>(new Caller(context));

    private LibraryRights RightsOn(string library) => IsAdmin ? LibraryRights.All : (_granted ??= _accounts.Granted(Id)).GetValueOrDefault(library, LibraryRights.All);

    /// <summary>Le compte d'un jeton VLC : seulement sur /media/&lt;son entrée&gt;/file, en GET ou HEAD, et sans `download` dans l'adresse, même vide.</summary>
    private Account? Vlc(HttpContext context, SessionTokens tokens, string path, string token)
    {
        Match found = VlcRoute().Match(path);

        if (!found.Success || !(HttpMethods.IsGet(context.Request.Method) || HttpMethods.IsHead(context.Request.Method)) || context.Request.Query.ContainsKey("download"))
            return null;

        return tokens.VerifyVlc(token, found.Groups[1].Value, _accounts.Find);
    }

    /// <summary>Le jeton de l'en-tête Authorization ; jamais un cookie, qu'un navigateur enverrait aussi pour le compte d'une autre page.</summary>
    private static string? Presented(HttpRequest request) => AuthenticationHeaderValue.TryParse(request.Headers.Authorization, out AuthenticationHeaderValue? header) && header.Scheme.Equals("Bearer", StringComparison.OrdinalIgnoreCase) ? header.Parameter : null;

    [GeneratedRegex(@"\A/media/(\w+)/file\z")]
    private static partial Regex VlcRoute();
}

/// <summary>Un appelant administrateur ; 403 sinon.</summary>
public sealed class AdminCaller : Caller
{
    private AdminCaller(HttpContext context) : base(context)
    {
        if (!IsAdmin)
            throw new HttpError(403, "réservé à l'administrateur");
    }

    public static new ValueTask<AdminCaller?> BindAsync(HttpContext context) => ValueTask.FromResult<AdminCaller?>(new AdminCaller(context));
}
