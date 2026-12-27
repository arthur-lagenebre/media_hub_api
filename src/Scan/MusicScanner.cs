using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace MediaHub.Scan;

/// <summary>Une piste d'un album : son fichier, ce que ses tags disent (gardé d'un scan à l'autre), ou l'erreur qui l'a rendue illisible.</summary>
public sealed class MusicTrack(string path, string rel, long size, long mtime, string kind, long? discFolder)
{
    public string Path { get; } = path;
    public string Rel { get; } = rel;
    public long Size { get; } = size;
    public long Mtime { get; } = mtime;
    public string Kind { get; } = kind;
    public long? DiscFolder { get; } = discFolder;
    public JsonObject Info { get; set; } = [];
    public string? Error { get; set; }

    public string Title => Values.Truthy(Info["title"]) ? Values.Show(Info["title"]) : Folder.Stem(System.IO.Path.GetFileName(Path));

    public JsonNode? Number => Info["number"];

    public JsonNode Disc => Values.Truthy(Info["disc"]) ? Info["disc"]!.DeepClone() : StoredJson.Int(1);

    public JsonNode Duration => Values.Truthy(Info["duration"]) ? Info["duration"]!.DeepClone() : StoredJson.Int(0);

    public string Stem => Folder.Stem(System.IO.Path.GetFileName(Path));
}

/// <summary>Ce que le nom du dossier d'un album dit, à défaut de tags.</summary>
public sealed record AlbumHints(string Artist, string Title, string Year);

/// <summary>Un album de la médiathèque, tel que le disque le range : un dossier qui contient de l'audio, lui ou ses dossiers de disque.</summary>
public sealed class MusicRelease(string folder, string rel, List<MusicTrack> tracks, AlbumHints hints, string? coverFile)
{
    private static readonly HashSet<string> Placeholders = ["[none]", "[no label]", "[unknown]"];

    public string Folder { get; } = folder;
    public string Rel { get; } = rel;
    public List<MusicTrack> Tracks { get; } = tracks;
    public AlbumHints Hints { get; } = hints;
    public string? CoverFile { get; } = coverFile;

    public string Title => Tagged("album") is { Length: > 0 } album ? album : Hints.Title.Length > 0 ? Hints.Title : Path.GetFileName(Folder);

    public string Artist => new[] { Tagged("albumartist"), Tagged("artist"), Hints.Artist }.FirstOrDefault(x => x.Length > 0) ?? MusicScanner.UnknownArtist;

    public string ArtistId => MusicScanner.ArtistId(Artist);

    public string ArtistMbid => Tagged("artistid");

    public string Year => Tagged("year");

    public string Label => Shown("label");

    public string Catalog => Shown("catalog");

    /// <summary>L'édition MusicBrainz, quand tous les fichiers la déclarent.</summary>
    public string Mbid
    {
        get
        {
            List<JsonNode?> ids = [];

            foreach (MusicTrack track in Tracks)
                if (!ids.Any(x => Same(x, track.Info["mbid"])))
                    ids.Add(track.Info["mbid"]);

            return ids.Count == 1 && Values.Truthy(ids[0]) ? Values.Show(ids[0]) : string.Empty;
        }
    }

    public List<string> Genres => MusicScanner.MostCommon(Tracks.SelectMany(t => MusicScanner.Strings(t.Info["genres"])), MusicScanner.MaxGenres);

    public JsonValue Duration => Values.Sum(Tracks.Select(t => (JsonNode?)t.Duration));

    public List<string> Formats => [.. Tracks.Select(t => t.Kind.ToUpperInvariant()).Distinct().Order(ScanText.CodePointOrder)];

    /// <summary>[(numéro de disque, [pistes dans l'ordre])].</summary>
    public List<(JsonNode Number, List<MusicTrack> Tracks)> Discs
    {
        get
        {
            List<(JsonNode Number, List<MusicTrack> Tracks)> grouped = [];

            foreach (MusicTrack track in Tracks)
            {
                JsonNode disc = track.Disc;
                int at = grouped.FindIndex(x => Values.Same(x.Number, disc));

                if (at < 0)
                    grouped.Add((disc, [track]));
                else
                    grouped[at].Tracks.Add(track);
            }

            return [.. grouped.OrderBy(x => x.Number, Comparer<JsonNode>.Create(Values.Compare)).Select(x => (x.Number, x.Tracks.OrderBy(t => t, TrackOrder).ToList()))];
        }
    }

    public long Tagged() => Tracks.Count(t => Values.Truthy(t.Info["mbid"]));

