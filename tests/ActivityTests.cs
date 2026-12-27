using System.Text;
using System.Text.Json.Nodes;
using MediaHub.Http;
using MediaHub.Playback;
using MediaHub.Scan;

namespace MediaHub.Tests;

/// <summary>Le registre de ce que fait le serveur : les transferts en cours, les tentatives de téléchargement et les décisions de lecture.</summary>
public sealed class ActivityTests
{
    private const string Chrome = "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/120.0.0.0 Safari/537.36";
    private const string Dl = "tentative1";

    private readonly FakeClock _clock = new();
    private readonly Activity _activity;

    public ActivityTests() => _activity = new Activity(_clock);

    // ---- transferts

    [Fact]
    public void ATransferIsShownWhileItRuns()
    {
        using Activity.Transfer transfer = Open("f1", title: " Le\nfilm ", library: "Films\u007f", agent: Chrome);
        _clock.Pass(5.9);
        transfer.Count(100);
        transfer.Count(20);

        Same("""[{"user": "Bob", "title": "Lefilm", "library": "Films", "kind": "direct", "origin": "local", "agent": "Chrome 120 · Windows", "started": 1000, "last": 1005, "bytes": 120, "connections": 1}]""", _activity.Report().Transfers);
    }

    [Fact]
    public void LongTitlesAreCutByCharacter()
    {
        using Activity.Transfer _ = Open("f1", title: Many("😀", 250), library: Many("é", 250));
        JsonNode line = Line();

        Assert.Equal((Many("😀", 200), Many("é", 200)), ((string)line["title"]!, (string)line["library"]!));
    }

    /// <summary>Les nombreuses requêtes d'une même lecture ne font qu'une ligne, au nom du compte à la dernière.</summary>
    [Fact]
    public void TheRequestsOfOnePlaybackShareALine()
    {
        Activity.Transfer first = Open("f1", title: "Avant"), second = Open("f1", name: "Robert", title: "Après");
        first.Count(10);
        second.Count(5);
        Assert.Equal("Avant Robert 15 2", Shown(Line()));

        first.Dispose();
        first.Dispose();
        Assert.Equal("Avant Robert 15 1", Shown(Line()));
        second.Dispose();
        Assert.Equal("Avant Robert 15 0", Shown(Line()));

        static string Shown(JsonNode line) => $"{line["title"]} {line["user"]} {line["bytes"]} {line["connections"]}";
    }

    [Fact]
    public void EachAccountFileKindAndClientHasItsOwnLine()
    {
        _ = Open("f1");
        _ = Open("f2");
        _ = Open("f1", kind: "download");
        _ = Open("f1", address: "192.168.0.9");
        _ = Open("f1", user: "eve");

        Assert.Equal(5, _activity.Report().Transfers.Count);
    }

    /// <summary>Un fichier vide envoyé en entier se voit, sauf si celui qui ouvre le transfert demande le contraire.</summary>
    [Fact]
    public void AnEmptyTransferLeavesALineByDefault()
    {
        Activity.Transfer transfer = _activity.Open(Source("bob"), "f1", "direct", "x", "Films");
        transfer.Complete();
        transfer.Dispose();

        Assert.Single(_activity.Report().Transfers);
    }

    [Theory]
    [InlineData(false, 0, true, false)]             // en échec avant le premier octet
    [InlineData(false, 1, true, true)]
    [InlineData(true, 0, true, true)]
    [InlineData(true, 0, false, false)]             // ffmpeg qui n'a rien envoyé, même sans erreur
    [InlineData(true, 1, false, true)]
    [InlineData(false, 0, false, false)]
    public void ATransferThatSentNothingLeavesNoLine(bool completed, long sent, bool leaveEmpty, bool kept)
    {
        Activity.Transfer transfer = Open("f1", leaveEmpty: leaveEmpty);
        Assert.Single(_activity.Report().Transfers);
        transfer.Count(sent);

        if (completed)
            transfer.Complete();

        transfer.Dispose();
        Assert.Equal(kept ? 1 : 0, _activity.Report().Transfers.Count);
    }

    [Fact]
    public void AFailureKeepsTheLineOfAnotherConnection()
    {
        using Activity.Transfer other = Open("f1");
        Open("f1").Dispose();

        Assert.Equal(1, (int)Line()["connections"]!);
    }

