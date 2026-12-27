using System.Text;
using MediaHub.Scan;
using MediaWorkshop.Common;

namespace MediaHub.Data;

/// <summary>Comparer des noms au-delà de l'ASCII, le seul alphabet que SQLite plie.</summary>
public static class CaseFolding
{
    /// <summary>Sans la casse, les accents comptent : « É » vaut « é », « ß » vaut « ss ».</summary>
    public static string Fold(string text) => ScanText.CaseFold(text);

    /// <summary>Sans la casse ni les accents : pour chercher et pour classer.</summary>
    public static string Key(string text) => ScanText.Fold(text);

    /// <summary>Un nom tel qu'on en compare deux : formes de compatibilité, guillemets courbes, casse, accents et espaces ne comptent pas.</summary>
    public static string Comparable(string text) => Squeeze(Key(TextTools.StraightQuotes(ScanText.ToForm(text, NormalizationForm.FormKC))));

    /// <summary>Les blancs des bords retirés, ceux du milieu réduits à une espace.</summary>
    public static string Squeeze(string text) => string.Join(' ', ScanText.Words(text));

    /// <summary>Le nombre de caractères, un emoji comptant pour un.</summary>
    public static int Length(string text) => text.EnumerateRunes().Count();
}
