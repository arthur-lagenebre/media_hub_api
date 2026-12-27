namespace MediaHub.Tests;

/// <summary>Le chemin est donné par rapport à la racine du disque des essais : la règle est la même sous Windows et sous Linux.</summary>
public sealed class DiskPathTests
{
    private static readonly string Disk = Path.GetPathRoot(Path.GetTempPath())!;

    [Theory]
    [InlineData("Films/a.mkv", "Films", true)]
    [InlineData("Films/Alien/a.mkv", "Films", true)]
    [InlineData("a", "", true)]
    [InlineData("Films/a.mkv", "", true)]
    [InlineData("Films", "Films", false)]
    [InlineData("", "", false)]
    [InlineData("Films2/a.mkv", "Films", false)]
    [InlineData("Films", "Films/Alien", false)]
    [InlineData("", "Films", false)]
    public void OnlyWhatTheFolderHoldsIsBelowIt(string path, string folder, bool expected) => Assert.Equal(expected, DiskPath.IsBelow(Full(path), Full(folder)));

    [Fact]
    public void TheCaseCountsUnlessToldOtherwise()
    {
        Assert.False(DiskPath.IsBelow(Full("FILMS/a.mkv"), Full("films")));
        Assert.True(DiskPath.IsBelow(Full("FILMS/a.mkv"), Full("films"), StringComparison.OrdinalIgnoreCase));
    }

    private static string Full(string path) => Disk + path.Replace('/', Path.DirectorySeparatorChar);
}