    [Fact]
    public void ALineStaysAMinuteAfterItsLastActivity()
    {
        Done(Open("f1"));
        _clock.Pass(59.9);
        Assert.Single(_activity.Report().Transfers);
        _clock.Pass(0.1);
        Assert.Empty(_activity.Report().Transfers);

        using Activity.Transfer open = Open("f2");
        _clock.Pass(3600);
        Assert.Single(_activity.Report().Transfers);
    }

    [Fact]
    public void TheMinuteStartsWhenTheConnectionCloses()
    {
        Activity.Transfer transfer = Open("f1");
        _clock.Pass(100);
        Done(transfer);
        _clock.Pass(59);

        Assert.Equal((1000, 1100), ((long)Line()["started"]!, (long)Line()["last"]!));
    }

    /// <summary>Une position donnée par le lecteur garde ses lignes, sur tous ses appareils, mais n'en crée ni n'en ranime.</summary>
    [Fact]
    public void APlayerThatGivesItsPositionKeepsItsLines()
    {
        Done(Open("f1"));
        Done(Open("f1", address: "192.168.0.9"));
        Done(Open("f2"));
        Done(Open("f1", user: "eve"));
        _clock.Pass(50);
        _activity.Touch("bob", "f1");
        _activity.Touch("bob", "inconnu");
        _clock.Pass(50);

        Assert.Equal(["1050", "1050"], _activity.Report().Transfers.Select(x => $"{x!["last"]}"));

        _clock.Pass(10);
        _activity.Touch("bob", "f1");
        Assert.Empty(_activity.Report().Transfers);
    }

    [Fact]
    public void ANewLineTakesThePlaceOfTheOldestIdleOne()
    {
        Activity.Transfer open = Open("ouvert", title: "ouvert");

        for (int i = 1; i < Activity.MaxLines; i++)
        {
            _clock.Pass(0.01);
            Done(Open($"f{i}", title: $"f{i}"));
        }

        _activity.Touch("bob", "f1");
        Assert.Equal(Activity.MaxLines, _activity.Report().Transfers.Count);
        Done(Open("nouveau", title: "nouveau"));

        List<string> titles = [.. _activity.Report().Transfers.Select(x => (string)x!["title"]!)];
        Assert.Equal((Activity.MaxLines, true, true, false, true, "nouveau"), (titles.Count, titles.Contains("ouvert"), titles.Contains("f1"), titles.Contains("f2"), titles.Contains("f3"), titles[^1]));
        open.Dispose();
    }

    [Fact]
    public void AnOpenConnectionIsNeverRemoved()
    {
        for (int i = 0; i <= Activity.MaxLines; i++)
            _ = Open($"f{i}");

        Assert.Equal(Activity.MaxLines + 1, _activity.Report().Transfers.Count);
    }

    [Fact]
    public void KindsAreCounted() => Same("""{"playing": 5, "downloads": 1, "uploads": 1, "remux": 1, "transcodes": 2, "backups": 1}""", Activity.Counts(["direct", "audio", "remux", "transcode", "transcode", "download", "upload", "backup", "autre", ""]));

    // ---- tentatives de téléchargement

    [Fact]
    public void AnAttemptIsDoneAtItsLastByte()
    {
        Assert.Equal("unknown", Attempt());

        Activity.AttemptScope scope = Follow(0, 100);
        Assert.Equal("running 0/100", Attempt());
        scope.Count(60);
        Assert.Equal("running 60/100", Attempt());
        scope.Dispose();
        Assert.Equal("stopped 60/100", Attempt());

        scope = Follow(60, 100);
        scope.Count(40);
        Assert.Equal("running 100/100", Attempt());
        scope.Complete();
        scope.Dispose();
        Assert.Equal("done 100/100", Attempt());

        Follow(0, 100).Dispose();
        Assert.Equal("done 100/100", Attempt());
    }

    [Theory]
    [InlineData(0, 99, true, "stopped 99/100")]
    [InlineData(0, 100, false, "stopped 100/100")]
    [InlineData(50, 50, true, "done 100/100")]
    [InlineData(50, 49, true, "stopped 99/100")]
    public void OnlyACompleteSendingIsDone(long start, long sent, bool completed, string expected)
    {
        Activity.AttemptScope scope = Follow(start, 100);
        scope.Count(sent);

        if (completed)
            scope.Complete();

        scope.Dispose();
        Assert.Equal(expected, Attempt());
    }

