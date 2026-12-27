using System.Globalization;
using System.Text;
using System.Text.Json.Nodes;
using MediaHub.Accounts;
using MediaHub.Backup;
using MediaHub.Catalog;
using MediaHub.Data;
using MediaHub.Http;
using MediaHub.Scan;
using Microsoft.Data.Sqlite;

namespace MediaHub.Cli;

/// <summary>Une erreur de la ligne de commande : son message part sur la sortie d'erreur, avec ce code de sortie (2 pour une commande mal écrite).</summary>
public sealed class CommandError(string message, int code = 1) : Exception(message)
{
    public int Code { get; } = code;
}

/// <summary>La ligne de commande : les comptes, la sauvegarde et la restauration, les recommandations d'un compte. Les comptes se gèrent sans le serveur, qui peut tourner pendant ce temps.</summary>
public static class HubCommands
{
    public const string Program = "media-hub-api";

    private static readonly string[] Commands = ["user", "backup", "restore", "recommend"];

    private static readonly Dictionary<string, (bool View, bool Play, bool Download)> Levels = new()
    {
        ["all"] = (true, true, true), ["play"] = (true, true, false), ["view"] = (true, false, false), ["none"] = (false, false, false)
    };

    public static bool Handles(string[] args) => args.Length > 0 && Commands.Contains(args[0]);

    public static int Run(HubConfig config, string[] args)
    {
        Console.OutputEncoding = new UTF8Encoding(false);

        if (Help(args) is string help)
        {
            Console.WriteLine(help);

            return 0;
        }

        try
        {
            switch (args[0])
            {
                case "user":
                    User(config, args[1..]);
                    break;
                case "backup":
                    Save(config, args[1..]);
                    break;
                case "restore":
                    Restore(config, args[1..]);
                    break;
                default:
                    Recommend(config, args[1..]);
                    break;
            }

            return 0;
        }
        catch (CommandError e)
        {
            Console.Error.WriteLine(e.Message);

            return e.Code;
        }
        catch (HttpError e)
        {
            Console.Error.WriteLine(e.Message);

            return 1;
        }
    }

    /// <summary>L'aide demandée par `-h` ou `--help`, avant que la commande ne touche à quoi que ce soit ; null sans cette demande, ou pour une commande inconnue.</summary>
    private static string? Help(string[] args)
    {
        int asked = Array.FindIndex(args, x => x is "-h" or "--help" or "--");

        return asked < 1 || args[asked] == "--" ? null : HelpTexts.Of(args[0] == "user" && asked > 1 ? $"user {args[1]}" : args[0]);
    }

    private static void User(HubConfig config, string[] args)
    {
        var usage = new Usage($"{Program} user", "[-h] {list,add,passwd,rm,rights} ...");

        if (args.Length == 0)
            throw usage.Error("the following arguments are required: action");

        var database = new Database(config.DatabasePath);
        Prepare(database);
        var accounts = new AccountStore(database, config, new PasswordVerifier());
        string[] rest = args[1..];

        switch (args[0])
        {
            case "list":
                NoMore(usage, rest);

                foreach (Account row in accounts.All())
                    Console.WriteLine($"{Pad(row.Name, 24)} {Pad(row.Role, 6)} {row.Id}");

                break;
            case "add":
                (string name, bool admin) = (Single(usage, usage.Of("add", "[-h] [--admin] name"), [.. rest.Where(x => x != "--admin")]), rest.Contains("--admin"));
                bool first = !accounts.Any();
                Account made = accounts.Create(name, AskPassword("Mot de passe"), admin ? "admin" : "user");
                Console.WriteLine($"compte « {made.Name} » créé ({made.Role}" + (first ? ", il reprend la progression et les playlists d'avant les comptes" : string.Empty) + ").");
                break;
            case "passwd":
                Account changed = Known(accounts, Single(usage, usage.Of("passwd", "[-h] name"), rest));
                accounts.SetPassword(changed.Id, AskPassword("Nouveau mot de passe"));
                Console.WriteLine($"mot de passe de « {changed.Name} » changé ; ses sessions ouvertes sont fermées.");
                break;
            case "rm":
                Account removed = Known(accounts, Single(usage, usage.Of("rm", "[-h] name"), rest));
                accounts.Delete(removed.Id);
                Console.WriteLine($"compte « {removed.Name} » supprimé, avec sa progression et ses playlists.");
                break;
            case "rights":
                Rights(config, accounts, usage, rest);
                break;
            default:
                throw usage.Error($"argument action: invalid choice: '{args[0]}' (choose from list, add, passwd, rm, rights)");
        }
    }

