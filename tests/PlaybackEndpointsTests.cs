using System.Text.Json.Nodes;
using MediaHub.Accounts;
using MediaHub.Catalog;
using MediaHub.Data;
using MediaHub.Playback;
using MediaHub.Scan;
using Microsoft.Extensions.DependencyInjection;
using Activity = MediaHub.Playback.Activity;

namespace MediaHub.Tests;

/// <summary>Les routes de lecture sur un vrai serveur : plan, fichier, flux converti, sous-titres, position et téléchargements suivis. ffmpeg et ffprobe sont ici de petits scripts qui notent ce qu'on leur demande.</summary>
public sealed class PlaybackEndpointsTests : IAsyncLifetime
{
    private const string Caps = """{"video": ["h264"], "audio": ["aac"], "containers": ["mp4"]}""";
    private const string Probed = """{"container": "mp4", "duration": 5400.5, "bitrate": 4000000, "video": {"codec": "h264", "width": 1920, "height": 1080, "depth": 8, "hdr": false}, "audio": [{"index": 0, "codec": "aac", "channels": 2, "lang": "eng", "title": "", "default": true, "commentary": false}, {"index": 1, "codec": "ac3", "channels": 6, "lang": "fre", "title": "VF", "default": false, "commentary": false}], "subs": [{"index": 0, "codec": "subrip", "lang": "fre", "title": "", "forced": true, "default": false, "text": true}, {"index": 1, "codec": "hdmv_pgs_subtitle", "lang": "eng", "title": "", "forced": false, "default": false, "text": false}, {"index": 2, "codec": "dvd_subtitle", "lang": "", "title": "", "forced": false, "default": false, "text": false}], "chapters": [{"title": "Intro", "start": 0, "end": 60}, {"title": "Scène", "start": 60, "end": 5400}]}""";

    private LocalHub _hub = null!;
    private HubConfig _config = null!;
    private Database _db = null!;
    private DerivedCache _cache = null!;
    private Streams _streams = null!;
    private Activity _activity = null!;

    public async ValueTask InitializeAsync() => await StartAsync(x => x);

    public async ValueTask DisposeAsync()
    {
        _cache.Dispose();
        await _hub.DisposeAsync();
    }

    // ---- droits

    [Fact]
    public async Task PlayingNeedsTheRightToPlay()
    {
        Film("f1");
        Account bob = _hub.Add("bob", "Bob");
        _db.Execute("INSERT INTO rights(user_id, lib, view, play, download) VALUES('bob', 'films', 1, 0, 1)");

        foreach ((HttpMethod method, string path) in new[] { (HttpMethod.Post, "/api/play/f1"), (HttpMethod.Get, "/api/play/f1/start"), (HttpMethod.Post, "/api/play/f1/vlc"), (HttpMethod.Get, "/media/f1/file"), (HttpMethod.Get, "/media/f1/stream"), (HttpMethod.Get, "/api/subs/f1/e0.vtt") })
            Assert.Equal((path, "403 lecture non autorisée"), (path, await SaidAsync(method, path, "{}", bob)));

        Assert.Equal(200, (int)(await _hub.GetAsync("/media/f1/file?download=1", bob)).StatusCode);
        Assert.Equal("200 {\"ok\":true,\"done\":false}", await ProgressAsync("""{"entry": "f1"}""", bob));

        _db.Execute("UPDATE rights SET play=1, download=0");
        Assert.Equal("403 téléchargement non autorisé", await SaidAsync(HttpMethod.Get, "/media/f1/file?download=1", null, bob));
        Assert.Equal(200, (int)(await _hub.GetAsync("/media/f1/file", bob)).StatusCode);

        _db.Execute("UPDATE rights SET view=0, play=0");
        Assert.Equal("403 accès à cette bibliothèque non autorisé", await ProgressAsync("""{"entry": "f1"}""", bob));
    }

    [Theory]
    [InlineData("POST", "/api/play/f1")]
    [InlineData("GET", "/api/play/f1/start")]
    [InlineData("POST", "/api/play/f1/vlc")]
    [InlineData("GET", "/api/subs/f1/e0.vtt")]
    [InlineData("POST", "/api/progress")]
    [InlineData("GET", "/api/downloads")]
    public async Task AStrangerIsRefused(string method, string path)
    {
        Film("f1");
        _hub.Add("bob", "Bob");

        Assert.Equal("401 connexion requise", await SaidAsync(new HttpMethod(method), path, "{}"));
    }

    [Theory]
    [InlineData("POST", "/api/play/")]
    [InlineData("GET", "/api/play/", "/start")]
    [InlineData("POST", "/api/play/", "/vlc")]
    [InlineData("GET", "/media/", "/file")]
    [InlineData("GET", "/media/", "/stream")]
    [InlineData("GET", "/api/subs/", "/e0.vtt")]
    public async Task AnUnknownFileIsNotFound(string method, string before, string after = "")
    {
        Film("perdu", library: "retiree");
        Film("dehors", "../../dehors.mp4");
        Assert.Equal("404 fichier inconnu", await Asked("inconnu"));

        if (after != "/vlc")
            Assert.Equal(("404 bibliothèque inconnue", "400 chemin refusé"), (await Asked("perdu"), await Asked("dehors")));

        Assert.Equal(404, (int)(await _hub.SendAsync(new HttpMethod(method), $"{before}a.b{after}", method == "POST" ? "{}" : null, null, [])).StatusCode);

        Task<string> Asked(string id) => SaidAsync(new HttpMethod(method), before + id + after, "{}");
    }

    [Theory]
    [InlineData("POST", "/api/play/b1")]
    [InlineData("GET", "/api/play/b1/start")]
    [InlineData("POST", "/api/play/b1/vlc")]
    public async Task OnlyAVideoHasAPlan(string method, string path)
    {
        Film("b1", "a.epub", kind: "book");

        Assert.Equal("400 ce fichier n'est pas une vidéo", await SaidAsync(new HttpMethod(method), path, "{}"));
    }

    // ---- plan de lecture

    [Fact]
    public async Task AReadableFilmIsPlayedAsItIs()
    {
        Film("f1", title: "Le film");
        JsonObject plan = await PlanAsync("f1");

        Same("""
            {"entry": "f1", "item": "i-f1", "title": "Le film", "show": "", "season": null, "number": null, "mode": "direct", "why": [], "url": "/media/f1/file", "seekable": true, "duration": 5400.5, "resume": 0, "warning": "",
             "audio": [{"index": 0, "label": "English (AAC stéréo)", "lang": "eng", "selected": true, "commentary": false}, {"index": 1, "label": "Français · VF (AC-3 5.1)", "lang": "fre", "selected": false, "commentary": false}],
             "subs": [{"id": "e0", "label": "Français · Forcé", "lang": "fre", "forced": true, "default": false, "text": true, "image": "", "where": "mkv", "url": "/api/subs/f1/e0.vtt", "selected": true},
                      {"id": "e1", "label": "English", "lang": "eng", "forced": false, "default": false, "text": false, "image": "pgs", "where": "mkv", "url": "/api/subs/f1/e1.sup", "selected": false},
                      {"id": "e2", "label": "Piste 3", "lang": "", "forced": false, "default": false, "text": false, "image": "", "where": "mkv", "url": "", "selected": false}],
             "video": {"codec": "h264", "width": 1920, "height": 1080, "hdr": false}, "next": null,
             "chapters": [{"title": "Intro", "start": 0, "end": 60, "skip": "intro"}, {"title": "Scène", "start": 60, "end": 5400, "skip": null}]}
            """, plan);
    }

