using System.Buffers.Binary;
using System.Globalization;
using System.Text;
using System.Text.Json.Nodes;
using MediaHub.Scan;

namespace MediaHub.Tests;

/// <summary>Le scan des films et des séries sur de petites médiathèques écrites pour l'essai ; les valeurs attendues sont celles que le hub Python rend pour les mêmes fichiers.</summary>
public sealed class VideoScannerTests : IDisposable
{
    /// <summary>Une ligne par fichier : son chemin, puis après « | » sa durée en minutes et ses tags (niveau, nom, valeur). Sans « | », le contenu n'est pas un film.</summary>
    private const string Films = """
        Inception/film.mkv | min=90 ; 50 TITLE=Le titre ; 50 SUMMARY=Résumé ; 50 DATE_RELEASED=2010-07-16 ; 50 TMDB=movie/27205 ; 50 GENRE=Action, Science-Fiction ; 50 DIRECTOR=Nolan ; 50 DIRECTOR/TMDB=person/525 ; 50 ACTOR=Leo (Cobb) ; 70 TITLE=Saga ; 70 PART_NUMBER=2
        Inception/Folder.PNG
        Alien (1979) [tmdbid-348]/x.mkv | min=0.5
        Alien (1979) [tmdbid-348]/thumb.jpg
        1.5 - Dark Fury.mkv
        poster.jpg
        Saga/3 - Trois.mkv | min=1
        Saga/4 - Quatre.mkv | min=1 ; 50 TITLE=Vrai titre
        Saga/poster.jpg
        Coupé (2001)/Coupé CD1.mkv | min=10 ; 50 TITLE=Coupé en deux
        Coupé (2001)/Coupé CD2.mkv | min=0.25
        Coupé (2001)/cover.webp
        """;

    private const string Series = """
        Dark/Saison 1/Dark S01E02 - Mensonges.mkv | min=50 ; 50 TITLE=Mensonges ; 50 PART_NUMBER=2 ; 60 PART_NUMBER=1 ; 70 TITLE=Dark (série) ; 50 DATE_RELEASED=2017-12-01 ; 50 SYNOPSIS=Suite
        Dark/Saison 1/01.Secrets_et.autres.mkv | min=1
        Dark/Saison 1/Dark trailer.mkv
        Dark/Saison 1/poster.jpg
        Dark/Specials/Making.mp4
        Dark/Saison 02/S02E01.avi
        Dark/hors saison.mkv
        Dark/folder.jpg
        _Marvel/Loki [tmdbid-84958]/Loki S02E03.mkv | min=1 ; 50 DATE_RELEASED=2023
        _Marvel/Loki [tmdbid-84958]/Loki.1x04.mkv | min=1 ; 60 PART_NUMBER=4 ; 50 DATE_RELEASED=2021-06
        _Marvel/Loki [tmdbid-84958]/bonus.txt
        _Marvel/Phase 4/Hulk/05 - Cinq.webm
        A/B/C/D/x.mkv
        Vide/notes.txt
        __caché/Non/S01E01.mkv
        #recycle/Non/S01E01.mkv
        Extras/Non/S01E01.mkv
        Racine S01E01.mkv
        """;

    private const long Start = 1_600_000_000;

    private readonly string _root = Directory.CreateTempSubdirectory("media-hub-api-").FullName;
    private readonly Dictionary<string, KnownEntry> _known = [];
    private readonly Dictionary<string, JsonNode?> _sheets = [];

    public void Dispose() => Directory.Delete(_root, true);

    // ---- scans entiers

