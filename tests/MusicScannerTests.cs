using System.Text;
using System.Text.Json.Nodes;
using MediaHub.Scan;

namespace MediaHub.Tests;

/// <summary>Le scan de musique : ce que disent les tags et les noms de dossiers, puis des médiathèques entières de FLAC minuscules, écrits par le test.</summary>
public sealed class MusicScannerTests : IDisposable
{
    private const string Mbid1 = "aaaaaaaa-1111-2222-3333-444444444444";
    private const string Mbid2 = "bbbbbbbb-1111-2222-3333-444444444444";

    private readonly string _root = Directory.CreateTempSubdirectory("media-hub-api-").FullName;

    public void Dispose()
    {
        foreach (string path in Directory.EnumerateFiles(_root, "*", SearchOption.AllDirectories))
            File.SetAttributes(path, FileAttributes.Normal);

        Directory.Delete(_root, true);
    }

    // --- Une piste ---

    [Fact]
    public void TagsDescribeATrack()
    {
        AudioTags tags = Tags(("TITLE", "T"), ("DISCNUMBER", "2/3"), ("TRACKNUMBER", " 04/12 "), ("ARTIST", "A"), ("ALBUMARTIST", "B"), ("ALBUM ARTIST", "ignoré"), ("ALBUM", "C"), ("ORIGINALYEAR", "1999"), ("DATE", "2005-03-01"), ("GENRE", "Rock; ;P"), ("GENRE", "Jazz"), ("LABEL", "L"), ("CATALOGNUMBER", "K"), ("MUSICBRAINZ_ALBUMID", " ABC "), ("MUSICBRAINZ_ALBUMARTISTID", ""), ("MUSICBRAINZ_ALBUMARTISTID", Mbid1), ("MUSICBRAINZ_ALBUMARTISTID", Mbid1.ToUpperInvariant()));
        (tags.Duration, tags.Pictures) = (2.349, 1);

        Assert.Equal($$"""{"title": "T", "disc": 2, "number": 4, "artist": "A", "albumartist": "B", "album": "C", "artistid": "{{Mbid1}}", "year": "1999", "date": "2005-03-01", "genres": ["Rock", "P", "Jazz"], "label": "L", "catalog": "K", "tracktotal": 12, "disctotal": 3, "mbid": "abc", "duration": 2.35, "cover": true}""", StoredJson.Dump(MusicScanner.TrackInfo("01 - Nom.flac", tags, null)));
    }

    [Fact]
    public void ATrackWithoutTagsIsNamedAfterItsFile()
    {
        AudioTags silent = Tags();
        silent.Duration = 0;

        Assert.Equal("""{"title": "Morceau", "disc": null, "number": null, "artist": "", "albumartist": "", "album": "", "artistid": "", "year": "", "date": "", "genres": [], "label": "", "catalog": "", "tracktotal": null, "disctotal": null, "mbid": "", "duration": null, "cover": false}""", StoredJson.Dump(MusicScanner.TrackInfo("Morceau.flac", silent, null)));
        Assert.Null(MusicScanner.TrackInfo("Morceau.flac", Tags(), null)["duration"]);
    }

    [Theory]
    [InlineData("03 Morceau", "", "", null, null, 3L)]
    [InlineData(" 3 Morceau", "", "", null, null, 3L)]
    [InlineData("Paire - 01-02 Nom", "", "", null, 1L, 2L)]
    [InlineData("Paire - 01-02 Nom", "", "", 3L, 3L, 2L)]
    [InlineData("Paire - 01-02 Nom", "", "4", null, 4L, 2L)]
    [InlineData("Paire - 01-02 Nom", "9", "", null, null, 9L)]
    [InlineData("03 Morceau", "face A", "4", 1L, 1L, 3L)]
    public void NumbersComeFromTheDiscFolderThenTheTagsThenTheFileName(string name, string track, string disc, long? folder, long? expectedDisc, long? expectedTrack)
    {
        JsonObject info = MusicScanner.TrackInfo($"{name}.flac", Tags(("TRACKNUMBER", track), ("DISCNUMBER", disc)), folder);

        Assert.Equal((expectedDisc, expectedTrack), ((long?)info["disc"], (long?)info["number"]));
    }