    [Theory]
    [InlineData("{}", "direct", "/media/f1/file")]
    [InlineData("""{"audio": 1}""", "remux", "/media/f1/stream?m=remux&ca=0&k=0&h=0&c=2&a=1")]
    [InlineData("""{"audio": "1", "caps": {"video": ["h264"], "audio": ["aac", "ac3"], "channels": 6}}""", "remux", "/media/f1/stream?m=remux&ca=1&k=0&h=0&c=6&a=1")]
    [InlineData("""{"audio": 1.9, "caps": {"video": ["h264"], "channels": 8}}""", "remux", "/media/f1/stream?m=remux&ca=0&k=0&h=0&c=6&a=1")]
    [InlineData("""{"audio": true}""", "remux", "/media/f1/stream?m=remux&ca=0&k=0&h=0&c=2&a=1")]
    [InlineData("""{"audio": false}""", "direct", "/media/f1/file")]
    [InlineData("""{"audio": 7}""", "direct", "/media/f1/file")]
    [InlineData("""{"audio": 1e18}""", "direct", "/media/f1/file")]
    [InlineData("""{"audio": null, "max_kbps": "", "max_height": false}""", "direct", "/media/f1/file")]
    [InlineData("""{"max_height": 720}""", "transcode", "/media/f1/stream?m=transcode&ca=0&k=0&h=720&c=2&a=0")]
    [InlineData("""{"max_kbps": "1500", "max_height": 1080}""", "transcode", "/media/f1/stream?m=transcode&ca=0&k=1500&h=1080&c=2&a=0")]
    [InlineData("""{"max_kbps": 1500.7}""", "transcode", "/media/f1/stream?m=transcode&ca=0&k=1500&h=0&c=2&a=0")]
    [InlineData("""{"caps": null}""", "transcode", "/media/f1/stream?m=transcode&ca=0&k=0&h=0&c=2&a=0")]
    [InlineData("""{"caps": {"channels": "1"}}""", "transcode", "/media/f1/stream?m=transcode&ca=0&k=0&h=0&c=1&a=0")]
    public async Task TheAddressCarriesTheDecision(string body, string mode, string url)
    {
        Film("f1");
        JsonObject plan = await PlanAsync("f1", Merged(body));

        Assert.Equal((mode, url, mode == "direct"), ((string)plan["mode"]!, (string)plan["url"]!, (bool)plan["seekable"]!));
        Assert.Equal(mode == "direct", plan["why"]!.AsArray().Count == 0);
    }

    [Theory]
    [InlineData("""{"audio": "deux"}""", "400 réglages invalides")]
    [InlineData("""{"audio": ""}""", "400 réglages invalides")]
    [InlineData("""{"audio": [1]}""", "400 réglages invalides")]
    [InlineData("""{"audio": "1.5"}""", "400 réglages invalides")]
    [InlineData("""{"max_kbps": "vite"}""", "400 réglages invalides")]
    [InlineData("""{"max_height": {"a": 1}}""", "400 réglages invalides")]
    [InlineData("""{"max_height": 1e400}""", "500 erreur interne")]
    [InlineData("""{"caps": "h264"}""", "500 erreur interne")]
    [InlineData("""{"caps": {"channels": [6]}}""", "500 erreur interne")]
    public async Task AWrongSettingIsRefused(string body, string expected)
    {
        Film("f1");

        Assert.Equal(expected, await SaidAsync(HttpMethod.Post, "/api/play/f1", body));
    }

    /// <summary>Un 4K à convertir se ramène à 1080 p, sauf hauteur demandée ; en HEVC ou en AV1, on prévient que ça peut saccader.</summary>
    [Theory]
    [InlineData("hevc", 2160, "{}", "1080", true)]
    [InlineData("av1", 2000, "{}", "1080", true)]
    [InlineData("hevc", 1999, "{}", "1080", false)]
    [InlineData("mpeg4", 2160, "{}", "1080", false)]
    [InlineData("hevc", 1081, "{}", "1080", false)]
    [InlineData("hevc", 1080, "{}", "0", false)]
    [InlineData("hevc", 2160, """{"max_height": 720}""", "720", true)]
    [InlineData("hevc", 2160, """{"max_height": 2160}""", "2160", true)]
    public async Task ALargeImageIsReduced(string codec, int height, string body, string expected, bool warned)
    {
        Film("f1", probe: $$$"""{"container": "mp4", "video": {"codec": "{{{codec}}}", "height": {{{height}}}}}""");
        JsonObject plan = await PlanAsync("f1", Merged(body));

        Assert.Equal($"/media/f1/stream?m=transcode&ca=0&k=0&h={expected}&c=2", (string)plan["url"]!);
        Assert.Equal(warned ? "Image 4K à convertir : le serveur n'a pas de carte vidéo pour cela, la lecture risque de saccader. Le débit demandé peut être baissé." : "", (string)plan["warning"]!);
    }

    [Fact]
    public async Task ALargeImageReadAsItIsBringsNoWarning()
    {
        Film("f1", probe: """{"container": "mp4", "video": {"codec": "hevc", "height": 2160}}""");
        JsonObject plan = await PlanAsync("f1", """{"caps": {"video": ["hevc"]}}""");

        Assert.Equal(("direct", ""), ((string)plan["mode"]!, (string)plan["warning"]!));
    }

    /// <summary>Un fichier sans image ni durée connue : la durée du scan, et le lecteur ne reçoit pas d'image.</summary>
    [Fact]
    public async Task WhatTheProbeDoesNotSayIsFilledIn()
    {
        Film("f1", probe: """{"container": "mp4"}""", duration: 61);
        JsonObject plan = await PlanAsync("f1");

        Assert.Equal((61.0, true, true), (plan["duration"]!.GetValue<double>(), plan.ContainsKey("video"), plan["video"] is null));
        Assert.Equal("/media/f1/stream?m=transcode&ca=0&k=0&h=0&c=2", (string)plan["url"]!);
    }

    [Fact]
    public async Task AFileIsProbedOnceAtItsFirstPlan()
    {
        Film("f1", probe: null);
        Assert.StartsWith("500 ffprobe a échoué", await SaidAsync(HttpMethod.Post, "/api/play/f1", "{}"));

        Tool("ffprobe", """{"format": {"format_name": "mov,mp4", "duration": "12.5"}, "streams": [{"codec_type": "video", "codec_name": "h264"}]}""");
        Assert.Equal(("direct", 12.5), ((string)(await PlanAsync("f1"))["mode"]!, (await PlanAsync("f1"))["duration"]!.GetValue<double>()));
        Assert.Equal(2, Asked("ffprobe").Length);
    }

