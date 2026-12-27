using System.Globalization;
using System.IO.Compression;
using System.Numerics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using System.Xml;
using MediaHub.Books;

namespace MediaHub.Scan;

/// <summary>Un volume de l'étagère : son fichier, sa place (section, série, sous-dossier), et la fiche lue dedans.</summary>
public sealed class BookVolume(string path, string rel, string section, string group, string sub, long size, long mtime, string kind)
{
    public string Path { get; } = path;
    public string Rel { get; } = rel;
    public string Section { get; } = section;
    public string Group { get; } = group;
    public string Sub { get; } = sub;
    public long Size { get; } = size;
    public long Mtime { get; } = mtime;
    public string Kind { get; } = kind;
    public JsonNode? Info { get; set; } = new JsonObject();
    public string? Error { get; set; }

    public string Stem => Folder.Stem(System.IO.Path.GetFileName(Path));

    public string Title => Info is JsonObject info && Values.Truthy(info["Title"]) ? Values.Show(info["Title"]) : Stem;

    /// <summary>La fiche du fichier, complétée par ce que son nom dit (numéro, date) pour ce qu'elle ne renseigne pas.</summary>
    public JsonObject Fields
    {
        get
        {
            JsonObject fields = BookScanner.NameHints(Stem);

            if (Info is JsonObject info)
                foreach ((string key, JsonNode? value) in info)
                    fields[key] = value?.DeepClone();

            return fields;
        }
    }

    /// <summary>Numéro du volume (texte), ou null.</summary>
    public JsonNode? Number => Fields["Number"];
}

/// <summary>Une série de l'étagère : un dossier (ou un fichier seul) d'une section, éventuellement dans une collection (« _DC »).</summary>
public sealed class BookSeries(string section, string name, string collection)
{
    public string Section { get; } = section;
    public string Name { get; } = name;
    public string Collection { get; } = collection;
    public List<BookVolume> Volumes { get; } = [];

    public string Id => Convert.ToHexStringLower(SHA1.HashData(Encoding.UTF8.GetBytes($"{Section}/{Collection}/{Name}")))[..8];

    public string Label => Collection.Length > 0 ? $"{Section} · {Collection}" : Section;

    public void Sort()
    {
        List<BookVolume> sorted = [.. Volumes.OrderBy(v => v, BookScanner.VolumeOrder)];
        Volumes.Clear();
        Volumes.AddRange(sorted);
    }
}

/// <summary>Le scan d'une bibliothèque de livres : les séries de l'étagère, lues dans leurs fiches (ComicInfo.xml, .opf).</summary>
public static partial class BookScanner
{
    private const string LooseSection = "Autres";
    private const int MaxCount = 1000;
    private const string Dc = "http://purl.org/dc/elements/1.1/";

    private static readonly Dictionary<string, string> Kinds = new() { [".cbz"] = "cbz", [".cbr"] = "cbr", [".epub"] = "epub", [".mobi"] = "mobi", [".azw3"] = "azw3" };
    private static readonly string[] SectionOrder = ["Manga", "BD", "Comics", "Artbook", "Romans", "Livre dont vous êtes héros", "Magazines", "Manuels"];
    private static readonly Dictionary<string, (string One, string Many)> Units = new() { ["Romans"] = ("livre", "livres"), ["Livre dont vous êtes héros"] = ("livre", "livres"), ["Manuels"] = ("livre", "livres"), ["Autres"] = ("livre", "livres"), ["Magazines"] = ("numéro", "numéros") };
    private static readonly string[] IntFields = ["Year", "Month", "Day", "Count", "PageCount"];

