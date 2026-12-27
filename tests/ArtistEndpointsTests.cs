using System.Text.Json.Nodes;
using MediaHub.Catalog;

namespace MediaHub.Tests;

/// <summary>La fiche d'un artiste et celle d'une personne.</summary>
public sealed class ArtistEndpointsTests : IAsyncLifetime
{
    private readonly CatalogHub _hub = new(x =>
    {
        x.MapArtist();
        x.MapPerson();
    });

    public async ValueTask InitializeAsync() => await _hub.StartAsync();

    public ValueTask DisposeAsync() => _hub.DisposeAsync();

    // ---- un artiste

    [Fact]
    public async Task AnArtistHasAlbumsAndCollaborations()
    {
        Albums();
        JsonObject page = await _hub.JsonAsync("/api/artist/musique/x");

        Assert.Equal(["library", "id", "name", "tracks", "albums", "collaborations", "genres", "genres_linkable", "duration", "wanted", "photo", "info"], page.Select(x => x.Key));
        Assert.Equal(("Moi", "a1 a2", "c", 300, false), ((string)page["name"]!, CatalogHub.Of(page["albums"]), CatalogHub.Of(page["collaborations"]), (int)page["duration"]!, (bool)page["photo"]!));
        Assert.Equal(["t1 Moi", "t2 Moi feat. Y", "t3 Moi"], page["tracks"]!.AsArray().Select(x => $"{x!["id"]} {x["artist"]}"));
        Assert.Equal("""{"id":"t1","title":"Titre t1","artist":"Moi","album":"a1","item":"a1","duration":100,"cover":"/img/item/a1","file":"/media/t1/file"}""", page["tracks"]![0]!.ToJsonString());
        Assert.Equal("""["Rock","Jazz"]""", page["genres"]!.ToJsonString());
        Assert.Equal("Groupe", (string)page["info"]!["facts"]!);
    }

    [Fact]
    public async Task CorrectionsReplaceTheTags()
    {
        Albums();
        _hub.Keep("artistedit:musique:x", "{'name': 'Neuf', 'genres': ['Rock', 'Rare'], 'mbid': '0383dadf-2a4e-4d10-a46a-e9e041da8eb3'}");
        JsonObject page = await _hub.JsonAsync("/api/artist/musique/x", _hub.Chief);

        Assert.Equal(("Neuf", """["Rock","Rare"]""", """["Rock"]""", """["name","genres","mbid"]"""), ((string)page["name"]!, page["genres"]!.ToJsonString(), page["genres_linkable"]!.ToJsonString(), page["edited"]!.ToJsonString()));
        Assert.Equal(["t1 Neuf", "t2 Moi feat. Y", "t3 Neuf"], page["tracks"]!.AsArray().Select(x => $"{x!["id"]} {x["artist"]}"));
        Assert.Equal(["Neuf", "Neuf"], page["albums"]!.AsArray().Select(x => (string)x!["grp"]!));
        Assert.Equal("Moi & Toi", (string)page["collaborations"]![0]!["grp"]!);
        Assert.Equal("Groupe", (string)page["info"]!["facts"]!);

        _hub.Keep("artist:0383dadf-2a4e-4d10-a46a-e9e041da8eb3", "{'info': {'type': 'Choir'}}");
        Assert.Equal("Chœur", (string)(await _hub.JsonAsync("/api/artist/musique/x"))["info"]!["facts"]!);
        Assert.False((await _hub.JsonAsync("/api/artist/musique/x")).ContainsKey("edited"));
    }

    [Fact]
    public async Task ACollaboratorIsNamedByTheirCredit()
    {
        Albums();
        JsonObject page = await _hub.JsonAsync("/api/artist/musique/y");

        Assert.Equal(("Toi", "", "c", "Orchestre"), ((string)page["name"]!, CatalogHub.Of(page["albums"]), CatalogHub.Of(page["collaborations"]), (string)page["info"]!["facts"]!));
    }

