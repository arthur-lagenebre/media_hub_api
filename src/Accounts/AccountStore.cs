using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using MediaHub.Data;
using MediaHub.Http;
using Microsoft.Data.Sqlite;

namespace MediaHub.Accounts;

/// <summary>Les comptes et leurs droits, dans la base.</summary>
public sealed class AccountStore(Database db, HubConfig config, PasswordVerifier passwords)
{
    private const int MaxNameLength = 40;

    /// <summary>Droit global : sa colonne, le refus d'une valeur qui n'est pas un booléen, le refus pour un administrateur.</summary>
    private static readonly Dictionary<string, (string Column, string NotBoolean, string ForAdmin)> Flags = new()
    {
        ["upload"] = ("can_upload", "« upload » vaut vrai ou faux", "un administrateur peut toujours envoyer"),
        ["request"] = ("can_request", "« request » vaut vrai ou faux", "un administrateur peut toujours demander"),
        ["remote_download"] = ("remote_download", "« remote_download » vaut vrai ou faux", "un administrateur peut toujours télécharger"),
        ["discord"] = ("can_discord", "« discord » vaut vrai ou faux", "un administrateur peut toujours utiliser le bot Discord")
    };

    public List<Account> All() => db.Query("SELECT * FROM users ORDER BY created, name COLLATE NOCASE", Account.Read);

    public bool Any() => db.One("SELECT id FROM users LIMIT 1", x => x.Text("id")) is not null;

    public Account? Find(string id) => db.One("SELECT * FROM users WHERE id=@1", Account.Read, id);

    /// <summary>Sans compte, le serveur est ouvert : il n'y a alors ni mot de passe à changer ni compte à gérer.</summary>
    public void RequireAny()
    {
        if (!Any())
            throw new HttpError(400, "le serveur est ouvert, sans compte : définis HUB_PASSWORD avant le premier démarrage, ou crée un compte avec « media-hub-api user add »");
    }

    /// <summary>Le compte de ce nom (ou le seul compte, sans nom) quand le mot de passe est bon ; le même refus pour un nom inconnu et un mauvais mot de passe.</summary>
    public async Task<Account> AuthenticateAsync(string? name, string? password)
    {
        List<Account> everyone = All();
        Account? account;

        if (string.IsNullOrEmpty(name))
            account = everyone is [Account only] ? only : throw new HttpError(401, "nom d'utilisateur requis");
        else
            account = everyone.FirstOrDefault(x => SameName(x.Name, CaseFolding.Squeeze(name)));

        return await passwords.MatchesAsync(password, account) ? account! : throw new HttpError(401, "mot de passe incorrect");
    }

    public AccountListing Listing(Account account)
    {
        Dictionary<string, LibraryRights> granted = Granted(account.Id);

        return new AccountListing(account, config.Libraries.ToDictionary(x => x.Id, x => account.IsAdmin ? LibraryRights.All : granted.GetValueOrDefault(x.Id, LibraryRights.All)));
    }

    /// <summary>Les bibliothèques dont les droits ont été restreints ; une bibliothèque absente est ouverte.</summary>
    public Dictionary<string, LibraryRights> Granted(string id)
    {
        using SqliteConnection connection = db.Open();

        return Granted(connection, id);
    }

    public Account Create(string? name, string? password, JsonNode? role)
    {
        string clean = CleanName(name);

        if (RequestBody.AsText(role) is not ("admin" or "user"))
            throw new HttpError(400, "rôle inconnu (admin ou user)");

        return Insert(clean, Passwords.Hash(Passwords.Check(password)), RequestBody.AsText(role)!);
    }

    /// <summary>Au démarrage, sans aucun compte : HUB_PASSWORD crée l'administrateur HUB_ADMIN, sans longueur minimale (ce mot de passe existait avant les comptes).</summary>
    public void Seed()
    {
        if (config.Password.Length == 0 || Any())
            return;

        string clean;

        try
        {
            clean = CleanName(config.Admin);
        }
        catch (HttpError e)
        {
            throw new InvalidOperationException($"HUB_ADMIN invalide : {e.Message}", e);
        }

        Insert(clean, Passwords.Hash(config.Password), "admin");
    }