    /// <summary>Sans piste demandée, les langues du compte choisissent le son ; le sous-titre suit ses réglages, ou la langue de la page.</summary>
    [Fact]
    public async Task TheLanguagesOfTheAccountChooseTheTracks()
    {
        Film("f1");
        File.WriteAllText(Path.Combine(_config.Libraries[0].Path, "f1.en.srt"), "x");
        File.WriteAllText(Path.Combine(_config.Libraries[0].Path, "f1.en.forced.srt"), "x");
        Account bob = _hub.Add("bob", "Bob");
        Assert.Equal("0 e0", Chosen(await PlanAsync("f1", Merged("{}"), bob)));
        Assert.Equal("0 s0", Chosen(await PlanAsync("f1", Merged("{}"), bob, ("Cookie", "hub_lang=en"))));

        new PreferenceStore(_db).Save("bob", new JsonObject { ["audio_langs"] = new JsonArray("fr"), ["sub_langs"] = new JsonArray("en"), ["sub_mode"] = "foreign" });
        Assert.Equal("1 s0", Chosen(await PlanAsync("f1", Merged("{}"), bob)));
        Assert.Equal("0 s0", Chosen(await PlanAsync("f1", Merged("""{"audio": 0}"""), bob)));

        new PreferenceStore(_db).Save("bob", new JsonObject { ["audio_langs"] = new JsonArray() });          // seul compte le son vraiment joué : en français, il faut des sous-titres complets
        Assert.Equal("1 s1", Chosen(await PlanAsync("f1", Merged("""{"audio": 1}"""), bob)));
        Assert.Equal("0 s0", Chosen(await PlanAsync("f1", Merged("""{"audio": 0}"""), bob)));
        new PreferenceStore(_db).Save("bob", new JsonObject { ["audio_langs"] = new JsonArray("fr") });

        new PreferenceStore(_db).Save("bob", new JsonObject { ["sub_mode"] = "always" });
        Assert.Equal("1 s1", Chosen(await PlanAsync("f1", Merged("{}"), bob)));

        new PreferenceStore(_db).Save("bob", new JsonObject { ["sub_mode"] = "never" });
        Assert.Equal("1", Chosen(await PlanAsync("f1", Merged("{}"), bob)));

        static string Chosen(JsonObject plan) => string.Join(' ', plan["audio"]!.AsArray().Where(x => (bool)x!["selected"]!).Select(x => $"{x!["index"]}").Concat(plan["subs"]!.AsArray().Where(x => (bool)x!["selected"]!).Select(x => $"{x!["id"]}")));
    }

    [Fact]
    public async Task TheLabelsFollowTheLanguageOfThePage()
    {
        Film("f1");
        File.WriteAllText(Path.Combine(_config.Libraries[0].Path, "f1.fr.forced.srt"), "x");

        Assert.Equal("Français · Forcé, English, Piste 3, Français · Forcé | English (AAC stéréo)", Labels(await PlanAsync("f1")));
        Assert.Equal("Français · Forced, English, Track 3, Français · Forced | English (AAC stereo)", Labels(await PlanAsync("f1", Merged("{}"), null, ("Cookie", "hub_lang=en"))));

        static string Labels(JsonObject plan) => $"{string.Join(", ", plan["subs"]!.AsArray().Select(x => x!["label"]))} | {plan["audio"]![0]!["label"]}";
    }

    [Theory]
    [InlineData(19.9, 0, 0)]
    [InlineData(20, 0, 20)]
    [InlineData(1234.5, 0, 1234.5)]
    [InlineData(1234.5, 1, 0)]
    public async Task ReadingResumesWhereItStopped(double position, int done, double expected)
    {
        Film("f1");
        _db.Execute("INSERT INTO progress(profile, entry_id, position, duration, done, updated) VALUES(@1, 'f1', @2, 5400, @3, 7), ('autre', 'f1', 99, 5400, 0, 7)", Account.FirstId, position, done);
        JsonObject plan = await PlanAsync("f1");

        Assert.Equal(expected, plan["resume"]!.GetValue<double>());
        Same($$"""{"position": {{position.ToString(System.Globalization.CultureInfo.InvariantCulture)}}, "duration": 5400, "done": {{(done == 1 ? "true" : "false")}}, "updated": 7}""", plan["progress"]);
        Assert.Equal(expected, (await JsonAsync(HttpMethod.Post, "/api/play/f1/vlc", "{}"))["resume"]!.GetValue<double>());
    }

    /// <summary>La décision se retrouve dans l'activité, au nom de la série pour un épisode.</summary>
    [Fact]
    public async Task ThePlanIsRemembered()
    {
        Episodes();
        JsonObject plan = await PlanAsync("e1", """{"caps": {"video": ["h264"], "height": 720, "x": 1}, "device": "tv"}""", null, ("User-Agent", "VLC/3.0"));
        Assert.Equal(("La série", "Un", 1L, 1.0), ((string)plan["show"]!, (string)plan["title"]!, (long)plan["season"]!, plan["number"]!.GetValue<double>()));

        JsonObject kept = _activity.Report().Decisions.Single()!.AsObject();
        kept.Remove("at");
        Same($$"""{"user": "{{_config.Admin}}", "device": "tv", "agent": "VLC 3", "entry": "e1", "title": "La série · Un", "caps": {"video": ["h264"], "height": 720}, "mode": "transcode", "why": ["image 1080 p au-delà de 720 p", "son aac non lisible par ce lecteur"]}""", kept);
    }

    // ---- ce qui suit

    [Fact]
    public async Task TheNextEpisodeIsProposed()
    {
        Episodes();
        Same("""{"id": "e2", "title": "Deux", "season": 1, "number": 2}""", (await PlanAsync("e1"))["next"]);

        _db.Execute("INSERT INTO progress(profile, entry_id, position, duration, done, updated) VALUES(@1, 'e2', 30, 60, 0, 7)", Account.FirstId);
        Same("""{"id": "e2", "title": "Deux", "season": 1, "number": 2, "progress": {"position": 30, "duration": 60, "done": false, "updated": 7}}""", (await PlanAsync("e1"))["next"]);
        Assert.Null((await PlanAsync("e2"))["next"]);

        _db.Execute("UPDATE entries SET kind='book' WHERE id='e2'");
        Assert.Null((await PlanAsync("e1"))["next"]);
    }

    /// <summary>Les sagas composées à la main d'abord, puis celle de l'étiquette ; un film sans vidéo est sauté, une autre version du même film ne le suit pas.</summary>
    [Fact]
    public async Task TheNextFilmOfTheSagaIsProposed()
    {
        Film("a", group: "Étiquette", tmdb: 1, year: "2001");
        Film("a2", group: "Étiquette", tmdb: 1, year: "2001");
        Film("b", group: "Étiquette", tmdb: 2, year: "2002", kind: "book");
        Film("c", group: "Étiquette", tmdb: 3, year: "2003", title: "Troisième");
        Film("d", tmdb: 4, year: "1990");
        Film("seul", tmdb: 9);
        Same("""{"id": "c", "title": "Film Troisième", "season": null, "number": null, "saga": "Étiquette"}""", (await PlanAsync("a"))["next"]);
        Assert.Equal("c Étiquette", Following(await PlanAsync("a2")));
        Assert.Equal("", Following(await PlanAsync("c")));
        Assert.Equal("", Following(await PlanAsync("seul")));

        Sagas("""{"name": "Finie", "films": [2, 1]}, {"name": "Main", "films": [3, 1, 4]}""");
        Assert.Equal("d Main", Following(await PlanAsync("a")));
        Assert.Equal("a Main", Following(await PlanAsync("c")));
        Assert.Equal("", Following(await PlanAsync("d")));

        Sagas("""{"name": "Étiquette", "films": [3, 1]}""");
        Assert.Equal("", Following(await PlanAsync("a")));
    }

