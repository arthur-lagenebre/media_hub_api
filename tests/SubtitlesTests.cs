using System.Text;
using System.Text.Json.Nodes;
using MediaHub.Http;
using MediaHub.Playback;
using MediaHub.Scan;

namespace MediaHub.Tests;

/// <summary>Les langues, les fichiers posés à côté d'une vidéo, le décodage et la conversion des sous-titres. ffmpeg est ici un petit script qui note ce qu'on lui demande.</summary>
public sealed class SubtitlesTests : IDisposable
{
    private readonly string _folder = Directory.CreateTempSubdirectory("media-hub-api-").FullName;

    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    public void Dispose() => Directory.Delete(_folder, true);

    // ---- langues

    [Theory]
    [InlineData("fr", "fr", "Français")]
    [InlineData(" FRA ", "fr", "Français")]
    [InlineData("fre", "fr", "Français")]
    [InlineData("fr-FR", "fr", "Français")]
    [InlineData("pt_BR", "pt", "Português")]
    [InlineData("ger", "de", "Deutsch")]
    [InlineData("deu", "de", "Deutsch")]
    [InlineData("jpn", "ja", "日本語")]
    [InlineData(null, "", "")]
    [InlineData("", "", "")]
    [InlineData("  ", "", "")]
    [InlineData("und", "", "")]
    [InlineData(" UND ", "", "")]
    [InlineData("ca", "", "CA")]
    [InlineData("cat", "", "CAT")]
    [InlineData(" cat ", "", "CAT")]
    [InlineData("c1", "", "c1")]
    [InlineData("x", "", "x")]
    [InlineData("inconnue", "", "inconnue")]
    [InlineData("french", "", "french")]
    public void ALanguageIsNamed(string? code, string canonical, string name) => Assert.Equal((canonical, name), (Subtitles.Canonical(code), Subtitles.Language(code)));

    [Fact]
    public void EveryNamedLanguageIsItsOwnCode() => Assert.All(Subtitles.LanguageNames, x => Assert.Equal((x.Key, x.Value), (Subtitles.Canonical(x.Key), Subtitles.Language(x.Key))));

    [Theory]
    [InlineData("hdmv_pgs_subtitle", true)]
    [InlineData("HDMV_PGS_SUBTITLE", false)]
    [InlineData("dvd_subtitle", false)]
    [InlineData("", false)]
    [InlineData(null, false)]
    public void OnlyPgsIsDrawnByTheBrowser(string? codec, bool expected) => Assert.Equal(expected, Subtitles.IsPgs(codec));

    // ---- fichiers voisins

    [Fact]
    public void SideFilesCarryTheNameOfTheFilm()
    {
        Put("Film (2001).mkv", "Film (2001).srt", "film (2001).FR.Forced.SRT", "Film (2001) - eng_sdh.vtt", "Film (2001).de.ass", "Film (2001).zz.ssa", "Film (2001).fr.txt", "Film (2001).nfo", "Film.srt", "Autre.fr.srt", ".srt");

        Assert.Equal("""
            0 Film (2001) - eng_sdh.vtt | English · SDH | eng | False
            1 Film (2001).de.ass | Deutsch | de | False
            2 film (2001).FR.Forced.SRT | Français · Forcé | fr | True
            3 Film (2001).srt | Sous-titres |  | False
            4 Film (2001).zz.ssa | zz |  | False
            """, Shown("Film (2001).mkv"), ignoreLineEndingDifferences: true);
    }

    /// <summary>L'ordre et le nom se comparent sans la casse, ligatures et « ß » compris ; le reste du nom suit la longueur de celui de la vidéo.</summary>
    [Fact]
    public void NamesAreComparedWithoutCase()
    {
        Put("ÉTÉ.mkv", "été.b.srt", "Été.A.srt", "été.C.srt", "ete.fr.srt");

        Assert.Equal(["Été.A.srt", "été.b.srt", "été.C.srt"], Subtitles.SideFiles(At("ÉTÉ.mkv")).Select(x => Path.GetFileName(x.Path)));
    }

    [Fact]
    public void AShorterNameThatFoldsAlikeIsAccepted()
    {
        Put("Strasse.mkv", "Straße.srt");

        Assert.Equal("Sous-titres", Subtitles.SideFiles(At("Strasse.mkv")).Single().Label);
    }