    [Fact]
    public void AnEmptyFileIsDoneAtOnce()
    {
        Activity.AttemptScope scope = Follow(0, 0);
        scope.Complete();
        scope.Dispose();

        Assert.Equal("done 0/0", Attempt());
    }

    /// <summary>Une requête qui repart de plus tôt ne fait pas reculer la tentative.</summary>
    [Fact]
    public void TheFurthestByteCounts()
    {
        using Activity.AttemptScope first = Follow(0, 100), second = Follow(0, 100);
        first.Count(80);
        second.Count(30);

        Assert.Equal("running 80/100", Attempt());
    }

    /// <summary>Le fichier a changé de taille entre deux requêtes : chacune se juge sur la taille qu'elle envoie.</summary>
    [Theory]
    [InlineData(100, 50, 60, "stopped 60/50")]
    [InlineData(50, 100, 50, "done 50/100")]
    public void ARequestIsJudgedOnTheSizeItSends(long size, long next, long sent, string expected)
    {
        Activity.AttemptScope first = Follow(0, size);
        Activity.AttemptScope second = Follow(0, next);
        first.Count(sent);
        first.Complete();
        first.Dispose();
        second.Dispose();

        Assert.Equal(expected, Attempt());
    }

    [Fact]
    public void AnAttemptBelongsToItsAccount()
    {
        using Activity.AttemptScope scope = Follow(0, 100);

        Same("""{"tentative1": {"state": "running", "bytes": 0, "size": 100}, "inconnue1": {"state": "unknown"}}""", _activity.AttemptsOf("bob", [Dl, "inconnue1", Dl]));
        Same("""{"tentative1": {"state": "unknown"}}""", _activity.AttemptsOf("eve", [Dl]));
        Same("{}", _activity.AttemptsOf("bob", []));
    }

    [Fact]
    public void AnAttemptIsForgottenAfterHalfAnHour()
    {
        Activity.AttemptScope scope = Follow(0, 100);
        _clock.Pass(5000);
        Assert.Equal("running 0/100", Attempt());

        scope.Dispose();
        _clock.Pass(1799.9);
        Assert.Equal("stopped 0/100", Attempt());
        _clock.Pass(0.1);
        Assert.Equal("unknown", Attempt());
    }

    [Fact]
    public void TheOldestIdleAttemptOfTheAccountGivesItsPlace()
    {
        using Activity.AttemptScope open = Follow(0, 1, "ouverte00");
        using Activity.AttemptScope other = Follow(0, 1, "ancienne0", "eve");

        for (int i = 1; i < Activity.AttemptsPerUser; i++)
        {
            _clock.Pass(1);
            Follow(0, 1, $"numero{i:000}").Dispose();
        }

        Assert.Equal("stopped 0/1", Attempt("numero001"));
        Follow(0, 1, "nouvelle0").Dispose();
        Assert.Equal(("unknown", "stopped 0/1", "stopped 0/1", "running 0/1", "running 0/1"), (Attempt("numero001"), Attempt("numero002"), Attempt("nouvelle0"), Attempt("ouverte00"), Attempt("ancienne0", "eve")));
    }

    /// <summary>Sans place à libérer, la tentative n'est pas suivie ; une tentative déjà connue l'est toujours, et les autres comptes aussi.</summary>
    [Fact]
    public void WithoutRoomTheAttemptIsNotFollowed()
    {
        for (int i = 0; i < Activity.AttemptsPerUser; i++)
            _ = Follow(0, 1, $"numero{i:000}");

        Assert.Null(_activity.OpenAttempt("bob", "nouvelle0", 0, 1));
        Assert.Equal("unknown", Attempt("nouvelle0"));
        Assert.NotNull(_activity.OpenAttempt("bob", "numero000", 0, 1));
        Assert.NotNull(_activity.OpenAttempt("eve", "nouvelle0", 0, 1));
    }

    [Fact]
    public void AllAccountsShareACeiling()
    {
        Follow(0, 1, "premiere0", "u0").Dispose();
        _clock.Pass(1);

        for (int i = 1; i < Activity.AttemptsMax; i++)
            _ = Follow(0, 1, $"numero{i:0000}", $"u{i / 100}");

        Assert.Equal("stopped 0/1", Attempt("premiere0", "u0"));
        Assert.NotNull(_activity.OpenAttempt("bob", Dl, 0, 1));
        Assert.Equal("unknown", Attempt("premiere0", "u0"));
        Assert.Null(_activity.OpenAttempt("bob", "deuxieme0", 0, 1));
    }

