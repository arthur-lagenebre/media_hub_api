using System.Text;
using System.Text.Json.Nodes;
using MediaHub.Http;
using MediaHub.Requests;

namespace MediaHub.Tests;

/// <summary>La lecture du corps d'une demande : ce qui est accepté, et le motif de chaque refus.</summary>
public sealed class RequestRulesTests
{
    private const string Mbid = "cc197bad-dc9c-440d-a5b5-d52ba2e14234";
    private const string BadMbid = "mbid : l'identifiant MusicBrainz de l'artiste (8-4-4-4-12 chiffres hexadécimaux)";
    private const string BadId = "identifiant TMDB attendu : un entier positif";

    [Theory]
    [InlineData("""{"kind": "movie", "tmdb": 5, "note": " merci ", "title": " Un film ", "year": 2010}""", "movie|5|merci|Un film|2010|")]
    [InlineData("""{"kind": "show", "tmdb": 9007199254740991, "year": "2010"}""", "show|9007199254740991|||2010|")]
    [InlineData("""{"kind": "movie", "tmdb": 5, "year": "", "note": null}""", "movie|5||||")]
    [InlineData("""{"kind": "show", "tmdb": 1}""", "show|1||||")]
    [InlineData("""{"kind": "artist", "name": " Éric  Clapton ", "note": "a", "tmdb": "x"}""", "artist|eric clapton|a|Éric  Clapton||")]
    [InlineData("""{"kind": "artist", "name": "Éric", "mbid": "CC197BAD-DC9C-440D-A5B5-D52BA2E14234"}""", "artist|eric||Éric||" + Mbid)]
    public void ARequestIsRead(string body, string expected) => Assert.Equal(expected, Read(body));

    [Theory]
    [InlineData("{}", "sorte de demande inconnue (movie, show ou artist)")]
    [InlineData("""{"kind": "album"}""", "sorte de demande inconnue (movie, show ou artist)")]
    [InlineData("""{"kind": 5}""", "sorte de demande inconnue (movie, show ou artist)")]
    [InlineData("""{"kind": "movie"}""", BadId)]
    [InlineData("""{"kind": "movie", "tmdb": 0}""", BadId)]
    [InlineData("""{"kind": "movie", "tmdb": -5}""", BadId)]
    [InlineData("""{"kind": "movie", "tmdb": 9007199254740992}""", BadId)]
    [InlineData("""{"kind": "movie", "tmdb": 99999999999999999999}""", BadId)]
    [InlineData("""{"kind": "movie", "tmdb": 5.0}""", BadId)]
    [InlineData("""{"kind": "movie", "tmdb": 1e3}""", BadId)]
    [InlineData("""{"kind": "movie", "tmdb": "5"}""", BadId)]
    [InlineData("""{"kind": "movie", "tmdb": true}""", BadId)]
    [InlineData("""{"kind": "movie", "tmdb": 5, "note": 5, "title": 5}""", "message : un texte est attendu")]
    [InlineData("""{"kind": "movie", "tmdb": 5, "title": []}""", "titre : un texte est attendu")]
    [InlineData("""{"kind": "movie", "tmdb": 5, "year": 201}""", "année attendue : 4 chiffres")]
    [InlineData("""{"kind": "movie", "tmdb": 5, "year": 2010.0}""", "année attendue : 4 chiffres")]
    [InlineData("""{"kind": "movie", "tmdb": 5, "year": " 2010"}""", "année attendue : 4 chiffres")]
    [InlineData("""{"kind": "movie", "tmdb": 5, "year": "20100"}""", "année attendue : 4 chiffres")]
    [InlineData("""{"kind": "movie", "tmdb": 5, "year": "٢٠١٠"}""", "année attendue : 4 chiffres")]
    [InlineData("""{"kind": "movie", "tmdb": 5, "year": true}""", "année attendue : 4 chiffres")]
    [InlineData("""{"kind": "artist"}""", "nom d'artiste attendu : un texte")]
    [InlineData("""{"kind": "artist", "name": "a\u0007b"}""", "nom d'artiste : aucun caractère de contrôle permis")]
    [InlineData("""{"kind": "artist", "name": "a\u200bb"}""", "nom d'artiste : aucun caractère de contrôle permis")]
    [InlineData("""{"kind": "artist", "name": "a\u2028b"}""", "nom d'artiste : aucun caractère de contrôle permis")]
    [InlineData("""{"kind": "artist", "name": "a\u2029b"}""", "nom d'artiste : aucun caractère de contrôle permis")]
    [InlineData("""{"kind": "artist", "name": "a\ue000b"}""", "nom d'artiste : aucun caractère de contrôle permis")]
    [InlineData("""{"kind": "artist", "name": "a\u0378b"}""", "nom d'artiste : aucun caractère de contrôle permis")]
    [InlineData("""{"kind": "artist", "name": "  "}""", "nom d'artiste vide")]
    [InlineData("""{"kind": "artist", "name": "Various  ARTISTS"}""", "ce nom ne désigne pas un artiste")]
    [InlineData("""{"kind": "artist", "name": "Artiste inconnu"}""", "ce nom ne désigne pas un artiste")]
    [InlineData("""{"kind": "artist", "name": "Artistes divers"}""", "ce nom ne désigne pas un artiste")]
    [InlineData("""{"kind": "artist", "name": "Éric", "mbid": "cc197bad"}""", BadMbid)]
    [InlineData("""{"kind": "artist", "name": "Éric", "mbid": ""}""", BadMbid)]
    [InlineData("""{"kind": "artist", "name": "Éric", "mbid": "cc197bad-dc9c-440d-a5b5-d52ba2e14234 "}""", BadMbid)]
    [InlineData("""{"kind": "artist", "name": "Éric", "mbid": 5, "note": 5}""", BadMbid)]
    public void AWrongRequestIsRefused(string body, string message)
    {
        RequestError refused = Assert.Throws<RequestError>(() => Read(body));

        Assert.Equal((400, message), (refused.Status, refused.Message));
    }

