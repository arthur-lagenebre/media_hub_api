using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.RegularExpressions;
using MediaHub.Scan;

namespace MediaHub.Catalog;

/// <summary>Une adresse web découpée comme le hub Python la découpe (urllib.parse) : son schéma, son nom d'hôte, le nom du site qu'on montre.</summary>
public static partial class WebAddress
{
    /// <summary>Les noms de site que la fiche donne à un lien ajouté sans libellé.</summary>
    private static readonly (string Host, string Label)[] HostLabels = [("facebook.com", "Facebook"), ("instagram.com", "Instagram"), ("twitter.com", "Twitter"), ("x.com", "X"), ("tiktok.com", "TikTok"), ("spotify.com", "Spotify"), ("deezer.com", "Deezer"), ("music.apple.com", "Apple Music"), ("bandcamp.com", "Bandcamp"), ("youtube.com", "YouTube"), ("soundcloud.com", "SoundCloud"), ("twitch.tv", "Twitch"), ("mastodon.social", "Mastodon")];

    /// <summary>L'adresse si c'est un lien web (http ou https, avec un nom d'hôte), vide sinon : ce qu'une base ouverte contient ne devient jamais un lien « javascript: ».</summary>
    public static string Web(string? url) => url is not null && Hostname(url, out string scheme) is { Length: > 0 } && scheme is "http" or "https" ? url : string.Empty;

    /// <summary>« Facebook » pour facebook.com, le nom de domaine à défaut.</summary>
    public static string HostLabel(string url)
    {
        string host = Hostname(url, out _) ?? string.Empty;
        host = host.StartsWith("www.", StringComparison.Ordinal) ? host[4..] : host;

        return HostLabels.FirstOrDefault(x => host == x.Host || host.EndsWith($".{x.Host}", StringComparison.Ordinal)).Label ?? host;
    }

    /// <summary>Le nom d'hôte d'une adresse, en minuscules, découpée comme le hub Python la découpe ; null s'il n'y en a pas, ou si l'adresse ne se découpe pas (crochets d'IPv6 invalides).</summary>
    public static string? Hostname(string url, out string scheme)
    {
        scheme = string.Empty;
        int colon = url.IndexOf(':');

        if (colon > 0 && char.IsAsciiLetter(url[0]) && url[..colon].All(x => char.IsAsciiLetterOrDigit(x) || x is '+' or '-' or '.'))
        {
            scheme = url[..colon].ToLowerInvariant();
            url = url[(colon + 1)..];
        }

        if (!url.StartsWith("//", StringComparison.Ordinal))
            return null;

        int end = url.IndexOfAny(['/', '?', '#'], 2);
        string netloc = end < 0 ? url[2..] : url[2..end];

        if (netloc.Contains('[') != netloc.Contains(']') || !NetlocNormalizes(netloc))
            return null;

        if (netloc.Contains('[') && !BracketedHost(After(netloc, '[').Split(']')[0]))
            return null;

        string hostinfo = netloc[(netloc.LastIndexOf('@') + 1)..];
        string hostname = hostinfo.Contains('[') ? After(hostinfo, '[').Split(']')[0] : hostinfo.Split(':')[0];

        return hostname.Length > 0 ? hostname.ToLowerInvariant() : null;
    }

    private static string After(string text, char separator) => text[(text.IndexOf(separator) + 1)..];

    /// <summary>Un nom d'hôte entre crochets : une adresse IPv6, ou la forme « v1.xxx » des versions à venir.</summary>
    private static bool BracketedHost(string host) => host.StartsWith('v') ? FutureHost().IsMatch(host) : IPAddress.TryParse(host, out IPAddress? address) && address.AddressFamily == AddressFamily.InterNetworkV6;

    /// <summary>Faux quand un caractère non ASCII de l'hôte se normalise (NFKC) en séparateur d'adresse : l'adresse est refusée.</summary>
    private static bool NetlocNormalizes(string netloc)
    {
        if (netloc.All(char.IsAscii))
            return true;

        string bare = netloc.Replace("@", string.Empty).Replace(":", string.Empty).Replace("#", string.Empty).Replace("?", string.Empty);
        string normalized = ScanText.ToForm(bare, NormalizationForm.FormKC);

        return bare == normalized || !normalized.Any(x => x is '/' or '?' or '#' or '@' or ':');
    }

    [GeneratedRegex(@"\Av[a-fA-F0-9]+\..+\z")]
    private static partial Regex FutureHost();
}