    [Fact]
    public void FilmsAreReadFromTheirTagsThenFromTheirNames()
    {
        Build(Films);
        ScanResult found = Movies();

        Same("""
            75762fc3db9611f6 | movie | Dark Fury |  |  |  | [] | 1 | 1600000004 | {"tmdb": "", "directors": [], "writers": [], "actors": [], "person_ids": {}, "date": "", "part": "1.5", "image": "", "tagged": false, "folder": "", "duration": 0}
            60c5a3a992710757 | movie | Alien | 1979 |  |  | [] | 1 | 1600000002 | {"tmdb": "", "directors": [], "writers": [], "actors": [], "person_ids": {}, "date": "", "part": null, "image": "Alien (1979) [tmdbid-348]/thumb.jpg", "tagged": false, "folder": "Alien (1979) [tmdbid-348]", "duration": 30.0}
            d07618786b1cccda | movie | Coupé en deux | 2001 |  |  | [] | 2 | 1600000010 | {"tmdb": "", "directors": [], "writers": [], "actors": [], "person_ids": {}, "date": "", "part": null, "image": "Coupé (2001)/cover.webp", "tagged": true, "folder": "Coupé (2001)", "duration": 615.0}
            a62ec5e7e3d28b50 | movie | Le titre | 2010 | Saga | Résumé | ["Action", "Science-Fiction"] | 1 | 1600000000 | {"tmdb": "movie/27205", "directors": ["Nolan"], "writers": [], "actors": [{"name": "Leo", "role": "Cobb"}], "person_ids": {"Nolan": 525}, "date": "2010-07-16", "part": 2, "image": "Inception/Folder.PNG", "tagged": true, "folder": "Inception", "duration": 5400.0}
            34dfb353a247716d | movie | Trois |  |  |  | [] | 1 | 1600000006 | {"tmdb": "", "directors": [], "writers": [], "actors": [], "person_ids": {}, "date": "", "part": 3, "image": "", "tagged": false, "folder": "Saga", "duration": 60.0}
            064ff68fb5382ca6 | movie | Vrai titre |  |  |  | [] | 1 | 1600000007 | {"tmdb": "", "directors": [], "writers": [], "actors": [], "person_ids": {}, "date": "", "part": 4, "image": "", "tagged": true, "folder": "Saga", "duration": 60.0}
            75762fc3db9611f6 | 1.5 - Dark Fury.mkv | - | 1 | Dark Fury |  | 0.0 | 1600000004
            60c5a3a992710757 | Alien (1979) [tmdbid-348]/x.mkv | - | 1 | Alien |  | 30.0 | 1600000002
            d07618786b1cccda | Coupé (2001)/Coupé CD1.mkv | - | 1 | Coupé en deux - partie 1 |  | 600.0 | 1600000009
            d07618786b1cccda | Coupé (2001)/Coupé CD2.mkv | - | 2 | Coupé en deux - partie 2 |  | 15.0 | 1600000010
            a62ec5e7e3d28b50 | Inception/film.mkv | - | 1 | Le titre |  | 5400.0 | 1600000000
            34dfb353a247716d | Saga/3 - Trois.mkv | - | 1 | Trois |  | 60.0 | 1600000006
            064ff68fb5382ca6 | Saga/4 - Quatre.mkv | - | 1 | Vrai titre |  | 60.0 | 1600000007
            """, Shown(found));
        Assert.Equal((0, 7), (found.Reused, found.Read));
    }

    [Fact]
    public void ShowsAreReadFromTheirFoldersAndTheirTags()
    {
        Build(Series);
        ScanResult found = Shows();

        Same("""
            de792c495013bd61 | show | Loki | 2021 | _Marvel |  | [] | 2 | 1600000009 | {"tmdb_pinned": "84958", "image": "", "seasons": [2, 4], "season_images": {}, "folder": "_Marvel/Loki [tmdbid-84958]", "tagged": true}
            48f1d4b41c655acb | show | Hulk |  | _Marvel |  | [] | 1 | 1600000011 | {"tmdb_pinned": "", "image": "", "seasons": [1], "season_images": {}, "folder": "_Marvel/Phase 4/Hulk", "tagged": false}
            571794776c327d77 | show | Dark (série) | 2017 |  |  | [] | 4 | 1600000005 | {"tmdb_pinned": "", "image": "Dark/folder.jpg", "seasons": [0, 1, 2], "season_images": {"1": "Dark/Saison 1/poster.jpg"}, "folder": "Dark", "tagged": true}
            de792c495013bd61 | _Marvel/Loki [tmdbid-84958]/Loki S02E03.mkv | 2 | 3 | Loki S02E03 |  | 60.0 | 1600000008
            de792c495013bd61 | _Marvel/Loki [tmdbid-84958]/Loki.1x04.mkv | 4 | 4 | Loki 1x04 |  | 60.0 | 1600000009
            48f1d4b41c655acb | _Marvel/Phase 4/Hulk/05 - Cinq.webm | 1 | 5 | Cinq |  | 0.0 | 1600000011
            571794776c327d77 | Dark/Specials/Making.mp4 | 0 | - | Making |  | 0.0 | 1600000004
            571794776c327d77 | Dark/Saison 1/01.Secrets_et.autres.mkv | 1 | 1 | Secrets et autres |  | 60.0 | 1600000001
            571794776c327d77 | Dark/Saison 1/Dark S01E02 - Mensonges.mkv | 1 | 2 | Mensonges | Suite | 3000.0 | 1600000000
            571794776c327d77 | Dark/Saison 02/S02E01.avi | 2 | 1 | S02E01 |  | 0.0 | 1600000005
            """, Shown(found));
    }