    [Fact]
    public async Task OnlyFiveGenresAreShown()
    {
        _hub.Item("a", "musique", "album", "{'artist_id': 'x'}", genres: "['f', 'e', 'd', 'c', 'b', 'a']");
        _hub.Item("b", "musique", "album", "{'artist_id': 'x'}", genres: "['f']");
        JsonObject page = await _hub.JsonAsync("/api/artist/musique/x");

        Assert.Equal(("""["f","a","b","c","d"]""", false), (page["genres"]!.ToJsonString(), page.ContainsKey("info")));
    }

    [Fact]
    public async Task MissingAlbumsAreShown()
    {
        Albums();
        _hub.Keep("wanted:musique", "{'x': [{'year': '1990', 'title': 'Un', 'cover': 'a.jpg', 'key': 'k'}, {'year': '', 'title': 'Deux'}], 'y': [{'title': 'Autre'}]}");

        Assert.Equal("""[{"year":"1990","title":"Un","cover":"/img/wanted/musique/x/k"},{"year":"","title":"Deux","cover":""}]""", (await _hub.JsonAsync("/api/artist/musique/x"))["wanted"]!.ToJsonString());
    }

    /// <summary>La photo vient du dossier de l'artiste, qu'un album dont il est l'artiste principal donne.</summary>
    [Fact]
    public async Task ThePhotoIsInTheFolderOfTheArtist()
    {
        Albums();
        string folder = Directory.CreateDirectory(Path.Combine(_hub.Config.Library("musique")!.Path, "Moi")).FullName;
        File.WriteAllText(Path.Combine(folder, "artist.webp"), "x");

        JsonObject mine = await _hub.JsonAsync("/api/artist/musique/x");
        Assert.Equal((true, "/img/artist/musique/x"), ((bool)mine["photo"]!, (string)mine["image"]!));
        Assert.False((bool)(await _hub.JsonAsync("/api/artist/musique/y"))["photo"]!);
    }

    [Fact]
    public async Task AnUnknownArtistIsRefused()
    {
        Albums();
        _hub.Db.Execute("INSERT INTO rights(user_id, lib, view, play, download) VALUES('bob', 'musique', 0, 0, 0)");

        Assert.Equal("404 artiste inconnu", await _hub.SaidAsync("/api/artist/musique/z"));
        Assert.Equal("404 pas une bibliothèque de musique", await _hub.SaidAsync("/api/artist/films/x"));
        Assert.StartsWith("403 ", await _hub.SaidAsync("/api/artist/musique/x", _hub.Bob));
        Assert.Equal("404 bibliothèque inconnue", await _hub.SaidAsync("/api/artist/absente/x"));
    }

    // ---- une personne

    [Fact]
    public async Task APersonHasFilmsByLibrary()
    {
        People();
        JsonObject page = await _hub.JsonAsync("/api/person?name=%20eric%20%20DURAND");

        Assert.Equal(["name", "roles", "results", "enrichable", "missing", "info"], page.Select(x => x.Key));
        Assert.Equal(("Éric Durand", """{"director":1,"actor":3}""", true), ((string)page["name"]!, page["roles"]!.ToJsonString(), (bool)page["enrichable"]!));
        Assert.Equal(("films series", "b a", "s"), (CatalogHub.Of(page["results"]), CatalogHub.Of(page["results"]![0]!["items"]), CatalogHub.Of(page["results"]![1]!["items"])));
        Assert.Equal("""[{"tmdb":9,"title":"Neuf","year":"2000","rank":1,"cover":"","role":"Lui"},{"tmdb":10,"title":"","year":"","rank":2,"cover":"","role":""}]""", page["missing"]!.ToJsonString());
        Assert.Equal("""{"biography":"Corrigée","department":"Acting","birthday":"1950-01-01","deathday":"","place_of_birth":"","photo":false,"own_photo":false,"tmdb":5}""", page["info"]!.ToJsonString(Http.Reply.Options));
    }

