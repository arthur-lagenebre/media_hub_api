using System.Collections.Concurrent;
using System.Net;
using System.Text.Json.Nodes;
using MediaHub.Catalog;
using MediaHub.Data;
using MediaHub.Enrich;
using MediaHub.Jobs;
using MediaHub.Scan;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging;

namespace MediaHub.Tests;

/// <summary>La file des tâches de fond : une à la fois, jamais deux fois la même demande, l'analyse des vidéos qui cède la place. Aucun appel ne sort de la machine : TMDB et MusicBrainz sont un faux service local.</summary>
public sealed class JobQueueTests : IDisposable
{
    private const string TmdbKey = "cle-secrete";
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(20);

    private readonly string _folder = Directory.CreateTempSubdirectory("media-hub-api-").FullName;
    private readonly MediaLibrary _films;
    private readonly MediaLibrary _shows;
    private readonly MediaLibrary _music;
    private readonly HubConfig _config;
    private readonly Database _db;
    private readonly ManualResetEventSlim _gate = new();
    private readonly ConcurrentQueue<string> _asked = new();
    private DerivedCache? _cache;
    private JobQueue? _jobs;

    public JobQueueTests()
    {
        _films = new MediaLibrary("films", "Films", "movies", Folder("Films"));
        _shows = new MediaLibrary("series", "Séries", "shows", Folder("Séries"));
        _music = new MediaLibrary("musique", "Musique", "music", Folder("Musique"));
        _config = new HubConfig([_films, _shows, _music], Folder("data"), IPAddress.Loopback, 0, false);
        _db = new Database(_config.DatabasePath);
        _db.Prepare(TextWriter.Null);
    }

    /// <summary>La file se vide avant que son dossier disparaisse : son fil, lui, ne s'arrête qu'avec le programme.</summary>
    public void Dispose()
    {
        _gate.Set();

        if (_jobs is not null)
            SpinWait.SpinUntil(() => !_jobs.Busy(), Patience);

        _cache?.Dispose();
        SqliteConnection.ClearAllPools();
        Directory.Delete(_folder, true);
    }

    // ---- une tâche

    [Fact]
    public void AWaitingJobHasNoTimesNoResultAndNoLog()
    {
        long before = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var job = new Job(3, "Étiquette", "clé", _ => null);
        job.Line("une ligne");
        JsonObject shown = job.Public();

        Assert.InRange((long)shown["queued"]!, before, before + 5);
        shown.Remove("queued");
        Assert.Equal("""{"id": 3, "label": "Étiquette", "status": "waiting", "started": null, "ended": null, "result": null}""", StoredJson.Dump(shown));
    }

    [Fact]
    public void TheTimesAreWholeSeconds()
    {
        var job = new Job(1, "x", "x", _ => null) { Started = 10.9, Ended = 12.2 };

        Assert.Equal("10 12", $"{job.Public()["started"]} {job.Public()["ended"]}");
    }

    [Fact]
    public void TheLogKeepsItsLastLines()
    {
        var job = new Job(1, "x", "x", _ => null);

        for (int i = 0; i < Job.LogLines; i++)
            job.Line($"{i}");

        Assert.Equal((400, "0"), (Log(job).Length, Log(job)[0]));

        for (int i = 0; i < 5; i++)
            job.Line($"fin {i}");

        Assert.Equal((400, "5", "fin 4"), (Log(job).Length, Log(job)[0], Log(job)[^1]));
    }

    /// <summary>Le bilan montré est une copie : il se montre deux fois, et le changer ne change pas la tâche.</summary>
    [Fact]
    public void TheResultIsShownAsACopy()
    {
        var job = new Job(1, "x", "x", _ => null) { Result = new JsonObject { ["found"] = 1 } };
        job.Public()["result"]!["found"] = 9;

        Assert.Equal("""{"found": 1}""", StoredJson.Dump(job.Public()["result"]));
    }

    // ---- la file

