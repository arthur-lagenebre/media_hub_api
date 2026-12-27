using System.Text.Json.Nodes;
using MediaHub.Catalog;
using MediaHub.Data;

namespace MediaHub.Tests;

/// <summary>Ce que l'administrateur corrige : artistes, liens, photos, albums, affiches, personnes. Sans ffmpeg.</summary>
public sealed class CorrectionEndpointsTests : IAsyncLifetime
{
    private const string Artist = "/api/artist/musique/x";
    private static readonly byte[] Png = [0x89, .. "PNG\r\n\u001a\n"u8];

    private readonly CatalogHub _hub = new(x => x.MapCorrections());
    private string _home = null!;

    public async ValueTask InitializeAsync()
    {
        await _hub.StartAsync();
        _home = Directory.CreateDirectory(Path.Combine(_hub.Config.Library("musique")!.Path, "Moi")).FullName;
        _hub.Item("a", "musique", "album", "{'artist_id': 'x', 'artist_mbid': 'mx', 'artist_dir': 'Moi'}", title: "Album", grp: "Moi");
        _hub.Item("b", "musique", "album", "{'artist_id': 'y'}", grp: "Toi");
        _hub.Item("f", "films", "movie");
        _hub.Item("l", "livres", "series");
        _hub.Keep("artist:mx", "{'info': {'links': [{'label': 'YouTube', 'url': 'https://youtube.com/x'}]}}");
        _hub.Keep("personinfo:5", "{'info': {'biography': 'De TMDB', 'birthday': '1950-01-01', 'deathday': '2000-01-01'}}");
    }

    public ValueTask DisposeAsync() => _hub.DisposeAsync();

    [Theory]
    [InlineData($"{Artist}/edit")]
    [InlineData($"{Artist}/links")]
    [InlineData($"{Artist}/links/remove")]
    [InlineData($"{Artist}/photo")]
    [InlineData($"{Artist}/photo/crop")]
    [InlineData("/api/item/a/edit")]
    [InlineData("/api/item/a/poster")]
    [InlineData("/api/person/5/sheet")]
    [InlineData("/api/person/5/photo")]
    [InlineData("/api/person/5/photo/crop")]
    [InlineData("/api/person/5/photo/remove")]
    public async Task OnlyTheAdministratorCorrects(string path) => Assert.StartsWith("403 ", await _hub.PostAsync(path, "{'name': 'x'}", _hub.Alice));

    // ---- un artiste

    [Fact]
    public async Task AnArtistIsCorrected()
    {
        Assert.Equal("""200 {"ok":true,"edited":["name","country"]}""", await _hub.PostAsync($"{Artist}/edit", "{'country': 'France', 'name': 'Neuf'}"));
        Assert.Equal("""200 {"ok":true,"edited":["country"]}""", await _hub.PostAsync($"{Artist}/edit", "{'name': null}"));
        Assert.Equal("400 rien à corriger", await _hub.PostAsync($"{Artist}/edit", "{}"));
        Assert.Equal("404 artiste inconnu", await _hub.PostAsync("/api/artist/musique/z/edit", "{'name': 'x'}"));
        Assert.Equal("""{"country": "France"}""", _hub.Kept("artistedit:musique:x"));
    }

    // ---- les liens

    [Fact]
    public async Task ALinkIsAddedThenForgotten()
    {
        Assert.Equal("YouTube=https://youtube.com/x Facebook=https://facebook.com/x MusicBrainz=https://musicbrainz.org/artist/mx", await LinksAsync("links", "{'url': ' https://facebook.com/x '}"));
        Assert.Equal("YouTube=https://youtube.com/x Facebook=https://facebook.com/x Mon site=http://a.fr MusicBrainz=https://musicbrainz.org/artist/mx", await LinksAsync("links", "{'url': 'http://a.fr', 'label': ' Mon   site '}"));
        await LinksAsync("links/remove", "{'url': 'https://facebook.com/x'}");
        Assert.Equal("""{"removed": [], "added": [{"label": "Mon site", "url": "http://a.fr"}]}""", _hub.Kept("artistlinks:mx"));
        await LinksAsync("links/remove", "{'url': 'http://a.fr'}");
        Assert.Null(_hub.Kept("artistlinks:mx"));
    }

