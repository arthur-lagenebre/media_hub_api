using System.Buffers.Binary;
using System.Text;
using MediaHub.Media;

namespace MediaHub.Tests;

/// <summary>Jaquette, tags et durée lus dans de petits .mkv écrits octet par octet.</summary>
public sealed class MatroskaTests : IDisposable
{
    private const long EbmlHeader = 0x1A45DFA3;
    private const long Segment = 0x18538067;
    private const long SeekHead = 0x114D9B74;
    private const long Cluster = 0x1F43B675;
    private const long Attachments = 0x1941A469;
    private const long Info = 0x1549A966;
    private const long Tags = 0x1254C367;
    private const long Tag = 0x7373;
    private const long Targets = 0x63C0;
    private const long TargetTypeValue = 0x68CA;
    private const long TagTrackUid = 0x63C5;
    private const long SimpleTag = 0x67C8;
    private const long TagName = 0x45A3;
    private const long TagString = 0x4487;
    private const long TimestampScale = 0x2AD7B1;
    private const long Duration = 0x4489;
    private const long Filler = 0xEC;
    private const long Unknown = -1;

    private readonly string _path = Path.Combine(Path.GetTempPath(), $"media-hub-mkv-{Guid.NewGuid():N}.mkv");

    public void Dispose() => File.Delete(_path);

    // ---- jaquette

    [Fact]
    public void TheCoverIsTheAttachmentNamedCover()
    {
        Write(Film(Element(Attachments, Attached("police.ttf", "font/ttf", 9), Attached("cover.png", "image/png", 1, 2, 3))));

        Assert.Equal(("image/png", "1,2,3"), Cover());
    }

    [Theory]
    [InlineData("cover.jpg", true)]
    [InlineData("COVER_land.JPG", true)]
    [InlineData("Cover", true)]
    [InlineData("mycover.jpg", false)]
    [InlineData("poster.jpg", false)]
    [InlineData("", false)]
    public void OnlyNamesStartingWithCoverCount(string name, bool found)
    {
        Write(Film(Element(Attachments, Attached(name, "image/jpeg", 7))));

        Assert.Equal(found ? ("image/jpeg", "7") : null, Cover());
    }

    [Fact]
    public void TheFirstCoverWithContentWins()
    {
        Write(Film(Element(Attachments, Attached("cover.jpg", "image/jpeg"), Attached("cover.png", "image/png", 5), Attached("cover_small.jpg", "image/jpeg", 6))));

        Assert.Equal(("image/png", "5"), Cover());
    }

    [Fact]
    public void ACoverWithoutATypeIsAJpeg()
    {
        Write(Film(Element(Attachments, Attached("cover.jpg", "", 4))));

        Assert.Equal(("image/jpeg", "4"), Cover());
    }

    [Fact]
    public void OnlyAttachedFilesAreRead()
    {
        byte[] file = Attached("cover.jpg", "image/jpeg", 4);
        file[1]++;
        Write(Film(Element(Attachments, file)));

        Assert.Null(Cover());
    }

    [Fact]
    public void AnEmptyAttachmentListHasNoCover()
    {
        Write(Film(Element(Attachments), TagsNamed("A")));

        Assert.Null(Cover());
    }

    [Fact]
    public void AFilmWithoutAttachmentsHasNoCover()
    {
        Write(Film(TagsNamed("A")));

        Assert.Null(Cover());
    }

    [Fact]
    public void ALargeCoverIsReadWhole()
    {
        byte[] data = new byte[(4 << 20) + 12345];
        new Random(1).NextBytes(data);
        Write(Film(Element(Attachments, Attached("cover.jpg", "image/jpeg", data))));

        Assert.True(data.AsSpan().SequenceEqual(Matroska.Cover(_path)!.Value.Data));
    }

    [Theory]
    [InlineData((1L << 25) - 1, true)]
    [InlineData(1L << 25, false)]
    public void AnAttachmentListOf32MegabytesIsNotRead(long announced, bool found)
    {
        Write(Film(Announcing(Attachments, announced, Attached("cover.jpg", "image/jpeg", 4))));

        Assert.Equal(found ? ("image/jpeg", "4") : null, Cover());
    }

