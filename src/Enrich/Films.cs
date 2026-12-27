using System.Text.Json.Nodes;
using MediaHub.Catalog;
using MediaHub.Data;
using MediaHub.Scan;
using Microsoft.Data.Sqlite;

namespace MediaHub.Enrich;

/// <summary>Les films que TMDB décrit sans qu'on les ait : ceux des sagas (collections TMDB et sagas de sagas.json), ceux de la filmographie des réalisateurs et des acteurs. Les affiches vont sous HUB_DATA/tmdb.</summary>
public static class Films
{
    private const int CollectionStale = 30 * 24 * 3600;
    private const int PersonStale = 30 * 24 * 3600;
    private const int MaxOrder = 10;
    private const int MinVotes = 100;
    private const int MaxFilms = 40;
    private const int PeopleProgress = 100;
    private const int PeopleMaxNotes = 40;
    private const int PeopleMaxFails = 15;

    private static readonly (string Field, string Source)[] PersonFields = [("biography", "biography"), ("birthday", "birthday"), ("deathday", "deathday"), ("place_of_birth", "place_of_birth"), ("known_for_department", "known_for_department"), ("profile_path", "profile_path")];

    public static string PersonKey(long id) => $"personinfo:{id}";

    /// <summary>Le film de cette date est-il sorti ? Une date passée ou du jour : oui ; à venir, ou sans date : non.</summary>
    public static bool Released(string? date)
    {
        string when = string.Concat((date ?? string.Empty).EnumerateRunes().Take(10));

        return when.Length > 0 && ScanText.CodePointOrder.Compare(when, DateTime.Now.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture)) <= 0;
    }

    /// <summary>`name`, l'image TMDB posée sous `posters` si elle n'y est pas (ou avec `force`), d'un bloc.</summary>
    public static string DownloadImage(Tmdb tmdb, string posters, string name, string imagePath, string size, bool force)
    {
        string target = Path.Combine(posters, name);

        if (force || !File.Exists(target))
        {
            string partial = $"{target}.tmp";
            File.WriteAllBytes(partial, tmdb.Image(imagePath, size));
            File.Move(partial, target, true);
        }

        return name;
    }

    /// <summary>Le nom du fichier de l'affiche du film, téléchargée au besoin ; vide quand elle ne vient pas.</summary>
    public static string DownloadPoster(Tmdb tmdb, string posters, string id, string posterPath, string title, Action<string> log, bool force)
    {
        try
        {
            return DownloadImage(tmdb, posters, $"film-{id}.jpg", posterPath, "w342", force);
        }
        catch (Exception e) when (e is WebError or IOException or UnauthorizedAccessException)
        {
            log($"  {title} : pas d'affiche ({e.Message})");

            return string.Empty;
        }
    }

    /// <summary>Les films qui manquent aux sagas d'une bibliothèque de films. Le résultat se garde à la fin, même interrompu : une clé refusée à mi-chemin n'efface pas ce qui est fait.</summary>
    public static JsonObject Sagas(HubConfig config, Database db, SagaFile sagaFile, MediaLibrary library, Action<string> log, bool force)
    {
        (Tmdb tmdb, string posters) = Tmdb.Open(config, read: !force);
        using SqliteConnection connection = db.Open();
        List<ItemRow> rows = connection.Query("SELECT * FROM items WHERE lib=@1 AND type='movie' ORDER BY sort", ItemRow.Read, library.Id);
        JsonNode? stored = connection.GetValue("sagainfo");
        var run = new SagaPass(tmdb, posters, new JsonObject { ["films"] = Values.Truthy(stored.Field("films")) ? stored.Field("films")!.DeepClone() : new JsonObject(), ["collections"] = Values.Truthy(stored.Field("collections")) ? stored.Field("collections")!.DeepClone() : new JsonObject() }, [.. rows.Select(x => x.TmdbFilm).OfType<long>()], log, force);

        try
        {
            foreach (IGrouping<string, ItemRow> group in rows.Where(x => x.Group.Length > 0).GroupBy(x => x.Group).OrderBy(x => x.Key, ScanText.CodePointOrder))
                run.Refresh(group.Key, [.. group]);

            foreach (long id in run.Wanted(sagaFile))
                run.Describe(id);
        }
        catch (TmdbAuthError e)
        {
            throw new InvalidOperationException($"TMDB : {e.Message}");
        }
        finally
        {
            connection.SetValue("sagainfo", run.Info);
        }

        return run.Counts;
    }

    /// <summary>Les films d'une personne, gardés sous `personinfo:&lt;id&gt;` avec leurs affiches et sa fiche ; une personne connue depuis moins d'un mois n'est pas redemandée, sauf `force`.</summary>
    public static JsonObject Person(HubConfig config, Database db, long id, Action<string> log, bool force)
    {
        using SqliteConnection connection = db.Open();
        JsonNode? known = connection.GetValue(PersonKey(id));
        long now = Shows.Now();

        if (IsFresh(known, now, force))
            return new JsonObject { ["films"] = known.Field("films").List().Count(), ["failed"] = 0 };

        (Tmdb tmdb, string posters) = Tmdb.Open(config, read: !force);
        (int films, int failed) = FetchPerson(tmdb, posters, connection, id, now, log, force, []);

        if (failed == 0)
            log($"  personne {id} : {films} film(s) retenu(s)");

        return new JsonObject { ["films"] = films, ["failed"] = failed };
    }

    /// <summary>Les films de tout le monde : les réalisateurs et les acteurs de premier plan de ces bibliothèques dont le nom désigne une seule personne. Chaque personne est gardée dès qu'elle est faite ; quinze échecs de suite arrêtent la passe.</summary>
    public static JsonObject People(HubConfig config, Database db, IReadOnlyList<MediaLibrary> libraries, Action<string> log, bool force)
    {
        (Tmdb tmdb, string posters) = Tmdb.Open(config, read: !force);
        using SqliteConnection connection = db.Open();
        List<long> ids = BulkIds(connection, [.. libraries.Select(x => x.Id)], MaxOrder + 1);
        HashSet<long> owned = OwnedFilms.In(connection, config.Libraries);
        long now = Shows.Now();
        int asked = 0, fresh = 0, failed = 0, films = 0, notes = 0, streak = 0;
        log($"  {ids.Count} personne(s) à parcourir");

        void Note(string line)
        {
            notes++;

            if (notes <= PeopleMaxNotes)
                log(line);
            else if (notes == PeopleMaxNotes + 1)
                log("  … les lignes suivantes de ce genre ne sont pas écrites");
        }

        for (int n = 1; n <= ids.Count; n++)
        {
            if (IsFresh(connection.GetValue(PersonKey(ids[n - 1])), now, force))
            {
                fresh++;
            }
            else
            {
                (int found, int missed) = FetchPerson(tmdb, posters, connection, ids[n - 1], now, Note, force, owned);
                asked++;
                failed += missed;
                films += found;
                streak = missed > 0 ? streak + 1 : 0;

                if (streak >= PeopleMaxFails)
                    throw new InvalidOperationException($"TMDB injoignable : {streak} échecs de suite, passe interrompue (relance-la pour reprendre où elle en était)");
            }

            if (n % PeopleProgress == 0 && n < ids.Count)
                log($"  {n}/{ids.Count} personne(s)");
        }

        log($"  {asked} interrogée(s), {fresh} déjà connue(s), {films} film(s) retenu(s), {failed} en échec");

        return new JsonObject { ["people"] = ids.Count, ["asked"] = asked, ["fresh"] = fresh, ["failed"] = failed, ["films"] = films };
    }

    /// <summary>[identifiant TMDB] des réalisateurs et des `top` premiers acteurs de chaque film ou série de ces bibliothèques, quand leur nom désigne une seule personne ; chacun une fois, dans l'ordre des éléments.</summary>
    private static List<long> BulkIds(SqliteConnection connection, List<string> libraries, int top)
    {
        var index = new PeopleIndex(connection.Query("SELECT * FROM items WHERE type IN ('movie', 'show')", ItemRow.Read));
        List<long> found = [];

        foreach (string library in libraries)
        {
            foreach (string meta in connection.Query("SELECT meta FROM items WHERE lib=@1 AND type IN ('movie', 'show') ORDER BY sort", x => x.Text("meta"), library))
            {
                if (JsonRead.Parse(meta) is not { ValueKind: System.Text.Json.JsonValueKind.Object } parsed)
                    continue;

                int actors = 0;

                foreach ((bool isDirector, string name) in PeopleIndex.Named(parsed))
                {
                    if (!isDirector && ++actors > top)
                        continue;

                    if (PeopleIndex.KeyOf(name).Length > 0 && index.Find(name) is Person person && person.TmdbId(libraries) is long id && !found.Contains(id))
                        found.Add(id);
                }
            }
        }

        return found;
    }

    private static bool IsFresh(JsonNode? known, long now, bool force) => known is JsonObject kept && kept.Count > 0 && kept.ContainsKey("info") && !force && now - (Values.Truthy(kept["at"]) ? kept["at"].Integer() ?? 0 : 0) < PersonStale;

    /// <summary>(films retenus, échecs) : la fiche et les films de la personne demandés à TMDB et gardés, sa photo à côté des affiches. Pas d'affiche pour les films de `owned`.</summary>
    private static (int, int) FetchPerson(Tmdb tmdb, string posters, SqliteConnection connection, long id, long now, Action<string> log, bool force, HashSet<long> owned)
    {
        JsonArray kept;
        JsonObject info;

        try
        {
            JsonNode? details = tmdb.Get($"person/{id}?append_to_response=movie_credits");
            info = Texts(details, PersonFields);

            if (ScanText.Strip((string)info["biography"]!).Length == 0)
                info["biography"] = EnglishBiography(tmdb, id);

            kept = [];

            foreach (JsonObject film in PersonFilms(details.Field("movie_credits") is JsonObject credits ? credits : null))
            {
                JsonObject entry = new(film.Where(x => x.Key != "poster_path").Select(x => KeyValuePair.Create(x.Key, x.Value?.DeepClone())));
                long tmdbId = film["tmdb"].Integer()!.Value;
                entry["poster"] = ((string)film["poster_path"]!).Length > 0 && !owned.Contains(tmdbId) ? DownloadPoster(tmdb, posters, $"{tmdbId}", (string)film["poster_path"]!, (string)film["title"]!, log, force) : string.Empty;
                kept.Add(entry);
            }

            if (((string)info["profile_path"]!).Length > 0)
            {
                try
                {
                    DownloadImage(tmdb, posters, $"person-{id}.jpg", (string)info["profile_path"]!, "h632", force);
                }
                catch (Exception e) when (e is WebError or IOException or UnauthorizedAccessException)
                {
                    log($"  personne {id} : pas de photo ({e.Message})");
                }
            }
        }
        catch (TmdbAuthError e)
        {
            throw new InvalidOperationException($"TMDB : {e.Message}");
        }
        catch (WebError e)
        {
            log($"  personne {id} : {e.Message}");

            return (0, 1);
        }

        connection.SetValue(PersonKey(id), new JsonObject { ["at"] = now, ["films"] = kept, ["info"] = info });

        return (kept.Count, 0);
    }

    private static string EnglishBiography(Tmdb tmdb, long id)
    {
        try
        {
            return (string)Texts(tmdb.Get($"person/{id}", "en-US"), [("biography", "biography")])["biography"]!;
        }
        catch (WebError)
        {
            return string.Empty;
        }
    }

    /// <summary>{champ: texte} des champs d'une réponse ; ce qui n'est pas du texte devient une chaîne vide.</summary>
    private static JsonObject Texts(JsonNode? data, (string Field, string Source)[] fields) => new(fields.Select(x => KeyValuePair.Create(x.Field, (JsonNode?)(data.Field(x.Source).Str() ?? string.Empty))));

    /// <summary>Les films réalisés (« Director ») ou joués en premier plan (parmi les 10 premiers du casting, 100 votes au moins), sortis, du plus récent au plus ancien, 40 au plus ; un film réalisé et joué compte comme réalisé.</summary>
    private static IEnumerable<JsonObject> PersonFilms(JsonObject? credits)
    {
        IEnumerable<(JsonNode Film, string Role)> chosen = Credits(credits, "crew").Where(x => x.Field("job").Str() == "Director").Select(x => (x, "director")).Concat(Credits(credits, "cast").Where(IsTopBilled).Select(x => (x, "actor")));
        Dictionary<long, JsonObject> found = [];

        foreach ((JsonNode film, string role) in chosen)
        {
            string when = film.Field("release_date").TextOr();
            long id = film.Field("id").Integer()!.Value;

            if (Released(when) && !found.ContainsKey(id))
                found[id] = new JsonObject { ["tmdb"] = id, ["title"] = film.Field("title").TextOr(), ["year"] = string.Concat(when.EnumerateRunes().Take(4)), ["date"] = when, ["role"] = role, ["poster_path"] = film.Field("poster_path").TextOr() };
        }

        return found.Values.OrderByDescending(x => (string)x["date"]!, ScanText.CodePointOrder).ThenByDescending(x => x["tmdb"].Integer()).Take(MaxFilms);
    }

    private static IEnumerable<JsonNode> Credits(JsonObject? credits, string key) => credits?[key] is JsonArray listed ? listed.OfType<JsonObject>().Where(x => x["id"].Integer() is not null) : [];

    private static bool IsTopBilled(JsonNode film) => film.Field("order").Integer() is long order && film.Field("vote_count").Integer() is long votes && order <= MaxOrder && votes >= MinVotes;

    /// <summary>Une passe sur les sagas d'une bibliothèque de films : ce qu'elle décrit se range dans `Info`, gardé à la fin de la passe.</summary>
    private sealed class SagaPass(Tmdb tmdb, string posters, JsonObject info, HashSet<long> owned, Action<string> log, bool force)
    {
        private readonly long _now = Shows.Now();
        private int _sagas, _films, _failed;

        public JsonObject Info => info;
        public JsonObject Counts => new() { ["sagas"] = _sagas, ["films"] = _films, ["failed"] = _failed };

        private JsonObject FilmsInfo => (JsonObject)info["films"]!;
        private JsonObject Collections => (JsonObject)info["collections"]!;

        public void Describe(long id)
        {
            try
            {
                Keep(tmdb.Get($"movie/{id}"));
            }
            catch (WebError e)
            {
                log($"  film {id} : {e.Message}");
                _failed++;
            }
        }

        /// <summary>Décrit la collection de la saga, sauf si on la connaît d'assez près : alors ne sont décrits que les films qu'on ne connaît pas encore.</summary>
        public void Refresh(string name, List<ItemRow> members)
        {
            JsonNode? known = Collections[name];

            if (Values.Truthy(known) && !force && _now - (known.Field("at").Integer() ?? 0) < CollectionStale)
            {
                foreach (JsonNode? id in known.Field("films").List())
                    if (id.Integer() is long film && !owned.Contains(film) && !FilmsInfo.ContainsKey(Values.Show(id)))
                        Describe(film);

                return;
            }

            if (CollectionOf(name, members) is not (JsonNode collection, List<JsonNode?> found))
                return;

            List<JsonNode?> parts = [.. found.Where(x => Values.Truthy(x.Field("id"))).OrderBy(x => x.Field("release_date").TextOr() is { Length: > 0 } date ? date : "9999", ScanText.CodePointOrder).ThenBy(x => x.Field("id").Number())];

            foreach (JsonNode? part in parts)
                Keep(part);

            Collections[name] = new JsonObject { ["id"] = collection.DeepClone(), ["films"] = new JsonArray([.. parts.Select(x => x.Field("id")?.DeepClone())]), ["at"] = _now };
            _sagas++;
            List<JsonNode?> absent = [.. parts.Where(x => x.Field("id").Integer() is not long id || !owned.Contains(id))];
            int coming = absent.Count(x => !Released(x.Field("release_date").TextOr()));
            log($"  {name} : {parts.Count} film(s), {absent.Count - coming} absent(s)" + (coming > 0 ? $", {coming} pas encore sorti(s)" : string.Empty));
        }

        /// <summary>Les films que les sagas de sagas.json listent sans qu'on les ait, et qu'on n'a pas encore décrits (tous, avec `force`).</summary>
        public List<long> Wanted(SagaFile sagaFile)
        {
            List<long> wanted = [];

            foreach (Saga saga in sagaFile.Read().Sagas)
                wanted.AddRange([.. saga.Films.Where(x => !owned.Contains(x) && !wanted.Contains(x) && (force || !FilmsInfo.ContainsKey($"{x}")))]);

            return wanted;
        }

        private void Keep(JsonNode? film)
        {
            string date = film.Field("release_date").TextOr();
            JsonObject data = new() { ["title"] = film.Field("title").TextOr(), ["date"] = date, ["year"] = string.Concat(date.EnumerateRunes().Take(4)), ["poster"] = string.Empty };

            if (Values.Truthy(film.Field("poster_path")))
                data["poster"] = DownloadPoster(tmdb, posters, Values.Show(film.Field("id")), Values.Show(film.Field("poster_path")), (string)data["title"]!, log, force);

            FilmsInfo[Values.Show(film.Field("id"))] = data;
            _films++;
        }

        /// <summary>(identifiant de la collection TMDB, ses films) de la saga, d'après un de ses films ; null, et une ligne au journal, quand TMDB ne la donne pas.</summary>
        private (JsonNode, List<JsonNode?>)? CollectionOf(string name, List<ItemRow> members)
        {
            if (members.Select(x => x.TmdbFilm).FirstOrDefault(x => x is not null) is not long id)
            {
                log($"  {name} : aucun film n'a d'identifiant TMDB");

                return null;
            }

            try
            {
                JsonNode? collection = tmdb.Get($"movie/{id}").Field("belongs_to_collection").Field("id");

                if (!Values.Truthy(collection))
                {
                    log($"  {name} : TMDB ne rattache ce film à aucune collection");
                    _failed++;

                    return null;
                }

                return (collection!, [.. tmdb.Get($"collection/{Values.Show(collection)}").Field("parts").List()]);
            }
            catch (WebError e)
            {
                log($"  {name} : {e.Message}");
                _failed++;

                return null;
            }
        }
    }
}
