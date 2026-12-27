namespace MediaHub.Http;

/// <summary>Traduit les exceptions en réponses JSON, sans les chemins du serveur ; le détail d'une erreur interne reste au journal.</summary>
public sealed class ErrorMiddleware(RequestDelegate next, HubConfig config, ILogger<ErrorMiddleware> logger)
{
    private readonly string[] _roots = ServerPaths(config);

    public async Task InvokeAsync(HttpContext context)
    {
        try
        {
            await next(context);
        }
        catch (Requests.RepliedError e) when (!context.Response.HasStarted)
        {
            await Reply.Json(e.Reply, e.Status).ExecuteAsync(context);
            await UnreadBody.LetTheReplyArriveAsync(context);
        }
        catch (HttpError e) when (!context.Response.HasStarted)
        {
            if (e.Status == 500 || e.Status > 501)
                logger.LogWarning("{Status} {Method} {Path} : {Message}", e.Status, context.Request.Method, context.Request.Path, Scrub(e.Message));

            await Reply.Error(e.Status, Scrub(e.Message)).ExecuteAsync(context);
            await UnreadBody.LetTheReplyArriveAsync(context);
        }
        catch (Exception) when (context.RequestAborted.IsCancellationRequested)
        { }
        catch (Exception e) when (!context.Response.HasStarted)
        {
            logger.LogError(e, "Erreur interne sur {Method} {Path}", context.Request.Method, context.Request.Path);
            await Reply.Error(500, "erreur interne").ExecuteAsync(context);
            await UnreadBody.LetTheReplyArriveAsync(context);
        }
    }

    /// <summary>Le message sans les dossiers des bibliothèques, de HUB_DATA, de la boîte de réception ni de media_library : la réponse part à n'importe quel compte connecté.</summary>
    public string Scrub(string text)
    {
        foreach (string root in _roots)
            text = text.Replace(root, "…", StringComparison.Ordinal);

        return text;
    }

    /// <summary>Chaque dossier sous ses écritures possibles (telle quelle, absolue, à barres obliques, antislashs doublés), le plus long d'abord : un dossier peut en contenir un autre.</summary>
    private static string[] ServerPaths(HubConfig config)
    {
        IEnumerable<string> roots = config.Libraries.Select(x => x.Path).Append(config.Data).Append(config.Inbox).Concat(config.Repo is null ? [] : [config.Repo]).Where(x => x.Length > 0);
        HashSet<string> forms = [.. roots.SelectMany(x => new[] { Path.TrimEndingDirectorySeparator(x), Path.TrimEndingDirectorySeparator(Path.GetFullPath(x)) }).SelectMany(x => new[] { x, x.Replace('\\', '/') }).Where(x => x.Length > 3)];
        forms.UnionWith([.. forms.Where(x => x.Contains('\\')).Select(x => x.Replace("\\", "\\\\"))]);

        return [.. forms.OrderByDescending(x => x.Length)];
    }
}
