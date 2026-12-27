using System.Net;
using System.Text.Json;
using MediaHub.Catalog;
using MediaHub.Data;
using MediaHub.Http;

namespace MediaHub.Tests;

public sealed class CatalogTests : IDisposable
{
    private readonly string _folder = Directory.CreateTempSubdirectory("media-hub-").FullName;

    private SagaFile Sagas => new(new HubConfig([], _folder, IPAddress.Loopback, 0, false));

    [Fact]
    public void SagasKeepWhatIsReadable()
    {
        Write("""{"sagas": [{"name": " Ma  saga ", "films": [3, "movie/4", "zz", 3, true]}, {"name": "ma saga"}, {"films": [1]}], "ignore": ["5", null]}""");
        SagaFile.Content content = Sagas.Read();

        Assert.Equal("Ma saga : 3, 4", string.Join(" | ", content.Sagas.Select(x => $"{x.Name} : {string.Join(", ", x.Films)}")));
        Assert.Equal("5", string.Join(", ", content.Ignored));
        Assert.False(content.Damaged);
    }

    [Theory]
    [InlineData("{abîmé")]
    [InlineData("[]")]
    [InlineData("""{"sagas": 3}""")]
    public void DamagedSagasAreNeverOverwritten(string text)
    {
        Write(text);

        Assert.True(Sagas.Read().Damaged);
        Assert.Equal(409, Assert.Throws<HttpError>(() => { Sagas.Add(JsonRead.Parse("\"A\""), [1]); }).Status);
        Assert.Equal(text, File.ReadAllText(Path.Combine(_folder, "sagas.json")));
    }

    [Fact]
    public void AStaleVersionIsRefused()
    {
        SagaFile sagas = Sagas;
        JsonElement wanted = JsonRead.Parse("""[{"name": "A", "films": [1]}]""");
        sagas.Save(wanted, "");

        Assert.Equal(409, Assert.Throws<HttpError>(() => { sagas.Save(wanted, ""); }).Status);
        sagas.Save(wanted, sagas.Read().Version);
    }

    [Theory]
    [InlineData("fre", "fr")]
    [InlineData("FRA", "fr")]
    [InlineData("fr-FR", "fr")]
    [InlineData("und", "")]
    [InlineData(null, "")]
    public void ReadsLanguageCodes(string? code, string expected) => Assert.Equal(expected, VideoBadgeReader.LanguageCode(code));

    [Theory]
    [InlineData("Œuvre d’Éden", "ouvre d’eden")]
    [InlineData("Straße", "strasse")]
    public void SearchIgnoresCaseAndAccents(string text, string expected) => Assert.Equal(expected, CaseFolding.Key(text));

    public void Dispose() => Directory.Delete(_folder, true);

    private void Write(string text) => File.WriteAllText(Path.Combine(_folder, "sagas.json"), text);
}