    [Fact]
    public void TheIndexLeadsToACoverPlacedAfterTheVideo()
    {
        Write(Indexed(Attachments, Element(Attachments, Attached("cover.jpg", "image/jpeg", 4))));

        Assert.Equal(("image/jpeg", "4"), Cover());
    }

    [Fact]
    public void AnIndexPointingAtSomethingElseGivesNoCover()
    {
        Write(Indexed(Attachments, Element(Filler, Attached("cover.jpg", "image/jpeg", 4))));

        Assert.Null(Cover());
    }

    // ---- fichiers illisibles

    [Fact]
    public void AMissingFileIsUnreadable()
    {
        Assert.Null(Matroska.Cover(_path));
        Assert.Equal((null, null), Matroska.Metadata(_path));
    }

    [Fact]
    public void AFolderIsUnreadable()
    {
        Assert.Null(Matroska.Cover(Path.GetTempPath()));
        Assert.Equal((null, null), Matroska.Metadata(Path.GetTempPath()));
    }

    public static TheoryData<string, byte[]> NotMatroska => new()
    {
        { "éléments sans en-tête EBML", [.. TagsNamed("A"), .. CoverFile()] },
        { "jaquette sans en-tête EBML", CoverFile() },
        { "éléments après un octet", [0x81, .. TagsNamed("A")] },
        { "jaquette après un octet", [0x81, .. CoverFile()] },
        { "en-tête EBML de taille inconnue", Announcing(EbmlHeader, Unknown, Film(TagsNamed("A"))) },
        { "en-tête EBML sans taille", [0x1A, 0x45, 0xDF, 0xA3] },
        { "en-tête EBML seul", Element(EbmlHeader, [1]) },
        { "autre chose qu'un Segment", [.. Element(EbmlHeader), .. Element(Filler, TagsNamed("A"))] },
        { "Segment sans taille", [.. Element(EbmlHeader), 0x18, 0x53, 0x80, 0x67] },
        { "Segment de taille illisible", [.. Element(EbmlHeader), 0x18, 0x53, 0x80, 0x67, 0, .. TagsNamed("A")] }
    };

    [Theory]
    [MemberData(nameof(NotMatroska))]
    public void AFileWithoutASegmentIsUnreadable(string why, byte[] content)
    {
        Write(content);

        Assert.True(Matroska.Cover(_path) is null, why);
        Assert.Equal((null, null), Matroska.Metadata(_path));
    }

    [Fact]
    public void AFileCutAnywhereNeverFails()
    {
        byte[] film = [.. Element(EbmlHeader, [1, 2]), .. Element(Segment, Index((Tags, 60)), InfoLasting(5_400_000), TagsNamed("A"), CoverFile())];

        for (int length = 0; length < film.Length; length++)
        {
            Write(film[..length]);
            Assert.Null(Cover());
            Assert.True(Matroska.Metadata(_path).Tags is null or [] or [(50, "A", "valeur")], $"coupé à {length}");
        }
    }

    [Fact]
    public void ACutFileStillGivesWhatItHolds()
    {
        byte[] film = Film(InfoLasting(5_400_000), TagsNamed("A"), Element(Cluster, new byte[100]));
        Write(film[..^50]);

        Assert.Equal(("50 A=valeur", 90.0), Metadata());
    }

    [Fact]
    public void ACutFileStillGivesItsCover()
    {
        byte[] film = Film(CoverFile(), Element(Cluster, new byte[100]));
        Write(film[..^50]);

        Assert.Equal(("image/jpeg", "4"), Cover());
    }

    // ---- recherche des éléments

    [Fact]
    public void AnEmptyEbmlHeaderIsAccepted()
    {
        Write([.. Element(EbmlHeader), .. Element(Segment, TagsNamed("A"))]);

        Assert.Equal("50 A=valeur", TagLines());
    }

    [Fact]
    public void ASegmentOfUnknownSizeGoesToTheEndOfTheFile()
    {
        Write([.. Element(EbmlHeader, [1]), .. Announcing(Segment, Unknown, InfoLasting(60_000), TagsNamed("A"))]);

        Assert.Equal(("50 A=valeur", 1.0), Metadata());
    }

    [Fact]
    public void NothingIsReadAfterTheSegment()
    {
        Write([.. Film(InfoLasting(60_000)), .. TagsNamed("A")]);

        Assert.Equal(("", 1.0), Metadata());
    }

