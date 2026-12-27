using System.Text;
using System.Xml;
using MediaHub.Books;

namespace MediaHub.Tests;

/// <summary>Le XML d'un livre lu en arbre : strict pour l'.opf, tolérant et borné pour un sommaire.</summary>
public sealed class MarkupTests
{
    [Fact]
    public void ADocumentIsReadAsATree()
    {
        var root = Markup.Parse("<?xml version='1.0'?><!-- note --><r xmlns='u' xmlns:p='v' a='1' p:a='2'>un<p:b>deux<c/></p:b> <b><![CDATA[<tr>]]>ois</b>fin<?x y?></r>"u8.ToArray());

        Assert.Equal(("u", "r", "1", "2", null), (root.Space, root.Local, root["a"], root["{v}a"], root["xmlns"]));
        Assert.Equal(2, root.Attributes.Count);
        Assert.Equal(["r", "b", "c", "b"], root.Descendants().Select(x => x.Local));
        Assert.Equal(("undeux <tr>oisfin", "un", ""), (root.AllText(), root.LeadingText(), root.Child("b")!.Child("c")!.LeadingText()));
        Assert.Equal(("v", "u", null, null), (root.Child("b")!.Space, root.Child("b", "u")!.Space, root.Child("b", "w")?.Space, root.Child("c")?.Space));
    }

    [Theory]
    [InlineData("")]
    [InlineData("<a>")]
    [InlineData("<a/><b/>")]
    [InlineData("<a>&eacute;</a>")]
    public void ABadDocumentIsRefused(string text) => Assert.ThrowsAny<XmlException>(() => Markup.Parse(Encoding.UTF8.GetBytes(text)));

    /// <summary>Le fichier nommé par la DTD n'est pas ouvert : il n'existe pas, et la lecture réussit.</summary>
    [Fact]
    public void ADtdIsReadButNotWhatItNames() => Assert.Equal("été", Markup.Parse("<!DOCTYPE a SYSTEM 'http://127.0.0.1:1/absent.dtd' [<!ENTITY e 'té'>]><a>é&e;</a>"u8.ToArray()).AllText());

    [Fact]
    public void ExpandedEntitiesHaveALimit()
    {
        string entities = string.Concat(Enumerable.Range(1, 8).Select(x => $"<!ENTITY e{x} '{string.Concat(Enumerable.Repeat($"&e{x - 1};", 10))}'>"));

        Assert.Throws<XmlException>(() => Markup.Parse(Encoding.UTF8.GetBytes($"<!DOCTYPE a [<!ENTITY e0 'a'>{entities}]><a>&e8;</a>")));
    }

    // ---- un sommaire

    [Theory]
    [InlineData("&eacute;t&eacute;", "été")]
    [InlineData("&lt;&amp;&gt;&quot;&apos;", "<&>\"'")]
    [InlineData("&inconnue;", "&inconnue;")]
    [InlineData("&#233;&#xE9;", "éé")]
    [InlineData("&nbsp;&hellip;", "\u00A0…")]
    public void AnHtmlEntityIsDecoded(string text, string expected) => Assert.Equal((expected, expected), (Lenient($"<a>{text}</a>").AllText(), Lenient($"<a b=\"{text}\"/>")["b"]));

    [Fact]
    public void ADeclaredEntityIsRefused()
    {
        Assert.Throws<XmlException>(() => Lenient("<!DOCTYPE a [<!ENTITY e 'x'>]><a>&e;</a>"));
        Assert.Equal("x", Lenient("<!DOCTYPE html PUBLIC '-//W3C//DTD XHTML 1.1//EN' 'http://127.0.0.1:1/absent.dtd'><a>x</a>").AllText());
    }

    [Fact]
    public void ElementsAreCounted()
    {
        Assert.Equal(3, Markup.ParseLenient("<a><b/><b/></a>"u8.ToArray(), 3).Descendants().Count());
        Assert.Throws<XmlException>(() => Markup.ParseLenient("<a><b/><b/></a>"u8.ToArray(), 2));
    }

    [Fact]
    public void TheEncodingIsTheOneOfTheFile()
    {
        byte[][] files =
        [
            "<a>é</a>"u8.ToArray(),
            [0xEF, 0xBB, 0xBF, .. "<a>é</a>"u8],
            [0xFF, 0xFE, .. Encoding.Unicode.GetBytes("<a>é</a>")],
            [0xFE, 0xFF, .. Encoding.BigEndianUnicode.GetBytes("<a>é</a>")],
            Encoding.Latin1.GetBytes("<?xml version='1.0' encoding='ISO-8859-1'?><a>é</a>"),
            [0xEF, 0xBB, 0xBF, .. "<?xml version='1.0' encoding=\"ISO-8859-1\"?><a>é</a>"u8]
        ];

        Assert.All(files, x => Assert.Equal("é", Markup.ParseLenient(x, 10).AllText()));
    }

    [Fact]
    public void AnUnreadableEncodingIsAnXmlError()
    {
        Assert.Throws<XmlException>(() => Lenient("<?xml version='1.0' encoding='inconnu'?><a/>"));
        Assert.Throws<XmlException>(() => Markup.ParseLenient(Encoding.Latin1.GetBytes("<a>é</a>"), 10));
        Assert.Throws<XmlException>(() => Markup.ParseLenient(Encoding.Latin1.GetBytes("<?xml version='1.0' encoding='us-ascii'?><a>é</a>"), 10));
    }

    private static Markup Lenient(string text) => Markup.ParseLenient(Encoding.UTF8.GetBytes(text), 10);
}
