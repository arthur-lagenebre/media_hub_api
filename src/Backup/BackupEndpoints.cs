using MediaHub.Accounts;
using MediaHub.Contract;
using MediaHub.Http;
using MediaHub.Playback;

namespace MediaHub.Backup;

/// <summary>GET /api/backup : une sauvegarde des données du hub en pièce jointe, construite dans un dossier temporaire de HUB_DATA et effacée une fois envoyée.</summary>
public static class BackupEndpoints
{
    public static void MapBackup(this IEndpointRouteBuilder routes)
    {
        routes.MapMethods("/api/backup", ["GET", "HEAD"], async (HttpContext context, AdminCaller caller, HubConfig config, Activity activity) =>
        {
            string work = Path.Combine(config.Data, ".sauvegarde-" + Guid.NewGuid().ToString("N")[..8]);
            Directory.CreateDirectory(work);

            try
            {
                string name = HubBackup.ArchiveName();
                string archive = Path.Combine(work, name);
                using Activity.Transfer sent = activity.Open(MediaFiles.Source(context, caller), "backup", "backup", name, string.Empty, false);         // dès la construction de l'archive : relancer le serveur l'interromprait

                try
                {
                    HubBackup.Create(config.DatabasePath, config.Data, archive);
                }
                catch (Exception e) when (e is BackupError or IOException or UnauthorizedAccessException)
                {
                    throw new HttpError(500, $"sauvegarde impossible : {e.Message}");
                }

                Dictionary<string, string> headers = new() { ["Content-Disposition"] = "attachment; filename*=UTF-8''" + Uri.EscapeDataString(name), ["X-Content-Type-Options"] = "nosniff", ["Cache-Control"] = "private, no-store" };
                await MediaFiles.SendAsync(context, archive, headers, () => sent, null, "application/zip");
            }
            finally
            {
                try
                {
                    Directory.Delete(work, true);
                }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException)
                { }
            }
        })
              .Describe("Télécharger une sauvegarde des données du serveur", "Pas chiffrée : elle contient les hachés des mots de passe et la clé des sessions.")
              .GivesRanges("application/zip")
              .Refuses(500);
    }
}
