using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using MediaHub.Catalog;
using MediaHub.Http;

namespace MediaHub.Tests;

/// <summary>`sagas.json` : ce qui se lit malgré tout, ce qui se refuse à l'écriture, et les limites. Les messages sont ceux du hub Python.</summary>
public sealed class SagaFileTests : IDisposable
{
    private const string Unreadable = "sagas.json n'est pas lisible (JSON invalide ?) : corrige-le, ou supprime-le, avant de modifier les sagas ici";
    private const string Stale = "les sagas ont changé depuis que tu les as ouvertes : recharge la page";

    private readonly string _folder = Directory.CreateTempSubdirectory("media-hub-api-").FullName;
    private readonly SagaFile _sagas;

    private string FilePath => Path.Combine(_folder, "sagas.json");

    public SagaFileTests() => _sagas = new SagaFile(new HubConfig([], _folder, IPAddress.Loopback, 0, false));

    public void Dispose() => Directory.Delete(_folder, true);

    // ---- identifiants

    [Theory]
    [InlineData("27205", 27205L)]
    [InlineData("\"27205\"", 27205L)]
    [InlineData("\"movie/27205\"", 27205L)]
    [InlineData("\" MOVIE/5 \"", 5L)]
    [InlineData("999999999999", 999999999999L)]
    [InlineData("1234567890123", null)]
    [InlineData("\"tv/5\"", null)]
    [InlineData("\"movie/\"", null)]
    [InlineData("\"5x\"", null)]
    [InlineData("-5", null)]
    [InlineData("5.0", null)]
    [InlineData("true", null)]
    [InlineData("null", null)]
    [InlineData("[5]", null)]
    [InlineData("\"\"", null)]
    public void AFilmIsNamedByItsTmdbNumber(string value, long? expected) => Assert.Equal(expected, SagaFile.FilmId(Json(value)));

    // ---- lecture

    [Fact]
    public void WithoutAFileThereIsNoSaga()
    {
        SagaFile.Content content = _sagas.Read();

        Assert.Equal(("", "", "", false), (Shown(content), string.Join(',', content.Ignored), content.Version, content.Damaged));
    }

    [Fact]
    public void WhatCannotBeReadIsLeftOut()
    {
        Put("""{"autre": 1, "sagas": [{"name": "  Trilogie   Cornetto ", "films": [747, "movie/4638", "x", null, 747]}, 5, {"films": [1]}, {"name": " ", "films": [2]}, {"name": "trilogie cornetto", "films": [3]}, {"name": "Sans films"}, {"name": "Films faux", "films": 5}, {"name": 300, "films": []}], "ignore": [1771, "faux", "1771", 8]}""");
        SagaFile.Content content = _sagas.Read();

        Assert.Equal("Trilogie Cornetto: 747 4638 | Sans films:  | Films faux:  | 300: ", Shown(content));
        Assert.Equal([1771, 8], content.Ignored);
        Assert.False(content.Damaged);
    }

    [Theory]
    [InlineData("", false)]
    [InlineData(" \n\t ", false)]
    [InlineData("{}", false)]
    [InlineData("{\"sagas\": [], \"ignore\": []}", false)]
    [InlineData("{\"autre\": 5}", false)]
    [InlineData("x", true)]
    [InlineData("5", true)]
    [InlineData("[]", true)]
    [InlineData("null", true)]
    [InlineData("{\"sagas\": [}", true)]
    [InlineData("{\"sagas\": {}}", true)]
    [InlineData("{\"sagas\": null}", true)]
    [InlineData("{\"ignore\": 5}", true)]
    [InlineData("\uFEFF{}", true)]
    public void OnlyAFileWeWouldDestroyIsDamaged(string text, bool damaged)
    {
        Put(text);

        Assert.Equal(damaged, _sagas.Read().Damaged);
    }

    [Fact]
    public void WhatIsReadableInADamagedFileIsStillShown()
    {
        Put("""{"sagas": [{"name": "A", "films": [1]}], "ignore": "x"}""");

        Assert.Equal(("A: 1", true), (Shown(_sagas.Read()), _sagas.Read().Damaged));
    }

    [Fact]
    public void AFileThatIsNotUtf8IsDamaged()
    {
        File.WriteAllBytes(FilePath, [.. "{\"sagas\": [{\"name\": \""u8, 0xE9, .. "\"}]}"u8]);
        SagaFile.Content content = _sagas.Read();

        Assert.Equal(("", "", true), (Shown(content), content.Version, content.Damaged));
    }