    [Fact]
    public void JobsRunOneAtATimeInTheirOrder()
    {
        JobQueue jobs = Queue();
        List<string> order = [];
        Job first = Hold(jobs);
        Job second = jobs.Submit("b", _ => { order.Add("b"); return 2; });
        Job third = jobs.Submit("c", _ => { order.Add("c"); return null; });

        Assert.Equal((1L, 2L, 3L), (first.Id, second.Id, third.Id));
        Assert.Equal(("running", "waiting", "waiting"), (first.Status, second.Status, third.Status));
        Assert.True(first.Started > 0);
        Assert.Null(second.Started);

        Release(jobs);

        Assert.Equal("b,c", string.Join(',', order));
        Assert.Equal(("done", "done", "2"), (first.Status, second.Status, $"{second.Result}"));
        Assert.True(second.Queued <= second.Started && first.Ended <= second.Started && second.Started <= second.Ended);
    }

    [Fact]
    public void AFailedJobSaysWhyAndDoesNotStopTheNext()
    {
        JobQueue jobs = Queue(_config with { TmdbKey = TmdbKey });
        Job bad = jobs.Submit("mauvaise", log => { log("avant"); throw new InvalidOperationException($"refus de http://service/?api_key={TmdbKey}&x=1"); });
        Job good = jobs.Submit("bonne", _ => "ok");
        Idle(jobs);

        Assert.Equal(("failed", null, "avant|ERREUR : refus de http://service/?api_key=…&x=1"), (bad.Status, bad.Result, string.Join('|', Log(bad))));
        Assert.True(bad.Ended > 0);
        Assert.Equal(("done", "ok"), (good.Status, $"{good.Result}"));
    }

    [Fact]
    public void TheSameRequestIsJoinedWhileItWaitsOrRuns()
    {
        JobQueue jobs = Queue();
        Job running = Hold(jobs, "a");
        Job waiting = jobs.Submit("b", _ => null);

        Assert.Same(running, jobs.Submit("a", _ => null));
        Assert.Same(waiting, jobs.Submit("b", _ => null));

        Release(jobs);
        Job again = jobs.Submit("a", _ => null);

        Assert.Equal((3L, 3), (again.Id, jobs.Snapshot().Count));
    }

    [Fact]
    public void AFailedRequestCanBeMadeAgain()
    {
        JobQueue jobs = Queue();
        Job bad = jobs.Submit("a", _ => throw new InvalidOperationException("oups"));
        Idle(jobs);

        Assert.NotSame(bad, jobs.Submit("a", _ => null));
    }

    /// <summary>L'intitulé n'est que ce qu'on affiche : c'est la clé qui reconnaît une demande.</summary>
    [Fact]
    public void TheKeyDecidesNotTheLabel()
    {
        JobQueue jobs = Queue();
        Hold(jobs);
        Job kept = jobs.Submit("Ancien nom", _ => null, "clé");

        Assert.Same(kept, jobs.Submit("Nouveau nom", _ => null, "clé"));
        Assert.NotSame(kept, jobs.Submit("Ancien nom", _ => null, "autre clé"));
        Assert.NotSame(kept, jobs.Submit("Ancien nom", _ => null));
    }

    [Fact]
    public void AJobThatPutsItselfBackDoesNotJoinItself()
    {
        JobQueue jobs = Queue();
        Job running = Hold(jobs, "a");

        Assert.NotSame(running, jobs.Submit("a", _ => null, again: true));
    }

    [Fact]
    public void OnlyTheGivenStatesAreJoined()
    {
        JobQueue jobs = Queue();
        Job running = Hold(jobs, "a");
        Job waiting = jobs.Submit("a", _ => null, null, false, "waiting");

        Assert.NotSame(running, waiting);
        Assert.Same(waiting, jobs.Submit("a", _ => null, null, false, "waiting"));
    }

    [Fact]
    public void TheSnapshotListsTheNewestFirst()
    {
        JobQueue jobs = Queue();
        jobs.Submit("a", log => { log("x"); return null; });
        jobs.Submit("b", _ => null);
        Idle(jobs);

        Assert.Equal("b,a", string.Join(',', jobs.Snapshot().Select(x => x!["label"])));
        Assert.All(jobs.Snapshot(), x => Assert.False(x!.AsObject().ContainsKey("log")));
        Assert.Equal("""[[], ["x"]]""", StoredJson.Dump(new JsonArray([.. jobs.Snapshot(true).Select(x => x!["log"]!.DeepClone())])));
    }