    [Fact]
    public async Task ASagaCanHaveAOneLetterName()
    {
        Film("a", group: "M", tmdb: 1, year: "2001");
        Film("b", group: "M", tmdb: 2, year: "2002");

        Assert.Equal("b M", Following(await PlanAsync("a")));
    }

    /// <summary>La collection TMDB donne l'ordre de la saga d'une étiquette quand elle connaît tous ses films.</summary>
    [Fact]
    public async Task TheCollectionOrdersATaggedSaga()
    {
        Film("a", group: "Saga", tmdb: 1, year: "2001");
        Film("b", group: "Saga", tmdb: 2, year: "2002");
        Assert.Equal(("b Saga", ""), (Following(await PlanAsync("a")), Following(await PlanAsync("b"))));

        _db.Execute("INSERT INTO kv(key, value) VALUES('sagainfo', '{\"collections\": {\"Saga\": {\"films\": [2, 1]}}}')");
        Assert.Equal(("", "a Saga"), (Following(await PlanAsync("a")), Following(await PlanAsync("b"))));
    }

    [Fact]
    public async Task ThePartsOfAFilmComeBeforeItsSaga()
    {
        Film("a", group: "Saga", tmdb: 1, year: "2001");
        Film("b", group: "Saga", tmdb: 2, year: "2002");
        Entry("asuite", "i-a", "z.mp4", "video", "Partie 2");

        Assert.Equal(("asuite ", "b Saga"), (Following(await PlanAsync("a")), Following(await PlanAsync("asuite"))));
    }

    // ---- départ d'un flux

    [Theory]
    [InlineData("", 0.0, false)]
    [InlineData("?t=0", 0.0, false)]
    [InlineData("?t=-5", 0.0, false)]
    [InlineData("?t=nan", 0.0, false)]
    [InlineData("?t=75.5", 72.071, true)]
    [InlineData("?t=1&t=80", 72.071, true)]
    public async Task ACopiedStreamStartsOnAKeyframe(string query, double expected, bool asked)
    {
        Film("f1");
        Tool("ffprobe", "72.0714,K__");

        Assert.Equal(expected, (await JsonAsync(HttpMethod.Get, $"/api/play/f1/start{query}", null))["start"]!.GetValue<double>());
        Assert.Equal(asked ? 1 : 0, Asked("ffprobe").Length);
    }

    [Fact]
    public async Task AWrongStartIsRefused()
    {
        Film("f1");

        Assert.Equal("400 paramètre t invalide", await SaidAsync(HttpMethod.Get, "/api/play/f1/start?t=abc", null));
    }

    // ---- VLC

    [Fact]
    public async Task VlcGetsATokenForThisFileOnly()
    {
        Episodes();
        Film("f1");
        Same("""{"url": "/media/e1/file", "title": "La série · Un", "resume": 0}""", await JsonAsync(HttpMethod.Post, "/api/play/e1/vlc", "{}"));

        Account bob = _hub.Add("bob", "Bob");
        string url = (string)(await JsonAsync(HttpMethod.Post, "/api/play/f1/vlc", "", bob))["url"]!;
        Assert.StartsWith("/media/f1/file?token=bob.f1.", url);
        Assert.Equal("contenu de f1", await (await _hub.GetAsync(url)).Content.ReadAsStringAsync(TestContext.Current.CancellationToken));
        Assert.NotEqual(200, (int)(await _hub.GetAsync(url.Replace("/f1/", "/e1/"))).StatusCode);
    }

    // ---- fichier

    [Fact]
    public async Task AFileIsSentWithItsRanges()
    {
        Film("f1");
        HttpResponseMessage reply = await _hub.GetAsync("/media/f1/file");
        Assert.Equal((200, "contenu de f1", "video/mp4", "max-age=3600, private", false), ((int)reply.StatusCode, await TextAsync(reply), $"{reply.Content.Headers.ContentType}", $"{reply.Headers.GetValues("Cache-Control").Single()}", reply.Content.Headers.Contains("Content-Disposition")));

        reply = await _hub.GetAsync("/media/f1/file", null, ("Range", "bytes=8-9"));
        Assert.Equal((206, "de", "bytes 8-9/13"), ((int)reply.StatusCode, await TextAsync(reply), $"{reply.Content.Headers.ContentRange}"));

        File.Delete(Path.Combine(_config.Libraries[0].Path, "f1.mp4"));
        Assert.Equal("404 fichier introuvable", await SaidAsync(HttpMethod.Get, "/media/f1/file", null));
    }

    [Fact]
    public async Task ADownloadIsAnAttachment()
    {
        Film("f1", "sous/Été & (1) 'x'.mp4");
        HttpResponseMessage reply = await _hub.GetAsync("/media/f1/file?download=1&dl=tentative1");

        Assert.Equal("attachment; filename*=UTF-8''%C3%89t%C3%A9%20%26%20%281%29%20%27x%27.mp4", reply.Content.Headers.GetValues("Content-Disposition").Single());
        Assert.Single(Transfers());
        Same("""{"downloads": {"tentative1": {"state": "done", "bytes": 13, "size": 13}}}""", await JsonAsync(HttpMethod.Get, "/api/downloads?dl=tentative1", null));
    }

    [Theory]
    [InlineData("video", "", "direct")]
    [InlineData("audio", "", "audio")]
    [InlineData("book", "", "")]
    [InlineData("video", "?download=1", "download")]
    [InlineData("book", "?download=1", "download")]
    [InlineData("video", "?download=", "direct")]
    public async Task ATransferIsTrackedByItsKind(string kind, string query, string expected)
    {
        Film("f1", kind: kind, title: "Titre");
        await _hub.SendAsync(HttpMethod.Head, $"/media/f1/file{query}", null, null, []);
        Assert.Empty(_activity.Report().Transfers);

        await _hub.GetAsync($"/media/f1/file{query}");
        Assert.Equal(expected.Length > 0 ? $"{expected} Titre films 13" : "", string.Join(',', Transfers().Select(x => $"{x!["kind"]} {x["title"]} {x["library"]} {x["bytes"]}")));
    }

    /// <summary>Une tentative ne se suit que pour un téléchargement, avec un identifiant bien formé.</summary>
    [Theory]
    [InlineData("?dl=tentative1", "tentative1")]
    [InlineData("?download=1&dl=court", "court")]
    public async Task AnotherAttemptIsNotFollowed(string query, string id)
    {
        Film("f1");
        Assert.Equal(200, (int)(await _hub.GetAsync($"/media/f1/file{query}")).StatusCode);

        Same("""{"state": "unknown"}""", _activity.AttemptsOf(Account.FirstId, [id])[id]);
    }