    /// <summary>Montre, ou change avec `--set bibliothèque=all|play|view|none`, ce qu'un compte voit, lit et télécharge.</summary>
    private static void Rights(HubConfig config, AccountStore accounts, Usage usage, string[] args)
    {
        Usage own = usage.Of("rights", "[-h] [--set BIBLIOTHEQUE=DROITS] name");
        List<string> names = [];
        List<string> sets = [];

        for (int i = 0; i < args.Length; i++)
            if (args[i] == "--set")
                sets.Add(i + 1 < args.Length ? args[++i] : throw own.Error("argument --set: expected one argument"));
            else if (args[i].StartsWith("--set=", StringComparison.Ordinal))
                sets.Add(args[i]["--set=".Length..]);
            else
                names.Add(args[i]);

        Account row = Known(accounts, Single(usage, own, [.. names]));
        JsonObject changes = [];

        foreach (string text in sets)
        {
            int cut = text.IndexOf('=');
            (string library, string level) = cut < 0 ? (text, string.Empty) : (text[..cut], text[(cut + 1)..]);

            if (!Levels.TryGetValue(level, out (bool View, bool Play, bool Download) wanted))
                throw new CommandError($"« {text} » : attendu <bibliothèque>=all|play|view|none");

            changes[library] = new JsonObject { ["view"] = wanted.View, ["play"] = wanted.Play, ["download"] = wanted.Download };
        }

        if (changes.Count > 0)
            accounts.SetRights(row.Id, changes);

        Dictionary<string, LibraryRights> granted = accounts.Granted(row.Id);
        Console.WriteLine($"{row.Name} ({row.Role})" + (row.IsAdmin ? " : un administrateur a tous les droits" : string.Empty));

        foreach (MediaLibrary library in config.Libraries)
        {
            LibraryRights rights = row.IsAdmin ? LibraryRights.All : granted.GetValueOrDefault(library.Id, LibraryRights.All);
            Console.WriteLine($"  {Pad(library.Id, 16)} {(rights.View ? "voir" : "----")}  {(rights.Play ? "lire" : "----")}  {(rights.Download ? "télécharger" : "-----------")}");
        }
    }

    private static void Save(HubConfig config, string[] args)
    {
        var usage = new Usage($"{Program} backup", "[-h] [archive]");

        string output = Lone(usage, args) ?? Path.Combine(config.Data, HubBackup.Backups, HubBackup.ArchiveName());
        JsonObject manifest;

        try
        {
            manifest = HubBackup.Create(config.DatabasePath, config.Data, output);
        }
        catch (Exception e) when (e is BackupError or IOException or UnauthorizedAccessException)
        {
            throw new CommandError($"sauvegarde impossible : {e.Message}");
        }

        Console.WriteLine($"sauvegarde écrite : {output} ({manifest["files"]!.AsArray().Count} fichiers, base en version {manifest["schema"]?.ToJsonString()}).");
        Console.WriteLine("Elle contient les hachés des mots de passe et la clé des sessions, sans chiffrement : garde-la comme un mot de passe.");
    }

