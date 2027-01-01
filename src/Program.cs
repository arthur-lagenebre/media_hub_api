using MediaHub;
using MediaHub.Accounts;
using MediaHub.Backup;
using MediaHub.Books;
using MediaHub.Catalog;
using MediaHub.Cli;
using MediaHub.Contract;
using MediaHub.Data;
using MediaHub.Enrich;
using MediaHub.Http;
using MediaHub.Inbox;
using MediaHub.Jobs;
using MediaHub.Media;
using MediaHub.Playback;
using MediaHub.Playlists;
using MediaHub.Progress;
using MediaHub.Requests;
using MediaHub.Scan;
using MediaHub.Suggestions;

var config = HubConfig.FromEnvironment();

if (args is ["scan", ..])
    Environment.Exit(LibraryScan.Command(config, args[1..]));

if (HubCommands.Handles(args))
    return HubCommands.Run(config, args);

WebApplicationBuilder builder = WebApplication.CreateBuilder(args);

builder.Logging.SetMinimumLevel(LogLevel.Warning);
builder.WebHost.ConfigureKestrel(options =>
{
    options.Listen(config.Bind, config.Port);
    options.AddServerHeader = false;
    options.Limits.MaxRequestBodySize = null;             // la boîte de réception n'a pas de limite de taille ; les corps JSON sont bornés par RequestBody
    options.Limits.MinRequestBodyDataRate = null;         // un envoi lent, ou une vidéo en pause qui ne lit plus rien, ne doit pas être coupé
    options.Limits.MinResponseDataRate = null;
});

FileStream? runLock = RunLock.Hold(config.Data);          // gardé tant que le serveur tourne : une restauration le voit et refuse
var database = new Database(config.DatabasePath);
string secret;

try
{
    secret = database.Prepare(Console.Error);
}
catch (InvalidOperationException e)
{
    Console.Error.WriteLine(e.Message);

    return 1;
}

builder.Services.Configure<HostOptions>(x => x.ShutdownTimeout = TimeSpan.FromSeconds(5));          // moins que les 10 s de Docker avant d'arrêter en force : un envoi en cours est coupé ici, et son `.part` effacé
builder.Services.AddSingleton(config);
builder.Services.AddSingleton(database);
builder.Services.AddSingleton(new SessionTokens(secret, TimeProvider.System));
builder.Services.AddSingleton(new LoginThrottle(TimeProvider.System));
builder.Services.AddSingleton<PasswordVerifier>();
builder.Services.AddSingleton<AccountStore>();
builder.Services.AddSingleton<PreferenceStore>();
builder.Services.AddSingleton<ProgressStore>();
builder.Services.AddSingleton<PlaylistStore>();
builder.Services.AddSingleton<SuggestionStore>();
builder.Services.AddSingleton<DerivedCache>();
builder.Services.AddSingleton<SagaFile>();
builder.Services.AddSingleton(new Activity(TimeProvider.System));
builder.Services.AddSingleton<Streams>();
builder.Services.AddSingleton<ProbeCache>();
builder.Services.AddSingleton<Images>();
builder.Services.AddSingleton<DiscordBot>();
builder.Services.AddSingleton<JobQueue>();
builder.Services.AddSingleton<RequestStore>();
builder.Services.AddSingleton<InboxStore>();
builder.Services.AddSingleton<TmdbFinder>();
builder.Services.AddSingleton<ArtistFinder>();
builder.Services.AddApiDocument();

WebApplication app = builder.Build();

try
{
    app.Services.GetRequiredService<AccountStore>().Seed();
}
catch (InvalidOperationException e)
{
    Console.Error.WriteLine(e.Message);

    return 1;
}

app.UseMiddleware<ErrorMiddleware>();
app.UseRouting();
app.MapSession();
app.MapAccounts();
app.MapProfile();
app.MapProgress();
app.MapHome();
app.MapLibrary();
app.MapItem();
app.MapArtist();
app.MapPerson();
app.MapCorrections();
app.MapEnrich();
app.MapSagas();
app.MapPlaylists();
app.MapSuggestions();
app.MapRequests();
app.MapInbox();
app.MapPlayback();
app.MapState();
app.MapBooks();
Images.Map(app);
app.MapJobs();
DiscordBot.Map(app);
app.MapBackup();
app.MapUnknown();
app.MapApiDocument();

Console.WriteLine($"media_hub {HubInfo.Version} : http://{config.Bind}:{config.Port}");

using (Microsoft.Data.Sqlite.SqliteConnection connection = database.Open())
    foreach (MediaLibrary library in config.Libraries)
        Console.WriteLine($"  {Pad(LibraryLabels.Shown(connection, library), 12)} {Pad(library.Kind, 7)} {library.Path}" + (Directory.Exists(library.Path) ? string.Empty : "  (dossier introuvable)"));

if (config.Libraries.Count == 0)
    Console.Error.WriteLine("  aucune bibliothèque : monte tes dossiers sous HUB_SRV (Films, Series, Musique, Livres) ou décris-les dans HUB_LIBRARIES.");

if (app.Services.GetRequiredService<InboxStore>().Check() is string inboxProblem)
    Console.Error.WriteLine($"  ATTENTION : {inboxProblem}");

if (config.Ffmpeg.Length == 0)
    Console.Error.WriteLine("  ffmpeg introuvable : lecture directe uniquement (voir deploy/README.md).");

if (config.Bind.ToString() is not ("127.0.0.1" or "::1") && !app.Services.GetRequiredService<AccountStore>().Any())
    Console.Error.WriteLine("  ATTENTION : écoute sur le réseau sans compte (HUB_PASSWORD, ou media-hub-api user add).");

if (config.Password.Length > 0 && CaseFolding.Length(config.Password) < Passwords.MinLength)
    Console.Error.WriteLine($"  ATTENTION : HUB_PASSWORD fait moins de {Passwords.MinLength} caractères (accepté pour les installations d'avant, mais trop court si le hub est ouvert à Internet ; il ne sert qu'à créer le premier compte).");

if (runLock is null)
    Console.Error.WriteLine($"  ATTENTION : un autre serveur (ou une restauration) utilise déjà {config.Data} : deux serveurs sur les mêmes données s'y contredisent ; arrête l'un des deux.");

app.Lifetime.ApplicationStopped.Register(() => RunLock.Release(runLock));
Directory.CreateDirectory(Path.Combine(config.Data, "img"));            // le cache des images réduites, prêt dès le démarrage
Startup.Begin(config, database, app.Services.GetRequiredService<JobQueue>());
InboxStore inbox = app.Services.GetRequiredService<InboxStore>();
inbox.Migrate();
inbox.KeepClean();

app.Run();

return 0;

/// <summary>Le texte complété d'espaces jusqu'à `width` caractères.</summary>
static string Pad(string text, int width) => text + new string(' ', Math.Max(0, width - CaseFolding.Length(text)));
