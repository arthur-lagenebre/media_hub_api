using System.Diagnostics.CodeAnalysis;
using System.Text.Json;
using System.Text.Json.Nodes;
using MediaHub.Http;
using MediaHub.Playback;

namespace MediaHub.Tests;

/// <summary>Ce que ffprobe dit d'un fichier, réduit au résumé gardé en base, puis la décision et la commande ffmpeg. Les valeurs attendues sont celles du hub Python ; ffprobe est ici un petit script.</summary>
public sealed class ProbeTests : IDisposable
{
    private const string Caps = """{"video": ["h264"], "audio": ["aac"], "containers": ["mp4"]}""";
    private const string EmptySummary = """{"container":"","duration":0,"bitrate":0,"size":0,"video":null,"audio":[],"subs":[],"chapters":[],"probe_version":1}""";

    private readonly string _folder = Directory.CreateTempSubdirectory("media-hub-api-").FullName;

    public void Dispose() => Directory.Delete(_folder, true);

    // ---- résumé

    [Fact]
    public void AFilmIsSummarized()
    {
        const string Raw = """
            {"format": {"format_name": "matroska,webm", "duration": "5400.123400", "bit_rate": "8000000", "size": "123456789"},
             "streams": [
              {"codec_type": "video", "codec_name": "mjpeg", "disposition": {"attached_pic": 1}},
              {"codec_type": "video", "codec_name": "hevc", "profile": "Main 10", "width": 3840, "height": 1600, "avg_frame_rate": "24000/1001", "bits_per_raw_sample": "10", "pix_fmt": "yuv420p10le", "color_transfer": "smpte2084", "bit_rate": "7000000", "disposition": {"attached_pic": 0}},
              {"codec_type": "video", "codec_name": "h264"},
              {"codec_type": "audio", "codec_name": "eac3", "channels": 6, "tags": {"LANGUAGE": "fre", "Title": "VF"}, "disposition": {"default": 1}},
              {"codec_type": "subtitle", "codec_name": "subrip", "tags": {"language": "fre", "title": "Forcés"}, "disposition": {"forced": 1, "default": 1}},
              {"codec_type": "audio", "codec_name": "pcm_s16le", "disposition": {"comment": 1}},
              {"codec_type": "audio", "codec_name": "aac", "channels": 1, "disposition": {"visual_impaired": 1}},
              {"codec_type": "subtitle", "codec_name": "hdmv_pgs_subtitle"},
              {"codec_type": "data"}],
             "chapters": [{"start_time": "0.000000", "end_time": "60.5", "tags": {"title": "Intro"}}]}
            """;

        Assert.Equal("""{"container":"mkv","duration":5400.1234,"bitrate":8000000,"size":123456789,"video":{"codec":"hevc","profile":"Main 10","width":3840,"height":1600,"fps":23.976,"depth":10,"pix_fmt":"yuv420p10le","hdr":true,"bitrate":7000000},"audio":[{"index":0,"codec":"eac3","channels":6,"lang":"fre","title":"VF","default":true,"commentary":false},{"index":1,"codec":"pcm_s16le","channels":2,"lang":"","title":"","default":false,"commentary":true},{"index":2,"codec":"aac","channels":1,"lang":"","title":"","default":false,"commentary":true}],"subs":[{"index":0,"codec":"subrip","lang":"fre","title":"Forc\u00E9s","forced":true,"default":true,"text":true},{"index":1,"codec":"hdmv_pgs_subtitle","lang":"","title":"","forced":false,"default":false,"text":false}],"chapters":[{"title":"Intro","start":0,"end":60.5}],"probe_version":1}""", Summary(Raw));
    }

    [Theory]
    [InlineData("{}")]
    [InlineData("""{"streams": null, "format": null, "chapters": null}""")]
    [InlineData("""{"streams": [], "format": {"format_name": ""}, "chapters": {}}""")]
    public void AnEmptyAnswerGivesAnEmptySummary(string raw) => Assert.Equal(EmptySummary, Summary(raw));

    [Theory]
    [InlineData("matroska,webm", "mkv")]
    [InlineData("webm,matroska", "mkv")]
    [InlineData("webm", "webm")]
    [InlineData("mov,mp4,m4a,3gp,3g2,mj2", "mp4")]
    [InlineData("m4a,mp4", "mp4")]
    [InlineData("avi", "avi")]
    [InlineData("mpegts,autre", "mpegts")]
    public void TheContainerIsNamedByItsFamily(string names, string expected) => Assert.Equal(expected, Summarized($$$"""{"format": {"format_name": "{{{names}}}"}}""")["container"]!.GetValue<string>());

