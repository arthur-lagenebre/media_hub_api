using System.Buffers.Binary;
using System.IO.Compression;
using System.Text;
using MediaHub.Scan;

namespace MediaHub.Tests;

/// <summary>Les étiquettes et la durée de fichiers audio fabriqués octet par octet ; les longueurs de trame et les durées attendues viennent des formats, pas du code.</summary>
public sealed class AudioTagsTests : IDisposable
{
    private const string Truncated = "bloc de métadonnées tronqué";
    private const string NotMp3 = "ce n'est pas un fichier MP3 (ni étiquette ID3, ni trame audio)";
    private const string TruncatedTag = "étiquette ID3 tronquée";

    private readonly string _folder = Directory.CreateTempSubdirectory("media-hub-api-").FullName;

    public void Dispose() => Directory.Delete(_folder, true);

    // --- FLAC ---

    [Theory]
    [InlineData(44100, 88200, 2.0)]
    [InlineData(96000, 0x3_0000_0000, 134217.728)]
    [InlineData(1, 1, 1.0)]
    [InlineData(0, 88200, null)]
    [InlineData(44100, 0, null)]
    public void AFlacDurationIsItsSamplesOverItsRate(int rate, long samples, double? expected)
    {
        Assert.Equal(expected, Flac(StreamInfo(rate, samples, true)).Duration);
        Assert.Equal(expected, Flac(Block(0, StreamInfoBody(rate, samples)[..18], true)).Duration);
        Assert.Null(Flac(Block(0, StreamInfoBody(rate, samples)[..17], true)).Duration);
    }

    [Fact]
    public void FlacCommentsKeepTheirOrderAndTheLastBlockWins()
    {
        AudioTags tags = Flac(StreamInfo(), Block(4, Vorbis("TITLE=perdu")), Block(1, new byte[50]), Block(4, Vorbis("Artist=A", "sans signe", "=vide", "ARTIST=B=C", "Titre=é"), true));

        Assert.Equal(["Artist=A", "=vide", "ARTIST=B=C", "Titre=é"], Shown(tags));
        Assert.Equal(["A", "B=C"], tags.Values("artist"));
        Assert.Equal(("A", ""), (tags.First("ARTIST"), tags.First("ALBUM")));
        Assert.Empty(Flac(StreamInfo(), Block(4, Vorbis(), true)).Comments);
    }

    /// <summary>Un bloc plus gros que le tampon de lecture (4 Mio) s'arrête où il doit.</summary>
    [Fact]
    public void ABigFlacBlockIsReadInSeveralTimes() => Assert.Equal(["TITLE=T"], Shown(Flac(StreamInfo(), Block(2, new byte[(4 << 20) + 100]), Block(4, Vorbis("TITLE=T"), true))));

    [Fact]
    public void FlacPicturesAreCounted()
    {
        AudioTags tags = Flac(StreamInfo(), Block(6, Picture(4, "abcd"u8.ToArray())), Block(6, Picture(0, []), true));

        Assert.Equal(2, tags.Pictures);
        FlacFails("image déborde de son bloc", StreamInfo(), Block(6, Picture(5, "abcd"u8.ToArray()), true));

        for (int kept = 0; kept < Picture(0, []).Length; kept++)
            FlacFails(Truncated, StreamInfo(), Block(6, Picture(0, [])[..kept], true));
    }