    [Fact]
    public void TheLastThirtyJobsAreRemembered()
    {
        JobQueue jobs = Queue();

        for (int i = 1; i <= 30; i++)
            jobs.Submit($"t{i}", _ => null);

        Assert.Equal((30, "t1"), (jobs.Snapshot().Count, $"{jobs.Snapshot()[^1]!["label"]}"));

        Idle(jobs);
        jobs.Submit("t31", _ => null);
        Idle(jobs);

        Assert.Equal((30, "t31", "t2"), (jobs.Snapshot().Count, $"{jobs.Snapshot()[0]!["label"]}", $"{jobs.Snapshot()[^1]!["label"]}"));
    }

    /// <summary>Une tâche oubliée avant d'avoir fini disparaîtrait de la liste et pourrait être lancée en double.</summary>
    [Fact]
    public void AnUnfinishedJobIsNeverForgotten()
    {
        JobQueue jobs = Queue();
        Job running = Hold(jobs, "longue");
        Job waiting = jobs.Submit("t1", _ => null);

        for (int i = 2; i <= 40; i++)
            jobs.Submit($"t{i}", _ => null);

        Assert.Equal(41, jobs.Snapshot().Count);
        Assert.Same(running, jobs.Submit("longue", _ => null));
        Assert.Same(waiting, jobs.Submit("t1", _ => null));

        Release(jobs);
        jobs.Submit("fin", _ => null);

        Assert.Equal((30, "fin", "t12"), (jobs.Snapshot().Count, $"{jobs.Snapshot()[0]!["label"]}", $"{jobs.Snapshot()[^1]!["label"]}"));
    }

    [Fact]
    public void TheQueueIsBusyWhileSomethingRunsOrWaits()
    {
        JobQueue jobs = Queue();
        Assert.Equal((false, false), (jobs.Busy(), jobs.Blocking()));

        Hold(jobs);
        Assert.Equal((true, true), (jobs.Busy(), jobs.Blocking()));

        Release(jobs);
        Assert.Equal((false, false), (jobs.Busy(), jobs.Blocking()));
    }

    // ---- intitulés et demandes

    [Fact]
    public void EveryTaskHasItsLabel()
    {
        JobQueue jobs = Queue();
        Hold(jobs);
        Rename(_films, "Cinéma");
        Job[] asked = [jobs.Scan(_films), jobs.ScanAll(), jobs.Probe(), jobs.Enrich(_shows, false), jobs.EnrichSagas(_films, false), jobs.EnrichArtists(_music, false), jobs.EnrichPerson("Une Personne", 42, false), jobs.EnrichPeople([_films], "bibliothèques de films", false), jobs.RequestPosters(), jobs.Cleanup(false), jobs.Cleanup(true)];

        Assert.Equal("Mise à jour · Cinéma|Mise à jour · tout|Analyse des vidéos|Enrichissement TMDB · Séries|Sagas TMDB · Cinéma|Fiches artistes · Musique|Films de Une Personne|Films manquants · bibliothèques de films|Affiches des demandes|Fichiers parasites · Compter|Fichiers parasites · Nettoyage", string.Join('|', asked.Select(x => x.Label)));
        Assert.Equal(asked.Length, asked.Distinct().Count());
        Assert.Equal(asked, [jobs.Scan(_films), jobs.ScanAll(), jobs.Probe(), jobs.Enrich(_shows, true), jobs.EnrichSagas(_films, true), jobs.EnrichArtists(_music, true), jobs.EnrichPerson("Une Personne", 42, true), jobs.EnrichPeople([_films], "autre nom", true), jobs.RequestPosters(), jobs.Cleanup(false), jobs.Cleanup(true)]);
    }

    /// <summary>Une bibliothèque renommée « tout » ne se confond pas avec le scan de tout, et un renommage ne fait pas une autre demande.</summary>
    [Fact]
    public void ALibraryIsRecognizedByItsIdentifier()
    {
        JobQueue jobs = Queue();
        Hold(jobs);
        Job all = jobs.ScanAll();
        Job films = jobs.Scan(_films);
        Rename(_films, "tout");

        Assert.Equal(all.Label, jobs.Submit(all.Label, _ => null).Label);
        Assert.Same(films, jobs.Scan(_films));
        Assert.NotSame(films, jobs.Scan(_shows));
        Assert.NotSame(jobs.Enrich(_films, false), jobs.Enrich(_shows, false));
        Assert.NotSame(jobs.EnrichSagas(_films, false), jobs.EnrichSagas(_shows, false));
        Assert.NotSame(jobs.EnrichArtists(_films, false), jobs.EnrichArtists(_music, false));
        Assert.NotSame(jobs.EnrichPeople([_films], "x", false), jobs.EnrichPeople([_films, _shows], "x", false));
    }