    // ---- ordre et saison des épisodes

    [Fact]
    public void EpisodesFollowTheirNumberThenTheirName()
    {
        Build("""
            D/Saison 1/S01E02.mkv
            D/Saison 1/Zed.mkv
            D/Saison 1/alpha.mkv
            D/Saison 1/Beta.mkv
            D/Saison 1/x.mkv | min=1 ; 50 PART_NUMBER=1,5
            D/Saison 1/S01E01.mkv
            """);

        Assert.Equal("S01E01.mkv 1, x.mkv 1.5, S01E02.mkv 2, alpha.mkv -, Beta.mkv -, Zed.mkv -", Numbers());
    }

    /// <summary>Un épisode 0 n'a pas de place dans la saison : il vient avec ceux qui n'ont pas de numéro.</summary>
    [Fact]
    public void EpisodeZeroComesLast()
    {
        Build("""
            D/Saison 1/S01E01.mkv
            D/Saison 1/S01E00.mkv
            D/Saison 1/alpha.mkv
            D/Saison 1/y.mkv | min=1 ; 50 PART_NUMBER=0
            """);

        Assert.Equal("S01E01.mkv 1, alpha.mkv -, S01E00.mkv 0, y.mkv 0", Numbers());
    }

    /// <summary>Un dossier de saison au numéro démesuré garde ce numéro.</summary>
    [Fact]
    public void AHugeSeasonKeepsItsNumber()
    {
        Build("""
            D/Saison 2/a.mkv
            D/Saison 4294967297/b.mkv
            """);

        Assert.Equal("2, 4294967297", string.Join(", ", Shows().Entries.Select(x => Values.Show(x["season"]))));
    }

    /// <summary>Sans dossier de saison : le nom, puis le tag, puis la première saison.</summary>
    [Fact]
    public void AFlatShowStillHasSeasons()
    {
        Build("""
            D/a.mkv | min=1 ; 60 PART_NUMBER=0
            D/b.mkv | min=1 ; 60 PART_NUMBER=2,7
            D/c.mkv
            D/S3E4.mkv | min=1 ; 60 PART_NUMBER=9
            """);
        ScanResult found = Shows();

        Assert.Equal("D/a.mkv 1, D/c.mkv 1, D/b.mkv 2, D/S3E4.mkv 3", string.Join(", ", found.Entries.Select(x => $"{x["rel"]} {x["season"]}")));
        Assert.Contains("\"seasons\": [1, 2, 3]", (string)found.Items.Single()["meta"]!);
    }

    /// <summary>Une seule saison fait une série, et un nom d'une lettre est un nom.</summary>
    [Fact]
    public void OneLetterNamesAreKept()
    {
        Build("""
            X/Groupe/V/Saison 1/S01E01 - A.mkv
            Y/S01E01.mkv | min=1 ; 50 TITLE=B
            """);
        ScanResult found = Shows();

        Assert.Equal(["V X", "Y "], found.Items.Select(x => $"{x["title"]} {x["grp"]}"));
        Assert.Equal(["A", "B"], found.Entries.Select(x => (string)x["title"]!));
    }

    // ---- fiches gardées

