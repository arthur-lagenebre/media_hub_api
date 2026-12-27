using System.Globalization;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using MediaHub.Catalog;
using MediaHub.Data;
using MediaHub.Scan;
using Microsoft.Data.Sqlite;

namespace MediaHub.Enrich;

/// <summary>Ce que MusicBrainz et Wikipédia savent d'un artiste (type, pays, dates, membres, liens, résumé), gardé sous `artist:&lt;mbid&gt;` et refait au bout d'un mois. Aucune photo n'est téléchargée.</summary>
public static partial class Artists
{
    public const int SheetVersion = 2;
    private const int StaleDays = 30;
    private const int MaxMembers = 40;
    private const int MaxLinks = 8;
    private const int MaxExtract = 900;

    private static readonly string[] Languages = ["fr", "en"];
    private static readonly string[] Groups = ["Group", "Orchestra", "Choir"];
    private static readonly string[] LinkTypes = ["official homepage", "bandcamp", "social network", "youtube", "soundcloud", "streaming", "free streaming"];
    private static readonly Dictionary<string, string> LinkLabels = new() { ["official homepage"] = "Site officiel", ["bandcamp"] = "Bandcamp", ["youtube"] = "YouTube", ["soundcloud"] = "SoundCloud" };
    private static readonly string[] WantedLinks = ["Site officiel", "Bandcamp", "SoundCloud", "YouTube"];
    private static readonly Dictionary<string, string> Types = new() { ["Group"] = "Groupe", ["Person"] = "Artiste solo", ["Orchestra"] = "Orchestre", ["Choir"] = "Chœur", ["Character"] = "Personnage" };

    /// <summary>La fiche de chaque artiste de la bibliothèque qui porte un identifiant MusicBrainz, et de chaque fiche choisie dans le hub ; une fiche de moins de 30 jours n'est pas redemandée, sauf `force`.</summary>
    public static JsonObject EnrichAll(HubConfig config, Database db, MediaLibrary library, Action<string> log, bool force)
    {
        var mb = new MusicBrainz(config);
        using SqliteConnection connection = db.Open();
        Dictionary<string, string> artists = [];

        foreach ((string group, string meta) in connection.Query("SELECT grp, meta FROM items WHERE lib=@1 AND type='album'", x => (x.Text("grp"), x.Text("meta")), library.Id))
            foreach ((string name, string mbid) in Credited(group, JsonNode.Parse(meta)))
                artists.TryAdd(mbid, name);

        foreach (string mbid in Corrections.OfLibrary(connection, library.Id).Values.Select(x => x.Mbid).OfType<string>())
            artists.TryAdd(mbid, mbid);

        int done = 0, failed = 0;

        foreach ((string mbid, string name) in artists.OrderBy(x => CaseFolding.Fold(x.Value), ScanText.CodePointOrder))
        {
            if (!force && IsFresh(connection.GetValue($"artist:{mbid}")))
                continue;

            JsonObject info;

            try
            {
                info = Fetch(mb, mbid);
            }
            catch (WebError e)
            {
                log($"  {name} : {e.Message}");
                failed++;

                continue;
            }

            Keep(connection, mbid, info);
            done++;
            log($"  {name} : {(Facts(info) is { Length: > 0 } facts ? facts : "fiche vide")}");
        }

        return new JsonObject { ["enriched"] = done, ["failed"] = failed };
    }

    /// <summary>La fiche `mbid` demandée à MusicBrainz et gardée, quand l'administrateur la choisit ; WebError si MusicBrainz ne répond pas ou ne la connaît pas, rien n'est alors gardé.</summary>
    public static void Choose(HubConfig config, SqliteConnection connection, string mbid) => Keep(connection, mbid, Fetch(new MusicBrainz(config), mbid));

