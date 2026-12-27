using System.Globalization;
using System.IO.Compression;
using System.Numerics;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using System.Xml;
using MediaHub.Data;

namespace MediaHub.Books;

/// <summary>Livre illisible : l'archive, un fichier qu'elle contient, ou ce qu'on y cherchait.</summary>
public sealed class BookError(string message) : Exception(message);

/// <summary>L'ordre de lecture d'un epub : le dossier de son .opf, ses chapitres (chemins dans l'archive) et son sommaire.</summary>
public sealed record EpubBook(string Root, IReadOnlyList<string> Spine, JsonArray Toc);

/// <summary>Lire un livre sans rien extraire sur le disque : les pages d'un .cbz, les chapitres et le sommaire d'un .epub, leurs couvertures.</summary>
public static partial class BookFiles
{
    public const string Opf = "http://www.idpf.org/2007/opf";
    private const string Container = "urn:oasis:names:tc:opendocument:xmlns:container";
    private const string OpsType = "{http://www.idpf.org/2007/ops}type";
    private const string NcxMediaType = "application/x-dtbncx+xml";
    private const int MaxTocBytes = 8 * 1024 * 1024;
    private const int MaxTocElements = 200_000;            // la taille seule ne borne pas la mémoire : 8 Mio de <a/> font 2 millions d'éléments
    private const int MaxTocEntries = 5000;
    private const int MaxTocDepth = 10;
    private const int MaxTocTitle = 200;

    public static readonly string[] ImageExtensions = [".jpg", ".jpeg", ".png", ".webp", ".gif", ".bmp"];

