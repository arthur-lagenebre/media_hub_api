using System.Globalization;
using System.IO.Compression;
using System.Numerics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using MediaHub.Data;
using MediaHub.Http;
using MediaHub.Scan;
using Microsoft.Data.Sqlite;
using SQLitePCL;

namespace MediaHub.Backup;

/// <summary>Un refus de sauvegarde ou de restauration.</summary>
public sealed class BackupError(string message) : Exception(message);

/// <summary>Sauvegarde et restauration des données propres au hub, sans les médias ni ce qui se refait : hub.db (copiée par l'API de sauvegarde de SQLite, cohérente pendant que le serveur écrit), sagas.json, posters/, artists/, people/, et un manifeste. L'archive n'est pas chiffrée.</summary>
public static class HubBackup
{
    public const string Backups = "sauvegardes";
    public const string Aside = "avant-restauration";
    private const int Format = 1;
    private const string Base = "hub.db";
    private const string Manifest = "manifest.json";
    private static readonly string[] Files = ["sagas.json"];
    private static readonly string[] Folders = ["posters", "artists", "people"];

    /// <summary>Le nom proposé pour une archive : `media_hub-&lt;version&gt;-&lt;AAAAMMJJ-HHMMSS&gt;.zip`, à l'heure locale.</summary>
    public static string ArchiveName() => $"media_hub-{HubInfo.Version}-{DateTime.Now.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture)}.zip";

    /// <summary>Écrit l'archive `output` (remplacée si elle existe) et rend son manifeste ; elle s'écrit à côté puis prend son nom d'un bloc.</summary>
    public static JsonObject Create(string databasePath, string data, string output)
    {
        if (!File.Exists(databasePath))
            throw new BackupError($"pas de base à sauvegarder : {databasePath} n'existe pas");

        string folder = Path.GetDirectoryName(Path.GetFullPath(output))!;
        Directory.CreateDirectory(folder);
        string work = Path.Combine(folder, ".sauvegarde-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(work);

        try
        {
            string copy = Path.Combine(work, Base);
            CopyBase(databasePath, copy);
            List<(string Name, string Path)> members = [(Base, copy), .. Sources(data)];
            JsonObject manifest = new()
            {
                ["format"] = Format, ["hub"] = HubInfo.Version, ["schema"] = SchemaOf(copy), ["created"] = DateTimeOffset.UtcNow.ToUnixTimeSeconds(),
                ["files"] = new JsonArray([.. members.Select(x => (JsonNode)new JsonObject { ["path"] = x.Name, ["size"] = new FileInfo(x.Path).Length, ["sha256"] = Sha256(x.Path) })])
            };
            string partial = Path.Combine(work, "archive.zip");

            using (ZipArchive zip = ZipFile.Open(partial, ZipArchiveMode.Create))
            {
                using (var writer = new StreamWriter(zip.CreateEntry(Manifest, CompressionLevel.NoCompression).Open(), new UTF8Encoding(false)))
                    writer.Write(Indented(manifest));

                foreach ((string name, string path) in members)
                    zip.CreateEntryFromFile(path, name, name.EndsWith(".db", StringComparison.Ordinal) || name.EndsWith(".json", StringComparison.Ordinal) ? CompressionLevel.Optimal : CompressionLevel.NoCompression);
            }

            File.Move(partial, output, true);

            return manifest;
        }
        finally
        {
            try
            {
                Directory.Delete(work, true);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            { }
        }
    }

    /// <summary>Remet l'archive en place, serveur arrêté (le verrou de HUB_DATA est pris) ; rend (schéma, fichiers, dossier mis de côté). Rien n'est modifié si l'archive est refusée, ou si une base existe déjà sans `replace`.</summary>
    public static (JsonNode? Schema, int Files, string? Aside) Restore(string archive, string databasePath, string data, bool replace)
    {
        if (!File.Exists(archive))
            throw new BackupError($"archive introuvable : {archive}");

        FileStream? held = RunLock.Hold(data) ?? throw new BackupError($"le serveur tourne sur ces données ({data}) : arrête-le avant de restaurer (rien n'a été modifié)");

        try
        {
            if (File.Exists(databasePath) && !replace)
                throw new BackupError($"une base existe déjà ({databasePath}) : arrête le serveur, puis relance avec --replace (l'installation actuelle sera mise de côté dans {Aside}-<date>/, rien n'est effacé)");

            string stage = Path.Combine(data, ".restauration-" + Guid.NewGuid().ToString("N")[..8]);
            Directory.CreateDirectory(stage);

            try
            {
                JsonObject manifest = CheckAndExtract(archive, stage);
                string? aside = SetAside(databasePath, data);
                PutInPlace(stage, databasePath, data);

                return (manifest["schema"]?.DeepClone(), manifest["files"]!.AsArray().Count, aside);
            }
            finally
            {
                try
                {
                    Directory.Delete(stage, true);
                }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException)
                { }
            }
        }
        finally
        {
            RunLock.Release(held);
        }
    }

    private static string Sha256(string path)
    {
        using FileStream file = File.OpenRead(path);

        return Convert.ToHexStringLower(SHA256.HashData(file));
    }

    private static SqliteConnection ReadOnly(string path) => new(new SqliteConnectionStringBuilder { DataSource = path, Mode = SqliteOpenMode.ReadOnly, Pooling = false, DefaultTimeout = 30 }.ToString());

    /// <summary>Le numéro de schéma gardé dans la base (`kv` « schema ») ; null s'il n'y en a pas.</summary>
    private static JsonNode? SchemaOf(string path)
    {
        using SqliteConnection connection = ReadOnly(path);
        connection.Open();

        return connection.One("SELECT value FROM kv WHERE key='schema'", x => x.Text("value")) is string text ? JsonNode.Parse(text) : null;
    }

    /// <summary>Copie cohérente de la base, journal WAL compris, en une seule pièce ; une base occupée (BUSY, LOCKED) se réessaie toutes les 250 ms comme `Connection.backup` du hub Python, là où `BackupDatabase` échoue d'emblée.</summary>
    private static void CopyBase(string databasePath, string output)
    {
        using SqliteConnection source = ReadOnly(databasePath);
        using var target = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = output, Pooling = false }.ToString());
        source.Open();
        target.Open();