    /// <summary>Le premier compte de la base est administrateur et s'appelle « default » ; les suivants ont un identifiant aléatoire.</summary>
    private Account Insert(string name, string hash, string role) => db.Write(connection =>
    {
        RequireFree(connection, name, null);
        bool first = connection.Number("SELECT COUNT(*) FROM (SELECT 1 FROM users LIMIT 1)") == 0;
        string id = first ? Account.FirstId : Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(8));
        connection.Execute("INSERT INTO users(id, name, pass_hash, role, token_version, created) VALUES(@1,@2,@3,@4,1,@5)", id, name, hash, first ? "admin" : role, DateTimeOffset.UtcNow.ToUnixTimeSeconds());

        return Get(connection, id);
    });

    public Account Rename(string id, string? name)
    {
        string clean = CleanName(name);

        return db.Write(connection =>
        {
            Get(connection, id);
            RequireFree(connection, clean, id);
            connection.Execute("UPDATE users SET name=@1 WHERE id=@2", clean, id);

            return Get(connection, id);
        });
    }

    public Account SetPassword(string id, string? password)
    {
        string hash = Passwords.Hash(Passwords.Check(password));

        return db.Write(connection =>
        {
            connection.Execute("UPDATE users SET pass_hash=@1, token_version=token_version+1 WHERE id=@2", hash, id);

            return Get(connection, id);
        });
    }

    public Account RevokeSessions(string id) => db.Write(connection =>
    {
        connection.Execute("UPDATE users SET token_version=token_version+1 WHERE id=@1", id);

        return Get(connection, id);
    });

    public Account SetFlag(string id, string flag, JsonNode? value)
    {
        (string column, string notBoolean, string forAdmin) = Flags[flag];
        bool allowed = RequestBody.AsBoolean(value) ?? throw new HttpError(400, notBoolean);

        return db.Write(connection =>
        {
            if (Get(connection, id).IsAdmin)
                throw new HttpError(400, forAdmin);

            connection.Execute($"UPDATE users SET {column}=@1 WHERE id=@2", allowed ? 1 : 0, id);

            return Get(connection, id);
        });
    }

    /// <summary>Change les droits des seules bibliothèques citées ; un droit omis ne change pas, et retirer « voir » retire les deux autres. Tout ou rien.</summary>
    public Account SetRights(string id, JsonNode? changes) => db.Write(connection =>
    {
        Account account = Get(connection, id);

        if (account.IsAdmin)
            throw new HttpError(400, "un administrateur a tous les droits");

        if (changes is not JsonObject { Count: > 0 } libraries)
            throw new HttpError(400, "droits attendus : {bibliothèque: {view, play, download}}");

        Dictionary<string, LibraryRights> current = Granted(connection, id);

        foreach ((string library, JsonNode? wanted) in libraries)
        {
            if (config.Libraries.All(x => x.Id != library))
                throw new HttpError(400, $"bibliothèque inconnue : {library}");

            StoreRights(connection, id, library, Merge(current.GetValueOrDefault(library, LibraryRights.All), wanted));
        }

        return account;
    });

    /// <summary>Supprime le compte et tout ce qui n'appartient qu'à lui ; ses fichiers dans la boîte de réception restent en place.</summary>
    public void Delete(string id) => db.Write(connection =>
    {
        if (Get(connection, id).IsAdmin && connection.Number("SELECT COUNT(*) FROM users WHERE role='admin'") <= 1)
            throw new HttpError(400, "impossible de supprimer le dernier administrateur");

        connection.Execute("DELETE FROM progress WHERE profile=@1", id);
        connection.Execute("DELETE FROM rights WHERE user_id=@1", id);
        connection.Execute("DELETE FROM ratings WHERE user_id=@1", id);
        connection.Execute("DELETE FROM request_users WHERE user_id=@1", id);
        connection.Execute("DELETE FROM requests WHERE id NOT IN (SELECT request_id FROM request_users)");
        connection.Execute("DELETE FROM suggestions WHERE user_id=@1", id);
        connection.Execute("DELETE FROM playlist_tracks WHERE playlist_id IN (SELECT id FROM playlists WHERE profile=@1)", id);
        connection.Execute("DELETE FROM playlists WHERE profile=@1", id);
        connection.Execute("DELETE FROM kv WHERE key=@1 OR substr(key, 1, length(@2)) = @2", PreferenceStore.Key + id, $"dismiss:{id}:");

        return connection.Execute("DELETE FROM users WHERE id=@1", id);
    });

    private static Dictionary<string, LibraryRights> Granted(SqliteConnection connection, string id) => connection.Query("SELECT lib, view, play, download FROM rights WHERE user_id=@1", x => (Library: x.Text("lib"), Rights: LibraryRights.Of(x.Flag("view"), x.Flag("play"), x.Flag("download"))), id).ToDictionary(x => x.Library, x => x.Rights);

    private static Account Get(SqliteConnection connection, string id) => connection.One("SELECT * FROM users WHERE id=@1", Account.Read, id) ?? throw new HttpError(404, "compte inconnu");

    private static LibraryRights Merge(LibraryRights current, JsonNode? wanted)
    {
        if (wanted is not JsonObject { Count: > 0 } changes || changes.Any(x => x.Key is not ("view" or "play" or "download") || RequestBody.AsBoolean(x.Value) is null))
            throw new HttpError(400, "chaque bibliothèque attend {view, play, download}, des booléens");

        return LibraryRights.Of(Pick("view", current.View), Pick("play", current.Play), Pick("download", current.Download));

        bool Pick(string name, bool before) => RequestBody.AsBoolean(changes[name]) ?? before;
    }

    private static void StoreRights(SqliteConnection connection, string id, string library, LibraryRights rights)
    {
        if (rights == LibraryRights.All)
            connection.Execute("DELETE FROM rights WHERE user_id=@1 AND lib=@2", id, library);
        else
            connection.Execute("INSERT INTO rights(user_id, lib, view, play, download) VALUES(@1,@2,@3,@4,@5) ON CONFLICT(user_id, lib) DO UPDATE SET view=excluded.view, play=excluded.play, download=excluded.download", id, library, rights.View ? 1 : 0, rights.Play ? 1 : 0, rights.Download ? 1 : 0);
    }

    private static void RequireFree(SqliteConnection connection, string name, string? exceptId)
    {
        if (connection.Query("SELECT * FROM users", Account.Read).Any(x => x.Id != exceptId && SameName(x.Name, name)))
            throw new HttpError(409, "ce nom est déjà pris");
    }

    private static string CleanName(string? name)
    {
        string clean = CaseFolding.Squeeze(name ?? string.Empty);

        return CaseFolding.Length(clean) is >= 1 and <= MaxNameLength && clean.EnumerateRunes().All(IsPrintable) ? clean : throw new HttpError(400, $"le nom doit faire de 1 à {MaxNameLength} caractères");
    }

    private static bool IsPrintable(Rune x) => x.Value == ' ' || Rune.GetUnicodeCategory(x) is not (UnicodeCategory.Control or UnicodeCategory.Format or UnicodeCategory.Surrogate or UnicodeCategory.PrivateUse or UnicodeCategory.OtherNotAssigned or UnicodeCategory.LineSeparator or UnicodeCategory.ParagraphSeparator or UnicodeCategory.SpaceSeparator);

    private static bool SameName(string left, string right) => CaseFolding.Fold(left) == CaseFolding.Fold(right);
}