    static BookFiles() => Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);

    /// <summary>L'archive du fichier, ou BookError. Un nom d'entrée sans le drapeau UTF-8 se lit en CP437, comme le veut le format.</summary>
    public static ZipArchive Open(string path)
    {
        FileStream? file = null;

        try
        {
            file = File.OpenRead(path);

            var archive = new ZipArchive(file, ZipArchiveMode.Read, false, Encoding.GetEncoding(437));
            _ = archive.Entries;          // l'index n'est lu qu'au premier accès : abîmé, il se dit ici

            return archive;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            file?.Dispose();          // ZipArchive ne ferme pas un fichier qui n'est pas une archive

            throw new BookError($"archive illisible : {Reason(e, path)}");
        }
    }

    /// <summary>Les octets d'une entrée, ou BookError qui dit ce qu'on cherchait à lire.</summary>
    public static byte[] Read(ZipArchiveEntry entry, string what, int limit = int.MaxValue)
    {
        try
        {
            using Stream source = entry.Open();
            using var copy = new MemoryStream();
            byte[] buffer = new byte[81920];
            int read;

            while (copy.Length < limit && (read = source.Read(buffer, 0, (int)Math.Min(buffer.Length, limit - copy.Length))) > 0)
                copy.Write(buffer, 0, read);

            return copy.ToArray();
        }
        catch (Exception e) when (e is IOException or InvalidDataException or NotSupportedException)
        {
            throw new BookError($"{what} illisible : {e.Message}");
        }
    }

    /// <summary>L'entrée de ce nom exact (la dernière s'il y en a plusieurs), ou null.</summary>
    public static ZipArchiveEntry? Entry(ZipArchive archive, string name) => archive.Entries.LastOrDefault(x => x.FullName == name);

    /// <summary>Les pages d'une archive dans l'ordre de lecture (tri naturel, sans tenir compte de la casse) ; ni les dossiers, ni les fichiers cachés, ni les résidus de macOS.</summary>
    public static List<ZipArchiveEntry> Pages(ZipArchive archive)
    {
        List<ZipArchiveEntry> pages = [.. archive.Entries.Where(x => !x.FullName.EndsWith('/') && !x.FullName.StartsWith("__MACOSX/", StringComparison.Ordinal) && !x.FullName[(x.FullName.LastIndexOf('/') + 1)..].StartsWith('.') && ImageExtensions.Any(y => x.FullName.ToLowerInvariant().EndsWith(y, StringComparison.Ordinal)))];

        return [.. pages.Select(x => (Entry: x, Key: NaturalKey(x.FullName))).OrderBy(x => x.Key, NaturalComparer.Instance).Select(x => x.Entry)];
    }

    /// <summary>Le sens de lecture d'un tome : le champ Manga de sa fiche (YesAndRightToLeft : de droite à gauche ; Yes et No : non), sinon la section « Manga » de la série.</summary>
    public static bool ReadsRightToLeft(string manga, string section)
    {
        string field = CaseFolding.Fold(manga.Trim());

        return field is "yesandrighttoleft" or "yes" or "no" ? field == "yesandrighttoleft" : section == "Manga";
    }

    /// <summary>L'arbre de l'.opf et son chemin dans l'archive ; BookError sans .opf lisible.</summary>
    public static (Markup Root, string Path) OpfRoot(ZipArchive archive)
    {
        try
        {
            ZipArchiveEntry container = Entry(archive, "META-INF/container.xml") ?? throw new BookError("container.xml illisible : \"There is no item named 'META-INF/container.xml' in the archive\"");
            var found = Markup.Parse(Read(container, "container.xml"));
            string path = found.Descendants().Skip(1).FirstOrDefault(x => x.Space == Container && x.Local == "rootfile")?["full-path"] ?? throw new BookError("'NoneType' object has no attribute 'get'");
            ZipArchiveEntry opf = Entry(archive, path) ?? throw new BookError($".opf illisible : \"There is no item named '{path}' in the archive\"");

            return (Markup.Parse(Read(opf, ".opf")), path);
        }
        catch (Exception e) when (e is BookError or XmlException)
        {
            throw new BookError($"epub sans .opf lisible : {e.Message}");
        }
    }

    /// <summary>Les chapitres et le sommaire d'un epub, en une seule ouverture ; BookError si l'.opf est illisible, jamais à cause du sommaire.</summary>
    public static EpubBook Epub(string path)
    {
        using ZipArchive archive = Open(path);
        (Markup root, string opfPath) = OpfRoot(archive);
        string folder = DirName(opfPath);
        Dictionary<string, string?> hrefs = [];

        foreach (Markup item in root.Child("manifest", Opf)?.Children ?? [])
            hrefs[item["id"] ?? string.Empty] = item["href"];

        List<string> chapters = [];

        foreach (Markup reference in root.Child("spine", Opf)?.Children ?? [])
            if (hrefs.GetValueOrDefault(reference["idref"] ?? string.Empty) is { Length: > 0 } href && reference["linear"] != "no")
                chapters.Add(MemberPath(folder, href));

        return new EpubBook(folder, chapters, Toc(archive, root, folder, chapters));
    }

    /// <summary>(octets, type) d'un fichier de l'epub ; BookError s'il n'y est pas ou si le chemin sort de l'archive.</summary>
    public static (byte[] Data, string Mime) EpubMember(string path, string name)
    {
        name = NormPath(Unquote(name)).TrimStart('/');

        if (name.StartsWith("..", StringComparison.Ordinal))
            throw new BookError("chemin refusé");

        using ZipArchive archive = Open(path);
        ZipArchiveEntry entry = Entry(archive, name) ?? throw new BookError("fichier absent de l'epub");

        return (Read(entry, name), Media.MediaTypes.Guess(name) ?? "application/octet-stream");
    }

    /// <summary>Le document est-il du XML bien formé ?</summary>
    public static bool IsValidXml(byte[] data)
    {
        try
        {
            Markup.Parse(data);

            return true;
        }
        catch (XmlException)
        {
            return false;
        }
    }

    /// <summary>La couverture d'un .epub : ce que l'.opf déclare (EPUB 3 cover-image, Calibre cover), puis une image du manifeste nommée cover ; null s'il n'en déclare pas.</summary>
    public static byte[]? EpubCover(string path)
    {
        using ZipArchive archive = Open(path);
        (Markup root, string opfPath) = OpfRoot(archive);
        List<Markup> items = [.. root.Child("manifest", Opf)?.Children ?? []];
        Dictionary<string, Markup> byId = [];

        foreach (Markup item in items)
            byId[item["id"] ?? string.Empty] = item;

        List<Markup> candidates = [.. items.Where(x => (x["properties"] ?? string.Empty).Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries).Contains("cover-image"))];

        if (root.Child("metadata", Opf) is Markup metadata && MetaContent(metadata, "cover") is string declared && byId.TryGetValue(declared, out Markup? named))
            candidates.Add(named);

        candidates.AddRange(items.Where(x => (x["id"] ?? string.Empty).ToLowerInvariant() is "cover" or "cover-image" or "coverimage"));

        foreach (Markup item in candidates)
        {
            string href = item["href"] ?? string.Empty;

            if (!ImageExtensions.Any(x => href.ToLowerInvariant().EndsWith(x, StringComparison.Ordinal)))
                continue;

            string name = NormPath(Join(DirName(opfPath), Unquote(href)));

            return Entry(archive, name) is ZipArchiveEntry entry ? Read(entry, "couverture") : null;
        }

        return null;
    }

    /// <summary>Le chemin dans l'archive d'un lien (sans fragment) écrit depuis `folder`.</summary>
    public static string MemberPath(string folder, string href) => NormPath(Join(folder, Unquote(href)));

    /// <summary>Un chemin à barres obliques sans « . » ni « .. » superflus ; « . » pour un chemin vide.</summary>
    public static string NormPath(string path)
    {
        if (path.Length == 0)
            return ".";

        int initial = path.StartsWith('/') ? path.StartsWith("//", StringComparison.Ordinal) && !path.StartsWith("///", StringComparison.Ordinal) ? 2 : 1 : 0;
        List<string> parts = [];

        foreach (string part in path.Split('/'))
        {
            if (part is "" or ".")
                continue;

            if (part != ".." || (initial == 0 && parts.Count == 0) || (parts.Count > 0 && parts[^1] == ".."))
                parts.Add(part);
            else if (parts.Count > 0)
                parts.RemoveAt(parts.Count - 1);
        }

        string joined = new string('/', initial) + string.Join('/', parts);

        return joined.Length > 0 ? joined : ".";
    }

    public static string Join(string folder, string name) => name.StartsWith('/') || folder.Length == 0 ? name : folder.EndsWith('/') ? folder + name : $"{folder}/{name}";

    public static string DirName(string path)
    {
        string head = path[..(path.LastIndexOf('/') + 1)];

        return head.Length > 0 && head.Any(x => x != '/') ? head.TrimEnd('/') : head;
    }

    /// <summary>Les séquences « %XX » décodées en UTF-8 (un octet invalide devient U+FFFD) ; le reste tel quel.</summary>
    public static string Unquote(string text)
    {
        if (!text.Contains('%'))
            return text;

        var result = new StringBuilder();
        var bytes = new List<byte>();

        for (int i = 0; i < text.Length; i++)
        {
            if (text[i] == '%' && i + 2 < text.Length && Uri.IsHexDigit(text[i + 1]) && Uri.IsHexDigit(text[i + 2]))
            {
                bytes.Add(Convert.ToByte(text.Substring(i + 1, 2), 16));
                i += 2;

                continue;
            }

            Flush();
            result.Append(text[i]);
        }

        Flush();

        return result.ToString();

        void Flush()
        {
            if (bytes.Count == 0)
                return;

            result.Append(Encoding.UTF8.GetString([.. bytes]));
            bytes.Clear();
        }
    }

    /// <summary>La raison d'un échec d'ouverture, dite comme le hub l'a toujours dite.</summary>
    private static string Reason(Exception error, string path) => error switch
    {
        FileNotFoundException or DirectoryNotFoundException => $"[Errno 2] No such file or directory: '{path}'",
        InvalidDataException => "File is not a zip file",
        _ => error.Message
    };

    private static string? MetaContent(Markup metadata, string name) => metadata.Children.Where(x => x.Local == "meta" && (x.Space == Opf || x.Space.Length == 0)).OrderBy(x => x.Space.Length == 0 ? 1 : 0).FirstOrDefault(x => x["name"] == name && !string.IsNullOrEmpty(x["content"]))?["content"]!.Trim();

    /// <summary>Le sommaire : [{title, chapter, anchor, level}]. Le nav d'abord, le NCX s'il est absent, illisible ou ne mène à rien ; vide sinon.</summary>
    private static JsonArray Toc(ZipArchive archive, Markup root, string folder, List<string> spine)
    {
        Dictionary<string, int> chapters = [];

        for (int i = 0; i < spine.Count; i++)
            chapters.TryAdd(spine[i], i);

        foreach ((Markup item, bool isNav) in TocSources(root))
        {
            string name = MemberPath(folder, item["href"]!);
            Markup tree;

            try
            {
                ZipArchiveEntry entry = Entry(archive, name) ?? throw new BookError("absent");

                if (entry.Length > MaxTocBytes)
                    throw new BookError("sommaire démesuré");

                tree = Markup.ParseLenient(Read(entry, name, MaxTocBytes), MaxTocElements);
            }
            catch (Exception e) when (e is BookError or XmlException)
            {
                continue;
            }

            JsonArray entries = TocEntries(isNav ? NavOutline(tree) : NcxOutline(tree), name, chapters);

            if (entries.Count > 0)
                return entries;
        }

        return [];
    }

    /// <summary>Au plus un nav puis un NCX : le nombre de fichiers analysés ne dépend pas du manifeste.</summary>
    private static List<(Markup Item, bool IsNav)> TocSources(Markup root)
    {
        List<Markup> items = [.. (root.Child("manifest", Opf)?.Children ?? []).Where(x => !string.IsNullOrEmpty(x["href"]))];
        string? tocId = root.Child("spine", Opf)?["toc"];
        List<(Markup, bool)> sources = [.. items.Where(x => (x["properties"] ?? string.Empty).Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries).Contains("nav")).Take(1).Select(x => (x, true))];
        sources.AddRange(items.Where(x => tocId is not null && x["id"] == tocId).Concat(items.Where(x => x["media-type"] == NcxMediaType)).Take(1).Select(x => (x, false)));

        return sources;
    }

    private static IEnumerable<(int Depth, string Title, string? Href)> NavOutline(Markup root)
    {
        List<Markup> navs = [.. root.Descendants().Where(x => x.Local == "nav")];
        List<Markup> typed = [.. navs.Where(x => (x[OpsType] ?? string.Empty).Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries).Contains("toc"))];
        List<Markup> untyped = [.. navs.Where(x => x[OpsType] is null)];
        Markup? chosen = typed.FirstOrDefault() ?? (untyped.Count == 1 ? untyped[0] : null);

        return chosen is null ? [] : Outline(chosen, "li", "a", x => x.Child("a") is Markup link ? (Title(link), link["href"]) : (string.Empty, null));
    }

    private static IEnumerable<(int Depth, string Title, string? Href)> NcxOutline(Markup root) => root.Child("navMap") is Markup map ? Outline(map, "navPoint", "navLabel", x => (Title(x.Child("navLabel")?.Child("text")), x.Child("content")?["src"])) : [];

    /// <summary>(profondeur, titre, lien) de chaque élément `item`, dans l'ordre du fichier ; le parcours ne descend pas dans un intitulé (`label`), qui appartient à son titre.</summary>
    private static IEnumerable<(int Depth, string Title, string? Href)> Outline(Markup root, string item, string label, Func<Markup, (string, string?)> read)
    {
        Stack<(Markup Node, int Depth)> stack = new([(root, 0)]);

        while (stack.Count > 0)
        {
            (Markup node, int depth) = stack.Pop();

            if (node.Local == item)
            {
                (string title, string? href) = read(node);

                yield return (depth, title, href);

                depth++;
            }

            foreach (Markup child in node.Children.Where(x => x.Local != label).Reverse())
                stack.Push((child, depth));
        }
    }

    private static string Title(Markup? element) => element is null ? string.Empty : Lenient.Cut(string.Join(' ', element.AllText().Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)), MaxTocTitle);

    /// <summary>Les entrées gardées ; le niveau compte les ancêtres gardés : les enfants d'une entrée retirée remontent d'un cran.</summary>
    private static JsonArray TocEntries(IEnumerable<(int Depth, string Title, string? Href)> outline, string tocPath, Dictionary<string, int> chapters)
    {
        var entries = new JsonArray();
        List<int> kept = [];

        foreach ((int depth, string title, string? href) in outline)
        {
            while (kept.Count > 0 && kept[^1] >= depth)
                kept.RemoveAt(kept.Count - 1);

            if (title.Length == 0 || Target(href, tocPath, chapters) is not (int chapter, string anchor) || kept.Count >= MaxTocDepth)
                continue;

            entries.Add(new JsonObject { ["title"] = title, ["chapter"] = chapter, ["anchor"] = anchor, ["level"] = kept.Count });
            kept.Add(depth);

            if (entries.Count == MaxTocEntries)
                break;
        }

        return entries;
    }

    /// <summary>(indice du chapitre, ancre décodée) d'un lien écrit dans le fichier de sommaire ; null s'il ne mène pas à un chapitre.</summary>
    private static (int Chapter, string Anchor)? Target(string? href, string tocPath, Dictionary<string, int> chapters)
    {
        if (string.IsNullOrEmpty(href) || ExternalLink().IsMatch(href))
            return null;

        int hash = href.IndexOf('#');
        string name = hash < 0 ? href : href[..hash];                // avant de décoder : un %23 appartient au nom du fichier
        string anchor = hash < 0 ? string.Empty : href[(hash + 1)..];
        string path = name.Length > 0 ? MemberPath(DirName(tocPath), name) : tocPath;

        return path.Split('/')[0] == ".." || !chapters.TryGetValue(path, out int chapter) ? null : (chapter, Unquote(anchor));
    }

    /// <summary>La clé du tri naturel : « Tome 2 » avant « Tome 10 », sans tenir compte de la casse.</summary>
    private static List<object> NaturalKey(string text) => [.. Number().Split(CaseFolding.Fold(text)).Select((x, i) => i % 2 == 1 ? (object)x.Aggregate(BigInteger.Zero, (total, y) => total * 10 + CharUnicodeInfo.GetDecimalDigitValue(y)) : x)];

    private sealed class NaturalComparer : IComparer<List<object>>
    {
        public static readonly NaturalComparer Instance = new();

        public int Compare(List<object>? left, List<object>? right)
        {
            for (int i = 0; i < Math.Min(left!.Count, right!.Count); i++)
            {
                int order = left[i] is BigInteger number ? number.CompareTo((BigInteger)right[i]) : string.CompareOrdinal((string)left[i], (string)right[i]);

                if (order != 0)
                    return order;
            }

            return left.Count.CompareTo(right.Count);
        }
    }

    [GeneratedRegex(@"(\d+)")]
    private static partial Regex Number();

    [GeneratedRegex(@"\A(?:[a-z][a-z0-9+.-]*:|//)", RegexOptions.IgnoreCase)]
    private static partial Regex ExternalLink();
}