    [Theory]
    [InlineData("abcDEF12", true)]
    [InlineData("0123456789abcdef0123456789ABCDEF", true)]
    [InlineData("0123456789abcdef0123456789ABCDEF0", false)]
    [InlineData("abcdef1", false)]
    [InlineData("abcdef12\n", false)]
    [InlineData(" abcdef12", false)]
    [InlineData("abcdef-12", false)]
    [InlineData("abcdefé12", false)]
    [InlineData("abcdef1٣", false)]
    [InlineData("", false)]
    [InlineData(null, false)]
    public void AMalformedAttemptIsIgnored(string? given, bool valid) => Assert.Equal(valid ? given : "", Activity.AttemptId(given));

    // ---- décisions

    [Fact]
    public void ADecisionIsCleaned()
    {
        _clock.Pass(0.9);
        _activity.Decide(Source(agent: Chrome), "phone", "f1", $" {Many("t", 250)}", Body("""{"height": 720, "secret": "x"}"""), Many("m", 30), [" a\u0000b ", "", " \t", Many("w", 400), "3", "4", "5", "6", "7", "8", "9"]);

        Same($$"""[{"at": 1000, "user": "Bob", "device": "phone", "agent": "Chrome 120 · Windows", "entry": "f1", "title": "{{Many("t", 200)}}", "caps": {"height": 720}, "mode": "{{Many("m", 20)}}", "why": ["ab", "{{Many("w", 300)}}", "3", "4", "5", "6", "7", "8"]}]""", _activity.Report().Decisions);
    }

    [Theory]
    [InlineData("\"pc\"", "pc")]
    [InlineData("\"tablet\"", "tablet")]
    [InlineData("\"tv\"", "tv")]
    [InlineData("\"TV\"", "")]
    [InlineData("\"montre\"", "")]
    [InlineData("5", "")]
    [InlineData("[\"tv\"]", "")]
    [InlineData("null", "")]
    public void OnlyKnownDevicesAreKept(string given, string expected)
    {
        Decide("f1", device: Body($$"""{"device": {{given}}}""")!["device"]);

        Assert.Equal(expected, (string)_activity.Report().Decisions.Single()!["device"]!);
    }

    [Fact]
    public void TheHundredLatestDecisionsAreKept()
    {
        for (int i = 0; i < 101; i++)
            Decide($"f{i}");

        JsonArray kept = _activity.Report().Decisions;
        Assert.Equal((100, "f100", "f1"), (kept.Count, (string)kept[0]!["entry"]!, (string)kept[^1]!["entry"]!));
    }

    /// <summary>L'appareil d'un transfert vient de la plus récente décision du même compte, du même fichier et du même client.</summary>
    [Fact]
    public void ATransferKnowsItsDevice()
    {
        using Activity.Transfer _ = Open("f1");
        Decide("f2", "tv");
        Decide("f1", "tv", address: "192.168.0.9");
        Decide("f1", "tv", user: "eve");
        Assert.False(Line().AsObject().ContainsKey("device"));

        Decide("f1", "pc");
        Decide("f1", "tablet");
        Assert.Equal("tablet", (string)Line()["device"]!);

        Decide("f1");
        Assert.False(Line().AsObject().ContainsKey("device"));
    }

    [Fact]
    public void AReportGetsTheContextOfTheLastPlayback()
    {
        Assert.Null(_activity.LastContext("bob", ["f1"]));
        _activity.Decide(Source(), "tv", "f1", "x", Body("""{"hdr": true}"""), "remux", ["a", "b"]);
        _clock.Pass(10.5);
        Decide("f2", "pc");
        Decide("f1", "pc", user: "eve");

        Same("""{"at": 1000, "mode": "remux", "why": ["a", "b"], "device": "tv", "caps": {"hdr": true}}""", _activity.LastContext("bob", ["f1", "f3"]));
        Same("""{"at": 1010, "mode": "direct", "why": [], "device": "pc", "caps": {}}""", _activity.LastContext("bob", ["f1", "f2"]));
        Assert.Null(_activity.LastContext("bob", ["f3"]));
        Assert.Null(_activity.LastContext("bob", []));
    }