    [Theory]
    [InlineData("12", "", "1/9", 12L)]
    [InlineData(" 12", "", "1/9", 12L)]
    [InlineData("", "11", "1/9", 11L)]
    [InlineData("0", "", "1/9", 9L)]
    [InlineData("1", "", "1", 1L)]
    [InlineData("beaucoup", "", "1", null)]
    public void TheTrackTotalHasItsOwnTagOrFollowsTheNumber(string total, string other, string number, long? expected) => Assert.Equal(expected, (long?)MusicScanner.TrackInfo("a.flac", Tags(("TRACKTOTAL", total), ("TOTALTRACKS", other), ("TRACKNUMBER", number)), null)["tracktotal"]);

    [Fact]
    public void FallbackTagsAreReadInOrder()
    {
        static JsonObject Info(params (string, string)[] tags) => MusicScanner.TrackInfo("a.flac", Tags(tags), null);

        Assert.Equal("B", (string?)Info(("ALBUM ARTIST", "B"))["albumartist"]);
        Assert.Equal("2003", (string?)Info(("YEAR", "2004"), ("DATE", "vers 2003"))["year"]);
        Assert.Equal("", (string?)Info(("ORIGINALYEAR", "?"), ("DATE", "2003"))["year"]);
        Assert.Equal("", (string?)Info(("MUSICBRAINZ_ALBUMARTISTID", "pas un identifiant"))["artistid"]);
        Assert.Equal("", (string?)Info(("MUSICBRAINZ_ALBUMARTISTID", Mbid1), ("MUSICBRAINZ_ALBUMARTISTID", "x"))["artistid"]);
    }

    [Fact]
    public void CreditsPairEachArtistWithItsIdentifier()
    {
        Flac("a.flac", ("ARTISTS", " A "), ("ARTISTS", " "), ("ARTISTS", "Bob"), ("MUSICBRAINZ_ARTISTID", Mbid1.ToUpperInvariant()), ("MUSICBRAINZ_ARTISTID", ""), ("MUSICBRAINZ_ARTISTID", "x"), ("ALBUMARTISTS", "C"), ("ALBUMARTISTS", " "), ("MUSICBRAINZ_ALBUMARTISTID", "Y"), ("MUSICBRAINZ_ALBUMARTISTID", " "), ("RELEASETYPE", " Album "), ("RELEASETYPE", " "), ("RELEASETYPE", "E"), ("DISCSUBTITLE", " Bonus "));
        Flac("b.flac", ("ARTISTS", "A"), ("ARTISTS", "B"), ("MUSICBRAINZ_ARTISTID", Mbid1));
        JsonObject first = Read("a.flac").Info, second = Read("b.flac").Info;

        Assert.Equal($$"""[{"name": "A", "id": "{{Mbid1}}"}, {"name": "Bob", "id": "x"}]""", StoredJson.Dump(first["artists"]!));
        Assert.Equal("""["C"] ["y"] ["album", "e"] "Bonus" """.Trim(), string.Join(' ', new[] { "albumartists", "albumartist_ids", "release_types", "disc_title" }.Select(x => StoredJson.Dump(first[x]!))));
        Assert.Equal("""[{"name": "A", "id": ""}, {"name": "B", "id": ""}]""", StoredJson.Dump(second["artists"]!));
    }

    // --- Un album ---

    [Fact]
    public void AnAlbumIsNamedByItsTagsThenByItsFolder()
    {
        AlbumHints none = new("", "", "");

        Assert.Equal(("T", "B"), Names(Release(new("H", "I", ""), Track("1.mp3", """{"album": "T", "albumartist": "B", "artist": "C"}"""))));
        Assert.Equal(("I", "C"), Names(Release(new("H", "I", ""), Track("1.mp3", """{"artist": "C"}"""))));
        Assert.Equal(("I", "H"), Names(Release(new("H", "I", ""), Track("1.mp3"))));
        Assert.Equal(("Dossier", MusicScanner.UnknownArtist), Names(Release(none, Track("1.mp3"))));

        static (string, string) Names(MusicRelease release) => (release.Title, release.Artist);
    }

    [Fact]
    public void TheMostCommonValueOfTheTracksWins()
    {
        Assert.Equal(["b", "a"], MusicScanner.MostCommon(["a", "", "b", "", "c", "", "b"], 2));
        Assert.Empty(MusicScanner.MostCommon(["", ""], 1));
        Assert.Equal(["a", "b", ""], MusicScanner.Strings(JsonNode.Parse("""["a", "b", 5]""")));
        Assert.Empty(MusicScanner.Strings(null));
        Assert.Equal(["Rock", "Pop"], Release(null, Track("1.mp3", """{"genres": ["Pop", "Rock"]}"""), Track("2.mp3", """{"genres": ["Rock"]}""")).Genres);
    }