    [Theory]
    [InlineData(7, "50 A=valeur")]
    [InlineData(8, "")]
    public void OnlyTheFirstEightElementsAreWalked(int before, string expected)
    {
        Write(Film([.. Enumerable.Repeat(Element(Filler), before), TagsNamed("A")]));

        Assert.Equal(expected, TagLines());
    }

    [Fact]
    public void TheWalkStopsAtTheVideo()
    {
        Write(Film(Element(Cluster, [1]), TagsNamed("A")));

        Assert.Equal("", TagLines());
    }

    [Fact]
    public void TheWalkStopsAtAnElementOfUnknownSize()
    {
        Write(Film(Announcing(Filler, Unknown), TagsNamed("A")));

        Assert.Equal("", TagLines());
    }

    [Fact]
    public void TheFirstElementOfAKindWins()
    {
        Write(Film(TagsNamed("A"), TagsNamed("B")));

        Assert.Equal("50 A=valeur", TagLines());
    }

    [Fact]
    public void TheIndexLeadsToTagsPlacedAfterTheVideo()
    {
        Write(Indexed(Tags, TagsNamed("A")));

        Assert.Equal("50 A=valeur", TagLines());
    }

    [Fact]
    public void AnElementWalkedPastWinsOverTheIndex()
    {
        byte[] first = TagsNamed("A");
        byte[] index = Index((Tags, first.Length + IndexLength + 1));
        Write(Film(first, index, Element(Filler)[..1], TagsNamed("B")));

        Assert.Equal("50 A=valeur", TagLines());
    }

    [Fact]
    public void AnIndexCanPointAtAnotherIndex()
    {
        byte[] video = Element(Cluster, [1]);
        int second = IndexLength + video.Length;
        Write(Film(Index((SeekHead, second)), video, Index((Tags, second + IndexLength)), TagsNamed("A")));

        Assert.Equal("50 A=valeur", TagLines());
    }

    [Fact]
    public void IndexesPointingAtEachOtherAreReadOnce()
    {
        byte[] video = Element(Cluster, [1]);
        Write(Film(Index((SeekHead, IndexLength + video.Length)), video, Index((SeekHead, 0)), TagsNamed("A")));

        Assert.Equal("", TagLines());
    }

    [Fact]
    public void AnElementThatIsNotAnIndexIsNotFollowed()
    {
        byte[] video = Element(Cluster, [1]);
        int second = IndexLength + video.Length;
        byte[] disguised = Index((Tags, second + IndexLength));
        disguised[3]++;
        Write(Film(Index((SeekHead, second)), video, disguised, TagsNamed("A")));

        Assert.Equal("", TagLines());
    }

    [Theory]
    [InlineData((1L << 22) - 1, "50 A=valeur")]
    [InlineData(1L << 22, "")]
    public void AnIndexOf4MegabytesIsNotRead(long announced, string expected)
    {
        byte[] entry = Entry(Bytes(Tags, 4), Bytes(12 + EntryLength, 4));
        Write(Film(Announcing(SeekHead, announced, entry), TagsNamed("A")));

        Assert.Equal(expected, TagLines());
    }

    public static TheoryData<string, byte[]> BadEntries => new()
    {
        { "identifiant de 5 octets", Entry(Bytes(Tags, 5), [0]) },
        { "identifiant absent", Element(0x4DBB, Element(0x53AC, [0])) },
        { "position absente", Element(0x4DBB, Element(0x53AB, Bytes(Tags, 4))) },
        { "position vide", Entry(Bytes(Tags, 4), []) },
        { "position de 9 octets", Entry(Bytes(Tags, 4), new byte[9]) },
        { "pas une entrée", Element(0x4DBC, Element(0x53AB, Bytes(Tags, 4)), Element(0x53AC, [0])) },
        { "autre élément visé", Entry(Bytes(Info, 4), [0]) }
    };

    [Theory]
    [MemberData(nameof(BadEntries))]
    public void ABadIndexEntryIsSkipped(string why, byte[] bad)
    {
        byte[] video = Element(Cluster, [1]);
        int position = 12 + bad.Length + EntryLength + video.Length;
        Write(Film(Announcing(SeekHead, bad.Length + EntryLength, bad, Entry(Bytes(Tags, 4), Bytes(position, 4))), video, TagsNamed("A")));

        Assert.True(TagLines() == "50 A=valeur", why);
    }