    [Fact]
    public void AOneLetterFilmHasItsSideFile()
    {
        Put("a.srt");

        Assert.Equal("0 a.srt | Sous-titres |  | False", Shown("a.mkv"));
    }

    [Fact]
    public void WithoutItsFolderAFilmHasNoSideFile() => Assert.Empty(Subtitles.SideFiles(Path.Combine(_folder, "absent", "Film.mkv")));

    [Theory]
    [InlineData("und", "Sous-titres", "und", false)]
    [InlineData("und.forced", "Forcé", "und", true)]
    [InlineData("FR force", "Français · Forcé", "fr", true)]
    [InlineData("forcé", "forcé · Forcé", "", true)]
    [InlineData("fr.cc", "Français · SDH", "fr", false)]
    [InlineData("en-hi", "English · SDH", "en", false)]
    [InlineData("fr.en", "Français", "fr", false)]
    [InlineData("commentaire du réalisateur", "commentaire du réalisateur", "", false)]
    [InlineData("x", "x", "", false)]
    [InlineData("commentaire.en", "English", "en", false)]
    [InlineData("SDH", "SDH · SDH", "", false)]
    public void TheEndOfTheNameSaysWhatItIs(string tail, string label, string language, bool forced) => Assert.Equal((label, language, forced), Subtitles.DescribeSide(tail));

    // ---- texte

    [Theory]
    [InlineData(new byte[0], "")]
    [InlineData(new byte[] { 0xEF, 0xBB, 0xBF }, "")]
    [InlineData(new byte[] { 0xEF, 0xBB, 0xBF, 0xEF, 0xBB, 0xBF, 0x61 }, "\uFEFFa")]
    [InlineData(new byte[] { 0xEF, 0xBB, 0xBF, 0xE9 }, "ï»¿é")]
    [InlineData(new byte[] { 0xF0, 0x9F, 0x98, 0x80 }, "😀")]
    [InlineData(new byte[] { 0xED, 0xA0, 0x80 }, "í\u00A0€")]                    // une moitié d'emoji n'est pas de l'UTF-8
    [InlineData(new byte[] { 0x7F, 0x80, 0x9F, 0xA0, 0xFF }, "\u007F€Ÿ\u00A0ÿ")]
    [InlineData(new byte[] { 0x8C, 0x9C, 0x85 }, "Œœ…")]
    [InlineData(new byte[] { 0xE9, 0x81 }, "é\u0081")]
    [InlineData(new byte[] { 0x93, 0x8D }, "\u0093\u008D")]
    [InlineData(new byte[] { 0x93, 0x8F }, "\u0093\u008F")]
    [InlineData(new byte[] { 0x93, 0x90 }, "\u0093\u0090")]
    [InlineData(new byte[] { 0x93, 0x9D }, "\u0093\u009D")]
    public void AnUnknownEncodingIsGuessed(byte[] data, string expected) => Assert.Equal(expected, Subtitles.Decode(data));

    [Theory]
    [InlineData("", "")]
    [InlineData("\uFEFF\uFEFFa\uFEFF", "a\uFEFF")]
    [InlineData("a\rb\r\nc\n", "a\nb\nc\n")]
    [InlineData("1:02:03,456 --> 01:02:04,000 X1:0", "1:02:03.456 --> 01:02:04.000 X1:0")]
    [InlineData("Oui, à 10:20,300 ou 1,234", "Oui, à 10:20,300 ou 1,234")]
    [InlineData("00:00:01,50 00:00:01.500", "00:00:01,50 00:00:01.500")]
    public void AnSrtOnlyChangesItsTimes(string text, string expected) => Assert.Equal($"WEBVTT\n\n{expected}", Subtitles.SrtToVtt(text));

    // ---- ffmpeg

