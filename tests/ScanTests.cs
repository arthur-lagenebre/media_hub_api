using System.Text;
using System.Text.Json.Nodes;
using MediaHub.Scan;

namespace MediaHub.Tests;

/// <summary>Le scan à blanc : les valeurs attendues sont celles que le code du hub Python rend pour les mêmes entrées.</summary>
public sealed class ScanTests : IDisposable
{
    private readonly List<string> _files = [];

    public void Dispose()
    {
        foreach (string path in _files)
            File.Delete(path);
    }

    [Theory]
    [InlineData(60.0, "60.0")]
    [InlineData(1e-05, "1e-05")]
    [InlineData(1e16, "1e+16")]
    [InlineData(0.30000000000000004, "0.30000000000000004")]
    [InlineData(-0.0, "-0.0")]
    [InlineData(123456789012345.6, "123456789012345.6")]
    [InlineData(1.5e-07, "1.5e-07")]
    [InlineData(7.500000000000001e-05, "7.500000000000001e-05")]
    public void FloatsAreWrittenLikePython(double value, string expected) => Assert.Equal(expected, StoredJson.Shown(value));

    [Theory]
    [InlineData(2.675, 2.67)]
    [InlineData(0.125, 0.12)]
    [InlineData(0.375, 0.38)]
    [InlineData(1.005, 1.0)]
    [InlineData(3.14159, 3.14)]
    public void RoundingWorksOnTheExactValue(double value, double expected) => Assert.Equal(expected, Values.Round(value, 2));

    [Fact]
    public void SumsKeepIntegersAndCompensateFloats()
    {
        Assert.Equal("1.0", StoredJson.Dump(Values.Sum(Enumerable.Repeat<JsonNode?>(StoredJson.Real(0.1), 10))));
        Assert.Equal("3", StoredJson.Dump(Values.Sum([StoredJson.Int(1), StoredJson.Int(2)])));
        Assert.Equal("1.5", StoredJson.Dump(Values.Sum([StoredJson.Int(1), StoredJson.Real(0.5)])));
        Assert.Equal("1.0", StoredJson.Dump(Values.Sum([StoredJson.Real(1e16), StoredJson.Real(1.0), StoredJson.Real(-1e16)])));
    }

    [Fact]
    public void AFloatNeverPassesForAnInteger()
    {
        Assert.False(Values.IsInteger(StoredJson.Real(1.0)));
        Assert.True(Values.IsInteger(StoredJson.Int(1)));
        Assert.Equal("[1, 1.0]", StoredJson.Dump(new JsonArray(StoredJson.Int(1), StoredJson.Real(1.0))));
    }

    [Theory]
    [InlineData("ß", "ss")]
    [InlineData("ﬁ", "fi")]
    [InlineData("Σ", "σ")]
    public void CaseFoldingIsFull(string text, string expected) => Assert.Equal(expected, ScanText.CaseFold(text));

    /// <summary>U+FFFE n'est pas un caractère, mais un nom de fichier peut le contenir : .NET refuse de le normaliser, le scan doit le garder.</summary>
    [Fact]
    public void ATextWithANonCharacterIsStillNormalized()
    {
        Assert.Equal("e\ufffee\ufffe", ScanText.Fold("É\ufffee\u0301\ufffe"));
        Assert.Equal("\ufffe", ScanText.Fold("\ufffe"));
        Assert.Equal("E", ScanText.Initial("\ufffeÉden"));
        Assert.Equal("é\ufffefi", ScanText.ToForm("e\u0301\ufffeﬁ", NormalizationForm.FormKC));
        Assert.Equal("é", ScanText.ToForm("e\u0301", NormalizationForm.FormC));
    }

