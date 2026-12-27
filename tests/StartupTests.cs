using System.Net;
using MediaHub.Catalog;
using MediaHub.Data;
using MediaHub.Jobs;
using Microsoft.Data.Sqlite;

namespace MediaHub.Tests;

/// <summary>Ce que le serveur met en file en démarrant, et l'attente entre deux rescans : un fil ne peut pas dormir plus de 24 jours d'un coup, et une erreur dans ce fil arrêterait le serveur.</summary>
public sealed class StartupTests : IDisposable
{
    private const string FirstScans = "Mise à jour · Films,Mise à jour · Séries";
    private const double Often = 0.2 / 3600;
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(20);

    private readonly string _folder = Directory.CreateTempSubdirectory("media-hub-api-").FullName;
    private readonly HubConfig _config;
    private readonly Database _db;
    private readonly DerivedCache _cache;
    private JobQueue? _jobs;

    public StartupTests()
    {
        MediaLibrary Library(string id, string label, string kind) => new(id, label, kind, Directory.CreateDirectory(Path.Combine(_folder, id)).FullName);

        _config = new HubConfig([Library("films", "Films", "movies"), Library("series", "Séries", "shows")], Directory.CreateDirectory(Path.Combine(_folder, "data")).FullName, IPAddress.Loopback, 0, false);
        _db = new Database(_config.DatabasePath);
        _db.Prepare(TextWriter.Null);
        _cache = new DerivedCache(_db);
    }

    /// <summary>Le fil du rescan ne s'arrête qu'avec le programme : une tâche sans fin l'empêche de toucher à la base pendant que le dossier disparaît.</summary>
    public void Dispose()
    {
        if (_jobs is not null)
            Hold(_jobs, new ManualResetEventSlim());

        _cache.Dispose();
        SqliteConnection.ClearAllPools();
        Directory.Delete(_folder, true);
    }

    // ---- démarrage

    [Fact]
    public void LibrariesNeverScannedAreScanned()
    {
        JobQueue jobs = Begin(_config);
        Idle(jobs);

        Assert.Equal(FirstScans, Labels(jobs));
        Assert.All(jobs.Snapshot(), x => Assert.Equal("done", (string)x!["status"]!));
    }

    [Fact]
    public void ALibraryAlreadyScannedIsLeftAlone()
    {
        Scanned("films");
        Assert.Equal("Mise à jour · Séries", Labels(Begin(_config)));
    }

    [Fact]
    public void ARestartHasNothingToDo()
    {
        Scanned("films", "series");
        Assert.Empty(Begin(_config).Snapshot());
    }

    /// <summary>Sondes d'une version plus ancienne, ou analyse interrompue par un arrêt.</summary>
    [Fact]
    public void TheAnalysisLeftToDoIsResumed()
    {
        Scanned("films", "series");
        _db.Execute("INSERT INTO entries(id, item_id, lib, rel, kind) VALUES('a', 'a', 'films', 'a.mkv', 'video')");
        Assert.Equal(JobQueue.ProbeLabel, Labels(Begin(_config with { Ffprobe = Path.Combine(_folder, "absent") })));
    }

    // ---- rescan périodique

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    [InlineData(double.NaN)]
    [InlineData(1)]
    public void NothingIsRescannedAtOnce(double hours)
    {
        Scanned("films", "series");
        JobQueue jobs = Begin(_config with { AutoscanHours = hours });
        Thread.Sleep(300);

        Assert.Empty(jobs.Snapshot());
    }

    [Fact]
    public void EverythingIsRescannedAgainAndAgain()
    {
        Scanned("films", "series");
        JobQueue jobs = Begin(_config with { AutoscanHours = Often });

        Assert.True(SpinWait.SpinUntil(() => jobs.Snapshot().Count >= 3, Patience));
        Assert.All(jobs.Snapshot(), x => Assert.Equal("Mise à jour · tout", (string)x!["label"]!));
    }

    /// <summary>Un rescan ne s'ajoute pas derrière une tâche en cours : il attend le tour suivant.</summary>
    [Fact]
    public void ARescanIsSkippedWhileAnotherJobRuns()
    {
        Scanned("films", "series");
        using var gate = new ManualResetEventSlim();
        JobQueue jobs = Queue(_config);
        Hold(jobs, gate);
        Startup.Begin(_config with { AutoscanHours = Often }, _db, jobs);
        Thread.Sleep(1000);

        Assert.Equal("attente", Labels(jobs));

        gate.Set();
        Assert.True(SpinWait.SpinUntil(() => jobs.Snapshot().Count > 1, Patience));
    }

    // ---- attente

    [Theory]
    [InlineData(0.5, 1)]
    [InlineData(24, 1)]
    [InlineData(36, 2)]
    [InlineData(720, 30)]
    public void ALongWaitIsCutIntoDays(double hours, int count)
    {
        List<TimeSpan> pauses = [.. Startup.Pauses(hours)];

        Assert.Equal((count, hours), (pauses.Count, pauses.Sum(x => x.TotalHours)));
        Assert.All(pauses, x => Assert.InRange(x, TimeSpan.Zero, TimeSpan.FromDays(1)));
    }

    [Fact]
    public void AnEndlessWaitNeverEnds() => Assert.All(Startup.Pauses(double.PositiveInfinity).Take(1000), x => Assert.Equal(TimeSpan.FromDays(1), x));

    // ---- outils

    private JobQueue Queue(HubConfig config) => _jobs = new JobQueue(config, _db, new DiscordBot(config), new SagaFile(config), _cache);

    private JobQueue Begin(HubConfig config)
    {
        JobQueue jobs = Queue(config);
        Startup.Begin(config, _db, jobs);

        return jobs;
    }

    private void Scanned(params string[] libraries)
    {
        using SqliteConnection connection = _db.Open();

        foreach (string library in libraries)
            connection.SetValue($"scanned:{library}", 1);
    }

    /// <summary>Une tâche qui tourne tant que `gate` est fermé.</summary>
    private static void Hold(JobQueue jobs, ManualResetEventSlim gate)
    {
        Job job = jobs.Submit("attente", _ => { gate.Wait(); return null; });
        Assert.True(SpinWait.SpinUntil(() => job.Status == "running", Patience));
    }

    private static void Idle(JobQueue jobs) => Assert.True(SpinWait.SpinUntil(() => jobs.Snapshot().All(x => x!["ended"] is not null), Patience), "la file ne se vide pas");

    private static string Labels(JobQueue jobs) => string.Join(',', jobs.Snapshot().Reverse().Select(x => x!["label"]));
}