    [Fact]
    public async Task ATrackIsConvertedByFfmpeg()
    {
        string ffmpeg = Tool("WEBVTT été");

        Assert.Equal("WEBVTT été", await Subtitles.FfmpegVttAsync(ffmpeg, "film.mkv", 3, Cancel));
        Assert.Equal("-v error -nostdin -i film.mkv -map 0:s:3 -f webvtt pipe:1", Asked());
        await Subtitles.FfmpegVttAsync(ffmpeg, "voisin.ass", null, Cancel);
        Assert.Equal("-v error -nostdin -i voisin.ass -f webvtt pipe:1", Asked());
        Assert.Equal("WEBVTT été", Encoding.UTF8.GetString(await Subtitles.FfmpegSupAsync(ffmpeg, "film.mkv", 0, Cancel)));
        Assert.Equal("-v error -nostdin -i film.mkv -map 0:s:0 -c copy -f sup pipe:1", Asked());
    }

    /// <summary>Un octet qui n'est pas de l'UTF-8 devient « � » dans un texte ; des images passent telles quelles.</summary>
    [Fact]
    public async Task ImagesAreNotDecoded()
    {
        string ffmpeg = Tool("");
        File.WriteAllBytes(At("sortie"), [0x50, 0x47, 0xFF, 0xE9, 0x00, 0x01]);

        Assert.Equal([0x50, 0x47, 0xFF, 0xE9, 0x00, 0x01], await Subtitles.FfmpegSupAsync(ffmpeg, "f", 0, Cancel));
        Assert.Equal("PG\uFFFD\uFFFD\0\u0001", await Subtitles.FfmpegVttAsync(ffmpeg, "f", 0, Cancel));
    }

    [Theory]
    [InlineData("", "", 0, "")]
    [InlineData("du texte", "", 1, "")]
    [InlineData("du texte", "piste absente", 1, " : piste absente")]
    [InlineData("", "  rien à dire  ", 0, " : rien à dire")]
    [InlineData("", "x", 1, " : x")]
    public async Task AFailureSaysWhatFfmpegSaid(string output, string errors, int code, string expected)
    {
        string ffmpeg = Tool(output, errors, code);

        Assert.Equal((500, $"conversion impossible{expected}"), await RefusedAsync(() => Subtitles.FfmpegVttAsync(ffmpeg, "f", 0, Cancel)));
        Assert.Equal((500, $"extraction impossible{expected}"), await RefusedAsync(() => Subtitles.FfmpegSupAsync(ffmpeg, "f", 0, Cancel)));
    }

    [Fact]
    public async Task ALongErrorIsCut()
    {
        string ffmpeg = Tool("", string.Concat(Enumerable.Repeat("é", 300)), 1);

        Assert.Equal((500, $"conversion impossible : {new string('é', 200)}"), await RefusedAsync(() => Subtitles.FfmpegVttAsync(ffmpeg, "f", 0, Cancel)));
    }

    [Fact]
    public async Task WithoutFfmpegTheReasonIsClear()
    {
        Assert.Equal((500, "ffmpeg est introuvable : impossible de convertir ces sous-titres."), await RefusedAsync(() => Subtitles.FfmpegVttAsync("", "f", 0, Cancel)));
        Assert.Equal((500, "ffmpeg est introuvable : impossible d'extraire ces sous-titres."), await RefusedAsync(() => Subtitles.FfmpegSupAsync("", "f", 0, Cancel)));
        Assert.StartsWith("conversion impossible : ", (await RefusedAsync(() => Subtitles.FfmpegVttAsync(At("absent"), "f", 0, Cancel))).Message);
    }

    [Theory]
    [InlineData("a.vtt", "\uFEFF00:00:01,500 é\r\n", "00:00:01,500 é\r\n")]
    [InlineData("a.VTT", "x", "x")]
    [InlineData("a.srt", "\uFEFF00:00:01,500 é\r\n", "WEBVTT\n\n00:00:01.500 é\n")]
    [InlineData("a.Srt", "x", "WEBVTT\n\nx")]
    [InlineData("a.ass", "x", "converti")]
    [InlineData("a.SSA", "x", "converti")]
    public async Task ASideFileIsReadByItsKind(string name, string text, string expected)
    {
        string ffmpeg = Tool("converti");
        File.WriteAllText(At(name), text, new UTF8Encoding(false));

        Assert.Equal(expected, await Subtitles.SideVttAsync(ffmpeg, At(name), Cancel));
        Assert.Equal(expected == "converti", File.Exists(At("demande")));
    }