    /// <summary>Un lien de MusicBrainz retiré se retient ; le remettre l'oublie, sans l'ajouter une seconde fois.</summary>
    [Fact]
    public async Task ALinkOfTheSheetIsHiddenThenShown()
    {
        Assert.Equal("MusicBrainz=https://musicbrainz.org/artist/mx", await LinksAsync("links/remove", "{'url': 'https://youtube.com/x'}"));
        Assert.Equal("""{"removed": ["https://youtube.com/x"], "added": []}""", _hub.Kept("artistlinks:mx"));
        Assert.Equal("404 ce lien n'est pas sur la fiche", await _hub.PostAsync($"{Artist}/links/remove", "{'url': 'https://youtube.com/x'}"));
        Assert.Equal("YouTube=https://youtube.com/x MusicBrainz=https://musicbrainz.org/artist/mx", await LinksAsync("links", "{'url': 'https://youtube.com/x'}"));
        Assert.Null(_hub.Kept("artistlinks:mx"));
        Assert.Equal("400 ce lien est déjà sur la fiche", await _hub.PostAsync($"{Artist}/links", "{'url': 'https://youtube.com/x'}"));
    }

    [Theory]
    [InlineData("links", "{}", "400 adresse du lien manquante")]
    [InlineData("links", "{'url': ' '}", "400 adresse du lien manquante")]
    [InlineData("links", "{'url': 5}", "400 adresse du lien manquante")]
    [InlineData("links", "{'url': 'javascript:alert(1)'}", "400 l'adresse doit être un lien web (http:// ou https://)")]
    [InlineData("links", "{'url': 'https://a.fr/x y'}", "400 l'adresse doit être un lien web (http:// ou https://)")]
    [InlineData("links", "{'url': 'https://a.fr/x\\u0001y'}", "400 l'adresse doit être un lien web (http:// ou https://)")]
    [InlineData("links", "{'url': 'https://a.fr', 'label': 5}", "400 libellé du lien invalide")]
    [InlineData("links/remove", "{}", "400 adresse du lien manquante")]
    [InlineData("links/remove", "{'url': ' '}", "400 adresse du lien manquante")]
    public async Task AWrongLinkIsRefused(string action, string body, string expected) => Assert.Equal(expected, await _hub.PostAsync($"{Artist}/{action}", body));

    [Fact]
    public async Task LinksHaveLimits()
    {
        string longest = "https://a.fr/" + new string('a', 1987);

        Assert.StartsWith("200 ", await _hub.PostAsync($"{Artist}/links", $"{{'url': '{longest}', 'label': '{new string('b', 80)}'}}"));
        Assert.Equal("400 adresse trop longue (2000 caractères au plus)", await _hub.PostAsync($"{Artist}/links", $"{{'url': '{longest}a'}}"));
        Assert.Equal("400 libellé trop long (80 caractères au plus)", await _hub.PostAsync($"{Artist}/links", $"{{'url': 'https://b.fr', 'label': '{new string('b', 81)}'}}"));
        Assert.Equal("404 pas de fiche pour cet artiste", await _hub.PostAsync("/api/artist/musique/y/links", "{'url': 'https://b.fr'}"));
    }

    // ---- les photos