    /// <summary>Un emoji compte pour un caractère, et les blancs de bord ne comptent pas.</summary>
    [Theory]
    [InlineData("note", "message trop long (200 caractères au plus)")]
    [InlineData("title", "titre trop long (200 caractères au plus)")]
    [InlineData("name", "nom d'artiste trop long (200 caractères au plus)")]
    public void ATextHasAtMostTwoHundredCharacters(string field, string message)
    {
        string longest = string.Concat(Enumerable.Repeat("\U0001F600", 199)) + "a";
        RequestRules.Checked(Body($" {longest} "));

        Assert.Equal(message, Assert.Throws<RequestError>(() => RequestRules.Checked(Body(longest + "a"))).Message);

        RequestBody Body(string text) => new(new JsonObject { ["kind"] = field == "name" ? "artist" : "movie", ["tmdb"] = 5, ["name"] = "Éric", [field] = text });
    }

    [Theory]
    [InlineData(' ', true)]
    [InlineData('\u00a0', true)]
    [InlineData('\u2028', true)]
    [InlineData('\u2029', true)]
    [InlineData('\n', false)]
    [InlineData('a', false)]
    public void ASeparatorIsRecognized(char character, bool expected) => Assert.Equal(expected, RequestRules.IsSeparator(new Rune(character)));

    [Fact]
    public void TheAddressesAreThoseOfTheSites()
    {
        Assert.Equal(("https://www.themoviedb.org/movie/5", "https://www.themoviedb.org/tv/5"), (RequestRules.TmdbUrl("movie", 5), RequestRules.TmdbUrl("show", 5)));
        Assert.Equal(("film-5.jpg", "5.jpg"), (RequestRules.PosterFile("movie", 5), RequestRules.PosterFile("show", 5)));
        Assert.Equal($"https://musicbrainz.org/artist/{Mbid}", RequestRules.MusicBrainzUrl(Mbid));
    }

    private static string Read(string body)
    {
        AskedRequest asked = RequestRules.Checked(new RequestBody(JsonNode.Parse(body)!.AsObject()));
        Assert.Equal(asked.IsArtist ? "0" : asked.Key, $"{asked.Tmdb}");

        return string.Join('|', asked.Kind, asked.Key, asked.Note, asked.Title, asked.Year, asked.Mbid);
    }
}