    [Theory]
    [InlineData("Virgin", "Virgin")]
    [InlineData("[No Label]", "")]
    [InlineData("[none]", "")]
    public void PlaceholdersAreNotShown(string tag, string expected)
    {
        MusicRelease release = Release(null, Track("1.mp3", $$"""{"label": "{{tag}}", "catalog": "{{tag}}"}"""));

        Assert.Equal((expected, expected), (release.Label, release.Catalog));
    }

    [Theory]
    [InlineData("""{"mbid": "x"}""", """{"mbid": "x"}""", "x", 2)]
    [InlineData("""{"mbid": "x"}""", """{"mbid": "y"}""", "", 2)]
    [InlineData("""{"mbid": "x"}""", "{}", "", 1)]
    [InlineData("""{"mbid": ""}""", """{"mbid": ""}""", "", 0)]
    [InlineData("{}", "{}", "", 0)]
    public void TheMusicBrainzEditionNeedsEveryTrack(string first, string second, string expected, long tagged)
    {
        MusicRelease release = Release(null, Track("1.mp3", first), Track("2.mp3", second));

        Assert.Equal((expected, tagged), (release.Mbid, release.Tagged()));
    }

    [Fact]
    public void TracksAreOrderedByDiscThenNumberThenName()
    {
        MusicRelease release = Release(null, Track("é.flac", """{"disc": 2, "number": 1}"""), Track("sans b.mp3"), Track("Sans a.mp3"), Track("dix.mp3", """{"number": 10, "duration": 2}"""), Track("deux.mp3", """{"number": 2, "duration": 1}"""), Track("d.mp3", """{"disc": 2, "number": 1}"""));

        Assert.Equal(["1: deux dix Sans a sans b", "2: d é"], release.Discs.Select(x => $"{x.Number}: {string.Join(' ', x.Tracks.Select(t => t.Stem))}"));
        Assert.Equal(("3", "FLAC MP3"), (StoredJson.Dump(release.Duration), string.Join(' ', release.Formats)));
    }

    [Theory]
    [InlineData("1:1/2", 1, 2)]
    [InlineData("1:1/5 1:3/5 1:5/0", 3, 5)]
    [InlineData("1:1/2 2:1/3", 2, 5)]
    [InlineData("1:1/500", 1, 500)]
    [InlineData("1:1/501", 0, 0)]
    [InlineData("1:1/2 1:2/2", 0, 0)]
    [InlineData("1:2/1", 0, 0)]
    [InlineData("1:1/0", 0, 0)]
    [InlineData("1:1/3 1:null/3", 0, 0)]
    public void MissingTracksAreCountedFromTheTotals(string tracks, long owned, long expected)
    {
        MusicRelease release = Release(null, [.. tracks.Split(' ').Select(x => x.Split(':', '/')).Select(x => Track("a.mp3", $$"""{"disc": {{x[0]}}, "number": {{x[1]}}, "tracktotal": {{x[2]}}}"""))]);

        Assert.Equal(owned > 0 ? (owned, expected) : null, release.Progress());
    }

    [Fact]
    public void AFolderWithoutParentGivesNoArtist() => Assert.Equal(new AlbumHints("", "", ""), MusicScanner.FolderHints(Path.GetPathRoot(_root)!));

    // --- La médiathèque ---

