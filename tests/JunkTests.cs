using System.Diagnostics;
using MediaHub.Jobs;
using MediaHub.Scan;

namespace MediaHub.Tests;

/// <summary>Le nettoyage des fichiers parasites : ce qui en est un, où ils se cherchent, et ce qui n'est jamais effacé.</summary>
public sealed class JunkTests : IDisposable
{
    private const string Simulated = " fichier(s) de ce genre (simulation : rien n'a été effacé).";

    private readonly string _folder = Directory.CreateTempSubdirectory("media-hub-api-").FullName;
    private readonly List<string> _log = [];
    private readonly MediaLibrary _films;
    private readonly MediaLibrary _music;

    public JunkTests() => (_films, _music) = (Library("Films", "movies"), Library("Musique", "music"));

    public void Dispose() => Directory.Delete(_folder, true);

    // ---- noms

    [Theory]
    [InlineData("Thumbs.db")]
    [InlineData("THUMBS.DB")]
    [InlineData("desktop.ini")]
    [InlineData(".DS_Store")]
    [InlineData("AlbumArtSmall.jpg")]
    [InlineData("AlbumArt_{12345678-1234-1234-1234-123456789abc}_Large.jpg")]
    [InlineData("ALBUMART_{12345678-1234-1234-1234-123456789ABC}_SMALL.JPG")]
    public void WhatWindowsAndMacSowIsJunkEverywhere(string name) => Assert.Equal((true, true), (Junk.IsJunk(name, false), Junk.IsJunk(name, true)));

    [Theory]
    [InlineData("folder.jpg")]
    [InlineData("front.PNG")]
    [InlineData("cover.front.jpeg")]
    [InlineData("artist.jpg")]
    [InlineData("photo.webp")]
    [InlineData("a.gif")]
    [InlineData("a.bmp")]
    [InlineData("1997 - .jpg")]
    [InlineData("AlbumArt_{pas-un-id}_Large.jpg")]
    [InlineData("AlbumArt_{12345678-1234-1234-1234-123456789abc}_Medium.jpg")]
    [InlineData("xAlbumArt_{12345678-1234-1234-1234-123456789abc}_Large.jpg")]
    public void AnotherImageIsJunkInMusicOnly(string name) => Assert.Equal((false, true), (Junk.IsJunk(name, false), Junk.IsJunk(name, true)));

    /// <summary>La pochette, celle d'un album manquant, la photo d'un artiste, et tout ce qui n'est pas une image.</summary>
    [Theory]
    [InlineData("cover.jpg")]
    [InlineData("Cover.PNG")]
    [InlineData("artist.webp")]
    [InlineData("ARTIST.WEBP")]
    [InlineData("1997 - OK Computer.jpg")]
    [InlineData("01 - titre.flac")]
    [InlineData("film.mkv")]
    [InlineData("Thumbs.db.txt")]
    [InlineData("Mes Thumbs.db")]
    [InlineData(".jpg")]
    [InlineData("..jpg")]
    [InlineData("jpg")]
    [InlineData("image.jpg.part")]
    public void TheRestIsNeverJunk(string name) => Assert.Equal((false, false), (Junk.IsJunk(name, false), Junk.IsJunk(name, true)));

    // ---- recherche

    [Fact]
    public void TheJunkIsFoundInEveryFolderButNotInTheSnapshots()
    {
        Files("Films", "Thumbs.db", "a/Thumbs.db", "a/b/desktop.ini", "a/film.mkv", "a/folder.jpg", ".zfs/snapshot/Thumbs.db", "_covers/Thumbs.db", "z/.DS_Store");

        Assert.Equal("""{"found": 5, "removed": 0, "sample": ["Films/Thumbs.db", "Films/_covers/Thumbs.db", "Films/a/Thumbs.db", "Films/a/b/desktop.ini", "Films/z/.DS_Store"]}""", Clean(false, _films));
        Assert.Equal(["  Films/Thumbs.db", "  Films/_covers/Thumbs.db", "  Films/a/Thumbs.db", "  Films/a/b/desktop.ini", "  Films/z/.DS_Store", "5" + Simulated], _log);
    }