    public static ScanResult Scan(MediaLibrary library, Dictionary<string, KnownEntry> known)
    {
        int reused = 0, read = 0;
        List<JsonObject> items = [], entries = [];

        foreach (BookSeries series in Shelf(library.Path))
        {
            series.Sort();

            foreach (BookVolume volume in series.Volumes)
            {
                KnownEntry? row = known.GetValueOrDefault(volume.Rel);

                if (ScanRows.Unchanged(row, volume.Size, volume.Mtime) && ScanRows.Parse(row!.Meta) is JsonObject meta && meta.ContainsKey("info") && !Values.Truthy(meta["error"]))
                {
                    volume.Info = meta["info"]?.DeepClone();
                    volume.Error = null;
                    reused++;
                }
                else
                {
                    ReadInfo(volume);
                    read++;
                }
            }

            JsonObject item = SeriesItem(library.Id, series);
            items.Add(item);
            entries.AddRange(series.Volumes.Select(v => ScanRows.Entry(library.Id, Values.Show(item["id"]), v.Rel, "book", v.Title, Values.Text(v.Fields["Summary"]), number: NumberValue(v.Number) is double number ? StoredJson.Real(number) : null, size: v.Size, mtime: v.Mtime,
                meta: new JsonObject { ["info"] = v.Info?.DeepClone(), ["error"] = v.Error ?? string.Empty, ["format"] = v.Kind, ["sub"] = v.Sub, ["label"] = Values.Truthy(v.Number) ? v.Number!.DeepClone() : string.Empty })));
        }

        return new ScanResult(items, entries, reused, read, []);
    }

    // ------------------------------------------------------------------
    // L'étagère
    // ------------------------------------------------------------------

    /// <summary>Les séries de la bibliothèque, section par section dans l'ordre de l'étagère, triées par nom ; seuls noms, tailles et dates sont lus.</summary>
    public static List<BookSeries> Shelf(string root)
    {
        List<((string Section, string Collection) Key, List<BookSeries> Series)> sections = [];

        void Add(string section, string collection, string group, string sub, string path, long size, long mtime)
        {
            int at = sections.FindIndex(x => x.Key == (section, collection));

            if (at < 0)
            {
                sections.Add(((section, collection), []));
                at = sections.Count - 1;
            }

            BookSeries? series = sections[at].Series.FirstOrDefault(x => x.Name == group);

            if (series is null)
                sections[at].Series.Add(series = new BookSeries(section, group, collection));

            series.Volumes.Add(new BookVolume(path, Folder.Relative(root, path), section, group, sub, size, mtime, Kinds[Folder.Suffix(Path.GetFileName(path)).ToLowerInvariant()]));
        }

        void AddFile(string section, string collection, string path)
        {
            if (Folder.Stat(path) is (long size, long mtime))
                Add(section, collection, Folder.Stem(Path.GetFileName(path)), string.Empty, path, size, mtime);
        }

        void AddChildren(string section, string collection, string folder)
        {
            foreach (string child in Folder.Entries(folder))
            {
                string name = Path.GetFileName(child);

                if (Skipped(name))
                    continue;

                if (Folder.IsFolder(child))
                {
                    if (collection.Length == 0 && section != LooseSection && name.StartsWith('_'))
                    {
                        AddChildren(section, ScanText.Strip(name.TrimStart('_')), child);
                        continue;
                    }

                    foreach ((string file, string sub, long size, long mtime) in Walk(child, string.Empty))
                        Add(section, collection, name, sub, file, size, mtime);
                }
                else if (IsBook(name))
                {
                    AddFile(section, collection, child);
                }
            }
        }

        if (!Folder.IsFolder(root))
            return [];

        foreach (string entry in Folder.Entries(root))
        {
            string name = Path.GetFileName(entry);

            if (Skipped(name))
                continue;

            if (Folder.IsFolder(entry))
                AddChildren(name, string.Empty, entry);
            else if (IsBook(name))
                AddFile(LooseSection, string.Empty, entry);
        }

        List<BookSeries> ordered = [];

        foreach ((_, List<BookSeries> series) in sections.OrderBy(x => x.Key, Comparer<(string, string)>.Create(CompareSections)))
            foreach (BookSeries one in series.OrderBy(x => SortText(x.Name), NaturalOrder))
            {
                one.Sort();
                ordered.Add(one);
            }

        return ordered;
    }

    private static bool Skipped(string name) => name.StartsWith("__", StringComparison.Ordinal) || name.StartsWith('#') || name.StartsWith('@') || name.StartsWith('.');

