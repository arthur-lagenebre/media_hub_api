using System.Net;
using System.Text.Json;
using MediaHub.Catalog;
using MediaHub.Data;
using MediaHub.Media;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;

namespace MediaHub.Tests;

/// <summary>Une bibliothèque peut être un dossier ou un disque entier (« D:\ », « / ») : ce qui est posé à côté des fichiers se retrouve dans les deux cas. L'envoi des fichiers est dans MediaFilesTests.</summary>
public sealed class LibraryPathTests : IDisposable
{
    private readonly string _folder = Directory.CreateTempSubdirectory("media-hub-api-").FullName;

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        Directory.Delete(_folder, true);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void SubtitlesBesideAVideoGiveTheirLanguage(bool wholeDisk)
    {
        foreach (string name in new[] { "Film.mkv", "Film.fr.srt", "Film.en.forced.srt", "Autre.de.srt" })
            File.WriteAllBytes(Path.Combine(_folder, name), []);

        (string root, string prefix) = Library(wholeDisk);

        Assert.Equal(["fr"], Subtitles(root, prefix + "Film.mkv"));
    }

    [Fact]
    public void SubtitlesOutsideTheLibraryAreNotRead()
    {
        string inside = Path.Combine(_folder, "Films");
        Directory.CreateDirectory(inside);
        File.WriteAllBytes(Path.Combine(_folder, "Film.fr.srt"), []);

        Assert.Empty(Subtitles(inside, "../Film.mkv"));
        Assert.Empty(Subtitles(Path.GetPathRoot(_folder)!, ""));
    }

    [Theory]
    [InlineData(false, "", HttpStatusCode.OK)]
    [InlineData(true, "", HttpStatusCode.OK)]
    [InlineData(false, "../", HttpStatusCode.NotFound)]
    public async Task TheCoverOfAMissingAlbumIsShown(bool wholeDisk, string outside, HttpStatusCode status)
    {
        byte[] cover = [0x89, .. "PNG\r\n\u001a\n"u8];
        string music = Path.Combine(_folder, "Musique");
        Directory.CreateDirectory(music);
        File.WriteAllBytes(Path.Combine(music, "a.png"), cover);
        File.WriteAllBytes(Path.Combine(_folder, "a.png"), cover);
        (string root, string prefix) = Library(wholeDisk, music);

        await using var hub = new LocalHub(x => x.MapCorrections(), services =>
        {
            HubConfig config = services.Select(x => x.ImplementationInstance).OfType<HubConfig>().Single() with { Libraries = [new MediaLibrary("musique", "Musique", "music", root)] };
            var database = new Database(config.DatabasePath);
            database.Execute("INSERT INTO items(id, lib, type, title, sort, meta) VALUES('i1', 'musique', 'album', 'Homework', 'homework', '{\"artist_id\": \"daft\"}')");
            database.Execute("INSERT INTO kv(key, value) VALUES('wanted:musique', @1)", JsonSerializer.Serialize(new { daft = new[] { new { key = "k1", cover = prefix + outside + "a.png" } } }));
            services.AddSingleton(config).AddSingleton(database).AddSingleton<Images>().AddSingleton<DerivedCache>().AddSingleton<SagaFile>();
        });
        await hub.StartAsync();

        HttpResponseMessage reply = await hub.GetAsync("/img/wanted/musique/daft/k1");

        if (status == HttpStatusCode.NotFound)
            await LocalHub.Refused(status, "pas de pochette", reply);
        else
            Assert.Equal(cover, await reply.EnsureSuccessStatusCode().Content.ReadAsByteArrayAsync(TestContext.Current.CancellationToken));
    }

    /// <summary>La bibliothèque, et ce qui mène de là au dossier voulu.</summary>
    private (string Root, string Prefix) Library(bool wholeDisk, string? folder = null)
    {
        string wanted = folder ?? _folder, disk = Path.GetPathRoot(wanted)!;

        return wholeDisk ? (disk, Path.GetRelativePath(disk, wanted).Replace('\\', '/') + "/") : (wanted, "");
    }

    private IReadOnlyList<string> Subtitles(string root, string path)
    {
        var config = new HubConfig([new MediaLibrary("films", "Films", "movies", root)], _folder, IPAddress.Loopback, 0, false);
        const string probe = """{"video": {"width": 1920, "height": 1080}}""";

        return new VideoBadgeReader(config).Read(new EntryRow("f1", "i1", "films", path, "video", null, null, null, "Film", "", 0, 0, default, probe, 0))!.Subs;
    }
}