    [Theory]
    [InlineData("25/1", 25.0)]
    [InlineData("24000/1001", 23.976)]
    [InlineData("30", 30.0)]
    [InlineData("5", 5.0)]
    [InlineData("30/", 30.0)]
    [InlineData("1/3", 0.333)]
    [InlineData("0/0", 0.0)]
    [InlineData("25/0", 0.0)]
    [InlineData("x/1", 0.0)]
    [InlineData("25/x", 0.0)]
    [InlineData("", 0.0)]
    public void TheFrameRateIsAFraction(string text, double expected) => Assert.Equal(expected, Video($"\"avg_frame_rate\": \"{text}\"")["fps"]!.GetValue<double>());

    [Theory]
    [InlineData("\"bits_per_raw_sample\": \"12\", \"pix_fmt\": \"yuv420p10le\"", 12L)]
    [InlineData("\"bits_per_raw_sample\": 9", 9L)]
    [InlineData("\"bits_per_raw_sample\": \"N/A\", \"pix_fmt\": \"yuv420p10le\"", 10L)]
    [InlineData("\"bits_per_raw_sample\": \"\", \"pix_fmt\": \"p010le\"", 10L)]
    [InlineData("\"pix_fmt\": \"yuv420p\"", 8L)]
    [InlineData("\"codec_name\": \"h264\"", 8L)]
    public void TheDepthIsTheOneAnnouncedOrGuessed(string fields, long expected) => Assert.Equal(expected, Video(fields)["depth"]!.GetValue<long>());

    [Theory]
    [InlineData("smpte2084", true)]
    [InlineData("arib-std-b67", true)]
    [InlineData("bt709", false)]
    public void TwoTransfersAreHdr(string transfer, bool expected) => Assert.Equal(expected, Video($"\"color_transfer\": \"{transfer}\"")["hdr"]!.GetValue<bool>());

    [Fact]
    public void ADepthTooLongForANumberIsTheLargest() => Assert.Equal(long.MaxValue, Video("\"bits_per_raw_sample\": \"99999999999999999999\"")["depth"]!.GetValue<long>());

    // ---- chapitres

    [Theory]
    [InlineData("""{"start_time": "0", "end_time": "10"}, {"start_time": "10", "end_time": "20"}""", "0-10 10-20")]
    [InlineData("""{"start_time": "10"}, {"start_time": "0"}""", "0-10 10-100")]
    [InlineData("""{"start_time": "5", "end_time": "5"}, {"start_time": "8", "end_time": "3"}""", "5-8 8-100")]
    [InlineData("""{"start_time": "5", "end_time": "200"}""", "5-100")]
    [InlineData("""{"start_time": "100"}, {"start_time": "150", "end_time": "160"}""", "")]
    [InlineData("""{"start_time": "5", "end_time": "7"}, {"start_time": "5.0001", "end_time": "9"}""", "5-7")]
    [InlineData("""{"start_time": "1.23456", "end_time": 2.34567}""", "1.235-2.346")]
    [InlineData("""{"start_time": "-1", "end_time": "3"}, {"start_time": "x"}, {"start_time": true, "end_time": "3"}, {"start_time": "inf"}, {"start_time": "nan"}, {"end_time": "4"}, 5, null""", "")]
    [InlineData("""{"start_time": "-0", "end_time": "3"}""", "0-3")]
    [InlineData("""{"start_time": "2", "end_time": false}, {"start_time": "4", "end_time": "-3"}""", "2-4 4-100")]
    public void ChaptersFollowEachOther(string chapters, string expected) => Assert.Equal(expected, Chapters(chapters, "100"));

    /// <summary>Entre deux millièmes, c'est la valeur exacte du nombre qui compte, puis le chiffre pair.</summary>
    [Theory]
    [InlineData("0.0005", "0.001-9")]
    [InlineData("0.0025", "0.003-9")]
    [InlineData("0.0055", "0.005-9")]
    [InlineData("0.0625", "0.062-9")]
    [InlineData("1e300", "")]
    public void AChapterStartsAtTheNearestMillisecond(string start, string expected) => Assert.Equal(expected, Chapters($$"""{"start_time": "{{start}}", "end_time": "9"}""", "100"));

    [Fact]
    public void WithoutADurationALastChapterNeedsItsEnd()
    {
        Assert.Equal("0-10", Chapters("""{"start_time": "0"}, {"start_time": "10"}""", "0"));
        Assert.Equal("0-10 10-900", Chapters("""{"start_time": "0"}, {"start_time": "10", "end_time": "900"}""", "0"));
        Assert.Equal("0-0.5", Chapters("""{"start_time": "0", "end_time": "900"}""", "0.5"));
    }

    [Fact]
    public void TwoHundredChaptersAreKept()
    {
        string many = string.Join(',', Enumerable.Range(0, 205).Select(x => $$"""{"start_time": "{{x}}"}"""));
        string[] kept = Chapters(many, "1000").Split(' ');

        Assert.Equal((200, "199-200"), (kept.Length, kept[^1]));
        Assert.Equal("199-1000", Chapters(string.Join(',', Enumerable.Range(0, 200).Select(x => $$"""{"start_time": "{{x}}"}""")), "1000").Split(' ')[^1]);
    }