    [Fact]
    public void TitlesFoldSortAndFileLikeThePythonHub()
    {
        Assert.Equal("oil eden", ScanText.Fold("Œil Éden"));
        Assert.Equal(["ST", "E", "#", "O"], new[] { "ﬆop", "Éden", "1984", "œuvre" }.Select(ScanText.Initial));
        Assert.Equal("rocky 000010", ScanText.SortKey("Rocky 10"));
        Assert.Equal("Titre‍", ScanText.Clean("‎ Titre‍ ­"));
        Assert.Equal("tron legacy ost", ScanText.Normalize("TRON: Legacy (OST)"));
        Assert.Equal("ça_va très bien", ScanText.Normalize("Ça_va — très bien!"));
    }

    [Theory]
    [InlineData("Tome 001 (1975-01)", """{"Number": "1", "Year": 1975, "Month": 1}""")]
    [InlineData("28.La rue maudite", """{"Number": "28"}""")]
    [InlineData("21st Century Boys", "{}")]
    [InlineData("Tome 2.0", """{"Number": "2"}""")]
    [InlineData("n°7", """{"Number": "7"}""")]
    [InlineData("Vol. 2", """{"Number": "2"}""")]
    [InlineData("HS (2001-13)", "{}")]
    public void VolumeNamesGiveTheirNumberAndDate(string stem, string expected) => Assert.Equal(expected, StoredJson.Dump(BookScanner.NameHints(stem)));

    [Fact]
    public void DescriptionsAreDecodedWithTheHtml5Rules()
    {
        Assert.Equal("é& ¬it; € � � &inconnu; AA&", BookScanner.Unescape("&eacute;&amp &notit; &#128; &#x110000; &#0; &inconnu; &#65;&#x41;&amp;"));
        Assert.Equal("Un été\ndeux\ntrois\n<fin>", BookScanner.PlainText("<p>Un  été</p><div>deux<BR/>trois</div>\n\n  &lt;fin&gt;"));
    }

    [Theory]
    [InlineData("2001 - Discovery", "Parent", "Discovery", "2001")]
    [InlineData("Daft Punk - Discovery (2001) FLAC [16bit 44.1kHz]-CML34", "Daft Punk", "Discovery", "2001")]
    [InlineData("Sans Tags [mbid-33333333-4444-5555-6666-777777777777] (1999)", "Parent", "Sans Tags", "1999")]
    public void AlbumFolderNamesSpeakWhenTagsDoNot(string name, string artist, string title, string year) => Assert.Equal(new AlbumHints(artist, title, year), MusicScanner.FolderHints(Path.Combine("Musique", "Parent", name)));

    [Fact]
    public void FlacHeadersAreReadWithoutTheSound()
    {
        byte[] info = new byte[34];
        (info[10], info[11], info[12]) = (0x0A, 0xC4, 0x40);                 // 44 100 Hz, sur 20 bits
        (info[14], info[15], info[16], info[17]) = (0x00, 0x01, 0x58, 0x88);   // 88 200 échantillons
        byte[] vendor = "essai"u8.ToArray();
        byte[][] lines = ["TITLE=Un titre"u8.ToArray(), "Genre=Rock"u8.ToArray(), "sans signe égal"u8.ToArray()];
        using var comments = new MemoryStream();
        comments.Write(BitConverter.GetBytes(vendor.Length));
        comments.Write(vendor);
        comments.Write(BitConverter.GetBytes(lines.Length));

        foreach (byte[] line in lines)
        {
            comments.Write(BitConverter.GetBytes(line.Length));
            comments.Write(line);
        }

        byte[] body = comments.ToArray();
        byte[] file = [.. "fLaC"u8, 0x00, 0, 0, 34, .. info, 0x01, 0, 0, 4, 0, 0, 0, 0, 0x84, 0, (byte)(body.Length >> 8), (byte)body.Length, .. body];
        string path = Temporary(".flac", file);
        var tags = AudioTags.Read(path);

        Assert.Equal(2.0, tags.Duration);
        Assert.Equal("Un titre", tags.First("title"));
        Assert.Equal(["Rock"], tags.Values("GENRE"));
        Assert.Equal(2, tags.Comments.Count);
        Assert.Equal("ce n'est pas un fichier FLAC (une étiquette ID3 le précède)", Assert.Throws<AudioError>(() => AudioTags.Read(Temporary(".flac", [.. "ID3"u8, 3, 0]))).Message);
        Assert.Equal("STREAMINFO absent en tête du fichier", Assert.Throws<AudioError>(() => AudioTags.Read(Temporary(".flac", [.. "fLaC"u8, 0x84, 0, 0, 0]))).Message);
        Assert.Equal("bloc de métadonnées tronqué", Assert.Throws<AudioError>(() => AudioTags.Read(Temporary(".flac", [.. "fLaC"u8, 0x80, 0, 0, 34, 1, 2]))).Message);
    }

