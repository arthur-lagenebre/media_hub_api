using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

namespace MediaHub.Accounts;

/// <summary>Les jetons d'un compte, signés et jamais gardés : session `id.émis.mac` (180 jours) et média `id.mac`. Un nouveau mot de passe change `token_version`, donc les périme tous.</summary>
public sealed partial class SessionTokens(string secret, TimeProvider clock)
{
    public const int SessionDays = 180;

    public string Session(Account account)
    {
        long issued = clock.GetUtcNow().ToUnixTimeSeconds();

        return $"{account.Id}.{issued}.{Sign("session", account, issued)}";
    }

    public const int VlcSeconds = 24 * 3600;

    public string Media(Account account) => $"{account.Id}.{Sign("media", account, null)}";

    /// <summary>Le jeton VLC d'un seul fichier, valable 24 h : `id.entrée.expiration.mac`, dans son propre domaine HMAC.</summary>
    public string Vlc(Account account, string entryId)
    {
        long expires = clock.GetUtcNow().ToUnixTimeSeconds() + VlcSeconds;

        return $"{account.Id}.{entryId}.{expires}.{Mac("vlc", account, $"{entryId}:{expires}")}";
    }

    /// <summary>Le compte d'un jeton de média (`?token=` des fichiers), ou null.</summary>
    public Account? VerifyMedia(string token, Func<string, Account?> find)
    {
        Match found = MediaForm().Match(token);

        return found.Success && find(found.Groups["id"].Value) is Account account && SameMac(found.Groups["mac"].Value, Sign("media", account, null)) ? account : null;
    }

    /// <summary>Le compte d'un jeton VLC pour ce fichier, ou null : mal formé, d'un autre fichier, expiré ou révoqué.</summary>
    public Account? VerifyVlc(string token, string entryId, Func<string, Account?> find)
    {
        Match found = VlcForm().Match(token);

        if (!found.Success || found.Groups["entry"].Value != entryId || clock.GetUtcNow().ToUnixTimeSeconds() >= long.Parse(found.Groups["expires"].Value))
            return null;

        return find(found.Groups["id"].Value) is Account account && SameMac(found.Groups["mac"].Value, Mac("vlc", account, $"{entryId}:{found.Groups["expires"].Value}")) ? account : null;
    }

    /// <summary>Ce jeton de session, déjà vérifié, est-il à remplacer ? L'ancienne forme sans date toujours, les autres passé la moitié de leur vie.</summary>
    public bool IsDue(string token)
    {
        Match found = SessionForm().Match(token);

        return !found.Groups["issued"].Success || clock.GetUtcNow().ToUnixTimeSeconds() - long.Parse(found.Groups["issued"].Value) >= SessionDays * 86400L / 2;
    }

    /// <summary>Le compte que désigne ce jeton de session, ou null s'il est mal formé, périmé ou révoqué ; l'ancienne forme sans date (`id.mac`) vaut encore.</summary>
    public Account? Verify(string token, Func<string, Account?> find)
    {
        Match found = SessionForm().Match(token);

        if (!found.Success)
            return null;

        long? issued = found.Groups["issued"].Success ? long.Parse(found.Groups["issued"].Value) : null;

        if (clock.GetUtcNow().ToUnixTimeSeconds() - issued >= SessionDays * 86400L)
            return null;

        Account? account = find(found.Groups["id"].Value);

        return account is not null && SameMac(found.Groups["mac"].Value, Sign("session", account, issued)) ? account : null;
    }

    private static bool SameMac(string given, string expected) => CryptographicOperations.FixedTimeEquals(Encoding.ASCII.GetBytes(given), Encoding.ASCII.GetBytes(expected));

    private string Sign(string purpose, Account account, long? issued) => Mac(purpose, account, issued?.ToString());

    private string Mac(string purpose, Account account, string? bound) => Convert.ToHexStringLower(HMACSHA256.HashData(Encoding.UTF8.GetBytes(secret), Encoding.UTF8.GetBytes($"{purpose}:{account.Id}:{account.TokenVersion}{(bound is null ? string.Empty : $":{bound}")}")));

    [GeneratedRegex(@"\A(?<id>[A-Za-z0-9_]{1,64})\.(?:(?<issued>[0-9]{1,12})\.)?(?<mac>[0-9a-f]{64})\z")]
    private static partial Regex SessionForm();

    [GeneratedRegex(@"\A(?<id>[A-Za-z0-9_]{1,64})\.(?<mac>[0-9a-f]{64})\z")]
    private static partial Regex MediaForm();

    [GeneratedRegex(@"\A(?<id>[A-Za-z0-9_]{1,64})\.(?<entry>[A-Za-z0-9_]{1,64})\.(?<expires>[0-9]{1,12})\.(?<mac>[0-9a-f]{64})\z")]
    private static partial Regex VlcForm();
}