    [Fact]
    public void AFileHeldByAnotherProgramIsDamagedUntilItIsReleased()
    {
        Put("{}");

        using (new FileStream(FilePath, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            Assert.True(_sagas.Read().Damaged);

        Put("""{"sagas": []}""");
        Assert.False(_sagas.Read().Damaged);
    }

    [Fact]
    public void TheVersionFollowsTheContent()
    {
        const string First = """{"sagas": [{"name": "A"}]}""";
        Put(First);
        SagaFile.Content content = _sagas.Read();

        Assert.Equal(Convert.ToHexStringLower(SHA1.HashData(Encoding.UTF8.GetBytes(First)))[..12], content.Version);
        Assert.Same(content, _sagas.Read());

        Put("""{"sagas": [{"name": "Autre"}]}""");
        Assert.Equal("Autre: ", Shown(_sagas.Read()));
        Assert.NotEqual(content.Version, _sagas.Read().Version);

        File.Delete(FilePath);
        Assert.Equal(("", ""), (Shown(_sagas.Read()), _sagas.Read().Version));
    }

    // ---- remplacer toutes les sagas

    [Fact]
    public void TheFileIsWrittenLikeThePythonOne()
    {
        _sagas.Ignore(1771, true);
        Save("""[{"name": " Été  « A » ", "films": ["movie/747", 4638, 747]}, {"name": "Vide"}]""", _sagas.Read().Version);

        Assert.Equal("""
            {
              "sagas": [
                {
                  "name": "Été « A »",
                  "films": [
                    747,
                    4638
                  ]
                },
                {
                  "name": "Vide",
                  "films": []
                }
              ],
              "ignore": [
                1771
              ]
            }

            """.ReplaceLineEndings("\n"), File.ReadAllText(FilePath));
        Assert.Equal(["sagas.json"], Directory.GetFiles(_folder).Select(x => Path.GetFileName(x)));
    }

    [Fact]
    public void NoIgnoredFilmMeansNoList()
    {
        Save("[]");

        Assert.Equal("{\n  \"sagas\": []\n}\n", File.ReadAllText(FilePath));
    }

    [Fact]
    public void AnotherEditorsChangeIsNotOverwritten()
    {
        Save("""[{"name": "A"}]""", "");
        string version = _sagas.Read().Version;
        Save("""[{"name": "B"}]""", version);

        Refused(409, Stale, () => Save("""[{"name": "C"}]""", version));
        Refused(409, Stale, () => Save("""[{"name": "C"}]""", ""));
        Assert.Equal("B: ", Shown(_sagas.Read()));

        Save("""[{"name": "C"}]""");
        Assert.Equal("C: ", Shown(_sagas.Read()));
    }

    [Theory]
    [InlineData("null", "la liste des sagas est attendue")]
    [InlineData("{}", "la liste des sagas est attendue")]
    [InlineData("[5]", "une saga est un objet {name, films}")]
    [InlineData("[{}]", "donne un nom à la saga")]
    [InlineData("[{\"name\": \" \\t \"}]", "donne un nom à la saga")]
    [InlineData("[{\"name\": \"Été\"}, {\"name\": \" ÉTÉ \"}]", "deux sagas s'appellent « ÉTÉ »")]
    [InlineData("[{\"name\": \"A\", \"films\": 5}]", "« A » : la liste des films est attendue")]
    [InlineData("[{\"name\": \"A\", \"films\": null}]", "« A » : la liste des films est attendue")]
    [InlineData("[{\"name\": \"A\", \"films\": [1, -5]}]", "« A » : identifiant TMDB illisible (-5)")]
    public void AListThatIsNotExactIsRefused(string sagas, string message)
    {
        Refused(400, message, () => Save(sagas));
        Assert.False(File.Exists(FilePath));
    }

    [Fact]
    public void ANameHoldsEightyCharacters()
    {
        string longest = string.Concat(Enumerable.Repeat("😀", 80));
        Save($$"""[{"name": "{{longest}}"}]""");
        Assert.Equal(longest, Assert.Single(_sagas.Read().Sagas).Name);

        Refused(400, $"nom trop long (au plus 80 caractères) : {string.Concat(Enumerable.Repeat("😀", 20))}…", () => Save($$"""[{"name": "{{longest}}a"}]"""));
        Refused(400, "nom trop long (au plus 80 caractères)", () => _sagas.Add(Name(longest + "a"), [1]));
        Assert.Equal(longest, _sagas.Add(Name(longest), [1]));
    }

    [Fact]
    public void TwoHundredSagasFit()
    {
        Save(Sagas(200));
        Assert.Equal(200, _sagas.Read().Sagas.Count);

        Refused(400, "200 sagas au plus", () => Save(Sagas(201)));
        Refused(400, "200 sagas au plus", () => _sagas.Add(Name("Autre"), [1]));
        Assert.Equal("S7", _sagas.Add(Name("s7"), [1]));
        Assert.Equal("S1", _sagas.Add(Name("s1"), [1]));
        Assert.Equal(200, _sagas.Read().Sagas.Count);

        Save(Sagas(199));
        Assert.Equal("Autre", _sagas.Add(Name("Autre"), [1]));
        Assert.Equal(200, _sagas.Read().Sagas.Count);
    }

    [Fact]
    public void TwoThousandFilmsFitInASaga()
    {
        Save($$"""[{"name": "A", "films": [{{Numbers(2000)}}]}]""");
        Assert.Equal(2000, Assert.Single(_sagas.Read().Sagas).Films.Count);

        Refused(400, "« A » : 2000 films au plus", () => Save($$"""[{"name": "A", "films": [{{Numbers(2000)}}, 1]}]"""));
        Refused(400, "« A » : 2000 films au plus", () => _sagas.Add(Name("a"), [2001]));
        Assert.Equal("A", _sagas.Add(Name("a"), [2000, 1]));
        Assert.Equal(2000, Assert.Single(_sagas.Read().Sagas).Films.Count);
    }

    // ---- ajouter des films

    [Fact]
    public void FilmsAreAddedAtTheEndOfTheirSaga()
    {
        _sagas.Ignore(9, true);

        Assert.Equal("Première", _sagas.Add(Name(" Première "), [3, 1, 3]));
        Assert.Equal("Autre", _sagas.Add(Name("Autre"), []));
        Assert.Equal("Première", _sagas.Add(Name("PREMIÈRE"), [1, 2]));
        Assert.Equal("Première: 3 1 2 | Autre: ", Shown(_sagas.Read()));
        Assert.Equal([9], _sagas.Read().Ignored);
    }

    [Theory]
    [InlineData("\"  \"")]
    [InlineData("null")]
    [InlineData("[]")]
    public void ASagaNeedsAName(string name)
    {
        Refused(400, "donne un nom à la saga", () => _sagas.Add(Json(name), [1]));
        Assert.False(File.Exists(FilePath));
    }

    // ---- films cachés

    [Fact]
    public void AFilmIsHiddenThenShownAgain()
    {
        Save("""[{"name": "A", "films": [1]}]""");
        _sagas.Ignore(5, true);
        _sagas.Ignore(6, true);
        _sagas.Ignore(5, false);

        Assert.Equal([6], _sagas.Read().Ignored);
        Assert.Equal("A: 1", Shown(_sagas.Read()));
    }

    [Fact]
    public void NothingIsWrittenWhenNothingChanges()
    {
        _sagas.Ignore(5, false);
        Assert.False(File.Exists(FilePath));

        const string Text = """{"ignore": [5]}""";
        Put(Text);
        _sagas.Ignore(5, true);
        Assert.Equal(Text, File.ReadAllText(FilePath));
    }

    [Fact]
    public void FiveThousandFilmsCanBeHidden()
    {
        Put($$"""{"ignore": [{{Numbers(4999)}}]}""");
        _sagas.Ignore(5000, true);
        Assert.Equal(5000, _sagas.Read().Ignored.Count);

        _sagas.Ignore(1, true);
        Refused(400, "5000 films cachés au plus", () => _sagas.Ignore(5001, true));
        _sagas.Ignore(1, false);
        Assert.Equal(4999, _sagas.Read().Ignored.Count);
    }

    // ---- fichier abîmé, écriture impossible

    [Fact]
    public void ADamagedFileIsNeverOverwritten()
    {
        const string Text = """{"sagas": [{"name": "A"}], "ignore": 5}""";
        Put(Text);

        Refused(409, Unreadable, () => Save("[]"));
        Refused(409, Stale, () => Save("[]", "autre"));
        Refused(409, Unreadable, () => _sagas.Add(Name("A"), [1]));
        Refused(409, Unreadable, () => _sagas.Ignore(1, true));
        Refused(409, Unreadable, () => _sagas.Ignore(1, false));
        Assert.Equal(Text, File.ReadAllText(FilePath));
    }

    [Fact]
    public void ADamagedFileIsSaidDamagedBeforeItIsSaidFull()
    {
        Put($$"""{"sagas": {{Sagas(200)}}, "ignore": 5}""");

        Refused(409, Unreadable, () => _sagas.Add(Name("Autre"), [1]));
    }

    [Fact]
    public void AFailedWriteSaysSoAndKeepsTheFile()
    {
        Save("""[{"name": "A"}]""");
        Directory.CreateDirectory(FilePath + ".tmp");

        HttpError error = Assert.Throws<HttpError>(() => _sagas.Add(Name("B"), [1]));

        Assert.Equal(500, error.Status);
        Assert.StartsWith("impossible d'écrire sagas.json : ", error.Message);
        Assert.Equal("A: ", Shown(_sagas.Read()));
    }

    /// <summary>Un antivirus ou une sauvegarde lit le fichier à cet instant : sous Windows, il ne se remplace pas tant qu'il est ouvert.</summary>
    [Fact]
    public void AFileReadForAnInstantIsStillReplaced()
    {
        Save("""[{"name": "A"}]""");
        var reader = new FileStream(FilePath, FileMode.Open, FileAccess.Read, FileShare.Read);
        Thread release = new(() =>          // un fil à lui : ceux du groupe commun se font attendre quand tous les tests tournent
        {
            Thread.Sleep(80);
            reader.Dispose();
        });
        release.Start();

        _sagas.Add(Name("B"), [1]);
        release.Join();

        Assert.Equal("A:  | B: 1", Shown(_sagas.Read()));
    }

    [Fact]
    public void AFailedWriteLeavesNoDraft()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), "sous Linux, un fichier ouvert se remplace");
        Save("""[{"name": "A"}]""");