    [Fact]
    public void ADamagedFlacSaysWhy()
    {
        byte[] comments = Vorbis("TITLE=T");

        FlacFails("STREAMINFO absent en tête du fichier", Block(1, [0], true));
        FlacFails("STREAMINFO absent en tête du fichier", Block(4, comments), StreamInfo(last: true));
        FlacFails("en-tête de bloc tronqué", StreamInfo());
        FlacFails("en-tête de bloc tronqué", StreamInfo(), [4, 0]);
        FlacFails(Truncated, StreamInfo(), Block(4, [255, 255, 255, 127, 0, 0, 0, 0], true));
        FlacFails(Truncated, StreamInfo(), Block(4, [0, 0, 0, 0, 0, 0], true));
        FlacFails("commentaire Vorbis déborde de son bloc", StreamInfo(), Block(4, comments[..^1], true));
        Assert.Equal("ce n'est pas un fichier FLAC", Failure(".flac", "OggS"u8.ToArray()));
        Assert.StartsWith("lecture impossible : ", Assert.Throws<AudioError>(() => AudioTags.Read(Path.Combine(_folder, "absent.flac"))).Message);
        Assert.StartsWith("lecture impossible : ", Assert.Throws<AudioError>(() => AudioTags.Read(Path.Combine(_folder, "absent.MP3"))).Message);
    }

    // --- Étiquettes ID3 ---

    [Fact]
    public void Id3V22FramesAreReadUnderTheirNewNames() => Assert.Equal(["TITLE=T", "ARTIST=A", "ARTIST=B", "GENRE=Pop", "DISCNUMBER=1", "DISCTOTAL=2", "TOTALDISCS=2", "ARTISTSORT=x", "DATE=1995-03-05"],
        Shown(Mp3(Tag(2, 0, F22("TT2", T(0, "T")), F22("ZZZ", [1, 2]), F22("RVA", [0]), F22("TP1", T(0, "A", "B")), F22("TCO", T(0, "(13)Pop")), F22("TPA", T(0, "1/2")), F22("TXX", T(0, "ARTISTSORT", "x")), F22("TYE", T(0, "1995")), F22("TDA", T(0, "0503"))))));

    [Fact]
    public void Id3V22PicturesNeedAKnownFormat()
    {
        Assert.Equal(1, Pictures(F22("PIC", [0, .. "jpg"u8, 3])));
        Assert.Equal(1, Pictures(F22("PIC", [0, .. "jpg"u8, 3, 1, 2])));
        Assert.Equal(1, Pictures(F22("PIC", [0, .. "PNG"u8, 3, 0, 1, 2])));
        Assert.Equal(0, Pictures(F22("PIC", [0, .. "XYZ"u8, 3, 0, 1, 2])));
        Assert.Equal(0, Pictures(F22("PIC", [0, .. "JP"u8])));

        int Pictures(byte[] frame) => Mp3(Tag(2, 0, frame)).Pictures;
    }

    [Theory]
    [InlineData(new byte[] { 0, (byte)'a', 0, 1 }, 1)]
    [InlineData(new byte[] { 0, (byte)'a', (byte)'b', 0 }, 0)]
    [InlineData(new byte[] { 0, (byte)'a', (byte)'b', (byte)'c' }, 0)]
    [InlineData(new byte[] { 0, 0, 1 }, 0)]
    public void APictureFrameNeedsAFormatThenData(byte[] body, int expected) => Assert.Equal(expected, Mp3(Tag(3, 0, F23("APIC", body))).Pictures);

    /// <summary>Les tailles : quatre octets pleins en 2.3, sept bits par octet en 2.4.</summary>
    [Fact]
    public void FrameSizesDependOnTheVersion()
    {
        string title = new('t', 300);

        Assert.Equal([$"TITLE={title}", "ALBUM=A"], Shown(Mp3(Tag(3, 0, F23("TIT2", T(0, title)), F23("TALB", T(0, "A"))))));
        Assert.Equal([$"TITLE={title}", "ALBUM=A"], Shown(Mp3(Tag(4, 0, F24("TIT2", T(3, title)), F24("TALB", T(3, "A"))))));
    }

    [Fact]
    public void AnExtendedHeaderIsSkipped()
    {
        Assert.Equal(["TITLE=T"], Shown(Mp3(Tag(3, 0x40, [0, 0, 0, 6, 0, 0, 0, 0, 0, 0], F23("TIT2", T(0, "T"))))));
        Assert.Equal(["TITLE=T"], Shown(Mp3(Tag(4, 0x40, [0, 0, 0, 6, 1, 0], F24("TIT2", T(0, "T"))))));
        Assert.Empty(Mp3(Tag(3, 0x40, [0, 0, 1, 0], F23("TIT2", T(0, "T")))).Comments);
    }

