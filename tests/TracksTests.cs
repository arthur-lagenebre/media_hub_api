using System.Text.Json.Nodes;
using MediaHub.Playback;

namespace MediaHub.Tests;

/// <summary>Les libellés des pistes et leur choix d'office ; les cas courants du choix sont dans PlaybackTests.</summary>
public sealed class TracksTests
{
    // ---- libellés

    [Theory]
    [InlineData("fre", "", "ac3", 6, "Français (AC-3 5.1)", "Français (AC-3 5.1)")]
    [InlineData("fre", "VFF", "eac3", 8, "Français · VFF (E-AC-3 7.1)", "Français · VFF (E-AC-3 7.1)")]
    [InlineData("eng", "", "aac", 2, "English (AAC stéréo)", "English (AAC stereo)")]
    [InlineData("eng", "", "dts", 1, "English (DTS mono)", "English (DTS mono)")]
    [InlineData("", "", "truehd", 0, "Piste 3 (TrueHD)", "Track 3 (TrueHD)")]
    [InlineData("und", "Commentaire", "flac", 3, "Commentaire (FLAC)", "Commentaire (FLAC)")]
    [InlineData("und", "C", "opus", 7, "C (Opus)", "C (Opus)")]
    [InlineData("cat", "", "pcm_s16le", 2, "CAT (PCM_S16LE stéréo)", "CAT (PCM_S16LE stereo)")]
    [InlineData("fre", "", "", 6, "Français (5.1)", "Français (5.1)")]
    [InlineData("x", "", "", 0, "x", "x")]
    public void AnAudioTrackIsNamed(string language, string title, string codec, long channels, string french, string english)
    {
        AudioTrack track = new(2, codec, channels, language, title, false, false);

        Assert.Equal((french, english), (Tracks.TrackLabel(track, true), Tracks.TrackLabel(track, false)));
    }

    /// <summary>Contrairement au son, un titre ne remplace pas « Piste 3 ».</summary>
    [Theory]
    [InlineData("fre", "", false, "Français", "Français")]
    [InlineData("fre", "Panneaux", true, "Français · Panneaux · Forcé", "Français · Panneaux · Forced")]
    [InlineData("", "", false, "Piste 3", "Track 3")]
    [InlineData("und", "C", true, "Piste 3 · C · Forcé", "Track 3 · C · Forced")]
    [InlineData("x", "", false, "x", "x")]
    public void ASubtitleTrackIsNamed(string language, string title, bool forced, string french, string english)
    {
        SubTrack track = new(2, "subrip", language, title, forced, false, true);

        Assert.Equal((french, english), (Tracks.SubLabel(track, true), Tracks.SubLabel(track, false)));
    }

    [Theory]
    [InlineData("Sous-titres", "Subtitles")]
    [InlineData("Français · Forcé · SDH", "Français · Forced · SDH")]
    [InlineData("forcé · Forcé", "forcé · Forced")]
    [InlineData("Forcé·Sous-titres", "Forcé·Sous-titres")]
    [InlineData("", "")]
    public void OnlyTheWordsOfTheHubAreTranslated(string label, string english) => Assert.Equal((label, english), (Tracks.SideLabel(label, true), Tracks.SideLabel(label, false)));

    // ---- le son

    [Fact]
    public void TheDefaultTrackOfALanguageComesFirst()
    {
        List<AudioTrack> audio = [Sound(0, "eng"), Sound(1, "fre"), Sound(2, "fra", true), Sound(3, "fr-CA", true)];

        Assert.Equal(2, Tracks.PickAudio(audio, ["fr"]));
        Assert.Equal(0, Tracks.PickAudio(audio, ["de", "en", "fr"]));
        Assert.Equal(1, Tracks.PickAudio(audio[..2], ["fr", "en"]));
    }

    [Fact]
    public void ATrackWithoutAKnownLanguageIsNeverPicked()
    {
        List<AudioTrack> audio = [Sound(0, "", true), Sound(1, "und", true), Sound(2, "cat", true)];

        Assert.Null(Tracks.PickAudio(audio, ["fr", "ca", "cat", "und"]));
        Assert.Null(Tracks.PickAudio(audio, []));
        Assert.Null(Tracks.PickAudio([], ["fr"]));
    }

    // ---- les sous-titres

    [Theory]
    [InlineData("forced", "eng", "fr-force")]
    [InlineData("foreign", "", "fr-force")]                // un son de langue inconnue n'impose rien
    [InlineData("foreign", "und", "fr-force")]
    [InlineData("foreign", "cat", "fr-force")]
    [InlineData("foreign", "jpn", "fr-defaut")]
    [InlineData("always", "", "fr-defaut")]
    [InlineData("never", "jpn", null)]
    [InlineData("", "jpn", null)]
    [InlineData("Always", "jpn", null)]
    public void TheModeSaysWhichSubtitleIsShown(string mode, string heard, string? expected)
    {
        JsonArray subs = [Sub("en", "eng"), Sub("fr", "fre"), Sub("fr-defaut", "fra", start: true), Sub("fr-force", "fr", forced: true), Sub("en-force", "en", forced: true)];

        Assert.Equal(expected, Tracks.PickSub(subs, mode, ["fr", "en"], heard, []));
    }

    [Fact]
    public void FullSubtitlesComeBeforeForcedOnesOfABetterLanguage()
    {
        JsonArray subs = [Sub("fr-force", "fre", forced: true), Sub("en", "eng")];

        Assert.Equal("en", Tracks.PickSub(subs, "always", ["fr", "en"], "", []));
        Assert.Equal("fr-force", Tracks.PickSub(subs, "always", ["fr"], "", []));
        Assert.Null(Tracks.PickSub(subs, "forced", ["en"], "", []));
        Assert.Null(Tracks.PickSub(subs, "always", [], "", []));
    }

    [Fact]
    public void AnImageOrAnUnknownLanguageIsNeverShown()
    {
        JsonArray subs = [Sub("image", "fre", text: false), Sub("inconnue", "und"), Sub("sans", ""), Sub("cat", "cat")];

        Assert.Null(Tracks.PickSub(subs, "always", ["fr", "ca", "und"], "", []));
    }

    // ---- outils

    private static AudioTrack Sound(int index, string language, bool start = false) => new(index, "aac", 2, language, "", start, false);

    private static JsonObject Sub(string id, string language, bool forced = false, bool start = false, bool text = true) => new() { ["id"] = id, ["lang"] = language, ["forced"] = forced, ["default"] = start, ["text"] = text };
}
