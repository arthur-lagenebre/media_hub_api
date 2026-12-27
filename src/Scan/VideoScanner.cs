using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using MediaHub.Data;
using MediaHub.Media;

namespace MediaHub.Scan;

/// <summary>Un fichier vidéo lu (ou repris du scan précédent) : sa place, ce que ses tags disent, sa durée.</summary>
public sealed record VideoPart(string Path, string Rel, long Size, long Mtime, JsonObject Info, JsonValue Duration);

/// <summary>Films et séries, lus dans les tags Matroska : un film bien étiqueté se suffit, un fichier qui ne l'est pas garde son nom.</summary>
public static partial class VideoScanner
{
    public const int MovieRead = 3;          // la version de lecture des films, gardée avec chaque entrée (`meta["read"]`) : un fichier lu autrement est relu
    private const int MaxDepth = 3;
    private static readonly string[] SkippedPrefixes = ["__", "#", "@", "."];
    private static readonly string[] PersonTags = ["DIRECTOR", "WRITTEN_BY", "ACTOR"];
    private static readonly string[] ImageNames = ["poster", "folder", "cover", "front", "thumb"];
    private static readonly string[] ImageExtensions = [".jpg", ".jpeg", ".png", ".webp"];

    public static ScanResult Movies(MediaLibrary library, Dictionary<string, KnownEntry> known, Dictionary<string, JsonNode?> enriched)
    {
        var reader = new Reader(known, MovieRead);
        List<JsonObject> items = [];
        List<JsonObject> entries = [];

        foreach (MovieFolder movie in VideoNames.FindMovies(library.Path))
        {
            List<VideoPart> parts = [.. movie.Files.Select(x => reader.Take(x, Folder.Relative(library.Path, x))).OfType<VideoPart>()];

            if (parts.Count == 0)
                continue;

            JsonObject item = MovieItem(library, movie, parts, enriched);
            items.Add(item);
            entries.AddRange(MovieEntries(library, item, parts));
        }

        return new ScanResult(items, entries, reader.Reused, reader.Fresh, []);
    }

    public static ScanResult Shows(MediaLibrary library, Dictionary<string, KnownEntry> known, Dictionary<string, JsonNode?> enriched)
    {
        var reader = new Reader(known, 1);
        List<JsonObject> items = [];
        List<JsonObject> entries = [];

        foreach ((string folder, string container) in FindShows(library.Path, library.Path, string.Empty, 0))
        {
            List<(string Folder, long? Number)> seasons = [.. VideoNames.FindSeasons(folder).Select(x => (x.Folder, (long?)x.Number))];

            if (seasons.Count == 0)
                seasons = [(folder, null)];

            List<(JsonNode Season, VideoPart Part)> found = [];

            foreach ((string seasonFolder, long? number) in seasons)
                foreach (string path in Videos(seasonFolder))
                    if (reader.Take(path, Folder.Relative(library.Path, path)) is VideoPart part)
                        found.Add((SeasonOf(path, number, part.Info), part));

            if (found.Count == 0)
                continue;

            JsonObject item = ShowItem(library, folder, container, seasons, found, enriched);
            items.Add(item);
            entries.AddRange(ShowEntries(library, item, found));
        }

        return new ScanResult(items, entries, reader.Reused, reader.Fresh, []);
    }

    /// <summary>(infos tirées des tags, durée en secondes) d'un fichier vidéo : {} pour un fichier qui n'est pas un .mkv ou n'a pas de tags, {"unreadable": true} pour un .mkv qui ne se lit pas.</summary>
    public static (JsonObject Info, JsonValue Duration) ReadFile(string path)
    {
        if (Folder.Suffix(Path.GetFileName(path)).ToLowerInvariant() != ".mkv")
            return ([], JsonValue.Create(0L));

        List<(long Level, string Name, string Value)>? tags;
        double? minutes;

        try
        {
            (tags, minutes) = Matroska.Metadata(path);
        }
        catch (Exception)
        {
            (tags, minutes) = (null, null);
        }

        if (tags is null)
            return (new JsonObject { ["unreadable"] = true }, JsonValue.Create(0L));

        JsonValue duration = minutes is double value && value != 0 ? StoredJson.Real(value * 60) : JsonValue.Create(0L);

        return (tags.Count > 0 ? TagInfo(tags) : [], duration);
    }