    [Fact]
    public void AnAlbumBecomesAnItemAndItsEntries()
    {
        DateTime day = new(2024, 5, 6, 7, 8, 9, DateTimeKind.Utc);
        (string, string)[] album = [("ALBUM", "Discovery"), ("ALBUMARTIST", "Daft Punk"), ("DATE", "2001"), ("GENRE", "House")];
        Flac("Daft Punk/2001 - Discovery/01 - One.flac", [.. album, ("TITLE", "One More Time"), ("TRACKNUMBER", "1/3")]);
        Flac("Daft Punk/2001 - Discovery/Bonus.flac", album);
        Put("Daft Punk/2001 - Discovery/Folder.jpg");
        Put("Daft Punk/2001 - Discovery/COVER.png", FileAttributes.ReadOnly);
        File.SetLastWriteTimeUtc(At("Daft Punk/2001 - Discovery/Bonus.flac"), day);
        File.SetLastWriteTimeUtc(At("Daft Punk/2001 - Discovery/01 - One.flac"), day.AddDays(-1));
        ScanResult result = Scan();
        JsonObject item = Assert.Single(result.Items), entry = result.Entries[0], bonus = result.Entries[1];

        Assert.Equal(("album", "Discovery", "2001", "[\"House\"]", "Daft Punk", 1714979289L, 2L), ((string?)item["type"], (string?)item["title"], (string?)item["year"], (string?)item["genres"], (string?)item["grp"], (long)item["added"]!, (long)item["count"]!));
        Assert.Equal(ScanRows.Id("musique", "Daft Punk/2001 - Discovery"), (string?)item["id"]);
        Assert.Equal($$"""{"artist": "Daft Punk", "artist_id": "{{MusicScanner.ArtistId("DAFT PUNK")}}", "artist_mbid": "", "artist_mbids": [], "mbid": "", "label": "", "catalog": "", "formats": ["FLAC"], "tagged": 0, "folder": "Daft Punk/2001 - Discovery", "artist_dir": "Daft Punk", "cover_file": "COVER.png", "has_cover": true, "progress": null, "discs": 1, "duration": 4.0}""", (string?)item["meta"]);
        Assert.Equal(("Daft Punk/2001 - Discovery/01 - One.flac", "One More Time", 1L, 1L, 2.0), ((string?)entry["rel"], (string?)entry["title"], (long)entry["disc"]!, (long)entry["number"]!, (double)entry["duration"]!));
        Assert.Equal(((string?)item["id"], "audio", "Bonus", null), ((string?)bonus["item_id"], (string?)bonus["kind"], (string?)bonus["title"], bonus["number"]));
        Assert.Equal(("", "flac"), ((string?)MetaOf(bonus)["error"], (string?)MetaOf(bonus)["format"]));
        Assert.Equal((0, 2), (result.Reused, result.Read));
    }

    [Fact]
    public void OnlyWhatChangedIsReadAgain()
    {
        foreach (string name in new[] { "a", "b", "c", "d", "e" })
            Flac($"Artiste/Album/{name}.flac", ("TITLE", $"Titre {name}"));

        ScanResult first = Scan();
        var known = first.Entries.ToDictionary(x => (string)x["rel"]!, x => new KnownEntry((long)x["size"]!, (long)x["mtime"]!, (string)x["meta"]!, 0));
        ScanResult second = Scan(known);

        Assert.Equal((5, 0), (second.Reused, second.Read));
        Assert.Equal(first.Entries.Select(x => x.ToJsonString()), second.Entries.Select(x => x.ToJsonString()));

        Change("a", x => x with { Size = x.Size + 1 });
        Change("b", x => x with { Meta = "{cassé" });
        Change("c", x => x with { Meta = """{"info": {"title": "périmé"}}""" });
        Change("d", x => x with { Meta = "{}" });
        ScanResult third = Scan(known);

        Assert.Equal((1, 4), (third.Reused, third.Read));
        Assert.Equal(first.Entries.Select(x => x.ToJsonString()), third.Entries.Select(x => x.ToJsonString()));

        void Change(string name, Func<KnownEntry, KnownEntry> change) => known[$"Artiste/Album/{name}.flac"] = change(known[$"Artiste/Album/{name}.flac"]);
    }

    [Fact]
    public void AnUnreadableTrackKeepsItsError()
    {
        Put("Artiste/Album/01 - Faux.flac");
        JsonObject entry = Assert.Single(Scan().Entries);

        Assert.Equal(("01 - Faux", null, 0.0), ((string?)entry["title"], entry["number"], (double)entry["duration"]!));
        Assert.StartsWith("ce n'est pas un fichier FLAC", (string?)MetaOf(entry)["error"]);
    }

    /// <summary>Le reste d'une copie interrompue n'empêche pas de lire les autres pistes.</summary>
    [Fact]
    public void ATruncatedMp3DoesNotStopTheScan()
    {
        Flac("Artiste/Album/a.flac", ("TITLE", "Saine"));
        Put("Artiste/Album/b.mp3");
        File.WriteAllText(At("Artiste/Album/b.mp3"), "ID3");
        ScanResult result = Scan();

        Assert.Equal(["Saine", "b"], result.Entries.Select(x => (string?)x["title"]));
        Assert.Equal("étiquette ID3 tronquée", (string?)MetaOf(result.Entries[1])["error"]);
    }