    private static void Restore(HubConfig config, string[] args)
    {
        var usage = new Usage($"{Program} restore", "[-h] [--replace] archive");
        string archive = Single(usage, usage, [.. args.Where(x => x != "--replace")], "archive");
        (JsonNode? Schema, int Files, string? Aside) done;

        try
        {
            done = HubBackup.Restore(archive, config.DatabasePath, config.Data, args.Contains("--replace"));
        }
        catch (Exception e) when (e is BackupError or IOException or UnauthorizedAccessException)
        {
            throw new CommandError($"restauration refusée : {e.Message}");
        }

        Console.WriteLine($"sauvegarde restaurée dans {config.Data} ({done.Files} fichiers, base en version {done.Schema?.ToJsonString() ?? "None"} ; elle sera mise à jour au démarrage si besoin).");

        if (done.Aside is not null)
            Console.WriteLine($"l'installation d'avant est dans {done.Aside} : supprime ce dossier une fois le hub vérifié.");
    }

    /// <summary>Les rayons « Parce que tu as aimé » d'un compte tels que l'accueil les calcule, chaque carte avec son score détaillé. Lecture seule.</summary>
    private static void Recommend(HubConfig config, string[] args)
    {
        var usage = new Usage($"{Program} recommend", "[-h] [--limit N] [--day AAAA-MM-JJ] name");
        List<string> names = [];
        int? limit = null;
        string? day = null;

        for (int i = 0; i < args.Length; i++)
        {
            string arg = args[i];
            string? Value(string option) => arg == option ? (i + 1 < args.Length ? args[++i] : throw usage.Error($"argument {option}: expected one argument")) : arg.StartsWith(option + "=", StringComparison.Ordinal) ? arg[(option.Length + 1)..] : null;

            if (Value("--limit") is string text)
                limit = int.TryParse(text.Trim(), NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out int n) ? n >= 1 ? n : throw usage.Error("argument --limit: au moins 1") : throw usage.Error($"argument --limit: invalid card_count value: '{text}'");
            else if (Value("--day") is string date)
                day = date;
            else
                names.Add(arg);
        }

        var database = new Database(config.DatabasePath);
        Prepare(database);
        var accounts = new AccountStore(database, config, new PasswordVerifier());
        Account row = Known(accounts, Single(usage, usage, [.. names]));
        Dictionary<string, LibraryRights> granted = accounts.Granted(row.Id);
        HashSet<string> readable = [.. config.Libraries.Where(x => x.Kind is "movies" or "shows" && (row.IsAdmin || granted.GetValueOrDefault(x.Id, LibraryRights.All).Play)).Select(x => x.Id)];

        using SqliteConnection connection = database.Open();
        var opinions = connection.Query("SELECT item_id, rating, updated FROM ratings WHERE user_id=@1", x => (x.Text("item_id"), new RatedOpinion(x.Text("rating"), x.Long("updated"))), row.Id).ToDictionary();
        var progress = connection.Query("SELECT e.item_id AS item, SUM(p.done) AS seen, COUNT(*) AS touched, MAX(p.updated) AS last FROM progress p JOIN entries e ON e.id=p.entry_id WHERE p.profile=@1 AND e.kind!='audio' GROUP BY e.item_id", x => (x.Text("item"), new Touched(x.Long("seen"), x.Long("touched"), x.Long("last"))), row.Id).ToDictionary();
        var index = new RecommendationIndex(connection.Query("SELECT * FROM items WHERE type IN ('movie', 'show')", ItemRow.Read));
        day ??= Today.Iso;
        var recommender = new Recommender(index, opinions, progress, readable, row.Id, day);
        List<Candidate> possible = recommender.PossibleAnchors();
        int liked = possible.Count(x => opinions.ContainsKey(x.Row.Id));

        Console.WriteLine($"{row.Name}, le {day} : {possible.Count} ancre(s) possible(s) ({liked} aimée(s), {possible.Count - liked} terminée(s)) ; bibliothèques lisibles : {(readable.Count > 0 ? string.Join(", ", readable.Order(StringComparer.Ordinal)) : "aucune")}");
        Console.WriteLine(Recommender.Settings);

        if (possible.Count < Recommender.MinimumAnchors)
        {
            Console.WriteLine($"pas assez de signal : il faut au moins {Recommender.MinimumAnchors} films ou séries aimés ou terminés.");

            return;
        }

        foreach ((Shelf shelf, bool kept) in recommender.Attempts())
        {
            Console.WriteLine();

            if (!kept)
            {
                Console.WriteLine($"Ancre {Described(shelf.Anchor)} [{shelf.Anchor.Row.Id}] : {shelf.Cards.Count} candidat(s), rayon abandonné (il en faut {Recommender.ShelfMinimum}).");

                continue;
            }

            Console.WriteLine($"Parce que tu as aimé {Described(shelf.Anchor)}, {(opinions.ContainsKey(shelf.Anchor.Row.Id) ? "noté J’aime" : "terminé sans avis")}  [{shelf.Anchor.Row.Id}]");
            List<(Candidate Title, List<Reason> Why)> shown = limit is int most ? [.. shelf.Cards.Take(most)] : shelf.Cards;

            for (int n = 0; n < shown.Count; n++)
            {
                Candidate title = shown[n].Title;
                (double score, List<(double Weight, string Kind, string Text)> common, double bonus, double malus) = recommender.Breakdown(shelf.Anchor, title);
                List<string> parts = [.. common.Select(x => $"{Recommender.Label(x.Kind)} {x.Text} {Signed(x.Weight)}")];

                if (bonus != 0)
                    parts.Add($"note TMDB {title.Vote?.ToString("G6", CultureInfo.InvariantCulture)} {Signed(bonus)}");

                if (malus != 0)
                    parts.Add($"ressemble à ce que {row.Name} n'aime pas {Signed(-malus)}");

                Console.WriteLine($"  {(n + 1).ToString(CultureInfo.InvariantCulture),2}. {score.ToString("F2", CultureInfo.InvariantCulture),6}  {Described(title)}  [{title.Row.Id}]");
                Console.WriteLine($"        {string.Join(" · ", parts)}");
            }

            if (shelf.Cards.Count > shown.Count)
                Console.WriteLine($"      … et {shelf.Cards.Count - shown.Count} autres");
        }
    }

