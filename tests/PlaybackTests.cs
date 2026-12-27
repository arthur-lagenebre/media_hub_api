using System.IO.Compression;
using System.Text;
using System.Text.Json.Nodes;
using MediaHub.Books;
using MediaHub.Media;
using MediaHub.Playback;

namespace MediaHub.Tests;

public sealed class PlaybackTests
{
    private const string Film = """{"container": "mp4", "duration": 60.0, "bitrate": 4000000, "video": {"codec": "h264", "width": 1920, "height": 1080, "depth": 8, "hdr": false}, "audio": [{"index": 0, "codec": "aac", "channels": 2, "lang": "fre", "title": "", "default": true, "commentary": false}, {"index": 1, "codec": "ac3", "channels": 6, "lang": "eng", "title": "", "default": false, "commentary": false}], "subs": [], "chapters": []}""";

    private const string Caps = """{"video": ["h264"], "audio": ["aac"], "containers": ["mp4"]}""";

    [Theory]
    [InlineData("bytes=0-99", 0L, 99L, 206)]
    [InlineData("bytes=100-", 100L, 999L, 206)]
    [InlineData("bytes=-10", 990L, 999L, 206)]
    [InlineData("bytes=990-2000", 990L, 999L, 206)]
    [InlineData("bytes=a-b", 0L, 999L, 200)]
    [InlineData(null, 0L, 999L, 200)]
    [InlineData("bytes=0-1,5-6", 0L, 999L, 200)]
    [InlineData("items=0-1", 0L, 999L, 200)]
    [InlineData("bytes=１-2", 1L, 2L, 206)]
    public void RangesAreReadLikeTheHub(string? header, long start, long end, int status) => Assert.Equal((start, end, status), MediaFiles.RangeBounds(header, 1000));

    [Theory]
    [InlineData("bytes=-0")]
    [InlineData("bytes=1000-")]
    [InlineData("bytes=5-2")]
    public void UnsatisfiableRangesAreRefused(string header) => Assert.Null(MediaFiles.RangeBounds(header, 1000));

    [Theory]
    [InlineData("", "{}", "direct", 0, "", true, true)]
    [InlineData("""{"container": "matroska"}""", "{}", "remux", 0, "conteneur matroska non lu par ce lecteur", true, true)]
    [InlineData("""{"video": {"codec": "hevc", "width": 1920, "height": 1080, "depth": 8, "hdr": false}}""", "{}", "transcode", 0, "image hevc non lisible par ce lecteur", false, false)]
    [InlineData("""{"video": {"codec": "h264", "width": 1920, "height": 1080, "depth": 10, "hdr": false}}""", "{}", "transcode", 0, "image 10 bits / HDR non lisible par ce lecteur", false, false)]
    [InlineData("""{"video": {"codec": "h264", "width": 1920, "height": 1080, "depth": 8, "hdr": true}}""", "{}", "transcode", 0, "image 10 bits / HDR non lisible par ce lecteur", false, false)]
    [InlineData("", """{"height": 720}""", "transcode", 0, "image 1080 p au-delà de 720 p", false, false)]
    public void PlansMatchTheHub(string probeChange, string capsChange, string mode, int audio, string why, bool copyVideo, bool copyAudio)
    {
        PlayDecision decision = Probe.Plan(Summary(probeChange), new PlayerCaps(Merge(Caps, capsChange)));

        Assert.Equal((mode, audio, why, copyVideo, copyAudio), (decision.Mode, decision.Audio, string.Join(" | ", decision.Why), decision.CopyVideo, decision.CopyAudio));
    }

    [Fact]
    public void AnotherAudioTrackIsRemuxed()
    {
        PlayDecision decision = Probe.Plan(Summary(""), new PlayerCaps(Merge(Caps, "")), audio: 1);

        Assert.Equal(("remux", 1, "son ac3 non lisible par ce lecteur | autre piste audio que celle par défaut", true, false), (decision.Mode, decision.Audio, string.Join(" | ", decision.Why), decision.CopyVideo, decision.CopyAudio));
    }