    [Fact]
    public void AlbumsAreTheFoldersThatHoldMusic()
    {
        Flac("racine.flac");
        Flac("X/a.flac");
        Flac("Artiste/Album/a.flac");
        Flac("Artiste/Album/Inédits/a.flac");
        Flac("__Data__/a.flac");
        Flac("Artiste/#recycle/a.flac");
        Flac("Artiste/@eaDir/a.flac");
        Flac("Artiste/.caché/a.flac");
        Put("Artiste/Ogg/a.ogg");
        Put("Artiste/Vide/notes.nfo");
        List<MusicRelease> releases = MusicScanner.Releases(_root);

        Assert.Equal(["", "Artiste/Album", "Artiste/Album/Inédits", "X"], releases.Select(x => x.Rel));
        Assert.Equal(["", "Artiste", "Album", ""], releases.Select(x => x.Hints.Artist));
        Assert.Equal([ScanRows.Id("musique", "."), ScanRows.Id("musique", "X")], new[] { 0, 3 }.Select(x => (string?)Scan().Items[x]["id"]));
        Assert.Empty(MusicScanner.Releases(At("Absent")));
    }

    [Fact]
    public void DiscFoldersMakeOneAlbum()
    {
        Flac("A/Coffret/CD2/a.flac");
        Flac("A/Coffret/Disque 1 - Début/a.flac");
        Flac("A/Coffret/z.flac");
        Flac("A/Numéros/1 - Premier/a.flac");
        Flac("A/Numéros/2 - Second/a.flac");
        Directory.CreateDirectory(At("A/Numéros/Livret"));
        Flac("A/Seul/1 - Premier/a.flac");
        Flac("A/Trou/1 - Premier/a.flac");
        Flac("A/Trou/3 - Troisième/a.flac");

        Assert.Equal(["A/Coffret: ,2,1", "A/Numéros: 1,2", "A/Seul/1 - Premier: ", "A/Trou/1 - Premier: ", "A/Trou/3 - Troisième: "], MusicScanner.Releases(_root).Select(x => $"{x.Rel}: {string.Join(',', x.Tracks.Select(t => t.DiscFolder))}"));
    }

    [Theory]
    [InlineData("folder.jpg front.png", "folder.jpg", "")]
    [InlineData("cover.webp cover.jpg", "cover.jpg", "cover.jpg")]
    [InlineData("pochette.jpg", null, "")]
    public void OnlyACoverFileIsTheAlbumCover(string files, string? found, string shown)
    {
        Flac("A/Album/a.flac");

        foreach (string file in files.Split(' '))
            Put($"A/Album/{file}");

        JsonObject meta = MetaOf(Scan().Items[0]);

        Assert.Equal(found, Path.GetFileName(MusicScanner.Releases(_root)[0].CoverFile));
        Assert.Equal((shown, shown.Length > 0), ((string?)meta["cover_file"], (bool)meta["has_cover"]!));
    }

    [Fact]
    public void DiscTitlesTypesAndProgressAreShownOnlyWhenKnown()
    {
        Flac("A/Coffret/CD1/a.flac", ("TRACKNUMBER", "1/2"), ("DISCSUBTITLE", "CD 01"), ("RELEASETYPE", "Live"), ("MUSICBRAINZ_ALBUMID", "x"));
        Flac("A/Coffret/CD2/a.flac", ("TRACKNUMBER", "1/2"), ("DISCSUBTITLE", "B"));
        Flac("A/Coffret/CD3/a.flac", ("TRACKNUMBER", "1/2"));
        Flac("A/Double/CD1/a.flac", ("DISCSUBTITLE", "Jour"));
        Flac("A/Double/CD2/a.flac", ("DISCSUBTITLE", "Nuit"));
        Flac("A/Simple/a.flac", ("DISCSUBTITLE", "Bonus"));
        List<JsonObject> metas = [.. Scan().Items.Select(MetaOf)];

        Assert.Equal(("""{"2": "B"}""", """["live"]""", "[3, 6]", 3L, 1L), (StoredJson.Dump(metas[0]["disc_titles"]!), StoredJson.Dump(metas[0]["release_types"]!), StoredJson.Dump(metas[0]["progress"]!), (long)metas[0]["discs"]!, (long)metas[0]["tagged"]!));
        Assert.False(metas[0].ContainsKey("credits"));
        Assert.Equal("""{"1": "Jour", "2": "Nuit"}""", StoredJson.Dump(metas[1]["disc_titles"]!));
        Assert.False(metas[2].ContainsKey("disc_titles"));
        Assert.False(metas[2].ContainsKey("release_types"));
    }