    /// <summary>Celle qui tourne a peut-être déjà lu les demandes : une nouvelle demande attend la suivante.</summary>
    [Fact]
    public void ARunningPosterPassIsNotJoined()
    {
        JobQueue jobs = Queue();
        Job running = Hold(jobs, key: JobQueue.KeyOf("request-posters"));
        Job next = jobs.RequestPosters();

        Assert.NotSame(running, next);
        Assert.Same(next, jobs.RequestPosters());

        Release(jobs);
        Assert.Equal(("done", """{"saved": 0, "failed": 0, "without": 0}"""), (next.Status, StoredJson.Dump(next.Result)));
    }

    // ---- scans, nettoyage

    [Fact]
    public void AScanReadsItsLibraryAndNothingElse()
    {
        Video("Films", "Heat (1995)", "Heat (1995).mkv");
        Video("Séries", "Lost", "Season 01", "Lost - S01E01.mkv");
        JobQueue jobs = Queue();
        Job scan = jobs.Scan(_films);
        Idle(jobs);

        Assert.Equal(("done", "films", "1"), (scan.Status, $"{scan.Result!["lib"]}", $"{scan.Result["entries"]}"));
        Assert.StartsWith("[Films] 1 élément(s), 1 fichier(s)", Log(scan)[0]);
        Assert.Equal("films", Assert.Single(_db.Query("SELECT lib FROM entries", x => x.Text("lib"))));
        Assert.Single(jobs.Snapshot());
    }

    [Fact]
    public void AScanOfEverythingReportsEachLibrary()
    {
        Video("Séries", "Lost", "Season 01", "Lost - S01E01.mkv");
        JobQueue jobs = Queue();
        Job scan = jobs.ScanAll();
        Idle(jobs);

        Assert.Equal("films 0,series 1,musique 0", string.Join(',', scan.Result!.AsArray().Select(x => $"{x!["lib"]} {x["entries"]}")));
    }

    /// <summary>Le bot ne répond pas : c'est dit au journal du scan, qui réussit. Sans musique, il n'est pas appelé.</summary>
    [Fact]
    public void TheDiscordBotIsToldAboutMusicOnly()
    {
        JobQueue jobs = Queue(_config with { DiscordUrl = "pas une adresse", DiscordToken = "jeton" });
        Job films = jobs.Scan(_films);
        Job music = jobs.Scan(_music);
        Job all = jobs.ScanAll();
        Idle(jobs);

        Assert.DoesNotContain(Log(films), x => x.StartsWith("Bot Discord"));
        Assert.All([music, all], x => Assert.Equal(("done", "Bot Discord : bibliothèque pas relue (le bot Discord ne répond pas)."), (x.Status, Log(x)[^1])));
    }

    [Fact]
    public void TheCleanupErasesOnlyWhenTold()
    {
        string junk = Path.Combine(_films.Path, "Thumbs.db");
        File.WriteAllText(junk, "x");
        JobQueue jobs = Queue();
        Job counted = jobs.Cleanup(false);
        Idle(jobs);

        Assert.True(File.Exists(junk));
        Assert.Equal("""{"found": 1, "removed": 0, "sample": ["Films/Thumbs.db"]}""", StoredJson.Dump(counted.Result));

        Job cleaned = jobs.Cleanup(true);
        Idle(jobs);

        Assert.False(File.Exists(junk));
        Assert.Equal("1", $"{cleaned.Result!["removed"]}");
    }

    // ---- analyse des vidéos

    [Fact]
    public void AScanIsFollowedByTheAnalysisOfItsVideos()
    {
        Video("Films", "Heat (1995)", "Heat (1995).mkv");
        JobQueue jobs = Queue(_config with { Ffprobe = Ffprobe() });
        jobs.Scan(_films);
        Idle(jobs);

        Assert.Equal("Mise à jour · Films,Analyse des vidéos", Labels(jobs));
        Assert.Equal("""{"probed": 1, "failed": 0, "left": 0, "interrupted": false}""", LastResult(jobs));

        jobs.ScanAll();
        Idle(jobs);
        jobs.ProbePending();

        Assert.Equal("Mise à jour · Films,Analyse des vidéos,Mise à jour · tout", Labels(jobs));
    }

