using MediaHub.Catalog;

namespace MediaHub.Tests;

/// <summary>Les badges d'une vidéo (qualité, HDR, langues) et ceux d'une saison.</summary>
public sealed class VideoBadgeReaderTests : IDisposable
{
    private readonly string _folder = Directory.CreateTempSubdirectory("media-hub-api-").FullName;
    private readonly VideoBadgeReader _reader;

    public VideoBadgeReaderTests() => _reader = new VideoBadgeReader(new HubConfig([new MediaLibrary("films", "Films", "movies", _folder)], _folder, System.Net.IPAddress.Loopback, 0, false));

    public void Dispose() => Directory.Delete(_folder, true);

    [Theory]
    [InlineData(3200, 0, "4k")]
    [InlineData(0, 1800, "4k")]
    [InlineData(3199, 1799, "fullhd")]
    [InlineData(1800, 0, "fullhd")]
    [InlineData(0, 1000, "fullhd")]
    [InlineData(1799, 999, "hd")]
    [InlineData(1200, 0, "hd")]
    [InlineData(0, 700, "hd")]
    [InlineData(1199, 699, "sd")]
    [InlineData(0, 0, "sd")]
    public void TheWidthOrTheHeightGivesTheQuality(double width, double height, string expected) => Assert.Equal(expected, VideoBadgeReader.Quality(width, height));

    [Fact]
    public void AVideoShowsWhatItsProbeSays()
    {
        VideoBadges badges = Read("""{"video": {"width": 1920, "height": 800, "hdr": true}, "audio": [{"lang": "fre"}, {"lang": "eng", "commentary": true}, {"lang": "fr-FR"}, {"lang": "und"}, {"lang": "jpn"}, {}], "subs": [{"lang": "eng"}, {"lang": "fre", "forced": true}]}""")!;

        Assert.Equal(("fullhd", true, "fr ja", "en"), (badges.Quality, badges.Hdr, string.Join(' ', badges.Audio), string.Join(' ', badges.Subs)));
        Assert.Equal(("sd", false, 0, 0), Read("""{"video": {}}""") is VideoBadges empty ? (empty.Quality, empty.Hdr, empty.Audio.Count, empty.Subs.Count) : default);
    }

    [Theory]
    [InlineData(null, "video")]
    [InlineData("{}", "video")]
    [InlineData("""{"video": null}""", "video")]
    [InlineData("abîmé", "video")]
    [InlineData("""{"video": {}}""", "audio")]
    public void AFileWithoutAProbeHasNoBadge(string? probe, string kind) => Assert.Null(Read(probe, kind));

    /// <summary>Les sous-titres posés à côté comptent s'ils portent le nom de la vidéo, sauf les forcés.</summary>
    [Fact]
    public void SubtitlesBesideTheVideoCount()
    {
        foreach (string name in new[] { "Film.fr.srt", "film.ENG.ASS", "Film.forced.de.srt", "Film.force.pt.srt", "Film.forcé.sv.srt", "Film de.vtt", "Film.la.srt", "Film.srt", "Film.it.txt", "Autre.es.srt", "Fil.pt.srt", "Film-commentaire_nl.ssa", "Film.und.srt" })
            File.WriteAllText(Path.Combine(_folder, name), "");

        Assert.Equal(["ja", "de", "nl", "en", "fr"], Read("""{"video": {}, "subs": [{"lang": "ja"}, {"lang": "de"}]}""")!.Subs);
    }

    /// <summary>Le dossier d'une saison n'est lu qu'une fois ; un autre lecteur voit ce qui a changé.</summary>
    [Fact]
    public void AFolderIsReadOnce()
    {
        const string Probe = """{"video": {}}""";
        Assert.Empty(Read(Probe)!.Subs);
        File.WriteAllText(Path.Combine(_folder, "Film.fr.srt"), "");
        Assert.Empty(Read(Probe)!.Subs);
        Assert.Empty(Read(Probe, path: "absent/Film.mkv")!.Subs);
        Assert.Empty(Read(Probe, path: "../Film.mkv")!.Subs);
        Assert.Empty(Read(Probe, library: "autre")!.Subs);
    }

    [Fact]
    public void ASeasonShowsWhatItsEpisodesShare()
    {
        VideoBadges season = VideoBadgeReader.OfSeason([new("hd", true, ["fr", "en"], ["fr", "en"]), new("fullhd", true, ["en", "fr"], ["en"]), new("sd", false, ["en"], ["en", "fr"])]);

        Assert.Equal(("fullhd", false, "en", "en"), (season.Quality, season.Hdr, string.Join(' ', season.Audio), string.Join(' ', season.Subs)));
        Assert.Equal(("sd", true), VideoBadgeReader.OfSeason([new("4k", true, [], []), new("sd", true, [], []), new("sd", true, [], [])]) is { } most ? (most.Quality, most.Hdr) : default);
    }

    private VideoBadges? Read(string? probe, string kind = "video", string path = "Film.mkv", string library = "films") => _reader.Read(new EntryRow("f1", "i1", library, path, kind, null, null, null, "Film", "", 0, 0, default, probe, 0));
}
