using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using MediaHub.Data;
using MediaHub.Scan;
using Microsoft.Data.Sqlite;

namespace MediaHub.Tests;

/// <summary>Le scan d'une bibliothèque jusque dans la base : ce qu'il remplace, ce qu'il garde, et quand il ne touche à rien.</summary>
public sealed partial class LibraryScanTests : IDisposable
{
    private readonly string _folder = Directory.CreateTempSubdirectory("media-hub-api-").FullName;
    private readonly MediaLibrary _films;
    private readonly Database _db;
    private readonly List<string> _log = [];

    public LibraryScanTests()
    {
        _films = new MediaLibrary("films", "Films", "movies", Path.Combine(_folder, "Films"));
        _db = new Database(Path.Combine(_folder, "hub.db"));
        _db.Prepare(TextWriter.Null);
        Film("A (2010)");
    }

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        Directory.Delete(_folder, true);
    }

    [Fact]
    public void AScanFillsTheLibrary()
    {
        long before = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        JsonObject done = Scan();

        Assert.Equal(("films", 1, 1, 1, 0), ((string)done["lib"]!, (int)done["items"]!, (int)done["entries"]!, (int)done["read"]!, (int)done["reused"]!));
        Assert.Equal(["A|2010"], Titles());
        Assert.Matches(LogLine(), Assert.Single(_log));
        Assert.InRange(long.Parse(_db.One("SELECT value FROM kv WHERE key='scanned:films'", x => x.Text("value"))!), before, before + 60);

        JsonObject again = Scan();
        Assert.Equal((0, 1), ((int)again["read"]!, (int)again["reused"]!));
    }

    /// <summary>Un fichier parti s'en va, une autre bibliothèque reste ; la sonde se garde tant que le fichier n'a pas bougé.</summary>
    [Fact]
    public void AScanReplacesItsLibrary()
    {
        Film("B (2011)");
        Scan();
        _db.Execute("INSERT INTO items(id, lib, type, title, sort) VALUES('autre', 'series', 'show', 'Autre', 'autre')");
        _db.Execute("INSERT INTO entries(id, item_id, lib, rel, kind) VALUES('autre', 'autre', 'series', 'x', 'video')");
        _db.Execute("UPDATE entries SET probe='sonde de ' || rel WHERE lib='films'");
        Film("C (2012)");
        Directory.Delete(Path.Combine(_films.Path, "B (2011)"), true);
        Scan();

        Assert.Equal(["A|2010", "Autre|", "C|2012"], Titles());
        Assert.Equal(["sonde de A (2010)/A (2010).mkv", null, null], Probes());

        File.WriteAllText(Path.Combine(_films.Path, "A (2010)", "A (2010).mkv"), "plus long");
        Scan();
        Assert.Equal([null, null, null], Probes());
    }

    [Fact]
    public void AFileOfAnotherDateLosesItsProbe()
    {
        Scan();
        _db.Execute("UPDATE entries SET probe='sonde'");
        File.SetLastWriteTimeUtc(Path.Combine(_films.Path, "A (2010)", "A (2010).mkv"), new DateTime(2020, 1, 1, 0, 0, 0, DateTimeKind.Utc));
        Scan();

        Assert.Equal([null], Probes());
    }

    /// <summary>Un volume démonté laisse un dossier vide, ou pas de dossier : rien n'est retiré.</summary>
    [Fact]
    public void AnUnmountedLibraryIsLeftAsItIs()
    {
        Scan();
        _log.Clear();
        Directory.Delete(Path.Combine(_films.Path, "A (2010)"), true);
        Same("""{"lib": "films", "error": "dossier vide : volume démonté ? rien n'a été retiré", "items": 0, "entries": 0}""", Scan());

        Directory.Delete(_films.Path);
        _db.Execute("INSERT INTO kv(key, value) VALUES('labels', '{\"films\": \"Cinéma\"}')");
        Same("""{"lib": "films", "error": "dossier introuvable", "items": 0, "entries": 0}""", Scan());
        Assert.Equal(["A|2010"], Titles());
        Assert.StartsWith("[Films] dossier vide alors que la bibliothèque avait 1 élément(s) : volume démonté ? Rien n'a été retiré.", _log[0]);
        Assert.EndsWith($"] dossier introuvable : {_films.Path}", _log[1]);
    }

    [Fact]
    public void ANewLibraryMayBeEmpty()
    {
        Directory.Delete(Path.Combine(_films.Path, "A (2010)"), true);

        Assert.Equal((null, 0), (Scan()["error"], Titles().Length));
    }

    /// <summary>La progression d'un fichier disparu se garde 90 jours ; celle d'un fichier présent, toujours.</summary>
    [Fact]
    public void OldProgressOfMissingFilesIsForgotten()
    {
        Scan();
        long now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        _db.Execute("INSERT INTO progress(profile, entry_id, updated) SELECT 'p', id, 0 FROM entries");
        _db.Execute("INSERT INTO progress(profile, entry_id, updated) VALUES('p', 'vieux', @1), ('p', 'récent', @2)", now - 91 * 86400, now - 89 * 86400);
        Scan();

        Assert.Equal(["présent", "récent"], _db.Query("SELECT CASE WHEN updated=0 THEN 'présent' ELSE entry_id END AS v FROM progress ORDER BY v", x => x.Text("v")));
    }

    [Fact]
    public void AnUnknownKindIsAnError() => Assert.Equal("bibliothèque de type inconnu : jeux", Assert.Throws<InvalidOperationException>(() => LibraryScan.Run(_db, _films with { Kind = "jeux" }, _log.Add)).Message);

    /// <summary>L'aperçu dit ce que le scan écrirait, et n'écrit rien.</summary>
    [Fact]
    public void APreviewWritesNothing()
    {
        using SqliteConnection connection = _db.Open();
        JsonObject first = LibraryScan.Preview(connection, _films, false);

        Assert.Equal(("A", "A (2010)/A (2010).mkv", 1, 0), ((string)first["items"]![0]!["title"]!, (string)first["entries"]![0]!["rel"]!, (int)first["read"]!, (int)first["reused"]!));
        Assert.Empty(Titles());
        Scan();
        Assert.Equal((1, 0), ((int)LibraryScan.Preview(connection, _films, false)["reused"]!, (int)LibraryScan.Preview(connection, _films, true)["reused"]!));

        Directory.Delete(Path.Combine(_films.Path, "A (2010)"), true);
        Assert.Equal("dossier vide : volume démonté ? rien n'a été retiré", (string)LibraryScan.Preview(connection, _films, false)["error"]!);
        Assert.Null(LibraryScan.Preview(connection, _films, true)["error"]);
        Assert.Equal("dossier introuvable", (string)LibraryScan.Preview(connection, _films with { Path = Path.Combine(_folder, "absent") }, false)["error"]!);
    }

    [Fact]
    public void WhatTmdbSaidIsKept()
    {
        _db.Execute("INSERT INTO kv(key, value) VALUES('enrich:films:a', '{\"tmdb\": 5}'), ('enrich:films:b', 'abîmé'), ('enrich:series:c', '{}')");
        using SqliteConnection connection = _db.Open();
        Dictionary<string, JsonNode?> kept = LibraryScan.Enriched(connection, "films");

        Assert.Equal(["a", "b"], kept.Keys.Order());
        Assert.Equal((5, null), ((int)kept["a"]!["tmdb"]!, kept["b"]));
    }

    [Fact]
    public void AColumnReceivesThePlainValue()
    {
        Assert.Equal([null, "é", 1L, 0L, 5L, 5.0, 1.5, """{"a": [1]}"""], new[] { "null", "\"é\"", "true", "false", "5", "5.0", "1.5", """{"a": [1]}""" }.Select(x => LibraryScan.Bound(JsonNode.Parse(x))));
    }

    // ---- en ligne de commande

    [Fact]
    public void OnlyThePreviewRunsFromTheCommandLine()
    {
        var config = new HubConfig([_films, _films with { Id = "autres" }], _folder, System.Net.IPAddress.Loopback, 0, false);

        Assert.Equal((2, 1), (LibraryScan.Command(config, []), LibraryScan.Command(config with { Data = Path.Combine(_folder, "absent") }, ["--dry-run"])));
        Assert.False(Directory.Exists(Path.Combine(_folder, "absent")));
        Assert.Equal(0, LibraryScan.Command(config, ["--dry-run", "--library", "aucune"]));
        Assert.Empty(Titles());
    }

    // ---- outils

    private JsonObject Scan() => LibraryScan.Run(_db, _films, _log.Add);

    private void Film(string name)
    {
        Directory.CreateDirectory(Path.Combine(_films.Path, name));
        File.WriteAllBytes(Path.Combine(_films.Path, name, $"{name}.mkv"), [.. VideoScannerTests.Element([0x1A, 0x45, 0xDF, 0xA3], [1]), .. VideoScannerTests.Element([0x18, 0x53, 0x80, 0x67], [])]);
    }

    private string[] Titles() => [.. _db.Query("SELECT title || '|' || year AS v FROM items ORDER BY title", x => x.Text("v"))];

    private string?[] Probes() => [.. _db.Query("SELECT probe FROM entries ORDER BY rel", x => x.TextOrNull("probe"))];

    private static void Same(string expected, JsonNode? given) => Assert.Equal(StoredJson.Dump(JsonNode.Parse(expected)), StoredJson.Dump(given));

    [GeneratedRegex(@"\A\[Films\] 1 élément\(s\), 1 fichier\(s\) \(1 lu\(s\), 0 repris\) en \d+\.\d s\z")]
    private static partial Regex LogLine();
}