    [Theory]
    [InlineData(1000L, 0L, "débit 4.0 Mb/s au-delà de 1.0 Mb/s demandés")]
    [InlineData(0L, 720L, "image 1080 p au-delà de 720 p")]
    public void LimitsForceAConversion(long maxKbps, long maxHeight, string why)
    {
        PlayDecision decision = Probe.Plan(Summary(""), new PlayerCaps(Merge(Caps, "")), maxKbps: maxKbps, maxHeight: maxHeight);

        Assert.Equal(("transcode", why), (decision.Mode, string.Join(" | ", decision.Why)));
    }

    [Theory]
    [InlineData("Intro", "intro")]
    [InlineData("Opening", "intro")]
    [InlineData("OP", "intro")]
    [InlineData("Générique de fin", "credits")]
    [InlineData("Ending Credits", "credits")]
    [InlineData("ED", "credits")]
    [InlineData("Recap", null)]
    [InlineData("Chapter 3", null)]
    [InlineData("Preview", null)]
    public void ChaptersToSkip(string title, string? expected) => Assert.Equal(expected, Probe.ChapterSkip(title));

    [Theory]
    [InlineData("fr", "Français", "fr", false)]
    [InlineData("fr.forced", "Français · Forcé", "fr", true)]
    [InlineData("eng SDH", "English · SDH", "eng", false)]
    [InlineData("en.sdh.forced", "English · Forcé · SDH", "en", true)]
    [InlineData("pt-BR", "Português", "pt", false)]
    [InlineData("", "Sous-titres", "", false)]
    [InlineData("zz", "zz", "", false)]
    [InlineData("forced", "forced · Forcé", "", true)]
    [InlineData("fre", "Français", "fre", false)]
    public void SideFilesAreDescribed(string tail, string label, string language, bool forced) => Assert.Equal((label, language, forced), Subtitles.DescribeSide(tail));

    [Theory]
    [InlineData(new byte[] { 0x63, 0x61, 0x66, 0xE9 }, "café")]
    [InlineData(new byte[] { 0xEF, 0xBB, 0xBF, 0x63, 0x61, 0x66, 0xC3, 0xA9 }, "café")]
    [InlineData(new byte[] { 0x93, 0x6F, 0x6B, 0x94 }, "“ok”")]
    [InlineData(new byte[] { 0x80, 0x81 }, "\u0080\u0081")]
    public void SubtitleTextIsDecoded(byte[] data, string expected) => Assert.Equal(expected, Subtitles.Decode(data));

    [Fact]
    public void SrtBecomesVtt() => Assert.Equal("WEBVTT\n\n1\n00:00:01.500 --> 00:00:02.000\nSalut\n", Subtitles.SrtToVtt("﻿1\r\n00:00:01,500 --> 00:00:02,000\r\nSalut\r\n"));

    [Fact]
    public void ForcedSubtitlesWhenTheSoundIsUnderstood()
    {
        JsonArray subs = [new JsonObject { ["id"] = "s0", ["lang"] = "fr", ["forced"] = false, ["text"] = true }, new JsonObject { ["id"] = "s1", ["lang"] = "fr", ["forced"] = true, ["text"] = true }, new JsonObject { ["id"] = "s2", ["lang"] = "fr", ["forced"] = false, ["text"] = false }];

        Assert.Equal("s1", Tracks.PickSub(subs, "foreign", ["fr"], "fre", []));
        Assert.Equal("s0", Tracks.PickSub(subs, "foreign", ["fr"], "eng", []));
        Assert.Equal("s1", Tracks.PickSub(subs, "foreign", ["fr"], "eng", ["en"]));
        Assert.Equal("s0", Tracks.PickSub(subs, "always", ["fr"], "fre", []));
        Assert.Null(Tracks.PickSub(subs, "never", ["fr"], "eng", []));
    }