    // ---- flux converti

    [Fact]
    public async Task AStreamIsSentAsFfmpegWritesIt()
    {
        Episodes();
        Tool("ffmpeg", "le film converti");
        HttpResponseMessage reply = await _hub.GetAsync("/media/e1/stream?m=remux&ca=1&a=0");

        Assert.Equal((200, "le film converti", "video/mp4", true), ((int)reply.StatusCode, await TextAsync(reply), $"{reply.Content.Headers.ContentType}", reply.Headers.CacheControl!.NoStore));
        Assert.Equal(("none", true), (reply.Headers.AcceptRanges.Single(), reply.Headers.ConnectionClose));
        Assert.Equal("remux La série · Un films 16 0", string.Join(',', Transfers().Select(x => $"{x!["kind"]} {x["title"]} {x["library"]} {x["bytes"]} {x["connections"]}")));
        Assert.True(SpinWait.SpinUntil(() => _streams.Active == 0, TimeSpan.FromSeconds(30)), "la place n'est pas rendue");
    }

    [Theory]
    [InlineData("", "-map 0:v:0 -sn", "-c:v copy -movflags")]
    [InlineData("?a=0", "-map 0:a:0", "-c:v copy -c:a copy")]
    [InlineData("?a=1&ca=0&c=6", "-map 0:a:1", "-c:v copy -c:a aac -b:a 480k -ac 6")]
    [InlineData("?a=1&ca=0&c=99", "-map 0:a:1", "-ac 6")]
    [InlineData("?a=1&ca=0&c=-3", "-map 0:a:1", "-ac 1")]
    [InlineData("?a=1&ca=0&c=0", "-map 0:a:1", "-ac 1")]
    [InlineData("?a=1&ca=0", "-map 0:a:1", "-ac 2")]
    [InlineData("?m=autre&start=60", "-ss 60.", "-c:v copy")]
    [InlineData("?m=transcode&start=60", "-ss 60.000 -i", "-c:v libx264")]
    [InlineData("?m=transcode&start=0.5", "-ss 0.500 -i", "-c:v libx264")]
    [InlineData("?m=transcode&start=-1", "-nostdin -i", "-c:v libx264")]
    [InlineData("?m=transcode&ca=1&a=0&k=1000&h=720", "scale=-2:720,format=yuv420p", "-maxrate 920k -bufsize 2000k -c:a aac")]
    public async Task TheAddressBecomesACommand(string query, string first, string second)
    {
        Film("f1");
        Tool("ffmpeg", "x");
        Assert.Equal(200, (int)(await _hub.GetAsync($"/media/f1/stream{query}")).StatusCode);

        string command = Asked("ffmpeg").Single().Replace("\"", "");
        Assert.Contains(first, command);
        Assert.Contains(second, command);
        Assert.Equal(query.Contains("m=transcode") ? "transcode" : "remux", (string)_activity.Report().Transfers.Single()!["kind"]!);
    }

    [Fact]
    public async Task AFilmWithoutSoundHasNoAudioTrack()
    {
        Film("f1", probe: """{"container": "mp4", "video": {"codec": "h264"}}""");
        Tool("ffmpeg", "x");
        await _hub.GetAsync("/media/f1/stream?a=0");

        Assert.DoesNotContain("0:a:", Asked("ffmpeg").Single());
    }

    [Fact]
    public async Task TheOnlySoundOfAFilmIsKept()
    {
        Film("f1", probe: """{"container": "mp4", "video": {"codec": "h264"}, "audio": [{"index": 0, "codec": "aac", "channels": 2}]}""");
        Tool("ffmpeg", "x");
        await _hub.GetAsync("/media/f1/stream?a=0");

        Assert.Contains("-map 0:a:0", Asked("ffmpeg").Single());
    }

    [Fact]
    public async Task WithoutLimitsTheImageKeepsItsSize()
    {
        Film("f1");
        Tool("ffmpeg", "x");
        await _hub.GetAsync("/media/f1/stream?m=transcode");

        Assert.DoesNotContain("scale=", Asked("ffmpeg").Single());
        Assert.DoesNotContain("-maxrate", Asked("ffmpeg").Single());
    }

    [Theory]
    [InlineData("a")]
    [InlineData("ca")]
    [InlineData("k")]
    [InlineData("h")]
    [InlineData("c")]
    [InlineData("start")]
    public async Task AWrongParameterIsRefused(string name)
    {
        Film("f1");

        Assert.Equal($"400 paramètre {name} invalide", await SaidAsync(HttpMethod.Get, $"/media/f1/stream?{name}=vite", null));
        Assert.Equal((0, 0), (_streams.Active, Asked("ffmpeg").Length));
    }

    [Theory]
    [InlineData("", "ffmpeg n'a rien produit : erreur inconnue")]
    [InlineData("une ligne\r\nla derniere\r\n\r\n", "ffmpeg n'a rien produit : la derniere")]
    [InlineData("x", "ffmpeg n'a rien produit : x")]
    public async Task AnEmptyStreamSaysWhy(string errors, string expected)
    {
        Film("f1");
        Tool("ffmpeg", "", errors, 1);

        Assert.Equal($"500 {expected}", await SaidAsync(HttpMethod.Get, "/media/f1/stream", null));
        Assert.Equal((0, 0), (_streams.Active, _activity.Report().Transfers.Count));
    }

    [Fact]
    public async Task ConversionsAreCounted()
    {
        await RestartAsync(x => x with { MaxStreams = 1 });
        Film("f1");
        Tool("ffmpeg", "x");

        using (_streams.TryEnter())
            Assert.Equal("503 1 conversions en cours : attends la fin de l'une d'elles.", await SaidAsync(HttpMethod.Get, "/media/f1/stream", null));

        Assert.Equal(200, (int)(await _hub.GetAsync("/media/f1/stream")).StatusCode);
        Assert.True(SpinWait.SpinUntil(() => _streams.Active == 0, TimeSpan.FromSeconds(30)), "la place n'est pas rendue");
        Assert.Equal(200, (int)(await _hub.GetAsync("/media/f1/stream")).StatusCode);
    }

    [Fact]
    public async Task WithoutToolsOnlyDirectPlaybackIsLeft()
    {
        await RestartAsync(x => x with { Ffmpeg = "", Ffprobe = "" });
        Film("f1");
        File.WriteAllText(Path.Combine(_config.Libraries[0].Path, "f1.srt"), "00:00:01,500 --> 00:00:02,000");

        Assert.Equal("501 ffmpeg est introuvable sur le serveur : seule la lecture directe est possible.", await SaidAsync(HttpMethod.Get, "/media/f1/stream", null));
        Assert.Equal("500 ffmpeg est introuvable : impossible de convertir ces sous-titres.", await SaidAsync(HttpMethod.Get, "/api/subs/f1/e0.vtt", null));
        Assert.Equal("500 ffmpeg est introuvable : impossible d'extraire ces sous-titres.", await SaidAsync(HttpMethod.Get, "/api/subs/f1/e1.sup", null));
        Assert.Equal("200 WEBVTT\n\n00:00:01.500 --> 00:00:02.000", await SaidAsync(HttpMethod.Get, "/api/subs/f1/s0.vtt", null));
        Assert.Equal("""200 {"start":75.5}""", await SaidAsync(HttpMethod.Get, "/api/play/f1/start?t=75.5", null));
        Assert.Equal("direct", (string)(await PlanAsync("f1"))["mode"]!);
    }