    // --- Les artistes ---

    [Fact]
    public void ASharedAlbumBelongsToTheArtistOfItsFolder()
    {
        (string, string)[] duo = [("ALBUMARTIST", "Ann & Bob"), ("ALBUMARTISTS", "Ann"), ("ALBUMARTISTS", "Bob"), ("MUSICBRAINZ_ALBUMARTISTID", Mbid1), ("MUSICBRAINZ_ALBUMARTISTID", Mbid2)];
        Flac("Bob/Duo/1.flac", duo);
        Flac("Bob/Duo/2.flac");
        Flac("Bob/Duo/3.flac");
        Flac("Bob/Solo 1/a.flac", ("ALBUMARTIST", "Bob"), ("ALBUMARTISTS", "Bob"));
        Flac("Bob/Solo 2/a.flac", ("ALBUMARTIST", "Bob"));
        Flac("Divers/Duo/1.flac", duo);
        Flac("Zoé/Avec Max/1.flac", ("ALBUMARTIST", "Zoé & Max"), ("ALBUMARTISTS", "Zoé"), ("MUSICBRAINZ_ALBUMARTISTID", Mbid1), ("MUSICBRAINZ_ALBUMARTISTID", Mbid2));
        var metas = Scan().Items.Select(MetaOf).ToDictionary(x => (string)x["folder"]!);

        Assert.Equal((Id("Bob"), Mbid2, "Bob", "Ann & Bob"), Main("Bob/Duo"));
        Assert.Equal($$"""[{"name": "Ann", "id": "{{Id("Ann")}}", "mbid": "{{Mbid1}}"}, {"name": "Bob", "id": "{{Id("Bob")}}", "mbid": "{{Mbid2}}"}]""", StoredJson.Dump(metas["Bob/Duo"]["credits"]!));
        Assert.Equal((Id("Bob"), "", "Bob", "Bob"), Main("Bob/Solo 2"));
        Assert.Equal((Id("Ann"), Mbid1, "Divers", "Ann & Bob"), Main("Divers/Duo"));
        Assert.Equal((Id("Zoé"), "", "Zoé", "Zoé & Max"), Main("Zoé/Avec Max"));
        Assert.Equal($"""["{Mbid1}", "{Mbid2}"]""", StoredJson.Dump(metas["Bob/Duo"]["artist_mbids"]!));
        Assert.Single(metas["Bob/Solo 1"]["credits"]!.AsArray());

        (string?, string?, string?, string?) Main(string folder) => ((string?)metas[folder]["artist_id"], (string?)metas[folder]["artist_mbid"], (string?)metas[folder]["artist_dir"], (string?)metas[folder]["artist"]);
    }

    [Fact]
    public void AnArtistLivesWhereMostOfTheirAlbumsAre()
    {
        Album("1 Divers/a", "Ann");
        Album("1 Divers/b", "Bob");
        Album("2 Petit/a", "Ann");
        Album("3 Grand/a", "Ann");
        Album("3 Grand/b", "Ann");
        Album("3 Grand/c", "Cid");
        Album("4 Autant/a", "Ann");
        Album("4 Autant/b", "Ann");
        Album("5 Moitié/a", "Eve");
        Album("5 Moitié/b", "Fay");
        Album("Racine", "Dan");
        var homes = Scan().Items.Select(MetaOf).ToDictionary(x => (string)x["folder"]!, x => (string)x["artist_dir"]!);

        Assert.Equal(("3 Grand", "", "", "", ""), (homes["1 Divers/a"], homes["1 Divers/b"], homes["3 Grand/c"], homes["5 Moitié/a"], homes["Racine"]));
    }

    // --- Les albums qui manquent ---