    /// <summary>Ce que disent les tags Matroska d'un fichier ; ce qui est vide est omis.</summary>
    public static JsonObject TagInfo(List<(long Level, string Name, string Value)> tags)
    {
        JsonObject info = new()
        {
            ["title"] = First(tags, 50, "TITLE"), ["synopsis"] = OrElse(First(tags, 50, "SYNOPSIS"), First(tags, 50, "SUMMARY")), ["date"] = First(tags, 50, "DATE_RELEASED"), ["tmdb"] = First(tags, 50, "TMDB"),
            ["genres"] = new JsonArray([.. First(tags, 50, "GENRE").Split(',').Select(ScanText.Strip).Where(x => x.Length > 0).Select(x => (JsonNode)x)]),
            ["directors"] = Strings(All(tags, 50, "DIRECTOR")), ["writers"] = Strings(All(tags, 50, "WRITTEN_BY")),
            ["actors"] = new JsonArray([.. All(tags, 50, "ACTOR").Select(x => SplitActor(x)).Select(x => (JsonNode)new JsonObject { ["name"] = x.Name, ["role"] = x.Role })]),
            ["person_ids"] = PersonIds(tags), ["number"] = TagNumber(First(tags, 50, "PART_NUMBER")), ["collection"] = First(tags, 70, "TITLE"), ["collection_part"] = TagNumber(First(tags, 70, "PART_NUMBER")),
            ["season"] = TagNumber(First(tags, 60, "PART_NUMBER")), ["season_title"] = First(tags, 60, "TITLE"), ["has_tags"] = true
        };

        foreach (string key in info.Where(x => IsEmpty(x.Value)).Select(x => x.Key).ToList())
            info.Remove(key);

        return info;
    }

    /// <summary>« Tom Hanks (Woody (voice)) » donne (« Tom Hanks », « Woody (voice) ») ; sans parenthèse finale équilibrée, tout est le nom.</summary>
    public static (string Name, string Role) SplitActor(string text)
    {
        string body = text.TrimEnd(WhiteSpace);

        if (!body.EndsWith(')'))
            return (text, string.Empty);

        int depth = 0;

        for (int i = body.Length - 1; i >= 0; i--)
        {
            if (body[i] == ')')
            {
                depth++;
            }
            else if (body[i] == '(')
            {
                depth--;

                if (depth == 0)
                    return (body[..i].TrimEnd(WhiteSpace), body[(i + 1)..^1]);
            }
        }

        return (text, string.Empty);
    }

    /// <summary>Le nom d'un dossier en titre : sans l'identifiant TMDB épinglé.</summary>
    public static string CleanName(string name)
    {
        string rest = VideoNames.ExtractTmdbId(name).Name;

        return ScanText.Strip(rest) is { Length: > 0 } kept ? kept : rest;
    }

    private static readonly char[] WhiteSpace = [.. Enumerable.Range(0, 0x3001).Select(x => (char)x).Where(x => char.IsWhiteSpace(x) || x is >= '\u001c' and <= '\u001f')];

