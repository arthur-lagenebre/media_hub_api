using MediaHub.Data;
using Microsoft.Data.Sqlite;

namespace MediaHub.Jobs;

/// <summary>Ce que le serveur lance en démarrant : le premier scan des bibliothèques jamais scannées, l'analyse des vidéos restée à faire, le rescan périodique.</summary>
public static class Startup
{
    public static void Begin(HubConfig config, Database db, JobQueue jobs)
    {
        FirstScan(config, db, jobs);
        jobs.ProbePending();
        Autoscan(config, jobs);
    }

    /// <summary>Une bibliothèque jamais scannée l'est au démarrage : sans ça, le site s'ouvre sur du vide.</summary>
    private static void FirstScan(HubConfig config, Database db, JobQueue jobs)
    {
        using SqliteConnection connection = db.Open();

        foreach (MediaLibrary library in config.Libraries.Where(x => connection.GetValue($"scanned:{x.Id}") is null))
            jobs.Scan(library);
    }

    /// <summary>Toutes les HUB_AUTOSCAN_HOURS heures, un scan de tout, sauf si une autre tâche que l'analyse des vidéos tourne ou attend.</summary>
    private static void Autoscan(HubConfig config, JobQueue jobs)
    {
        if (config.AutoscanHours is not > 0)          // « nan » compris
            return;

        new Thread(() =>
        {
            while (true)
            {
                foreach (TimeSpan pause in Pauses(config.AutoscanHours))
                    Thread.Sleep(pause);

                if (!jobs.Blocking())
                    jobs.ScanAll();
            }
        }) { Name = "autoscan", IsBackground = true }.Start();
    }

    /// <summary>Cette attente, en morceaux d'un jour au plus : Thread.Sleep refuse plus de 24 jours. Sans fin pour « inf ».</summary>
    public static IEnumerable<TimeSpan> Pauses(double hours)
    {
        for (double left = hours; left > 0; left -= 24)
            yield return TimeSpan.FromHours(Math.Min(left, 24));
    }
}