    private static string Described(Candidate title) => $"« {title.Row.Title} »" + (Head(title.Row.Year) is { Length: > 0 } year ? $" ({year})" : string.Empty);

    /// <summary>Les quatre premiers caractères d'un texte, comptés en points de code.</summary>
    private static string Head(string text) => string.Concat(text.EnumerateRunes().Take(4));

    private static string Signed(double value) => (value >= 0 || double.IsNaN(value) ? "+" : string.Empty) + value.ToString("F2", CultureInfo.InvariantCulture);

    /// <summary>Le texte complété d'espaces jusqu'à `width` caractères, comptés en points de code.</summary>
    private static string Pad(string text, int width) => text + new string(' ', Math.Max(0, width - CaseFolding.Length(text)));

    private static void Prepare(Database database)
    {
        try
        {
            database.Prepare(Console.Error);
        }
        catch (InvalidOperationException e)
        {
            throw new CommandError(e.Message);
        }
    }

    /// <summary>Le compte de ce nom, à la casse et aux espaces près.</summary>
    private static Account Known(AccountStore accounts, string name)
    {
        string wanted = ScanText.CaseFold(CaseFolding.Squeeze(name));

        return (wanted.Length > 0 ? accounts.All().FirstOrDefault(x => ScanText.CaseFold(x.Name) == wanted) : null) ?? throw new CommandError($"compte inconnu : {name}");
    }

    /// <summary>Le seul nom attendu : son absence se dit dans l'usage de la sous-commande, un argument de trop dans celui de la commande.</summary>
    private static string Single(Usage usage, Usage own, string[] args, string wanted = "name") => Lone(usage, args, own, wanted)!;

