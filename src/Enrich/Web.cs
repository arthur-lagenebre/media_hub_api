using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using MediaHub.Http;
using MediaHub.Scan;

namespace MediaHub.Enrich;

/// <summary>Un échec ponctuel d'un service web : l'appelant peut sauter cet élément et continuer. `Code` : le statut HTTP quand le serveur a répondu.</summary>
public class WebError(string message, int? code = null) : Exception(message)
{
    public int? Code { get; } = code;
}

/// <summary>TMDB refuse la clé (401, 403) : rien ne fonctionnera, la passe s'arrête.</summary>
public sealed class TmdbAuthError(string message) : Exception(message);

/// <summary>Les réponses JSON gardées sur le disque, une par fichier, une semaine ; toute panne du cache est sans conséquence.</summary>
public sealed class WebCache(string folder, bool read)
{
    private const int Ttl = 7 * 24 * 3600;

    private bool _purged;

    public JsonNode? Get(string key)
    {
        if (!read)
            return null;

        string path = PathOf(key);

        try
        {
            if ((DateTime.UtcNow - File.GetLastWriteTimeUtc(path)).TotalSeconds > Ttl || !File.Exists(path))
                return null;

            return RequestBody.Parse(File.ReadAllBytes(path)) is JsonObject entry && entry["key"]?.GetValueKind() == System.Text.Json.JsonValueKind.String && (string)entry["key"]! == key ? entry["body"]?.DeepClone() : null;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    public void Put(string key, JsonNode? body)
    {
        string path = PathOf(key);

        try
        {
            Directory.CreateDirectory(folder);
            Purge();
            string temporary = Path.ChangeExtension(path, ".tmp");
            File.WriteAllText(temporary, StoredJson.Dump(new JsonObject { ["key"] = key, ["body"] = body?.DeepClone() }, ascii: true), new UTF8Encoding(false));
            File.Move(temporary, path, true);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
        }
    }

    private string PathOf(string key) => Path.Combine(folder, $"{Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(key)))[..32]}.json");

    /// <summary>Retire les entrées périmées, une fois par client.</summary>
    private void Purge()
    {
        if (_purged)
            return;

        _purged = true;
        DateTime limit = DateTime.UtcNow.AddSeconds(-Ttl);

        try
        {
            foreach (string file in Directory.EnumerateFiles(folder, "*.json"))
                if (File.GetLastWriteTimeUtc(file) < limit)
                    File.Delete(file);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
        }
    }
}

/// <summary>Un GET avec réessais, commun à TMDB, MusicBrainz et Wikipédia : 429 et pannes serveur (5xx) se réessaient, les autres échecs sont définitifs.</summary>
public static class WebFetch
{
    private const int MaxRetryWait = 30;

    private static readonly HttpClient Client = new(new SocketsHttpHandler { AllowAutoRedirect = true, AutomaticDecompression = DecompressionMethods.None }) { Timeout = Timeout.InfiniteTimeSpan };

    /// <summary>Un échec HTTP que le serveur a rendu.</summary>
    public sealed record Refusal(int Code, string Reason);

    /// <summary>(octets, taille annoncée) de `url`. `refuse` rend l'exception d'un échec définitif ; `fail` celle des tentatives épuisées ; `beforeAttempt` espace les requêtes (MusicBrainz).</summary>
    public static (byte[] Body, long? Length) Fetch(HubConfig config, string url, Dictionary<string, string> headers, int attempts, Func<Refusal, Exception> refuse, Func<string, Exception> fail, int timeoutSeconds = 30, double backoffBase = 1, Action? beforeAttempt = null)
    {
        for (int attempt = 1; ; attempt++)
        {
            beforeAttempt?.Invoke();
            double? wait = null;
            string failure;

            try
            {
                using var request = new HttpRequestMessage(HttpMethod.Get, Target(config, url));

                foreach ((string name, string value) in headers)
                    request.Headers.TryAddWithoutValidation(name, value);

                using var cancel = new CancellationTokenSource(TimeSpan.FromSeconds(timeoutSeconds));
                using HttpResponseMessage response = Client.Send(request, HttpCompletionOption.ResponseContentRead, cancel.Token);
                int code = (int)response.StatusCode;

                if (code < 400)
                    return (response.Content.ReadAsByteArrayAsync(cancel.Token).GetAwaiter().GetResult(), response.Content.Headers.ContentLength);

                string reason = response.ReasonPhrase ?? string.Empty;

                if (code != 429 && code < 500)
                    throw refuse(new Refusal(code, reason));

                failure = $"HTTP Error {code}: {reason}";
                wait = RetryAfter(response);
            }
            catch (HttpRequestException e)
            {
                failure = Failure(e);
            }
            catch (OperationCanceledException)
            {
                failure = "The read operation timed out";
            }
            catch (IOException e)
            {
                failure = e.Message;
            }

            if (attempt == attempts)
                throw fail(failure);

            Thread.Sleep(TimeSpan.FromSeconds(wait ?? backoffBase * Math.Pow(2, attempt - 1) + Random.Shared.NextDouble() * 0.5));
        }
    }

    /// <summary>Le texte d'une panne sous HTTP tel que l'écrit urllib, comme « HTTP Error » et « The read operation timed out » plus haut : la connexion refusée ou impossible « <urlopen error [WinError 10061] …> »
    /// (« [Errno 111] … » hors Windows), la connexion coupée avant l'en-tête de la réponse « Remote end closed connection without response ». Sinon, le message de .NET.</summary>
    internal static string Failure(HttpRequestException e)
    {
        if (e.HttpRequestError == HttpRequestError.ResponseEnded)
            return "Remote end closed connection without response";

        if (e.InnerException is not SocketException socket)
            return e.Message;

        // Un nom introuvable : les codes et les textes de getaddrinfo, que .NET traduit autrement.
        string? unresolved = (OperatingSystem.IsWindows(), socket.SocketErrorCode) switch
        {
            (true, SocketError.HostNotFound or SocketError.TryAgain or SocketError.NoData) => $"[Errno {socket.NativeErrorCode}] getaddrinfo failed",
            (false, SocketError.HostNotFound) => "[Errno -2] Name or service not known",
            (false, SocketError.TryAgain) => "[Errno -3] Temporary failure in name resolution",
            (false, SocketError.NoData) => "[Errno -5] No address associated with hostname",
            _ => null,
        };

        return unresolved is not null
            ? $"<urlopen error {unresolved}>"
            : $"<urlopen error [{(OperatingSystem.IsWindows() ? "WinError" : "Errno")} {socket.NativeErrorCode}] {socket.Message.TrimEnd().TrimEnd('.')}>";
    }

    /// <summary>Le délai que le serveur demande dans Retry-After, plafonné à 30 secondes.</summary>
    private static double? RetryAfter(HttpResponseMessage response) => response.Headers.TryGetValues("Retry-After", out IEnumerable<string>? values) && values.FirstOrDefault() is string text && text.Trim() is { Length: > 0 } trimmed && trimmed.All(char.IsDigit) && int.TryParse(trimmed, NumberStyles.None, CultureInfo.InvariantCulture, out int seconds) ? Math.Min(seconds, MaxRetryWait) : null;

    /// <summary>L'adresse appelée : la vraie, ou celle du faux service des bancs d'essai (/&lt;hôte&gt;/&lt;chemin&gt;).</summary>
    private static Uri Target(HubConfig config, string url)
    {
        var real = new Uri(url);

        return config.WebFake is Uri fake ? new Uri($"{fake.GetLeftPart(UriPartial.Authority)}/{real.Host}{real.PathAndQuery}") : real;
    }
}

/// <summary>Le client de l'API TMDB v3 : clé v3 en paramètre ou jeton v4 en Bearer, réponses gardées dans HUB_DATA/tmdb-cache sauf sans `cached` (la clé de cache ne retient jamais la clé d'API).</summary>
public sealed class Tmdb(HubConfig config, bool read, bool cached = true, int timeout = 30, int attempts = 3)
{
    public const string ImageBase = "https://image.tmdb.org/t/p/";
    private const string Api = "https://api.themoviedb.org/3";
    private const string UserAgent = "media_hub/1.0";
    private const string Language = "fr-FR";

    private readonly WebCache? _cache = cached ? new(Path.Combine(config.Data, "tmdb-cache"), read) : null;

    /// <summary>(client, dossier des affiches) ; le dossier des affiches est créé. InvalidOperationException sans clé.</summary>
    public static (Tmdb Client, string Posters) Open(HubConfig config, bool read = true)
    {
        if (config.TmdbKey.Length == 0)
            throw new InvalidOperationException("Pas de clé TMDB : renseigne TMDB_KEY (variable d'environnement, ou .env dans media_library).");

        string posters = Path.Combine(config.Data, "tmdb");
        Directory.CreateDirectory(posters);

        return (new Tmdb(config, read), posters);
    }

    /// <summary>GET sur un endpoint de l'API, décodé en JSON ; WebError pour un échec ponctuel, TmdbAuthError pour une clé refusée.</summary>
    public JsonNode? Get(string endpoint, string? language = null)
    {
        string lang = language ?? Language;
        string key = $"{lang}:{endpoint}";

        if (_cache?.Get(key) is JsonNode kept)
            return kept;

        string url = $"{Api}/{endpoint}";
        string separator = url.Contains('?') ? "&" : "?";
        Dictionary<string, string> headers = new() { ["User-Agent"] = UserAgent, ["Accept"] = "application/json" };

        if (config.TmdbKey.StartsWith("ey", StringComparison.Ordinal) && config.TmdbKey.Count(x => x == '.') == 2)
        {
            headers["Authorization"] = $"Bearer {config.TmdbKey}";
            url += $"{separator}language={lang}";
        }
        else
        {
            url += $"{separator}api_key={config.TmdbKey}&language={lang}";
        }

        (byte[] body, _) = Request(url, headers);
        JsonNode? data = Decode(body, "réponse TMDB illisible");
        _cache?.Put(key, data);

        return data;
    }

    public JsonNode? Series(string showId) => Get($"tv/{showId}");

    public JsonNode? Season(string showId, string number) => Get($"tv/{showId}/season/{number}");

    public JsonNode? AggregateCredits(string showId) => Get($"tv/{showId}/aggregate_credits");

    public JsonArray SearchTv(string name, string? year = null) => Get($"search/tv?query={Quote(name, "/")}" + (year is { Length: > 0 } ? $"&first_air_date_year={year}" : string.Empty)) is JsonObject found && found["results"] is JsonArray results ? results : [];

    /// <summary>Les octets d'une image TMDB ; un flux plus court que sa taille annoncée est une erreur.</summary>
    public byte[] Image(string imagePath, string size)
    {
        (byte[] body, long? length) = Request($"{ImageBase}{size}{imagePath}", new() { ["User-Agent"] = UserAgent });

        return length is long announced && body.Length != announced ? throw new WebError($"téléchargement incomplet ({body.Length}/{announced} octets)") : body;
    }

    private (byte[], long?) Request(string url, Dictionary<string, string> headers) => WebFetch.Fetch(config, url, headers, attempts, Refuse, x => new WebError(x), timeout);

    private static Exception Refuse(WebFetch.Refusal refusal) => refusal.Code switch
    {
        401 or 403 => new TmdbAuthError($"clé TMDB refusée par l'API (HTTP {refusal.Code}). Vérifie la ligne TMDB_KEY=... de ton fichier .env."),
        404 => new WebError("introuvable sur TMDB (HTTP 404)", 404),
        _ => new WebError($"HTTP {refusal.Code} {refusal.Reason}", refusal.Code)
    };

    /// <summary>Le JSON d'une réponse ; WebError s'il ne se lit pas.</summary>
    public static JsonNode? Decode(byte[] body, string what)
    {
        try
        {
            string text = new UTF8Encoding(false, true).GetString(body);

            return JsonNode.Parse(text.TrimStart('﻿'), new JsonNodeOptions { PropertyNameCaseInsensitive = false }, new System.Text.Json.JsonDocumentOptions { AllowTrailingCommas = false });
        }
        catch (Exception e) when (e is System.Text.Json.JsonException or DecoderFallbackException or ArgumentException)
        {
            throw new WebError($"{what} : {e.Message}");
        }
    }

    /// <summary>Le texte encodé pour une adresse comme le fait urllib.parse.quote : tout sauf les lettres, chiffres, « _.-~ » et `safe`.</summary>
    public static string Quote(string text, string safe = "")
    {
        StringBuilder found = new();

        foreach (byte b in Encoding.UTF8.GetBytes(text))
        {
            char c = (char)b;

            if (b < 128 && (char.IsAsciiLetterOrDigit(c) || "_.-~".Contains(c) || safe.Contains(c)))
                found.Append(c);
            else
                found.Append('%').Append(b.ToString("X2", CultureInfo.InvariantCulture));
        }

        return found.ToString();
    }
}

/// <summary>Le client de MusicBrainz (et des sites qu'il désigne : Wikidata, Wikipédia) : un User-Agent qui dit qui appelle, au plus une requête par seconde à l'API, réponses gardées dans HUB_DATA/musicbrainz-cache.</summary>
public sealed class MusicBrainz(HubConfig config, int timeout = 30, int attempts = 4)
{
    public const string UserAgent = "media_hub/1.0 ( https://github.com/arthur-lagenebre/media_hub )";
    private const string Api = "https://musicbrainz.org/ws/2";
    private const double Interval = 1.1;

    private readonly WebCache _cache = new(Path.Combine(config.Data, "musicbrainz-cache"), true);
    private long? _lastStart;

    public static string ArtistUrl(string mbid) => $"https://musicbrainz.org/artist/{mbid}";

    /// <summary>GET sur un endpoint de l'API, décodé en JSON ; WebError si le réseau ou le serveur ne répond pas.</summary>
    public JsonNode? Get(string endpoint)
    {
        if (_cache.Get(endpoint) is JsonNode kept)
            return kept;

        string separator = endpoint.Contains('?') ? "&" : "?";
        JsonNode? data = Tmdb.Decode(Request($"{Api}/{endpoint}{separator}fmt=json", true), "réponse MusicBrainz illisible");
        _cache.Put(endpoint, data);

        return data;
    }

    /// <summary>Le JSON d'un autre site (Wikidata, Wikipédia) : mêmes réessais, même cache, sans la cadence de MusicBrainz.</summary>
    public JsonNode? External(string url)
    {
        if (_cache.Get(url) is JsonNode kept)
            return kept;

        JsonNode? data = Tmdb.Decode(Request(url, false), "réponse illisible");
        _cache.Put(url, data);

        return data;
    }

    public JsonNode? Artist(string mbid) => Get($"artist/{mbid}?inc=url-rels+artist-rels+genres");

    /// <summary>Les artistes dont le nom (ou un alias) est `name`, du plus au moins pertinent.</summary>
    public JsonArray SearchArtists(string name, int limit = 10)
    {
        string safe = name.Replace("\\", " ").Replace("\"", " ");

        return Get($"artist/?query={Tmdb.Quote($"artist:\"{safe}\" OR alias:\"{safe}\"")}&limit={limit}") is JsonObject found && found["artists"] is JsonArray artists ? artists : [];
    }

    private byte[] Request(string url, bool throttle) => WebFetch.Fetch(config, url, new() { ["User-Agent"] = UserAgent, ["Accept"] = "application/json" }, attempts, Refuse, x => new WebError(x), timeout, 2, throttle ? WaitTurn : null).Body;

    private static Exception Refuse(WebFetch.Refusal refusal) => refusal.Code == 404 ? new WebError("introuvable (HTTP 404)", 404) : new WebError($"HTTP {refusal.Code} {refusal.Reason}", refusal.Code);

    /// <summary>Espace les requêtes à l'API de 1,1 s ; une réponse du cache ne passe pas par ici.</summary>
    private void WaitTurn()
    {
        if (_lastStart is long last && Stopwatch.GetElapsedTime(last).TotalSeconds is double elapsed && elapsed < Interval)
            Thread.Sleep(TimeSpan.FromSeconds(Interval - elapsed));

        _lastStart = Stopwatch.GetTimestamp();
    }
}