    /// <summary>« FF 00 » ne redevient « FF » que là où la désynchronisation est annoncée : toute l'étiquette avant la 2.4, la trame ensuite.</summary>
    [Fact]
    public void UnsynchronisationIsUndoneOnlyWhereItIsDeclared()
    {
        byte[] raw = [0, 0xFF, 0, (byte)'b', 0xFF];

        Assert.Equal(["TITLE=ÿbÿ"], Shown(Mp3(Tag(4, 0, F24("TIT2", raw, 0x02)))));
        Assert.Equal(["TITLE=aÿb"], Shown(Mp3(Tag(4, 0, F24("TIT2", [0, (byte)'a', 0xFF, 0, (byte)'b'], 0x02)))));
        Assert.Equal(["TITLE=ÿ", "TITLE=bÿ"], Shown(Mp3(Tag(4, 0x80, F24("TIT2", raw)))));
        Assert.Equal(["TITLE=ÿ", "TITLE=bÿ"], Shown(Mp3(Tag(3, 0, F23("TIT2", raw)))));
        Assert.Equal(["TITLE=ÿà", "ALBUM=A"], Shown(Mp3(Tag(3, 0x80, [.. "TIT2"u8, 0, 0, 0, 3, 0, 0, 0, 0xFF, 0, 0xE0], F23("TALB", T(0, "A"))))));
        Assert.Equal(["TITLE=ÿa"], Shown(Mp3(Tag(2, 0x80, [.. "TT2"u8, 0, 0, 3, 0, 0xFF, 0, (byte)'a']))));
    }

    [Theory]
    [InlineData(3, 0x80, 4, true, "T")]
    [InlineData(3, 0xA0, 5, true, "T")]
    [InlineData(3, 0x20, 1, false, "T")]
    [InlineData(3, 0x40, 1, false, null)]
    [InlineData(3, 0x0F, 0, false, "T")]
    [InlineData(4, 0x08, 0, true, "T")]
    [InlineData(4, 0x09, 4, true, "T")]
    [InlineData(4, 0x41, 5, false, "T")]
    [InlineData(4, 0x40, 1, false, "T")]
    [InlineData(4, 0x04, 1, false, null)]
    [InlineData(4, 0xB0, 0, false, "T")]
    public void FrameFlagsAnnounceBytesBeforeTheText(int version, byte flags, int before, bool compressed, string? expected)
    {
        byte[] body = [.. Enumerable.Repeat((byte)7, before), .. compressed ? Zlib(T(0, "T")) : T(0, "T")];
        byte[] frame = version == 3 ? F23("TIT2", body, flags) : F24("TIT2", body, flags);

        Assert.Equal(expected is null ? ["ALBUM=A"] : [$"TITLE={expected}", "ALBUM=A"], Shown(Mp3(Tag((byte)version, 0, frame, version == 3 ? F23("TALB", T(0, "A")) : F24("TALB", T(0, "A"))))));
    }

    [Fact]
    public void AFrameThatCannotBeUnpackedIsIgnored() => Assert.Equal(["ALBUM=A"], Shown(Mp3(Tag(4, 0, F24("TIT2", "pas du zlib"u8.ToArray(), 0x08), F24("TIT2", [], 0x40), F24("TIT2", []), F24("TXXX", []), F24("RVAD", [0]), F24("TALB", T(0, "A"))))));