    [Fact]
    public void WithoutFfprobeNothingIsAnalysed()
    {
        Entries("a");
        JobQueue jobs = Queue();
        jobs.ProbePending();
        Assert.Empty(jobs.Snapshot());

        Job asked = jobs.Probe();
        Idle(jobs);

        Assert.Equal(("done", """{"probed": 0, "failed": 0, "left": 1, "interrupted": false}"""), (asked.Status, StoredJson.Dump(asked.Result)));
    }

    /// <summary>Deux scans de suite, ou un scan au démarrage : une seule analyse attend.</summary>
    [Fact]
    public void TheAnalysisWaitsOnlyOnce()
    {
        Entries("a");
        JobQueue jobs = Queue(_config with { Ffprobe = Ffprobe() });
        Hold(jobs, "avant");
        jobs.ProbePending();
        jobs.ProbePending();

        Assert.Equal("avant,Analyse des vidéos", Labels(jobs));
    }

    /// <summary>Un fichier que ffprobe n'a pas su lire n'est redemandé que s'il change.</summary>
    [Fact]
    public void AnUnreadableVideoIsNotAnalysedAgain()
    {
        Entries("a");
        JobQueue jobs = Queue(_config with { Ffprobe = Ffprobe(readable: false) });
        jobs.ProbePending();
        Idle(jobs);
        Assert.Equal("""{"probed": 0, "failed": 1, "left": 0, "interrupted": false}""", LastResult(jobs));

        jobs.ProbePending();
        Assert.Single(jobs.Snapshot());

        _db.Execute("UPDATE entries SET size=size+1");
        jobs.ProbePending();
        Assert.Equal(2, jobs.Snapshot().Count);
    }

    [Fact]
    public void TheAnalysisLetsAWaitingJobPassThenResumes()
    {
        Entries("a", "b");
        JobQueue jobs = Queue(_config with { Ffprobe = Ffprobe() });
        Hold(jobs, "avant");
        Job probe = jobs.Probe();
        jobs.Submit("autre", _ => null);
        Release(jobs);

        Assert.Equal("avant,Analyse des vidéos,autre,Analyse des vidéos", Labels(jobs));
        Assert.Equal("""{"probed": 0, "failed": 0, "left": 2, "interrupted": true}""", StoredJson.Dump(probe.Result));
        Assert.Equal("""{"probed": 2, "failed": 0, "left": 0, "interrupted": false}""", LastResult(jobs));
    }

    /// <summary>L'analyse seule n'empêche ni le rescan ni de relancer le serveur ; une tâche derrière elle, si.</summary>
    [Fact]
    public void TheAnalysisAloneBlocksNothing()
    {
        Entries("a");
        string go = Path.Combine(_folder, "partez");
        JobQueue jobs = Queue(_config with { Ffprobe = Ffprobe(waitFor: go) });
        Job probe = jobs.Probe();

        try
        {
            Assert.True(SpinWait.SpinUntil(() => probe.Status == "running", Patience));
            Assert.Equal((true, false), (jobs.Busy(), jobs.Blocking()));
            Assert.Same(probe, jobs.Probe());

            jobs.Submit("autre", _ => null);
            Assert.True(jobs.Blocking());
        }
        finally
        {
            File.WriteAllText(go, string.Empty);
        }

        Idle(jobs);
        Assert.Equal((false, "done"), (jobs.Blocking(), probe.Status));
    }

    // ---- enrichissements

    [Fact]
    public void WithoutAKeyTheEnrichmentsFail()
    {
        JobQueue jobs = Queue();
        Job[] asked = [jobs.Enrich(_shows, false), jobs.EnrichSagas(_films, false), jobs.EnrichPerson("Une Personne", 42, false), jobs.EnrichPeople([_films], "x", false)];
        Idle(jobs);

        Assert.All(asked, x => Assert.Equal(("failed", "ERREUR : Pas de clé TMDB : renseigne TMDB_KEY (variable d'environnement, ou .env dans media_library)."), (x.Status, Log(x)[^1])));
    }

