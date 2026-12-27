using MediaHub.Accounts;
using MediaHub.Http;

namespace MediaHub.Tests;

public class SessionTests
{
    private static readonly Account Bob = new("bob", "Bob", "", "user", 3, 0, false, true, true, true);

    private readonly FakeClock _clock = new();

    private SessionTokens Tokens => new("secret", _clock);

    [Fact]
    public void ExpiresAfter180Days()
    {
        string token = Tokens.Session(Bob);
        _clock.Now += TimeSpan.FromDays(180) - TimeSpan.FromSeconds(1);
        Assert.True(Tokens.Verify(token, _ => Bob) is not null);
        _clock.Now += TimeSpan.FromSeconds(1);
        Assert.True(Tokens.Verify(token, _ => Bob) is null);
    }

    [Fact]
    public void IsRevokedWithTheTokenVersion() => Assert.True(Tokens.Verify(Tokens.Session(Bob), _ => Bob with { TokenVersion = 4 }) is null);

    [Fact]
    public void MediaTokenDoesNotOpenASession() => Assert.True(Tokens.Verify(Tokens.Media(Bob), _ => Bob) is null);

    /// <summary>Les mêmes jetons que le hub Python, recalculés avec son module hmac : ceux déjà distribués doivent rester valables.</summary>
    [Fact]
    public void WritesTheSameTokensAsThePythonHub()
    {
        Assert.Equal("bob.1797897600.7d628b537b137dbc1ed54c83dd11023163f1552e0e12eeb2c40b1ba844b319c1", Tokens.Session(Bob));
        Assert.Equal("bob.5316c06df976b80882a58bfabafe4ec6ef9549a5da47841f7e236a617e9e3f81", Tokens.Media(Bob));
        Assert.Equal("bob.film1.1797984000.bf90fd79458cc476e6cb6365f30f9ec4faf51aa4f3c19244459f41131fd9b58e", Tokens.Vlc(Bob, "film1"));
    }

    [Fact]
    public void ASessionIsRenewedFromHalfOfItsLife()
    {
        string token = Tokens.Session(Bob);
        _clock.Now += TimeSpan.FromDays(90) - TimeSpan.FromSeconds(1);
        Assert.False(Tokens.IsDue(token));
        _clock.Now += TimeSpan.FromSeconds(1);
        Assert.True(Tokens.IsDue(token));
    }

    [Fact]
    public void ASessionWithoutADateStillWorksButIsDue()
    {
        const string Undated = "bob.cc6abb9f2df6929ab90bb2aeb63f4ca89de6aa4cbf14bde2a4b696fb72c9dfc7";

        Assert.Equal(Bob, Tokens.Verify(Undated, _ => Bob));
        Assert.True(Tokens.IsDue(Undated));
    }

    [Fact]
    public void AMediaTokenNamesItsAccountUntilItIsRevoked()
    {
        string token = Tokens.Media(Bob);

        Assert.Equal(Bob, Tokens.VerifyMedia(token, x => x == "bob" ? Bob : null));
        Assert.Null(Tokens.VerifyMedia(token, _ => null));
        Assert.Null(Tokens.VerifyMedia(token, _ => Bob with { TokenVersion = 4 }));
        Assert.Null(Tokens.VerifyMedia(token, _ => Bob with { Id = "lea" }));
        Assert.Null(Tokens.VerifyMedia(token + "0", _ => Bob));
        Assert.Null(Tokens.VerifyMedia(Tokens.Session(Bob), _ => Bob));
        Assert.Null(new SessionTokens("autre", _clock).VerifyMedia(token, _ => Bob));
    }

    [Fact]
    public void AVlcTokenOnlyOpensItsFileUntilItIsRevoked()
    {
        string token = Tokens.Vlc(Bob, "film1");

        Assert.Equal(Bob, Tokens.VerifyVlc(token, "film1", x => x == "bob" ? Bob : null));
        Assert.Null(Tokens.VerifyVlc(token, "film2", _ => Bob));
        Assert.Null(Tokens.VerifyVlc(token.Replace("film1", "film2"), "film2", _ => Bob));
        Assert.Null(Tokens.VerifyVlc(token, "film1", _ => null));
        Assert.Null(Tokens.VerifyVlc(token, "film1", _ => Bob with { TokenVersion = 4 }));
        Assert.Null(Tokens.VerifyVlc("illisible", "", _ => Bob));
        Assert.Null(Tokens.VerifyVlc(Tokens.Media(Bob), "", _ => Bob));
    }

    [Fact]
    public void AVlcTokenLasts24HoursAndCannotBeExtended()
    {
        string token = Tokens.Vlc(Bob, "film1");
        string extended = token.Replace("1797984000", "1798070400");
        _clock.Now += TimeSpan.FromHours(24) - TimeSpan.FromSeconds(1);
        Assert.Equal(Bob, Tokens.VerifyVlc(token, "film1", _ => Bob));
        Assert.Null(Tokens.VerifyVlc(extended, "film1", _ => Bob));
        _clock.Now += TimeSpan.FromSeconds(1);
        Assert.Null(Tokens.VerifyVlc(token, "film1", _ => Bob));
    }

    [Fact]
    public void ThrottleSlowsDownThenBlocks()
    {
        var throttle = new LoginThrottle(_clock);

        for (int i = 0; i < 10; i++)
        {
            Assert.Equal(Math.Min(5, 0.4 * Math.Pow(2, Math.Max(0, i - 3))), throttle.Delay("a").TotalSeconds);
            throttle.Failed("a");
        }

        Assert.Equal(429, Assert.Throws<HttpError>(() => { throttle.Delay("a"); }).Status);
        Assert.Equal(0.4, throttle.Delay("b").TotalSeconds);
        _clock.Now += TimeSpan.FromMinutes(5);
        Assert.Equal(0.4, throttle.Delay("a").TotalSeconds);
    }

    /// <summary>L'attente annoncée court depuis le plus ancien des échecs retenus.</summary>
    [Fact]
    public void ABlockedAddressIsToldHowLongToWait()
    {
        var throttle = new LoginThrottle(_clock);
        throttle.Failed("a");
        _clock.Now += TimeSpan.FromSeconds(10);

        for (int i = 0; i < 9; i++)
            throttle.Failed("a");

        _clock.Now += TimeSpan.FromSeconds(90);

        Assert.Equal("trop d'essais : réessaie dans 201 s", Assert.Throws<HttpError>(() => { throttle.Delay("a"); }).Message);
    }

    private sealed class FakeClock : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = new(2026, 12, 22, 0, 0, 0, TimeSpan.Zero);

        public override DateTimeOffset GetUtcNow() => Now;
    }
}