    /// <summary>Ce qu'on rend est une copie : la changer ne change pas le registre.</summary>
    [Fact]
    public void WhatIsReturnedIsACopy()
    {
        JsonNode caps = Body("""{"video": ["h264"]}""")!;
        _activity.Decide(Source(), "tv", "f1", "x", caps, "direct", []);
        caps["video"]!.AsArray().Clear();
        _activity.LastContext("bob", ["f1"])!["caps"]!.AsObject().Clear();
        _activity.Report().Decisions[0]!["caps"]!.AsObject().Clear();

        Same("""{"video": ["h264"]}""", _activity.LastContext("bob", ["f1"])!["caps"]);
    }

    // ---- capacités

    [Theory]
    [InlineData("null", "{}")]
    [InlineData("5", "{}")]
    [InlineData("[]", "{}")]
    [InlineData("{}", "{}")]
    [InlineData("""{"hdr": false, "height": 1080, "channels": 6, "containers": ["mp4"], "audio": ["aac"], "video": ["h264", "hevc"], "autre": 1}""", """{"video": ["h264", "hevc"], "audio": ["aac"], "containers": ["mp4"], "channels": 6, "height": 1080, "hdr": false}""")]
    [InlineData("""{"video": "h264", "audio": {"0": "aac"}, "containers": [], "hdr": 1, "height": "1080", "channels": true}""", "{}")]
    [InlineData("""{"hdr": "true", "height": null, "channels": [2]}""", "{}")]
    [InlineData("""{"video": ["a b", "", "é", 5, null, ["x"], "h264\n", "A_z.0+9:-", "123456789012345678901234", "1234567890123456789012345"]}""", """{"video": ["A_z.0+9:-", "123456789012345678901234"]}""")]
    [InlineData("""{"audio": ["", "1", "2", "3", "4", "5", "6", "7", "8", "9", "10", "11", "12", "13"]}""", """{"audio": ["1", "2", "3", "4", "5", "6", "7", "8", "9", "10", "11", "12"]}""")]
    [InlineData("""{"channels": 32, "height": 8640}""", """{"channels": 32, "height": 8640}""")]
    [InlineData("""{"channels": 33, "height": 8641}""", "{}")]
    [InlineData("""{"channels": 0, "height": 0}""", """{"channels": 0, "height": 0}""")]
    [InlineData("""{"channels": -1, "height": -0.0}""", """{"height": 0}""")]
    [InlineData("""{"channels": 2.0, "height": 1.08e3}""", """{"channels": 2, "height": 1080}""")]
    [InlineData("""{"channels": 2.5, "height": 1e400}""", "{}")]
    [InlineData("""{"channels": NaN, "height": Infinity}""", "{}")]
    [InlineData("""{"height": 99999999999999999999999999}""", "{}")]
    [InlineData("""{"height": 720, "height": 1080}""", """{"height": 1080}""")]
    public void OnlyWellFormedCapsAreKept(string given, string expected) => Same(expected, Activity.CleanCaps(Body(given)));

    // ---- agent

    [Theory]
    [InlineData(null, "")]
    [InlineData("", "")]
    [InlineData(Chrome, "Chrome 120 · Windows")]
    [InlineData("Mozilla/5.0 (Windows NT 10.0) Chrome/120.0 Safari/537.36 Edg/121.0", "Edge 121 · Windows")]
    [InlineData("Mozilla/5.0 (X11; Linux x86_64) Chrome/120.0 Safari/537.36 OPR/106.0", "Opera 106 · Linux")]
    [InlineData("Mozilla/5.0 (iPhone; CPU iPhone OS 17_0) FxiOS/120.0 Mobile Safari/605.1", "Firefox 120 · iPhone")]
    [InlineData("Mozilla/5.0 (Macintosh; Intel Mac OS X 10.15; rv:121.0) Gecko/20100101 Firefox/121.0", "Firefox 121 · macOS")]
    [InlineData("Mozilla/5.0 (iPad; CPU OS 17_0) CriOS/120.0 Safari/604.1", "Chrome 120 · iPad")]
    [InlineData("Mozilla/5.0 (Macintosh; Intel) Version/17.1 Safari/605.1", "Safari 17 · macOS")]
    [InlineData("Mozilla/5.0 (Linux; Android 14) Chrome/120.0", "Chrome 120 · Android")]
    [InlineData("Mozilla/5.0 (X11; Linux) Chrome/110.0 CrKey/1.56", "Chrome 110 · Chromecast")]
    [InlineData("Mozilla/5.0 (Linux; Tizen 7.0)", "Tizen")]
    [InlineData("Mozilla/5.0 (Web0S; Linux) Chrome/94.0", "Chrome 94 · webOS")]
    [InlineData("VLC/3.0.20 LibVLC/3.0.20", "VLC 3")]
    [InlineData("LibVLC/3.0.20", "LibVLC/3.0.20")]
    [InlineData("chrome/120 windows", "chrome/120 windows")]
    [InlineData("Chrome/x", "Chrome/x")]
    [InlineData("  curl/8.0\r\n", "curl/8.0")]
    public void TheAgentIsShortened(string? given, string expected) => Assert.Equal(expected, Activity.ShortAgent(given));

