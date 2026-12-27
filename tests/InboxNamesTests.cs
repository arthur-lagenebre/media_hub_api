using MediaHub.Inbox;

namespace MediaHub.Tests;

/// <summary>Les noms de fichiers et de dossiers que la boîte de réception accepte, nettoie ou refuse.</summary>
public sealed class InboxNamesTests
{
    [Theory]
    [InlineData("a<b>c:d\"e|f?g*h.mkv", "a_b_c_d_e_f_g_h.mkv")]
    [InlineData("a\u007fb\u200bc\u2028d\u2029e.mkv", "a_b_c_d_e.mkv")]
    [InlineData(" ..film . .mkv. ", "film.mkv")]
    [InlineData("a.mkv", "a.mkv")]
    [InlineData("CONSOLE.mkv", "CONSOLE.mkv")]
    [InlineData("\ufffee\u0301.mkv", "_é.mkv")]
    public void AFileNameIsMadeSafe(string raw, string expected) => Assert.Equal(expected, InboxNames.CleanName(raw));

    [Theory]
    [InlineData(null, 400, "nom du fichier attendu (?name=…)")]
    [InlineData("dossier/", 400, "nom du fichier vide ou illisible")]
    [InlineData("virus.exe", 415, "type de fichier refusé : « .exe »")]
    [InlineData("film", 415, "type de fichier refusé : pas d'extension")]
    [InlineData(".mkv", 415, "type de fichier refusé : pas d'extension")]
    public void AFileNameIsRefused(string? raw, int status, string message) => Refuses(status, message, () => { InboxNames.CleanName(raw); });

    /// <summary>200 octets en tout, et jamais un caractère coupé en deux.</summary>
    [Fact]
    public void ALongFileNameKeepsItsExtension()
    {
        Assert.Equal(new string('a', 196) + ".mkv", InboxNames.CleanName(new string('a', 250) + ".mkv"));
        Assert.Equal("a" + new string('é', 97) + ".mkv", InboxNames.CleanName("a" + new string('é', 120) + ".mkv"));
    }

    [Theory]
    [InlineData("film.mkv", "film", ".mkv")]
    [InlineData("a.b.mkv", "a.b", ".mkv")]
    [InlineData("a.mkv", "a", ".mkv")]
    [InlineData("film", "film", "")]
    [InlineData(".mkv", ".mkv", "")]
    [InlineData("..mkv", "..mkv", "")]
    public void LeadingDotsDoNotStartAnExtension(string name, string stem, string extension) => Assert.Equal((stem, extension), InboxNames.SplitExtension(name));

    [Theory]
    [InlineData("Éric", "Éric")]
    [InlineData("a", "a")]
    [InlineData(" a/b. ", "a_b")]
    [InlineData("con", "_con")]
    [InlineData("Aux.vieux", "_Aux.vieux")]
    [InlineData(null, "compte")]
    [InlineData(" .. ", "compte")]
    public void AnAccountFolderIsNamedAfterTheAccount(string? raw, string expected) => Assert.Equal(expected, InboxNames.CleanFolder(raw));

    [Fact]
    public void AnAccountFolderNameIsCutAt120Bytes()
    {
        Assert.Equal(new string('é', 60), InboxNames.CleanFolder(new string('é', 60)));
        Assert.Equal(new string('é', 60), InboxNames.CleanFolder(new string('é', 61)));
    }

    [Fact]
    public void ASubfolderPathIsCleanedSegmentBySegment()
    {
        Assert.Empty(InboxNames.CleanDir(null));
        Assert.Empty(InboxNames.CleanDir(""));
        Assert.Equal(["Série", "Saison 1_", "_nul", "d"], InboxNames.CleanDir("Série/ Saison 1?/nul/d"));
    }

    [Theory]
    [InlineData("a\\b", "« \\ » n'est pas un séparateur de dossiers : sépare-les par « / » (?dir=…)")]
    [InlineData("a/b/c/d/e", "dossiers trop profonds : 4 niveaux au plus")]
    [InlineData("a//b", "segment de dossier vide, « . » ou « .. » refusé")]
    [InlineData("a/../b", "segment de dossier vide, « . » ou « .. » refusé")]
    [InlineData("/a", "segment de dossier vide, « . » ou « .. » refusé")]
    public void ASubfolderPathIsRefused(string raw, string message) => Refuses(400, message, () => { InboxNames.CleanDir(raw); });

    [Fact]
    public void AStoredNameIsOneTheInboxCouldHaveWritten()
    {
        Assert.All(["a", "film.mkv", "CON", new string('a', 255)], x => Assert.True(InboxNames.IsStoredName(x), x));
        Assert.All([null, "", " film.mkv", ".film.mkv", "film.mkv.", "film.part", "film.PART", "a/b.mkv", "a\u200bb.mkv", "a\ud800", new string('a', 256), new string('é', 128)], x => Assert.False(InboxNames.IsStoredName(x), x));
    }

    [Fact]
    public void AFolderNameIsOnePlainPathElement()
    {
        Assert.All(["a", "Saison 1", "x.part", "CONSOLE", new string('a', 255)], x => Assert.True(InboxNames.IsFolderName(x), x));
        Assert.All([null, "", ".", "..", " a", "a ", ".git", "a/b", "a\\b", "C:", "CON", "nul.txt", "a\ud800", new string('a', 256)], x => Assert.False(InboxNames.IsFolderName(x), x));
    }

    private static void Refuses(int status, string message, Action action)
    {
        InboxError error = Assert.Throws<InboxError>(action);
        Assert.Equal((status, message), (error.Status, error.Message));
    }
}