    [Fact]
    public void TheSheetOfAShowWinsOverItsTags()
    {
        Build("D/S01E01.mkv | min=1 ; 50 DATE_RELEASED=1999 ; 70 TITLE=Tag");
        _sheets[ScanRows.Id("video", "D")] = JsonNode.Parse("""{"title": "Titre", "summary": "Résumé", "genres": ["Drame"], "year": 2001, "tmdb": 5, "poster": "p.jpg", "image": "autre.jpg"}""");
        Assert.Equal("""Titre | 2001 | Résumé | ["Drame"] | {"tmdb_pinned": "", "image": "autre.jpg", "seasons": [1], "season_images": {}, "folder": "D", "tagged": true, "tmdb": 5, "poster": "p.jpg"}""", Sheet());

        _sheets[ScanRows.Id("video", "D")] = JsonNode.Parse("""{"title": "", "summary": null, "year": 0}""");
        Assert.Equal("""Tag | 1999 |  | [] | {"tmdb_pinned": "", "image": "", "seasons": [1], "season_images": {}, "folder": "D", "tagged": true}""", Sheet());

        string Sheet() => Line(Shows().Items.Single(), "title", "year", "summary", "genres", "meta");
    }

    /// <summary>Un film ne reprend de sa fiche que la note, et seulement celle du film que disent ses tags.</summary>
    [Theory]
    [InlineData("50 TMDB=movie/5", """{"tmdb": 5, "vote": 7.5}""", true)]
    [InlineData("50 TMDB=movie/5", """{"tmdb": 5.0}""", true)]
    [InlineData("50 TMDB=movie/6", """{"tmdb": 5}""", false)]
    [InlineData("50 TMDB=movie/5", """{"tmdb": null}""", false)]
    [InlineData("50 TMDB=movie/5", """{"tmdb": "5"}""", false)]
    [InlineData("50 TMDB=movie/5", "[5]", false)]
    [InlineData("50 TITLE=F", """{"tmdb": 5}""", false)]
    public void AFilmKeepsTheRatingOfTheSameFilm(string tag, string rating, bool kept)
    {
        Build($"F.mkv | min=1 ; {tag}");
        _sheets[ScanRows.Id("video", "F.mkv")] = JsonNode.Parse($$"""{"tmdb_rating": {{rating}}, "title": "non"}""");
        JsonObject item = Movies().Items.Single();

        Assert.Equal("F", (string)item["title"]!);
        Assert.Equal(kept ? rating : null, JsonNode.Parse((string)item["meta"]!)!["tmdb_rating"] is JsonNode found ? StoredJson.Dump(found) : null);
    }

    // ---- fichiers repris du scan précédent

    [Theory]
    [InlineData("""{"info": {"title": "Vieux"}, "read": 3}""", true, false)]
    [InlineData("""{"info": {"title": "Vieux"}, "read": 2}""", false, false)]
    [InlineData("""{"info": {"title": "Vieux"}}""", false, true)]
    [InlineData("""{"info": {"title": "Vieux"}, "read": 1}""", false, true)]
    [InlineData("""{"info": {"unreadable": true}, "read": 3}""", false, false)]
    [InlineData("""{"info": {"unreadable": true}}""", false, false)]
    [InlineData("""{"read": 3}""", false, false)]
    public void AFileReadTheSameWayIsNotReadAgain(string meta, bool film, bool show)
    {
        Build("F/S01E01.mkv | min=1 ; 50 TITLE=Neuf");
        _known["F/S01E01.mkv"] = new KnownEntry(new FileInfo(Path.Combine(_root, "F", "S01E01.mkv")).Length, Start, meta, 7);

        Assert.Equal(film ? "Vieux 7.0 1 0" : "Neuf 60.0 0 1", Shown(Movies()));
        Assert.Equal(show ? "Vieux 7.0 1 0" : "Neuf 60.0 0 1", Shown(Shows()));

        static string Shown(ScanResult found) => $"{found.Entries.Single()["title"]} {Values.Show(found.Entries.Single()["duration"])} {found.Reused} {found.Read}";
    }

