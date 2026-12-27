using System.Collections.Concurrent;
using System.Text.Json;
using System.Text.Json.Nodes;
using MediaHub.Data;
using MediaHub.Http;
using MediaHub.Playback;

namespace MediaHub.Jobs;

/// <summary>Une vidéo à sonder : sa ligne et son chemin sur le disque.</summary>
public sealed record Unprobed(string Id, string Library, string Rel, long Size, long Mtime, string Path);

/// <summary>L'analyse des vidéos (ffprobe) qui ne l'ont pas encore été, ou par une version plus ancienne : la fiche en tire qualité d'image et langues sans attendre la première lecture.</summary>
public static class VideoProbes
{
    // À sonder : pas de résumé, un résumé illisible, ou d'une version plus ancienne. CASE : json_type et json_extract lèvent une erreur sur un texte qui n'est pas du JSON, et seul CASE garantit qu'ils ne le voient pas.
    private const string UnprobedSql = "SELECT id, lib, rel, size, mtime FROM entries WHERE kind='video' AND CASE WHEN json_valid(probe) THEN json_type(probe, '$.probe_version') IS NOT 'integer' OR json_extract(probe, '$.probe_version') < @1 ELSE 1 END ORDER BY lib, rel";

    /// <summary>Les vidéos des bibliothèques configurées à sonder, sans celles que ffprobe n'a pas su lire telles qu'elles sont.</summary>
    public static List<Unprobed> Unprobed(HubConfig config, Database db, ConcurrentDictionary<(string Id, long Size, long Mtime), bool> unreadable)
    {
        var libraries = config.Libraries.GroupBy(x => x.Id).ToDictionary(x => x.Key, x => x.Last());

        return [.. db.Query(UnprobedSql, x => (Id: x.Text("id"), Library: x.Text("lib"), Rel: x.Text("rel"), Size: x.Long("size"), Mtime: x.Long("mtime")), Probe.Version)
                     .Where(x => libraries.ContainsKey(x.Library) && !unreadable.ContainsKey((x.Id, x.Size, x.Mtime)))
                     .Select(x => new Unprobed(x.Id, x.Library, x.Rel, x.Size, x.Mtime, Path.Combine(libraries[x.Library].Path, x.Rel)))];
    }

    /// <summary>Sonde une à une ; rend {probed, failed, left, interrupted}. Un fichier illisible est dit au journal et noté s'il existe ; `stop()`, demandé avant chaque fichier, arrête là.</summary>
    public static JsonObject Run(HubConfig config, Database db, Action<string> log, ConcurrentDictionary<(string Id, long Size, long Mtime), bool> unreadable, Func<bool> stop)
    {
        List<Unprobed> todo = Unprobed(config, db, unreadable);

        if (todo.Count == 0)
        {
            log("Aucune vidéo à analyser.");

            return Result(0, 0, 0, false);
        }

        if (config.Ffprobe.Length == 0)
        {
            log("ffprobe est introuvable : les vidéos ne sont pas analysées (installe ffmpeg sur le serveur, voir deploy/README.md).");

            return Result(0, 0, todo.Count, false);
        }

        log($"{todo.Count} vidéo(s) à analyser.");
        int probed = 0, failed = 0;

        foreach (Unprobed video in todo)
        {
            if (stop())
            {
                int left = todo.Count - probed - failed;
                log($"Interrompue : {probed} vidéo(s) analysée(s), il en reste {left} ; la suite après la tâche qui attend.");

                return Result(probed, failed, left, true);
            }

            if (ProbeOne(config.Ffprobe, db, video, log))
                probed++;
            else
            {
                if (File.Exists(video.Path) || Directory.Exists(video.Path))
                    unreadable[(video.Id, video.Size, video.Mtime)] = true;

                failed++;
            }
        }

        log($"{probed} vidéo(s) analysée(s)" + (failed > 0 ? $", {failed} illisible(s)." : "."));

        return Result(probed, failed, 0, false);
    }

    /// <summary>Sonde un fichier et garde son résumé ; faux (et une ligne au journal) si ffprobe ne sait pas le lire : le résumé déjà gardé reste tel quel.</summary>
    private static bool ProbeOne(string ffprobe, Database db, Unprobed video, Action<string> log)
    {
        try
        {
            db.SetProbe(video.Id, Probe.RunAsync(ffprobe, video.Path, CancellationToken.None).GetAwaiter().GetResult());

            return true;
        }
        catch (Exception e) when (e is HttpError or JsonException or FormatException)
        {
            log($"  illisible : {video.Rel} : {e.Message}");

            return false;
        }
    }

    private static JsonObject Result(int probed, int failed, int left, bool interrupted) => new() { ["probed"] = probed, ["failed"] = failed, ["left"] = left, ["interrupted"] = interrupted };
}
