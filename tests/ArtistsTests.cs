using System.Text.Json.Nodes;
using MediaHub.Data;
using MediaHub.Enrich;
using MediaHub.Scan;
using Microsoft.Data.Sqlite;

namespace MediaHub.Tests;

/// <summary>Les fiches d'artistes, d'après de faux MusicBrainz, Wikidata et Wikipédia.</summary>
public sealed class ArtistsTests : IAsyncLifetime
{
    private EnrichBench _bench = null!;

    public async ValueTask InitializeAsync() => _bench = await EnrichBench.StartAsync();

    public ValueTask DisposeAsync() => _bench.DisposeAsync();

    // ---- une fiche

    [Fact]
    public void AGroupIsDescribed()
    {
        Artist("""
            "type": "Group", "area": {"name": "France"}, "life-span": {"begin": "1993-05", "end": "2021-02-22", "ended": true}, "disambiguation": "le duo", "relations": [
              {"type": "social network", "url": {"resource": "https://facebook.com/x"}},
              {"type": "youtube", "url": {"resource": "https://youtube.com/1"}}, {"type": "youtube", "url": {"resource": "https://youtube.com/2"}},
              {"type": "free streaming", "url": {"resource": "https://soundcloud.com/x"}},
              {"type": "official homepage", "url": {"resource": "javascript://x"}}, {"type": "official homepage", "url": {"resource": "https://x.fr"}},
              {"type": "discogs", "url": {"resource": "https://discogs.com/x"}}, {"type": "youtube"}]
            """);
        JsonObject info = Choose();

        Assert.Equal(["type", "area", "begin", "end", "ended", "disambiguation", "members", "links", "wiki", "sheet"], info.Select(x => x.Key));
        Assert.Equal(("Group", "France", "1993", "2021", true, "le duo", null, 2), ((string)info["type"]!, (string)info["area"]!, (string)info["begin"]!, (string)info["end"]!, (bool)info["ended"]!, (string)info["disambiguation"]!, info["wiki"], (int)info["sheet"]!));
        Assert.Equal("Site officiel=https://x.fr SoundCloud=https://soundcloud.com/x YouTube=https://youtube.com/1", string.Join(' ', info["links"]!.AsArray().Select(x => $"{x!["label"]}={x["url"]}")));
        Assert.Equal(DateTime.Now.ToString("yyyy-MM-dd"), (string)_bench.Kept("artist:m1")!["fetched"]!);
    }

    [Fact]
    public void AnEmptySheetIsStillASheet()
    {
        Artist("\"life-span\": {\"begin\": \"vers 1990\"}");

        Assert.Equal("""{"type": "", "area": "", "begin": "", "end": "", "ended": false, "disambiguation": "", "members": [], "links": [], "wiki": null, "sheet": 2}""", StoredJson.Dump(Choose()));
    }

    /// <summary>« Un » est parti puis revenu ; « Deux » est parti deux fois ; « Trois » n'a pas de date ; les autres ne sont pas des membres.</summary>
    [Fact]
    public void MembersAreMergedAndSorted()
    {
        Artist("\"type\": \"Group\", \"relations\": [" + string.Join(',', new[]
        {
            Member("1", "Un", "1990", "1995", true, "\"guitar\", \"original\""), Member("1", "Un", "2000", "", false, "\"guitar\", \"vocals\""), Member("2", "Deux", "1995", "1999", true, ""), Member("2", "Deux", "1980", "1985", true, "\"drums\""), Member("3", "Trois", "", "", false, ""), Member("4", "quatre", "1990", "", false, ""),
            Member("5", "Cinq", "", "", false, "").Replace("backward", "forward"), Member("6", "Six", "", "", false, "").Replace("member of band", "founder"), Member("", "Sept", "", "", false, "")
        }) + "]");

        Assert.Equal(["quatre 1990- False []", "Un 1990- False [\"guitar\", \"vocals\"]", "Trois - False []", "Deux 1980-1999 True [\"drums\"]"], Choose()["members"]!.AsArray().Select(x => $"{x!["name"]} {x["begin"]}-{x["end"]} {x["ended"]!.GetValue<bool>()} {StoredJson.Dump(x["roles"])}"));

        static string Member(string id, string name, string begin, string end, bool ended, string roles) => $$"""{"type": "member of band", "direction": "backward", "artist": {"id": "{{id}}", "name": "{{name}}"}, "begin": "{{begin}}", "end": "{{end}}", "ended": {{(ended ? "true" : "false")}}, "attributes": [{{roles}}]}""";
    }

