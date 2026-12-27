using System.IO.Compression;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using MediaHub.Catalog;
using MediaHub.Contract;
using MediaHub.Data;
using MediaHub.Http;
using MediaHub.Media;
using MediaHub.Playback;
using Microsoft.AspNetCore.Http.Features;

namespace MediaHub.Books;

/// <summary>Lire un livre : ce qu'il faut au liseuse (pages d'un .cbz, chapitres et sommaire d'un .epub), puis chaque page ou fichier, servi depuis l'archive.</summary>
public static partial class BookEndpoints
{
    // Le contenu d'un livre est celui d'un tiers : pas de script, pas de requête vers l'extérieur.
    private const string Policy = "default-src 'self' data: blob:; script-src 'none'; style-src 'self' 'unsafe-inline'; img-src 'self' data:; font-src 'self' data:; object-src 'none'; connect-src 'none'; form-action 'none'; base-uri 'none'";

    public static void MapBooks(this IEndpointRouteBuilder routes)
    {
        routes.MapMethods(@"/api/book/{id:regex(^\w+$)}", ["GET", "HEAD"], Book)
              .Describe("De quoi lire un livre : pages, ou chapitres et sommaire")
              .Gives<BookView>()
              .Refuses(400, 403, 404, 422);

        routes.MapMethods(@"/book/{id:regex(^\w+$)}/page/{number:regex(^\d+$)}", ["GET", "HEAD"], PageAsync)
              .Describe("Une page d'un cbz, numérotée à partir de 0")
              .GivesFile("image/*")
              .Refuses(403, 404);

        routes.MapMethods(@"/book/{id:regex(^\w+$)}/epub/{**member}", ["GET", "HEAD"], MemberAsync)
              .Describe("Un fichier d'un epub")
              .GivesFile("*/*")
              .Refuses(403, 404);
    }

    private static IResult Book(CatalogSession catalog, string id)
    {
        EntryRow entry = MediaFiles.Entry(catalog.Connection, catalog.Caller, id, "play");

        if (entry.Kind != "book")
            throw new HttpError(400, "ce fichier n'est pas un livre");

        string path = MediaFiles.PathOf(catalog.Config, entry);
        string format = entry.Meta.Text("format");
        ProgressRow? progress = catalog.Connection.One("SELECT * FROM progress WHERE profile=@1 AND entry_id=@2", ProgressRow.Read, catalog.Caller.Id, entry.Id);
        var book = new JsonObject { ["id"] = entry.Id, ["item"] = entry.ItemId, ["title"] = entry.Title, ["format"] = format, ["position"] = progress is { Done: false } ? progress.Position : 0, ["next"] = null, ["file"] = Urls.EntryFile(entry.Id) };

        try
        {
            if (format == "cbz")
            {
                using (ZipArchive archive = BookFiles.Open(path))
                    book["pages"] = BookFiles.Pages(archive).Count;

                book["page_url"] = $"/book/{entry.Id}/page/{{n}}";          // `{n}` : le numéro de page, à partir de 0
                ItemRow item = catalog.Connection.One("SELECT * FROM items WHERE id=@1", ItemRow.Read, entry.ItemId) ?? throw new HttpError(404, "élément inconnu");
                book["rtl"] = BookFiles.ReadsRightToLeft(entry.Info.Get("Manga").IsSet() ? entry.Info.Get("Manga").Loose() : string.Empty, item.Meta.Text("section"));
            }
            else if (format == "epub")
            {
                EpubBook epub = BookFiles.Epub(path);
                book["chapters"] = new JsonArray([.. epub.Spine.Select(x => JsonValue.Create($"/book/{entry.Id}/epub/{x}"))]);
                book["toc"] = epub.Toc;
            }
            else
            {
                book["readable"] = false;
            }
        }
        catch (BookError e)
        {
            throw new HttpError(422, e.Message);
        }

        List<EntryRow> siblings = catalog.Entries(entry.ItemId);
        int index = siblings.FindIndex(x => x.Id == entry.Id);

        if (index >= 0 && index + 1 < siblings.Count)
            book["next"] = new JsonObject { ["id"] = siblings[index + 1].Id, ["title"] = siblings[index + 1].Title };

        return Reply.Json(book);
    }

    private static Task PageAsync(HttpContext context, CatalogSession catalog, string id, string number)
    {
        EntryRow entry = MediaFiles.Entry(catalog.Connection, catalog.Caller, id, "play");
        string path = MediaFiles.PathOf(catalog.Config, entry);
        byte[] data;

        try
        {
            using ZipArchive archive = BookFiles.Open(path);
            List<ZipArchiveEntry> pages = BookFiles.Pages(archive);
            int page = number.Length <= 9 && int.TryParse(number, out int parsed) ? parsed : int.MaxValue;

            data = page < pages.Count ? BookFiles.Read(pages[page], "page") : throw new BookError("page inexistante");
        }
        catch (BookError e)
        {
            throw new HttpError(404, e.Message);
        }

        return MediaFiles.SendBodyAsync(context, data, Images.Sniff(data), 200, new Dictionary<string, string> { ["Cache-Control"] = "private, max-age=86400" });
    }

    private static Task MemberAsync(HttpContext context, CatalogSession catalog, string id)
    {
        // Le nom part de l'adresse telle qu'elle est arrivée, décodée deux fois comme le hub l'a toujours fait : une fois pour le chemin, une fois pour le fichier de l'archive.
        string target = context.Features.GetRequiredFeature<IHttpRequestFeature>().RawTarget;
        int cut = target.IndexOfAny(['?', '#']);

        if (MemberRoute().Match(BookFiles.Unquote(cut < 0 ? target : target[..cut])) is not { Success: true } found || found.Groups[1].Value != id)
            throw new HttpError(404, "introuvable");

        EntryRow entry = MediaFiles.Entry(catalog.Connection, catalog.Caller, id, "play");
        string path = MediaFiles.PathOf(catalog.Config, entry);
        (byte[] data, string mime) member;

        try
        {
            member = BookFiles.EpubMember(path, found.Groups[2].Value);
        }
        catch (BookError e)
        {
            throw new HttpError(404, e.Message);
        }

        return MediaFiles.SendBodyAsync(context, member.data, EpubMime(member.data, member.mime), 200, new Dictionary<string, string> { ["Cache-Control"] = "private, max-age=86400", ["Content-Security-Policy"] = Policy });
    }

    /// <summary>Le type d'un fichier de l'epub : le XML bien formé se sert en XHTML, le reste en HTML ; l'encodage est dit pour tout ce qui est du texte.</summary>
    public static string EpubMime(byte[] data, string mime)
    {
        if (mime is "application/xhtml+xml" or "text/html" or "image/svg+xml" || data.AsSpan().StartsWith("<?xml"u8))
            mime = mime != "image/svg+xml" && BookFiles.IsValidXml(data) ? "application/xhtml+xml" : mime != "image/svg+xml" ? "text/html" : mime;

        return mime.StartsWith("text/", StringComparison.Ordinal) || mime.EndsWith("xml", StringComparison.Ordinal) || mime.EndsWith("css", StringComparison.Ordinal) ? mime + "; charset=utf-8" : mime;
    }

    [GeneratedRegex(@"\A/book/(\w+)/epub/(.+)\z")]
    private static partial Regex MemberRoute();
}
