using MediaHub.Data;

namespace MediaHub.Tests;

/// <summary>Comparer des noms sans la casse, sans les accents ou sans les blancs en trop : les valeurs attendues sont celles de `casefold`, `fold`, `labels.same` et `split` du hub Python.</summary>
public sealed class CaseFoldingTests
{
    [Theory]
    [InlineData("ÉTÉ Œuvre", "été œuvre")]
    [InlineData("e\u0301", "e\u0301")]
    [InlineData("Straße", "strasse")]
    [InlineData("STRAẞE", "strasse")]
    [InlineData("ΟΔΟΣ", "οδοσ")]
    [InlineData("οδός", "οδόσ")]
    [InlineData("Ночь", "ночь")]
    [InlineData("ı", "ı")]
    [InlineData("ſ", "s")]
    [InlineData("µ", "μ")]
    [InlineData("ǅ", "ǆ")]
    [InlineData("Ⅳ Ａ", "ⅳ ａ")]
    [InlineData("𐐀", "𐐨")]
    [InlineData("東京 😀 1", "東京 😀 1")]
    [InlineData(" A  B ", " a  b ")]
    [InlineData("İ ŉ ǰ", "i\u0307 \u02bcn j\u030c")]
    [InlineData("ꭰ", "Ꭰ")]
    [InlineData("ﬁ", "fi")]
    [InlineData("", "")]
    public void WithoutCaseTheAccentsStillCount(string text, string expected) => Assert.Equal(expected, CaseFolding.Fold(text));

    [Theory]
    [InlineData("ÉTÉ à Nîmes", "ete a nimes")]
    [InlineData("e\u0301", "e")]
    [InlineData("Œil Æsop œ æ", "oil asop o a")]
    [InlineData("Straße", "strasse")]
    [InlineData("STRAẞE", "strasse")]
    [InlineData("Οδός", "οδοσ")]
    [InlineData("Ёлка Йод", "елка иод")]
    [InlineData("İstanbul ı", "istanbul ı")]
    [InlineData("Ångström Łódź Øre", "angstrom łodz øre")]
    [InlineData("L’été", "l’ete")]
    [InlineData("東京 😀 1", "東京 😀 1")]
    [InlineData(" A  B ", " a  b ")]
    [InlineData("की के", "की के")]
    [InlineData("한", "\u1112\u1161\u11ab")]
    [InlineData("ไม้", "ไม")]
    [InlineData("ſ", "s")]
    [InlineData("", "")]
    public void ASearchIgnoresCaseAndAccents(string text, string expected) => Assert.Equal(expected, CaseFolding.Key(text));

    [Fact]
    public void AKoreanSyllableIsFoundByItsBeginning() => Assert.Contains(CaseFolding.Key("하"), CaseFolding.Key("한국"), StringComparison.Ordinal);

    [Theory]
    [InlineData("  L’Été \t indien ", "l'ete indien")]
    [InlineData("“Été”", "\"ete\"")]
    [InlineData("‘L’été’", "‘l’ete’")]
    [InlineData("ＡＢＣ　１２", "abc 12")]
    [InlineData("ﬁn", "fin")]
    [InlineData("Ⅳ", "iv")]
    [InlineData("№ 5", "no 5")]
    [InlineData("Straße", "strasse")]
    [InlineData("A\u00a0B", "a b")]
    [InlineData("a-b.c", "a-b.c")]
    [InlineData("की\u001cके", "की के")]
    [InlineData("ﬁn\ufffeÉ", "fin\ufffee")]
    [InlineData(" ", "")]
    [InlineData("", "")]
    public void TwoNamesAreComparedWithoutTheirTypography(string text, string expected) => Assert.Equal(expected, CaseFolding.Comparable(text));

    [Theory]
    [InlineData("  a   b  ", "a b")]
    [InlineData("a\t\r\n\u00a0\u2003\u3000\u0085b", "a b")]
    [InlineData("a\u200bb", "a\u200bb")]
    [InlineData("É  é", "É é")]
    [InlineData("ab", "ab")]
    [InlineData("\u001ca\u001d \u001e\u001fb", "a b")]
    [InlineData(" \n ", "")]
    [InlineData("", "")]
    public void BlanksAreReducedToOneSpace(string text, string expected) => Assert.Equal(expected, CaseFolding.Squeeze(text));

    [Theory]
    [InlineData("", 0)]
    [InlineData("été", 3)]
    [InlineData("e\u0301", 2)]
    [InlineData("😀", 1)]
    [InlineData("a😀b😀", 4)]
    [InlineData("👨‍👩‍👧", 5)]
    public void AnEmojiCountsForOneCharacter(string text, int expected) => Assert.Equal(expected, CaseFolding.Length(text));
}