    [Theory]
    [InlineData(1_000_000L)]
    [InlineData(long.MaxValue)]
    [InlineData(-1_000_000L)]
    public void AnIndexPointingOutsideTheFileFindsNothing(long position)
    {
        Write(Film(InfoLasting(60_000), Element(SeekHead, Entry(Bytes(Tags, 4), Bytes(position, 8)))));

        Assert.Null(Cover());
        Assert.True(Matroska.Metadata(_path).Tags is null or []);
    }

    [Fact]
    public void AnIndexPointingAtSomethingElseGivesNoTags()
    {
        Write(Indexed(Tags, Element(Filler, NamedTag("A"))));

        Assert.Equal("", TagLines());
    }

    [Theory]
    [InlineData((1L << 24) - 1, "50 A=valeur")]
    [InlineData(1L << 24, "")]
    public void TagsOf16MegabytesAreNotRead(long announced, string expected)
    {
        Write(Film(Announcing(Tags, announced, NamedTag("A"))));

        Assert.Equal(expected, TagLines());
    }

    // ---- tailles

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(4)]
    [InlineData(5)]
    [InlineData(6)]
    [InlineData(7)]
    [InlineData(8)]
    public void ASizeTakesOneToEightBytes(int width)
    {
        byte[] content = NamedTag("A");
        Write(Film([.. Bytes(Tags, 4), .. Size(content.Length, width), .. content], InfoLasting(60_000)));

        Assert.Equal(("50 A=valeur", 1.0), Metadata());
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(4)]
    [InlineData(8)]
    public void ASizeWithEveryBitSetIsUnknown(int width)
    {
        Write(Film([.. Bytes(Filler, 1), .. Size((1L << (7 * width)) - 1, width)], TagsNamed("A")));

        Assert.Equal("", TagLines());
    }

    [Fact]
    public void AChildLongerThanItsParentStopsTheReading()
    {
        Write(Film(Element(Tags, NamedTag("A"), Announcing(Tag, 1000, Simple("B", "valeur")))));

        Assert.Equal("50 A=valeur", TagLines());
    }

    [Fact]
    public void AChildCannotReachIntoTheNextElement()
    {
        byte[] name = Element(TagName, "A"u8.ToArray());
        Write(Film(Element(Tags, Element(Tag, Element(SimpleTag, name, Announcing(TagString, 1))), NamedTag("B"))));

        Assert.Equal("50 A= | 50 B=valeur", TagLines());
    }

    [Fact]
    public void AChildOfUnknownSizeStopsTheReading()
    {
        Write(Film(Element(Tags, NamedTag("A"), Announcing(Filler, Unknown), NamedTag("B"))));

        Assert.Equal("50 A=valeur", TagLines());
    }

    [Fact]
    public void AnUnreadableChildStopsTheReading()
    {
        Write(Film(Element(Tags, NamedTag("A"), [0], NamedTag("B"))));

        Assert.Equal("50 A=valeur", TagLines());
    }

    // ---- durée

    [Theory]
    [InlineData(5_400_000.0, null, 90.0)]
    [InlineData(5_400_000.0, 0L, 90.0)]
    [InlineData(5_400_000.0, 2_000_000L, 180.0)]
    [InlineData(60e9, 1L, 1.0)]
    [InlineData(1.0, 60_000_000_000L, 1.0)]
    [InlineData(0.5, 60_000_000_000L, 0.5)]
    [InlineData(0.0, null, null)]
    [InlineData(-5.0, null, null)]
    public void TheDurationIsInMinutes(double duration, long? scale, double? expected)
    {
        byte[] value = Element(Duration, Real(duration));
        Write(Film(scale is long given ? Element(Info, value, Element(TimestampScale, Bytes(given, 8))) : Element(Info, value)));

        Assert.Equal(("", expected), Metadata());
    }

    [Fact]
    public void AScaleOverEightBytesIsIgnored()
    {
        Write(Film(Element(Info, Element(TimestampScale, [0, .. Bytes(2_000_000, 8)]), Element(Duration, Real(60_000)))));

        Assert.Equal(("", 1.0), Metadata());
    }

    [Fact]
    public void ADurationCanTakeFourBytes()
    {
        byte[] value = new byte[4];
        BinaryPrimitives.WriteSingleBigEndian(value, 60_000);
        Write(Film(Element(Info, Element(Duration, value))));

        Assert.Equal(("", 1.0), Metadata());
    }

    [Theory]
    [InlineData(0)]
    [InlineData(3)]
    [InlineData(10)]
    public void ADurationOfAnotherSizeIsIgnored(int size)
    {
        Write(Film(Element(Info, Element(Duration, [.. Enumerable.Repeat((byte)0x41, size)]))));

        Assert.Equal(("", null), Metadata());
    }

    [Fact]
    public void AFilmWithoutDurationHasNone()
    {
        Write(Film(Element(Info), TagsNamed("A")));
        Assert.Equal(("50 A=valeur", null), Metadata());

        Write(Film(Element(Info, Element(TimestampScale, [1]))));
        Assert.Equal(("", null), Metadata());
    }

    // ---- tags

    [Fact]
    public void TagsKeepTheirLevelAndTheirOrder()
    {
        Write(Film(Element(Tags, Element(Tag, Level(70), Simple("TITLE", "Série"), Simple("ARTIST", "Été")), Element(Tag, Simple("TITLE", "Film"), Level(30)), NamedTag("A"))));

        Assert.Equal("70 TITLE=Série | 70 ARTIST=Été | 30 TITLE=Film | 50 A=valeur", TagLines());
    }

    [Theory]
    [InlineData(new byte[] { }, 50)]
    [InlineData(new byte[] { 0 }, 50)]
    [InlineData(new byte[] { 1 }, 1)]
    [InlineData(new byte[] { 1, 2 }, 258)]
    [InlineData(new byte[] { 0, 0, 0, 0, 0, 0, 0, 70 }, 70)]
    [InlineData(new byte[] { 0, 0, 0, 0, 0, 0, 0, 0, 70 }, 50)]
    public void AnUnusableLevelIsTheFilmLevel(byte[] level, long expected)
    {
        Write(Film(Element(Tags, Element(Tag, Element(Targets, Element(TargetTypeValue, level)), Simple("A", "valeur")))));

        Assert.Equal($"{expected} A=valeur", TagLines());
    }

    [Fact]
    public void TagsOfATrackAreLeftOut()
    {
        byte[] track = Element(Targets, Element(TargetTypeValue, [30]), Element(TagTrackUid, [1]));
        Write(Film(Element(Tags, Element(Tag, track, Simple("BPS", "128000")), NamedTag("A"))));

        Assert.Equal("50 A=valeur", TagLines());
    }

    [Fact]
    public void OtherTargetsDoNotHideTheTags()
    {
        Write(Film(Element(Tags, Element(Tag, Element(Targets, Element(0x63C4, [1])), Simple("A", "valeur")))));

        Assert.Equal("50 A=valeur", TagLines());
    }

    [Fact]
    public void OnlyTagsAreReadInTheTagList()
    {
        Write(Film(Element(Tags, Element(0x7374, Simple("A", "valeur")), Element(Tag, Element(0x67C9, Element(TagName, "B"u8.ToArray())), Simple("C", "valeur")))));

        Assert.Equal("50 C=valeur", TagLines());
    }

    [Fact]
    public void ANestedTagCarriesTheNameOfItsParents()
    {
        byte[] deepest = Simple("SORT_WITH", "Nom");
        byte[] character = Element(SimpleTag, Text(TagName, "CHARACTER"), deepest, Text(TagString, "Héros"));
        Write(Film(Element(Tags, Element(Tag, Element(SimpleTag, character, Text(TagName, "ACTOR"), Text(TagString, "Actrice"), Simple("ROLE", "2")), Simple("A", "valeur")))));

        Assert.Equal("50 ACTOR=Actrice | 50 ACTOR/CHARACTER=Héros | 50 ACTOR/CHARACTER/SORT_WITH=Nom | 50 ACTOR/ROLE=2 | 50 A=valeur", TagLines());
    }

    [Fact]
    public void TrailingZerosAreRemovedFromText()
    {
        Write(Film(Element(Tags, Element(Tag, Simple("A\0", "va\0leur\0\0")))));

        Assert.Equal("50 A=va\0leur", TagLines());
    }

    [Fact]
    public void ATagCanHaveNoNameOrNoValue()
    {
        Write(Film(Element(Tags, Element(Tag, Element(SimpleTag, Text(TagName, "A")), Element(SimpleTag, Text(TagString, "valeur")), Element(SimpleTag, Text(TagString, ""), Text(TagName, "B"))))));

        Assert.Equal("50 A= | 50 =valeur | 50 B=", TagLines());
    }

    // ---- écriture des fichiers d'essai

    private const int EntryLength = 17;    // une entrée à identifiant et position de 4 octets
    private const int IndexLength = 12 + EntryLength;    // identifiant de 4 octets et taille de 8

    private static byte[] Film(params byte[][] content) => [.. Element(EbmlHeader, [1, 2, 3]), .. Element(Segment, content)];

    /// <summary>Un film où l'élément est placé après la vidéo, là où seul l'index le désigne.</summary>
    private static byte[] Indexed(long id, byte[] element)
    {
        byte[] video = Element(Cluster, [1]);

        return Film(Index((id, IndexLength + video.Length)), video, element);
    }

    private static byte[] Index(params (long Id, long Position)[] entries) => Announcing(SeekHead, entries.Length * EntryLength, [.. entries.Select(entry => Entry(Bytes(entry.Id, 4), Bytes(entry.Position, 4)))]);

    private static byte[] Entry(byte[] id, byte[] position) => Element(0x4DBB, Element(0x53AB, id), Element(0x53AC, position));

    private static byte[] CoverFile() => Element(Attachments, Attached("cover.jpg", "image/jpeg", 4));

    private static byte[] Attached(string name, string mime, params byte[] data) => Element(0x61A7, Text(0x466E, name), mime.Length > 0 ? Text(0x4660, mime) : [], Element(0x465C, data));

    private static byte[] InfoLasting(double milliseconds) => Element(Info, Element(Duration, Real(milliseconds)));

    private static byte[] TagsNamed(string name) => Element(Tags, NamedTag(name));

    private static byte[] NamedTag(string name) => Element(Tag, Simple(name, "valeur"));

    private static byte[] Level(byte level) => Element(Targets, Element(TargetTypeValue, [level]));

    private static byte[] Simple(string name, string value) => Element(SimpleTag, Text(TagName, name), Text(TagString, value));

    private static byte[] Text(long id, string text) => Element(id, Encoding.UTF8.GetBytes(text));

    private static byte[] Real(double value)
    {
        byte[] bytes = new byte[8];
        BinaryPrimitives.WriteDoubleBigEndian(bytes, value);

        return bytes;
    }

    private static byte[] Element(long id, params byte[][] content)
    {
        int length = content.Sum(part => part.Length);

        return [.. Identifier(id), .. Size(length, length < 127 ? 1 : 4), .. content.SelectMany(part => part)];
    }

    /// <summary>Un élément qui annonce, sur 8 octets, une autre taille que celle de son contenu.</summary>
    private static byte[] Announcing(long id, long size, params byte[][] content) => [.. Identifier(id), .. size == Unknown ? [0xFF] : Size(size, 8), .. content.SelectMany(part => part)];

    private static byte[] Identifier(long id) => Bytes(id, id > 0xFFFFFF ? 4 : id > 0xFFFF ? 3 : id > 0xFF ? 2 : 1);

    private static byte[] Size(long size, int width) => Bytes(size | (1L << (7 * width)), width);

    private static byte[] Bytes(long value, int count) => [.. Enumerable.Range(1, count).Select(i => count - i > 7 ? (byte)0 : (byte)(value >> (8 * (count - i))))];

    private void Write(byte[] content) => File.WriteAllBytes(_path, content);

    private (string Mime, string Data)? Cover() => Matroska.Cover(_path) is var (data, mime) ? (mime, string.Join(',', data)) : null;

    private (string? Tags, double? Minutes) Metadata()
    {
        (List<(long Level, string Name, string Value)>? tags, double? minutes) = Matroska.Metadata(_path);

        return (tags is null ? null : string.Join(" | ", tags.Select(tag => $"{tag.Level} {tag.Name}={tag.Value}")), minutes);
    }

    private string? TagLines() => Metadata().Tags;
}