    private static JsonObject MovieItem(MediaLibrary library, MovieFolder movie, List<VideoPart> parts, Dictionary<string, JsonNode?> enriched)
    {
        JsonObject info = parts[0].Info;
        (string guessed, string? guessedYear, object? order) = VideoNames.ParseTitleYear(VideoNames.ExtractTmdbId(movie.RawName).Name);
        string title = OrElse(OrElse(Values.Text(info["title"]), guessed), movie.RawName);
        string year = OrElse(OrElse(Prefix(Values.Text(info["date"]), 4), guessedYear ?? string.Empty), string.Empty);
        string folder = Folder.Relative(library.Path, movie.Folder);
        string key = parts.Count == 1 ? parts[0].Rel : $"{folder}/{parts[0].Rel}";
        string image = movie.OwnsFolder ? FolderImage(movie.Folder) : string.Empty;

        JsonObject meta = new()
        {
            ["tmdb"] = info.Copy("tmdb") ?? "", ["directors"] = info.Copy("directors") ?? new JsonArray(), ["writers"] = info.Copy("writers") ?? new JsonArray(), ["actors"] = info.Copy("actors") ?? new JsonArray(),
            ["person_ids"] = info.Copy("person_ids") ?? new JsonObject(), ["date"] = info.Copy("date") ?? "",
            ["part"] = info["collection_part"] is not null ? info.Copy("collection_part") : order switch { long number => number, string text => text, _ => null },
            ["image"] = image.Length > 0 ? $"{folder}/{image}" : "", ["tagged"] = Values.Truthy(info["has_tags"]), ["folder"] = folder == "." ? "" : folder, ["duration"] = Values.Sum(parts.Select(x => (JsonNode)x.Duration))
        };

        if (KeptRating(enriched.GetValueOrDefault(ScanRows.Id(library.Id, key)) as JsonObject, meta["tmdb"]) is JsonNode rating)
            meta["tmdb_rating"] = rating;

        return ScanRows.Item(library.Id, key, "movie", title, year, Values.Text(info["synopsis"]), Genres(info["genres"]), Values.Text(info["collection"]), meta, parts.Max(x => x.Mtime), parts.Count);
    }

    private static IEnumerable<JsonObject> MovieEntries(MediaLibrary library, JsonObject item, List<VideoPart> parts)
    {
        string title = (string)item["title"]!;

        return parts.Select((part, i) => ScanRows.Entry(library.Id, (string)item["id"]!, part.Rel, "video", parts.Count == 1 ? title : $"{title} - partie {i + 1}", number: i + 1, duration: Values.Number(part.Duration) ?? 0, size: part.Size, mtime: part.Mtime,
                                                         meta: new JsonObject { ["info"] = part.Info.DeepClone(), ["read"] = MovieRead }));
    }

    /// <summary>La note TMDB qu'un film reprend de sa fiche gardée : seulement celle du film que disent ses tags.</summary>
    private static JsonNode? KeptRating(JsonObject? sheet, JsonNode? tag)
    {
        if (sheet?["tmdb_rating"] is not JsonObject rating || rating["tmdb"] is null || FilmId(tag) is not long film || !Values.Same(rating["tmdb"], JsonValue.Create(film)))
            return null;

        return rating.DeepClone();
    }

    /// <summary>L'identifiant TMDB d'un film d'après une étiquette (« movie/27205 ») ou un nombre ; null sinon.</summary>
    public static long? FilmId(JsonNode? value)
    {
        if (value is JsonValue flag && flag.GetValueKind() is System.Text.Json.JsonValueKind.True or System.Text.Json.JsonValueKind.False)
            return null;

        Match found = TmdbFilm().Match(ScanText.Strip(value is null ? string.Empty : Values.Show(value)));

        return found.Success ? ScanText.DecimalValue(found.Groups[1].Value) : null;
    }

    private static List<(string Folder, string Container)> FindShows(string root, string folder, string container, int depth)
    {
        bool isRoot = folder == root;

        if (!isRoot && (VideoNames.FindSeasons(folder).Count > 0 || Videos(folder).Count > 0))
            return [(folder, container)];

        if (depth >= MaxDepth)
            return [];

        List<(string, string)> found = [];

        foreach (string sub in Subfolders(folder))
            found.AddRange(FindShows(root, sub, isRoot ? container : container.Length > 0 ? container : Path.GetFileName(folder), depth + 1));

        return found;
    }

