using System.Globalization;
using System.Numerics;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Data.Sqlite;

namespace MediaHub.Data;

/// <summary>Amène la base à la version du schéma, une version à la fois et chacune en une transaction : une migration qui échoue laisse la base telle qu'elle était, et le hub ne démarre pas.</summary>
public static partial class SchemaMigrations
{
    private static readonly char[] WhiteSpace = [.. Enumerable.Range(0, 0x3001).Select(x => (char)x).Where(x => char.IsWhiteSpace(x) || x is >= '\u001c' and <= '\u001f')];

    /// <summary>Ce qui fait passer la base à chaque version depuis la précédente ; une version absente n'a que son numéro à écrire.</summary>
    private static readonly Dictionary<int, Action<SqliteConnection>> Steps = new()
    {
        [4] = x => AddColumn(x, "rights", "play", "INTEGER NOT NULL DEFAULT 1"),
        [5] = x => AddColumn(x, "users", "can_upload", "INTEGER NOT NULL DEFAULT 0"),
        [6] = x => AddColumn(x, "users", "inbox_dir", "TEXT"),
        [7] = x => x.Execute(Schema.Ratings),
        [8] = CreateRequests,
        [9] = x => Array.ForEach(Schema.SuggestionTables, y => x.Execute(y)),
        [10] = x => Array.ForEach(Schema.ReportColumns, y => AddColumn(x, "suggestions", y.Column, y.Definition)),
        [11] = x => AddColumn(x, "users", "remote_download", "INTEGER NOT NULL DEFAULT 1"),
        [12] = RebuildRequests,
        [13] = x => AddColumn(x, "users", "can_discord", "INTEGER NOT NULL DEFAULT 1")
    };

    /// <summary>Une base plus récente que ce serveur n'est pas touchée : le numéro gardé reste le sien, et on le dit.</summary>
    public static void Upgrade(SqliteConnection connection, TextWriter warnings)
    {
        List<string?> rows = connection.Query("SELECT value FROM kv WHERE key='schema'", x => x.TextOrNull("value"));
        bool found = rows.Count > 0;
        BigInteger stored = found ? StoredVersion(rows[0]) : Schema.Version;

        if (stored > Schema.Version)
        {
            warnings.WriteLine($"ATTENTION : la base est en version {stored}, ce hub n'en connaît que {Schema.Version} : mets le hub à jour (la base n'est pas modifiée).");

            return;
        }

        for (BigInteger version = stored + 1; version <= Schema.Version; version++)
        {
            using SqliteTransaction transaction = connection.BeginTransaction(deferred: false);

            try
            {
                if (version >= int.MinValue && Steps.TryGetValue((int)version, out Action<SqliteConnection>? step))
                    step(connection);

                SetVersion(connection, version.ToString(CultureInfo.InvariantCulture));
                transaction.Commit();
            }
            catch (Exception e)
            {
                transaction.Rollback();

                throw new InvalidOperationException($"la migration de la base vers la version {version} a échoué ({Reason(e)}) : la base est restée en version {version - 1}", e);
            }
        }

        if (!found)
        {
            foreach (string index in Schema.RequestIndexes)
                connection.Execute(index);

            SetVersion(connection, Schema.Version.ToString(CultureInfo.InvariantCulture));
        }
    }

    private static void SetVersion(SqliteConnection connection, string version) => connection.Execute("INSERT INTO kv(key, value) VALUES('schema', @1) ON CONFLICT(key) DO UPDATE SET value=excluded.value", version);

    /// <summary>Le numéro gardé, lu comme int(json.loads(…)) : un nombre JSON tronqué, un texte de chiffres, un booléen ; 0 pour tout le reste.</summary>
    public static BigInteger StoredVersion(string? text)
    {
        try
        {
            using var document = JsonDocument.Parse(text ?? string.Empty);
            JsonElement value = document.RootElement;

            return value.ValueKind switch
            {
                JsonValueKind.Number => value.GetRawText().IndexOfAny(['.', 'e', 'E']) >= 0 ? Truncate(value.GetDouble()) : BigInteger.Parse(value.GetRawText(), CultureInfo.InvariantCulture),
                JsonValueKind.String => ParseInteger(value.GetString()!) ?? 0,
                JsonValueKind.True => 1,
                _ => 0
            };
        }
        catch (JsonException)
        {
            return 0;
        }
    }