    [Theory]
    [InlineData("{\"title\": \"  Le   début \\n\"}", "Le début")]
    [InlineData("{\"TITLE\": \"Un\"}", "Un")]
    [InlineData("{\"title\": 5}", "")]
    [InlineData("{}", "")]
    [InlineData("{\"title\": null}", "")]
    [InlineData("null", "")]
    public void AChapterTitleIsPlainText(string tags, string expected) => Assert.Equal(expected, FirstChapter(tags)["title"]!.GetValue<string>());

    [Fact]
    public void AChapterTitleIsCutAt120Characters()
    {
        string title = string.Concat(Enumerable.Repeat("😀", 121));

        Assert.Equal(title[..240], FirstChapter($$"""{"title": "{{title}}"}""")["title"]!.GetValue<string>());
    }

    [Theory]
    [InlineData("OP 2", "intro")]
    [InlineData("op2", "intro")]
    [InlineData("ED-1", "credits")]
    [InlineData("Ending", "credits")]
    [InlineData("Opening Scene", null)]
    [InlineData("The Ending", null)]
    [InlineData("Opening Credits", "intro")]
    [InlineData("Main_Titles", "intro")]
    [InlineData("Introduction", "intro")]
    [InlineData("Re-introduction", null)]
    [InlineData("Pré-générique", null)]
    [InlineData("Générique", "credits")]
    [InlineData("GÉNÉRIQUE DE DÉBUT", "intro")]
    [InlineData("Générique d'ouverture", "intro")]
    [InlineData("Générique de l’ouverture", "intro")]
    [InlineData("End-Titles", "credits")]
    [InlineData("1. Outro !", "credits")]
    [InlineData("Introspection", null)]
    [InlineData("Opening Credits\ufffe", "intro")]
    [InlineData("", null)]
    public void OnlyWholeWordsAnnounceAnIntroOrCredits(string title, string? expected) => Assert.Equal(expected, Probe.ChapterSkip(title));

    [Fact]
    public void TheSkipIsReadAgainFromTheTitle()
    {
        var kept = (JsonArray)JsonNode.Parse("""[{"title": "Intro", "start": 0, "skip": "credits"}, {"title": "Scène", "skip": "intro"}, {"start": 5}]""")!;

        Assert.Equal("""[{"title":"Intro","start":0,"skip":"intro"},{"title":"Sc\u00E8ne","skip":null},{"start":5,"skip":null}]""", Probe.WithSkips(kept).ToJsonString());
        Assert.Equal("credits", kept[0]!["skip"]!.GetValue<string>());
    }