    [Fact]
    public void PreferredAudioSkipsCommentaries()
    {
        List<AudioTrack> audio = [new(0, "aac", 2, "eng", "", true, false), new(1, "aac", 2, "fre", "", false, true), new(2, "ac3", 6, "fre", "", false, false)];

        Assert.Equal(2, Tracks.PickAudio(audio, ["fr", "en"]));
        Assert.Equal(0, Tracks.PickAudio(audio, ["en"]));
        Assert.Null(Tracks.PickAudio(audio, ["de"]));
    }

    [Theory]
    [InlineData("a/./b/../c", "a/c")]
    [InlineData("../x", "../x")]
    [InlineData("a/../../x", "../x")]
    [InlineData("/a//b/", "/a/b")]
    [InlineData("", ".")]
    [InlineData("a/..", ".")]
    public void PathsAreNormalized(string path, string expected) => Assert.Equal(expected, BookFiles.NormPath(path));

    [Theory]
    [InlineData("a%20b", "a b")]
    [InlineData("%C3%A9t%C3%A9", "été")]
    [InlineData("%ZZ%4", "%ZZ%4")]
    [InlineData("%FF", "�")]
    public void HrefsAreUnquoted(string href, string expected) => Assert.Equal(expected, BookFiles.Unquote(href));

    [Fact]
    public void PagesFollowNaturalOrder()
    {
        using var buffer = new MemoryStream();

        using (var archive = new ZipArchive(buffer, ZipArchiveMode.Create, true))
            foreach (string name in new[] { "p10.jpg", "p2.png", "P1.JPG", ".cache.jpg", "__MACOSX/p0.jpg", "notes.txt", "dossier/", "dossier/p3.webp" })
                archive.CreateEntry(name);

        buffer.Position = 0;
        using var read = new ZipArchive(buffer, ZipArchiveMode.Read);

        Assert.Equal("dossier/p3.webp, P1.JPG, p2.png, p10.jpg", string.Join(", ", BookFiles.Pages(read).Select(x => x.FullName)));
    }

    [Theory]
    [InlineData(new byte[] { 0xFF, 0xD8, 0xFF, 0xE0 }, "image/jpeg")]
    [InlineData(new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A }, "image/png")]
    [InlineData(new byte[] { 0x52, 0x49, 0x46, 0x46, 0, 0, 0, 0, 0x57, 0x45, 0x42, 0x50 }, "image/webp")]
    [InlineData(new byte[] { 0x47, 0x49, 0x46, 0x38, 0x39, 0x61 }, "image/jpeg")]
    public void ImagesAreSniffed(byte[] data, string expected) => Assert.Equal(expected, Images.Sniff(data));

    [Theory]
    [InlineData(0L, 0)]
    [InlineData(1L, 160)]
    [InlineData(161L, 320)]
    [InlineData(720L, 720)]
    [InlineData(5000L, 1280)]
    public void WidthsSnapToTheCacheSizes(long width, int expected) => Assert.Equal(expected, Images.SnapWidth(width));

    [Fact]
    public void NoCoverInAFileThatIsNotMatroska()
    {
        string path = Path.GetTempFileName();

        try
        {
            File.WriteAllBytes(path, Encoding.ASCII.GetBytes("pas une vidéo"));
            Assert.Null(Matroska.Cover(path));
            File.WriteAllBytes(path, []);
            Assert.Null(Matroska.Cover(path));
            File.WriteAllBytes(path, [0x1A, 0x45, 0xDF, 0xA3, 0x88, 0x42, 0x82]);
            Assert.Null(Matroska.Cover(path));
        }
        finally
        {
            File.Delete(path);
        }
    }

    private static ProbeSummary Summary(string change) => ProbeSummary.Read(Merge(Film, change));

    private static JsonObject Merge(string text, string change)
    {
        var merged = (JsonObject)JsonNode.Parse(text)!;

        if (change.Length > 0)
            foreach ((string key, JsonNode? value) in (JsonObject)JsonNode.Parse(change)!)
                merged[key] = value?.DeepClone();

        return merged;
    }
}
