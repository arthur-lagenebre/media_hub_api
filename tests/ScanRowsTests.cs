using System.Text.Json.Nodes;
using MediaHub.Data;
using MediaHub.Scan;
using Microsoft.Data.Sqlite;

namespace MediaHub.Tests;

/// <summary>Les lignes qu'un scan écrit et les dossiers qu'il lit. Les identifiants attendus sont ceux de Python : la progression et les avis s'y accrochent.</summary>
public sealed class ScanRowsTests : IDisposable
{
    private readonly string _folder = Directory.CreateTempSubdirectory("media-hub-api-").FullName;

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        Directory.Delete(_folder, true);
    }

    [Fact]
    public void AnIdentifierComesFromThePath() => Assert.Equal(["388e5113ad927d85", "e16d7b472af28770", "376d85605ee300b5"], [ScanRows.Id("films", "a"), ScanRows.Id("films", "Été/x.mkv"), ScanRows.Id("films", "a", "2")]);

    [Fact]
    public void AnItemHasEveryColumn()
    {
        Same("""{"id": "388e5113ad927d85", "lib": "films", "type": "movie", "title": "Le  Été", "sort": "le  ete", "letter": "L", "year": "2010", "summary": " tel quel ", "genres": "[\"Drame\", \"Été\"]", "grp": "Une  saga", "meta": "{\"a\": 60.0}", "added": 5, "count": 2}""", ScanRows.Item("films", "a", "movie", " Le  Été ", "2010", " tel quel ", ["Drame", "Été"], " Une  saga ", new JsonObject { ["a"] = 60.0 }, 5, 2));
        Same("""{"id": "388e5113ad927d85", "lib": "films", "type": "movie", "title": "1", "sort": "000001", "letter": "#", "year": "", "summary": "", "genres": "[]", "grp": "", "meta": "{}", "added": 0, "count": 0}""", ScanRows.Item("films", "a", "movie", "1"));
    }

    [Fact]
    public void AnEntryHasEveryColumn()
    {
        Same("""{"id": "388e5113ad927d85", "item_id": "i", "lib": "films", "rel": "a", "kind": "video", "season": 1, "disc": 2, "number": 3.5, "title": "Un  titre", "summary": "r", "duration": 60.0, "size": 7, "mtime": 8, "meta": "{\"b\": 1}", "probe": null}""", ScanRows.Entry("films", "i", "a", "video", " Un  titre", "r", 1, 2, 3.5, 60, 7, 8, new JsonObject { ["b"] = 1 }));
        Same("""{"id": "388e5113ad927d85", "item_id": "i", "lib": "films", "rel": "a", "kind": "video", "season": null, "disc": null, "number": null, "title": "", "summary": "", "duration": 0.0, "size": 0, "mtime": 0, "meta": "{}", "probe": null}""", ScanRows.Entry("films", "i", "a", "video"));
    }

    [Fact]
    public void AFileIsReadAgainWhenItMoved()
    {
        var row = new KnownEntry(5, 7, "{}", 0);

        Assert.Equal([true, false, false, false], [ScanRows.Unchanged(row, 5, 7), ScanRows.Unchanged(row, 6, 7), ScanRows.Unchanged(row, 5, 8), ScanRows.Unchanged(null, 5, 7)]);
    }

    [Fact]
    public void TheLastScanIsKnown()
    {
        var db = new Database(Path.Combine(_folder, "hub.db"));
        db.Prepare(TextWriter.Null);
        db.Execute("INSERT INTO entries(id, item_id, lib, rel, kind, size, mtime, meta, duration) VALUES('1', 'i', 'films', 'a', 'video', 5, 7, '{\"a\": 1}', 1.5), ('2', 'i', 'films', 'A', 'video', 6, 8, '{}', 0), ('3', 'i', 'series', 'b', 'video', 0, 0, '{}', 0)");
        using SqliteConnection connection = db.Open();
        Dictionary<string, KnownEntry> known = ScanRows.Known(connection, "films");

        Assert.Equal(["A", "a"], known.Keys.Order(StringComparer.Ordinal));
        Assert.Equal((new KnownEntry(5, 7, "{\"a\": 1}", 1.5), new KnownEntry(6, 8, "{}", 0)), (known["a"], known["A"]));
    }

    [Fact]
    public void StoredTextIsParsedOrEmpty()
    {
        JsonObject map = ScanRows.Parse("""{"a": {"b": 1}}""")!.AsObject();
        JsonNode copy = map.Copy("a")!;
        copy["b"] = 2;

        Assert.Equal((1, null, null), ((int)map["a"]!["b"]!, map.Copy("absent"), ScanRows.Parse("{abîmé")));
    }

    // ---- les dossiers

    /// <summary>Tout ce qu'il contient, fichiers cachés compris, par nom ; un dossier illisible est vide.</summary>
    [Fact]
    public void AFolderIsReadInTheOrderOfNames()
    {
        foreach (string name in new[] { "b.MKV", ".cache", "a.txt", "é.mkv", "c.mp3" })
            File.WriteAllText(At(name), "abc");

        Directory.CreateDirectory(At("z"));
        Directory.CreateDirectory(At("d.mkv"));
        File.SetAttributes(At("a.txt"), FileAttributes.Hidden | FileAttributes.System);

        Assert.Equal([".cache", "a.txt", "b.MKV", "c.mp3", "é.mkv"], Names(Folder.Files(_folder)));
        Assert.Equal(["d.mkv", "z"], Names(Folder.Subfolders(_folder)));
        Assert.Equal([".cache", "a.txt", "b.MKV", "c.mp3", "d.mkv", "z", "é.mkv"], Names(Folder.Entries(_folder)));
        Assert.Equal(["b.MKV", "é.mkv"], Names(Folder.FilesWithExtensions(_folder, new HashSet<string> { ".mkv" })));
        Assert.Equal((0, 0, 0), (Folder.Files(At("absent")).Count, Folder.Subfolders(At("absent")).Count, Folder.Entries(At("absent")).Count));
        Assert.Equal([true, false, false, true], [Folder.IsFile(At("a.txt")), Folder.IsFile(At("z")), Folder.IsFolder(At("a.txt")), Folder.IsFolder(At("z"))]);
    }

    [Fact]
    public void AFileHasASizeAndADate()
    {
        File.WriteAllText(At("a"), "abc");
        File.SetLastWriteTimeUtc(At("a"), DateTime.UnixEpoch.AddSeconds(5.9));

        Assert.Equal((3, 5), Folder.Stat(At("a")));
        Assert.Null(Folder.Stat(At("absent")));
        Assert.Null(Folder.Stat(_folder));
        Assert.Equal((-1, 0), (Folder.Seconds(DateTime.UnixEpoch.AddSeconds(-0.5)), Folder.Seconds(DateTime.UnixEpoch)));
    }

    [Theory]
    [InlineData("a.mkv", "a", ".mkv")]
    [InlineData("a.b.MKV", "a.b", ".MKV")]
    [InlineData(".cache", ".cache", "")]
    [InlineData("a.", "a", ".")]
    [InlineData("a", "a", "")]
    [InlineData("", "", "")]
    public void AnExtensionStartsAtTheLastDot(string name, string stem, string suffix) => Assert.Equal((stem, suffix), (Folder.Stem(name), Folder.Suffix(name)));

    [Fact]
    public void ARelativePathUsesSlashes() => Assert.Equal(("a/b.mkv", "."), (Folder.Relative(_folder, Path.Combine(_folder, "a", "b.mkv")), Folder.Relative(_folder, _folder)));

    private string At(string name) => Path.Combine(_folder, name);

    private static string[] Names(List<string> paths) => [.. paths.Select(x => Path.GetFileName(x))];

    private static void Same(string expected, JsonNode? given) => Assert.Equal(StoredJson.Dump(JsonNode.Parse(expected)), StoredJson.Dump(given));
}
