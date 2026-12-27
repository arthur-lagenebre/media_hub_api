using MediaHub.Scan;

namespace MediaHub.Tests;

/// <summary>Le texte tel que le scan le range et le compare : les valeurs attendues sont celles de `fold`, `initial`, `sort_key`, `clean_text`, `strip`, `split` et `normalize` du hub Python.</summary>
public sealed class ScanTextTests
{
    [Theory]
    [InlineData("Éden", "E")]
    [InlineData("e\u0301t", "E")]
    [InlineData("\u0301a", "A")]
    [InlineData("« L’Été »", "L")]
    [InlineData("  zorro", "Z")]
    [InlineData("Œuvre", "O")]
    [InlineData("æsir", "A")]
    [InlineData("1984", "#")]
    [InlineData("½", "#")]
    [InlineData("Ночь", "#")]
    [InlineData("東京", "#")]
    [InlineData("ß", "#")]
    [InlineData("ﬁn", "#")]
    [InlineData("ﬆop", "ST")]
    [InlineData("_a", "A")]
    [InlineData("ırmak", "I")]
    [InlineData("İzmir", "I")]
    [InlineData("😀 b", "B")]
    [InlineData("…", "#")]
    [InlineData("", "#")]
    [InlineData(null, "#")]
    public void ATitleIsFiledUnderItsFirstLetter(string? title, string expected) => Assert.Equal(expected, ScanText.Initial(title));

    [Fact]
    public void AMissingTextFoldsToNothing() => Assert.Equal("", ScanText.Fold(null));

    [Theory]
    [InlineData("Rocky 2", "rocky 000002")]
    [InlineData("1234567 a 12", "1234567 a 000012")]
    [InlineData("Été 1.5", "ete 000001.000005")]
    [InlineData("a\u200b\u00adb\u200d1", "ab000001")]
    [InlineData("1\u200b2", "000012")]
    [InlineData("n° ٣", "n° 00000٣")]
    [InlineData("😀", "😀")]
    [InlineData("", "")]
    public void NumbersAreSortedAsNumbers(string title, string expected) => Assert.Equal(expected, ScanText.SortKey(title));

    [Theory]
    [InlineData("\ufeff Titre \u200e", "Titre")]
    [InlineData("a\u00adb\u2060c", "abc")]
    [InlineData("a\u200cb\u200dc", "a\u200cb\u200dc")]
    [InlineData("👨\u200d👩", "👨\u200d👩")]
    [InlineData("a  b", "a  b")]
    [InlineData("a\u0301\u0007", "a\u0301\u0007")]
    [InlineData("a\U000e0001b", "ab")]
    [InlineData(" \u200b ", "")]
    [InlineData("", "")]
    [InlineData(null, "")]
    public void InvisibleCharactersAreRemovedButTheJoiners(string? text, string expected) => Assert.Equal(expected, ScanText.Clean(text));

    [Theory]
    [InlineData(" \t\u001c\u0085\u3000a b\u2003\u001f\n", "a b")]
    [InlineData("\u200ba", "\u200ba")]
    [InlineData("", "")]
    public void EveryBlankOfTheEdgesIsRemoved(string text, string expected) => Assert.Equal(expected, ScanText.Strip(text));

    [Theory]
    [InlineData(" un  deux\u001ctrois\u3000quatre\n", "un|deux|trois|quatre")]
    [InlineData("un", "un")]
    [InlineData(" ", "")]
    [InlineData("", "")]
    public void WordsAreWhatBlanksSeparate(string text, string expected) => Assert.Equal(expected, string.Join('|', ScanText.Words(text)));

    [Theory]
    [InlineData("AC/DC — Back_in  Black!", "ac dc back_in black")]
    [InlineData("L’Été №5 ½ Ⅳ", "l été 5 ½ ⅳ")]
    [InlineData("東京・大阪", "東京 大阪")]
    [InlineData("𐐀 😀 b", "𐐨 b")]
    [InlineData("nʰ-ǅ", "nʰ ǆ")]
    [InlineData("(…)", "")]
    [InlineData(null, "")]
    public void OnlyWordsCountBetweenTwoTitles(string? text, string expected) => Assert.Equal(expected, ScanText.Normalize(text));

    [Theory]
    [InlineData("7", 3, "007")]
    [InlineData("123", 3, "123")]
    [InlineData("1234", 3, "1234")]
    [InlineData("𝟕", 3, "00𝟕")]
    [InlineData("", 2, "00")]
    public void ANumberIsFilledWithZeros(string digits, int width, string expected) => Assert.Equal(expected, ScanText.ZeroFill(digits, width));

    [Theory]
    [InlineData("é😀", 2)]
    [InlineData("e\u0301", 2)]
    [InlineData("", 0)]
    public void ACharacterIsACodePoint(string text, int expected) => Assert.Equal(expected, ScanText.Length(text));

    [Theory]
    [InlineData("7", true, 7L)]
    [InlineData("0123", true, 123L)]
    [InlineData("٣٤", true, 34L)]
    [InlineData("𝟕𝟖", true, 78L)]
    [InlineData("9223372036854775807", true, long.MaxValue)]
    [InlineData("²", false, null)]
    [InlineData("½", false, null)]
    [InlineData("1a", false, null)]
    [InlineData("-1", false, null)]
    [InlineData("", false, null)]
    public void DecimalDigitsOfAnyScriptMakeANumber(string text, bool isDecimal, long? value)
    {
        Assert.Equal(isDecimal, ScanText.IsDecimal(text));

        if (value is not null)
            Assert.Equal(value, ScanText.DecimalValue(text));
    }

    [Fact]
    public void ANumberTooLongIsNotCutSilently() => Assert.Throws<OverflowException>(() => ScanText.DecimalValue("9223372036854775808"));

    [Theory]
    [InlineData("a", "a", 0)]
    [InlineData("", "", 0)]
    [InlineData("a", "b", -1)]
    [InlineData("b", "a", 1)]
    [InlineData("a", "a\0", -1)]
    [InlineData("a", "ab", -1)]
    [InlineData("ab", "a", 1)]
    [InlineData("Z", "a", -1)]
    [InlineData("\uffee", "😀", -1)]
    [InlineData("😀", "\uffee", 1)]
    [InlineData(null, "", -1)]
    [InlineData("", null, 1)]
    [InlineData(null, null, 0)]
    public void TextsAreOrderedByCodePoint(string? left, string? right, int expected)
    {
        string? copy = left is null ? null : new string(left.AsSpan());

        Assert.Equal(expected, Math.Sign(ScanText.CompareCodePoints(copy, right)));
        Assert.Equal(expected, Math.Sign(ScanText.CodePointOrder.Compare(left, right)));
    }

    /// <summary>Sous Windows, l'ordre de `sorted(folder.iterdir())` ignore la casse ; ailleurs, les majuscules passent devant.</summary>
    [Fact]
    public void NamesOfAFolderFollowTheOrderOfTheSystem() => Assert.Equal(OperatingSystem.IsWindows() ? ["a", "b", "C", "É", "\uffee", "😀"] : ["C", "a", "b", "É", "\uffee", "😀"], new[] { "😀", "b", "\uffee", "É", "C", "a" }.Order(ScanText.NameOrder));
}