    [Fact]
    public void AnUnknownOrEndlessAgentIsCut()
    {
        Assert.Equal(Many("😀", 60), Activity.ShortAgent(Many("😀", 70)));
        Assert.Equal($"Chrome {Many("1", 53)}", Activity.ShortAgent($"Chrome/{Many("1", 100)}"));
        Assert.Equal("VLC 3", Activity.ShortAgent($"{Many("x", 393)} VLC/3"));
        Assert.Equal(Many("x", 60), Activity.ShortAgent($"{Many("x", 395)} VLC/3"));
    }

    [Theory]
    [InlineData(null, "")]
    [InlineData(" \u0000 a\u001fb\u007f\u0080 ", "ab\u0080")]
    [InlineData("abcdef", "abcde")]
    [InlineData("abcd ef", "abcd ")]
    public void ATextIsCleaned(string? given, string expected) => Assert.Equal(expected, Activity.CleanText(given, 5));

    // ---- plusieurs fils

    [Fact]
    public void SeveralThreadsShareTheRegister()
    {
        Parallel.For(0, 2000, i =>
        {
            using Activity.Transfer transfer = Open($"f{i % 7}");
            using Activity.AttemptScope scope = Follow(0, 1);
            transfer.Count(3);
            transfer.Complete();
            scope.Count(1);
            _ = _activity.Report();
        });

        JsonArray lines = _activity.Report().Transfers;
        Assert.Equal((7, 6000, 0), (lines.Count, lines.Sum(x => (long)x!["bytes"]!), lines.Sum(x => (int)x!["connections"]!)));
        Assert.Equal("stopped 1/1", Attempt());
    }

    // ---- outils

    private static Activity.TransferSource Source(string user = "bob", string name = "Bob", string address = "192.168.0.5", string? agent = null) => new(user, name, address, "local", agent);

    private Activity.Transfer Open(string reference, string kind = "direct", string user = "bob", string name = "Bob", string address = "192.168.0.5", string title = "x", string library = "Films", string? agent = null, bool leaveEmpty = true) => _activity.Open(Source(user, name, address, agent), reference, kind, title, library, leaveEmpty);

    private static void Done(Activity.Transfer transfer)
    {
        transfer.Complete();
        transfer.Dispose();
    }

    private Activity.AttemptScope Follow(long start, long size, string id = Dl, string user = "bob") => _activity.OpenAttempt(user, id, start, size)!;

    private void Decide(string entry, JsonNode? device = null, string user = "bob", string address = "192.168.0.5") => _activity.Decide(Source(user, address: address), device, entry, "x", null, "direct", []);

    private JsonNode Line() => _activity.Report().Transfers.Single()!;

    /// <summary>« état octets/taille », ou « unknown ».</summary>
    private string Attempt(string id = Dl, string user = "bob")
    {
        JsonNode found = _activity.AttemptsOf(user, [id])[id]!;

        return found["size"] is null ? (string)found["state"]! : $"{found["state"]} {found["bytes"]}/{found["size"]}";
    }

    /// <summary>Ce JSON, lu comme le corps d'une requête.</summary>
    private static JsonNode? Body(string json) => RequestBody.Parse(Encoding.UTF8.GetBytes(json));

    private static string Many(string text, int count) => string.Concat(Enumerable.Repeat(text, count));

    /// <summary>Le même JSON, dans le même ordre.</summary>
    private static void Same(string expected, JsonNode? given) => Assert.Equal(StoredJson.Dump(JsonNode.Parse(expected)), StoredJson.Dump(given));

    private sealed class FakeClock : TimeProvider
    {
        private DateTimeOffset _now = DateTimeOffset.FromUnixTimeSeconds(1000);

        public override DateTimeOffset GetUtcNow() => _now;

        public void Pass(double seconds) => _now += TimeSpan.FromSeconds(seconds);
    }
}