    /// <summary>(possédées, attendues) quand les tags disent qu'il manque des pistes ; sinon null.</summary>
    public (long Owned, long Expected)? Progress()
    {
        long lacking = 0;

        foreach ((JsonNode _, List<MusicTrack> tracks) in Discs)
        {
            List<double> totals = [.. tracks.Where(t => Values.Truthy(t.Info["tracktotal"])).Select(t => Values.Number(t.Info["tracktotal"]) ?? 0)];
            List<JsonNode?> numbers = [.. tracks.Select(t => t.Number)];

            if (totals.Count == 0 || numbers.Any(x => x is null))
                continue;

            double total = totals.Max();

            if (!(1 < total && total <= MusicScanner.MaxTracks))
                continue;

            HashSet<double> seen = [.. numbers.Select(x => Values.Number(x) ?? double.NaN)];
            lacking += Enumerable.Range(1, (int)total).Count(n => !seen.Contains(n));
        }

        return lacking > 0 ? (Tracks.Count, Tracks.Count + lacking) : null;
    }

    public string Tagged(string name) => MusicScanner.MostCommon(Tracks.Select(t => MusicScanner.String(t.Info[name])), 1).FirstOrDefault(string.Empty);

    private string Shown(string name)
    {
        string value = Tagged(name);

        return Placeholders.Contains(ScanText.CaseFold(value)) ? string.Empty : value;
    }

    private static bool Same(JsonNode? left, JsonNode? right) => left is null || right is null ? left is null && right is null : JsonNode.DeepEquals(left, right) || Values.Same(left, right);

    private static readonly IComparer<MusicTrack> TrackOrder = Comparer<MusicTrack>.Create((x, y) =>
    {
        int order = (x.Number is null).CompareTo(y.Number is null);

        if (order == 0)
            order = Values.Compare(Values.Truthy(x.Number) ? x.Number : StoredJson.Int(0), Values.Truthy(y.Number) ? y.Number : StoredJson.Int(0));

        return order != 0 ? order : ScanText.CompareCodePoints(ScanText.Fold(x.Stem), ScanText.Fold(y.Stem));
    });
}

/// <summary>Un album qui manque : l'année et le titre que dit le nom d'un fichier posé dans le dossier de l'artiste, et son image s'il en a une.</summary>
public sealed record WantedAlbum(string Year, string Title, string? Cover = null, string Stamp = "")
{
    public (string Year, string Fold) Order => (Year, ScanText.Fold(Title));

    public string Key => $"{Convert.ToHexStringLower(SHA1.HashData(Encoding.UTF8.GetBytes($"{Order.Year}|{Order.Fold}")))[..8]}-wanted-{Stamp}";

    public bool SameAs(WantedAlbum other) => Year == other.Year && Title == other.Title;
}

/// <summary>Le scan d'une bibliothèque de musique : les albums tels que leurs tags (FLAC et MP3) les décrivent, et les albums manquants que le dossier d'un artiste annonce.</summary>
public static partial class MusicScanner
{
    public const string UnknownArtist = "Artiste inconnu";
    public const int MaxTracks = 500;
    public const int MaxGenres = 6;

    private static readonly HashSet<string> AudioExtensions = [".flac", ".mp3"];
    private static readonly HashSet<string> OtherAudioExtensions = [".m4a", ".aac", ".ogg", ".opus", ".wma", ".ape", ".wv", ".wav", ".aif", ".aiff", ".dsf"];
    private static readonly string[] CoverNames = ["cover", "folder", "front", "album", "albumart"];
    internal static readonly string[] CoverExtensions = [".jpg", ".jpeg", ".png", ".webp", ".gif", ".bmp"];
    private static readonly string[] CachedKeys = ["artists", "albumartists", "disc_title", "release_types", "date"];

    public static ScanResult Scan(MediaLibrary library, Dictionary<string, KnownEntry> known)
    {
        string root = library.Path;
        List<MusicRelease> releases = Releases(root);
        int reused = 0, read = 0;

        foreach (MusicTrack track in releases.SelectMany(r => r.Tracks))
        {
            KnownEntry? row = known.GetValueOrDefault(track.Rel);
            JsonObject? cached = ScanRows.Unchanged(row, track.Size, track.Mtime) && ScanRows.Parse(row!.Meta) is JsonObject meta && meta["info"] is JsonObject info ? info : null;

            if (cached is { Count: > 0 } && CachedKeys.All(cached.ContainsKey))
            {
                track.Info = (JsonObject)cached.DeepClone();
                reused++;
            }
            else
            {
                ReadInfo(track);
                read++;
            }
        }

        var credits = releases.ToDictionary(r => r.Rel, AlbumCredits, StringComparer.Ordinal);
        Dictionary<string, string> homes = ArtistDirs(releases, r => credits[r.Rel].Count > 0 ? Values.Show(credits[r.Rel][0]["id"]) : r.ArtistId);
        List<JsonObject> items = [], entries = [];

        foreach (MusicRelease release in releases)
        {
            JsonObject item = AlbumItem(library.Id, release, homes, credits[release.Rel]);
            items.Add(item);
            entries.AddRange(release.Tracks.Select(t => ScanRows.Entry(library.Id, Values.Show(item["id"]), t.Rel, "audio", t.Title, disc: t.Disc, number: t.Number?.DeepClone(), duration: Values.Number(t.Duration) ?? 0, size: t.Size, mtime: t.Mtime, meta: new JsonObject { ["info"] = t.Info.DeepClone(), ["error"] = t.Error ?? string.Empty, ["format"] = t.Kind })));
        }

        var mains = releases.ToDictionary(r => r.Rel, r => MainArtist(r, credits[r.Rel], homes).Id, StringComparer.Ordinal);
        List<(string Artist, List<WantedAlbum> Albums)> found = NotOwnedNearby(releases, ByMainArtist(FindWanted(root, releases), releases, mains), mains);
        JsonObject sheet = [];

        foreach ((string artist, List<WantedAlbum> albums) in found)
            sheet[artist] = new JsonArray([.. albums.Select(w => (JsonNode)new JsonObject { ["year"] = w.Year, ["title"] = w.Title, ["key"] = w.Key, ["cover"] = w.Cover ?? string.Empty })]);

        return new ScanResult(items, entries, reused, read, new Dictionary<string, JsonNode?> { [$"wanted:{library.Id}"] = sheet });
    }