    [Fact]
    public void FilesBesideTheAlbumsAnnounceTheMissingOnes()
    {
        Album("A/2001 - Discovery", "Daft Punk", "Discovery", "2001");
        Album("A/Sans année", "Daft Punk", "Alive");
        Put("A/2013 - Random Access Memories");
        Put("A/1997 - Homework.png");
        Put("A/1997 - Homework.gif");
        Put("A/1997 -  Homework.jpg", FileAttributes.ReadOnly);
        Put("A/1997 - Homework.jpg");
        Put("A/1997 - Homework");
        Put("A/1997 - Alpha.txt", FileAttributes.ReadOnly);
        Put("A/2007 - X.TXT");
        Put("A/2008 - Vol. 2 (live)");
        Put("A/2001 - DISCOVERY!.txt");
        Put("A/2007 - Alive.txt");
        Put("A/1999 - Discovery.txt");
        Put("A/2020 - Film.nfo");
        Put("A/notes.txt");
        File.SetLastWriteTimeUtc(At("A/1997 -  Homework.jpg"), DateTime.UnixEpoch.AddSeconds(1000));
        JsonArray wanted = Wanted("Daft Punk");

        Assert.Equal(["1997 Alpha", "1997 Homework", "1999 Discovery", "2007 X", "2008 Vol. 2 (live)", "2013 Random Access Memories"], wanted.Select(x => $"{x!["year"]} {x["title"]}"));
        Assert.Equal(("A/1997 -  Homework.jpg", "0563ab38-wanted-1-1000"), ((string?)wanted[1]!["cover"], (string?)wanted[1]!["key"]));
        Assert.Equal("", (string?)wanted[0]!["cover"]);
        Assert.EndsWith("-wanted-", (string?)wanted[0]!["key"]);
    }

    [Fact]
    public void ASharedFolderGivesItsMissingAlbumsToItsMainArtist()
    {
        Album("Genre/A/1", "Ann");
        Album("Genre/B/1", "Bob");
        Album("Genre/B/2", "Bob", "Trouvé", "2001");
        Album("Genre/B/3", "Bob", "Seul", "2002");
        Put("Genre/2000 - Commun.txt");
        Put("Genre/B/2000 - Commun.txt");
        Put("Genre/B/1999 - Avant.txt");
        Put("Genre/A/2000 - Commun.txt");
        Put("Genre/A/2005 - Autre.txt");
        Put("2000 - Racine.txt");

        Assert.Equal([("Ann", "2000 Commun,2005 Autre"), ("Bob", "1999 Avant,2000 Commun")], new[] { "Ann", "Bob" }.Select(x => (x, string.Join(',', Wanted(x).Select(y => $"{y!["year"]} {y["title"]}")))));
        Assert.Equal(2, Sheet().Count);
    }

    [Fact]
    public void AnAlbumOwnedNearbyUnderAnotherArtistIsNotMissing()
    {
        Album("Daft Punk/Un", "Daft Punk");
        Album("Daft Punk/Deux", "Daft Punk");
        Album("Daft Punk/Trax", "Thomas Bangalter", "Trax", "1995");
        Put("Daft Punk/1995 - Trax.txt");
        Assert.Empty(Sheet());

        Put("Daft Punk/1996 - Autre.txt");
        Assert.Equal("Autre", (string?)Assert.Single(Wanted("Daft Punk"))!["title"]);
    }

    [Fact]
    public void AnAlbumOwnedElsewhereByAnotherArtistIsStillMissing()
    {
        Album("Ann/Un", "Ann");
        Album("Bob/Live", "Bob", "Live", "1995");
        Put("Ann/1995 - Live.txt");

        Assert.Single(Wanted("Ann"));
    }

    /// <summary>Les dossiers d'Ann entourent celui de Zoé : ses albums se rejoignent sans se mêler aux autres.</summary>
    [Fact]
    public void MissingAlbumsFollowTheMainArtist()
    {
        Album("Ann/Un", "Ann");
        Flac("M/Un/a.flac", ("ALBUMARTIST", "Zoé & Max"), ("ALBUMARTISTS", "Zoé"));
        Album("N/Un", "Ann");
        Flac("P/Un/a.flac", ("ALBUMARTIST", "Ann & Bob"), ("ALBUMARTISTS", "Ann"));
        Put("Ann/2002 - Seule.txt");
        Put("M/2003 - Tard.txt");
        Put("N/2004 - Encore.txt");
        Put("P/2001 - À deux.txt");
        Put("P/2002 - Seule.txt");

        Assert.Equal([MusicScanner.ArtistId("Ann"), MusicScanner.ArtistId("Zoé")], Sheet().Select(x => x.Key));
        Assert.Equal(["À deux", "Seule", "Encore"], Wanted("Ann").Select(x => (string?)x!["title"]));
        Assert.Equal(["Tard"], Wanted("Zoé").Select(x => (string?)x!["title"]));
    }