    private static void Keep(SqliteConnection connection, string mbid, JsonObject info) => connection.SetValue($"artist:{mbid}", new JsonObject { ["fetched"] = DateTime.Now.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture), ["info"] = info });

    /// <summary>(nom, mbid) des artistes d'un album qui portent un identifiant MusicBrainz : chaque crédité, ou l'artiste de l'album sans crédits.</summary>
    private static IEnumerable<(string, string)> Credited(string group, JsonNode? meta)
    {
        IEnumerable<JsonNode?> credits = Values.Truthy(meta.Field("credits")) ? meta.Field("credits").List() : [new JsonObject { ["name"] = group, ["id"] = meta.Field("artist_id")?.DeepClone(), ["mbid"] = meta.Field("artist_mbid")?.DeepClone() }];

        return credits.Where(x => Values.Truthy(x.Field("mbid"))).Select(x => (Values.Show(x.Field("name")), Values.Show(x.Field("mbid"))));
    }

    private static bool IsFresh(JsonNode? kept) => Values.Truthy(kept) && !IsStale(kept) && kept.Field("info").Field("sheet").Integer() == SheetVersion;

    private static bool IsStale(JsonNode? kept) => kept.Field("fetched").Str() is not string fetched || !DateOnly.TryParseExact(fetched, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out DateOnly day) || DateOnly.FromDateTime(DateTime.Now).DayNumber - day.DayNumber > StaleDays;

    /// <summary>Sa fiche MusicBrainz, puis son résumé Wikipédia, ses liens limités à ceux que la fiche montre.</summary>
    private static JsonObject Fetch(MusicBrainz mb, string mbid)
    {
        JsonNode? data = mb.Artist(mbid);
        JsonObject info = Parse(data);
        (string qid, (string, string)? direct) = WikiSources(data);

        foreach ((string lang, string title) in Articles(mb, qid, direct))
        {
            info["wiki"] = Summary(mb, lang, title);

            if (info["wiki"] is not null)
                break;
        }

        info["links"] = WantedFrom(mb.Artist(mbid));
        info["sheet"] = SheetVersion;

        return info;
    }

    private static JsonObject Parse(JsonNode? data)
    {
        JsonNode? life = data.Field("life-span");
        (string begin, string end, bool ended) = Span(life.Field("begin"), life.Field("end"), life.Field("ended"));
        string kind = data.Field("type").TextOr();

        return new JsonObject
        {
            ["type"] = kind, ["area"] = data.Field("area").Field("name").TextOr(), ["begin"] = begin, ["end"] = end, ["ended"] = ended, ["disambiguation"] = data.Field("disambiguation").TextOr(),
            ["members"] = Groups.Contains(kind) ? Members(data) : [], ["links"] = Links(data), ["wiki"] = null
        };
    }

    private static (string, string, bool) Span(JsonNode? begin, JsonNode? end, JsonNode? ended) => (Year(begin.Str()), Year(end.Str()), Values.Truthy(ended));

    private static string Year(string? text) => YearForm().Match(text ?? string.Empty) is { Success: true } found ? found.Value : string.Empty;

    /// <summary>Les liens que l'artiste tient lui-même, le site officiel d'abord, 8 au plus.</summary>
    private static JsonArray Links(JsonNode? data)
    {
        List<(string Label, string Url, int Rank)> found = [];

        foreach (JsonNode? relation in data.Field("relations").List())
        {
            string kind = relation.Field("type").Str() ?? string.Empty;
            string url = WebAddress.Web(relation.Field("url").Field("resource").Str());

            if (LinkTypes.Contains(kind) && url.Length > 0 && found.All(x => x.Url != url))
                found.Add((LinkLabels.GetValueOrDefault(kind) ?? WebAddress.HostLabel(url), url, Array.IndexOf(LinkTypes, kind)));
        }

        return new JsonArray([.. found.OrderBy(x => x.Rank).Take(MaxLinks).Select(x => (JsonNode)new JsonObject { ["label"] = x.Label, ["url"] = x.Url })]);
    }

    /// <summary>Les liens d'une fiche brute ramenés à ceux que la fiche montre, un par libellé, dans cet ordre.</summary>
    private static JsonArray WantedFrom(JsonNode? data)
    {
        Dictionary<string, JsonObject> first = [];

        foreach (JsonNode? relation in data.Field("relations").List())
        {
            string url = relation.Field("url").Field("resource").TextOr();
            string kind = relation.Field("type").Str() ?? string.Empty;

            if (LinkTypes.Contains(kind) && WebAddress.Web(url).Length > 0 && (LinkLabels.GetValueOrDefault(kind) ?? WebAddress.HostLabel(url)) is string label && WantedLinks.Contains(label))
                first.TryAdd(label, new JsonObject { ["label"] = label, ["url"] = url });
        }

        return new JsonArray([.. WantedLinks.Where(first.ContainsKey).Select(x => (JsonNode)first[x])]);
    }

    /// <summary>Les membres d'un groupe, les actuels d'abord ; un musicien parti puis revenu n'a qu'une ligne.</summary>
    private static JsonArray Members(JsonNode? data)
    {
        Dictionary<string, (string Name, string Mbid, string Begin, string End, bool Ended, List<string> Roles)> found = [];

        foreach (JsonNode? relation in data.Field("relations").List())
        {
            JsonNode? who = relation.Field("artist");

            if (relation.Field("type").Str() != "member of band" || relation.Field("direction").Str() != "backward" || !Values.Truthy(who.Field("id")))
                continue;

            (string begin, string end, bool ended) = Span(relation.Field("begin"), relation.Field("end"), relation.Field("ended"));
            List<string> roles = [.. relation.Field("attributes").List().Where(Values.Truthy).Select(Values.Show).Where(x => x != "original")];
            string id = Values.Show(who.Field("id"));

            if (!found.TryGetValue(id, out (string Name, string Mbid, string Begin, string End, bool Ended, List<string> Roles) entry))
            {
                found[id] = (who.Field("name").TextOr(), id, begin, end, ended, roles);

                continue;
            }

            string earliest = new[] { entry.Begin, begin }.Where(x => x.Length > 0).Order(ScanText.CodePointOrder).FirstOrDefault() ?? string.Empty;
            bool stillEnded = entry.Ended && ended;
            string latest = !stillEnded ? string.Empty : ScanText.CodePointOrder.Compare(entry.End, end) >= 0 ? entry.End : end;
            entry.Roles.AddRange(roles.Where(x => !entry.Roles.Contains(x)));
            found[id] = (entry.Name, entry.Mbid, earliest, latest, stillEnded, entry.Roles);
        }

        return new JsonArray([.. found.Values.OrderBy(x => x.Ended).ThenBy(x => x.Begin.Length > 0 ? x.Begin : "9999", ScanText.CodePointOrder).ThenBy(x => CaseFolding.Fold(x.Name), ScanText.CodePointOrder).Take(MaxMembers)
                                             .Select(x => (JsonNode)new JsonObject { ["name"] = x.Name, ["mbid"] = x.Mbid, ["begin"] = x.Begin, ["end"] = x.End, ["ended"] = x.Ended, ["roles"] = new JsonArray([.. x.Roles.Select(y => (JsonNode)y)]) })]);
    }

    /// <summary>(identifiant Wikidata, (langue, titre) d'un article désigné directement) d'après les relations d'URL.</summary>
    private static (string, (string, string)?) WikiSources(JsonNode? data)
    {
        (string qid, (string, string)? direct) = (string.Empty, null);

        foreach (JsonNode? relation in data.Field("relations").List())
        {
            string url = relation.Field("url").Field("resource").TextOr();
            string kind = relation.Field("type").Str() ?? string.Empty;

            if (kind == "wikidata" && WikidataId().Match(url) is { Success: true } id)
                qid = id.Groups[1].Value;
            else if (kind == "wikipedia" && WikipediaPage().Match(url) is { Success: true } page)
                direct = (page.Groups[1].Value, Unquote(page.Groups[2].Value).Replace("_", " "));
        }

        return (qid, direct);
    }

    /// <summary>[(langue, titre)] des articles possibles, le français d'abord : ceux que Wikidata connaît, puis celui que MusicBrainz désigne.</summary>
    private static List<(string, string)> Articles(MusicBrainz mb, string qid, (string Lang, string Title)? direct)
    {
        List<(string Lang, string Title)> found = [];

        if (qid.Length > 0)
        {
            JsonNode? entities;

            try
            {
                entities = mb.External($"https://www.wikidata.org/wiki/Special:EntityData/{qid}.json").Field("entities");
            }
            catch (WebError e) when (e.Code == 404)
            {
                entities = null;
            }

            JsonNode? sitelinks = (entities as JsonObject)?.Select(x => x.Value).FirstOrDefault().Field("sitelinks");
            found = [.. Languages.Where(x => Values.Truthy(sitelinks.Field($"{x}wiki").Field("title"))).Select(x => (x, Values.Show(sitelinks.Field($"{x}wiki").Field("title"))))];
        }

        if (direct is (string lang, string title) && found.All(x => x.Lang != lang))
            found.Add((lang, title));

        return found;
    }

    /// <summary>{"lang", "title", "url", "extract"} d'un article, ou null s'il n'existe pas, renvoie à une page d'homonymes ou n'a pas de texte.</summary>
    private static JsonObject? Summary(MusicBrainz mb, string lang, string title)
    {
        JsonNode? data;
        string page = Tmdb.Quote(title.Replace(" ", "_"));

        try
        {
            data = mb.External($"https://{lang}.wikipedia.org/api/rest_v1/page/summary/{page}");
        }
        catch (WebError e) when (e.Code == 404)
        {
            return null;
        }

        string extract = Shorten(data.Field("extract").Str() ?? string.Empty);

        if (extract.Length == 0 || data.Field("type").Str() == "disambiguation")
            return null;

        string url = WebAddress.Web(data.Field("content_urls").Field("desktop").Field("page").Str()) is { Length: > 0 } web ? web : $"https://{lang}.wikipedia.org/wiki/{page}";

        return new JsonObject { ["lang"] = lang, ["title"] = data.Field("title").Str() is { Length: > 0 } named ? named : title, ["url"] = url, ["extract"] = extract };
    }

    /// <summary>Le résumé coupé à la fin d'une phrase quand il dépasse 900 caractères.</summary>
    private static string Shorten(string text)
    {
        string[] runes = [.. string.Join(" ", ScanText.Words(text)).EnumerateRunes().Select(x => x.ToString())];

        if (runes.Length <= MaxExtract)
            return string.Concat(runes);

        string cut = string.Concat(runes.Take(MaxExtract));
        int[] ends = [.. new[] { ". ", "! ", "? " }.Select(x => LastIndex(runes, MaxExtract, x[0]))];
        int end = ends.Max();

        return end > MaxExtract / 2 ? string.Concat(runes.Take(end + 1)) : cut.TrimEnd(' ') + "…";
    }

    /// <summary>La dernière place, parmi les `limit` premiers caractères, d'un `mark` suivi d'une espace ; -1 sinon.</summary>
    private static int LastIndex(string[] runes, int limit, char mark)
    {
        for (int i = limit - 2; i >= 0; i--)
            if (runes[i] == mark.ToString() && runes[i + 1] == " ")
                return i;

        return -1;
    }

    /// <summary>'Groupe · France · 1993 – 2021'.</summary>
    private static string Facts(JsonObject info)
    {
        string kind = info["type"].Str() ?? string.Empty;

        return string.Join(" · ", new[] { Types.GetValueOrDefault(kind, string.Empty), info["area"].TextOr(), Lifespan(info) }.Where(x => x.Length > 0));
    }

    private static string Lifespan(JsonObject info)
    {
        (string begin, string end, bool ended) = (info["begin"].TextOr(), info["end"].TextOr(), Values.Truthy(info["ended"]));

        return (begin.Length > 0, end.Length > 0) switch
        {
            (true, true) => $"{begin} – {end}",
            (true, _) when ended => $"{begin} – ?",
            (true, _) => info["type"].Str() == "Person" ? $"né en {begin}" : $"depuis {begin}",
            (_, true) => $"jusqu'en {end}",
            _ => string.Empty
        };
    }

    /// <summary>urllib.parse.unquote : les %XX décodés en UTF-8, une suite invalide remplacée par U+FFFD.</summary>
    private static string Unquote(string text)
    {
        if (!text.Contains('%'))
            return text;

        StringBuilder found = new();
        List<byte> pending = [];

        for (int i = 0; i < text.Length; i++)
        {
            if (text[i] == '%' && i + 2 < text.Length && Uri.IsHexDigit(text[i + 1]) && Uri.IsHexDigit(text[i + 2]))
            {
                pending.Add(Convert.ToByte(text.Substring(i + 1, 2), 16));
                i += 2;

                continue;
            }

            Flush();
            found.Append(text[i]);
        }

        Flush();

        return found.ToString();

        void Flush()
        {
            if (pending.Count > 0)
                found.Append(Encoding.UTF8.GetString([.. pending]));

            pending.Clear();
        }
    }

    [GeneratedRegex(@"\A\d{4}")]
    private static partial Regex YearForm();

    [GeneratedRegex(@"/(Q\d+)\z")]
    private static partial Regex WikidataId();

    [GeneratedRegex(@"\Ahttps?://([a-z-]+)\.wikipedia\.org/wiki/([^?#]+)")]
    private static partial Regex WikipediaPage();
}