    [Fact]
    public async Task AToolThatDoesNotStartGivesItsPlaceBack()
    {
        await RestartAsync(x => x with { Ffmpeg = Path.Combine(x.Data, "absent") });
        Film("f1");

        Assert.Equal("500 erreur interne", await SaidAsync(HttpMethod.Get, "/media/f1/stream", null));
        Assert.Equal((0, 0), (_streams.Active, _activity.Report().Transfers.Count));
    }

    /// <summary>Le client part (ou ne voulait que l'en-tête) pendant que ffmpeg travaille encore : ffmpeg s'arrête et sa place se libère.</summary>
    [Theory]
    [InlineData("GET", 1)]
    [InlineData("HEAD", 0)]
    public async Task AnAbandonedStreamIsStopped(string method, int lines)
    {
        Film("f1");
        Tool("ffmpeg", "debut", wait: true);
        using HttpResponseMessage reply = await _hub.SendAsync(new HttpMethod(method), "/media/f1/stream", null, null, [], HttpCompletionOption.ResponseHeadersRead);
        Assert.Equal((200, "video/mp4"), ((int)reply.StatusCode, $"{reply.Content.Headers.ContentType}"));

        if (method == "GET")
        {
            Assert.Equal((1, 1), (_streams.Active, (int)_activity.Report().Transfers.Single()!["connections"]!));
            Assert.True(SpinWait.SpinUntil(() => (long)_activity.Report().Transfers.Single()!["bytes"]! > 0, TimeSpan.FromSeconds(30)), "rien n'est compté");
        }

        reply.Dispose();
        Assert.True(SpinWait.SpinUntil(() => _streams.Active == 0, TimeSpan.FromSeconds(30)), "la place n'est pas rendue");
        Assert.Equal(lines, _activity.Report().Transfers.Count);
    }

    // ---- sous-titres

    [Theory]
    [InlineData("e0.vtt", "text/vtt; charset=utf-8", "-map 0:s:0 -f webvtt")]
    [InlineData("e1.sup", "application/octet-stream", "-map 0:s:1 -c copy -f sup")]
    public async Task ATrackIsExtractedOnce(string track, string type, string command)
    {
        Film("f1");
        Tool("ffmpeg", "le texte");
        HttpResponseMessage reply = await _hub.GetAsync($"/api/subs/f1/{track}");
        string tag = reply.Headers.GetValues("ETag").Single();
        Assert.Equal((200, "le texte", type, $"\"f1-1-{track[..2]}\"", "no-cache, private"), ((int)reply.StatusCode, await TextAsync(reply), $"{reply.Content.Headers.ContentType}", tag, reply.Headers.GetValues("Cache-Control").Single()));

        reply = await _hub.GetAsync($"/api/subs/f1/{track}", null, ("If-None-Match", tag));
        Assert.Equal((304, ""), ((int)reply.StatusCode, await TextAsync(reply)));
        reply = await _hub.SendAsync(HttpMethod.Head, $"/api/subs/f1/{track}", null, null, []);
        Assert.Equal((200, 8L, ""), ((int)reply.StatusCode, reply.Content.Headers.ContentLength, await TextAsync(reply)));
        Assert.Contains(command, Asked("ffmpeg").Single());

        _db.Execute("UPDATE entries SET mtime=2");
        Assert.Equal($"\"f1-2-{track[..2]}\"", (await _hub.GetAsync($"/api/subs/f1/{track}", null, ("If-None-Match", tag))).Headers.GetValues("ETag").Single());
        Assert.Equal(2, Asked("ffmpeg").Length);
    }

    /// <summary>Un fichier voisin corrigé se voit tout de suite : sa taille et sa date sont dans l'étiquette.</summary>
    [Fact]
    public async Task ASideFileIsReadAgainWhenItChanges()
    {
        Film("f1");
        string side = Path.Combine(_config.Libraries[0].Path, "f1.fr.srt");
        File.WriteAllText(side, "été");
        HttpResponseMessage first = await _hub.GetAsync("/api/subs/f1/s0.vtt");
        Assert.Equal("WEBVTT\n\nété", await TextAsync(first));

        File.WriteAllText(side, "hiver");
        HttpResponseMessage second = await _hub.GetAsync("/api/subs/f1/s0.vtt", null, ("If-None-Match", first.Headers.GetValues("ETag").Single()));
        Assert.Equal((200, "WEBVTT\n\nhiver"), ((int)second.StatusCode, await TextAsync(second)));

        File.SetLastWriteTimeUtc(side, new DateTime(2020, 1, 1, 0, 0, 0, DateTimeKind.Utc));
        Assert.Equal("\"f1-1-s0-5-1577836800000000000\"", (await _hub.GetAsync("/api/subs/f1/s0.vtt")).Headers.GetValues("ETag").Single());
        Assert.Empty(Asked("ffmpeg"));
    }

    [Theory]
    [InlineData("e0.sup", "sous-titres introuvables")]             // du texte, pas des images
    [InlineData("e2.sup", "sous-titres introuvables")]             // des images que le navigateur ne dessine pas
    [InlineData("e9.sup", "sous-titres introuvables")]
    [InlineData("s0.sup", "sous-titres introuvables")]
    [InlineData("s1.vtt", "sous-titres introuvables")]
    [InlineData("s10.vtt", "sous-titres introuvables")]
    [InlineData("s99999999999999999999.vtt", "sous-titres introuvables")]
    [InlineData("x0.vtt", "introuvable")]
    [InlineData("e.vtt", "introuvable")]
    [InlineData("e0.srt", "introuvable")]
    [InlineData("e0.vtt.", "introuvable")]
    public async Task AnUnknownTrackIsNotFound(string track, string expected)
    {
        Film("f1");
        File.WriteAllText(Path.Combine(_config.Libraries[0].Path, "f1.srt"), "x");

        Assert.Equal($"404 {expected}", await SaidAsync(HttpMethod.Get, $"/api/subs/f1/{track}", null));
    }

    [Fact]
    public async Task AFailedConversionIsNotKept()
    {
        Film("f1");
        Tool("ffmpeg", "", "piste absente", 1);
        Assert.Equal("500 conversion impossible : piste absente", await SaidAsync(HttpMethod.Get, "/api/subs/f1/e0.vtt", null));
        Assert.Equal("500 extraction impossible : piste absente", await SaidAsync(HttpMethod.Get, "/api/subs/f1/e1.sup", null));

        Tool("ffmpeg", "ok");
        Assert.Equal("200 ok", await SaidAsync(HttpMethod.Get, "/api/subs/f1/e0.vtt", null));
    }

    // ---- position

