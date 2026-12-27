using MediaHub.Catalog;

namespace MediaHub.Tests;

/// <summary>Les adresses web, découpées comme urllib.parse.</summary>
public sealed class WebAddressTests
{
    [Theory]
    [InlineData("https://a.fr", true)]
    [InlineData("HTTP://a.fr/x", true)]
    [InlineData("ftp://a.fr", false)]
    [InlineData("javascript:alert(1)", false)]
    [InlineData("javascript://a.fr/%0Aalert(1)", false)]
    [InlineData("//a.fr", false)]
    [InlineData("https://", false)]
    [InlineData("https:///x", false)]
    [InlineData("", false)]
    [InlineData(null, false)]
    public void OnlyWebAddressesBecomeLinks(string? url, bool kept) => Assert.Equal(kept ? url : "", WebAddress.Web(url));

    [Theory]
    [InlineData("https://www.facebook.com/x", "Facebook")]
    [InlineData("https://fr-fr.facebook.com/x", "Facebook")]
    [InlineData("https://monfacebook.com", "monfacebook.com")]
    [InlineData("https://x.com/a", "X")]
    [InlineData("https://music.apple.com/a", "Apple Music")]
    [InlineData("https://WWW.Exemple.fr", "exemple.fr")]
    [InlineData("rien", "")]
    public void AnAddressIsNamedAfterItsSite(string url, string expected) => Assert.Equal(expected, WebAddress.HostLabel(url));

    [Theory]
    [InlineData("a+b-c.1://h", "h", "a+b-c.1")]
    [InlineData("1a://h", null, "")]
    [InlineData("a_b://h", null, "")]
    [InlineData("://h", null, "")]
    [InlineData("//Hôte:80?x", "hôte", "")]
    [InlineData("http://moi:mdp@h:80/x", "h", "http")]
    [InlineData("http://a@b@h#x", "h", "http")]
    [InlineData("http://:80", null, "http")]
    [InlineData("http://[::1]:80/x", "::1", "http")]
    [InlineData("http://moi@[2001:DB8::1]", "2001:db8::1", "http")]
    [InlineData("http://[::1", null, "http")]
    [InlineData("http://::1]", null, "http")]
    [InlineData("http://[1.2.3.4]", null, "http")]
    [InlineData("http://[v1.abc]", "v1.abc", "http")]
    [InlineData("http://[v1.]", null, "http")]
    [InlineData("http://[vx.abc]", null, "http")]
    [InlineData("http://a\u2100b.fr", null, "http")]
    [InlineData("http://\uFF21.fr", "\uFF41.fr", "http")]
    public void TheHostIsReadLikePython(string url, string? host, string scheme)
    {
        Assert.Equal(host, WebAddress.Hostname(url, out string found));
        Assert.Equal(scheme, found);
    }
}
