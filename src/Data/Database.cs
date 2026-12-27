using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using MediaHub.Scan;
using Microsoft.Data.Sqlite;

namespace MediaHub.Data;

/// <summary>La base SQLite du hub : ce serveur la crée, l'amène à la version du schéma et y garde la clé qui signe les jetons.</summary>
public sealed class Database(string path)
{
    public const int SchemaVersion = Schema.Version;

    private readonly string _connectionString = new SqliteConnectionStringBuilder { DataSource = path, Mode = SqliteOpenMode.ReadWriteCreate, DefaultTimeout = 30, ForeignKeys = false }.ToString();

    public SqliteConnection Open()
    {
        var connection = new SqliteConnection(_connectionString);
        connection.Open();
        connection.Execute("PRAGMA synchronous=NORMAL");

        return connection;
    }

    /// <summary>Crée les tables qui manquent, migre la base une version à la fois, puis rend la clé qui signe les jetons (tirée au premier démarrage).</summary>
    public string Prepare(TextWriter warnings)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
        using SqliteConnection connection = Open();
        connection.Execute("PRAGMA journal_mode=WAL");
        connection.Execute(Schema.Script);
        SchemaMigrations.Upgrade(connection, warnings);

        if (connection.GetValue("secret") is JsonValue value && value.TryGetValue(out string? secret) && secret.Length > 0)
            return secret;

        secret = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(32));
        connection.SetValue("secret", JsonValue.Create(secret));

        return secret;
    }

    /// <summary>Garde la sonde ffprobe d'un fichier, écrite comme json.dumps l'écrit (caractères hors ASCII échappés).</summary>
    public void SetProbe(string entryId, JsonObject probe) => Execute("UPDATE entries SET probe=@1 WHERE id=@2", StoredJson.Dump(probe, ascii: true), entryId);

    public List<T> Query<T>(string sql, Func<SqliteDataReader, T> read, params object?[] values)
    {
        using SqliteConnection connection = Open();

        return connection.Query(sql, read, values);
    }

    public T? One<T>(string sql, Func<SqliteDataReader, T> read, params object?[] values) where T : class
    {
        using SqliteConnection connection = Open();

        return connection.One(sql, read, values);
    }

    public int Execute(string sql, params object?[] values)
    {
        using SqliteConnection connection = Open();

        return connection.Execute(sql, values);
    }

    /// <summary>Lit et écrit dans une seule transaction, verrouillée en écriture dès le début ; une exception annule tout.</summary>
    public T Write<T>(Func<SqliteConnection, T> work)
    {
        using SqliteConnection connection = Open();
        using SqliteTransaction transaction = connection.BeginTransaction();
        T result = work(connection);
        transaction.Commit();

        return result;
    }
}

public static class SqliteExtensions
{
    public static List<T> Query<T>(this SqliteConnection connection, string sql, Func<SqliteDataReader, T> read, params object?[] values)
    {
        using SqliteCommand command = connection.Command(sql, values);
        using SqliteDataReader reader = command.ExecuteReader();
        List<T> rows = [];

        while (reader.Read())
            rows.Add(read(reader));

        return rows;
    }

    public static T? One<T>(this SqliteConnection connection, string sql, Func<SqliteDataReader, T> read, params object?[] values) where T : class
    {
        using SqliteCommand command = connection.Command(sql, values);
        using SqliteDataReader reader = command.ExecuteReader();

        return reader.Read() ? read(reader) : null;
    }

    public static int Execute(this SqliteConnection connection, string sql, params object?[] values)
    {
        using SqliteCommand command = connection.Command(sql, values);

        return command.ExecuteNonQuery();
    }

    /// <summary>Le premier entier de la réponse ; 0 quand il n'y a pas de ligne ou qu'elle est NULL.</summary>
    public static long Number(this SqliteConnection connection, string sql, params object?[] values)
    {
        using SqliteCommand command = connection.Command(sql, values);

        return command.ExecuteScalar() is long number ? number : 0;
    }

    /// <summary>Une valeur de la table clé / valeur, toujours écrite en JSON.</summary>
    public static JsonNode? GetValue(this SqliteConnection connection, string key) => connection.One("SELECT value FROM kv WHERE key=@1", x => x.Text("value"), key) is string text ? JsonNode.Parse(text) : null;

    public static void SetValue(this SqliteConnection connection, string key, JsonNode? value) => connection.Execute("INSERT INTO kv(key, value) VALUES(@1, @2) ON CONFLICT(key) DO UPDATE SET value=excluded.value", key, StoredJson.Dump(value));

    /// <summary>La même valeur, en lecture seule ; un élément indéfini quand la clé n'existe pas.</summary>
    public static JsonElement GetElement(this SqliteConnection connection, string key) => JsonRead.Parse(connection.One("SELECT value FROM kv WHERE key=@1", x => x.Text("value"), key));

    /// <summary>Une commande dont les paramètres @1, @2… reçoivent `values` dans l'ordre.</summary>
    private static SqliteCommand Command(this SqliteConnection connection, string sql, object?[] values)
    {
        SqliteCommand command = connection.CreateCommand();
        command.CommandText = sql;

        for (int i = 0; i < values.Length; i++)
            command.Parameters.AddWithValue($"@{i + 1}", values[i] ?? DBNull.Value);

        return command;
    }

    public static string Text(this SqliteDataReader row, string column) => row.TextOrNull(column) ?? string.Empty;

    public static string? TextOrNull(this SqliteDataReader row, string column)
    {
        int ordinal = row.GetOrdinal(column);

        return row.IsDBNull(ordinal) ? null : row.GetString(ordinal);
    }

    public static long Long(this SqliteDataReader row, string column) => row.LongOrNull(column) ?? 0;

    public static long? LongOrNull(this SqliteDataReader row, string column)
    {
        int ordinal = row.GetOrdinal(column);

        return row.IsDBNull(ordinal) ? null : row.GetInt64(ordinal);
    }

    public static double? DoubleOrNull(this SqliteDataReader row, string column)
    {
        int ordinal = row.GetOrdinal(column);

        return row.IsDBNull(ordinal) ? null : row.GetDouble(ordinal);
    }

    public static bool Flag(this SqliteDataReader row, string column) => row.Long(column) != 0;
}