    private static List<string> Videos(string folder) => [.. Folder.Files(folder).Where(x => VideoNames.VideoExtensions.Contains(Folder.Suffix(Path.GetFileName(x)).ToLowerInvariant()) && !VideoNames.HasExtraName(Folder.Stem(Path.GetFileName(x)))).OrderBy(x => x, NameThenCase)];

    private static List<string> Subfolders(string folder) => [.. Folder.Subfolders(folder).Where(x => !SkippedPrefixes.Any(Path.GetFileName(x).StartsWith) && !VideoNames.IsSkippedFolder(Path.GetFileName(x))).OrderBy(x => x, NameThenCase)];

    /// <summary>Par nom sans la casse, puis par nom tel quel.</summary>
    private static readonly IComparer<string> NameThenCase = Comparer<string>.Create((x, y) =>
    {
        string left = Path.GetFileName(x);
        string right = Path.GetFileName(y);
        int folded = ScanText.CompareCodePoints(ScanText.CaseFold(left), ScanText.CaseFold(right));

        return folded != 0 ? folded : ScanText.CompareCodePoints(left, right);
    });

    private static string EpisodeTitle(string path)
    {
        string stem = ScanText.Strip(NameJunk().Replace(Folder.Stem(Path.GetFileName(path)), " "));

        return ScanText.Strip(EpisodePrefix().Replace(stem, string.Empty, 1)) is { Length: > 0 } title ? title : stem;
    }

    /// <summary>La saison d'un épisode : celle de son dossier ; à plat dans la série, celle que dit son nom (S02E03), sinon son tag, sinon la première.</summary>
    private static JsonNode SeasonOf(string path, long? number, JsonObject info)
    {
        if (number is long folder)
            return folder;

        Match guess = VideoNames.SeasonAndEpisode(Path.GetFileName(path));

        if (guess.Success)
            return ScanText.DecimalValue(guess.Groups[1].Value);

        return (long)Math.Truncate(Values.Truthy(info["season"]) ? Values.Number(info["season"]) ?? 1 : 1);
    }

    private static JsonObject ShowItem(MediaLibrary library, string folder, string container, List<(string Folder, long? Number)> seasons, List<(JsonNode Season, VideoPart Part)> found, Dictionary<string, JsonNode?> enriched)
    {
        string relative = Folder.Relative(library.Path, folder);
        (string? pinned, string name) = VideoNames.ExtractTmdbId(Path.GetFileName(folder));
        JsonObject first = found.Select(x => x.Part.Info).FirstOrDefault(x => Values.Truthy(x["collection"])) ?? [];
        List<string> years = [.. found.Where(x => Values.Truthy(x.Part.Info["date"])).Select(x => Prefix(Values.Text(x.Part.Info["date"]), 4)).Order(ScanText.CodePointOrder)];
        JsonObject extra = enriched.GetValueOrDefault(ScanRows.Id(library.Id, relative)) as JsonObject ?? [];
        string image = FolderImage(folder);
        JsonObject images = [];

        foreach ((string seasonFolder, long? number) in seasons)
            if (number is not null && FolderImage(seasonFolder) is { Length: > 0 } picture)
                images[number.Value.ToString(System.Globalization.CultureInfo.InvariantCulture)] = $"{Folder.Relative(library.Path, seasonFolder)}/{picture}";

        JsonObject meta = new()
        {
            ["tmdb_pinned"] = pinned ?? "", ["image"] = image.Length > 0 ? $"{relative}/{image}" : "",
            ["seasons"] = new JsonArray([.. found.Select(x => x.Season).DistinctBy(x => Values.Number(x)).OrderBy(x => Values.Number(x)).Select(x => x.DeepClone())]),
            ["season_images"] = images, ["folder"] = relative, ["tagged"] = found.Any(x => Values.Truthy(x.Part.Info["has_tags"]))
        };

        foreach ((string key, JsonNode? value) in extra.Where(x => x.Key is not ("summary" or "genres" or "year" or "title")))
            meta[key] = value?.DeepClone();

        string title = OrElse(OrElse(Values.Text(extra["title"]), Values.Text(first["collection"])), name);
        string year = Values.Truthy(extra["year"]) ? Values.Show(extra["year"]) : years.FirstOrDefault(string.Empty);

        return ScanRows.Item(library.Id, relative, "show", title, year, Values.Truthy(extra["summary"]) ? Values.Show(extra["summary"]) : "", Genres(extra["genres"]), container, meta, found.Max(x => x.Part.Mtime), found.Count);
    }