    /// <summary>La fiche qui échoue et sa note qui échoue comptent toutes deux ; la note que la fiche vient de donner n'est pas redemandée, même forcée.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task TheShowsAreFollowedByTheirRatings(bool force)
    {
        await using WebApplication web = await WebAsync();
        JobQueue jobs = Queue(Online(web));
        Item(_shows, "show", "bonne", """{"folder": "Bonne", "tmdb_pinned": 5}""");
        Item(_shows, "show", "perdue", """{"folder": "Perdue", "tmdb_pinned": 404, "tmdb": 404}""");
        Item(_shows, "show", "ratée", """{"folder": "Ratée", "tmdb_pinned": 404}""");
        Job job = jobs.Enrich(_shows, force);
        Idle(jobs);

        Assert.Equal(("done", """{"enriched": 1, "failed": 3, "rated": 0}"""), (job.Status, StoredJson.Dump(job.Result)));
        Assert.Single(_asked, x => x == "/api.themoviedb.org/3/tv/5");
    }

    [Theory]
    [InlineData(false, 0, 1)]
    [InlineData(true, 1, 1)]
    public async Task TheSagasAreFollowedByTheRatingsOfTheFilms(bool force, int rated, int failed)
    {
        await using WebApplication web = await WebAsync();
        JobQueue jobs = Queue(Online(web));
        Item(_films, "movie", "notée", $$$"""{"tmdb": 5, "tmdb_rating": {"tmdb": 5, "vote": 7.0, "votes": 30, "at": {{{Shows.Now() - 60}}}}}""");
        Item(_films, "movie", "perdue", """{"tmdb": 404}""");
        Job job = jobs.EnrichSagas(_films, force);
        Idle(jobs);

        Assert.Equal(("done", rated, failed), (job.Status, (int)job.Result!["rated"]!, (int)job.Result["failed"]!));
        Assert.Equal(rated, _asked.Count(x => x == "/api.themoviedb.org/3/movie/5"));
    }

    /// <summary>Une fiche fraîche n'est redemandée que si l'administrateur le force.</summary>
    [Theory]
    [InlineData(false, "")]
    [InlineData(true, "/api.themoviedb.org/3/person/42|/api.themoviedb.org/3/person/43|/musicbrainz.org/ws/2/artist/11111111-1111-1111-1111-111111111111")]
    public async Task WhatIsFreshIsAskedAgainOnlyWhenForced(bool force, string asked)
    {
        await using WebApplication web = await WebAsync();
        JobQueue jobs = Queue(Online(web));
        Item(_films, "movie", "film", """{"directors": ["Une Autre"], "person_ids": {"Une Autre": 43}}""");
        Item(_music, "album", "album", """{"artist_mbid": "11111111-1111-1111-1111-111111111111"}""");

        using (SqliteConnection connection = _db.Open())
        {
            foreach (int person in new[] { 42, 43 })
                connection.SetValue($"personinfo:{person}", new JsonObject { ["at"] = Shows.Now(), ["info"] = new JsonObject(), ["films"] = new JsonArray() });

            connection.SetValue("artist:11111111-1111-1111-1111-111111111111", new JsonObject { ["fetched"] = $"{DateTime.Now:yyyy-MM-dd}", ["info"] = new JsonObject { ["sheet"] = Artists.SheetVersion } });
        }

        jobs.EnrichPerson("Une Personne", 42, force);
        Job people = jobs.EnrichPeople([_films], "x", force);
        jobs.EnrichArtists(_music, force);
        Idle(jobs);

        Assert.Equal(asked, string.Join('|', _asked));
        Assert.Equal("  1 personne(s) à parcourir", Log(people)[0]);
        Assert.All(jobs.Snapshot(), x => Assert.Equal(("done", force ? 1 : 0), ((string)x!["status"]!, (int)x["result"]!["failed"]!)));
    }

    // ---- outils

    private string Folder(params string[] parts) => Directory.CreateDirectory(Path.Combine([_folder, .. parts])).FullName;

    private JobQueue Queue(HubConfig? config = null)
    {
        config ??= _config;
        _cache = new DerivedCache(_db);

        return _jobs = new JobQueue(config, _db, new DiscordBot(config), new SagaFile(config), _cache);
    }