    [Fact]
    public void PaddingEndsTheTag()
    {
        Assert.Equal(["TITLE=T"], Shown(Mp3(Tag(3, 0, F23("TIT2", T(0, "T")), new byte[30]))));
        Assert.Equal(["TITLE=T"], Shown(Mp3(Tag(3, 0, F23("TIT2", T(0, "T")), "reste"u8.ToArray()))));
        Assert.Equal(["TITLE=T"], Shown(Mp3(Tag(3, 0, F23("TIT2", T(0, "T")), [0, .. "XYZ"u8], new byte[10]))));
    }

    [Fact]
    public void ADamagedTagSaysWhy()
    {
        byte[] good = Tag(3, 0, F23("TIT2", T(0, "Titre")));

        Assert.Equal(TruncatedTag, Failure(".mp3", good[..^1]));

        for (int kept = 3; kept < 10; kept++)
            Assert.Equal(TruncatedTag, Failure(".mp3", good[..kept]));

        Assert.Equal(TruncatedTag, Failure(".mp3", [.. "ID3"u8, 3, 0, 0, 0, 0]));
        Assert.Equal("ID3v2.2 compressé non pris en charge", Failure(".mp3", Tag(2, 0x40)));
        Assert.Equal("étiquette ID3 abîmée : trame 'fin?' invalide", Failure(".mp3", Tag(3, 0, F23("TIT2", T(0, "T")), F23("fin?", []))));
        Assert.Equal("étiquette ID3 abîmée : trame 'T\0\0\0' invalide", Failure(".mp3", Tag(3, 0, F23("T\0\0\0", []))));
        Assert.Equal("étiquette ID3 abîmée : trame 'tt2' invalide", Failure(".mp3", Tag(2, 0, F22("tt2", []))));
        Assert.Equal("trame TALB déborde de l'étiquette", Failure(".mp3", Tag(3, 0, F23("TIT2", T(0, "T")), [.. "TALB"u8, 0, 0, 0, 3, 0, 0, 0, (byte)'A'])));
    }

    // --- Ce que disent les trames ---

    [Fact]
    public void TextIsDecodedAndCutAsItsEncodingSays()
    {
        Assert.Equal(["a", "é"], Titles(0, [(byte)'a', 0, 0, 0xE9, 0]));
        Assert.Equal(["a"], Titles(0, [0, (byte)'a']));
        Assert.Equal(["é", "b"], Titles(3, [.. "é"u8, 0, .. "b"u8]));
        Assert.Equal(["é"], Titles(9, [0xE9]));
        Assert.Equal(["aĀ", "b"], Titles(1, [0xFF, 0xFE, (byte)'a', 0, 0, 1, 0, 0, 0xFF, 0xFE, (byte)'b', 0]));
        Assert.Equal(["a", "b"], Titles(1, [0xFE, 0xFF, 0, (byte)'a', 0, 0, 0, (byte)'b']));
        Assert.Equal(["a"], Titles(1, [(byte)'a', 0]));
        Assert.Equal(["a", "Ā"], Titles(2, [0, (byte)'a', 0, 0, 1, 0, 0, 0]));
        Assert.Equal(["a\ufffd"], Titles(1, [(byte)'a', 0, (byte)'b']));
        Assert.Equal(["a\ufffd"], Titles(1, [(byte)'a', 0, 0]));

        IEnumerable<string> Titles(byte encoding, byte[] text) => Mp3(Tag(4, 0, F24("TIT2", [encoding, .. text]))).Values("TITLE");
    }

    [Theory]
    [InlineData("4", "TRACKNUMBER=4")]
    [InlineData(" 4 / 9 ", "TRACKNUMBER=4 TRACKTOTAL=9 TOTALTRACKS=9")]
    [InlineData("10/12", "TRACKNUMBER=10 TRACKTOTAL=12 TOTALTRACKS=12")]
    [InlineData("/7", "TRACKTOTAL=7 TOTALTRACKS=7")]
    [InlineData("4/", "TRACKNUMBER=4")]
    [InlineData("/", "")]
    [InlineData("", "")]
    public void ATrackNumberMayCarryItsTotal(string text, string expected) => Assert.Equal(expected, string.Join(' ', Shown(Mp3(Tag(3, 0, F23("TRCK", T(0, text)))))));