    [Theory]
    [InlineData("absent.srt")]
    [InlineData("dossier.vtt")]
    public async Task ASideFileThatCannotBeReadIsRefused(string name)
    {
        Directory.CreateDirectory(At("dossier.vtt"));
        (int status, string message) = await RefusedAsync(() => Subtitles.SideVttAsync("", At(name), Cancel));

        Assert.Equal(500, status);
        Assert.StartsWith("sous-titres illisibles : ", message);
    }

    // ---- liste du plan

    [Fact]
    public void TheListingGivesTheTracksThenTheSideFiles()
    {
        Put("Film.mkv", "Film.en.forced.srt", "Film.srt");
        ProbeSummary probe = ProbeSummary.Parse("""{"subs": [{"index": 0, "codec": "ass", "lang": "fre", "title": "Complet", "default": true, "text": true}, {"index": 4, "codec": "hdmv_pgs_subtitle", "lang": "cat", "forced": true}, {"index": 5, "codec": "dvd_subtitle"}]}""")!;
        JsonArray found = Subtitles.Listing("f1", probe, At("Film.mkv"), false);

        Assert.Equal(StoredJson.Dump(JsonNode.Parse("""
            [{"id": "e0", "label": "Français · Complet", "lang": "fre", "forced": false, "default": true, "text": true, "image": "", "where": "mkv", "url": "/api/subs/f1/e0.vtt"},
             {"id": "e4", "label": "CAT · Forced", "lang": "cat", "forced": true, "default": false, "text": false, "image": "pgs", "where": "mkv", "url": "/api/subs/f1/e4.sup"},
             {"id": "e5", "label": "Track 6", "lang": "", "forced": false, "default": false, "text": false, "image": "", "where": "mkv", "url": ""},
             {"id": "s0", "label": "English · Forced", "lang": "en", "forced": true, "default": false, "text": true, "image": "", "where": "fichier", "url": "/api/subs/f1/s0.vtt"},
             {"id": "s1", "label": "Subtitles", "lang": "", "forced": false, "default": false, "text": true, "image": "", "where": "fichier", "url": "/api/subs/f1/s1.vtt"}]
            """)), StoredJson.Dump(found));
        Assert.Equal("Français · Complet, CAT · Forcé, Piste 6, English · Forcé, Sous-titres", string.Join(", ", Subtitles.Listing("f1", probe, At("Film.mkv"), true).Select(x => x!["label"])));
    }

    // ---- outils

    private string At(string name) => Path.Combine(_folder, name);

    private void Put(params string[] names)
    {
        foreach (string name in names)
            File.WriteAllText(At(name), "x");
    }

    private string Shown(string video) => string.Join('\n', Subtitles.SideFiles(At(video)).Select(x => $"{x.Index} {Path.GetFileName(x.Path)} | {x.Label} | {x.Lang} | {x.Forced}"));

    private static async Task<(int Status, string Message)> RefusedAsync(Func<Task> work)
    {
        HttpError refused = await Assert.ThrowsAsync<HttpError>(work);

        return (refused.Status, refused.Message);
    }

    private string Asked() => File.ReadAllText(At("demande")).Trim();

    /// <summary>Un faux ffmpeg : il note ce qu'on lui demande, écrit ces textes et rend ce code.</summary>
    private string Tool(string output, string errors = "", int code = 0)
    {
        File.WriteAllText(At("sortie"), output);
        File.WriteAllText(At("erreurs"), errors);

        if (OperatingSystem.IsWindows())
        {
            File.WriteAllText(At("ffmpeg.cmd"), $"@echo off\r\necho %*>\"{At("demande")}\"\r\ntype \"{At("sortie")}\"\r\ntype \"{At("erreurs")}\" 1>&2\r\nexit /b {code}\r\n");

            return At("ffmpeg.cmd");
        }

        File.WriteAllText(At("ffmpeg"), $"#!/bin/sh\necho \"$@\" > '{At("demande")}'\ncat '{At("sortie")}'\ncat '{At("erreurs")}' >&2\nexit {code}\n");
        File.SetUnixFileMode(At("ffmpeg"), UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);

        return At("ffmpeg");
    }
}