    /// <summary>Identifiant de la page d'un artiste : ses albums, qui s'écrivent à la casse et aux accents près, partagent la même.</summary>
    public static string ArtistId(string name) => Convert.ToHexStringLower(SHA1.HashData(Encoding.UTF8.GetBytes(ScanText.Fold(name))))[..8];

    /// <summary>Les `count` valeurs non vides les plus répandues, les premières vues d'abord à égalité.</summary>
    public static List<string> MostCommon(IEnumerable<string> values, int count)
    {
        Dictionary<string, int> counts = new(StringComparer.Ordinal);
        List<string> order = [];

        foreach (string value in values.Where(x => x.Length > 0))
            if (counts.TryAdd(value, 1))
                order.Add(value);
            else
                counts[value]++;

        return [.. order.OrderByDescending(x => counts[x]).Take(count)];
    }

    /// <summary>Le texte d'une valeur JSON, "" quand ce n'en est pas un.</summary>
    public static string String(JsonNode? node) => node is JsonValue value && value.TryGetValue(out string? text) ? text : string.Empty;

    /// <summary>Les textes d'une liste JSON.</summary>
    public static List<string> Strings(JsonNode? node) => node is JsonArray list ? [.. list.Select(String)] : [];

    // ------------------------------------------------------------------
    // Les albums sur le disque
    // ------------------------------------------------------------------

    /// <summary>Les albums sous `root`, dans l'ordre du disque ; seuls noms, tailles et dates sont lus.</summary>
    public static List<MusicRelease> Releases(string root)
    {
        List<MusicRelease> found = [];

        foreach ((string folder, List<(string Path, string Place)> files) in FindAlbums(root))
        {
            string rel = folder == root ? string.Empty : Folder.Relative(root, folder);

            if (rel.Split('/').Any(x => x.StartsWith("__", StringComparison.Ordinal) || x.StartsWith('#') || x.StartsWith('@')))
                continue;

            List<MusicTrack> tracks = [];

            foreach ((string path, string place) in files)
                if (Folder.Stat(path) is (long size, long mtime))
                    tracks.Add(new MusicTrack(path, Folder.Relative(root, path), size, mtime, Folder.Suffix(Path.GetFileName(path)).ToLowerInvariant().TrimStart('.'), place == folder ? null : DiscNumber(Path.GetFileName(place))));

            if (tracks.Count == 0)
                continue;

            AlbumHints hints = FolderHints(folder);

            if (!rel.Contains('/'))
                hints = hints with { Artist = string.Empty };

            found.Add(new MusicRelease(folder, rel, tracks, hints, FindCover(folder)));
        }

        return found;
    }

    private static List<(string Folder, List<(string Path, string Place)> Files)> FindAlbums(string root)
    {
        List<(string, List<(string, string)>)> albums = [];

        void Visit(string folder)
        {
            List<string> subs = [.. Folder.Subfolders(folder).Where(x => !Path.GetFileName(x).StartsWith('.'))];
            List<string> discs = DiscDirs(subs);
            List<string> places = [folder, .. discs];
            List<(string, string)> files = [.. places.SelectMany(x => Folder.FilesWithExtensions(x, AudioExtensions).Select(f => (f, x)))];

            if (files.Count > 0 || places.Any(x => Folder.FilesWithExtensions(x, OtherAudioExtensions).Count > 0))
                albums.Add((folder, files));

            foreach (string sub in subs.Where(x => !discs.Contains(x)))
                Visit(sub);
        }

        if (Folder.IsFolder(root))
            Visit(root);

        return albums;
    }

    private static List<string> DiscDirs(List<string> subs)
    {
        List<string> named = [.. subs.Where(x => DiscDir().IsMatch(Path.GetFileName(x)))];
        List<string> numbered = [.. subs.Where(x => !named.Contains(x) && NumberedDiscDir().IsMatch(Path.GetFileName(x)))];

        if (numbered.Count >= 2 && numbered.Select(x => DiscNumber(Path.GetFileName(x)) ?? -1).Order().SequenceEqual(Enumerable.Range(1, numbered.Count).Select(x => (long)x)))
            named.AddRange(numbered);

        return [.. named.Order(Folder.PathOrder)];
    }