    [Fact]
    public void AMissingAlbumOfAMixedFolderGoesToTheArtistWithTheMostAlbums()
    {
        Album("Divers/a", "Ann");
        Album("Divers/b", "Bob");
        Album("Divers/c", "Bob");
        Put("Divers/2000 - Commun");
        Put("Divers/2000 - Commun.jpg");

        Assert.Equal([MusicScanner.ArtistId("Bob")], Sheet().Select(x => x.Key));
        Assert.Equal("Divers/2000 - Commun.jpg", (string?)Assert.Single(Wanted("Bob"))!["cover"]);
    }

    [Fact]
    public void AWantedAlbumIsRecognisedByItsYearAndTitle()
    {
        WantedAlbum album = new("1997", "Homework", "a.jpg", "5-6");

        Assert.Equal("0563ab38-wanted-5-6", album.Key);
        Assert.True(album.SameAs(new WantedAlbum("1997", "Homework")));
        Assert.False(album.SameAs(new WantedAlbum("1998", "Homework")));
        Assert.False(album.SameAs(new WantedAlbum("1997", "Discovery")));
    }

    // --- Outils ---

    private static string Id(string artist) => MusicScanner.ArtistId(artist);

    private static AudioTags Tags(params (string Name, string Value)[] comments)
    {
        AudioTags tags = new();
        tags.Comments.AddRange(comments);

        return tags;
    }

    private static MusicTrack Track(string name, string info = "{}") => new(Path.Combine("Musique", name), name, 1, 1, Path.GetExtension(name).TrimStart('.'), null) { Info = JsonNode.Parse(info)!.AsObject() };

    private static MusicRelease Release(AlbumHints? hints, params MusicTrack[] tracks) => new(Path.Combine("Musique", "Dossier"), "Dossier", [.. tracks], hints ?? new("", "", ""), null);

    private MusicTrack Read(string rel)
    {
        MusicTrack track = new(At(rel), rel, 1, 1, "flac", null);
        MusicScanner.ReadInfo(track);
        Assert.Null(track.Error);

        return track;
    }

    private ScanResult Scan(Dictionary<string, KnownEntry>? known = null) => MusicScanner.Scan(new MediaLibrary("musique", "Musique", "music", _root), known ?? []);

    private JsonObject Sheet() => Scan().Kv["wanted:musique"]!.AsObject();

    private JsonArray Wanted(string artist) => Sheet()[MusicScanner.ArtistId(artist)]!.AsArray();

    private static JsonObject MetaOf(JsonObject row) => JsonNode.Parse((string)row["meta"]!)!.AsObject();

    private string At(string rel) => Path.Combine(_root, rel.Replace('/', Path.DirectorySeparatorChar));

    private void Put(string rel, FileAttributes attributes = FileAttributes.Normal)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(At(rel))!);
        File.WriteAllText(At(rel), "x");
        File.SetAttributes(At(rel), attributes);
    }

    private void Album(string rel, string artist, string album = "", string year = "") => Flac($"{rel}/a.flac", ("ALBUMARTIST", artist), ("ALBUM", album), ("DATE", year));

    /// <summary>Un FLAC sans son : l'en-tête annonce deux secondes, suivi des seuls commentaires.</summary>
    private void Flac(string rel, params (string Name, string Value)[] tags)
    {
        byte[] info = new byte[34];
        (info[10], info[11], info[12]) = (0x0A, 0xC4, 0x40);                 // 44 100 Hz
        (info[14], info[15], info[16], info[17]) = (0x00, 0x01, 0x58, 0x88);   // 88 200 échantillons
        byte[] body = [0, 0, 0, 0, .. BitConverter.GetBytes(tags.Length), .. tags.Select(x => Encoding.UTF8.GetBytes($"{x.Name}={x.Value}")).SelectMany(x => (byte[])[.. BitConverter.GetBytes(x.Length), .. x])];
        Directory.CreateDirectory(Path.GetDirectoryName(At(rel))!);
        File.WriteAllBytes(At(rel), [.. "fLaC"u8, 0x00, 0, 0, 34, .. info, 0x84, 0, (byte)(body.Length >> 8), (byte)body.Length, .. body]);
    }
}