    [Fact]
    public void AnAnnouncedGroupByteIsNotText() => Assert.Equal(["TITLE=é"], Shown(Mp3(Tag(4, 0, F24("TIT2", [7, .. T(3, "é")], 0x40)))));

    [Fact]
    public void ABigEndianDescriptionEndsAtItsDoubleZero()
    {
        Assert.Equal(["D=x"], Shown(Mp3(Tag(4, 0, F24("TXXX", [2, 0, (byte)'D', 0, 0, 0, (byte)'x'])))));
        Assert.Equal(["=x"], Shown(Mp3(Tag(4, 0, F24("TXXX", [2, 0, 0, 0, (byte)'x'])))));
    }

    [Fact]
    public void DescribedFramesTakeTheirVorbisName()
    {
        byte[] bom = [0xFF, 0xFE];

        Assert.Equal(["MUSICBRAINZ_ALBUMID=x", "Humeur=gaie", "Humeur=vive", "RELEASETYPE=album", "=v"], Shown(Mp3(Tag(4, 0,
            F24("TXXX", T(3, "MusicBrainz Album Id", "x")), F24("TXXX", T(0, "Humeur", "gaie", "vive")), F24("TXXX", [1, .. bom, .. Encoding.Unicode.GetBytes("MusicBrainz Album Type"), 0, 0, .. bom, .. Encoding.Unicode.GetBytes("album")]),
            F24("TXXX", T(0, "", "v")), F24("TXXX", T(0, "sans valeur")), F24("TXXX", [1, .. bom, (byte)'a', 0]), F24("TXXX", [0])))));
    }

    [Fact]
    public void OnlyTheMusicBrainzIdentifierIsKept()
    {
        Assert.Equal(["MUSICBRAINZ_TRACKID=x"], Ufid([.. "http://musicbrainz.org"u8, 0, (byte)'x']));
        Assert.Equal(["MUSICBRAINZ_TRACKID=abc-\ufffd"], Ufid([.. "http://musicbrainz.org"u8, 0, .. "abc-"u8, 0xFF]));
        Assert.Empty(Ufid([.. "http://ailleurs.org"u8, 0, (byte)'x']));
        Assert.Empty(Ufid([.. "http://musicbrainz.org"u8, 0]));
        Assert.Empty(Ufid("http://musicbrainz.org"u8.ToArray()));

        IEnumerable<string> Ufid(byte[] body) => Shown(Mp3(Tag(3, 0, F23("UFID", body))));
    }

    [Theory]
    [InlineData("TYER=2001 TDAT=1503", "DATE=2001-03-15")]
    [InlineData("TYER=2001", "DATE=2001")]
    [InlineData("TYER=2001 TDAT=15", "DATE=2001")]
    [InlineData("TYER=01 TDAT=1503", "DATE=01")]
    [InlineData("TDAT=1503", "")]
    [InlineData("TYER= TDAT=1503", "")]
    [InlineData("TDRC=2008-05-06 TYER=1970", "DATE=2008-05-06")]
    [InlineData("TORY=1990 TYER=2001", "DATE=2001 ORIGINALYEAR=1990")]
    [InlineData("TORY=1990 TXXX=ORIGINALYEAR\01989", "ORIGINALYEAR=1989")]
    [InlineData("TCOM=Personne TCON=(17)Rock TCON=(RX) TCON=Jazz", "GENRE=Rock GENRE=(RX) GENRE=Jazz")]
    public void OldDatesAndGenresAreRewritten(string frames, string expected) => Assert.Equal(expected, string.Join(' ', Shown(Mp3(Tag(3, 0, [.. frames.Split(' ').Select(x => x.Split('=')).Select(x => F23(x[0], T(0, x[1])))])))));

    // --- Durée d'un MP3 ---