    private static bool IsBook(string name) => Kinds.ContainsKey(Folder.Suffix(name).ToLowerInvariant());

    /// <summary>(chemin, sous-dossier, taille, date) des livres d'un dossier, à toute profondeur, dans l'ordre des noms.</summary>
    private static List<(string Path, string Sub, long Size, long Mtime)> Walk(string folder, string sub)
    {
        List<(string, string, long, long)> found = [];

        foreach (string entry in Folder.Entries(folder))
        {
            string name = Path.GetFileName(entry);

            if (Skipped(name))
                continue;

            if (Folder.IsFolder(entry))
                found.AddRange(Walk(entry, sub.Length > 0 ? $"{sub}/{name}" : name));
            else if (IsBook(name) && Folder.Stat(entry) is (long size, long mtime))
                found.Add((entry, sub, size, mtime));
        }

        return found;
    }

    private static int CompareSections((string Section, string Collection) left, (string Section, string Collection) right)
    {
        static (int Group, int Index, List<object> Section, List<object> Collection) Rank((string Section, string Collection) key) =>
            key.Section == LooseSection ? (2, 0, [], []) : Array.IndexOf(SectionOrder, key.Section) is int at and >= 0 ? (0, at, [], SortText(key.Collection)) : (1, 0, SortText(key.Section), SortText(key.Collection));

        (int Group, int Index, List<object> Section, List<object> Collection) a = Rank(left), b = Rank(right);
        int order = a.Group.CompareTo(b.Group);

        if (order == 0)
            order = a.Index.CompareTo(b.Index);

        if (order == 0)
            order = NaturalOrder.Compare(a.Section, b.Section);

        return order != 0 ? order : NaturalOrder.Compare(a.Collection, b.Collection);
    }

    /// <summary>Le rang d'un volume dans sa série : par sous-dossier, puis les volumes numérotés par numéro, puis les autres par nom.</summary>
    public static readonly IComparer<BookVolume> VolumeOrder = Comparer<BookVolume>.Create(CompareVolumes);

    private static int CompareVolumes(BookVolume x, BookVolume y)
    {
        int order = NaturalOrder.Compare(NaturalKey(x.Sub), NaturalKey(y.Sub));
        double? left = NumberValue(x.Number), right = NumberValue(y.Number);

        if (order == 0)
            order = (left is null ? 1 : 0).CompareTo(right is null ? 1 : 0);

        if (order == 0)
            order = (left ?? 0).CompareTo(right ?? 0);

        return order != 0 ? order : NaturalOrder.Compare(SortText(x.Stem), SortText(y.Stem));
    }

    // ------------------------------------------------------------------
    // Noms, numéros, tri naturel
    // ------------------------------------------------------------------

    /// <summary>Ce que le nom d'un fichier laisse deviner sans fiche : {Number, Year, Month}.</summary>
    public static JsonObject NameHints(string stem)
    {
        JsonObject hints = [];

        if (VolumeNumber().Match(ScanText.Strip(stem)) is { Success: true } number)
        {
            string value = number.Groups[1].Value.Replace(',', '.');
            hints["Number"] = value.EndsWith(".0", StringComparison.Ordinal) ? value[..^2] : value;
        }

        if (YearMonth().Match(stem) is { Success: true } date && ScanText.DecimalValue(date.Groups[2].Value) is long month and >= 1 and <= 12)
        {
            hints["Year"] = ScanText.DecimalValue(date.Groups[1].Value);
            hints["Month"] = month;
        }

        return hints;
    }

    /// <summary>La valeur d'un numéro (« 28 » : 28.0, « 0,5 » : 0.5), ou null pour ce qui n'est pas un nombre.</summary>
    public static double? NumberValue(JsonNode? text) => DecimalNumber().Match(MusicScanner.String(text)) is { Success: true } found ? double.Parse(Ascii(found.Groups[1].Value.Replace(',', '.')), CultureInfo.InvariantCulture) : null;