    private static long? DiscNumber(string name)
    {
        Match found = DiscDir().Match(name);

        if (!found.Success)
            found = NumberedDiscDir().Match(name);

        return found.Success ? ScanText.DecimalValue(found.Groups[1].Value) : null;
    }

    /// <summary>Ce que le nom du dossier dit (et celui de son parent pour l'artiste).</summary>
    public static AlbumHints FolderHints(string folder)
    {
        string name = Path.GetFileName(folder);
        string parent = Path.GetFileName(Path.GetDirectoryName(folder)) ?? string.Empty;

        if (Mbid().Match(name) is { Success: true } pinned)
            name = string.Join(' ', ScanText.Words(name[..pinned.Index] + " " + name[(pinned.Index + pinned.Length)..]));

        if (YearPrefix().Match(name) is { Success: true } prefixed)
            return new AlbumHints(parent, ScanText.Strip(prefixed.Groups[2].Value), prefixed.Groups[1].Value);

        string year = string.Empty;

        if (YearParen().Match(name) is { Success: true } paren)
            (year, name) = (paren.Groups[1].Value, name[..paren.Index]);

        name = ReleaseTail().Replace(name, string.Empty).Trim(' ', '-', '_', '.');
        int split = name.IndexOf(" - ", StringComparison.Ordinal);

        return split >= 0 ? new AlbumHints(ScanText.Strip(name[..split]), ScanText.Strip(name[(split + 3)..]), year) : new AlbumHints(parent, name, year);
    }

    /// <summary>Le fichier cover du dossier de l'album (« cover.jpg » avant « folder.png »), ou null ; le nom se lit sans tenir compte de la casse.</summary>
    private static string? FindCover(string folder)
    {
        Dictionary<string, string> found = new(StringComparer.Ordinal);

        try
        {
            foreach (string path in Directory.EnumerateFiles(folder, "*", new EnumerationOptions { AttributesToSkip = 0 }))
                found[ScanText.CaseFold(Path.GetFileName(path))] = path;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return null;
        }

        return CoverNames.SelectMany(n => CoverExtensions.Select(e => n + e)).Select(found.GetValueOrDefault).FirstOrDefault(x => x is not null);
    }

    /// <summary>« taille-date » d'un fichier, "" s'il ne se lit pas.</summary>
    private static string Stamp(string path) => Folder.Stat(path) is (long size, long mtime) ? $"{size}-{mtime}" : string.Empty;

    // ------------------------------------------------------------------
    // Les tags d'une piste
    // ------------------------------------------------------------------

    /// <summary>Lit les tags d'une piste ; un fichier illisible garde son erreur.</summary>
    public static void ReadInfo(MusicTrack track)
    {
        track.Info = [];
        track.Error = null;

        try
        {
            var meta = AudioTags.Read(track.Path);
            JsonObject info = TrackInfo(track.Path, meta, track.DiscFolder);

            foreach ((string key, JsonNode? value) in Credits(meta))
                info[key] = value;

            info["release_types"] = new JsonArray([.. meta.Values("RELEASETYPE").Where(x => ScanText.Strip(x).Length > 0).Select(x => (JsonNode)ScanText.Strip(x).ToLowerInvariant())]);
            info["disc_title"] = ScanText.Strip(meta.First("DISCSUBTITLE"));
            track.Info = info;
        }
        catch (AudioError e)
        {
            track.Error = e.Message;
        }
    }

    /// <summary>Ce qu'une fiche retient d'une piste : disque, numéro et titre (tags, puis dossier de disque, puis nom du fichier), et les tags de l'album.</summary>
    public static JsonObject TrackInfo(string path, AudioTags meta, long? discFolder)
    {
        string stem = Folder.Stem(Path.GetFileName(path));
        long? disc = Number(meta.First("DISCNUMBER"));
        long? track = Number(meta.First("TRACKNUMBER"));

        if (discFolder is not null)
            disc = discFolder;

        if (track is null)
        {
            Match paired = DiscTrackName().Match(stem);
            Match lead = LeadNumber().Match(stem);

            if (paired.Success)
                (disc, track) = (disc ?? ScanText.DecimalValue(paired.Groups[1].Value), ScanText.DecimalValue(paired.Groups[2].Value));
            else if (lead.Success)
                track = ScanText.DecimalValue(lead.Groups[1].Value);
        }

        string title = meta.First("TITLE") is { Length: > 0 } tagged ? tagged : stem;
        Match year = Year().Match(new[] { "ORIGINALYEAR", "ORIGINALDATE", "DATE", "YEAR" }.Select(meta.First).FirstOrDefault(x => x.Length > 0) ?? string.Empty);

        return new JsonObject
        {
            ["title"] = title, ["disc"] = Long(disc), ["number"] = Long(track), ["artist"] = meta.First("ARTIST"), ["albumartist"] = meta.First("ALBUMARTIST") is { Length: > 0 } albumArtist ? albumArtist : meta.First("ALBUM ARTIST"), ["album"] = meta.First("ALBUM"),
            ["artistid"] = ArtistMbid(meta), ["year"] = year.Success ? year.Value : string.Empty, ["date"] = meta.First("DATE"),
            ["genres"] = new JsonArray([.. meta.Values("GENRE").SelectMany(x => x.Split(';')).Select(ScanText.Strip).Where(x => x.Length > 0).Select(x => (JsonNode)x)]),
            ["label"] = meta.First("LABEL"), ["catalog"] = meta.First("CATALOGNUMBER"), ["tracktotal"] = Long(Total(meta, "TRACKNUMBER", "TRACKTOTAL", "TOTALTRACKS")), ["disctotal"] = Long(Total(meta, "DISCNUMBER", "DISCTOTAL", "TOTALDISCS")),
            ["mbid"] = ScanText.Strip(meta.First("MUSICBRAINZ_ALBUMID")).ToLowerInvariant(), ["duration"] = meta.Duration is double seconds && seconds != 0 ? StoredJson.Real(Values.Round(seconds, 2)) : null, ["cover"] = meta.Pictures > 0
        };
    }