    /// <summary>Trois trames à débit constant ; `length` est la longueur d'une trame selon la norme.</summary>
    [Theory]
    [InlineData(0xFB, 0x90, 417, 128)]
    [InlineData(0xFB, 0x92, 418, 128)]
    [InlineData(0xFB, 0x94, 384, 128)]
    [InlineData(0xFB, 0x98, 576, 128)]
    [InlineData(0xFB, 0x10, 104, 32)]
    [InlineData(0xFB, 0xE0, 1044, 320)]
    [InlineData(0xF3, 0x80, 208, 64)]
    [InlineData(0xF3, 0x82, 209, 64)]
    [InlineData(0xE3, 0x80, 417, 64)]
    [InlineData(0xFD, 0x80, 417, 128)]
    [InlineData(0xF5, 0x80, 417, 64)]
    [InlineData(0xFF, 0x40, 136, 128)]
    [InlineData(0xFF, 0x42, 140, 128)]
    [InlineData(0xF7, 0x40, 136, 64)]
    public void AConstantBitrateGivesTheDuration(byte second, byte third, int length, int bitrate)
    {
        byte[] sound = Sound([0xFF, second, third, 0], length);
        double expected = 3 * length * 8 / (bitrate * 1000.0);

        Assert.Equal(expected, Mp3(sound).Duration);
        Assert.Equal(expected, Mp3([.. "du bruit"u8, .. sound]).Duration);
        Assert.Equal(expected, Mp3([.. sound, .. "TAG"u8, .. new byte[125]]).Duration);
    }

    [Theory]
    [InlineData(0xFE, 0xFB, 0x90)]
    [InlineData(0xFF, 0x7B, 0x90)]
    [InlineData(0xFF, 0xDB, 0x90)]
    [InlineData(0xFF, 0xEB, 0x90)]
    [InlineData(0xFF, 0xF9, 0x90)]
    [InlineData(0xFF, 0xFB, 0x00)]
    [InlineData(0xFF, 0xFB, 0xF0)]
    [InlineData(0xFF, 0xFB, 0x9C)]
    public void AnImpossibleFrameHeaderIsNotSound(byte first, byte second, byte third) => Assert.Equal(NotMp3, Failure(".mp3", [first, second, third, 0, .. new byte[100]]));

    /// <summary>L'en-tête Xing ou Info suit la trame et ses informations, dont la taille dépend du format, de la stéréo et du CRC.</summary>
    [Theory]
    [InlineData(0xFB, 0x00, 36, "Xing", 1152, 44100)]
    [InlineData(0xFB, 0x00, 36, "Info", 1152, 44100)]
    [InlineData(0xFB, 0xC0, 21, "Xing", 1152, 44100)]
    [InlineData(0xFB, 0x80, 36, "Xing", 1152, 44100)]
    [InlineData(0xFA, 0x00, 38, "Xing", 1152, 44100)]
    [InlineData(0xFF, 0x00, 36, "Xing", 384, 44100)]
    [InlineData(0xF3, 0x00, 21, "Xing", 576, 22050)]
    [InlineData(0xF3, 0xC0, 13, "Info", 576, 22050)]
    [InlineData(0xE3, 0xC0, 13, "Info", 576, 11025)]
    public void AVariableBitrateGivesItsNumberOfFrames(byte second, byte fourth, int at, string mark, int samples, int rate)
    {
        byte[] sound = Sound([0xFF, second, 0x90, fourth], second == 0xFB || second == 0xFA ? 417 : second == 0xF3 ? 261 : second == 0xFF ? 312 : 522);
        Encoding.ASCII.GetBytes(mark).CopyTo(sound, at);
        (sound[at + 7], sound[at + 10], sound[at + 11]) = (1, 0x10, 0x01);
        double expected = 4097.0 * samples / rate;

        Assert.Equal(expected, Mp3(sound).Duration);
        Assert.Equal(expected, Mp3([.. "du bruit"u8, .. sound]).Duration);
        Assert.Equal(expected, Mp3(sound[..(at + 12)]).Duration);

        double constant = Mp3(Sound([0xFF, second, 0x90, fourth], sound.Length / 3)).Duration!.Value;
        sound[at + 7] = 2;
        Assert.Equal(constant, Mp3(sound).Duration);

        sound[at + 7] = 1;
        Assert.Equal(constant * (at + 11) / sound.Length, Mp3(sound[..(at + 11)]).Duration!.Value, 1e-12);
        Assert.Equal(constant * (at + 2) / sound.Length, Mp3(sound[..(at + 2)]).Duration!.Value, 1e-12);
    }

