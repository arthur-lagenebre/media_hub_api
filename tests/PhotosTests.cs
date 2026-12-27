using System.Net;
using MediaHub.Catalog;
using MediaHub.Http;

namespace MediaHub.Tests;

/// <summary>Où se trouve la photo d'un artiste ou d'une personne, et ce qui reste quand on la remplace. Sans ffmpeg : l'image est gardée telle quelle.</summary>
public sealed class PhotosTests : IDisposable
{
    private static readonly byte[] Png = [0x89, .. "PNG\r\n\u001a\n"u8];
    private static readonly byte[] Webp = "RIFF\0\0\0\0WEBPVP8 "u8.ToArray();

    private readonly string _folder = Directory.CreateTempSubdirectory("media-hub-api-").FullName;
    private readonly HubConfig _config;
    private readonly string _artists;
    private readonly string _home;

    public PhotosTests()
    {
        _config = new HubConfig([], _folder, IPAddress.Loopback, 0, false);
        _artists = Directory.CreateDirectory(Path.Combine(_folder, "artists")).FullName;
        _home = Directory.CreateDirectory(Path.Combine(_folder, "Artiste")).FullName;
    }

    public void Dispose() => Directory.Delete(_folder, true);

    [Fact]
    public void ThePhotoOfTheMediaFolderComesFirst()
    {
        Assert.Null(Photos.OfArtist(_artists, "a", "", _home));
        Put(_artists, "a.webp");
        Assert.Equal("artists/a.webp", Shown(Photos.OfArtist(_artists, "a", "", _home)));
        Put(_artists, "a.jpg");
        Assert.Equal("artists/a.jpg", Shown(Photos.OfArtist(_artists, "a", "", null)));
        Put(_home, "artist.webp");
        Assert.Equal("Artiste/artist.webp", Shown(Photos.OfArtist(_artists, "a", "", _home)));
    }

    [Fact]
    public void AnOldNameIsBroughtUpToDate()
    {
        Put(_artists, "m-1.png");
        Assert.Equal("artists/a.png", Shown(Photos.OfArtist(_artists, "a", "m-1", null)));
        Put(_artists, "custom-b.jpg");
        Put(_artists, "m-2.jpg");
        Assert.Equal("artists/b.jpg", Shown(Photos.OfArtist(_artists, "b", "m-2", null)));
        Assert.Equal(["a.png", "b.jpg", "m-2.jpg"], Files(_artists));

        Put(_folder, "secret.jpg");
        Assert.Null(Photos.OfArtist(_artists, "c", "../secret", null));
    }

    /// <summary>Un dossier occupe le nom d'aujourd'hui : la photo garde l'ancien.</summary>
    [Fact]
    public void AnOldNameThatCannotChangeStaysUsable()
    {
        Put(_artists, "m-1.png");
        Directory.CreateDirectory(Path.Combine(_artists, "a.png", "x"));

        Assert.Equal("artists/m-1.png", Shown(Photos.OfArtist(_artists, "a", "m-1", null)));
    }

    [Fact]
    public void ANewPhotoReplacesTheOthers()
    {
        string folder = Path.Combine(_folder, "nouveau");
        Photos.Store(folder, "a", [1], ".jpg");
        Put(folder, "b.jpg");

        Assert.Equal("nouveau/a.webp", Shown(Photos.Store(folder, "a", [2], ".webp")));
        Assert.Equal(["a.webp", "b.jpg"], Files(folder));
        Assert.Equal([2], Photos.Read(Path.Combine(folder, "a.webp")));
    }

    [Fact]
    public async Task AnArtistKeepsOnePhoto()
    {
        foreach (string name in new[] { "a.jpg", "custom-a.png", "m-1.webp", "b.jpg" })
            Put(_artists, name);

        Put(_home, "artist.webp");
        await Photos.SaveArtistAsync(_config, "a", Png, _home, null, "m-1", TestContext.Current.CancellationToken);
        Assert.Equal(["a.png", "b.jpg"], Files(_artists));
        Assert.Empty(Files(_home));

        await Photos.SaveArtistAsync(_config, "a", Webp, null, null, "", TestContext.Current.CancellationToken);
        Assert.Equal(["a.webp", "b.jpg"], Files(_artists));
    }

    [Fact]
    public async Task ThePhotoOfAPersonIsTheOneSentElseTheOneOfTmdb()
    {
        Assert.Null(Photos.OfPerson(_config, 5));
        Put(Directory.CreateDirectory(Path.Combine(_folder, "tmdb")).FullName, "person-5.jpg");
        Assert.Equal(("tmdb/person-5.jpg", null), (Shown(Photos.OfPerson(_config, 5)), Photos.OwnOfPerson(_config, 5)));

        await Photos.SavePersonAsync(_config, 5, Png, null, TestContext.Current.CancellationToken);
        Assert.Equal(("people/5.png", "people/5.png"), (Shown(Photos.OfPerson(_config, 5)), Shown(Photos.OwnOfPerson(_config, 5))));
    }

    [Fact]
    public async Task ADiskThatRefusesIsA500()
    {
        HttpError unread = Assert.Throws<HttpError>(() => Photos.Read(Path.Combine(_folder, "absent")));
        Assert.Equal(500, unread.Status);
        Assert.StartsWith("photo illisible : ", unread.Message);

        File.WriteAllText(Path.Combine(_folder, "people"), "un fichier à la place du dossier");
        HttpError unwritten = await Assert.ThrowsAsync<HttpError>(() => Photos.SavePersonAsync(_config, 5, Png, null, TestContext.Current.CancellationToken));
        Assert.Equal(500, unwritten.Status);
        Assert.StartsWith("photo non enregistrée : ", unwritten.Message);
    }

    private static void Put(string folder, string name) => File.WriteAllText(Path.Combine(folder, name), "x");

    private string? Shown(string? path) => path is null ? null : Path.GetRelativePath(_folder, path).Replace('\\', '/');

    private static string[] Files(string folder) => [.. Directory.GetFiles(folder).Select(x => Path.GetFileName(x)).Order(StringComparer.Ordinal)];
}
