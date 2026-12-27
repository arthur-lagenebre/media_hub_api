using System.Collections.Concurrent;
using System.Net;
using System.Text.Json.Nodes;
using MediaHub.Data;
using MediaHub.Jobs;
using MediaHub.Playback;
using MediaHub.Scan;
using Microsoft.Data.Sqlite;

namespace MediaHub.Tests;

/// <summary>L'analyse des vidéos jamais sondées, une par une, sans jamais échouer pour un fichier. ffprobe est un faux : il répond le contenu de `video.mkv.json`, posé à côté de la vidéo, et échoue sans lui.</summary>
public sealed class VideoProbesTests : IDisposable
{
    private const string Answer = """{"format": {"format_name": "avi", "size": "5"}}""";
    private const string Old = """{"container": "mkv"}""";

    private readonly string _folder = Directory.CreateTempSubdirectory("media-hub-api-").FullName;
    private readonly HubConfig _config;
    private readonly Database _db;
    private readonly List<string> _log = [];
    private readonly ConcurrentDictionary<(string Id, long Size, long Mtime), bool> _unreadable = new();

    public VideoProbesTests()
    {
        _config = new HubConfig([Library("films"), Library("series")], Directory.CreateDirectory(Path.Combine(_folder, "data")).FullName, IPAddress.Loopback, 0, false) { Ffprobe = Ffprobe() };
        _db = new Database(_config.DatabasePath);
        _db.Prepare(TextWriter.Null);
    }

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        Directory.Delete(_folder, true);
    }

    // ---- ce qui est à sonder

    [Fact]
    public void OnlyVideosWithoutASummaryAreProbed()
    {
        string kept = $$"""{"vu": 1, "probe_version": {{Probe.Version}}}""";
        Video("a", Answer);
        Video("b", Answer, kept);
        Entry("c", "films", "c.mp3", "audio");

        Assert.Equal((Result(probed: 1), "a.mkv"), (Run(), Asked()));
        Assert.Equal(("1 vidéo(s) à analyser.", "1 vidéo(s) analysée(s)."), (_log[0], _log[1]));
        Assert.Equal((kept, null), (Stored("b"), Stored("c")));
        Assert.Equal(("avi", 5, Probe.Version), ((string)Summary("a")["container"]!, (long)Summary("a")["size"]!, (int)Summary("a")["probe_version"]!));
        Assert.Equal((Result(), "Aucune vidéo à analyser."), (Run(), _log[^1]));
    }

    [Theory]
    [InlineData(-1, true)]
    [InlineData(0, false)]
    [InlineData(1, false)]
    public void ASummaryOfAnOlderVersionIsProbedAgain(int newer, bool again)
    {
        Entry("a", "films", "a.mkv", probe: $$"""{"probe_version": {{Probe.Version + newer}}}""");
        Assert.Equal(again, Todo() == "a");
    }

    [Theory]
    [InlineData("{pas du json")]
    [InlineData("")]
    [InlineData("[1]")]
    [InlineData("null")]
    [InlineData("\"texte\"")]
    [InlineData("""{"probe_version": "x"}""")]
    [InlineData("""{"probe_version": null}""")]
    [InlineData("""{"probe_version": true}""")]
    [InlineData("""{"probe_version": 99.5}""")]
    [InlineData(Old)]
    public void ASummaryThatMakesNoSenseIsProbedAgain(string stored)
    {
        Entry("a", "films", "a.mkv", probe: stored);
        Assert.Equal("a", Todo());
    }

    [Fact]
    public void VideosComeByLibraryThenPath()
    {
        Entry("1", "series", "a.mkv");
        Entry("2", "films", "dossier/b.mkv");
        Entry("3", "films", "a.mkv");
        Entry("4", "retirée", "a.mkv");
        List<Unprobed> todo = VideoProbes.Unprobed(_config, _db, _unreadable);

        Assert.Equal("3,2,1", string.Join(',', todo.Select(x => x.Id)));
        Assert.Equal(new Unprobed("2", "films", "dossier/b.mkv", 5, 1, Path.Combine(_folder, "films", "dossier/b.mkv")), todo[1]);
    }

    [Fact]
    public void ALibraryNoLongerConfiguredIsLeftAlone()
    {
        Entry("a", "retirée", "a.mkv");
        Assert.Equal((Result(), "Aucune vidéo à analyser."), (Run(), _log.Single()));
    }

    /// <summary>Deux bibliothèques de même identifiant : la dernière compte.</summary>
    [Fact]
    public void TheLastLibraryOfAnIdentifierCounts()
    {
        Entry("a", "films", "a.mkv");
        HubConfig twice = _config with { Libraries = [.. _config.Libraries, new MediaLibrary("films", "Films", "movies", "ailleurs")] };

        Assert.Equal(Path.Combine("ailleurs", "a.mkv"), VideoProbes.Unprobed(twice, _db, _unreadable).Single().Path);
    }

    // ---- fichiers illisibles

    [Fact]
    public void AnUnreadableFileIsSaidAndTheNextOnesAreProbed()
    {
        Video("a", null, Old);
        Video("b", "{pas du json");
        Video("c", Answer);

        Assert.Equal((Result(probed: 1, failed: 2), "a.mkv,b.mkv,c.mkv"), (Run(), Asked()));
        Assert.Equal("  illisible : a.mkv : ffprobe a échoué : film illisible", _log[1]);
        Assert.Equal("  illisible : b.mkv : réponse de ffprobe illisible", _log[2]);
        Assert.Equal("1 vidéo(s) analysée(s), 2 illisible(s).", _log[^1]);
        Assert.Equal((Old, null), (Stored("a"), Stored("b")));
        Assert.Equal((Result(), "a.mkv,b.mkv,c.mkv"), (Run(), Asked()));
    }

    /// <summary>Une réponse étrange donne un résumé pauvre, sans arrêter l'analyse.</summary>
    [Theory]
    [InlineData("""{"format": 5, "streams": {"a": 1}, "chapters": "x"}""", "")]
    [InlineData("""{"format": {"format_name": "avi", "size": "x"}, "streams": [{"codec_type": "video", "width": "x", "tags": 4}]}""", "avi")]
    [InlineData("", "")]
    [InlineData("""{"format": {"format_name": "avi", "duration": "1e999"}}""", "avi")]
    [InlineData("""{"format": {"format_name": "avi", "duration": "nan"}}""", "avi")]
    [InlineData("""{"format": {"format_name": "a\ud800"}}""", "a\ufffd")]
    public void AStrangeAnswerDoesNotStopTheAnalysis(string answer, string container)
    {
        Video("a", answer);
        Video("b", Answer);

        Assert.Equal((Result(probed: 2), ""), (Run(), Todo()));
        Assert.Equal((container, 0), ((string)Summary("a")["container"]!, (long)Summary("a")["size"]!));
    }

    [Theory]
    [InlineData(6, 1)]
    [InlineData(5, 2)]
    public void AnUnreadableFileIsTriedAgainWhenItChanges(long size, long mtime)
    {
        Video("a", null);
        Run();
        Assert.Equal("", Todo());

        _db.Execute("UPDATE entries SET size=@1, mtime=@2", size, mtime);
        Assert.Equal("a", Todo());
    }

    /// <summary>Un volume pas encore monté ne dit rien du fichier.</summary>
    [Fact]
    public void AMissingFileIsTriedAgain()
    {
        Entry("a", "films", "a.mkv");

        Assert.Equal((Result(failed: 1), "a"), (Run(), Todo()));
        Assert.Equal("0 vidéo(s) analysée(s), 1 illisible(s).", _log[^1]);

        Video("a", Answer, add: false);
        Assert.Equal((Result(probed: 1), ""), (Run(), Todo()));
    }

    /// <summary>Un DVD copié en dossier a une ligne lui aussi : il existe, donc il n'est pas redemandé.</summary>
    [Fact]
    public void AFolderThatExistsIsNotTriedAgain()
    {
        Entry("a", "films", "a.mkv");
        Directory.CreateDirectory(Path.Combine(_folder, "films", "a.mkv"));

        Assert.Equal((Result(failed: 1), ""), (Run(), Todo()));
    }

    // ---- arrêt, ffprobe absent

    [Fact]
    public void WithoutFfprobeNothingIsProbed()
    {
        Video("a", Answer);
        Video("b", Answer);

        Assert.Equal(Result(left: 2), Run(_config with { Ffprobe = "" }));
        Assert.Equal("ffprobe est introuvable : les vidéos ne sont pas analysées (installe ffmpeg sur le serveur, voir deploy/README.md).", _log.Single());
        Assert.Empty(_unreadable);
    }

    /// <summary>La question est posée avant chaque fichier ; un fichier illisible compte comme fait.</summary>
    [Fact]
    public void ItStopsBetweenTwoFiles()
    {
        Video("a", null);

        foreach (string id in new[] { "b", "c", "d" })
            Video(id, Answer);

        int questions = 0;

        Assert.Equal((Result(probed: 1, failed: 1, left: 2, interrupted: true), "a.mkv,b.mkv"), (Run(stop: () => ++questions > 2), Asked()));
        Assert.Equal("Interrompue : 1 vidéo(s) analysée(s), il en reste 2 ; la suite après la tâche qui attend.", _log[^1]);
        Assert.Equal((Result(probed: 2), "a.mkv,b.mkv,c.mkv,d.mkv"), (Run(), Asked()));
    }

    // ---- outils

    private MediaLibrary Library(string id) => new(id, id, "movies", Directory.CreateDirectory(Path.Combine(_folder, id)).FullName);

    private void Entry(string id, string library, string rel, string kind = "video", string? probe = null) => _db.Execute("INSERT INTO entries(id, item_id, lib, rel, kind, size, mtime, probe) VALUES(@1, @1, @2, @3, @4, 5, 1, @5)", id, library, rel, kind, probe);

    /// <summary>Un film sur le disque et dans la base, et ce que ffprobe en dira ; null : illisible.</summary>
    private void Video(string id, string? answer, string? probe = null, bool add = true)
    {
        string path = Path.Combine(_folder, "films", $"{id}.mkv");
        File.WriteAllText(path, "film");

        if (answer is not null)
            File.WriteAllText($"{path}.json", answer);

        if (add)
            Entry(id, "films", $"{id}.mkv", probe: probe);
    }

    private string Run(HubConfig? config = null, Func<bool>? stop = null) => StoredJson.Dump(VideoProbes.Run(config ?? _config, _db, _log.Add, _unreadable, stop ?? (() => false)));

    private static string Result(int probed = 0, int failed = 0, int left = 0, bool interrupted = false) => $$"""{"probed": {{probed}}, "failed": {{failed}}, "left": {{left}}, "interrupted": {{(interrupted ? "true" : "false")}}}""";

    private string Todo() => string.Join(',', VideoProbes.Unprobed(_config, _db, _unreadable).Select(x => x.Id));

    private string? Stored(string id) => _db.Query("SELECT probe FROM entries WHERE id=@1", x => x.IsDBNull(0) ? null : x.GetString(0), id).Single();

    private JsonObject Summary(string id) => JsonNode.Parse(Stored(id)!)!.AsObject();

    /// <summary>Les fichiers donnés à ffprobe, dans l'ordre.</summary>
    private string Asked() => string.Join(',', File.ReadLines(Path.Combine(_folder, "demandes.txt")).Select(x => Path.GetFileName(x.Trim())));

    private string Ffprobe()
    {
        string asked = Path.Combine(_folder, "demandes.txt");

        if (OperatingSystem.IsWindows())
        {
            string tool = Path.Combine(_folder, "ffprobe.cmd");
            File.WriteAllText(tool, $"@echo off\r\necho %~8>>\"{asked}\"\r\nif exist \"%~8.json\" (type \"%~8.json\" & exit /b 0)\r\necho film illisible 1>&2\r\nexit /b 1\r\n");

            return tool;
        }

        string script = Path.Combine(_folder, "ffprobe");
        File.WriteAllText(script, $"#!/bin/sh\necho \"$8\" >> '{asked}'\n[ -e \"$8.json\" ] && exec cat \"$8.json\"\necho 'film illisible' >&2\nexit 1\n");
        File.SetUnixFileMode(script, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);

        return script;
    }
}