    [Fact]
    public void AVbriHeaderGivesItsNumberOfFrames()
    {
        byte[] sound = Sound([0xFF, 0xF3, 0x90, 0], 261);
        "VBRI"u8.CopyTo(sound.AsSpan(36));
        (sound[52], sound[53]) = (0x10, 0x01);
        double expected = 4097.0 * 576 / 22050;

        Assert.Equal(expected, Mp3(sound).Duration);
        Assert.Equal(expected, Mp3([.. "du bruit"u8, .. sound]).Duration);
        Assert.Equal(expected, Mp3(sound[..54]).Duration);
        Assert.Equal(53 * 8 / 80000.0, Mp3(sound[..53]).Duration);
        Assert.Equal(38 * 8 / 80000.0, Mp3(sound[..38]).Duration);
    }

    /// <summary>Une trame compte si la suivante commence où elle finit, ou si le fichier s'arrête avant.</summary>
    [Fact]
    public void AFrameIsCheckedAgainstTheNextOne()
    {
        byte[] header = [0xFF, 0xFB, 0x90, 0];
        byte[] frame = [.. header, .. new byte[413]];

        Assert.Equal(417 * 8 / 128000.0, Mp3(frame).Duration);
        Assert.Equal(418 * 8 / 128000.0, Mp3([.. frame, 1]).Duration);
        Assert.Equal(NotMp3, Failure(".mp3", [.. frame, 1, 2]));
        Assert.Equal(NotMp3, Failure(".mp3", [0xFF, 0xFF, 0x90, 0, .. new byte[308], 1, 2]));
        Assert.Equal(5 * 8 / 128000.0, Mp3([.. header, 0]).Duration);
        Assert.Equal(NotMp3, Failure(".mp3", header));
        Assert.Equal(37 * 8 / 128000.0, Mp3([.. "xTAG"u8, .. frame[..37]]).Duration);
    }

    /// <summary>Le son commence après l'étiquette, et après son pied de page en 2.4 seulement.</summary>
    [Fact]
    public void SoundStartsAfterTheTag()
    {
        byte[] sound = Sound([0xFF, 0xFB, 0x90, 0], 417);
        byte[] footer = [.. "3DI"u8, 4, 0, 0, 0xFF, 0xFB, 0x10, 0];
        double expected = 3 * 417 * 8 / 128000.0;
        byte[] header = [0xFF, 0xFB, 0x90, 0];
        header.CopyTo(sound, 100);    // là où finirait la fausse trame du pied de page

        Assert.Equal(expected, Mp3(Tag(3, 0x10, F23("TIT2", T(0, "T"))), sound).Duration);
        Assert.Equal(expected, Mp3(Tag(4, 0, F24("TIT2", T(0, "T"))), sound).Duration);
        Assert.Equal(expected, Mp3(Tag(4, 0x10, F24("TIT2", T(0, "T"))), footer, sound).Duration);
        Assert.Null(Mp3(Tag(4, 0, F24("TIT2", T(0, "T")))).Duration);
    }

    // --- Outils ---

    private string File(string extension, byte[] data)
    {
        string path = Path.Combine(_folder, $"{Guid.NewGuid():N}{extension}");
        System.IO.File.WriteAllBytes(path, data);

        return path;
    }