        using (sqlite3_backup backup = raw.sqlite3_backup_init(target.Handle, "main", source.Handle, "main"))
        {
            if (backup.IsInvalid)
                SqliteException.ThrowExceptionForRC(raw.sqlite3_errcode(target.Handle), target.Handle);

            int status;

            while ((status = raw.sqlite3_backup_step(backup, -1)) is raw.SQLITE_OK or raw.SQLITE_BUSY or raw.SQLITE_LOCKED)
            {
                if (status != raw.SQLITE_OK)
                    Thread.Sleep(250);
            }

            if (status != raw.SQLITE_DONE)
                SqliteException.ThrowExceptionForRC(status, target.Handle);
        }

        target.Execute("PRAGMA journal_mode=DELETE");
    }

    /// <summary>(chemin dans l'archive, fichier) de ce qui accompagne la base : ni lien, ni fichier caché, ni écriture en cours.</summary>
    private static List<(string, string)> Sources(string data)
    {
        List<(string, string)> found = [.. Files.Where(x => File.Exists(Path.Combine(data, x))).Select(x => (x, Path.Combine(data, x)))];

        foreach (string folder in Folders.Where(x => Directory.Exists(Path.Combine(data, x))))
            found.AddRange(new DirectoryInfo(Path.Combine(data, folder)).EnumerateFiles().Where(x => x.LinkTarget is null && !x.Name.StartsWith('.') && !x.Name.EndsWith(".tmp", StringComparison.Ordinal) && !x.Name.EndsWith(".part", StringComparison.Ordinal)).OrderBy(x => x.Name, ScanText.NameOrder).Select(x => ($"{folder}/{x.Name}", x.FullName)));

        return found;
    }

    /// <summary>Le JSON indenté d'un espace par niveau, comme json.dumps(indent=1, ensure_ascii=False).</summary>
    private static string Indented(JsonNode? node, int depth = 0)
    {
        string inner = new(' ', depth + 1), outer = new(' ', depth);

        return node switch
        {
            JsonObject fields when fields.Count > 0 => "{\n" + string.Join(",\n", fields.Select(x => $"{inner}{StoredJson.Dump(JsonValue.Create(x.Key))}: {Indented(x.Value, depth + 1)}")) + $"\n{outer}}}",
            JsonArray items when items.Count > 0 => "[\n" + string.Join(",\n", items.Select(x => inner + Indented(x, depth + 1))) + $"\n{outer}]",
            _ => StoredJson.Dump(node)
        };
    }

    /// <summary>L'archive ouverte, son sommaire lu : .NET ne le lit sinon qu'au premier accès.</summary>
    private static ZipArchive OpenArchive(string archive)
    {
        ZipArchive? zip = null;

        try
        {
            zip = ZipFile.OpenRead(archive);
            _ = zip.Entries;

            return zip;
        }
        catch (Exception e) when (e is InvalidDataException or IOException or UnauthorizedAccessException)
        {
            zip?.Dispose();

            throw new BackupError($"{archive} n'est pas une archive zip lisible");
        }
    }

    /// <summary>Vérifie toute l'archive et l'extrait dans `stage` ; rend le manifeste. BackupError au premier défaut.</summary>
    private static JsonObject CheckAndExtract(string archive, string stage)
    {
        JsonObject manifest;

        using (ZipArchive zip = OpenArchive(archive))
        {
            manifest = CheckManifest(LoadManifest(zip));
            Dictionary<string, JsonObject> listed = [];

            foreach (JsonObject file in manifest["files"]!.AsArray().Cast<JsonObject>())
                listed[file["path"]!.GetValue<string>()] = file;

            if (listed.Keys.FirstOrDefault(x => !Allowed(x)) is string refused)
                throw new BackupError($"chemin refusé dans l'archive : {Repr(refused)}");

            if (!listed.ContainsKey(Base))
                throw new BackupError("archive sans hub.db");

            HashSet<string> present = [.. zip.Entries.Where(x => !x.FullName.EndsWith('/')).Select(x => x.FullName).Where(x => x != Manifest)];

            if (present.Except(listed.Keys).Order(StringComparer.Ordinal).FirstOrDefault() is string extra)
                throw new BackupError($"fichier que le manifeste ne liste pas : {extra}");

            if (listed.Keys.Except(present).Order(StringComparer.Ordinal).FirstOrDefault() is string missing)
                throw new BackupError($"fichier listé mais absent de l'archive : {missing}");

            foreach ((string name, JsonObject entry) in listed)
                try
                {
                    Extract(zip, name, entry, stage);
                }
                catch (InvalidDataException)
                {
                    throw new BackupError($"{name} : contenu illisible (archive abîmée)");
                }
        }

        CheckBase(Path.Combine(stage, Base));

        return manifest;
    }

    private static JsonObject LoadManifest(ZipArchive zip)
    {
        ZipArchiveEntry entry = zip.Entries.LastOrDefault(x => x.FullName == Manifest) ?? throw new BackupError("archive sans manifest.json : ce n'est pas une sauvegarde de media_hub");

        try
        {
            using var reader = new StreamReader(entry.Open(), new UTF8Encoding(false, true), true);

            return RequestBody.Convert(JsonRead.Parse(reader.ReadToEnd())) as JsonObject ?? throw new BackupError("manifest.json illisible : archive abîmée");
        }
        catch (Exception e) when (e is DecoderFallbackException or InvalidDataException)
        {
            throw new BackupError("manifest.json illisible : archive abîmée");
        }
    }

    /// <summary>Le format, la version de la base et la liste des fichiers que dit le manifeste.</summary>
    private static JsonObject CheckManifest(JsonObject manifest)
    {
        if (Numeric(manifest["format"]) != Format)
            throw new BackupError($"format d'archive inconnu ({Values.Show(manifest["format"])}) : ce hub lit le format {Format}");

        if (IntegerOrBoolean(manifest["schema"]) is BigInteger schema && schema > Database.SchemaVersion)
            throw new BackupError($"archive d'un hub plus récent (base en version {schema}, ce hub n'en connaît que {Database.SchemaVersion}) : mets le hub à jour avant de restaurer");

        if (manifest["files"] is not JsonArray files || files.Any(x => x is not JsonObject))
            throw new BackupError("manifest.json sans liste de fichiers : archive abîmée");

        if (files.FirstOrDefault(x => RequestBody.AsText(x!["path"]) is null) is JsonObject odd)
            throw new BackupError($"chemin refusé dans l'archive : {Repr(odd["path"])}");

        return manifest;
    }

    /// <summary>La valeur d'un nombre ou d'un booléen JSON, comme le hub Python les compare (vrai vaut 1) ; null pour le reste.</summary>
    private static double? Numeric(JsonNode? node) => node?.GetValueKind() switch
    {
        JsonValueKind.True => 1,
        JsonValueKind.False => 0,
        JsonValueKind.Number => node.GetValue<double>(),
        _ => null
    };

    private static BigInteger? IntegerOrBoolean(JsonNode? node) => node?.GetValueKind() switch
    {
        JsonValueKind.True => 1,
        JsonValueKind.False => 0,
        JsonValueKind.Number when Values.IsInteger(node) => BigInteger.Parse(node.ToJsonString(), CultureInfo.InvariantCulture),
        _ => null
    };

    /// <summary>La base, un fichier de `Files`, ou un fichier à plat d'un dossier de `Folders` ; rien qui sorte de HUB_DATA.</summary>
    private static bool Allowed(string name)
    {
        if (name.Contains('\\') || name.Contains(':') || name.Contains('\0') || name.StartsWith('/'))
            return false;

        if (name == Base || Files.Contains(name))
            return true;

        string[] parts = [.. name.Split('/').Where(x => x.Length > 0 && x != ".")];

        return parts.Length == 2 && Folders.Contains(parts[0]) && !parts[1].StartsWith('.');
    }

    /// <summary>Extrait un fichier dans `stage` en vérifiant sa taille et son empreinte.</summary>
    private static void Extract(ZipArchive zip, string name, JsonObject entry, string stage)
    {
        ZipArchiveEntry info = zip.Entries.Last(x => x.FullName == name);

        if (Numeric(entry["size"]) != info.Length)
            throw new BackupError($"{name} : taille différente de celle du manifeste (archive abîmée)");

        string target = Path.Combine(stage, name.Replace('/', Path.DirectorySeparatorChar));
        Directory.CreateDirectory(Path.GetDirectoryName(target)!);
        string digest;

        using (Stream source = info.Open())
        using (FileStream output = File.Create(target))
        using (var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256))
        {
            byte[] buffer = new byte[1 << 20];

            for (int read; (read = source.Read(buffer)) > 0;)
            {
                hash.AppendData(buffer, 0, read);
                output.Write(buffer, 0, read);
            }

            digest = Convert.ToHexStringLower(hash.GetHashAndReset());
        }

        if (RequestBody.AsText(entry["sha256"]) != digest)
            throw new BackupError($"{name} : empreinte différente de celle du manifeste (archive abîmée)");
    }

    private static void CheckBase(string path)
    {
        bool ok;
        BigInteger? schema;

        try
        {
            using SqliteConnection connection = ReadOnly(path);
            connection.Open();
            ok = connection.One("PRAGMA integrity_check", x => x.GetString(0)) == "ok";
            schema = connection.One("SELECT value FROM kv WHERE key='schema'", x => x.Text("value")) is string text ? SchemaNumber(text) : null;
        }
        catch (Exception e) when (e is SqliteException or FormatException)
        {
            throw new BackupError("hub.db n'est pas une base SQLite lisible (archive abîmée)");
        }

        if (!ok)
            throw new BackupError("hub.db ne passe pas la vérification d'intégrité de SQLite (archive abîmée)");

        if (schema is BigInteger version && version > Database.SchemaVersion)
            throw new BackupError($"hub.db est en version {version}, ce hub n'en connaît que {Database.SchemaVersion} : mets le hub à jour avant de restaurer");
    }

    /// <summary>Le numéro de schéma que garde la base, lu comme `int(json.loads(text))` du hub Python : 13, 13.0, true ou "13" ; FormatException pour le reste.</summary>
    private static BigInteger SchemaNumber(string text)
    {
        JsonElement value = JsonRead.Parse(text);
        BigInteger? number = value.ValueKind switch
        {
            JsonValueKind.String => Lenient.Int(value.GetString()!),
            JsonValueKind.Number when value.GetRawText().AsSpan().ContainsAny('.', 'e', 'E') => value.Number() is double real ? new BigInteger(real) : null,
            JsonValueKind.Number or JsonValueKind.True or JsonValueKind.False => IntegerOrBoolean(RequestBody.Convert(value)),
            _ => null
        };

        return number ?? throw new FormatException();
    }

    /// <summary>(chemin dans l'archive, emplacement) de tout ce qu'une restauration remplace, journaux de la base compris.</summary>
    private static List<(string? Name, string Path)> Targets(string databasePath, string data) => [(Base, databasePath), (null, databasePath + "-wal"), (null, databasePath + "-shm"), .. Files.Select(x => ((string?)x, Path.Combine(data, x))), .. Folders.Select(x => ((string?)x, Path.Combine(data, x)))];

    /// <summary>Déplace ce qu'une restauration remplace dans `avant-restauration-&lt;date&gt;/` ; rend ce dossier, ou null s'il n'y avait rien.</summary>
    private static string? SetAside(string databasePath, string data)
    {
        List<string> existing = [.. Targets(databasePath, data).Select(x => x.Path).Where(x => File.Exists(x) || Directory.Exists(x))];

        if (existing.Count == 0)
            return null;

        string aside = Path.Combine(data, $"{Aside}-{DateTime.Now.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture)}");
        Directory.CreateDirectory(aside);

        foreach (string path in existing)
            if (Directory.Exists(path))
                Directory.Move(path, Path.Combine(aside, Path.GetFileName(path)));
            else
                File.Move(path, Path.Combine(aside, Path.GetFileName(path)));

        return aside;
    }

    private static void PutInPlace(string stage, string databasePath, string data)
    {
        foreach ((string? name, string path) in Targets(databasePath, data))
        {
            if (name is null)
                continue;

            string staged = Path.Combine(stage, name);
            Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);

            if (Directory.Exists(staged))
                Directory.Move(staged, path);
            else if (File.Exists(staged))
                File.Move(staged, path, true);
        }
    }

    /// <summary>La valeur telle que le hub Python la cite dans ses messages : les textes entre apostrophes, même dans une liste.</summary>
    private static string Repr(JsonNode? node) => node switch
    {
        JsonArray items => $"[{string.Join(", ", items.Select(Repr))}]",
        JsonObject fields => $"{{{string.Join(", ", fields.Select(x => $"{Repr(x.Key)}: {Repr(x.Value)}"))}}}",
        _ => RequestBody.AsText(node) is string text ? Repr(text) : Values.Show(node)
    };

    private static string Repr(string text)
    {
        char quote = text.Contains('\'') && !text.Contains('"') ? '"' : '\'';
        StringBuilder found = new(quote.ToString());

        foreach (Rune rune in text.EnumerateRunes())
            found.Append(rune.Value switch
            {
                '\\' => "\\\\",
                '\n' => "\\n",
                '\r' => "\\r",
                '\t' => "\\t",
                int code when code == quote => $"\\{quote}",
                _ when IsPrintable(rune) => rune.ToString(),
                int code and <= 0xFF => $"\\x{code:x2}",
                int code and <= 0xFFFF => $"\\u{code:x4}",
                int code => $"\\U{code:x8}"
            });

        return found.Append(quote).ToString();
    }

    private static bool IsPrintable(Rune rune) => rune.Value == ' ' || Rune.GetUnicodeCategory(rune) is not (UnicodeCategory.Control or UnicodeCategory.Format or UnicodeCategory.PrivateUse or UnicodeCategory.OtherNotAssigned or UnicodeCategory.LineSeparator or UnicodeCategory.ParagraphSeparator or UnicodeCategory.SpaceSeparator);
}
