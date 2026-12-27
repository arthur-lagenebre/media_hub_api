using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using MediaHub.Data;
using MediaHub.Http;

namespace MediaHub.Catalog;

/// <summary>Une saga composée à la main : ses films, par identifiant TMDB, dans l'ordre voulu. La place d'un film est son numéro, qu'on possède ou non ceux d'avant.</summary>
public sealed record Saga(string Name, IReadOnlyList<long> Films);

/// <summary>`sagas.json`, sous HUB_DATA. À la lecture il est tolérant : relu dès qu'il change, ce qui n'y est pas lisible est écarté. À l'écriture tout est vérifié, et un fichier abîmé n'est jamais écrasé.</summary>
public sealed partial class SagaFile(HubConfig config)
{
    private const int MaxNameLength = 80;
    private const int MaxSagas = 200;
    private const int MaxFilms = 2000;
    private const int MaxIgnored = 5000;
    private const int Attempts = 5;

    private static readonly JsonSerializerOptions Indented = new() { WriteIndented = true, NewLine = "\n", Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    private readonly string _path = Path.Combine(config.Data, "sagas.json");
    private readonly Lock _writing = new();
    private (long Size, DateTime Written)? _stamp;
    private Content _content = Content.Empty;

    /// <summary>Ce que le fichier contient ; `Version` change avec lui et reste vide quand il n'existe pas.</summary>
    public sealed record Content(IReadOnlyList<Saga> Sagas, IReadOnlyList<long> Ignored, string Version, bool Damaged)
    {
        public static readonly Content Empty = new([], [], "", false);
    }

    /// <summary>Un identifiant TMDB de film, écrit « movie/27205 », « 27205 » ou 27205 ; null sinon.</summary>
    public static long? FilmId(JsonElement value) => FilmForm().Match(value.Loose().Trim()) is { Success: true } found ? long.Parse(found.Groups[1].Value) : null;

    public Content Read()
    {
        lock (_writing)
        {
            var file = new FileInfo(_path);
            (long, DateTime)? stamp = file.Exists ? (file.Length, file.LastWriteTimeUtc) : null;

            if (stamp is null)
                (_stamp, _content) = (null, Content.Empty);
            else if (stamp != _stamp)
                (_stamp, _content) = (stamp, Load());

            return _content;
        }
    }

    /// <summary>Remplace toutes les sagas ; `version`, celle que l'éditeur avait lue, évite d'écraser ce qu'un autre a changé entre-temps.</summary>
    public void Save(JsonElement sagas, string? version)
    {
        List<Saga> wanted = Check(sagas);

        lock (_writing)
        {
            Content current = Read();

            if (version is not null && version != current.Version)
                throw new HttpError(409, "les sagas ont changé depuis que tu les as ouvertes : recharge la page");

            Write(wanted, current.Ignored, current);
        }
    }

    /// <summary>Ajoute des films à la fin d'une saga, créée au besoin, et rend son nom.</summary>
    public string Add(JsonElement name, IReadOnlyList<long> films)
    {
        string clean = CleanName(name);

        if (clean.Length == 0)
            throw new HttpError(400, "donne un nom à la saga");

        if (CaseFolding.Length(clean) > MaxNameLength)
            throw new HttpError(400, $"nom trop long (au plus {MaxNameLength} caractères)");

        lock (_writing)
        {
            Content current = Read();
            List<Saga> sagas = [.. current.Sagas];
            int index = sagas.FindIndex(x => CaseFolding.Fold(x.Name) == CaseFolding.Fold(clean));

            if (index < 0 && sagas.Count >= MaxSagas && !current.Damaged)
                throw new HttpError(400, $"{MaxSagas} sagas au plus");

            if (index < 0)
            {
                index = sagas.Count;
                sagas.Add(new Saga(clean, []));
            }

            sagas[index] = sagas[index] with { Films = [.. sagas[index].Films.Concat(films).Distinct()] };

            if (sagas[index].Films.Count > MaxFilms)
                throw new HttpError(400, $"« {sagas[index].Name} » : {MaxFilms} films au plus");

            Write(sagas, current.Ignored, current);

            return sagas[index].Name;
        }
    }

    /// <summary>Cache un film des manquants, ou le rend visible.</summary>
    public void Ignore(long film, bool ignored)
    {
        lock (_writing)
        {
            Content current = Read();
            RequireReadable(current);

            if (current.Ignored.Contains(film) == ignored)
                return;

            if (ignored && current.Ignored.Count >= MaxIgnored)
                throw new HttpError(400, $"{MaxIgnored} films cachés au plus");

            Write(current.Sagas, ignored ? [.. current.Ignored, film] : [.. current.Ignored.Where(x => x != film)], current);
        }
    }

    private static string CleanName(JsonElement name) => CaseFolding.Squeeze(name.Loose());

    private static List<Saga> Check(JsonElement listed)
    {
        if (listed.ValueKind != JsonValueKind.Array)
            throw new HttpError(400, "la liste des sagas est attendue");

        if (listed.GetArrayLength() > MaxSagas)
            throw new HttpError(400, $"{MaxSagas} sagas au plus");

        List<Saga> sagas = [];
        HashSet<string> names = [];

        foreach (JsonElement saga in listed.EnumerateArray())
        {
            string name = CheckName(saga, names);
            sagas.Add(new Saga(name, CheckFilms(name, saga)));
        }

        return sagas;
    }

    private static string CheckName(JsonElement saga, HashSet<string> names)
    {
        if (saga.ValueKind != JsonValueKind.Object)
            throw new HttpError(400, "une saga est un objet {name, films}");

        string name = CleanName(saga.Get("name"));

        if (name.Length == 0)
            throw new HttpError(400, "donne un nom à la saga");

        if (CaseFolding.Length(name) > MaxNameLength)
            throw new HttpError(400, $"nom trop long (au plus {MaxNameLength} caractères) : {string.Concat(name.EnumerateRunes().Take(20))}…");

        return names.Add(CaseFolding.Fold(name)) ? name : throw new HttpError(400, $"deux sagas s'appellent « {name} »");
    }

    private static List<long> CheckFilms(string name, JsonElement saga)
    {
        JsonElement films = saga.Get("films");

        if (films.ValueKind is not (JsonValueKind.Array or JsonValueKind.Undefined))
            throw new HttpError(400, $"« {name} » : la liste des films est attendue");

        if (films.Items().Count() > MaxFilms)
            throw new HttpError(400, $"« {name} » : {MaxFilms} films au plus");

        return [.. films.Items().Select(x => FilmId(x) ?? throw new HttpError(400, $"« {name} » : identifiant TMDB illisible ({x.GetRawText()})")).Distinct()];
    }

    private Content Load()
    {
        try
        {
            byte[] raw = File.ReadAllBytes(_path);
            string text = new UTF8Encoding(false, true).GetString(raw);
            JsonElement root = JsonRead.Parse(text);
            bool damaged = text.Trim().Length > 0 && (root.ValueKind != JsonValueKind.Object || IsNotList(root, "sagas") || IsNotList(root, "ignore"));

            return new Content(Readable(root.Get("sagas")), [.. Films(root.Get("ignore"))], Convert.ToHexStringLower(SHA1.HashData(raw))[..12], damaged);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or DecoderFallbackException)
        {
            return Content.Empty with { Damaged = true };
        }

        static bool IsNotList(JsonElement root, string name) => root.TryGetProperty(name, out JsonElement value) && value.ValueKind != JsonValueKind.Array;
        static IEnumerable<long> Films(JsonElement films) => films.Items().Select(FilmId).OfType<long>().Distinct();
        static List<Saga> Readable(JsonElement sagas) => [.. sagas.Items().Where(x => x.ValueKind == JsonValueKind.Object).Select(x => new Saga(CleanName(x.Get("name")), [.. Films(x.Get("films"))])).Where(x => x.Name.Length > 0).DistinctBy(x => CaseFolding.Fold(x.Name))];
    }

    private void RequireReadable(Content current)
    {
        if (current.Damaged)
            throw new HttpError(409, "sagas.json n'est pas lisible (JSON invalide ?) : corrige-le, ou supprime-le, avant de modifier les sagas ici");
    }

    private void Write(IReadOnlyList<Saga> sagas, IReadOnlyList<long> ignored, Content current)
    {
        RequireReadable(current);
        var data = new JsonObject { ["sagas"] = new JsonArray([.. sagas.Select(x => new JsonObject { ["name"] = x.Name, ["films"] = Numbers(x.Films) })]) };

        if (ignored.Count > 0)
            data["ignore"] = Numbers(ignored);

        string draft = _path + ".tmp";

        try
        {
            File.WriteAllText(draft, data.ToJsonString(Indented) + "\n");
            Replace(draft);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            Discard(draft);

            throw new HttpError(500, $"impossible d'écrire sagas.json : {e.Message}");
        }

        _stamp = null;

        static JsonArray Numbers(IReadOnlyList<long> values) => new([.. values.Select(x => (JsonNode)x)]);
    }

    /// <summary>Le brouillon prend le nom du fichier d'un bloc : un arrêt en pleine écriture ne laisse pas un fichier tronqué. Sous Windows, un fichier que quelqu'un lit à cet instant ne se remplace pas : on réessaie pendant une demi-seconde.</summary>
    private void Replace(string draft)
    {
        for (int attempt = 1; ; attempt++)
            try
            {
                File.Move(draft, _path, true);

                return;
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException && attempt < Attempts)
            {
                Thread.Sleep(50 * attempt);
            }
    }

    private static void Discard(string draft)
    {
        try
        {
            File.Delete(draft);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        { }          // l'erreur à rapporter est celle de l'écriture
    }

    [GeneratedRegex(@"\A(?:movie/)?([0-9]{1,12})\z", RegexOptions.IgnoreCase)]
    private static partial Regex FilmForm();
}