    private string Failure(string extension, byte[] data) => Assert.Throws<AudioError>(() => AudioTags.Read(File(extension, data))).Message;

    private AudioTags Mp3(params byte[][] parts) => AudioTags.Read(File(".mp3", [.. parts.SelectMany(x => x)]));

    private static byte[] FlacFile(byte[][] blocks) => [.. "fLaC"u8, .. blocks.SelectMany(x => x)];

    private AudioTags Flac(params byte[][] blocks) => AudioTags.Read(File(".flac", FlacFile(blocks)));

    private void FlacFails(string message, params byte[][] blocks) => Assert.Equal(message, Failure(".flac", FlacFile(blocks)));

    private static IEnumerable<string> Shown(AudioTags tags) => tags.Comments.Select(x => $"{x.Name}={x.Value}");

    private static byte[] Block(int kind, byte[] body, bool last = false) => [(byte)(kind | (last ? 0x80 : 0)), .. Big(body.Length)[1..], .. body];

    private static byte[] StreamInfo(int rate = 44100, long samples = 88200, bool last = false) => Block(0, StreamInfoBody(rate, samples), last);

    /// <summary>Le débit sur 20 bits, stéréo en 16 bits, puis les échantillons sur 36 bits.</summary>
    private static byte[] StreamInfoBody(int rate, long samples)
    {
        byte[] body = new byte[34];
        BinaryPrimitives.WriteInt64BigEndian(body.AsSpan(10), ((long)rate << 44) | (1L << 41) | (15L << 36) | samples);

        return body;
    }

    private static byte[] Vorbis(params string[] lines) => [5, 0, 0, 0, .. "essai"u8, .. BitConverter.GetBytes(lines.Length), .. lines.Select(Encoding.UTF8.GetBytes).SelectMany(x => (byte[])[.. BitConverter.GetBytes(x.Length), .. x])];

    private static byte[] Picture(int length, byte[] data) => [.. Big(3), .. Big(9), .. "image/png"u8, .. Big(2), .. "éx"u8[..2], .. Big(1), .. Big(1), .. Big(24), .. Big(0), .. Big(length), .. data];

    private static byte[] Big(int value) => [(byte)(value >> 24), (byte)(value >> 16), (byte)(value >> 8), (byte)value];

    private static byte[] Syncsafe(int value) => [(byte)((value >> 21) & 0x7F), (byte)((value >> 14) & 0x7F), (byte)((value >> 7) & 0x7F), (byte)(value & 0x7F)];

    private static byte[] Tag(byte version, byte flags, params byte[][] frames) => [.. "ID3"u8, version, 0, flags, .. Syncsafe(frames.Sum(x => x.Length)), .. frames.SelectMany(x => x)];

    private static byte[] F22(string id, byte[] body) => [.. Encoding.Latin1.GetBytes(id), .. Big(body.Length)[1..], .. body];

    private static byte[] F23(string id, byte[] body, byte flags = 0) => [.. Encoding.Latin1.GetBytes(id), .. Big(body.Length), 0, flags, .. body];

    private static byte[] F24(string id, byte[] body, byte flags = 0) => [.. Encoding.Latin1.GetBytes(id), .. Syncsafe(body.Length), 0, flags, .. body];

    /// <summary>Une trame de texte en Latin-1 (0) ou UTF-8 (3), ses valeurs séparées par un zéro.</summary>
    private static byte[] T(byte encoding, params string[] values) => [encoding, .. (encoding == 0 ? Encoding.Latin1 : Encoding.UTF8).GetBytes(string.Join('\0', values))];

    private static byte[] Zlib(byte[] data)
    {
        using MemoryStream output = new();

        using (ZLibStream zlib = new(output, CompressionLevel.Optimal))
            zlib.Write(data);

        return output.ToArray();
    }

    private static byte[] Sound(byte[] header, int length) => [.. Enumerable.Repeat((byte[])[.. header, .. new byte[length - header.Length]], 3).SelectMany(x => x)];
}
