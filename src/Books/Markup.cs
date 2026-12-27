using System.Net;
using System.Text;
using System.Text.RegularExpressions;
using System.Xml;

namespace MediaHub.Books;

/// <summary>Un élément XML lu en entier : son espace de noms, son nom, ses attributs (« {espace}nom » pour un attribut qualifié) et son contenu (textes et éléments, dans l'ordre).</summary>
public sealed partial class Markup(string space, string local)
{
    private readonly List<object> _content = [];

    public string Space { get; } = space;
    public string Local { get; } = local;
    public Dictionary<string, string> Attributes { get; } = [];

    public IEnumerable<Markup> Children => _content.OfType<Markup>();

    public string? this[string attribute] => Attributes.GetValueOrDefault(attribute);

    /// <summary>L'élément et tous ses descendants, dans l'ordre du document.</summary>
    public IEnumerable<Markup> Descendants()
    {
        Stack<Markup> stack = new([this]);

        while (stack.Count > 0)
        {
            Markup node = stack.Pop();

            yield return node;

            foreach (Markup child in node.Children.Reverse())
                stack.Push(child);
        }
    }

    /// <summary>Le premier enfant direct de ce nom (et de cet espace de noms, s'il est donné).</summary>
    public Markup? Child(string name, string? space = null) => Children.FirstOrDefault(x => x.Local == name && (space is null || x.Space == space));

    /// <summary>Tout le texte de l'élément et de ses descendants, dans l'ordre.</summary>
    public string AllText()
    {
        var text = new StringBuilder();
        Collect(text);

        return text.ToString();
    }

    /// <summary>Le texte avant le premier enfant.</summary>
    public string LeadingText() => string.Concat(_content.TakeWhile(x => x is string).Cast<string>());

    /// <summary>Un document XML bien formé ; une entité déclarée est développée (dans une limite), une DTD externe n'est jamais lue. XmlException sinon.</summary>
    public static Markup Parse(byte[] data)
    {
        var settings = new XmlReaderSettings { DtdProcessing = DtdProcessing.Parse, XmlResolver = null, MaxCharactersFromEntities = 10_000_000, IgnoreComments = true, IgnoreProcessingInstructions = true };
        using var reader = XmlReader.Create(new MemoryStream(data), settings);

        return Read(reader, int.MaxValue);
    }

    /// <summary>Un fichier de sommaire : toute déclaration d'entité est refusée, une entité HTML employée sans être déclarée (`&amp;eacute;`) est décodée, et au-delà de `maxElements` le fichier est illisible.</summary>
    public static Markup ParseLenient(byte[] data, int maxElements)
    {
        string text = Decode(data);

        if (EntityDeclaration().IsMatch(text))
            throw new XmlException("entité déclarée dans le sommaire");

        string resolved = EntityReference().Replace(text, x => x.Groups[1].Value is "amp" or "lt" or "gt" or "quot" or "apos" ? x.Value : WebUtility.HtmlDecode(x.Value) is var decoded && decoded != x.Value ? string.Concat(decoded.EnumerateRunes().Select(y => $"&#x{y.Value:X};")) : $"&amp;{x.Groups[1].Value};");
        var settings = new XmlReaderSettings { DtdProcessing = DtdProcessing.Ignore, XmlResolver = null, IgnoreComments = true, IgnoreProcessingInstructions = true };
        using var reader = XmlReader.Create(new StringReader(resolved), settings);

        return Read(reader, maxElements);
    }

    private void Collect(StringBuilder text)
    {
        foreach (object part in _content)
            if (part is string piece)
                text.Append(piece);
            else
                ((Markup)part).Collect(text);
    }

    private static Markup Read(XmlReader reader, int maxElements)
    {
        Stack<Markup> open = [];
        Markup? root = null;
        int elements = 0;

        while (reader.Read())
        {
            switch (reader.NodeType)
            {
                case XmlNodeType.Element:
                    if (++elements > maxElements)
                        throw new XmlException("sommaire démesuré");

                    var element = new Markup(reader.NamespaceURI, reader.LocalName);
                    bool empty = reader.IsEmptyElement;

                    while (reader.MoveToNextAttribute())
                        if (reader.NamespaceURI != "http://www.w3.org/2000/xmlns/")
                            element.Attributes[reader.NamespaceURI.Length > 0 ? $"{{{reader.NamespaceURI}}}{reader.LocalName}" : reader.LocalName] = reader.Value;

                    if (open.TryPeek(out Markup? parent))
                        parent._content.Add(element);
                    else
                        root = element;

                    if (!empty)
                        open.Push(element);

                    break;
                case XmlNodeType.EndElement:
                    open.Pop();
                    break;
                case XmlNodeType.Text or XmlNodeType.CDATA or XmlNodeType.Whitespace or XmlNodeType.SignificantWhitespace:
                    if (open.TryPeek(out Markup? holder))
                        holder._content.Add(reader.Value);

                    break;
            }
        }

        return root ?? throw new XmlException("document vide");
    }

    /// <summary>Le texte d'un document XML : d'après sa marque d'ordre, sinon l'encodage qu'il déclare, sinon UTF-8.</summary>
    private static string Decode(byte[] data)
    {
        if (data.AsSpan().StartsWith((ReadOnlySpan<byte>)[0xFF, 0xFE]))
            return Encoding.Unicode.GetString(data, 2, data.Length - 2);

        if (data.AsSpan().StartsWith((ReadOnlySpan<byte>)[0xFE, 0xFF]))
            return Encoding.BigEndianUnicode.GetString(data, 2, data.Length - 2);

        bool marked = data.AsSpan().StartsWith((ReadOnlySpan<byte>)[0xEF, 0xBB, 0xBF]);
        Match declared = DeclaredEncoding().Match(Encoding.ASCII.GetString(data, 0, Math.Min(data.Length, 200)));
        Encoding encoding = !marked && declared.Success ? EncodingNamed(declared.Groups[1].Value) : new UTF8Encoding(false, true);

        try
        {
            return encoding.GetString(marked ? data.AsSpan(3) : data);
        }
        catch (DecoderFallbackException e)
        {
            throw new XmlException(e.Message);
        }
    }

    private static Encoding EncodingNamed(string name)
    {
        try
        {
            return Encoding.GetEncoding(name, EncoderFallback.ExceptionFallback, DecoderFallback.ExceptionFallback);
        }
        catch (ArgumentException)
        {
            throw new XmlException($"encodage inconnu : {name}");
        }
    }

    [GeneratedRegex(@"<!ENTITY")]
    private static partial Regex EntityDeclaration();

    [GeneratedRegex(@"&([A-Za-z_:][\w.:-]*);")]
    private static partial Regex EntityReference();

    [GeneratedRegex(@"\A\s*<\?xml[^>]*?encoding\s*=\s*[""']([A-Za-z0-9._-]+)[""']")]
    private static partial Regex DeclaredEncoding();
}
