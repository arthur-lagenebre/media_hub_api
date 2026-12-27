using System.Text.Json;
using System.Text.Json.Serialization;
using MediaHub.Contract;
using MediaHub.Data;
using Microsoft.Data.Sqlite;

namespace MediaHub.Catalog;

/// <summary>Les adresses retirées de la fiche et les liens ajoutés, tels que `artistlinks:` les garde.</summary>
public sealed record LinkEdits(List<string> Removed, List<Link> Added)
{
    public static LinkEdits None => new([], []);
}

public sealed record BandMember(string Name, [Shapes(typeof(IReadOnlyList<string>))] JsonElement Roles, string Period, bool Former);

/// <summary>Ce que MusicBrainz, Wikipédia et l'administrateur disent d'un artiste. `Summary` n'y est que corrigé ; `Wiki` est alors null, le texte n'étant plus le sien.</summary>
public sealed record ArtistSheet(string Facts, string Country, string Active, string Disambiguation, [Shapes(typeof(WikiExtract))] JsonElement? Wiki, IReadOnlyList<BandMember> Members, IReadOnlyList<Link> Links)
{
    private static readonly Dictionary<string, string> Types = new() { ["Group"] = "Groupe", ["Person"] = "Artiste solo", ["Orchestra"] = "Orchestre", ["Choir"] = "Chœur", ["Character"] = "Personnage" };

    /// <summary>Les seuls liens de MusicBrainz que la fiche montre, dans cet ordre.</summary>
    private static readonly string[] WantedLinks = ["Site officiel", "Bandcamp", "SoundCloud", "YouTube"];

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? Summary { get; init; }

    /// <summary>La fiche d'un artiste, ou null quand on n'en sait rien : `kept` est la fiche MusicBrainz gardée, `mbid` son identifiant.</summary>
    public static ArtistSheet? Build(SqliteConnection connection, (string Mbid, JsonElement Info)? kept, ArtistCorrections corrections, bool inFrench)
    {
        if (kept is null && corrections is { Summary: null, Country: null, Active: null })
            return null;

        JsonElement info = kept?.Info ?? default;
        string area = info.Text("area");
        string country = corrections.Country is { Length: > 0 } fixedCountry ? fixedCountry : inFrench ? Countries.French(area) : area;
        string active = corrections.Active is { Length: > 0 } fixedActive ? fixedActive : Lifespan(info);
        string facts = string.Join(" · ", new[] { Types.GetValueOrDefault(info.Text("type"), string.Empty), country, active }.Where(x => x.Length > 0));
        List<BandMember> members = [.. info.Get("members").Items().Select(x => new BandMember(x.Text("name"), x.Get("roles") is { ValueKind: JsonValueKind.Array } roles ? roles : JsonRead.Parse("[]"), Period(x), x.Get("ended").IsSet()))];
        JsonElement? wiki = corrections.Summary is null && info.Get("wiki") is { ValueKind: JsonValueKind.Object } found ? found : null;

        return new ArtistSheet(facts, country, active, info.Text("disambiguation"), wiki, members, LinksOf(info, kept?.Mbid, kept is { } sheet ? EditsOf(connection, sheet.Mbid) : LinkEdits.None)) { Summary = corrections.Summary };
    }

    /// <summary>Les liens que l'administrateur a retirés ou ajoutés à la fiche `mbid` ; vides s'il n'y a rien, ou si ce qui est gardé est abîmé.</summary>
    public static LinkEdits EditsOf(SqliteConnection connection, string mbid)
    {
        JsonElement kept = connection.GetElement($"artistlinks:{mbid}");

        return new([.. kept.Get("removed").Items().Select(x => x.Str()).OfType<string>()], [.. kept.Get("added").Items().Where(x => x.Get("url").Str() is not null).Select(x => new Link(x.Get("label").Loose(), x.Text("url")))]);
    }

    /// <summary>Les liens de MusicBrainz, ceux que l'administrateur a ajoutés, Wikipédia et MusicBrainz, sans ceux qu'il a retirés, chaque adresse une fois.</summary>
    public static List<Link> LinksOf(JsonElement info, string? mbid, LinkEdits edits)
    {
        HashSet<string> removed = [.. edits.Removed];
        List<Link> known = [.. info.Get("links").Items().Select(x => new Link(x.Text("label"), x.Text("url")))];
        List<Link> links = [.. WantedLinks.Select(x => known.Find(y => y.Label == x)).OfType<Link>()];
        links.AddRange(edits.Added);

        if (info.Get("wiki").Text("url") is { Length: > 0 } wiki)
            links.Add(new Link("Wikipédia", wiki));

        if (mbid is not null)
            links.Add(new Link("MusicBrainz", Urls.MusicBrainzArtist(mbid)));

        return [.. links.Where(x => !removed.Contains(x.Url)).DistinctBy(x => x.Url)];
    }

    private static string Lifespan(JsonElement info) => (info.Get("begin").Loose(), info.Get("end").Loose()) switch
    {
        ({ Length: > 0 } begin, { Length: > 0 } end) => $"{begin} – {end}",
        ({ Length: > 0 } begin, _) when info.Get("ended").IsSet() => $"{begin} – ?",
        ({ Length: > 0 } begin, _) => info.Text("type") == "Person" ? $"né en {begin}" : $"depuis {begin}",
        (_, { Length: > 0 } end) => $"jusqu'en {end}",
        _ => string.Empty
    };

    private static string Period(JsonElement member) => (member.Get("begin").Loose(), member.Get("end").Loose()) switch
    {
        ({ Length: > 0 } begin, { Length: > 0 } end) => begin == end ? begin : $"{begin} – {end}",
        ({ Length: > 0 } begin, _) => member.Get("ended").IsSet() ? $"{begin} – ?" : $"depuis {begin}",
        (_, { Length: > 0 } end) => $"jusqu'en {end}",
        _ => string.Empty
    };
}
