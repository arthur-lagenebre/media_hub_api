using System.Diagnostics;
using System.Text;
using System.Text.Json.Nodes;
using MediaHub.Catalog;
using MediaHub.Data;
using Microsoft.Data.Sqlite;

namespace MediaHub.Tests;

/// <summary>La ligne de commande, lancée comme un vrai processus sur un HUB_DATA neuf : une option n'est jamais prise pour un nom de compte ni d'archive.</summary>
public sealed class CommandLineTests : IDisposable
{
    private const string Typed = "mot de passe essai\nmot de passe essai\n";

    private readonly string _folder = Directory.CreateTempSubdirectory("media-hub-cli-").FullName;

    private string Data => Path.Combine(_folder, "data");

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        Directory.Delete(_folder, true);
    }

    [Theory]
    [InlineData("user -h", "usage: media-hub-api user [-h] {list,add,passwd,rm,rights} ...")]
    [InlineData("user list -h", "usage: media-hub-api user list [-h]")]
    [InlineData("user add --help", "usage: media-hub-api user add [-h] [--admin] name")]
    [InlineData("user add Alice -h", "usage: media-hub-api user add [-h] [--admin] name")]
    [InlineData("user passwd -h", "usage: media-hub-api user passwd [-h] name")]
    [InlineData("user rm -h", "usage: media-hub-api user rm [-h] name")]
    [InlineData("user rights -h", "usage: media-hub-api user rights [-h] [--set BIBLIOTHEQUE=DROITS] name")]
    [InlineData("backup -h", "usage: media-hub-api backup [-h] [archive]")]
    [InlineData("restore --help", "usage: media-hub-api restore [-h] [--replace] archive")]
    [InlineData("recommend -h", "usage: media-hub-api recommend [-h] [--limit N] [--day AAAA-MM-JJ] name")]
    public async Task HelpIsShownAndNothingIsCreated(string command, string usage)
    {
        (int code, string output, _) = await RunAsync(command);

        Assert.Equal(0, code);
        Assert.Equal(usage, output.Split('\n')[0].TrimEnd());
        Assert.Contains("show this help message and exit", output);
        Assert.Empty(Directory.EnumerateFileSystemEntries(_folder));
    }

    [Theory]
    [InlineData("user add --foo", "the following arguments are required: name")]
    [InlineData("user add --foo Bob", "unrecognized arguments: --foo")]
    [InlineData("user rm --foo", "the following arguments are required: name")]
    [InlineData("backup --foo", "unrecognized arguments: --foo")]
    [InlineData("restore --foo", "the following arguments are required: archive")]
    [InlineData("recommend --foo", "the following arguments are required: name")]
    public async Task UnknownOptionIsRefused(string command, string message)
    {
        (int code, _, string error) = await RunAsync(command);

        Assert.Equal(2, code);
        Assert.EndsWith(message, error.TrimEnd());
        Assert.False(File.Exists(Path.Combine(_folder, "--foo")));
        Assert.Equal(string.Empty, (await RunAsync("user list")).Output);
    }

    [Fact]
    public async Task NameThatLooksLikeAnOptionFollowsTwoDashes()
    {
        Assert.Equal(0, (await RunAsync("user add -- --help")).Code);
        Assert.StartsWith("--help ", (await RunAsync("user list")).Output);
        Assert.Equal(0, (await RunAsync("user add Alice --admin")).Code);
        Assert.Equal(0, (await RunAsync("user rm -- --help")).Code);
        Assert.StartsWith("Alice ", (await RunAsync("user list")).Output);
    }

    [Fact]
    public async Task DryRunWithoutDatabaseSaysSo()
    {
        (int code, string output, string error) = await RunAsync("scan --dry-run");

        Assert.Equal(1, code);
        Assert.Equal(string.Empty, output);
        Assert.Contains("hub.db", error);
        Assert.DoesNotContain("Exception", error);
        Assert.False(Directory.Exists(Data));
    }

    [Theory]
    [InlineData("scan --dry-run", "films series")]
    [InlineData("scan --library series --dry-run", "series")]
    [InlineData("scan --dry-run --library", "films series")]
    [InlineData("scan --dry-run --library aucune", "")]
    public async Task ADryRunReadsTheLibraryAskedFor(string command, string expected)
    {
        Libraries();
        await RunAsync("user list");
        (int code, string output, _) = await RunAsync(command);

        Assert.Equal((0, expected), (code, string.Join(' ', JsonNode.Parse(output)!["libraries"]!.AsArray().Select(x => (string)x!["lib"]!))));
    }

    [Theory]
    [InlineData("user", "usage: media-hub-api user [-h] {list,add,passwd,rm,rights} ...|media-hub-api user: error: the following arguments are required: action")]
    [InlineData("user zut", "usage: media-hub-api user [-h] {list,add,passwd,rm,rights} ...|media-hub-api user: error: argument action: invalid choice: 'zut' (choose from list, add, passwd, rm, rights)")]
    [InlineData("user list x y", "usage: media-hub-api user [-h] {list,add,passwd,rm,rights} ...|media-hub-api user: error: unrecognized arguments: x y")]
    [InlineData("user passwd", "usage: media-hub-api user passwd [-h] name|media-hub-api user passwd: error: the following arguments are required: name")]
    [InlineData("user rm a b", "usage: media-hub-api user [-h] {list,add,passwd,rm,rights} ...|media-hub-api user: error: unrecognized arguments: b")]
    [InlineData("user rights a --set", "usage: media-hub-api user rights [-h] [--set BIBLIOTHEQUE=DROITS] name|media-hub-api user rights: error: argument --set: expected one argument")]
    [InlineData("recommend a --limit", "usage: media-hub-api recommend [-h] [--limit N] [--day AAAA-MM-JJ] name|media-hub-api recommend: error: argument --limit: expected one argument")]
    [InlineData("recommend a --limit 0", "usage: media-hub-api recommend [-h] [--limit N] [--day AAAA-MM-JJ] name|media-hub-api recommend: error: argument --limit: au moins 1")]
    [InlineData("recommend a --limit=x", "usage: media-hub-api recommend [-h] [--limit N] [--day AAAA-MM-JJ] name|media-hub-api recommend: error: argument --limit: invalid card_count value: 'x'")]
    public async Task AWrongCommandShowsItsUsage(string command, string expected)
    {
        (int code, string output, string error) = await RunAsync(command);

        Assert.Equal((2, "", expected), (code, output, string.Join('|', Lines(error))));
    }

    [Fact]
    public async Task AccountsAreManaged()
    {
        Assert.Equal((0, "compte « Élise » créé (admin, il reprend la progression et les playlists d'avant les comptes)."), await SaidAsync("user add --admin Élise"));
        Assert.Equal((0, "compte « Bob » créé (user)."), await SaidAsync("user add Bob"));
        Assert.Equal((0, "mot de passe de « Bob » changé ; ses sessions ouvertes sont fermées."), await SaidAsync("user passwd BOB"));
        Assert.Equal((1, "les deux saisies ne correspondent pas."), await SaidAsync("user passwd Bob", "mot de passe essai\nautre mot de passe\n"));
        Assert.Equal((1, "les deux saisies ne correspondent pas."), await SaidAsync("user passwd Bob", "mot de passe essai\n"));
        Assert.Equal(1, (await SaidAsync("user add bob")).Code);
        Assert.Equal(1, (await SaidAsync("user add Court", "a\na\n")).Code);
        Assert.Equal((1, "compte inconnu : Zoé"), await SaidAsync("user rm Zoé"));

        string[] listed = Lines((await RunAsync("user list")).Output);
        Assert.Equal((2, true, true), (listed.Length, listed.Any(x => x.StartsWith($"{"Bob",-24} user   ", StringComparison.Ordinal)), listed.Any(x => x.StartsWith($"{"Élise",-24} admin  ", StringComparison.Ordinal))));

        Assert.Equal((0, "compte « Bob » supprimé, avec sa progression et ses playlists."), await SaidAsync("user rm bob"));
        Assert.Single(Lines((await RunAsync("user list")).Output));
    }

    [Fact]
    public async Task RightsAreShownAndChanged()
    {
        Libraries();
        await RunAsync("user add --admin Chef");
        await RunAsync("user add Bob");

        Assert.Equal((0, "Bob (user)|  films            voir  lire  télécharger|  series           voir  lire  télécharger"), await SaidAsync("user rights Bob"));
        Assert.Equal((0, "Bob (user)|  films            voir  lire  -----------|  series           ----  ----  -----------"), await SaidAsync("user rights --set films=play --set=series=none Bob"));
        Assert.Equal((0, "Bob (user)|  films            voir  ----  -----------|  series           ----  ----  -----------"), await SaidAsync("user rights Bob --set films=view"));
        Assert.Equal((0, "Bob (user)|  films            voir  lire  télécharger|  series           ----  ----  -----------"), await SaidAsync("user rights Bob --set films=all"));
        Assert.Equal((0, "Chef (admin) : un administrateur a tous les droits|  films            voir  lire  télécharger|  series           voir  lire  télécharger"), await SaidAsync("user rights Chef"));

        foreach (string wrong in new[] { "films", "films=zut", "films=" })
            Assert.Equal((1, $"« {wrong} » : attendu <bibliothèque>=all|play|view|none"), await SaidAsync($"user rights Bob --set {wrong}"));

        Assert.Equal(1, (await SaidAsync("user rights Bob --set absente=all")).Code);
    }

    [Fact]
    public async Task ABackupIsWrittenThenRestored()
    {
        string archive = Path.Combine(_folder, "copie.zip");
        Assert.StartsWith("sauvegarde impossible : pas de base à sauvegarder", (await SaidAsync("backup")).Said);
        await RunAsync("user add Alice");

        (int code, string said) = await SaidAsync("backup copie.zip");
        Assert.Equal((0, "sauvegarde écrite : copie.zip (", true), (code, said[..31], File.Exists(archive)));
        Assert.EndsWith("|Elle contient les hachés des mots de passe et la clé des sessions, sans chiffrement : garde-la comme un mot de passe.", said);

        await RunAsync("backup");
        Assert.Single(Directory.GetFiles(Path.Combine(Data, "sauvegardes"), "*.zip"));

        await RunAsync("user add Bob");
        (code, said) = await SaidAsync("restore copie.zip");
        Assert.Equal((1, true), (code, said.StartsWith("restauration refusée : une base existe déjà", StringComparison.Ordinal)));

        (code, said) = await SaidAsync("restore copie.zip --replace");
        Assert.Equal((0, 2), (code, said.Split('|').Length));
        Assert.StartsWith($"sauvegarde restaurée dans {Data} (", said);
        Assert.Contains("|l'installation d'avant est dans ", said);
        Assert.StartsWith("Alice ", Assert.Single(Lines((await RunAsync("user list")).Output)));
        Assert.StartsWith("restauration refusée : archive introuvable", (await SaidAsync("restore absente.zip")).Said);
    }

    [Fact]
    public async Task ADatabaseFromANewerHubIsReported()
    {
        await RunAsync("user add Alice");
        new Database(Path.Combine(Data, "hub.db")).Execute("UPDATE kv SET value='999' WHERE key='schema'");

        (int code, string output, string error) = await RunAsync("user list");
        Assert.Equal(0, code);
        Assert.StartsWith("Alice ", output);
        Assert.StartsWith("ATTENTION : la base est en version 999, ", error);
    }

    [Fact]
    public async Task RecommendationsAreExplained()
    {
        Libraries();
        await RunAsync("user add Alice");
        string[] said = Lines((await RunAsync("recommend Alice --day 2026-01-01")).Output);
        Assert.Equal(("Alice, le 2026-01-01 : 0 ancre(s) possible(s) (0 aimée(s), 0 terminée(s)) ; bibliothèques lisibles : films, series", $"pas assez de signal : il faut au moins {Recommender.MinimumAnchors} films ou séries aimés ou terminés."), (said[0], said[^1]));

        var db = new Database(Path.Combine(Data, "hub.db"));
        string user = db.One("SELECT id FROM users", x => x.Text("id"))!;

        foreach (int i in Enumerable.Range(10, 30))
            db.Execute("INSERT INTO items(id, lib, type, title, sort, year, count, genres, meta) VALUES(@1, 'films', 'movie', @2, @1, @4, 1, '[]', @3)", $"f{i}", $"Film {i}", i < 20 ? """{"directors": ["Éric"]}""" : "{}", i < 20 ? "1994-05" : "");

        foreach (int i in Enumerable.Range(10, 2))
            db.Execute("INSERT INTO ratings(user_id, item_id, rating, updated) VALUES(@1, @2, 'up', 1)", user, $"f{i}");

        db.Execute("INSERT INTO items(id, lib, type, title, sort, year, count, genres, meta) VALUES('seul', 'films', 'movie', 'Seul', 'seul', '', 1, '[]', '{}')");
        db.Execute("INSERT INTO entries(id, item_id, lib, rel, kind) VALUES('e', 'seul', 'films', 'x.mkv', 'video')");
        db.Execute("INSERT INTO progress(profile, entry_id, position, duration, done, updated) VALUES(@1, 'e', 0, 1, 1, 9)", user);

        said = Lines((await RunAsync("recommend Alice --limit 2 --day=2026-01-01")).Output);
        Assert.Equal(("Alice, le 2026-01-01 : 3 ancre(s) possible(s) (2 aimée(s), 1 terminée(s)) ; bibliothèques lisibles : films, series", Recommender.Settings), (said[0], said[1]));
        Assert.Contains($"Ancre « Seul » [seul] : 0 candidat(s), rayon abandonné (il en faut {Recommender.ShelfMinimum}).", said);

        int shelf = Array.FindIndex(said, x => x.StartsWith("Parce que tu as aimé « Film 1", StringComparison.Ordinal));
        Assert.Matches(@"^Parce que tu as aimé « Film 1\d » \(1994\), noté J’aime  \[f1\d\]$", said[shelf]);
        Assert.Matches(@"^   1\.  +\d+\.\d\d  « Film \d\d » \(1994\)  \[f\d\d\]$", said[shelf + 1]);
        Assert.Matches(@"^        réalisateur Éric \+\d+\.\d\d · décennie 1990 \+\d+\.\d\d$", said[shelf + 2]);
        Assert.Matches(@"^   2\. ", said[shelf + 3]);
        Assert.Matches(@"^      … et \d+ autres$", said[shelf + 5]);
    }

    /// <summary>Deux bibliothèques, reconnues à leurs dossiers.</summary>
    private void Libraries()
    {
        foreach (string name in new[] { "films", "series" })
            Directory.CreateDirectory(Path.Combine(_folder, "srv", name));
    }

    /// <summary>Le code de sortie, puis les lignes écrites, séparées par « | ».</summary>
    private async Task<(int Code, string Said)> SaidAsync(string command, string typed = Typed)
    {
        (int code, string output, string error) = await RunAsync(command, typed);

        return (code, string.Join('|', Lines(output + error)));
    }

    private static string[] Lines(string text) => text.ReplaceLineEndings("\n").Split('\n', StringSplitOptions.RemoveEmptyEntries);

    private async Task<(int Code, string Output, string Error)> RunAsync(string command, string typed = Typed)
    {
        var start = new ProcessStartInfo("dotnet") { WorkingDirectory = _folder, RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true, StandardOutputEncoding = Encoding.UTF8, StandardErrorEncoding = Encoding.UTF8 };
        start.ArgumentList.Add(Path.Combine(AppContext.BaseDirectory, "media-hub-api.dll"));

        foreach (string arg in command.Split(' '))
            start.ArgumentList.Add(arg);

        foreach (string name in start.Environment.Keys.Where(x => x.StartsWith("HUB_", StringComparison.OrdinalIgnoreCase)).ToList())
            start.Environment.Remove(name);

        start.Environment["HUB_DATA"] = Data;
        start.Environment["HUB_SRV"] = Path.Combine(_folder, "srv");

        using Process process = Process.Start(start)!;

        try
        {
            await process.StandardInput.WriteAsync(typed);
            process.StandardInput.Close();
        }
        catch (IOException)
        { }                       // une commande qui ne lit rien peut avoir fini avant l'écriture

        Task<string> output = process.StandardOutput.ReadToEndAsync(TestContext.Current.CancellationToken);
        Task<string> error = process.StandardError.ReadToEndAsync(TestContext.Current.CancellationToken);
        await process.WaitForExitAsync(TestContext.Current.CancellationToken);

        return (process.ExitCode, await output, await error);
    }
}