    private static string Ascii(string digits) => string.Concat(digits.EnumerateRunes().Select(x => x.Value == '.' ? "." : CharUnicodeInfo.GetDecimalDigitValue(x.ToString(), 0).ToString(CultureInfo.InvariantCulture)));

    /// <summary>Texte pour trier : sans accents ni casse, chiffres en nombres.</summary>
    public static List<object> SortText(string text) => NaturalKey(ScanText.WithoutMarks(text));

    /// <summary>La clé du tri naturel : « Tome 2 » avant « Tome 10 », sans tenir compte de la casse.</summary>
    public static List<object> NaturalKey(string text) => [.. Digits().Split(ScanText.CaseFold(text)).Select((x, i) => i % 2 == 1 ? (object)x.EnumerateRunes().Aggregate(BigInteger.Zero, (total, y) => total * 10 + CharUnicodeInfo.GetDecimalDigitValue(y.ToString(), 0)) : x)];

    public static readonly IComparer<List<object>> NaturalOrder = Comparer<List<object>>.Create(CompareNatural);

    private static int CompareNatural(List<object> left, List<object> right)
    {

        for (int i = 0; i < Math.Min(left.Count, right.Count); i++)
        {
            int order = left[i] is BigInteger number ? number.CompareTo((BigInteger)right[i]) : ScanText.CompareCodePoints((string)left[i], (string)right[i]);

            if (order != 0)
                return order;
        }

        return left.Count.CompareTo(right.Count);
    }

    // ------------------------------------------------------------------
    // Les fiches
    // ------------------------------------------------------------------

    /// <summary>Lit la fiche d'un volume (ComicInfo.xml d'un .cbz, .opf d'un .epub) ; un fichier illisible garde son erreur.</summary>
    public static void ReadInfo(BookVolume volume)
    {
        volume.Info = new JsonObject();
        volume.Error = null;

        try
        {
            if (volume.Kind == "cbz")
                volume.Info = ComicInfo(volume.Path);
            else if (volume.Kind == "epub")
                volume.Info = EpubInfo(volume.Path);
        }
        catch (BookError e)
        {
            volume.Error = e.Message;
        }
    }

    private static JsonObject ComicInfo(string path)
    {
        using ZipArchive archive = BookFiles.Open(path);
        ZipArchiveEntry? entry = archive.Entries.FirstOrDefault(x => x.FullName.ToLowerInvariant() == "comicinfo.xml");

        return entry is null ? [] : ParseComicInfo(BookFiles.Read(entry, "ComicInfo.xml"));
    }

    /// <summary>Les champs renseignés d'un ComicInfo.xml ; les nombres sont des entiers, sauf Number. Un XML illisible ou qui n'est pas un ComicInfo donne {}.</summary>
    public static JsonObject ParseComicInfo(byte[] data)
    {
        Markup root;

        try
        {
            root = Markup.Parse(data);
        }
        catch (XmlException)
        {
            return [];
        }

        JsonObject info = [];

        if (root.Local != "ComicInfo")
            return info;

        foreach (Markup child in root.Children)
        {
            if (child.Local == "Pages")
            {
                foreach (Markup page in child.Children)
                    if (page["Type"] == "FrontCover" && page["Image"] is string image && IsDigits(image))
                    {
                        info["FrontCover"] = ScanText.DecimalValue(image);
                        break;
                    }

                continue;
            }

            string text = ScanText.Strip(child.LeadingText());

            if (text.Length == 0)
                continue;

            if (IntFields.Contains(child.Local))
            {
                if (IsDigits(text))
                    info[child.Local] = ScanText.DecimalValue(text);
            }
            else
            {
                info[child.Local] = text;
            }
        }

        return info;
    }

    private static bool IsDigits(string text) => ScanText.IsDecimal(text);

    private static JsonObject EpubInfo(string path)
    {
        using ZipArchive archive = BookFiles.Open(path);

        return ParseOpf(BookFiles.OpfRoot(archive).Root);
    }