    private static JsonValue? Long(long? value) => value is long number ? StoredJson.Int(number) : null;

    private static long? Number(string text) => TrackNumber().Match(text) is { Success: true } found ? ScanText.DecimalValue(found.Groups[1].Value) : null;

    /// <summary>Un total de pistes ou de disques : sa propre clé, sinon la partie après le « / » du numéro (« 3/12 »).</summary>
    private static long? Total(AudioTags meta, string joined, params string[] keys)
    {
        foreach (string key in keys)
            if (ShortNumber().Match(meta.First(key)) is { Success: true } found && ScanText.DecimalValue(found.Groups[1].Value) is long value and not 0)
                return value;

        return TotalOfNumber().Match(meta.First(joined)) is { Success: true } total ? ScanText.DecimalValue(total.Groups[1].Value) : null;
    }

    /// <summary>L'identifiant MusicBrainz de l'artiste de l'album, quand les tags en donnent un seul.</summary>
    private static string ArtistMbid(AudioTags meta)
    {
        List<string> found = [.. meta.Values("MUSICBRAINZ_ALBUMARTISTID").Select(ScanText.Strip).Where(x => x.Length > 0).Select(x => x.ToLowerInvariant()).Distinct(StringComparer.Ordinal)];
        string only = found.Count == 1 ? found[0] : string.Empty;

        return Uuid().IsMatch(only) ? only : string.Empty;
    }

    /// <summary>Les artistes crédités d'une piste : un nom par artiste (ARTISTS), associé à son identifiant quand les deux listes ont la même longueur.</summary>
    private static List<(string, JsonNode?)> Credits(AudioTags meta)
    {
        List<string> names = [.. meta.Values("ARTISTS").Select(ScanText.Strip).Where(x => x.Length > 0)];
        List<string> ids = [.. meta.Values("MUSICBRAINZ_ARTISTID").Select(ScanText.Strip).Where(x => x.Length > 0).Select(x => x.ToLowerInvariant())];
        bool paired = names.Count == ids.Count;

        return
        [
            ("artists", new JsonArray([.. names.Select((name, n) => (JsonNode)new JsonObject { ["name"] = name, ["id"] = paired ? ids[n] : string.Empty })])),
            ("albumartists", new JsonArray([.. meta.Values("ALBUMARTISTS").Select(ScanText.Strip).Where(x => x.Length > 0).Select(x => (JsonNode)x)])),
            ("albumartist_ids", new JsonArray([.. meta.Values("MUSICBRAINZ_ALBUMARTISTID").Select(ScanText.Strip).Where(x => x.Length > 0).Select(x => (JsonNode)x.ToLowerInvariant())]))
        ];
    }

    // ------------------------------------------------------------------
    // L'album et ses artistes
    // ------------------------------------------------------------------

    /// <summary>La liste que la plupart des pistes portent sous `key` (une piste sans liste ne compte pas).</summary>
    private static List<string> MostCommonList(MusicRelease release, string key)
    {
        List<List<string>> lists = [.. release.Tracks.Select(t => Strings(t.Info[key])).Where(x => x.Count > 0)];
        string? best = MostCommon(lists.Select(x => string.Join('\0', x) + "\0"), 1).FirstOrDefault();

        return best is null ? [] : lists.First(x => string.Join('\0', x) + "\0" == best);
    }

    private static List<JsonObject> AlbumCredits(MusicRelease release)
    {
        List<string> names = MostCommonList(release, "albumartists");
        List<string> mbids = MostCommonList(release, "albumartist_ids");
        bool paired = names.Count == mbids.Count;

        return [.. names.Select((name, n) => new JsonObject { ["name"] = name, ["id"] = ArtistId(name), ["mbid"] = paired ? mbids[n] : string.Empty })];
    }