    /// <summary>Sans ffmpeg, la photo est gardée telle quelle sous HUB_DATA, et l'ancienne disparaît du dossier de l'artiste.</summary>
    [Fact]
    public async Task ThePhotoOfAnArtistIsReplaced()
    {
        File.WriteAllText(Path.Combine(_home, "artist.webp"), "ancienne");
        Assert.Equal(200, (int)(await _hub.GetAsync("/img/artist/musique/x")).StatusCode);

        Assert.Equal("""200 {"ok":true}""", await _hub.SendAsync($"{Artist}/photo", Png));
        Assert.Equal(Png, File.ReadAllBytes(Path.Combine(_hub.Config.Data, "artists", "x.png")));
        Assert.False(File.Exists(Path.Combine(_home, "artist.webp")));
        HttpResponseMessage served = await _hub.GetAsync("/img/artist/musique/x");
        Assert.Equal("image/png", served.Content.Headers.ContentType!.ToString());
        Assert.Equal(Png, await served.Content.ReadAsByteArrayAsync(TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task AWrongPhotoIsRefused()
    {
        Assert.StartsWith("415 ", await _hub.PostAsync($"{Artist}/photo", "texte"));
        Assert.StartsWith("400 ", await _hub.SendAsync($"{Artist}/photo?crop=1,2", Png));
        Assert.StartsWith("501 ", await _hub.SendAsync($"{Artist}/photo?crop=0,0,1,1", Png));
        Assert.StartsWith("400 ", await _hub.PostAsync($"{Artist}/photo/crop", "{}"));
        Assert.Equal("404 pas de photo à recadrer", await _hub.PostAsync($"{Artist}/photo/crop", "{'x': 0, 'y': 0, 'w': 1, 'h': 1}"));
        await _hub.SendAsync($"{Artist}/photo", Png);
        Assert.StartsWith("501 ", await _hub.PostAsync($"{Artist}/photo/crop", "{'x': 0, 'y': 0, 'w': 1, 'h': 1}"));
        Assert.Equal("404 pas de photo", await _hub.SaidAsync("/img/artist/musique/y"));
    }

    [Fact]
    public async Task TheCoverOfAMissingAlbumIsServed()
    {
        File.WriteAllBytes(Path.Combine(_home, "k.png"), Png);
        _hub.Keep("wanted:musique", "{'x': [{'key': 'autre', 'cover': 'x'}, {'key': 'k'}, {'key': 'k', 'cover': 'Moi/k.png'}, {'key': 'sorti', 'cover': '../../secret.png'}, {'key': 'n', 'cover': 5}]}");
        File.WriteAllBytes(Path.Combine(_hub.Config.Data, "secret.png"), Png);

        Assert.Equal("image/png", (await _hub.GetAsync("/img/wanted/musique/x/k")).Content.Headers.ContentType!.ToString());

        foreach (string key in new[] { "autre", "absente", "sorti", "n" })
            Assert.Equal("404 pas de pochette", await _hub.SaidAsync($"/img/wanted/musique/x/{key}"));

        _hub.Db.Execute("INSERT INTO rights(user_id, lib, view, play, download) VALUES('bob', 'musique', 0, 0, 0)");
        Assert.StartsWith("403 ", await _hub.SaidAsync("/img/wanted/musique/x/k", _hub.Bob));
        Assert.StartsWith("403 ", await _hub.SaidAsync("/img/artist/musique/x", _hub.Bob));
    }

    // ---- un album et une affiche

    [Fact]
    public async Task AnAlbumIsCorrected()
    {
        Assert.Equal("""200 {"ok":true,"edited":["title"]}""", await _hub.PostAsync("/api/item/a/edit", "{'title': 'Autre'}"));
        Assert.Equal("Autre", Title());
        await _hub.SendAsync("/api/item/a/poster", Png);
        Assert.Equal("""200 {"ok":true,"edited":["title","year","poster"]}""", await _hub.PostAsync("/api/item/a/edit", "{'year': '1990'}"));
        Assert.Equal("""200 {"ok":true,"edited":["year"]}""", await _hub.PostAsync("/api/item/a/edit", "{'poster': null, 'title': null}"));
        Assert.Equal(("Album", null), (Title(), _hub.Kept("poster:a")));

        Assert.Equal("400 seul un album se corrige", await _hub.PostAsync("/api/item/f/edit", "{'title': 'x'}"));
        Assert.Equal("404 élément inconnu", await _hub.PostAsync("/api/item/z/edit", "{'title': 'x'}"));

        string Title() => _hub.Db.Query("SELECT title FROM items WHERE id='a'", x => x.Text("title")).Single();
    }

    [Fact]
    public async Task APosterIsChosen()
    {
        Assert.Equal("""200 {"ok":true}""", await _hub.SendAsync("/api/item/f/poster", Png));
        Assert.Equal(Png, File.ReadAllBytes(Path.Combine(_hub.Config.Data, "posters", _hub.Kept("poster:f")!.Trim('"'))));
        Assert.StartsWith("501 ", await _hub.SendAsync("/api/item/f/poster", "RIFF\0\0\0\0WEBPVP8 "u8.ToArray()));
        Assert.StartsWith("415 ", await _hub.PostAsync("/api/item/f/poster", "x"));
        Assert.Equal("400 seuls un film, une série ou un album ont une affiche à changer", await _hub.SendAsync("/api/item/l/poster", Png));
        Assert.Equal("404 élément inconnu", await _hub.SendAsync("/api/item/z/poster", Png));
    }

    // ---- une personne

    [Fact]
    public async Task TheSheetOfAPersonIsCorrected()
    {
        JsonObject sheet = JsonNode.Parse((await _hub.PostAsync("/api/person/5/sheet", "{'biography': ' Neuve ', 'department': 'Acteur', 'birthday': '1950-01-01'}"))[4..])!.AsObject();
        Assert.Equal(("Neuve", "Acteur", "1950-01-01"), ((string)sheet["info"]!["biography"]!, (string)sheet["info"]!["department"]!, (string)sheet["info"]!["birthday"]!));
        Assert.Equal("""{"biography": "Neuve", "department": "Acteur"}""", _hub.Kept("personedit:5"));

        await _hub.PostAsync("/api/person/5/sheet", "{'biography': 'De TMDB', 'department': ''}");
        Assert.Null(_hub.Kept("personedit:5"));
    }

    [Theory]
    [InlineData("{'nom': 'x', 'ab': 'x'}", "400 champ inconnu : ab")]
    [InlineData("{'biography': 5}", "400 biographie : texte attendu")]
    [InlineData("{'department': null}", "400 métier : texte attendu")]
    [InlineData("{'birthday': '01/01/1950'}", "400 date de naissance invalide : AAAA-MM-JJ attendu")]
    [InlineData("{'deathday': '2001-02-29'}", "400 date de décès invalide : AAAA-MM-JJ attendu")]
    [InlineData("{'deathday': '1949-12-31'}", "400 la date de décès précède la date de naissance")]
    [InlineData("{'birthday': '2000-01-02'}", "400 la date de décès précède la date de naissance")]
    [InlineData("{'birthday': '1950-01-011'}", "400 date de naissance trop longue (10 caractères au plus)")]
    public async Task AWrongSheetIsRefused(string body, string expected)
    {
        Assert.Equal(expected, await _hub.PostAsync("/api/person/5/sheet", body));
        Assert.Null(_hub.Kept("personedit:5"));
    }

    [Fact]
    public async Task SheetTextsHaveLimits()
    {
        foreach ((string field, int limit, string label) in new[] { ("biography", 10000, "biographie trop longue"), ("department", 80, "métier trop long"), ("place_of_birth", 200, "lieu de naissance trop long") })
        {
            Assert.StartsWith("200 ", await _hub.PostAsync("/api/person/5/sheet", $"{{'{field}': '{new string('a', limit)}'}}"));
            Assert.Equal($"400 {label} ({limit} caractères au plus)", await _hub.PostAsync("/api/person/5/sheet", $"{{'{field}': '{new string('a', limit + 1)}'}}"));
        }

        Assert.StartsWith("200 ", await _hub.PostAsync("/api/person/5/sheet", "{'birthday': '2000-01-01'}"));
    }

    [Fact]
    public async Task DamagedCorrectionsOfAPersonAreIgnored()
    {
        _hub.Keep("personedit:5", "{'biography': 5, 'autre': 'x', 'department': '', 'place_of_birth': 'Ici'}");
        await _hub.PostAsync("/api/person/5/sheet", "{'department': 'Acteur'}");
        Assert.Equal("""{"place_of_birth": "Ici", "department": "Acteur"}""", _hub.Kept("personedit:5"));

        _hub.Keep("personedit:5", "[]");
        await _hub.PostAsync("/api/person/5/sheet", "{'department': 'Acteur'}");
        Assert.Equal("""{"department": "Acteur"}""", _hub.Kept("personedit:5"));
    }

    [Fact]
    public async Task ThePhotoOfAPersonIsSentThenRemoved()
    {
        string sent = Path.Combine(_hub.Config.Data, "people", "5.png");
        Assert.Equal("404 pas de photo envoyée", await _hub.PostAsync("/api/person/5/photo/remove", "{}"));
        Assert.Equal("404 pas de photo à recadrer", await _hub.PostAsync("/api/person/5/photo/crop", "{'x': 0, 'y': 0, 'w': 1, 'h': 1}"));
        Assert.Equal("""200 {"ok":true}""", await _hub.SendAsync("/api/person/5/photo", Png));
        Assert.Equal(Png, File.ReadAllBytes(sent));
        Assert.StartsWith("501 ", await _hub.PostAsync("/api/person/5/photo/crop", "{'x': 0, 'y': 0, 'w': 1, 'h': 1}"));
        Assert.StartsWith("501 ", await _hub.SendAsync("/api/person/5/photo?crop=0,0,1,1", Png));
        Assert.Equal("""200 {"ok":true}""", await _hub.PostAsync("/api/person/5/photo/remove", "{}"));
        Assert.False(File.Exists(sent));
    }

    [Fact]
    public async Task APersonWithoutASheetIsRefused()
    {
        foreach (string action in new[] { "sheet", "photo", "photo/crop", "photo/remove" })
            Assert.StartsWith("404 pas de fiche pour cette personne", await _hub.PostAsync($"/api/person/6/{action}", "{}"));
    }

    private async Task<string> LinksAsync(string action, string body)
    {
        string said = await _hub.PostAsync($"{Artist}/{action}", body);
        Assert.StartsWith("200 ", said);

        return string.Join(' ', JsonNode.Parse(said[4..])!["links"]!.AsArray().Select(x => $"{x!["label"]}={x["url"]}"));
    }
}