    /// <summary>La fiche d'un .opf, aux noms de ComicInfo : Title, Writer, Publisher, LanguageISO, Genre, Summary, Year, Month, Day, Series, Number.</summary>
    public static JsonObject ParseOpf(Markup root)
    {
        Markup? metadata = root.Child("metadata", BookFiles.Opf) ?? root.Child("metadata", string.Empty);
        JsonObject info = [];

        if (metadata is null)
            return info;

        List<string> Texts(string tag) => [.. metadata.Children.Where(x => x.Space == Dc && x.Local == tag).Select(x => ScanText.Strip(x.LeadingText())).Where(x => x.Length > 0)];

        if (Texts("title") is [string title, ..])
            info["Title"] = title;

        string writers = string.Join(", ", metadata.Children.Where(x => x.Space == Dc && x.Local == "creator" && ScanText.Strip(x.LeadingText()).Length > 0 && x[$"{{{BookFiles.Opf}}}role"] is null or "aut").Select(x => ScanText.Strip(x.LeadingText())));

        if (writers.Length > 0)
            info["Writer"] = writers;

        foreach ((string field, string tag) in new[] { ("Publisher", "publisher"), ("LanguageISO", "language") })
            if (Texts(tag) is [string first, ..])
                info[field] = first;

        if (Texts("subject") is { Count: > 0 } subjects)
            info["Genre"] = string.Join(", ", subjects);

        if (PlainText(Texts("description").FirstOrDefault(string.Empty)) is { Length: > 0 } summary)
            info["Summary"] = summary;

        if (OpfDate().Match(Texts("date").FirstOrDefault(string.Empty)) is { Success: true } date && ScanText.DecimalValue(date.Groups[1].Value) is long year and >= 1000)
        {
            info["Year"] = year;

            foreach ((string field, Group part) in new[] { ("Month", date.Groups[2]), ("Day", date.Groups[3]) })
                if (part.Success && ScanText.DecimalValue(part.Value) is long value and >= 1 and <= 31)
                    info[field] = value;
        }

        if (Meta(metadata, "calibre:series") is { Length: > 0 } series)
        {
            info["Series"] = series;

            if (Meta(metadata, "calibre:series_index") is { Length: > 0 } index)
                info["Number"] = index.EndsWith(".0", StringComparison.Ordinal) ? index[..^2] : index;
        }

        return info;
    }

    private static string? Meta(Markup metadata, string name) => metadata.Children.Where(x => x.Local == "meta" && x.Space == BookFiles.Opf).Concat(metadata.Children.Where(x => x.Local == "meta" && x.Space.Length == 0)).FirstOrDefault(x => x["name"] == name && !string.IsNullOrEmpty(x["content"]))?["content"] is string content ? ScanText.Strip(content) : null;

    /// <summary>Le texte d'une description : les balises sautées, les entités décodées, les paragraphes gardés.</summary>
    public static string PlainText(string html)
    {
        string text = Unescape(Tag().Replace(Break().Replace(html, "\n"), string.Empty));

        return string.Join('\n', Lines(text).Select(x => string.Join(' ', ScanText.Words(x))).Where(x => x.Length > 0));
    }

    private static List<string> Lines(string text)
    {
        List<string> lines = [];
        int start = 0;

        for (int i = 0; i < text.Length; i++)
        {
            char c = text[i];

            if (c is '\n' or '\r' or '\v' or '\f' or '\x1c' or '\x1d' or '\x1e' or '\x85' or '\u2028' or '\u2029')
            {
                lines.Add(text[start..i]);

                if (c == '\r' && i + 1 < text.Length && text[i + 1] == '\n')
                    i++;

                start = i + 1;
            }
        }

        if (start < text.Length)
            lines.Add(text[start..]);

        return lines;
    }