    private static (string Id, string Mbid, string Dir) MainArtist(MusicRelease release, List<JsonObject> credits, Dictionary<string, string> homes)
    {
        if (credits.Count == 0)
            return (release.ArtistId, release.ArtistMbid, homes.GetValueOrDefault(release.ArtistId, string.Empty));

        string? top = release.Rel.Contains('/') ? release.Rel.Split('/')[0] : null;
        JsonObject main = credits.FirstOrDefault(c => top is { Length: > 0 } && homes.GetValueOrDefault(Values.Show(c["id"])) == top) ?? credits[0];
        string id = Values.Show(main["id"]);

        return (id, Values.Show(main["mbid"]), homes.GetValueOrDefault(id, string.Empty));
    }

    /// <summary>{id d'artiste: le nom de son dossier à la racine} : celui où il a la majorité des albums qui s'y rangent.</summary>
    private static Dictionary<string, string> ArtistDirs(List<MusicRelease> releases, Func<MusicRelease, string> artistOf)
    {
        Dictionary<string, List<string>> inside = new(StringComparer.Ordinal);

        foreach (MusicRelease release in releases)
        {
            string[] parts = release.Rel.Split('/');

            if (parts.Length >= 2)
            {
                if (!inside.TryGetValue(parts[0], out List<string>? artists))
                    inside[parts[0]] = artists = [];

                artists.Add(artistOf(release));
            }
        }

        Dictionary<string, (string Name, int Count)> best = new(StringComparer.Ordinal);

        foreach ((string name, List<string> artists) in inside.OrderBy(x => x.Key, ScanText.CodePointOrder))
        {
            string artist = MostCommon(artists, 1)[0];
            int n = artists.Count(x => x == artist);

            if (n * 2 > artists.Count && n > (best.TryGetValue(artist, out (string Name, int Count) known) ? known.Count : 0))
                best[artist] = (name, n);
        }

        return best.ToDictionary(x => x.Key, x => x.Value.Name, StringComparer.Ordinal);
    }

    /// <summary>{"2": "Bonus"} : le titre de chaque disque qui en a un, pour un album de plusieurs disques ; un titre qui ne fait que répéter le numéro est écarté.</summary>
    private static JsonObject DiscTitles(MusicRelease release)
    {
        List<(JsonNode Number, List<MusicTrack> Tracks)> discs = release.Discs;
        JsonObject found = [];

        if (discs.Count < 2)
            return found;

        foreach ((JsonNode number, List<MusicTrack> tracks) in discs)
        {
            string title = MostCommon(tracks.Select(t => String(t.Info["disc_title"])), 1).FirstOrDefault(string.Empty);
            string shown = Values.Show(number);

            if (title.Length > 0 && !Regex.IsMatch(title, $@"^(?:disc|disk|disque|cd)\s*0*{Regex.Escape(shown)}\z", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant))
                found[shown] = title;
        }

        return found;
    }

    private static JsonObject AlbumItem(string library, MusicRelease release, Dictionary<string, string> homes, List<JsonObject> credits)
    {
        (long Owned, long Expected)? progress = release.Progress();
        (string artistId, string artistMbid, string artistDir) = MainArtist(release, credits, homes);
        string? cover = release.CoverFile is string file && IsAlbumCover(Path.GetFileName(file)) ? Path.GetFileName(file) : null;
        List<(JsonNode Number, List<MusicTrack> Tracks)> discs = release.Discs;

        JsonObject meta = new()
        {
            ["artist"] = release.Artist, ["artist_id"] = artistId, ["artist_mbid"] = artistMbid, ["artist_mbids"] = new JsonArray([.. MostCommonList(release, "albumartist_ids").Select(x => (JsonNode)x)]), ["mbid"] = release.Mbid, ["label"] = release.Label,
            ["catalog"] = release.Catalog, ["formats"] = new JsonArray([.. release.Formats.Select(x => (JsonNode)x)]), ["tagged"] = release.Tagged(), ["folder"] = release.Rel, ["artist_dir"] = artistDir,
            ["cover_file"] = cover ?? string.Empty, ["has_cover"] = cover is not null,
            ["progress"] = progress is (long owned, long expected) ? new JsonArray(owned, expected) : null, ["discs"] = discs.Count, ["duration"] = release.Duration
        };

        if (MostCommonList(release, "release_types") is { Count: > 0 } types)
            meta["release_types"] = new JsonArray([.. types.Select(x => (JsonNode)x)]);

        if (credits.Count > 0)
            meta["credits"] = new JsonArray([.. credits.Select(x => x.DeepClone())]);

        if (DiscTitles(release) is { Count: > 0 } titles)
            meta["disc_titles"] = titles;

        return ScanRows.Item(library, release.Rel.Length > 0 ? release.Rel : ".", "album", release.Title, release.Year, genres: release.Genres, group: release.Artist, meta: meta, added: release.Tracks.Max(t => t.Mtime), count: release.Tracks.Count);
    }