    [Theory]
    [InlineData(1, 0)]
    [InlineData(0, 1)]
    public void AFileThatChangedIsReadAgain(long size, long time)
    {
        Build("F.mkv | min=1 ; 50 TITLE=Neuf");
        _known["F.mkv"] = new KnownEntry(new FileInfo(Path.Combine(_root, "F.mkv")).Length + size, Start + time, """{"info": {"title": "Vieux"}, "read": 3}""", 7);

        Assert.Equal("Neuf", (string)Movies().Entries.Single()["title"]!);
    }

    [Fact]
    public void WhatWasReadIsKeptWithTheEntry()
    {
        Build("F/S01E01.mkv | min=1 ; 50 TITLE=Neuf");

        Assert.Equal("""{"info": {"title": "Neuf", "has_tags": true}, "read": 3}""", (string)Movies().Entries.Single()["meta"]!);
        Assert.Equal("""{"info": {"title": "Neuf", "has_tags": true}}""", (string)Shows().Entries.Single()["meta"]!);
        Assert.Equal(new FileInfo(Path.Combine(_root, "F", "S01E01.mkv")).Length, (long)Shows().Entries.Single()["size"]!);
    }

    // ---- lecture d'un fichier

    [Theory]
    [InlineData("a.mp4 | min=1 ; 50 TITLE=x", "{} 0")]
    [InlineData("a.mkv", """{"unreadable": true} 0""")]
    [InlineData("a.MKV | min=1 ; 50 TITLE=x", """{"title": "x", "has_tags": true} 60.0""")]
    [InlineData("a.mkv | min=0 ; 50 TITLE=x", """{"title": "x", "has_tags": true} 0""")]
    [InlineData("a.mkv | min=1", "{} 60.0")]
    public void AFileGivesItsTagsAndItsDuration(string file, string expected)
    {
        Build(file);
        (JsonObject info, JsonValue duration) = VideoScanner.ReadFile(Path.Combine(_root, file.Split(" | ")[0]));

        Assert.Equal(expected, $"{StoredJson.Dump(info)} {StoredJson.Dump(duration)}");
    }

    [Theory]
    [InlineData("", """{"has_tags": true}""")]
    [InlineData("50 TITLE= ; 50 TITLE=Deux ; 50 TITLE=Trois", """{"title": "Deux", "has_tags": true}""")]
    [InlineData("50 SUMMARY=court ; 50 SYNOPSIS=long", """{"synopsis": "long", "has_tags": true}""")]
    [InlineData("50 GENRE= Action ,, Drame,", """{"genres": ["Action", "Drame"], "has_tags": true}""")]
    [InlineData("50 GENRE=X", """{"genres": ["X"], "has_tags": true}""")]
    [InlineData("50 GENRE=, ,", """{"has_tags": true}""")]
    [InlineData("50 WRITTEN_BY=A ; 50 WRITTEN_BY= ; 50 WRITTEN_BY=B ; 50 DIRECTOR=C", """{"directors": ["C"], "writers": ["A", "B"], "has_tags": true}""")]
    [InlineData("50 PART_NUMBER=2.0 ; 60 PART_NUMBER=1,5 ; 70 PART_NUMBER=x", """{"number": 2, "season": 1.5, "has_tags": true}""")]
    [InlineData("50 PART_NUMBER=0 ; 60 PART_NUMBER=-1 ; 70 PART_NUMBER= 7 ", """{"number": 0, "collection_part": 7, "season": -1, "has_tags": true}""")]
    [InlineData("60 TITLE=Saison un ; 70 TITLE=Dark ; 30 TITLE=Piste", """{"collection": "Dark", "season_title": "Saison un", "has_tags": true}""")]
    [InlineData("50 ACTOR=Tom (Woody (voice)) ; 50 ACTOR/TMDB=person/31 ; 50 ACTOR=Seul", """{"actors": [{"name": "Tom", "role": "Woody (voice)"}, {"name": "Seul", "role": ""}], "person_ids": {"Tom": 31}, "has_tags": true}""")]
    [InlineData("50 DIRECTOR=A ; 60 TITLE=x ; 50 DIRECTOR/TMDB=person/1", """{"directors": ["A"], "person_ids": {"A": 1}, "season_title": "x", "has_tags": true}""")]
    [InlineData("50 DIRECTOR=A ; 50 TITLE=x ; 50 DIRECTOR/TMDB=person/1", """{"title": "x", "directors": ["A"], "has_tags": true}""")]
    [InlineData("50 DIRECTOR=A ; 50 WRITTEN_BY/TMDB=person/1 ; 50 DIRECTOR/TMDB=person/2", """{"directors": ["A"], "has_tags": true}""")]
    [InlineData("50 DIRECTOR=A ; 50 DIRECTOR/TMDB=person/1 ; 50 DIRECTOR/TMDB=person/2 ; 50 DIRECTOR=A ; 50 DIRECTOR/TMDB=person/3", """{"directors": ["A", "A"], "person_ids": {"A": 1}, "has_tags": true}""")]
    [InlineData("50 DIRECTOR=A ; 50 DIRECTOR/TMDB=movie/1 ; 50 DIRECTOR=B ; 50 DIRECTOR/TMDB=person/1234567890123 ; 50 DIRECTOR= ; 50 DIRECTOR/TMDB=person/4", """{"directors": ["A", "B"], "has_tags": true}""")]
    [InlineData("50 WRITTEN_BY=W ; 50 WRITTEN_BY/TMDB=person/007 ; 50 ACTOR/TMDB=person/9", """{"writers": ["W"], "person_ids": {"W": 7}, "has_tags": true}""")]
    [InlineData("50 PART_NUMBER=1e3 ; 70 PART_NUMBER=1_0", """{"number": 1000, "collection_part": 10, "has_tags": true}""")]
    public void TagsSayWhatTheFilmIs(string tags, string expected) => Assert.Equal(expected, StoredJson.Dump(VideoScanner.TagInfo([.. tags.Split(" ; ", StringSplitOptions.RemoveEmptyEntries).Select(x => (long.Parse(x[..2], CultureInfo.InvariantCulture), x[3..x.IndexOf('=')], x[(x.IndexOf('=') + 1)..]))])));