    private static IEnumerable<JsonObject> ShowEntries(MediaLibrary library, JsonObject item, List<(JsonNode Season, VideoPart Part)> found)
    {
        IOrderedEnumerable<(JsonNode Season, VideoPart Part, string Name, JsonNode Number)> ordered = found.Select(x => (x.Season, x.Part, Name: Path.GetFileName(x.Part.Path), Number: Values.OrNull(x.Part.Info["number"]) ?? Values.OrNull(VideoNames.DetectEpisodeNumber(Path.GetFileName(x.Part.Path))) ?? 9999))
                           .OrderBy(x => x.Season, Comparer<JsonNode>.Create((x, y) => Values.Compare(x, y))).ThenBy(x => x.Number, Comparer<JsonNode>.Create((x, y) => Values.Compare(x, y)))
                           .ThenBy(x => ScanText.CaseFold(x.Name), ScanText.CodePointOrder).ThenBy(x => x.Name, ScanText.CodePointOrder);

        foreach ((JsonNode season, VideoPart part, string name, _) in ordered)
        {
            JsonNode? number = part.Info["number"]?.DeepClone() ?? (VideoNames.DetectEpisodeNumber(name) is int detected ? JsonValue.Create((long)detected) : null);
            string title = OrElse(Values.Text(part.Info["title"]), EpisodeTitle(part.Path));

            yield return ScanRows.Entry(library.Id, (string)item["id"]!, part.Rel, "video", title, Values.Text(part.Info["synopsis"]), season.DeepClone(), number: number, duration: Values.Number(part.Duration) ?? 0, size: part.Size, mtime: part.Mtime,
                                        meta: new JsonObject { ["info"] = part.Info.DeepClone() });
        }
    }

    /// <summary>L'image posée dans un dossier (poster.jpg, folder.png…), son nom tel qu'écrit ; "" s'il n'y en a pas.</summary>
    public static string FolderImage(string folder)
    {
        Dictionary<string, string> names = [];

        try
        {
            foreach (string file in Directory.EnumerateFiles(folder, "*", new EnumerationOptions { AttributesToSkip = 0, IgnoreInaccessible = false }))
                names[ScanText.CaseFold(Path.GetFileName(file))] = Path.GetFileName(file);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return string.Empty;
        }

        foreach (string name in ImageNames)
            foreach (string extension in ImageExtensions)
                if (names.TryGetValue(name + extension, out string? found))
                    return found;

        return string.Empty;
    }

    private static IEnumerable<string> Genres(JsonNode? node) => (node as JsonArray ?? []).Select(x => Values.Show(x));

    private static JsonArray Strings(IEnumerable<string> values) => new([.. values.Select(x => (JsonNode)x)]);

    private static string First(List<(long Level, string Name, string Value)> tags, long level, string name) => tags.FirstOrDefault(x => x.Level == level && x.Name == name && x.Value.Length > 0).Value ?? string.Empty;

    private static IEnumerable<string> All(List<(long Level, string Name, string Value)> tags, long level, string name) => tags.Where(x => x.Level == level && x.Name == name && x.Value.Length > 0).Select(x => x.Value);