        using (new FileStream(FilePath, FileMode.Open, FileAccess.Read, FileShare.Read))
            Assert.Equal(500, Assert.Throws<HttpError>(() => _sagas.Add(Name("B"), [1])).Status);

        Assert.Equal(["sagas.json"], Directory.GetFiles(_folder).Select(x => Path.GetFileName(x)));
        Assert.Equal("A: ", Shown(_sagas.Read()));
    }

    [Theory]
    [InlineData(@"\ud800", "\ufffd")]
    [InlineData(@"\uDC00 fin", "\ufffd fin")]
    [InlineData(@"\ud83d\ud83d\ude00", "\ufffd😀")]
    [InlineData(@"\ud83d\ude00", "😀")]
    [InlineData(@"\ud800 \\ud800 \u00e9", "\ufffd \\ud800 é")]
    public void HalfAnEmojiDoesNotHideTheOtherSagas(string written, string read)
    {
        Put($$"""{"sagas": [{"name": "{{written}}", "films": ["\udead", 1]}, {"name": "A"}], "ignore": ["\ud800", 2]}""");
        SagaFile.Content content = _sagas.Read();

        Assert.Equal($"{read}: 1 | A: ", Shown(content));
        Assert.Equal([2], content.Ignored);
        Assert.False(content.Damaged);
    }

    // ---- outils

    private static JsonElement Json(string text) => JsonElement.Parse(text);

    private static JsonElement Name(string name) => JsonSerializer.SerializeToElement(name);

    private static string Numbers(int count) => string.Join(',', Enumerable.Range(1, count));

    private static string Sagas(int count) => $"[{string.Join(',', Enumerable.Range(1, count).Select(x => $$"""{"name": "S{{x}}"}"""))}]";

    private static string Shown(SagaFile.Content content) => string.Join(" | ", content.Sagas.Select(x => $"{x.Name}: {string.Join(' ', x.Films)}"));

    private void Put(string text) => File.WriteAllText(FilePath, text);

    private void Save(string sagas, string? version = null) => _sagas.Save(Json(sagas), version);

    private static void Refused(int status, string message, Action action)
    {
        HttpError error = Assert.Throws<HttpError>(action);

        Assert.Equal((status, message), (error.Status, error.Message));
    }
}