    [Fact]
    public void APersonHasNoMembersAndAGroupFortyAtMost()
    {
        string members = string.Join(',', Enumerable.Range(1, 41).Select(x => $$"""{"type": "member of band", "direction": "backward", "artist": {"id": "{{x}}", "name": "N"} }"""));
        Artist($"\"type\": \"Person\", \"relations\": [{members}]");
        Assert.Empty(Choose()["members"]!.AsArray());

        Directory.Delete(Path.Combine(_bench.Config.Data, "musicbrainz-cache"), true);
        Artist($"\"type\": \"Choir\", \"relations\": [{members}]");
        Assert.Equal(40, Choose()["members"]!.AsArray().Count);
    }

    // ---- Wikipédia

    [Fact]
    public void TheFrenchArticleComesFirst()
    {
        Artist(Relation("wikidata", "https://www.wikidata.org/wiki/Q5"));
        Wikidata("""{"enwiki": {"title": "Moi (band)"}, "frwiki": {"title": "Moi (groupe)"}}""");
        Summary("fr", "Moi_(groupe)", """{"title": "Moi", "extract": " Un   groupe. ", "content_urls": {"desktop": {"page": "https://fr.wikipedia.org/wiki/Moi"}}}""");

        Assert.Equal("""{"lang": "fr", "title": "Moi", "url": "https://fr.wikipedia.org/wiki/Moi", "extract": "Un groupe."}""", StoredJson.Dump(Choose()["wiki"]));
    }

    [Theory]
    [InlineData("""{"extract": "x", "type": "disambiguation"}""")]
    [InlineData("""{"extract": " "}""")]
    [InlineData(null)]
    public void AnotherLanguageReplacesAnArticleWithoutText(string? french)
    {
        Artist(Relation("wikidata", "https://www.wikidata.org/wiki/Q5"));
        Wikidata("""{"enwiki": {"title": "Me"}, "frwiki": {"title": "Moi"}, "dewiki": {"title": "Ich"}}""");
        Summary("en", "Me", """{"extract": "A band."}""");

        if (french is not null)
            Summary("fr", "Moi", french);

        Assert.Equal("""{"lang": "en", "title": "Me", "url": "https://en.wikipedia.org/wiki/Me", "extract": "A band."}""", StoredJson.Dump(Choose()["wiki"]));
    }

    [Fact]
    public void MusicBrainzMayNameTheArticle()
    {
        Artist(Relation("wikipedia", "https://fr.wikipedia.org/wiki/%C3%89t%C3%A9_100%25#haut") + ", " + "\"x\": 1");
        Summary("fr", "%C3%89t%C3%A9_100%25", """{"extract": "Un groupe."}""");

        Assert.Equal("Été 100%", (string)Choose()["wiki"]!["title"]!);
    }

    /// <summary>Wikidata inconnu : il reste l'article que MusicBrainz désigne.</summary>
    [Fact]
    public void AMissingWikidataPageIsIgnored()
    {
        Artist("\"relations\": [{\"type\": \"wikidata\", \"url\": {\"resource\": \"https://www.wikidata.org/wiki/Q5\"}}, {\"type\": \"wikipedia\", \"url\": {\"resource\": \"https://en.wikipedia.org/wiki/Me\"}}]");
        Summary("en", "Me", """{"extract": "A band."}""");

        Assert.Equal("Me", (string)Choose()["wiki"]!["title"]!);
    }

    [Theory]
    [InlineData(900, 0, 900, false)]
    [InlineData(901, 0, 901, true)]
    [InlineData(1000, 600, 601, false)]                     // coupé après la phrase
    [InlineData(1000, 451, 452, false)]
    [InlineData(1000, 450, 901, true)]                      // la phrase finit trop tôt
    [InlineData(1000, 899, 901, true)]                      // l'espace qui suit le point est au-delà
    public void ALongTextIsCutAtTheEndOfASentence(int length, int mark, int expected, bool isCut)
    {
        char[] text = new string('a', length).ToCharArray();

        if (mark > 0)
            (text[mark], text[mark + 1]) = ('!', ' ');

        Artist(Relation("wikipedia", "https://fr.wikipedia.org/wiki/Moi"));
        Summary("fr", "Moi", new JsonObject { ["extract"] = new string(text) }.ToJsonString());
        string extract = (string)Choose()["wiki"]!["extract"]!;

        Assert.Equal((expected, isCut), (extract.Length, extract.EndsWith('…')));
    }

    // ---- une bibliothèque

