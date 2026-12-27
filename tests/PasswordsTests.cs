using MediaHub.Accounts;
using MediaHub.Http;

namespace MediaHub.Tests;

public class PasswordsTests
{
    /// <summary>« mot de passe éric », haché par `hashlib.pbkdf2_hmac` de Python.</summary>
    private const string Pbkdf2 = "pbkdf2$1000$00112233445566778899aabbccddeeff$69f8d56da21ebb302c7824d833778801a12e2c7134018728d970806caf4e48a3";

    [Fact]
    public void VerifiesPbkdf2Hashes()
    {
        Assert.True(Passwords.Matches("mot de passe éric", Pbkdf2));
        Assert.False(Passwords.Matches("mot de passe eric", Pbkdf2));
    }

    /// <summary>Un emoji compte pour un caractère.</summary>
    [Theory]
    [InlineData("a", 12)]
    [InlineData("a", 200)]
    [InlineData("😀", 12)]
    [InlineData("😀", 200)]
    public void AcceptsPasswordsWithinTheLimits(string character, int count)
    {
        string password = string.Concat(Enumerable.Repeat(character, count));

        Assert.Equal(password, Passwords.Check(password));
    }

    [Theory]
    [InlineData("a", 0)]
    [InlineData("a", 11)]
    [InlineData("a", 201)]
    [InlineData("😀", 11)]
    [InlineData("😀", 201)]
    public void RefusesPasswordsOutsideTheLimits(string character, int count) => Assert.Equal(400, Assert.Throws<HttpError>(() => Passwords.Check(string.Concat(Enumerable.Repeat(character, count)))).Status);

    [Fact]
    public void RefusesAMissingPassword() => Assert.Equal(400, Assert.Throws<HttpError>(() => Passwords.Check(null)).Status);

    /// <summary>Plus d'appels que de places : une place jamais rendue bloquerait le test.</summary>
    [Fact]
    public async Task OnlyAKnownAccountWithItsPasswordIsVerified()
    {
        var verifier = new PasswordVerifier();
        var account = new Account("1", "éric", Pbkdf2, "user", 0, 0, false, false, false, false);

        Assert.True(await verifier.MatchesAsync("mot de passe éric", account));
        Assert.False(await verifier.MatchesAsync("mot de passe eric", account));
        Assert.False(await verifier.MatchesAsync(null, account));
        Assert.False(await verifier.MatchesAsync("mot de passe éric", null));
        Assert.False(await verifier.MatchesAsync(null, null));
    }
}
