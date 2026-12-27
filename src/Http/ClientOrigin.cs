using System.Net;
using System.Net.Sockets;

namespace MediaHub.Http;

/// <summary>D'où vient une connexion et quelle est la vraie adresse du client. Les en-têtes X-Forwarded-* ne sont crus que de la boucle locale, d'où parle le proxy Tailscale.</summary>
public static class ClientOrigin
{
    public const string Local = "local";
    public const string Tailscale = "tailscale";
    public const string Internet = "internet";

    private static readonly IPNetwork[] TailscaleRanges = [IPNetwork.Parse("100.64.0.0/10"), IPNetwork.Parse("fd7a:115c:a1e0::/48")];
    private static readonly IPNetwork[] HomeRanges = [.. new[] { "127.0.0.0/8", "10.0.0.0/8", "172.16.0.0/12", "192.168.0.0/16", "169.254.0.0/16", "::1/128", "fc00::/7", "fe80::/10" }.Select(IPNetwork.Parse)];

    /// <summary>L'adresse de la connexion ; une IPv4 vue en double pile (::ffff:192.168.0.5) est ramenée à l'IPv4.</summary>
    public static IPAddress Peer(HttpContext context) => Plain(context.Connection.RemoteIpAddress ?? IPAddress.None);

    /// <summary>La dernière valeur de l'en-tête, celle que le proxy a ajoutée ; null si l'en-tête est absent ou si la connexion ne vient pas de la boucle locale. Présent mais vide, il rend un texte vide, pas null.</summary>
    public static string? Forwarded(HttpContext context, string header)
    {
        if (!IPAddress.IsLoopback(Peer(context)) || !context.Request.Headers.TryGetValue(header, out Microsoft.Extensions.Primitives.StringValues lines) || lines.Count == 0)
            return null;

        return string.Join(',', lines.ToArray()).Split(',')[^1].Trim();
    }

    /// <summary>`local`, `tailscale` ou `internet`. Derrière le proxy rien n'est `local` : aucun en-tête ne prouve qu'on est à la maison.</summary>
    public static string Classify(IPAddress peer, string? forwarded)
    {
        if (IPAddress.IsLoopback(peer))
        {
            if (forwarded is null)
                return Local;

            return IPAddress.TryParse(forwarded, out IPAddress? real) && Within(Plain(real), TailscaleRanges) ? Tailscale : Internet;
        }

        if (Within(peer, TailscaleRanges))
            return Tailscale;

        return Within(peer, HomeRanges) ? Local : Internet;
    }

    /// <summary>La clé de l'anti-force-brute : l'adresse réelle du client, ou son réseau /64 en IPv6 (un abonné en a tout un).</summary>
    public static string ThrottleKey(HttpContext context)
    {
        if (!IPAddress.TryParse(Forwarded(context, "X-Forwarded-For"), out IPAddress? real))
            return Peer(context).ToString();

        real = Plain(real);

        if (real.AddressFamily != AddressFamily.InterNetworkV6)
            return real.ToString();

        byte[] prefix = real.GetAddressBytes();
        Array.Clear(prefix, 8, 8);

        return $"{new IPAddress(prefix)}/64";
    }

    private static IPAddress Plain(IPAddress address) => address.IsIPv4MappedToIPv6 ? address.MapToIPv4() : address;

    private static bool Within(IPAddress address, IPNetwork[] ranges) => ranges.Any(x => x.BaseAddress.AddressFamily == address.AddressFamily && x.Contains(address));
}