    [Theory]
    [InlineData("Tom Hanks", "Tom Hanks", "")]
    [InlineData("Tom Hanks (Forrest)", "Tom Hanks", "Forrest")]
    [InlineData("Tom Hanks (Woody (voice))  ", "Tom Hanks", "Woody (voice)")]
    [InlineData("Tom) (x", "Tom) (x", "")]
    [InlineData("Tom x)", "Tom x)", "")]
    [InlineData("(rôle)", "", "rôle")]
    [InlineData("Tom ()", "Tom", "")]
    [InlineData("Tom (a) (b)", "Tom (a)", "b")]
    [InlineData("Tom (a) b", "Tom (a) b", "")]
    [InlineData("", "", "")]
    [InlineData(" Tom  (a) ", " Tom", "a")]
    public void AnActorCanCarryARole(string text, string name, string role) => Assert.Equal((name, role), VideoScanner.SplitActor(text));

    [Theory]
    [InlineData("\"movie/27205\"", 27205L)]
    [InlineData("\" MOVIE/5 \"", 5L)]
    [InlineData("\"27205\"", 27205L)]
    [InlineData("27205", 27205L)]
    [InlineData("0", 0L)]
    [InlineData("true", null)]
    [InlineData("false", null)]
    [InlineData("null", null)]
    [InlineData("\"\"", null)]
    [InlineData("\"tv/5\"", null)]
    [InlineData("\"movie/\"", null)]
    [InlineData("\"movie/123456789012\"", 123456789012L)]
    [InlineData("\"movie/1234567890123\"", null)]
    [InlineData("5.0", null)]
    [InlineData("\"movie/5/x\"", null)]
    public void AFilmIsKnownByItsTmdbNumber(string value, long? expected) => Assert.Equal(expected, VideoScanner.FilmId(JsonNode.Parse(value)));

    [Theory]
    [InlineData("Dark [tmdbid-1]", "Dark")]
    [InlineData("[tmdbid-1]", "")]
    [InlineData(" Dark ", "Dark")]
    [InlineData(" V ", "V")]
    [InlineData("Dark - {tmdb-2}", "Dark")]
    [InlineData("  ", "  ")]
    public void AFolderNameLosesItsIdentifier(string name, string expected) => Assert.Equal(expected, VideoScanner.CleanName(name));