    /// <summary>La seule pochette d'un album : cover.jpg, cover.png... (la casse ne compte pas).</summary>
    internal static bool IsAlbumCover(string name)
    {
        string folded = ScanText.CaseFold(name);
        int dot = folded.LastIndexOf('.');
        int start = folded.Length - folded.TrimStart('.').Length;

        return dot > start && folded[..dot] == "cover" && CoverExtensions.Contains(folded[dot..]);
    }

    // ------------------------------------------------------------------
    // Les albums qui manquent
    // ------------------------------------------------------------------

    /// <summary>Les dossiers qui rangent un album, du plus proche au plus lointain, celui de la médiathèque exclu (chemins relatifs).</summary>
    private static List<string> Parents(string rel)
    {
        List<string> parents = [];

        for (int at = rel.LastIndexOf('/'); at > 0; at = rel.LastIndexOf('/', at - 1))
            parents.Add(rel[..at]);

        return parents;
    }

    /// <summary>Un album qui manque d'après un nom de fichier (« 1997 - OK Computer », « .jpg », « .txt »), ou null.</summary>
    internal static WantedAlbum? ParseWanted(string name)
    {
        string suffix = Folder.Suffix(name).ToLowerInvariant();
        string stem;

        if (suffix == ".txt" || CoverExtensions.Contains(suffix))
            stem = Folder.Stem(name);
        else if (Extension().IsMatch(suffix))
            return null;
        else
            stem = name;

        Match found = YearPrefix().Match(stem);
        string title = found.Success ? ScanText.Strip(found.Groups[2].Value) : string.Empty;

        return title.Length > 0 ? new WantedAlbum(found.Groups[1].Value, title) : null;
    }

    private static List<WantedAlbum> InFolder(string root, string rel)
    {
        List<string> files;

        try
        {
            files = [.. Directory.EnumerateFiles(Path.Combine(root, rel), "*", new EnumerationOptions { AttributesToSkip = 0 }).Select(x => Path.GetFileName(x)).Order(ScanText.CodePointOrder)];
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return [];
        }

        List<(WantedAlbum Wanted, string? Cover)> found = [];

        foreach (string name in files)
        {
            if (ParseWanted(name) is not WantedAlbum wanted)
                continue;

            string? cover = CoverExtensions.Contains(Folder.Suffix(name).ToLowerInvariant()) ? name : null;
            int at = found.FindIndex(x => x.Wanted.SameAs(wanted));
            string? best = at >= 0 ? found[at].Cover : null;

            if (cover is not null && (best is null || Array.IndexOf(CoverExtensions, Folder.Suffix(cover).ToLowerInvariant()) < Array.IndexOf(CoverExtensions, Folder.Suffix(best).ToLowerInvariant())))
                best = cover;

            if (at >= 0)
                found[at] = (found[at].Wanted, best);
            else
                found.Add((wanted, best));
        }

        return [.. found.Select(x => x.Cover is string cover ? x.Wanted with { Cover = $"{rel}/{cover}", Stamp = Stamp(Path.Combine(root, rel, cover)) } : x.Wanted)];
    }

    /// <summary>Vrai si `release` est l'album que `wanted` dit manquer : même titre (seuls les mots comptent), et même année quand les deux la donnent.</summary>
    private static bool Owned(MusicRelease release, WantedAlbum wanted)
    {
        HashSet<string> names = [ScanText.Normalize(release.Title), ScanText.Normalize(release.Hints.Title)];
        names.Remove(string.Empty);

        if (!names.Contains(ScanText.Normalize(wanted.Title)))
            return false;

        HashSet<string> years = [.. new[] { release.Year, release.Hints.Year }.Where(x => x.Length > 0)];

        return years.Count == 0 || years.Contains(wanted.Year);
    }

    private static void AddAll(List<WantedAlbum> into, IEnumerable<WantedAlbum> albums)
    {
        foreach (WantedAlbum album in albums)
            if (!into.Any(x => x.SameAs(album)))
                into.Add(album);
    }

    private static List<WantedAlbum> Sorted(List<WantedAlbum> albums) => [.. albums.OrderBy(w => w.Order.Year, ScanText.CodePointOrder).ThenBy(w => w.Order.Fold, ScanText.CodePointOrder)];

    /// <summary>{id d'artiste: albums manquants} d'après les fichiers des dossiers qui rangent ses albums ; un dossier partagé les donne à celui qui y a le plus d'albums.</summary>
    private static List<(string Artist, List<WantedAlbum> Albums)> FindWanted(string root, List<MusicRelease> releases)
    {
        List<(string Rel, List<MusicRelease> Inside)> below = [];

        foreach (MusicRelease release in releases)
            foreach (string parent in Parents(release.Rel))
            {
                int at = below.FindIndex(x => x.Rel == parent);

                if (at < 0)
                    below.Add((parent, [release]));
                else
                    below[at].Inside.Add(release);
            }

        List<(string Artist, List<WantedAlbum> Albums)> found = [];

        foreach ((string folder, List<MusicRelease> inside) in below)
        {
            List<WantedAlbum> names = InFolder(root, folder);

            if (names.Count == 0)
                continue;

            string artist = MostCommon(inside.Select(r => r.ArtistId), 1)[0];
            List<MusicRelease> mine = [.. releases.Where(r => r.ArtistId == artist)];
            int at = found.FindIndex(x => x.Artist == artist);

            if (at < 0)
                found.Add((artist, []));

            AddAll(found[at < 0 ? ^1 : at].Albums, names.Where(w => !mine.Any(r => Owned(r, w))));
        }

        return [.. found.Where(x => x.Albums.Count > 0).Select(x => (x.Artist, Sorted(x.Albums)))];
    }