    /// <summary>En musique, les images de trop partent, mais pas les pochettes entre lesquelles choisir.</summary>
    [Fact]
    public void InMusicTheCoversToChooseFromAreLeftAlone()
    {
        Files("Musique", "Artiste/artist.webp", "Artiste/1997 - Album/cover.jpg", "Artiste/1997 - Album/folder.jpg", "_covers/choix.jpg", "Artiste/_Covers/Thumbs.db", ".zfs/folder.jpg");

        Assert.Equal("""{"found": 1, "removed": 0, "sample": ["Musique/Artiste/1997 - Album/folder.jpg"]}""", Clean(false, _music));
    }

    [Fact]
    public void AMissingLibraryHasNoJunk()
    {
        Files("Films", "Thumbs.db");

        Assert.Equal("""{"found": 1, "removed": 1, "sample": ["Films/Thumbs.db"]}""", Clean(true, new MediaLibrary("x", "x", "movies", Path.Combine(_folder, "absent")), _films));
        Assert.Equal(["1 fichier(s) de ce genre, 1 effacé(s)."], _log);
    }

    /// <summary>Un dossier peut porter le nom d'un fichier parasite : il reste, et on y cherche.</summary>
    [Fact]
    public void AFolderIsNeverErased()
    {
        Files("Films", "Thumbs.db/film.mkv", "Thumbs.db/desktop.ini");

        Assert.Equal("""{"found": 1, "removed": 1, "sample": ["Films/Thumbs.db/desktop.ini"]}""", Clean(true, _films));
        Assert.True(File.Exists(At("Films/Thumbs.db/film.mkv")));
    }

    /// <summary>Un lien mène hors de la bibliothèque : rien de ce qu'il montre n'est effacé.</summary>
    [Fact]
    public void ALinkIsNotFollowed()
    {
        Files("ailleurs", "Thumbs.db");
        Link(At("Films/lien"), At("ailleurs"));

        Assert.Equal("""{"found": 0, "removed": 0, "sample": []}""", Clean(true, _films));
        Assert.True(File.Exists(At("ailleurs/Thumbs.db")));
        Directory.Delete(At("Films/lien"));          // une jonction empêche d'effacer tout le dossier d'un coup
    }

    // ---- bilan

    [Fact]
    public void OnlyTheFirstTwentyAreNamed()
    {
        Files("Films", [.. Enumerable.Range(10, 20).Select(x => $"d{x}/Thumbs.db")]);

        Clean(false, _films);
        Assert.Equal((21, "  Films/d10/Thumbs.db", "  Films/d29/Thumbs.db", "20" + Simulated), (_log.Count, _log[0], _log[19], _log[20]));

        Files("Films", "e1/Thumbs.db", "e2/Thumbs.db");
        _log.Clear();
        Clean(false, _films);
        Assert.Equal((22, "  … et 2 autre(s).", "22" + Simulated), (_log.Count, _log[20], _log[21]));
    }

    /// <summary>Les noms se rangent par point de code, d'une bibliothèque à l'autre.</summary>
    [Fact]
    public void TheNamesAreSortedAcrossLibraries()
    {
        Files("Musique", "é/Thumbs.db", "b/Thumbs.db", "B/x/Thumbs.db");
        Files("Films", "z/Thumbs.db");

        Assert.Contains("\"Films/z/Thumbs.db\", \"Musique/", Clean(false, _music with { Path = _music.Path + Path.DirectorySeparatorChar }, _films));
        Assert.Equal("  Musique/é/Thumbs.db", _log[^2]);
    }

    // ---- effacement