    [Fact]
    public async Task ThePhotoSentReplacesTheOneOfTmdb()
    {
        People();
        File.WriteAllText(Path.Combine(Directory.CreateDirectory(Path.Combine(_hub.Config.Data, "tmdb")).FullName, "person-5.jpg"), "x");
        Assert.Equal((true, false), await PhotosAsync());
        File.WriteAllText(Path.Combine(Directory.CreateDirectory(Path.Combine(_hub.Config.Data, "people")).FullName, "5.webp"), "x");
        Assert.Equal((true, true), await PhotosAsync());

        async Task<(bool, bool)> PhotosAsync() => (await _hub.JsonAsync("/api/person?name=eric%20durand"))["info"] is { } info ? ((bool)info["photo"]!, (bool)info["own_photo"]!) : default;
    }

    [Fact]
    public async Task APersonOfAHiddenLibraryIsUnknown()
    {
        People();

        Assert.Equal("""200 {"name":"Zoé Rare","roles":{"director":0,"actor":0},"results":[],"enrichable":false}""", await _hub.SaidAsync("/api/person?name=Zo%C3%A9%20%20Rare", _hub.Bob));
        Assert.Equal("s", CatalogHub.Of((await _hub.JsonAsync("/api/person?name=zoe%20rare"))["results"]![0]!["items"]));
        JsonObject shared = await _hub.JsonAsync("/api/person?name=eric%20durand", _hub.Bob);
        Assert.Equal(("films", """{"director":1,"actor":2}"""), (CatalogHub.Of(shared["results"]), shared["roles"]!.ToJsonString()));
    }

    [Fact]
    public async Task ANameIsExpected()
    {
        Assert.Equal("400 nom attendu : /api/person?name=<nom>", await _hub.SaidAsync("/api/person?name=%20"));
        Assert.Equal("400 nom trop long (200 caractères au plus)", await _hub.SaidAsync($"/api/person?name={new string('a', 201)}"));
        Assert.StartsWith("200 ", await _hub.SaidAsync($"/api/person?name={new string('a', 200)}"));
    }

    // ---- outils

    private void Albums()
    {
        _hub.Item("a1", "musique", "album", "{'artist_id': 'x', 'artist_mbid': 'inconnu', 'artist_dir': 'Moi'}", grp: "Moi", year: "1980", genres: "['Rock']");
        _hub.Item("a2", "musique", "album", "{'artist_id': 'x', 'artist_mbid': 'mx'}", grp: "Moi", year: "1990", genres: "['Rock', 'Jazz']");
        _hub.Item("c", "musique", "album", "{'artist_id': 'x', 'credits': [{'id': 'x', 'name': 'Moi', 'mbid': 'mx'}, {'id': 'y', 'name': 'Toi', 'mbid': 'my'}]}", grp: "Moi & Toi", year: "1970");
        _hub.Entry("t1", "a1", "musique", "audio", "{'info': {'artist': 'Moi'}}");
        _hub.Entry("t2", "a2", "musique", "audio", "{'info': {'artist': 'Moi feat. Y'}}");
        _hub.Entry("t3", "c", "musique", "audio");
        _hub.Keep("artist:mx", "{'info': {'type': 'Group'}}");
        _hub.Keep("artist:my", "{'info': {'type': 'Orchestra'}}");
    }

    private void People()
    {
        _hub.Item("a", "films", "movie", "{'tmdb': 1, 'directors': ['Éric Durand'], 'actors': ['Éric Durand'], 'person_ids': {'Éric Durand': 5}}", year: "1980");
        _hub.Item("b", "films", "movie", "{'actors': ['Éric Durand']}", year: "1990");
        _hub.Item("s", "series", "show", "{'actors': ['éric durand', 'Zoé Rare']}");
        _hub.Keep("personinfo:5", "{'films': [{'tmdb': 1, 'title': 'Un'}, {'tmdb': 9, 'title': 'Neuf', 'year': 2000, 'role': 'Lui'}, {'tmdb': 'x'}, {'tmdb': 10}], 'info': {'biography': 'De TMDB', 'known_for_department': 'Acting', 'birthday': '1950-01-01'}}");
        _hub.Keep("personedit:5", "{'biography': 'Corrigée', 'birthday': ''}");
    }
}