    // ---- image d'un dossier

    [Fact]
    public void TheBestNamedImageIsTaken()
    {
        Assert.Equal("", VideoScanner.FolderImage(Path.Combine(_root, "absent")));

        foreach (string name in new[] { "autre.jpg", "poster.gif", "thumb.webp", "front.jpg", "Cover.PNG", "cover.jpeg", "folder.webp", "poster.png", "POSTER.jpg" })
        {
            Build(name);
            Assert.Equal(name is "autre.jpg" or "poster.gif" ? "" : name, VideoScanner.FolderImage(_root));
        }
    }

    // ---- outils

    private MediaLibrary Library => new("video", "Vidéo", "movies", _root);

    private ScanResult Movies() => VideoScanner.Movies(Library, _known, _sheets);

    private ScanResult Shows() => VideoScanner.Shows(Library, _known, _sheets);

    /// <summary>Les épisodes dans l'ordre, avec leur numéro.</summary>
    private string Numbers() => string.Join(", ", Shows().Entries.Select(x => $"{Path.GetFileName((string)x["rel"]!)} {(x["number"] is JsonNode number ? Values.Show(number) : "-")}"));

    private static void Same(string expected, string found) => Assert.Equal(expected.ReplaceLineEndings("\n"), found);

    private static string Shown(ScanResult found) => string.Join('\n', found.Items.Select(x => Line(x, "id", "type", "title", "year", "grp", "summary", "genres", "count", "added", "meta")).Concat(found.Entries.Select(x => Line(x, "item_id", "rel", "season", "number", "title", "summary", "duration", "mtime"))));

    private static string Line(JsonObject row, params string[] columns) => string.Join(" | ", columns.Select(x => row[x] is JsonNode value ? Values.Show(value) : "-"));

    private void Build(string files)
    {
        foreach ((string line, int i) in files.ReplaceLineEndings("\n").Split('\n').Select((x, i) => (x, i)))
        {
            string[] parts = line.Split(" | ");
            string path = Path.Combine(_root, parts[0]);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllBytes(path, parts.Length == 1 ? "rien"u8.ToArray() : Film(parts[1]));
            File.SetLastWriteTimeUtc(path, DateTime.UnixEpoch.AddSeconds(Start + i));
        }
    }

    /// <summary>Un .mkv sans image ni son : sa durée et ses tags.</summary>
    private static byte[] Film(string description)
    {
        string[] fields = description.Split(" ; ");
        byte[] duration = new byte[8];
        BinaryPrimitives.WriteDoubleBigEndian(duration, double.Parse(fields[0][4..], CultureInfo.InvariantCulture) * 60_000);
        byte[] tags = [.. fields.Skip(1).SelectMany(Tag)];

        return [.. Element([0x1A, 0x45, 0xDF, 0xA3], [1]), .. Element([0x18, 0x53, 0x80, 0x67], [.. Element([0x15, 0x49, 0xA9, 0x66], Element([0x44, 0x89], duration)), .. Element([0x12, 0x54, 0xC3, 0x67], tags)])];
    }

    /// <summary>« 50 TITLE=Heat ».</summary>
    private static byte[] Tag(string field)
    {
        string name = field[3..field.IndexOf('=')];
        byte[] level = Element([0x63, 0xC0], Element([0x68, 0xCA], [byte.Parse(field[..2], CultureInfo.InvariantCulture)]));

        return Element([0x73, 0x73], [.. level, .. Element([0x67, 0xC8], [.. Element([0x45, 0xA3], Encoding.UTF8.GetBytes(name)), .. Element([0x44, 0x87], Encoding.UTF8.GetBytes(field[(field.IndexOf('=') + 1)..]))])]);
    }

    internal static byte[] Element(byte[] id, byte[] content)
    {
        byte[] size = new byte[4];
        BinaryPrimitives.WriteInt32BigEndian(size, content.Length | 0x10000000);

        return [.. id, .. size, .. content];
    }
}
