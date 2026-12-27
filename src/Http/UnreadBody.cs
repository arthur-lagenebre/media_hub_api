namespace MediaHub.Http;

/// <summary>Un envoi refusé de la boîte de réception dont le corps n'est pas lu en entier : la réponse part, puis le reste du corps est lu et jeté, borné, avant que la connexion se coupe, comme `let_the_reply_arrive` du hub Python.</summary>
public static class UnreadBody
{
    private const string Key = "inbox-unread-body";
    private static readonly TimeSpan Seconds = TimeSpan.FromSeconds(5);
    private const long Bytes = 64L << 20;

    /// <summary>La réponse d'erreur qui suivra fermera la connexion : le corps non lu ne peut pas coller à la requête suivante.</summary>
    public static void Mark(HttpContext context)
    {
        context.Items[Key] = true;
        context.Response.Headers.Connection = "close";
    }

    /// <summary>Après la réponse d'erreur : la termine, puis lit et jette ce que le client envoie encore, 5 secondes et 64 Mo au plus. Fermer une socket qui a des octets non lus enverrait un RST, qui peut effacer la réponse déjà écrite (le navigateur verrait une erreur réseau au lieu du 507), et un navigateur qui ne la voit pas renvoie le fichier.</summary>
    public static async Task LetTheReplyArriveAsync(HttpContext context)
    {
        if (!context.Items.ContainsKey(Key))
            return;

        using CancellationTokenSource deadline = new(Seconds);
        byte[] buffer = new byte[1 << 20];
        long left = Bytes;

        try
        {
            await context.Response.CompleteAsync();

            while (left > 0)
            {
                int read = await context.Request.Body.ReadAsync(buffer.AsMemory(0, (int)Math.Min(buffer.Length, left)), deadline.Token);

                if (read == 0)
                    return;          // tout le corps est lu : la connexion se ferme d'elle-même (`Connection: close`)

                left -= read;
            }
        }
        catch (Exception e) when (e is OperationCanceledException or IOException or BadHttpRequestException or InvalidOperationException)
        { }

        context.Abort();          // une borne atteinte, ou le client parti : la connexion se coupe, sans que Kestrel tente de lire le reste à son tour
    }
}
