using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;
using MediaHub.Catalog;
using MediaHub.Data;
using MediaHub.Http;
using MediaHub.Playback;
using Microsoft.Data.Sqlite;

namespace MediaHub.Tests;

/// <summary>Les places de conversion, et la sonde d'un fichier gardée en base. ffprobe est ici un petit script qui compte ses appels.</summary>
public sealed class StreamsTests : IDisposable
{
    private const string Kept = """{"container": "mkv", "duration": 12.5, "probe_version": 0}""";

    private readonly string _folder = Directory.CreateTempSubdirectory("media-hub-api-").FullName;
    private readonly HubConfig _config;
    private readonly Database _db;

    public StreamsTests()
    {
        _config = new HubConfig([], _folder, IPAddress.Loopback, 0, false) { Ffprobe = Tool("""{"format": {"format_name": "avi", "duration": "60.5", "tags": {"title": "é"}}, "streams": [{"codec_type": "audio", "codec_name": "aac", "tags": {"title": "Été"}}]}""") };
        _db = new Database(_config.DatabasePath);
        _db.Prepare(TextWriter.Null);
        _db.Execute("INSERT INTO entries(id, item_id, lib, rel, kind, size, mtime) VALUES('f1', 'i', 'films', 'a.avi', 'video', 5, 1), ('f2', 'i', 'films', 'b.avi', 'video', 5, 1)");
    }

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        Directory.Delete(_folder, true);
    }

    // ---- places

    [Fact]
    public void ConversionsAreLimited()
    {
        var streams = new Streams(_config with { MaxStreams = 2 });
        Assert.Equal((0, 2), (streams.Active, streams.Max));

        IDisposable first = streams.TryEnter()!, second = streams.TryEnter()!;
        Assert.Equal(2, streams.Active);
        Assert.Null(streams.TryEnter());
        Assert.Equal(2, streams.Active);

        first.Dispose();
        Assert.Equal(1, streams.Active);
        Assert.NotNull(streams.TryEnter());
        Assert.Null(streams.TryEnter());
        second.Dispose();
    }

    /// <summary>Rendre deux fois une place n'en crée pas une de plus.</summary>
    [Fact]
    public void APlaceIsGivenBackOnce()
    {
        var streams = new Streams(_config with { MaxStreams = 2 });
        IDisposable first = streams.TryEnter()!;
        _ = streams.TryEnter();
        first.Dispose();
        first.Dispose();

        Assert.Equal(1, streams.Active);
        Assert.NotNull(streams.TryEnter());
        Assert.Null(streams.TryEnter());
    }

    [Fact]
    public void SeveralThreadsNeverPassTheLimit()
    {
        var streams = new Streams(_config with { MaxStreams = 3 });
        int inside = 0, most = 0, entered = 0;

        Parallel.For(0, 20_000, _ =>
        {
            using IDisposable? slot = streams.TryEnter();

            if (slot is null)
                return;

            Interlocked.Increment(ref entered);
            int now = Interlocked.Increment(ref inside);

            for (int seen = most; now > seen; seen = most)
                Interlocked.CompareExchange(ref most, now, seen);

            Interlocked.Decrement(ref inside);
        });

        Assert.InRange(most, 1, 3);
        Assert.True(entered >= 3);
        Assert.Equal(0, streams.Active);
        Assert.Equal(3, Enumerable.Range(0, 5).Count(_ => streams.TryEnter() is not null));
    }

    // ---- sonde

    /// <summary>Un résumé d'une ancienne version sert tel quel : la lecture n'attend pas ffprobe.</summary>
    [Fact]
    public async Task AKeptSummaryIsNotProbedAgain()
    {
        ProbeSummary found = await OfAsync(Entry("f1", Kept));

        Assert.Equal(("mkv", 12.5, 0), (found.Container, found.Duration, Calls));
        Assert.Null(Stored("f1"));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("{}")]
    [InlineData("null")]
    [InlineData("{abîmé")]
    public async Task AFileWithoutASummaryIsProbedAndKept(string? text)
    {
        ProbeSummary found = await OfAsync(Entry("f1", text));

        Assert.Equal(("avi", 60.5, "Été", 1), (found.Container, found.Duration, found.Audio.Single().Title, Calls));
        Assert.Contains("\\u00c9t\\u00e9", Stored("f1"));
        Assert.Null(Stored("f2"));

        ProbeSummary again = await OfAsync(Entry("f1", Stored("f1")));
        Assert.Equal(("avi", 60.5, "Été", 1), (again.Container, again.Duration, again.Audio.Single().Title, Calls));
    }

    /// <summary>ffprobe nomme « matroska,webm » un .mkv comme un .webm : l'extension les sépare, si les codecs sont ceux du WebM.</summary>
    [Theory]
    [InlineData("a.webm", "mkv", "vp9", "opus", "webm")]
    [InlineData("A.WEBM", "mkv", "vp8", "vorbis", "webm")]
    [InlineData("a.webm", "mkv", "av1", null, "webm")]
    [InlineData("a.webm", "mkv", "h264", "opus", "mkv")]
    [InlineData("a.webm", "mkv", "vp9", "aac", "mkv")]
    [InlineData("a.webm", "mkv", null, "opus", "mkv")]
    [InlineData("a.webm", "mp4", "vp9", "opus", "mp4")]
    [InlineData("a.mkv", "mkv", "vp9", "opus", "mkv")]
    public async Task AWebmIsKnownByItsExtensionAndItsCodecs(string path, string container, string? video, string? audio, string expected)
    {
        string kept = $$"""{"container": "{{container}}", "video": {{(video is null ? "null" : $$"""{"codec": "{{video}}"}""")}}, "audio": [{{(audio is null ? "" : $$"""{"codec": "opus"}, {"codec": "{{audio}}"}""")}}]}""";

        Assert.Equal(expected, (await new ProbeCache(_config, _db).OfAsync(Entry("f1", kept), path, TestContext.Current.CancellationToken)).Container);
    }

    /// <summary>Le résumé gardé en base reste celui du hub Python : seule la lecture change.</summary>
    [Fact]
    public async Task AProbedWebmIsKeptAsFfprobeNamesIt()
    {
        string tool = Tool("""{"format": {"format_name": "matroska,webm"}, "streams": [{"codec_type": "video", "codec_name": "vp9"}]}""");
        ProbeSummary found = await new ProbeCache(_config with { Ffprobe = tool }, _db).OfAsync(Entry("f1", null), "a.webm", TestContext.Current.CancellationToken);

        Assert.Equal(("webm", "mkv"), (found.Container, (string)JsonNode.Parse(Stored("f1")!)!["container"]!));
    }

    [Fact]
    public async Task AFailedProbeKeepsNothing()
    {
        HttpError missing = await Assert.ThrowsAsync<HttpError>(() => OfAsync(Entry("f1", null), _config with { Ffprobe = "" }));
        HttpError failed = await Assert.ThrowsAsync<HttpError>(() => OfAsync(Entry("f1", null), _config with { Ffprobe = Tool(null) }));

        Assert.Equal((500, "ffprobe est introuvable : installe ffmpeg sur le serveur (voir deploy/README.md)."), (missing.Status, missing.Message));
        Assert.Equal((500, "ffprobe a échoué"), (failed.Status, failed.Message));
        Assert.Null(Stored("f1"));
    }

    [Fact]
    public async Task AnUnreadableAnswerKeepsNothing()
    {
        await Assert.ThrowsAnyAsync<JsonException>(() => OfAsync(Entry("f1", null), _config with { Ffprobe = Tool("{") }));

        Assert.Null(Stored("f1"));
    }

    [Fact]
    public async Task AnAbandonedProbeKeepsNothing()
    {
        using var cancel = new CancellationTokenSource();
        await cancel.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => new ProbeCache(_config, _db).OfAsync(Entry("f1", null), "a.avi", cancel.Token));

        Assert.Null(Stored("f1"));
    }

    /// <summary>Un fichier lu avant sa sonde retrouve en base ce qu'elle a donné.</summary>
    [Theory]
    [InlineData(null)]
    [InlineData("")]
    public async Task TheTextComesFromTheBaseWhenTheFileHasNone(string? text)
    {
        var probes = new ProbeCache(_config, _db);
        EntryRow entry = Entry("f1", text);
        Assert.Null(probes.TextOf(Entry("inconnu", text)));

        await OfAsync(entry);
        Assert.Equal("avi", (string)JsonNode.Parse(probes.TextOf(entry)!)!["container"]!);
        Assert.Equal(Kept, probes.TextOf(Entry("f1", Kept)));
    }

    // ---- outils

    private int Calls => File.Exists(Path.Combine(_folder, "appels")) ? File.ReadAllLines(Path.Combine(_folder, "appels")).Length : 0;

    private Task<ProbeSummary> OfAsync(EntryRow entry, HubConfig? config = null) => new ProbeCache(config ?? _config, _db).OfAsync(entry, "a.avi", TestContext.Current.CancellationToken);

    private string? Stored(string id) => _db.One("SELECT probe FROM entries WHERE id=@1", x => x.Text("probe"), id) is { Length: > 0 } text ? text : null;

    private static EntryRow Entry(string id, string? probe) => new(id, "i", "films", "a.avi", "video", null, null, null, "", "", 0, 0, default, probe, 0);

    /// <summary>Un ffprobe qui note son appel et répond ce texte, ou échoue sans rien dire.</summary>
    private string Tool(string? answer)
    {
        string name = Path.Combine(_folder, Path.GetRandomFileName());
        File.WriteAllText($"{name}.json", answer);

        if (OperatingSystem.IsWindows())
        {
            File.WriteAllText($"{name}.cmd", answer is null ? "@exit /b 1\r\n" : $"@echo appel>>\"{_folder}\\appels\"\r\n@type \"{name}.json\"\r\n");

            return $"{name}.cmd";
        }

        File.WriteAllText(name, answer is null ? "#!/bin/sh\nexit 1\n" : $"#!/bin/sh\necho appel >> '{_folder}/appels'\ncat '{name}.json'\n");
        File.SetUnixFileMode(name, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);

        return name;
    }
}