    /// <summary>Les albums manquants rangés sous l'artiste principal de ses albums plutôt que sous leur ALBUMARTIST.</summary>
    private static List<(string Artist, List<WantedAlbum> Albums)> ByMainArtist(List<(string Artist, List<WantedAlbum> Albums)> found, List<MusicRelease> releases, Dictionary<string, string> mains)
    {
        Dictionary<string, List<string>> owner = new(StringComparer.Ordinal);

        foreach (MusicRelease release in releases)
        {
            if (!owner.TryGetValue(release.ArtistId, out List<string>? list))
                owner[release.ArtistId] = list = [];

            list.Add(mains[release.Rel]);
        }

        List<(string Artist, List<WantedAlbum> Albums)> output = [];

        foreach ((string key, List<WantedAlbum> albums) in found)
        {
            string main = owner.TryGetValue(key, out List<string>? list) ? MostCommon(list, 1)[0] : key;
            int at = output.FindIndex(x => x.Artist == main);

            if (at < 0)
                output.Add((main, []));

            AddAll(output[at < 0 ? ^1 : at].Albums, albums);
        }

        return [.. output.Select(x => (x.Artist, Sorted(x.Albums)))];
    }

    /// <summary>Les albums manquants sans ceux qu'un album rangé dans un même dossier possède déjà.</summary>
    private static List<(string Artist, List<WantedAlbum> Albums)> NotOwnedNearby(List<MusicRelease> releases, List<(string Artist, List<WantedAlbum> Albums)> found, Dictionary<string, string> mains)
    {
        List<(MusicRelease Release, HashSet<string> Folders)> folders = [.. releases.Select(r => (r, Parents(r.Rel).ToHashSet(StringComparer.Ordinal)))];
        List<(string, List<WantedAlbum>)> output = [];

        foreach ((string artist, List<WantedAlbum> albums) in found)
        {
            HashSet<string> mine = [.. folders.Where(x => mains[x.Release.Rel] == artist).SelectMany(x => x.Folders)];
            List<MusicRelease> nearby = [.. folders.Where(x => x.Folders.Overlaps(mine)).Select(x => x.Release)];
            List<WantedAlbum> kept = [.. albums.Where(w => !nearby.Any(r => Owned(r, w)))];

            if (kept.Count > 0)
                output.Add((artist, kept));
        }

        return output;
    }

    [GeneratedRegex(@"^(?:cd|dis[ck]|disque)[\s._-]*0*(\d{1,2})(?:\s*[-–—:]\s+.+)?$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex DiscDir();

    [GeneratedRegex(@"^0*(\d{1,2})\s+[-–—]\s+\S.*$")]
    private static partial Regex NumberedDiscDir();

    [GeneratedRegex(@"^\s*((?:19|20)\d{2})\s*[-–—]\s+(.+)$")]
    private static partial Regex YearPrefix();

    [GeneratedRegex(@"[\(\[]\s*((?:19|20)\d{2})\s*[\)\]]")]
    private static partial Regex YearParen();

    [GeneratedRegex(@"\s*\b(?:flac|mp3|web(?:-?dl)?|lossless|hi-?res|\d{2}\s*bit)\b.*$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex ReleaseTail();

    [GeneratedRegex(@"[\[{]\s*mbid[-=\s]\s*([0-9a-f]{8}(?:-[0-9a-f]{4}){3}-[0-9a-f]{12})\s*[\]}]", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex Mbid();

    [GeneratedRegex(@"^\s*0*(\d{1,3})")]
    private static partial Regex TrackNumber();

    [GeneratedRegex(@"^\s*0*(\d{1,4})")]
    private static partial Regex ShortNumber();

    [GeneratedRegex(@"/\s*(\d{1,3})\s*$")]
    private static partial Regex TotalOfNumber();

    [GeneratedRegex(@"(?<!\d)(\d{1,2})-(\d{2,3})(?=\s)")]
    private static partial Regex DiscTrackName();

    [GeneratedRegex(@"^\s*(\d{1,3})(?=[\s._-])")]
    private static partial Regex LeadNumber();

    [GeneratedRegex(@"(?:19|20)\d{2}")]
    private static partial Regex Year();

    [GeneratedRegex(@"^[0-9a-f]{8}(?:-[0-9a-f]{4}){3}-[0-9a-f]{12}\z")]
    private static partial Regex Uuid();

    [GeneratedRegex(@"^\.[a-z0-9]{1,5}\z")]
    private static partial Regex Extension();
}