    [Fact]
    public void EveryArtistOfTheLibraryHasASheet()
    {
        _bench.Item("a", "musique", "album", """{"artist_id": "x", "artist_mbid": "m1"}""", "Zoé");
        _bench.Item("b", "musique", "album", """{"artist_id": "x", "artist_mbid": "m1"}""", "Zoé");
        _bench.Item("c", "musique", "album", """{"artist_mbid": "m9", "credits": [{"name": "Éric", "mbid": "m2"}, {"name": "Sans"}]}""", "Éric & Sans");
        _bench.Item("d", "musique", "album", "{}", "Sans");
        _bench.Item("e", "films", "movie", """{"artist_mbid": "m8"}""");
        _bench.Keep("artistedit:musique:y", """{"mbid": "0383dadf-2a4e-4d10-a46a-e9e041da8eb3"}""");
        Artist("\"type\": \"Person\", \"area\": {\"name\": \"France\"}, \"life-span\": {\"begin\": \"1990\"}");
        Artist("\"type\": \"\"", "0383dadf-2a4e-4d10-a46a-e9e041da8eb3");
        Assert.Equal("""{"enriched": 2, "failed": 1}""", StoredJson.Dump(All(false)));
        Assert.Equal(["  0383dadf-2a4e-4d10-a46a-e9e041da8eb3 : fiche vide", "  Zoé : Artiste solo · France · né en 1990", "  Éric : introuvable (HTTP 404)"], _bench.Log);
    }

    [Fact]
    public void ASheetIsAskedAgainAfterAMonth()
    {
        _bench.Item("a", "musique", "album", """{"artist_mbid": "m1"}""", "Moi");
        Artist("\"type\": \"\"");
        Assert.Equal((1, 0, 1), (Done(), Done(), Done(true)));

        Assert.Equal((0, 1), (Kept(30, "2"), Kept(31, "2")));
        Assert.Equal((1, 1), (Kept(1, "1"), Kept(1, "null")));
        _bench.Keep("artist:m1", """{"fetched": "hier", "info": {"sheet": 2}}""");
        Assert.Equal(1, Done());

        int Done(bool force = false) => (int)All(force)["enriched"]!;

        int Kept(int days, string sheet)
        {
            _bench.Keep("artist:m1", $$"""{"fetched": "{{DateTime.Now.AddDays(-days):yyyy-MM-dd}}", "info": {"sheet": {{sheet}}} }""");

            return Done();
        }
    }

    [Theory]
    [InlineData("\"type\": \"Group\", \"life-span\": {\"begin\": \"1990\", \"end\": \"2000\"}", "Groupe · 1990 – 2000")]
    [InlineData("\"type\": \"Orchestra\", \"life-span\": {\"begin\": \"1990\", \"ended\": true}", "Orchestre · 1990 – ?")]
    [InlineData("\"type\": \"Choir\", \"life-span\": {\"begin\": \"1990\"}", "Chœur · depuis 1990")]
    [InlineData("\"type\": \"Character\", \"life-span\": {\"end\": \"2000\"}", "Personnage · jusqu'en 2000")]
    public void TheLogSumsUpTheSheet(string sheet, string expected)
    {
        _bench.Item("a", "musique", "album", """{"artist_mbid": "m1"}""", "Moi");
        Artist(sheet);
        All(false);

        Assert.Equal($"  Moi : {expected}", _bench.Log.Single());
    }

    // ---- outils

    private void Artist(string fields, string mbid = "m1") => _bench.Web.Answer($"/musicbrainz.org/ws/2/artist/{mbid}", $"{{{fields}}}");

    private static string Relation(string type, string url) => $$""" "relations": [{"type": "{{type}}", "url": {"resource": "{{url}}"} }]""";

    private void Wikidata(string links) => _bench.Web.Answer("/www.wikidata.org/wiki/Special:EntityData/Q5.json", $$"""{"entities": {"Q5": {"sitelinks": {{links}} } } }""");

    private void Summary(string lang, string page, string body) => _bench.Web.Answer($"/{lang}.wikipedia.org/api/rest_v1/page/summary/{page}", body);

    private JsonObject All(bool force) => Artists.EnrichAll(_bench.Config, _bench.Db, _bench.Music, _bench.Log.Add, force);

    private JsonObject Choose()
    {
        using SqliteConnection connection = _bench.Db.Open();
        Artists.Choose(_bench.Config, connection, "m1");

        return connection.GetValue("artist:m1")!["info"]!.AsObject();
    }
}
