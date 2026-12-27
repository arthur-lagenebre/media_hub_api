using MediaHub.Data;
using Microsoft.Data.Sqlite;

namespace MediaHub.Tests;

/// <summary>Une base d'une ancienne version amenée à celle du serveur, sans perdre une ligne ; une migration qui échoue ne change rien.</summary>
public sealed class SchemaMigrationsTests : IDisposable
{
    private const string OldRequests = "CREATE TABLE requests(id INTEGER PRIMARY KEY AUTOINCREMENT, kind TEXT NOT NULL CHECK (kind IN ('movie', 'show')), tmdb INTEGER NOT NULL, title TEXT NOT NULL DEFAULT '', year TEXT NOT NULL DEFAULT '', status TEXT NOT NULL DEFAULT 'pending', reason TEXT NOT NULL DEFAULT '', created INTEGER NOT NULL, updated INTEGER NOT NULL, UNIQUE(kind, tmdb))";

    private readonly string _folder = Directory.CreateTempSubdirectory("media-hub-api-").FullName;
    private readonly SqliteConnection _connection;
    private readonly StringWriter _said = new();

    public SchemaMigrationsTests()
    {
        _connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = Path.Combine(_folder, "hub.db"), Pooling = false }.ToString());
        _connection.Open();
        _connection.Execute("CREATE TABLE kv(key TEXT PRIMARY KEY, value TEXT NOT NULL)");
    }

    public void Dispose()
    {
        _connection.Dispose();
        Directory.Delete(_folder, true);
    }

    // ---- d'une version à l'autre

    [Fact]
    public void ABaseOfTheFirstAccountsIsUpgraded()
    {
        Kept("3");
        Accounts();
        Upgrade();

        Assert.Equal($"{Schema.Version}", Version());
        Assert.Equal("a|1|0||1|1|1", Text("SELECT id || '|' || token_version || '|' || can_upload || '|' || COALESCE(inbox_dir, '') || '|' || remote_download || '|' || can_request || '|' || can_discord AS v FROM users"));
        Assert.Equal("1|1|1", Text("SELECT view || '|' || play || '|' || download AS v FROM rights"));
        Assert.Equal(["ratings", "request_users", "requests", "suggestions"], Names("SELECT name FROM sqlite_master WHERE type='table' AND name IN ('requests', 'request_users', 'ratings', 'suggestions') ORDER BY name"));
        Assert.Equal(["requests_artist", "requests_tmdb"], Names("SELECT name FROM sqlite_master WHERE type='index' AND name IN ('requests_tmdb', 'requests_artist') ORDER BY name"));
        Assert.Equal(Schema.ReportColumns.Select(x => x.Column).Order(), Names("SELECT name FROM pragma_table_info('suggestions')").Intersect(Schema.ReportColumns.Select(x => x.Column)).Order());
        Assert.Empty(_said.ToString());
    }

    /// <summary>Les demandes gardent leur identifiant, et un identifiant déjà donné ne ressert jamais.</summary>
    [Fact]
    public void OldRequestsAreKept()
    {
        Kept("11");
        Accounts();
        _connection.Execute(OldRequests);
        _connection.Execute("INSERT INTO requests(id, kind, tmdb, title, year, status, reason, created, updated) VALUES(3, 'movie', 5, 'Un film', '2010', 'declined', 'non', 6, 7), (9, 'show', 5, 'Une série', '', 'pending', '', 8, 9)");
        _connection.Execute("DELETE FROM requests WHERE id=9");
        Upgrade();

        Assert.Equal("3|movie|5|Un film|2010|declined|non|6|7||", Text("SELECT id || '|' || kind || '|' || tmdb || '|' || title || '|' || year || '|' || status || '|' || reason || '|' || created || '|' || updated || '|' || COALESCE(name_key, '') || '|' || COALESCE(mbid, '') AS v FROM requests"));
        _connection.Execute("INSERT INTO requests(kind, name_key, created, updated) VALUES('artist', 'eric', 0, 0)");
        Assert.Equal(10, _connection.Number("SELECT last_insert_rowid()"));
        Assert.Throws<SqliteException>(() => _connection.Execute("INSERT INTO requests(kind, tmdb, created, updated) VALUES('movie', 5, 0, 0)"));
        Assert.Equal([], Names("SELECT name FROM sqlite_master WHERE name='requests_new'"));
    }

    [Fact]
    public void AnEmptyTableOfRequestsKeepsItsSequence()
    {
        Kept("11");
        Accounts();
        _connection.Execute(OldRequests);
        _connection.Execute("INSERT INTO requests(id, kind, tmdb, created, updated) VALUES(9, 'show', 5, 8, 9)");
        _connection.Execute("DELETE FROM requests");
        Upgrade();
        _connection.Execute("INSERT INTO requests(kind, tmdb, created, updated) VALUES('movie', 5, 0, 0)");

        Assert.Equal(10, _connection.Number("SELECT last_insert_rowid()"));
    }

    /// <summary>Refaire une étape déjà faite ne change rien.</summary>
    [Fact]
    public void AnUpgradeCanBeDoneAgain()
    {
        Kept("3");
        Accounts();
        Upgrade();
        _connection.Execute("UPDATE users SET can_upload=1, can_request=0");
        _connection.Execute("INSERT INTO requests(id, kind, tmdb, created, updated) VALUES(4, 'movie', 5, 0, 0)");
        string shape = Shape();
        Kept("3");
        Upgrade();

        Assert.Equal((shape, $"{Schema.Version}", "1|0", 1), (Shape(), Version(), Text("SELECT can_upload || '|' || can_request AS v FROM users"), _connection.Number("SELECT COUNT(*) FROM requests")));
    }

    /// <summary>La version atteinte reste écrite : la suivante reprendra de là.</summary>
    [Fact]
    public void AFailedMigrationLeavesTheBaseAsItWas()
    {
        Kept("11");
        Accounts();
        _connection.Execute(OldRequests);
        _connection.Execute("INSERT INTO requests(id, kind, tmdb, created, updated) VALUES(3, 'movie', 5, 6, 7)");
        _connection.Execute("CREATE VIEW mes_demandes AS SELECT id FROM requests");
        _connection.Execute("CREATE TRIGGER trace AFTER DELETE ON requests BEGIN DELETE FROM kv WHERE key='x'; END");

        Assert.Equal("la migration de la base vers la version 12 a échoué (un déclencheur ou une vue dépend de la table des demandes (mes_demandes, trace) : elle ne peut pas être refaite) : la base est restée en version 11", Assert.Throws<InvalidOperationException>(Upgrade).Message);
        Assert.Equal(("11", 1), (Version(), _connection.Number("SELECT COUNT(*) FROM requests")));
        Assert.DoesNotContain("name_key", Shape());
    }

    [Fact]
    public void OneTriggerIsEnoughToRefuse()
    {
        Kept("11");
        Accounts();
        _connection.Execute(OldRequests);
        _connection.Execute("CREATE TRIGGER trace AFTER DELETE ON requests BEGIN DELETE FROM kv WHERE key='x'; END");

        Assert.Contains(" (trace) : ", Assert.Throws<InvalidOperationException>(Upgrade).Message);
        Assert.Equal("11", Version());
    }

    [Fact]
    public void AMissingTableIsSaidWithTheWordsOfSqlite()
    {
        Kept("3");

        Assert.Equal("la migration de la base vers la version 4 a échoué (no such table: rights) : la base est restée en version 3", Assert.Throws<InvalidOperationException>(Upgrade).Message);
        Assert.Equal("3", Version());
    }

    [Fact]
    public void ANewerBaseIsNotTouched()
    {
        Kept($"{Schema.Version + 1}");
        Upgrade();

        Assert.Equal(($"{Schema.Version + 1}", $"ATTENTION : la base est en version {Schema.Version + 1}, ce hub n'en connaît que {Schema.Version} : mets le hub à jour (la base n'est pas modifiée)."), (Version(), _said.ToString().TrimEnd()));
    }

    /// <summary>Une base neuve a déjà ses tables : il ne lui manque que ses index et son numéro.</summary>
    [Fact]
    public void ANewBaseGetsItsVersion()
    {
        _connection.Execute(Schema.Script);
        Upgrade();

        Assert.Equal($"{Schema.Version}", Version());
        Assert.Equal(["requests_artist", "requests_tmdb"], Names("SELECT name FROM sqlite_master WHERE type='index' AND name LIKE 'requests%' ORDER BY name"));
    }

    // ---- le numéro gardé

    [Theory]
    [InlineData("13", "13")]
    [InlineData("-2", "-2")]
    [InlineData("12.9", "12")]
    [InlineData("-1.9", "-1")]
    [InlineData("1e1", "10")]
    [InlineData("12345678901234567890123", "12345678901234567890123")]
    [InlineData("\"12\"", "12")]
    [InlineData("\" +1_2\\n\"", "12")]
    [InlineData("\"\\u001f-12\\u3000\"", "-12")]
    [InlineData("\"\\u0661\\u0662\"", "12")]
    [InlineData("\"1__2\"", "0")]
    [InlineData("\"_12\"", "0")]
    [InlineData("\"12.0\"", "0")]
    [InlineData("\"\"", "0")]
    [InlineData("true", "1")]
    [InlineData("false", "0")]
    [InlineData("null", "0")]
    [InlineData("[12]", "0")]
    [InlineData("abîmé", "0")]
    [InlineData("", "0")]
    [InlineData(null, "0")]
    public void TheKeptVersionIsReadLikePython(string? kept, string expected) => Assert.Equal(expected, $"{SchemaMigrations.StoredVersion(kept)}");

    [Fact]
    public void AnInfiniteVersionIsAnError() => Assert.Throws<OverflowException>(() => SchemaMigrations.StoredVersion("1e400"));

    [Fact]
    public void AnotherErrorKeepsItsMessage() => Assert.Equal("autre", SchemaMigrations.Reason(new InvalidOperationException("autre")));

    // ---- outils

    private void Upgrade() => SchemaMigrations.Upgrade(_connection, _said);

    private void Kept(string version) => _connection.Execute("INSERT INTO kv(key, value) VALUES('schema', @1) ON CONFLICT(key) DO UPDATE SET value=excluded.value", version);

    /// <summary>Les comptes et les droits tels qu'ils étaient en version 3.</summary>
    private void Accounts()
    {
        _connection.Execute("CREATE TABLE users(id TEXT PRIMARY KEY, name TEXT NOT NULL, pass_hash TEXT NOT NULL, role TEXT NOT NULL DEFAULT 'user', token_version INTEGER NOT NULL DEFAULT 1, created INTEGER NOT NULL)");
        _connection.Execute("CREATE TABLE rights(user_id TEXT NOT NULL, lib TEXT NOT NULL, view INTEGER NOT NULL DEFAULT 1, download INTEGER NOT NULL DEFAULT 1, PRIMARY KEY(user_id, lib))");
        _connection.Execute("INSERT INTO users(id, name, pass_hash, created) VALUES('a', 'A', '', 0)");
        _connection.Execute("INSERT INTO rights(user_id, lib) VALUES('a', 'films')");
    }

    private string Version() => Text("SELECT value AS v FROM kv WHERE key='schema'");

    private string Text(string sql) => _connection.One(sql, x => x.Text("v"))!;

    private string[] Names(string sql) => [.. _connection.Query(sql, x => x.Text("name"))];

    private string Shape() => string.Join('\n', _connection.Query("SELECT COALESCE(sql, name) AS v FROM sqlite_master ORDER BY name", x => x.Text("v")));
}
