using MediaHub.Data;
using Microsoft.Data.Sqlite;

namespace MediaHub.Accounts;

/// <summary>Une ligne de `users` ; l'identifiant est aussi le profil de la progression et des playlists.</summary>
public sealed record Account(string Id, string Name, string PassHash, string Role, long TokenVersion, long Created, bool CanUpload, bool CanRequest, bool RemoteDownload, bool CanDiscord)
{
    /// <summary>L'identifiant du premier compte, qui reprend le profil du serveur ouvert.</summary>
    public const string FirstId = "default";

    public bool IsAdmin => Role == "admin";

    public static Account Read(SqliteDataReader row) => new(row.Text("id"), row.Text("name"), row.Text("pass_hash"), row.Text("role"), row.Long("token_version"), row.Long("created"), row.Flag("can_upload"), row.Flag("can_request"), row.Flag("remote_download"), row.Flag("can_discord"));
}

/// <summary>Ce que l'API dit d'un compte ; un administrateur a toujours les droits globaux.</summary>
public record AccountView(string Id, string Name, string Role, bool CanUpload, bool CanRequest, bool RemoteDownload, bool CanDiscord)
{
    public static AccountView Of(Account x) => new(x.Id, x.Name, x.Role, x.IsAdmin || x.CanUpload, x.IsAdmin || x.CanRequest, x.IsAdmin || x.RemoteDownload, x.IsAdmin || x.CanDiscord);
}

/// <summary>Un compte tel que l'administrateur le voit, avec ses droits sur chaque bibliothèque configurée.</summary>
public sealed record AccountListing : AccountView
{
    public AccountListing(Account account, IReadOnlyDictionary<string, LibraryRights> rights) : base(Of(account)) => (Created, Rights) = (account.Created, rights);

    public long Created { get; }
    public IReadOnlyDictionary<string, LibraryRights> Rights { get; }
}

/// <summary>Voir, lire en ligne, télécharger ; lire et télécharger supposent voir.</summary>
public sealed record LibraryRights(bool View, bool Play, bool Download)
{
    public static readonly LibraryRights All = new(true, true, true);

    public static LibraryRights Of(bool view, bool play, bool download) => new(view, view && play, view && download);
}
