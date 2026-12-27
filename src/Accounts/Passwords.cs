using System.Security.Cryptography;
using System.Text;
using MediaHub.Data;
using MediaHub.Http;

namespace MediaHub.Accounts;

/// <summary>Le hachage des mots de passe, sous la forme `scrypt$n$r$p$sel$haché` ou `pbkdf2$tours$sel$haché` (hexadécimal).</summary>
public static class Passwords
{
    public const int MinLength = 12;
    public const int MaxLength = 200;

    private const int Cost = 1 << 14;
    private const int BlockSize = 8;

    public static string Hash(string password)
    {
        byte[] salt = RandomNumberGenerator.GetBytes(16);
        byte[] digest = Scrypt.DeriveKey(Encoding.UTF8.GetBytes(password), salt, Cost, BlockSize, 1, 32);

        return $"scrypt${Cost}${BlockSize}$1${Convert.ToHexStringLower(salt)}${Convert.ToHexStringLower(digest)}";
    }

    /// <summary>Faux aussi pour un haché illisible.</summary>
    public static bool Matches(string password, string stored)
    {
        try
        {
            byte[] raw = Encoding.UTF8.GetBytes(password);

            return stored.Split('$') switch
            {
                ["scrypt", string n, string r, string p, string salt, string digest] => CryptographicOperations.FixedTimeEquals(Scrypt.DeriveKey(raw, Convert.FromHexString(salt), int.Parse(n), int.Parse(r), int.Parse(p), 32), Convert.FromHexString(digest)),
                ["pbkdf2", string rounds, string salt, string digest] => CryptographicOperations.FixedTimeEquals(Rfc2898DeriveBytes.Pbkdf2(raw, Convert.FromHexString(salt), int.Parse(rounds), HashAlgorithmName.SHA256, 32), Convert.FromHexString(digest)),
                _ => false
            };
        }
        catch (Exception e) when (e is FormatException or OverflowException or ArgumentException)
        {
            return false;
        }
    }

    public static string Check(string? password) => password is not null && CaseFolding.Length(password) is >= MinLength and <= MaxLength ? password : throw new HttpError(400, $"le mot de passe doit faire de {MinLength} à {MaxLength} caractères");
}

/// <summary>Vérifie les mots de passe, deux à la fois au plus : chacun coûte 16 Mo et du processeur, et la connexion est ouverte à tous.</summary>
public sealed class PasswordVerifier
{
    private readonly SemaphoreSlim _slots = new(2);
    private readonly string _nobody = Passwords.Hash(Convert.ToHexString(RandomNumberGenerator.GetBytes(8)));

    /// <summary>Un compte inconnu (null) coûte autant de temps qu'un mauvais mot de passe.</summary>
    public async Task<bool> MatchesAsync(string? password, Account? account)
    {
        await _slots.WaitAsync();

        try
        {
            return await Task.Run(() => Passwords.Matches(password ?? string.Empty, account?.PassHash ?? _nobody)) && account is not null;
        }
        finally
        {
            _slots.Release();
        }
    }
}