    [Fact]
    public void Id3TagsBecomeVorbisKeys()
    {
        static byte[] Frame(string id, byte[] body) => [.. Encoding.ASCII.GetBytes(id), 0, 0, 0, (byte)body.Length, 0, 0, .. body];
        byte[] frames = [.. Frame("TIT2", [1, 0xFF, 0xFE, (byte)'O', 0, (byte)'k', 0]), .. Frame("TYER", [0, .. "2001"u8]), .. Frame("TDAT", [0, .. "1503"u8]), .. Frame("TRCK", [0, .. " 4 / 9 "u8]), .. Frame("TCON", [0, .. "(17)Rock"u8]),
            .. Frame("TXXX", [0, .. "MusicBrainz Album Id"u8, 0, .. "abc"u8]), .. Frame("UFID", [.. "http://musicbrainz.org"u8, 0, .. "id"u8]), 0, 0, 0, 0];
        byte[] file = [.. "ID3"u8, 3, 0, 0, 0, 0, (byte)(frames.Length >> 7), (byte)(frames.Length & 0x7F), .. frames];
        var tags = AudioTags.Read(Temporary(".mp3", file));

        Assert.Equal(["TITLE=Ok", "TRACKNUMBER=4", "TRACKTOTAL=9", "TOTALTRACKS=9", "GENRE=Rock", "MUSICBRAINZ_ALBUMID=abc", "MUSICBRAINZ_TRACKID=id", "DATE=2001-03-15"], tags.Comments.Select(x => $"{x.Name}={x.Value}"));
        Assert.Null(tags.Duration);
        Assert.Equal("ID3v2.5 non pris en charge (seuls 2.2, 2.3 et 2.4)", Assert.Throws<AudioError>(() => AudioTags.Read(Temporary(".mp3", [.. "ID3"u8, 5, 0, 0, 0, 0, 0, 0]))).Message);
        Assert.Equal("ce n'est pas un fichier MP3 (ni étiquette ID3, ni trame audio)", Assert.Throws<AudioError>(() => AudioTags.Read(Temporary(".mp3", "pas du son"u8.ToArray()))).Message);
    }

    [Fact]
    public void ComicInfoKeepsNumbersAsIntegersExceptNumber()
    {
        JsonObject info = BookScanner.ParseComicInfo("<ComicInfo><Pages><Page Image='2' Type='FrontCover'/></Pages><Number> 3 </Number><Year>1999</Year><Month>abc</Month><Title>A</Title><Title>B</Title></ComicInfo>"u8.ToArray());

        Assert.Equal("""{"FrontCover": 2, "Number": "3", "Year": 1999, "Title": "B"}""", StoredJson.Dump(info));
        Assert.Equal("{}", StoredJson.Dump(BookScanner.ParseComicInfo("<ComicInfo><Title>pas fini"u8.ToArray())));
        Assert.Equal("{}", StoredJson.Dump(BookScanner.ParseComicInfo("<Autre/>"u8.ToArray())));
    }

    private string Temporary(string extension, byte[] data)
    {
        string path = Path.Combine(Path.GetTempPath(), $"scan-{Guid.NewGuid():N}{extension}");
        File.WriteAllBytes(path, data);
        _files.Add(path);

        return path;
    }
}