    /// <summary>Le seul argument attendu, ou null s'il manque sans être exigé (`wanted`). Une option inconnue n'est jamais prise pour lui, sauf après `--`.</summary>
    private static string? Lone(Usage usage, string[] args, Usage? own = null, string? wanted = null)
    {
        int cut = Array.IndexOf(args, "--");
        int options = cut < 0 ? args.Length : cut;
        List<string> given = [.. args.Where((_, i) => i != cut)];
        int at = Enumerable.Range(0, given.Count).FirstOrDefault(x => x >= options || !IsOption(given[x]), -1);

        if (at < 0 && wanted is not null)
            throw (own ?? usage).Error($"the following arguments are required: {wanted}");

        string? found = at < 0 ? null : given[at];

        if (at >= 0)
            given.RemoveAt(at);

        return given.Count == 0 ? found : throw usage.Error($"unrecognized arguments: {string.Join(' ', given)}");
    }

    /// <summary>Un argument qui s'écrit comme une option ; « - » seul, un nombre négatif ou un texte avec une espace n'en sont pas.</summary>
    private static bool IsOption(string text) => text.Length > 1 && text[0] == '-' && !text.Contains(' ') && !double.TryParse(text, NumberStyles.AllowLeadingSign | NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out _);

    private static void NoMore(Usage usage, string[] args)
    {
        if (args.Length > 0)
            throw usage.Error($"unrecognized arguments: {string.Join(' ', args)}");
    }

    /// <summary>Une commande et la forme de ses arguments : une erreur s'écrit sous son usage, comme le hub Python l'écrit, et sort avec le code 2.</summary>
    private sealed record Usage(string Program, string Form)
    {
        public Usage Of(string action, string form) => new($"{Program} {action}", form);

        public CommandError Error(string message) => new($"usage: {Program} {Form}{Environment.NewLine}{Program}: error: {message}", 2);
    }

    /// <summary>Le mot de passe, saisi deux fois : au clavier sans écho, ou une ligne de l'entrée standard par saisie quand elle vient d'un tube.</summary>
    private static string AskPassword(string label)
    {
        string first = ReadSecret($"{label} : ");

        return first == ReadSecret("Encore une fois : ") ? first : throw new CommandError("les deux saisies ne correspondent pas.");
    }

    private const char EndOfInput = '\x04';
    private const char EraseLine = '\x15';
    private const char EraseWord = '\x17';

    private static string ReadSecret(string prompt)
    {
        if (Console.IsInputRedirected)
            return Console.In.ReadLine() ?? string.Empty;

        Console.Error.Write(prompt);
        var typed = new StringBuilder();

        for (ConsoleKeyInfo key = Console.ReadKey(true); key.Key != ConsoleKey.Enter; key = Console.ReadKey(true))
            if (key.Key == ConsoleKey.Backspace)
                typed.Length = Math.Max(0, typed.Length - (typed.Length > 1 && char.IsLowSurrogate(typed[^1]) ? 2 : 1));
            else if (!OperatingSystem.IsWindows() && key.KeyChar is EraseLine or EraseWord or EndOfInput)
                Edit(typed, key.KeyChar);
            else if (key.KeyChar != '\0')
                typed.Append(key.KeyChar);

        Console.Error.WriteLine();

        return typed.ToString();
    }

    /// <summary>Ce que le terminal fait lui-même pour getpass hors Windows, et que ReadKey remet comme un caractère : Ctrl+U efface la ligne, Ctrl+W le dernier mot, Ctrl+D abandonne une saisie vide.
    /// Gardé dans le mot de passe, il le rendrait impossible à retaper.</summary>
    private static void Edit(StringBuilder typed, char control)
    {
        if (control == EraseLine)
            typed.Clear();
        else if (control == EraseWord)
        {
            bool word = false;

            while (typed.Length > 0 && (!word || char.IsLetterOrDigit(typed[^1]) || typed[^1] == '_'))
            {
                word |= char.IsLetterOrDigit(typed[^1]) || typed[^1] == '_';
                typed.Length--;
            }
        }
        else if (typed.Length == 0)
        {
            Console.Error.WriteLine();

            throw new CommandError("saisie abandonnée.");
        }
    }
}