    private static readonly Lazy<Dictionary<string, string>> Named = new(() => HtmlEntities.Named.Split('|').Select(x => x.Split('=')).ToDictionary(x => x[0], x => string.Concat(x[1].Split(' ').Select(y => char.ConvertFromUtf32(Convert.ToInt32(y, 16)))), StringComparer.Ordinal));
    private static readonly Lazy<Dictionary<int, string>> InvalidReferences = new(() => HtmlEntities.InvalidReferences.Split(',').Select(x => x.Split('=')).ToDictionary(x => Convert.ToInt32(x[0], 16), x => char.ConvertFromUtf32(Convert.ToInt32(x[1], 16))));
    private static readonly Lazy<HashSet<int>> InvalidCodePoints = new(() => [.. HtmlEntities.InvalidCodePoints.Split(',').Select(x => Convert.ToInt32(x, 16))]);

    /// <summary>Les références de caractères décodées selon les règles de HTML5, références invalides et noms sans « ; » compris.</summary>
    public static string Unescape(string text) => !text.Contains('&') ? text : CharReference().Replace(text, x => Reference(x.Groups[1].Value));

    private static string Reference(string name)
    {
        if (name[0] == '#')
        {
            bool hex = name[1] is 'x' or 'X';
            var number = BigInteger.Parse("0" + name[(hex ? 2 : 1)..].TrimEnd(';'), hex ? NumberStyles.AllowHexSpecifier : NumberStyles.None, CultureInfo.InvariantCulture);

            if (number <= int.MaxValue && InvalidReferences.Value.TryGetValue((int)number, out string? replaced))
                return replaced;

            if ((number >= 0xD800 && number <= 0xDFFF) || number > 0x10FFFF)
                return "�";

            return InvalidCodePoints.Value.Contains((int)number) ? string.Empty : char.ConvertFromUtf32((int)number);
        }

        if (Named.Value.TryGetValue(name, out string? value))
            return value;

        int[] starts = [.. name.EnumerateRunes().Select(x => x.Utf16SequenceLength)];
        List<int> ends = [];

        for (int i = 0, at = 0; i < starts.Length; i++)
            ends.Add(at += starts[i]);

        for (int x = starts.Length - 1; x > 1; x--)
            if (Named.Value.TryGetValue(name[..ends[x - 1]], out string? prefix))
                return prefix + name[ends[x - 1]..];

        return "&" + name;
    }

    // ------------------------------------------------------------------
    // La ligne d'une série
    // ------------------------------------------------------------------

    private static JsonObject SeriesItem(string library, BookSeries series)
    {
        List<JsonObject> fields = [.. series.Volumes.Select(v => v.Fields)];
        List<JsonNode> years = [.. fields.Where(x => Values.Truthy(x["Year"])).Select(x => x["Year"]!)];
        (JsonNode First, JsonNode Last)? span = years.Count > 0 ? (years.Aggregate((a, b) => Values.Compare(b, a) < 0 ? b : a), years.Aggregate((a, b) => Values.Compare(b, a) > 0 ? b : a)) : null;
        (string One, string Many) unit = Units.GetValueOrDefault(series.Section, ("tome", "tomes"));
        JsonObject meta = new()
        {
            ["section"] = series.Section, ["collection"] = series.Collection, ["label"] = series.Label, ["authors"] = JsonList(MostCommon(fields.SelectMany(x => new[] { "Writer", "Penciller" }.SelectMany(role => Values.Text(x[role]).Split(',')).Select(ScanText.Strip)), 6)),
            ["publisher"] = MostCommon(fields.Select(x => Values.Truthy(x["Publisher"]) ? Values.Show(x["Publisher"]) : string.Empty), 1).FirstOrDefault(string.Empty), ["missing"] = Missing(series),
            ["unit"] = unit.One, ["units"] = unit.Many, ["tagged"] = series.Volumes.Count(v => Values.Truthy(v.Info)), ["years"] = span is (JsonNode first, JsonNode last) ? new JsonArray(first.DeepClone(), last.DeepClone()) : []
        };

        if (series.Volumes.Count > 1)
            meta["stack"] = JsonList([.. series.Volumes.OrderBy(v => v, SheetOrder).Skip(1).Take(ScanRows.StackMax - 1).Select(v => ScanRows.Id(library, v.Rel))]);

        string summary = fields.Select(x => x["Summary"]).Where(Values.Truthy).Select(Values.Show).FirstOrDefault(string.Empty);
        List<string> genres = MostCommon(fields.SelectMany(x => Values.Text(x["Genre"]).Split(',')).Select(ScanText.Strip), 6);

        return ScanRows.Item(library, $"series:{series.Id}", "series", series.Name, span is (JsonNode year, _) ? Values.Text(year) : string.Empty, summary, genres, series.Label, meta, series.Volumes.Max(v => v.Mtime), series.Volumes.Count);
    }

