using MediaHub.Media;

namespace MediaHub.Tests;

/// <summary>Le type d'un fichier d'après son nom.</summary>
public sealed class MediaTypesTests
{
    [Theory]
    [InlineData("a/Film.MKV", "video/x-matroska")]
    [InlineData("a.b.mp3", "audio/mpeg")]
    [InlineData("sous.srt.gz", "text/plain")]
    [InlineData("a.gz", null)]
    [InlineData("a.srt.GZ", "application/gzip")]
    [InlineData("a.TGZ", "application/x-tar")]
    [InlineData("a.svgz", "image/svg+xml")]
    [InlineData("a.gz.gz", "application/gzip")]
    [InlineData("a.inconnu", null)]
    [InlineData("a", null)]
    [InlineData("a.", null)]
    [InlineData("", null)]
    [InlineData(".mp3", null)]
    [InlineData("a/..mp3", null)]
    [InlineData("a\\.mp3", null)]
    [InlineData(".a.mp3", "audio/mpeg")]
    [InlineData("a.mp3/b", null)]
    public void TheExtensionGivesTheType(string name, string? expected) => Assert.Equal(expected, MediaTypes.Guess(name));
}