    [Theory]
    [InlineData("video", """{"position": 50, "duration": 100}""", "50 100 0")]
    [InlineData("video", """{"position": 91.9, "duration": 100}""", "91.9 100 0")]
    [InlineData("video", """{"position": 92, "duration": 100}""", "100 100 1")]
    [InlineData("video", """{"position": "50", "duration": 0}""", "50 200 0")]
    [InlineData("video", """{"position": 190}""", "200 200 1")]
    [InlineData("video", """{"position": 1, "duration": 1}""", "1 1 1")]
    [InlineData("audio", """{"position": 0.9, "duration": 1}""", "1 1 1")]
    [InlineData("video", """{"position": 5, "duration": 100, "done": true}""", "100 100 1")]
    [InlineData("video", """{"position": -5, "duration": -1, "done": 0}""", "0 200 0")]
    [InlineData("video", "{}", "0 200 0")]
    [InlineData("audio", """{"position": 80, "duration": 100}""", "80 100 0")]
    [InlineData("audio", """{"position": 81, "duration": 100}""", "100 100 1")]
    [InlineData("book", """{"position": 98.9, "duration": 100}""", "98.9 100 0")]
    [InlineData("book", """{"position": 99, "duration": 100}""", "99 100 1")]
    public async Task ThePositionIsKept(string kind, string body, string expected)
    {
        Film("f1", kind: kind, duration: 200);
        string done = expected.EndsWith('1') ? "true" : "false";

        Assert.Equal($$"""200 {"ok":true,"done":{{done}}}""", await ProgressAsync(Merged(body, """{"entry": "f1"}""")));
        Assert.Equal(expected, Kept(Account.FirstId));
    }

    [Fact]
    public async Task WithoutAKnownDurationNothingIsFinished()
    {
        Film("f1");

        foreach (string kind in new[] { "video", "audio", "book" })
        {
            _db.Execute("UPDATE entries SET kind=@1", kind);
            Assert.EndsWith("\"done\":false}", await ProgressAsync("""{"entry": "f1", "position": 5}"""));
        }
    }

    [Fact]
    public async Task EachAccountKeepsItsOwnPosition()
    {
        Film("f1");
        Account bob = _hub.Add("bob", "Bob"), eve = _hub.Add("eve", "Eve");
        await ProgressAsync("""{"entry": "f1", "position": 10, "duration": 100}""", bob);
        await ProgressAsync("""{"entry": "f1", "position": 95, "duration": 100}""", eve);
        await ProgressAsync("""{"entry": "f1", "position": 20, "duration": 100}""", bob);

        Assert.Equal(("20 100 0", "100 100 1"), (Kept("bob"), Kept("eve")));
        Assert.InRange(_db.One("SELECT updated FROM progress WHERE profile='bob'", x => (object)x.Long("updated")) is long updated ? updated : 0, DateTimeOffset.UtcNow.ToUnixTimeSeconds() - 60, DateTimeOffset.UtcNow.ToUnixTimeSeconds());
    }

    [Theory]
    [InlineData("{}", "404 fichier inconnu")]
    [InlineData("", "404 fichier inconnu")]
    [InlineData("""{"entry": "inconnu"}""", "404 fichier inconnu")]
    [InlineData("""{"entry": null}""", "404 fichier inconnu")]
    [InlineData("""{"entry": ["f1"]}""", "404 fichier inconnu")]
    [InlineData("""{"entry": 12}""", "200 {\"ok\":true,\"done\":false}")]
    [InlineData("""{"entry": true}""", "200 {\"ok\":true,\"done\":false}")]
    [InlineData("""{"entry": "12", "position": "a"}""", "400 position invalide")]
    [InlineData("""{"entry": "12", "position": null}""", "400 position invalide")]
    [InlineData("""{"entry": "12", "duration": [1]}""", "400 position invalide")]
    [InlineData("""{"entry": "12", "position": 1e400}""", "400 position invalide")]
    public async Task AWrongPositionIsRefused(string body, string expected)
    {
        Film("12");
        Film("True");

        Assert.Equal(expected, await ProgressAsync(body));
    }

    /// <summary>Un lecteur qui lit depuis sa mémoire tampon ne demande plus rien : sa position garde sa ligne d'activité.</summary>
    [Fact]
    public async Task APositionKeepsTheActivityAlive()
    {
        var clock = new MovingClock();
        await RestartAsync(x => x, clock);
        Film("f1");
        await _hub.GetAsync("/media/f1/file");
        Assert.Single(Transfers());
        clock.Now += TimeSpan.FromSeconds(50);
        await ProgressAsync("""{"entry": "f1", "position": 5}""");
        clock.Now += TimeSpan.FromSeconds(50);
        Assert.Single(_activity.Report().Transfers);

        clock.Now += TimeSpan.FromSeconds(10);
        Assert.Empty(_activity.Report().Transfers);
    }

    // ---- téléchargements suivis

    [Fact]
    public async Task OnlyItsOwnAttemptsAreGiven()
    {
        Film("f1");
        Account bob = _hub.Add("bob", "Bob"), eve = _hub.Add("eve", "Eve");
        await _hub.GetAsync("/media/f1/file?download=1&dl=tentative1", bob, ("Range", "bytes=0-4"));
        Assert.Single(Transfers());

        Same("""{"downloads": {"tentative1": {"state": "stopped", "bytes": 5, "size": 13}, "inconnue1": {"state": "unknown"}}}""", await JsonAsync(HttpMethod.Get, "/api/downloads?dl=tentative1,,mal-forme,inconnue1", null, bob));
        Same("""{"downloads": {"tentative1": {"state": "unknown"}}}""", await JsonAsync(HttpMethod.Get, "/api/downloads?dl=tentative1", null, eve));
        Same("""{"downloads": {}}""", await JsonAsync(HttpMethod.Get, "/api/downloads", null, bob));
    }

    [Fact]
    public async Task FiftyAttemptsAreAskedAtMost()
    {
        string fifty = string.Join(',', Enumerable.Range(0, 50).Select(x => $"numero{x:00}"));

        Assert.Equal(50, (await JsonAsync(HttpMethod.Get, $"/api/downloads?dl={fifty},", null))["downloads"]!.AsObject().Count);
        Assert.Equal("400 trop de téléchargements demandés d'un coup (50 au plus)", await SaidAsync(HttpMethod.Get, $"/api/downloads?dl={fifty},x", null));
    }

    // ---- outils

    private async Task StartAsync(Func<HubConfig, HubConfig> settings, TimeProvider? clock = null)
    {
        _hub = new LocalHub(x => x.MapPlayback(), services =>
        {
            var plain = (HubConfig)services.Single(x => x.ServiceType == typeof(HubConfig)).ImplementationInstance!;
            string extension = OperatingSystem.IsWindows() ? ".cmd" : "";
            _config = settings(plain with { Libraries = [new MediaLibrary("films", "Films", "movies", Directory.CreateDirectory(Path.Combine(plain.Data, "srv")).FullName)], Ffmpeg = Path.Combine(plain.Data, $"ffmpeg{extension}"), Ffprobe = Path.Combine(plain.Data, $"ffprobe{extension}") });
            _db = new Database(_config.DatabasePath);
            _cache = new DerivedCache(_db);
            (_streams, _activity) = (new Streams(_config), new Activity(clock ?? TimeProvider.System));
            services.AddSingleton(_config).AddSingleton(_db).AddSingleton(_cache).AddSingleton(_streams).AddSingleton(_activity).AddSingleton(new SagaFile(_config)).AddSingleton(new ProbeCache(_config, _db));
        });
        Tool("ffmpeg", "", code: 1);
        Tool("ffprobe", "", code: 1);
        await _hub.StartAsync();
    }