    private static JsonArray JsonList(IEnumerable<string> values) => new([.. values.Select(x => (JsonNode)x)]);

    private static List<string> MostCommon(IEnumerable<string> values, int count) => MusicScanner.MostCommon(values, count);

    /// <summary>La place d'un tome sur la fiche : son numéro (les tomes sans numéro après les autres), puis son chemin.</summary>
    private static readonly IComparer<BookVolume> SheetOrder = Comparer<BookVolume>.Create(CompareSheet);

    private static int CompareSheet(BookVolume x, BookVolume y)
    {
        int order = (NumberValue(x.Number) ?? 1e9).CompareTo(NumberValue(y.Number) ?? 1e9);

        return order != 0 ? order : ScanText.CompareCodePoints(ScanText.CaseFold(x.Rel), ScanText.CaseFold(y.Rel));
    }

    /// <summary>[{label, numbers, total}] d'après le « Count » des fiches, série de fiche par série de fiche.</summary>
    private static JsonArray Missing(BookSeries series)
    {
        List<(string Label, List<BookVolume> Volumes)> groups = [];

        foreach (BookVolume volume in series.Volumes)
        {
            string label = Values.Text(volume.Fields["Series"]);
            int at = groups.FindIndex(x => x.Label == label);

            if (at < 0)
                groups.Add((label, [volume]));
            else
                groups[at].Volumes.Add(volume);
        }

        JsonArray result = [];

        foreach ((string label, List<BookVolume> volumes) in groups.OrderBy(x => x.Label, ScanText.CodePointOrder))
        {
            List<double> counts = [.. volumes.Select(v => v.Fields["Count"]).Where(Values.Truthy).Select(x => Values.Number(x) ?? 0)];
            List<double?> values = [.. volumes.Select(v => NumberValue(v.Number))];

            if (counts.Count == 0 || values.Any(x => x is null))
                continue;

            double total = counts.Max();

            if (!(1 < total && total <= MaxCount))
                continue;

            HashSet<long> owned = [.. values.Where(x => x == Math.Truncate(x!.Value)).Select(x => (long)x!.Value)];
            List<long> lacking = [.. Enumerable.Range(1, (int)total).Select(x => (long)x).Where(x => !owned.Contains(x))];

            if (lacking.Count > 0)
                result.Add(new JsonObject { ["label"] = label, ["numbers"] = new JsonArray([.. lacking.Select(x => (JsonNode)x)]), ["total"] = StoredJson.Int((long)total) });
        }

        return result;
    }

    [GeneratedRegex(@"^(?:tome|t|n°|no|#|vol\.?|volume)?\s*0*(\d+(?:[.,]\d+)?)\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex VolumeNumber();

    [GeneratedRegex(@"\((\d{4})-(\d{2})\)")]
    private static partial Regex YearMonth();

    [GeneratedRegex(@"^\s*(\d+(?:[.,]\d+)?)\s*$")]
    private static partial Regex DecimalNumber();

    [GeneratedRegex(@"(\d+)")]
    private static partial Regex Digits();

    [GeneratedRegex(@"^(\d{4})(?:-(\d{2}))?(?:-(\d{2}))?")]
    private static partial Regex OpfDate();

    [GeneratedRegex(@"<[^>]*>")]
    private static partial Regex Tag();

    [GeneratedRegex(@"(?i)<br\s*/?>|</p>|</div>")]
    private static partial Regex Break();

    [GeneratedRegex(@"&(#[0-9]+;?|#[xX][0-9a-fA-F]+;?|[^\t\n\f <&#;]{1,32};?)")]
    private static partial Regex CharReference();
}