    private static BigInteger Truncate(double value) => double.IsFinite(value) ? new BigInteger(Math.Truncate(value)) : throw new OverflowException("cannot convert float infinity to integer");

    /// <summary>Un entier écrit en texte, comme int(texte) : blancs autour, un signe, des chiffres (de toute écriture) séparés au plus par un « _ » ; null sinon.</summary>
    public static BigInteger? ParseInteger(string text)
    {
        string trimmed = text.Trim(WhiteSpace);
        Match match = IntegerText().Match(trimmed);

        if (!match.Success)
            return null;

        BigInteger value = 0;

        foreach (char c in match.Groups["digits"].Value)
            if (c != '_')
                value = value * 10 + CharUnicodeInfo.GetDecimalDigitValue(c);

        return match.Groups["sign"].Value == "-" ? -value : value;
    }

    /// <summary>ALTER TABLE … ADD COLUMN, sauf si la colonne y est déjà : une table neuve l'a d'emblée, celle d'une base plus ancienne non.</summary>
    private static void AddColumn(SqliteConnection connection, string table, string column, string definition)
    {
        if (connection.Query("SELECT name FROM pragma_table_info(@1)", x => x.Text("name"), table).Contains(column))
            return;

        connection.Execute($"ALTER TABLE {table} ADD COLUMN {column} {definition}");
    }

    /// <summary>8 : les demandes et le droit « Peut demander », actif pour les comptes d'avant comme pour les nouveaux.</summary>
    private static void CreateRequests(SqliteConnection connection)
    {
        foreach (string table in Schema.RequestTables)
            connection.Execute(table);

        AddColumn(connection, "users", "can_request", "INTEGER NOT NULL DEFAULT 1");
    }

    /// <summary>12 : la table des demandes refaite à sa nouvelle forme quand elle ne l'a pas déjà, puis ses deux index uniques partiels.</summary>
    private static void RebuildRequests(SqliteConnection connection)
    {
        if (!connection.Query("SELECT name FROM pragma_table_info('requests')", x => x.Text("name")).Contains("name_key"))
            RecreateRequests(connection);

        foreach (string index in Schema.RequestIndexes)
            connection.Execute(index);
    }

    /// <summary>Une table neuve, les lignes recopiées avec leur identifiant, la suite des identifiants reportée, l'ancienne supprimée, la neuve renommée ; rien n'est touché si un déclencheur ou une vue en dépend.</summary>
    private static void RecreateRequests(SqliteConnection connection)
    {
        List<string> depends = connection.Query("SELECT name FROM sqlite_master WHERE type IN ('trigger', 'view') AND (tbl_name='requests' OR sql LIKE '%requests%')", x => x.Text("name"));

        if (depends.Count > 0)
            throw new InvalidOperationException($"un déclencheur ou une vue dépend de la table des demandes ({string.Join(", ", depends)}) : elle ne peut pas être refaite");

        List<object> sequence = connection.Query("SELECT seq FROM sqlite_sequence WHERE name='requests'", x => x.GetValue(0));
        connection.Execute(Schema.NewRequests);
        connection.Execute("INSERT INTO requests_new(id, kind, tmdb, title, year, status, reason, created, updated) SELECT id, kind, tmdb, title, year, status, reason, created, updated FROM requests");

        if (sequence is [object seq] && connection.Execute("UPDATE sqlite_sequence SET seq=MAX(seq, @1) WHERE name='requests_new'", seq) == 0)
            connection.Execute("INSERT INTO sqlite_sequence(name, seq) VALUES('requests_new', @1)", seq);

        connection.Execute("DROP TABLE requests");
        connection.Execute("ALTER TABLE requests_new RENAME TO requests");
    }

    /// <summary>Le message d'une erreur tel que SQLite le donne, sans l'habillage de Microsoft.Data.Sqlite.</summary>
    public static string Reason(Exception e) => e is SqliteException sqlite && SqliteMessage().Match(sqlite.Message) is { Success: true } match ? match.Groups["text"].Value : e.Message;

    [GeneratedRegex(@"^(?<sign>[+-]?)(?<digits>\d+(?:_\d+)*)\z")]
    private static partial Regex IntegerText();

    [GeneratedRegex(@"^SQLite Error \d+: '(?<text>.*)'\.\z", RegexOptions.Singleline)]
    private static partial Regex SqliteMessage();
}