    /// <summary>Une tâche qui tourne jusqu'à `Release`.</summary>
    private Job Hold(JobQueue jobs, string label = "attente", string? key = null)
    {
        Job job = jobs.Submit(label, _ => { _gate.Wait(Patience); return null; }, key);
        Assert.True(SpinWait.SpinUntil(() => job.Status == "running", Patience));

        return job;
    }

    private void Release(JobQueue jobs)
    {
        _gate.Set();
        Idle(jobs);
    }

    /// <summary>Attend la fin de tout ce qui est en file, heure de fin comprise : elle s'écrit après l'état.</summary>
    private static void Idle(JobQueue jobs) => Assert.True(SpinWait.SpinUntil(() => jobs.Snapshot().All(x => x!["ended"] is not null), Patience), "la file ne se vide pas");

    private static string[] Log(Job job) => [.. job.Public(true)["log"]!.AsArray().Select(x => (string)x!)];

    private static string Labels(JobQueue jobs) => string.Join(',', jobs.Snapshot().Reverse().Select(x => x!["label"]));

    private static string LastResult(JobQueue jobs) => StoredJson.Dump(jobs.Snapshot()[0]!["result"]);

    private void Rename(MediaLibrary library, string label) => LibraryLabels.Rename(_db, _config.Libraries, library, label);

    private void Video(params string[] parts)
    {
        Folder(parts[..^1]);
        File.WriteAllText(Path.Combine([_folder, .. parts]), "vidéo");
    }

    private void Entries(params string[] names)
    {
        foreach (string name in names)
        {
            Video("Films", $"{name}.mkv");
            _db.Execute("INSERT INTO entries(id, item_id, lib, rel, kind, size, mtime) VALUES(@1, @1, 'films', @2, 'video', 5, 1)", name, $"{name}.mkv");
        }
    }

    private void Item(MediaLibrary library, string type, string id, string meta) => _db.Execute("INSERT INTO items(id, lib, type, title, sort, meta) VALUES(@1, @2, @3, @1, @1, @4)", id, library.Id, type, meta);

    private HubConfig Online(WebApplication web) => _config with { TmdbKey = TmdbKey, WebFake = new Uri(web.Urls.Single()) };

    /// <summary>Le faux TMDB et MusicBrainz : il note chaque chemin, connaît la fiche 5 et rend 404 pour le reste.</summary>
    private async Task<WebApplication> WebAsync()
    {
        WebApplicationBuilder builder = WebApplication.CreateBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.ConfigureKestrel(x => x.Listen(IPAddress.Loopback, 0));
        WebApplication web = builder.Build();
        web.Run(async context =>
        {
            string path = context.Request.Path;
            _asked.Enqueue(path);

            if (path.EndsWith("/5"))
                await context.Response.WriteAsync("""{"id": 5, "name": "Bonne", "title": "Bonne", "first_air_date": "2001-02-03", "vote_average": 7.5, "vote_count": 100}""");
            else
                context.Response.StatusCode = 404;
        });
        await web.StartAsync(TestContext.Current.CancellationToken);

        return web;
    }

    /// <summary>Un faux ffprobe : il attend ce fichier s'il est donné, puis rend une fiche ou échoue.</summary>
    private string Ffprobe(bool readable = true, string? waitFor = null)
    {
        string answer = Path.Combine(_folder, "sonde.json");
        File.WriteAllText(answer, readable ? """{"format": {"format_name": "matroska", "duration": "10.0"}, "streams": []}""" : "illisible");

        if (OperatingSystem.IsWindows())
        {
            string tool = Path.Combine(_folder, "ffprobe.cmd");
            string wait = waitFor is null ? string.Empty : $":encore\r\nif not exist \"{waitFor}\" (ping -n 2 127.0.0.1 >nul & goto encore)\r\n";
            File.WriteAllText(tool, $"@echo off\r\n{wait}type \"{answer}\"\r\nexit /b {(readable ? 0 : 1)}\r\n");

            return tool;
        }

        string script = Path.Combine(_folder, "ffprobe");
        File.WriteAllText(script, $"#!/bin/sh\n{(waitFor is null ? "" : $"while [ ! -e '{waitFor}' ]; do sleep 0.1; done\n")}cat '{answer}'\nexit {(readable ? 0 : 1)}\n");
        File.SetUnixFileMode(script, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);

        return script;
    }
}
