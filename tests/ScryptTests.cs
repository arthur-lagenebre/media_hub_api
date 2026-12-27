using System.Text;
using MediaHub.Accounts;

namespace MediaHub.Tests;

public class ScryptTests
{
    /// <summary>Les vecteurs de la RFC 7914, section 12 (le dernier, à 1 Go, dépasse la limite du serveur).</summary>
    [Theory]
    [InlineData("", "", 16, 1, 1, "77d6576238657b203b19ca42c18a0497f16b4844e3074ae8dfdffa3fede21442fcd0069ded0948f8326a753a0fc81f17e8d3e0fb2e0d3628cf35e20c38d18906")]
    [InlineData("password", "NaCl", 1024, 8, 16, "fdbabe1c9d3472007856e7190d01e9fe7c6ad7cbc8237830e77376634b3731622eaf30d92e22a3886ff109279d9830dac727afb94a83ee6d8360cbdfa2cc0640")]
    [InlineData("pleaseletmein", "SodiumChloride", 16384, 8, 1, "7023bdcb3afd7348461c06cd81fd38ebfda8fbba904f8e3ea9b543f6545da1f2d5432955613f0fcf62d49705242a9af9e61e85dc0d651e40dfcf017b45575887")]
    public void MatchesReferenceVectors(string password, string salt, int n, int r, int p, string expected) => Assert.Equal(expected, Convert.ToHexStringLower(Scrypt.DeriveKey(Encoding.ASCII.GetBytes(password), Encoding.ASCII.GetBytes(salt), n, r, p, 64)));

    /// <summary>La plus petite dérivation permise, puis 64 Mio de table et 1 Mio de blocs tout juste.</summary>
    [Theory]
    [InlineData(2, 1, 1, "a2f63b8c062d326091944189baeb665b072c901775e8e81b1376ebc572a17849")]
    [InlineData(65536, 8, 1, "d3f6d67c849d7313fa08dbd0b8f7b0e04288488ed1f8a18bf0d4f7ec5a0943ee")]
    [InlineData(2, 8, 1024, "3d753c273a090264827de86c39370fb916bb7c79d74b93d01dd62c8334fee25d")]
    public void AcceptsParametersUpToTheLimits(int n, int r, int p, string expected) => Assert.Equal(expected, Convert.ToHexStringLower(Scrypt.DeriveKey("password"u8.ToArray(), "NaCl"u8.ToArray(), n, r, p, 32)));

    /// <summary>Chaque cas n'enfreint qu'une seule règle.</summary>
    [Theory]
    [InlineData(1, 1, 1)]
    [InlineData(3, 1, 1)]
    [InlineData(2, 0, 1)]
    [InlineData(2, 1, 0)]
    [InlineData(131072, 8, 1)]
    [InlineData(2, 8, 1025)]
    public void RejectsParametersOutsideTheLimits(int n, int r, int p) => Assert.Throws<ArgumentException>(() => Scrypt.DeriveKey([], [], n, r, p, 32));

    [Theory]
    [InlineData("")]
    [InlineData("scrypt$16384$8$1$zz$zz")]
    [InlineData("scrypt$3$8$1$00$00")]
    [InlineData("scrypt$1073741824$8$1$00$00")]
    [InlineData("inconnu$1$00$00")]
    public void RejectsUnreadableHashes(string stored) => Assert.False(Passwords.Matches("mot de passe", stored));

    [Fact]
    public void VerifiesItsOwnHash()
    {
        string stored = Passwords.Hash("mot de passe éric");

        Assert.True(Passwords.Matches("mot de passe éric", stored));
        Assert.False(Passwords.Matches("mot de passe eric", stored));
    }
}