    // ---- relecture du résumé gardé

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("{}")]
    [InlineData("[]")]
    [InlineData("null")]
    [InlineData("{abîmé")]
    public void WhatIsNotASummaryIsNotRead(string? text) => Assert.Null(ProbeSummary.Parse(text));

    [Fact]
    public void MissingFieldsHaveADefault()
    {
        ProbeSummary probe = ProbeSummary.Parse("""{"audio": [{}, 5, {"index": 3, "channels": 1, "default": true}], "subs": [{}], "duration": "x", "bitrate": "inf"}""")!;

        Assert.Equal(("", 0.0, 0L, null, 0), (probe.Container, probe.Duration, probe.Bitrate, probe.Video, probe.Chapters.Count));
        Assert.Equal([new AudioTrack(0, "", 2, "", "", false, false), new AudioTrack(3, "", 1, "", "", true, false)], probe.Audio);
        Assert.Equal([new SubTrack(0, "", "", "", false, false, false)], probe.Subs);
    }

    [Fact]
    public void ASummaryIsReadAsItWasWritten()
    {
        ProbeSummary probe = ProbeSummary.Parse("""{"container": "mkv", "duration": 12.5, "bitrate": 5, "video": {"codec": "hevc", "width": 1, "height": 2, "depth": 10, "hdr": true}, "subs": [{"index": 1, "codec": "ass", "lang": "fre", "title": "T", "forced": true, "default": true, "text": true}], "chapters": [{"title": "A"}]}""")!;

        Assert.Equal(("mkv", 12.5, 5L, "hevc", 1L, 2L, 10L, true, 1), (probe.Container, probe.Duration, probe.Bitrate, probe.Video!.Codec, probe.Video.Width, probe.Video.Height, probe.Video.Depth, probe.Video.Hdr, probe.Chapters.Count));
        Assert.Equal([new SubTrack(1, "ass", "fre", "T", true, true, true)], probe.Subs);
        Assert.Null(probe.DefaultAudio);
    }

    [Theory]
    [InlineData("""{"index": 0}, {"index": 1, "default": true}""", 1)]
    [InlineData("""{"index": 0}, {"index": 1, "default": true, "commentary": true}""", 0)]
    [InlineData("""{"index": 0, "default": true, "commentary": true}, {"index": 1, "default": true}""", 1)]
    [InlineData("""{"index": 0, "commentary": true}, {"index": 1}""", 0)]
    public void TheDefaultTrackIsNotACommentary(string tracks, int expected) => Assert.Equal(expected, ProbeSummary.Parse($$"""{"audio": [{{tracks}}]}""")!.DefaultAudio!.Index);

    // ---- décision

    [Theory]
    [InlineData("mp4", "[]", "direct", "")]
    [InlineData("webm", "[]", "direct", "")]
    [InlineData("mkv", "[]", "remux", "conteneur mkv non lu par ce lecteur")]
    [InlineData("mkv", "[\"mkv\"]", "direct", "")]
    [InlineData("webm", "[\"mp4\", 5]", "remux", "conteneur webm non lu par ce lecteur")]
    [InlineData("webm", "[\"mkv\"]", "direct", "")]
    public void APlayerThatSaysNothingReadsMp4AndWebm(string container, string containers, string mode, string why) => Assert.Equal((mode, why), Decided(Film(container: container), $$"""{"video": ["h264"], "audio": ["aac"], "containers": {{containers}}}"""));

    [Theory]
    [InlineData("hevc", 8, false, "\"hevc\"", "false", "direct", "")]
    [InlineData("hevc", 10, false, "\"hevc\"", "false", "transcode", "image 10 bits / HDR non lisible par ce lecteur")]
    [InlineData("hevc", 10, false, "\"hevc\", \"hevc10\"", "false", "direct", "")]
    [InlineData("hevc", 10, true, "\"hevc\", \"hevc10\"", "false", "transcode", "image 10 bits / HDR non lisible par ce lecteur")]
    [InlineData("hevc", 10, true, "\"hevc\", \"hevc10\"", "true", "direct", "")]
    [InlineData("hevc", 10, true, "\"hevc10\"", "true", "transcode", "image hevc non lisible par ce lecteur")]
    public void TenBitsAndHdrMustBeAnnounced(string codec, int depth, bool hdr, string video, string readsHdr, string mode, string why) => Assert.Equal((mode, why), Decided(Film(codec: codec, depth: depth, hdr: hdr), $$"""{"video": [{{video}}], "audio": ["aac"], "hdr": {{readsHdr}}}"""));

    [Theory]
    [InlineData("""{"height": 1080}""", 0, "direct", "")]
    [InlineData("""{"height": 1079}""", 0, "transcode", "image 1080 p au-delà de 1079 p")]
    [InlineData("""{"height": 720.5}""", 0, "transcode", "image 1080 p au-delà de 720.5 p")]
    [InlineData("""{"height": 0}""", 0, "direct", "")]
    [InlineData("""{"height": "720"}""", 0, "direct", "")]
    [InlineData("""{"height": 720}""", 1080, "direct", "")]
    [InlineData("""{}""", 1, "transcode", "image 1080 p au-delà de 1 p")]
    public void TheHeightAskedReplacesTheOneOfThePlayer(string more, long asked, string mode, string why) => Assert.Equal((mode, why), Decided(Film(), Merge(Caps, more), maxHeight: asked));

    [Theory]
    [InlineData(1_050_000L, 1000L, "direct", "")]
    [InlineData(1_051_000L, 1000L, "transcode", "débit 1.1 Mb/s au-delà de 1.0 Mb/s demandés")]
    [InlineData(12_340_000L, 2600L, "transcode", "débit 12.3 Mb/s au-delà de 2.6 Mb/s demandés")]
    [InlineData(150_000L, 50L, "transcode", "débit 0.1 Mb/s au-delà de 0.1 Mb/s demandés")]
    [InlineData(8_450_000L, 350L, "transcode", "débit 8.4 Mb/s au-delà de 0.3 Mb/s demandés")]
    [InlineData(0L, 1000L, "direct", "")]
    [InlineData(99_000_000L, 0L, "direct", "")]
    [InlineData(2_000L, 1L, "transcode", "débit 0.0 Mb/s au-delà de 0.0 Mb/s demandés")]
    public void TheBitrateIsAllowedFivePercentMore(long bitrate, long asked, string mode, string why) => Assert.Equal((mode, why), Decided(Film(bitrate: bitrate), Caps, maxKbps: asked));

    [Theory]
    [InlineData(2, "{}", "direct", "")]
    [InlineData(6, "{}", "remux", "son 6 voies, le lecteur en prend 2")]
    [InlineData(6, """{"channels": 0}""", "remux", "son 6 voies, le lecteur en prend 2")]
    [InlineData(6, """{"channels": "8"}""", "remux", "son 6 voies, le lecteur en prend 2")]
    [InlineData(6, """{"channels": 4.0}""", "remux", "son 6 voies, le lecteur en prend 4.0")]
    [InlineData(6, """{"channels": 6}""", "direct", "")]
    [InlineData(2, """{"channels": 1}""", "remux", "son 2 voies, le lecteur en prend 1")]
    public void ThePlayerTakesTwoChannelsUnlessItSaysMore(int channels, string more, string mode, string why) => Assert.Equal((mode, why), Decided(Film(channels: channels), Merge(Caps, more)));

    [Fact]
    public void EveryReasonIsGiven()
    {
        PlayDecision decision = Probe.Plan(Film(codec: "vp9", audio: "dts", bitrate: 9_000_000), new PlayerCaps([]), maxKbps: 1000, maxHeight: 720);

        Assert.Equal("image vp9 non lisible par ce lecteur | image 1080 p au-delà de 720 p | débit 9.0 Mb/s au-delà de 1.0 Mb/s demandés | son dts non lisible par ce lecteur", string.Join(" | ", decision.Why));
        Assert.Equal(("transcode", 0, false, false), (decision.Mode, decision.Audio, decision.CopyVideo, decision.CopyAudio));
    }

    [Fact]
    public void ASilentFilmIsPlayedWithoutATrack()
    {
        ProbeSummary silent = Film() with { Audio = [] };

        Assert.Equal(("direct", null, true, true), Short(Probe.Plan(silent, Player(Caps))));
        Assert.Equal(("remux", null, true, true), Short(Probe.Plan(silent with { Container = "mkv" }, Player(Caps), audio: 1)));
        Assert.Equal(("transcode", null, false, false), Short(Probe.Plan(silent, Player("{}"))));
    }

    [Fact]
    public void ASoundWithoutAnImageIsConverted() => Assert.Equal(("transcode", ""), Decided(Film() with { Video = null }, Caps, maxHeight: 100));

    [Fact]
    public void ATrackThatDoesNotExistGivesTheDefaultOne()
    {
        ProbeSummary film = Film() with { Audio = [new(0, "aac", 2, "", "", false, false), new(1, "aac", 2, "", "", true, false)] };

        Assert.Equal(("direct", 1, true, true), Short(Probe.Plan(film, Player(Caps))));
        Assert.Equal(("direct", 1, true, true), Short(Probe.Plan(film, Player(Caps), audio: 1)));
        Assert.Equal(("direct", 1, true, true), Short(Probe.Plan(film, Player(Caps), audio: 7)));
        PlayDecision other = Probe.Plan(film, Player(Caps), audio: 0);
        Assert.Equal(("remux", 0, true, true), Short(other));
        Assert.Equal(["autre piste audio que celle par défaut"], other.Why);
    }

    // ---- commande ffmpeg

    [Fact]
    public void ACopiedImageRestartsJustAfterItsKeyframe()
    {
        PlayDecision copy = new("remux", 1, [], true, true);

        Assert.Equal("-v error -nostdin -i f.mkv -map 0:v:0 -map 0:a:1 -sn -dn -map_metadata -1 -map_chapters -1 -c:v copy -c:a copy -movflags frag_keyframe+empty_moov+default_base_moof -f mp4 pipe:1", Command(Film(), copy));
        Assert.Contains("-nostdin -ss 12.750 -i", Command(Film(), copy, start: 12.5));
        Assert.Contains("-nostdin -ss 0.750 -i", Command(Film(), copy, start: 0.5));
        Assert.DoesNotContain("-ss", Command(Film(), copy, start: -1));
        Assert.Contains("-c:v copy -tag:v hvc1 -c:a", Command(Film(codec: "hevc"), copy));
        Assert.Contains("-c:v copy -c:a", Command(Film() with { Video = null }, copy));
    }

    [Fact]
    public void AConvertedImageIsReducedOnlyWhenItIsTooTall()
    {
        PlayDecision convert = new("transcode", null, [], false, false);

        Assert.Equal("-v error -nostdin -ss 12.500 -i f.mkv -map 0:v:0 -sn -dn -map_metadata -1 -map_chapters -1 -c:v libx264 -preset veryfast -crf 21 -profile:v high -level 4.1 -g 48 -sc_threshold 0 -vf format=yuv420p -movflags frag_keyframe+empty_moov+default_base_moof -f mp4 pipe:1", Command(Film(), convert, start: 12.5));
        Assert.Contains("-vf scale=-2:720,format=yuv420p -movflags", Command(Film(), convert, maxHeight: 720));
        Assert.Contains("-vf format=yuv420p", Command(Film(), convert, maxHeight: 1080));
        Assert.Contains("-vf format=yuv420p", Command(Film() with { Video = null }, convert, maxHeight: 720));
        Assert.Contains("-vf format=yuv420p -maxrate 920k -bufsize 2000k -movflags", Command(Film(), convert, maxKbps: 1000));
        Assert.Contains("-maxrate 0k -bufsize 2k", Command(Film(), convert, maxKbps: 1));
        Assert.Contains("-preset slow", string.Join(' ', Probe.FfmpegCommand("f.mkv", Film(), convert, preset: "slow")));
    }

    [Theory]
    [InlineData(6, 2, 224, 2)]
    [InlineData(6, 8, 480, 6)]
    [InlineData(1, 2, 160, 1)]
    [InlineData(6, 0, 160, 1)]
    public void ConvertedSoundKeepsAtMostTheChannelsOfBoth(int source, int player, int rate, int output) => Assert.Contains($"-c:a aac -b:a {rate}k -ac {output} -movflags", Command(Film(channels: source), new PlayDecision("remux", 0, [], true, false), channels: player));

    [Fact]
    public void AnUnknownTrackHasTwoChannels() => Assert.Contains("-map 0:a:4 -sn", Command(Film(channels: 6), new PlayDecision("remux", 4, [], true, false), channels: 8, expected: "-b:a 224k -ac 2"));

    [Theory]
    [InlineData("ac3", true, true)]
    [InlineData("eac3", true, true)]
    [InlineData("ac3", false, false)]
    [InlineData("eac3", false, false)]
    [InlineData("aac", true, false)]
    [InlineData("flac", true, false)]
    public void OnlyACopiedDolbySoundDelaysTheHeader(string codec, bool copied, bool delayed) => Assert.EndsWith($" -movflags frag_keyframe+empty_moov+default_base_moof{(delayed ? "+delay_moov -use_editlist 0" : string.Empty)} -f mp4 pipe:1", Command(Film(audio: codec), new PlayDecision("remux", 0, [], true, copied)));

    [Fact]
    public void TheHeaderFollowsTheChosenTrack()
    {
        ProbeSummary film = Film() with { Audio = [new(0, "aac", 2, "", "", true, false), new(1, "ac3", 6, "", "", false, false)] };

        Assert.DoesNotContain("delay_moov", Command(film, new PlayDecision("remux", 0, [], true, true)));
        Assert.Contains("+delay_moov", Command(film, new PlayDecision("remux", 1, [], true, true)));
        Assert.DoesNotContain("delay_moov", Command(film, new PlayDecision("remux", null, [], true, true)));
    }

    // ---- nombres

    [Theory]
    [InlineData(8.0, "8.0")]
    [InlineData(12.5, "12.5")]
    [InlineData(0.0, "0.0")]
    [InlineData(-3.0, "-3.0")]
    [InlineData(1e300, "1e+300")]
    [InlineData(double.NaN, "NaN")]
    public void ADecimalHasAtLeastOneDecimal(double value, string expected) => Assert.Equal(expected, Probe.Decimal(value));

    [Theory]
    [InlineData(12.5, "12.500")]
    [InlineData(0.0045, "0.004")]
    [InlineData(0.0025, "0.003")]
    [InlineData(0.0625, "0.062")]
    [InlineData(1e16, "10000000000000000.000")]
    public void AnInstantHasThreeDecimals(double value, string expected) => Assert.Equal(expected, Probe.Fixed(value));

    [Theory]
    [InlineData("8", "8")]
    [InlineData("8.0", "8.0")]
    [InlineData("8.50", "8.5")]
    [InlineData("1e2", "100.0")]
    [InlineData("1E2", "100.0")]
    public void ANumberIsShownAsItWasWritten(string json, string expected) => Assert.Equal(expected, Probe.Shown((JsonValue)JsonNode.Parse(json)!));

    // ---- ffprobe

    [Fact]
    public async Task FfprobeIsAskedForEverythingAtOnce()
    {
        string tool = Tool("""{"format": {"format_name": "avi", "size": "5"}}""");
        JsonObject summary = await Probe.RunAsync(tool, "film.avi", TestContext.Current.CancellationToken);

        Assert.Equal(("avi", 5L), (summary["container"]!.GetValue<string>(), summary["size"]!.GetValue<long>()));
        Assert.Equal("-v error -print_format json -show_format -show_streams -show_chapters film.avi", Asked());
    }

    [Theory]
    [InlineData("")]
    [InlineData("[]")]
    [InlineData("null")]
    public async Task AnAnswerWithoutAnythingGivesAnEmptySummary(string output) => Assert.Equal(EmptySummary, (await Probe.RunAsync(Tool(output), "f", TestContext.Current.CancellationToken)).ToJsonString());

    [Fact]
    public async Task ARepeatedKeyKeepsItsLastValue()
    {
        string tool = Tool("""{"format": {"size": "1", "size": "2"}, "chapters": [{"start_time": "0", "end_time": "5", "tags": {"title": "a", "title": "b"}}]}""");
        JsonObject summary = await Probe.RunAsync(tool, "f", TestContext.Current.CancellationToken);

        Assert.Equal((2, "b"), (summary["size"]!.GetValue<long>(), summary["chapters"]![0]!["title"]!.GetValue<string>()));
    }

    [Fact]
    public async Task AFailureOfFfprobeSaysWhy()
    {
        await Fails("ffprobe est introuvable : installe ffmpeg sur le serveur (voir deploy/README.md).", "");
        await Fails("ffprobe a échoué : film illisible", Tool("{}", " film illisible \n", 1));
        await Fails("ffprobe a échoué : " + new string('x', 300), Tool("{}", new string('x', 301), 1));
        await Fails("ffprobe a échoué : x", Tool("{}", "x", 1));
        await Fails("ffprobe a échoué", Tool("{}", "", 3));

        HttpError error = await Assert.ThrowsAsync<HttpError>(() => Probe.RunAsync(Path.Combine(_folder, "absent"), "f", TestContext.Current.CancellationToken));
        Assert.Equal(500, error.Status);
        Assert.StartsWith("ffprobe a échoué : ", error.Message);

        async Task Fails(string message, string tool)
        {
            HttpError refused = await Assert.ThrowsAsync<HttpError>(() => Probe.RunAsync(tool, "f", TestContext.Current.CancellationToken));
            Assert.Equal((500, message), (refused.Status, refused.Message));
        }
    }

    /// <summary>Un nombre infini ou « nan » ne s'écrit pas en JSON : la valeur est inconnue, et la vidéo se lit quand même.</summary>
    [Theory]
    [InlineData("\"nan\"", "24/1", 24)]
    [InlineData("\"-inf\"", "24/1", 24)]
    [InlineData("\"1e999\"", "nan/1", 0)]
    [InlineData("1e999", "inf/1", 0)]
    [InlineData("\"0\"", "1e300/1e-300", 0)]
    public async Task ANumberThatIsNotFiniteIsUnknown(string duration, string rate, double fps)
    {
        string tool = Tool($$$"""{"format": {"format_name": "avi", "duration": {{{duration}}}}, "streams": [{"codec_type": "video", "codec_name": "h264", "avg_frame_rate": "{{{rate}}}"}], "chapters": [{"start_time": "1", "end_time": "5"}]}""");
        JsonObject summary = await Probe.RunAsync(tool, "f", TestContext.Current.CancellationToken);
        ProbeSummary kept = ProbeSummary.Parse(summary.ToJsonString())!;

        Assert.Equal((0.0, "h264", fps, 1), (kept.Duration, kept.Video!.Codec, (double)summary["video"]!["fps"]!, kept.Chapters.Count));
    }

    /// <summary>Une moitié d'emoji, écrite « \ud800 » ou en octets qui ne sont pas de l'UTF-8, devient « � ».</summary>
    [Fact]
    public async Task ATextThatIsNotValidIsReadAnyway()
    {
        string tool = Tool("");
        File.WriteAllBytes(Path.Combine(_folder, "sortie.txt"), [.. """{"streams": [{"codec_type": "audio", "tags": {"title": "a\ud800b", "language": "f"""u8, 0xff, .. "\"}}]}"u8]);
        ProbeSummary kept = ProbeSummary.Parse((await Probe.RunAsync(tool, "f", TestContext.Current.CancellationToken)).ToJsonString())!;

        Assert.Equal(("a\ufffdb", "f\ufffd"), (kept.Audio[0].Title, kept.Audio[0].Lang));
    }

    /// <summary>L'analyse en fond attrape cette exception et passe au fichier suivant.</summary>
    [Theory]
    [InlineData("{")]
    [InlineData("texte")]
    public async Task AnAnswerThatIsNotJsonIsRefused(string output) => await Assert.ThrowsAnyAsync<JsonException>(() => Probe.RunAsync(Tool(output), "f", TestContext.Current.CancellationToken));

    [Theory]
    [InlineData("58.391667,K__\n60.1,___\n", 0, 58.392)]
    [InlineData("58.5,K__\r\n", 0, 58.5)]
    [InlineData("58.5,___\n60,K__\n", 0, 60.0)]
    [InlineData("58.5\n", 0, 60.0)]
    [InlineData("N/A,K__\n", 0, 60.0)]
    [InlineData("inf,K__\n", 0, 60.0)]
    [InlineData("58.5,K__\n", 1, 60.0)]
    [InlineData("", 0, 60.0)]
    [InlineData("\n58.5,K__\n", 0, 60.0)]
    public async Task ACopiedImageStartsAtTheKeyframeBefore(string output, int code, double expected)
    {
        Assert.Equal(expected, await Probe.KeyframeAtAsync(Tool(output, "", code), "f.mkv", 60, TestContext.Current.CancellationToken));
        Assert.Contains("-select_streams v:0 -show_entries packet=pts_time,flags -of csv=p=0 -read_intervals 60.000%+#1 f.mkv", Asked());
    }

    [Theory]
    [InlineData(0.0, 0.0)]
    [InlineData(-5.0, 0.0)]
    public async Task TheBeginningNeedsNoSearch(double at, double expected)
    {
        Assert.Equal(expected, await Probe.KeyframeAtAsync(Tool("58.5,K__\n"), "f.mkv", at, TestContext.Current.CancellationToken));
        Assert.False(File.Exists(Path.Combine(_folder, "demande.txt")));
    }

    [Fact]
    public async Task WithoutFfprobeTheAskedInstantIsKept()
    {
        Assert.Equal(60, await Probe.KeyframeAtAsync("", "f.mkv", 60, TestContext.Current.CancellationToken));
        Assert.Equal(60, await Probe.KeyframeAtAsync(Path.Combine(_folder, "absent"), "f.mkv", 60, TestContext.Current.CancellationToken));
        Assert.Equal(0.5, await Probe.KeyframeAtAsync(Tool("0.5,K__\n"), "f.mkv", 0.7, TestContext.Current.CancellationToken));
    }

    // ---- outils

    /// <summary>Un faux ffprobe : il note ce qu'on lui demande, puis écrit ce texte et rend ce code.</summary>
    private string Tool(string output, string errors = "", int code = 0)
    {
        string At(string name) => Path.Combine(_folder, name);
        File.WriteAllText(At("sortie.txt"), output);
        File.WriteAllText(At("erreurs.txt"), errors);

        if (OperatingSystem.IsWindows())
        {
            File.WriteAllText(At("ffprobe.cmd"), $"@echo off\r\necho %*>\"{At("demande.txt")}\"\r\ntype \"{At("sortie.txt")}\"\r\ntype \"{At("erreurs.txt")}\" 1>&2\r\nexit /b {code}\r\n");

            return At("ffprobe.cmd");
        }

        File.WriteAllText(At("ffprobe"), $"#!/bin/sh\necho \"$@\" > '{At("demande.txt")}'\ncat '{At("sortie.txt")}'\ncat '{At("erreurs.txt")}' >&2\nexit {code}\n");
        File.SetUnixFileMode(At("ffprobe"), UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);

        return At("ffprobe");
    }

    private string Asked() => File.ReadAllText(Path.Combine(_folder, "demande.txt")).Trim();

    private static JsonObject Summarized([StringSyntax("Json")] string raw) => Probe.Summarize((JsonObject)JsonNode.Parse(raw)!);

    private static string Summary(string raw) => Summarized(raw).ToJsonString();

    private static JsonObject Video(string fields) => (JsonObject)Summarized($$"""{"streams": [{"codec_type": "video", {{fields}}}]}""")["video"]!;

    private static JsonObject FirstChapter(string tags) => (JsonObject)Summarized($$"""{"chapters": [{"start_time": "0", "end_time": "5", "tags": {{tags}}}]}""")["chapters"]![0]!;

    private static string Chapters(string chapters, string duration) => string.Join(' ', Summarized($$"""{"format": {"duration": "{{duration}}"}, "chapters": [{{chapters}}]}""")["chapters"]!.AsArray().Select(x => $"{x!["start"]}-{x["end"]}"));

    private static ProbeSummary Film(string container = "mp4", string codec = "h264", long depth = 8, bool hdr = false, string audio = "aac", long channels = 2, long bitrate = 4_000_000) => new(container, 60, bitrate, new VideoTrack(codec, 1920, 1080, depth, hdr, []), [new AudioTrack(0, audio, channels, "", "", true, false)], [], []);

    private static PlayerCaps Player(string caps) => new((JsonObject)JsonNode.Parse(caps)!);

    private static string Merge(string caps, string more)
    {
        var merged = (JsonObject)JsonNode.Parse(caps)!;

        foreach ((string key, JsonNode? value) in (JsonObject)JsonNode.Parse(more)!)
            merged[key] = value?.DeepClone();

        return merged.ToJsonString();
    }

    private static (string Mode, string Why) Decided(ProbeSummary film, string caps, long maxKbps = 0, long maxHeight = 0) => Probe.Plan(film, Player(caps), maxKbps: maxKbps, maxHeight: maxHeight) is var decision ? (decision.Mode, string.Join(" | ", decision.Why)) : default;

    private static (string Mode, int? Audio, bool CopyVideo, bool CopyAudio) Short(PlayDecision decision) => (decision.Mode, decision.Audio, decision.CopyVideo, decision.CopyAudio);

    private static string Command(ProbeSummary film, PlayDecision decision, double start = 0, long maxKbps = 0, long maxHeight = 0, long channels = 2, string expected = "")
    {
        string command = string.Join(' ', Probe.FfmpegCommand("f.mkv", film, decision, start, maxKbps, maxHeight, channels));
        Assert.Contains(expected, command);

        return command;
    }
}
