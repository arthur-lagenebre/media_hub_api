using MediaHub.Scan;

namespace MediaHub.Tests;

/// <summary>Ce que disent les noms de fichiers et de dossiers vidéo : les valeurs attendues sont celles que le code du hub Python rend pour les mêmes noms.</summary>
public sealed class VideoNamesTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("media-hub-api-").FullName;

    public void Dispose() => Directory.Delete(_root, true);

    // ---- séries

    [Theory]
    [InlineData("Saison 1", 1)]
    [InlineData("season 02", 2)]
    [InlineData("S1", 1)]
    [InlineData("s_003", 3)]
    [InlineData("SAISON10", 10)]
    [InlineData("Saison_ 4", 4)]
    [InlineData("Saison 0", 0)]
    [InlineData("S00", 0)]
    [InlineData("Saison 1.5", 1)]
    [InlineData("Saison 7.old", 7)]
    [InlineData("Specials", 0)]
    [InlineData("special", 0)]
    [InlineData("Hors-Série", null)]
    [InlineData("Hors série", null)]
    [InlineData("hors_series", 0)]
    [InlineData("HorsSerie", 0)]
    [InlineData("Saison", null)]
    [InlineData("Saison 1 (2010)", null)]
    [InlineData(" Saison 1", null)]
    [InlineData("Les Saisons 2", null)]
    [InlineData("Special 1", null)]
    [InlineData("Saison ３", 3)]
    public void AFolderNameGivesItsSeason(string name, int? expected) => Assert.Equal(expected, VideoNames.SeasonNumber(name));

    /// <summary>Au-delà de 18 chiffres, le numéro ne tiendrait plus dans la base : le dossier n'est pas une saison.</summary>
    [Theory]
    [InlineData("Saison 4294967297", 4294967297)]
    [InlineData("S999999999999999999", 999999999999999999L)]
    [InlineData("S0000000000000000000000005", 5L)]
    [InlineData("Saison 99999999999999999999", null)]
    public void ASeasonMayBeHuge(string name, long? expected) => Assert.Equal(expected, VideoNames.SeasonNumber(name));

    [Theory]
    [InlineData("Dark S01E05.mkv", 5)]
    [InlineData("s1 - e7.mkv", 7)]
    [InlineData("S01.E012.mkv", 12)]
    [InlineData("1x05.mkv", 5)]
    [InlineData("12 X 003.mkv", 3)]
    [InlineData("Film 1920x1080.mkv", null)]
    [InlineData("1x5.mkv", null)]
    [InlineData("21x1234.mkv", null)]
    [InlineData("101x05.mkv", null)]
    [InlineData("Episode 5.mkv", 5)]
    [InlineData("ep.07.mkv", 7)]
    [InlineData("Ep12.mkv", 12)]
    [InlineData("05 - Titre.mkv", 5)]
    [InlineData(" 5_Titre.mkv", 5)]
    [InlineData("1. Titre.mkv", 1)]
    [InlineData("5.mkv", 5)]
    [InlineData("100 - Titre.mkv", null)]
    [InlineData("Titre.mkv", null)]
    [InlineData("S01E05 1x07.mkv", 5)]
    [InlineData("1x07 Episode 9.mkv", 7)]
    [InlineData("03 - Ep 4.mkv", 4)]
    [InlineData("S01E00.mkv", 0)]
    [InlineData("Step 12.mkv", 12)]
    [InlineData("S01E1234.mkv", 123)]
    public void AFileNameGivesItsEpisode(string name, int? expected) => Assert.Equal(expected, VideoNames.DetectEpisodeNumber(name));

    [Fact]
    public void SeasonsComeByNumber()
    {
        Put("Saison 10/a.mkv", "Saison 2/a.mkv", "S02/a.mkv", "Specials/a.mkv", "Autre/a.mkv", "Saison 3.mkv");

        Assert.Equal("Specials 0, S02 2, Saison 2 2, Saison 10 10", string.Join(", ", VideoNames.FindSeasons(_root).Select(x => $"{Path.GetFileName(x.Folder)} {x.Number}")));
        Assert.Empty(VideoNames.FindSeasons(Path.Combine(_root, "Autre")));
        Assert.Empty(VideoNames.FindSeasons(Path.Combine(_root, "absent")));
    }

    // ---- titre d'un film

    [Theory]
    [InlineData("Inception (2010)", "Inception", "2010", null)]
    [InlineData("M (1931)", "M", "1931", null)]
    [InlineData("Inception [ 2010 ] VFF", "Inception", "2010", null)]
    [InlineData("1 - Iron Man", "Iron Man", null, 1)]
    [InlineData("01 – Man of Steel (2013)", "Man of Steel", "2013", 1)]
    [InlineData("1.5 - Dark Fury", "Dark Fury", null, "1.5")]
    [InlineData("1.123 - X", "1 123 - X", null, null)]
    [InlineData("1990 - Les Tortues Ninja (2014)", "Les Tortues Ninja", "2014", 1990)]
    [InlineData("12345 - X", "12345 - X", null, null)]
    [InlineData("1-Joker", "1-Joker", null, null)]
    [InlineData("1 -Joker", "1 -Joker", null, null)]
    [InlineData("dune.2021.1080p.WEB-DL", "dune", "2021", null)]
    [InlineData("Wonder Woman 1984", "Wonder Woman 1984", null, null)]
    [InlineData("Blade Runner 2049", "Blade Runner 2049", null, null)]
    [InlineData("2012", "2012", null, null)]
    [InlineData("2012 1080p", "2012", "2012", null)]
    [InlineData("2012 (2009)", "2012", "2009", null)]
    [InlineData("(2009)", "2009", "2009", null)]
    [InlineData("1917.2019.mkv", "1917", "2019", null)]
    [InlineData("2001 1968 x", "2001", "1968", null)]
    [InlineData("Space 2099 x", "Space 2099 x", null, null)]
    [InlineData("Film 12019 x", "Film 12019 x", null, null)]
    [InlineData("Film 1899 x", "Film 1899 x", null, null)]
    [InlineData("Heat_CD_x264 (Remux) {VO}", "Heat CD", null, null)]
    [InlineData("Vol - VO - Nuit", "Vol - - Nuit", null, null)]
    [InlineData("  - Heat -  ", "Heat", null, null)]
    [InlineData("Film h 265 HDR10 web dl blu-ray", "Film", null, null)]
    [InlineData("Film 2010 ", "Film 2010", null, null)]
    [InlineData("1080p", "", null, null)]
    [InlineData("", "", null, null)]
    [InlineData("Film (2010) (2012)", "Film", "2010", null)]
    [InlineData("Film (1810)", "Film 1810", null, null)]
    [InlineData("2 — Suite", "Suite", null, 2)]
    [InlineData("L'année (2010", "L'année 2010", null, null)]
    [InlineData("007 - Dr No", "Dr No", null, 7)]
    public void AFilmNameGivesItsTitleYearAndOrder(string name, string title, string? year, object? order)
    {
        (string Title, string? Year, object? Order) found = VideoNames.ParseTitleYear(name);

        Assert.Equal((title, year, order is int number ? (long)number : order), found);
    }

    /// <summary>Une année nue n'est crue que jusqu'à deux ans après aujourd'hui.</summary>
    [Fact]
    public void AYearTooFarAwayBelongsToTheTitle()
    {
        int limit = DateTime.Today.Year + 2;

        Assert.Equal(("Film", $"{limit}", null), VideoNames.ParseTitleYear($"Film {limit} x"));
        Assert.Equal(($"Film {limit + 1} x", null, null), VideoNames.ParseTitleYear($"Film {limit + 1} x"));
    }

    [Theory]
    [InlineData("Inception [tmdbid-27205]", "27205", "Inception")]
    [InlineData("{tmdb-27205} Inception", "27205", "Inception")]
    [InlineData("Inception { TMDB = 12 } (2010)", null, "Inception { TMDB = 12 } (2010)")]
    [InlineData("Inception [tmdbid 5] - ", "5", "Inception")]
    [InlineData("Inception [tmdb27205]", null, "Inception [tmdb27205]")]
    [InlineData("Inception (tmdb-5)", null, "Inception (tmdb-5)")]
    [InlineData("Inception [tmdb-]", null, "Inception [tmdb-]")]
    [InlineData("A  B", null, "A  B")]
    [InlineData("[tmdb-1]", "1", "")]
    [InlineData("A [tmdb-1] [tmdb-2]", "1", "A [tmdb-2]")]
    public void AnIdentifierCanBePinnedInAName(string name, string? id, string rest) => Assert.Equal((id, rest), VideoNames.ExtractTmdbId(name));

    // ---- bonus

    [Theory]
    [InlineData("Heat bande-annonce", true)]
    [InlineData("Heat BandeAnnonce", true)]
    [InlineData("Trailer 2", true)]
    [InlineData("teaser", true)]
    [InlineData("making.of", true)]
    [InlineData("featurette", true)]
    [InlineData("sample", true)]
    [InlineData("Heat - bonus", true)]
    [InlineData("interview", true)]
    [InlineData("Scènes coupées", true)]
    [InlineData("scene coupee", true)]
    [InlineData("deleted_scenes", true)]
    [InlineData("Trailers", false)]
    [InlineData("Bonuses", false)]
    [InlineData("Heat", false)]
    [InlineData("Heat_trailer", false)]
    public void ABonusIsKnownByItsName(string stem, bool expected) => Assert.Equal(expected, VideoNames.HasExtraName(stem));

    [Theory]
    [InlineData("Extras", true)]
    [InlineData("extra", true)]
    [InlineData("BONUS", true)]
    [InlineData("Suppléments", true)]
    [InlineData("supplement", true)]
    [InlineData("Featurettes", true)]
    [InlineData("Behind the scenes", true)]
    [InlineData("behind-the-scenes", true)]
    [InlineData("making.of", true)]
    [InlineData("Trailers", true)]
    [InlineData("Bandes-annonces", true)]
    [InlineData("bandeannonce", true)]
    [InlineData("Samples", true)]
    [InlineData("@eaDir", true)]
    [InlineData("#recycle", true)]
    [InlineData("#snapshot", true)]
    [InlineData("Extras 2", false)]
    [InlineData("Les bonus", false)]
    [InlineData("Saison 1", false)]
    public void SomeFoldersNeverHoldAFilm(string name, bool expected) => Assert.Equal(expected, VideoNames.IsSkippedFolder(name));

    // ---- films sur le disque

    [Fact]
    public void AFolderNamesTheOnlyFilmItHolds()
    {
        Put("Heat (1995)/heat.mkv", "Heat (1995)/Extras/x.mkv", "Heat (1995)/.cache/x.mkv", "Heat (1995)/heat.mp4", "Racine/vide.txt");

        Assert.Equal("Heat (1995) | Heat (1995) | True | heat.mkv", Found());
    }

    /// <summary>Le dossier de la bibliothèque ne prête jamais son nom.</summary>
    [Fact]
    public void ManyFilmsNameThemselves()
    {
        Put("Seul.MKV");
        Assert.Equal(". | Seul | False | Seul.MKV", Found());

        Put("Saga/1 - Joker.mkv", "Saga/2 - Folie à deux.mkv", "Étage/film.mkv", "Étage/Dessous/autre.mkv");
        Same("""
            . | Seul | False | Seul.MKV
            Saga | 1 - Joker | False | 1 - Joker.mkv
            Saga | 2 - Folie à deux | False | 2 - Folie à deux.mkv
            Étage | film | False | film.mkv
            Étage/Dessous | Dessous | True | autre.mkv
            """);
    }

    [Fact]
    public void ThePartsOfAFilmAreOneFilm()
    {
        Put("Heat CD1.mkv", "Heat - cd 2.mkv", "Alien.mkv", "M CD1.mkv", "Nu/CD1.mkv", "Nu/CD 2.mkv", "Nu/Suite/Disc 1.mkv", "Nu/Suite/Le film.mkv");

        Same("""
            . | Alien | False | Alien.mkv
            . | Heat | False | Heat - cd 2.mkv, Heat CD1.mkv
            . | M | False | M CD1.mkv
            Nu | CD 2 | False | CD 2.mkv, CD1.mkv
            Nu/Suite | Disc 1 | False | Disc 1.mkv
            Nu/Suite | Le film | False | Le film.mkv
            """);
    }

    [Fact]
    public void ThePartsOfAFilmAreFoundWhateverTheirCase()
    {
        Put("Up/Up CD1.mkv", "Up/UP cd2.mkv");

        Assert.Equal(2, VideoNames.FindMovies(_root).Single().Files.Count);
    }

    /// <summary>Un bonus se reconnaît à son nom, mais le plus gros fichier d'un dossier est toujours un film.</summary>
    [Fact]
    public void ABonusBesideTheFilmIsLeftOut()
    {
        Put("Heat/Heat.mkv", "Heat/Heat trailer.mkv", "Seul/Trailer.mkv", "Égaux/A.mkv", "Égaux/B bonus.mkv");
        File.WriteAllBytes(Path.Combine(_root, "Heat", "Heat.mkv"), [1, 2]);

        Same("""
            Heat | Heat | True | Heat.mkv
            Seul | Seul | True | Trailer.mkv
            Égaux | A | False | A.mkv
            Égaux | B bonus | False | B bonus.mkv
            """);
    }

    [Fact]
    public void AMissingLibraryHoldsNoFilm() => Assert.Empty(VideoNames.FindMovies(Path.Combine(_root, "absent")));

    // ---- outils

    private void Put(params string[] names)
    {
        foreach (string path in names.Select(x => Path.Combine(_root, x)))
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, "x");
        }
    }

    private void Same(string expected) => Assert.Equal(expected.ReplaceLineEndings(), Found());

    private string Found() => string.Join(Environment.NewLine, VideoNames.FindMovies(_root).Select(x => $"{Folder.Relative(_root, x.Folder)} | {x.RawName} | {x.OwnsFolder} | {string.Join(", ", x.Files.Select(Path.GetFileName))}"));
}