    /// <summary>Le même serveur, vide, avec d'autres réglages.</summary>
    private async Task RestartAsync(Func<HubConfig, HubConfig> settings, TimeProvider? clock = null)
    {
        await DisposeAsync();
        await StartAsync(settings, clock);
    }

    /// <summary>Un fichier « contenu de … » de la bibliothèque, seul dans son élément « Film … ».</summary>
    private void Film(string id, string? path = null, string? title = null, string kind = "video", string? probe = Probed, double duration = 0, string library = "films", string group = "", long? tmdb = null, string year = "")
    {
        _db.Execute("INSERT INTO items(id, lib, type, title, sort, grp, year, meta) VALUES(@1, @2, 'movie', @3, @3, @4, @5, @6)", $"i-{id}", library, $"Film {title ?? id}", group, year, tmdb is null ? "{}" : $$"""{"tmdb": {{tmdb}}}""");
        Entry(id, $"i-{id}", path ?? $"{id}.mp4", kind, title ?? id, probe, duration, library);
    }

    private void Entry(string id, string item, string path, string kind, string title, string? probe = Probed, double duration = 0, string library = "films", int? season = null, double? number = null)
    {
        _db.Execute("INSERT INTO entries(id, item_id, lib, rel, kind, title, duration, size, mtime, probe, season, number) VALUES(@1, @2, @3, @4, @5, @6, @7, 13, 1, @8, @9, @10)", id, item, library, path, kind, title, duration, probe, season, number);

        if (path.StartsWith("..", StringComparison.Ordinal))
            return;

        string file = Path.Combine(_config.Libraries[0].Path, path);
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        File.WriteAllText(file, $"contenu de {id}");
    }

    private void Episodes()
    {
        _db.Execute("INSERT INTO items(id, lib, type, title, sort) VALUES('serie', 'films', 'show', 'La série', 'x')");
        Entry("e2", "serie", "a.mp4", "video", "Deux", season: 1, number: 2);
        Entry("e1", "serie", "b.mp4", "video", "Un", season: 1, number: 1);
    }

    private void Sagas(string sagas) => File.WriteAllText(Path.Combine(_config.Data, "sagas.json"), $$"""{"sagas": [{{sagas}}]}""");

    /// <summary>Le fichier qui suit et sa saga.</summary>
    private static string Following(JsonObject plan) => plan["next"] is JsonNode next ? $"{next["id"]} {next["saga"]}" : "";

    private string? Kept(string account) => _db.One("SELECT position, duration, done FROM progress WHERE profile=@1", x => FormattableString.Invariant($"{x.DoubleOrNull("position")} {x.DoubleOrNull("duration")} {x.Long("done")}"), account);

    /// <summary>Le faux ffmpeg ou ffprobe : il note ce qu'on lui demande, écrit ce texte et rend ce code ; avec `wait`, il reste ensuite ouvert.</summary>
    private void Tool(string name, string output, string errors = "", int code = 0, bool wait = false)
    {
        string At(string suffix) => Path.Combine(_config.Data, name + suffix);
        File.WriteAllText(At(".sortie"), output);
        File.WriteAllText(At(".erreurs"), errors);

        if (OperatingSystem.IsWindows())
        {
            File.WriteAllText(At(".cmd"), $"@echo off\r\necho %*>>\"{At(".demandes")}\"\r\ntype \"{At(".sortie")}\"\r\ntype \"{At(".erreurs")}\" 1>&2\r\n{(wait ? "ping -n 60 127.0.0.1 >nul\r\n" : "")}exit /b {code}\r\n");

            return;
        }

        File.WriteAllText(At(""), $"#!/bin/sh\necho \"$@\" >> '{At(".demandes")}'\ncat '{At(".sortie")}'\ncat '{At(".erreurs")}' >&2\n{(wait ? "sleep 60\n" : "")}exit {code}\n");
        File.SetUnixFileMode(At(""), UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
    }

    /// <summary>Les transferts, une fois finis : le client a le dernier octet avant que le serveur ne l'ait compté.</summary>
    private JsonArray Transfers()
    {
        JsonArray found = [];
        Assert.True(SpinWait.SpinUntil(() => (found = _activity.Report().Transfers).All(x => (int)x!["connections"]! == 0), TimeSpan.FromSeconds(30)), "un transfert ne finit pas");

        return found;
    }

    private string[] Asked(string name) => File.Exists(Path.Combine(_config.Data, $"{name}.demandes")) ? File.ReadAllLines(Path.Combine(_config.Data, $"{name}.demandes")) : [];

    /// <summary>Les champs de `body` posés sur ceux de `before`, par défaut les capacités d'un lecteur ordinaire.</summary>
    private static string Merged(string body, string before = $$$"""{"caps": {{{Caps}}}}""")
    {
        JsonObject merged = JsonNode.Parse(before)!.AsObject();

        foreach ((string name, JsonNode? value) in JsonNode.Parse(body)!.AsObject())
            merged[name] = value?.DeepClone();

        return merged.ToJsonString();
    }

    private Task<JsonObject> PlanAsync(string id, string? body = null, Account? caller = null, params (string Name, string Value)[] headers) => JsonAsync(HttpMethod.Post, $"/api/play/{id}", body ?? Merged("{}"), caller, headers);

    private async Task<JsonObject> JsonAsync(HttpMethod method, string path, string? body, Account? caller = null, params (string Name, string Value)[] headers)
    {
        string said = await SaidAsync(method, path, body, caller, headers);
        Assert.StartsWith("200 {", said);

        return JsonNode.Parse(said[4..])!.AsObject();
    }

    private Task<string> ProgressAsync(string body, Account? caller = null) => SaidAsync(HttpMethod.Post, "/api/progress", body, caller);

    /// <summary>« statut corps », ou « statut message » pour un refus.</summary>
    private async Task<string> SaidAsync(HttpMethod method, string path, string? body, Account? caller = null, params (string Name, string Value)[] headers)
    {
        HttpResponseMessage reply = await _hub.SendAsync(method, path, method == HttpMethod.Post ? body : null, caller, headers);
        string text = await TextAsync(reply);

        return $"{(int)reply.StatusCode} {(reply.IsSuccessStatusCode || text.Length == 0 ? text : JsonNode.Parse(text)!["error"]!.GetValue<string>())}";
    }

    private static Task<string> TextAsync(HttpResponseMessage reply) => reply.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);

    /// <summary>Le même JSON, dans le même ordre.</summary>
    private static void Same(string expected, JsonNode? given) => Assert.Equal(StoredJson.Dump(JsonNode.Parse(expected)), StoredJson.Dump(given));

    private sealed class MovingClock : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = DateTimeOffset.FromUnixTimeSeconds(1000);

        public override DateTimeOffset GetUtcNow() => Now;
    }
}
