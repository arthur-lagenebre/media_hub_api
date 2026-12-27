using System.Text.Json;
using MediaHub.Catalog;
using MediaHub.Data;
using Microsoft.Data.Sqlite;

namespace MediaHub.Tests;

/// <summary>La fiche d'un artiste : ce que MusicBrainz en dit, ce que l'administrateur a corrigé, les liens montrés.</summary>
public sealed class ArtistSheetTests : IDisposable
{
    private const string Mbid = "m1";
    private const string MusicBrainz = "MusicBrainz=https://musicbrainz.org/artist/m1";

    private readonly string _folder = Directory.CreateTempSubdirectory("media-hub-api-").FullName;
    private readonly SqliteConnection _connection;

    public ArtistSheetTests()
    {
        var db = new Database(Path.Combine(_folder, "hub.db"));
        db.Prepare(TextWriter.Null);
        _connection = db.Open();
    }

    public void Dispose()
    {
        _connection.Dispose();
        SqliteConnection.ClearAllPools();
        Directory.Delete(_folder, true);
    }

    [Fact]
    public void NothingKnownIsNoSheet()
    {
        Assert.Null(ArtistSheet.Build(_connection, null, ArtistCorrections.None with { Name = "x", Genres = ["y"], Mbid = "z" }, true));
        Assert.Equal(("France", "France", "", ""), Said(ArtistSheet.Build(_connection, null, ArtistCorrections.None with { Country = "France" }, true)));
        Assert.Equal(("1990", "", "1990", ""), Said(ArtistSheet.Build(_connection, null, ArtistCorrections.None with { Active = "1990" }, true)));
        Assert.Empty(ArtistSheet.Build(_connection, null, ArtistCorrections.None with { Summary = "x" }, true)!.Links);

        static (string, string, string, string) Said(ArtistSheet? sheet) => (sheet!.Facts, sheet.Country, sheet.Active, sheet.Disambiguation);
    }

    [Theory]
    [InlineData("{}", "")]
    [InlineData("""{"type": "Group", "area": "Germany", "begin": "1970", "end": "1980"}""", "Groupe · Allemagne · 1970 – 1980")]
    [InlineData("""{"type": "Group", "begin": "1970", "ended": true}""", "Groupe · 1970 – ?")]
    [InlineData("""{"type": "Group", "begin": 1970, "ended": false}""", "Groupe · depuis 1970")]
    [InlineData("""{"type": "Person", "begin": "1970"}""", "Artiste solo · né en 1970")]
    [InlineData("""{"type": "Other", "area": "Lyon", "end": "1980"}""", "Lyon · jusqu'en 1980")]
    public void TheFactsAreOneLine(string info, string expected) => Assert.Equal(expected, Sheet(info).Facts);

    [Fact]
    public void TheCountryKeepsItsNameInEnglish()
    {
        Assert.Equal("Germany", ArtistSheet.Build(_connection, (Mbid, JsonRead.Parse("""{"area": "Germany"}""")), ArtistCorrections.None, false)!.Country);
        Assert.Equal("Groupe · Ici · Hier", Sheet("""{"type": "Group", "area": "Germany", "begin": "1970"}""", ArtistCorrections.None with { Country = "Ici", Active = "Hier" }).Facts);
        Assert.Equal("Groupe · Allemagne · depuis 1970", Sheet("""{"type": "Group", "area": "Germany", "begin": "1970"}""", ArtistCorrections.None with { Country = "", Active = "" }).Facts);
    }

    [Theory]
    [InlineData("""{"begin": "1970", "end": "1980"}""", "1970 – 1980 False")]
    [InlineData("""{"begin": "1970", "end": "1970", "ended": true}""", "1970 True")]
    [InlineData("""{"begin": "1970", "ended": true}""", "1970 – ? True")]
    [InlineData("""{"begin": "1970"}""", "depuis 1970 False")]
    [InlineData("""{"end": "1980"}""", "jusqu'en 1980 False")]
    [InlineData("{}", " False")]
    public void AMemberHasAPeriod(string member, string expected)
    {
        BandMember found = Sheet($$"""{"members": [{{member}}]}""").Members.Single();

        Assert.Equal((expected, "", "[]"), ($"{found.Period} {found.Former}", found.Name, found.Roles.GetRawText()));
    }

    [Fact]
    public void AMemberHasRoles()
    {
        BandMember found = Sheet("""{"disambiguation": "le groupe", "members": [{"name": "Éric", "roles": ["guitare"]}]}""").Members.Single();

        Assert.Equal(("Éric", """["guitare"]"""), (found.Name, found.Roles.GetRawText()));
    }

    /// <summary>Le résumé corrigé n'est plus celui de Wikipédia ; son lien reste.</summary>
    [Fact]
    public void ACorrectedSummaryReplacesWikipedia()
    {
        const string Info = """{"disambiguation": "d", "wiki": {"url": "w", "text": "x"}}""";
        (ArtistSheet plain, ArtistSheet corrected) = (Sheet(Info), Sheet(Info, ArtistCorrections.None with { Summary = "" }));

        Assert.Equal(("d", JsonValueKind.Object, null), (plain.Disambiguation, plain.Wiki?.ValueKind, plain.Summary));
        Assert.Equal((null, "", $"Wikipédia=w {MusicBrainz}"), (corrected.Wiki, corrected.Summary, Shown(corrected.Links)));
        Assert.Null(Sheet("""{"wiki": "x"}""").Wiki);
    }

    [Fact]
    public void LinksHaveAnOrderAndNoDoubles()
    {
        const string Info = """{"wiki": {"url": "w"}, "links": [{"label": "YouTube", "url": "y"}, {"label": "Autre", "url": "a"}, {"label": "Bandcamp", "url": "b"}, {"label": "Bandcamp", "url": "b2"}, {"label": "Site officiel", "url": "s"}]}""";
        Assert.Equal($"Site officiel=s Bandcamp=b YouTube=y Wikipédia=w {MusicBrainz}", Shown(Sheet(Info).Links));

        _connection.Execute("INSERT INTO kv(key, value) VALUES('artistlinks:m1', @1)", """{"removed": ["y", 5, "ajouté 1"], "added": [{"label": "Un", "url": "ajouté 1"}, {"label": "Deux", "url": "b"}, {"label": "Trois", "url": "t"}, {"url": "sans"}, {"label": "x"}, 5]}""");
        Assert.Equal($"Site officiel=s Bandcamp=b Trois=t =sans Wikipédia=w {MusicBrainz}", Shown(Sheet(Info).Links));

        _connection.Execute("UPDATE kv SET value='abîmé' WHERE key='artistlinks:m1'");
        Assert.Equal(MusicBrainz, Shown(Sheet("{}").Links));
    }

    private ArtistSheet Sheet(string info, ArtistCorrections? corrections = null) => ArtistSheet.Build(_connection, (Mbid, JsonRead.Parse(info)), corrections ?? ArtistCorrections.None, true)!;

    private static string Shown(IEnumerable<Link> links) => string.Join(' ', links.Select(x => $"{x.Label}={x.Url}"));
}