    [Fact]
    public void ErasingNamesNothingInTheLog()
    {
        Files("Films", "a/Thumbs.db", "b/Thumbs.db", "b/film.mkv");

        Assert.Equal("""{"found": 2, "removed": 2, "sample": ["Films/a/Thumbs.db", "Films/b/Thumbs.db"]}""", Clean(true, _films));
        Assert.Equal(["2 fichier(s) de ce genre, 2 effacé(s)."], _log);
        Assert.Equal("film.mkv", string.Join(',', Directory.EnumerateFiles(_films.Path, "*", SearchOption.AllDirectories).Select(Path.GetFileName)));
        Assert.True(Directory.Exists(At("Films/a")));
    }

    /// <summary>Comme `rm -f` ; Windows sème justement ses fichiers cachés, système et en lecture seule.</summary>
    [Fact]
    public void AReadOnlyFileIsErasedToo()
    {
        Files("Films", "desktop.ini");
        File.SetAttributes(At("Films/desktop.ini"), FileAttributes.ReadOnly | FileAttributes.Hidden | FileAttributes.System);

        Clean(true, _films);
        Assert.False(File.Exists(At("Films/desktop.ini")));
    }

    [Fact]
    public void AFolderThatCannotBeChangedIsOpenedThenClosedAgain()
    {
        if (OperatingSystem.IsWindows())
        {
            Assert.Skip("les droits d'un dossier Unix");

            return;
        }

        Files("Films", "a/Thumbs.db");
        File.SetUnixFileMode(At("Films/a"), UnixFileMode.UserRead | UnixFileMode.UserExecute);

        Clean(true, _films);
        Assert.Equal((false, UnixFileMode.UserRead | UnixFileMode.UserExecute), (File.Exists(At("Films/a/Thumbs.db")), File.GetUnixFileMode(At("Films/a"))));
        File.SetUnixFileMode(At("Films/a"), UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
    }

    /// <summary>Un fichier qui résiste est dit, et les autres sont effacés.</summary>
    [Fact]
    public void AFileInUseIsSaidAndTheOthersAreErased()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), "sous Linux, un fichier ouvert s'efface");
        Files("Films", "a/Thumbs.db", "b/Thumbs.db", "c/Thumbs.db");

        using (File.Open(At("Films/a/Thumbs.db"), FileMode.Open, FileAccess.Read, FileShare.Read))
        using (File.Open(At("Films/b/Thumbs.db"), FileMode.Open, FileAccess.Read, FileShare.Read))
            Assert.StartsWith("""{"found": 3, "removed": 1, """, Clean(true, _films));

        Assert.Equal((3, "3 fichier(s) de ce genre, 1 effacé(s)."), (_log.Count, _log[2]));
        Assert.StartsWith($"  impossible d'effacer {At("Films/a/Thumbs.db")} : ", _log[0]);
        Assert.StartsWith($"  impossible d'effacer {At("Films/b/Thumbs.db")} : ", _log[1]);
        Assert.DoesNotContain(_log, x => x.Contains("lecture seule"));
    }

    // ---- outils

    private MediaLibrary Library(string name, string kind) => new(name, name, kind, Directory.CreateDirectory(At(name)).FullName);

    private string At(string path) => Path.Combine([_folder, .. path.Split('/')]);

    private void Files(string library, params string[] names)
    {
        foreach (string name in names)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(At($"{library}/{name}"))!);
            File.WriteAllText(At($"{library}/{name}"), "x");
        }
    }

    private string Clean(bool apply, params MediaLibrary[] libraries) => StoredJson.Dump(Junk.Clean(libraries, apply, _log.Add));

    /// <summary>Sous Windows une jonction : un lien symbolique y demande des droits d'administrateur.</summary>
    private static void Link(string link, string target)
    {
        if (!OperatingSystem.IsWindows())
        {
            Directory.CreateSymbolicLink(link, target);

            return;
        }

        using Process made = Process.Start(new ProcessStartInfo("cmd.exe", ["/c", "mklink", "/J", link, target]) { RedirectStandardOutput = true })!;
        made.WaitForExit();
        Assert.True(Directory.Exists(link));
    }
}