    /// <summary>Un numéro de tag : un entier s'il en est un (« 2 », « 2.0 »), un décimal sinon (« 1,5 ») ; null s'il ne se lit pas.</summary>
    private static JsonValue? TagNumber(string text)
    {
        if (Lenient.Float(text.Replace(',', '.')) is not double value)
            return null;

        return double.IsFinite(value) && value == Math.Truncate(value) && Math.Abs(value) < 9e18 ? JsonValue.Create((long)value) : StoredJson.Real(value);
    }

    /// <summary>{nom: identifiant TMDB} des personnes dont le tag est immédiatement suivi de son fils « TAG/TMDB » (« person/1234 »).</summary>
    private static JsonObject PersonIds(List<(long Level, string Name, string Value)> tags)
    {
        JsonObject ids = [];
        (string Key, string Value)? father = null;

        foreach ((long level, string key, string value) in tags)
        {
            if (level != 50)
                continue;

            if (PersonTags.Contains(key))
            {
                father = (key, value);
                continue;
            }

            Match found = father is { } parent && key == parent.Key + "/TMDB" ? PersonId().Match(value) : Match.Empty;

            if (found.Success && father!.Value.Value.Length > 0)
            {
                string name = father.Value.Key == "ACTOR" ? SplitActor(father.Value.Value).Name : father.Value.Value;
                ids.TryAdd(name, ScanText.DecimalValue(found.Groups[1].Value));
            }

            father = null;
        }

        return ids;
    }

    private static bool IsEmpty(JsonNode? node) => node switch
    {
        null => true,
        JsonObject map => map.Count == 0,
        JsonArray list => list.Count == 0,
        JsonValue value => value.GetValueKind() == System.Text.Json.JsonValueKind.String && value.GetValue<string>().Length == 0,
        _ => false
    };

    private static string OrElse(string value, string fallback) => value.Length > 0 ? value : fallback;

    /// <summary>Les `count` premiers points de code.</summary>
    private static string Prefix(string text, int count) => string.Concat(text.EnumerateRunes().Take(count).Select(x => x.ToString()));

    /// <summary>Lit un fichier vidéo, ou reprend ce que le scan précédent en avait lu s'il n'a pas bougé et l'avait lu de la même façon (`version`).</summary>
    private sealed class Reader(Dictionary<string, KnownEntry> known, int version)
    {
        public int Reused { get; private set; }
        public int Fresh { get; private set; }

        public VideoPart? Take(string path, string rel)
        {
            if (Folder.Stat(path) is not (long size, long mtime))
                return null;

            KnownEntry? row = known.GetValueOrDefault(rel);

            if (ScanRows.Unchanged(row, size, mtime) && ScanRows.Parse(row!.Meta) is JsonObject meta && meta["info"] is JsonObject info && !Values.Truthy(info["unreadable"]) && Values.Same(meta.ContainsKey("read") ? meta["read"] : 1, JsonValue.Create(version)))
            {
                Reused++;

                return new VideoPart(path, rel, size, mtime, (JsonObject)info.DeepClone(), StoredJson.Real(row.Duration));
            }

            Fresh++;
            (JsonObject fresh, JsonValue duration) = ReadFile(path);

            return new VideoPart(path, rel, size, mtime, fresh, duration);
        }
    }

    [GeneratedRegex(@"[._]+")]
    private static partial Regex NameJunk();

    [GeneratedRegex(@"^\s*(?:s\d{1,2}\s*e\d{1,3}|\d{1,3})\s*[-–.]?\s*", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex EpisodePrefix();

    [GeneratedRegex(@"^person/([0-9]{1,12})$")]
    private static partial Regex PersonId();

    [GeneratedRegex(@"^(?:movie/)?([0-9]{1,12})$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex TmdbFilm();
}

/// <summary>Ce qu'un scan écrirait pour une bibliothèque : ses éléments, ses fichiers, le nombre de fichiers lus et repris, et les valeurs à garder dans kv.</summary>
public sealed record ScanResult(List<JsonObject> Items, List<JsonObject> Entries, int Reused, int Read, Dictionary<string, JsonNode?> Kv);
